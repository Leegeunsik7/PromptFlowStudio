using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using PromptFlowStudio.Services.Batch;
using PromptFlowStudio.Services.Commercial;
using PromptFlowStudio.Services.Wan;

namespace PromptFlowStudio.Services.Render;

/// <summary>
/// [PromptFlowStudio] <see cref="VideoEngineSelector"/> 활성 엔진(ComfyUI 로컬 · Wan/멀티 엔진 루터 클라우드)으로 렌더 작업 실행.
///   ▸ 선택기 미등록(모바일·테스트) 또는 활성 엔진 비활성(키/실행파일 미구성)이면 <see cref="IsAvailable"/>=false → 큐 시뮬레이션 폴백.
///   ▸ 로컬 엔진 산출물은 <see cref="BatchRenderJob.OutputPath"/> 지정 시 그 경로로 복사(갤러리 메타 동반 기록).
///   ▸ 커머셜 후처리: 메타에 로고/디스클레이머가 있으면 추론 직후 ffmpeg 번인 → 합성본을 최종 산출물로 확정(<see cref="CommercialBrandService.MetaOverlayApplied"/>).
///   ▸ 취소 전파: 큐 CTS 취소 → 엔진 ct(로컬 CLI 는 <see cref="PromptFlowStudio.Services.Engines.ProcessRunner"/> 프로세스 트리 종료)
///     + ComfyUI 서버 <c>POST /interrupt</c>(GPU 즉시 해제 · 2초 타임아웃 · 실패 격리).
/// </summary>
public sealed class VideoEngineRenderExecutionEngine : IRenderExecutionEngine, IMockRenderOutputProvider
{
    private static readonly TimeSpan InterruptTimeout = TimeSpan.FromSeconds(2);
    private static readonly HttpClient s_http = new() { Timeout = InterruptTimeout };

    private readonly VideoEngineSelector? _selector;
    private readonly FFmpegVideoStitchService? _post;
    private readonly Func<string, CancellationToken, Task> _interrupt;

    public VideoEngineRenderExecutionEngine(VideoEngineSelector? selector) : this(selector, new FFmpegVideoStitchService(), null) { }

    /// <param name="post">커머셜 번인 후처리기(null = 생략).</param>
    /// <param name="interrupt">취소 시 엔진 중단 신호(엔진 종류 · 타임아웃 토큰). null 이면 ComfyUI <c>/interrupt</c>.</param>
    public VideoEngineRenderExecutionEngine(VideoEngineSelector? selector, FFmpegVideoStitchService? post, Func<string, CancellationToken, Task>? interrupt)
        : this(selector, post, interrupt, null) { }

    /// <param name="checkpoints">컷 체크포인트(null = 무동작 — 레거시 직접 생성 호환).</param>
    public VideoEngineRenderExecutionEngine(VideoEngineSelector? selector, FFmpegVideoStitchService? post, Func<string, CancellationToken, Task>? interrupt, ICutRenderCheckpointService? checkpoints)
    {
        _selector = selector;
        _post = post;
        _interrupt = interrupt ?? DefaultInterruptAsync;
        _checkpoints = checkpoints ?? NullCutRenderCheckpointService.Instance;
    }

    private readonly ICutRenderCheckpointService _checkpoints;

    /// <summary>
    /// ⚡ 프로바이더 회로 차단기 — 작업 단위 일시 실패 3회 연속 → 냉각 동안 호출 생략(null = 미사용).
    /// 엔진 인스턴스(= 앱 수명 싱글턴)별 상태.
    /// </summary>
    public ProviderCircuitBreaker? CircuitBreaker { get; init; } = new();

    /// <summary>
    /// 💰 일일 유료 호출 상한 가드(null = 무제한 · 기존 동작). 클라우드 엔진의 실제 프로바이더 제출 직전(컷 재시도 시도마다) 1건 예약 —
    /// 체크포인트 재사용 · 회로 차단 · 로컬(ComfyUI) · Mock 은 카운트하지 않는다.
    /// </summary>
    public EngineFallbackRouter? BudgetGuard { get; init; }

    /// <summary>⚡ 예외 필터용 관측 — 일시 예외만 회로에 실패로 기록하고 항상 false(예외 흐름 불변).</summary>
    private static bool ObserveBreakerFault(ProviderCircuitBreaker? breaker, string provider, Exception ex, CancellationToken ct)
    {
        if (breaker is null) return false;
        if (CutRetryPolicy.IsTransientException(ex, ct)) breaker.RecordTransientFailure(provider, ex.Message);
        else breaker.RecordReachable(provider);
        return false;
    }

    /// <summary>컷 재시도 백오프 지연(테스트 주입용 · null = Task.Delay).</summary>
    public Func<TimeSpan, CancellationToken, Task>? RetryDelay { get; init; }

    /// <summary>작업 메타 — 컷 체크포인트 재사용 알림.</summary>
    public const string MetaCheckpointNotice = "checkpoint.notice";

    /// <summary>UI 배지 라벨 — 컷 체크포인트 재사용.</summary>
    public const string CheckpointBadgeLabel = "♻️ 체크포인트 컷 재사용";

    /// <summary>작업 메타의 체크포인트 재사용 알림(없거나 빈 값 → null).</summary>
    public static string? CheckpointNoticeOf(BatchRenderJob job)
        => job is not null && MultiDurationPlanner.MetaOf(job, MetaCheckpointNotice) is { Length: > 0 } n ? n : null;

    /// <summary>
    /// 추적 작업 집합의 체크포인트 재사용 요약 — 재사용 컷 0개 → null, 1개 → 해당 알림 원문,
    ///   2개 이상 → <c>♻️ 체크포인트 컷 재사용 N컷 (컷 #a, #b)</c>(완료 시 1회 · 핫패스 아님).
    /// </summary>
    public static string? SummarizeCheckpointReuse(IReadOnlyList<BatchRenderJob> jobs, IReadOnlyCollection<Guid>? filter = null)
    {
        if (jobs is null) return null;
        string? first = null;
        List<int>? cuts = null;
        var count = 0;
        for (var i = 0; i < jobs.Count; i++)
        {
            var j = jobs[i];
            if (filter is not null && !Contains(filter, j.JobId)) continue;
            if (CheckpointNoticeOf(j) is not { } n) continue;
            count++;
            first ??= n;
            if (j.CutIndex is { } c) (cuts ??= new List<int>(4)).Add(c);
        }
        if (count == 0) return null;
        if (count == 1 || cuts is null) return first;
        cuts.Sort();
        var sb = new System.Text.StringBuilder(CheckpointBadgeLabel.Length + 24);
        sb.Append(CheckpointBadgeLabel).Append(' ').Append(count.ToString(CultureInfo.InvariantCulture)).Append("컷 (");
        for (var i = 0; i < cuts.Count; i++)
        {
            if (i > 0) sb.Append(", ");
            sb.Append('#').Append(cuts[i].ToString(CultureInfo.InvariantCulture));
        }
        return sb.Append(')').ToString();

        static bool Contains(IReadOnlyCollection<Guid> set, Guid id)
        {
            foreach (var g in set) if (g == id) return true;
            return false;
        }
    }

    /// <summary>컷 체크포인트 재사용 메시지(컷 번호).</summary>
    public static string CheckpointReuseMessage(int cutIndex)
        => "♻️ 체크포인트 컷 재사용 (컷 #" + cutIndex.ToString(CultureInfo.InvariantCulture) + ")";

