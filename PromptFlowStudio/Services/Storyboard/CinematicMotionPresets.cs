namespace PromptFlowStudio.Services.Storyboard;

/// <summary>[#13] 시네마틱 모션 종류 — 업계 일반 용어(특정 제품·라이브러리 비종속, 자체 수식 구현).</summary>
public enum CinematicMotionKind : byte { Overshoot, Stagger, Orbit, Parallax, WhipPan }

/// <summary>
/// 시네마틱 모션 프리셋 1건 — 길이(초) 범위·기본값 + 프롬프트 힌트. 이징은 <see cref="CinematicMotionPresets.Evaluate"/>(0B 순수 수식).
/// Stagger 는 요소 간 지연 간격(<see cref="MinDurationSec"/>~<see cref="MaxDurationSec"/>)을 뜻한다.
/// </summary>
public sealed record CinematicMotionPreset(CinematicMotionKind Kind, string Key, string KoreanName, string EnglishName,
                                           double DefaultDurationSec, double MinDurationSec, double MaxDurationSec, string PromptHint);

/// <summary>
/// [PromptFlowStudio #13] 상업용 자체 모션 프리셋 5종 — 오버슈트 0.5s · 스태거 0.07~0.16s · 오빗 3.0s · 패럴랙스 3.0s · 휩 팬 0.3s.
///   ▸ 외부 애니메이션 프레임워크(라이선스 의존) 없이 표준 이징 수식만 사용 — 핫패스 0B(박싱·LINQ·할당 없음).
/// </summary>
public static class CinematicMotionPresets
{
    public const double OvershootTension = 1.70158; // easeOutBack 표준 계수

    public static readonly CinematicMotionPreset Overshoot = new(CinematicMotionKind.Overshoot, "overshoot", "오버슈트", "Overshoot",
        0.5, 0.5, 0.5, "snappy overshoot settle, elastic arrival");
    public static readonly CinematicMotionPreset Stagger = new(CinematicMotionKind.Stagger, "stagger", "스태거", "Stagger",
        0.1, 0.07, 0.16, "staggered sequential reveal, cascading elements");
    public static readonly CinematicMotionPreset Orbit = new(CinematicMotionKind.Orbit, "orbit", "오빗", "Orbit",
        3.0, 3.0, 3.0, "smooth orbit camera move around the subject");
    public static readonly CinematicMotionPreset Parallax = new(CinematicMotionKind.Parallax, "parallax", "패럴랙스", "Parallax",
        3.0, 3.0, 3.0, "layered parallax depth, foreground moves faster than background");
    public static readonly CinematicMotionPreset WhipPan = new(CinematicMotionKind.WhipPan, "whip_pan", "휩 팬", "Whip Pan",
        0.3, 0.3, 0.3, "fast whip pan transition with directional motion blur");

    /// <summary>기본 5종(정의 순서 고정).</summary>
    public static readonly IReadOnlyList<CinematicMotionPreset> All = new[] { Overshoot, Stagger, Orbit, Parallax, WhipPan };

    public static CinematicMotionPreset? FindByKey(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return null;
        for (var i = 0; i < All.Count; i++)
            if (string.Equals(All[i].Key, key, StringComparison.OrdinalIgnoreCase)) return All[i];
        return null;
    }

    /// <summary>정규화 진행도 t(0..1, 범위 밖은 클램프) → 이징 값. Overshoot 는 1을 잠시 넘었다가 1로 안착.</summary>
    public static double Evaluate(CinematicMotionKind kind, double t)
    {
        if (double.IsNaN(t) || t <= 0) return 0;
        if (t >= 1) return 1;
        switch (kind)
        {
            case CinematicMotionKind.Overshoot:
            {
                const double c3 = OvershootTension + 1;
                var u = t - 1;
                return 1 + c3 * u * u * u + OvershootTension * u * u;
            }
            case CinematicMotionKind.Stagger:
            {
                var u = 1 - t;
                return 1 - u * u * u; // easeOutCubic(요소별)
            }
            case CinematicMotionKind.Orbit:
                return -(Math.Cos(Math.PI * t) - 1) / 2; // easeInOutSine
            case CinematicMotionKind.Parallax:
                return t < 0.5 ? 2 * t * t : 1 - (-2 * t + 2) * (-2 * t + 2) / 2; // easeInOutQuad
            case CinematicMotionKind.WhipPan:
                return t < 0.5 ? Math.Pow(2, 20 * t - 10) / 2 : (2 - Math.Pow(2, -20 * t + 10)) / 2; // easeInOutExpo
            default:
                return t;
        }
    }

    /// <summary>스태거 i번째 요소 시작 지연(초) — 간격은 0.07~0.16 초로 클램프.</summary>
    public static double StaggerDelaySec(int index, double intervalSec)
        => index <= 0 ? 0 : index * Math.Clamp(double.IsFinite(intervalSec) ? intervalSec : Stagger.DefaultDurationSec, Stagger.MinDurationSec, Stagger.MaxDurationSec);

    /// <summary>오빗 각도(도) — 진행도 t 에 easeInOutSine 적용 × 스윕 각.</summary>
    public static double OrbitAngleDeg(double t, double sweepDeg = 360) => Evaluate(CinematicMotionKind.Orbit, t) * sweepDeg;

    /// <summary>패럴랙스 레이어 오프셋 — depth(0=원경 고정, 1=근경 최대) × 이징 진행도 × 최대 이동량.</summary>
    public static double ParallaxOffset(double t, double depth, double maxShift)
        => Evaluate(CinematicMotionKind.Parallax, t) * Math.Clamp(depth, 0, 1) * maxShift;
}
