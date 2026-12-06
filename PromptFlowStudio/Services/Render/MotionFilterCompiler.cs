using System;
using System.Globalization;
using System.Text;
using PromptFlowStudio.Services.Storyboard;

namespace PromptFlowStudio.Services.Render;

/// <summary>모션 1프레임의 가상 카메라 상태 — 줌 배율(≥1) · 크롭 창 위치(여유 폭/높이 대비 0..1, 0.5 = 중앙) · 수평 블러 여부.</summary>
public readonly record struct MotionSample(double Zoom, double XFrac, double YFrac, bool Blur);

/// <summary>
/// [PromptFlowStudio #13] <see cref="CinematicMotionPresets"/> 이징 수식 → FFmpeg 필터 표현식 컴파일러(순수 BCL · 문자열 조립만).
///   ▸ 컷 단위 카메라 모션: <c>zoompan</c>(<c>d=1</c> — 입력 1프레임당 출력 1프레임, 진행도 = <c>on/프레임수</c>)의 <c>z/x/y</c> 식으로 변환.
///   ▸ 식은 <see cref="Sample"/>(C# 기준 구현 — <see cref="CinematicMotionPresets.Evaluate"/> 사용)와 항별로 1:1 대응한다.
///   ▸ 휩 팬은 0.3초 동안 수평 <c>gblur</c>(모션 블러 근사) 추가 · 컷 사이 전환용 <c>xfade=slideleft</c> 식도 제공.
///   ▸ <c>zoompan</c> 은 줌 &lt; 1 을 허용하지 않으므로 오버슈트 안착 줌은 1 보다 살짝 큰 <see cref="OvershootRestZoom"/>.
/// </summary>
public static class MotionFilterCompiler
{
    /// <summary>오버슈트 안착 줌(되튐 구간에서도 줌 ≥ 1 유지) · 진입 시 추가 줌.</summary>
    public const double OvershootRestZoom = 1.012, OvershootAmplitude = 0.10;
    /// <summary>스태거 단계 수 · 단계별 줌 증가 · 단계 1회 길이(초).</summary>
    public const int StaggerSteps = 3;
    public const double StaggerStepZoom = 0.03, StaggerStepSec = 0.35;
    /// <summary>오빗 고정 줌(크롭 창이 원 궤도로 1회전).</summary>
    public const double OrbitZoom = 1.10;
    /// <summary>패럴랙스 시작 줌 · 추가 줌(좌 → 우 슬라이드와 동시 진행).</summary>
    public const double ParallaxBaseZoom = 1.08, ParallaxExtraZoom = 0.04;
    /// <summary>휩 팬 진입 추가 줌 · 수평 블러 시그마(px).</summary>
    public const double WhipPanExtraZoom = 0.25, WhipPanBlurSigma = 18;
    /// <summary>이 폭 이하 소스는 2배 슈퍼샘플 후 zoompan — 정수 픽셀 반올림 떨림 완화(고해상도는 비용 대비 효과가 작아 생략).</summary>
    public const int SupersampleMaxWidth = 1280;
    /// <summary>모션 선렌더 임시 산출물 접미사(합본 옆 <c>{output}.motion{N}.mp4</c>).</summary>
    public const string TempInfix = ".motion";

    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    /// <summary>C# 기준 구현 — 컷 시작 후 <paramref name="tSec"/> 초의 카메라 상태. FFmpeg 식과 같은 수식.</summary>
    public static MotionSample Sample(CinematicMotionKind kind, double tSec)
    {
        if (double.IsNaN(tSec) || tSec < 0) tSec = 0;
        switch (kind)
        {
            case CinematicMotionKind.Overshoot:
            {
                var e = CinematicMotionPresets.Evaluate(kind, tSec / CinematicMotionPresets.Overshoot.DefaultDurationSec);
                return new(OvershootRestZoom + OvershootAmplitude * (1 - e), 0.5, 0.5, false);
            }
            case CinematicMotionKind.Stagger:
            {
                var z = 1.0;
                for (var i = 0; i < StaggerSteps; i++)
                {
                    var delay = CinematicMotionPresets.StaggerDelaySec(i, CinematicMotionPresets.Stagger.DefaultDurationSec);
                    z += StaggerStepZoom * CinematicMotionPresets.Evaluate(kind, (tSec - delay) / StaggerStepSec);
                }
                return new(z, 0.5, 0.5, false);
            }
            case CinematicMotionKind.Orbit:
            {
                var a = CinematicMotionPresets.OrbitAngleDeg(tSec / CinematicMotionPresets.Orbit.DefaultDurationSec) * Math.PI / 180;
                return new(OrbitZoom, 0.5 + 0.5 * Math.Cos(a), 0.5 + 0.5 * Math.Sin(a), false);
            }
            case CinematicMotionKind.Parallax:
            {
                var e = CinematicMotionPresets.Evaluate(kind, tSec / CinematicMotionPresets.Parallax.DefaultDurationSec);
                return new(ParallaxBaseZoom + ParallaxExtraZoom * e, CinematicMotionPresets.ParallaxOffset(tSec / CinematicMotionPresets.Parallax.DefaultDurationSec, 1, 1), 0.5, false);
            }
            case CinematicMotionKind.WhipPan:
            {
                var e = CinematicMotionPresets.Evaluate(kind, tSec / CinematicMotionPresets.WhipPan.DefaultDurationSec);
                return new(1 + WhipPanExtraZoom * (1 - e), 0.5 + 0.5 * (1 - e), 0.5, tSec < CinematicMotionPresets.WhipPan.DefaultDurationSec);
            }
            default:
                return new(1, 0.5, 0.5, false);
        }
    }

