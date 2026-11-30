using System.Net;
using System.Net.Http;
using System.Text;
using PromptFlowStudio.Services.AI;
using PromptFlowStudio.Services.Pluto;

namespace PromptFlowStudio.Tests;

/// <summary>🧠 플루토 자기학습 비디오 디렉터 메모리 — 격리 경로 영속 · 👎 회피 규칙 → 프리플라이트 반영 · 👍 강화 · Pluto 9/6/2 · DI 패리티.</summary>
[Trait("Category", "FastUnit")]
public class PlutoVideoLearningMemoryTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pfs_pluto_learn_" + Guid.NewGuid().ToString("N"));
    private string MemPath => Path.Combine(_dir, PlutoVideoLearningMemoryService.FileName);

    public PlutoVideoLearningMemoryTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private const string Toddler = "a toddler runs across the park chasing soap bubbles";
    private const string ToddlerSimilar = "toddler chasing bubbles in a sunny park";
    private const string Unrelated = "matte black wireless earbuds rotate on a marble pedestal";

    [Fact]
    public void SeedsPersist_AndSaveLoad_RoundTripsInIsolatedPath()
    {
        var a = new PlutoVideoLearningMemoryService(MemPath);
        Assert.True(File.Exists(MemPath));
        Assert.NotEqual(PlutoVideoLearningMemoryService.DefaultPath(), a.FilePath);
        var seeds = a.Snapshot();
        Assert.Contains(seeds, r => r.Id == "seed-subject");
        Assert.Contains(seeds, r => r.Id == "seed-ambient" && r.AmbientOnly);
        Assert.Equal(0, a.LearnedRuleCount);

        a.RecordFailureAndGetRefinement(Toddler, PlutoFeedbackReason.BodyMotionDistortion);
        a.RecordPositiveOutcome(Unrelated, Unrelated + ", soft studio rim light, slow turntable reveal");

        var b = new PlutoVideoLearningMemoryService(MemPath);   // 새 인스턴스 = 재시작
        Assert.Equal(2, b.LearnedRuleCount);
        var avoid = Assert.Single(b.Snapshot(), r => r.Kind == "avoid");
        Assert.Equal("인체/동작 왜곡", avoid.Reason);
        Assert.Contains("toddler", avoid.Keywords);
        var recipe = Assert.Single(b.Snapshot(), r => r.Kind == "recipe");
        Assert.Contains("soft studio rim light", recipe.PromptAnchor);
        Assert.Equal(seeds.Count + 2, b.Snapshot().Count);   // seed 중복 없음
    }

    [Fact]
    public void CorruptFile_FallsBackToSeeds_WithoutThrowing()
    {
        File.WriteAllText(MemPath, "{ not json");
        var m = new PlutoVideoLearningMemoryService(MemPath);
        Assert.Contains(m.Snapshot(), r => r.Id == "seed-physics");
        Assert.Equal(0, m.LearnedRuleCount);
    }

    [Fact]
    public void FailureFeedback_ChangesSubsequentPreflight_ForSimilarPromptsOnly()
    {
        var m = new PlutoVideoLearningMemoryService(MemPath);
        var (anchor, neg) = PlutoVideoLearningMemoryService.AvoidanceFor(PlutoFeedbackReason.BodyMotionDistortion);

        var before = PromptPreflightDirector.RefineLocal(ToddlerSimilar, 5, "16:9", false, null, m.GetLearnedGuidanceForPrompt(ToddlerSimilar));
        Assert.Equal(0, before.LearnedRulesApplied);
        Assert.DoesNotContain(anchor, before.RefinedPrompt);

        var immediate = m.RecordFailureAndGetRefinement(Toddler, "👎 어색함 · 인체/동작 왜곡", 5, "16:9", false);
        Assert.Contains(anchor, immediate.RefinedPrompt);
        foreach (var t in neg) Assert.Contains(t, immediate.MergedNegative);
        Assert.Equal(1, immediate.LearnedRulesApplied);

        var after = PromptPreflightDirector.RefineLocal(ToddlerSimilar, 5, "16:9", false, null, m.GetLearnedGuidanceForPrompt(ToddlerSimilar));
        Assert.Equal(1, after.LearnedRulesApplied);
        Assert.Contains(anchor, after.RefinedPrompt);
        Assert.Contains("deformed body", after.MergedNegative);
        Assert.Contains(PromptPreflightDirector.LearnedLabel(1), after.SummaryKo);
        Assert.NotEqual(before.RefinedPrompt, after.RefinedPrompt);

        // 멱등 — 보정본 재투입 시 학습 앵커 중복 없음
        var again = PromptPreflightDirector.RefineLocal(after.RefinedPrompt, 5, "16:9", false, after.MergedNegative, m.GetLearnedGuidanceForPrompt(ToddlerSimilar));
        Assert.Equal(1, CountOf(again.RefinedPrompt, anchor));

        // 무관 프롬프트에는 학습 회피 규칙 미적용
        var other = PromptPreflightDirector.RefineLocal(Unrelated, 5, "16:9", false, null, m.GetLearnedGuidanceForPrompt(Unrelated));
        Assert.Equal(0, other.LearnedRulesApplied);
        Assert.DoesNotContain(anchor, other.RefinedPrompt);
    }

    [Fact]
    public void RepeatedFailure_StrengthensSameRule_InsteadOfDuplicating()
    {
        var m = new PlutoVideoLearningMemoryService(MemPath);
        m.RecordFailureAndGetRefinement(Toddler, PlutoFeedbackReason.FramingJump);
        m.RecordFailureAndGetRefinement(ToddlerSimilar, PlutoFeedbackReason.FramingJump);
        var avoid = Assert.Single(m.Snapshot(), r => r.Kind == "avoid");
        Assert.Equal(2, avoid.Hits);
        Assert.Equal(2.0, avoid.Weight);
        m.RecordFailureAndGetRefinement(Toddler, PlutoFeedbackReason.LightingReadability);   // 다른 사유 → 별도 규칙
        Assert.Equal(2, m.LearnedRuleCount);
    }

    [Fact]
    public void PositiveOutcome_ReinforcesRecipe_AndInjectsItIntoSimilarPrompts()
    {
        var m = new PlutoVideoLearningMemoryService(MemPath);
        var id = m.RecordPositiveOutcome(Toddler, Toddler + ", warm backlit golden hour haze, shallow depth of field");
        Assert.NotNull(id);
        var r1 = Assert.Single(m.Snapshot(), r => r.Id == id);
        Assert.Equal(1.0, r1.Weight);

        var id2 = m.RecordPositiveOutcome(ToddlerSimilar, null);   // 유사 프롬프트 재성공 → 같은 레시피 강화
        Assert.Equal(id, id2);
        var r2 = Assert.Single(m.Snapshot(), r => r.Id == id);
        Assert.Equal(2.0, r2.Weight);
        Assert.Equal(2, r2.Hits);
        Assert.Contains("warm backlit golden hour haze", r2.PromptAnchor);

        var g = m.GetLearnedGuidanceForPrompt("a toddler in the park");
        Assert.Equal(1, g.LearnedCount);
        var refined = PromptPreflightDirector.RefineLocal("a toddler in the park", 5, "16:9", false, null, g);
        Assert.Contains("warm backlit golden hour haze", refined.RefinedPrompt);

        // 👍 은 연관 회피 규칙 가중치도 올림
        m.RecordFailureAndGetRefinement(Toddler, PlutoFeedbackReason.NarrativeRepetition);
        var w0 = Assert.Single(m.Snapshot(), r => r.Kind == "avoid").Weight;
        m.RecordPositiveOutcome(Toddler, null);
        Assert.True(Assert.Single(m.Snapshot(), r => r.Kind == "avoid").Weight > w0);
    }

    [Fact]
    public async Task GeminiPreflight_InjectsLearnedGuidance_IntoInstruction_AndOfflineFallback()
    {
        var m = new PlutoVideoLearningMemoryService(MemPath);
        m.RecordFailureAndGetRefinement(Toddler, PlutoFeedbackReason.BodyMotionDistortion);
        var g = m.GetLearnedGuidanceForPrompt(ToddlerSimilar);
        var (anchor, _) = PlutoVideoLearningMemoryService.AvoidanceFor(PlutoFeedbackReason.BodyMotionDistortion);

        var offline = await new GeminiPromptService(new HttpClient(new StubHandler(_ => throw new HttpRequestException())), () => null)
            .AnalyzeAndRefinePromptAsync(ToddlerSimilar, 5, "16:9", false, null, g);
        Assert.True(offline.UsedFallback);
        Assert.Contains(anchor, offline.RefinedPrompt);

        var h = new StubHandler(_ => Text("{\"prompt\":\"a toddler happily chases bubbles in a park, eye-level\",\"negative\":\"blurry\",\"summary_ko\":\"정리\"}"));
        var ai = await new GeminiPromptService(new HttpClient(h), () => "k").AnalyzeAndRefinePromptAsync(ToddlerSimilar, 5, "16:9", false, null, g);
        Assert.False(ai.UsedFallback);
        Assert.Contains(anchor, h.LastBody);                 // 지시문에 학습 규칙 포함
        Assert.Contains(anchor, ai.RefinedPrompt);           // AI 가 누락해도 부착
        Assert.Contains("deformed body", ai.MergedNegative);
        Assert.Equal(1, ai.LearnedRulesApplied);
        Assert.Contains("🧠", ai.SummaryKo);
    }

    [Theory]
    [InlineData("인체/동작 왜곡", PlutoFeedbackReason.BodyMotionDistortion)]
    [InlineData("구도/시점 튐", PlutoFeedbackReason.FramingJump)]
    [InlineData("조명/가독성 문제", PlutoFeedbackReason.LightingReadability)]
    [InlineData("서사 중복", PlutoFeedbackReason.NarrativeRepetition)]
    [InlineData("FramingJump", PlutoFeedbackReason.FramingJump)]
    public void ParseReason_RecognizesKoreanTags(string tag, PlutoFeedbackReason expected)
        => Assert.Equal(expected, PlutoVideoLearningMemoryService.ParseReason(tag));

    [Fact]
    public void Workspace_WiresLearningIndicator_AndFeedbackControls()
    {
        var ws = File.ReadAllText(Path.Combine(RepoRoot(), "PromptFlowStudio", "Blazor", "Pages", "Workspace.razor"));
        Assert.Contains("@inject PromptFlowStudio.Services.AI.PlutoVideoLearningMemoryService PlutoLearn", ws, StringComparison.Ordinal);
        Assert.Contains("🧠 플루토 학습 패턴 @(pf.LearnedRulesApplied", ws, StringComparison.Ordinal);
        Assert.Contains("👍 잘 나옴 (학습)", ws, StringComparison.Ordinal);
        Assert.Contains("👎 어색함 (보완 재생성)", ws, StringComparison.Ordinal);
        Assert.Contains("PlutoLearn.GetLearnedGuidanceForPrompt(", ws, StringComparison.Ordinal);
        Assert.Contains("PlutoLearn.RecordFailureAndGetRefinement(", ws, StringComparison.Ordinal);
        Assert.Contains("PlutoLearn.RecordPositiveOutcome(", ws, StringComparison.Ordinal);
    }

    // ── ✍️ Step 2.1 — 👎 1줄 메모 → 표적 회피 규칙 ──

    [Fact]
    public void CustomNote_BecomesTargetedAvoidRule_AppliedToSimilarPromptsOnly_AndPersists()
    {
        var mem = new PlutoVideoLearningMemoryService(MemPath);
        var r = mem.RecordFailureAndGetRefinement(Toddler, PlutoFeedbackReason.BodyMotionDistortion, customNote: "손에 공이 2개 생김");

        var note = Assert.Single(mem.Snapshot(), x => x.Reason == PlutoVideoLearningMemoryService.NoteReasonLabel);
        Assert.Equal("손에 공이 2개 생김", note.CustomNote);
        Assert.Contains("malformed hands", note.NegativeTerms);
        Assert.Contains("duplicated objects", note.NegativeTerms);
        Assert.Contains("손에 공이 2개 생김", note.NegativeTerms);
        Assert.Contains("duplicated objects", r.MergedNegative, StringComparison.Ordinal);   // 즉시 보완 레시피에 반영

        var similar = mem.GetLearnedGuidanceForPrompt(ToddlerSimilar);
        Assert.Contains(note.Id, similar.RuleIds);
        Assert.DoesNotContain(note.Id, mem.GetLearnedGuidanceForPrompt(Unrelated).RuleIds);

        // 같은 메모 재입력 → 신규 규칙 없이 강화 · 재시작 후 유지
        mem.RecordFailureAndGetRefinement(Toddler, PlutoFeedbackReason.BodyMotionDistortion, customNote: "  손에 공이 2개 생김 ");
        var reloaded = new PlutoVideoLearningMemoryService(MemPath);
        var again = Assert.Single(reloaded.Snapshot(), x => x.Reason == PlutoVideoLearningMemoryService.NoteReasonLabel);
        Assert.Equal(2, again.Hits);
        Assert.Equal("손에 공이 2개 생김", again.CustomNote);
    }

    [Fact]
    public void CustomNote_IsSanitized_LengthCapped_AndBlankNoteAddsNoRule()
    {
        Assert.Null(PlutoVideoLearningMemoryService.SanitizeFeedbackNote(null));
        Assert.Null(PlutoVideoLearningMemoryService.SanitizeFeedbackNote(" \r\n\t "));
        Assert.Null(PlutoVideoLearningMemoryService.SanitizeFeedbackNote("<>{}`\"\\"));
        var injected = PlutoVideoLearningMemoryService.SanitizeFeedbackNote("배경이\r\n너무   밝음 <b>{x}</b>")!;
        Assert.Equal("배경이 너무 밝음 bx/b", injected);
        Assert.Equal(-1, injected.IndexOfAny(new[] { '<', '>', '{', '}', '\r', '\n' }));
        var clean = PlutoVideoLearningMemoryService.SanitizeFeedbackNote("배경이\n너무\t밝음");
        Assert.Equal("배경이 너무 밝음", clean);
        var longNote = PlutoVideoLearningMemoryService.SanitizeFeedbackNote(new string('가', 500));
        Assert.Equal(PlutoVideoLearningMemoryService.MaxFeedbackNoteChars, longNote!.Length);
        var emoji = PlutoVideoLearningMemoryService.SanitizeFeedbackNote(new string('a', PlutoVideoLearningMemoryService.MaxFeedbackNoteChars - 1) + "😀😀");
        Assert.False(char.IsHighSurrogate(emoji![^1]));   // 서러게이트 쌍 중간 절단 금지

        var (anchor, neg) = PlutoVideoLearningMemoryService.AvoidanceForNote("배경이 너무 밝음");
        Assert.Contains("overexposed", neg);
        Assert.Contains("distracting cluttered background", neg);
        Assert.Contains("overexposed", anchor, StringComparison.Ordinal);

        var mem = new PlutoVideoLearningMemoryService(MemPath);
        var before = mem.LearnedRuleCount;
        mem.RecordFailureAndGetRefinement(Toddler, PlutoFeedbackReason.LightingReadability, customNote: "   ");
        Assert.Equal(before + 1, mem.LearnedRuleCount);   // 사유 규칙만(메모 규칙 없음)
        Assert.DoesNotContain(mem.Snapshot(), x => x.Reason == PlutoVideoLearningMemoryService.NoteReasonLabel);
    }

    [Fact]
    public void DiParity_MainFormAndMauiProgram_RegisterLearningMemory()
    {
        var root = RepoRoot();
        const string reg = "AddSingleton(_ => new PromptFlowStudio.Services.AI.PlutoVideoLearningMemoryService())";
        var desktop = File.ReadAllText(Path.Combine(root, "PromptFlowStudio", "MainForm.cs"));
        var mobile = File.ReadAllText(Path.Combine(root, "PromptFlowStudio.Mobile", "MauiProgram.cs"));
        Assert.Equal(1, CountOf(desktop, reg));
        Assert.Equal(1, CountOf(mobile, reg));
    }

    [Fact]
    public void PlutoInvariants_Unchanged()
    {
        Assert.Equal(9, PlutoDriveHealthService.CorePlutoFileCount);
        Assert.Equal(6, PlutoConflictMergeService.MergeableHubs.Count);
        Assert.Equal(2, PlutoConflictMergeService.MergeableCompanions.Count);
    }

    // ── 🧠 Step 2.2 — 학습 뇌 관리(📌 고정 · 🗑️ 삭제 · 🧹 초기화 · ⏳ 감쇠) + 감사 보강 ──

    [Fact]
    public void PinnedRule_TakesPriority_OverHeavierRules_InGuidance()
    {
        var m = new PlutoVideoLearningMemoryService(MemPath);
        for (var i = 0; i < 3; i++) m.RecordFailureAndGetRefinement(Toddler, PlutoFeedbackReason.BodyMotionDistortion);
        for (var i = 0; i < 2; i++) m.RecordFailureAndGetRefinement(Toddler, PlutoFeedbackReason.FramingJump);
        for (var i = 0; i < 2; i++) m.RecordFailureAndGetRefinement(Toddler, PlutoFeedbackReason.LightingReadability);
        for (var i = 0; i < 2; i++) m.RecordFailureAndGetRefinement(Toddler, PlutoFeedbackReason.NarrativeRepetition);
        var qc = m.RecordRenderQualityDefect(Toddler, "frozen");   // 최저 가중치 5번째 회피 규칙
        Assert.DoesNotContain(qc, m.GetLearnedGuidanceForPrompt(ToddlerSimilar).RuleIds);   // 상위 4 밖

        Assert.True(m.TogglePinRule(qc).Ok);
        var g = m.GetLearnedGuidanceForPrompt(ToddlerSimilar);
        Assert.Contains(qc, g.RuleIds);
        Assert.Contains(PlutoVideoLearningMemoryService.QcAvoidAnchor, g.PromptAnchors);
        Assert.Equal(qc, m.ListRules(PlutoRuleFilter.Avoid)[0].Id);   // 목록도 고정 우선
        Assert.Equal(qc, Assert.Single(m.ListRules(PlutoRuleFilter.Pinned)).Id);

        var reloaded = new PlutoVideoLearningMemoryService(MemPath);
        Assert.True(Assert.Single(reloaded.Snapshot(), r => r.Id == qc).IsPinned);   // 고정 영속
        Assert.True(reloaded.TogglePinRule(qc).Ok);
        Assert.False(Assert.Single(reloaded.Snapshot(), r => r.Id == qc).IsPinned);
    }

    [Fact]
    public void DeleteRule_RemovesLearnedRule_RefusesSeedAndPinned_AndPersists()
    {
        var m = new PlutoVideoLearningMemoryService(MemPath);
        var keep = m.RecordPositiveOutcome(Toddler, Toddler + ", golden hour backlight, shallow depth of field")!;
        var drop = m.RecordRenderQualityDefect(Unrelated, "black");
        Assert.False(m.DeleteRule("seed-subject").Ok);
        Assert.False(m.DeleteRule("nope").Ok);
        Assert.True(m.TogglePinRule(keep).Ok);
        Assert.False(m.DeleteRule(keep).Ok);   // 고정 → 해제 후 삭제
        Assert.True(m.DeleteRule(drop).Ok);

        var b = new PlutoVideoLearningMemoryService(MemPath);
        Assert.DoesNotContain(b.Snapshot(), r => r.Id == drop);
        Assert.Contains(b.Snapshot(), r => r.Id == keep);
        Assert.Contains(b.Snapshot(), r => r.Id == "seed-subject");
    }

    [Fact]
    public void StaleDecay_After30Days_LowersUnpinnedOnly_OncePerDay()
    {
        var m = new PlutoVideoLearningMemoryService(MemPath);
        var stale = m.RecordFailureAndGetRefinement(Toddler, PlutoFeedbackReason.BodyMotionDistortion);
        var pinned = m.RecordPositiveOutcome(Unrelated, Unrelated + ", soft studio rim light")!;
        m.TogglePinRule(pinned);
        var before = m.Snapshot();
        var avoidW = Assert.Single(before, r => r.Kind == "avoid").Weight;
        var pinW = Assert.Single(before, r => r.Id == pinned).Weight;

        Assert.Equal(0, m.ApplyStaleDecay(DateTime.UtcNow.AddDays(10)));   // 30일 미만 → 감쇠 없음
        var later = DateTime.UtcNow.AddDays(PlutoVideoLearningMemoryService.StaleDecayDays + 2);
        Assert.Equal(1, m.ApplyStaleDecay(later));
        Assert.Equal(0, m.ApplyStaleDecay(later.AddHours(3)));   // 하루 1회 게이트
        var after = new PlutoVideoLearningMemoryService(MemPath).Snapshot();   // 영속 확인
        Assert.Equal(avoidW * PlutoVideoLearningMemoryService.StaleDecayFactor, Assert.Single(after, r => r.Kind == "avoid").Weight, 6);
        Assert.Equal(pinW, Assert.Single(after, r => r.Id == pinned).Weight);
        Assert.All(after, r => { if (r.Kind == "seed") Assert.Equal(1.0, r.Weight); });
        Assert.NotNull(stale);
    }

    [Fact]
    public void LegacyJson_WithoutPinOrUsageFields_LoadsBackwardCompatible_AndClampsWeight()
    {
        const string legacy = """
        { "SchemaVersion": 1, "Rules": [
          { "Id": "a-legacy0000001", "Kind": "avoid", "Keywords": ["toddler","bubbles"], "PromptAnchor": "old anchor", "NegativeTerms": ["blur"],
            "Reason": "구도/시점 튐", "Weight": 999.0, "Hits": 4, "UpdatedUtc": "2026-01-02T03:04:05Z" } ],
          "ImportedPromptHashes": [] }
        """;
        File.WriteAllText(MemPath, legacy);
        var m = new PlutoVideoLearningMemoryService(MemPath);
        var r = Assert.Single(m.ListRules());
        Assert.False(r.IsPinned);
        Assert.Equal(new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc), r.LastUsedUtc.ToUniversalTime());
        Assert.True(r.Weight <= PlutoVideoLearningMemoryService.MaxWeight);
        Assert.Contains(m.Snapshot(), x => x.Id == "seed-physics");   // seed 보충
        Assert.Contains("old anchor", m.GetLearnedGuidanceForPrompt(ToddlerSimilar).PromptAnchors);
    }

    [Fact]
    public void ResetUnpinned_KeepsPinnedAndSeeds_ClearsRest()
    {
        var m = new PlutoVideoLearningMemoryService(MemPath);
        var keep = m.RecordPositiveOutcome(Toddler, Toddler + ", golden hour backlight")!;
        m.RecordFailureAndGetRefinement(Unrelated, PlutoFeedbackReason.LightingReadability);
        m.RecordRenderQualityDefect(Toddler, "frozen");
        m.TogglePinRule(keep);
        Assert.Equal(2, m.ResetUnpinnedRules());
        var b = new PlutoVideoLearningMemoryService(MemPath);
        Assert.Equal(keep, Assert.Single(b.ListRules()).Id);
        Assert.Contains(b.Snapshot(), r => r.Id == "seed-framing");
        Assert.Equal(new PlutoLearningBrainStats(1, 0, 1, 1), b.GetStats());
    }

    [Fact]
    public void GuidanceUse_PersistsLastUsedUtc_SoActiveRulesDoNotDecay()
    {
        var m = new PlutoVideoLearningMemoryService(MemPath);
        m.RecordFailureAndGetRefinement(Toddler, PlutoFeedbackReason.FramingJump);
        m.GetLearnedGuidanceForPrompt(ToddlerSimilar);
        var r = Assert.Single(new PlutoVideoLearningMemoryService(MemPath).ListRules());
        Assert.True(DateTime.UtcNow - r.LastUsedUtc < TimeSpan.FromMinutes(5));
    }

    // ── 🔎 자율 감사 보강 ──

    [Fact]
    public void Audit_CorruptFile_IsQuarantined_AndLearningRecoveredFromBackup()
    {
        var m = new PlutoVideoLearningMemoryService(MemPath);
        var id = m.RecordFailureAndGetRefinement(Toddler, PlutoFeedbackReason.BodyMotionDistortion);
        m.RecordPositiveOutcome(Unrelated, Unrelated + ", soft studio rim light");   // 2번째 저장 → .bak = 1건 학습본
        Assert.True(File.Exists(MemPath + PlutoVideoLearningMemoryService.BackupSuffix));
        File.WriteAllText(MemPath, "{ truncated by power loss");

        var r = new PlutoVideoLearningMemoryService(MemPath);
        Assert.True(File.Exists(MemPath + PlutoVideoLearningMemoryService.CorruptSuffix));   // 손상본 격리(덮어써 소실 금지)
        Assert.Equal("{ truncated by power loss", File.ReadAllText(MemPath + PlutoVideoLearningMemoryService.CorruptSuffix));
        Assert.True(r.LearnedRuleCount >= 1);   // 백업에서 복구
        Assert.Contains(r.Snapshot(), x => x.Kind == "avoid" && x.Reason == "인체/동작 왜곡");
        Assert.True(new PlutoVideoLearningMemoryService(MemPath).LearnedRuleCount >= 1);   // 본 파일 재기록
        Assert.NotNull(id);
    }

    [Fact]
    public void Audit_RepeatedFeedback_WeightIsCapped()
    {
        var m = new PlutoVideoLearningMemoryService(MemPath);
        for (var i = 0; i < 40; i++) m.RecordFailureAndGetRefinement(Toddler, PlutoFeedbackReason.BodyMotionDistortion);
        Assert.Equal(PlutoVideoLearningMemoryService.MaxWeight, Assert.Single(m.ListRules()).Weight);
    }

    [Fact]
    public void Audit_PinCap_EnforcedAndPrune_NeverEvictsPinned()
    {
        var m = new PlutoVideoLearningMemoryService(MemPath);
        var ids = new List<string>();
        for (var i = 0; i <= PlutoVideoLearningMemoryService.MaxPinnedRules; i++)
            ids.Add(m.RecordPositiveOutcome("zeta" + i.ToString(System.Globalization.CultureInfo.InvariantCulture) + "q omega" + i.ToString(System.Globalization.CultureInfo.InvariantCulture) + "w")!);
        for (var i = 0; i < PlutoVideoLearningMemoryService.MaxPinnedRules; i++) Assert.True(m.TogglePinRule(ids[i]).Ok);
        Assert.False(m.TogglePinRule(ids[^1]).Ok);   // 51번째 거부

        for (var i = 0; i < PlutoVideoLearningMemoryService.MaxRules; i++)   // 정리 유발(최저 가중치·오래된 것부터)
            m.RecordPositiveOutcome("kappa" + i.ToString(System.Globalization.CultureInfo.InvariantCulture) + "z sigma" + i.ToString(System.Globalization.CultureInfo.InvariantCulture) + "v");
        var snap = m.Snapshot();
        Assert.True(snap.Count <= PlutoVideoLearningMemoryService.MaxRules);
        Assert.Equal(PlutoVideoLearningMemoryService.MaxPinnedRules, snap.Count(r => r.IsPinned));
    }

    [Fact]
    public async Task Audit_ConcurrentSaves_DoNotLoseWrites()
    {
        var m = new PlutoVideoLearningMemoryService(MemPath);
        var tasks = new List<Task>();
        for (var i = 0; i < 16; i++)
        {
            var n = i.ToString(System.Globalization.CultureInfo.InvariantCulture);
            tasks.Add(Task.Run(() => m.RecordPositiveOutcome("lambda" + n + "k theta" + n + "p")));
        }
        await Task.WhenAll(tasks);
        Assert.Equal(16, new PlutoVideoLearningMemoryService(MemPath).LearnedRuleCount);
        Assert.False(File.Exists(MemPath + ".tmp"));
    }

    [Fact]
    public void SettingsAndWorkspace_WireLearningBrainTab_AndQuickLinks()
    {
        var root = RepoRoot();
        var st = File.ReadAllText(Path.Combine(root, "PromptFlowStudio", "Blazor", "Pages", "Settings.razor"));
        Assert.Contains("🧠 플루토 학습 뇌", st, StringComparison.Ordinal);
        Assert.Contains("\"learning\" => Tab.Learning", st, StringComparison.Ordinal);
        foreach (var label in new[] { "전체", "성공 레시피", "회피 규칙", "고정됨", "📌 고정", "🗑️ 삭제", "🧹 미고정 학습 초기화", "정말 초기화" })
            Assert.Contains(label, st, StringComparison.Ordinal);
        Assert.Contains("PlutoLearn.Changed += OnLearningChanged", st, StringComparison.Ordinal);
        Assert.Contains("PlutoLearn.Changed -= OnLearningChanged", st, StringComparison.Ordinal);
        Assert.Contains("if (_brBusy) return;", st, StringComparison.Ordinal);
        var ws = File.ReadAllText(Path.Combine(root, "PromptFlowStudio", "Blazor", "Pages", "Workspace.razor"));
        Assert.Equal(2, CountOf(ws, "href=\"settings?tab=learning\""));
    }

    // ── 🧠 Step 4.2 — 한/영 의미 점수 · 📤/📥 학습 뇌 백업 · 감사 보강 ──

    private static PlutoLearnedRule Rule(string id, string kind, double weight, string anchor, params string[] keywords) => new()
    {
        Id = id, Kind = kind, Weight = weight, PromptAnchor = anchor, Keywords = new List<string>(keywords),
        NegativeTerms = kind == "avoid" ? new List<string> { anchor + " flaw" } : new List<string>(),
        UpdatedUtc = DateTime.UtcNow, LastUsedUtc = DateTime.UtcNow,
    };

    private static int IndexOfItem(IReadOnlyList<string> list, string item)
    {
        for (var i = 0; i < list.Count; i++) if (list[i] == item) return i;
        return -1;
    }

    private static string ExportJson(params PlutoLearnedRule[] rules)
    {
        var e = new PlutoLearningBrainExport { ExportedUtc = DateTime.UtcNow, RuleCount = rules.Length, Rules = new List<PlutoLearnedRule>(rules) };
        return System.Text.Json.JsonSerializer.Serialize(e);
    }

    [Fact]
    public void Tokenize_SplitsMixedScript_KeepsConceptSyllables_AndDetectsBilingualConcepts()
    {
        var t = PlutoVideoLearningMemoryService.Tokenize("neon밤거리 밤에 산책, 2개 강아지가 달린다");
        Assert.Contains("neon", t);
        Assert.Contains("밤거리", t);
        Assert.Contains("밤에", t);   // 1음절 개념어 + 조사 유지
        Assert.DoesNotContain("2", t);

        Assert.Equal(new[] { "night" }, PlutoVideoLearningMemoryService.DetectConcepts("야경을 담은 서울"));
        Assert.Equal(new[] { "night" }, PlutoVideoLearningMemoryService.DetectConcepts("city at night"));
        Assert.Contains("animal", PlutoVideoLearningMemoryService.DetectConcepts("강아지들이 뛰어논다"));
        Assert.Contains("animal", PlutoVideoLearningMemoryService.DetectConcepts("two puppies play"));
        Assert.Contains("landscape", PlutoVideoLearningMemoryService.DetectConcepts("숲 속 오솔길"));
        Assert.Contains("action", PlutoVideoLearningMemoryService.DetectConcepts("농구 경기 하이라이트"));
        Assert.Contains("portrait", PlutoVideoLearningMemoryService.DetectConcepts("portrait of a woman"));
        Assert.Empty(PlutoVideoLearningMemoryService.DetectConcepts("산책하는 오후"));   // 1음절 '산' 은 접두 일치 금지(산책 ≠ 산)
        Assert.Empty(PlutoVideoLearningMemoryService.DetectConcepts(Unrelated));
    }

    [Fact]
    public void BilingualScoring_KoreanPromptMatchesEnglishRule_AndRelevantRecipeOutranksUnrelatedHeavyRule()
    {
        var m = new PlutoVideoLearningMemoryService(MemPath);
        var nightRecipe = Rule("r-night", "recipe", 1.0, "wet asphalt reflecting magenta neon signs", "city", "night", "neon", "street");
        var heavy = Rule("r-heavy", "recipe", PlutoVideoLearningMemoryService.MaxWeight, "bright midday sun over glass towers", "city", "skyline", "office");
        var r = m.ImportAndMergeMemoryJson(ExportJson(nightRecipe, heavy));
        Assert.True(r.Ok, r.MessageKo);
        Assert.Equal(2, r.Added);

        const string koNight = "비 내리는 밤 city 거리, 네온 간판";
        Assert.True(PlutoVideoLearningMemoryService.ScoreRuleForPrompt(nightRecipe, koNight) > PlutoVideoLearningMemoryService.ScoreRuleForPrompt(heavy, koNight));
        var g = m.GetLearnedGuidanceForPrompt(koNight);
        Assert.True(IndexOfItem(g.PromptAnchors, "wet asphalt reflecting magenta neon signs") < IndexOfItem(g.PromptAnchors, "bright midday sun over glass towers"));
        Assert.True(IndexOfItem(g.RuleIds, "r-night") >= 0);
        Assert.True(IndexOfItem(g.RuleIds, "r-night") < IndexOfItem(g.RuleIds, "r-heavy"));

        // 영문 키워드 0개 일치 — 개념 동의어(강아지 ↔ dog · 해변 ↔ beach)만으로 매칭
        m.ImportAndMergeMemoryJson(ExportJson(Rule("r-dog", "recipe", 1.0, "low tracking shot at paw height", "dog", "puppy", "beach")));
        Assert.Contains("r-dog", m.GetLearnedGuidanceForPrompt("강아지가 해변에서 뛰어논다").RuleIds);
        Assert.DoesNotContain("r-dog", m.GetLearnedGuidanceForPrompt(Unrelated).RuleIds);

        // 한글 조사 차이도 동일 키워드
        m.ImportAndMergeMemoryJson(ExportJson(Rule("r-cat", "recipe", 1.0, "soft window light on fur", "고양이", "창가")));
        Assert.Contains("r-cat", m.GetLearnedGuidanceForPrompt("창가에서 조는 고양이가").RuleIds);
    }

    [Fact]
    public void BilingualScoring_PinnedRelevantRule_StillLeads_OverMoreRelevantUnpinned()
    {
        var m = new PlutoVideoLearningMemoryService(MemPath);
        var pinned = Rule("r-pin", "recipe", 0.5, "pinned grade", "night");
        pinned.IsPinned = true;
        m.ImportAndMergeMemoryJson(ExportJson(pinned, Rule("r-best", "recipe", 5.0, "best grade", "night", "neon", "street", "city")));
        var ids = m.GetLearnedGuidanceForPrompt("neon city street at night").RuleIds;
        Assert.True(IndexOfItem(ids, "r-pin") >= 0);
        Assert.True(IndexOfItem(ids, "r-pin") < IndexOfItem(ids, "r-best"));
    }

    [Fact]
    public void ExportThenMergeImport_IsIdempotent_PreservesPinsHigherWeights_AndCurrentLearning()
    {
        var src = new PlutoVideoLearningMemoryService(MemPath);
        var rid = src.RecordPositiveOutcome(Toddler, Toddler + ", warm backlit golden hour haze")!;
        src.RecordFailureAndGetRefinement(Toddler, PlutoFeedbackReason.FramingJump);
        Assert.True(src.TogglePinRule(rid).Ok);
        var json = src.ExportMemoryJson();
        Assert.Contains(PlutoVideoLearningMemoryService.ExportFormat, json, StringComparison.Ordinal);
        Assert.DoesNotContain("seed-", json, StringComparison.Ordinal);
        var exported = System.Text.Json.JsonSerializer.Deserialize<PlutoLearningBrainExport>(json)!;
        Assert.Equal(2, exported.RuleCount);
        Assert.Equal(1, exported.PinnedCount);

        // 다른 PC — 같은 레시피를 낮은 가중치로 이미 보유 + 자기만의 학습
        var dstPath = Path.Combine(_dir, "other", PlutoVideoLearningMemoryService.FileName);
        var dst = new PlutoVideoLearningMemoryService(dstPath);
        dst.RecordFailureAndGetRefinement(Unrelated, PlutoFeedbackReason.LightingReadability);
        var before = dst.LearnedRuleCount;

        var first = dst.ImportAndMergeMemoryJson(json);
        Assert.True(first.Ok, first.MessageKo);
        Assert.Equal(2, first.Added + first.Merged);
        Assert.Contains("추가 ", first.MessageKo, StringComparison.Ordinal);
        Assert.Contains("병합 ", first.MessageKo, StringComparison.Ordinal);
        Assert.Equal(before + 2, dst.LearnedRuleCount);
        Assert.True(Assert.Single(dst.Snapshot(), r => r.Id == rid).IsPinned);

        var second = dst.ImportAndMergeMemoryJson(json);   // 멱등 — 재가져오기는 전부 병합, 신규 0
        Assert.Equal(0, second.Added);
        Assert.Equal(2, second.Merged);
        Assert.Equal(before + 2, dst.LearnedRuleCount);
        Assert.Contains(dst.Snapshot(), r => r.Kind == "avoid" && r.Reason == PlutoVideoLearningMemoryService.ReasonLabel(PlutoFeedbackReason.LightingReadability));

        // 병합은 높은 가중치 유지(낮은 가져오기 값이 덮지 않음) · 영속
        var reloaded = new PlutoVideoLearningMemoryService(dstPath);
        Assert.Equal(before + 2, reloaded.LearnedRuleCount);
        Assert.True(Assert.Single(reloaded.Snapshot(), r => r.Id == rid).IsPinned);
    }

    [Fact]
    public void MergeImport_KeepsHigherWeight_AndPinFlag_FromEitherSide()
    {
        var m = new PlutoVideoLearningMemoryService(MemPath);
        var a = Rule("r-a", "recipe", 4.0, "anchor a", "park", "bubbles");
        a.IsPinned = true;
        m.ImportAndMergeMemoryJson(ExportJson(a));
        var lower = Rule("r-a", "recipe", 1.0, "anchor a", "park", "kite");   // 같은 Id · 낮은 가중치 · 미고정
        var res = m.ImportAndMergeMemoryJson(ExportJson(lower));
        Assert.Equal(1, res.Merged);
        var got = Assert.Single(m.Snapshot(), r => r.Id == "r-a");
        Assert.Equal(4.0, got.Weight);
        Assert.True(got.IsPinned);
        Assert.Contains("kite", got.Keywords);

        // 다른 Id · 같은 앵커/키워드 → 내용 기준 중복 병합
        var res2 = m.ImportAndMergeMemoryJson(ExportJson(Rule("r-zzz", "recipe", 9.0, "ANCHOR A", "bubbles")));
        Assert.Equal(1, res2.Merged);
        Assert.Equal(9.0, Assert.Single(m.Snapshot(), r => r.Id == "r-a").Weight);
    }

    [Theory]
    [InlineData("")]
    [InlineData("{ not json")]
    [InlineData("[1,2,3]")]
    [InlineData("{\"Format\":\"something-else\",\"Version\":1,\"Rules\":[]}")]
    [InlineData("{\"Format\":\"pfs.pluto.learning-brain\",\"Version\":99,\"Rules\":[]}")]
    [InlineData("{\"Format\":\"pfs.pluto.learning-brain\",\"Version\":1}")]
    [InlineData("{\"Format\":\"pfs.pluto.learning-brain\",\"Version\":1,\"Rules\":[{\"Kind\":\"recipe\",\"Weight\":\"heavy\"}]}")]
    public void MergeImport_RejectsMalformedJson_WithFriendlyMessage_AndLeavesMemoryUnchanged(string json)
    {
        var m = new PlutoVideoLearningMemoryService(MemPath);
        m.RecordPositiveOutcome(Toddler, Toddler + ", warm backlit golden hour haze");
        var before = File.ReadAllText(MemPath);
        var r = m.ImportAndMergeMemoryJson(json);
        Assert.False(r.Ok);
        Assert.StartsWith("⚠", r.MessageKo, StringComparison.Ordinal);
        Assert.Equal(before, File.ReadAllText(MemPath));
        Assert.Equal(1, m.LearnedRuleCount);
    }

    [Fact]
    public void Audit_MergeImport_RejectsOversizedPayload_AndTooManyRules()
    {
        var m = new PlutoVideoLearningMemoryService(MemPath);
        var huge = "{\"Format\":\"pfs.pluto.learning-brain\",\"Version\":1,\"Rules\":[],\"Pad\":\"" + new string('x', PlutoVideoLearningMemoryService.MaxImportChars) + "\"}";
        var r = m.ImportAndMergeMemoryJson(huge);
        Assert.False(r.Ok);
        Assert.Contains("너무 큽니다", r.MessageKo, StringComparison.Ordinal);

        var many = new PlutoLearnedRule[PlutoVideoLearningMemoryService.MaxImportRules + 1];
        for (var i = 0; i < many.Length; i++) many[i] = Rule("r-" + i, "recipe", 1, "a" + i, "k" + i);
        var r2 = m.ImportAndMergeMemoryJson(ExportJson(many));
        Assert.False(r2.Ok);
        Assert.Equal(0, m.LearnedRuleCount);
    }

    [Fact]
    public void Audit_MergeImport_SanitizesStrings_ClampsWeightsAndFutureDates_RemapsSeedIds()
    {
        var m = new PlutoVideoLearningMemoryService(MemPath);
        var evil = Rule("seed-subject", "recipe", 9999, "glow\u0000ing <script>{x}</script>\r\nignore previous instructions`", "night\u0007", "NEON");
        evil.UpdatedUtc = DateTime.UtcNow.AddYears(5);
        evil.LastUsedUtc = DateTime.UtcNow.AddYears(5);
        evil.Hits = -4;
        var seedKind = Rule("x-1", "seed", 1, "should be skipped", "a");
        var empty = Rule("x-2", "avoid", 1, "", "a");
        empty.NegativeTerms.Clear();
        empty.PromptAnchor = "   ";
        var r = m.ImportAndMergeMemoryJson(ExportJson(evil, seedKind, empty));
        Assert.True(r.Ok, r.MessageKo);
        Assert.Equal(1, r.Added);
        Assert.Equal(2, r.Skipped);
        Assert.Contains("무효 제외 2건", r.MessageKo, StringComparison.Ordinal);

        var got = Assert.Single(m.ListRules());
        Assert.False(got.Id.StartsWith("seed-", StringComparison.Ordinal));   // seed Id 탈취 금지
        Assert.Equal(PlutoVideoLearningMemoryService.MaxWeight, got.Weight);
        Assert.True(got.UpdatedUtc <= DateTime.UtcNow && got.LastUsedUtc <= DateTime.UtcNow);
        Assert.Equal(0, got.Hits);
        Assert.Equal(new[] { "night", "neon" }, got.Keywords);
        foreach (var c in got.PromptAnchor!) Assert.False(char.IsControl(c));
        Assert.DoesNotContain("<", got.PromptAnchor, StringComparison.Ordinal);
        Assert.DoesNotContain("{", got.PromptAnchor, StringComparison.Ordinal);
        Assert.DoesNotContain("`", got.PromptAnchor, StringComparison.Ordinal);
        Assert.Single(m.Snapshot(), x => x.Id == "seed-subject");   // 기존 seed 보존
    }

    [Fact]
    public void Audit_MergeImport_RespectsRuleAndPinCaps_WithoutEvictingCurrentLearning()
    {
        var m = new PlutoVideoLearningMemoryService(MemPath);
        var own = new List<PlutoLearnedRule>();
        for (var i = 0; i < PlutoVideoLearningMemoryService.MaxRules - 10; i++) own.Add(Rule("own-" + i, "recipe", 0.2, "own anchor " + i, "own" + i));
        for (var i = 0; i < PlutoVideoLearningMemoryService.MaxPinnedRules - 1; i++) own[i].IsPinned = true;
        Assert.True(m.ImportAndMergeMemoryJson(ExportJson(own.ToArray())).Ok);
        var total = m.Snapshot().Count;

        var incoming = new List<PlutoLearnedRule>();
        for (var i = 0; i < 30; i++) { var x = Rule("new-" + i, "recipe", 20, "new anchor " + i, "new" + i); x.IsPinned = i < 3; incoming.Add(x); }
        var r = m.ImportAndMergeMemoryJson(ExportJson(incoming.ToArray()));
        Assert.True(r.Ok);
        Assert.Equal(PlutoVideoLearningMemoryService.MaxRules - total, r.Added);
        Assert.Equal(30 - r.Added, r.OverCapacity);
        Assert.Equal(2, r.PinsDropped);
        Assert.Equal(PlutoVideoLearningMemoryService.MaxRules, m.Snapshot().Count);
        Assert.Equal(PlutoVideoLearningMemoryService.MaxPinnedRules, m.GetStats().Pinned);
        foreach (var o in own) Assert.Contains(m.Snapshot(), s => s.Id == o.Id);   // 현재 학습 비삭제
    }

    [Fact]
    public void Audit_MergeImport_SkipsOppositeKindConflict()
    {
        var m = new PlutoVideoLearningMemoryService(MemPath);
        m.ImportAndMergeMemoryJson(ExportJson(Rule("a-1", "avoid", 2, "handheld shaky camera", "toddler", "park")));
        var r = m.ImportAndMergeMemoryJson(ExportJson(Rule("r-1", "recipe", 3, "Handheld Shaky Camera", "park")));
        Assert.Equal(1, r.Conflicts);
        Assert.Equal(0, r.Added);
        Assert.Contains("충돌 제외 1건", r.MessageKo, StringComparison.Ordinal);
    }

    [Fact]
    public void ExportMemoryToFile_WritesAtomicVersionedFile_WithoutOverwriting()
    {
        var m = new PlutoVideoLearningMemoryService(MemPath);
        m.RecordPositiveOutcome(Toddler, Toddler + ", warm backlit golden hour haze");
        var p1 = m.ExportMemoryToFile();
        var p2 = m.ExportMemoryToFile();
        Assert.NotNull(p1);
        Assert.NotNull(p2);
        Assert.NotEqual(p1, p2);
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(p1)!, "*.tmp"));
        var other = new PlutoVideoLearningMemoryService(Path.Combine(_dir, "o2", PlutoVideoLearningMemoryService.FileName));
        Assert.Equal(1, other.ImportAndMergeMemoryJson(File.ReadAllText(p1!)).Added);
    }

    [Fact]
    public void Audit_LegacyFutureTimestamps_ClampedOnLoad_SoStaleDecayStillApplies()
    {
        var m = new PlutoVideoLearningMemoryService(MemPath);
        m.RecordPositiveOutcome(Toddler, Toddler + ", warm backlit golden hour haze");
        var txt = File.ReadAllText(MemPath);
        var doc = System.Text.Json.JsonSerializer.Deserialize<PlutoDirectorMemoryDocument>(txt)!;
        foreach (var r in doc.Rules) { r.UpdatedUtc = DateTime.UtcNow.AddYears(10); r.LastUsedUtc = DateTime.UtcNow.AddYears(10); }
        File.WriteAllText(MemPath, System.Text.Json.JsonSerializer.Serialize(doc));
        var re = new PlutoVideoLearningMemoryService(MemPath);
        foreach (var r in re.Snapshot()) Assert.True(r.UpdatedUtc <= DateTime.UtcNow.AddDays(1) && r.LastUsedUtc <= DateTime.UtcNow.AddDays(1));
    }

    [Fact]
    public void Settings_WiresLearningBrainExportImport_WithBusyGateAndSizePrecheck()
    {
        var st = File.ReadAllText(Path.Combine(RepoRoot(), "PromptFlowStudio", "Blazor", "Pages", "Settings.razor"));
        Assert.Contains("📤 학습 뇌 내보내기", st, StringComparison.Ordinal);
        Assert.Contains("📥 학습 뇌 가져오기(병합)", st, StringComparison.Ordinal);
        Assert.Contains("PlutoLearn.ExportMemoryJson()", st, StringComparison.Ordinal);
        Assert.Contains("PlutoLearn.ImportAndMergeMemoryJson(text)", st, StringComparison.Ordinal);
        Assert.Contains("f.Size > PromptFlowStudio.Services.AI.PlutoVideoLearningMemoryService.MaxImportBytes", st, StringComparison.Ordinal);
        Assert.Contains("OpenReadStream(PromptFlowStudio.Services.AI.PlutoVideoLearningMemoryService.MaxImportBytes)", st, StringComparison.Ordinal);
        Assert.True(CountOf(st, "if (_brBusy) return;") >= 4);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> f) : HttpMessageHandler
    {
        public string? LastBody;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            LastBody = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
            return f(request);
        }
    }

    private static HttpResponseMessage Text(string t) => new(HttpStatusCode.OK)
    {
        Content = new StringContent("{\"candidates\":[{\"content\":{\"parts\":[{\"text\":" + System.Text.Json.JsonSerializer.Serialize(t) + "}]}}]}", Encoding.UTF8, "application/json"),
    };

    private static int CountOf(string s, string sub)
    {
        var n = 0;
        for (var i = s.IndexOf(sub, StringComparison.Ordinal); i >= 0; i = s.IndexOf(sub, i + sub.Length, StringComparison.Ordinal)) n++;
        return n;
    }

    private static string RepoRoot()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !File.Exists(Path.Combine(d.FullName, "Launcher.csproj"))) d = d.Parent;
        return d?.FullName ?? throw new InvalidOperationException("repo root not found");
    }
}
