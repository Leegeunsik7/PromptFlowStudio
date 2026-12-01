using PromptFlowStudio.Services.Media;
using PromptFlowStudio.Services.Render;
using PromptFlowStudio.Services.Wan;

namespace PromptFlowStudio.Tests;

/// <summary>🛡️ 5초 단일 생성(WanJobState) 스마트 엔진 우회 — 할당량/불가 · QC 반복 결함 · 미구성/Mock 제외 · 배지 · 헬스 기록.</summary>
public partial class WorkspaceCompactAndSingleQcSelfHealTests
{
    private static WanVideoRequest Req() => new() { Prompt = Prompt };

    private (WanJobState State, FailingWan Wan, EngineFallbackRouter Router) MakeRouted(string failMessage, params IVideoGenerationEngine[] candidates)
    {
        var wan = new FailingWan(failMessage);
        var router = new EngineFallbackRouter(Path.Combine(_dir, EngineFallbackRouter.FileName));
        var all = new List<IVideoGenerationEngine> { wan };
        all.AddRange(candidates);
        var state = new WanJobState(wan, new FakeMedia(_dir), new WanEngineTests.FakeWanConfig())
        {
            FallbackRouter = router,
            FallbackCandidates = () => all,
            TransientRetryDelays = new[] { TimeSpan.Zero, TimeSpan.Zero },
        };
        return (state, wan, router);
    }

    [Fact]
    public async Task SingleGen_QuotaFailure_RoutesToConfiguredFallback_WithBadge_AndHealth()
    {
        var comfy = new RenderQueueResilienceTests.StubEngine("ComfyUI", true);
        var unconfigured = new RenderQueueResilienceTests.StubEngine("Veo", enabled: false);
        var (state, wan, router) = MakeRouted("Arrearage: quota exhausted", unconfigured, comfy);

        await state.StartAsync(Req());

        Assert.Equal(WanJobPhase.Completed, state.Phase);
        Assert.Equal(1, wan.Calls);            // 할당량은 백오프 재제출 없이 즉시 우회
        Assert.Equal(1, comfy.Calls);
        Assert.Equal(0, unconfigured.Calls);   // 자격 증명 없는 엔진으로는 절대 우회하지 않음
        Assert.True(state.FallbackActivated);
        Assert.Equal("ComfyUI", state.ActiveEngineKey);
        Assert.StartsWith(EngineFallbackRouter.FallbackBadge, state.FallbackNotice);
        Assert.Equal(EngineFailureKind.Quota, router.Snapshot("Wan")!.LastFailure);
        Assert.Equal(1, router.Snapshot("ComfyUI")!.Successes);

        state.Reset();
        Assert.False(state.FallbackActivated);   // 초기 화면 복귀 시 배지 잔존 금지
    }

    [Fact]
    public async Task SingleGen_NoConfiguredFallback_OrMockMode_FailsWithOriginalMessage()
    {
        var (state, _, _) = MakeRouted("HTTP 503 Service Unavailable", new RenderQueueResilienceTests.StubEngine("ComfyUI", enabled: false));
        await state.StartAsync(Req());
        Assert.Equal(WanJobPhase.Failed, state.Phase);
        Assert.Contains("503", state.Error, StringComparison.Ordinal);
        Assert.False(state.FallbackActivated);

        var comfy = new RenderQueueResilienceTests.StubEngine("ComfyUI", true);
        var (mock, _, _) = MakeRouted("quota exhausted", comfy);
        mock.SuppressFallback = () => true;   // Mock 렌더 모드 — 실제 엔진과 섞지 않음
        await mock.StartAsync(Req());
        Assert.Equal(WanJobPhase.Failed, mock.Phase);
        Assert.Equal(0, comfy.Calls);
    }

    [Fact]
    public async Task SingleGen_AuthFailure_IsNotHiddenByFallback()
    {
        var comfy = new RenderQueueResilienceTests.StubEngine("ComfyUI", true);
        var (state, _, _) = MakeRouted("InvalidApiKey (401)", comfy);
        await state.StartAsync(Req());
        Assert.Equal(WanJobPhase.Failed, state.Phase);
        Assert.Equal(0, comfy.Calls);
    }

