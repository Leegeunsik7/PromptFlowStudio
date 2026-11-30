using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using PromptFlowStudio.Services.Batch;
using PromptFlowStudio.Services.Render;

namespace PromptFlowStudio.ViewModels;

/// <summary>
/// [PromptFlowStudio] 렌더링 큐 화면 뷰모델 — <see cref="IRenderQueueService"/> 스냅샷 기반 요약 통계 · 활성 작업 · 큐 제어.
///   ▸ 서비스 OnChange 마다 <see cref="Refresh"/> 로 카운트 재계산 후 <see cref="Changed"/> 전파(워커 스레드 — Blazor 는 InvokeAsync 마샬링).
///   ▸ 진행률만 바뀐 통지는 <see cref="ProgressThrottle"/> 간격으로 스로틀(마지막 값은 트레일링 1회 보장) · 상태 전이(완료/실패/일시정지·활성 작업 교체)는 즉시.
///   ▸ <see cref="Version"/> 은 표시 데이터가 실제로 바뀐 경우에만 증가 — 페이지 ShouldRender 판정용.
/// </summary>
public sealed class RenderQueueViewModel : IDisposable
{
    /// <summary>진행률 전용 통지의 최소 전파 간격.</summary>
    public static readonly TimeSpan ProgressThrottle = TimeSpan.FromMilliseconds(100);

    private readonly IRenderQueueService _queue;
    private readonly TimeSpan _throttle;
    private readonly object _sync = new();
    private readonly System.Threading.Timer _trailing;
    private int _structSig;
    private int _dataSig;
    private long _lastEmit;          // Stopwatch 타임스탬프
    private bool _trailingArmed;
    private bool _disposed;
    private long _version;

    public RenderQueueViewModel(IRenderQueueService queue) : this(queue, ProgressThrottle) { }

    /// <param name="throttle">진행률 통지 스로틀 간격(≤0 이면 스로틀 없음).</param>
    internal RenderQueueViewModel(IRenderQueueService queue, TimeSpan throttle)
    {
        _queue = queue ?? throw new ArgumentNullException(nameof(queue));
        _throttle = throttle;
        _trailing = new System.Threading.Timer(OnTrailing);
        _queue.OnChange += OnQueueChanged;
        Refresh();
    }

    /// <summary>표시 데이터 변경 버전(카운트·상태·진행률 중 하나라도 바뀌면 증가).</summary>
    public long Version => Interlocked.Read(ref _version);

    public event Action? Changed;

    public IReadOnlyList<BatchRenderJob> Jobs { get; private set; } = Array.Empty<BatchRenderJob>();
    public BatchRenderJob? ActiveJob { get; private set; }
    public bool IsPaused { get; private set; }
    /// <summary>VRAM 위험 수준 자동 일시정지 상태(배너 표출).</summary>
    public bool IsVramPaused { get; private set; }
    /// <summary>디스크 잔여 5GB 미만 자동 일시정지 상태(배너 표출).</summary>
    public bool IsDiskPaused { get; private set; }
    public int TotalJobsCount { get; private set; }
    public int PendingCount { get; private set; }
    public int ProcessingCount { get; private set; }
    public int CompletedCount { get; private set; }
    public int FailedCount { get; private set; }
    /// <summary>활성 작업 실행 엔진(ComfyUI · Cloud · Mock) — 대기 중이면 null.</summary>
    public string? ActiveEngineKind { get; private set; }
    /// <summary>가장 최근(큐 후순위) 실패 작업의 원인 — 없으면 null.</summary>
    public string? LastErrorMessage { get; private set; }
    /// <summary>⏱️ 큐 ETA 라벨 — <c>⏱️ ETA: ~mm:ss (Est. HH:mm:ss KST)</c>(산출 불가 = null).</summary>
    public string? EtaLabel { get; private set; }
    private long _etaSecs = -1;

