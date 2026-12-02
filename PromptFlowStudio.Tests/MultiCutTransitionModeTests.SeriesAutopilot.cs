using PromptFlowStudio.Services.Batch;
using PromptFlowStudio.Services.Prompt;
using PromptFlowStudio.Services.Render;
using PromptFlowStudio.Services.Storyboard;
using PromptFlowStudio.ViewModels;

namespace PromptFlowStudio.Tests;

/// <summary>🎬 시리즈 자동 구성(기승전결 · 한/영 캡션 · 800자 예산 · 결정성) · ↩ 되돌리기 · 🔗 연속 프레임 체이닝 메타 · 💰 사전 경고 · 🎯 누락 참조 이미지.</summary>
public partial class MultiCutTransitionModeTests
{
    private const string Anchor = "toddler girl, yellow raincoat, red boots";

    [Fact]
    public void SeriesPlanner_FourCuts_FollowsBeats_WithBilingualCaptions_AndAnchorFirst()
    {
        var plan = SeriesAutopilotPlanner.Plan(Anchor, "비 오는 날 잃어버린 강아지를 찾아 나선 꼬마", 4);
        Assert.True(plan.Ok);
        Assert.True(plan.PremiseIsKorean);
        Assert.Equal(new[] { SeriesBeat.Setup, SeriesBeat.Escalation, SeriesBeat.Climax, SeriesBeat.Resolution }, plan.Cuts.Select(c => c.Beat).ToArray());
        Assert.Equal(new[] { 1, 2, 3, 4 }, plan.Cuts.Select(c => c.CutIndex).ToArray());
        foreach (var c in plan.Cuts)
        {
            Assert.StartsWith(Anchor + ", ", c.Prompt);
            Assert.True(c.Prompt.Length <= SeriesAutopilotPlanner.MaxCutPromptChars);
            Assert.False(MultiCutContinuity.HasShotScale(c.Prompt));            // 샷 리듬은 Apply 몫
            Assert.True(SeriesAutopilotPlanner.ContainsHangul(c.CaptionKo));
            Assert.False(SeriesAutopilotPlanner.ContainsHangul(c.CaptionEn));
            Assert.Equal(c.CaptionKo + "\n" + c.CaptionEn, c.Caption);
        }
        Assert.Equal("비 오는 날 잃어버린 강아지를 찾아 나선 꼬마", plan.Cuts[0].CaptionKo);   // 한국어 전제 = 1컷 한국어 캡션
        Assert.Equal(plan.Cuts.Length, plan.Cuts.Select(c => c.Prompt).Distinct().Count());   // 비트마다 다른 연출
    }

    [Fact]
    public void SeriesPlanner_ThreeCuts_SkipsEscalation_EnglishPremise_AndClampsCount()
    {
        var plan = SeriesAutopilotPlanner.Plan(Anchor, "a lost puppy on a rainy day", 3);
        Assert.Equal(new[] { SeriesBeat.Setup, SeriesBeat.Climax, SeriesBeat.Resolution }, plan.Cuts.Select(c => c.Beat).ToArray());
        Assert.False(plan.PremiseIsKorean);
        Assert.Equal("a lost puppy on a rainy day", plan.Cuts[0].CaptionEn);
        Assert.Equal(3, SeriesAutopilotPlanner.Plan(Anchor, "x", 1).Cuts.Length);
        Assert.Equal(4, SeriesAutopilotPlanner.Plan(Anchor, "x", 9).Cuts.Length);
    }

    [Fact]
    public void SeriesPlanner_RejectsEmpty_SanitizesControlChars_AndIsDeterministic()
    {
        Assert.False(SeriesAutopilotPlanner.Plan("  ", "premise", 4).Ok);
        Assert.False(SeriesAutopilotPlanner.Plan(Anchor, "\t\r\n ", 4).Ok);
        Assert.Empty(SeriesAutopilotPlanner.Plan(null, null, 4).Cuts);

        var dirty = SeriesAutopilotPlanner.Plan("girl\u0000 in​ coat", "rainy\r\nday\tquest", 4);
        Assert.True(dirty.Ok);
        Assert.Equal("girl in coat", dirty.Anchor);
        Assert.Equal("rainy day quest", dirty.Premise);

        var a = SeriesAutopilotPlanner.Plan(Anchor, "same premise", 4);
        var b = SeriesAutopilotPlanner.Plan(Anchor, "same premise", 4);
        Assert.Equal(a.Cuts.Select(c => c.Prompt), b.Cuts.Select(c => c.Prompt));
    }