    [Fact]
    public async Task SingleGen_FallbackChain_IsBounded_NoPingPong()
    {
        var a = new RenderQueueResilienceTests.StubEngine("A", true, _ => new WanGenerationResult(false, WanTaskStatus.Failed, null, "quota exhausted", null, TimeSpan.Zero));
        var b = new RenderQueueResilienceTests.StubEngine("B", true, _ => new WanGenerationResult(false, WanTaskStatus.Failed, null, "quota exhausted", null, TimeSpan.Zero));
        var c = new RenderQueueResilienceTests.StubEngine("C", true);
        var (state, wan, _) = MakeRouted("quota exhausted", a, b, c);
        await state.StartAsync(Req());

        Assert.Equal(WanJobPhase.Failed, state.Phase);   // 1차 + 최대 2홉(A · B) 후 중단 — C 까지 무한 전개 없음
        Assert.Equal(1, wan.Calls);
        Assert.Equal(1, a.Calls);
        Assert.Equal(1, b.Calls);
        Assert.Equal(0, c.Calls);
    }

    [Fact]
    public async Task SingleGen_RepeatQcFailure_RoutesOnceToFallback_AndHeals()
    {
        var comfy = new RenderQueueResilienceTests.StubEngine("ComfyUI", true);
        var (state, wan, router) = MakeRouted("unused", comfy);
        wan.FailMessage = null;   // 1차는 생성 성공 — QC 만 반복 결함
        var probes = 0;
        state.QualityProbe = (_, _) => Task.FromResult(++probes <= 2 ? Frozen : Clean);

        await state.StartAsync(Req());

        Assert.Equal(WanJobPhase.Completed, state.Phase);
        Assert.Equal(2, wan.Calls);       // 원본 + 1회 안정화 재시도
        Assert.Equal(1, comfy.Calls);     // QC 반복 결함 → 보조 엔진 1회
        Assert.True(state.FallbackActivated);
        Assert.False(state.QcDegraded);
        Assert.Equal(EngineFailureKind.RepeatQc, router.Snapshot("Wan")!.LastFailure);
        Assert.Equal(1, router.Snapshot("Wan")!.QcWarnings);
    }

    [Fact]
    public void Workspace_ShowsEngineHealthPill_FallbackToggle_AndBadge()
    {
        var ws = WorkspaceSource();
        Assert.Contains("data-engine-health=\"@(ehl)\"", ws, StringComparison.Ordinal);
        Assert.Contains("data-engine-fallback-toggle=", ws, StringComparison.Ordinal);
        Assert.Contains("data-engine-fallback=\"1\"", ws, StringComparison.Ordinal);
        Assert.Contains("_engineRouter.OnChange -= OnEngineHealthChanged;", ws, StringComparison.Ordinal);   // 구독/해제 쌍
        Assert.Contains("State.SuppressFallback = () => fbApp.IsMockMode;", ws, StringComparison.Ordinal);
    }

    /// <summary>1차 Wan — <see cref="FailMessage"/> 가 있으면 실패, 없으면 성공. 엔진 키 "Wan".</summary>
    private sealed class FailingWan(string? failMessage) : IWanApiService, IVideoGenerationEngine
    {
        public string? FailMessage = failMessage;
        public int Calls;
        public string Key => "Wan";
        public string DisplayName => "Wan";
        public bool Enabled => true;
        public Task<WanSubmitResult> SubmitAsync(WanVideoRequest request, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<WanTaskResult> QueryAsync(string taskId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<(bool Ok, string Message)> ValidateKeyAsync(string apiKey, string baseUrl, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<WanUploadResult> UploadImageAsync(string localImagePath, string? model = null, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<WanGenerationResult> GenerateAsync(WanVideoRequest request, IProgress<WanProgress>? progress = null, CancellationToken ct = default)
        {
            var n = Interlocked.Increment(ref Calls);
            var id = "wan" + n.ToString(System.Globalization.CultureInfo.InvariantCulture);
            return Task.FromResult(FailMessage is { } m
                ? new WanGenerationResult(false, WanTaskStatus.Failed, null, m, null, TimeSpan.Zero)
                : new WanGenerationResult(true, WanTaskStatus.Succeeded, "https://example.invalid/" + id + ".mp4", "ok", id, TimeSpan.FromSeconds(1)));
        }
    }
}
