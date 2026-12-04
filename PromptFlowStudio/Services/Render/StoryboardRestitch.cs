namespace PromptFlowStudio.Services.Render;

/// <summary>
/// [PromptFlowStudio] 🎬 기존 컷으로 즉시 재합성(Re-Stitch Only) 판정 — AI 재생성 없이 이미 생성된 컷 mp4 로 마스터링 합본만 다시 실행.
/// </summary>
public static class StoryboardRestitch
{
    /// <summary>재합성 가능 — 전송 그룹이 있고 전 컷 완료 · 합본/자동 합성 진행 중 아님.</summary>
    public static bool CanRestitch(bool hasGroup, int total, int done, bool busy)
        => hasGroup && !busy && total > 0 && done >= total;

    /// <summary>
    /// 컷 파일 점검 — 모두 존재하면 null, 아니면 사용자 안내 문구(누락 컷 번호 나열). 컷이 없으면 안내.
    /// </summary>
    public static string? MissingCutsMessage(IReadOnlyList<StitchCut>? cuts, Func<string, bool> fileExists)
    {
        ArgumentNullException.ThrowIfNull(fileExists);
        if (cuts is null || cuts.Count == 0) return "⚠ 재합성 불가 — 완료된 컷 영상이 없습니다.";
        System.Text.StringBuilder? missing = null;
        for (var i = 0; i < cuts.Count; i++)
        {
            var p = cuts[i].VideoPath;
            bool ok;
            try { ok = !string.IsNullOrWhiteSpace(p) && fileExists(p); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { ok = false; }
            if (ok) continue;
            missing ??= new System.Text.StringBuilder(32);
            if (missing.Length > 0) missing.Append(", ");
            missing.Append('#').Append((i + 1).ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        return missing is null ? null : "⚠ 재합성 불가 — 컷 영상 파일 없음(" + missing + "). 해당 컷만 ↻ 재렌더하세요.";
    }
}
