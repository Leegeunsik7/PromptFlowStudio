using PromptFlowStudio.Services.Batch;
using PromptFlowStudio.Services.Render;
using PromptFlowStudio.Services.Storyboard;
using PromptFlowStudio.ViewModels;

namespace PromptFlowStudio.Tests;

/// <summary>
/// 🧪 실 URL(youtu.be) → 15초 E2E 검증에서 드러난 회귀 2건.
///   ① yt-dlp 부재 폴백이 3컷 모두 같은 썸네일 1장을 앵커로 써서 거의 동일한 15초가 나오던 문제 → hq1/hq2/hq3 자동 프레임 컷별 배정.
///   ② 스토리보드 전송 그룹은 메타(stitch.group)에만 기록되는데 라이브 상태 · ⏹ 그룹 취소가 StitchGroupId 만 비교 → 0컷("대기 중") · 중지 무효.
/// </summary>
public partial class MultiCutTransitionModeTests
{
    [Fact]
    public async Task YouTubeRemix_ThumbnailFallback_AssignsDistinctAutoFramesPerCut_AndFallsBackPerCut()
    {
        using var fx = new RemixFixture();
        RemixFetcher fetch = (u, _, _) =>
        {
            if (u.Host == "www.youtube.com") return Task.FromResult<byte[]?>("{\"title\":\"R&D HQ\"}"u8.ToArray());
            if (u.AbsolutePath.EndsWith("maxresdefault.jpg", StringComparison.Ordinal)) return Task.FromResult<byte[]?>(null);   // 실측: 404
            return Task.FromResult<byte[]?>(Jpeg());
        };
        var plan = await fx.Service(ytdlp: false, fetch: fetch).FromYouTubeAsync("https://youtu.be/" + VideoId, "blue-hour drone hyperlapse, no text");
        Assert.True(plan.Ok, plan.Message);
        Assert.Equal(HighlightRemixMode.YouTubeThumbnail, plan.Mode);
        Assert.Equal(new[] { "frame1.jpg", "frame2.jpg", "frame3.jpg" }, plan.Cuts.Select(c => Path.GetFileName(c.ReferenceImagePath!)).ToArray());
        Assert.All(plan.Cuts, c => Assert.True(File.Exists(c.ReferenceImagePath)));

        // hq2 만 실패 → 그 컷만 대표 썸네일, 나머지는 자기 프레임
        using var fx2 = new RemixFixture();
        RemixFetcher partial = (u, _, _) =>
            u.Host == "www.youtube.com" ? Task.FromResult<byte[]?>("{\"title\":\"R&D HQ\"}"u8.ToArray())
            : u.AbsolutePath.EndsWith("/hq2.jpg", StringComparison.Ordinal) ? Task.FromResult<byte[]?>(Jpeg(1000))
            : Task.FromResult<byte[]?>(Jpeg());
        var p2 = await fx2.Service(ytdlp: false, fetch: partial).FromYouTubeAsync("https://youtu.be/" + VideoId, null);
        Assert.Equal(new[] { "frame1.jpg", "thumb.jpg", "frame3.jpg" }, p2.Cuts.Select(c => Path.GetFileName(c.ReferenceImagePath!)).ToArray());

        // 대표 썸네일 없이 자동 프레임만 성공해도 앵커 모드 유지
        using var fx3 = new RemixFixture();
        RemixFetcher framesOnly = (u, _, _) =>
            u.AbsolutePath.Contains("/hq", StringComparison.Ordinal) && !u.AbsolutePath.EndsWith("hqdefault.jpg", StringComparison.Ordinal)
                ? Task.FromResult<byte[]?>(Jpeg()) : Task.FromResult<byte[]?>(null);
        var p3 = await fx3.Service(ytdlp: false, fetch: framesOnly).FromYouTubeAsync("https://youtu.be/" + VideoId, null);
        Assert.Equal(HighlightRemixMode.YouTubeThumbnail, p3.Mode);
        Assert.All(p3.Cuts, c => Assert.True(File.Exists(c.ReferenceImagePath)));
    }

    [Fact]
    public void StoryboardDispatch_LiveStatusAndGroupCancel_TrackMetadataGroup()
    {
        var plan = StoryboardQuickStart.BuildTextPlan("coastal R&D headquarters at blue hour");
        Assert.True(plan.Ok, plan.Message);
        using var vm = new StoryboardViewModel(new StoryboardSequencerService());
        Assert.True(vm.ApplyHighlightRemix(plan));
        using var q = new RenderQueueService(TimeSpan.Zero, autoStart: false);
        Assert.Equal(3, vm.DispatchToRenderQueue(q));
        var g = vm.LastDispatchGroupId!;
        Assert.All(q.Snapshot(), j => Assert.Null(j.StitchGroupId));   // 전송 그룹은 메타 전용(듀레이션 그룹 자동 합본과 분리)
        Assert.All(q.Snapshot(), j => Assert.True(FFmpegVideoStitchService.IsInGroup(j, g)));
        Assert.False(FFmpegVideoStitchService.IsInGroup(q.Snapshot()[0], "other"));
        Assert.False(FFmpegVideoStitchService.IsInGroup(q.Snapshot()[0], null));

        var now = DateTimeOffset.UtcNow;
        var s = StoryboardQuickStart.BuildLiveStatus(q.Snapshot(), g, now);
        Assert.Equal(3, s.Total);   // 이전: 0 → "대기 중" 고정 · 라이브 폴링 즉시 종료
        Assert.NotEqual("대기 중", StoryboardQuickStart.LiveLine(s));

        var snap = q.Snapshot();
        snap[0].Status = BatchJobStatus.Completed;
        snap[1].Status = BatchJobStatus.Completed;
        snap[2].Status = BatchJobStatus.Completed;
        var done = StoryboardQuickStart.BuildLiveStatus(snap, g, now);
        Assert.Equal(3, done.Done);
        Assert.True(StoryboardQuickStart.IsGroupComplete(done.Total, done.Done));

        snap[0].Status = snap[1].Status = snap[2].Status = BatchJobStatus.Queued;
        Assert.Equal(3, q.CancelJobGroup(g));   // ⏹ 중지 — 이전: 0컷 취소
        Assert.All(q.Snapshot(), j => Assert.Equal(BatchJobStatus.Cancelled, j.Status));
        Assert.Equal(3, StoryboardQuickStart.BuildLiveStatus(q.Snapshot(), g, now).Failed);
    }
}
