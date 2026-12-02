using System;
using System.Threading;
using System.Threading.Tasks;
using PromptFlowStudio.Services.Media;
using PromptFlowStudio.Services.Render;

namespace PromptFlowStudio.Services.Wan;

/// <summary>워크스페이스에서 본 작업의 큰 단계(UI 배지·스텝 강조용). Rendering(원격 생성) 뒤 Downloading(로컬 자산화)이 온다.</summary>
public enum WanJobPhase { Idle, Submitting, Queued, Rendering, Downloading, Completed, Failed, Canceled }

/// <summary>
/// [PromptFlowStudio] 영상생성 '작업 상태'(관찰 가능 싱글턴) — 원격 생성(제출→폴링)과 로컬 자산화(스트리밍 다운로드)를
///   하나의 상태 머신으로 오케스트레이션하고 UI 에 노출한다. SessionState 와 동일 패턴(private set + <see cref="OnChange"/>).
///   흐름: Submitting → Queued → Rendering → <b>Downloading</b> → Completed(실패 시 Failed / 취소 시 Canceled).
///   ▸ 두 종류의 진행률을 흡수하려 <see cref="IProgress{T}"/> 를 2개 명시적 구현 —
///     <see cref="WanProgress"/>(원격 생성) 와 <see cref="double"/>(로컬 다운로드).
///   ▸ Graceful: 다운로드가 실패해도 작업은 Completed 로 두고 원격 URL(24h)로 재생 폴백한다(<see cref="IsLocal"/>=false).
///   ⚠ OnChange 는 백그라운드(폴링/다운로드) 스레드에서 올 수 있다 — 컴포넌트는 InvokeAsync(StateHasChanged)로 마샬링할 것.
///   ⚠ 단일 인터랙티브 컨텍스트(BlazorWebView · 단일 사용자)라 싱글턴이 자연스럽다.
/// </summary>
public sealed class WanJobState : IProgress<WanProgress>, IProgress<double>
{
    private readonly IWanApiService _wan;
    private readonly ILocalMediaService _media;
    private CancellationTokenSource? _cts;

    public WanJobState(IWanApiService wan, ILocalMediaService media, IWanConfigService config)
    {
        _wan = wan;
        _media = media;
        // 설정(API 키/BaseUrl) 변경을 UI 로 릴레이 — 저장 즉시 경고 배너가 사라지고 생성 버튼이 활성화된다.
        config.OnConfigChanged += RaiseChange;
    }

    /// <summary>상태 변경 브로드캐스트(구독: 컴포넌트 OnInitialized / 해지: Dispose).</summary>
    public event Action? OnChange;

    public bool Enabled => _wan.Enabled;
    public WanJobPhase Phase { get; private set; } = WanJobPhase.Idle;

    /// <summary>진행 중(제출/대기/렌더링/다운로드) 여부 — 입력·버튼 잠금 판단.</summary>
    public bool IsBusy => Phase is WanJobPhase.Submitting or WanJobPhase.Queued
        or WanJobPhase.Rendering or WanJobPhase.Downloading;

    public int Percent { get; private set; }
    public string StatusText { get; private set; } = "대기 중";
    public TimeSpan Elapsed { get; private set; }
    public string? TaskId { get; private set; }

    /// <summary>&lt;video src&gt; 에 바인딩할 재생 URL — 성공 시 로컬 가상호스트, 실패 시 원격 폴백.</summary>
    public string? VideoUrl { get; private set; }
    /// <summary>로컬 저장 절대경로(성공 시). 실패/폴백 시 null.</summary>
    public string? LocalPath { get; private set; }
    /// <summary>원격 원본 URL(24h) — 정보 표시·폴백용.</summary>
    public string? RemoteUrl { get; private set; }
    /// <summary>true=로컬 파일 재생, false=원격 폴백 재생.</summary>
    public bool IsLocal { get; private set; }
    public string? Error { get; private set; }
    public string? LastPrompt { get; private set; }

    /// <summary>
    /// 새 생성 작업 시작(진행 중이면 무시). 원격 생성 완료 후 자동으로 로컬 다운로드까지 진행한다.
    ///   호출부(컴포넌트)는 fire-and-forget(<c>_ = StartAsync(req)</c>)로 부르고 진행은 <see cref="OnChange"/>로 받는다.
    /// </summary>
    public Task StartAsync(WanVideoRequest request) => StartAsync(request, null);

