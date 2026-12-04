using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using PromptFlowStudio.Services.Batch;
using PromptFlowStudio.Services.Gallery;
using PromptFlowStudio.Services.Telemetry;

namespace PromptFlowStudio.Services.Render;

/// <summary>🎯 자동 시각 앵커 결과 — Path=null 이면 T2V 진행 · Generated=true 면 이번에 새로 생성된 시드.</summary>
public sealed record AutoVisualAnchorResult(string? Path, bool Generated, string Message);

/// <summary>
/// [PromptFlowStudio] 렌더 큐 + 렌더 파이프라인 워커.
///   ▸ <see cref="IRenderExecutionEngine"/> 가 가용하면 실물 추론(ComfyUI/클라우드) 호출, 미설정·오프라인이면 내장 시뮬레이션 폴백.
///   ▸ Enqueue/Retry/Resume 시 워커가 없으면 1개만 기동(<c>_workerRunning</c> 잠금 판정 — 소진 직전 적재분 유실 방지).
///   ▸ 프레임 틱마다 진행률 +<see cref="ProgressStep"/>% — 완료 시 Completed + CompletedAt.
///   ▸ 처리 중 작업 취소는 작업별 링크 CTS 로 즉시 중단 → Cancelled. 서비스 Dispose 시 처리 중 작업은 Queued 로 복귀.
///   ▸ VRAM 가드레일: 디스패치 직전 사용률 ≥ <see cref="VramPauseThreshold"/> 이면 새 작업을 꺼내지 않고 자동 일시정지(<see cref="IsVramPaused"/>) — 재개는 수동.
///   ▸ 디스크 가드레일: 디스패치 직전 출력 드라이브 잔여 &lt; <see cref="DiskPauseThresholdBytes"/> 면 자동 일시정지(<see cref="IsDiskPaused"/>) — 재개는 수동.
///   ▸ OnChange 구독자 예외는 격리.
/// </summary>
public sealed partial class RenderQueueService : IRenderQueueService
{
    public const int ProgressStep = 5;
    /// <summary>VRAM 사용률 자동 일시정지 임계(0~1).</summary>
    public const double VramPauseThreshold = 0.95;
    /// <summary>출력 드라이브 잔여 용량 자동 일시정지 임계(5GB).</summary>
    public const long DiskPauseThresholdBytes = 5L * 1024 * 1024 * 1024;
    private static readonly TimeSpan TelemetryInterval = TimeSpan.FromSeconds(2);

    private readonly object _gate = new();
    private readonly TimeSpan _frameDelay;
    private readonly bool _autoStart;
    private readonly IRenderExecutionEngine? _engine;
    private readonly Func<double?>? _vramProbe;
    private readonly Func<string?, long?>? _diskProbe;
    private readonly SystemHardwareTelemetryMonitor? _telemetry;
    private readonly CancellationTokenSource _shutdown = new();
    private TaskCompletionSource _resume = NewResumeSignal();
    private CancellationTokenSource? _activeCts;
    private bool _paused;
    private bool _vramPaused;
    private bool _diskPaused;
    private bool _workerRunning;
    private bool _disposed;
    private FFmpegVideoStitchService? _stitcher;
    private readonly HashSet<string> _stitchedGroups = new(StringComparer.Ordinal);

    public RenderQueueService() : this(TimeSpan.FromMilliseconds(120), autoStart: true) { }

    public RenderQueueService(IRenderExecutionEngine engine) : this(TimeSpan.FromMilliseconds(120), autoStart: true, engine) { }