    /// <summary>멀티 컷/시리즈 컷 키 — 시드·네거티브·참조 이미지를 프롬프트 정규화 입력에 결합(변형 오재사용 방지).</summary>
    internal string ComputeCutKey(BatchRenderJob job, string provider)
    {
        var neg = MultiDurationPlanner.MetaOf(job, MetaNegativePrompt);
        var composite = job.Prompt + "\u001Fseed=" + job.Seed.ToString(CultureInfo.InvariantCulture)
                        + "\u001Fneg=" + neg + "\u001Fref=" + ResolveReferenceImage(job.ReferenceImagePath);
        return _checkpoints.ComputeCutKey(composite, job.CutIndex ?? 0, (int)MathF.Round(job.DurationSec), job.Resolution ?? "", provider);
    }

    /// <summary>true 반환 시 실물 엔진을 비활성으로 보고해 큐가 시뮬레이션(Mock)으로 처리 — [환경설정] 기본 렌더 모드 Mock.</summary>
    public Func<bool>? ForceSimulation { get; init; }

    /// <summary>ComfyUI 베이스 URL 공급자(호출 시점 평가 → [환경설정] 저장 즉시 반영). null 이면 <c>PFS_COMFY_URL</c> → 127.0.0.1:8188.</summary>
    public Func<string>? ComfyBaseUrl { get; init; }

    /// <summary>
    /// [환경설정] 렌더 모드 공급자(ComfyUI/Cloud/Mock · 디스패치 시점마다 평가). ComfyUI → 로컬 엔진, Cloud → 비-ComfyUI 활성 엔진(DashScope/Wan).
    /// null 이면 선택기 활성 엔진 그대로.
    /// </summary>
    public Func<string>? RenderMode { get; init; }

    /// <summary>원격 산출물 다운로더(URL · 로컬 경로 · ct). null 이면 내장 HTTP(타임아웃·지수 백오프 3회).</summary>
    public Func<string, string, CancellationToken, Task>? Downloader { get; init; }

    /// <summary>Mock 샘플 MP4 생성용 ffmpeg 경로 공급자 — null 이면 Mock 샘플 생성 비활성(기존 빈 완료).</summary>
    public Func<string?>? MockFfmpeg { get; init; }

    /// <summary>Mock 샘플 ffmpeg 실행기(테스트 주입). null 이면 <see cref="ProcessRunner"/>.</summary>
    public FfmpegRunner? MockRunner { get; init; }

    /// <summary>Cloud(DashScope) 오류 접두 — 작업실 인라인 오류 식별용.</summary>
    public const string CloudErrorPrefix = "☁️ DashScope 오류: ";

    /// <summary>
    /// 실행 가능 — 활성 엔진 구성됨, 또는 [환경설정] 렌더 모드가 명시적 Cloud(엔진 미구성이어도 true → <see cref="ExecuteAsync"/> 가 명시 오류로 Failed 처리,
    /// 큐가 Mock 컬러바로 조용히 폴백하지 않게 함).
    /// </summary>
    public bool IsAvailable => !(ForceSimulation?.Invoke() ?? false) && (TryGetActive() is { Enabled: true } || IsExplicitCloud() || BlockSilentMock);

    public string EngineKind
    {
        get
        {
            var engine = TryGetActive();
            if (engine is { Enabled: true }) return KindOf(engine);
            if (IsExplicitCloud()) return RenderEngineKind.Cloud;
            return BlockSilentMock && engine is null ? RenderEngineKind.ComfyUi : KindOf(engine);
        }
    }

    /// <summary>
    /// true → [환경설정] 명시 Mock 이 아니면 실물 엔진 부재 시에도 큐가 Mock(컬러바/링 셰이더)로 조용히 대체하지 않고
    /// <see cref="ExecuteAsync"/> 가 <see cref="NoEngineMessage"/> 로 Failed 처리(데스크톱 결선). false = 기존 시뮬레이션 폴백(모바일·테스트 기본).
    /// </summary>
    public bool BlockSilentMock { get; init; }

    /// <summary>로컬 ComfyUI 온라인 여부(헬스 체크 스냅샷 · null = 미점검/알 수 없음). false + Cloud 키 구성 → Cloud Wan 2.1 자동 전환.</summary>
    public Func<bool?>? ComfyOnline { get; init; }

    /// <summary>헬스 체크 스냅샷 시각(null = 미점검 · 공급자 미설정 = 스냅샷 항상 최신 간주).</summary>
    public Func<DateTimeOffset?>? ComfyCheckedAt { get; init; }

    /// <summary>ComfyUI 고속 도달성 프로브(베이스 URL · ct → 온라인). null 이면 내장 HTTP <c>GET /system_stats</c>.</summary>
    public Func<string, CancellationToken, Task<bool>>? ComfyProbe { get; init; }

    /// <summary>시계(테스트 주입) — null 이면 <see cref="DateTimeOffset.UtcNow"/>.</summary>
    public Func<DateTimeOffset>? Clock { get; init; }

    /// <summary>첫 클릭 고속 프로브 타임아웃.</summary>
    public static readonly TimeSpan FastProbeTimeout = TimeSpan.FromMilliseconds(400);

    /// <summary>도달성 결과 유효 기간 — 이보다 오래된 헬스/프로브 결과는 재프로브.</summary>
    public static readonly TimeSpan ReachabilityFreshness = TimeSpan.FromSeconds(15);

    private readonly object _probeGate = new();
    private DateTimeOffset _probeAt = DateTimeOffset.MinValue;
    private bool _probeOnline;

    /// <summary>고속 프로브 실행 횟수(진단·테스트).</summary>
    public int FastProbeCount { get { lock (_probeGate) return _probeCount; } }
    private int _probeCount;

    private DateTimeOffset Now() => Clock?.Invoke() ?? DateTimeOffset.UtcNow;

    /// <summary>헬스 스냅샷이 신선(&lt;15s)하면 그 값, 아니면 최근 고속 프로브, 둘 다 없으면 오래된 스냅샷(또는 null).</summary>
    internal bool? EffectiveComfyOnline()
    {
        bool? health;
        try { health = ComfyOnline?.Invoke(); } catch (Exception ex) { Program.Log("RenderExec.ComfyOnline", ex); health = null; }
        var now = Now();
        if (health is not null && IsHealthFresh(now)) return health;
        lock (_probeGate) if (_probeAt != DateTimeOffset.MinValue && now - _probeAt < ReachabilityFreshness) return _probeOnline;
        return health;
    }

    private bool IsHealthFresh(DateTimeOffset now)
    {
        if (ComfyCheckedAt is null) return true;
        DateTimeOffset? at;
        try { at = ComfyCheckedAt(); } catch (Exception ex) { Program.Log("RenderExec.ComfyCheckedAt", ex); return false; }
        return at is { } t && now - t < ReachabilityFreshness;
    }

    /// <summary>
    /// ComfyUI 모드 + 로컬 엔진 구성 + DashScope(비-ComfyUI) 엔진 구성 상태에서 최근(&lt;15s) 도달성 결과가 없으면
    /// 400ms 고속 프로브 → 오프라인이면 <see cref="ResolveActive"/> 가 첫 클릭에 Cloud Wan 2.1 로 자동 전환. 실패/예외 = 오프라인.
    /// </summary>
    internal async Task EnsureFastProbeAsync(CancellationToken ct)
    {
        if (_selector is null || _selector.All.Count == 0) return;
        string? mode;
        try { mode = RenderMode?.Invoke(); } catch (Exception) { return; }
        if (string.IsNullOrWhiteSpace(mode)
            || !string.Equals(PromptFlowStudio.Services.Configuration.AppSettingsManager.NormalizeMode(mode), RenderEngineKind.ComfyUi, StringComparison.OrdinalIgnoreCase)) return;
        var all = _selector.All;
        bool comfyEnabled = false, cloudEnabled = false;
        for (var i = 0; i < all.Count; i++)
        {
            if (all[i] is ComfyUiVideoEngine) comfyEnabled |= all[i].Enabled;
            else cloudEnabled |= all[i].Enabled;
        }
        if (!comfyEnabled || !cloudEnabled) return;   // 로컬 미구성은 기존 경로로 즉시 전환 · Cloud 키 없으면 프로브 불요
        bool? health;
        try { health = ComfyOnline?.Invoke(); } catch (Exception) { health = null; }
        var now = Now();
        if (health is not null && IsHealthFresh(now)) return;
        lock (_probeGate) if (_probeAt != DateTimeOffset.MinValue && now - _probeAt < ReachabilityFreshness) return;

        var baseUrl = ComfyBaseUrl?.Invoke() is { Length: > 0 } cfg ? cfg.TrimEnd('/')
            : Environment.GetEnvironmentVariable("PFS_COMFY_URL") is { Length: > 0 } u ? u.TrimEnd('/') : "http://127.0.0.1:8188";
        bool online;
        using (var cts = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            cts.CancelAfter(FastProbeTimeout);
            try { online = await (ComfyProbe ?? DefaultProbeAsync)(baseUrl, cts.Token).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested) { online = false; }
        }
        lock (_probeGate) { _probeOnline = online; _probeAt = Now(); _probeCount++; }
    }

