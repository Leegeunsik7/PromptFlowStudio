using System.Globalization;
using System.Text;

namespace PromptFlowStudio.Services.Render;

/// <summary>
/// 🏁 브랜드 엔딩 아웃트로 카드 설정 — 로고 이미지(선택) 중앙 · 하단 기업명/슬로건(선택). 셋 다 비면 사용 불가.
/// </summary>
public sealed record BrandOutro(string? LogoPath, string? Company, string? Slogan)
{
    /// <summary>아웃트로 길이(초).</summary>
    public const double DurationSec = 1.5;
    /// <summary>페이드 인/아웃 길이(초).</summary>
    public const double FadeSec = 0.35;
    /// <summary>카드 배경 — 다크 네이비.</summary>
    public const string BackgroundColor = "0x0B1A33";
    /// <summary>문구 최대 길이(자) — 1줄 카드.</summary>
    public const int MaxTextLength = 60;

    /// <summary>로고가 실제 존재하거나 문구가 하나라도 있으면 합성 가능.</summary>
    public bool IsUsable(Func<string, bool> fileExists)
    {
        ArgumentNullException.ThrowIfNull(fileExists);
        return HasLogo(fileExists) || CleanText(Company) is not null || CleanText(Slogan) is not null;
    }

    public bool HasLogo(Func<string, bool> fileExists)
    {
        if (string.IsNullOrWhiteSpace(LogoPath)) return false;
        try { return fileExists(LogoPath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
    }

    /// <summary>로고 자동 탐색 상위 폴더 단계 수 — 실행 폴더(bin\Release\net8.0-windows) → 프로젝트 → 레포 루트까지.</summary>
    public const int LogoSearchLevels = 5;

    /// <summary>
    /// 🔎 로고 자동 탐색 — <paramref name="startDir"/> 부터 상위 <see cref="LogoSearchLevels"/>단계까지 <c>logo*.png</c> 첫 파일(이름 서수 정렬).
    /// 없거나 접근 불가면 null(예외 미전파).
    /// </summary>
    public static string? FindDefaultLogo(string? startDir, Func<string, IEnumerable<string>>? enumerate = null)
    {
        if (string.IsNullOrWhiteSpace(startDir)) return null;
        enumerate ??= static d => Directory.Exists(d) ? Directory.EnumerateFiles(d, "logo*.png", SearchOption.TopDirectoryOnly) : [];
        DirectoryInfo? dir;
        try { dir = new DirectoryInfo(startDir); }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException) { return null; }
        for (var level = 0; dir is not null && level <= LogoSearchLevels; level++, dir = dir.Parent)
        {
            try
            {
                string? best = null;
                foreach (var f in enumerate(dir.FullName))
                {
                    if (!f.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) continue;
                    if (best is null || string.CompareOrdinal(Path.GetFileName(f), Path.GetFileName(best)) < 0) best = f;
                }
                if (best is not null) return best;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
        }
        return null;
    }

    /// <summary>문구 정리 — 개행·제어문자 제거 · 최대 <see cref="MaxTextLength"/>자 · 공백뿐이면 null.</summary>
    public static string? CleanText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var sb = new StringBuilder(text.Length);
        foreach (var ch in text) if (!char.IsControl(ch)) sb.Append(ch);
        var s = sb.ToString().Trim();
        if (s.Length == 0) return null;
        return s.Length > MaxTextLength ? s[..MaxTextLength] : s;
    }
}

public sealed partial class FFmpegVideoStitchService
{
    /// <summary>아웃트로 합성 임시 산출물 접미사.</summary>
    public const string OutroTempSuffix = ".outro.mp4";

    /// <summary>🏁 브랜드 아웃트로 공급자(DI: EngineConfigService.BrandOutro) — null 반환 = 아웃트로 OFF.</summary>
    public Func<BrandOutro?>? BrandOutroProvider { get; init; }

