using System.Globalization;
using PromptFlowStudio.Services.Engines;

namespace PromptFlowStudio.Services.Render;

/// <summary>
/// 🎯 피사체 중심 — 원본 사진 기준 비율 좌표(<see cref="X"/>·<see cref="Y"/> 0.0~1.0 · 0.5 = 정중앙) ·
/// <see cref="Aspect"/> = 원본 가로/세로 비(모르면 0) · <see cref="Confidence"/> = 가장 밀도 높은 창이 전체 현저도에서 차지하는 비율(0 = 판단 불가 → 중앙).
/// </summary>
public readonly record struct SubjectFocalPoint(double X, double Y, double Aspect, double Confidence)
{
    public static readonly SubjectFocalPoint Center = new(0.5, 0.5, 0, 0);

    public bool IsCenter => X == 0.5 && Y == 0.5;
}

/// <summary>
/// [PromptFlowStudio] 🎯 Pure BCL 이미지 피사체 중심(Visual Saliency) 분석기 — 얼굴·로고처럼 엣지와 대비가 몰린 곳의 무게중심을 찾는다.
///   ① FFmpeg 가 사진을 폭 128px 회색조 원시 프레임으로 줄여 준다(디코더 의존 0 — jpg/png/webp 공통).
///   ② 현저도 = Sobel 엣지 크기 + 0.5 × |밝기 − 전체 평균|(대비) − 전체 평균(배경 질감 제거 · 반파 정류)
///   ③ 적분 영상으로 화면의 40% × 40% 창 중 현저도 합이 최대인 창을 찾고, 그 창 안 무게중심을 피사체 중심으로 삼는다
///      (전역 무게중심은 피사체가 둘이면 그 사이 빈 곳을 가리키므로 쓰지 않는다).
/// 평탄한 이미지·분석 실패는 정중앙. <see cref="MapToCanvas"/> 가 원본 좌표를 합성 캔버스 좌표로 옮기고 안전 여백으로 제한한다.
/// </summary>
public static class ImageFocalPointAnalyzer
{
    /// <summary>분석 프레임 폭(px) — 높이는 원본 비율을 따른다(짝수).</summary>
    public const int AnalysisWidth = 128;
    /// <summary>분석 프레임 높이 상한(극단적 세로 사진 방어).</summary>
    public const int MaxAnalysisHeight = 1024;
    /// <summary>탐색 창 크기(화면 대비 비율).</summary>
    public const double WindowFrac = 0.40;
    /// <summary>대비 항 가중(엣지 대비).</summary>
    public const double ContrastWeight = 0.5;
    /// <summary>이 신뢰도 미만이면 피사체가 뚜렷하지 않다고 보고 정중앙.</summary>
    public const double MinConfidence = 0.22;
    /// <summary>모션·크롭 고정점 안전 여백 — 캔버스 좌표를 [여백, 1−여백] 로 제한(가장자리 고정 줌으로 반대편이 과하게 밀리는 것 방지).</summary>
    public const double SafeMargin = 0.18;
    public const string GraySuffix = ".focal.gray";

    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    /// <summary>FFmpeg 회색조 원시 프레임 추출 인자 — 폭 128 · 높이 비율 유지(짝수) · 1프레임.</summary>
    public static string[] BuildGrayExtractArgs(string imagePath, string grayPath) =>
    [
        "-y", "-hide_banner", "-loglevel", "error", "-i", imagePath, "-frames:v", "1",
        "-vf", "scale=" + AnalysisWidth.ToString(Inv) + ":-2:flags=area,format=gray", "-f", "rawvideo", "-pix_fmt", "gray", grayPath,
    ];