    private static async Task<bool> DefaultProbeAsync(string baseUrl, CancellationToken ct)
    {
        try
        {
            using var res = await s_http.GetAsync(baseUrl + "/system_stats", HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            return res.IsSuccessStatusCode;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException or InvalidOperationException or UriFormatException) { return false; }
    }

    /// <summary>로컬/Cloud 엔진 모두 사용 불가 — 작업실 배너 문구(Mock 대체 생성 안 함).</summary>
    public const string NoEngineMessage = "⚠️ AI 영상 엔진 미연결: [AI 엔진설정]에서 DashScope API 키를 저장하고 Cloud 모드를 선택해 주세요.";

    /// <summary>엔진 메타 — 자동 전환 안내(작업실 인라인 ℹ 노출).</summary>
    public const string MetaEngineNotice = "engine.notice";

    /// <summary>ComfyUI 모드 + 로컬 미구성/오프라인 → Cloud 자동 전환 안내.</summary>
    public const string AutoCloudNotice = "☁️ 로컬 ComfyUI 오프라인/미구성 → 저장된 DashScope 키로 Cloud Wan 2.1 자동 전환";

    /// <summary>Cloud 엔진 미구성 시 오류 본문(작업실 배너 노출).</summary>
    public const string CloudNotConfiguredMessage = "[인증 실패] Cloud(DashScope Wan 2.1) 엔진이 비활성입니다 — API 키 미구성/소진. [환경설정]에서 DashScope 키를 확인하세요 (Mock 대체 생성 안 함)";

    /// <summary>[환경설정] 렌더 모드가 Cloud 로 명시됐는지(공급자 미설정/예외 = false).</summary>
    internal bool IsExplicitCloud()
    {
        string? mode;
        try { mode = RenderMode?.Invoke(); } catch (Exception ex) { Program.Log("RenderExec.Mode", ex); return false; }
        return !string.IsNullOrWhiteSpace(mode)
               && string.Equals(PromptFlowStudio.Services.Configuration.AppSettingsManager.NormalizeMode(mode), RenderEngineKind.Cloud, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>☕ 렌더 중 Windows 절전/화면 끄기 방지(<see cref="RenderWakeLockService"/>) — null 이면 미적용(테스트·모바일 기본).</summary>
    public RenderWakeLockService? WakeLock { get; init; }

    public async Task<RenderExecutionResult> ExecuteAsync(BatchRenderJob job, IProgress<int> progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(job);
        // ☕ 단일 컷·3컷 배치 모두 — 실행 중 절전 진입 차단, 완료·취소·예외 시 using 해제(동시 컷은 참조 카운트)
        using var wake = WakeLock?.Acquire();
        return await ExecuteCoreAsync(job, progress, ct).ConfigureAwait(false);
    }

    private async Task<RenderExecutionResult> ExecuteCoreAsync(BatchRenderJob job, IProgress<int> progress, CancellationToken ct)
    {
        await EnsureFastProbeAsync(ct).ConfigureAwait(false);   // ⚡ 첫 클릭 400ms 프로브 → 오프라인이면 즉시 Cloud
        var engine = ResolveForJob(job, out var autoCloud);
        var kind = KindOf(engine);
        if (engine is not null && !string.IsNullOrWhiteSpace(engine.Key))
            job.Metadata = MultiDurationPlanner.WithMeta(job.Metadata, MetaEngineKey, engine.Key);   // 🛡️ 헬스 기록 · 우회 루프 방지 기준 키
        if (engine is not { Enabled: true })
            return IsExplicitCloud()
                ? new RenderExecutionResult(false, RenderEngineKind.Cloud, null, CloudErrorPrefix + CloudNotConfiguredMessage)
                : BlockSilentMock
                    ? new RenderExecutionResult(false, engine is null ? RenderEngineKind.ComfyUi : kind, null, NoEngineMessage)
                    : new RenderExecutionResult(false, kind, null, "렌더 엔진 미설정");
        if (autoCloud) job.Metadata = MultiDurationPlanner.WithMeta(job.Metadata, MetaEngineNotice, AutoCloudNotice);

        // ♻️ 멀티 컷/시리즈 컷 — 유효 체크포인트(24h · MP4 무결성) 적중 시 프로바이더 호출 없이 즉시 재사용
        var isCut = job.CutIndex is > 0;
        string? cutKey = null;
        if (isCut)
        {
            try { cutKey = ComputeCutKey(job, string.IsNullOrWhiteSpace(engine.Key) ? kind : engine.Key); }
            catch (Exception ex) { Program.Log("RenderExec.CutKey", ex); }
            if (cutKey is not null && !string.IsNullOrWhiteSpace(job.OutputPath) && Path.IsPathRooted(job.OutputPath)
                && TryReuseCheckpoint(cutKey, job.OutputPath) is { } reused)
            {
                var note = CheckpointReuseMessage(job.CutIndex!.Value);
                job.Metadata = MultiDurationPlanner.WithMeta(job.Metadata, MetaCheckpointNotice, note);
                progress?.Report(100);
                reused = await ApplyCommercialOverlayAsync(job, reused, ct).ConfigureAwait(false);
                return new RenderExecutionResult(true, kind, reused, note);
            }
        }

        // ⚡ 프로바이더 회로 차단 — 연속 일시 장애 중이면 호출 자체를 생략(체크포인트 적중은 위에서 이미 반환)
        // 🧯 요청 구성은 회로 허가 '이전'에 — 허가 뒤에 던지면 반개방 탐침 슬롯이 결과 보고 없이 새어 회로가 반개방에 갇힌다
        var request = BuildRequest(job);
        var breaker = CircuitBreaker;
        var provider = string.IsNullOrWhiteSpace(engine.Key) ? kind : engine.Key;
        if (breaker is not null && !breaker.TryAcquire(provider, out var retryAfter))
            return new RenderExecutionResult(false, kind, null, ProviderCircuitBreaker.BuildOpenMessage(provider, retryAfter));

        // 💰 일일 유료 호출 상한 — 회로 허가 '이후' 예약(회로 차단으로 호출하지 않은 건은 미카운트) · 차단 시 탐침 슬롯 반납
        var budget = string.Equals(kind, RenderEngineKind.Cloud, StringComparison.Ordinal) ? BudgetGuard : null;
        if (budget is not null && !budget.TryReservePaidCall(provider, out var budgetBlock))
        {
            breaker?.RecordAbandoned(provider);
            return new RenderExecutionResult(false, kind, null, budgetBlock);
        }

        // ☁️ 클라우드 발번 즉시 저널링(task_id 첫 보고 1회) — 단절·재시작 복구용
        var journal = string.Equals(kind, RenderEngineKind.Cloud, StringComparison.Ordinal) ? Journal : null;
        JournalingRelay? jrelay = null;
        WanGenerationResult r;
        try
        {
            using (ct.Register(static s => { var (self, k) = ((VideoEngineRenderExecutionEngine, string))s!; self.FireInterrupt(k); }, (this, kind)))
            {
                if (isCut)
                {
                    // 🔁 컷 단위 유한 백오프 재시도(1.5s → 3.5s) — 일시 장애만, 인증/검증 오류는 즉시 실패
                    r = await CutRetryPolicy.ExecuteAsync(
                        (attempt, c) =>
                        {
                            // 💰 컷 재시도도 각각 유료 제출 — 시도마다 예약(상한 도달 시 비일시 실패로 즉시 종료)
                            if (attempt > 0 && budget is not null && !budget.TryReservePaidCall(provider, out var retryBlock))
                                return Task.FromResult(new WanGenerationResult(false, WanTaskStatus.Failed, null, retryBlock, null, TimeSpan.Zero));
                            if (attempt > 0 && jrelay?.TaskId is { } prev) journal?.Remove(prev);   // 실패 시도 저널 회수 → 새 발번
                            jrelay = journal is null ? null : new JournalingRelay(progress, journal, job, kind);
                            IProgress<WanProgress>? rl = jrelay is not null ? jrelay : progress is null ? null : new WanProgressRelay(progress);
                            return engine.GenerateAsync(request, rl, c);
                        },
                        static res => !res.Ok && CutRetryPolicy.IsTransientMessage(res.Message),
                        ct, RetryDelay,
                        (n, why) => Program.Log("RenderExec.CutRetry", new InvalidOperationException("컷 #" + job.CutIndex!.Value.ToString(CultureInfo.InvariantCulture) + " 재시도 " + n.ToString(CultureInfo.InvariantCulture) + " — " + why))).ConfigureAwait(false);
                }
                else
                {
                    jrelay = journal is null ? null : new JournalingRelay(progress, journal, job, kind);
                    IProgress<WanProgress>? relay = jrelay is not null ? jrelay : progress is null ? null : new WanProgressRelay(progress);
                    r = await engine.GenerateAsync(request, relay, ct).ConfigureAwait(false);
                }
            }
            ct.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException)
        {
            // 사용자 [취소] → UserCanceled(자동 회수 제외) · 종료/단절 → Interrupted(재시작 시 복구)
            journal?.MarkStatus(jrelay?.TaskId, job.UserCancelRequested ? TaskJournalService.StatusUserCanceled : TaskJournalService.StatusInterrupted);
            breaker?.RecordAbandoned(provider);   // ⚡ 취소 = 판정 보류(탐침 슬롯 반납)
            throw;
        }
        catch (Exception ex) when (ObserveBreakerFault(breaker, provider, ex, ct)) { throw; }   // 필터는 항상 false — 기록만 하고 기존 전파 유지
        if (breaker is not null)
        {
            if (r.Ok) breaker.RecordSuccess(provider);
            else if (r.Status == WanTaskStatus.Canceled || EngineFallbackRouter.IsBudgetBlockMessage(r.Message)) breaker.RecordAbandoned(provider);   // 💰 상한 차단 = 판정 보류
            else if (CutRetryPolicy.IsTransientMessage(r.Message)) breaker.RecordTransientFailure(provider, r.Message);
            else breaker.RecordReachable(provider);
        }
        var journalTaskId = jrelay?.TaskId ?? r.TaskId;
        if (journal is not null && !string.IsNullOrWhiteSpace(r.TaskId) && jrelay?.TaskId is null)
            journal.Record(TaskJournalService.EntryFor(job, r.TaskId!, kind, DateTimeOffset.UtcNow));
        if (!r.Ok || string.IsNullOrWhiteSpace(r.VideoUrl))
        {
            if (r.Status is WanTaskStatus.Failed or WanTaskStatus.Canceled) journal?.Remove(journalTaskId);   // 원격 종료 실패 — 복구 대상 아님
            return new RenderExecutionResult(false, kind, null, DescribeFailure(kind, r.Message, r.TaskId));
        }
        // 🧹 스토리보드 마지막 컷 성공 → 60초 유휴 대기 없이 즉시 ComfyUI /free(유휴 타이머는 비상 폴백 유지)
        if (engine is ComfyUiVideoEngine comfyEngine && ShouldReleaseVramAfter(job))
        {
            try { comfyEngine.Vram.ReleaseNow(); }
            catch (Exception ex) { Program.Log("RenderExec.VramRelease", ex); }
        }

        var output = r.VideoUrl;
        if (IsRemote(output) && !string.IsNullOrWhiteSpace(job.OutputPath) && Path.IsPathRooted(job.OutputPath))
        {
            // 클라우드 결과 URL → 작업 OutputPath 로 실물 다운로드(앰비언트·합본·플레이어가 로컬 파일 필요)
            try
            {
                var dir = Path.GetDirectoryName(job.OutputPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                await (Downloader ?? DefaultDownloadAsync)(output, job.OutputPath, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                Program.Log("RenderExec.Download", ex);
                return new RenderExecutionResult(false, kind, null, CloudErrorPrefix + "결과 영상 다운로드 실패 — " + ex.Message);
            }
            ct.ThrowIfCancellationRequested();
            if (!RenderQueueService.HasLocalOutput(job.OutputPath))
                return new RenderExecutionResult(false, kind, null, CloudErrorPrefix + "결과 영상 다운로드 실패 — 파일이 비어 있습니다");
            output = job.OutputPath;
        }
        if (!string.IsNullOrWhiteSpace(job.OutputPath) && Path.IsPathRooted(output) && File.Exists(output)
            && !string.Equals(Path.GetFullPath(output), Path.GetFullPath(job.OutputPath), StringComparison.OrdinalIgnoreCase))
        {
            var dir = Path.GetDirectoryName(job.OutputPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.Copy(output, job.OutputPath, overwrite: true);
            output = job.OutputPath;
        }
        if (cutKey is not null) SaveCutCheckpoint(cutKey, output);   // 💾 컷 성공 즉시 저장 — 후속 컷 실패에도 보존
        output = await ApplyCommercialOverlayAsync(job, output, ct).ConfigureAwait(false);
        output = await ApplyAmbientLoopAsync(job, output, ct, cloud: string.Equals(kind, RenderEngineKind.Cloud, StringComparison.Ordinal)).ConfigureAwait(false);
        journal?.Remove(journalTaskId);   // 로컬 저장 완료 → 저널 안전 제거
        return new RenderExecutionResult(true, kind, output, r.Message);
    }

    /// <summary>스토리보드 그룹의 마지막 컷(CutIndex ≥ 그룹 컷 수) — 직렬 로컬 컷 루프 종료 판정.</summary>
    public static bool IsFinalCut(BatchRenderJob job)
        => job is not null && job.CutIndex is int i && i > 0 && i >= MultiDurationPlanner.ShotCountOf(job);

    /// <summary>
    /// 사용자 '이 컷만 재생성'/재시도로 재적재된 단건 컷 — 뒤따르는 연속 컷이 없으므로 마지막 컷으로 간주.
    /// (<see cref="BatchRenderJob.UserRetryCount"/> 또는 재생성 누적 메타가 있으면 true)
    /// </summary>
    public static bool IsSingleCutRerender(BatchRenderJob job)
        => job is not null && (job.UserRetryCount > 0 || MultiDurationPlanner.MetaOf(job, MultiCutContinuity.MetaRegenCount) is { Length: > 0 });

    /// <summary>🧹 컷 성공 직후 즉시 VRAM 해제 대상 — 스토리보드 마지막 컷 또는 단건 재렌더 완료.</summary>
    public static bool ShouldReleaseVramAfter(BatchRenderJob job) => IsFinalCut(job) || IsSingleCutRerender(job);

    /// <summary>체크포인트 적중 → 작업 OutputPath 로 복사 후 경로 반환, 미스/실패 null.</summary>
    private string? TryReuseCheckpoint(string cutKey, string outputPath)
    {
        try
        {
            if (!_checkpoints.TryGetValidCheckpoint(cutKey, out var cached)) return null;
            if (!string.Equals(Path.GetFullPath(cached), Path.GetFullPath(outputPath), StringComparison.OrdinalIgnoreCase))
            {
                var dir = Path.GetDirectoryName(outputPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.Copy(cached, outputPath, overwrite: true);
                // 🩹 복사본 재검증 — 복사 도중 잘린 산출물이 합본에 들어가지 않게(실패 → 미스 처리 · 새로 생성)
                if (!PromptFlowStudio.Services.Export.ExportMediaIntegrityGuard.TryValidateMp4(outputPath, out var copyError))
                {
                    Program.Log("RenderExec.CheckpointReuse", new InvalidOperationException(copyError));
                    try { File.Delete(outputPath); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                    return null;
                }
            }
            return outputPath;
        }
        catch (Exception ex) { Program.Log("RenderExec.CheckpointReuse", ex); return null; }
    }

    /// <summary>컷 산출물 체크포인트 저장(로컬 MP4만 · 예외 격리 — 렌더 결과에 영향 없음).</summary>
    private void SaveCutCheckpoint(string cutKey, string? output)
    {
        if (string.IsNullOrWhiteSpace(output) || IsRemote(output) || !Path.IsPathRooted(output) || !File.Exists(output)) return;
        try { _checkpoints.SaveCheckpoint(cutKey, output); }
        catch (Exception ex) { Program.Log("RenderExec.CheckpointSave", ex); }
    }

    /// <summary>☁️ 클라우드 태스크 복구 저널(null = 미사용).</summary>
    public TaskJournalService? Journal { get; init; }

    /// <summary>
    /// 커머셜 번인 후처리 — 대상 메타 · 로컬 산출물일 때만. 성공 시 합성본(<c>{이름}_branded.mp4</c>)을 원본 자리로 교체해 경로 유지,
    /// ffmpeg 부재/실패는 원본 유지(Graceful). 결과는 작업 메타 <see cref="CommercialBrandService.MetaOverlayApplied"/> 로 갱신.
    /// </summary>
    internal async Task<string> ApplyCommercialOverlayAsync(BatchRenderJob job, string output, CancellationToken ct)
    {
        if (_post is null || !CommercialBrandService.TryGetOverlayRequest(job.Metadata, out var logo, out var disclaimer, out var placement)) return output;
        if (!Path.IsPathRooted(output) || !File.Exists(output)) return output;

        var branded = Path.Combine(Path.GetDirectoryName(output) ?? "", Path.GetFileNameWithoutExtension(output) + "_branded.mp4");
        var res = await _post.BurnInOverlayAsync(output, logo, disclaimer, placement, branded, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        var state = res.Ok ? "burned" : res.IsVirtual ? "virtual" : "failed";
        if (res.Ok && res.OutputPath is not null)
        {
            try { File.Move(res.OutputPath, output, overwrite: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Program.Log("RenderExec.Overlay", ex); output = res.OutputPath; }
        }
        else if (!res.IsVirtual) Program.Log("RenderExec.Overlay", new InvalidOperationException(res.Message));

        var meta = new Dictionary<string, string>(StringComparer.Ordinal);
        if (job.Metadata is not null) foreach (var kv in job.Metadata) meta[kv.Key] = kv.Value;
        meta[CommercialBrandService.MetaOverlayApplied] = state;
        job.Metadata = meta;
        return output;
    }

    /// <summary>앰비언트 슬로우 루프 후처리기(null = 생략) — 기본 ctor 는 ffmpeg 실물.</summary>
    public AmbientLoopService? Ambient { get; init; } = new();

    /// <summary>앰비언트 메타 — 핑퐁 루프 사용("true").</summary>
    public const string MetaAmbientPingPong = "ambient.pingpong";
    /// <summary>앰비언트 메타 — 후처리 결과(applied · virtual · failed).</summary>
    public const string MetaAmbientApplied = "ambient.applied";
    /// <summary>앰비언트 메타 — 루프 모드(<see cref="LoopMode"/> 이름 · 미지정 = 정방향 크로스페이드). 핑퐁 메타가 우선.</summary>
    public const string MetaAmbientLoopMode = "ambient.loopmode";
    /// <summary>앰비언트 메타 — 대체 보존 사유(<see cref="AmbientLoopService.FallbackNotice"/> 포함). 성공 시 미기록.</summary>
    public const string MetaAmbientNotice = "ambient.notice";

    /// <summary>
    /// <see cref="VideoDurationMode.Sec15_AmbientSlow"/> 후처리 — 로컬 5초 산출물을 <c>{project}_ambient15s.mp4</c> 무음 15초 루프로 변환해 최종 산출물로 확정.
    /// ffmpeg 부재/실패는 원본 5초 유지(Graceful). 결과는 메타 <see cref="MetaAmbientApplied"/>.
    /// <paramref name="cloud"/>=true(Wan 2.1 5초 클립): 핑퐁 체크 시 1.5배 슬로우 정 7.5s→역 7.5s 무이음새(<see cref="LoopMode.TriplePingPong"/>), 해제 시 0.75s 크로스디졸브(<see cref="LoopMode.TripleCrossfade"/>).
    /// </summary>
    internal async Task<string> ApplyAmbientLoopAsync(BatchRenderJob job, string output, CancellationToken ct, bool cloud = false)
    {
        var ambient = Ambient;
        if (ambient is null || !job.IsAmbientLoop || !Path.IsPathRooted(output) || !File.Exists(output)) return output;
        var project = MultiDurationPlanner.MetaOf(job, MultiDurationPlanner.MetaProject);
        var target = MultiDurationPlanner.BuildOutputPath(Path.GetDirectoryName(output) ?? "", project, VideoDurationMode.Sec15_AmbientSlow);
        var pingPong = string.Equals(MultiDurationPlanner.MetaOf(job, MetaAmbientPingPong), "true", StringComparison.OrdinalIgnoreCase);
        var mode = cloud ? (pingPong ? LoopMode.TriplePingPong : LoopMode.TripleCrossfade)
                 : pingPong ? LoopMode.PingPong : AmbientLoopService.ParseLoopMode(MultiDurationPlanner.MetaOf(job, MetaAmbientLoopMode));
        var res = await ambient.RenderAsync(output, target, mode, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        var state = res.Ok ? "applied" : res.IsVirtual ? "virtual" : "failed";
        if (!res.Ok && !res.IsVirtual) Program.Log("RenderExec.Ambient", new InvalidOperationException(res.Message));
        job.Metadata = MultiDurationPlanner.WithMeta(job.Metadata, MetaAmbientApplied, state);
        if (!res.Ok) job.Metadata = MultiDurationPlanner.WithMeta(job.Metadata, MetaAmbientNotice, res.Message);
        // 성공본 또는 대체 보존 원본 — 실존 확인 후 채택, 아니면 원본 5초 유지(유실 금지)
        if (res.OutputPath is not { } p || !File.Exists(p)) return output;
        if (res.Ok) DiscardIntermediate(output, p);   // 단일 산출물 — 갤러리 중복(wo_<ts>.mp4 + _ambient15s.mp4) 방지
        return p;
    }

    /// <summary>
    /// 앰비언트 성공 후 원본 5초 중간 산출물 삭제 — 최종본이 실존·비어있지 않고 경로가 다를 때만(체크포인트는 별도 캐시 사본이라 무영향).
    /// 삭제 실패는 격리(최종본 확정을 막지 않음).
    /// </summary>
    internal static bool DiscardIntermediate(string intermediate, string final)
    {
        try
        {
            if (string.Equals(Path.GetFullPath(intermediate), Path.GetFullPath(final), StringComparison.OrdinalIgnoreCase)) return false;
            if (!File.Exists(intermediate) || new FileInfo(final).Length <= 0) return false;
            File.Delete(intermediate);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            Program.Log("RenderExec.AmbientCleanup", ex);
            return false;
        }
    }

    /// <summary>취소 콜백 — 중단 신호 fire-and-forget(예외 격리 · 콜백 스레드 비차단).</summary>
    private void FireInterrupt(string kind)
    {
        _ = Task.Run(async () =>
        {
            using var cts = new CancellationTokenSource(InterruptTimeout);
            try { await _interrupt(kind, cts.Token).ConfigureAwait(false); }
            catch (Exception ex) { Program.Log("RenderExec.Interrupt", ex); }
        });
    }

    /// <summary>ComfyUI 서버 실행 중 프롬프트 중단(<see cref="ComfyBaseUrl"/> → <c>PFS_COMFY_URL</c> · 기본 127.0.0.1:8188). 서버 미기동은 무시.</summary>
    private async Task DefaultInterruptAsync(string kind, CancellationToken ct)
    {
        if (!string.Equals(kind, RenderEngineKind.ComfyUi, StringComparison.Ordinal)) return;
        var baseUrl = ComfyBaseUrl?.Invoke() is { Length: > 0 } cfg ? cfg.TrimEnd('/')
            : Environment.GetEnvironmentVariable("PFS_COMFY_URL") is { Length: > 0 } u ? u.TrimEnd('/') : "http://127.0.0.1:8188";
        await InterruptAndClearComfyQueueAsync(s_http, baseUrl, ct).ConfigureAwait(false);
    }

    /// <summary>ComfyUI 대기열 비우기 페이로드 — 대기(pending) 항목 전부 삭제(실행 중 항목은 /interrupt 가 담당).</summary>
    public const string ComfyQueueClearJson = "{\"clear\":true}";

    /// <summary>
    /// 🧹 취소 · 정체 중단 시 ComfyUI 정리(best-effort) — <c>POST /interrupt</c>(실행 중 GPU 즉시 해제) → <c>POST /queue {"clear":true}</c>(잔류 대기 항목 삭제)
    ///   → <c>POST /free</c>(연속 컷 동안 유지한 모델 VRAM 언로드).
    /// 각 요청은 독립 격리 — 하나가 실패해도 다음을 시도, 서버 미기동 · 타임아웃은 무시. 다음 제작이 이전 취소분 뒤에서 기다리지 않게 한다.
    /// </summary>
    public static async Task InterruptAndClearComfyQueueAsync(HttpMessageInvoker http, string baseUrl, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(http);
        var root = (baseUrl ?? "").TrimEnd('/');
        if (root.Length == 0) return;
        await TryPostAsync(http, root + "/interrupt", "", ct).ConfigureAwait(false);
        await TryPostAsync(http, root + "/queue", ComfyQueueClearJson, ct).ConfigureAwait(false);
        await TryPostAsync(http, root + "/free", ComfyVramKeeper.FreeJson, ct).ConfigureAwait(false);   // --keep-model 로 남긴 모델 VRAM 해제
    }

    private static async Task TryPostAsync(HttpMessageInvoker http, string url, string json, CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, url)
            {
                Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json"),
            };
            using var _ = await http.SendAsync(req, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException or InvalidOperationException) { }
    }

    /// <summary>
    /// 렌더 작업 → 엔진 요청. <see cref="BatchRenderJob.ReferenceImagePath"/> 가 실존 로컬 파일이면 <see cref="WanVideoRequest.ImagePath"/> 로 주입해
    /// I2V(첫 프레임 참조)로 분기 — 캡처 롤 · 스토리보드 1번 컷 앵커 · 커머셜 제품 사진. 파일 누락 시 T2V 로 폴백.
    /// </summary>
    internal static WanVideoRequest BuildRequest(BatchRenderJob job)
    {
        var image = ResolveReferenceImage(job.ReferenceImagePath);
        // 🎞️ Wan 2.6 계열 메타(15초 원테이크/30초 자동)만 모델·길이 지정 — 그 외 기존 페이로드 불변(모델 생략 · duration 생략).
        var wan26 = MultiDurationPlanner.MetaOf(job, MultiDurationPlanner.MetaWanFamily) is { Length: > 0 } fam
                    && PromptFlowStudio.Services.Wan.WanModelCatalog.ParseFamily(fam) == PromptFlowStudio.Services.Wan.WanModelFamily.Wan26;
        return new()
        {
            Prompt = job.Prompt,
            Size = ToEngineSize(job.Resolution),
            Seed = job.Seed,
            ImagePath = image,
            NegativePrompt = MultiDurationPlanner.MetaOf(job, MetaNegativePrompt) is { Length: > 0 } neg ? neg : null,
            Model = wan26 ? PromptFlowStudio.Services.Wan.WanModelCatalog.ModelFor(PromptFlowStudio.Services.Wan.WanModelFamily.Wan26, image is not null) : null,
            // 🌫️ 앰비언트 15초: Wan 2.1 은 5초만 허용 → 항상 5초 요청 후 FFmpeg 로 15초 루프 확장(15 직접 요청 금지)
            Duration = job.IsAmbientLoop ? AmbientCloudClipSeconds
                     : wan26 ? PromptFlowStudio.Services.Wan.WanModelCatalog.DurationFor(PromptFlowStudio.Services.Wan.WanModelFamily.Wan26, job.DurationSec) : null,
        };
    }

    /// <summary>앰비언트 Cloud 요청 클립 길이(초) — Wan 2.1 허용 최대치.</summary>
    public const int AmbientCloudClipSeconds = 5;

    /// <summary>작업 메타 — 네거티브 프롬프트(작업실 → 엔진 요청 전달).</summary>
    public const string MetaNegativePrompt = "prompt.negative";

    /// <summary>실존 로컬 이미지면 전체 경로, 아니면 null(T2V).</summary>
    internal static string? ResolveReferenceImage(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        var p = path.Trim();
        try { return Path.IsPathRooted(p) && File.Exists(p) ? Path.GetFullPath(p) : null; }
        catch (Exception) { return null; }
    }

    /// <summary>CUDA OOM 판정 — <c>CUDA out of memory</c>/<c>out of memory</c>(대소문자 무시) · <c>OutOfMemoryError</c> · 대문자 <c>OOM</c>.</summary>
    public static bool IsCudaOom(string? message)
        => !string.IsNullOrEmpty(message)
           && (message.Contains("out of memory", StringComparison.OrdinalIgnoreCase)
               || message.Contains("OutOfMemoryError", StringComparison.OrdinalIgnoreCase)
               || message.Contains("OOM", StringComparison.Ordinal));

    /// <summary>
    /// OOM 재시도용 해상도 1단계 하향 — 짧은 변 &gt;720 → 720, &gt;540 → 540(종횡비·방향 유지, 짝수 정렬).
    /// 예) 1920x1080 → 1280x720, 1280x720 → 960x540, 1080x1920 → 720x1280. 파싱 불가/더 내릴 수 없으면 null.
    /// </summary>
    public static string? DownscaleResolution(string? resolution)
    {
        if (string.IsNullOrWhiteSpace(resolution)) return null;
        var s = resolution.Trim();
        var i = s.IndexOfAny(SizeSeparators);
        if (i <= 0 || !int.TryParse(s.AsSpan(0, i), NumberStyles.None, CultureInfo.InvariantCulture, out var w)
                   || !int.TryParse(s.AsSpan(i + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var h)
                   || w <= 0 || h <= 0) return null;
        var shortSide = Math.Min(w, h);
        var target = shortSide > 720 ? 720 : shortSide > 540 ? 540 : 0;
        if (target == 0) return null;
        var longSide = (int)Math.Round(Math.Max(w, h) * (double)target / shortSide, MidpointRounding.AwayFromZero) & ~1;
        return w >= h
            ? longSide.ToString(CultureInfo.InvariantCulture) + "x" + target.ToString(CultureInfo.InvariantCulture)
            : target.ToString(CultureInfo.InvariantCulture) + "x" + longSide.ToString(CultureInfo.InvariantCulture);
    }

    private static readonly char[] SizeSeparators = { 'x', 'X', '*' };

    /// <summary>"1280x720" → 엔진 규격 "1280*720".</summary>
    internal static string? ToEngineSize(string? resolution)
        => string.IsNullOrWhiteSpace(resolution) ? null : resolution.Trim().Replace('x', '*').Replace('X', '*');

    /// <summary>
    /// 활성 엔진 — [환경설정] 렌더 모드를 디스패치 시점에 실시간 반영. ComfyUI 모드 → ComfyUI 엔진, Cloud 모드 → 선택기 활성이 ComfyUI 면 첫 비-ComfyUI 엔진.
    /// 해당 엔진이 없으면 선택기 활성 폴백.
    /// </summary>
    private IVideoGenerationEngine? TryGetActive() => ResolveActive(out _);

    /// <summary>🛡️ 이 작업을 실제 실행한 엔진 키(<see cref="IVideoGenerationEngine.Key"/>) — 엔진 헬스 기록 · 우회 대상 제외 기준.</summary>
    public const string MetaEngineKey = "engine.key";
    /// <summary>🛡️ 자동 우회로 지정된 보조 엔진 키 — 설정 시 렌더 모드/선택기보다 우선(미구성·미등록이면 무시하고 기본 해석).</summary>
    public const string MetaEngineOverride = "engine.override";

    /// <summary>작업 단위 엔진 해석 — <see cref="MetaEngineOverride"/> 가 구성된(Enabled) 등록 엔진을 가리키면 그 엔진, 아니면 <see cref="ResolveActive"/>.</summary>
    internal IVideoGenerationEngine? ResolveForJob(BatchRenderJob job, out bool autoCloud)
    {
        autoCloud = false;
        if (_selector is not null && MultiDurationPlanner.MetaOf(job, MetaEngineOverride) is { Length: > 0 } key)
        {
            var all = _selector.All;
            for (var i = 0; i < all.Count; i++)
            {
                var e = all[i];
                try { if (string.Equals(e.Key, key, StringComparison.OrdinalIgnoreCase) && e.Enabled) return e; }
                catch (Exception ex) when (ex is not OutOfMemoryException) { Program.Log("RenderExec.Override", ex); }
            }
        }
        return ResolveActive(out autoCloud);
    }

    /// <summary>
    /// 활성 엔진 해석 — ComfyUI 모드에서 로컬 엔진이 미구성(<c>Enabled=false</c>)이거나 헬스 체크상 오프라인이고
    /// 비-ComfyUI(DashScope/Wan) 엔진이 구성돼 있으면 그 엔진으로 자동 전환(<paramref name="autoCloud"/>=true).
    /// </summary>
    internal IVideoGenerationEngine? ResolveActive(out bool autoCloud)
    {
        autoCloud = false;
        if (_selector is null || _selector.All.Count == 0) return null;
        IVideoGenerationEngine? active;
        try { active = _selector.Active; } catch (Exception) { return null; }
        string? mode;
        try { mode = RenderMode?.Invoke(); } catch (Exception ex) { Program.Log("RenderExec.Mode", ex); mode = null; }
        if (string.IsNullOrWhiteSpace(mode)) return active;
        mode = PromptFlowStudio.Services.Configuration.AppSettingsManager.NormalizeMode(mode);   // 대소문자·별칭(dashscope/wan/local) 흡수
        var all = _selector.All;
        if (string.Equals(mode, RenderEngineKind.ComfyUi, StringComparison.OrdinalIgnoreCase))
        {
            IVideoGenerationEngine? comfy = active is ComfyUiVideoEngine ? active : null;
            for (var i = 0; comfy is null && i < all.Count; i++) if (all[i] is ComfyUiVideoEngine) comfy = all[i];
            var online = EffectiveComfyOnline();
            if (comfy is { Enabled: true } && online != false) return comfy;
            // ☁️ 로컬 미구성/오프라인 → 구성된 Cloud 엔진 자동 전환(Mock 폴백 대신)
            if (active is not ComfyUiVideoEngine && active is { Enabled: true }) { autoCloud = true; return active; }
            for (var i = 0; i < all.Count; i++) if (all[i] is not ComfyUiVideoEngine && all[i].Enabled) { autoCloud = true; return all[i]; }
            if (comfy is not null) return comfy;
        }
        else if (string.Equals(mode, RenderEngineKind.Cloud, StringComparison.OrdinalIgnoreCase))
        {
            if (active is not ComfyUiVideoEngine) return active;
            for (var i = 0; i < all.Count; i++) if (all[i] is not ComfyUiVideoEngine) return all[i];
        }
        return active;
    }

    /// <summary>실패 메시지 — Cloud 는 DashScope 응답 원문(인증·할당량 등) 그대로 접두 표기, 그 외 원문.</summary>
    internal static string DescribeFailure(string kind, string? message, string? taskId)
    {
        var msg = string.IsNullOrWhiteSpace(message) ? "엔진 생성 실패" : message.Trim();
        if (!string.Equals(kind, RenderEngineKind.Cloud, StringComparison.Ordinal) || EngineFallbackRouter.IsBudgetBlockMessage(msg)) return msg;   // 💰 상한 차단은 프로바이더 오류 힌트를 붙이지 않음
        var hint = ClassifyCloudError(msg);
        return CloudErrorPrefix + (hint is null ? "" : "[" + hint + "] ") + msg
               + (string.IsNullOrWhiteSpace(taskId) ? "" : " (task_id=" + taskId + ")");
    }

    /// <summary>DashScope 오류 분류 — 인증 · 할당량 · 속도 제한 · 시간 초과. 미분류 null.</summary>
    internal static string? ClassifyCloudError(string? message)
    {
        if (string.IsNullOrEmpty(message)) return null;
        if (message.Contains("InvalidApiKey", StringComparison.OrdinalIgnoreCase) || message.Contains("401", StringComparison.Ordinal)
            || message.Contains("Unauthorized", StringComparison.OrdinalIgnoreCase) || message.Contains("API 키", StringComparison.Ordinal)
            || message.Contains("AccessDenied", StringComparison.OrdinalIgnoreCase)) return "인증 실패";
        if (message.Contains("429", StringComparison.Ordinal) || message.Contains("Throttl", StringComparison.OrdinalIgnoreCase)
            || message.Contains("속도 제한", StringComparison.Ordinal)) return "속도 제한";
        if (message.Contains("Arrearage", StringComparison.OrdinalIgnoreCase) || message.Contains("quota", StringComparison.OrdinalIgnoreCase)
            || message.Contains("할당량", StringComparison.Ordinal) || message.Contains("FreeTier", StringComparison.OrdinalIgnoreCase)) return "할당량 부족";
        if (message.Contains("시간 초과", StringComparison.Ordinal) || message.Contains("timeout", StringComparison.OrdinalIgnoreCase)) return "시간 초과";
        return null;
    }

    private static bool IsRemote(string? path)
        => path is not null && (path.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || path.StartsWith("https://", StringComparison.OrdinalIgnoreCase));

    private static readonly HttpClient s_download = new() { Timeout = TimeSpan.FromMinutes(5) };

    /// <summary>원격 영상 다운로드 — 임시 파일 → 원자 이동, 실패 시 지수 백오프(1s·2s) 최대 3회. HTTP 오류는 상태 코드 포함 예외.</summary>
    internal static async Task DefaultDownloadAsync(string url, string dest, CancellationToken ct)
    {
        var tmp = dest + ".part";
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                using (var res = await s_download.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
                {
                    if (!res.IsSuccessStatusCode)
                        throw new HttpRequestException("HTTP " + ((int)res.StatusCode).ToString(CultureInfo.InvariantCulture) + " " + res.ReasonPhrase, null, res.StatusCode);
                    await using var src = await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                    await using var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
                    await src.CopyToAsync(fs, ct).ConfigureAwait(false);
                }
                File.Move(tmp, dest, overwrite: true);
                return;
            }
            catch (Exception ex) when (attempt < PromptFlowStudio.Services.Network.ResilientHttpClient.MaxRetries && !ct.IsCancellationRequested
                && (ex is IOException or TaskCanceledException || (ex is HttpRequestException h && (h.StatusCode is null || PromptFlowStudio.Services.Network.ResilientHttpClient.IsTransient(h.StatusCode.Value)))))
            {
                // 🛡️ 2^n 초 + Jitter 지수 백오프(⏳ 작업실 재시도 알림)
                await PromptFlowStudio.Services.Network.ResilientHttpClient.Shared.WaitBeforeRetryAsync(attempt + 1, ct).ConfigureAwait(false);
            }
            finally
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    /// <summary>Mock 샘플 길이(초).</summary>
    public const int MockDurationSec = 5;

    /// <summary>
    /// Mock 샘플 ffmpeg 인자 — <c>-y -f lavfi -i testsrc=duration=5:size=WxH:rate=30 -c:v libx264 -pix_fmt yuv420p {out}</c>.
    /// 해상도 파싱 실패 시 1280x720.
    /// </summary>
    internal static string[] BuildMockArgs(string? resolution, string output, bool ambient = false)
    {
        var size = ToEngineSize(resolution)?.Replace('*', 'x') ?? "1280x720";
        if (!IsValidSize(size)) size = "1280x720";
        if (ambient)
            return ["-y", "-f", "lavfi", "-i", "color=c=0x07090E:s=" + ObsidianBaseSize + ":r=30:d=" + MockDurationSec.ToString(CultureInfo.InvariantCulture),
                    "-vf", BuildObsidianPulseFilter(size), "-an", "-c:v", "libx264", "-pix_fmt", "yuv420p", output];
        return ["-y", "-f", "lavfi", "-i", "testsrc=duration=" + MockDurationSec.ToString(CultureInfo.InvariantCulture) + ":size=" + size + ":rate=30",
                "-c:v", "libx264", "-pix_fmt", "yuv420p", output];
    }

    /// <summary>
    /// 🌑 Mock 앰비언트 — 옵시디언(#07090E) 바탕 동심원 펄스(앰버/시안 교차 · 중심 감쇠) + 비네트. 방송 컬러바 대체.
    /// geq 는 픽셀당 연산이 무거워 <see cref="ObsidianBaseSize"/> 저해상도로 생성 후 bicubic 업스케일(링이 부드러워 손실 없음).
    /// </summary>
    internal static string BuildObsidianPulseFilter(string size)
        => "format=gbrp,geq="
           + "r='" + ObsidianRing + "7+30*ld(2)+6*ld(3)'"
           + ":g='" + ObsidianRing + "9+20*ld(2)+24*ld(3)'"
           + ":b='" + ObsidianRing + "14+6*ld(2)+30*ld(3)'"
           + ",scale=" + size.Replace('x', ':') + ":flags=bicubic,vignette=PI/4,format=yuv420p";

    /// <summary>Mock 앰비언트 geq 생성 해상도.</summary>
    internal const string ObsidianBaseSize = "320x180";

    // ld(0)=중심 거리 · ld(1)=중심 감쇠 · ld(2)=앰버 링 · ld(3)=시안 링(반 위상)
    private const string ObsidianRing =
        "st(0,hypot(X-W/2,Y-H/2));st(1,exp(-ld(0)/(W*0.3)));"
        + "st(2,pow(0.5+0.5*sin(ld(0)/5.5-T*2.2),6)*ld(1));st(3,pow(0.5+0.5*sin(ld(0)/5.5-T*2.2+PI),6)*ld(1));";

    private static bool IsValidSize(string s)
    {
        var i = s.IndexOf('x');
        return i > 0 && int.TryParse(s.AsSpan(0, i), NumberStyles.None, CultureInfo.InvariantCulture, out var w) && w > 0
               && int.TryParse(s.AsSpan(i + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var h) && h > 0;
    }

    /// <summary>
    /// Mock 실물 보장 — ffmpeg testsrc 5초 MP4 를 <see cref="BatchRenderJob.OutputPath"/> 에 생성 후 앰비언트 후처리(15초 루프)까지 적용.
    /// <see cref="MockFfmpeg"/> 미구성 · OutputPath 비로컬 · ffmpeg 부재/실패면 null(Graceful).
    /// </summary>
    public async Task<string?> RenderMockAsync(BatchRenderJob job, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(job);
        if (MockFfmpeg is null || string.IsNullOrWhiteSpace(job.OutputPath) || !Path.IsPathRooted(job.OutputPath)) return null;
        var exe = MockFfmpeg();
        if (string.IsNullOrWhiteSpace(exe)) return null;
        var output = job.OutputPath;
        var dir = Path.GetDirectoryName(output);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var ok = await (MockRunner ?? DefaultMockRunAsync)(exe, BuildMockArgs(job.Resolution, output, job.IsAmbientLoop), ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (!ok || !RenderQueueService.HasLocalOutput(output))
        {
            Program.Log("RenderExec.Mock", new InvalidOperationException("Mock 샘플 MP4 생성 실패: " + output));
            return null;
        }
        return await ApplyAmbientLoopAsync(job, output, ct).ConfigureAwait(false);
    }

    private static async Task<bool> DefaultMockRunAsync(string exe, IReadOnlyList<string> args, CancellationToken ct)
    {
        var r = await PromptFlowStudio.Services.Engines.ProcessRunner.RunAsync(exe, args, ct: ct).ConfigureAwait(false);
        return r.Ok;
    }

    private static string KindOf(IVideoGenerationEngine? engine)
        => engine is null ? RenderEngineKind.Mock
         : engine is ComfyUiVideoEngine ? RenderEngineKind.ComfyUi
         : RenderEngineKind.Cloud;

    private sealed class WanProgressRelay(IProgress<int> target) : IProgress<WanProgress>
    {
        public void Report(WanProgress value) => target.Report(value.Percent);
    }

    /// <summary>진행 중계 + 첫 task_id 보고 시 저널 1회 기록(예외 격리).</summary>
    private sealed class JournalingRelay(IProgress<int>? target, TaskJournalService journal, BatchRenderJob job, string kind) : IProgress<WanProgress>
    {
        private string? _taskId;
        public string? TaskId => Volatile.Read(ref _taskId);

        public void Report(WanProgress value)
        {
            target?.Report(value.Percent);
            if (value.TaskId is not { Length: > 0 } id || Interlocked.CompareExchange(ref _taskId, id, null) is not null) return;
            try { journal.Record(TaskJournalService.EntryFor(job, id, kind, DateTimeOffset.UtcNow)); }
            catch (Exception ex) { Program.Log("RenderExec.Journal", ex); }
        }
    }
}
