using PromptFlowStudio.Services.Batch;
using PromptFlowStudio.Services.Render;

namespace PromptFlowStudio.Tests;

/// <summary>
/// 🚀 원클릭 제작 — 렌더 큐 워커 즉시 기동(WakeWorker) · 유휴/일시정지 무동작 · 연속 적재 시 세대 가드(정체 0) · 라이브 진단 기본값.
/// </summary>
public partial class RenderQueueResilienceTests
{
    [Fact]
    public async Task WakeWorker_StartsIdleWorker_AndIsNoOpWhenPausedOrEmpty()
    {
        using var q = new RenderQueueService(TimeSpan.Zero, autoStart: true);
        Assert.False(q.WakeWorker());   // 대기 작업 없음
        Assert.False(q.IsWorkerRunning);
        Assert.Null(q.LastWorkerError);

        q.PauseQueue();
        q.Enqueue(new[] { Job("a"), Job("b"), Job("c") });
        Assert.False(q.WakeWorker());   // 일시정지 — 깨우지 않음(재개는 사용자/EnsureQueueRunning 몫)
        Assert.All(q.Snapshot(), j => Assert.Equal(BatchJobStatus.Queued, j.Status));

        Assert.True(StoryboardQuickStart.EnsureQueueRunning(q));
        await WaitUntil(() => Array.TrueForAll(q.Snapshot(), j => j.Status == BatchJobStatus.Completed), 20000);
        await WaitUntil(() => !q.IsWorkerRunning, 5000);
        Assert.False(q.WakeWorker());   // 전부 완료 — 무동작
    }

    [Fact]
    public async Task Worker_BackToBackEnqueue_NeverStallsQueuedCuts()
    {
        using var q = new RenderQueueService(TimeSpan.Zero, autoStart: true);
        for (var round = 0; round < 12; round++)
        {
            q.Enqueue(new[] { Job("r" + round.ToString(System.Globalization.CultureInfo.InvariantCulture)) });
            if ((round & 1) == 0) await Task.Yield();   // 워커 종료 직후 재적재 경합 유도
        }
        await WaitUntil(() => Array.TrueForAll(q.Snapshot(), j => j.Status == BatchJobStatus.Completed), 20000);
        Assert.Equal(12, q.Snapshot().Length);
        await WaitUntil(() => !q.IsWorkerRunning, 5000);   // 세대 가드 — 실행 플래그가 남아 다음 적재를 막지 않음
        q.Enqueue(new[] { Job("late") });
        await WaitUntil(() => Array.TrueForAll(q.Snapshot(), j => j.Status == BatchJobStatus.Completed), 20000);
    }

    [Fact]
    public async Task LiveStatus_TracksStoryboardGroup_FromQueuedToCompleted()
    {
        using var q = new RenderQueueService(TimeSpan.FromMilliseconds(5), autoStart: true);
        q.PauseQueue();
        const string group = "sb-live-1";
        var jobs = new BatchRenderJob[3];
        for (var i = 0; i < 3; i++) jobs[i] = new BatchRenderJob { Prompt = "cut" + i.ToString(System.Globalization.CultureInfo.InvariantCulture), CutIndex = i + 1, StitchGroupId = group };
        q.Enqueue(jobs);

        var s0 = StoryboardQuickStart.BuildLiveStatus(q.Snapshot(), group, DateTimeOffset.UtcNow);
        Assert.Equal(3, s0.Total);
        Assert.True(StoryboardQuickStart.LooksStalled(s0));   // 대기 3 · 처리 0 — 폴링이 워커 깨우기 대상
        Assert.StartsWith("⏳", StoryboardQuickStart.LiveLine(s0), StringComparison.Ordinal);

        StoryboardQuickStart.EnsureQueueRunning(q);
        await WaitUntil(() => StoryboardQuickStart.BuildLiveStatus(q.Snapshot(), group, DateTimeOffset.UtcNow).Done == 3, 20000);
        var s1 = StoryboardQuickStart.BuildLiveStatus(q.Snapshot(), group, DateTimeOffset.UtcNow);
        Assert.False(StoryboardQuickStart.LooksStalled(s1));
        Assert.Null(s1.Error);
        Assert.Equal("✅ 3/3컷 생성 완료 — 최종 MP4 저장 · 검증 중...", StoryboardQuickStart.LiveLine(s1));   // 최종 파일 검증 전 「렌더 완료」 단정 금지
    }
}
