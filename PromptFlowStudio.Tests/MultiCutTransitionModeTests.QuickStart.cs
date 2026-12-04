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

    private static string ReadStoryboardPage()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !File.Exists(Path.Combine(d.FullName, "Launcher.csproj"))) d = d.Parent;
        var root = d?.FullName ?? throw new InvalidOperationException("repo root not found");
        return File.ReadAllText(Path.Combine(root, "PromptFlowStudio", "Blazor", "Pages", "Storyboard.razor"));
    }

    [Fact]
    public void QuickStart_StoryboardPage_HeroFirst_AdvancedShowsOnly3Cards_AndWiresRenderKick()
    {
        var sb = ReadStoryboardPage();

        Assert.Contains("private bool _showAdvancedPanels;", sb, StringComparison.Ordinal);   // 기본 false(닫힘)
        Assert.Contains("private static readonly bool ShowLegacyPanels = false;", sb, StringComparison.Ordinal);
        var hero = sb.IndexOf("data-storyboard-hero=\"1\"", StringComparison.Ordinal);
        var adv = sb.IndexOf("@if (_showAdvancedPanels)", StringComparison.Ordinal);
        var cards = sb.IndexOf("data-storyboard-advanced-cards=\"3\"", StringComparison.Ordinal);
        var legacy = sb.IndexOf("@if (ShowLegacyPanels)", StringComparison.Ordinal);
        var milestone = sb.IndexOf("class=\"sb-milestone\"", StringComparison.Ordinal);
        var grid = sb.IndexOf("<div class=\"sb-grid\">", StringComparison.Ordinal);
        Assert.True(hero > 0 && adv > hero && cards > adv && legacy > cards && milestone > legacy, "히어로 → 고급 설정 3카드 → 레거시(숨김) 순서");
        Assert.True(sb.LastIndexOf("@if (ShowLegacyPanels)", grid, StringComparison.Ordinal) > milestone, "레거시 그리드는 UI 비노출 게이트 하");
        Assert.Equal(3, CountOf(sb, "data-adv-card="));
        Assert.Contains("16:9 가로 (로그인 배경·PC)", sb, StringComparison.Ordinal);
        Assert.Contains("9:16 세로 (쇼츠·릴스)", sb, StringComparison.Ordinal);
        Assert.Contains("15초 (3컷×5초)", sb, StringComparison.Ordinal);
        Assert.Contains("20초 (4컷×5초)", sb, StringComparison.Ordinal);
        Assert.Contains("📝 자동 자막 입히기", sb, StringComparison.Ordinal);
        Assert.Contains("🎵 BGM 파일 추가", sb, StringComparison.Ordinal);
        Assert.Contains("💾 저장", sb, StringComparison.Ordinal);
        Assert.Contains("📂 불러오기", sb, StringComparison.Ordinal);

        Assert.Contains("컷 프롬프트 미리 구성", sb, StringComparison.Ordinal);
        Assert.Contains("\"🚀 원클릭 \"", sb, StringComparison.Ordinal);
        Assert.Contains("\" 영상 바로 제작\"", sb, StringComparison.Ordinal);
        Assert.Contains("@onclick=\"AutoPipelineAsync\"", sb, StringComparison.Ordinal);
        Assert.Contains("StoryboardQuickStart.EnsureQueueRunning(RenderQueue)", sb, StringComparison.Ordinal);
        Assert.Contains("StoryboardQuickStart.IsFinalizeReady(_stitchTotal, _stitchDone)", sb, StringComparison.Ordinal);   // 1컷 포함 최종 마무리
        Assert.Contains("new PeriodicTimer(PromptFlowStudio.Services.Render.StoryboardQuickStart.LivePollInterval)", sb, StringComparison.Ordinal);
        Assert.Contains("RenderQueue.WakeWorker();", sb, StringComparison.Ordinal);
        Assert.Contains("await InvokeAsync(StateHasChanged);", sb, StringComparison.Ordinal);
        Assert.Contains("StopLivePoll();   // 🚀", sb, StringComparison.Ordinal);   // Dispose 해제
        Assert.Contains("data-qs-error=\"1\"", sb, StringComparison.Ordinal);
        Assert.Contains("⏹ 중지", sb, StringComparison.Ordinal);
        Assert.Contains("RenderQueue.CancelJobGroup(g)", sb, StringComparison.Ordinal);
        Assert.Contains("data-cut-detail=", sb, StringComparison.Ordinal);
        Assert.Contains("✅ 15초 영상 완성!", sb, StringComparison.Ordinal);
        Assert.Contains("▶ 바로 재생", sb, StringComparison.Ordinal);
        Assert.Contains("🖼️ 로그인 배경으로 적용", sb, StringComparison.Ordinal);
        Assert.Contains("📁 결과 폴더 열기", sb, StringComparison.Ordinal);
        Assert.Contains("TryStitchWithExtrasAsync(group, _autoStitchCts.Token)", sb, StringComparison.Ordinal);
        Assert.Contains("settings?tab=loginbg&bg=", sb.Replace("SettingsRoute + \"?tab=loginbg&bg=\"", "settings?tab=loginbg&bg=", StringComparison.Ordinal), StringComparison.Ordinal);
    }

    private static int CountOf(string s, string token)
    {
        var n = 0;
        for (var i = s.IndexOf(token, StringComparison.Ordinal); i >= 0; i = s.IndexOf(token, i + token.Length, StringComparison.Ordinal)) n++;
        return n;
    }

    [Fact]
    public void QuickStart_AutoPipeline_ComposeDecision_AndCutCountPlans()
    {
        const string theme = "ANG Technology 신사옥 블루아워 야경";
        Assert.True(StoryboardQuickStart.NeedsCompose(theme, null, 0, 3));          // 빈 덱 → 구성
        Assert.True(StoryboardQuickStart.NeedsCompose(theme, "다른 주제", 3, 3));   // 새 입력 → 재구성
        Assert.False(StoryboardQuickStart.NeedsCompose(theme, theme, 3, 3));       // 같은 입력 — 사용자 수정본 그대로 전송
        Assert.False(StoryboardQuickStart.NeedsCompose("  " + theme + " ", theme, 3, 3));
        Assert.True(StoryboardQuickStart.NeedsCompose(theme, theme, 3, 4));        // 20초 선택 → 4컷 재구성
        Assert.False(StoryboardQuickStart.NeedsCompose("", null, 3, 3));           // 입력 없이 수동 덱 → 그대로
        Assert.False(StoryboardQuickStart.NeedsCompose("https://youtu.be/dQw4w9WgXcQ", "https://youtu.be/dQw4w9WgXcQ", 3, 4));   // 리믹스는 3컷 고정

        Assert.Equal("15초", StoryboardQuickStart.DurationLabel(3));
        Assert.Equal("20초", StoryboardQuickStart.DurationLabel(4));
        Assert.Equal(3, StoryboardQuickStart.NormalizeCutCount(0));
        Assert.Equal(4, StoryboardQuickStart.NormalizeCutCount(9));

        var p3 = StoryboardQuickStart.BuildTextPlan(theme, 3);
        Assert.Equal(3, p3.Cuts.Length);
        var p4 = StoryboardQuickStart.BuildTextPlan(theme, 4);
        Assert.True(p4.Ok);
        Assert.Equal(4, p4.Cuts.Length);
        Assert.Equal(4, p4.Cuts[3].CutIndex);
        Assert.Contains("ANG Technology", p4.Cuts[3].Prompt, StringComparison.Ordinal);
        Assert.False(StoryboardQuickStart.BuildTextPlan(" ", 4).Ok);

        using var vm = new StoryboardViewModel(new StoryboardSequencerService());
        Assert.True(vm.ApplyHighlightRemix(p4));
        Assert.Equal(20f, vm.TotalDurationSec, 3);
    }

    [Fact]
    public void QuickStart_LiveStatus_ReportsEngineStepElapsedAndErrors()
    {
        var now = new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);
        const string g = "grp";
        var snap = new[]
        {
            new BatchRenderJob { StitchGroupId = g, CutIndex = 1, Status = BatchJobStatus.Processing, EngineKind = RenderEngineKind.Cloud, ProgressPercent = 40, StartedAtUtc = now.AddSeconds(-18) },
            new BatchRenderJob { StitchGroupId = g, CutIndex = 2, Status = BatchJobStatus.Queued },
            new BatchRenderJob { StitchGroupId = g, CutIndex = 3, Status = BatchJobStatus.Queued },
            new BatchRenderJob { StitchGroupId = "other", Status = BatchJobStatus.Completed },
        };
        var s = StoryboardQuickStart.BuildLiveStatus(snap, g, now);
        Assert.Equal(3, s.Total);
        Assert.Equal(1, s.ActiveCut);
        Assert.Equal(18, s.ElapsedSec);
        Assert.Equal("[Wan 클라우드] 1/3컷 생성 중... (경과 18초 · 40%)", StoryboardQuickStart.LiveLine(s));
        Assert.False(StoryboardQuickStart.LooksStalled(s));

        snap[0].Status = BatchJobStatus.Failed;
        snap[0].ErrorMessage = "HTTP 401 — API 키가 유효하지 않습니다";
        var f = StoryboardQuickStart.BuildLiveStatus(snap, g, now);
        Assert.Equal(1, f.Failed);
        Assert.Equal("HTTP 401 — API 키가 유효하지 않습니다", f.Error);   // 엔진/API 오류 즉시 노출
        Assert.True(StoryboardQuickStart.LooksStalled(f));               // 남은 대기 컷 — 워커 깨우기 대상

        var other = new[]
        {
            new BatchRenderJob { StitchGroupId = "prev", Status = BatchJobStatus.Processing },
            new BatchRenderJob { StitchGroupId = g, CutIndex = 1, Status = BatchJobStatus.Queued },
        };
        var w = StoryboardQuickStart.BuildLiveStatus(other, g, now);
        Assert.True(w.WaitingOnOther);
        Assert.False(StoryboardQuickStart.LooksStalled(w));
        Assert.Contains("앞선 렌더", StoryboardQuickStart.LiveLine(w), StringComparison.Ordinal);

        Assert.Equal(0, StoryboardQuickStart.BuildLiveStatus(snap, null, now).Total);
        Assert.Equal("대기 중", StoryboardQuickStart.LiveLine(default));
        Assert.Equal("로컬 ComfyUI", StoryboardQuickStart.EngineLabel(RenderEngineKind.ComfyUi));
    }
}
