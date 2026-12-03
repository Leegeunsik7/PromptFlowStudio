using PromptFlowStudio.Services.Batch;
using PromptFlowStudio.Services.Render;

namespace PromptFlowStudio.Tests;

/// <summary>
/// ⚡ 클라우드 병렬 렌더 — Cloud/Mock 최대 3 동시 · 로컬 GPU 1(직렬) · 체인 컷 직렬 보장 · 그룹 중지 시 병렬 작업 전부 취소 · 라이브 병렬 표시.
/// </summary>
public partial class RenderQueueResilienceTests
{
    /// <summary>진입 수 · 최대 동시 수 기록 — 목표 동시 수에 닿거나 타임아웃 시 해제.</summary>
    private sealed class GateEngine(int releaseAt, int holdMs = 400) : IRenderExecutionEngine
    {
        private int _inFlight;
        public int MaxInFlight;
        public int Calls;
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool IsAvailable => true;
        public string EngineKind => RenderEngineKind.Cloud;

        public async Task<RenderExecutionResult> ExecuteAsync(BatchRenderJob job, IProgress<int> progress, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            var now = Interlocked.Increment(ref _inFlight);
            int seen;
            while ((seen = Volatile.Read(ref MaxInFlight)) < now && Interlocked.CompareExchange(ref MaxInFlight, now, seen) != seen) { }
            if (now >= releaseAt) _release.TrySetResult();
            try { await Task.WhenAny(_release.Task, Task.Delay(holdMs, ct)).ConfigureAwait(false); ct.ThrowIfCancellationRequested(); }
            finally { Interlocked.Decrement(ref _inFlight); }
            return new RenderExecutionResult(true, RenderEngineKind.Cloud, null, "ok");
        }
    }

    [Theory]
    [InlineData("Cloud", 3)]
    [InlineData("Mock", 3)]
    [InlineData("ComfyUI", 1)]
    [InlineData(null, 1)]
    public void Parallel_ConcurrencyFor_CloudThree_LocalOne(string? mode, int expected)
    {
        Assert.Equal(3, RenderQueueService.MaxConcurrentCloudJobs);
        Assert.Equal(expected, RenderQueueService.ConcurrencyFor(mode));
    }

    [Fact]
    public void Parallel_CurrentConcurrency_ClampsAndIsolatesProviderErrors()
    {
        using var q = new RenderQueueService(TimeSpan.Zero, autoStart: false);
        Assert.Equal(1, q.CurrentConcurrency());                     // 미구성 = 직렬
        q.ConcurrencyProvider = () => 9;
        Assert.Equal(RenderQueueService.MaxConcurrentCloudJobs, q.CurrentConcurrency());
        q.ConcurrencyProvider = () => 0;
        Assert.Equal(1, q.CurrentConcurrency());
        q.ConcurrencyProvider = () => throw new InvalidOperationException("boom");
        Assert.Equal(1, q.CurrentConcurrency());
    }

    [Fact]
    public async Task Parallel_CloudMode_Runs3CutsConcurrently()
    {
        var engine = new GateEngine(releaseAt: 3);
        using var q = new RenderQueueService(TimeSpan.Zero, autoStart: true, engine) { ConcurrencyProvider = () => RenderQueueService.ConcurrencyFor(RenderEngineKind.Cloud) };
        q.Enqueue(new[] { Job("c1"), Job("c2"), Job("c3") });
        await WaitUntil(() => Array.TrueForAll(q.Snapshot(), j => j.Status == BatchJobStatus.Completed), 20000);
        Assert.Equal(3, engine.MaxInFlight);
        Assert.Equal(3, engine.Calls);
        await WaitUntil(() => !q.IsWorkerRunning, 5000);
        Assert.Equal(0, q.ActiveJobCount);
    }

    [Fact]
    public async Task Parallel_LocalGpuMode_StaysSerial()
    {
        var engine = new GateEngine(releaseAt: 3);
        using var q = new RenderQueueService(TimeSpan.Zero, autoStart: true, engine) { ConcurrencyProvider = () => RenderQueueService.ConcurrencyFor(RenderEngineKind.ComfyUi) };
        q.Enqueue(new[] { Job("l1"), Job("l2"), Job("l3") });
        await WaitUntil(() => Array.TrueForAll(q.Snapshot(), j => j.Status == BatchJobStatus.Completed), 20000);
        Assert.Equal(1, engine.MaxInFlight);
        Assert.Equal(3, engine.Calls);
    }

    [Fact]
    public async Task Parallel_CancelJobGroup_CancelsEveryRunningCut()
    {
        var engine = new GateEngine(releaseAt: 99, holdMs: 30000);   // 해제 없음 — 취소로만 종료
        using var q = new RenderQueueService(TimeSpan.Zero, autoStart: false, engine) { ConcurrencyProvider = () => 3 };
        const string group = "sb-par-1";
        var jobs = new BatchRenderJob[3];
        for (var i = 0; i < 3; i++) jobs[i] = new BatchRenderJob { Prompt = "p" + i.ToString(System.Globalization.CultureInfo.InvariantCulture), CutIndex = i + 1, StitchGroupId = group };
        q.Enqueue(jobs);
        using var cts = new CancellationTokenSource();
        var worker = q.ProcessQueueAsync(cts.Token);
        await WaitUntil(() => q.ActiveJobCount == 3, 5000);
        Assert.Equal(3, q.CancelJobGroup(group));
        await worker.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.All(q.Snapshot(), j => Assert.Equal(BatchJobStatus.Cancelled, j.Status));
        Assert.Equal(0, q.ActiveJobCount);
    }

    [Fact]
    public void Parallel_LiveLine_ShowsConcurrentProgress()
    {
        const string group = "sb-live-par";
        var now = DateTimeOffset.UtcNow;
        var jobs = new BatchRenderJob[3];
        for (var i = 0; i < 3; i++)
            jobs[i] = new BatchRenderJob { Prompt = "x", CutIndex = i + 1, StitchGroupId = group, EngineKind = RenderEngineKind.Cloud };
        jobs[0].Status = BatchJobStatus.Completed;
        jobs[1].Status = BatchJobStatus.Processing; jobs[1].StartedAtUtc = now.AddSeconds(-42);
        jobs[2].Status = BatchJobStatus.Processing; jobs[2].StartedAtUtc = now.AddSeconds(-30);
        var s = StoryboardQuickStart.BuildLiveStatus(jobs, group, now);
        Assert.Equal(2, s.ActiveCount);
        Assert.Equal(42, s.ElapsedSec);                                   // 가장 먼저 시작한 컷 기준
        var line = StoryboardQuickStart.LiveLine(s);
        Assert.Contains("2컷 동시 생성 중... (완료 1/3 · 경과 42초)", line, StringComparison.Ordinal);
        Assert.StartsWith("[" + StoryboardQuickStart.EngineLabel(RenderEngineKind.Cloud) + "]", line, StringComparison.Ordinal);

        jobs[2].Status = BatchJobStatus.Queued;                            // 단일 진행 — 기존 문구 유지
        Assert.Contains("2/3컷 생성 중", StoryboardQuickStart.LiveLine(StoryboardQuickStart.BuildLiveStatus(jobs, group, now)), StringComparison.Ordinal);
    }
}
