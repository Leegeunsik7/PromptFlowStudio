using System.Globalization;
using PromptFlowStudio.Services.Engines;

namespace PromptFlowStudio.Services.Render;

/// <summary>
/// 🎬 동영상 카드 썸네일 추출(순수 함수 + FFmpeg 1회) — <see cref="SeekSec"/> 지점의 실제 프레임 1장을 폭 <see cref="Width"/>px JPEG 로 뽑아
/// WebView 가 바로 그릴 수 있는 data URI 로 돌려준다. 영상이 그보다 짧으면 첫 프레임으로 한 번 더 시도한다.
/// 실패(손상 · 미지원 · FFmpeg 부재)는 null — 화면은 자리표시 아이콘 유지. 예외 미전파(취소 제외).
/// </summary>
public static class VideoThumbnailExtractor
{
    /// <summary>썸네일 프레임 시각(초) — 0초 프레임의 검은 화면·페이드 인을 피한다.</summary>
    public const double SeekSec = 0.3;
    /// <summary>썸네일 폭(px · 높이는 비율 유지 짝수).</summary>
    public const int Width = 240;
    public const string TempSuffix = ".vthumb.jpg";
    public const string DataUriPrefix = "data:image/jpeg;base64,";
    /// <summary>data URI 로 싣는 JPEG 최대 크기(바이트) — 이상 출력 방어.</summary>
    public const int MaxJpegBytes = 512 * 1024;

    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    /// <summary>
    /// 프레임 1장 추출 인자 — 입력 앞 <c>-ss</c>(키프레임 탐색 후 정확 디코딩) · <c>-frames:v 1</c> · 폭 240 축소 · 단일 JPEG(<c>-f mjpeg</c>).
    /// </summary>
    public static string[] BuildArgs(string videoPath, string jpgPath, double seekSec = SeekSec)
    {
        ArgumentNullException.ThrowIfNull(videoPath);
        ArgumentNullException.ThrowIfNull(jpgPath);
        var args = new List<string>(20) { "-y", "-hide_banner", "-loglevel", "error" };
        if (seekSec > 0 && double.IsFinite(seekSec)) { args.Add("-ss"); args.Add(seekSec.ToString("0.###", Inv)); }
        args.AddRange(["-i", videoPath, "-frames:v", "1", "-an", "-vf", "scale=" + Width.ToString(Inv) + ":-2:flags=bilinear", "-q:v", "4", "-f", "mjpeg", jpgPath]);
        return args.ToArray();
    }

    /// <summary>JPEG 바이트 → data URI. JPEG 시작 표지(FF D8)가 없거나 비었거나 너무 크면 null.</summary>
    public static string? ToDataUri(byte[]? jpeg)
    {
        if (jpeg is null || jpeg.Length < 4 || jpeg.Length > MaxJpegBytes || jpeg[0] != 0xFF || jpeg[1] != 0xD8) return null;
        return DataUriPrefix + Convert.ToBase64String(jpeg);
    }

    /// <summary>
    /// 동영상 → 썸네일 data URI. <paramref name="runner"/> null = <see cref="ProcessRunner"/>(경량 프로브 분류 — <c>-frames:v 1</c>).
    /// </summary>
    public static async Task<string?> ExtractDataUriAsync(string ffmpeg, string? videoPath, FfmpegRunner? runner = null, string? tempDir = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(ffmpeg);
        if (string.IsNullOrWhiteSpace(videoPath) || !File.Exists(videoPath)) return null;
        var jpg = Path.Combine(string.IsNullOrEmpty(tempDir) ? Path.GetTempPath() : tempDir, "pfs_" + Guid.NewGuid().ToString("N") + TempSuffix);
        try
        {
            var full = Path.GetFullPath(videoPath);
            var uri = await TryOnceAsync(ffmpeg, full, jpg, SeekSec, runner, ct).ConfigureAwait(false);
            return uri ?? await TryOnceAsync(ffmpeg, full, jpg, 0, runner, ct).ConfigureAwait(false);   // 0.3초보다 짧은 영상 → 첫 프레임
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException
                                       or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            Program.Log("VideoThumbnailExtractor.Extract", ex);
            return null;
        }
        finally
        {
            try { if (File.Exists(jpg)) File.Delete(jpg); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private static async Task<string?> TryOnceAsync(string ffmpeg, string video, string jpg, double seek, FfmpegRunner? runner, CancellationToken ct)
    {
        try { if (File.Exists(jpg)) File.Delete(jpg); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        var args = BuildArgs(video, jpg, seek);
        bool ok;
        if (runner is not null) ok = await runner(ffmpeg, args, ct).ConfigureAwait(false);
        else ok = (await ProcessRunner.RunAsync(ffmpeg, args, ProcessCategory.LightweightProbe, ct: ct).ConfigureAwait(false)).Ok;
        if (!ok || !File.Exists(jpg)) return null;
        var info = new FileInfo(jpg);
        if (info.Length == 0 || info.Length > MaxJpegBytes) return null;
        return ToDataUri(await File.ReadAllBytesAsync(jpg, ct).ConfigureAwait(false));
    }
}
