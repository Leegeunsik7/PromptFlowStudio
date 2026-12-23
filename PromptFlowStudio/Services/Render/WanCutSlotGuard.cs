using System.Globalization;
using PromptFlowStudio.Services.Storyboard;

namespace PromptFlowStudio.Services.Render;

/// <summary>🎬 Wan 슬롯 파일 이름 해석 결과 — <c>slot{번호}_v{버전}.mp4</c>.</summary>
public readonly record struct WanSlotName(int Slot, int Version);

/// <summary>
/// 🎬 31차 — 포토 스토리에 섞인 영상(Wan) 컷 점검 결과(정보 · 납품 판정과 무관). 수치는 모두 컷/쌍 수.
/// </summary>
public sealed record WanMixReport(int TotalCuts, int VideoCuts, int SlotCuts, int UnversionedCuts, int AdjacentPairs, int DuplicateSlots, int RecommendedMax)
{
    /// <summary>경계 디졸브로 다듬은 영상 컷 수(렌더가 채운다).</summary>
    public int EdgeDissolvedCuts { get; init; }
    /// <summary>정규화 규격(해상도 · 24fps · 무음)을 벗어난 영상 컷 클립 수(렌더가 실측해 채운다 · 0 이 정상).</summary>
    public int SpecViolations { get; init; }

    /// <summary>권장 컷 수 초과분(0 = 권장 이내).</summary>
    public int OverRecommended => Math.Max(0, VideoCuts - RecommendedMax);
    /// <summary>확인이 필요한 항목이 있는가 — 권장 초과 · 영상 컷 연속 · 같은 슬롯 중복 · 규격 위반.</summary>
    public bool HasWarning => OverRecommended > 0 || AdjacentPairs > 0 || DuplicateSlots > 0 || SpecViolations > 0;

    /// <summary>사용자 문구 — 영상 컷이 없으면 빈 문자열.</summary>
    public string SummaryKo
    {
        get
        {
            if (VideoCuts <= 0) return "";
            var inv = CultureInfo.InvariantCulture;
            var sb = new System.Text.StringBuilder(160);
            sb.Append(HasWarning ? "⚠ 영상 컷 " : "🎬 영상 컷 ").Append(VideoCuts.ToString(inv)).Append('/').Append(TotalCuts.ToString(inv)).Append("컷 · 24fps 무음 정규화");
            if (SlotCuts > 0) sb.Append(" · 슬롯 캐시 분리 ").Append(SlotCuts.ToString(inv)).Append('컷');
            if (EdgeDissolvedCuts > 0) sb.Append(" · 경계 디졸브 ").Append(EdgeDissolvedCuts.ToString(inv)).Append('컷');
            if (UnversionedCuts > 0) sb.Append(" · 슬롯 이름 아님 ").Append(UnversionedCuts.ToString(inv)).Append("컷(slotNN_vK.mp4 권장)");
            if (OverRecommended > 0) sb.Append(" · 권장 ").Append(RecommendedMax.ToString(inv)).Append("컷 초과");
            if (AdjacentPairs > 0) sb.Append(" · 영상 컷 연속 ").Append(AdjacentPairs.ToString(inv)).Append("곳(경계 디졸브 없음)");
            if (DuplicateSlots > 0) sb.Append(" · 같은 슬롯 중복 ").Append(DuplicateSlots.ToString(inv)).Append('개');
            if (SpecViolations > 0) sb.Append(" · 규격 위반 ").Append(SpecViolations.ToString(inv)).Append('컷');
            return sb.ToString();
        }
    }
}

