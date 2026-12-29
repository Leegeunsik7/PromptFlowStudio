using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using PromptFlowStudio.Services.Storyboard;

namespace PromptFlowStudio.Services.Render;

/// <summary>모션 1프레임의 가상 카메라 상태 — 줌 배율(≥1) · 크롭 창 위치(여유 폭/높이 대비 0..1, 0.5 = 중앙) · 수평 블러 여부.</summary>
public readonly record struct MotionSample(double Zoom, double XFrac, double YFrac, bool Blur);

/// <summary>📸 정지 사진 모션 스타일 — 🎥 다이내믹(강한 가감속·큰 이동 폭) · 🤲 핸드헬드 카메라 호흡. 둘 다 false(<c>default</c>) = 종전 식.</summary>
public readonly record struct StillMotionStyle(bool Dynamic, bool Handheld)
{
    /// <summary>🧊 2.5D 전경-배경 이중 레이어 패럴랙스(패럴랙스·오빗 프리셋만) — 배경은 느리게·얕게 흐리고 피사체 영역은 더 빠르게 민다. false = 종전 단일 레이어.</summary>
    public bool DualLayer { get; init; }
    /// <summary>
    /// 🧠 실제 깊이 맵 마스크 소스 체인(<see cref="IDepthMaskProvider"/> 결과 · 무라벨 · 캔버스 크기 회색조 1프레임 — 흰색 = 전경).
    /// null = 기하학적 타원 마스크(종전 그래프와 문자열까지 동일). 이중 레이어가 걸리는 컷에서만 쓰인다.
    /// </summary>
    public string? DepthMaskChain { get; init; }
    /// <summary>
    /// 🧠 35차 — 깊이 맵 컷의 레이어 수. 3 = 전경 · 중경 · 배경(로컬 깊이 모델 출력처럼 윤곽이 정밀한 깊이 맵 — <see cref="DepthMapSource.Model"/>) ·
    /// 그 외(0 · 2) = 전경 · 배경 2레이어(휴리스틱 · 사이드카). <see cref="DepthMaskChain"/> 이 없으면 무시(타원).
    /// </summary>
    public int DepthLayers { get; init; }
    /// <summary>
    /// 🎚 31차 — 컷 경계 속도를 잇는 가감속(<see cref="CutEase"/>). 컷 전체 진행도로 움직이는 모션(줌 인/아웃 · 다이내믹 오빗/패럴랙스)에만 걸린다.
    /// <c>default</c>(꺼짐) = 종전 식과 문자열까지 동일.
    /// </summary>
    public CutEase Ease { get; init; }
    /// <summary>
    /// 🏢 47차 — 차분한 오빗: 비다이내믹 오빗(프리셋 식 · 3초 1회전)의 회전 반경을 <see cref="MotionFilterCompiler.CalmOrbitRadiusScale"/> 배로 줄인다(줌 · 회전 각도 · 시작점 복귀는 그대로).
    /// 다이내믹 오빗 · 다른 모션에는 걸리지 않는다. false = 종전 식과 문자열까지 동일.
    /// </summary>
    public bool CalmOrbit { get; init; }
    public static StillMotionStyle Classic => default;
    public static StillMotionStyle Cinematic => new(true, true);
}

