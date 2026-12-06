using System;
using System.Collections.Concurrent;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;

namespace PromptFlowStudio.ViewModels;

/// <summary>
/// [PromptFlowStudio] 📸 포토 스토리 카드 썸네일 — 사용자 사진(미디어 루트 밖)을 WebView 에 보여 주기 위한 소형 JPEG data URI 캐시.
///   ▸ 데스크톱 전용(GDI+ · <c>System.Drawing</c>) — ViewModels 폴더는 모바일 링크 대상이 아니다.
///   ▸ GDI+ 가 못 읽는 형식(webp 등)·손상 파일은 null(화면은 아이콘 자리표시). 예외 미전파.
///   ▸ 키 = 경로 + 수정 시각 + 크기 → 같은 이름으로 사진이 바뀌면 다시 만든다. 항목 수 상한으로 메모리 고정.
/// </summary>
public static class PhotoStoryThumbnailCache
{
    public const int MaxEdge = 240, MaxEntries = 64;
    private const int ExifOrientationId = 0x0112;

    private static readonly ConcurrentDictionary<string, string?> s_cache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>이미 만들어 둔 썸네일(없으면 null — 만들지는 않는다). 렌더 경로용.</summary>
    public static string? TryGetCached(string? path)
        => KeyOf(path) is { } key && s_cache.TryGetValue(key, out var uri) ? uri : null;

    /// <summary>
    /// 썸네일 생성(비동기 · 캐시 적중 시 즉시 반환) — 🎬 동영상(mp4) 카드는 FFmpeg 로 0.3초 지점의 실제 프레임을 뽑고
    /// (<see cref="PromptFlowStudio.Services.Render.VideoThumbnailExtractor"/>), 사진은 종전 GDI+ 경로.
    /// 동영상 추출 실패(FFmpeg 부재 포함)는 캐시에 남기지 않는다 → FFmpeg 를 설치한 뒤 다시 열면 썸네일이 생긴다.
    /// </summary>
    /// <param name="resolveFfmpeg">ffmpeg 경로 조회. null = <see cref="PromptFlowStudio.Services.Render.FfmpegLocator"/>.</param>
    /// <param name="runner">ffmpeg 실행기(테스트 주입). null = 기본 프로세스 실행기.</param>
    public static async System.Threading.Tasks.Task<string?> GetOrCreateAsync(string? path, Func<string?>? resolveFfmpeg = null,
        PromptFlowStudio.Services.Render.FfmpegRunner? runner = null, System.Threading.CancellationToken ct = default)
    {
        if (!PromptFlowStudio.Services.Render.PhotoStoryComposer.IsSupportedVideo(path)) return GetOrCreate(path);
        var key = KeyOf(path);
        if (key is null) return null;
        if (s_cache.TryGetValue(key, out var hit) && hit is not null) return hit;
        string? ffmpeg;
        try { ffmpeg = resolveFfmpeg is not null ? resolveFfmpeg() : PromptFlowStudio.Services.Render.FfmpegLocator.Locate().Path; }
        catch (Exception ex) when (ex is not OutOfMemoryException) { Program.Log("PhotoStoryThumbnailCache.Ffmpeg", ex); ffmpeg = null; }
        if (string.IsNullOrWhiteSpace(ffmpeg)) return null;
        var uri = await PromptFlowStudio.Services.Render.VideoThumbnailExtractor.ExtractDataUriAsync(ffmpeg, path, runner, null, ct).ConfigureAwait(false);
        if (uri is null) return null;
        if (s_cache.Count >= MaxEntries) s_cache.Clear();
        s_cache[key] = uri;
        return uri;
    }

    /// <summary>썸네일 생성(캐시 적중 시 즉시 반환) — 백그라운드 스레드에서 호출.</summary>
    public static string? GetOrCreate(string? path)
    {
        var key = KeyOf(path);
        if (key is null) return null;
        if (s_cache.TryGetValue(key, out var hit)) return hit;
        if (PromptFlowStudio.Services.Render.PhotoStoryComposer.IsSupportedVideo(path)) return null;   // 🎬 동영상은 GetOrCreateAsync(FFmpeg 프레임 추출) 전용
        if (s_cache.Count >= MaxEntries) s_cache.Clear();
        var uri = Create(path!);
        s_cache[key] = uri;
        return uri;
    }

    private static string? KeyOf(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            var fi = new FileInfo(path);
            return fi.Exists ? fi.FullName + "|" + fi.LastWriteTimeUtc.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture) + "|" + fi.Length.ToString(System.Globalization.CultureInfo.InvariantCulture) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException) { return null; }
    }

    private static string? Create(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var src = Image.FromStream(fs, useEmbeddedColorManagement: false, validateImageData: false);
            ApplyExifOrientation(src);
            var scale = Math.Min(1.0, MaxEdge / (double)Math.Max(src.Width, src.Height));
            int w = Math.Max(1, (int)Math.Round(src.Width * scale)), h = Math.Max(1, (int)Math.Round(src.Height * scale));
            using var bmp = new Bitmap(w, h, PixelFormat.Format24bppRgb);
            using (var g = Graphics.FromImage(bmp))
            {
                g.Clear(Color.FromArgb(18, 22, 32));
                g.InterpolationMode = InterpolationMode.HighQualityBilinear;
                g.DrawImage(src, 0, 0, w, h);
            }
            using var ms = new MemoryStream(16 * 1024);
            bmp.Save(ms, ImageFormat.Jpeg);
            return "data:image/jpeg;base64," + Convert.ToBase64String(ms.GetBuffer(), 0, (int)ms.Length);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or OutOfMemoryException or System.Runtime.InteropServices.ExternalException or NotSupportedException)
        {
            // GDI+ 는 미지원 형식에 OutOfMemoryException/ArgumentException 을 던진다 — 썸네일만 생략
            return null;
        }
    }

    private static void ApplyExifOrientation(Image img)
    {
        try
        {
            if (Array.IndexOf(img.PropertyIdList, ExifOrientationId) < 0) return;
            var raw = img.GetPropertyItem(ExifOrientationId)?.Value;
            if (raw is null || raw.Length < 2) return;
            var flip = BitConverter.ToUInt16(raw, 0) switch
            {
                2 => RotateFlipType.RotateNoneFlipX,
                3 => RotateFlipType.Rotate180FlipNone,
                4 => RotateFlipType.RotateNoneFlipY,
                5 => RotateFlipType.Rotate90FlipX,
                6 => RotateFlipType.Rotate90FlipNone,
                7 => RotateFlipType.Rotate270FlipX,
                8 => RotateFlipType.Rotate270FlipNone,
                _ => RotateFlipType.RotateNoneFlipNone,
            };
            if (flip != RotateFlipType.RotateNoneFlipNone) img.RotateFlip(flip);
        }
        catch (Exception ex) when (ex is ArgumentException or System.Runtime.InteropServices.ExternalException) { }
    }
}