    /// <summary>아웃트로 문구용 폰트 경로(테스트 주입) — 기본 한글 Bold 폰트.</summary>
    public Func<string?>? OutroFontResolver { get; init; }

    private BrandOutro? SafeBrandOutro()
    {
        try
        {
            var o = BrandOutroProvider?.Invoke();
            return o is not null && o.IsUsable(File.Exists) ? o : null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { Program.Log("Stitch.BrandOutro", ex); return null; }
    }

    /// <summary>
    /// 🏁 아웃트로 합성 인자 — 본편(입력 0) 뒤에 1.5초 다크 네이비 카드(로고 중앙 · 기업명/슬로건 하단 · 페이드 인/아웃)를 concat 재인코딩.
    /// 오디오가 있으면 카드 구간은 무음(anullsrc)으로 이어 붙임. 문구는 <c>textfile</c>(UTF-8)로 전달해 필터 이스케이프 문제를 피한다.
    /// </summary>
    public static string[] BuildBrandOutroArgs(string videoPath, string? logoPath, int width, int height, double fps, bool hasAudio,
                                               string? fontPath, string? companyTextFile, string? sloganTextFile, string outputPath)
    {
        ArgumentNullException.ThrowIfNull(videoPath);
        ArgumentNullException.ThrowIfNull(outputPath);
        var w = width > 0 ? width : FallbackWidth;
        var h = height > 0 ? height : FallbackHeight;
        var r = fps > 0 && fps <= MaxNormalizeFps ? fps : DefaultNormalizeFps;
        var inv = CultureInfo.InvariantCulture;
        var dur = BrandOutro.DurationSec.ToString("0.###", inv);
        var fadeOutAt = (BrandOutro.DurationSec - BrandOutro.FadeSec).ToString("0.###", inv);
        var fade = BrandOutro.FadeSec.ToString("0.###", inv);

        var args = new List<string>(48) { "-y", "-hide_banner", "-loglevel", "error", "-i", videoPath };
        var next = 1;
        var logoIdx = -1;
        if (!string.IsNullOrWhiteSpace(logoPath))
        {
            args.AddRange(["-loop", "1", "-t", dur, "-i", logoPath]);
            logoIdx = next++;
        }
        var silenceIdx = -1;
        if (hasAudio)
        {
            args.AddRange(["-f", "lavfi", "-t", dur, "-i", "anullsrc=r=48000:cl=stereo"]);
            silenceIdx = next;
        }

        var f = new StringBuilder(640);
        f.Append("color=c=").Append(BrandOutro.BackgroundColor).Append(":s=").Append(w.ToString(inv)).Append('x').Append(h.ToString(inv))
         .Append(":r=").Append(r.ToString("0.###", inv)).Append(":d=").Append(dur).Append(",format=yuv420p[ob];");
        var cur = "ob";
        if (logoIdx > 0)
        {
            f.Append('[').Append(logoIdx.ToString(inv)).Append(":v]scale=w=").Append((w * 2 / 5).ToString(inv)).Append(":h=").Append((h * 2 / 5).ToString(inv))
             .Append(":force_original_aspect_ratio=decrease,format=rgba[lg];");
            f.Append("[ob][lg]overlay=x=(W-w)/2:y=(H-h)/2-").Append((h * 8 / 100).ToString(inv)).Append(":eof_action=pass[o1];");
            cur = "o1";
        }
        var hasFont = !string.IsNullOrWhiteSpace(fontPath);
        if (hasFont && !string.IsNullOrWhiteSpace(companyTextFile))
        {
            f.Append('[').Append(cur).Append("]drawtext=fontfile=").Append(EscapeFilterPath(fontPath!)).Append(":textfile=").Append(EscapeFilterPath(companyTextFile))
             .Append(":fontcolor=white:fontsize=").Append((h / 14).ToString(inv)).Append(":x=(w-text_w)/2:y=").Append((h * 70 / 100).ToString(inv)).Append("[o2];");
            cur = "o2";
        }
        if (hasFont && !string.IsNullOrWhiteSpace(sloganTextFile))
        {
            f.Append('[').Append(cur).Append("]drawtext=fontfile=").Append(EscapeFilterPath(fontPath!)).Append(":textfile=").Append(EscapeFilterPath(sloganTextFile))
             .Append(":fontcolor=0xC8D2E6:fontsize=").Append((h / 26).ToString(inv)).Append(":x=(w-text_w)/2:y=").Append((h * 80 / 100).ToString(inv)).Append("[o3];");
            cur = "o3";
        }
        f.Append('[').Append(cur).Append("]fade=t=in:st=0:d=").Append(fade).Append(",fade=t=out:st=").Append(fadeOutAt).Append(":d=").Append(fade)
         .Append(",setsar=1[ov];");
        f.Append("[0:v]setsar=1,format=yuv420p[mv];");
        if (hasAudio)
        {
            f.Append("[0:a]aresample=48000,aformat=sample_fmts=fltp:channel_layouts=stereo[ma];");
            f.Append('[').Append(silenceIdx.ToString(inv)).Append(":a]aformat=sample_fmts=fltp:channel_layouts=stereo[oa];");
            f.Append("[mv][ma][ov][oa]concat=n=2:v=1:a=1[v][a]");
        }
        else f.Append("[mv][ov]concat=n=2:v=1:a=0[v]");

        args.Add("-filter_complex"); args.Add(f.ToString());
        args.AddRange(["-map", "[v]"]);
        if (hasAudio) args.AddRange(["-map", "[a]", "-c:a", "aac", "-b:a", "192k"]);
        args.AddRange(["-c:v", "libx264", "-preset", "fast", "-crf", "18", "-pix_fmt", "yuv420p", "-movflags", "+faststart", outputPath]);
        return args.ToArray();
    }

    /// <summary>아웃트로 덧붙임 → 합본 자리 교체. 실패·취소 시 임시 파일 정리 · 원본 유지.</summary>
    private async Task<bool> AppendBrandOutroAsync(string videoPath, BrandOutro outro, bool knownAudio, CancellationToken ct)
    {
        var ffmpeg = SafeResolve();
        if (ffmpeg is null) return false;
        var full = Path.GetFullPath(videoPath);
        var tmp = full + OutroTempSuffix;
        var companyFile = full + ".outro1.txt";
        var sloganFile = full + ".outro2.txt";
        try
        {
            var probe = await SafeProbeAsync(ffmpeg, full, ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested) return false;
            var hasAudio = knownAudio || probe?.HasAudio == true;
            string? font;
            try { font = (OutroFontResolver ?? (static () => PromptFlowStudio.Services.Media.FontResolver.FindKoreanFont(bold: true)))(); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { Program.Log("Stitch.OutroFont", ex); font = null; }
            var company = BrandOutro.CleanText(outro.Company);
            var slogan = BrandOutro.CleanText(outro.Slogan);
            if (company is not null) File.WriteAllText(companyFile, company, new UTF8Encoding(false));
            if (slogan is not null) File.WriteAllText(sloganFile, slogan, new UTF8Encoding(false));
            var args = BuildBrandOutroArgs(full, outro.HasLogo(File.Exists) ? Path.GetFullPath(outro.LogoPath!) : null,
                probe?.Width ?? 0, probe?.Height ?? 0, probe?.Fps ?? 0, hasAudio, font,
                company is null ? null : companyFile, slogan is null ? null : sloganFile, tmp);
            var ran = await _run(ffmpeg, args, ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested || !ran || !File.Exists(tmp) || new FileInfo(tmp).Length == 0) return false;
            File.Move(tmp, full, overwrite: true);
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return false; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Program.Log("Stitch.BrandOutro", ex);
            return false;
        }
        finally
        {
            TryDelete(tmp);   // 🧯 실패/취소 시 부분 .outro.mp4 잔존 방지
            TryDelete(companyFile);
            TryDelete(sloganFile);
        }
    }
}
