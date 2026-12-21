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

    /// <summary>로고 이미지 최대 크기(바이트) — 초과는 손상/오지정으로 보고 사전 차단.</summary>
    public const long MaxLogoBytes = 32L * 1024 * 1024;
    /// <summary>로고 PNG 가로·세로 상한(px).</summary>
    public const int MaxLogoDimension = 16384;
    /// <summary>헤더 검사에 읽는 앞부분 길이(PNG 시그니처 8 + IHDR 청크 25).</summary>
    public const int LogoHeadBytes = 33;
    /// <summary>헤더 검사에 읽는 끝부분 길이(PNG IEND 청크 12).</summary>
    public const int LogoTailBytes = 12;

    /// <summary>
    /// 🧯 로고 이미지 경량 검사(디코드 없음) — 앞 33바이트 · 끝 12바이트만 읽는다. 손상 로고는 ffmpeg <c>-loop 1</c> 입력이 끝나지 않아
    /// 아웃트로 합성이 멈추므로(17차 실측: 텍스트·시그니처만·잘린 PNG 전부 무한 대기) 합성 전에 차단한다. 읽기 실패 = 무효.
    /// </summary>
    public static bool IsLogoFileValid(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.None);
            var length = fs.Length;
            if (length < LogoHeadBytes || length > MaxLogoBytes) return false;
            Span<byte> head = stackalloc byte[LogoHeadBytes];
            Span<byte> tail = stackalloc byte[LogoTailBytes];
            fs.ReadExactly(head);
            fs.Seek(length - LogoTailBytes, SeekOrigin.Begin);
            fs.ReadExactly(tail);
            return IsLogoHeaderValid(head, tail, length);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            return false;
        }
    }

    /// <summary>
    /// 로고 헤더 판정(순수 함수) — PNG: 시그니처 + IHDR(길이 13 · 0 &lt; 가로·세로 ≤ <see cref="MaxLogoDimension"/> · 비트 깊이/색 형식 유효) + 끝 IEND.
    /// JPEG: SOI(FF D8 FF) + 끝 12바이트 안 EOI(FF D9). WEBP: RIFF…WEBP + 선언 크기 ≤ 파일. GIF: GIF87a/89a + 끝 0x3B. BMP: BM + 선언 크기 ≤ 파일.
    /// </summary>
    public static bool IsLogoHeaderValid(ReadOnlySpan<byte> head, ReadOnlySpan<byte> tail, long length)
    {
        if (head.Length < LogoHeadBytes || tail.Length < LogoTailBytes || length < LogoHeadBytes || length > MaxLogoBytes) return false;
        ReadOnlySpan<byte> pngSig = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        if (head.StartsWith(pngSig))
        {
            ReadOnlySpan<byte> ihdr = [0x00, 0x00, 0x00, 0x0D, (byte)'I', (byte)'H', (byte)'D', (byte)'R'];
            if (!head.Slice(8, 8).SequenceEqual(ihdr)) return false;
            var w = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(head.Slice(16, 4));
            var h = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(head.Slice(20, 4));
            if (w == 0 || h == 0 || w > MaxLogoDimension || h > MaxLogoDimension) return false;
            var depth = head[24];
            var color = head[25];
            if (depth is not (1 or 2 or 4 or 8 or 16) || color is not (0 or 2 or 3 or 4 or 6)) return false;
            ReadOnlySpan<byte> iend = [0x00, 0x00, 0x00, 0x00, (byte)'I', (byte)'E', (byte)'N', (byte)'D', 0xAE, 0x42, 0x60, 0x82];
            return tail[^LogoTailBytes..].SequenceEqual(iend);
        }
        if (head[0] == 0xFF && head[1] == 0xD8 && head[2] == 0xFF)
        {
            ReadOnlySpan<byte> eoi = [0xFF, 0xD9];
            return tail.IndexOf(eoi) >= 0;
        }
        if (head.StartsWith("RIFF"u8) && head.Slice(8, 4).SequenceEqual("WEBP"u8))
        {
            var riff = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(head.Slice(4, 4));
            return riff >= 4 && riff + 8L <= length;
        }
        if (head.StartsWith("GIF87a"u8) || head.StartsWith("GIF89a"u8))
            return tail[^1] == 0x3B;
        if (head[0] == (byte)'B' && head[1] == (byte)'M')
        {
            var size = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(head.Slice(2, 4));
            return size > LogoHeadBytes && size <= length;
        }
        return false;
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

/// <summary>🏁 아웃트로 덧붙임 결과 — Appended 외에는 본편 유지 · 아웃트로 누락(납품 불가).</summary>
public enum BrandOutroOutcome
{
    Appended = 0,
    /// <summary>ffmpeg 실패 · 산출물 없음 · 입출력 오류.</summary>
    Failed = 1,
    /// <summary>로고 이미지 헤더 검사 실패 — ffmpeg 미실행(사전 차단).</summary>
    LogoInvalid = 2,
    /// <summary>합성 시간 초과 — ffmpeg 프로세스 종료 · 임시 산출물 정리.</summary>
    TimedOut = 3,
    /// <summary>사용자 취소.</summary>
    Canceled = 4,
}

public sealed partial class FFmpegVideoStitchService
{
    /// <summary>아웃트로 합성 임시 산출물 접미사.</summary>
    public const string OutroTempSuffix = ".outro.mp4";

    /// <summary>아웃트로 합성 기본 타임아웃 고정분(초) — 프로브·폰트·카드 준비 + 짧은 본편 재인코딩 여유.</summary>
    public const double OutroTimeoutBaseSec = 120;
    /// <summary>아웃트로 합성 기본 타임아웃 본편 1초당 가산(초) — 본편 전체를 libx264 fast 로 재인코딩하므로 저사양(실시간 이하)도 넉넉히 덮는다.</summary>
    public const double OutroTimeoutPerMainSec = 8;
    /// <summary>아웃트로 합성 기본 타임아웃 상한(초) — 2시간.</summary>
    public const double OutroTimeoutMaxSec = 7200;

    /// <summary>⏱ 아웃트로 합성 타임아웃(테스트/설정 주입) — null = <see cref="DefaultOutroTimeout"/>(본편 길이 비례). 0 이하 = 타임아웃 없음(종전 동작).</summary>
    public TimeSpan? OutroTimeout { get; init; }

    /// <summary>기본 타임아웃 = 120초 + 본편 초 × 8(상한 2시간 · 길이 불명은 고정분만).</summary>
    public static TimeSpan DefaultOutroTimeout(double mainDurationSec)
    {
        var main = mainDurationSec > 0 && double.IsFinite(mainDurationSec) ? mainDurationSec : 0;
        return TimeSpan.FromSeconds(Math.Min(OutroTimeoutMaxSec, OutroTimeoutBaseSec + main * OutroTimeoutPerMainSec));
    }

    /// <summary>아웃트로 결과 → 합본 메시지 조각(성공 문구는 BGM 연장 여부에 따름).</summary>
    public static string OutroMessageOf(BrandOutroOutcome outcome, bool bgmMixed, TimeSpan timeout) => outcome switch
    {
        BrandOutroOutcome.Appended => bgmMixed ? " · 🏁 브랜드 아웃트로 1.5초(BGM 연장·페이드아웃)" : " · 🏁 브랜드 아웃트로 1.5초",
        BrandOutroOutcome.LogoInvalid => " · 브랜드 아웃트로 생략(로고 이미지 손상 — 합성 사전 차단)",
        BrandOutroOutcome.TimedOut => " · 브랜드 아웃트로 생략(합성 시간 초과 " + Math.Ceiling(timeout.TotalSeconds).ToString(CultureInfo.InvariantCulture) + "초)",
        _ => " · 브랜드 아웃트로 생략(ffmpeg 합성 실패)",
    };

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

    /// <summary>
    /// 아웃트로 덧붙임 → 합본 자리 교체. 로고는 헤더 검사로 사전 차단, ffmpeg 는 취소 토큰과 연동된 타임아웃(<paramref name="timeout"/>) 아래 실행.
    /// 실패·시간 초과·취소 시 임시 파일 정리 · 원본(본편) 유지.
    /// </summary>
    private async Task<BrandOutroOutcome> AppendBrandOutroAsync(string videoPath, BrandOutro outro, bool knownAudio, TimeSpan timeout, CancellationToken ct)
    {
        var ffmpeg = SafeResolve();
        if (ffmpeg is null) return BrandOutroOutcome.Failed;
        var hasLogo = outro.HasLogo(File.Exists);
        if (hasLogo && !BrandOutro.IsLogoFileValid(outro.LogoPath))
        {
            Program.Log("Stitch.BrandOutro", new InvalidDataException("로고 이미지 헤더 검사 실패 — 아웃트로 합성 사전 차단: " + Path.GetFileName(outro.LogoPath)));
            return BrandOutroOutcome.LogoInvalid;
        }
        var full = Path.GetFullPath(videoPath);
        var tmp = full + OutroTempSuffix;
        var companyFile = full + ".outro1.txt";
        var sloganFile = full + ".outro2.txt";
        using var guard = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (timeout > TimeSpan.Zero) guard.CancelAfter(timeout);
        var gt = guard.Token;
        try
        {
            var probe = await SafeProbeAsync(ffmpeg, full, gt).ConfigureAwait(false);
            if (gt.IsCancellationRequested) return OutcomeOfCancel(ct);
            var hasAudio = knownAudio || probe?.HasAudio == true;
            string? font;
            try { font = (OutroFontResolver ?? (static () => PromptFlowStudio.Services.Media.FontResolver.FindKoreanFont(bold: true)))(); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { Program.Log("Stitch.OutroFont", ex); font = null; }
            var company = BrandOutro.CleanText(outro.Company);
            var slogan = BrandOutro.CleanText(outro.Slogan);
            if (company is not null) File.WriteAllText(companyFile, company, new UTF8Encoding(false));
            if (slogan is not null) File.WriteAllText(sloganFile, slogan, new UTF8Encoding(false));
            var args = BuildBrandOutroArgs(full, hasLogo ? Path.GetFullPath(outro.LogoPath!) : null,
                probe?.Width ?? 0, probe?.Height ?? 0, probe?.Fps ?? 0, hasAudio, font,
                company is null ? null : companyFile, slogan is null ? null : sloganFile, tmp);
            var ran = await _run(ffmpeg, args, gt).ConfigureAwait(false);
            if (gt.IsCancellationRequested)
            {
                var o = OutcomeOfCancel(ct);
                if (o == BrandOutroOutcome.TimedOut) Program.Log("Stitch.BrandOutro", new TimeoutException("아웃트로 합성 시간 초과(" + timeout.TotalSeconds.ToString("0.#", CultureInfo.InvariantCulture) + "초) — ffmpeg 종료 · 본편 유지"));
                return o;
            }
            if (!ran || !File.Exists(tmp) || new FileInfo(tmp).Length == 0) return BrandOutroOutcome.Failed;
            File.Move(tmp, full, overwrite: true);
            return BrandOutroOutcome.Appended;
        }
        catch (OperationCanceledException) when (gt.IsCancellationRequested) { return OutcomeOfCancel(ct); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Program.Log("Stitch.BrandOutro", ex);
            return BrandOutroOutcome.Failed;
        }
        finally
        {
            TryDelete(tmp);   // 🧯 실패/시간 초과/취소 시 부분 .outro.mp4 잔존 방지
            for (var i = 0; i < 20 && File.Exists(tmp); i++)   // 강제 종료 직후 핸들 해제 지연 대비(최대 2초)
            {
                await Task.Delay(100, CancellationToken.None).ConfigureAwait(false);
                TryDelete(tmp);
            }
            TryDelete(companyFile);
            TryDelete(sloganFile);
        }
    }

    private static BrandOutroOutcome OutcomeOfCancel(CancellationToken user)
        => user.IsCancellationRequested ? BrandOutroOutcome.Canceled : BrandOutroOutcome.TimedOut;
}