    [Fact]
    public void SeriesPlanner_LongInputs_StayWithinWanLimit_AfterContinuityApply()
    {
        var longAnchor = string.Join(" ", Enumerable.Repeat("wearing a very long embroidered hanbok jacket in a sunny park", 10));
        var longPremise = string.Join(" ", Enumerable.Repeat("an epic adventure across the misty mountains", 10));
        var plan = SeriesAutopilotPlanner.Plan(longAnchor, longPremise, 4);
        Assert.True(plan.Ok);
        Assert.True(plan.Anchor.Length <= SeriesAutopilotPlanner.MaxAnchorChars);
        Assert.True(plan.Premise.Length <= SeriesAutopilotPlanner.MaxPremiseLength);

        using var vm = new StoryboardViewModel(new StoryboardSequencerService());
        vm.ApplySeriesAutopilot(null, longAnchor, longPremise, 4);
        var jobs = vm.BuildRenderJobs();
        Assert.Equal(4, jobs.Length);
        Assert.All(jobs, j => Assert.True(j.Prompt.Length <= SeriesAutopilotPlanner.WanPromptLimit, j.Prompt.Length.ToString(System.Globalization.CultureInfo.InvariantCulture)));
    }

    [Fact]
    public void ApplySeries_FromVaultSlot_PopulatesDeck_PinsSeed_AndSharesAnchor()
    {
        using var vm = new StoryboardViewModel(new StoryboardSequencerService());
        var slot = new CharacterSlotApplication("하린", Anchor + ", soft overcast", "soft overcast", 777, null, false);
        var plan = vm.ApplySeriesAutopilot(slot, "ignored custom anchor", "rainy day puppy quest", 4);
        Assert.True(plan.Ok);
        Assert.Equal(4, vm.Cuts.Count);
        Assert.Equal(777L, vm.MasterSeed);
        Assert.Equal("하린", vm.AppliedCharacterSlot);
        Assert.Equal(Anchor + ", soft overcast", vm.SubjectIdentity);
        Assert.Equal(new long[] { 777, 778, 779, 780 }, vm.Cuts.Select(c => c.Seed).ToArray());
        Assert.All(vm.Cuts, c => Assert.Equal(Anchor + ", soft overcast", c.SubjectIdentity));
        Assert.All(vm.Cuts, c => Assert.False(string.IsNullOrWhiteSpace(c.Caption)));
        Assert.Equal(new long[] { 777, 778, 779, 780 }, vm.BuildRenderJobs().Select(j => j.Seed).ToArray());

        // 슬롯 시드 없음 → 결정적 시드(같은 입력 = 같은 시드)
        using var vm2 = new StoryboardViewModel(new StoryboardSequencerService());
        using var vm3 = new StoryboardViewModel(new StoryboardSequencerService());
        vm2.ApplySeriesAutopilot(null, Anchor, "premise", 3);
        vm3.ApplySeriesAutopilot(null, Anchor, "premise", 3);
        Assert.NotNull(vm2.MasterSeed);
        Assert.Equal(vm2.MasterSeed, vm3.MasterSeed);
        Assert.Equal(3, vm2.Cuts.Count);
    }