    /// <summary>
    /// 사이드카 확장 메타(원문/보정본 · 모델 계열) 동반 시작 — 완료 시 <see cref="CompletedRenderMeta"/> 가 QC 결과를 합쳐 돌려준다.
    /// </summary>
    public async Task StartAsync(WanVideoRequest request, PromptFlowStudio.Services.Gallery.SingleRenderMeta? renderMeta)
    {
        if (IsBusy) return;
        ClearQc();
        ClearFallback();   // 🩺 새 작업 — 이전 작업의 QC 배지가 즉시 실패(키 없음) 경로에서도 남지 않도록 먼저 정리
        RenderMeta = renderMeta;
        // 🛡️ 엔진 우회 상태 — current=null 은 1차(Wan) · tried 는 루프 방지(엔진당 1회 · 홉 상한)
        IVideoGenerationEngine? current = null;
        var tried = new System.Collections.Generic.List<string>(4) { PrimaryEngineKey };
        if (!_wan.Enabled)
        {
            // 키 미구성 1차 — 자격 증명이 있는 보조 엔진이 있으면 우회, 없으면 기존 안내 그대로 실패
            if (TrySelectFallback(EngineFailureKind.Unavailable, tried) is { } fb0) current = fb0;
            else { Fail("Wan API 키가 구성되지 않았습니다 — 관리자 설정 › 영상(Wan) 에서 키를 등록하세요."); return; }
        }

        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;

        LastPrompt = request.Prompt;
        VideoUrl = null; LocalPath = null; RemoteUrl = null; IsLocal = false;
        Error = null; TaskId = null; Percent = 0; Elapsed = TimeSpan.Zero;
        SetPhase(WanJobPhase.Submitting, "생성 요청 제출 중…");

        try
        {
            var attempt = request;
            var pass = 0;
            var qcFallbackUsed = false;
            while (true)
            {
                // ── 1) 원격 생성(제출→폴링) · 진행은 IProgress<WanProgress>(this) 로 흡수 ──
                var engineKey = current?.Key ?? PrimaryEngineKey;
                ActiveEngineKey = engineKey;
                var genWatch = System.Diagnostics.Stopwatch.StartNew();
                var gen = await GenerateWithBackoffAsync(current, attempt, ct).ConfigureAwait(false);
                genWatch.Stop();
                if (gen.Status == WanTaskStatus.Canceled) { SetPhase(WanJobPhase.Canceled, "작업이 취소되었습니다."); return; }
                if (!gen.Ok || gen.VideoUrl is null)
                {
                    if (ct.IsCancellationRequested) { SetPhase(WanJobPhase.Canceled, "작업이 취소되었습니다."); return; }
                    var kind = EngineFallbackRouter.Classify(gen.Message);
                    RecordFailure(engineKey, kind);
                    if (EngineFallbackRouter.ShouldFallback(kind) && TrySelectFallback(kind, tried) is { } fb)
                    {
                        current = fb;
                        Percent = 0;
                        SetPhase(WanJobPhase.Submitting, FallbackNotice!);
                        continue;   // 같은 요청으로 보조 엔진 재시도(QC 패스 카운트 불변)
                    }
                    Fail(gen.Message); return;
                }

                TaskId = gen.TaskId;
                RemoteUrl = gen.VideoUrl;   // 원격(24h) 보관 — 다운로드 실패 시 폴백

                // ── 2) 로컬 자산화(스트리밍 다운로드) · 진행은 IProgress<double>(this) 로 흡수 ──
                Percent = 0;
                SetPhase(WanJobPhase.Downloading, "완성 영상 다운로드 중…");
                var jobId = gen.TaskId ?? Guid.NewGuid().ToString("N");
                var dl = await DownloadWithBackoffAsync(jobId, gen.VideoUrl, ct).ConfigureAwait(false);

                if (ct.IsCancellationRequested)
                {
                    SetPhase(WanJobPhase.Canceled, "작업이 취소되었습니다.");
                    return;
                }

                // ── 3) 완료 방송(로컬 확정 or 원격 폴백) ──
                if (dl.Ok && dl.LocalPath is not null)
                {
                    // 🩺 렌더 후 QC — Completed 방송 전(결함 클립에 메타·Foley·정합성 측정이 붙지 않도록) · 최대 1회 안정화 재시도
                    var report = await RunQcAsync(dl.LocalPath, ct).ConfigureAwait(false);
                    if (report is { Checked: true }) QcChecked = true;
                    if (report is { Checked: true, IsSevere: true })
                    {
                        RecordQcLearning(request.Prompt, report.SummaryKo);
                        QcDiagnosis = report.SummaryKo;
                        if (pass == 0 && !HasPaidBudget(engineKey))
                        {
                            // 💰 상한 도달 — 재생성은 어차피 차단되므로 결함 클립을 버리지 않고 경고와 함께 노출(우회도 시도하지 않음)
                            RecordSuccess(engineKey, genWatch.Elapsed, qcWarning: true);
                            QcDegraded = true;
                            QcBudgetSkipped = true;
                        }
                        else if (pass == 0)
                        {
                            RecordSuccess(engineKey, genWatch.Elapsed, qcWarning: true);
                            QcSelfHealed = true;
                            attempt = BuildQcRetryRequest(request);
                            Program.Log("WanJob.QcSelfHeal", new InvalidOperationException(report.SummaryKo));
                            Percent = 0;
                            pass++;
                            SetPhase(WanJobPhase.Submitting, PromptFlowStudio.Services.Render.RenderQueueService.QcRetryNotice + " (" + report.SummaryKo + ")");
                            continue;
                        }
                        else
                        {
                            // 🛡️ 안정화 재시도 후에도 결함 = QC 반복 결함 → 보조 엔진 1회 우회(작업당 1회 · 결함 클립은 노출하지 않음)
                            RecordFailure(engineKey, EngineFailureKind.RepeatQc);
                            if (!qcFallbackUsed && TrySelectFallback(EngineFailureKind.RepeatQc, tried) is { } qfb)
                            {
                                qcFallbackUsed = true;
                                current = qfb;
                                Percent = 0;
                                SetPhase(WanJobPhase.Submitting, FallbackNotice!);
                                continue;
                            }
                            QcDegraded = true;
                        }
                    }
                    else RecordSuccess(engineKey, genWatch.Elapsed);
                    LocalPath = dl.LocalPath;
                    VideoUrl  = dl.PlaybackUrl;   // 로컬 가상호스트 URL(디스크 직접 스트리밍)
                    IsLocal   = true;
                    Percent   = 100;
                    SetPhase(WanJobPhase.Completed, QcBudgetSkipped ? QcBudgetSkippedPrefix + QcDiagnosis
                        : QcDegraded ? QcDegradedPrefix + QcDiagnosis
                        : QcSelfHealed ? QcHealedPrefix + QcDiagnosis + ") · " + FormatBytes(dl.Bytes)
                        : $"완성! 로컬 저장됨 · {FormatBytes(dl.Bytes)}");
                }
                else
                {
                    // Graceful fallback — 다운로드 실패해도 작업은 완료(원격 URL로 재생 · 원격은 QC 생략)
                    RecordSuccess(engineKey, genWatch.Elapsed);
                    LocalPath = null;
                    VideoUrl  = dl.PlaybackUrl;   // = 원격 URL(폴백)
                    IsLocal   = false;
                    Percent   = 100;
                    SetPhase(WanJobPhase.Completed, "완성 · 원격 링크로 재생(로컬 저장 실패 — 링크 24시간 후 만료)");
                }
                return;
            }
        }
        catch (OperationCanceledException) { SetPhase(WanJobPhase.Canceled, "작업이 취소되었습니다."); }
        catch (Exception ex) { Fail("예상치 못한 오류: " + PromptFlowStudio.Services.Pluto.PlutoAutonomousActivityFeedService.Redact(ex.Message)); }
    }