    /// <summary>
    /// 프리셋 키(<see cref="CinematicMotionPreset.Key"/>) → 컷 1개에 거는 <c>-vf</c> 필터 체인. 키 불명/빈 값 · 해상도/FPS 이상치는 null(= 모션 없음).
    /// 출력 해상도·FPS 는 입력과 동일(<c>s=WxH:fps=F</c>)이라 컷 길이·프레임 수가 보존된다.
    /// </summary>
    public static string? Compile(string? presetKey, int width, int height, double fps)
    {
        var preset = CinematicMotionPresets.FindByKey(presetKey);
        if (preset is null || width < 16 || height < 16 || !double.IsFinite(fps) || fps < 1 || fps > 240) return null;
        var w = width & ~1;
        var h = height & ~1;
        string z, x = "(iw-iw/zoom)/2", y = "(ih-ih/zoom)/2";
        string? tail = null;
        switch (preset.Kind)
        {
            case CinematicMotionKind.Overshoot:
                z = Num(OvershootRestZoom) + "+" + Num(OvershootAmplitude) + "*(1-(" + EaseExpr(preset.Kind, Progress(preset.DefaultDurationSec, fps, 0)) + "))";
                break;
            case CinematicMotionKind.Stagger:
            {
                var sb = new StringBuilder(256).Append('1');
                for (var i = 0; i < StaggerSteps; i++)
                    sb.Append('+').Append(Num(StaggerStepZoom)).Append("*(")
                      .Append(EaseExpr(preset.Kind, Progress(StaggerStepSec, fps, CinematicMotionPresets.StaggerDelaySec(i, preset.DefaultDurationSec)))).Append(')');
                z = sb.ToString();
                break;
            }
            case CinematicMotionKind.Orbit:
            {
                var a = "2*PI*(" + EaseExpr(preset.Kind, Progress(preset.DefaultDurationSec, fps, 0)) + ")";
                z = Num(OrbitZoom);
                x = "(iw-iw/zoom)*(0.5+0.5*cos(" + a + "))";
                y = "(ih-ih/zoom)*(0.5+0.5*sin(" + a + "))";
                break;
            }
            case CinematicMotionKind.Parallax:
            {
                var e = EaseExpr(preset.Kind, Progress(preset.DefaultDurationSec, fps, 0));
                z = Num(ParallaxBaseZoom) + "+" + Num(ParallaxExtraZoom) + "*(" + e + ")";
                x = "(iw-iw/zoom)*(" + e + ")";
                break;
            }
            case CinematicMotionKind.WhipPan:
            {
                var e = EaseExpr(preset.Kind, Progress(preset.DefaultDurationSec, fps, 0));
                z = "1+" + Num(WhipPanExtraZoom) + "*(1-(" + e + "))";
                x = "(iw-iw/zoom)*(0.5+0.5*(1-(" + e + ")))";
                tail = ",gblur=sigma=" + Num(WhipPanBlurSigma) + ":sigmaV=0:steps=1:enable='lt(t," + Num(preset.DefaultDurationSec) + ")'";
                break;
            }
            default:
                return null;
        }
        var f = new StringBuilder(z.Length + x.Length + y.Length + 128);
        if (w <= SupersampleMaxWidth) f.Append("scale=iw*2:ih*2:flags=bicubic,");
        f.Append("zoompan=z='").Append(z).Append("':x='").Append(x).Append("':y='").Append(y).Append("':d=1:s=")
         .Append(w.ToString(Inv)).Append('x').Append(h.ToString(Inv)).Append(":fps=").Append(Num(fps));
        if (tail is not null) f.Append(tail);
        f.Append(",setsar=1,format=yuv420p");
        return f.ToString();
    }

