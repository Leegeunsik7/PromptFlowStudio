using System;
using System.Collections.Generic;

namespace PromptFlowStudio.Services.Gallery;

/// <summary>🎬 작업실 퀵스타트 장르 칩 1개 — <see cref="DefaultSubject"/>(빈 입력 시 주제) + <see cref="StyleTail"/>(스타일 꼬리) · 권장 사이즈.</summary>
public sealed record WorkspaceStarterChip(string Id, string Label, string DefaultSubject, string StyleTail, string WorkspaceSize);

/// <summary>🕘 최근 성공 프롬프트 1건 — 드롭다운 표시 라벨(길이 상한) + 원문 + 학습 등록 여부.</summary>
public sealed record WorkspaceRecentPrompt(string Prompt, string Display, bool IsLearned, string SourceTitle);

/// <summary>
/// [PromptFlowStudio] 작업실 퀵스타트 — 장르 칩 삽입(주제 보존 · 스타일 꼬리 교체 · 멱등) + 최근 성공 프롬프트(👍 학습 우선 → QC 비경고 최신순 · 중복 제거).
///   순수 함수(테스트 대상) · UI 핫패스 아님(클릭/드롭다운 오픈 시 1회).
/// </summary>
public static class WorkspaceStarterKit
{
    public const int MaxRecent = 8;
    public const int DisplayMax = 42;

    public static readonly WorkspaceStarterChip[] Chips =
    {
        new("cine-portrait", "🎬 시네마틱 인물", "창가에 선 한 사람의 클로즈업",
            "cinematic portrait, shallow depth of field, soft rim light, 35mm film grain, slow dolly in", WorkspaceRehydration.SizePortrait),
        new("neon-night", "🌃 네온 야경 루프", "비 내린 도심 골목",
            "neon night city, wet reflective street, slow parallax drift, seamless loop, moody teal and magenta", WorkspaceRehydration.SizeLandscape),
        new("product-ad", "📦 제품 광고 컷", "테이블 위의 신제품",
            "commercial product shot, clean studio backdrop, softbox lighting, slow 360-degree orbit, crisp detail", WorkspaceRehydration.SizeSquare),
        new("vlog-mood", "🌿 감성 브이로그", "햇살 드는 카페의 오후",
            "warm natural light, handheld vlog feel, pastel tones, gentle camera sway, cozy atmosphere", WorkspaceRehydration.SizePortrait),
    };

    /// <summary>
    /// 칩 삽입 — 빈 입력이면 칩 기본 주제 + 꼬리, 아니면 사용자의 첫 절(주제)을 보존하고 스타일 꼬리만 칩 것으로 교체.
    ///   같은 칩 재클릭은 동일 결과(멱등) · 다른 칩 전환은 꼬리 교체(누적 없음).
    /// </summary>
    public static string ApplyChip(string? currentPrompt, WorkspaceStarterChip chip)
    {
        ArgumentNullException.ThrowIfNull(chip);
        var (subject, _) = WorkspaceRehydration.SplitSubject(currentPrompt);
        if (subject.Length == 0) subject = chip.DefaultSubject;
        return WorkspaceRehydration.ComposeWithSubject(subject, chip.StyleTail);
    }

    /// <summary>현재 프롬프트의 꼬리가 칩 꼬리와 같으면 활성.</summary>
    public static bool IsActive(string? currentPrompt, WorkspaceStarterChip chip)
        => chip is not null && string.Equals(WorkspaceRehydration.SplitSubject(currentPrompt).Tail, chip.StyleTail, StringComparison.Ordinal);

    /// <summary>
    /// 🕘 최근 성공 프롬프트 — 실제 AI 렌더 영상만(샘플 · Mock · 스냅샷 · 빈 프롬프트 · QC 경고 제외),
    ///   👍 학습 등록 우선 → 최신순, 프롬프트 대소문자 무시 중복 제거, 최대 <paramref name="max"/>건.
    /// </summary>
    public static IReadOnlyList<WorkspaceRecentPrompt> RecentSuccessfulPrompts(IReadOnlyList<GalleryItem>? items, int max = MaxRecent)
    {
        if (items is null || items.Count == 0 || max <= 0) return Array.Empty<WorkspaceRecentPrompt>();
        var pool = new List<GalleryItem>(items.Count);
        for (var i = 0; i < items.Count; i++)
        {
            var it = items[i];
            if (it is null || it.IsSample || it.IsMock || it.IsStill || !it.IsVideo) continue;
            if (it.QcStatus == GalleryQcStatus.Degraded || string.IsNullOrWhiteSpace(it.Prompt)) continue;
            pool.Add(it);
        }
        pool.Sort(static (a, b) =>
        {
            var l = b.IsLearned.CompareTo(a.IsLearned);
            return l != 0 ? l : b.CreatedAt.CompareTo(a.CreatedAt);
        });
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<WorkspaceRecentPrompt>(Math.Min(max, pool.Count));
        for (var i = 0; i < pool.Count && result.Count < max; i++)
        {
            var p = pool[i].Prompt.Trim();
            if (!seen.Add(p)) continue;
            result.Add(new WorkspaceRecentPrompt(p, Shorten(p), pool[i].IsLearned, pool[i].Title));
        }
        return result;
    }

    public static string Shorten(string? text)
    {
        var t = (text ?? "").Trim().Replace('\n', ' ').Replace('\r', ' ');
        return t.Length <= DisplayMax ? t : t[..(DisplayMax - 1)] + "…";
    }
}
