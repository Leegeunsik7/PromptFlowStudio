using System.Globalization;

namespace PromptFlowStudio.Services.Render;

/// <summary>
/// 🧠 2.5D 이중 레이어 전경 마스크 공급자 — 사진 1장의 깊이 맵(회색조 이미지 · 흰색 = 가까움 = 전경)을 돌려준다.
/// null 을 돌려주면 기하학적 타원 마스크(<see cref="MotionFilterCompiler.DualLayerMaskExpr"/>)로 폴백한다.
/// <para>
/// 결선점: 초경량 로컬 ONNX 깊이 모델(예: Depth Anything V2 Small)을 이 인터페이스로 구현해 <see cref="PhotoStoryService.DepthMaskProvider"/> 에
/// 꽂으면, 피사체 윤곽 기반 마스크가 전경과 같은 zoompan 궤적으로 저해상도 추적되어 즉시 적용된다(그래프 · 캐시 · 폴백 경로는 그대로).
/// </para>
/// 계약: 예외를 던지지 않는다(실패 = null) · 취소 토큰 존중 · 결과 파일은 렌더가 끝날 때까지 유지 · 원본과 같은 가로세로 비율.
/// </summary>
public interface IDepthMaskProvider
{
    /// <summary>표시 이름(상태 메시지 · 로그).</summary>
    string Name { get; }

    /// <summary>깊이 맵 이미지 경로(png/jpg · 회색조 · 흰색 = 전경). 지원하지 않거나 실패하면 null(타원 폴백).</summary>
    Task<string?> TryGetDepthMapAsync(string ffmpegPath, string imagePath, string workDir, CancellationToken ct);
}

/// <summary>📐 기하학적 타원 마스크(종전 동작) — 항상 null 을 돌려 피사체 중심 타원 geq 마스크를 쓰게 한다. 그래프는 종전과 문자열까지 동일.</summary>
public sealed class EllipseDepthMaskProvider : IDepthMaskProvider
{
    public static EllipseDepthMaskProvider Instance { get; } = new();
    private static readonly Task<string?> None = Task.FromResult<string?>(null);
    private EllipseDepthMaskProvider() { }
    public string Name => "타원 마스크";
    public Task<string?> TryGetDepthMapAsync(string ffmpegPath, string imagePath, string workDir, CancellationToken ct) => None;
}

/// <summary>
/// 🗂 사이드카 깊이 맵 — 사진 옆 <c>{이름}.depth.png</c> · <c>{이름}_depth.png</c>(또는 .jpg)가 있으면 그것을 쓴다.
/// 외부 도구(또는 추후 ONNX 모델)로 미리 만든 깊이 맵을 끼워 넣는 가장 가벼운 경로 — 없으면 타원 폴백.
/// </summary>
public sealed class SidecarDepthMapProvider : IDepthMaskProvider
{
    /// <summary>기본 공급자 — 사진 옆 사이드카 → 🗂 32차 깊이 맵 캐시(<see cref="DepthSidecarStore.DefaultDir"/>).</summary>
    public static SidecarDepthMapProvider Instance { get; } = new(DepthSidecarStore.DefaultDir());

    /// <param name="cacheDir">🗂 32차 깊이 맵 캐시 폴더(<see cref="DepthSidecarStore"/> 규약). null = 사진 옆 사이드카만(종전).</param>
    public SidecarDepthMapProvider(string? cacheDir = null) => CacheDir = cacheDir;

    /// <summary>깊이 맵 캐시 폴더(null = 조회 안 함).</summary>
    public string? CacheDir { get; }

    /// <summary>사진 옆 사이드카 우선 → 캐시 모델 칸(🧠 35차) → 캐시 휴리스틱 칸. 없으면 null(타원 폴백).</summary>
    public string? Find(string? imagePath)
        => FindSidecar(imagePath) ?? DepthSidecarStore.FindCachedModel(CacheDir, imagePath) ?? DepthSidecarStore.FindCached(CacheDir, imagePath);
    /// <summary>사이드카 파일 이름 접미사 후보(앞쪽 우선).</summary>
    public static readonly string[] Suffixes = { ".depth.png", "_depth.png", ".depth.jpg", "_depth.jpg" };
    public string Name => "사이드카 깊이 맵";

