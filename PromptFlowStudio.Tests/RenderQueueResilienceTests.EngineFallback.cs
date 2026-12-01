using PromptFlowStudio.Services.Batch;
using PromptFlowStudio.Services.Render;
using PromptFlowStudio.Services.Wan;

namespace PromptFlowStudio.Tests;

/// <summary>🛡️ 스마트 멀티 엔진 우회 라우터 · 롤링 헬스 영속 · 렌더 큐 우회(루프 방지 · 미구성/Mock 제외) 회귀 잠금.</summary>
public partial class RenderQueueResilienceTests
{
    private string HealthPath => Path.Combine(_dir, "health", EngineFallbackRouter.FileName);

    // ── 라우터: 후보 선정 ──

    [Fact]
    public void Router_SelectFallback_SkipsFailedUnconfiguredMockAndTried()
    {
        var router = new EngineFallbackRouter(HealthPath);
        var engines = new IVideoGenerationEngine[]
        {
            new StubEngine("Wan", true), new StubEngine("ComfyUI", enabled: false), new StubEngine("MockSim", true), new StubEngine("Veo", true),
        };
        Assert.Equal("Veo", router.SelectFallback(engines, "Wan", new[] { "Wan" })!.Key);           // 미구성(키 없음) ComfyUI · Mock 제외
        Assert.Null(router.SelectFallback(engines, "Veo", new[] { "Wan", "Veo" }));                   // 이미 시도한 엔진 재진입 금지(핑퐁 차단)
        Assert.Equal("MockSim", router.SelectFallback(engines, "Veo", new[] { "Wan", "Veo" }, allowMock: true)!.Key);   // 명시 허용 시에만 Mock
        Assert.Null(router.SelectFallback(engines, "Wan", new[] { "Wan", "A", "B" }));                // 홉 상한(1차 + 2홉) 도달
        Assert.Null(router.SelectFallback(Array.Empty<IVideoGenerationEngine>(), "Wan"));
    }

    [Fact]
    public void Router_Toggle_DefaultOn_Persists_AndOffBlocksFallback()
    {
        var router = new EngineFallbackRouter(HealthPath);
        Assert.True(router.AutoFallbackEnabled);
        router.AutoFallbackEnabled = false;
        Assert.Null(router.SelectFallback(new IVideoGenerationEngine[] { new StubEngine("Wan", true), new StubEngine("ComfyUI", true) }, "Wan"));
        Assert.False(new EngineFallbackRouter(HealthPath).AutoFallbackEnabled);   // 재기동 후에도 OFF 유지
    }

    [Fact]
    public void Router_Score_PrefersHealthiest_AndPenalizesRecentQuota_UntilCooldownExpires()
    {
        long now = 1_000_000;
        var router = new EngineFallbackRouter(HealthPath, () => now);
        for (var i = 0; i < 4; i++) router.RecordSuccess("Veo", TimeSpan.FromSeconds(20));
        router.RecordSuccess("ComfyUI", TimeSpan.FromSeconds(10));
        router.RecordFailure("Veo", EngineFailureKind.Quota);   // Veo 80% — 그러나 방금 할당량 실패
        var engines = new IVideoGenerationEngine[] { new StubEngine("Wan", true), new StubEngine("Veo", true), new StubEngine("ComfyUI", true) };

        Assert.Equal("ComfyUI", router.SelectFallback(engines, "Wan")!.Key);
        now += (long)EngineFallbackRouter.FailureCooldown.TotalMilliseconds + 1;
        router.RecordFailure("ComfyUI", EngineFailureKind.Other);   // ComfyUI 50% · Veo 쿨다운 해제 80%
        Assert.Equal("Veo", router.SelectFallback(engines, "Wan")!.Key);
    }

