using PromptFlowStudio.Services.Gallery;
using PromptFlowStudio.Services.Storyboard;
using PromptFlowStudio.ViewModels;

namespace PromptFlowStudio.Tests;

/// <summary>🧬 스타일 가져오기 → 4컷 성장 일기(스토리보드) 1클릭 적용 · 비소비 최근 스타일 핸드오프 회귀.</summary>
public partial class WorkspaceRehydrationTests
{
    private static WorkspaceRehydration.StyleClonePayload StoryStyle(string tail = "soft pastel watercolor, warm golden light", string? cue = "gentle film grain", long seed = 0, string aspect = "9:16")
        => new(@"C:\out\a.mp4", "pastel_01", "baby first steps, " + tail, "baby first steps", tail, aspect,
            aspect == "9:16" ? WorkspaceRehydration.SizePortrait : WorkspaceRehydration.SizeLandscape,
            PromptFlowStudio.Services.Render.VideoDurationMode.Sec5_Single, "", "Wan26", cue, seed, true, 0);

    [Fact]
    [Trait("Category", "FastUnit")]
    public void StoryboardStyle_EmptyDeck_ExpandsFourCuts_WithStyleCue_AndSeed()
    {
        using var vm = new StoryboardViewModel(new StoryboardSequencerService());
        var n = vm.ApplyStyleClone(StoryStyle(seed: 4242));

        Assert.Equal(4, n);
        Assert.Equal(4, vm.Cuts.Count);
        Assert.Equal(4242, vm.MasterSeed);
        foreach (var c in vm.Cuts)
        {
            Assert.EndsWith("soft pastel watercolor, warm golden light, gentle film grain", c.RawPrompt, StringComparison.Ordinal);
            Assert.Contains("baby first steps", c.RawPrompt, StringComparison.Ordinal);
        }
        Assert.Equal("pastel_01", vm.AppliedStyle!.SourceTitle);
    }

    [Fact]
    [Trait("Category", "FastUnit")]
    public void StoryboardStyle_ReapplyIsIdempotent_ReplaceDoesNotAccumulate_ClearRestoresBody()
    {
        using var vm = new StoryboardViewModel(new StoryboardSequencerService());
        vm.AddCut("cut one body");
        vm.AddCut("cut two body");
        vm.ApplyStyleClone(StoryStyle());
        var once = vm.Cuts[0].RawPrompt;
        vm.ApplyStyleClone(StoryStyle());
        Assert.Equal(once, vm.Cuts[0].RawPrompt);   // 재적용 멱등

        vm.ApplyStyleClone(StoryStyle("neon cyberpunk night", cue: null));
        Assert.Equal("cut one body, neon cyberpunk night", vm.Cuts[0].RawPrompt);   // 이전 스타일 접미 교체 · 누적 없음
        Assert.Null(vm.MasterSeed);                                                     // 랜덤 시드 복제는 기존 시드 정책 유지

        Assert.True(vm.ClearAppliedStyle());
        Assert.Equal("cut one body", vm.Cuts[0].RawPrompt);
        Assert.Equal("cut two body", vm.Cuts[1].RawPrompt);
        Assert.Null(vm.AppliedStyle);
        Assert.Equal(0, vm.ApplyStyleClone(null));
    }

    [Fact]
    [Trait("Category", "FastUnit")]
    public void StoryboardStyle_Suffix_DedupesCue_AndIsBounded()
    {
        Assert.Equal("a, b", StoryboardViewModel.StyleSuffixOf(StoryStyle("a, b", cue: "b")));   // 꼬리에 이미 있는 학습 단서 생략
        var longTail = string.Join(", ", Enumerable.Repeat("cinematic dreamy pastel detail", 20));
        var s = StoryboardViewModel.StyleSuffixOf(StoryStyle(longTail, cue: null));
        Assert.True(s.Length <= StoryboardViewModel.MaxStyleSuffixChars);
        Assert.False(s.EndsWith(",", StringComparison.Ordinal));
        Assert.Equal("body", StoryboardViewModel.ApplyStyleSuffix("body", ""));
        Assert.Equal("style", StoryboardViewModel.ApplyStyleSuffix("", "style"));
        Assert.Equal("middle style text, end", StoryboardViewModel.StripStyleSuffix("middle style text, end", "style text"));   // 본문 중간 일치는 보존
    }

    [Fact]
    [Trait("Category", "FastUnit")]
    public void StoryboardStyle_AspectMapsToExportResolution_KeepingQualityWhenSameOrientation()
    {
        Assert.Equal("1080x1920", StoryboardViewModel.StyleResolutionFor("9:16", "1920x1080"));
        Assert.Equal("720x1280", StoryboardViewModel.StyleResolutionFor("9:16", "720x1280"));
        Assert.Equal("1920x1080", StoryboardViewModel.StyleResolutionFor("16:9", "1080x1920"));
        Assert.Equal("1280x720", StoryboardViewModel.StyleResolutionFor("16:9", "1280x720"));
        Assert.Equal("1080x1920", StoryboardViewModel.StyleResolutionFor("1:1", "1080x1920"));   // 프리셋 없는 비율 = 유지
    }

    [Fact]
    [Trait("Category", "FastUnit")]
    public void StoryboardStyle_RecentClone_SurvivesWorkspaceTake_AndExpires()
    {
        long now = 1_000;
        var svc = new GalleryMediaService { ClockMs = () => now };
        Assert.Null(svc.PeekRecentStyleClone());
        svc.QueueStyleClone(StoryStyle());
        Assert.NotNull(svc.TakePendingStyleClone());      // 작업실 1회 소비
        Assert.NotNull(svc.PeekRecentStyleClone());       // 스토리보드는 여전히 가져올 수 있음
        Assert.NotNull(svc.PeekRecentStyleClone());       // 비소비
        now += (long)GalleryMediaService.RecentStyleCloneTtl.TotalMilliseconds + 1;
        Assert.Null(svc.PeekRecentStyleClone());
    }

    [Fact]
    public void StoryboardStyle_PageWiresImportButton_AndResolution()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "Launcher.csproj"))) root = root.Parent;
        var sb = File.ReadAllText(Path.Combine(root!.FullName, "PromptFlowStudio", "Blazor", "Pages", "Storyboard.razor"));
        Assert.Contains("data-storyboard-import-style=\"1\"", sb, StringComparison.Ordinal);
        Assert.Contains("🧬 스타일 가져오기", sb, StringComparison.Ordinal);
        Assert.Contains("GalleryMedia.PeekRecentStyleClone()", sb, StringComparison.Ordinal);
        Assert.Contains("_project.ExportResolution = res;", sb, StringComparison.Ordinal);
        Assert.Contains("Vm.PullFromProject();   // 🍼", sb, StringComparison.Ordinal);
    }
}
