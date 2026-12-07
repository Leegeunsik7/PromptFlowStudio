using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace PromptFlowStudio.Services.Wan;

/// <summary>
/// [PromptFlowStudio] ⚡ 초경량 터보 모드(8GB VRAM 최적화) 프로파일 — 잠재 공간이 전용 VRAM 을 넘어 공유 메모리(시스템 RAM)로 넘치지 않는 상한.
///   ▸ 해상도 상한 <c>768×432</c>(16:9 · 세로는 <c>432×768</c>) · <c>8-step</c> · <c>65프레임</c>(4n+1 · 16fps ≈ 4초).
///   ▸ Wan 2.2 잠재 격자는 32px 배수라 추론은 상한 안쪽의 32배수(<c>736×416</c>)에서 돌고, 후처리 1패스가 <c>768×432 · 24fps</c> 로 맞춘다(<c>comfy_wan_cli --turbo</c>).
///   ▸ 후처리(16→24fps 보간 + 해상도 정렬 + 합본 표준 타임스케일 24000)는 1회 인코딩 — 기본 <c>--encoder cpu</c>(4초 컷은 libx264 가 NVENC 세션 초기화보다 빠름 · 실측 0.16초 대 1.03초).
///     <c>--encoder nvenc</c> 를 주면 CLI 가 GPU 로 먼저 시도하고 실패 시 libx264 로 폴백한다.
///   ▸ 터보 플래그는 스크립트가 지원할 때만 덧붙인다(구버전 CLI 는 모르는 인자로 실패하므로 <see cref="CliSupportsTurbo"/> 로 확인).
/// </summary>
public static class LowVramTurboProfile
{
    public const int MaxWidth = 768, MaxHeight = 432, Steps = 8, Frames = 65, RenderFps = 16, OutputFps = 24;
    /// <summary>Wan 2.2 잠재 격자 정렬 단위(px).</summary>
    public const int LatentAlign = 32;
    public const string TurboFlag = "--turbo", EncoderFlag = "--encoder", EncoderNvenc = "nvenc", EncoderCpu = "cpu";
    private const string WanCliMarker = "comfy_wan_cli";

    /// <summary>터보 클립 길이(초) — 65프레임 ÷ 16fps.</summary>
    public static double ClipSeconds => Frames / (double)RenderFps;

    /// <summary>
    /// 요청 해상도(<c>1280*720</c> · <c>720x1280</c>)를 터보 상한으로 내린 값 — 가로형 <c>768*432</c> · 세로형 <c>432*768</c> · 정사각 <c>432*432</c>.
    /// 이미 상한 이내면 짝수로만 정렬해 그대로 둔다. 해석 불가는 가로형 상한.
    /// </summary>
    public static string ClampSize(string? size)
    {
        if (!TryParseSize(size, out var w, out var h)) return Format(MaxWidth, MaxHeight);
        int capW = MaxWidth, capH = MaxHeight;
        if (h > w) (capW, capH) = (MaxHeight, MaxWidth);
        else if (h == w) capW = capH = MaxHeight;
        if (w <= capW && h <= capH) return Format(w & ~1, h & ~1);
        return Format(capW, capH);
    }

    /// <summary>
    /// 추론 격자 — 상한 이내에서 32px 배수로 내림(가로형 <c>736×416</c>: 16:9 에 가장 가까운 32배수 쌍). 후처리가 <see cref="ClampSize"/> 크기로 맞춘다.
    /// </summary>
    public static (int Width, int Height) LatentSize(string? size)
    {
        _ = TryParseSize(ClampSize(size), out var w, out var h);
        if (w == MaxWidth && h == MaxHeight) return (736, 416);
        if (w == MaxHeight && h == MaxWidth) return (416, 736);
        return (Math.Max(256, w / LatentAlign * LatentAlign), Math.Max(256, h / LatentAlign * LatentAlign));
    }

