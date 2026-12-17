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
    public static StillMotionStyle Classic => default;
    public static StillMotionStyle Cinematic => new(true, true);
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

    // 프리셋 5종의 zoompan z/x/y 식 + 꼬리 필터(휩 팬 블러). 진행도는 프리셋 기본 길이 기준.
    private static bool TryPresetExpr(CinematicMotionPreset preset, double fps, double fx, double fy, out string z, out string x, out string y, out string? tail)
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
                x = "(iw-iw/zoom)*(" + Num(fx) + "+" + Num(Math.Min(fx, 1 - fx)) + "*cos(" + a + "))";
                y = "(ih-ih/zoom)*(" + Num(fy) + "+" + Num(Math.Min(fy, 1 - fy)) + "*sin(" + a + "))";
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

    private static void AppendStandardEncode(List<string> args, bool includeAudio, bool fastPreview = false)
    {
        args.AddRange(["-c:v", "libx264", "-preset", fastPreview ? PreviewPreset : StandardPreset, "-crf", (fastPreview ? PreviewCrf : StandardCrf).ToString(Inv), "-pix_fmt", StandardPixFmt,
                       "-r", StandardFps.ToString(Inv), "-video_track_timescale", StandardTimescale.ToString(Inv)]);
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
        if (!style.Dynamic && !style.Handheld) return CompileStill(motionKey, width, height, fps, durationSec, focalX, focalY);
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
            var e = style.Dynamic ? CubicInOutExpr(p) : "(1-cos(PI*" + p + "))/2";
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
                var e = CubicInOutExpr(p);
                var a = "2*PI*(" + e + ")";
                z = Num(DynamicOrbitZoom) + "+" + Num(DynamicOrbitBreath) + "*sin(PI*(" + e + "))";
                x = "(iw-iw/zoom)*(" + Num(fx) + "+" + Num(Math.Min(fx, 1 - fx)) + "*cos(" + a + "))";
                y = "(ih-ih/zoom)*(" + Num(fy) + "+" + Num(Math.Min(fy, 1 - fy)) + "*sin(" + a + "))";
            }
            else if (style.Dynamic && preset.Kind == CinematicMotionKind.Parallax)
            {
                var e = CubicInOutExpr(p);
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
                if (!TryPresetExpr(preset, fps, fx, fy, out z, out x, out y, out tail)) return null;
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
        var f = new StringBuilder(z.Length + x.Length + y.Length + 160);
        f.Append("zoompan=z='").Append(z).Append("':x='").Append(x).Append("':y='").Append(y).Append("':d=").Append(n).Append(":s=")
         .Append((width & ~1).ToString(Inv)).Append('x').Append((height & ~1).ToString(Inv)).Append(":fps=").Append(Num(fps));
        if (tail is not null) f.Append(tail);
        f.Append(",setsar=1,format=yuv420p");
        return f.ToString();
    }

    private static string CubicInOutExpr(string p) => "if(lt(" + p + ",0.5),4*pow(" + p + ",3),1-pow(-2*" + p + "+2,3)/2)";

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
    {
        var sb = new StringBuilder(320);
        if (lightLeak && double.IsFinite(durationSec) && durationSec > 0)
        {
            var d = Num(durationSec);
            var h = Num(LightLeakHalfSec);
            var l = "min(1,pow(max(0,1-t/" + h + "),2)+pow(max(0,1-(" + d + "-t)/" + h + "),2))";
            sb.Append("eq=brightness='").Append(Num(LightLeakBrightness)).Append('*').Append(l)
              .Append("':saturation='1+").Append(Num(LightLeakSaturation)).Append('*').Append(l)
              .Append("':gamma_r='1+").Append(Num(LightLeakGammaR)).Append('*').Append(l)
              .Append("':gamma_g='1+").Append(Num(LightLeakGammaG)).Append('*').Append(l)
              .Append("':gamma_b='1-").Append(Num(LightLeakGammaB)).Append('*').Append(l)
              .Append("':eval=frame");
        }
        if (filmTexture)
        {
            if (addVignette) { if (sb.Length > 0) sb.Append(','); sb.Append(FilmVignetteFilter); }
            if (sb.Length > 0) sb.Append(',');
            sb.Append(FilmGrainFilter);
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