    /// <summary>사이드카 경로(존재 · 비어 있지 않음) — 없으면 null. 예외 격리.</summary>
    public static string? FindSidecar(string? imagePath)
    {
        if (string.IsNullOrWhiteSpace(imagePath)) return null;
        try
        {
            var full = Path.GetFullPath(imagePath);
            var dir = Path.GetDirectoryName(full);
            if (string.IsNullOrEmpty(dir)) return null;
            var stem = Path.Combine(dir, Path.GetFileNameWithoutExtension(full));
            for (var i = 0; i < Suffixes.Length; i++)
            {
                var c = stem + Suffixes[i];
                var fi = new FileInfo(c);
                if (fi.Exists && fi.Length > 0) return fi.FullName;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
        return null;
    }

    public Task<string?> TryGetDepthMapAsync(string ffmpegPath, string imagePath, string workDir, CancellationToken ct)
        => Task.FromResult(ct.IsCancellationRequested ? null : Find(imagePath));
}

/// <summary>🧠 깊이 맵 → 이중 레이어 마스크 소스 체인(<see cref="StillMotionStyle.DepthMaskChain"/>) 조립기.</summary>
public static class DepthMaskChain
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    /// <summary>
    /// 깊이 맵 이미지를 본 캔버스와 같은 기하(🖼 화면 채움 = 피사체 중심 크롭 · 맞춤 = 가운데 배치 + 검은 여백 = 배경)로 놓은 무라벨 회색조 체인.
    /// 해상도는 출력 크기(1배)면 충분하다 — 이후 zoompan 이 1/12 저해상도로 추적한다. 경로는 필터그래프 2단계 이스케이프.
    /// </summary>
    public static string Build(string depthMapPath, int width, int height, bool fill, double focalX, double focalY)
        => Build(depthMapPath, width, height, fill, focalX, focalY, null);

    /// <summary>
    /// <see cref="Build(string, int, int, bool, double, double)"/> + 📐 해상도 정규화 — 깊이 맵과 원본 사진(<paramref name="sourceImagePath"/>)의 헤더를 읽어
    /// 가로세로 비율이 다르면(1% 초과 · 90° 회전 비율은 같은 것으로 본다) 깊이 맵을 먼저 원본 비율로 늘려 사진과 같은 기하로 놓는다(마스크가 피사체에서 어긋나지 않게).
    /// 헤더를 못 읽으면(미지원 형식 · 없음) 정규화 없이 종전 체인과 문자열까지 동일.
    /// </summary>
    public static string Build(string depthMapPath, int width, int height, bool fill, double focalX, double focalY, string? sourceImagePath)
        => Build(depthMapPath, width, height, fill, focalX, focalY, sourceImagePath, portraitScale: 1);

    /// <summary>
    /// <see cref="Build(string, int, int, bool, double, double, string?)"/> + 📐 49차 세로 사진 띠 배율(<paramref name="portraitScale"/>) — 맞춤에서 1 초과면 사진 체인
    /// (<see cref="PhotoStoryComposer.BuildFitChain(int, int, int, bool, double, double, string?, double)"/>)과 같은 배율 · 같은 크롭 조각으로 키우고 잘라 가운데 놓는다(여백 = 검정 = 배경).
    /// 1 · 채움 = 종전 체인과 문자열까지 동일.
    /// </summary>
    public static string Build(string depthMapPath, int width, int height, bool fill, double focalX, double focalY, string? sourceImagePath, double portraitScale)
    {
        ArgumentNullException.ThrowIfNull(depthMapPath);
        int w = Math.Max(16, width & ~1), h = Math.Max(16, height & ~1);
        var ws = w.ToString(Inv);
        var hs = h.ToString(Inv);
        var head = "movie=filename=" + FFmpegVideoStitchService.EscapeFilterPath(depthMapPath) + ",format=gray,";
        if (sourceImagePath is not null && AspectNormalizeSize(depthMapPath, sourceImagePath) is { } norm)
            head += "scale=" + norm.Width.ToString(Inv) + ":" + norm.Height.ToString(Inv) + ":flags=bilinear,setsar=1,";
        if (fill)
            return head + "scale=" + ws + ":" + hs + ":force_original_aspect_ratio=increase:flags=bilinear," + MotionFilterCompiler.CompileFocalCrop(w, h, focalX, focalY) + ",setsar=1";
        if (PhotoStoryComposer.IsPortraitBand(portraitScale))
            return head + "scale=" + ws + ":" + PhotoStoryComposer.PortraitBandHeight(h, portraitScale).ToString(Inv) + ":force_original_aspect_ratio=decrease:force_divisible_by=2:flags=bilinear,"
                 + MotionFilterCompiler.CompilePortraitBandCrop(h, focalY) + ",pad=" + ws + ":" + hs + ":(ow-iw)/2:(oh-ih)/2:color=black,setsar=1";
        return head + "scale=" + ws + ":" + hs + ":force_original_aspect_ratio=decrease:flags=bilinear,pad=" + ws + ":" + hs + ":(ow-iw)/2:(oh-ih)/2:color=black,setsar=1";
    }

    /// <summary>비율 불일치 허용 오차(상대) — 이하이면 같은 비율(정규화 없음).</summary>
    public const double AspectTolerance = 0.01;

    /// <summary>
    /// 깊이 맵을 원본 사진 비율로 늘릴 크기(짝수 · 깊이 맵 가로 유지) — 비율이 같거나(회전 포함) 어느 한쪽 헤더를 못 읽으면 null.
    /// </summary>
    public static (int Width, int Height)? AspectNormalizeSize(string depthMapPath, string sourceImagePath)
    {
        if (!DepthMapInspector.TryInspect(depthMapPath, out var d) || !DepthMapInspector.TryReadSize(sourceImagePath, out var sw, out var sh)) return null;
        return AspectNormalizeSize(d.Width, d.Height, sw, sh);
    }

    /// <summary><see cref="AspectNormalizeSize(string, string)"/> 의 순수 계산.</summary>
    public static (int Width, int Height)? AspectNormalizeSize(int depthWidth, int depthHeight, int sourceWidth, int sourceHeight)
    {
        if (depthWidth <= 0 || depthHeight <= 0 || sourceWidth <= 0 || sourceHeight <= 0) return null;
        double da = (double)depthWidth / depthHeight, sa = (double)sourceWidth / sourceHeight;
        if (Math.Abs(da - sa) / sa <= AspectTolerance || Math.Abs(da - 1 / sa) * sa <= AspectTolerance) return null;   // 같은 비율 · EXIF 90° 회전 비율
        var tw = Math.Max(16, depthWidth & ~1);
        var th = Math.Max(16, (int)Math.Round(tw / sa / 2, MidpointRounding.AwayFromZero) * 2);   // 가장 가까운 짝수
        return (tw, th);
    }
}

/// <summary>🧠 공급자가 깊이 맵을 줬는데 타원 마스크로 대체된 사유.</summary>
public enum DepthMaskFallbackReason
{
    /// <summary>헤더 검사 실패(손상 · APNG · CMYK · 12비트 JPEG · 크기 범위 밖) — ffmpeg 에 넘기지 않음.</summary>
    HeaderRejected = 0,
    /// <summary>실패 기억 — 같은 내용을 ffmpeg 가 이미 디코딩하지 못했다(이 프로세스 또는 컷 캐시 폴더의 영구 표지).</summary>
    KnownBadContent = 1,
    /// <summary>이번 렌더에서 깊이 컷 ffmpeg 실패 → 그 컷만 타원으로 재시도.</summary>
    CutRenderFailed = 2,
}

/// <summary>
/// 🧠 렌더 1회의 깊이 맵 진단 집계(스레드 안전 · 컷 병렬 렌더에서 공유) — 타원 대체 사유별 컷 수 + 📐 비율 보정 컷 수.
/// 납품 요약(<see cref="PhotoStoryDeliveryReport.DepthNoteKo"/>)과 렌더 결과 문구에 사유를 남긴다. 납품 가능 여부에는 영향 없음(영상은 정상).
/// </summary>
public sealed class DepthMaskDiagnostics
{
    private int _header, _knownBad, _cutFailed, _aspect;