    [Fact]
    public void ApplySeries_FailedPlan_LeavesDeckUntouched_AndUndoRestoresUserCuts()
    {
        using var vm = NewDeck(2);
        vm.SubjectIdentity = null;
        var before = vm.Cuts.ToArray();
        Assert.Equal(2, vm.SeriesOverwriteCount);

        Assert.False(vm.ApplySeriesAutopilot(null, null, "premise", 4).Ok);   // 앵커 없음
        Assert.Equal(before, vm.Cuts.ToArray());
        Assert.False(vm.CanUndoSeries);

        Assert.True(vm.ApplySeriesAutopilot(null, Anchor, "premise", 4).Ok);
        Assert.True(vm.CanUndoSeries);
        Assert.Equal(4, vm.Cuts.Count);
        Assert.Equal(Anchor, vm.SubjectIdentity);

        Assert.True(vm.UndoSeriesAutopilot());
        Assert.Null(vm.SubjectIdentity);
        Assert.Equal(before, vm.Cuts.ToArray());
        Assert.Equal(new[] { "shot 1", "shot 2" }, vm.Cuts.Select(c => c.RawPrompt).ToArray());
        Assert.Equal(new[] { 1, 2 }, vm.Cuts.Select(c => c.CutIndex).ToArray());
        Assert.Equal(11L, vm.MasterSeed);
        Assert.False(vm.CanUndoSeries);
        Assert.False(vm.UndoSeriesAutopilot());
    }

    [Fact]
    public void ApplySeries_KeepsExistingMasterSeed_WhenSlotHasNoSeed()
    {
        using var vm = NewDeck(1);   // MasterSeed = 11
        Assert.True(vm.ApplySeriesAutopilot(null, Anchor, "premise", 4).Ok);
        Assert.Equal(11L, vm.MasterSeed);
        Assert.Equal(new long[] { 11, 12, 13, 14 }, vm.BuildRenderJobs().Select(j => j.Seed).ToArray());
    }

    [Fact]
    public void ChainLastFrame_WritesChainTransition_OnlyWhenEnabledAndMultiCut()
    {
        using var vm = NewDeck(3);
        Assert.All(vm.BuildRenderJobs(), j => Assert.Equal(CutTransitionMode.IndependentHardCut, MultiDurationPlanner.TransitionOf(j)));   // 기본 = 독립 하드 컷

        vm.ChainLastFrame = true;
        var jobs = vm.BuildRenderJobs();
        Assert.All(jobs, j => Assert.Equal(CutTransitionMode.LastFrameChain, MultiDurationPlanner.TransitionOf(j)));
        Assert.All(jobs, j => Assert.False(string.IsNullOrWhiteSpace(j.Prompt)));
        Assert.Equal("shot 2", MultiCutContinuity.EditablePromptOf(jobs[1]));   // ✏️ 인라인 수정 원문 메타 유지

        using var single = NewDeck(1);
        single.ChainLastFrame = true;
        Assert.Equal(CutTransitionMode.IndependentHardCut, MultiDurationPlanner.TransitionOf(single.BuildRenderJobs()[0]));
    }

