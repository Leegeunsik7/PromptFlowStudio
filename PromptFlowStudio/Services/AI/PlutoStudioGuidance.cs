using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using PromptFlowStudio.Services.Render;

namespace PromptFlowStudio.Services.AI;

/// <summary>
/// 🧠 플루토 학습 메모리 → 스튜디오(24/7 라이브 · 커머셜 브랜드) 프롬프트 결선 헬퍼.
///   ▸ 👍 레시피/seed 앵커는 최대 <see cref="MaxStudioAnchors"/>개 멱등 부착, 👎 회피 용어는 작업 메타 네거티브(<see cref="VideoEngineRenderExecutionEngine.MetaNegativePrompt"/>)로 병합.
///   ▸ 보호 용어(브랜드명·제품 소재 등)를 포함한 학습 네거티브는 제외 — 명시적 브랜드 앵커가 학습 규칙보다 우선.
///   ▸ 메모리 부재/예외는 <see cref="PlutoLearnedGuidance.Empty"/> 로 폴백(절대 throw 하지 않음).
/// </summary>
public static class PlutoStudioGuidance
{
    public const int MaxStudioAnchors = 2;
    public const int MaxRuleIdsInMeta = 8;
    public const string MetaLearnedRules = "pluto.learnedRules";
    public const string MetaRuleIds = "pluto.ruleIds";