    public int HeaderRejected => Volatile.Read(ref _header);
    public int KnownBadContent => Volatile.Read(ref _knownBad);
    public int CutRenderFailed => Volatile.Read(ref _cutFailed);
    /// <summary>깊이 맵을 원본 사진 비율로 늘려 쓴(실제로 깊이 마스크가 실린) 컷 수.</summary>
    public int AspectNormalized => Volatile.Read(ref _aspect);
    /// <summary>타원으로 대체된 컷 수(사유 합계).</summary>
    public int EllipseFallbacks => HeaderRejected + KnownBadContent + CutRenderFailed;

    public void Record(DepthMaskFallbackReason reason)
    {
        switch (reason)
        {
            case DepthMaskFallbackReason.HeaderRejected: Interlocked.Increment(ref _header); break;
            case DepthMaskFallbackReason.KnownBadContent: Interlocked.Increment(ref _knownBad); break;
            case DepthMaskFallbackReason.CutRenderFailed: Interlocked.Increment(ref _cutFailed); break;
        }
    }

    public void RecordAspectNormalized() => Interlocked.Increment(ref _aspect);

    /// <summary>비율 보정한 컷이 결국 타원으로 재시도된 경우 — 보정 집계에서 뺀다(실린 마스크 기준).</summary>
    public void RetractAspectNormalized() => Interlocked.Decrement(ref _aspect);