    private void UpdateEta()
    {
        TimeSpan? rem;
        DateTimeOffset? at;
        try { rem = _queue.EstimatedRemainingTime; at = _queue.EstimatedCompletionTime; }
        catch (Exception ex) { Program.Log("RenderQueueVm.Eta", ex); rem = null; at = null; }
        if (rem is not { } r || at is not { } a) { _etaSecs = -1; EtaLabel = null; return; }
        var secs = (long)Math.Ceiling(r.TotalSeconds);
        if (secs == _etaSecs && EtaLabel is not null) return;   // 초 단위 변화 시에만 문자열 재생성
        _etaSecs = secs;
        EtaLabel = PromptFlowStudio.Services.Render.RenderQueueService.FormatEta(r, a);
    }

    /// <summary>작업별 경과/남은 시간 기준 시계(UTC · 테스트 주입).</summary>
    public Func<DateTimeOffset> NowUtc { get; set; } = static () => DateTimeOffset.UtcNow;

    /// <summary>⏱️ 진행 중 작업 경과 라벨(<c>경과 m:ss</c>) — 비진행/시작 기록 없음 = null.</summary>
    public string? ElapsedLabel(BatchRenderJob? job)
        => RenderQueueService.JobElapsed(job, NowUtc()) is { } e ? RenderQueueService.FormatJobElapsed(e) : null;

    /// <summary>⏱️ 진행 중 작업 남은 시간 라벨(<c>남은 시간 약 N초</c>) — 산출 불가 = null. 서비스 예외 격리.</summary>
    public string? RemainingLabel(BatchRenderJob? job)
    {
        if (job is null || job.Status != BatchJobStatus.Processing) return null;
        double? baseline;
        try { baseline = _queue.BaselineSecondsPerJob; }
        catch (Exception ex) { Program.Log("RenderQueueVm.JobEta", ex); baseline = null; }
        return RenderQueueService.FormatJobRemaining(RenderQueueService.EstimateJobRemaining(job, NowUtc(), baseline));
    }

    /// <summary>🔁 재시도 배지(<c>재시도 N회</c>) — 사용자 재시도 없음 = null.</summary>
    public static string? RetryBadge(BatchRenderJob? job)
        => job is null ? null : RenderQueueService.FormatRetryBadge(job.UserRetryCount);

    /// <summary>1초 라이브 틱이 필요한지(진행 중 작업 존재 — 경과 타이머 갱신 대상).</summary>
    public bool NeedsLiveTick => ActiveJob is { Status: BatchJobStatus.Processing };

    public void TogglePause() { if (_queue.IsPaused) _queue.ResumeQueue(); else _queue.PauseQueue(); }
    public void ClearCompleted() => _queue.ClearCompleted();
    public void Cancel(Guid jobId) => _queue.CancelJob(jobId);
    public void Retry(Guid jobId) => _queue.RetryJob(jobId);
    /// <summary>🧹 완료/실패/취소 항목을 목록에서만 정리(산출 미디어 파일 보존) — 제거 개수.</summary>
    public int ClearFinished() => _queue.ClearFinished();
    /// <summary>♻️ 복원 대기 작업 수(배너 표시 조건).</summary>
    public int RecoverableCount { get; private set; }
    /// <summary>그중 렌더 도중 중단된 작업 수.</summary>
    public int InterruptedCount { get; private set; }
    public int ResumeInterrupted() => _queue.ResumeInterrupted();
    public int DismissInterrupted() => _queue.DismissInterrupted();
    /// <summary>정리 가능한 끝난 항목 수(완료 + 실패/취소).</summary>
    public int FinishedCount => CompletedCount + FailedCount;