    [Fact]
    public void Router_Classify_QuotaUnavailableAuthOther()
    {
        Assert.Equal(EngineFailureKind.Quota, EngineFallbackRouter.Classify("Arrearage: account quota exhausted"));
        Assert.Equal(EngineFailureKind.Quota, EngineFallbackRouter.Classify("HTTP 429 Too Many Requests"));
        Assert.Equal(EngineFailureKind.Unavailable, EngineFallbackRouter.Classify("HTTP 503 Service Unavailable"));
        Assert.Equal(EngineFailureKind.Unavailable, EngineFallbackRouter.Classify(ProviderCircuitBreaker.BuildOpenMessage("Wan", TimeSpan.FromSeconds(30))));
        Assert.Equal(EngineFailureKind.Auth, EngineFallbackRouter.Classify("InvalidApiKey (401)"));
        Assert.Equal(EngineFailureKind.Other, EngineFallbackRouter.Classify("invalid prompt: content policy"));
        Assert.False(EngineFallbackRouter.ShouldFallback(EngineFailureKind.Auth));   // 인증 오류는 숨기지 않음
        Assert.True(EngineFallbackRouter.ShouldFallback(EngineFailureKind.RepeatQc));
    }

    // ── 라우터: 롤링 헬스 영속 ──

    [Fact]
    public void Router_Health_PersistsAtomically_BoundedWindow_AndFormatsPill()
    {
        var router = new EngineFallbackRouter(HealthPath);
        for (var i = 0; i < EngineFallbackRouter.WindowSize + 10; i++)
            router.RecordSuccess("Wan", TimeSpan.FromSeconds(18), qcWarning: i % 25 == 0);
        router.RecordFailure("Wan", EngineFailureKind.Quota);

        var reloaded = new EngineFallbackRouter(HealthPath);
        var h = reloaded.Snapshot("wan");   // 키 대소문자 무시
        Assert.NotNull(h);
        Assert.Equal(EngineFallbackRouter.WindowSize, h!.Samples);   // 유계 롤링 창
        Assert.Equal(EngineFailureKind.Quota, h.LastFailure);
        Assert.Equal(18, h.AvgLatencySec, 3);
        Assert.Equal("성공 " + ((int)Math.Round(h.SuccessRate * 100, MidpointRounding.AwayFromZero)).ToString(System.Globalization.CultureInfo.InvariantCulture) + "% · 평균 18s", reloaded.SummaryLabel("Wan"));
        Assert.False(File.Exists(HealthPath + ".tmp"));   // tmp → Move 원자 교체 후 잔여물 없음
        Assert.Null(reloaded.SummaryLabel("ComfyUI"));     // 기록 없음 = 필 숨김

        for (var i = 0; i < EngineFallbackRouter.MaxEngines + 5; i++) reloaded.RecordSuccess("E" + i.ToString(System.Globalization.CultureInfo.InvariantCulture), TimeSpan.FromSeconds(1));
        Assert.Null(reloaded.Snapshot("E" + (EngineFallbackRouter.MaxEngines + 2).ToString(System.Globalization.CultureInfo.InvariantCulture)));   // 엔진 수 상한
    }

