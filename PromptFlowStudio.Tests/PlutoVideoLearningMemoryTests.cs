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