    /// <summary>DI 기본 — 워커 가동 중 하드웨어 텔레메트리 폴링(참조 카운트) · 최신 샘플 VRAM 사용률로 가드.</summary>
    public RenderQueueService(IRenderExecutionEngine engine, SystemHardwareTelemetryMonitor telemetry)
        : this(TimeSpan.FromMilliseconds(120), autoStart: true, engine, telemetry is null ? null : () => telemetry.Latest?.VramUsedRatio, ProbeFreeBytes)
    {
        _telemetry = telemetry;
        _stitcher = new FFmpegVideoStitchService();
        // ♻️ 크래시 복구 체크포인트(DI 기본만 — 테스트 ctor 는 EnableCheckpoint 로 격리 경로 지정). 실패는 격리(큐 정상 기동).
        try { EnableCheckpoint(DefaultCheckpointPath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException)
        { Program.Log("RenderQueue.Checkpoint", ex); }
    }

    /// <summary>멀티 샷 후처리기(마지막 프레임 I2V 앵커 추출 · 그룹 합본) — null 이면 체이닝 후처리 생략(DI 기본 ctor 는 ffmpeg 실물).</summary>
    public FFmpegVideoStitchService? Stitcher { get => _stitcher; init => _stitcher = value; }

    /// <summary>🛡️ 장중 트레이딩 세이프가드 — 설정 시 정규장 동안 렌더 실행이 인코딩 슬롯(1개)을 점유. null = 제한 없음.</summary>
    public PromptFlowStudio.Services.ProcessBridge.TradingSafetyGuardService? TradingGuard { get; set; }

    /// <summary>🛡️ 장중 부하 제한 활성 여부(인디케이터용).</summary>
    public bool IsTradingThrottled => TradingGuard?.IsThrottling == true;

    /// <summary>멀티 샷 그룹 합본 완료 알림(그룹 키 · 결과) — 워커 스레드에서 발생, 구독자 예외 격리.</summary>
    public event Action<string, VideoStitchResult>? OnDurationStitched;

    /// <param name="vramProbe">VRAM 사용률(0~1) 조회 — null 반환(GPU 미탐지)이면 가드 생략.</param>
    /// <param name="diskProbe">출력 경로(null = 임시 폴더) 드라이브 잔여 바이트 조회 — null 반환(판정 불가)이면 가드 생략.</param>
    public RenderQueueService(TimeSpan frameDelay, bool autoStart, IRenderExecutionEngine? engine = null, Func<double?>? vramProbe = null, Func<string?, long?>? diskProbe = null)
    {
        _frameDelay = frameDelay < TimeSpan.Zero ? TimeSpan.Zero : frameDelay;
        _autoStart = autoStart;
        _engine = engine;
        _vramProbe = vramProbe;
        _diskProbe = diskProbe;
        _resume.TrySetResult();
    }

    public ObservableCollection<BatchRenderJob> Queue { get; } = new();
    public event Action? OnChange;

    public bool IsPaused { get { lock (_gate) return _paused; } }
    public bool IsVramPaused { get { lock (_gate) return _vramPaused; } }
    public bool IsDiskPaused { get { lock (_gate) return _diskPaused; } }

    private BatchRenderJob? _activeJob;
    public BatchRenderJob? ActiveJob { get { lock (_gate) return _activeJob; } }

    public int Enqueue(IEnumerable<BatchRenderJob> jobs)
    {
        ArgumentNullException.ThrowIfNull(jobs);
        var added = 0;
        lock (_gate)
        {
            foreach (var job in jobs)
            {
                if (job is null || IndexOf(job.JobId) >= 0) continue;   // alreadyRegistered
                job.Status = BatchJobStatus.Queued;
                job.ProgressPercent = 0;
                job.CompletedAt = null;
                ResetRunInfo(job);
                Queue.Add(job);
                added++;
            }
        }
        if (added > 0) { Raise(); PersistCheckpoint(); EnsureWorker(); }
        return added;
    }

    public IReadOnlyList<BatchRenderJob> EnqueueJob(BatchRenderJob job, IReadOnlyList<string?>? subPrompts = null, string? projectName = null)
    {
        ArgumentNullException.ThrowIfNull(job);
        var jobs = MultiDurationPlanner.Expand(job, subPrompts, projectName);
        return Enqueue(jobs) == jobs.Length ? jobs : Array.Empty<BatchRenderJob>();
    }

    public bool CancelJob(Guid jobId)
    {
        CancellationTokenSource? cts = null;
        lock (_gate)
        {
            var i = IndexOf(jobId);
            if (i < 0) return false;
            var job = Queue[i];
            if (job.Status == BatchJobStatus.Processing && _activeJobs.TryGetValue(job, out var running))
            {
                cts = running;
                if (cts is null || cts.IsCancellationRequested) return false;   // 이미 취소 진행 중 — 중복 통지 차단
                job.UserCancelRequested = true;   // 사용자 의도 취소 → 저널 UserCanceled(좀비 회수 차단)
            }
            else if (job.Status is BatchJobStatus.Queued or BatchJobStatus.Pending) job.Status = BatchJobStatus.Cancelled;
            else return false;
        }
        if (cts is not null) { try { cts.Cancel(); } catch (ObjectDisposedException) { } }
        Raise();
        PersistCheckpoint();
        return true;
    }

    /// <inheritdoc/>
    public int CancelJobGroup(string stitchGroupId)
    {
        if (string.IsNullOrEmpty(stitchGroupId)) return 0;
        List<CancellationTokenSource>? toCancel = null;
        var n = 0;
        lock (_gate)
        {
            // 단일 잠금 하 — 대기 컷을 먼저 Cancelled 로 확정해 워커가 다음 컷을 집어가지 못하게 한 뒤 진행 컷(병렬 포함) 취소
            for (var i = 0; i < Queue.Count; i++)
            {
                var job = Queue[i];
                if (!FFmpegVideoStitchService.IsInGroup(job, stitchGroupId)) continue;   // 스토리보드 전송 그룹(메타) 포함
                if (job.Status is BatchJobStatus.Queued or BatchJobStatus.Pending) { job.Status = BatchJobStatus.Cancelled; n++; }
                else if (job.Status == BatchJobStatus.Processing && _activeJobs.TryGetValue(job, out var a) && !a.IsCancellationRequested)
                { job.UserCancelRequested = true; (toCancel ??= new List<CancellationTokenSource>(MaxConcurrentCloudJobs)).Add(a); n++; }
            }
        }
        if (toCancel is not null)
            foreach (var c in toCancel) { try { c.Cancel(); } catch (ObjectDisposedException) { } }   // 엔진 프로세스 킬 + ComfyUI /interrupt 전파
        if (n > 0) { Raise(); PersistCheckpoint(); }
        return n;
    }

    public bool RetryJob(Guid jobId)
    {
        lock (_gate)
        {
            var i = IndexOf(jobId);
            if (i < 0) return false;
            var job = Queue[i];
            if (job.Status is not (BatchJobStatus.Failed or BatchJobStatus.Cancelled)) return false;
            job.Status = BatchJobStatus.Queued;
            job.ProgressPercent = 0;
            job.CompletedAt = null;
            job.UserRetryCount++;
            ResetRunInfo(job);
            if (job.Metadata is { } m && m.ContainsKey(MetaEngineFallbackTried))
            {
                var meta = new Dictionary<string, string>(m, StringComparer.Ordinal);
                ClearEngineFallbackMeta(meta);   // 🛡️ 수동 재시도 — 이전 우회 시도 목록이 남아 모든 엔진이 '시도함'으로 막히지 않도록
                job.Metadata = meta;
            }
        }
        Raise();
        PersistCheckpoint();
        EnsureWorker();
        return true;
    }

    /// <inheritdoc/>
    public bool RegenerateJob(Guid jobId, long newSeed) => Requeue(jobId, newSeed, stabilize: false, editedPrompt: null);

    /// <inheritdoc/>
    public bool RegenerateJob(Guid jobId, long newSeed, string? editedPrompt)
    {
        if (editedPrompt is null) return RegenerateJob(jobId, newSeed);
        var edit = MultiCutContinuity.NormalizeEditedPrompt(editedPrompt);
        return edit is not null && Requeue(jobId, newSeed, stabilize: false, editedPrompt: edit);   // 빈 수정문 → 거부(빈 프롬프트 렌더 차단)
    }

    /// <inheritdoc/>
    public bool RetryFresh(Guid jobId, long newSeed, bool stabilize) => Requeue(jobId, newSeed, stabilize, editedPrompt: null);

    private bool Requeue(Guid jobId, long newSeed, bool stabilize, string? editedPrompt)
    {
        lock (_gate)
        {
            var i = IndexOf(jobId);
            if (i < 0) return false;
            var job = Queue[i];
            if (job.Status is not (BatchJobStatus.Completed or BatchJobStatus.Failed or BatchJobStatus.Cancelled)) return false;
            if (MultiDurationPlanner.MetaOf(job, MetaQcRawPrompt) is { Length: > 0 } raw) job.Prompt = raw;   // 안정화 앵커 누적 방지 — 원문 복귀
            if (editedPrompt is not null)
            {
                // ✏️ 인라인 수정 — 컷 원문 교체 + 공유 앵커(피사체·의상·장소·학습·샷 리듬) 재부착
                job.Prompt = MultiCutContinuity.ReapplyAnchors(editedPrompt, MultiDurationPlanner.MetaOf(job, MultiCutContinuity.MetaAnchors), job.Prompt);
            }
            var meta = job.Metadata is null ? new Dictionary<string, string>(StringComparer.Ordinal) : new Dictionary<string, string>(job.Metadata, StringComparer.Ordinal);
            meta.Remove(MetaQcSelfHealed);
            meta.Remove(MetaQcDegraded);
            meta.Remove(MetaQcDiagnosis);
            meta.Remove(MetaQcRawPrompt);
            ClearEngineFallbackMeta(meta);   // 🛡️ 사용자 재생성 — 1차 엔진부터 다시(필요 시 자동 우회 재개)
            var prev = int.TryParse(MultiDurationPlanner.MetaOf(job, MultiCutContinuity.MetaRegenCount), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n) ? n : 0;
            meta[MultiCutContinuity.MetaRegenCount] = (prev + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (editedPrompt is not null) meta[MultiCutContinuity.MetaRawPrompt] = editedPrompt;   // 다음 수정 입력 초깃값
            job.Metadata = meta;
            job.Seed = newSeed;
            job.Status = BatchJobStatus.Queued;
            job.ProgressPercent = 0;
            job.CompletedAt = null;
            job.RetryCount = 0;
            job.UserRetryCount++;
            ResetRunInfo(job);
            if (stabilize)
            {
                // 🎲 안정화 재시도 — 원문은 QcRawPrompt 로 보존(다음 재생성 시 복귀 · 앵커 누적 방지) · 자가 치유 1회 허용은 유지
                meta[MetaQcRawPrompt] = job.Prompt;
                job.Prompt = StabilizeForRetry(job.Prompt);
            }
            if (job.StitchGroupId is { Length: > 0 } g) _stitchedGroups.Remove(g);   // 듀레이션 그룹 재합본 허용
        }
        Raise();
        PersistCheckpoint();
        EnsureWorker();
        return true;
    }

    /// <summary>
    /// 🧹 완료/실패 항목 정리 — 끝난 작업(완료·실패·취소)을 큐 목록에서만 제거(내보낸 미디어·메타 파일은 건드리지 않음).
    /// 같은 합본 그룹에 아직 대기/진행 중인 컷이 있으면 그 그룹 항목은 보존(합본 순서·재시도 보호).
    /// </summary>
    public int ClearFinished()
    {
        var removed = 0;
        lock (_gate)
        {
            HashSet<string>? liveGroups = null;
            for (var i = 0; i < Queue.Count; i++)
                if (Queue[i].Status is BatchJobStatus.Pending or BatchJobStatus.Queued or BatchJobStatus.Processing
                    && Queue[i].StitchGroupId is { Length: > 0 } lg)
                    (liveGroups ??= new HashSet<string>(StringComparer.Ordinal)).Add(lg);
            for (var i = Queue.Count - 1; i >= 0; i--)
            {
                var j = Queue[i];
                if (j.Status is not (BatchJobStatus.Completed or BatchJobStatus.Failed or BatchJobStatus.Cancelled)) continue;
                if (liveGroups is not null && j.StitchGroupId is { Length: > 0 } g && liveGroups.Contains(g)) continue;
                Queue.RemoveAt(i);
                removed++;
            }
        }
        if (removed > 0) { Raise(); PersistCheckpoint(); }
        return removed;
    }

    public int ClearCompleted()
    {
        var removed = 0;
        lock (_gate)
        {
            for (var i = Queue.Count - 1; i >= 0; i--)
            {
                if (Queue[i].Status != BatchJobStatus.Completed) continue;
                Queue.RemoveAt(i);
                removed++;
            }
        }
        if (removed > 0) { Raise(); PersistCheckpoint(); }
        return removed;
    }

    public void PauseQueue()
    {
        lock (_gate)
        {
            if (_paused) return;
            _paused = true;
            _resume = NewResumeSignal();
        }
        Raise();
    }

    public void ResumeQueue()
    {
        lock (_gate)
        {
            if (!_paused) return;
            _paused = false;
            _vramPaused = false;
            _diskPaused = false;
            _resume.TrySetResult();
        }
        Raise();
        PersistCheckpoint();
        EnsureWorker();
    }

    public BatchRenderJob[] Snapshot()
    {
        lock (_gate)
        {
            var arr = new BatchRenderJob[Queue.Count];
            Queue.CopyTo(arr, 0);
            return arr;
        }
    }

    // ── ⚡ 클라우드 병렬 렌더 — 클라우드/Mock 은 최대 3 동시(원격 API · 로컬 VRAM 무관), 로컬 GPU(ComfyUI)는 1(VRAM 과부하 금지) ──
    /// <summary>클라우드 렌더 모드 동시 실행 상한.</summary>
    public const int MaxConcurrentCloudJobs = 3;

    /// <summary>렌더 모드 → 동시 실행 수(Cloud · Mock = <see cref="MaxConcurrentCloudJobs"/>, 그 외 로컬 GPU = 1).</summary>
    public static int ConcurrencyFor(string? renderMode)
        => string.Equals(renderMode, RenderEngineKind.Cloud, StringComparison.OrdinalIgnoreCase)
           || string.Equals(renderMode, RenderEngineKind.Mock, StringComparison.OrdinalIgnoreCase) ? MaxConcurrentCloudJobs : 1;

    /// <summary>렌더 모드 + 활성 비디오 엔진 → 동시 실행 수. 로컬 CLI(ComfyUI · 단일 GPU)로 귀결되면 렌더 모드와 무관하게 1(컷 직렬 — GPU 경합 · 대기 컷 정체 오탐 차단).</summary>
    public static int ConcurrencyFor(string? renderMode, bool localVideoEngine)
        => localVideoEngine ? 1 : ConcurrencyFor(renderMode);

    /// <summary>동시 실행 수 공급자(null = 1 · 직렬). 호출 예외는 1 로 폴백 · [1, <see cref="MaxConcurrentCloudJobs"/>] 로 고정.</summary>
    public Func<int>? ConcurrencyProvider { get; set; }

    private readonly Dictionary<BatchRenderJob, CancellationTokenSource> _activeJobs = new();
    private static readonly TimeSpan DispatchPollInterval = TimeSpan.FromMilliseconds(400);

    /// <summary>현재 처리 중 작업 수.</summary>
    public int ActiveJobCount { get { lock (_gate) return _activeJobs.Count; } }

    /// <summary>이번 디스패치의 동시 실행 상한.</summary>
    public int CurrentConcurrency()
    {
        int n;
        try { n = ConcurrencyProvider?.Invoke() ?? 1; }
        catch (Exception ex) { Program.Log("RenderQueue.Concurrency", ex); n = 1; }
        return n < 1 ? 1 : n > MaxConcurrentCloudJobs ? MaxConcurrentCloudJobs : n;
    }

    /// <summary>🔗 마지막 프레임 체인 대상 컷 — 처리 중인 직전 컷의 산출물을 앵커로 받아야 하므로 병렬 시작 금지(잠금 하 호출).</summary>
    private bool IsChainBlockedLocked(BatchRenderJob candidate)
    {
        foreach (var kv in _activeJobs)
        {
            var p = kv.Key;
            if (MultiCutContinuity.ShouldChainStoryboardCut(p) && ReferenceEquals(MultiCutContinuity.FindNextGroupCut(Queue, p), candidate)) return true;
            if (MultiDurationPlanner.ShouldChainLastFrame(p) && ReferenceEquals(MultiDurationPlanner.FindNextCut(Queue, p), candidate)) return true;
        }
        return false;
    }

    public async Task ProcessQueueAsync(CancellationToken ct)
    {
        List<Task>? inflight = null;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await WaitIfPausedAsync(ct).ConfigureAwait(false);
                if (TryVramAutoPause()) continue;   // 위험 수준 — 다음 루프에서 재개 대기
                if (TryDiskAutoPause()) continue;   // 디스크 부족 — 동일

                if (inflight is not null)
                    for (var t = inflight.Count - 1; t >= 0; t--) if (inflight[t].IsCompleted) inflight.RemoveAt(t);
                var limit = CurrentConcurrency();
                BatchRenderJob? job = null;
                CancellationTokenSource? jobCts = null;
                var waitSlot = false;
                lock (_gate)
                {
                    if (_activeJobs.Count >= limit) waitSlot = true;
                    else
                    {
                        for (var i = 0; i < Queue.Count; i++)
                        {
                            if (Queue[i].Status == BatchJobStatus.Queued && (_activeJobs.Count == 0 || !IsChainBlockedLocked(Queue[i]))) { job = Queue[i]; break; }
                        }
                        if (job is null)
                        {
                            if (_activeJobs.Count == 0) { _workerRunning = false; return; }
                            waitSlot = true;   // 체인 대기 · 진행 중 작업 완료 후 재판정
                        }
                        else
                        {
                            job.Status = BatchJobStatus.Processing;
                            job.ProgressPercent = 0;
                            ResetRunInfo(job);
                            job.StartedAtUtc = EtaClock().ToUniversalTime();   // ⏱️ 작업별 경과/남은 시간 기준점
                            jobCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                            _activeJobs[job] = jobCts;
                            _activeJob = job;
                            _activeCts = jobCts;
                        }
                    }
                }
                if (waitSlot)
                {
                    // 슬롯/체인 대기 — 진행 작업 완료 또는 짧은 주기(신규 적재 · 상한 변경 반영)
                    var delay = Task.Delay(DispatchPollInterval, ct);
                    if (inflight is { Count: > 0 }) { inflight.Add(delay); await Task.WhenAny(inflight).ConfigureAwait(false); inflight.Remove(delay); }
                    else await delay.ConfigureAwait(false);
                    continue;
                }
                Raise();
                PersistCheckpoint();   // ♻️ 렌더 시작 기록 — 비정상 종료 시 재기동에서 '중단됨' 판정 근거

                if (limit <= 1 && inflight is not { Count: > 0 }) await RunJobAsync(job!, jobCts!, ct).ConfigureAwait(false);   // 직렬(기존 동작 그대로)
                else (inflight ??= new List<Task>(MaxConcurrentCloudJobs + 1)).Add(RunJobAsync(job!, jobCts!, ct));
            }
        }
        finally
        {
            if (inflight is { Count: > 0 })
            {
                try { await Task.WhenAll(inflight).ConfigureAwait(false); }
                catch (Exception ex) when (ex is OperationCanceledException) { }   // 작업별 예외는 RunJobAsync 내부 격리
            }
        }
    }

