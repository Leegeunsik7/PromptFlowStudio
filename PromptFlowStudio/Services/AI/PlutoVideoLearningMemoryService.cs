using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;

namespace PromptFlowStudio.Services.AI;

/// <summary>👎 어색함 피드백 사유 태그.</summary>
public enum PlutoFeedbackReason
{
    /// <summary>인체/동작 왜곡.</summary>
    BodyMotionDistortion = 0,
    /// <summary>구도/시점 튐.</summary>
    FramingJump = 1,
    /// <summary>조명/가독성 문제.</summary>
    LightingReadability = 2,
    /// <summary>서사 중복.</summary>
    NarrativeRepetition = 3,
}

/// <summary>🧠 학습 규칙 1건(직렬화 DTO · System.Text.Json).</summary>
public sealed class PlutoLearnedRule
{
    public string Id { get; set; } = "";
    /// <summary>seed · recipe(👍 성공 레시피) · avoid(👎 실패 회피).</summary>
    public string Kind { get; set; } = "seed";
    /// <summary>유사 프롬프트 매칭 키워드(비어 있으면 범용 규칙).</summary>
    public List<string> Keywords { get; set; } = new();
    /// <summary>프롬프트에 덧붙일 앵커 구문(없으면 null).</summary>
    public string? PromptAnchor { get; set; }
    /// <summary>네거티브에 병합할 용어.</summary>
    public List<string> NegativeTerms { get; set; } = new();
    /// <summary>👎 사유 라벨(avoid 전용).</summary>
    public string? Reason { get; set; }
    /// <summary>👎 사용자 1줄 메모(정화 · 길이 상한 적용본 · avoid 메모 규칙 전용).</summary>
    public string? CustomNote { get; set; }
    public bool AmbientOnly { get; set; }
    public double Weight { get; set; } = 1.0;
    public int Hits { get; set; }
    public DateTime UpdatedUtc { get; set; }
    /// <summary>📌 사용자 고정 — 가이던스 우선 · 감쇠/정리/초기화 면제(구 JSON 누락 시 false).</summary>
    public bool IsPinned { get; set; }
    /// <summary>마지막으로 프롬프트 가이던스에 적용된 시각(구 JSON 누락 시 로드에서 UpdatedUtc 로 보정).</summary>
    public DateTime LastUsedUtc { get; set; }
}

/// <summary>🧠 학습 뇌 목록 필터.</summary>
public enum PlutoRuleFilter
{
    All = 0,
    Recipes = 1,
    Avoid = 2,
    Pinned = 3,
}

/// <summary>🧠 학습 뇌 요약(성공 레시피 · 회피 규칙 · 고정 · 누적 적중).</summary>
public sealed record PlutoLearningBrainStats(int Recipes, int AvoidRules, int Pinned, int TotalHits);

/// <summary>규칙 관리 동작 결과(UI 토스트용 한국어 메시지).</summary>
public sealed record PlutoRuleActionResult(bool Ok, string MessageKo);

/// <summary>디스크 문서(스키마 버전 포함).</summary>
public sealed class PlutoDirectorMemoryDocument
{
    public int SchemaVersion { get; set; } = PlutoVideoLearningMemoryService.SchemaVersion;
    public List<PlutoLearnedRule> Rules { get; set; } = new();
    /// <summary>📥 갤러리 흡수 완료 프롬프트 해시(정규화 SHA-256 앞 16자) — 재실행 멱등.</summary>
    public List<string> ImportedPromptHashes { get; set; } = new();
    /// <summary>마지막 오래된 규칙 감쇠 시각(하루 1회 게이트 · 재시작 반복 감쇠 방지).</summary>
    public DateTime LastDecayUtc { get; set; }
}

/// <summary>📤 학습 뇌 내보내기 스냅샷(버전 · 건수 헤더 + 학습 규칙).</summary>
public sealed class PlutoLearningBrainExport
{
    public string Format { get; set; } = PlutoVideoLearningMemoryService.ExportFormat;
    public int Version { get; set; } = PlutoVideoLearningMemoryService.ExportFormatVersion;
    public DateTime ExportedUtc { get; set; }
    public int RuleCount { get; set; }
    public int PinnedCount { get; set; }
    public List<PlutoLearnedRule> Rules { get; set; } = new();
}

/// <summary>📥 병합 가져오기 결과(UI 토스트 = <see cref="MessageKo"/>).</summary>
public sealed record PlutoBrainImportResult(bool Ok, int Added, int Merged, int Skipped, int Conflicts, int OverCapacity, int PinsDropped, string MessageKo)
{
    public static PlutoBrainImportResult Fail(string messageKo) => new(false, 0, 0, 0, 0, 0, 0, messageKo);
}

/// <summary>📥 기존 갤러리 학습 흡수 결과.</summary>
public sealed record PlutoGalleryBootstrapResult(int Scanned, int Imported, int Duplicates, int Skipped)
{
    public string SummaryKo => "📥 갤러리 " + Scanned.ToString(CultureInfo.InvariantCulture) + "건 스캔 · 신규 흡수 " + Imported.ToString(CultureInfo.InvariantCulture)
        + "건 · 중복 " + Duplicates.ToString(CultureInfo.InvariantCulture) + "건 · 제외 " + Skipped.ToString(CultureInfo.InvariantCulture) + "건";
}

/// <summary>프롬프트 1건에 대한 학습 가이던스 — 앵커 · 네거티브 · 적용된 학습(비 seed) 규칙 수.</summary>
public sealed record PlutoLearnedGuidance(
    IReadOnlyList<string> PromptAnchors,
    IReadOnlyList<string> NegativeTerms,
    IReadOnlyList<string> RuleIds,
    int LearnedCount)
{
    public static readonly PlutoLearnedGuidance Empty = new(Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>(), 0);
    public bool IsEmpty => PromptAnchors.Count == 0 && NegativeTerms.Count == 0;
}

/// <summary>
/// 🧠 플루토 자기학습 비디오 디렉터 메모리 — 👍 성공 레시피 · 👎 실패 회피 규칙을
/// <c>%LocalAppData%\PromptFlowStudio\pluto_director_memory.json</c> 에 영속(테스트는 주입 경로).
/// 순수 BCL · 스레드 안전(lock) · IO 실패는 메모리 내 유지(절대 throw 하지 않음).
/// </summary>
public sealed class PlutoVideoLearningMemoryService
{
    public const int SchemaVersion = 1;
    public const string FileName = "pluto_director_memory.json";
    public const int MaxRules = 200;
    public const int MaxRecipesPerGuidance = 3;
    public const int MaxAvoidPerGuidance = 4;
    /// <summary>📌 고정 상한 — 고정 규칙은 정리(Prune) 면제이므로 상한이 없으면 MaxRules 가 무력화된다.</summary>
    public const int MaxPinnedRules = 50;
    /// <summary>가중치 상한 — 반복 피드백 한 건이 영구 지배하지 않도록.</summary>
    public const double MaxWeight = 25.0;
    public const double MinWeight = 0.1;
    /// <summary>오래된(미고정) 규칙 감쇠 기준 일수 · 1회 감쇠 배율.</summary>
    public const int StaleDecayDays = 30;
    public const double StaleDecayFactor = 0.85;
    /// <summary>마지막 정상본 백업 · 손상본 격리 접미사.</summary>
    public const string BackupSuffix = ".bak";
    public const string CorruptSuffix = ".corrupt";

    private static readonly string[] StopWords =
    {
        "the", "and", "with", "from", "into", "onto", "over", "under", "for", "that", "this", "then", "while", "its", "his", "her", "their", "are", "was",
        "shot", "camera", "video", "scene", "clip", "very", "slowly", "slow", "some", "has", "have", "who", "out", "off", "through", "across", "near",
        "natural", "consistent", "stable", "lighting", "motion", "physics", "throughout", "after", "only", "each", "exactly", "once", "single",
    };

    private readonly object _gate = new();
    /// <summary>저장 직렬화 — 동시 Save 가 같은 .tmp 를 다투거나 오래된 스냅샷이 최신본을 덮어쓰지 않도록(직렬화+쓰기 원자 구간).</summary>
    private readonly object _saveGate = new();
    /// <summary>현재 본 파일이 정상본인가(로드/저장 성공) — 손상본을 .bak 로 복사해 백업을 오염시키지 않기 위함.</summary>
    private bool _mainValid;
    private readonly PlutoDirectorMemoryDocument _doc;

    /// <summary>사용자 라이브 경로(%LocalAppData%\PromptFlowStudio\pluto_director_memory.json).</summary>
    public PlutoVideoLearningMemoryService() : this(DefaultPath()) { }

    /// <summary>주입 경로(xUnit 격리용).</summary>
    public PlutoVideoLearningMemoryService(string path)
    {
        FilePath = string.IsNullOrWhiteSpace(path) ? DefaultPath() : path;
        _doc = LoadWithRecovery(FilePath, out var recovered, out _mainValid) ?? new PlutoDirectorMemoryDocument();
        var dirty = EnsureSeeds(_doc) | recovered;
        dirty |= ApplyStaleDecayCore(DateTime.UtcNow) > 0;
        if (dirty) Save();
    }

    public string FilePath { get; }

    /// <summary>학습 변경 알림(UI 갱신용 · 구독자 예외 격리).</summary>
    public event Action? Changed;