    // ── 🩺 5초 단일 생성 렌더 후 QC · 자가 치유(최대 1회) — 큐 경로(RenderQueueService)와 같은 판정·안정화 규칙 ──
    /// <summary>재시도 후에도 결함 — 최종 클립은 그대로 노출하고 경고만.</summary>
    public const string QcDegradedPrefix = "⚠ 자동 재시도 후에도 QC 경고: ";
    /// <summary>1회 안정화 재시도로 치유 완료.</summary>
    public const string QcHealedPrefix = "🩺 QC 자가 치유 완료(1회 자동 재생성 · 원인: ";
    /// <summary>Wan 서버 프롬프트 상한(초과분은 서비스가 절단 — 안정화 앵커가 잘리지 않도록 원문 쪽을 줄인다).</summary>
    public const int MaxPromptChars = 800;

    /// <summary>💰 일일 유료 호출 상한 도달로 QC 재생성을 생략하고 결함 클립을 경고와 함께 노출.</summary>
    public const string QcBudgetSkippedPrefix = PromptFlowStudio.Services.Render.RenderQueueService.QcBudgetSkippedPrefix;
    /// <summary>이번 작업에서 상한 때문에 QC 재생성을 생략했는지.</summary>
    public bool QcBudgetSkipped { get; private set; }