    [Fact]
    public void StoryboardChain_TargetsNextQueuedCutOfSameGroup_AndSkipsDurationGroups()
    {
        using var vm = NewDeck(3);
        vm.ChainLastFrame = true;
        using var q = new RenderQueueService(TimeSpan.Zero, autoStart: false);
        Assert.Equal(3, vm.DispatchToRenderQueue(q));
        var snap = q.Snapshot();
        var byIdx = snap.OrderBy(j => j.CutIndex).ToArray();
        Assert.All(byIdx, j => Assert.True(MultiCutContinuity.ShouldChainStoryboardCut(j)));
        Assert.Same(byIdx[1], MultiCutContinuity.FindNextGroupCut(snap, byIdx[0]));
        Assert.Same(byIdx[2], MultiCutContinuity.FindNextGroupCut(snap, byIdx[1]));
        Assert.Null(MultiCutContinuity.FindNextGroupCut(snap, byIdx[2]));
        Assert.Null(MultiCutContinuity.FindNextGroupCut(null, byIdx[0]));

        // 다른 그룹 컷은 건너뜀
        using var vm2 = new StoryboardViewModel(new StoryboardSequencerService()) { MasterSeed = 99L };
        vm2.AddCut("other group cut a"); vm2.AddCut("other group cut b");
        vm2.ChainLastFrame = true;
        Assert.Equal(2, vm2.DispatchToRenderQueue(q));
        var all = q.Snapshot();
        Assert.Equal(5, all.Length);
        Assert.Same(byIdx[1], MultiCutContinuity.FindNextGroupCut(all, byIdx[0]));

        // 듀레이션 그룹(StitchGroupId) · 하드 컷 · 그룹 없음 = 스토리보드 체인 대상 아님(기존 경로 담당 · 중복 주입 방지)
        var duration = new BatchRenderJob { Prompt = "p", CutIndex = 1, StitchGroupId = "g", Metadata = byIdx[0].Metadata };
        Assert.False(MultiCutContinuity.ShouldChainStoryboardCut(duration));
        Assert.False(MultiCutContinuity.ShouldChainStoryboardCut(new BatchRenderJob { Prompt = "p", CutIndex = 1, Metadata = MultiCutContinuity.WithHardCut(null) }));
        Assert.False(MultiCutContinuity.ShouldChainStoryboardCut(new BatchRenderJob { Prompt = "p", CutIndex = 1, Metadata = MultiDurationPlanner.WithTransition(null, CutTransitionMode.LastFrameChain) }));
        Assert.False(MultiCutContinuity.ShouldChainStoryboardCut(null));
    }

    [Fact]
    public async Task StoryboardChain_WithoutStitcherOrOutput_IsNoOp()
    {
        using var vm = NewDeck(2);
        vm.ChainLastFrame = true;
        using var q = new RenderQueueService(TimeSpan.Zero, autoStart: false);
        vm.DispatchToRenderQueue(q);
        var snap = q.Snapshot().OrderBy(j => j.CutIndex).ToArray();
        await q.ChainStoryboardCutAsync(snap[0], CancellationToken.None);   // 스티처 미결선 · 산출물 없음 → 예외 없이 무동작
        Assert.Null(snap[1].ReferenceImagePath);
    }

    [Fact]
    public void BudgetShortfall_WarnsOnlyWhenRemainingBelowCutCount()
    {
        Assert.Null(StoryboardViewModel.BudgetShortfallWarning(null, 4));   // 무제한/강제 OFF
        Assert.Null(StoryboardViewModel.BudgetShortfallWarning(4, 4));
        Assert.Null(StoryboardViewModel.BudgetShortfallWarning(0, 0));
        var w = StoryboardViewModel.BudgetShortfallWarning(2, 4);
        Assert.NotNull(w);
        Assert.Contains("2회", w);
        Assert.Contains("4개", w);
        Assert.Contains("0회", StoryboardViewModel.BudgetShortfallWarning(-3, 4));
        Assert.False(EngineFallbackRouter.IsBudgetBlockMessage(w));   // 경고 문구가 차단 메시지로 오분류되지 않음
    }

    [Fact]
    public void MissingAnchorImage_IsReported_AndDroppedOnlyWhenRequested()
    {
        using var vm = NewDeck(2);
        var project = new StoryboardProject { AnchorImagePath = Path.Combine(Path.GetTempPath(), "pfs_missing_" + Guid.NewGuid().ToString("N") + ".png") };
        vm.AttachProject(project);
        Assert.Equal(project.AnchorImagePath, vm.MissingAnchorImagePath());

        using var q1 = new RenderQueueService(TimeSpan.Zero, autoStart: false);
        Assert.Equal(2, vm.DispatchToRenderQueue(q1));   // 기본: 경로 유지(기존 계약)
        Assert.All(q1.Snapshot(), j => Assert.Equal(project.AnchorImagePath, j.ReferenceImagePath));

        using var q2 = new RenderQueueService(TimeSpan.Zero, autoStart: false);
        Assert.Equal(2, vm.DispatchToRenderQueue(q2, dropMissingReference: true));
        Assert.All(q2.Snapshot(), j => Assert.Null(j.ReferenceImagePath));

        project.AnchorImagePath = null;
        Assert.Null(vm.MissingAnchorImagePath());
    }
}