    public static bool TryParseSize(string? size, out int width, out int height)
    {
        width = height = 0;
        if (string.IsNullOrWhiteSpace(size)) return false;
        var s = size.AsSpan().Trim();
        var sep = s.IndexOfAny('*', 'x', 'X');
        return sep > 0
            && int.TryParse(s[..sep].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out width)
            && int.TryParse(s[(sep + 1)..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out height)
            && width > 0 && height > 0;
    }

    private static string Format(int w, int h) => w.ToString(CultureInfo.InvariantCulture) + "*" + h.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// 터보 결선 — Wan 래퍼(<c>comfy_wan_cli</c>)이고 스크립트가 터보를 지원하면 <c>--turbo</c>(+ <c>--encoder nvenc|cpu</c>)를 덧붙인다.
    /// 터보 OFF · 타 CLI · 이미 지정됨 · 미지원 스크립트는 원본 유지.
    /// </summary>
    public static IReadOnlyList<string> BuildTemplate(IReadOnlyList<string> template, string? exe, bool turboOn, bool nvenc, bool cliSupportsTurbo)
    {
        ArgumentNullException.ThrowIfNull(template);
        if (!turboOn || !cliSupportsTurbo) return template;
        bool isWan = exe is not null && exe.Contains(WanCliMarker, StringComparison.OrdinalIgnoreCase), hasEncoder = false;
        for (var i = 0; i < template.Count; i++)
        {
            var t = template[i];
            if (string.Equals(t, TurboFlag, StringComparison.Ordinal)) return template;
            if (string.Equals(t, EncoderFlag, StringComparison.Ordinal) || t.StartsWith(EncoderFlag + "=", StringComparison.Ordinal)) hasEncoder = true;
            if (t.Contains(WanCliMarker, StringComparison.OrdinalIgnoreCase)) isWan = true;
        }
        if (!isWan) return template;
        var o = new List<string>(template.Count + 3);
        o.AddRange(template);
        o.Add(TurboFlag);
        if (!hasEncoder) { o.Add(EncoderFlag); o.Add(nvenc ? EncoderNvenc : EncoderCpu); }
        return o;
    }

    /// <summary>Exe/Args 에서 Wan 래퍼 스크립트 경로(<c>…comfy_wan_cli….py</c>)를 찾는다. 없으면 null.</summary>
    public static string? FindCliScript(IReadOnlyList<string> template, string? exe)
    {
        if (exe is not null && exe.Contains(WanCliMarker, StringComparison.OrdinalIgnoreCase) && exe.EndsWith(".py", StringComparison.OrdinalIgnoreCase)) return exe;
        for (var i = 0; i < template.Count; i++)
            if (template[i].Contains(WanCliMarker, StringComparison.OrdinalIgnoreCase) && template[i].EndsWith(".py", StringComparison.OrdinalIgnoreCase)) return template[i];
        return null;
    }

    private static readonly object s_gate = new();
    private static string? s_checkedPath;
    private static long s_checkedTicks;
    private static bool s_checkedResult;

    /// <summary>
    /// 스크립트가 <c>--turbo</c> 를 아는지 — 파일 본문에 인자 정의(<c>"--turbo"</c>)가 있는지 확인(경로 + 수정 시각으로 캐싱 · 파일 없음/읽기 실패 = false).
    /// </summary>
    public static bool CliSupportsTurbo(string? scriptPath)
    {
        if (string.IsNullOrWhiteSpace(scriptPath)) return false;
        try
        {
            var fi = new FileInfo(scriptPath);
            if (!fi.Exists) return false;
            var ticks = fi.LastWriteTimeUtc.Ticks;
            lock (s_gate)
            {
                if (string.Equals(s_checkedPath, fi.FullName, StringComparison.OrdinalIgnoreCase) && s_checkedTicks == ticks) return s_checkedResult;
            }
            var ok = File.ReadAllText(fi.FullName).Contains("\"" + TurboFlag + "\"", StringComparison.Ordinal);
            lock (s_gate) { s_checkedPath = fi.FullName; s_checkedTicks = ticks; s_checkedResult = ok; }
            return ok;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return false; }
    }
}
