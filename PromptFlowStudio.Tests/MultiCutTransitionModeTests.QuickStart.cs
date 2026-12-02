using PromptFlowStudio.Services.Batch;
using PromptFlowStudio.Services.Render;
using PromptFlowStudio.Services.Storyboard;
using PromptFlowStudio.ViewModels;

namespace PromptFlowStudio.Tests;

/// <summary>
/// 🎬 스토리보드 2단계 워크플로우 — 입력 판별(URL · 로컬 영상 · 텍스트) · 텍스트 → 3컷 × 5초 덱(↩ 되돌리기) ·
/// 엔진 준비도 배너 · 일시정지 큐 즉시 재개 · 3컷 그룹 자동 합본 · 진행 라벨 · 기본 화면 고급 패널 접힘.
/// </summary>
public partial class MultiCutTransitionModeTests
{
    [Theory]
    [InlineData(null, QuickStartInputKind.Empty)]
    [InlineData("   ", QuickStartInputKind.Empty)]
    [InlineData("https://youtu.be/dQw4w9WgXcQ", QuickStartInputKind.YouTubeUrl)]
    [InlineData("youtube.com/watch?v=dQw4w9WgXcQ&t=90", QuickStartInputKind.YouTubeUrl)]
    [InlineData(@"D:\clips\tower night.mp4", QuickStartInputKind.LocalVideo)]
    [InlineData("\"C:\\v\\a.MOV\"", QuickStartInputKind.LocalVideo)]
    [InlineData("clip.webm", QuickStartInputKind.LocalVideo)]
    [InlineData("ANG Technology 신사옥 블루아워 야경 15초 홍보 영상", QuickStartInputKind.TextPrompt)]
    [InlineData("내 영상 final.mp4 처럼 만들어줘", QuickStartInputKind.TextPrompt)]
    [InlineData("https://evil.example.com/watch?v=dQw4w9WgXcQ", QuickStartInputKind.TextPrompt)]
    public void QuickStart_Detect_ClassifiesInput(string? input, QuickStartInputKind expected)
        => Assert.Equal(expected, StoryboardQuickStart.Detect(input));

    [Fact]
    public void QuickStart_TextPlan_Builds3x5sDeck_AndUndoRestores()
    {
        Assert.False(StoryboardQuickStart.BuildTextPlan("  ").Ok);
        var plan = StoryboardQuickStart.BuildTextPlan("ANG Technology 신사옥 블루아워 야경 15초 홍보 영상");
        Assert.True(plan.Ok);
        Assert.Equal(HighlightRemixMode.TextOnly, plan.Mode);
        Assert.Equal(StoryboardQuickStart.CutCount, plan.Cuts.Length);
        Assert.All(plan.Cuts, c => { Assert.Null(c.ReferenceImagePath); Assert.Contains("ANG Technology", c.Prompt, StringComparison.Ordinal); });

        using var vm = new StoryboardViewModel(new StoryboardSequencerService());
        vm.AddCut();
        var before = vm.Cuts.ToArray();
        Assert.True(vm.ApplyHighlightRemix(plan));
        Assert.Equal(3, vm.Cuts.Count);
        Assert.Equal(15f, vm.TotalDurationSec, 3);
        Assert.True(vm.CanUndoSeries);
        Assert.True(vm.UndoSeriesAutopilot());
        Assert.Equal(before, vm.Cuts.ToArray());
    }

    [Fact]
    public void QuickStart_Evaluate_BlocksWithActionableMessages()
    {
        Assert.Equal(QuickStartBlock.Busy, StoryboardQuickStart.Evaluate(true, 3, 0, true));
        Assert.Equal(QuickStartBlock.EmptyDeck, StoryboardQuickStart.Evaluate(false, 0, 0, true));
        Assert.Equal(QuickStartBlock.EmptyPrompt, StoryboardQuickStart.Evaluate(false, 3, 1, true));
        Assert.Equal(QuickStartBlock.EngineNotReady, StoryboardQuickStart.Evaluate(false, 3, 0, false));
        Assert.Equal(QuickStartBlock.None, StoryboardQuickStart.Evaluate(false, 3, 0, true));
        Assert.Null(StoryboardQuickStart.BlockMessage(QuickStartBlock.None));
        Assert.Null(StoryboardQuickStart.BlockMessage(QuickStartBlock.Busy));
        Assert.Contains("API 키", StoryboardQuickStart.BlockMessage(QuickStartBlock.EngineNotReady), StringComparison.Ordinal);

        Assert.False(StoryboardQuickStart.IsEngineReady(mockMode: false, activeEngineEnabled: false, cloudConfigured: false));
        Assert.True(StoryboardQuickStart.IsEngineReady(false, false, cloudConfigured: true));
        Assert.True(StoryboardQuickStart.IsEngineReady(false, true, false));
        Assert.True(StoryboardQuickStart.IsEngineReady(mockMode: true, false, false));
        Assert.True(StoryboardQuickStart.IsEngineReady(false, null, false));   // 선택기 미등록(모바일) → 큐 폴백 위임
    }