/// <summary>
/// 🎚 31차 — 컷 경계 가감속. 종전 easeInOutSine/Cubic 은 컷 시작·끝 속도가 0 이라 컷마다 카메라가 섰다가 출발해 '정지 사진을 이어 붙인' 티가 난다.
/// 3차 에르미트 곡선으로 시작 속도 <see cref="HeadVelocity"/> · 끝 속도 <see cref="TailVelocity"/>(평균 속도 = 1 기준)를 지정해
/// 컷이 '이미 움직이는 중'에 시작하고 움직이는 채로 다음 컷에 넘긴다. 🥁 비트에 맞춘 경계의 뒤 컷은 머리 속도를 키워(감속 진입) 박자에 카메라 임팩트가 실린다.
/// 속도는 0~<see cref="MaxVelocity"/> 로 제한 — 두 속도 제곱합 ≤ 9 이면 단조 증가(역주행 없음).
/// </summary>
public readonly record struct CutEase(bool Enabled, double HeadVelocity, double TailVelocity)
{
    public const double MaxVelocity = 2.1;
    /// <summary>이어 달리는 경계(기본) · 🥁 비트 경계 뒤 컷 머리 · 비트 경계 앞 컷 꼬리 · 🌀 휩 팬 전환에 물린 쪽 · 영상 첫 컷 머리 · 마지막 컷 꼬리(안착).</summary>
    public const double CarryVelocity = 0.55, BeatHeadVelocity = 1.6, BeatTailVelocity = 0.8, WhipVelocity = 1.2, OpenVelocity = 0.3, SettleVelocity = 0;
    public static CutEase None => default;
    public static CutEase Carry => new(true, CarryVelocity, CarryVelocity);
    public double V0 => Clamp(HeadVelocity);
    public double V1 => Clamp(TailVelocity);
    private static double Clamp(double v) => double.IsFinite(v) ? Math.Clamp(v, 0, MaxVelocity) : 0;
}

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
    /// <summary>
    /// 🏢 47차 — 차분한 오빗(<see cref="StillMotionStyle.CalmOrbit"/>) 반경 배율. 46차 원장: 같은 사진(IMG_1651) 오빗 중간 속도 CF 13.98 / 🏢 9.79 = 1.43배 —
    /// 톤 분리 기준(≥ 1.5배)에 못 미쳐 🏢 쪽 회전 반경만 줄인다(줌 1.10 · 각도 곡선 · 3초 1회전 유지 → 프레이밍 · 길이 불변).
    /// </summary>
    public const double CalmOrbitRadiusScale = 0.85;

    /// <summary>🏢 47차 — 차분한 오빗이 실제로 걸리는 조합(비다이내믹 · 오빗 키).</summary>
    public static bool CalmOrbitApplies(string? motionKey, StillMotionStyle style)
        => style.CalmOrbit && !style.Dynamic && CinematicMotionPresets.FindByKey(motionKey) is { Kind: CinematicMotionKind.Orbit };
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
    /// C# 기준 구현(🎯 피사체 중심) — <see cref="Compile(string?, int, int, double, double, double)"/> 의 x/y 식과 항별 1:1.
    /// 줌 계열은 크롭 창을 피사체 비율에 고정, 오빗은 피사체를 중심으로 회전(반경 = 가까운 가장자리까지), 패럴랙스는 세로만, 휩 팬은 피사체에 안착.
    /// </summary>
    public static MotionSample Sample(CinematicMotionKind kind, double tSec, double focalX, double focalY)
    {
        var s = Sample(kind, tSec);
        double fx = NormalizeFocal(focalX), fy = NormalizeFocal(focalY);
        return kind switch
        {
            CinematicMotionKind.Orbit => s with { XFrac = fx + Math.Min(fx, 1 - fx) * 2 * (s.XFrac - 0.5), YFrac = fy + Math.Min(fy, 1 - fy) * 2 * (s.YFrac - 0.5) },
            CinematicMotionKind.Parallax => s with { YFrac = fy },
            CinematicMotionKind.WhipPan => s with { XFrac = fx + (1 - fx) * 2 * (s.XFrac - 0.5), YFrac = fy },
            _ => s with { XFrac = fx, YFrac = fy },
        };
    }

    /// <summary>
    /// 프리셋 키(<see cref="CinematicMotionPreset.Key"/>) → 컷 1개에 거는 <c>-vf</c> 필터 체인. 키 불명/빈 값 · 해상도/FPS 이상치는 null(= 모션 없음).
    /// 출력 해상도·FPS 는 입력과 동일(<c>s=WxH:fps=F</c>)이라 컷 길이·프레임 수가 보존된다.
    /// </summary>
    public static string? Compile(string? presetKey, int width, int height, double fps)
        => Compile(presetKey, width, height, fps, 0.5, 0.5);

    // ───────────── 🎯 피사체 중심(Focal Point) 추적 — 크롭 창 고정점을 정중앙 대신 분석된 좌표로 ─────────────

    /// <summary>피사체 중심 좌표 정리 — 유한값이 아니면 0.5, 범위는 0..1.</summary>
    public static double NormalizeFocal(double v) => double.IsFinite(v) ? Math.Clamp(v, 0, 1) : 0.5;

    /// <summary>
    /// <c>zoompan</c> 크롭 창 위치 식 — 여유 폭(<c>iw-iw/zoom</c>)의 <paramref name="focal"/> 비율 지점. 창이 그 비율에 놓이면 캔버스의 같은 비율 지점이
    /// 줌의 고정점이 되어, 줌인할수록 피사체 쪽으로 다가간다. 0.5 는 종전 정중앙 식(<c>/2</c>)과 글자까지 같다.
    /// </summary>
    public static string FocalOffsetExpr(bool horizontal, double focal)
    {
        var slack = horizontal ? "(iw-iw/zoom)" : "(ih-ih/zoom)";
        var f = NormalizeFocal(focal);
        return f == 0.5 ? slack + "/2" : slack + "*" + Num(f);
    }

    /// <summary>
    /// 📐 화면 채움 크롭 필터 — 캔버스를 덮도록(<c>force_original_aspect_ratio=increase</c>) 키운 프레임에서 피사체가 창 한가운데 오게 자른다.
    /// <c>clip(…,0,iw-ow)</c> 로 창이 화면 밖으로 나가지 않는다(가장자리 피사체는 가장자리까지만).
    /// </summary>
    public static string CompileFocalCrop(int width, int height, double focalX, double focalY)
    {
        var w = (width & ~1).ToString(Inv);
        var h = (height & ~1).ToString(Inv);
        return "crop=" + w + ":" + h + ":x='clip(iw*" + Num(NormalizeFocal(focalX)) + "-ow/2,0,iw-ow)':y='clip(ih*" + Num(NormalizeFocal(focalY)) + "-oh/2,0,ih-oh)'";
    }

    /// <summary>
    /// 📐 49차 세로 사진 띠 크롭 — 캔버스 높이 × 배율로 키운 사진에서 폭은 그대로 두고 높이만 <paramref name="height"/> 로, 🎯 피사체 높이(<paramref name="focalY"/> · 원본 비율 좌표)가
    /// 창 한가운데 오게 자른다(<c>clip</c> — 창이 사진 밖으로 나가지 않음 · 사진이 더 낮으면 그 높이 그대로). 사진 체인과 깊이 마스크 체인이 같은 조각을 쓴다.
    /// </summary>
    public static string CompilePortraitBandCrop(int height, double focalY)
        => "crop=w=iw:h='min(ih," + (height & ~1).ToString(Inv) + ")':x=0:y='clip(ih*" + Num(NormalizeFocal(focalY)) + "-oh/2,0,ih-oh)'";

    /// <summary>
    /// <see cref="Compile(string?, int, int, double)"/> + 🎯 피사체 중심 — 줌(오버슈트·스태거)은 그 지점을 고정점으로, 오빗은 그 지점을 중심으로(반경은 가까운 가장자리까지),
    /// 패럴랙스는 세로 위치만, 휩 팬은 그 지점에 안착한다. <c>(0.5, 0.5)</c> 는 종전 식과 동일.
    /// </summary>
    public static string? Compile(string? presetKey, int width, int height, double fps, double focalX, double focalY)
    {
        var preset = CinematicMotionPresets.FindByKey(presetKey);
        if (preset is null || width < 16 || height < 16 || !double.IsFinite(fps) || fps < 1 || fps > 240) return null;
        var w = width & ~1;
        var h = height & ~1;
        if (!TryPresetExpr(preset, fps, NormalizeFocal(focalX), NormalizeFocal(focalY), out var z, out var x, out var y, out var tail)) return null;
        var f = new StringBuilder(z.Length + x.Length + y.Length + 128);
        if (w <= SupersampleMaxWidth) f.Append("scale=iw*2:ih*2:flags=bicubic,");
        f.Append("zoompan=z='").Append(z).Append("':x='").Append(x).Append("':y='").Append(y).Append("':d=1:s=")
         .Append(w.ToString(Inv)).Append('x').Append(h.ToString(Inv)).Append(":fps=").Append(Num(fps));
        if (tail is not null) f.Append(tail);
        f.Append(",setsar=1,format=yuv420p");
        return f.ToString();
    }

    // 프리셋 5종의 zoompan z/x/y 식 + 꼬리 필터(휩 팬 블러). 진행도는 프리셋 기본 길이 기준. orbitRadiusScale = 오빗 반경 배율(1 = 종전 · 🏢 47차 차분한 오빗).
    private static bool TryPresetExpr(CinematicMotionPreset preset, double fps, double fx, double fy, out string z, out string x, out string y, out string? tail, double orbitRadiusScale = 1)
    {
        x = FocalOffsetExpr(true, fx);
        y = FocalOffsetExpr(false, fy);
        tail = null;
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
                x = "(iw-iw/zoom)*(" + Num(fx) + "+" + Num(Math.Min(fx, 1 - fx) * orbitRadiusScale) + "*cos(" + a + "))";
                y = "(ih-ih/zoom)*(" + Num(fy) + "+" + Num(Math.Min(fy, 1 - fy) * orbitRadiusScale) + "*sin(" + a + "))";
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
                x = "(iw-iw/zoom)*(" + Num(fx) + "+" + Num(1 - fx) + "*(1-(" + e + ")))";
                tail = ",gblur=sigma=" + Num(WhipPanBlurSigma) + ":sigmaV=0:steps=1:enable='lt(t," + Num(preset.DefaultDurationSec) + ")'";
                break;
            }
            default:
                z = "1";
                return false;
        }
        return true;
    }

    /// <summary>휩 팬 컷 전환(크로스페이드 합본용) — 0.3초 <c>xfade=slideleft</c>. <paramref name="offsetSec"/> = 앞 컷에서 전환이 시작되는 시각.</summary>
    public static string CompileWhipPanXfade(double offsetSec)
        => "xfade=transition=slideleft:duration=" + Num(CinematicMotionPresets.WhipPan.DefaultDurationSec)
         + ":offset=" + Num(double.IsFinite(offsetSec) && offsetSec > 0 ? offsetSec : 0);

    // ───────────── 휩 팬 컷 경계 전환(본편 결선) + 하이브리드 합본 단일 스트림 표준 ─────────────

    /// <summary>하이브리드 합본 단일 스트림 표준 — <c>yuv420p</c> · 24fps · <c>video_track_timescale=24000</c> · <c>libx264 -crf 17</c>.</summary>
    public const int StandardFps = 24, StandardTimescale = 24000, StandardCrf = 17;
    public const string StandardPixFmt = "yuv420p", StandardVideoCodec = "h264";
    /// <summary>표준 인코딩 프리셋 · ⚡ 초고속 프리뷰 프리셋/품질(854x480 미리보기 — 화질보다 속도).</summary>
    public const string StandardPreset = "veryfast", PreviewPreset = "ultrafast";
    public const int PreviewCrf = 28;
    /// <summary>휩 팬 전환 길이(초) — 컷 경계 앞뒤 <see cref="WhipPanHalfSec"/> 씩.</summary>
    public const double WhipPanTransitionSec = 0.30, WhipPanHalfSec = 0.15;
    /// <summary>수평 모션 블러 피크 곡선 계단 수(전환 0.30초 ÷ 5 = 0.06초 계단) · 피크 반경 = 폭 × 이 비율(1920 → 77px).</summary>
    public const int WhipBlurSteps = 5;
    public const double WhipBlurPeakWidthFrac = 0.04;
    /// <summary>휩 팬 전환을 걸 수 있는 컷 최소 길이(초) — 양끝 전환 0.30초 × 2 + 본문 여유.</summary>
    public const double WhipPanMinCutSec = 0.75;

    /// <summary>폭 기준 블러 피크 반경(px · <c>avgblur sizeX</c>). 작은 화면도 최소 4px, 상한 127px.</summary>
    public static int WhipBlurPeakSize(int width) => Math.Clamp((int)Math.Round(width * WhipBlurPeakWidthFrac), 4, 127);

    /// <summary>
    /// C# 기준 구현 — 전환 시작 후 <paramref name="tauSec"/> 초의 수평 블러 반경(px). 전환 밖은 0, 한가운데(컷 경계 = 0.15초)가 피크인 반 사인 곡선을
    /// <see cref="WhipBlurSteps"/> 계단(계단 중앙값 표본)으로 양자화한 값 — <see cref="CompileWhipPanBlur"/> 의 <c>enable</c> 창과 1:1.
    /// </summary>
    public static int WhipBlurSizeAt(double tauSec, int width)
    {
        if (double.IsNaN(tauSec) || tauSec < 0 || tauSec >= WhipPanTransitionSec) return 0;
        var step = Math.Min(WhipBlurSteps - 1, (int)(tauSec / (WhipPanTransitionSec / WhipBlurSteps)));
        return WhipBlurStepSize(step, width);
    }

    private static int WhipBlurStepSize(int step, int width)
        => Math.Max(1, (int)Math.Round(WhipBlurPeakSize(width) * Math.Sin(Math.PI * (step + 0.5) / WhipBlurSteps)));

    /// <summary>
    /// 휩 팬 수평 방향성 모션 블러 체인 — <c>avgblur=sizeX=…:sizeY=1</c> 을 계단별 <c>enable='gte(t,a)*lt(t,b)'</c> 로 걸어 피크 곡선을 만든다
    /// (<c>avgblur</c> 반경은 프레임별 식을 받지 않으므로 타임라인 창으로 계단화). <paramref name="offsetSec"/> = 합성 타임라인에서 전환이 시작되는 시각.
    /// </summary>
    public static string CompileWhipPanBlur(double offsetSec, int width)
    {
        var o = double.IsFinite(offsetSec) && offsetSec > 0 ? offsetSec : 0;
        var stepSec = WhipPanTransitionSec / WhipBlurSteps;
        var sb = new StringBuilder(WhipBlurSteps * 64);
        for (var i = 0; i < WhipBlurSteps; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append("avgblur=sizeX=").Append(WhipBlurStepSize(i, width).ToString(Inv)).Append(":sizeY=1:enable='gte(t,")
              .Append(Num(o + i * stepSec)).Append(")*lt(t,").Append(Num(o + (i + 1) * stepSec)).Append(")'");
        }
        return sb.ToString();
    }

    /// <summary>
    /// 🌀 휩 팬 컷 경계 전환 — <c>xfade=transition=wiperight:duration=0.30</c>(앞 컷 끝 0.30초와 뒤 컷 앞 0.30초가 겹침 · 경계 = 겹침 한가운데)
    /// + 겹침 구간 수평 모션 블러 피크 곡선. 빠르게 도는 카메라의 스미어를 근사한다.
    /// </summary>
    public static string CompileWhipPanTransition(double offsetSec, int width)
        => "xfade=transition=wiperight:duration=" + WhipPanTransitionSec.ToString("0.00", Inv)
         + ":offset=" + Num(double.IsFinite(offsetSec) && offsetSec > 0 ? offsetSec : 0) + "," + CompileWhipPanBlur(offsetSec, width);

    /// <summary>
    /// 하이브리드 세그먼트용 모션 필터 — <see cref="Compile"/> 뒤에 <c>setpts=N/(fps*TB)</c> 를 붙여 프레임 번호로 타임스탬프를 다시 매긴다.
    /// <c>zoompan</c> 은 입력 PTS 값을 출력 타임베이스(1/fps)로 그대로 내보내, 뒤에 <c>fps=24</c> 정규화가 오면 프레임이 수백 배로 복제된다(실측 48 → 24,576프레임).
    /// </summary>
    public static string? CompileForStandard(string? presetKey, int width, int height, double fps)
        => Compile(presetKey, width, height, fps) is { } f ? f + ",setpts=N/(" + Num(fps) + "*TB)" : null;

    /// <summary>표준 정규화 필터 — 레터박스 <c>scale+pad</c> · <c>setsar=1</c> · <c>fps=24</c> · <c>format=yuv420p</c>.</summary>
    public static string StandardNormalizeFilter(int width, int height)
    {
        var w = (width & ~1).ToString(Inv);
        var h = (height & ~1).ToString(Inv);
        return "scale=" + w + ":" + h + ":force_original_aspect_ratio=decrease,pad=" + w + ":" + h + ":(ow-iw)/2:(oh-ih)/2,setsar=1,fps="
             + StandardFps.ToString(Inv) + ",format=" + StandardPixFmt;
    }

    /// <summary>
    /// 🧮 하이브리드 TS 세그먼트 B프레임 수 — 0. B프레임 TS 는 디코드 순서 마지막 패킷이 최대 PTS 가 아니라 컨테이너 길이가 1프레임 짧게 추정되고(실측 137프레임 → 5.667초),
    /// concat demuxer 가 다음 컷을 1프레임 당겨 PTS 가 겹친다 → 이후 CFR 인코딩(번인)에서 프레임 유실(569 → 568). 같은 CRF 라 화질 동일 · 크기만 소폭 증가.
    /// </summary>
    public const int SegmentBFrames = 0;

    private static void AppendStandardEncode(List<string> args, bool includeAudio, bool fastPreview = false)
    {
        args.AddRange(["-c:v", "libx264", "-preset", fastPreview ? PreviewPreset : StandardPreset, "-crf", (fastPreview ? PreviewCrf : StandardCrf).ToString(Inv), "-bf", SegmentBFrames.ToString(Inv),
                       "-pix_fmt", StandardPixFmt, "-r", StandardFps.ToString(Inv), "-video_track_timescale", StandardTimescale.ToString(Inv)]);
        if (includeAudio) args.AddRange(["-c:a", "aac", "-b:a", "192k", "-ar", "44100", "-ac", "2"]);
        else args.Add("-an");
        args.AddRange(["-f", "mpegts"]);
    }

    /// <summary>
    /// 하이브리드 세그먼트 임시본 확장자 — MPEG-TS. MP4 세그먼트를 그대로 concat copy 하면 B프레임 시작 오프셋(편집 목록) 때문에 결합부 DTS 가 역전된다(실측).
    /// TS 는 연속 타임스탬프를 그대로 실어 원본 직통 컷과 렌더 컷을 섞어도 결합부가 깨끗하다.
    /// </summary>
    public const string SegmentExtension = ".ts";

    /// <summary>⚡ 직통 복사 세그먼트 인자 — 표준 규격 컷을 재인코딩 없이(<c>-c copy</c>) TS 로 옮겨 담기만 한다(<c>h264_mp4toannexb</c>).</summary>
    public static string[] BuildCopySegmentArgs(string inputPath, bool includeAudio, string outputPath)
    {
        var args = new List<string>(20) { "-y", "-hide_banner", "-loglevel", "error", "-i", inputPath, "-map", "0:v:0" };
        if (includeAudio) { args.Add("-map"); args.Add("0:a:0"); }
        args.AddRange(["-c", "copy", "-bsf:v", "h264_mp4toannexb"]);
        if (!includeAudio) args.Add("-an");
        args.AddRange(["-f", "mpegts", outputPath]);
        return args.ToArray();
    }

    /// <summary>하이브리드 세그먼트 1컷 렌더 인자 — <paramref name="motionFilter"/>(null = 정규화만) 뒤 표준 정규화 · 표준 인코딩.</summary>
    public static string[] BuildStandardSegmentArgs(string inputPath, string? motionFilter, int width, int height, bool includeAudio, string outputPath, bool fastPreview = false)
    {
        var norm = StandardNormalizeFilter(width, height);
        var args = new List<string>(32) { "-y", "-hide_banner", "-loglevel", "error", "-i", inputPath, "-vf", string.IsNullOrEmpty(motionFilter) ? norm : motionFilter + "," + norm, "-map", "0:v:0" };
        if (includeAudio) { args.Add("-map"); args.Add("0:a:0"); }
        AppendStandardEncode(args, includeAudio, fastPreview);
        args.Add(outputPath);
        return args.ToArray();
    }

    /// <summary>
    /// 🌀 휩 팬으로 이어진 연속 컷 묶음 렌더 인자 — 컷별 (모션 →) 표준 정규화 후 <see cref="CompileWhipPanTransition"/> 체인.
    /// offset = 묶음 안 누적 길이 − k·0.30(겹침만큼 당겨짐). 오디오는 전 컷 보유 시 <c>acrossfade</c> 동기, 아니면 무음(<c>-an</c>).
    /// </summary>
    public static string[] BuildWhipPanGroupArgs(IReadOnlyList<string> inputs, IReadOnlyList<string?> motionFilters, IReadOnlyList<double> durations,
                                                 int width, int height, bool includeAudio, string outputPath, bool fastPreview = false)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        ArgumentNullException.ThrowIfNull(motionFilters);
        ArgumentNullException.ThrowIfNull(durations);
        var norm = StandardNormalizeFilter(width, height);
        var args = new List<string>(40 + inputs.Count * 2) { "-y", "-hide_banner", "-loglevel", "error" };
        for (var i = 0; i < inputs.Count; i++) { args.Add("-i"); args.Add(inputs[i]); }
        var f = new StringBuilder(inputs.Count * 420);
        for (var i = 0; i < inputs.Count; i++)
        {
            var n = i.ToString(Inv);
            f.Append('[').Append(n).Append(":v]");
            if (!string.IsNullOrEmpty(motionFilters[i])) f.Append(motionFilters[i]).Append(',');
            f.Append(norm).Append(",settb=AVTB[v").Append(n).Append("];");
            if (includeAudio) f.Append('[').Append(n).Append(":a]aresample=44100,aformat=sample_fmts=fltp:channel_layouts=stereo[a").Append(n).Append("];");
        }
        string prevV = "v0", prevA = "a0";
        var elapsed = 0.0;
        for (var k = 1; k < inputs.Count; k++)
        {
            elapsed += durations[k - 1];
            var offset = Math.Max(0, elapsed - k * WhipPanTransitionSec);
            var n = k.ToString(Inv);
            var outV = k == inputs.Count - 1 ? "vout" : "xv" + n;
            f.Append('[').Append(prevV).Append("][v").Append(n).Append(']').Append(CompileWhipPanTransition(offset, width & ~1)).Append('[').Append(outV).Append("];");
            prevV = outV;
            if (includeAudio)
            {
                var outA = k == inputs.Count - 1 ? "aout" : "xa" + n;
                f.Append('[').Append(prevA).Append("][a").Append(n).Append("]acrossfade=d=").Append(WhipPanTransitionSec.ToString("0.00", Inv)).Append('[').Append(outA).Append("];");
                prevA = outA;
            }
        }
        if (f.Length > 0 && f[^1] == ';') f.Length--;
        args.Add("-filter_complex"); args.Add(f.ToString());
        args.Add("-map"); args.Add("[vout]");
        if (includeAudio) { args.Add("-map"); args.Add("[aout]"); }
        AppendStandardEncode(args, includeAudio, fastPreview);
        args.Add(outputPath);
        return args.ToArray();
    }

    /// <summary>하이브리드 최종 결합 — concat demuxer <c>-c copy</c>(재인코딩 없음) + 표준 타임스케일.</summary>
    public static string[] BuildHybridConcatArgs(string listPath, string outputPath, bool includeAudio = false)
    {
        var args = new List<string>(20) { "-y", "-hide_banner", "-loglevel", "error", "-f", "concat", "-safe", "0", "-i", listPath, "-c", "copy" };
        if (includeAudio) { args.Add("-bsf:a"); args.Add("aac_adtstoasc"); }   // TS(ADTS) → MP4 AAC
        args.AddRange(["-video_track_timescale", StandardTimescale.ToString(Inv), "-movflags", "+faststart", outputPath]);
        return args.ToArray();
    }

    // ───────────── 📸 정지 사진 모션(포토 스토리) — 사진 1프레임 입력 → zoompan 이 컷 길이만큼 프레임 생성 ─────────────

    /// <summary>부드러운 줌 인/아웃 프리셋 키(<see cref="CinematicMotionPresets"/> 5종 외 · 정지 사진 전용).</summary>
    public const string ZoomInKey = "zoom_in", ZoomOutKey = "zoom_out";
    /// <summary>부드러운 줌 총 변화량(1.00 ↔ 1.12) · 짧은 프리셋(오버슈트/스태거/휩 팬) 안착 뒤 컷 끝까지 이어지는 미세 푸시 인 양.</summary>
    public const double SmoothZoomAmount = 0.12, StillDriftZoom = 0.04;

    /// <summary>정지 사진 컷의 출력 프레임 수 — <c>round(길이 × fps)</c>(최소 1).</summary>
    public static int StillFrameCount(double durationSec, double fps)
        => double.IsFinite(durationSec) && double.IsFinite(fps) && durationSec > 0 && fps > 0 ? Math.Max(1, (int)Math.Round(durationSec * fps)) : 1;

    /// <summary>C# 기준 구현 — 부드러운 줌의 프레임 <paramref name="frame"/>(0부터) 줌 배율. easeInOutSine · 시작/끝 정지 없이 미끄러지듯 가감속.</summary>
    public static double SmoothZoomAt(bool zoomOut, int frame, int frames)
    {
        var p = frames <= 1 ? 1 : Math.Clamp(frame / (double)(frames - 1), 0, 1);
        var e = (1 - Math.Cos(Math.PI * p)) / 2;
        return zoomOut ? 1 + SmoothZoomAmount * (1 - e) : 1 + SmoothZoomAmount * e;
    }

    /// <summary>
    /// 📸 정지 사진 1장(입력 1프레임)에 거는 모션 필터 — <c>zoompan</c> 의 <c>d</c> 를 컷 프레임 수로 두어 사진 한 장에서 컷 전체 프레임을 만든다(디코딩·전처리 1회 = 초고속).
    ///   ▸ <see cref="ZoomInKey"/>/<see cref="ZoomOutKey"/> = 컷 길이 전체에 걸친 부드러운 줌(easeInOutSine).
    ///   ▸ 그 외 = <see cref="Compile"/>(프리셋 5종)와 같은 식. 0.5초 안팎에 끝나는 오버슈트·스태거·휩 팬은 안착 뒤 화면이 멈추지 않도록 미세 푸시 인을 더한다.
    /// 입력은 호출자가 이미 출력 크기의 2배 캔버스로 맞춘다고 가정(슈퍼샘플 — 정수 픽셀 떨림 완화)하므로 <see cref="Compile"/> 의 자체 2배 확대는 뺀다.
    /// 키 불명 · 해상도/FPS/길이 이상치는 null.
    /// </summary>
    public static string? CompileStill(string? motionKey, int width, int height, double fps, double durationSec)
        => CompileStill(motionKey, width, height, fps, durationSec, 0.5, 0.5);

    /// <summary>
    /// <see cref="CompileStill(string?, int, int, double, double)"/> + 🎯 피사체 중심(캔버스 비율 좌표 · <see cref="ImageFocalPointAnalyzer.MapToCanvas"/> 결과).
    /// 줌인/줌아웃·프리셋 모두 정중앙 대신 그 지점을 고정점으로 삼는다. <c>(0.5, 0.5)</c> 는 종전 식과 동일.
    /// </summary>
    public static string? CompileStill(string? motionKey, int width, int height, double fps, double durationSec, double focalX, double focalY)
    {
        if (width < 16 || height < 16 || !double.IsFinite(fps) || fps < 1 || fps > 240 || !double.IsFinite(durationSec) || durationSec <= 0) return null;
        var frames = StillFrameCount(durationSec, fps);
        var n = frames.ToString(Inv);
        var zoomIn = string.Equals(motionKey, ZoomInKey, StringComparison.OrdinalIgnoreCase);
        if (zoomIn || string.Equals(motionKey, ZoomOutKey, StringComparison.OrdinalIgnoreCase))
        {
            var e = "(1-cos(PI*clip(on/" + Math.Max(1, frames - 1).ToString(Inv) + ",0,1)))/2";
            var z = zoomIn ? "1+" + Num(SmoothZoomAmount) + "*" + e : "1+" + Num(SmoothZoomAmount) + "*(1-" + e + ")";
            return "zoompan=z='" + z + "':x='" + FocalOffsetExpr(true, focalX) + "':y='" + FocalOffsetExpr(false, focalY) + "':d=" + n + ":s="
                 + (width & ~1).ToString(Inv) + "x" + (height & ~1).ToString(Inv) + ":fps=" + Num(fps) + ",setsar=1,format=yuv420p";
        }
        var preset = CinematicMotionPresets.FindByKey(motionKey);
        var f = Compile(motionKey, width, height, fps, focalX, focalY);
        if (preset is null || f is null) return null;
        const string supersample = "scale=iw*2:ih*2:flags=bicubic,";
        if (f.StartsWith(supersample, StringComparison.Ordinal)) f = f[supersample.Length..];
        f = f.Replace(":d=1:s=", ":d=" + n + ":s=", StringComparison.Ordinal);
        if (preset.Kind is CinematicMotionKind.Overshoot or CinematicMotionKind.Stagger or CinematicMotionKind.WhipPan)
            f = f.Replace("zoompan=z='", "zoompan=z='" + Num(StillDriftZoom) + "*on/" + n + "+", StringComparison.Ordinal);
        return f;
    }

    // ───────────── 🎥 다이내믹 스틸 모션(상업 CF 톤 가감속) + 🤲 핸드헬드 카메라 호흡 ─────────────

    /// <summary>다이내믹 줌 인/아웃 총 변화량(1.00 ↔ 1.20) · 오빗 줌/호흡 푸시 · 패럴랙스 시작/추가 줌 · 오버슈트 진입 줌 · 안착 뒤 푸시 인.</summary>
    public const double DynamicZoomAmount = 0.20, DynamicOrbitZoom = 1.16, DynamicOrbitBreath = 0.05,
                        DynamicParallaxBaseZoom = 1.12, DynamicParallaxExtraZoom = 0.10, DynamicOvershootAmplitude = 0.18, DynamicDriftZoom = 0.07;
    /// <summary>핸드헬드 흔들림 진폭(캔버스 폭/높이 비율 · 두 사인 합의 1차 항) · 줌 호흡 진폭 · 줌 1 에서도 흔들 여유를 주는 기본 줌.</summary>
    public const double HandheldAmpX = 0.0045, HandheldAmpY = 0.0035, HandheldBreathZoom = 0.006, HandheldHeadroomZoom = 0.03;
    /// <summary>핸드헬드 주기(초) — 서로 소에 가까운 주기를 섞어 기계적인 반복이 보이지 않게 한다.</summary>
    public const double HandheldPeriodX1 = 4.3, HandheldPeriodX2 = 2.9, HandheldPeriodY1 = 5.1, HandheldPeriodY2 = 3.3, HandheldBreathPeriod = 3.7;

    /// <summary>C# 기준 구현 — 다이내믹 가감속(easeInOutCubic). 부드러운 줌의 easeInOutSine 보다 출발·안착이 느리고 가운데가 빨라 '밀어 붙이는' 카메라가 된다.</summary>
    public static double DynamicEase(double p)
    {
        p = double.IsFinite(p) ? Math.Clamp(p, 0, 1) : 0;
        return p < 0.5 ? 4 * p * p * p : 1 - Math.Pow(-2 * p + 2, 3) / 2;
    }

    /// <summary>
    /// C# 기준 구현 — 컷 시작 후 <paramref name="tSec"/> 초의 핸드헬드 흔들림. DX/DY = 캔버스 폭/높이 대비 이동 비율, DZ = 줌 가산량(헤드룸 포함).
    /// <see cref="CompileStill(string?, int, int, double, double, double, double, StillMotionStyle)"/> 의 핸드헬드 항과 1:1.
    /// </summary>
    public static (double DX, double DY, double DZ) HandheldOffset(double tSec)
    {
        var t = double.IsFinite(tSec) && tSec > 0 ? tSec : 0;
        var dx = HandheldAmpX * (Math.Sin(2 * Math.PI * t / HandheldPeriodX1) + 0.5 * Math.Sin(2 * Math.PI * t / HandheldPeriodX2 + 1.3));
        var dy = HandheldAmpY * (Math.Sin(2 * Math.PI * t / HandheldPeriodY1 + 0.7) + 0.5 * Math.Sin(2 * Math.PI * t / HandheldPeriodY2 + 2.1));
        var dz = HandheldHeadroomZoom + HandheldBreathZoom * Math.Sin(2 * Math.PI * t / HandheldBreathPeriod);
        return (dx, dy, dz);
    }

    /// <summary>
    /// 📸 <see cref="CompileStill(string?, int, int, double, double, double, double)"/> + 🎥 다이내믹 모션 · 🤲 핸드헬드 호흡(<paramref name="style"/>).
    ///   ▸ 다이내믹: 줌 인/아웃 0.20 · easeInOutCubic. 오빗(1.16 + 중반 호흡 푸시) · 패럴랙스(1.12 → 1.22 · 가로 전폭 팬)는 컷 전체에 걸쳐 가감속,
    ///     오버슈트는 진입 줌 0.18 + 안착 뒤 푸시 인 0.07. 스태거·휩 팬은 종전 식.
    ///   ▸ 핸드헬드: 줌 +0.03 헤드룸 위에 두 사인 합 미세 흔들림(가로 ±0.68% · 세로 ±0.53%) + 줌 호흡 ±0.006. 크롭 창은 <c>clip</c> 으로 화면 안에 묶는다.
    /// 둘 다 꺼지면 종전 식과 문자열까지 동일. 키 불명 · 이상치는 null.
    /// </summary>
    public static string? CompileStill(string? motionKey, int width, int height, double fps, double durationSec, double focalX, double focalY, StillMotionStyle style)
    {
        var dual = style.DualLayer && IsDualLayerKey(motionKey);
        if (style.Ease.Enabled && !EaseApplies(motionKey, style)) style = style with { Ease = CutEase.None };   // 🎚 대상 모션이 아니면 종전 식 그대로
        var eased = style.Ease.Enabled;
        var calmOrbit = CalmOrbitApplies(motionKey, style);   // 🏢 47차
        if (!style.Dynamic && !style.Handheld && !dual && !eased && !calmOrbit) return CompileStill(motionKey, width, height, fps, durationSec, focalX, focalY);
        if (width < 16 || height < 16 || !double.IsFinite(fps) || fps < 1 || fps > 240 || !double.IsFinite(durationSec) || durationSec <= 0) return null;
        var frames = StillFrameCount(durationSec, fps);
        var n = frames.ToString(Inv);
        double fx = NormalizeFocal(focalX), fy = NormalizeFocal(focalY);
        var p = "clip(on/" + Math.Max(1, frames - 1).ToString(Inv) + ",0,1)";   // 컷 전체 진행도
        string z, x, y;
        string? tail = null;
        var zoomIn = string.Equals(motionKey, ZoomInKey, StringComparison.OrdinalIgnoreCase);
        if (zoomIn || string.Equals(motionKey, ZoomOutKey, StringComparison.OrdinalIgnoreCase))
        {
            var e = eased ? HermiteEaseExpr(p, style.Ease) : style.Dynamic ? CubicInOutExpr(p) : "(1-cos(PI*" + p + "))/2";
            var amt = Num(style.Dynamic ? DynamicZoomAmount : SmoothZoomAmount);
            z = zoomIn ? "1+" + amt + "*(" + e + ")" : "1+" + amt + "*(1-(" + e + "))";
            x = FocalOffsetExpr(true, fx);
            y = FocalOffsetExpr(false, fy);
        }
        else
        {
            var preset = CinematicMotionPresets.FindByKey(motionKey);
            if (preset is null) return null;
            if (style.Dynamic && preset.Kind == CinematicMotionKind.Orbit)
            {
                var e = eased ? HermiteEaseExpr(p, style.Ease) : CubicInOutExpr(p);
                var a = "2*PI*(" + e + ")";
                z = Num(DynamicOrbitZoom) + "+" + Num(DynamicOrbitBreath) + "*sin(PI*(" + e + "))";
                x = "(iw-iw/zoom)*(" + Num(fx) + "+" + Num(Math.Min(fx, 1 - fx)) + "*cos(" + a + "))";
                y = "(ih-ih/zoom)*(" + Num(fy) + "+" + Num(Math.Min(fy, 1 - fy)) + "*sin(" + a + "))";
            }
            else if (style.Dynamic && preset.Kind == CinematicMotionKind.Parallax)
            {
                var e = eased ? HermiteEaseExpr(p, style.Ease) : CubicInOutExpr(p);
                z = Num(DynamicParallaxBaseZoom) + "+" + Num(DynamicParallaxExtraZoom) + "*(" + e + ")";
                x = "(iw-iw/zoom)*(" + e + ")";
                y = FocalOffsetExpr(false, fy);
            }
            else if (style.Dynamic && preset.Kind == CinematicMotionKind.Overshoot)
            {
                z = Num(DynamicDriftZoom) + "*on/" + n + "+" + Num(OvershootRestZoom) + "+" + Num(DynamicOvershootAmplitude) + "*(1-("
                  + EaseExpr(preset.Kind, Progress(preset.DefaultDurationSec, fps, 0)) + "))";
                x = FocalOffsetExpr(true, fx);
                y = FocalOffsetExpr(false, fy);
            }
            else
            {
                if (!TryPresetExpr(preset, fps, fx, fy, out z, out x, out y, out tail, calmOrbit ? CalmOrbitRadiusScale : 1)) return null;
                if (preset.Kind is CinematicMotionKind.Overshoot or CinematicMotionKind.Stagger or CinematicMotionKind.WhipPan)
                    z = Num(StillDriftZoom) + "*on/" + n + "+" + z;
            }
        }
        if (style.Handheld)
        {
            z = Num(HandheldHeadroomZoom) + "+" + Num(HandheldBreathZoom) + "*sin(2*PI*on/" + Num(HandheldBreathPeriod * fps) + ")+" + z;
            x = "clip(" + x + "+iw*" + Num(HandheldAmpX) + "*(sin(2*PI*on/" + Num(HandheldPeriodX1 * fps) + ")+0.5*sin(2*PI*on/" + Num(HandheldPeriodX2 * fps) + "+1.3)),0,iw-iw/zoom)";
            y = "clip(" + y + "+ih*" + Num(HandheldAmpY) + "*(sin(2*PI*on/" + Num(HandheldPeriodY1 * fps) + "+0.7)+0.5*sin(2*PI*on/" + Num(HandheldPeriodY2 * fps) + "+2.1)),0,ih-ih/zoom)";
        }
        if (dual) return CompileDualLayer(z, x, y, p, n, width & ~1, height & ~1, fps, fx, fy, style.DepthMaskChain, style.DepthLayers);
        var f = new StringBuilder(z.Length + x.Length + y.Length + 160);
        f.Append("zoompan=z='").Append(z).Append("':x='").Append(x).Append("':y='").Append(y).Append("':d=").Append(n).Append(":s=")
         .Append((width & ~1).ToString(Inv)).Append('x').Append((height & ~1).ToString(Inv)).Append(":fps=").Append(Num(fps));
        if (tail is not null) f.Append(tail);
        f.Append(",setsar=1,format=yuv420p");
        return f.ToString();
    }

    private static string CubicInOutExpr(string p) => "if(lt(" + p + ",0.5),4*pow(" + p + ",3),1-pow(-2*" + p + "+2,3)/2)";

    // ───────────── 🎚 31차 — 컷 경계 속도를 잇는 에르미트 가감속 ─────────────

    /// <summary>🎚 <see cref="CutEase"/> 가 걸리는 모션 — 컷 전체 진행도로 움직이는 줌 인/아웃(모든 스타일) · 다이내믹 오빗/패럴랙스. 그 외(짧은 프리셋 식)는 종전 그대로.</summary>
    public static bool EaseApplies(string? motionKey, StillMotionStyle style)
    {
        if (string.Equals(motionKey, ZoomInKey, StringComparison.OrdinalIgnoreCase) || string.Equals(motionKey, ZoomOutKey, StringComparison.OrdinalIgnoreCase)) return true;
        return style.Dynamic && CinematicMotionPresets.FindByKey(motionKey) is { Kind: CinematicMotionKind.Orbit or CinematicMotionKind.Parallax };
    }

    /// <summary>
    /// C# 기준 구현 — 진행도 <paramref name="p"/>(0..1)의 에르미트 가감속 값(0 → 1 · 시작 기울기 V0 · 끝 기울기 V1).
    /// <c>E(p) = p·(V0 + p·((3 − 2·V0 − V1) + p·(V0 + V1 − 2)))</c> — 필터 식(<c>HermiteEaseExpr</c>)과 1:1.
    /// </summary>
    public static double HermiteEase(double p, CutEase ease)
    {
        p = double.IsFinite(p) ? Math.Clamp(p, 0, 1) : 0;
        double v0 = ease.V0, v1 = ease.V1;
        return p * (v0 + p * ((3 - 2 * v0 - v1) + p * (v0 + v1 - 2)));
    }

    private static string HermiteEaseExpr(string p, CutEase ease)
    {
        double v0 = ease.V0, v1 = ease.V1;
        return p + "*(" + Num(v0) + "+" + p + "*(" + Num(3 - 2 * v0 - v1) + "+" + p + "*(" + Num(v0 + v1 - 2) + ")))";
    }

    // ───────────── 🧊 2.5D 전경-배경 이중 레이어 패럴랙스(VRAM 0 · zoompan 2회 + 저해상도 마스크) ─────────────

    /// <summary>
    /// 전경 레이어 컷 전체 추가 배율(줌 × (1 + 이 값 × 진행도) — 같은 x/y 식이 줌에 비례해 이동량이 커져 피사체가 배경보다 빠르게 움직인다) · 배경 피사계 심도 블러 시그마(px).
    /// 배경은 원래 궤적 그대로 둔다 — 인페인팅 없는 2.5D 라 두 레이어 차이가 크면 피사체 윤곽이 이중으로 보이므로(실측: 줌 차 0.1 = 1080p 에서 ~170px 고스트) 차이를 1080p 최대 ~45px 로 묶는다.
    /// </summary>
    public const double DualLayerFgPush = 0.03, DualLayerBgBlurSigma = 1.2;
    /// <summary>
    /// 🧠 31차 — 깊이 맵(사이드카 · 실측) 컷 전용 미세 광원 스윕: 전경(깊이 맵 밝은 곳)에만 실리는 대각 가우시안 띠가 컷 길이 동안 화면을 한 번 지난다(휘도 screen · 색차 유지).
    /// 띠 반폭(화면 비율) · screen 세기 · 띠 중심 이동 여유(시작 −여유 → 끝 1+여유). 저해상도(1/12) 마스크에서 만들어 추가 비용은 프레임당 screen 합성 1회.
    /// 타원 폴백 컷에는 걸지 않는다(타원은 피사체 윤곽이 아니라 빛이 허공에 뜬다) — 그래서 폴백 컷 그래프는 종전과 문자열까지 동일.
    /// </summary>
    public const double DepthSweepWidth = 0.16, DepthSweepOpacity = 0.30, DepthSweepMargin = 0.2;

    /// <summary>C# 기준 구현 — 컷 시작 후 <paramref name="tSec"/> 초 광원 스윕 띠 중심(대각 좌표 <c>0.75·u + 0.25·v</c>).</summary>
    public static double DepthSweepCenter(double tSec, double durationSec)
        => double.IsFinite(tSec) && double.IsFinite(durationSec) && durationSec > 0 ? (1 + 2 * DepthSweepMargin) * tSec / durationSec - DepthSweepMargin : -DepthSweepMargin;

    /// <summary>C# 기준 구현 — 깊이 값(0..255 · 흰색 = 전경) <paramref name="depth"/> 인 화면 위치(<paramref name="u"/>,<paramref name="v"/> 0..1)의 스윕 레이어 밝기(0..255).</summary>
    public static double DepthSweepLevel(double depth, double u, double v, double tSec, double durationSec)
        => Math.Clamp(depth, 0, 255) * Math.Exp(-Math.Pow((u * 0.75 + v * 0.25 - DepthSweepCenter(tSec, durationSec)) / DepthSweepWidth, 2));

    /// <summary>스윕 레이어 geq 식 — <see cref="DepthSweepLevel"/> 와 1:1(<c>p(X,Y)</c> = 저해상도 깊이 마스크 · <c>T</c> = 컷 로컬 초).</summary>
    public static string DepthSweepExpr(double durationSec)
    {
        var d = Num(double.IsFinite(durationSec) && durationSec > 0 ? durationSec : 1);
        return "p(X,Y)*exp(-pow((X/W*0.75+Y/H*0.25-(" + Num(1 + 2 * DepthSweepMargin) + "*T/" + d + "-" + Num(DepthSweepMargin) + "))/" + Num(DepthSweepWidth) + ",2))";
    }
    /// <summary>전경 마스크 타원 반경(출력 폭/높이 비율) · 가장자리 페더 폭 · 마스크 생성 해상도 축소 배율(저해상도 geq → 업스케일 = 자연스러운 페더 + 초저비용).</summary>
    public const double DualMaskRadiusX = 0.30, DualMaskRadiusY = 0.38, DualMaskFeather = 0.45;
    public const int DualMaskDownscale = 12;

    /// <summary>이중 레이어가 걸리는 모션 키 — 패럴랙스 · 오빗(카메라가 옆으로 움직여 깊이 차가 드러나는 프리셋).</summary>
    public static bool IsDualLayerKey(string? motionKey)
        => string.Equals(motionKey, CinematicMotionPresets.Parallax.Key, StringComparison.OrdinalIgnoreCase)
        || string.Equals(motionKey, CinematicMotionPresets.Orbit.Key, StringComparison.OrdinalIgnoreCase);

    /// <summary>C# 기준 구현 — 출력 좌표(0..1) <paramref name="u"/>·<paramref name="v"/> 의 전경 마스크 알파(0..1). 피사체 중심에서 1, 타원 경계에서 0.</summary>
    public static double DualLayerMaskAlpha(double u, double v, double focalX, double focalY)
    {
        double cx = NormalizeFocal(focalX), cy = NormalizeFocal(focalY);
        var d = Math.Sqrt(Math.Pow((u - cx) / DualMaskRadiusX, 2) + Math.Pow((v - cy) / DualMaskRadiusY, 2));
        return Math.Clamp((1 - d) / DualMaskFeather, 0, 1);
    }

    /// <summary>C# 기준 구현 — 단일 레이어 줌 <paramref name="zoom"/>·진행도 <paramref name="progress"/> 에서 (배경 줌, 전경 줌). 배경 = 원래 ≤ 전경, 모두 ≥ 1.</summary>
    public static (double Background, double Foreground) DualLayerZoom(double zoom, double progress)
    {
        var z = double.IsFinite(zoom) ? Math.Max(1, zoom) : 1;
        var p = double.IsFinite(progress) ? Math.Clamp(progress, 0, 1) : 0;
        return (z, z * (1 + DualLayerFgPush * p));
    }

    /// <summary>저해상도 전경 마스크 geq 식(피사체 중심 타원 · 페더) — <see cref="DualLayerMaskAlpha"/> 와 1:1.</summary>
    public static string DualLayerMaskExpr(double focalX, double focalY)
        => "255*clip((1-hypot((X/W-" + Num(NormalizeFocal(focalX)) + ")/" + Num(DualMaskRadiusX) + ",(Y/H-" + Num(NormalizeFocal(focalY)) + ")/" + Num(DualMaskRadiusY)
         + "))/" + Num(DualMaskFeather) + ",0,1)";

    /// <summary>
    /// 🧊 이중 레이어 그래프 조각(앞 체인의 무라벨 출력을 받아 무라벨로 내보냄) — 캔버스를 <c>split</c> 해
    /// [배경] 원래 궤적 + 얕은 <c>gblur</c>(피사계 심도) / [전경] 같은 궤적 × 컷 전체 추가 배율 → 저해상도 타원 마스크(<c>alphamerge</c>)로 전경을 배경 위에 합성.
    /// 같은 x/y 식이 줌에 비례해 이동량이 달라지므로 피사체가 배경보다 빠르게 움직여 깊이감이 생긴다. GPU·VRAM 미사용.
    /// </summary>
    private static string CompileDualLayer(string z, string x, string y, string p, string n, int w, int h, double fps, double fx, double fy, string? depthMaskChain = null, int depthLayers = 0)
    {
        string ws = w.ToString(Inv), hs = h.ToString(Inv);
        var size = ws + "x" + hs;
        var tailFps = ":fps=" + Num(fps);
        int mw = Math.Max(16, (w / DualMaskDownscale) & ~1), mh = Math.Max(16, (h / DualMaskDownscale) & ~1);
        var maskSize = mw.ToString(Inv) + "x" + mh.ToString(Inv);
        var frames = int.Parse(n, Inv);
        var fgZoom = "(" + z + ")*(1+" + Num(DualLayerFgPush) + "*" + p + ")";
        var depth = IsSafeDepthMaskChain(depthMaskChain);   // 🛡 없음 · 그래프를 깨는 체인(라벨 · 체인 구분자 노출) = 타원 폴백
        var three = depth && depthLayers >= 3;
        var sb = new StringBuilder(z.Length * 5 + x.Length * 5 + y.Length * 5 + 960 + (depthMaskChain?.Length ?? 0));
        // 35차 측정 메모 — 배경을 1/2 해상도로 줌/팬 + 확대하는 안과 스윕을 회색조에서 만드는 안은 제품 인자 A/B 에서 이득이 잡음 범위(같은 그래프끼리도 ±24%)라 채택하지 않았다:
        //    타원 · 2레이어 깊이 컷 그래프는 34차와 문자열까지 같다(컷 캐시 유지). 3레이어(모델 칸 깊이 맵)만 새 그래프다.
        sb.Append(three ? "split=3[pdb][pdn][pdf];" : "split=2[pdb][pdf];")
          .Append("[pdb]zoompan=z='").Append(z).Append("':x='").Append(x).Append("':y='").Append(y)
          .Append("':d=").Append(n).Append(":s=").Append(size).Append(tailFps).Append(",gblur=sigma=").Append(Num(DualLayerBgBlurSigma)).Append(":steps=1,setsar=1,format=yuv420p[pdbo];");
        var midZoom = "(" + z + ")*(1+" + Num(DualLayerMidPush) + "*" + p + ")";
        if (three)
            sb.Append("[pdn]zoompan=z='").Append(midZoom).Append("':x='").Append(x).Append("':y='").Append(y)
              .Append("':d=").Append(n).Append(":s=").Append(size).Append(tailFps).Append(",setsar=1,format=yuva420p[pdno];");
        sb.Append("[pdf]zoompan=z='").Append(fgZoom).Append("':x='").Append(x).Append("':y='").Append(y)
          .Append("':d=").Append(n).Append(":s=").Append(size).Append(tailFps).Append(",setsar=1,format=yuva420p[pdfo];");
        if (!depth)
        {
            sb.Append("color=c=black:s=").Append(maskSize).Append(":r=").Append(Num(fps)).Append(":d=").Append(Num(frames / fps + 1))
              .Append(",format=gray,geq=lum='").Append(DualLayerMaskExpr(fx, fy)).Append("',scale=").Append(ws).Append(':').Append(hs).Append(":flags=bicubic[pdm];")
              .Append("[pdfo][pdm]alphamerge[pdfa];[pdbo][pdfa]overlay=0:0:shortest=1,setsar=1,format=yuv420p");
            return sb.ToString();
        }
        // 🧠 깊이 맵 마스크 — 캔버스 좌표 깊이 프레임을 그 레이어와 '같은' zoompan 궤적으로 저해상도(1/12) 추적 → 페더 블러 → 업스케일.
        //    마스크가 피사체 윤곽을 따라 함께 움직여 타원보다 정확하다. 저해상도 zoompan 이라 추가 비용은 타원 geq 와 같은 수준(VRAM 0).
        sb.Append(depthMaskChain).Append(",format=gray,");
        if (three)
        {
            // 🧠 35차 — 3레이어: 깊이 값을 구간 곡선(lut · 37차부터 S자)으로 잘라 레이어마다 '거의 0 또는 1'인 알파를 만든다 → 중간 깊이에서 두 궤적이 반반 섞여 생기던 이중 윤곽이 경계 페더 폭으로 줄어든다.
            //    중경 마스크는 중경 궤적, 전경 마스크는 전경 궤적으로 따로 추적한다(레이어와 마스크가 같은 화소를 가리키게).
            sb.Append("split=2[pdd1][pdd2];[pdd1]zoompan=z='").Append(midZoom).Append("':x='").Append(x).Append("':y='").Append(y)
              .Append("':d=").Append(n).Append(":s=").Append(maskSize).Append(tailFps)
              .Append(",format=gray,lut=y='").Append(DepthLayerAlphaExpr(DepthMidLow, DepthMidHigh)).Append("',gblur=sigma=").Append(Num(DepthMaskFeatherSigma))
              .Append(":steps=1,scale=").Append(ws).Append(':').Append(hs).Append(":flags=bicubic[pdnm];[pdd2]");
        }
        sb.Append("zoompan=z='").Append(fgZoom).Append("':x='").Append(x).Append("':y='").Append(y).Append("':d=").Append(n).Append(":s=").Append(maskSize).Append(tailFps).Append(",format=gray");
        if (three) sb.Append(",lut=y='").Append(DepthLayerAlphaExpr(DepthFgLow, DepthFgHigh)).Append('\'');
        sb.Append(",gblur=sigma=").Append(Num(DepthMaskFeatherSigma)).Append(":steps=1,split=2[pdml][pdsl];[pdml]scale=").Append(ws).Append(':').Append(hs).Append(":flags=bicubic[pdm];")
          // 🧠 31차 — 같은 저해상도 깊이 마스크 × 대각 가우시안 띠 = 전경에만 실리는 광원 스윕 레이어(색차 128 = 중립 · 회색조 → yuv420p 는 값 그대로: 실측 0 → 0 · 255 → 255 —
          //    35차 재확인: 그래프 안 스윕 레이어 최솟값 0 · 스윕 0 고정 시 합성 전후 평균 휘도 동일). 3레이어에서는 전경 구간 마스크를 쓰므로 빛이 전경 레이어에만 실린다.
          .Append("[pdsl]format=yuv420p,geq=lum='").Append(DepthSweepExpr(frames / fps)).Append("':cb=128:cr=128,scale=").Append(ws).Append(':').Append(hs).Append(":flags=bilinear[pdsw];");
        if (three) sb.Append("[pdno][pdnm]alphamerge[pdna];[pdbo][pdna]overlay=0:0:shortest=1[pdc1];[pdfo][pdm]alphamerge[pdfa];[pdc1][pdfa]overlay=0:0:shortest=1,setsar=1,format=yuv420p[pdc];");
        else sb.Append("[pdfo][pdm]alphamerge[pdfa];[pdbo][pdfa]overlay=0:0:shortest=1,setsar=1,format=yuv420p[pdc];");
        sb.Append("[pdc][pdsw]blend=c0_mode=screen:c0_opacity=").Append(Num(DepthSweepOpacity)).Append(LumaOnlyChromaKeep).Append(":shortest=1,setsar=1,format=yuv420p");
        return sb.ToString();
    }

    /// <summary>🧠 35차 — 3레이어 중경 추가 배율(전경 <see cref="DualLayerFgPush"/> 의 절반 → 배경 &lt; 중경 &lt; 전경 순으로 빨라진다 · 인접 레이어 차 1080p 최대 ~22px).</summary>
    public const double DualLayerMidPush = 0.015;
    /// <summary>🧠 35차 — 3레이어 깊이 구간(0..255 · 흰색 = 가까움): 중경 알파 0 → 1 구간 · 전경 알파 0 → 1 구간. 구간 폭(51 = 0.2)이 깊이 방향 페더다(37차 — 구간 안 곡선 = S자).</summary>
    /// 🧠 39차 — 전경 구간만 115..166 → 140..191(폭 51 유지 · 중경 구간 그대로): 전경 사이의 좁은 틈(저해상도 마스크에서 깊이가 평균돼 115..166 에 걸리던 곳)이 전경 알파 0.5 근처로 남아
    /// 전경 궤적과 그 아래 궤적이 반투명으로 겹쳤다(실사진 컷 6 구리 부스바 왼쪽 이중 윤곽). 틈이 중경으로 넘어가 한 궤적만 보인다. 2레이어 · 타원 · 휴리스틱 그래프는 문자열까지 종전과 같다.
    public const int DepthMidLow = 38, DepthMidHigh = 89, DepthFgLow = 140, DepthFgHigh = 191;

    /// <summary>
    /// C# 기준 구현 — 깊이 값(0..255) → 레이어 알파(0..255 · <paramref name="low"/> 이하 0 · <paramref name="high"/> 이상 255). <see cref="DepthLayerAlphaExpr"/> 와 1:1.
    /// 🧠 37차 — 사이 구간은 선형이 아니라 S자(smoothstep <c>t²·(3 − 2t)</c>): 구간 양 끝 기울기 0(선형 램프의 꺾임 제거) ·
    /// 가운데 기울기 1.5배(두 레이어가 반반 섞이는 깊이 폭이 줄어든다). 구간 · 중점(알파 127.5)은 그대로 · lut(256칸 표)라 프레임당 비용 없음.
    /// </summary>
    public static double DepthLayerAlpha(double depth, int low, int high)
    {
        if (high <= low) return depth >= high ? 255 : 0;
        var t = Math.Clamp((Math.Clamp(depth, 0, 255) - low) / (high - low), 0, 1);
        return 255.0 * t * t * (3 - 2 * t);
    }

    /// <summary>레이어 알파 lut 식(<c>val</c> = 깊이 값) — <c>255·t²·(3 − 2t)</c> · <c>t = clip((val − low)/(high − low), 0, 1)</c>.</summary>
    public static string DepthLayerAlphaExpr(int low, int high)
    {
        var t = "clip((val-" + low.ToString(Inv) + ")/" + Math.Max(1, high - low).ToString(Inv) + ",0,1)";
        return "255*pow(" + t + ",2)*(3-2*" + t + ")";
    }

    /// <summary>
    /// 🛡 깊이 마스크 소스 체인 안전 검사 — <c>movie=</c> 로 시작하는 무라벨 단일 체인만 통과. 따옴표 밖의 <c>[ ] ;</c>(라벨 · 체인 구분자)나
    /// 닫히지 않은 따옴표는 이중 레이어 그래프 전체를 깨므로 거부(= 타원 폴백). 따옴표 안(이스케이프된 경로의 대괄호 등)은 허용.
    /// </summary>
    public static bool IsSafeDepthMaskChain(string? chain)
    {
        if (string.IsNullOrWhiteSpace(chain) || !chain.StartsWith("movie=", StringComparison.Ordinal)) return false;
        var quoted = false;
        for (var i = 0; i < chain.Length; i++)
        {
            var c = chain[i];
            if (c == '\'') { quoted = !quoted; continue; }
            if (quoted) continue;              // 따옴표 안 = 백슬래시까지 문자 그대로(필터그래프 1단계 규칙)
            if (c == '\\') { i++; continue; }  // 따옴표 밖 = 다음 1글자 이스케이프
            if (c is '[' or ']' or ';') return false;
        }
        return !quoted;
    }

    /// <summary>🧠 깊이 맵 마스크 페더 블러 시그마(저해상도 마스크 px) — 윤곽 경계를 부드럽게 해 이중 윤곽(고스트)을 숨긴다.</summary>
    public const double DepthMaskFeatherSigma = 0.8;

    // ───────────── 🎞 시네마틱 마감 오버레이 — 비네팅 · 필름 그레인 · 컷 진입/이탈 라이트 릭 플래시(CPU 필터만 · VRAM 0) ─────────────

    /// <summary>은은한 비네팅(색보정의 <c>PI/6</c> 보다 약함 — 색보정이 꺼졌을 때만 단독으로 건다) · 휘도 전용 시간축 필름 그레인.</summary>
    public const string FilmVignetteFilter = "vignette=angle=PI/7", FilmGrainFilter = "noise=c0s=5:c0f=t+u";
    /// <summary>라이트 릭 전환 총 길이(컷 경계 앞 0.2초 + 뒤 0.2초) · 컷 한쪽 구간.</summary>
    public const double LightLeakSec = 0.4, LightLeakHalfSec = 0.2;
    /// <summary>라이트 릭 피크 — 밝기 가산 · 채도 배율 증가 · 감마(R 올림 · G 약간 · B 내림 = 따뜻한 필름 번짐).</summary>
    public const double LightLeakBrightness = 0.10, LightLeakSaturation = 0.12, LightLeakGammaR = 0.30, LightLeakGammaG = 0.10, LightLeakGammaB = 0.15;

    /// <summary>
    /// C# 기준 구현 — 컷 시작 후 <paramref name="tSec"/> 초의 라이트 릭 세기(0..1). 진입 0.2초·이탈 0.2초에 제곱 감쇠, 겹치면 1 로 상한.
    /// 앞 컷 이탈 상승 + 뒤 컷 진입 감쇠가 이어져 컷 경계에 0.4초 따뜻한 플래시가 생긴다.
    /// </summary>
    public static double LightLeakEnvelope(double tSec, double durationSec)
    {
        if (!double.IsFinite(tSec) || !double.IsFinite(durationSec) || durationSec <= 0) return 0;
        var a = Math.Max(0, 1 - tSec / LightLeakHalfSec);
        var b = Math.Max(0, 1 - (durationSec - tSec) / LightLeakHalfSec);
        return Math.Min(1, a * a + b * b);
    }

    /// <summary>
    /// 🎞 클립 1개 시네마틱 오버레이 체인 — [라이트 릭 <c>eq</c>(프레임별 식)] → [비네팅] → [필름 그레인]. 모두 CPU 단일 패스 필터라 VRAM 부담이 없다.
    /// <paramref name="addVignette"/> 는 색보정(이미 비네팅 포함)이 꺼졌을 때만 true 로 준다. 아무것도 없으면 빈 문자열.
    /// </summary>
    public static string CompileCinematicOverlay(bool filmTexture, bool addVignette, bool lightLeak, double durationSec)
        => CompileCinematicOverlay(filmTexture, addVignette, lightLeak, durationSec, 0, 0, atmosphere: false, bloom: false);

    // ───────────── 🌫 독립 대기 오버레이(라이트 스윕 · 부유 먼지) + 🌟 라이트 릭 하이라이트 블룸 ─────────────

    /// <summary>대기 레이어 생성 해상도 축소 배율(저해상도 geq → 업스케일) · 화면 합성(screen) 세기 · 라이트 스윕 피크 밝기 · 스윕 띠 반폭(화면 비율).</summary>
    public const int AtmosphereDownscale = 8;
    public const double AtmosphereOpacity = 0.45, LightSweepPeak = 110, LightSweepWidth = 0.10;
    /// <summary>부유 먼지 피크 밝기 — 서로 기울어진 네 사인 평면파 곱의 희소 피크(격자 반복이 보이지 않는 준주기 패턴 · 실측: 두 축 정렬 사인 곱은 규칙적 점 격자로 보였다).</summary>
    public const double DustPeak = 230;
    /// <summary>
    /// 휘도 전용 screen 합성 꼬리 — U/V 는 <c>normal</c> + 불투명도 1 이어야 원본(첫 입력) 색이 유지된다(실측: 불투명도 0 은 레이어의 중립 색 128 로 바뀌어 화면이 흑백이 됨).
    /// </summary>
    public const string LumaOnlyChromaKeep = ":c1_mode=normal:c1_opacity=1:c2_mode=normal:c2_opacity=1";
    /// <summary>블룸 하이라이트 추출 레이어 축소 배율 · 문턱 휘도 · 증폭 · 블러 시그마(축소 레이어 px) · screen 합성 세기.</summary>
    public const int BloomDownscale = 4;
    public const double BloomThreshold = 150, BloomGain = 2.2, BloomBlurSigma = 6, BloomOpacity = 0.65;

    /// <summary>C# 기준 구현 — 컷 시작 후 <paramref name="tSec"/> 초 라이트 스윕 띠 중심(대각 좌표 <c>0.75·u + 0.25·v</c>). 컷 길이 동안 −0.25 → 1.25 로 화면을 한 번 가로지른다.</summary>
    public static double LightSweepCenter(double tSec, double durationSec)
        => double.IsFinite(tSec) && double.IsFinite(durationSec) && durationSec > 0 ? 1.5 * tSec / durationSec - 0.25 : -0.25;

    /// <summary>
    /// C# 기준 구현 — 대기 레이어 밝기(0..255) · 저해상도 레이어 픽셀(<paramref name="x"/>,<paramref name="y"/>) / 크기(<paramref name="w"/>,<paramref name="h"/>).
    /// 라이트 스윕(가우시안 대각 띠) + 부유 먼지(세 사인 곱의 희소 피크 — 시간에 따라 연속 이동). 카메라 모션 뒤에 걸려 움직임과 독립적이다.
    /// </summary>
    public static double AtmosphereLevel(double x, double y, double w, double h, double tSec, double durationSec)
    {
        if (w <= 0 || h <= 0) return 0;
        var t = double.IsFinite(tSec) ? tSec : 0;
        var c = LightSweepCenter(t, durationSec);
        var sweep = LightSweepPeak * Math.Exp(-Math.Pow((x / w * 0.75 + y / h * 0.25 - c) / LightSweepWidth, 2));
        var dust = DustPeak * Math.Pow(Math.Max(0, Math.Sin(0.9 * x + 0.37 * y + 0.7 * t) * Math.Sin(-0.41 * x + 1.1 * y - 0.45 * t)
                                                * Math.Sin(0.31 * x - 0.83 * y + 0.25 * t + 0.8) * Math.Sin(1.37 * x + 0.21 * y - 0.33 * t + 2.1)), 6);
        return Math.Clamp(sweep + dust, 0, 255);
    }

    /// <summary>대기 레이어 geq 식 — <see cref="AtmosphereLevel"/> 와 1:1(<c>X/Y/W/H</c> = 저해상도 레이어 좌표 · <c>T</c> = 클립 로컬 초).</summary>
    public static string AtmosphereExpr(double durationSec)
    {
        var d = Num(double.IsFinite(durationSec) && durationSec > 0 ? durationSec : 1);
        return "clip(" + Num(LightSweepPeak) + "*exp(-pow((X/W*0.75+Y/H*0.25-(1.5*T/" + d + "-0.25))/" + Num(LightSweepWidth) + ",2))"
             + "+" + Num(DustPeak) + "*pow(max(0,sin(0.9*X+0.37*Y+0.7*T)*sin(-0.41*X+1.1*Y-0.45*T)*sin(0.31*X-0.83*Y+0.25*T+0.8)*sin(1.37*X+0.21*Y-0.33*T+2.1)),6),0,255)";
    }

    private static string LeakEnvelopeExpr(string tVar, string d, string h)
        => "min(1,pow(max(0,1-" + tVar + "/" + h + "),2)+pow(max(0,1-(" + d + "-" + tVar + ")/" + h + "),2))";

    /// <summary>
    /// 🎞 오버레이 체인(확장) — [라이트 릭 eq] → [🌟 하이라이트 블룸(라이트 릭 구간만 · 1/4 해상도 문턱 추출 → gblur → 휘도 screen)] →
    /// [🌫 대기 오버레이(1/8 해상도 라이트 스윕 + 부유 먼지 → 휘도 screen)] → [비네팅] → [그레인]. 모두 CPU 필터 · 저해상도 레이어라 저사양 부하가 작다.
    /// <paramref name="atmosphere"/>·<paramref name="bloom"/> 이 false 면 4인자 오버로드와 문자열까지 동일. 블룸은 라이트 릭이 켜져 있을 때만 건다.
    /// 그래프 조각(라벨 <c>pb*</c>·<c>pa*</c>)을 포함할 수 있어 <c>-filter_complex</c> 체인 중간에 쓴다.
    /// </summary>
    public static string CompileCinematicOverlay(bool filmTexture, bool addVignette, bool lightLeak, double durationSec, int width, int height, bool atmosphere, bool bloom)
        => CompileCinematicOverlay(filmTexture, addVignette, lightLeak, durationSec, width, height, atmosphere, bloom, subtleGrain: false);

    /// <summary>🎞 미세 필름 그레인(🏢 기업 신뢰형 프리셋) — 기본 그레인(<c>c0s=5</c>)보다 약한 휘도 노이즈. 같은 필터라 부하 동일.</summary>
    public const string FilmGrainSubtleFilter = "noise=c0s=3:c0f=t+u";

    /// <summary>
    /// <see cref="CompileCinematicOverlay(bool, bool, bool, double, int, int, bool, bool)"/> + 🎞 미세 그레인(<paramref name="subtleGrain"/>).
    /// false 면 8인자 오버로드와 문자열까지 동일.
    /// </summary>
    public static string CompileCinematicOverlay(bool filmTexture, bool addVignette, bool lightLeak, double durationSec, int width, int height, bool atmosphere, bool bloom, bool subtleGrain)
        => CompileCinematicOverlay(filmTexture, addVignette, lightLeak, durationSec, width, height, atmosphere, bloom, subtleGrain, grain: true, 0, 0);

    /// <summary>
    /// <see cref="CompileCinematicOverlay(bool, bool, bool, double, int, int, bool, bool, bool)"/> + ⚡ 고속 렌더 옵션.
    ///   ▸ <paramref name="grain"/> false = 그레인만 빼고(비네팅은 유지) 1080p 업스케일 마감(<c>PhotoStoryComposer.BuildUpscaleTail</c>) 뒤에서 건다
    ///     → 720p 연산의 그레인이 업스케일·선명화로 굵어지지 않는다.
    ///   ▸ <paramref name="layerWidth"/>·<paramref name="layerHeight"/> = 🌟 블룸(1/4) · 🌫 대기(1/8) 저해상도 레이어 크기의 기준(0 = 연산 해상도).
    ///     고속 렌더는 최종 출력(1080p)을 기준으로 줘서 먼지 패턴 밀도 · 블룸 번짐 반경이 화면 대비 본 렌더와 같게 유지된다(레이어는 연산 해상도로 업스케일해 합성).
    /// <c>grain: true, 0, 0</c> = 9인자 오버로드와 문자열까지 동일.
    /// </summary>
    public static string CompileCinematicOverlay(bool filmTexture, bool addVignette, bool lightLeak, double durationSec, int width, int height, bool atmosphere, bool bloom, bool subtleGrain,
                                                 bool grain, int layerWidth, int layerHeight)
    {
        var sb = new StringBuilder(320);
        var validDur = double.IsFinite(durationSec) && durationSec > 0;
        int w = width & ~1, h = height & ~1;
        var sized = w >= 16 && h >= 16;
        int lw = layerWidth >= 16 && layerHeight >= 16 ? layerWidth & ~1 : w, lh = layerWidth >= 16 && layerHeight >= 16 ? layerHeight & ~1 : h;
        if (lightLeak && validDur)
        {
            var d = Num(durationSec);
            var hh = Num(LightLeakHalfSec);
            var l = LeakEnvelopeExpr("t", d, hh);
            sb.Append("eq=brightness='").Append(Num(LightLeakBrightness)).Append('*').Append(l)
              .Append("':saturation='1+").Append(Num(LightLeakSaturation)).Append('*').Append(l)
              .Append("':gamma_r='1+").Append(Num(LightLeakGammaR)).Append('*').Append(l)
              .Append("':gamma_g='1+").Append(Num(LightLeakGammaG)).Append('*').Append(l)
              .Append("':gamma_b='1-").Append(Num(LightLeakGammaB)).Append('*').Append(l)
              .Append("':eval=frame");
            if (bloom && sized)
            {
                // ⚡ Fast Bloom — 1/4 해상도 문턱 추출(geq) → gblur → 원 해상도 업스케일 → 휘도 screen. geq·gblur 는 timeline(enable)으로
                //    라이트 릭 구간(컷 앞뒤 0.2초)에서만 연산하고, 나머지 프레임은 통과시킨다(그 구간은 blend 도 꺼져 결과에 쓰이지 않음 → 화질 동일).
                int qw = Math.Max(16, (lw / BloomDownscale) & ~1), qh = Math.Max(16, (lh / BloomDownscale) & ~1);
                var window = "lt(t," + hh + ")+gt(t," + Num(durationSec - LightLeakHalfSec) + ")";
                sb.Append(",format=yuv420p,split=2[pbm][pbg];[pbg]scale=").Append(qw.ToString(Inv)).Append(':').Append(qh.ToString(Inv))
                  .Append(":flags=fast_bilinear,geq=lum='clip((p(X,Y)-").Append(Num(BloomThreshold)).Append(")*").Append(Num(BloomGain)).Append(",0,255)*")
                  .Append(LeakEnvelopeExpr("T", d, hh)).Append("':cb=128:cr=128:enable='").Append(window).Append("',gblur=sigma=").Append(Num(BloomBlurSigma))
                  .Append(":steps=1:enable='").Append(window).Append("',scale=")
                  .Append(w.ToString(Inv)).Append(':').Append(h.ToString(Inv)).Append(":flags=bilinear[pbl];[pbm][pbl]blend=c0_mode=screen:c0_opacity=").Append(Num(BloomOpacity))
                  .Append(LumaOnlyChromaKeep).Append(":shortest=1:enable='").Append(window).Append('\'');
            }
        }
        if (atmosphere && validDur && sized)
        {
            int aw = Math.Max(16, (lw / AtmosphereDownscale) & ~1), ah = Math.Max(16, (lh / AtmosphereDownscale) & ~1);
            if (sb.Length > 0) sb.Append(',');
            sb.Append("format=yuv420p[pam];color=c=black:s=").Append(aw.ToString(Inv)).Append('x').Append(ah.ToString(Inv)).Append(":r=").Append(StandardFps.ToString(Inv))
              .Append(":d=").Append(Num(durationSec + 1)).Append(",format=yuv420p,geq=lum='").Append(AtmosphereExpr(durationSec)).Append("':cb=128:cr=128,scale=")
              .Append(w.ToString(Inv)).Append(':').Append(h.ToString(Inv)).Append(":flags=bicubic[paa];[pam][paa]blend=c0_mode=screen:c0_opacity=").Append(Num(AtmosphereOpacity))
              .Append(LumaOnlyChromaKeep).Append(":shortest=1");
        }
        if (filmTexture)
        {
            if (addVignette) { if (sb.Length > 0) sb.Append(','); sb.Append(FilmVignetteFilter); }
            if (grain)
            {
                if (sb.Length > 0) sb.Append(',');
                sb.Append(subtleGrain ? FilmGrainSubtleFilter : FilmGrainFilter);
            }
        }
        return sb.ToString();
    }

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