    /// <summary>이번 작업에서 QC 자가 치유 재생성이 실행됐는지.</summary>
    public bool QcSelfHealed { get; private set; }
    /// <summary>재시도 후에도 QC 결함(최종 클립 노출 · 경고).</summary>
    public bool QcDegraded { get; private set; }
    /// <summary>QC 진단 요약(재시도 사유 또는 최종 경고) · 없으면 null.</summary>
    public string? QcDiagnosis { get; private set; }
    /// <summary>이번 작업에서 QC 가 실제 판정을 냈는지(생략/분석 실패 = false).</summary>
    public bool QcChecked { get; private set; }

    /// <summary>시작 시 전달된 사이드카 확장 메타(원문/보정본 · 모델 계열) · 없으면 null.</summary>
    public PromptFlowStudio.Services.Gallery.SingleRenderMeta? RenderMeta { get; private set; }

    /// <summary>
    /// 완료 클립용 사이드카 메타 — 시작 메타 + 이번 작업 QC 결과(QC 판정 · 자가 치유 · 경고 · 진단). 시작 메타가 없으면 null.
    /// </summary>
    public PromptFlowStudio.Services.Gallery.SingleRenderMeta? CompletedRenderMeta()
        => RenderMeta is { } m ? m with { QcChecked = QcChecked, QcSelfHealed = QcSelfHealed, QcDegraded = QcDegraded, QcDiagnosis = QcDiagnosis } : null;

    private void ClearQc()
    {
        QcSelfHealed = false; QcDegraded = false; QcDiagnosis = null; QcChecked = false; QcBudgetSkipped = false;
    }

    // ── 🛡️ 스마트 멀티 엔진 우회(할당량 · 서비스 불가 · QC 반복 결함) ──
    /// <summary>엔진 헬스 기록 · 우회 대상 선정기(null = 우회/기록 없음 — 기존 단일 엔진 동작).</summary>
    public EngineFallbackRouter? FallbackRouter { get; set; }
    /// <summary>우회 후보 엔진 목록(보통 <see cref="VideoEngineSelector.All"/>) · null = 우회 없음.</summary>
    public Func<System.Collections.Generic.IReadOnlyList<IVideoGenerationEngine>>? FallbackCandidates { get; set; }
    /// <summary>true 반환 시 우회 금지(Mock 렌더 모드 — 실제 엔진과 섞지 않음).</summary>
    public Func<bool>? SuppressFallback { get; set; }

    /// <summary>1차 엔진 키(Wan 서비스의 <see cref="IVideoGenerationEngine.Key"/> · 미구현 시 "Wan").</summary>
    public string PrimaryEngineKey => _wan is IVideoGenerationEngine e && !string.IsNullOrWhiteSpace(e.Key) ? e.Key : "Wan";
    /// <summary>현재/마지막 작업을 실제로 실행한 엔진 키.</summary>
    public string? ActiveEngineKey { get; private set; }
    /// <summary>이번 작업에서 보조 엔진으로 자동 전환됐는지(🛡️ 배지).</summary>
    public bool FallbackActivated { get; private set; }
    /// <summary>전환된 보조 엔진 표시 이름.</summary>
    public string? FallbackEngineName { get; private set; }
    /// <summary>전환 안내 문구(<see cref="EngineFallbackRouter.FallbackBadge"/> + 대상 + 사유).</summary>
    public string? FallbackNotice { get; private set; }