/// <summary>
/// 🎬 31차 — Wan 생성 클립(1~2컷)을 사진 컷과 섞을 때의 코드 가드(순수 BCL · 문자열/파일 이름 계산 + 실측 대조).
///   ▸ 슬롯 파일 이름: <c>slot01_v1.mp4</c> · <c>slot01_v2.mp4</c> … — 재생성은 항상 새 버전(<see cref="NextVersionPath"/> 는 있는 파일을 절대 돌려주지 않는다 = 덮어쓰기 없음).
///   ▸ 캐시 키 분리: 슬롯 이름 컷은 컷 캐시 키에 <see cref="CacheTag"/>(<c>wan:slot01:v2</c>) + 내용 해시를 쓴다 → 같은 경로를 덮어쓰거나 수정 시각만 같은 교체본이
///     이전 버전 컷을 재사용하지 않고, 정지컷 <c>burn_</c> · <c>bgma_</c> · 아웃트로 캐시(접두가 다른 키)와도 겹치지 않는다.
///   ▸ 규격: 영상 컷 클립은 사진 컷과 같은 해상도 · 24fps · 무음이어야 한다(<see cref="IsNormalized"/> — 컷 렌더가 끝난 클립의 프로브로 대조).
///   ▸ 경계: 사진 ↔ 영상 경계는 프레임 수를 바꾸지 않는 <see cref="EdgeDissolveFrames"/> 프레임 디졸브로 다듬는다(이웃 컷의 경계 프레임을 영상 컷 머리/꼬리에 섞음 ·
///     클립 길이 · 타임라인 · 360/360 프레임 균일성 불변). 휩 팬 전환 · 영상 ↔ 영상 경계는 그대로 둔다.
/// </summary>
public static class WanCutSlotGuard
{
    public const int MaxSlot = 99, MaxVersion = 9999;
    /// <summary>경계 디졸브 프레임 수(24fps 0.25초) · 디졸브를 걸 수 있는 영상 컷 최소 길이(초 — 머리 + 꼬리 디졸브 뒤에도 온전한 본문이 남게).</summary>
    public const int EdgeDissolveFrames = 6;
    public const double MinEdgeDissolveCutSec = 1.0;
    private const string Prefix = "slot";
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    /// <summary>슬롯 파일 이름 — <c>slot01_v1.mp4</c>(번호 2자리 · 버전 자릿수 고정 없음).</summary>
    public static string FileName(int slot, int version, string extension = ".mp4")
    {
        if (slot < 1 || slot > MaxSlot) throw new ArgumentOutOfRangeException(nameof(slot));
        if (version < 1 || version > MaxVersion) throw new ArgumentOutOfRangeException(nameof(version));
        return Prefix + slot.ToString("00", Inv) + "_v" + version.ToString(Inv) + (string.IsNullOrEmpty(extension) ? ".mp4" : extension);
    }