    /// <summary>
    /// 사진 파일 → 피사체 중심. FFmpeg 로 회색조 프레임을 <paramref name="tempDir"/> 에 뽑아 <see cref="Analyze"/> 에 넘긴다.
    /// 실패는 null(호출자는 정중앙 유지). 임시 파일은 항상 삭제.
    /// </summary>
    public static async Task<SubjectFocalPoint?> AnalyzeFileAsync(string ffmpeg, string imagePath, string? tempDir = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(ffmpeg);
        if (string.IsNullOrWhiteSpace(imagePath) || !File.Exists(imagePath)) return null;
        var gray = Path.Combine(string.IsNullOrEmpty(tempDir) ? Path.GetTempPath() : tempDir, "pfs_" + Guid.NewGuid().ToString("N") + GraySuffix);
        try
        {
            var r = await ProcessRunner.RunAsync(ffmpeg, BuildGrayExtractArgs(Path.GetFullPath(imagePath), gray), ProcessCategory.LightweightProbe, ct: ct).ConfigureAwait(false);
            if (!r.Ok || !File.Exists(gray)) return null;
            var bytes = await File.ReadAllBytesAsync(gray, ct).ConfigureAwait(false);
            return FromRawFrame(bytes);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            Program.Log("ImageFocalPointAnalyzer.Analyze", ex);
            return null;
        }
        finally
        {
            try { if (File.Exists(gray)) File.Delete(gray); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>폭 <see cref="AnalysisWidth"/> 회색조 원시 프레임 바이트 → 피사체 중심. 길이가 폭의 배수가 아니거나 너무 작으면 null.</summary>
    public static SubjectFocalPoint? FromRawFrame(byte[]? bytes)
    {
        if (bytes is null || bytes.Length < AnalysisWidth * 8 || bytes.Length % AnalysisWidth != 0) return null;
        var h = bytes.Length / AnalysisWidth;
        return h > MaxAnalysisHeight ? null : Analyze(bytes, AnalysisWidth, h);
    }

    /// <summary>회색조 픽셀(행 우선 · <paramref name="width"/> × <paramref name="height"/>) → 피사체 중심(원본 비율 좌표).</summary>
    public static SubjectFocalPoint Analyze(ReadOnlySpan<byte> gray, int width, int height)
    {
        if (width < 8 || height < 8 || gray.Length < width * height) return SubjectFocalPoint.Center;
        var aspect = width / (double)height;
        var count = width * height;
        long total = 0;
        for (var i = 0; i < count; i++) total += gray[i];
        var mean = total / (double)count;

        // 현저도 = Sobel 엣지 + 대비(가장자리 1px 은 0)
        var sal = new double[count];
        double salSum = 0;
        for (var y = 1; y < height - 1; y++)
        {
            var row = y * width;
            for (var x = 1; x < width - 1; x++)
            {
                var i = row + x;
                int a = gray[i - width - 1], b = gray[i - width], c = gray[i - width + 1];
                int d = gray[i - 1], f = gray[i + 1];
                int g = gray[i + width - 1], h = gray[i + width], k = gray[i + width + 1];
                var gx = (c + 2 * f + k) - (a + 2 * d + g);
                var gy = (g + 2 * h + k) - (a + 2 * b + c);
                var v = Math.Sqrt(gx * gx + gy * gy) / 4 + ContrastWeight * Math.Abs(gray[i] - mean);
                sal[i] = v;
                salSum += v;
            }
        }
        var salMean = salSum / count;
        double net = 0;
        for (var i = 0; i < count; i++)
        {
            var v = sal[i] - salMean;
            sal[i] = v > 0 ? v : 0;
            net += sal[i];
        }
        if (net <= count * 0.5) return SubjectFocalPoint.Center with { Aspect = aspect };   // 평탄 — 화소당 평균 0.5 미만

        // 적분 영상 → 현저도 합 최대 창
        var iw = width + 1;
        var integral = new double[iw * (height + 1)];
        for (var y = 0; y < height; y++)
        {
            double rowSum = 0;
            for (var x = 0; x < width; x++)
            {
                rowSum += sal[y * width + x];
                integral[(y + 1) * iw + x + 1] = integral[y * iw + x + 1] + rowSum;
            }
        }
        int ww = Math.Clamp((int)Math.Round(width * WindowFrac), 4, width), wh = Math.Clamp((int)Math.Round(height * WindowFrac), 4, height);
        double best = -1;
        int bx = 0, by = 0;
        for (var y = 0; y + wh <= height; y++)
            for (var x = 0; x + ww <= width; x++)
            {
                var s = integral[(y + wh) * iw + x + ww] - integral[y * iw + x + ww] - integral[(y + wh) * iw + x] + integral[y * iw + x];
                if (s > best) { best = s; bx = x; by = y; }
            }
        var confidence = best / net;
        if (confidence < MinConfidence) return new SubjectFocalPoint(0.5, 0.5, aspect, confidence);

        double sx = 0, sy = 0, sw = 0;
        for (var y = by; y < by + wh; y++)
            for (var x = bx; x < bx + ww; x++)
            {
                var v = sal[y * width + x];
                sx += v * (x + 0.5);
                sy += v * (y + 0.5);
                sw += v;
            }
        return sw <= 0 ? new SubjectFocalPoint(0.5, 0.5, aspect, confidence)
                       : new SubjectFocalPoint(Math.Clamp(sx / sw / width, 0, 1), Math.Clamp(sy / sw / height, 0, 1), aspect, confidence);
    }

    /// <summary>
    /// 화면 채움 크롭의 창 시작 위치(여유 대비 0..1) — 피사체가 창 한가운데 오도록, 단 화면 밖으로는 나가지 않게.
    /// <paramref name="ratio"/> = 넘치는 축의 (스케일된 길이 ÷ 캔버스 길이) ≥ 1. 반환값 × (스케일된 길이 − 캔버스 길이) = 크롭 오프셋(px).
    /// </summary>
    public static double CoverCropFraction(double focal, double ratio)
    {
        if (!(ratio > 1.0001) || !double.IsFinite(focal)) return 0.5;
        return Math.Clamp((Math.Clamp(focal, 0, 1) * ratio - 0.5) / (ratio - 1), 0, 1);
    }

    /// <summary>
    /// 원본 사진 좌표의 피사체 중심 → 합성 캔버스(<paramref name="canvasWidth"/> × <paramref name="canvasHeight"/>) 좌표 + 안전 여백 제한.
    ///   ▸ <paramref name="fill"/> = false(흐린 배경 위 원본 비율 맞춤): 사진이 차지하는 띠 안으로 좌표를 옮긴다.
    ///   ▸ <paramref name="fill"/> = true(화면 채움 크롭): <see cref="CoverCropFraction"/> 로 자른 뒤 창 안 좌표.
    /// 원본 비율을 모르거나(0) 피사체가 불분명하면 정중앙.
    /// </summary>
    public static (double X, double Y) MapToCanvas(SubjectFocalPoint focal, int canvasWidth, int canvasHeight, bool fill)
        => MapToCanvas(focal, canvasWidth, canvasHeight, fill, portraitScale: 1);

    /// <summary>
    /// <see cref="MapToCanvas(SubjectFocalPoint, int, int, bool)"/> + 📐 49차 세로 사진 띠 배율(<paramref name="portraitScale"/> — 맞춤 · 사진이 캔버스보다 좁을 때만).
    /// 띠 폭 = 배율 ÷ ratio(배율은 ratio 이하로 묶임 — 체인의 <c>force_original_aspect_ratio=decrease</c> 와 같은 상한) · 세로 = 배율배로 키운 사진을
    /// <see cref="CoverCropFraction"/> 로 자른 창 안 좌표(<see cref="MotionFilterCompiler.CompilePortraitBandCrop"/> 와 1:1). 1 = 종전과 동일.
    /// </summary>
    public static (double X, double Y) MapToCanvas(SubjectFocalPoint focal, int canvasWidth, int canvasHeight, bool fill, double portraitScale)
    {
        if (canvasWidth <= 0 || canvasHeight <= 0 || !(focal.Aspect > 0) || !double.IsFinite(focal.X) || !double.IsFinite(focal.Y)) return (0.5, 0.5);
        var canvasAspect = canvasWidth / (double)canvasHeight;
        double x = Math.Clamp(focal.X, 0, 1), y = Math.Clamp(focal.Y, 0, 1);
        var wide = focal.Aspect > canvasAspect;           // 사진이 캔버스보다 가로로 길다
        var ratio = wide ? focal.Aspect / canvasAspect : canvasAspect / focal.Aspect;
        if (fill)
        {
            // 넘치는 축만 잘린다 — 창 안 좌표 = 피사체 위치(스케일 단위) − 창 시작
            if (wide) x = x * ratio - CoverCropFraction(x, ratio) * (ratio - 1);
            else y = y * ratio - CoverCropFraction(y, ratio) * (ratio - 1);
        }
        else if (!wide && double.IsFinite(portraitScale) && portraitScale > 1.0001)
        {
            // 📐 49차 세로 띠 — 가로는 배율만큼 넓은 띠 안, 세로는 키운 사진에서 피사체 높이 기준으로 자른 창 안
            var s = Math.Min(portraitScale, ratio);
            x = 0.5 + (x - 0.5) * s / ratio;
            y = y * s - CoverCropFraction(y, s) * (s - 1);
        }
        else
        {
            // 모자라는 축은 가운데 띠(1/ratio)만 차지
            if (wide) y = 0.5 + (y - 0.5) / ratio;
            else x = 0.5 + (x - 0.5) / ratio;
        }
        return (ClampSafe(x), ClampSafe(y));
    }

    /// <summary>안전 여백 제한 + 소수 4자리 반올림(필터 식 길이·결정성).</summary>
    public static double ClampSafe(double v)
        => double.IsFinite(v) ? Math.Round(Math.Clamp(v, SafeMargin, 1 - SafeMargin), 4, MidpointRounding.AwayFromZero) : 0.5;
}