    private void ClearFallback()
    {
        FallbackActivated = false; FallbackEngineName = null; FallbackNotice = null; ActiveEngineKey = null;
    }

    /// <summary>보조 엔진 선정 + 상태 기록 — 라우터/후보 미설정 · 토글 OFF · Mock 모드 · 후보 없음(미구성/이미 시도/홉 상한) = null.</summary>
    private IVideoGenerationEngine? TrySelectFallback(EngineFailureKind reason, System.Collections.Generic.List<string> tried)
    {
        var router = FallbackRouter;
        var candidates = FallbackCandidates;
        if (router is null || candidates is null) return null;
        try
        {
            if (SuppressFallback?.Invoke() == true) return null;
            var pick = router.SelectFallback(candidates(), tried[^1], tried);
            if (pick is null) return null;
            tried.Add(pick.Key);
            FallbackActivated = true;
            FallbackEngineName = string.IsNullOrWhiteSpace(pick.DisplayName) ? pick.Key : pick.DisplayName;
            FallbackNotice = EngineFallbackRouter.BuildFallbackNotice(FallbackEngineName, reason);
            Program.Log("WanJob.EngineFallback", new InvalidOperationException(FallbackNotice));
            return pick;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { Program.Log("WanJob.EngineFallback", ex); return null; }
    }

    private bool TryReservePaidCall(string key, out string blockReason)
    {
        blockReason = "";
        try { return FallbackRouter?.TryReservePaidCall(key, out blockReason) ?? true; }
        catch (Exception ex) when (ex is not OutOfMemoryException) { Program.Log("WanJob.BudgetGuard", ex); blockReason = ""; return true; }
    }

    private bool HasPaidBudget(string key)
    {
        try { return FallbackRouter?.HasPaidBudget(key) ?? true; }
        catch (Exception ex) when (ex is not OutOfMemoryException) { Program.Log("WanJob.BudgetPeek", ex); return true; }
    }

    private void RecordSuccess(string key, TimeSpan latency, bool qcWarning = false)
    {
        try { FallbackRouter?.RecordSuccess(key, latency, qcWarning); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { Program.Log("WanJob.EngineHealth", ex); }
    }

    private void RecordFailure(string key, EngineFailureKind kind)
    {
        try { FallbackRouter?.RecordFailure(key, kind); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { Program.Log("WanJob.EngineHealth", ex); }
    }

    /// <summary>🧠 자기학습 메모리 — 설정 시 QC 결함을 회피 규칙으로 기록(null = 기록 생략).</summary>
    public PromptFlowStudio.Services.AI.PlutoVideoLearningMemoryService? LearningMemory { get; set; }
    /// <summary>ffmpeg QC 분석기(null = QC 생략 · ffmpeg 부재는 분석기가 Skipped 반환).</summary>
    public PromptFlowStudio.Services.Render.FFmpegVideoStitchService? Stitcher { get; set; }
    /// <summary>QC 프로브 주입(테스트) — 설정 시 <see cref="Stitcher"/> 보다 우선.</summary>
    public Func<string, CancellationToken, Task<PromptFlowStudio.Services.Render.RenderQualityReport>>? QualityProbe { get; set; }
    /// <summary>true 반환 시 QC 생략(Mock 렌더 모드 등).</summary>
    public Func<bool>? SkipQc { get; set; }

    /// <summary>QC 1회 실행 — 생략/실패는 null(정상 완료 흐름) · 호출자 취소만 OCE 전파.</summary>
    private async Task<PromptFlowStudio.Services.Render.RenderQualityReport?> RunQcAsync(string localPath, CancellationToken ct)
    {
        var probe = QualityProbe;
        var stitcher = Stitcher;
        if (probe is null && stitcher is null) return null;
        try
        {
            if (SkipQc?.Invoke() == true) return null;
            SetPhase(WanJobPhase.Downloading, "🩺 렌더 품질 검사 중…");
            return probe is not null ? await probe(localPath, ct).ConfigureAwait(false) : await stitcher!.AnalyzeRenderQualityAsync(localPath, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Program.Log("WanJob.Qc", ex);
            return null;
        }
    }

    private void RecordQcLearning(string rawPrompt, string diagnosis)
    {
        try { LearningMemory?.RecordRenderQualityDefect(rawPrompt, diagnosis); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { Program.Log("WanJob.QcLearn", ex); }
    }

    /// <summary>
    /// QC 안정화 재시도 요청 — 프롬프트 안정화 앵커(멱등 · 800자 상한 내 보존) + 회피 네거티브 병합. 이미지/시드/튜닝 등 나머지는 원 요청 그대로.
    /// </summary>
    public static WanVideoRequest BuildQcRetryRequest(WanVideoRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var anchor = PromptFlowStudio.Services.Render.RenderQueueService.QcStabilizeAnchor;
        var prompt = PromptFlowStudio.Services.Render.RenderQueueService.StabilizeForRetry(request.Prompt);
        if (prompt.Length > MaxPromptChars)
        {
            var keep = Math.Max(0, MaxPromptChars - anchor.Length - 2);
            var raw = (request.Prompt ?? "").Trim();
            prompt = PromptFlowStudio.Services.Render.RenderQueueService.StabilizeForRetry(raw.Length > keep ? raw[..keep] : raw);
        }
        return request with
        {
            Prompt = prompt,
            NegativePrompt = PromptFlowStudio.Services.Render.RenderQueueService.MergeQcNegative(request.NegativePrompt),
        };
    }

    // ── ⏳ 일시 장애 유한 백오프(최대 2회 · 1.5s → 3.5s · 취소 즉시 중단) ──
    /// <summary>재시도 간격 주입(테스트) — null 이면 <see cref="PromptFlowStudio.Services.Render.TransientRetryPolicy.DefaultDelays"/>.</summary>
    public System.Collections.Generic.IReadOnlyList<TimeSpan>? TransientRetryDelays { get; set; }

    /// <summary>
    /// 원격 생성 — 429/502/503/504·타임아웃·순단이면 재제출. 단, 서버 태스크가 이미 발번되어 아직 진행 중일 수 있는 경우
    /// (TaskId 있음 + 서버 종료 상태 아님)는 중복 과금 방지를 위해 재제출하지 않는다.
    /// </summary>
    private async Task<WanGenerationResult> GenerateWithBackoffAsync(IVideoGenerationEngine? engine, WanVideoRequest request, CancellationToken ct)
    {
        var delays = TransientRetryDelays ?? PromptFlowStudio.Services.Render.TransientRetryPolicy.DefaultDelays;
        var budgetKey = engine?.Key ?? PrimaryEngineKey;
        for (var i = 0; ; i++)
        {
            // 💰 일일 유료 호출 상한 — 제출(백오프 재제출 · QC 재생성 · 우회 홉 포함) 직전마다 1건 예약 · 차단은 비일시 실패(우회 · 재시도 없음)
            if (!TryReservePaidCall(budgetKey, out var budgetBlock))
                return new WanGenerationResult(false, WanTaskStatus.Failed, null, budgetBlock, null, TimeSpan.Zero);
            WanGenerationResult gen;
            try { gen = engine is null ? await _wan.GenerateAsync(request, this, ct).ConfigureAwait(false) : await engine.GenerateAsync(request, this, ct).ConfigureAwait(false); }
            catch (Exception ex) when (i < delays.Count && PromptFlowStudio.Services.Render.TransientRetryPolicy.IsTransient(ex, ct))
            {
                await TransientWaitAsync(WanJobPhase.Submitting, i, delays, ct).ConfigureAwait(false);
                continue;
            }
            var safeToResubmit = gen.TaskId is null || gen.Status == WanTaskStatus.Failed;
            if (!gen.Ok && gen.Status != WanTaskStatus.Canceled && safeToResubmit && i < delays.Count
                && !ct.IsCancellationRequested && PromptFlowStudio.Services.Render.TransientRetryPolicy.IsTransientMessage(gen.Message))
            {
                await TransientWaitAsync(WanJobPhase.Submitting, i, delays, ct).ConfigureAwait(false);
                continue;
            }
            return gen;
        }
    }

    /// <summary>로컬 자산화 — 일시 장애 메시지면 재다운로드(멱등 · 부분파일은 서비스가 정리).</summary>
    private async Task<PromptFlowStudio.Services.Media.LocalMediaResult> DownloadWithBackoffAsync(string jobId, string url, CancellationToken ct)
    {
        var delays = TransientRetryDelays ?? PromptFlowStudio.Services.Render.TransientRetryPolicy.DefaultDelays;
        for (var i = 0; ; i++)
        {
            var dl = await _media.DownloadAsync(jobId, url, this, ct).ConfigureAwait(false);
            if (dl.Ok || ct.IsCancellationRequested || i >= delays.Count
                || !PromptFlowStudio.Services.Render.TransientRetryPolicy.IsTransientMessage(dl.Message)) return dl;
            await TransientWaitAsync(WanJobPhase.Downloading, i, delays, ct).ConfigureAwait(false);
            Percent = 0;
        }
    }

    private async Task TransientWaitAsync(WanJobPhase phase, int attempt, System.Collections.Generic.IReadOnlyList<TimeSpan> delays, CancellationToken ct)
    {
        SetPhase(phase, PromptFlowStudio.Services.Render.TransientRetryPolicy.Notice(attempt + 1, delays.Count));
        var d = delays[attempt];
        if (d > TimeSpan.Zero) await Task.Delay(d, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
    }

    /// <summary>구독자 예외 격리 — 백그라운드 스레드에서 UI 구독자가 던져도 작업 상태 머신·fire-and-forget Task 가 무너지지 않게.</summary>
    private void RaiseChange()
    {
        try { OnChange?.Invoke(); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { Program.Log("WanJob.OnChange", ex); }
    }

    /// <summary>진행 중 작업 취소(폴링·다운로드 중단). 원격 서버 태스크 자체는 계속될 수 있다.</summary>
    public void Cancel() => _cts?.Cancel();

    /// <summary>완료/실패 후 초기 화면으로(진행 중이면 무시).</summary>
    public void Reset()
    {
        if (IsBusy) return;
        Phase = WanJobPhase.Idle; Percent = 0; StatusText = "대기 중";
        VideoUrl = null; LocalPath = null; RemoteUrl = null; IsLocal = false;
        Error = null; TaskId = null; Elapsed = TimeSpan.Zero;
        ClearFallback();
        ClearQc();   // 🩺 초기 화면 복귀 시 이전 클립의 'QC 자가 치유됨/경고' 배지 잔존 방지
        RenderMeta = null;
        RaiseChange();
    }

    // ── IProgress<WanProgress> — 원격 생성(제출/폴링) 진행 보고 ──
    void IProgress<WanProgress>.Report(WanProgress p)
    {
        Percent = p.Percent;
        StatusText = p.Phase;
        Elapsed = p.Elapsed;
        if (p.TaskId is not null) TaskId = p.TaskId;
        Phase = p.Status switch
        {
            WanTaskStatus.Pending  => WanJobPhase.Queued,
            WanTaskStatus.Running  => WanJobPhase.Rendering,
            WanTaskStatus.Failed   => WanJobPhase.Failed,
            WanTaskStatus.Canceled => WanJobPhase.Canceled,
            _                      => Phase,   // Succeeded 는 StartAsync 가 Downloading 으로 이어받음 · Unknown 유지
        };
        RaiseChange();
    }

    // ── IProgress<double> — 로컬 다운로드 진행 보고(0–100 · Downloading 단계에서만) ──
    void IProgress<double>.Report(double pct)
    {
        Percent = (int)Math.Clamp(pct, 0, 100);
        StatusText = $"완성 영상 다운로드 중… {Percent}%";
        RaiseChange();
    }

    private void SetPhase(WanJobPhase phase, string text)
    {
        Phase = phase; StatusText = text;
        RaiseChange();
    }

    private void Fail(string message)
    {
        Error = message; Phase = WanJobPhase.Failed; StatusText = message;
        RaiseChange();
    }

    /// <summary>바이트를 사람이 읽는 단위로(B/KB/MB/GB).</summary>
    private static string FormatBytes(long bytes)
    {
        string[] u = { "B", "KB", "MB", "GB" };
        double b = bytes; int i = 0;
        while (b >= 1024 && i < u.Length - 1) { b /= 1024; i++; }
        return $"{b:0.#} {u[i]}";
    }
}