    /// <summary>휩 팬 컷 전환(크로스페이드 합본용) — 0.3초 <c>xfade=slideleft</c>. <paramref name="offsetSec"/> = 앞 컷에서 전환이 시작되는 시각.</summary>
    public static string CompileWhipPanXfade(double offsetSec)
        => "xfade=transition=slideleft:duration=" + Num(CinematicMotionPresets.WhipPan.DefaultDurationSec)
         + ":offset=" + Num(double.IsFinite(offsetSec) && offsetSec > 0 ? offsetSec : 0);

    /// <summary>컷 1개 모션 선렌더 인자 — 영상만 <c>libx264</c> 재인코딩, 오디오는 있으면 그대로 복사.</summary>
    public static string[] BuildMotionArgs(string inputPath, string filter, string outputPath) =>
    [
        "-y", "-hide_banner", "-loglevel", "error", "-i", inputPath, "-vf", filter,
        "-map", "0:v:0", "-map", "0:a?", "-c:v", "libx264", "-preset", "veryfast", "-crf", "18", "-pix_fmt", "yuv420p",
        "-c:a", "copy", "-movflags", "+faststart", outputPath,
    ];

    /// <summary>드롭다운 표기 — "오버슈트 (0.5초)". 스태거는 간격 범위.</summary>
    public static string DisplayLabel(CinematicMotionPreset preset)
    {
        ArgumentNullException.ThrowIfNull(preset);
        return preset.Kind == CinematicMotionKind.Stagger
            ? preset.KoreanName + " (간격 " + Num(preset.MinDurationSec) + "~" + Num(preset.MaxDurationSec) + "초)"
            : preset.KoreanName + " (" + preset.DefaultDurationSec.ToString("0.0", Inv) + "초)";
    }

    // 진행도 P = clip((on - 지연프레임)/길이프레임, 0, 1) — on 은 zoompan 출력 프레임 번호(0부터).
    private static string Progress(double durationSec, double fps, double delaySec)
    {
        var frames = Num(Math.Max(1, durationSec * fps));
        return delaySec > 0 ? "clip((on-" + Num(delaySec * fps) + ")/" + frames + ",0,1)" : "clip(on/" + frames + ",0,1)";
    }

    // CinematicMotionPresets.Evaluate 와 같은 식(P 는 이미 0..1 클램프).
    private static string EaseExpr(CinematicMotionKind kind, string p) => kind switch
    {
        CinematicMotionKind.Overshoot => "1+" + Num(CinematicMotionPresets.OvershootTension + 1) + "*pow(" + p + "-1,3)+" + Num(CinematicMotionPresets.OvershootTension) + "*pow(" + p + "-1,2)",
        CinematicMotionKind.Stagger => "1-pow(1-" + p + ",3)",
        CinematicMotionKind.Orbit => "(1-cos(PI*" + p + "))/2",
        CinematicMotionKind.Parallax => "if(lt(" + p + ",0.5),2*" + p + "*" + p + ",1-pow(-2*" + p + "+2,2)/2)",
        CinematicMotionKind.WhipPan => "if(lte(" + p + ",0),0,if(gte(" + p + ",1),1,if(lt(" + p + ",0.5),pow(2,20*" + p + "-10)/2,(2-pow(2,-20*" + p + "+10))/2)))",
        _ => p,
    };

    private static string Num(double v) => v.ToString("0.#####", Inv);
}