    /// <summary>사용자 문구 — 대체 · 보정이 없으면 빈 문자열.</summary>
    public string SummaryKo
    {
        get
        {
            int hr = HeaderRejected, kb = KnownBadContent, cf = CutRenderFailed, an = AspectNormalized;
            if (hr + kb + cf == 0 && an <= 0) return "";
            var inv = CultureInfo.InvariantCulture;
            var sb = new System.Text.StringBuilder(96);
            if (hr + kb + cf > 0)
            {
                sb.Append("ℹ 깊이 맵 → 타원 마스크 대체 ").Append((hr + kb + cf).ToString(inv)).Append("컷(");
                var first = true;
                void Part(int count, string label)
                {
                    if (count <= 0) return;
                    if (!first) sb.Append(" · ");
                    sb.Append(label).Append(' ').Append(count.ToString(inv));
                    first = false;
                }
                Part(hr, "헤더 검사 실패");
                Part(kb, "실패 기억");
                Part(cf, "컷 렌더 실패");
                sb.Append(')');
            }
            if (an > 0)
            {
                if (sb.Length > 0) sb.Append(" · ");
                sb.Append("📐 깊이 맵 비율 보정 ").Append(an.ToString(inv)).Append("컷");
            }
            return sb.ToString();
        }
    }
}

/// <summary>깊이 맵 헤더 요약 — 크기 · 형식(png/jpeg) · 채널 수.</summary>
public readonly record struct DepthMapInfo(int Width, int Height, string Format, int Channels);

/// <summary>
/// 🛡 깊이 맵 사전 검사(BCL 헤더 파싱 · 디코딩 없음) — ffmpeg <c>movie=</c> 가 컷 렌더 중에 실패해 렌더 전체가 깨지지 않도록 렌더 전에 거른다.
/// 통과: PNG(회색 · RGB · 팔레트 · 회색+알파 · RGBA · 1~16비트, 정지 영상) · JPEG(8비트 · 1/3채널). 거부: 시그니처 불일치 · 손상 헤더 · APNG(다중 프레임) ·
/// CMYK/YCCK JPEG(4채널 — 반전 위험) · 12비트 JPEG · 한 변 <see cref="MinSide"/> 미만 또는 <see cref="MaxSide"/> 초과. 예외를 던지지 않는다(거부 = false → 타원 폴백).
/// </summary>
public static class DepthMapInspector
{
    public const int MinSide = 8;
    public const int MaxSide = 16384;
    /// <summary>JPEG SOF 탐색 상한(바이트) — EXIF 썸네일이 큰 파일도 SOF 는 보통 이 안에 있다.</summary>
    public const int MaxHeaderScanBytes = 1024 * 1024;

    /// <summary>깊이 맵으로 쓸 수 있으면 true + 헤더 요약.</summary>
    public static bool TryInspect(string? path, out DepthMapInfo info)
    {
        info = default;
        if (!TryReadHeader(path, out var head)) return false;
        if (!TryParse(head, out info)) return false;
        return info.Width >= MinSide && info.Height >= MinSide && info.Width <= MaxSide && info.Height <= MaxSide;
    }

    /// <summary>원본 사진 크기(PNG · JPEG 헤더) — 다른 형식 · 실패 = false(정규화 생략).</summary>
    public static bool TryReadSize(string? path, out int width, out int height)
    {
        width = height = 0;
        if (!TryReadHeader(path, out var head) || !TryParse(head, out var info, strict: false)) return false;
        (width, height) = (info.Width, info.Height);
        return width > 0 && height > 0;
    }