    [Fact]
    public async Task QuickStart_EnsureQueueRunning_ResumesPausedQueue_AndProcessesCuts()
    {
        using var q = new RenderQueueService(TimeSpan.Zero, autoStart: true);
        q.PauseQueue();
        q.Enqueue(new[] { new BatchRenderJob { Prompt = "a" }, new BatchRenderJob { Prompt = "b" } });
        await Task.Delay(50);
        Assert.All(q.Snapshot(), j => Assert.Equal(BatchJobStatus.Queued, j.Status));   // 일시정지 — 0/2 정체 재현

        Assert.True(StoryboardQuickStart.EnsureQueueRunning(q));
        Assert.False(q.IsPaused);
        Assert.False(StoryboardQuickStart.EnsureQueueRunning(q));   // 이미 실행 중 — 무동작

        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (DateTime.UtcNow < deadline && Array.Exists(q.Snapshot(), j => j.Status is BatchJobStatus.Queued or BatchJobStatus.Processing))
            await Task.Delay(25);
        Assert.All(q.Snapshot(), j => Assert.NotEqual(BatchJobStatus.Queued, j.Status));
    }

    [Fact]
    public void QuickStart_AutoStitch_Accepts3CutGroup_AndProgressLabels()
    {
        var paths = new string[3];
        for (var i = 0; i < 3; i++) { paths[i] = Path.Combine(_dir, "qs" + i + ".mp4"); File.WriteAllBytes(paths[i], new byte[] { 1 }); }
        var cuts = new[] { new StoryboardStitchCut(paths[0], "a", 5), new StoryboardStitchCut(paths[1], "b", 5), new StoryboardStitchCut(paths[2], "c", 5) };
        Assert.True(StoryboardQuickStart.ShouldAutoStitch(cuts, 3));
        Assert.False(StoryboardQuickStart.ShouldAutoStitch(cuts, 4));
        Assert.False(StoryboardQuickStart.ShouldAutoStitch(cuts[..1], 1));
        Assert.False(StoryboardQuickStart.ShouldAutoStitch(new[] { cuts[0], cuts[1], new StoryboardStitchCut(Path.Combine(_dir, "missing.mp4"), null, 5) }, 3));
        Assert.False(StoryboardStitchService.ShouldAutoStitch(cuts));   // 레거시 4컷 판정 불변

        Assert.True(StoryboardQuickStart.IsGroupComplete(3, 3));
        Assert.False(StoryboardQuickStart.IsGroupComplete(3, 2));
        Assert.False(StoryboardQuickStart.IsGroupComplete(1, 1));
        Assert.Equal("생성 중 1/3컷...", StoryboardQuickStart.ProgressLabel(3, 0, false, false));
        Assert.Equal("생성 중 3/3컷...", StoryboardQuickStart.ProgressLabel(3, 2, false, false));
        Assert.StartsWith("🎞️", StoryboardQuickStart.ProgressLabel(3, 3, true, false), StringComparison.Ordinal);
        Assert.Equal("✅ 15초 영상 완성!", StoryboardQuickStart.ProgressLabel(3, 3, false, true));
        Assert.Equal(0, StoryboardQuickStart.ProgressPercent(3, 0, false, false));
        Assert.Equal(60, StoryboardQuickStart.ProgressPercent(3, 2, false, false));
        Assert.Equal(95, StoryboardQuickStart.ProgressPercent(3, 3, true, false));
        Assert.Equal(100, StoryboardQuickStart.ProgressPercent(3, 3, false, true));
    }

    [Fact]
    public void QuickStart_StoryboardPage_HeroFirst_AdvancedCollapsedByDefault_AndWiresRenderKick()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !File.Exists(Path.Combine(d.FullName, "Launcher.csproj"))) d = d.Parent;
        var root = d?.FullName ?? throw new InvalidOperationException("repo root not found");
        var sb = File.ReadAllText(Path.Combine(root, "PromptFlowStudio", "Blazor", "Pages", "Storyboard.razor"));

        Assert.Contains("private bool _showAdvancedPanels;", sb, StringComparison.Ordinal);   // 기본 false(닫힘)
        var hero = sb.IndexOf("data-storyboard-hero=\"1\"", StringComparison.Ordinal);
        var adv = sb.IndexOf("@if (_showAdvancedPanels)", StringComparison.Ordinal);
        var milestone = sb.IndexOf("class=\"sb-milestone\"", StringComparison.Ordinal);
        var grid = sb.IndexOf("<div class=\"sb-grid\">", StringComparison.Ordinal);
        Assert.True(hero > 0 && adv > hero && milestone > adv, "히어로 카드가 고급 패널(아기 프리셋 등)보다 위에 있어야 함");
        Assert.True(sb.LastIndexOf("@if (_showAdvancedPanels)", grid, StringComparison.Ordinal) > milestone, "레거시 그리드는 고급 패널 펼침 시에만 렌더");
        Assert.Contains("✨ 15초 시퀀스 자동 구성", sb, StringComparison.Ordinal);
        Assert.Contains("🎬 지금 바로 동영상 생성", sb, StringComparison.Ordinal);
        Assert.Contains("StoryboardQuickStart.EnsureQueueRunning(RenderQueue)", sb, StringComparison.Ordinal);
        Assert.Contains("StoryboardQuickStart.IsGroupComplete(_stitchTotal, _stitchDone)", sb, StringComparison.Ordinal);
        Assert.Contains("data-cut-detail=", sb, StringComparison.Ordinal);
        Assert.Contains("✅ 15초 영상 완성!", sb, StringComparison.Ordinal);
        Assert.Contains("settings?tab=loginbg&bg=", sb.Replace("SettingsRoute + \"?tab=loginbg&bg=\"", "settings?tab=loginbg&bg=", StringComparison.Ordinal), StringComparison.Ordinal);
    }
}