    /// <summary>
    /// 🎲 새 시드 + 안정화 프롬프트 1클릭 재시도 — 실패·취소 작업 또는 QC 경고가 남은 완료 작업 대상. 재적재 시 true.
    /// 시드는 이전 시드에서 결정적으로 파생(같은 결함 시드 반복 방지).
    /// </summary>
    public bool RetryFresh(Guid jobId)
    {
        var job = Find(jobId);
        if (job is null || !CanRetryFresh(job)) return false;
        return _queue.RetryFresh(jobId, FreshSeed(job.Seed), stabilize: true);
    }

    /// <summary>🎲 재시도 버튼 노출 조건 — 실패/취소, 또는 QC 경고(<c>QcDegraded</c>)가 남은 완료 작업.</summary>
    public static bool CanRetryFresh(BatchRenderJob job)
        => job is not null && (job.Status is BatchJobStatus.Failed or BatchJobStatus.Cancelled
            || (job.Status == BatchJobStatus.Completed && IsQcWarned(job)));

    /// <summary>⚠ QC 경고 완료 작업(자동 재시도 후에도 결함) 여부.</summary>
    public static bool IsQcWarned(BatchRenderJob job)
        => job?.Metadata is { } m && m.TryGetValue(RenderQueueService.MetaQcDegraded, out var d) && !string.IsNullOrEmpty(d);

    /// <summary>새 시드 — 이전 시드에서 결정적 파생(양수 · 0 회피).</summary>
    public static long FreshSeed(long seed) => PromptFlowStudio.Services.Render.MultiCutContinuity.RegenSeed(seed, 1);

    private BatchRenderJob? Find(Guid jobId)
    {
        var jobs = Jobs;
        for (var i = 0; i < jobs.Count; i++) if (jobs[i].JobId == jobId) return jobs[i];
        return null;
    }
    public void MoveUp(Guid jobId) => _queue.MoveJobUp(jobId);
    public void MoveDown(Guid jobId) => _queue.MoveJobDown(jobId);
    public void MoveToTop(Guid jobId) => _queue.MoveJobToTop(jobId);

    public const string VramPauseNotice = "GPU 메모리가 위험 수준에 도달하여 렌더 큐를 일시 정지했습니다. 메모리가 확보되면 재개하십시오.";
    public const string DiskPauseNotice = "디스크 잔여 용량이 5GB 미만입니다. 저장 공간을 확보하거나 임시 캐시를 정리하십시오.";

    /// <summary>일시정지 배지 문구 — VRAM/디스크 자동 정지 사유 표기.</summary>
    public string PauseLabel => IsDiskPaused ? "일시정지 (Disk Full Warning)" : IsVramPaused ? "일시정지 (VRAM Warning)" : "일시정지";

    /// <summary>[🧹 임시 렌더 캐시 비우기] — 완료된 중간 조각 정리 후 결과 문구.</summary>
    public static string CleanRenderCache(string? mediaRoot)
    {
        var (files, bytes) = RenderQueueService.CleanRenderCache(mediaRoot);
        return files == 0 ? "정리할 임시 렌더 캐시가 없습니다."
            : "임시 렌더 캐시 " + files.ToString(System.Globalization.CultureInfo.InvariantCulture) + "개 정리 · "
              + (bytes / 1048576.0).ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + "MB 확보";
    }

    /// <summary>완료 작업 → 갤러리 딥링크(<c>gallery?focus=</c> 출력 경로) — 완료 전이거나 로컬 산출물이 없으면 null.</summary>
    public static string? GalleryLinkFor(BatchRenderJob job)
    {
        if (job is null || job.Status != BatchJobStatus.Completed) return null;
        var path = !string.IsNullOrWhiteSpace(job.OutputPath) ? job.OutputPath
                 : !string.IsNullOrWhiteSpace(job.ResultPath) && !job.ResultPath.Contains("://", StringComparison.Ordinal) ? job.ResultPath : null;
        return path is null ? null : "gallery?focus=" + Uri.EscapeDataString(path);
    }

    public void Refresh()
    {
        lock (_sync) RefreshCore(out _);
    }

