using PromptFlowStudio.Services.Batch;
using PromptFlowStudio.Services.Render;
using PromptFlowStudio.Services.Wan;

namespace PromptFlowStudio.Tests;

/// <summary>💰 일일 유료 API 호출 상한 보호 — 카운터 · 로컬 자정 롤오버 · 로컬/Mock 면제 · 상한 차단 시 우회/재시도/격리 없음 · 렌더 큐 결선 회귀 잠금.</summary>
public partial class RenderQueueResilienceTests
{
    private static long LocalMs(int y, int mo, int d, int h, int mi, int s)
        => new DateTimeOffset(new DateTime(y, mo, d, h, mi, s, DateTimeKind.Local)).ToUnixTimeMilliseconds();

    /// <summary>상한 5회 · 5회 모두 소진된 라우터.</summary>
    private EngineFallbackRouter CappedRouter(Func<long>? clock = null)
    {
        var router = new EngineFallbackRouter(HealthPath, clock) { DailyPaidCallLimit = 5 };
        for (var i = 0; i < 5; i++) Assert.True(router.TryReservePaidCall("Wan", out _));
        return router;
    }

    // ── 라우터: 카운터 ──

    [Fact]
    public void Budget_CountsPaidCloudOnly_PerEngineAndTotal_AndPersists()
    {
        var router = new EngineFallbackRouter(HealthPath);
        Assert.Equal(EngineFallbackRouter.DefaultDailyPaidCallLimit, router.DailyPaidCallLimit);
        Assert.True(router.EnforceDailyCallCap);
        for (var i = 0; i < 3; i++) Assert.True(router.TryReservePaidCall("Wan", out _));
        Assert.True(router.TryReservePaidCall("Gemini Video", out _));
        Assert.True(router.TryReservePaidCall("Alibaba Wan 2.6", out _));
        // 로컬/Mock/빈 키 — 통과하지만 절대 카운트하지 않음
        Assert.True(router.TryReservePaidCall("ComfyUI", out _));
        Assert.True(router.TryReservePaidCall("MockSim", out _));
        Assert.True(router.TryReservePaidCall("LocalStub", out _));
        Assert.True(router.TryReservePaidCall("", out _));

        Assert.Equal(5, router.TodayPaidCalls);
        Assert.Equal(3, router.TodayCallsFor("wan"));
        Assert.Equal(0, router.TodayCallsFor("ComfyUI"));
        Assert.Equal("오늘 호출 5/100", router.UsagePillLabel);
        Assert.False(EngineFallbackRouter.IsPaidEngineKey("ComfyUI"));
        Assert.False(EngineFallbackRouter.IsPaidEngineKey("MockSim"));
        Assert.True(EngineFallbackRouter.IsPaidEngineKey("Veo"));

        var reloaded = new EngineFallbackRouter(HealthPath);   // 재기동 후에도 같은 날이면 유지
        Assert.Equal(5, reloaded.TodayPaidCalls);
        Assert.Equal(3, reloaded.TodayCallsFor("Wan"));
    }

    [Fact]
    public void Budget_BlocksAtLimit_WithoutCounting_AndIsNeverQuotaOrTransient()
    {
        var router = CappedRouter();
        Assert.False(router.TryReservePaidCall("Wan", out var reason));
        Assert.False(router.TryReservePaidCall("Veo", out _));   // 다른 유료 엔진도 같은 합계 상한
        Assert.Equal(5, router.TodayPaidCalls);                  // 차단 건은 카운트하지 않음
        Assert.StartsWith(EngineFallbackRouter.BudgetBlockPrefix, reason, StringComparison.Ordinal);
        Assert.True(router.TryReservePaidCall("ComfyUI", out _)); // 로컬은 상한과 무관
        Assert.Equal(PaidCallUsageLevel.Capped, router.UsageLevel);

        // 분류 — 우회 · 일시 장애 재시도 대상이 아님(상한 숫자가 429/503 이어도)
        Assert.Equal(EngineFailureKind.Budget, EngineFallbackRouter.Classify(reason));
        Assert.False(EngineFallbackRouter.ShouldFallback(EngineFailureKind.Budget));
        foreach (var n in new[] { 429, 502, 503, 504 })
        {
            var msg = EngineFallbackRouter.BuildBudgetBlockMessage(n, n);
            Assert.False(TransientRetryPolicy.IsTransientMessage(msg), msg);
            Assert.False(CutRetryPolicy.IsTransientMessage(msg), msg);
            Assert.Equal(EngineFailureKind.Budget, EngineFallbackRouter.Classify("☁️ " + msg));
        }

        // 상한 차단은 엔진 결함이 아님 — 헬스 기록 없음
        router.RecordFailure("Wan", EngineFailureKind.Budget);
        Assert.Null(router.Snapshot("Wan"));

        router.EnforceDailyCallCap = false;   // 강제 OFF — 카운트만
        Assert.True(router.TryReservePaidCall("Wan", out _));
        Assert.Equal(6, router.TodayPaidCalls);
        Assert.Equal(PaidCallUsageLevel.Warn, router.UsageLevel);
        router.EnforceDailyCallCap = true;
        router.DailyPaidCallLimit = 0;        // 무제한
        Assert.True(router.TryReservePaidCall("Wan", out _));
        Assert.Equal("오늘 호출 7/∞", router.UsagePillLabel);
        Assert.Equal(PaidCallUsageLevel.Normal, router.UsageLevel);
    }