    /// <summary>단일 작업 실행 — 엔진/시뮬레이션 · QC 자가 치유 · 완료/취소/격리 판정 · 체인/합본 후처리(예외 격리).</summary>
    private async Task RunJobAsync(BatchRenderJob job, CancellationTokenSource jobCts, CancellationToken ct)
    {
            var startedAt = DateTimeOffset.Now;
            try
            {
                var engine = _engine;
                var guard = TradingGuard;
                if (guard is not null && engine is { IsAvailable: true })   // 🛡️ 장중: 인코딩 슬롯 1개 공유(내보내기 ffmpeg 와 직렬화)
                    await guard.RunGatedAsync(async c => { await ExecuteOnEngineAsync(engine, job, c).ConfigureAwait(false); return true; }, jobCts.Token).ConfigureAwait(false);
                else if (engine is { IsAvailable: true }) await ExecuteOnEngineAsync(engine, job, jobCts.Token).ConfigureAwait(false);
                else await SimulateAsync(job, jobCts.Token).ConfigureAwait(false);
                if (await TryQcSelfHealAsync(job, jobCts.Token).ConfigureAwait(false)) return;   // 🩺 정지/검정/손상 → 학습 기록 + 1회 안정화 재시도(Queued 복귀)
                lock (_gate)
                {
                    job.ProgressPercent = 100;
                    job.Status = BatchJobStatus.Completed;
                    job.CompletedAt = DateTimeOffset.Now;
                }
                RecordThroughputSample((long)(DateTimeOffset.Now - startedAt).TotalMilliseconds, JobWeight(job));   // ⏱️ ETA 롤링 평균
                RecordEngineSuccess(job, DateTimeOffset.Now - startedAt);   // 🛡️ 엔진 성공률 · 평균 지연
                WriteRenderMeta(job, startedAt);
                await ChainDurationCutAsync(job, ct).ConfigureAwait(false);
                await ChainStoryboardCutAsync(job, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                lock (_gate) { job.Status = BatchJobStatus.Queued; job.ProgressPercent = 0; }   // 종료 — 재기동 시 재처리
            }
            catch (OperationCanceledException)
            {
                lock (_gate) job.Status = BatchJobStatus.Cancelled;
            }
            catch (Exception ex)
            {
                if (EngineFallbackRouter.IsBudgetBlockMessage(ex.Message))
                {
                    // 💰 사용자 자신의 일일 유료 호출 상한 — 엔진 결함이 아니므로 우회 · 헬스 감점 · 격리 없이 Failed(내일 또는 상한 조정 후 [재시도])
                    lock (_gate) { job.Status = BatchJobStatus.Failed; job.ErrorMessage = ex.Message; job.IsQuarantined = false; job.QuarantineReason = null; }
                    Program.Log("RenderQueue.BudgetCap", new InvalidOperationException(ex.Message));
                }
                else if (TryOomDownscaleRetry(job, ex.Message))
                    Program.Log("RenderQueue.OomRetry", new InvalidOperationException(OomRetryNotice + " → " + job.Resolution, ex));
                else if (TryEngineFallback(job, ex.Message)) { }   // 🛡️ 할당량/서비스 불가 → 구성된 보조 엔진으로 Queued 복귀(격리 대신 · 실패 헬스는 내부 기록)
                else
                {
                    // 🧯 결함 격리: 이 작업만 Failed+Quarantined 로 격리하고 루프는 다음 대기 작업으로 계속(전체 큐 중단 없음).
                    var reason = ClassifyQuarantineReason(ex);
                    lock (_gate) { job.Status = BatchJobStatus.Failed; job.ErrorMessage = ex.Message; job.IsQuarantined = true; job.QuarantineReason = reason; }
                    Program.Log("RenderQueue.Quarantine", new InvalidOperationException(reason, ex));
                }
            }
            finally
            {
                lock (_gate)
                {
                    _activeJobs.Remove(job);
                    if (ReferenceEquals(_activeJob, job))
                    {
                        _activeJob = null; _activeCts = null;
                        foreach (var kv in _activeJobs) { _activeJob = kv.Key; _activeCts = kv.Value; break; }   // 남은 병렬 작업 대표
                    }
                }
                jobCts.Dispose();
                Raise();
                PersistCheckpoint();
            }
    }

    /// <summary>
    /// 멀티 샷 후처리 — [체인 모드] 다음 컷이 Queued 면 이 컷의 마지막 프레임을 추출해 다음 컷 I2V 앵커(<see cref="BatchRenderJob.ReferenceImagePath"/>)로 주입,
    /// 그룹 전 컷 Completed·로컬 산출물 실존 시 <c>{project}_10s.mp4</c>/<c>_15s.mp4</c> 합본(그룹당 1회). 실패는 격리(T2V 폴백 · 컷 상태 유지).
    /// </summary>
    internal async Task ChainDurationCutAsync(BatchRenderJob job, CancellationToken ct)
    {
        var stitcher = _stitcher;
        if (stitcher is null || !(MultiDurationPlanner.IsMultiShot(job.DurationMode) || MultiDurationPlanner.IsGroupedShot(job)) || job.StitchGroupId is not { Length: > 0 } group) return;
        try
        {
            var snapshot = Snapshot();
            var output = FFmpegVideoStitchService.LocalOutputOf(job);
            var next = MultiDurationPlanner.FindNextCut(snapshot, job);
            // 독립 컷(기본)은 앵커 주입 없음 — 컷마다 자기 프롬프트로 생성해 구도/인체 왜곡 방지. 체인 모드만 마지막 프레임 I2V.
            if (output is not null && next is not null && next.Status == BatchJobStatus.Queued && MultiDurationPlanner.ShouldChainLastFrame(job))
            {
                var png = MultiDurationPlanner.LastFramePathFor(output);
                if (await stitcher.ExtractLastFrameAsync(output, png, ct).ConfigureAwait(false))
                {
                    lock (_gate)
                    {
                        if (next.Status == BatchJobStatus.Queued)
                        {
                            next.ReferenceImagePath = png;
                            next.Metadata = MultiDurationPlanner.WithMeta(next.Metadata, MultiDurationPlanner.MetaAnchorFrame, png);
                        }
                    }
                    Raise();
                }
            }

            if (!FFmpegVideoStitchService.TryCollectCompletedCuts(snapshot, group, out var cuts)
                || cuts.Length < MultiDurationPlanner.ShotCountOf(job)) return;
            lock (_gate) { if (!_stitchedGroups.Add(group)) return; }
            var dir = Path.GetDirectoryName(cuts[0].VideoPath) ?? Path.GetTempPath();
            var target = MultiDurationPlanner.BuildOutputPath(dir, MultiDurationPlanner.MetaOf(job, MultiDurationPlanner.MetaProject), job.DurationMode);
            // 기본 하드 컷 concat(고스트 잔상 없음) · 0.25s 디졸브는 명시 선택 시에만(실패 → 하드 컷)
            var r = await stitcher.StitchByTransitionAsync(cuts, target, MultiDurationPlanner.TransitionOf(job), ct).ConfigureAwait(false);
            if (r.Ok && r.OutputPath is not null)
                lock (_gate) job.Metadata = MultiDurationPlanner.WithMeta(job.Metadata, r.IsVirtual ? MultiDurationPlanner.MetaStitchedVirtual : MultiDurationPlanner.MetaStitched, r.OutputPath);
            else
            {
                lock (_gate) _stitchedGroups.Remove(group);   // 재시도 허용
                Program.Log("RenderQueue.DurationStitch", new InvalidOperationException(r.Message));
            }
            try { OnDurationStitched?.Invoke(group, r); } catch (Exception ex) { Program.Log("RenderQueue.DurationStitch", ex); }
            Raise();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) { Program.Log("RenderQueue.DurationChain", ex); }
    }

    /// <summary>
    /// 🔗 스토리보드 연속 프레임 체이닝 — <see cref="MultiCutContinuity.ShouldChainStoryboardCut"/> 컷이 완료되면 로컬 산출물의 마지막 프레임을 추출해
    /// 같은 합본 그룹의 다음 컷(아직 Queued)의 <see cref="BatchRenderJob.ReferenceImagePath"/> 로 주입. 산출물 없음 · 추출 실패 · 다음 컷 이미 시작 = 무동작
    /// (다음 컷은 공유 앵커 이미지/T2V 로 진행). 예외 격리.
    /// </summary>
    internal async Task ChainStoryboardCutAsync(BatchRenderJob job, CancellationToken ct)
    {
        var stitcher = _stitcher;
        if (stitcher is null || !MultiCutContinuity.ShouldChainStoryboardCut(job)) return;
        try
        {
            var output = FFmpegVideoStitchService.LocalOutputOf(job);
            var next = MultiCutContinuity.FindNextGroupCut(Snapshot(), job);
            if (output is null || next is null || next.Status != BatchJobStatus.Queued) return;
            var png = MultiDurationPlanner.LastFramePathFor(output);
            if (!await stitcher.ExtractLastFrameAsync(output, png, ct).ConfigureAwait(false)) return;
            lock (_gate)
            {
                if (next.Status != BatchJobStatus.Queued) return;
                next.ReferenceImagePath = png;
                next.Metadata = MultiDurationPlanner.WithMeta(next.Metadata, MultiDurationPlanner.MetaAnchorFrame, png);
            }
            Raise();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) { Program.Log("RenderQueue.StoryboardChain", ex); }
    }

    /// <summary>디스패치 직전 VRAM 점검 — 대기 작업이 있고 사용률 ≥ 임계면 큐 일시정지(Paused · VRAM Warning). 프로브 예외는 격리(통과).</summary>
    private bool TryVramAutoPause()
    {
        var probe = _vramProbe;
        if (probe is null) return false;
        double? usage;
        try { usage = probe(); }
        catch (Exception ex) { Program.Log("RenderQueue.VramProbe", ex); return false; }
        if (usage is not { } u || u < VramPauseThreshold) return false;
        lock (_gate)
        {
            if (_paused) return true;
            var hasQueued = false;
            for (var i = 0; i < Queue.Count; i++)
                if (Queue[i].Status == BatchJobStatus.Queued) { hasQueued = true; break; }
            if (!hasQueued) return false;
            _paused = true;
            _vramPaused = true;
            _resume = NewResumeSignal();
        }
        Raise();
        return true;
    }

    /// <summary>디스패치 직전 디스크 점검 — 다음 Queued 작업 출력 드라이브 잔여 &lt; 5GB 면 큐 일시정지(Paused · Disk Full Warning). 프로브 예외는 격리(통과).</summary>
    private bool TryDiskAutoPause()
    {
        var probe = _diskProbe;
        if (probe is null) return false;
        string? target = null;
        var hasQueued = false;
        lock (_gate)
        {
            if (_paused) return true;
            for (var i = 0; i < Queue.Count; i++)
                if (Queue[i].Status == BatchJobStatus.Queued) { hasQueued = true; target = Queue[i].OutputPath; break; }
        }
        if (!hasQueued) return false;
        long? free;
        try { free = probe(target); }
        catch (Exception ex) { Program.Log("RenderQueue.DiskProbe", ex); return false; }
        if (free is not { } f || f >= DiskPauseThresholdBytes) return false;
        lock (_gate)
        {
            if (_paused) return true;
            _paused = true;
            _diskPaused = true;
            _resume = NewResumeSignal();
        }
        Raise();
        return true;
    }

    /// <summary>경로(null/빈 값 = 임시 폴더) 드라이브의 사용 가능 잔여 바이트 — 판정 불가(UNC·권한·미준비)는 null.</summary>
    public static long? ProbeFreeBytes(string? path)
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(string.IsNullOrWhiteSpace(path) ? Path.GetTempPath() : path));
            if (string.IsNullOrEmpty(root) || root.StartsWith(@"\\", StringComparison.Ordinal)) return null;
            var drive = new DriveInfo(root);
            return drive.IsReady ? drive.AvailableFreeSpace : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
    }

    /// <summary>
    /// 임시 렌더 캐시 비우기 — 완료된 중간 조각만 삭제(완성 영상·갤러리 원본 보존):
    /// <paramref name="mediaRoot"/> 하위 <c>*.concat.txt · *.mux.mp4 · *.mp4.bgm.mp4 · *.mp4.sub.mp4 · *.tmp</c>, %TEMP% 의 <c>pfs_tts_*</c> 폴더 · <c>pfs_disclaimer_*.txt</c>.
    /// 사용 중(잠김) 파일은 건너뜀. (삭제 파일 수, 확보 바이트) 반환.
    /// </summary>
    public static (int Files, long Bytes) CleanRenderCache(string? mediaRoot, string? tempRoot = null)
    {
        int files = 0; long bytes = 0;
        void Del(string f)
        {
            try { var len = new FileInfo(f).Length; File.Delete(f); files++; bytes += len; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        void Sweep(string dir, string pattern, SearchOption opt)
        {
            try { foreach (var f in Directory.EnumerateFiles(dir, pattern, opt)) Del(f); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Program.Log("RenderQueue.CacheSweep", ex); }
        }
        if (!string.IsNullOrWhiteSpace(mediaRoot) && Directory.Exists(mediaRoot))
        {
            Sweep(mediaRoot, "*.concat.txt", SearchOption.AllDirectories);
            Sweep(mediaRoot, "*.mux.mp4", SearchOption.AllDirectories);
            Sweep(mediaRoot, "*.mp4" + FFmpegVideoStitchService.BgmTempSuffix, SearchOption.AllDirectories);        // 🎵 BGM 믹싱 강제 종료 잔존물
            Sweep(mediaRoot, "*.mp4" + FFmpegVideoStitchService.SubtitleTempSuffix, SearchOption.AllDirectories);   // 📝 자막 번인 강제 종료 잔존물
            Sweep(mediaRoot, "*.tmp", SearchOption.AllDirectories);
        }
        var temp = string.IsNullOrWhiteSpace(tempRoot) ? Path.GetTempPath() : tempRoot;
        if (Directory.Exists(temp))
        {
            Sweep(temp, "pfs_disclaimer_*.txt", SearchOption.TopDirectoryOnly);
            try
            {
                foreach (var d in Directory.EnumerateDirectories(temp, FFmpegVideoStitchService.TtsTempPrefix + "*", SearchOption.TopDirectoryOnly))
                {
                    Sweep(d, "*", SearchOption.AllDirectories);
                    try { Directory.Delete(d, recursive: true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Program.Log("RenderQueue.CacheSweep", ex); }
        }
        return (files, bytes);
    }

    /// <summary>내장 시뮬레이션 — 프레임 틱마다 +<see cref="ProgressStep"/>%.</summary>
    private async Task SimulateAsync(BatchRenderJob job, CancellationToken ct)
    {
        lock (_gate) job.EngineKind = RenderEngineKind.Mock;
        for (var p = ProgressStep; p <= 100; p += ProgressStep)
        {
            await WaitIfPausedAsync(ct).ConfigureAwait(false);
            await Task.Delay(_frameDelay, ct).ConfigureAwait(false);
            lock (_gate) job.ProgressPercent = p;
            Raise();
        }
        // Mock 실물 보장 — 어댑터가 샘플 생성기를 제공하면 testsrc 5초 MP4(+앰비언트 후처리)를 디스크에 생성. 실패는 기존 빈 완료 유지.
        if (_engine is IMockRenderOutputProvider mock)
        {
            string? path = null;
            try { path = await mock.RenderMockAsync(job, ct).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException) { Program.Log("RenderQueue.MockOutput", ex); }
            ct.ThrowIfCancellationRequested();
            if (path is not null && HasLocalOutput(path)) lock (_gate) job.ResultPath = path;
        }
    }

    /// <summary>실물 엔진 실행 — 실패 결과·로컬 산출물 부재는 예외로 승격(Failed 격리).</summary>
    private async Task ExecuteOnEngineAsync(IRenderExecutionEngine engine, BatchRenderJob job, CancellationToken ct)
    {
        await WaitIfPausedAsync(ct).ConfigureAwait(false);
        lock (_gate) job.EngineKind = engine.EngineKind;
        Raise();

        var delays = TransientRetryDelays ?? TransientRetryPolicy.DefaultDelays;
        RenderExecutionResult? result;
        for (var attempt = 0; ; attempt++)
        {
            // ⏳ 일시 장애(429/502/503/504·타임아웃·순단) — 최대 2회 유한 지수 백오프 후 재실행. OOM·영구 오류·사용자 취소는 즉시 기존 경로.
            var canRetry = attempt < delays.Count;
            try { result = await engine.ExecuteAsync(job, new JobProgress(this, job), ct).ConfigureAwait(false); }
            catch (Exception ex) when (canRetry && TransientRetryPolicy.IsTransient(ex, ct) && !VideoEngineRenderExecutionEngine.IsCudaOom(ex.Message))
            {
                await TransientBackoffAsync(job, attempt, delays, ex.Message, ct).ConfigureAwait(false);
                continue;
            }
            ct.ThrowIfCancellationRequested();
            if (result is not null && result.Ok) break;
            if (canRetry && TransientRetryPolicy.IsTransientMessage(result?.Message) && !VideoEngineRenderExecutionEngine.IsCudaOom(result?.Message))
            {
                await TransientBackoffAsync(job, attempt, delays, result?.Message, ct).ConfigureAwait(false);
                continue;
            }
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(result?.Message) ? "렌더 엔진 실행 실패" : result.Message);
        }
        lock (_gate) { if (job.ErrorMessage?.StartsWith(TransientRetryPolicy.NoticePrefix, StringComparison.Ordinal) == true) job.ErrorMessage = null; }   // 재시도 성공 — 안내 문구 해제

        // 산출물 실존 가드 — 엔진이 경로를 비워 보내면 작업 OutputPath 로 재확인. 로컬 경로인데 부재/0바이트면 '유령 완료' 대신 Failed.
        var output = string.IsNullOrWhiteSpace(result.OutputPath) ? job.OutputPath : result.OutputPath;
        if (IsLocalPath(output) && !HasLocalOutput(output!))
            throw new FileNotFoundException("렌더 산출 파일 없음(디스크 미존재 또는 0바이트): " + output, output);
        if (IsRemoteOnlyOutput(output))   // 원격 URL 만 남은 완료 = 로컬 MP4 없음 → '렌더 완료' 허위 보고 대신 Failed
            throw new InvalidOperationException(RemoteOnlyOutputMessage);
        lock (_gate) { job.EngineKind = result.EngineKind; job.ResultPath = output; }
    }

    /// <summary>⏳ 일시 장애 재시도 간격 주입(테스트) — null 이면 <see cref="TransientRetryPolicy.DefaultDelays"/>(1.5s · 3.5s). 개수 = 최대 재시도 횟수.</summary>
    public IReadOnlyList<TimeSpan>? TransientRetryDelays { get; set; }

    /// <summary>재시도 안내 표시 + 취소 즉시 반응 대기(OCE 전파 → 워커가 Cancelled/Queued 처리).</summary>
    private async Task TransientBackoffAsync(BatchRenderJob job, int attempt, IReadOnlyList<TimeSpan> delays, string? cause, CancellationToken ct)
    {
        var notice = TransientRetryPolicy.Notice(attempt + 1, delays.Count);
        lock (_gate) job.ErrorMessage = notice;
        Raise();
        Program.Log("RenderQueue.TransientRetry", new InvalidOperationException(notice + " · " + cause));
        var d = delays[attempt];
        if (d > TimeSpan.Zero) await Task.Delay(d, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
    }

    /// <summary>로컬 산출물 실존 + 비어있지 않음.</summary>
    internal static bool HasLocalOutput(string path)
    {
        try { return File.Exists(path) && new FileInfo(path).Length > 0; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return false; }
    }

    /// <summary>
    /// CUDA OOM 가드 — 첫 실패(<see cref="BatchRenderJob.RetryCount"/>==0)이고 하향 해상도가 있으면 해상도 하향 · 재시도 1 증가 ·
    /// 메타 <see cref="MetaOomAutoDownscaled"/>="true" 기록 후 Queued 복귀(워커 루프가 즉시 재실행). 아니면 false(Failed 처리).
    /// </summary>
    private bool TryOomDownscaleRetry(BatchRenderJob job, string? message)
    {
        if (!VideoEngineRenderExecutionEngine.IsCudaOom(message)) return false;
        lock (_gate)
        {
            if (job.RetryCount != 0) return false;
            var lower = VideoEngineRenderExecutionEngine.DownscaleResolution(job.Resolution);
            if (lower is null) return false;
            var meta = new Dictionary<string, string>(StringComparer.Ordinal);
            if (job.Metadata is not null) foreach (var kv in job.Metadata) meta[kv.Key] = kv.Value;
            meta[MetaOomAutoDownscaled] = "true";
            job.Metadata = meta;
            job.Resolution = lower;
            job.RetryCount++;
            job.Status = BatchJobStatus.Queued;
            job.ProgressPercent = 0;
            job.ErrorMessage = OomRetryNotice;
        }
        return true;
    }

    // ── 🩺 렌더 후 자동 QC · 자가 치유(최대 1회) ──
    /// <summary>QC 자가 치유 재시도 수행 표시(작업당 1회 상한).</summary>
    public const string MetaQcSelfHealed = "QcSelfHealed";
    /// <summary>QC 진단 요약(재시도 사유 또는 최종 경고).</summary>
    public const string MetaQcDiagnosis = "QcDiagnosis";
    /// <summary>재시도 후에도 결함 — 최종 클립은 그대로 노출하고 경고만 기록.</summary>
    public const string MetaQcDegraded = "QcDegraded";
    public const string QcRetryNotice = "🩺 렌더 QC 결함 감지 — 안정화 파라미터로 1회 자동 재시도합니다";
    /// <summary>안정화 재시도 앵커(멱등 부착).</summary>
    public const string QcStabilizeAnchor = "steady continuous natural motion throughout, evenly exposed bright scene, clean intact frames";

    /// <summary>🧠 자기학습 메모리 — 설정 시 QC 결함을 회피 규칙으로 기록(null = 기록 생략).</summary>
    public PromptFlowStudio.Services.AI.PlutoVideoLearningMemoryService? LearningMemory { get; set; }

    /// <summary>QC 프로브 주입(테스트) — null 이면 <see cref="Stitcher"/> 의 ffmpeg QC(없으면 생략).</summary>
    public Func<string, CancellationToken, Task<RenderQualityReport>>? QualityProbe { get; set; }

    /// <summary>
    /// 완료 직후 QC — 로컬 산출물 · 비 Mock 엔진만. 심각 결함이면 학습 메모리에 진단 회피 규칙 기록 후,
    /// 첫 결함이면 프롬프트/네거티브 안정화 + Queued 복귀(true), 재시도 후에도 결함이면 <see cref="MetaQcDegraded"/> 경고만 남기고 최종 클립 노출(false).
    /// QC 자체 실패는 격리(false · 정상 완료 흐름).
    /// </summary>
    internal async Task<bool> TryQcSelfHealAsync(BatchRenderJob job, CancellationToken ct)
    {
        var path = job.ResultPath;
        if (!IsLocalPath(path) || string.Equals(job.EngineKind, RenderEngineKind.Mock, StringComparison.Ordinal)) return false;
        var probe = QualityProbe;
        var stitcher = _stitcher;
        if (probe is null && stitcher is null) return false;
        RenderQualityReport report;
        try { report = probe is not null ? await probe(path!, ct).ConfigureAwait(false) : await stitcher!.AnalyzeRenderQualityAsync(path, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is not OutOfMemoryException) { Program.Log("RenderQueue.Qc", ex); return false; }
        if (report is null || !report.Checked || !report.IsSevere) return false;

        try { LearningMemory?.RecordRenderQualityDefect(MultiDurationPlanner.MetaOf(job, MetaQcRawPrompt) ?? job.Prompt, report.SummaryKo); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { Program.Log("RenderQueue.QcLearn", ex); }

        lock (_gate)
        {
            var healedBefore = MultiDurationPlanner.MetaOf(job, MetaQcSelfHealed) == "true";
            if (healedBefore)
            {
                if (TryQcFallbackLocked(job)) return true;   // 🛡️ QC 반복 결함 → 보조 엔진 1회 재렌더(Queued 복귀)
                job.Metadata = MultiDurationPlanner.WithMeta(job.Metadata, MetaQcDegraded, report.SummaryKo);
                job.ErrorMessage = "⚠ 자동 재시도 후에도 QC 경고: " + report.SummaryKo;
                return false;
            }
            if (!HasPaidBudgetFor(job))
            {
                // 💰 상한 도달 — 재생성이 어차피 차단되므로 결함 클립을 버리고 Queued 로 되돌리지 않음(경고와 함께 클립 보존)
                job.Metadata = MultiDurationPlanner.WithMeta(job.Metadata, MetaQcDegraded, report.SummaryKo);
                job.ErrorMessage = QcBudgetSkippedPrefix + report.SummaryKo;
                return false;
            }
            var meta = MultiDurationPlanner.WithMeta(job.Metadata, MetaQcSelfHealed, "true");
            meta = MultiDurationPlanner.WithMeta(meta, MetaQcDiagnosis, report.SummaryKo);
            meta = MultiDurationPlanner.WithMeta(meta, MetaQcRawPrompt, MultiDurationPlanner.MetaOf(job, MetaQcRawPrompt) is { Length: > 0 } keepRaw ? keepRaw : job.Prompt);   // 🎲 수동 안정화 재시도의 원문 보존
            var neg = MultiDurationPlanner.MetaOf(job, VideoEngineRenderExecutionEngine.MetaNegativePrompt);
            meta = MultiDurationPlanner.WithMeta(meta, VideoEngineRenderExecutionEngine.MetaNegativePrompt, MergeQcNegative(neg));
            job.Metadata = meta;
            job.Prompt = StabilizeForRetry(job.Prompt);
            job.Status = BatchJobStatus.Queued;
            job.ProgressPercent = 0;
            job.ErrorMessage = QcRetryNotice + " (" + report.SummaryKo + ")";
        }
        Program.Log("RenderQueue.QcSelfHeal", new InvalidOperationException(report.SummaryKo));
        return true;
    }

    /// <summary>
    /// 🎯 자동 시각 앵커 — 고정된 컷 1 참조(사용자 이미지/핀 미리보기)가 없고 토글 ON · Gemini 키 설정 시, 원격 첫 프레임 이미지를 생성해
    /// <paramref name="saveDir"/> 에 저장하고 컷 1 I2V 시드 경로로 반환. 로컬 폴백 PNG · 키 없음 · 실패 · 저장 오류는 Path=null(T2V 진행 · throw 없음).
    /// 호출자 취소만 OCE 전파.
    /// </summary>
    public static async Task<AutoVisualAnchorResult> TryAutoVisualAnchorAsync(PromptFlowStudio.Services.AI.GeminiPromptService? gemini, string? prompt, string? size,
        string? existingCut1Ref, bool enabled, string saveDir, CancellationToken ct = default)
    {
        if (!string.IsNullOrWhiteSpace(existingCut1Ref)) return new AutoVisualAnchorResult(existingCut1Ref, false, "고정된 첫 프레임 사용");
        if (!enabled) return new AutoVisualAnchorResult(null, false, "자동 첫 프레임 시드 꺼짐");
        if (string.IsNullOrWhiteSpace(prompt)) return new AutoVisualAnchorResult(null, false, "프롬프트 없음");
        if (gemini is null || !gemini.HasApiKey) return new AutoVisualAnchorResult(null, false, "Gemini 키 미설정 — 자동 첫 프레임 시드 생략");
        PromptFlowStudio.Services.AI.FirstFrameImageResult r;
        try { r = await gemini.GenerateFirstFramePreviewAsync(prompt, size, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Program.Log("RenderQueue.AutoAnchor", ex);
            return new AutoVisualAnchorResult(null, false, "자동 첫 프레임 시드 실패 — 프롬프트만으로 생성");
        }
        if (!r.Ok || r.IsLocalFallback || r.Image is not { Length: > 0 } img) return new AutoVisualAnchorResult(null, false, r.Message);
        try
        {
            Directory.CreateDirectory(saveDir);
            var ext = r.MimeType.EndsWith("jpeg", StringComparison.OrdinalIgnoreCase) || r.MimeType.EndsWith("jpg", StringComparison.OrdinalIgnoreCase) ? ".jpg" : ".png";
            var path = Path.Combine(saveDir, "autoanchor_" + Guid.NewGuid().ToString("N") + ext);
            await File.WriteAllBytesAsync(path, img, ct).ConfigureAwait(false);
            return new AutoVisualAnchorResult(path, true, "🎯 자동 첫 프레임 시드를 컷 1 시작 프레임(I2V)으로 고정했습니다");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            Program.Log("RenderQueue.AutoAnchorSave", ex);
            return new AutoVisualAnchorResult(null, false, "자동 첫 프레임 저장 실패 — 프롬프트만으로 생성");
        }
    }

    /// <summary>QC 재시도 직전 원문 프롬프트(학습 키 일관성).</summary>
    public const string MetaQcRawPrompt = "QcRawPrompt";

    /// <summary>안정화 프롬프트 — 앵커 멱등 부착.</summary>
    public static string StabilizeForRetry(string? prompt)
    {
        var p = (prompt ?? "").Trim();
        if (p.Contains(QcStabilizeAnchor, StringComparison.OrdinalIgnoreCase)) return p;
        if (p.Length == 0) return QcStabilizeAnchor;
        return p.TrimEnd('.', ',', ' ') + ", " + QcStabilizeAnchor;
    }

    /// <summary>QC 회피 네거티브 병합(대소문자 무시 중복 제거).</summary>
    public static string MergeQcNegative(string? negative)
    {
        var sb = new System.Text.StringBuilder(negative?.Trim() ?? "");
        foreach (var t in PromptFlowStudio.Services.AI.PlutoVideoLearningMemoryService.QcAvoidNegative)
        {
            if (sb.ToString().Contains(t, StringComparison.OrdinalIgnoreCase)) continue;
            if (sb.Length > 0) sb.Append(", ");
            sb.Append(t);
        }
        return sb.ToString();
    }

    /// <summary>OOM 자동 다운스케일 재시도 메타 키.</summary>
    public const string MetaOomAutoDownscaled = "OomAutoDownscaled";
    /// <summary>OOM 자동 재시도 안내 문구.</summary>
    public const string OomRetryNotice = "GPU VRAM 부족으로 해상도를 자동 조정하여 재시도합니다";

    private static bool IsLocalPath(string? path)
        => !string.IsNullOrWhiteSpace(path) && !path.Contains("://", StringComparison.Ordinal) && Path.IsPathRooted(path);

    /// <summary>원격 결과 URL 만 있고 로컬 저장이 안 된 산출물 메시지(렌더링 대기열 · 작업실/스토리보드 배너 노출).</summary>
    public const string RemoteOnlyOutputMessage = "Wan 결과 저장 실패 — 결과 영상 URL 을 로컬 MP4 로 내려받지 못했습니다(출력 경로 미지정). 다시 제작하세요.";

    /// <summary>http(s) 결과 URL 만 남은 산출물인지(로컬 파일 아님).</summary>
    internal static bool IsRemoteOnlyOutput(string? path)
        => path is not null && (path.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || path.StartsWith("https://", StringComparison.OrdinalIgnoreCase));

    private static void ResetRunInfo(BatchRenderJob job)
    {
        job.EngineKind = null;
        job.ResultPath = null;
        job.ErrorMessage = null;
        job.UserCancelRequested = false;
        job.WasInterrupted = false;
        job.IsQuarantined = false;
        job.QuarantineReason = null;
        job.StartedAtUtc = null;
    }

    /// <summary>🧯 예외 → 격리 사유 분류(대소문자 무시 부분 일치 · 할당 최소화).</summary>
    internal static string ClassifyQuarantineReason(Exception ex)
    {
        var m = ex.Message ?? "";
        if (ex is System.Net.Http.HttpRequestException { StatusCode: System.Net.HttpStatusCode.TooManyRequests }
            || m.Contains("429", StringComparison.Ordinal) || m.Contains("rate limit", StringComparison.OrdinalIgnoreCase))
            return "API Rate Limit 429";
        if (ex is ArgumentException or FormatException || m.Contains("invalid", StringComparison.OrdinalIgnoreCase))
            return "Invalid Input";
        if (ex is TimeoutException || m.Contains("timeout", StringComparison.OrdinalIgnoreCase) || m.Contains("timed out", StringComparison.OrdinalIgnoreCase))
            return "Timeout";
        if (ex is System.Net.Http.HttpRequestException) return "Network Error";
        if (ex is IOException or UnauthorizedAccessException) return "I/O Error";
        return "Engine Error";
    }

    /// <summary>대기열 이동 대상(아직 디스패치 전) 판정.</summary>
    private static bool IsReorderable(BatchJobStatus s) => s is BatchJobStatus.Queued or BatchJobStatus.Pending;

    /// <inheritdoc/>
    public bool MoveJobUp(Guid jobId)
    {
        lock (_gate)
        {
            var i = IndexOf(jobId);
            if (i < 0 || !IsReorderable(Queue[i].Status)) return false;
            var j = i - 1;
            while (j >= 0 && !IsReorderable(Queue[j].Status)) j--;
            if (j < 0) return false;
            Queue.Move(i, j);
        }
        Raise();
        PersistCheckpoint();
        return true;
    }

    /// <inheritdoc/>
    public bool MoveJobDown(Guid jobId)
    {
        lock (_gate)
        {
            var i = IndexOf(jobId);
            if (i < 0 || !IsReorderable(Queue[i].Status)) return false;
            var j = i + 1;
            while (j < Queue.Count && !IsReorderable(Queue[j].Status)) j++;
            if (j >= Queue.Count) return false;
            Queue.Move(i, j);
        }
        Raise();
        PersistCheckpoint();
        return true;
    }

    /// <inheritdoc/>
    public bool MoveJobToTop(Guid jobId)
    {
        lock (_gate)
        {
            var i = IndexOf(jobId);
            if (i < 0 || !IsReorderable(Queue[i].Status)) return false;
            var first = 0;
            while (first < i && !IsReorderable(Queue[first].Status)) first++;
            if (first == i) return false;   // 이미 1순위
            Queue.Move(i, first);
        }
        Raise();
        PersistCheckpoint();
        return true;
    }

    /// <summary>엔진 진행률 → 작업 진행률(동기 반영 · 0~99 클램프, 100 은 완료 전이에서만).</summary>
    private sealed class JobProgress(RenderQueueService owner, BatchRenderJob job) : IProgress<int>
    {
        public void Report(int value)
        {
            var p = value < 0 ? 0 : value > 99 ? 99 : value;
            lock (owner._gate)
            {
                if (job.Status != BatchJobStatus.Processing) return;
                job.Heartbeat = unchecked(job.Heartbeat + 1);   // 💓 진행률 정체여도 엔진 생존 신호는 반영(로컬 CLI 장시간 렌더 오탐 차단)
                if (p > job.ProgressPercent) job.ProgressPercent = p;
            }
            owner.Raise();
        }
    }

    /// <summary>
    /// 완료 작업의 출력 미디어 옆에 <c>{이름}.meta.json</c> 기록 — <see cref="GalleryMediaService"/> 스키마(camelCase).
    /// 기록 실패는 격리(작업 상태는 Completed 유지).
    /// </summary>
    internal static void WriteRenderMeta(BatchRenderJob job, DateTimeOffset startedAt)
    {
        var mediaPath = !string.IsNullOrWhiteSpace(job.OutputPath) ? job.OutputPath
                      : IsLocalPath(job.ResultPath) ? job.ResultPath : null;
        if (mediaPath is null) return;
        try
        {
            var created = job.CompletedAt ?? DateTimeOffset.Now;
            var json = JsonSerializer.Serialize(new
            {
                title = Path.GetFileNameWithoutExtension(mediaPath),
                prompt = job.Prompt,
                seed = job.Seed,
                resolution = job.Resolution,
                createdAt = created,
                durationSec = job.DurationSec,
                renderDurationSec = (float)Math.Max(0, (created - startedAt).TotalSeconds),
                cutIndex = job.CutIndex,
                bgmBpm = job.BgmBpm,
                transitionBeatIndex = job.TransitionBeatIndex,
                transitionFx = job.TransitionFx,
                subjectAnchor = job.SubjectAnchor,
                referenceImagePath = job.ReferenceImagePath,
                metadata = job.Metadata,
                engine = job.EngineKind,
                isMock = string.Equals(job.EngineKind, RenderEngineKind.Mock, StringComparison.Ordinal),
            });
            File.WriteAllText(GalleryMediaService.MetaPathFor(mediaPath), json);
            // 최종 산출물(앰비언트 15s 등)이 별도 파일이면 동일 메타 복제 — 갤러리 Mock 태깅·복원 일관성
            if (IsLocalPath(job.ResultPath) && !string.Equals(Path.GetFullPath(job.ResultPath!), Path.GetFullPath(mediaPath), StringComparison.OrdinalIgnoreCase)
                && File.Exists(job.ResultPath))
                File.WriteAllText(GalleryMediaService.MetaPathFor(job.ResultPath!), json);
        }
        catch (Exception ex) { Program.Log("RenderQueue.Meta", ex); }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            // 🛑 정상 종료: 처리 중 작업을 즉시 Queued 로 복귀(워커 취소 경로와 동일 의미) — 비동기 워커가 기록하기 전에
            //    프로세스가 끝나도 재기동 시 '이전 세션에서 중단됨'(Failed) 오판 없이 Pending 으로 복원된다.
            if (_activeJob is { Status: BatchJobStatus.Processing } active) { active.Status = BatchJobStatus.Queued; active.ProgressPercent = 0; }
            foreach (var kv in _activeJobs)
                if (kv.Key.Status == BatchJobStatus.Processing) { kv.Key.Status = BatchJobStatus.Queued; kv.Key.ProgressPercent = 0; }   // ⚡ 병렬 작업 전부
        }
        PersistCheckpoint();   // 동기 플러시(실패 격리) — 취소 전 최종 스냅샷 확정
        try { _shutdown.Cancel(); } catch (ObjectDisposedException) { }
        _shutdown.Dispose();
        OnChange = null;
        OnDurationStitched = null;
    }

    private int _workerGeneration;
    private string? _lastWorkerError;

    /// <summary>워커 루프가 예기치 않게 종료된 마지막 원인(자가 복구 후에도 진단용 보존).</summary>
    public string? LastWorkerError { get { lock (_gate) return _lastWorkerError; } }

    /// <summary>백그라운드 워커 실행 중 여부.</summary>
    public bool IsWorkerRunning { get { lock (_gate) return _workerRunning; } }

    /// <summary>워커 자가 복구 지연(예외 종료 후 대기 작업이 남아 있으면 재기동) — 연속 크래시 시 CPU 폭주 방지.</summary>
    public TimeSpan WorkerRestartDelay { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>⚡ 대기 작업이 있는데 워커가 유휴면 즉시 기동(UI 「생성」 클릭 · 1.5초 폴링 정체 감지 시) — 기동했으면 true.</summary>
    public bool WakeWorker()
    {
        lock (_gate)
        {
            if (!_autoStart || _paused || _disposed || _workerRunning || !HasQueuedLocked()) return false;
        }
        return EnsureWorker();
    }

    private bool HasQueuedLocked()
    {
        for (var i = 0; i < Queue.Count; i++)
            if (Queue[i].Status == BatchJobStatus.Queued) return true;
        return false;
    }

    private bool EnsureWorker()
    {
        CancellationToken token;
        int gen;
        lock (_gate)
        {
            if (!_autoStart || _paused || _disposed || _workerRunning) return false;
            _workerRunning = true;
            gen = ++_workerGeneration;   // 세대 — 이전 워커의 finally 가 새 워커의 실행 플래그를 지우지 못하게(이중 워커 · 유휴 오판 차단)
            token = _shutdown.Token;
        }
        var telemetry = _telemetry;
        _ = Task.Run(async () =>
        {
            var crashed = false;
            try { telemetry?.Start(TelemetryInterval); } catch (Exception ex) { Program.Log("RenderQueue.Telemetry", ex); }
            try { await ProcessQueueAsync(token).ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                crashed = true;   // 예전엔 무음 삼킴 → 남은 컷이 Queued 로 영구 정체(「생성 눌러도 0/3」)
                lock (_gate)
                {
                    _lastWorkerError = ex.Message;
                    if (_activeJob is { Status: BatchJobStatus.Processing } stuck) { stuck.Status = BatchJobStatus.Queued; stuck.ProgressPercent = 0; }   // 처리 중 고착 → 재처리 대상
                    foreach (var kv in _activeJobs)
                        if (kv.Key.Status == BatchJobStatus.Processing) { kv.Key.Status = BatchJobStatus.Queued; kv.Key.ProgressPercent = 0; }
                    _activeJobs.Clear(); _activeJob = null; _activeCts = null;
                }
                Program.Log("RenderQueue.Worker", ex);
            }
            finally
            {
                bool current;
                lock (_gate)
                {
                    current = _workerGeneration == gen;
                    if (current) _workerRunning = false;
                }
                if (current) { try { telemetry?.Stop(); } catch (Exception ex) { Program.Log("RenderQueue.Telemetry", ex); } }
            }
            if (crashed) { Raise(); ScheduleWorkerRestart(token); }
        });
        return true;
    }

    /// <summary>🩹 워커 예외 종료 후 대기 작업이 남아 있으면 지연 재기동(종료 · 일시정지 · 폐기 시 무동작).</summary>
    private void ScheduleWorkerRestart(CancellationToken token)
    {
        if (token.IsCancellationRequested) return;
        _ = Task.Delay(WorkerRestartDelay, token).ContinueWith(t =>
        {
            if (t.IsCanceled) return;
            try { WakeWorker(); } catch (Exception ex) { Program.Log("RenderQueue.WorkerRestart", ex); }
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private Task WaitIfPausedAsync(CancellationToken ct)
    {
        Task wait;
        lock (_gate)
        {
            if (!_paused) return Task.CompletedTask;
            wait = _resume.Task;
        }
        return wait.WaitAsync(ct);
    }

    private int IndexOf(Guid jobId)
    {
        for (var i = 0; i < Queue.Count; i++)
            if (Queue[i].JobId == jobId) return i;
        return -1;
    }

    private void Raise()
    {
        try { OnChange?.Invoke(); } catch (Exception) { }
    }

    private static TaskCompletionSource NewResumeSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
