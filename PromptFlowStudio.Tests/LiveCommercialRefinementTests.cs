using PromptFlowStudio.Services.AI;
using PromptFlowStudio.Services.Batch;
using PromptFlowStudio.Services.Commercial;
using PromptFlowStudio.Services.Live;
using PromptFlowStudio.Services.Render;
using PromptFlowStudio.ViewModels;

namespace PromptFlowStudio.Tests;

/// <summary>
/// 24/7 AI 라이브 · 커머셜 브랜드 스튜디오 — 🧠 플루토 학습 메모리 결선 · 브랜드 아이덴티티 앵커 보존 · 24/7 링 버퍼/정지 · 감사 수정 회귀 잠금.
/// </summary>
[Trait("Category", "FastUnit")]
public class LiveCommercialRefinementTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pfs_livecomm_" + Guid.NewGuid().ToString("N"));
    private string MemPath => Path.Combine(_dir, PlutoVideoLearningMemoryService.FileName);

    public LiveCommercialRefinementTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private PlutoVideoLearningMemoryService TrainedMemory()
    {
        var m = new PlutoVideoLearningMemoryService(MemPath);
        m.RecordPositiveOutcome("lumiere sunscreen bottle commercial product spot", "lumiere sunscreen bottle commercial product spot, golden hour backlight glow");
        m.RecordPositiveOutcome("live commerce show host moisture cream", "live commerce show host moisture cream, soft beauty ring light");
        m.RecordFailureAndGetRefinement("moisture cream jar live commerce", PlutoFeedbackReason.LightingReadability);
        return m;
    }

    // ── 커머셜: 브랜드 앵커 + 플루토 ──

    [Fact]
    public void Commercial_PreservesBrandIdentityAnchors_AndAppliesPlutoRecipe()
    {
        using var q = new RenderQueueService(TimeSpan.Zero, autoStart: false);
        var vm = new CommercialStudioViewModel(new CommercialBrandService(), q, TrainedMemory())
        {
            BrandName = "Lumiere",
            ProductConcept = "sunscreen bottle",
            ProductColorMaterial = "matte white ceramic",
            LightingTone = "soft warm daylight",
            CtaText = "Shop now",
            SelectedFormat = CommercialAdFormat.Feed15s,
        };

        var pkg = vm.GenerateAdPrompt();

        Assert.Contains("identity lock across every shot: \"Lumiere\" product", pkg.Prompt);
        Assert.Contains("exact matte white ceramic color and material", pkg.Prompt);
        Assert.Contains("soft warm daylight lighting tone held constant", pkg.Prompt);
        Assert.Contains("beside CTA \"Shop now\"", pkg.Prompt);
        Assert.Contains("golden hour backlight glow", pkg.Prompt);   // 👍 학습 레시피가 seed 보다 우선 배정
        Assert.Equal(pkg.Prompt, pkg.Job.Prompt);
        var meta = pkg.Job.Metadata!;
        Assert.Equal("matte white ceramic", meta[CommercialBrandService.MetaProductLook]);
        Assert.Equal("soft warm daylight", meta[CommercialBrandService.MetaLightingTone]);
        Assert.Equal("commercial", meta[CommercialBrandService.MetaKind]);
        Assert.True(int.Parse(meta[PlutoStudioGuidance.MetaLearnedRules], System.Globalization.CultureInfo.InvariantCulture) >= 1);
        Assert.Contains("distorted face", meta[VideoEngineRenderExecutionEngine.MetaNegativePrompt]);   // seed 회피 네거티브 병합
        Assert.True(vm.LastGuidance.LearnedCount >= 1);
        Assert.StartsWith("🧠 Pluto 학습 ", vm.PlutoBadge);

        Assert.True(vm.ExportToRenderQueue());
        var job = Assert.Single(q.Queue);
        Assert.Contains("matte white ceramic", job.Prompt);
        Assert.Contains("Lumiere", job.Prompt);
    }

    [Fact]
    public void Commercial_WithoutMemory_KeepsLegacyPromptAndShowsDisconnectedBadge()
    {
        using var q = new RenderQueueService(TimeSpan.Zero, autoStart: false);
        var vm = new CommercialStudioViewModel(new CommercialBrandService(), q) { BrandName = "B", ProductConcept = "C" };
        var pkg = vm.GenerateAdPrompt();
        Assert.DoesNotContain("identity lock", pkg.Prompt);   // 앵커 미입력 → 기존 계약 유지
        Assert.False(pkg.Job.Metadata!.ContainsKey(PlutoStudioGuidance.MetaLearnedRules));
        Assert.Equal("🧠 Pluto 메모리 미연결", vm.PlutoBadge);
        Assert.False(vm.PlutoConnected);
    }

    [Fact]
    public void Guidance_ConflictingNegatives_AreDroppedInFavorOfBrandAnchors()
    {
        var g = new PlutoLearnedGuidance(new[] { "a" }, new[] { "white ceramic glare", "jump cut", "Lumiere logo" }, new[] { "r1" }, 1);
        var filtered = PlutoStudioGuidance.WithoutConflicts(g, new string?[] { "Lumiere", "white ceramic", null, " " });
        Assert.Equal(new[] { "jump cut" }, filtered.NegativeTerms);
        Assert.Same(g, PlutoStudioGuidance.WithoutConflicts(g, null));

        var meta = PlutoStudioGuidance.WithGuidanceMeta(new Dictionary<string, string> { ["k"] = "v" }, filtered);
        Assert.Equal("v", meta["k"]);
        Assert.Contains("jump cut", meta[VideoEngineRenderExecutionEngine.MetaNegativePrompt]);
        Assert.Equal("r1", meta[PlutoStudioGuidance.MetaRuleIds]);
        Assert.Empty(PlutoStudioGuidance.WithGuidanceMeta(null, PlutoLearnedGuidance.Empty));
    }

    [Fact]
    public void Guidance_LearnedAnchorsWinOverSeeds_AndApplyIsIdempotent()
    {
        var g = new PlutoLearnedGuidance(
            new[] { PromptPreflightDirector.SubjectAnchor, PromptPreflightDirector.CameraAnchor + ", steady", "golden hour glow" }, Array.Empty<string>(), new[] { "x" }, 1);
        var picked = PlutoStudioGuidance.PickAnchors(g);
        Assert.Equal("golden hour glow", picked[0]);
        Assert.Equal(PlutoStudioGuidance.MaxStudioAnchors, picked.Count);
        var once = PlutoStudioGuidance.ApplyAnchors("base, ", g);
        Assert.Equal(once, PlutoStudioGuidance.ApplyAnchors(once, g));
        Assert.Equal("base", PlutoStudioGuidance.ApplyAnchors("base, ", null));
        Assert.Same(PlutoLearnedGuidance.Empty, PlutoStudioGuidance.Resolve(null, "x"));
    }

    // ── 커머셜: 감사 수정 ──

    [Fact]
    public void Commercial_EditedInputsAfterSynthesis_AreReSynthesizedOnExport()
    {
        using var q = new RenderQueueService(TimeSpan.Zero, autoStart: false);
        var vm = new CommercialStudioViewModel(new CommercialBrandService(), q) { BrandName = "OldBrand", ProductConcept = "serum" };
        vm.GenerateAdPrompt();
        Assert.False(vm.IsPackageStale);
        vm.BrandName = "NewBrand";
        Assert.True(vm.IsPackageStale);

        Assert.True(vm.ExportToRenderQueue());
        var job = Assert.Single(q.Queue);
        Assert.Contains("NewBrand", job.Prompt);
        Assert.DoesNotContain("OldBrand", job.Prompt);
        Assert.False(vm.IsPackageStale);
    }

    [Fact]
    public void Commercial_ClearLogo_RemovesLogoFromNextJob()
    {
        using var q = new RenderQueueService(TimeSpan.Zero, autoStart: false);
        var vm = new CommercialStudioViewModel(new CommercialBrandService(), q) { BrandName = "B", LogoImagePath = @"C:\brand\logo.png" };
        Assert.False(vm.ClearLogo(@"C:\other\logo.png"));
        Assert.True(vm.ClearLogo(@"c:\BRAND\logo.png"));
        Assert.False(vm.ClearLogo());
        Assert.True(vm.ExportToRenderQueue());
        Assert.Equal("", q.Queue[0].Metadata![CommercialBrandService.MetaLogoPath]);
    }

    [Fact]
    public void OverlayArgs_NoLogoNoDisclaimer_ProducesValidPassthroughGraph()
    {
        var args = CommercialBrandService.BuildOverlayArgs("in.mp4", null, null, null, WatermarkPlacement.BottomRight, "out.mp4");
        var fc = args[Array.IndexOf(args, "-filter_complex") + 1];
        Assert.Equal("[0:v]null[vout]", fc);
        var withLogo = CommercialBrandService.BuildOverlayArgs("in.mp4", "logo.png", null, null, WatermarkPlacement.TopLeft, "out.mp4");
        Assert.EndsWith(";[v1]null[vout]", withLogo[Array.IndexOf(withLogo, "-filter_complex") + 1]);
        Assert.Null(CommercialBrandService.CleanAnchor("  \" \u0001 "));
        Assert.Equal(80, CommercialBrandService.CleanAnchor(new string('x', 200))!.Length);
    }

    // ── 24/7 라이브 ──

    [Fact]
    public void Live_DispatchInheritsPlutoRecipeAndAvoidance()
    {
        using var q = new RenderQueueService(TimeSpan.Zero, autoStart: false);
        using var vm = new LiveStudioViewModel(new LiveStudioHostService(), q, TrainedMemory())
        {
            ProductName = "moisture cream",
            SellingPointsInput = "72h hydration",
        };
        Assert.True(vm.BuildPitchSequence());
        Assert.True(vm.LearnedGuidance.LearnedCount >= 1);

        Assert.True(vm.SendToRenderQueue(vm.Segments[0]));
        var job = Assert.Single(q.Queue);
        Assert.StartsWith(vm.Segments[0].VisualPrompt, job.Prompt);
        Assert.Contains("soft beauty ring light", job.Prompt);
        Assert.Contains("underexposed", job.Metadata![VideoEngineRenderExecutionEngine.MetaNegativePrompt]);   // 👎 조명 회피
        Assert.Equal("live.segment", job.Metadata["kind"]);

        Assert.True(vm.SendOnAirLoopToRenderQueue());
        var loop = q.Queue[1];
        Assert.EndsWith("first and last frame identical for perfect loop, no text", loop.Prompt);
        Assert.Equal("true", loop.Metadata!["loop"]);
        Assert.True(loop.Metadata.ContainsKey(PlutoStudioGuidance.MetaLearnedRules));
    }

    [Fact]
    public void Live_OnAirHistory_IsBoundedRingBuffer_NewestFirst()
    {
        using var q = new RenderQueueService(TimeSpan.Zero, autoStart: false);
        using var vm = new LiveStudioViewModel(new LiveStudioHostService(), q) { ProductName = "P" };
        vm.BuildPitchSequence();
        for (var i = 0; i < LiveStudioViewModel.MaxOnAirHistory * 4 + 7; i++) vm.Advance();

        Assert.Equal(LiveStudioViewModel.MaxOnAirHistory, vm.OnAirHistoryCount);
        var recent = vm.RecentOnAir(5);
        Assert.Equal(5, recent.Count);
        Assert.Equal(vm.ActiveSegment!.Kind, recent[0].Kind);
        Assert.Equal(vm.ActiveSegment.Phase, recent[0].Phase);
        Assert.True(recent[0].At >= recent[4].At);
        Assert.Equal(LiveStudioViewModel.MaxOnAirHistory, vm.RecentOnAir(10_000).Count);
        Assert.Empty(vm.RecentOnAir(-1));
    }

    [Fact]
    public void Live_StartStop_IsIdempotent_DebouncesDoubleClick_AndIgnoresStaleTicks()
    {
        using var q = new RenderQueueService(TimeSpan.Zero, autoStart: false);
        var vm = new LiveStudioViewModel(new LiveStudioHostService(), q) { ProductName = "P" };

        Assert.True(vm.StartLiveStream());
        Assert.False(vm.StartLiveStream());          // 중복 시작 차단
        Assert.True(vm.IsLiveStreaming);
        Assert.Equal(5, vm.Segments.Count);          // 피치 자동 생성
        Assert.True(vm.TickCount >= 1);

        Assert.True(vm.ToggleLiveStream());           // 중단
        Assert.False(vm.ToggleLiveStream());          // 400ms 내 재클릭 무시 → 즉시 재시작 사고 방지
        Assert.False(vm.IsLiveStreaming);

        var ticks = vm.TickCount;
        vm.OnTick(new object());                      // 낡은/외부 세션 틱
        vm.OnTick(null);
        Assert.Equal(ticks, vm.TickCount);
        Assert.False(vm.StopLiveStream());

        vm.Dispose();
        vm.Dispose();
        Assert.False(vm.StartLiveStream());          // 해제 후 시작 불가 — 백그라운드 타이머 누수 0
        Assert.False(vm.IsLiveStreaming);
    }

    [Fact]
    public void Live_OnAirLoopPrompt_KeepsLoopTailUnderTruncation()
    {
        var huge = new List<LivePitchSegment>
        {
            new() { Phase = LivePitchPhase.Hook, VisualPrompt = new string('h', 700) },
            new() { Phase = LivePitchPhase.SolutionIntro, VisualPrompt = new string('s', 700) },
        };
        var p = LiveStudioViewModel.BuildOnAirLoopPrompt("P", huge);
        Assert.True(p.Length <= 800);
        Assert.EndsWith("first and last frame identical for perfect loop, no text", p);
    }
}