    [Theory]
    [InlineData(1, 5)]
    [InlineData(5, 5)]
    [InlineData(250, 250)]
    [InlineData(9999, 5000)]
    [InlineData(0, 0)]
    [InlineData(-3, 0)]
    public void Budget_Limit_ClampsTo5Through5000_ZeroIsUnlimited(int input, int expected)
        => Assert.Equal(expected, EngineFallbackRouter.NormalizeLimit(input));

    [Fact]
    public void Budget_UsageLevel_AmberAt80Percent_RedWhenCapped()
    {
        Assert.Equal(PaidCallUsageLevel.Normal, EngineFallbackRouter.ComputeLevel(79, 100, true));
        Assert.Equal(PaidCallUsageLevel.Warn, EngineFallbackRouter.ComputeLevel(80, 100, true));
        Assert.Equal(PaidCallUsageLevel.Capped, EngineFallbackRouter.ComputeLevel(100, 100, true));
        Assert.Equal(PaidCallUsageLevel.Warn, EngineFallbackRouter.ComputeLevel(100, 100, false));
        Assert.Equal(PaidCallUsageLevel.Normal, EngineFallbackRouter.ComputeLevel(9999, 0, true));
        Assert.Equal("오늘 호출 12/100", EngineFallbackRouter.FormatUsagePill(12, 100));
    }

    [Fact]
    public void Budget_LocalMidnightRollover_ResetsWithoutRestart_AndOnReload()
    {
        var now = LocalMs(2026, 12, 2, 23, 59, 30);
        var router = CappedRouter(() => now);
        Assert.Equal("2026-12-02", router.UsageDate);
        Assert.False(router.TryReservePaidCall("Wan", out _));
        var raised = 0;
        router.OnChange += () => raised++;

        now = LocalMs(2026, 12, 3, 0, 0, 30);   // 앱 재시작 없이 자정 경과
        Assert.Equal(0, router.TodayPaidCalls);
        Assert.True(raised > 0);                // 필 갱신 방송
        Assert.Equal("2026-12-03", router.UsageDate);
        Assert.True(router.TryReservePaidCall("Wan", out _));
        Assert.Equal(1, router.TodayCallsFor("Wan"));
        Assert.Equal(5, router.DailyPaidCallLimit);   // 상한 설정은 유지

        var next = LocalMs(2026, 12, 4, 9, 0, 0);    // 전날 파일로 다음 날 기동 — 지난 카운트 무효
        Assert.Equal(0, new EngineFallbackRouter(HealthPath, () => next).TodayPaidCalls);
    }