    private static bool TryReadHeader(string? path, out ReadOnlyMemory<byte> head)
    {
        head = default;
        if (string.IsNullOrWhiteSpace(path)) return false;
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.SequentialScan);
            var buf = new byte[(int)Math.Min(fs.Length, MaxHeaderScanBytes)];
            var read = 0;
            while (read < buf.Length)
            {
                var r = fs.Read(buf, read, buf.Length - read);
                if (r <= 0) break;
                read += r;
            }
            head = buf.AsMemory(0, read);
            return read >= 8;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException) { return false; }
    }

    /// <summary>헤더 바이트 파싱(테스트 노출) — <paramref name="strict"/> = 깊이 맵 규칙(APNG · CMYK · 12비트 거부).</summary>
    public static bool TryParse(ReadOnlyMemory<byte> data, out DepthMapInfo info, bool strict = true)
    {
        info = default;
        var b = data.Span;
        if (b.Length >= 33 && b[0] == 0x89 && b[1] == (byte)'P' && b[2] == (byte)'N' && b[3] == (byte)'G' && b[4] == 0x0D && b[5] == 0x0A && b[6] == 0x1A && b[7] == 0x0A)
            return TryParsePng(b, strict, out info);
        if (b.Length >= 4 && b[0] == 0xFF && b[1] == 0xD8)
            return TryParseJpeg(b, strict, out info);
        return false;
    }

    private static int BE32(ReadOnlySpan<byte> b, int o) => (b[o] << 24) | (b[o + 1] << 16) | (b[o + 2] << 8) | b[o + 3];
    private static int BE16(ReadOnlySpan<byte> b, int o) => (b[o] << 8) | b[o + 1];

    private static bool TryParsePng(ReadOnlySpan<byte> b, bool strict, out DepthMapInfo info)
    {
        info = default;
        if (BE32(b, 8) != 13 || b[12] != (byte)'I' || b[13] != (byte)'H' || b[14] != (byte)'D' || b[15] != (byte)'R') return false;
        int w = BE32(b, 16), h = BE32(b, 20), depth = b[24], color = b[25];
        var channels = color switch { 0 => 1, 2 => 3, 3 => 1, 4 => 2, 6 => 4, _ => 0 };
        if (w <= 0 || h <= 0 || channels == 0) return false;
        var depthOk = color switch
        {
            0 => depth is 1 or 2 or 4 or 8 or 16,
            3 => depth is 1 or 2 or 4 or 8,
            _ => depth is 8 or 16,
        };
        if (!depthOk) return false;
        if (strict)
        {
            // APNG(acTL 이 IDAT 앞) = 다중 프레임 → zoompan 이 프레임 수를 틀리게 낸다
            var o = 33;
            while (o + 8 <= b.Length)
            {
                var len = BE32(b, o);
                if (len < 0) return false;
                if (b[o + 4] == (byte)'a' && b[o + 5] == (byte)'c' && b[o + 6] == (byte)'T' && b[o + 7] == (byte)'L') return false;
                if (b[o + 4] == (byte)'I' && b[o + 5] == (byte)'D' && b[o + 6] == (byte)'A' && b[o + 7] == (byte)'T') break;
                var next = (long)o + 12 + len;
                if (next > int.MaxValue) break;
                o = (int)next;
            }
        }
        info = new DepthMapInfo(w, h, "png", channels);
        return true;
    }

    private static bool TryParseJpeg(ReadOnlySpan<byte> b, bool strict, out DepthMapInfo info)
    {
        info = default;
        var o = 2;
        while (o + 4 <= b.Length)
        {
            if (b[o] != 0xFF) return false;
            var m = b[o + 1];
            if (m == 0xFF) { o++; continue; }   // 채움 바이트
            if (m is 0xD8 or 0x01 || (m >= 0xD0 && m <= 0xD7)) { o += 2; continue; }   // 길이 없는 마커
            if (m == 0xD9 || m == 0xDA) return false;   // SOF 전에 EOI/SOS = 손상
            var len = BE16(b, o + 2);
            if (len < 2) return false;
            var isSof = m is >= 0xC0 and <= 0xCF && m is not (0xC4 or 0xC8 or 0xCC);
            if (isSof)
            {
                if (o + 10 > b.Length) return false;
                int precision = b[o + 4], h = BE16(b, o + 5), w = BE16(b, o + 7), nc = b[o + 9];
                if (w <= 0 || h <= 0 || nc is not (1 or 3 or 4)) return false;
                if (strict && (precision != 8 || nc == 4)) return false;
                info = new DepthMapInfo(w, h, "jpeg", nc);
                return true;
            }
            o += 2 + len;
        }
        return false;
    }
}