    public static string DefaultPath()
    {
        var root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrEmpty(root)) root = Path.GetTempPath();
        return Path.Combine(root, "PromptFlowStudio", FileName);
    }

    /// <summary>👎 사유 한국어 라벨.</summary>
    public static string ReasonLabel(PlutoFeedbackReason r) => r switch
    {
        PlutoFeedbackReason.BodyMotionDistortion => "인체/동작 왜곡",
        PlutoFeedbackReason.FramingJump => "구도/시점 튐",
        PlutoFeedbackReason.LightingReadability => "조명/가독성 문제",
        _ => "서사 중복",
    };

    public static readonly PlutoFeedbackReason[] AllReasons =
    {
        PlutoFeedbackReason.BodyMotionDistortion, PlutoFeedbackReason.FramingJump, PlutoFeedbackReason.LightingReadability, PlutoFeedbackReason.NarrativeRepetition,
    };

    /// <summary>라벨/태그 문자열 → 사유(미인식 null).</summary>
    public static PlutoFeedbackReason? ParseReason(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag)) return null;
        var t = tag.Trim();
        foreach (var r in AllReasons)
            if (t.Contains(ReasonLabel(r), StringComparison.Ordinal) || string.Equals(t, r.ToString(), StringComparison.OrdinalIgnoreCase)) return r;
        if (t.Contains("인체", StringComparison.Ordinal) || t.Contains("동작", StringComparison.Ordinal)) return PlutoFeedbackReason.BodyMotionDistortion;
        if (t.Contains("구도", StringComparison.Ordinal) || t.Contains("시점", StringComparison.Ordinal)) return PlutoFeedbackReason.FramingJump;
        if (t.Contains("조명", StringComparison.Ordinal) || t.Contains("가독", StringComparison.Ordinal)) return PlutoFeedbackReason.LightingReadability;
        if (t.Contains("서사", StringComparison.Ordinal) || t.Contains("중복", StringComparison.Ordinal)) return PlutoFeedbackReason.NarrativeRepetition;
        return null;
    }

    /// <summary>사유별 회피 앵커 + 네거티브.</summary>
    public static (string Anchor, string[] Negative) AvoidanceFor(PlutoFeedbackReason r) => r switch
    {
        PlutoFeedbackReason.BodyMotionDistortion => ("anatomically correct body proportions with natural joint motion, hands and limbs stay intact",
            new[] { "deformed body", "twisted limbs", "fused fingers", "unnatural joint bending" }),
        PlutoFeedbackReason.FramingJump => ("one continuous steady camera viewpoint without sudden framing jumps",
            new[] { "jump cut", "abrupt camera shift", "shaky camera", "sudden zoom" }),
        PlutoFeedbackReason.LightingReadability => ("clear even exposure with a readable subject silhouette against the background",
            new[] { "underexposed", "overexposed", "flickering light", "murky shadows" }),
        _ => ("each story beat happens exactly once in forward order without repeated actions",
            new[] { "repeated action", "looping motion", "duplicate scene" }),
    };

    /// <summary>전체 규칙 스냅샷(복사본).</summary>
    public IReadOnlyList<PlutoLearnedRule> Snapshot()
    {
        lock (_gate)
        {
            var list = new List<PlutoLearnedRule>(_doc.Rules.Count);
            foreach (var r in _doc.Rules) list.Add(Clone(r));
            return list;
        }
    }

    /// <summary>학습(비 seed) 규칙 수.</summary>
    public int LearnedRuleCount
    {
        get
        {
            lock (_gate)
            {
                var n = 0;
                foreach (var r in _doc.Rules) if (r.Kind != "seed") n++;
                return n;
            }
        }
    }

    /// <summary>
    /// 원문 프롬프트 → 관련 학습 가이던스. 범용 seed(앰비언트 여부 필터) + 관련 성공 레시피(상위 3) · 실패 회피(상위 4).
    /// 순위 = 📌 고정 → 한/영 의미 점수(키워드 · 조사/복수형 · 도메인 개념 동의어 × 가중치 배율) — 관련 레시피가 무관한 고가중치 규칙을 앞선다.
    /// </summary>
    public PlutoLearnedGuidance GetLearnedGuidanceForPrompt(string? rawPrompt, bool isAmbientLoop = false)
    {
        var tokens = Tokenize(rawPrompt);
        var anchors = new List<string>(8);
        var negs = new List<string>(16);
        var ids = new List<string>(8);
        var learned = 0;
        var touched = false;
        lock (_gate)
        {
            foreach (var r in _doc.Rules)
            {
                if (r.Kind != "seed" || (r.AmbientOnly && !isAmbientLoop)) continue;
                Add(r, anchors, negs, ids);
            }
            var now = DateTime.UtcNow;
            var mask = ConceptMask(tokens);
            learned += AddTop("recipe", tokens, mask, MaxRecipesPerGuidance, anchors, negs, ids, now, ref touched);
            learned += AddTop("avoid", tokens, mask, MaxAvoidPerGuidance, anchors, negs, ids, now, ref touched);
        }
        if (touched) Save();   // 규칙별 하루 1회 이상 경과 시에만 — 사용 중 규칙이 재시작 후 감쇠되지 않도록 LastUsedUtc 영속
        return new PlutoLearnedGuidance(anchors, negs, ids, learned);
    }

    /// <summary>
    /// 👍 잘 나옴 / 보관 · 내보내기 — 유사 프롬프트의 성공 레시피(보정본에서 원문에 없던 스타일 절)를 기록·강화하고, 함께 쓰인 회피 규칙 가중치도 올린다.
    /// 반환 = 강화된 레시피 규칙 Id(키워드 없음 → null).
    /// </summary>
    public string? RecordPositiveOutcome(string? rawPrompt, string? refinedPrompt = null)
    {
        var tokens = Tokenize(rawPrompt);
        if (tokens.Count == 0) return null;
        string id;
        lock (_gate)
        {
            foreach (var r in _doc.Rules)
                if (r.Kind == "avoid" && Overlap(r.Keywords, tokens) > 0) { r.Weight = Bump(r.Weight, 0.5); r.Hits++; r.UpdatedUtc = DateTime.UtcNow; }
            var recipe = BestMatch("recipe", null, tokens, 2);
            var hint = ExtractRecipeHint(rawPrompt, refinedPrompt);
            if (recipe is null)
            {
                recipe = new PlutoLearnedRule { Id = NewId("r"), Kind = "recipe", Keywords = tokens, PromptAnchor = hint, Weight = 1.0 };
                _doc.Rules.Add(recipe);
            }
            else
            {
                MergeKeywords(recipe.Keywords, tokens);
                recipe.Weight = Bump(recipe.Weight, 1.0);
                if (hint is not null) recipe.PromptAnchor = hint;
            }
            recipe.Hits++;
            recipe.UpdatedUtc = DateTime.UtcNow;
            id = recipe.Id;
            Prune();
        }
        Save();
        RaiseChanged();
        return id;
    }

    /// <summary>
    /// 👎 어색함 + 사유 — 유사 프롬프트용 내구성 회피 규칙을 추가/강화하고, 즉시 강화된 보정 프롬프트(로컬 결정적)를 돌려준다.
    /// </summary>
    public PromptPreflightResult RecordFailureAndGetRefinement(string? rawPrompt, PlutoFeedbackReason reason, int targetDurationSeconds = 5,
        string? aspectRatio = "16:9", bool isAmbientLoop = false, string? existingNegative = null, string? customNote = null)
    {
        var tokens = Tokenize(rawPrompt);
        var label = ReasonLabel(reason);
        var (anchor, neg) = AvoidanceFor(reason);
        var note = SanitizeFeedbackNote(customNote);
        lock (_gate)
        {
            if (note is not null) UpsertNoteRule(note, tokens);
            var rule = BestMatch("avoid", label, tokens, 1);
            if (rule is null)
            {
                rule = new PlutoLearnedRule { Id = NewId("a"), Kind = "avoid", Reason = label, Keywords = tokens, PromptAnchor = anchor, NegativeTerms = new List<string>(neg), Weight = 1.0 };
                _doc.Rules.Add(rule);
            }
            else
            {
                MergeKeywords(rule.Keywords, tokens);
                rule.Weight = Bump(rule.Weight, 1.0);
            }
            rule.Hits++;
            rule.UpdatedUtc = DateTime.UtcNow;
            // 같은 유사 프롬프트의 성공 레시피는 신뢰도 하향(0 미만 금지).
            foreach (var r in _doc.Rules)
                if (r.Kind == "recipe" && Overlap(r.Keywords, tokens) >= 2) r.Weight = Math.Max(0.1, r.Weight - 0.5);
            Prune();
        }
        Save();
        RaiseChanged();
        return PromptPreflightDirector.RefineLocal(rawPrompt, targetDurationSeconds, aspectRatio, isAmbientLoop, existingNegative,
            GetLearnedGuidanceForPrompt(rawPrompt, isAmbientLoop));
    }

    // ── ✍️ 👎 사용자 1줄 메모 → 표적 회피 규칙 ──
    /// <summary>메모 규칙 사유 라벨.</summary>
    public const string NoteReasonLabel = "사용자 메모";
    /// <summary>메모 길이 상한(정화 후 · 초과분 절단).</summary>
    public const int MaxFeedbackNoteChars = 80;

    /// <summary>한국어/영어 메모 키워드 → 영문 회피 네거티브(Wan 네거티브는 영문이 가장 안정적).</summary>
    private static readonly (string Key, string Negative)[] NoteNegativeMap =
    {
        ("손가락", "extra fingers"), ("손", "malformed hands"), ("hand", "malformed hands"), ("finger", "extra fingers"),
        ("2개", "duplicated objects"), ("두 개", "duplicated objects"), ("중복", "duplicated objects"), ("복제", "duplicated objects"), ("duplicate", "duplicated objects"),
        ("얼굴", "distorted face"), ("face", "distorted face"), ("눈동자", "asymmetric eyes"),
        ("너무 밝", "overexposed"), ("밝", "blown-out highlights"), ("bright", "overexposed"), ("어둡", "underexposed"), ("dark", "underexposed"),
        ("깜빡", "flickering light"), ("깜박", "flickering light"), ("flicker", "flickering light"),
        ("흐림", "blurry"), ("흐릿", "blurry"), ("블러", "blurry"), ("blur", "blurry"),
        ("글자", "garbled text"), ("텍스트", "garbled text"), ("자막", "garbled text"), ("text", "garbled text"),
        ("배경", "distracting cluttered background"), ("background", "distracting cluttered background"),
        ("튐", "jump cut"), ("점프", "jump cut"), ("흔들", "shaky camera"), ("shaky", "shaky camera"),
        ("녹아", "melting objects"), ("뭉개","smeared details"), ("왜곡", "warped geometry"), ("다리", "extra limbs"), ("팔", "extra limbs"),
    };

    /// <summary>
    /// 👎 1줄 메모 정화 — 제어문자/개행 → 공백 · 꺾쇠·중괄호·백틱 제거(프롬프트 주입 방지) · 공백 축약 · <see cref="MaxFeedbackNoteChars"/> 자 상한(서러게이트 쌍 보존). 비면 null.
    /// </summary>
    public static string? SanitizeFeedbackNote(string? note)
    {
        if (string.IsNullOrWhiteSpace(note)) return null;
        var sb = new StringBuilder(Math.Min(note.Length, MaxFeedbackNoteChars + 8));
        var space = false;
        foreach (var ch in note)
        {
            if (char.IsControl(ch) || char.IsWhiteSpace(ch)) { space = sb.Length > 0; continue; }
            if (ch is '<' or '>' or '{' or '}' or '`' or '"' or '\\') continue;
            if (space) { sb.Append(' '); space = false; }
            sb.Append(ch);
            if (sb.Length >= MaxFeedbackNoteChars) break;
        }
        if (sb.Length > MaxFeedbackNoteChars) sb.Length = MaxFeedbackNoteChars;
        if (sb.Length > 0 && char.IsHighSurrogate(sb[^1])) sb.Length--;
        var s = sb.ToString().Trim();
        return s.Length == 0 ? null : s;
    }

    /// <summary>메모 → (회피 앵커, 네거티브). 네거티브 = 키워드 매핑 영문 용어(중복 제거) + 메모 원문(정화본).</summary>
    public static (string Anchor, string[] Negative) AvoidanceForNote(string? note)
    {
        var n = SanitizeFeedbackNote(note);
        if (n is null) return ("", Array.Empty<string>());
        var lower = n.ToLowerInvariant();
        var negs = new List<string>(6);
        foreach (var (key, neg) in NoteNegativeMap)
            if (lower.Contains(key, StringComparison.Ordinal) && !ContainsIgnoreCase(negs, neg)) negs.Add(neg);
        negs.Add(n);
        var anchor = negs.Count > 1
            ? "carefully avoid the previously reported flaw (" + string.Join(", ", negs.GetRange(0, negs.Count - 1)) + ")"
            : "carefully avoid the previously reported flaw: " + n;
        return (anchor, negs.ToArray());
    }

    /// <summary>메모 회피 규칙 추가/강화(같은 메모 · 대소문자 무시 → 가중치 +1 · 키워드 병합). lock 안에서 호출.</summary>
    private void UpsertNoteRule(string note, List<string> tokens)
    {
        PlutoLearnedRule? rule = null;
        foreach (var r in _doc.Rules)
            if (r.Kind == "avoid" && r.Reason == NoteReasonLabel && string.Equals(r.CustomNote, note, StringComparison.OrdinalIgnoreCase)) { rule = r; break; }
        if (rule is null)
        {
            var (anchor, neg) = AvoidanceForNote(note);
            rule = new PlutoLearnedRule { Id = NewId("n"), Kind = "avoid", Reason = NoteReasonLabel, CustomNote = note, Keywords = new List<string>(tokens), PromptAnchor = anchor, NegativeTerms = new List<string>(neg), Weight = 1.5 };
            _doc.Rules.Add(rule);
        }
        else
        {
            MergeKeywords(rule.Keywords, tokens);
            rule.Weight = Bump(rule.Weight, 1.0);
        }
        rule.Hits++;
        rule.UpdatedUtc = DateTime.UtcNow;
    }

    /// <summary>🩺 자동 QC 회피 규칙 사유 라벨.</summary>
    public const string QcReasonLabel = "자동 QC 결함";
    /// <summary>🩺 자동 QC 회피 앵커(정지 · 검정 · 손상 방지).</summary>
    public const string QcAvoidAnchor = "continuous visible subject motion from the first to the last frame with steady well-exposed lighting";
    public static readonly string[] QcAvoidNegative = { "frozen frame", "static still image", "black frames", "corrupted frames" };

    /// <summary>
    /// 🩺 렌더 후 QC 가 정지/검정/손상을 감지 — 유사 프롬프트용 진단 회피 규칙을 추가/강화(사유 = <see cref="QcReasonLabel"/> · 진단 요약 보존). 반환 = 규칙 Id.
    /// </summary>
    public string RecordRenderQualityDefect(string? rawPrompt, string? diagnosis)
    {
        var tokens = Tokenize(rawPrompt);
        string id;
        lock (_gate)
        {
            var rule = BestMatch("avoid", QcReasonLabel, tokens, 1);
            if (rule is null && tokens.Count == 0)
                foreach (var r in _doc.Rules)
                    if (r.Kind == "avoid" && r.Reason == QcReasonLabel && r.Keywords.Count == 0) { rule = r; break; }
            if (rule is null)
            {
                rule = new PlutoLearnedRule { Id = NewId("q"), Kind = "avoid", Reason = QcReasonLabel, Keywords = tokens, PromptAnchor = QcAvoidAnchor, NegativeTerms = new List<string>(QcAvoidNegative), Weight = 1.0 };
                _doc.Rules.Add(rule);
            }
            else
            {
                MergeKeywords(rule.Keywords, tokens);
                rule.Weight = Bump(rule.Weight, 1.0);
            }
            rule.Hits++;
            rule.UpdatedUtc = DateTime.UtcNow;
            id = rule.Id;
            Prune();
        }
        Program.Log("PlutoLearn.QcDefect", new InvalidOperationException(id + " · " + (diagnosis ?? "QC 결함")));   // 진단 이력(로그)
        Save();
        RaiseChanged();
        return id;
    }

    /// <summary>프롬프트 정규화 해시(소문자 · 공백 축약 · SHA-256 앞 16 hex) — 갤러리 흡수 중복 판정.</summary>
    public static string PromptHash(string? prompt)
    {
        var sb = new StringBuilder(prompt?.Length ?? 0);
        var space = false;
        foreach (var c in (prompt ?? "").Trim().ToLowerInvariant())
        {
            if (char.IsWhiteSpace(c)) { space = true; continue; }
            if (space && sb.Length > 0) sb.Append(' ');
            space = false;
            sb.Append(c);
        }
        var hash = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexString(hash, 0, 8).ToLowerInvariant();
    }

    /// <summary>갤러리 흡수 기본 가중치(👍 1.0 보다 낮은 기준선).</summary>
    public const double GalleryBaselineWeight = 0.5;

    /// <summary>
    /// 📥 기존 갤러리 학습 흡수 — 저장된 프롬프트들을 긍정 기준선 레시피로 흡수(프롬프트 해시 중복 제거 · 재실행 멱등 · 빈/키워드 없음 제외 · 1회 저장).
    /// 레시피 힌트 = 첫 절(피사체)을 뺀 스타일 절(최대 3).
    /// </summary>
    public PlutoGalleryBootstrapResult ImportGalleryBaseline(IEnumerable<string?> prompts)
    {
        int scanned = 0, imported = 0, dup = 0, skipped = 0;
        lock (_gate)
        {
            foreach (var p in prompts ?? Array.Empty<string?>())
            {
                scanned++;
                var tokens = Tokenize(p);
                if (tokens.Count == 0) { skipped++; continue; }
                var h = PromptHash(p);
                if (_doc.ImportedPromptHashes.Contains(h)) { dup++; continue; }
                _doc.ImportedPromptHashes.Add(h);
                var text = p!.Trim();
                var comma = text.IndexOf(',');
                var hint = ExtractRecipeHint(comma > 0 ? text[..comma] : text, text);
                var recipe = BestMatch("recipe", null, tokens, 2);
                if (recipe is null)
                {
                    recipe = new PlutoLearnedRule { Id = NewId("g"), Kind = "recipe", Keywords = tokens, PromptAnchor = hint, Weight = GalleryBaselineWeight };
                    _doc.Rules.Add(recipe);
                }
                else
                {
                    MergeKeywords(recipe.Keywords, tokens);
                    recipe.Weight = Bump(recipe.Weight, GalleryBaselineWeight);
                    recipe.PromptAnchor ??= hint;
                }
                recipe.Hits++;
                recipe.UpdatedUtc = DateTime.UtcNow;
                imported++;
            }
            while (_doc.ImportedPromptHashes.Count > 4000) _doc.ImportedPromptHashes.RemoveAt(0);
            if (imported > 0) Prune();
        }
        if (imported > 0) { Save(); RaiseChanged(); }
        return new PlutoGalleryBootstrapResult(scanned, imported, dup, skipped);
    }

    /// <summary>
    /// 📥 디렉터리 스캔판 — <c>*.meta.json</c> 사이드카(갤러리 스키마 camelCase <c>prompt</c>)를 재귀 수집(최대 <paramref name="maxFiles"/>) ·
    /// Mock 산출물(<c>isMock</c>/<c>engine=Mock</c>) 제외 · 손상 JSON 은 건너뜀(throw 없음).
    /// </summary>
    public PlutoGalleryBootstrapResult ImportGalleryBaselineFromDirectory(string? root, int maxFiles = 2000)
    {
        var prompts = new List<string?>(64);
        var skipped = 0;
        if (!string.IsNullOrWhiteSpace(root) && Directory.Exists(root))
        {
            try
            {
                var opts = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, MaxRecursionDepth = 6 };
                foreach (var file in Directory.EnumerateFiles(root, "*.meta.json", opts))
                {
                    if (prompts.Count + skipped >= maxFiles) break;
                    try
                    {
                        using var doc = JsonDocument.Parse(File.ReadAllText(file));
                        var r = doc.RootElement;
                        if (r.ValueKind != JsonValueKind.Object) { skipped++; continue; }
                        if ((r.TryGetProperty("isMock", out var m) && m.ValueKind == JsonValueKind.True)
                            || (r.TryGetProperty("engine", out var e) && e.ValueKind == JsonValueKind.String && string.Equals(e.GetString(), "Mock", StringComparison.OrdinalIgnoreCase)))
                        { skipped++; continue; }
                        if (r.TryGetProperty("prompt", out var p) && p.ValueKind == JsonValueKind.String) prompts.Add(p.GetString());
                        else skipped++;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { skipped++; }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Program.Log("PlutoVideoLearningMemoryService.GalleryScan", ex);
            }
        }
        var r2 = ImportGalleryBaseline(prompts);
        return r2 with { Scanned = r2.Scanned + skipped, Skipped = r2.Skipped + skipped };
    }

    /// <summary>문자열 사유 태그 오버로드(라벨 · enum 이름 · 부분 키워드 인식, 미인식 → 서사 중복).</summary>
    public PromptPreflightResult RecordFailureAndGetRefinement(string? rawPrompt, string? reasonTag, int targetDurationSeconds = 5,
        string? aspectRatio = "16:9", bool isAmbientLoop = false, string? existingNegative = null)
        => RecordFailureAndGetRefinement(rawPrompt, ParseReason(reasonTag) ?? PlutoFeedbackReason.NarrativeRepetition, targetDurationSeconds, aspectRatio, isAmbientLoop, existingNegative);

    /// <summary>
    /// 유사 매칭 키워드(소문자 · 영문 3자+/한글 2자+ · 불용어 제외 · 중복 제거 · 최대 10).
    /// 한글↔영문 경계에서 분리("neon밤거리" → neon · 밤거리) · 숫자는 중립(“2개” 분리 안 함) · 1음절 한글은 도메인 개념어(밤·숲·산·춤)만 허용.
    /// </summary>
    public static List<string> Tokenize(string? text)
    {
        var list = new List<string>(10);
        if (string.IsNullOrWhiteSpace(text)) return list;
        var sb = new StringBuilder(24);
        var s = text.ToLowerInvariant();
        var script = 0;   // 0 = 중립(숫자) · 1 = 한글 · 2 = 그 외 문자
        for (var i = 0; i <= s.Length; i++)
        {
            var c = i < s.Length ? s[i] : ' ';
            if (char.IsLetterOrDigit(c))
            {
                var cs = char.IsDigit(c) ? 0 : IsHangul(c) ? 1 : 2;
                if (cs != 0 && script != 0 && cs != script && sb.Length > 0)
                {
                    TryAddToken(list, sb.ToString());
                    sb.Clear();
                    if (list.Count >= 10) break;
                }
                if (cs != 0) script = cs;
                sb.Append(c);
                continue;
            }
            if (sb.Length > 0) { TryAddToken(list, sb.ToString()); sb.Clear(); }
            script = 0;
            if (list.Count >= 10) break;
        }
        return list;
    }

    private static bool IsHangul(char c) => c >= '가' && c <= '힣';

    private static void TryAddToken(List<string> list, string tok)
    {
        var hangul = IsHangul(tok[0]);
        if (tok.Length < (hangul ? 2 : 3) && !(hangul && tok.Length == 1 && IsSingleSyllableConcept(tok[0]))) return;
        foreach (var w in StopWords) if (w == tok) return;
        foreach (var x in list) if (x == tok) return;
        list.Add(tok);
    }

    private static int Overlap(List<string> keywords, List<string> tokens)
    {
        var n = 0;
        foreach (var k in keywords)
            foreach (var t in tokens)
                if (TokenEquals(k, t)) { n++; break; }
        return n;
    }

    // ── 🌐 한/영 이중 언어 의미 점수(개념 동의어 · 조사 · 복수형) ──

    /// <summary>
    /// 도메인 개념 → 한/영 동의어. 한글 다음절 어휘는 접두 일치(조사/복합어: 야경을 · 강아지들 · 바닷가), 1음절은 단독/조사만(밤 · 밤에 — 산책≠산),
    /// 영문은 정확 일치 + 복수형(s/es).
    /// </summary>
    private static readonly (string Concept, string[] Terms)[] ConceptLexicon =
    {
        ("night", new[] { "밤", "야경", "야간", "밤하늘", "밤거리", "한밤", "네온", "달빛", "night", "nighttime", "neon", "midnight", "moonlight", "nightscape" }),
        ("portrait", new[] { "인물", "사람", "여성", "남성", "여자", "남자", "소녀", "소년", "모델", "portrait", "person", "people", "woman", "women", "man", "men", "girl", "boy", "model" }),
        ("animal", new[] { "동물", "강아지", "고양이", "반려견", "반려묘", "새끼", "animal", "dog", "puppy", "puppies", "cat", "kitten", "pet", "wildlife" }),
        ("action", new[] { "스포츠", "농구", "축구", "야구", "달리기", "러닝", "점프", "춤", "sports", "sport", "basketball", "soccer", "football", "running", "runner", "sprint", "jump", "action", "dance", "dancing" }),
        ("landscape", new[] { "풍경", "바다", "바닷가", "해변", "숲", "산", "산맥", "호수", "하늘", "landscape", "scenery", "ocean", "sea", "beach", "forest", "mountain", "lake", "sky" }),
    };

    private static readonly string[] KoParticles = { "에서", "으로", "까지", "부터", "처럼", "들이", "들을", "을", "를", "이", "가", "은", "는", "의", "에", "와", "과", "도", "로", "만", "들" };

    /// <summary>개념 1건의 관련도 가산(정확 일치 1건과 동급 — 이중 언어 동의어는 축자 일치만큼 강한 신호).</summary>
    public const double ConceptMatchScore = 1.0;

    /// <summary>개념 이름 목록(디버그/UI · 비트 순서).</summary>
    public static IReadOnlyList<string> ConceptNames
    {
        get
        {
            var a = new string[ConceptLexicon.Length];
            for (var i = 0; i < a.Length; i++) a[i] = ConceptLexicon[i].Concept;
            return a;
        }
    }

    private static bool IsSingleSyllableConcept(char c)
    {
        foreach (var (_, terms) in ConceptLexicon)
            foreach (var t in terms)
                if (t.Length == 1 && t[0] == c) return true;
        return false;
    }

    /// <summary>한글 조사 제거 길이(최소 1음절 보존 · 비한글은 원 길이).</summary>
    private static int KoStemLength(string t)
    {
        if (t.Length < 2 || !IsHangul(t[0])) return t.Length;
        foreach (var p in KoParticles)
            if (t.Length - p.Length >= 1 && t.EndsWith(p, StringComparison.Ordinal)) return t.Length - p.Length;
        return t.Length;
    }

    /// <summary>키워드 동치 — 정확 · 한글 조사 차이(고양이 ≡ 고양이가 · 어간 2음절+) · 영문 복수형(dog ≡ dogs).</summary>
    private static bool TokenEquals(string a, string b)
    {
        if (a == b) return true;
        if (a.Length == 0 || b.Length == 0) return false;
        if (IsHangul(a[0]) && IsHangul(b[0]))
        {
            int la = KoStemLength(a), lb = KoStemLength(b);
            if (la < a.Length && la == b.Length && string.CompareOrdinal(a, 0, b, 0, la) == 0) return true;
            if (lb < b.Length && lb == a.Length && string.CompareOrdinal(a, 0, b, 0, lb) == 0) return true;
            return la >= 2 && la == lb && string.CompareOrdinal(a, 0, b, 0, la) == 0;
        }
        return IsPlural(a, b) || IsPlural(b, a);
    }

    private static bool IsPlural(string plural, string singular)
        => singular.Length >= 3 && plural.StartsWith(singular, StringComparison.Ordinal)
           && ((plural.Length == singular.Length + 1 && plural[^1] == 's') || (plural.Length == singular.Length + 2 && plural.EndsWith("es", StringComparison.Ordinal)));

    private static bool MatchesTerm(string tok, string term)
    {
        if (IsHangul(term[0]))
        {
            if (!tok.StartsWith(term, StringComparison.Ordinal)) return false;
            return term.Length >= 2 || tok.Length == 1 || KoStemLength(tok) == 1;
        }
        return tok == term || IsPlural(tok, term);
    }

    /// <summary>토큰 1개 → 개념 비트마스크.</summary>
    private static int TermConceptMask(string tok)
    {
        var m = 0;
        if (tok.Length == 0) return 0;
        for (var i = 0; i < ConceptLexicon.Length; i++)
            foreach (var term in ConceptLexicon[i].Terms)
                if (MatchesTerm(tok, term)) { m |= 1 << i; break; }
        return m;
    }

    private static int ConceptMask(List<string> tokens)
    {
        var m = 0;
        foreach (var t in tokens) m |= TermConceptMask(t);
        return m;
    }

    /// <summary>텍스트 → 감지된 도메인 개념(night · portrait · animal · action · landscape).</summary>
    public static IReadOnlyList<string> DetectConcepts(string? text)
    {
        var mask = ConceptMask(Tokenize(text));
        var list = new List<string>(4);
        for (var i = 0; i < ConceptLexicon.Length; i++) if ((mask & (1 << i)) != 0) list.Add(ConceptLexicon[i].Concept);
        return list;
    }

    private static int PopCount(int v) => System.Numerics.BitOperations.PopCount((uint)v);

    /// <summary>
    /// 관련도 = 정확/조사/복수형 일치 키워드 수 + 정확 일치로 이미 설명되지 않은 공유 개념 수 × <see cref="ConceptMatchScore"/>(중복 가산 없음).
    /// </summary>
    private static double RelevanceCore(List<string> keywords, List<string> tokens, int promptMask)
    {
        var exact = 0;
        var exactMask = 0;
        var ruleMask = 0;
        foreach (var k in keywords)
        {
            var km = TermConceptMask(k);
            ruleMask |= km;
            foreach (var t in tokens)
                if (TokenEquals(k, t)) { exact++; exactMask |= km; break; }
        }
        var shared = PopCount(ruleMask & promptMask & ~exactMask);
        return exact + shared * ConceptMatchScore;
    }

    /// <summary>
    /// 최종 점수 = 관련도 × (1 + ln(1+가중치)/ln(1+MaxWeight)) — 가중치 배율은 [~1, 2] 로 묶여, 관련도가 2배인 규칙은 최대 가중치 무관 규칙을 이긴다. 관련도 0 → 0.
    /// </summary>
    private static double ScoreCore(PlutoLearnedRule r, List<string> tokens, int promptMask)
    {
        var rel = RelevanceCore(r.Keywords, tokens, promptMask);
        if (rel <= 0) return 0;
        var w = double.IsNaN(r.Weight) ? 1.0 : Math.Clamp(r.Weight, MinWeight, MaxWeight);
        return rel * (1.0 + Math.Log(1.0 + w) / Math.Log(1.0 + MaxWeight));
    }

    /// <summary>규칙 1건의 프롬프트 의미 점수(테스트/진단용 · 0 = 무관).</summary>
    public static double ScoreRuleForPrompt(PlutoLearnedRule? rule, string? prompt)
    {
        if (rule is null) return 0;
        var tokens = Tokenize(prompt);
        if (tokens.Count == 0) return 0;
        rule.Keywords ??= new List<string>();
        return ScoreCore(rule, tokens, ConceptMask(tokens));
    }

    private static void MergeKeywords(List<string> into, List<string> add)
    {
        foreach (var t in add)
        {
            if (into.Count >= 24) return;
            if (!into.Contains(t)) into.Add(t);
        }
    }

    private PlutoLearnedRule? BestMatch(string kind, string? reason, List<string> tokens, int minOverlap)
    {
        PlutoLearnedRule? best = null;
        var bestOv = 0;
        foreach (var r in _doc.Rules)
        {
            if (r.Kind != kind || (reason is not null && r.Reason != reason)) continue;
            var ov = Overlap(r.Keywords, tokens);
            if (ov >= minOverlap && ov > bestOv) { best = r; bestOv = ov; }
        }
        return best;
    }

    private int AddTop(string kind, List<string> tokens, int promptMask, int max, List<string> anchors, List<string> negs, List<string> ids, DateTime now, ref bool touched)
    {
        if (tokens.Count == 0) return 0;
        var picked = new List<PlutoLearnedRule>(max + 1);
        var scores = new List<double>(max + 1);
        foreach (var r in _doc.Rules)
        {
            if (r.Kind != kind) continue;
            var s = ScoreCore(r, tokens, promptMask);
            if (s <= 0) continue;
            var i = 0;
            while (i < picked.Count && RanksAtLeast(picked[i], scores[i], r, s)) i++;
            if (i < max)
            {
                picked.Insert(i, r);
                scores.Insert(i, s);
                if (picked.Count > max) { picked.RemoveAt(max); scores.RemoveAt(max); }
            }
        }
        foreach (var r in picked)
        {
            Add(r, anchors, negs, ids);
            if (now - r.LastUsedUtc >= TimeSpan.FromDays(1)) touched = true;
            r.LastUsedUtc = now;
        }
        return picked.Count;
    }

    /// <summary>a 가 b 이상 순위인가 — 📌 고정(관련 규칙 중) 우선 → 의미 점수(관련도 × 가중치 배율) → 가중치(동점 시 먼저 온 규칙).</summary>
    private static bool RanksAtLeast(PlutoLearnedRule a, double sa, PlutoLearnedRule b, double sb)
    {
        if (a.IsPinned != b.IsPinned) return a.IsPinned;
        if (Math.Abs(sa - sb) > 1e-9) return sa > sb;
        return a.Weight >= b.Weight;
    }

    /// <summary>가중치 증감 — [MinWeight, MaxWeight] 고정(NaN → 1.0).</summary>
    private static double Bump(double w, double delta)
    {
        var v = w + delta;
        return double.IsNaN(v) ? 1.0 : Math.Clamp(v, MinWeight, MaxWeight);
    }

    /// <summary>마지막 활동 시각(갱신 · 적용 중 최신).</summary>
    private static DateTime LastActivity(PlutoLearnedRule r) => r.LastUsedUtc > r.UpdatedUtc ? r.LastUsedUtc : r.UpdatedUtc;

    private static void Add(PlutoLearnedRule r, List<string> anchors, List<string> negs, List<string> ids)
    {
        if (!string.IsNullOrWhiteSpace(r.PromptAnchor) && !ContainsIgnoreCase(anchors, r.PromptAnchor)) anchors.Add(r.PromptAnchor);
        foreach (var n in r.NegativeTerms) if (!ContainsIgnoreCase(negs, n)) negs.Add(n);
        ids.Add(r.Id);
    }

    private static bool ContainsIgnoreCase(List<string> list, string s)
    {
        foreach (var x in list) if (string.Equals(x, s, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    /// <summary>보정본에서 원문에 없던 스타일 절(디렉터 범용 앵커 제외 · 최대 3절) → 레시피 힌트.</summary>
    public static string? ExtractRecipeHint(string? raw, string? refined)
    {
        if (string.IsNullOrWhiteSpace(refined)) return null;
        var rawLower = (raw ?? "").ToLowerInvariant();
        var stripped = PromptPreflightDirector.StripAnchors(refined);
        var sb = new StringBuilder(160);
        var n = 0;
        foreach (var part in stripped.Split(',', '.'))
        {
            var c = part.Trim();
            if (c.Length < 8 || c.Length > 120 || rawLower.Contains(c.ToLowerInvariant(), StringComparison.Ordinal)) continue;
            if (PromptPreflightDirector.IsDirectorAnchor(c)) continue;
            if (sb.Length > 0) sb.Append(", ");
            sb.Append(c);
            if (++n >= 3) break;
        }
        return sb.Length == 0 ? null : sb.ToString();
    }

    private static bool EnsureSeeds(PlutoDirectorMemoryDocument doc)
    {
        var added = false;
        added |= Seed(doc, "seed-subject", PromptPreflightDirector.SubjectAnchor, null, false);
        added |= Seed(doc, "seed-framing", PromptPreflightDirector.CameraAnchor + ", steady tracking when the subject moves", null, false);
        added |= Seed(doc, "seed-physics", PromptPreflightDirector.PhysicsAnchor + ", forward cause-and-effect", null, false);
        added |= Seed(doc, "seed-anti-distortion", null, new[] { "distorted face", "melting objects", "warped geometry" }, false);
        added |= Seed(doc, "seed-ambient", PromptPreflightDirector.AmbientLightingAnchor, null, true);
        return added;
    }

    private static bool Seed(PlutoDirectorMemoryDocument doc, string id, string? anchor, string[]? neg, bool ambientOnly)
    {
        foreach (var r in doc.Rules) if (r.Id == id) return false;
        doc.Rules.Add(new PlutoLearnedRule
        {
            Id = id, Kind = "seed", PromptAnchor = anchor, NegativeTerms = neg is null ? new List<string>() : new List<string>(neg), AmbientOnly = ambientOnly,
            Weight = 1.0, UpdatedUtc = DateTime.UtcNow,
        });
        return true;
    }

    private void Prune()
    {
        while (_doc.Rules.Count > MaxRules)
        {
            var idx = -1;
            for (var i = 0; i < _doc.Rules.Count; i++)
            {
                var r = _doc.Rules[i];
                if (r.Kind == "seed" || r.IsPinned) continue;   // 📌 고정은 정리 면제(상한 MaxPinnedRules)
                if (idx < 0 || r.Weight < _doc.Rules[idx].Weight || (r.Weight == _doc.Rules[idx].Weight && r.UpdatedUtc < _doc.Rules[idx].UpdatedUtc)) idx = i;
            }
            if (idx < 0) return;
            _doc.Rules.RemoveAt(idx);
        }
    }

    private static string NewId(string prefix) => prefix + "-" + Guid.NewGuid().ToString("N").Substring(0, 12);

    private static PlutoLearnedRule Clone(PlutoLearnedRule r) => new()
    {
        Id = r.Id, Kind = r.Kind, Keywords = new List<string>(r.Keywords), PromptAnchor = r.PromptAnchor, NegativeTerms = new List<string>(r.NegativeTerms),
        Reason = r.Reason, CustomNote = r.CustomNote, AmbientOnly = r.AmbientOnly, Weight = r.Weight, Hits = r.Hits, UpdatedUtc = r.UpdatedUtc,
        IsPinned = r.IsPinned, LastUsedUtc = r.LastUsedUtc,
    };

    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    /// <summary>
    /// 본 파일 → 실패 시 손상본을 <c>.corrupt</c> 로 격리(다음 저장이 덮어써 학습이 소실되지 않도록) 후 <c>.bak</c>(마지막 정상본) 복구.
    /// <paramref name="recoveredFromBackup"/> = 백업에서 복구됨(본 파일 재기록 필요).
    /// </summary>
    private static PlutoDirectorMemoryDocument? LoadWithRecovery(string path, out bool recoveredFromBackup, out bool mainValid)
    {
        recoveredFromBackup = false;
        var doc = Load(path, out var corrupt);
        mainValid = doc is not null;
        if (doc is not null) return doc;
        if (corrupt)
        {
            try { File.Copy(path, path + CorruptSuffix, overwrite: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Program.Log("PlutoVideoLearningMemoryService.Quarantine", ex); }
        }
        if (!corrupt && File.Exists(path)) return null;   // IO 잠김 등 — 백업으로 덮어쓰지 않음
        doc = Load(path + BackupSuffix, out _);
        if (doc is not null) { recoveredFromBackup = true; Program.Log("PlutoVideoLearningMemoryService.Recovered", new InvalidDataException("백업(.bak)에서 학습 메모리 복구")); }
        return doc;
    }

    private static PlutoDirectorMemoryDocument? Load(string path, out bool corrupt)
    {
        corrupt = false;
        try
        {
            if (!File.Exists(path)) return null;
            var doc = JsonSerializer.Deserialize<PlutoDirectorMemoryDocument>(File.ReadAllText(path), JsonOpts);
            if (doc?.Rules is null) { corrupt = true; return null; }
            doc.Rules.RemoveAll(r => r is null || string.IsNullOrWhiteSpace(r.Id));
            doc.ImportedPromptHashes ??= new List<string>();
            foreach (var r in doc.Rules) Normalize(r);
            return doc;
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            Program.Log("PlutoVideoLearningMemoryService.Load", ex);
            corrupt = true;
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Program.Log("PlutoVideoLearningMemoryService.Load", ex);
            return null;
        }
    }

    /// <summary>구 스키마/수기 편집 보정 — null 목록 · NaN/범위 밖 가중치 · 누락 LastUsedUtc(→ UpdatedUtc).</summary>
    private static void Normalize(PlutoLearnedRule r)
    {
        r.Keywords ??= new List<string>();
        r.NegativeTerms ??= new List<string>();
        r.Kind ??= "seed";
        if (double.IsNaN(r.Weight) || double.IsInfinity(r.Weight)) r.Weight = 1.0;
        r.Weight = Math.Clamp(r.Weight, MinWeight, MaxWeight);
        if (r.LastUsedUtc == default) r.LastUsedUtc = r.UpdatedUtc;
        // 미래 시각(수기 편집 · 시계 오차 PC 동기화) → 지금 — 미래 시각 규칙은 오래된 규칙 감쇠를 영구히 회피한다.
        var now = DateTime.UtcNow;
        if (r.UpdatedUtc > now.AddDays(1)) r.UpdatedUtc = now;
        if (r.LastUsedUtc > now.AddDays(1)) r.LastUsedUtc = now;
        if (r.Kind == "seed") r.IsPinned = false;
    }

    /// <summary>원자적 저장(temp → move) · 직전 정상본은 <c>.bak</c> 로 보존 · 동시 저장 직렬화 · IO 실패는 로그만.</summary>
    public void Save()
    {
        lock (_saveGate)
        {
            string json;
            lock (_gate) json = JsonSerializer.Serialize(_doc, JsonOpts);
            try
            {
                var dir = Path.GetDirectoryName(FilePath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                var tmp = FilePath + ".tmp";
                File.WriteAllText(tmp, json, new UTF8Encoding(false));
                if (_mainValid && File.Exists(FilePath)) File.Copy(FilePath, FilePath + BackupSuffix, overwrite: true);   // 정상본만 백업(손상본으로 .bak 오염 금지)
                File.Move(tmp, FilePath, overwrite: true);
                _mainValid = true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Program.Log("PlutoVideoLearningMemoryService.Save", ex);
            }
        }
    }

    // ── 🧠 학습 뇌 관리(목록 · 📌 고정 · 🗑️ 삭제 · 🧹 미고정 초기화 · 오래된 규칙 감쇠) ──

    /// <summary>학습(비 seed) 규칙 목록 — 📌 고정 → 가중치 → 최근 활동 순(복사본).</summary>
    public IReadOnlyList<PlutoLearnedRule> ListRules(PlutoRuleFilter filter = PlutoRuleFilter.All)
    {
        var list = new List<PlutoLearnedRule>();
        lock (_gate)
        {
            foreach (var r in _doc.Rules)
            {
                if (r.Kind == "seed") continue;
                var keep = filter switch
                {
                    PlutoRuleFilter.Recipes => r.Kind == "recipe",
                    PlutoRuleFilter.Avoid => r.Kind == "avoid",
                    PlutoRuleFilter.Pinned => r.IsPinned,
                    _ => true,
                };
                if (keep) list.Add(Clone(r));
            }
        }
        list.Sort(static (a, b) =>
        {
            if (a.IsPinned != b.IsPinned) return a.IsPinned ? -1 : 1;
            var w = b.Weight.CompareTo(a.Weight);
            return w != 0 ? w : LastActivity(b).CompareTo(LastActivity(a));
        });
        return list;
    }

    /// <summary>학습 뇌 요약 통계.</summary>
    public PlutoLearningBrainStats GetStats()
    {
        int recipes = 0, avoid = 0, pinned = 0, hits = 0;
        lock (_gate)
        {
            foreach (var r in _doc.Rules)
            {
                if (r.Kind == "recipe") recipes++;
                else if (r.Kind == "avoid") avoid++;
                else continue;
                if (r.IsPinned) pinned++;
                hits += r.Hits;
            }
        }
        return new PlutoLearningBrainStats(recipes, avoid, pinned, hits);
    }

    /// <summary>📌 고정/해제 토글 — seed 불가 · 고정 상한 <see cref="MaxPinnedRules"/>.</summary>
    public PlutoRuleActionResult TogglePinRule(string? id)
    {
        bool pinned;
        lock (_gate)
        {
            var r = Find(id);
            if (r is null) return new PlutoRuleActionResult(false, "⚠ 규칙을 찾을 수 없습니다(이미 삭제됨).");
            if (r.Kind == "seed") return new PlutoRuleActionResult(false, "⚠ 기본(seed) 규칙은 항상 적용되어 고정 대상이 아닙니다.");
            if (!r.IsPinned)
            {
                var n = 0;
                foreach (var x in _doc.Rules) if (x.IsPinned) n++;
                if (n >= MaxPinnedRules) return new PlutoRuleActionResult(false, "⚠ 고정 한도(" + MaxPinnedRules.ToString(CultureInfo.InvariantCulture) + "건) 초과 — 다른 규칙 고정을 먼저 해제하세요.");
            }
            r.IsPinned = !r.IsPinned;
            pinned = r.IsPinned;
        }
        Save();
        RaiseChanged();
        return new PlutoRuleActionResult(true, pinned ? "📌 고정됨 — 유사 프롬프트에서 최우선 적용 · 감쇠/정리 면제" : "📌 고정 해제됨");
    }

    /// <summary>🗑️ 학습 규칙 1건 삭제 — seed · 📌 고정 규칙은 거부(고정 해제 후 삭제).</summary>
    public PlutoRuleActionResult DeleteRule(string? id)
    {
        lock (_gate)
        {
            var r = Find(id);
            if (r is null) return new PlutoRuleActionResult(false, "⚠ 규칙을 찾을 수 없습니다(이미 삭제됨).");
            if (r.Kind == "seed") return new PlutoRuleActionResult(false, "⚠ 기본(seed) 규칙은 삭제할 수 없습니다.");
            if (r.IsPinned) return new PlutoRuleActionResult(false, "⚠ 고정된 규칙입니다 — 📌 고정 해제 후 삭제하세요.");
            _doc.Rules.Remove(r);
        }
        Save();
        RaiseChanged();
        return new PlutoRuleActionResult(true, "🗑️ 규칙 삭제됨");
    }

    /// <summary>
    /// 🧹 미고정 학습 초기화 — 고정되지 않은 학습 규칙 전부 삭제 · seed 가중치 1.0 복원 · 갤러리 흡수 해시 비움(재흡수 가능). 반환 = 삭제 건수.
    /// </summary>
    public int ResetUnpinnedRules()
    {
        int removed;
        lock (_gate)
        {
            removed = _doc.Rules.RemoveAll(static r => r.Kind != "seed" && !r.IsPinned);
            foreach (var r in _doc.Rules) if (r.Kind == "seed") r.Weight = 1.0;
            _doc.ImportedPromptHashes.Clear();
            EnsureSeeds(_doc);
        }
        Save();
        RaiseChanged();
        return removed;
    }

    /// <summary>
    /// ⏳ 오래된 규칙 감쇠 — 미고정 학습 규칙 중 마지막 활동이 <see cref="StaleDecayDays"/> 일을 넘긴 것의 가중치 ×<see cref="StaleDecayFactor"/>(하한 MinWeight).
    /// 하루 1회 게이트(재시작마다 반복 감쇠 금지). 반환 = 감쇠된 규칙 수.
    /// </summary>
    public int ApplyStaleDecay(DateTime nowUtc)
    {
        var n = ApplyStaleDecayCore(nowUtc);
        if (n > 0) { Save(); RaiseChanged(); }
        return n;
    }

    private int ApplyStaleDecayCore(DateTime nowUtc)
    {
        var n = 0;
        lock (_gate)
        {
            if (nowUtc - _doc.LastDecayUtc < TimeSpan.FromDays(1)) return 0;
            _doc.LastDecayUtc = nowUtc;
            var cutoff = nowUtc - TimeSpan.FromDays(StaleDecayDays);
            foreach (var r in _doc.Rules)
            {
                if (r.Kind == "seed" || r.IsPinned || LastActivity(r) >= cutoff || r.Weight <= MinWeight) continue;
                r.Weight = Math.Max(MinWeight, r.Weight * StaleDecayFactor);
                n++;
            }
        }
        return n;
    }

    // ── 📤 학습 뇌 내보내기 · 📥 병합 가져오기 ──

    /// <summary>내보내기 포맷 식별자 · 버전.</summary>
    public const string ExportFormat = "pfs.pluto.learning-brain";
    public const int ExportFormatVersion = 1;
    /// <summary>가져오기 입력 상한(문자 · 1 MiB) — 200규칙 정상본은 수백 KB 이하.</summary>
    public const int MaxImportChars = 1024 * 1024;
    /// <summary>가져오기 파일 상한(바이트 · UI 사전 검사).</summary>
    public const long MaxImportBytes = 1024L * 1024L;
    /// <summary>한 번에 검토할 최대 규칙 수(초과 → 거부).</summary>
    public const int MaxImportRules = 1000;
    private const int MaxImportKeywordChars = 40;
    private const int MaxImportAnchorChars = 240;
    private const int MaxImportNegativeChars = 80;
    private const int MaxImportNegatives = 16;
    private const int MaxImportReasonChars = 40;
    private const int MaxRuleKeywords = 24;

    private static readonly JsonSerializerOptions ImportJsonOpts = new() { PropertyNameCaseInsensitive = true, MaxDepth = 16 };

    /// <summary>
    /// 📤 학습 뇌 스냅샷 JSON — 학습(비 seed) 성공 레시피 · 회피 규칙 전부(📌 · 가중치 · 적중 · 시각 포함) + 포맷/버전/건수 헤더. 원본 비변경.
    /// </summary>
    public string ExportMemoryJson()
    {
        var export = new PlutoLearningBrainExport { Format = ExportFormat, Version = ExportFormatVersion, ExportedUtc = DateTime.UtcNow };
        lock (_gate)
        {
            foreach (var r in _doc.Rules)
            {
                if (r.Kind != "recipe" && r.Kind != "avoid") continue;
                export.Rules.Add(Clone(r));
                if (r.IsPinned) export.PinnedCount++;
            }
        }
        export.RuleCount = export.Rules.Count;
        return JsonSerializer.Serialize(export, JsonOpts);
    }

    /// <summary>
    /// 📤 내보내기 파일 저장(<c>…\PromptFlowStudio\exports\pluto_brain_yyyyMMdd_HHmmss.json</c> · 원자 쓰기 · 기존 파일 비덮어쓰기). 실패 → null.
    /// </summary>
    public string? ExportMemoryToFile(string? directory = null)
    {
        try
        {
            var dir = string.IsNullOrWhiteSpace(directory)
                ? Path.Combine(Path.GetDirectoryName(FilePath) ?? Path.GetTempPath(), "exports")
                : directory;
            Directory.CreateDirectory(dir);
            var stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
            var path = Path.Combine(dir, "pluto_brain_" + stamp + ".json");
            for (var i = 2; File.Exists(path) && i < 100; i++) path = Path.Combine(dir, "pluto_brain_" + stamp + "_" + i.ToString(CultureInfo.InvariantCulture) + ".json");
            if (File.Exists(path)) return null;
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, ExportMemoryJson(), new UTF8Encoding(false));
            File.Move(tmp, path, overwrite: false);
            return path;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            Program.Log("PlutoVideoLearningMemoryService.ExportFile", ex);
            return null;
        }
    }

    /// <summary>
    /// 📥 병합 가져오기 — 스키마/포맷/크기 검증 → 규칙별 정화(제어문자 · 주입 문자 · 길이 · 가중치/시각 범위) → 기존 규칙과 중복 병합
    /// (높은 가중치 · 📌 OR · 키워드/네거티브 합집합 · 현재 학습 비삭제) → 신규는 남은 용량(<see cref="MaxRules"/>)만큼 가중치순 추가 ·
    /// 📌 상한(<see cref="MaxPinnedRules"/>) 초과분은 미고정으로 흡수 · 반대 종류 동일 앵커는 충돌로 제외. 실패 시 메모리 무변경.
    /// </summary>
    public PlutoBrainImportResult ImportAndMergeMemoryJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return PlutoBrainImportResult.Fail("⚠ 가져올 JSON 이 비어 있습니다.");
        if (json.Length > MaxImportChars)
            return PlutoBrainImportResult.Fail("⚠ 파일이 너무 큽니다(" + (json.Length / 1024).ToString(CultureInfo.InvariantCulture) + " KB · 최대 "
                + (MaxImportChars / 1024).ToString(CultureInfo.InvariantCulture) + " KB) — 플루토 학습 뇌 내보내기 파일인지 확인하세요.");
        List<PlutoLearnedRule?>? incoming;
        try
        {
            using var probe = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 16, CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            var root = probe.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return PlutoBrainImportResult.Fail("⚠ 학습 뇌 JSON 형식이 아닙니다(최상위가 객체가 아님).");
            if (TryGetPropertyIgnoreCase(root, "Format", out var fmt))
            {
                if (fmt.ValueKind != JsonValueKind.String || !string.Equals(fmt.GetString(), ExportFormat, StringComparison.Ordinal))
                    return PlutoBrainImportResult.Fail("⚠ 플루토 학습 뇌 내보내기 파일이 아닙니다(포맷 불일치).");
                if (!TryGetPropertyIgnoreCase(root, "Version", out var ver) || ver.ValueKind != JsonValueKind.Number || !ver.TryGetInt32(out var v) || v < 1 || v > ExportFormatVersion)
                    return PlutoBrainImportResult.Fail("⚠ 지원하지 않는 내보내기 버전입니다 — 앱을 업데이트한 뒤 다시 시도하세요.");
            }
            else if (!TryGetPropertyIgnoreCase(root, "SchemaVersion", out var sv) || sv.ValueKind != JsonValueKind.Number || !sv.TryGetInt32(out var s) || s < 1 || s > SchemaVersion)
            {
                return PlutoBrainImportResult.Fail("⚠ 플루토 학습 뇌 JSON 이 아닙니다(Format/SchemaVersion 없음).");
            }
            if (!TryGetPropertyIgnoreCase(root, "Rules", out var rulesEl) || rulesEl.ValueKind != JsonValueKind.Array)
                return PlutoBrainImportResult.Fail("⚠ 규칙 목록(Rules)이 없습니다.");
            if (rulesEl.GetArrayLength() > MaxImportRules)
                return PlutoBrainImportResult.Fail("⚠ 규칙이 너무 많습니다(" + rulesEl.GetArrayLength().ToString(CultureInfo.InvariantCulture) + "건 · 최대 "
                    + MaxImportRules.ToString(CultureInfo.InvariantCulture) + "건).");
            incoming = rulesEl.Deserialize<List<PlutoLearnedRule?>>(ImportJsonOpts);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException or ArgumentException)
        {
            return PlutoBrainImportResult.Fail("⚠ JSON 형식 오류 — 파일이 손상되었거나 잘렸습니다(" + ex.GetType().Name + ").");
        }
        if (incoming is null) return PlutoBrainImportResult.Fail("⚠ 규칙 목록(Rules)이 없습니다.");

        int added = 0, merged = 0, skipped = 0, conflicts = 0, pinsDropped = 0, overCap = 0;
        var now = DateTime.UtcNow;
        lock (_gate)
        {
            var pins = 0;
            foreach (var r in _doc.Rules) if (r.IsPinned) pins++;
            var fresh = new List<PlutoLearnedRule>(incoming.Count);
            foreach (var raw in incoming)
            {
                var r = SanitizeImported(raw, now);
                if (r is null) { skipped++; continue; }
                if (ConflictsWithOpposite(r)) { conflicts++; continue; }
                var dup = FindDuplicate(r) ?? FindDuplicateIn(fresh, r);
                if (dup is not null)
                {
                    var wantPin = r.IsPinned && !dup.IsPinned;
                    if (wantPin && pins >= MaxPinnedRules) { pinsDropped++; wantPin = false; }
                    MergeInto(dup, r, wantPin);
                    if (wantPin && _doc.Rules.Contains(dup)) pins++;
                    merged++;
                    continue;
                }
                fresh.Add(r);
            }
            // 신규 — 📌 → 가중치 내림차순으로 남은 용량만큼(현재 학습은 절대 밀어내지 않음).
            fresh.Sort(static (a, b) => a.IsPinned != b.IsPinned ? (a.IsPinned ? -1 : 1) : b.Weight.CompareTo(a.Weight));
            foreach (var r in fresh)
            {
                if (_doc.Rules.Count >= MaxRules) { overCap++; continue; }
                if (Find(r.Id) is not null) r.Id = NewId(r.Kind == "recipe" ? "r" : "a");
                if (r.IsPinned)
                {
                    if (pins >= MaxPinnedRules) { r.IsPinned = false; pinsDropped++; }
                    else pins++;
                }
                _doc.Rules.Add(r);
                added++;
            }
        }
        if (added + merged > 0) { Save(); RaiseChanged(); }
        var sb = new StringBuilder(96);
        sb.Append("📥 학습 뇌 가져오기 — 추가 ").Append(added.ToString(CultureInfo.InvariantCulture)).Append("건, 병합 ").Append(merged.ToString(CultureInfo.InvariantCulture)).Append("건");
        if (skipped > 0) sb.Append(" · 무효 제외 ").Append(skipped.ToString(CultureInfo.InvariantCulture)).Append("건");
        if (conflicts > 0) sb.Append(" · 충돌 제외 ").Append(conflicts.ToString(CultureInfo.InvariantCulture)).Append("건");
        if (overCap > 0) sb.Append(" · 용량(").Append(MaxRules.ToString(CultureInfo.InvariantCulture)).Append("건) 초과 ").Append(overCap.ToString(CultureInfo.InvariantCulture)).Append("건");
        if (pinsDropped > 0) sb.Append(" · 📌 한도로 미고정 ").Append(pinsDropped.ToString(CultureInfo.InvariantCulture)).Append("건");
        return new PlutoBrainImportResult(true, added, merged, skipped, conflicts, overCap, pinsDropped, sb.ToString());
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement obj, string name, out JsonElement value)
    {
        foreach (var p in obj.EnumerateObject())
            if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)) { value = p.Value; return true; }
        value = default;
        return false;
    }

    /// <summary>
    /// 가져온 규칙 1건 정화 — seed/미지 종류 · 앵커·네거티브 모두 없음 → null. 제어문자/주입 문자 제거 · 길이 상한 · 가중치 NaN/범위 보정 ·
    /// 미래 시각(감쇠 영구 회피) → now · Id 문자 집합 제한(빈 Id → 신규).
    /// </summary>
    internal static PlutoLearnedRule? SanitizeImported(PlutoLearnedRule? raw, DateTime nowUtc)
    {
        if (raw is null) return null;
        var kind = (raw.Kind ?? "").Trim().ToLowerInvariant();
        if (kind != "recipe" && kind != "avoid") return null;
        var r = new PlutoLearnedRule { Kind = kind };
        foreach (var k in raw.Keywords ?? new List<string>())
        {
            if (r.Keywords.Count >= MaxRuleKeywords) break;
            var t = SanitizeLine(k, MaxImportKeywordChars)?.ToLowerInvariant();
            if (t is not null && !r.Keywords.Contains(t)) r.Keywords.Add(t);
        }
        r.PromptAnchor = SanitizeLine(raw.PromptAnchor, MaxImportAnchorChars);
        foreach (var n in raw.NegativeTerms ?? new List<string>())
        {
            if (r.NegativeTerms.Count >= MaxImportNegatives) break;
            var t = SanitizeLine(n, MaxImportNegativeChars);
            if (t is not null && !ContainsIgnoreCase(r.NegativeTerms, t)) r.NegativeTerms.Add(t);
        }
        if (r.PromptAnchor is null && r.NegativeTerms.Count == 0) return null;
        if (kind == "avoid")
        {
            r.Reason = SanitizeLine(raw.Reason, MaxImportReasonChars);
            r.CustomNote = SanitizeFeedbackNote(raw.CustomNote);
        }
        r.AmbientOnly = raw.AmbientOnly;
        r.Weight = double.IsNaN(raw.Weight) || double.IsInfinity(raw.Weight) ? 1.0 : Math.Clamp(raw.Weight, MinWeight, MaxWeight);
        r.Hits = Math.Max(0, raw.Hits);
        r.UpdatedUtc = ClampTime(raw.UpdatedUtc, nowUtc);
        r.LastUsedUtc = raw.LastUsedUtc == default ? r.UpdatedUtc : ClampTime(raw.LastUsedUtc, nowUtc);
        r.IsPinned = raw.IsPinned;
        var id = SanitizeId(raw.Id);
        r.Id = id is null || id.StartsWith("seed-", StringComparison.Ordinal) ? NewId(kind == "recipe" ? "r" : "a") : id;
        return r;
    }

    private static DateTime ClampTime(DateTime t, DateTime nowUtc)
    {
        if (t == default) return nowUtc;
        var u = t.Kind == DateTimeKind.Local ? t.ToUniversalTime() : DateTime.SpecifyKind(t, DateTimeKind.Utc);
        return u > nowUtc ? nowUtc : u;
    }

    private static string? SanitizeId(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        var sb = new StringBuilder(Math.Min(id.Length, 48));
        foreach (var c in id)
        {
            if (c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '-' or '_') sb.Append(c);
            if (sb.Length >= 48) break;
        }
        return sb.Length == 0 ? null : sb.ToString();
    }

    /// <summary>1줄 정화(제어문자/개행 → 공백 · 꺾쇠·중괄호·백틱·따옴표·역슬래시 제거 · 공백 축약 · 길이 상한 · 서러게이트 보존). 비면 null.</summary>
    internal static string? SanitizeLine(string? s, int maxChars)
    {
        if (string.IsNullOrWhiteSpace(s) || maxChars <= 0) return null;
        var sb = new StringBuilder(Math.Min(s.Length, maxChars + 8));
        var space = false;
        foreach (var ch in s)
        {
            if (char.IsControl(ch) || char.IsWhiteSpace(ch) || ch is '​' or '‌' or '‍' or '⁠' or '﻿') { space = sb.Length > 0; continue; }
            if (ch is '<' or '>' or '{' or '}' or '`' or '"' or '\\') continue;
            if (space) { sb.Append(' '); space = false; }
            sb.Append(ch);
            if (sb.Length >= maxChars) break;
        }
        if (sb.Length > maxChars) sb.Length = maxChars;
        if (sb.Length > 0 && char.IsHighSurrogate(sb[^1])) sb.Length--;
        var t = sb.ToString().Trim();
        return t.Length == 0 ? null : t;
    }

    /// <summary>같은 규칙인가 — 같은 Id(같은 종류) 또는 같은 종류·사유 + 같은 메모/앵커(대소문자 무시) + 키워드 겹침(둘 다 범용이면 일치).</summary>
    private static bool SameRule(PlutoLearnedRule a, PlutoLearnedRule b)
    {
        if (a.Kind != b.Kind) return false;
        if (string.Equals(a.Id, b.Id, StringComparison.Ordinal)) return true;
        if (!string.Equals(a.Reason ?? "", b.Reason ?? "", StringComparison.Ordinal)) return false;
        var sameText = a.CustomNote is not null || b.CustomNote is not null
            ? string.Equals(a.CustomNote, b.CustomNote, StringComparison.OrdinalIgnoreCase)
            : string.Equals(a.PromptAnchor ?? "", b.PromptAnchor ?? "", StringComparison.OrdinalIgnoreCase);
        if (!sameText) return false;
        if (a.Keywords.Count == 0 && b.Keywords.Count == 0) return true;
        return Overlap(a.Keywords, b.Keywords) > 0;
    }

    private PlutoLearnedRule? FindDuplicate(PlutoLearnedRule r)
    {
        foreach (var x in _doc.Rules) if (x.Kind != "seed" && SameRule(x, r)) return x;
        return null;
    }

    private static PlutoLearnedRule? FindDuplicateIn(List<PlutoLearnedRule> list, PlutoLearnedRule r)
    {
        foreach (var x in list) if (SameRule(x, r)) return x;
        return null;
    }

    /// <summary>반대 종류(👍↔👎) 규칙과 같은 앵커 + 키워드 겹침 — 학습이 서로 상쇄되는 모순 규칙.</summary>
    private bool ConflictsWithOpposite(PlutoLearnedRule r)
    {
        if (string.IsNullOrWhiteSpace(r.PromptAnchor)) return false;
        foreach (var x in _doc.Rules)
        {
            if (x.Kind == "seed" || x.Kind == r.Kind) continue;
            if (string.Equals(x.PromptAnchor, r.PromptAnchor, StringComparison.OrdinalIgnoreCase)
                && ((x.Keywords.Count == 0 && r.Keywords.Count == 0) || Overlap(x.Keywords, r.Keywords) > 0)) return true;
        }
        return false;
    }

    /// <summary>중복 병합 — 높은 가중치 · 큰 적중 · 최근 시각 · 📌 승격(허용 시) · 키워드/네거티브 합집합(상한) · 비어 있는 앵커만 보충.</summary>
    private static void MergeInto(PlutoLearnedRule into, PlutoLearnedRule from, bool pin)
    {
        into.Weight = Math.Max(into.Weight, from.Weight);
        into.Hits = Math.Max(into.Hits, from.Hits);
        if (from.UpdatedUtc > into.UpdatedUtc) into.UpdatedUtc = from.UpdatedUtc;
        if (from.LastUsedUtc > into.LastUsedUtc) into.LastUsedUtc = from.LastUsedUtc;
        if (pin) into.IsPinned = true;
        foreach (var k in from.Keywords)
        {
            if (into.Keywords.Count >= MaxRuleKeywords) break;
            if (!into.Keywords.Contains(k)) into.Keywords.Add(k);
        }
        foreach (var n in from.NegativeTerms)
        {
            if (into.NegativeTerms.Count >= MaxImportNegatives) break;
            if (!ContainsIgnoreCase(into.NegativeTerms, n)) into.NegativeTerms.Add(n);
        }
        if (string.IsNullOrWhiteSpace(into.PromptAnchor)) into.PromptAnchor = from.PromptAnchor;
    }

    private PlutoLearnedRule? Find(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        foreach (var r in _doc.Rules) if (string.Equals(r.Id, id, StringComparison.Ordinal)) return r;
        return null;
    }

    private void RaiseChanged()
    {
        var h = Changed;
        if (h is null) return;
        foreach (Action a in h.GetInvocationList())
        {
            try { a(); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { Program.Log("PlutoVideoLearningMemoryService.Changed", ex); }
        }
    }

    /// <summary>디버그 요약(예: "학습 3건").</summary>
    public override string ToString() => "학습 " + LearnedRuleCount.ToString(CultureInfo.InvariantCulture) + "건";
}