    [Fact]
    public void Budget_ManualReset_AndLegacyHealthFile_GetProtectiveDefaults()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(HealthPath)!);
        File.WriteAllText(HealthPath, "{\"autoFallback\":true,\"engines\":{}}");   // Step 5.2 형식(상한 필드 없음)
        var router = new EngineFallbackRouter(HealthPath);
        Assert.Equal(100, router.DailyPaidCallLimit);
        Assert.True(router.EnforceDailyCallCap);
        router.DailyPaidCallLimit = 5;
        for (var i = 0; i < 5; i++) router.TryReservePaidCall("Wan", out _);
        router.ResetTodayCounter();
        Assert.Equal(0, router.TodayPaidCalls);
        Assert.True(router.TryReservePaidCall("Wan", out _));
        Assert.Equal(5, new EngineFallbackRouter(HealthPath).DailyPaidCallLimit);
    }

    [Fact]
    public void Budget_Capped_FallbackNeverReroutesIntoAnotherPaidEngine()
    {
        var router = CappedRouter();
        var engines = new IVideoGenerationEngine[] { new StubEngine("Wan", true), new StubEngine("Veo", true), new StubEngine("ComfyUI", true) };
        Assert.Equal("ComfyUI", router.SelectFallback(engines, "Wan", new[] { "Wan" })!.Key);   // 무료 로컬만 후보
        Assert.Null(router.SelectFallback(new IVideoGenerationEngine[] { new StubEngine("Wan", true), new StubEngine("Veo", true) }, "Wan", new[] { "Wan" }));
        router.ResetTodayCounter();
        Assert.Equal("Veo", router.SelectFallback(engines, "Wan", new[] { "Wan" })!.Key);       // 예산 회복 시 기존 동작
    }

    // ── 렌더 큐 · 실제 실행 어댑터 결선 ──

    private VideoEngineRenderExecutionEngine CloudAdapter(IVideoGenerationEngine cloud, EngineFallbackRouter? budget)
        => new(FakeVideoEngine.Selector(cloud), null, null)
        {
            RenderMode = () => RenderEngineKind.Cloud,
            ForceSimulation = () => false,
            Downloader = (_, dest, _) => { File.WriteAllBytes(dest, new byte[4096]); return Task.CompletedTask; },
            Ambient = null,
            BudgetGuard = budget,
        };

    private BatchRenderJob OutJob(string prompt)
    {
        Directory.CreateDirectory(_dir);
        return new BatchRenderJob { Prompt = prompt, Seed = 3, OutputPath = Path.Combine(_dir, "out_" + Guid.NewGuid().ToString("N") + ".mp4") };
    }

    [Fact]
    public async Task Queue_BudgetCapped_FailsCleanly_NoProviderCall_NoFallback_NoRetry_NoQuarantine()
    {
        var router = CappedRouter();
        var wan = new StubEngine("Wan", true);
        var veo = new StubEngine("Veo", true);
        var comfy = new StubEngine("ComfyUI", true);
        using var q = new RenderQueueService(TimeSpan.Zero, autoStart: false, CloudAdapter(wan, router))
        { TransientRetryDelays = NoDelay, FallbackRouter = router, FallbackCandidates = () => new IVideoGenerationEngine[] { wan, veo, comfy } };
        var job = OutJob("over budget");
        q.Enqueue(new[] { job });
        await q.ProcessQueueAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(0, wan.Calls + veo.Calls + comfy.Calls);   // 프로바이더 호출 0 · 보조 엔진 우회 0
        Assert.Equal(BatchJobStatus.Failed, job.Status);
        Assert.False(job.IsQuarantined);                         // 엔진 결함이 아님 — 격리 금지
        Assert.Contains(EngineFallbackRouter.BudgetBlockPrefix, job.ErrorMessage, StringComparison.Ordinal);
        Assert.Null(MultiDurationPlanner.MetaOf(job, RenderQueueService.MetaEngineFallbackTried));
        Assert.Null(router.Snapshot("Wan"));                     // 헬스 감점 없음
        Assert.Equal(5, router.TodayPaidCalls);
    }

    [Fact]
    public async Task Queue_Budget_CountsEveryPaidSubmission_IncludingTransientRetry()
    {
        var router = new EngineFallbackRouter(HealthPath);
        var wan = new StubEngine("Wan", true, n => n == 1
            ? new WanGenerationResult(false, WanTaskStatus.Failed, null, "HTTP 503 Service Unavailable", null, TimeSpan.Zero)
            : new WanGenerationResult(true, WanTaskStatus.Succeeded, "https://example.invalid/ok.mp4", "ok", "t-ok", TimeSpan.FromSeconds(1)));
        using var q = new RenderQueueService(TimeSpan.Zero, autoStart: false, CloudAdapter(wan, router)) { TransientRetryDelays = NoDelay };
        var job = OutJob("retry counts");
        q.Enqueue(new[] { job });
        await q.ProcessQueueAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(BatchJobStatus.Completed, job.Status);
        Assert.Equal(2, wan.Calls);
        Assert.Equal(2, router.TodayPaidCalls);   // 재제출도 유료 호출 — 조용히 새지 않음
    }

    [Fact]
    public async Task Queue_Budget_StopsTransientRetryAtCap_MidJob()
    {
        var router = new EngineFallbackRouter(HealthPath) { DailyPaidCallLimit = 5 };
        for (var i = 0; i < 4; i++) router.TryReservePaidCall("Wan", out _);   // 1회 남음
        var wan = new StubEngine("Wan", true, _ => new WanGenerationResult(false, WanTaskStatus.Failed, null, "HTTP 503 Service Unavailable", null, TimeSpan.Zero));
        using var q = new RenderQueueService(TimeSpan.Zero, autoStart: false, CloudAdapter(wan, router)) { TransientRetryDelays = NoDelay };
        var job = OutJob("cap mid retry");
        q.Enqueue(new[] { job });
        await q.ProcessQueueAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(1, wan.Calls);   // 남은 1회만 제출 — 백오프 재시도는 상한에서 멈춤
        Assert.Equal(BatchJobStatus.Failed, job.Status);
        Assert.False(job.IsQuarantined);
        Assert.Contains(EngineFallbackRouter.BudgetBlockPrefix, job.ErrorMessage, StringComparison.Ordinal);
        Assert.Equal(5, router.TodayPaidCalls);
    }

    [Fact]
    public async Task Queue_QcSelfHeal_SkippedWhenCapped_KeepsClipInsteadOfRequeue()
    {
        var router = CappedRouter();
        var engine = new ScriptedEngine((n, job, _) =>
        {
            var output = Path.Combine(_dir, "clip_" + n.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".mp4");
            Directory.CreateDirectory(_dir);
            File.WriteAllBytes(output, new byte[] { 1 });
            job.Metadata = MultiDurationPlanner.WithMeta(job.Metadata, VideoEngineRenderExecutionEngine.MetaEngineKey, "Wan");
            return Task.FromResult(new RenderExecutionResult(true, RenderEngineKind.Cloud, output, "ok"));
        });
        using var q = new RenderQueueService(TimeSpan.Zero, autoStart: false, engine)
        {
            TransientRetryDelays = NoDelay, FallbackRouter = router,
            QualityProbe = (_, _) => Task.FromResult(new RenderQualityReport(true, RenderQualityDefect.Frozen, 5, "정지 화면")),
        };
        var job = Job("qc but capped");
        q.Enqueue(new[] { job });
        await q.ProcessQueueAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(1, engine.Calls);   // 재생성 Queued 복귀 없음(어차피 차단될 호출)
        Assert.Equal(BatchJobStatus.Completed, job.Status);
        Assert.StartsWith(RenderQueueService.QcBudgetSkippedPrefix, job.ErrorMessage, StringComparison.Ordinal);
        Assert.Contains("정지 화면", MultiDurationPlanner.MetaOf(job, RenderQueueService.MetaQcDegraded));
    }

    [Fact]
    public void Budget_UiAndDiWiring_SourceMarkers()
    {
        var root = FindRepoRoot();
        var ws = File.ReadAllText(Path.Combine(root, "PromptFlowStudio", "Blazor", "Pages", "Workspace.razor"));
        Assert.Contains("data-budget-pill=\"@(BudgetPillLevel())\"", ws, StringComparison.Ordinal);
        Assert.Contains("💰 @(_engineRouter.UsagePillLabel)", ws, StringComparison.Ordinal);
        Assert.Contains(".ws-eng-budget-warn", ws, StringComparison.Ordinal);
        Assert.Contains(".ws-eng-budget-cap", ws, StringComparison.Ordinal);
        var st = File.ReadAllText(Path.Combine(root, "PromptFlowStudio", "Blazor", "Pages", "Settings.razor"));
        Assert.Contains("data-budget-guard-card=\"1\"", st, StringComparison.Ordinal);
        Assert.Contains("@onclick=\"ResetBudgetCounter\"", st, StringComparison.Ordinal);
        Assert.Contains("Budget.OnChange += OnBudgetChanged", st, StringComparison.Ordinal);
        Assert.Contains("Budget.OnChange -= OnBudgetChanged", st, StringComparison.Ordinal);   // 구독/해제 쌍
        foreach (var file in new[] { Path.Combine("PromptFlowStudio", "MainForm.cs"), Path.Combine("PromptFlowStudio.Mobile", "MauiProgram.cs") })
        {
            var di = File.ReadAllText(Path.Combine(root, file));
            Assert.Contains("BudgetGuard = sp.GetRequiredService<PromptFlowStudio.Services.Render.EngineFallbackRouter>()", di, StringComparison.Ordinal);   // DI 패리티
        }
    }
}