    [Fact]
    public void Router_CorruptHealthFile_RecoversEmpty_AndRewrites()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(HealthPath)!);
        File.WriteAllText(HealthPath, "{ not json");
        var router = new EngineFallbackRouter(HealthPath);
        Assert.True(router.AutoFallbackEnabled);
        Assert.Null(router.Snapshot("Wan"));
        router.RecordSuccess("Wan", TimeSpan.FromSeconds(5));
        Assert.Equal(1, new EngineFallbackRouter(HealthPath).Snapshot("Wan")!.Samples);
    }

    // ── 렌더 큐 우회 ──

    /// <summary>override 메타를 읽어 엔진별로 결과를 내는 스크립트 엔진 — 실제 어댑터처럼 실행 엔진 키를 메타에 기록.</summary>
    private static ScriptedEngine RoutedEngine(Func<string, RenderExecutionResult> byKey, List<string> calls)
        => new((_, job, _) =>
        {
            var key = MultiDurationPlanner.MetaOf(job, VideoEngineRenderExecutionEngine.MetaEngineOverride) is { Length: > 0 } o ? o : "Wan";
            job.Metadata = MultiDurationPlanner.WithMeta(job.Metadata, VideoEngineRenderExecutionEngine.MetaEngineKey, key);
            lock (calls) calls.Add(key);
            return Task.FromResult(byKey(key));
        });

    [Fact]
    public async Task Queue_QuotaFailure_RoutesToHealthiestConfiguredEngine_AndCompletes()
    {
        var calls = new List<string>();
        var engine = RoutedEngine(k => k == "Wan"
            ? new RenderExecutionResult(false, "Cloud", null, "Arrearage: quota exhausted")
            : new RenderExecutionResult(true, "ComfyUI", null, "ok"), calls);
        var router = new EngineFallbackRouter(HealthPath);
        var candidates = new IVideoGenerationEngine[] { new StubEngine("Wan", true), new StubEngine("Veo", enabled: false), new StubEngine("ComfyUI", true) };
        using var q = new RenderQueueService(TimeSpan.Zero, autoStart: false, engine)
        { TransientRetryDelays = NoDelay, FallbackRouter = router, FallbackCandidates = () => candidates };
        var job = Job("quota job");
        q.Enqueue(new[] { job });
        await q.ProcessQueueAsync(CancellationToken.None);

        Assert.Equal(new[] { "Wan", "ComfyUI" }, calls);   // 할당량은 일시 장애 재시도 없이 즉시 우회 · 미구성 Veo 건너뜀
        Assert.Equal(BatchJobStatus.Completed, job.Status);
        Assert.False(job.IsQuarantined);
        Assert.Equal("ComfyUI", MultiDurationPlanner.MetaOf(job, VideoEngineRenderExecutionEngine.MetaEngineOverride));
        Assert.StartsWith(EngineFallbackRouter.FallbackBadge, MultiDurationPlanner.MetaOf(job, RenderQueueService.MetaEngineFallbackNotice));
        Assert.Equal(EngineFailureKind.Quota, router.Snapshot("Wan")!.LastFailure);
        Assert.Equal(1, router.Snapshot("ComfyUI")!.Successes);
    }

    [Fact]
    public async Task Queue_AllEnginesFail_NoInfiniteLoop_ThenQuarantines()
    {
        var calls = new List<string>();
        var engine = RoutedEngine(_ => new RenderExecutionResult(false, "Cloud", null, "HTTP 503 Service Unavailable"), calls);
        var candidates = new IVideoGenerationEngine[] { new StubEngine("Wan", true), new StubEngine("ComfyUI", true) };
        using var q = new RenderQueueService(TimeSpan.Zero, autoStart: false, engine)
        { TransientRetryDelays = NoDelay, FallbackRouter = new EngineFallbackRouter(HealthPath), FallbackCandidates = () => candidates };
        var job = Job("down everywhere");
        q.Enqueue(new[] { job });
        await q.ProcessQueueAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(2 * (1 + TransientRetryPolicy.MaxRetries), calls.Count);   // 엔진당 1회(+유한 백오프) — Wan↔ComfyUI 핑퐁 없음
        Assert.Equal(BatchJobStatus.Failed, job.Status);
        Assert.True(job.IsQuarantined);
        Assert.Equal("Wan,ComfyUI", MultiDurationPlanner.MetaOf(job, RenderQueueService.MetaEngineFallbackTried));
    }

    [Fact]
    public async Task Queue_MockMode_OrUnknownEngine_NeverFallsBack()
    {
        var calls = new List<string>();
        var engine = RoutedEngine(_ => new RenderExecutionResult(false, "Cloud", null, "quota exhausted"), calls);
        var candidates = new IVideoGenerationEngine[] { new StubEngine("Wan", true), new StubEngine("ComfyUI", true) };
        using var q = new RenderQueueService(TimeSpan.Zero, autoStart: false, engine)
        { TransientRetryDelays = NoDelay, FallbackRouter = new EngineFallbackRouter(HealthPath), FallbackCandidates = () => candidates, SuppressFallback = () => true };
        var job = Job("mock mode");
        q.Enqueue(new[] { job });
        await q.ProcessQueueAsync(CancellationToken.None);
        Assert.Equal(new[] { "Wan" }, calls);
        Assert.Equal(BatchJobStatus.Failed, job.Status);

        // 실행 엔진 키를 남기지 않는 어댑터 — 피해야 할 엔진을 모르면 우회하지 않음(루프 방지)
        var anon = new ScriptedEngine((_, _, _) => Task.FromResult(new RenderExecutionResult(false, "Cloud", null, "quota exhausted")));
        using var q2 = new RenderQueueService(TimeSpan.Zero, autoStart: false, anon)
        { TransientRetryDelays = NoDelay, FallbackRouter = new EngineFallbackRouter(HealthPath), FallbackCandidates = () => candidates };
        var job2 = Job("anon");
        q2.Enqueue(new[] { job2 });
        await q2.ProcessQueueAsync(CancellationToken.None);
        Assert.Equal(1, anon.Calls);
        Assert.Equal(BatchJobStatus.Failed, job2.Status);
    }

    [Fact]
    public async Task Queue_ManualRetry_ClearsPreviousFallbackTrail()
    {
        var calls = new List<string>();
        var engine = RoutedEngine(_ => new RenderExecutionResult(false, "Cloud", null, "quota exhausted"), calls);
        var candidates = new IVideoGenerationEngine[] { new StubEngine("Wan", true), new StubEngine("ComfyUI", true) };
        using var q = new RenderQueueService(TimeSpan.Zero, autoStart: false, engine)
        { TransientRetryDelays = NoDelay, FallbackRouter = new EngineFallbackRouter(HealthPath), FallbackCandidates = () => candidates };
        var job = Job("retry trail");
        q.Enqueue(new[] { job });
        await q.ProcessQueueAsync(CancellationToken.None);
        Assert.NotNull(MultiDurationPlanner.MetaOf(job, RenderQueueService.MetaEngineFallbackTried));

        Assert.True(q.RetryJob(job.JobId));
        Assert.Null(MultiDurationPlanner.MetaOf(job, RenderQueueService.MetaEngineFallbackTried));
        Assert.Null(MultiDurationPlanner.MetaOf(job, VideoEngineRenderExecutionEngine.MetaEngineOverride));   // 1차 엔진부터 다시
    }

    [Fact]
    public void Queue_ExecutionAdapter_HonorsOverride_OnlyForConfiguredEngine()
    {
        var src = File.ReadAllText(Path.Combine(FindRepoRoot(), "PromptFlowStudio", "Services", "Render", "VideoEngineRenderExecutionEngine.cs"));
        Assert.Contains("var engine = ResolveForJob(job, out var autoCloud);", src, StringComparison.Ordinal);
        Assert.Contains("e.Key, key, StringComparison.OrdinalIgnoreCase) && e.Enabled", src, StringComparison.Ordinal);   // 미구성 override 무시
        var main = File.ReadAllText(Path.Combine(FindRepoRoot(), "PromptFlowStudio", "MainForm.cs"));
        var maui = File.ReadAllText(Path.Combine(FindRepoRoot(), "PromptFlowStudio.Mobile", "MauiProgram.cs"));
        Assert.Contains("new PromptFlowStudio.Services.Render.EngineFallbackRouter(", main, StringComparison.Ordinal);   // DI 패리티
        Assert.Contains("new PromptFlowStudio.Services.Render.EngineFallbackRouter(", maui, StringComparison.Ordinal);
        Assert.Contains("rq.SuppressFallback = () => appCfg.IsMockMode;", main, StringComparison.Ordinal);
    }

    private static string FindRepoRoot()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !File.Exists(Path.Combine(d.FullName, "Launcher.csproj"))) d = d.Parent;
        return d?.FullName ?? throw new InvalidOperationException("repo root not found");
    }

    internal sealed class StubEngine(string key, bool enabled, Func<int, WanGenerationResult>? step = null) : IVideoGenerationEngine
    {
        public int Calls;
        public string Key => key;
        public string DisplayName => key + " engine";
        public bool Enabled => enabled;
        public Task<WanGenerationResult> GenerateAsync(WanVideoRequest request, IProgress<WanProgress>? progress = null, CancellationToken ct = default)
        {
            var n = Interlocked.Increment(ref Calls);
            return Task.FromResult(step?.Invoke(n) ?? new WanGenerationResult(true, WanTaskStatus.Succeeded, "https://example.invalid/" + key + n.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".mp4", "ok", key + "-t" + n.ToString(System.Globalization.CultureInfo.InvariantCulture), TimeSpan.FromSeconds(1)));
        }
        public Task<WanUploadResult> UploadImageAsync(string localImagePath, string? model = null, CancellationToken ct = default) => throw new NotSupportedException();
    }
}