    /// <summary>메모리 조회(부재 · 빈 키 · 예외 → Empty).</summary>
    public static PlutoLearnedGuidance Resolve(PlutoVideoLearningMemoryService? memory, string? key, bool isAmbientLoop = false)
    {
        if (memory is null || string.IsNullOrWhiteSpace(key)) return PlutoLearnedGuidance.Empty;
        try { return memory.GetLearnedGuidanceForPrompt(key, isAmbientLoop) ?? PlutoLearnedGuidance.Empty; }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return PlutoLearnedGuidance.Empty; }
    }

    /// <summary>보호 용어 중 하나라도 포함한 학습 네거티브를 제거한 가이던스(보호 용어 없음 → 원본).</summary>
    public static PlutoLearnedGuidance WithoutConflicts(PlutoLearnedGuidance guidance, IReadOnlyList<string?>? protectedTerms)
    {
        ArgumentNullException.ThrowIfNull(guidance);
        if (protectedTerms is null || protectedTerms.Count == 0 || guidance.NegativeTerms.Count == 0) return guidance;
        var kept = new List<string>(guidance.NegativeTerms.Count);
        for (var i = 0; i < guidance.NegativeTerms.Count; i++)
        {
            var n = guidance.NegativeTerms[i];
            if (!ConflictsWith(n, protectedTerms)) kept.Add(n);
        }
        return kept.Count == guidance.NegativeTerms.Count
            ? guidance
            : new PlutoLearnedGuidance(guidance.PromptAnchors, kept, guidance.RuleIds, guidance.LearnedCount);
    }

    /// <summary>
    /// 프롬프트에 앵커(최대 <paramref name="maxAnchors"/>)를 멱등 부착(대소문자 무시 포함 검사).
    ///   👍/👎 학습 앵커를 범용 seed 앵커보다 먼저 배정 — seed 가 항상 앞자리를 차지해 학습 레시피가 상한에 잘리는 문제 방지.
    /// </summary>
    public static string ApplyAnchors(string? prompt, PlutoLearnedGuidance? guidance, int maxAnchors = MaxStudioAnchors)
    {
        var p = (prompt ?? "").Trim().TrimEnd(',', ' ');
        if (guidance is null || guidance.PromptAnchors.Count == 0 || maxAnchors <= 0) return p;
        var picked = PickAnchors(guidance, maxAnchors);
        if (picked.Count == 0) return p;
        var sb = new StringBuilder(p, p.Length + 256);
        for (var i = 0; i < picked.Count; i++)
        {
            var t = picked[i];
            if (sb.ToString().Contains(t, StringComparison.OrdinalIgnoreCase)) continue;
            if (sb.Length > 0) sb.Append(", ");
            sb.Append(t);
        }
        return sb.ToString();
    }

    /// <summary>부착 대상 앵커(학습 우선 → seed 보충, 최대 <paramref name="maxAnchors"/>).</summary>
    public static List<string> PickAnchors(PlutoLearnedGuidance? guidance, int maxAnchors = MaxStudioAnchors)
    {
        var list = new List<string>(Math.Max(0, maxAnchors));
        if (guidance is null || maxAnchors <= 0) return list;
        for (var pass = 0; pass < 2 && list.Count < maxAnchors; pass++)
        {
            for (var i = 0; i < guidance.PromptAnchors.Count && list.Count < maxAnchors; i++)
            {
                var a = guidance.PromptAnchors[i];
                if (string.IsNullOrWhiteSpace(a)) continue;
                if (IsSeedAnchor(a) != (pass == 1)) continue;   // pass 0 = 학습 · pass 1 = seed
                var t = a.Trim().TrimEnd(',', '.', ' ');
                if (t.Length > 0) list.Add(t);
            }
        }
        return list;
    }

    /// <summary>범용 seed 앵커(디렉터 기본 앵커로 시작) 여부.</summary>
    public static bool IsSeedAnchor(string? anchor)
    {
        if (string.IsNullOrWhiteSpace(anchor)) return false;
        var a = anchor.TrimStart();
        return a.StartsWith(PromptPreflightDirector.SubjectAnchor, StringComparison.OrdinalIgnoreCase)
            || a.StartsWith(PromptPreflightDirector.CameraAnchor, StringComparison.OrdinalIgnoreCase)
            || a.StartsWith(PromptPreflightDirector.PhysicsAnchor, StringComparison.OrdinalIgnoreCase)
            || a.StartsWith(PromptPreflightDirector.AmbientLightingAnchor, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>실제 부착 대상 앵커 수(최대 <see cref="MaxStudioAnchors"/>).</summary>
    public static int AnchorCount(PlutoLearnedGuidance? guidance) => PickAnchors(guidance).Count;

    /// <summary>작업 메타 복사 + 학습 네거티브 병합 + 적용 규칙 수/Id 기록(기존 키 보존).</summary>
    public static Dictionary<string, string> WithGuidanceMeta(IReadOnlyDictionary<string, string>? meta, PlutoLearnedGuidance? guidance)
    {
        var d = meta is null ? new Dictionary<string, string>(StringComparer.Ordinal) : new Dictionary<string, string>(meta, StringComparer.Ordinal);
        if (guidance is null || guidance.IsEmpty) return d;
        if (guidance.NegativeTerms.Count > 0)
        {
            d.TryGetValue(VideoEngineRenderExecutionEngine.MetaNegativePrompt, out var existing);
            var merged = PromptPreflightDirector.MergeNegative(PromptPreflightDirector.WithLearnedNegative(existing, guidance), out _);
            if (!string.IsNullOrWhiteSpace(merged)) d[VideoEngineRenderExecutionEngine.MetaNegativePrompt] = merged;
        }
        d[MetaLearnedRules] = guidance.LearnedCount.ToString(CultureInfo.InvariantCulture);
        if (guidance.RuleIds.Count > 0)
        {
            var sb = new StringBuilder(128);
            for (var i = 0; i < guidance.RuleIds.Count && i < MaxRuleIdsInMeta; i++)
            {
                if (sb.Length > 0) sb.Append(',');
                sb.Append(guidance.RuleIds[i]);
            }
            d[MetaRuleIds] = sb.ToString();
        }
        return d;
    }

    /// <summary>UI 상태 배지 문구.</summary>
    public static string BadgeText(PlutoLearnedGuidance? guidance)
    {
        if (guidance is null || guidance.IsEmpty) return "🧠 Pluto 학습 규칙 없음(기본 프롬프트)";
        return "🧠 Pluto 학습 " + guidance.LearnedCount.ToString(CultureInfo.InvariantCulture) + "건 적용 · 앵커 "
            + AnchorCount(guidance).ToString(CultureInfo.InvariantCulture) + " · 회피 " + guidance.NegativeTerms.Count.ToString(CultureInfo.InvariantCulture);
    }

    private static bool ConflictsWith(string negative, IReadOnlyList<string?> protectedTerms)
    {
        if (string.IsNullOrWhiteSpace(negative)) return false;
        for (var i = 0; i < protectedTerms.Count; i++)
        {
            var term = protectedTerms[i];
            if (string.IsNullOrWhiteSpace(term)) continue;
            var t = term.Trim();
            if (t.Length < 2) continue;
            if (negative.Contains(t, StringComparison.OrdinalIgnoreCase) || t.Contains(negative.Trim(), StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }
}