    /// <summary>경로/파일 이름 → 슬롯 · 버전. <c>slot{1~99}_v{1~9999}.{지원 영상 확장자}</c>(대소문자 무시)만 통과.</summary>
    public static bool TryParse(string? path, out WanSlotName name)
    {
        name = default;
        if (string.IsNullOrWhiteSpace(path) || !PhotoStoryComposer.IsSupportedVideo(path)) return false;
        ReadOnlySpan<char> stem;
        try { stem = Path.GetFileNameWithoutExtension(path.AsSpan()); }
        catch (ArgumentException) { return false; }
        if (!stem.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase)) return false;
        stem = stem[Prefix.Length..];
        var sep = stem.IndexOf("_v", StringComparison.OrdinalIgnoreCase);
        if (sep is < 1 or > 2) return false;
        var ver = stem[(sep + 2)..];
        if (ver.Length is < 1 or > 4) return false;
        if (!int.TryParse(stem[..sep], NumberStyles.None, Inv, out var slot) || !int.TryParse(ver, NumberStyles.None, Inv, out var version)) return false;
        if (slot < 1 || slot > MaxSlot || version < 1 || version > MaxVersion) return false;
        name = new WanSlotName(slot, version);
        return true;
    }

    /// <summary>컷 캐시 키에 섞는 슬롯 표지 — <c>wan:slot01:v2</c>. 슬롯 이름이 아니면 null(종전 키 그대로).</summary>
    public static string? CacheTag(string? path)
        => TryParse(path, out var n) ? "wan:" + Prefix + n.Slot.ToString("00", Inv) + ":v" + n.Version.ToString(Inv) : null;

    /// <summary>
    /// 슬롯 <paramref name="slot"/> 의 다음 버전 저장 경로 — 폴더 안 같은 슬롯 파일(확장자 무관)의 최고 버전 + 1. 돌려준 경로는 존재하지 않는다(덮어쓰기 방지).
    /// 폴더가 없으면 v1. 버전이 상한에 닿았거나 폴더를 읽을 수 없으면 null.
    /// </summary>
    public static string? NextVersionPath(string directory, int slot, string extension = ".mp4")
    {
        ArgumentNullException.ThrowIfNull(directory);
        if (slot < 1 || slot > MaxSlot) throw new ArgumentOutOfRangeException(nameof(slot));
        try
        {
            var highest = 0;
            if (Directory.Exists(directory))
                foreach (var file in Directory.EnumerateFiles(directory, Prefix + "*"))
                    if (TryParse(file, out var n) && n.Slot == slot && n.Version > highest) highest = n.Version;
            for (var v = highest + 1; v <= MaxVersion; v++)
            {
                var candidate = Path.Combine(directory, FileName(slot, v, extension));
                if (!File.Exists(candidate)) return candidate;
            }
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
    }

    /// <summary>영상 컷 권장 상한 — 9컷 CF 에 1~2컷 규칙을 컷 수에 비례해 늘린다(9컷 이하 = 2 · 18컷 = 4).</summary>
    public static int RecommendedMaxVideoCuts(int totalCuts) => Math.Max(2, totalCuts * 2 / 9);

    /// <summary>카드 구성 점검(순수 계산) — 영상 컷 수 · 슬롯 이름 여부 · 영상 컷 연속 · 같은 슬롯을 두 카드가 쓰는 경우.</summary>
    public static WanMixReport Inspect(IReadOnlyList<PhotoStoryCard> cards)
    {
        ArgumentNullException.ThrowIfNull(cards);
        int videos = 0, slots = 0, unversioned = 0, adjacent = 0, duplicates = 0;
        Span<bool> seen = stackalloc bool[MaxSlot + 1];
        Span<bool> counted = stackalloc bool[MaxSlot + 1];
        for (var i = 0; i < cards.Count; i++)
        {
            if (!cards[i].IsVideo) continue;
            videos++;
            if (i > 0 && cards[i - 1].IsVideo) adjacent++;
            if (!TryParse(cards[i].ImagePath, out var n)) { unversioned++; continue; }
            slots++;
            if (seen[n.Slot] && !counted[n.Slot]) { duplicates++; counted[n.Slot] = true; }
            seen[n.Slot] = true;
        }
        return new WanMixReport(cards.Count, videos, slots, unversioned, adjacent, duplicates, RecommendedMaxVideoCuts(cards.Count));
    }

    /// <summary>
    /// 영상 컷 <paramref name="index"/> 의 경계 디졸브 대상 — 머리(앞 컷과의 경계) · 꼬리(뒤 컷과의 경계). 이웃이 사진 컷이고 그 경계가 휩 팬 전환이 아니며
    /// 컷 길이가 <see cref="MinEdgeDissolveCutSec"/> 이상일 때만. 사진 컷 · 범위 밖 = (false, false).
    /// </summary>
    public static (bool Head, bool Tail) EdgeDissolveSides(IReadOnlyList<PhotoStoryCard> cards, int index)
    {
        ArgumentNullException.ThrowIfNull(cards);
        if (index < 0 || index >= cards.Count || !cards[index].IsVideo) return (false, false);
        if (PhotoStoryComposer.ClampDuration(cards[index].DurationSec) < MinEdgeDissolveCutSec) return (false, false);
        static bool Whip(PhotoStoryCard c) => string.Equals(c.MotionKey, CinematicMotionPresets.WhipPan.Key, StringComparison.OrdinalIgnoreCase);
        var head = index > 0 && !cards[index - 1].IsVideo && !Whip(cards[index]);
        var tail = index + 1 < cards.Count && !cards[index + 1].IsVideo && !Whip(cards[index + 1]);
        return (head, tail);
    }

    /// <summary>
    /// C# 기준 구현 — 경계 디졸브에서 영상 컷 프레임 <paramref name="frame"/>(0부터 · 전체 <paramref name="frames"/>)에 실리는 '영상 자신' 의 비중(0..1).
    /// 머리: 1/(K+1) → K/(K+1) · 꼬리: K/(K+1) → 1/(K+1) · 그 밖 1. 0 이나 1 이 아닌 값으로 시작/끝나 이웃 컷의 경계 프레임과 같은 화면이 두 번 나오지 않는다.
    /// </summary>
    public static double EdgeSelfWeight(int frame, int frames, bool head, bool tail)
    {
        const int k = EdgeDissolveFrames;
        if (head && frame >= 0 && frame < k) return (frame + 1) / (double)(k + 1);
        if (tail && frame < frames && frame >= frames - k) return (frames - frame) / (double)(k + 1);
        return 1;
    }

    /// <summary>
    /// 정규화 규격 대조 — 영상 컷 클립의 프로브가 컷 해상도 · 24fps · 무음인가. 프로브가 없으면(실측 안 함) true(판정 생략).
    /// </summary>
    public static bool IsNormalized(StitchProbe? probe, int width, int height)
    {
        if (probe is null) return true;
        if (probe.HasAudio) return false;
        if (probe.Width != (width & ~1) || probe.Height != (height & ~1)) return false;
        return probe.Fps <= 0 || Math.Abs(probe.Fps - MotionFilterCompiler.StandardFps) < 0.01;
    }
}
