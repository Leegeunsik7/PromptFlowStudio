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
    public static SidecarDepthMapProvider Instance { get; } = new();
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
        => Task.FromResult(ct.IsCancellationRequested ? null : FindSidecar(imagePath));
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
    {
        ArgumentNullException.ThrowIfNull(depthMapPath);
        int w = Math.Max(16, width & ~1), h = Math.Max(16, height & ~1);
        var ws = w.ToString(Inv);
        var hs = h.ToString(Inv);
        var head = "movie=filename=" + FFmpegVideoStitchService.EscapeFilterPath(depthMapPath) + ",format=gray,";
        return fill
            ? head + "scale=" + ws + ":" + hs + ":force_original_aspect_ratio=increase:flags=bilinear," + MotionFilterCompiler.CompileFocalCrop(w, h, focalX, focalY) + ",setsar=1"
            : head + "scale=" + ws + ":" + hs + ":force_original_aspect_ratio=decrease:flags=bilinear,pad=" + ws + ":" + hs + ":(ow-iw)/2:(oh-ih)/2:color=black,setsar=1";
    }
}