    /// <param name="structural">진행률 외 상태(카운트·일시정지·활성 작업·오류)가 바뀌었는지.</param>
    private void RefreshCore(out bool structural)
    {
        var snap = _queue.Snapshot();
        int pending = 0, processing = 0, completed = 0, failed = 0;
        string? lastError = null;
        var progress = new HashCode();
        var order = new HashCode();   // 순서·상태·시드 — 0% 대기 작업 재정렬(▲▼⚡)·새 시드 재시도도 Version 증가(ShouldRender 누락 방지)
        for (var i = 0; i < snap.Length; i++)
        {
            progress.Add(snap[i].ProgressPercent);
            order.Add(snap[i].JobId);
            order.Add((int)snap[i].Status);
            order.Add(snap[i].Seed);
            order.Add(snap[i].UserRetryCount);   // ↺ 재시도 배지 갱신
            switch (snap[i].Status)
            {
                case BatchJobStatus.Pending or BatchJobStatus.Queued: pending++; break;
                case BatchJobStatus.Processing: processing++; break;
                case BatchJobStatus.Completed: completed++; break;
                default: failed++; break;   // Failed · Cancelled
            }
            if (snap[i].Status == BatchJobStatus.Failed && !string.IsNullOrEmpty(snap[i].ErrorMessage)) lastError = snap[i].ErrorMessage;
        }
        Jobs = snap;
        ActiveJob = _queue.ActiveJob;
        ActiveEngineKind = ActiveJob?.EngineKind;
        LastErrorMessage = lastError;
        IsPaused = _queue.IsPaused;
        IsVramPaused = _queue.IsVramPaused;
        IsDiskPaused = _queue.IsDiskPaused;
        RecoverableCount = _queue.RecoverableCount;
        InterruptedCount = _queue.InterruptedCount;
        TotalJobsCount = snap.Length;
        PendingCount = pending;
        ProcessingCount = processing;
        CompletedCount = completed;
        FailedCount = failed;
        UpdateEta();

        var sig = HashCode.Combine(snap.Length, pending, processing, completed, failed, IsPaused, IsVramPaused, HashCode.Combine(ActiveJob?.JobId, ActiveEngineKind, lastError, IsDiskPaused, order.ToHashCode(), RecoverableCount, InterruptedCount));
        var data = HashCode.Combine(sig, progress.ToHashCode());
        structural = sig != _structSig;
        _structSig = sig;
        if (data != _dataSig) { _dataSig = data; Interlocked.Increment(ref _version); }
    }

    public void Dispose()
    {
        _queue.OnChange -= OnQueueChanged;
        lock (_sync) { _disposed = true; _trailingArmed = false; }
        _trailing.Dispose();
    }

    private void OnQueueChanged()
    {
        lock (_sync)
        {
            if (_disposed) return;
            RefreshCore(out var structural);
            var now = Stopwatch.GetTimestamp();
            var elapsed = Stopwatch.GetElapsedTime(_lastEmit, now);
            if (!structural && _throttle > TimeSpan.Zero && elapsed < _throttle)
            {
                if (!_trailingArmed)
                {
                    _trailingArmed = true;
                    try { _trailing.Change(_throttle - elapsed, Timeout.InfiniteTimeSpan); } catch (ObjectDisposedException) { }
                }
                return;
            }
            _lastEmit = now;
            _trailingArmed = false;
        }
        Emit();
    }

    /// <summary>스로틀 구간 마지막 진행률을 반영하는 트레일링 통지(타이머 콜백 — 예외 격리).</summary>
    private void OnTrailing(object? state)
    {
        lock (_sync)
        {
            if (_disposed || !_trailingArmed) return;
            _trailingArmed = false;
            RefreshCore(out _);
            _lastEmit = Stopwatch.GetTimestamp();
        }
        Emit();
    }

    private void Emit()
    {
        try { Changed?.Invoke(); } catch (Exception) { }
    }
}
