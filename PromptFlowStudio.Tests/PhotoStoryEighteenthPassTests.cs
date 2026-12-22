using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading.Tasks;
using PromptFlowStudio.Services.Engines;
using PromptFlowStudio.Services.Render;
using PromptFlowStudio.Services.VisualPolish;
using Xunit;

namespace PromptFlowStudio.Tests;

/// <summary>
/// 📸 포토 스토리 18차 — 🧯 헤더는 정상이고 IDAT 만 손상된 로고 PNG 를 ffmpeg 실행 전에 차단(청크 CRC · zlib 해제 길이 · 행 필터).
/// 17차까지는 이 경우 아웃트로 타임아웃(24초 본편 기준 312초)까지 대기했다. 타임아웃 기본값은 실측 근거로 60초 + 본편 초×3(상한 1시간).
/// </summary>
public sealed class PhotoStoryEighteenthPassTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pfs_photostory_18th_" + Guid.NewGuid().ToString("N"));

    public PhotoStoryEighteenthPassTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static readonly byte[] PngSig = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    /// <summary>길이 · 타입 · 데이터 · CRC 정상 청크 추가(17차 픽스처와 공용).</summary>
    internal static void Chunk(List<byte> b, string type, byte[] data, bool badCrc = false)
    {
        var t = System.Text.Encoding.ASCII.GetBytes(type);
        var len = data.Length;
        b.AddRange([(byte)(len >> 24), (byte)(len >> 16), (byte)(len >> 8), (byte)len]);
        b.AddRange(t);
        b.AddRange(data);
        var crc = PeakEmotion3dgsThumbnailSynthesizer.Crc32(t, data) ^ (badCrc ? 1u : 0u);
        b.AddRange([(byte)(crc >> 24), (byte)(crc >> 16), (byte)(crc >> 8), (byte)crc]);
    }

    internal static byte[] Zlib(byte[] raw)
    {
        using var ms = new MemoryStream();
        using (var z = new ZLibStream(ms, CompressionLevel.Fastest, leaveOpen: true)) z.Write(raw);
        return ms.ToArray();
    }

    private static byte[] Ihdr(int w, int h, byte depth, byte color, byte interlace = 0)
        => [(byte)(w >> 24), (byte)(w >> 16), (byte)(w >> 8), (byte)w, (byte)(h >> 24), (byte)(h >> 16), (byte)(h >> 8), (byte)h, depth, color, 0, 0, interlace];

    /// <summary>원본(필터 바이트 포함) 길이 — 단일 패스 또는 Adam7.</summary>
    private static int RawLength(int w, int h, int bpp, bool interlace)
    {
        if (!interlace) return h * (1 + (w * bpp + 7) / 8);
        int[] x0 = [0, 4, 0, 2, 0, 1, 0], dx = [8, 8, 4, 4, 2, 2, 1], y0 = [0, 0, 4, 0, 2, 0, 1], dy = [8, 8, 8, 4, 4, 2, 2];
        var n = 0;
        for (var i = 0; i < 7; i++)
        {
            var pw = (w + dx[i] - 1 - x0[i]) / dx[i];
            var ph = (h + dy[i] - 1 - y0[i]) / dy[i];
            if (pw > 0) n += ph * (1 + (pw * bpp + 7) / 8);
        }
        return n;
    }

    /// <summary>구성 가능한 PNG — idatParts 로 IDAT 분할 · rawDelta 로 원본 길이 증감 · 필터 바이트 지정.</summary>
    private static byte[] Png(int w = 16, int h = 12, byte depth = 8, byte color = 6, bool interlace = false, int idatParts = 1,
                              int rawDelta = 0, byte filter = 0, Func<byte[], byte[]>? mutateZ = null, bool badIdatCrc = false,
                              bool ancillaryBetweenIdat = false, bool trailing = false, bool noIdat = false)
    {
        var channels = color switch { 2 => 3, 4 => 2, 6 => 4, _ => 1 };
        var raw = new byte[Math.Max(0, RawLength(w, h, channels * depth, interlace) + rawDelta)];
        if (raw.Length > 0) raw[0] = filter;
        var z = Zlib(raw);
        if (mutateZ is not null) z = mutateZ(z);
        var b = new List<byte>(PngSig);
        Chunk(b, "IHDR", Ihdr(w, h, depth, color, (byte)(interlace ? 1 : 0)));
        if (color == 3) Chunk(b, "PLTE", [0, 0, 0, 255, 255, 255]);
        if (!noIdat)
        {
            var size = (z.Length + idatParts - 1) / idatParts;
            for (var i = 0; i < idatParts; i++)
            {
                var part = z.Skip(i * size).Take(size).ToArray();
                Chunk(b, "IDAT", part, badIdatCrc && i == 0);
                if (ancillaryBetweenIdat && i == 0) Chunk(b, "tEXt", "a\0b"u8.ToArray());
            }
        }
        Chunk(b, "IEND", []);
        if (trailing) b.AddRange([1, 2, 3]);
        return b.ToArray();
    }

    private string Bytes(string name, byte[] data)
    {
        var p = Path.Combine(_dir, name);
        File.WriteAllBytes(p, data);
        return p;
    }

    // ───────────── PNG 본문 검사 — 통과 ─────────────

    [Theory]
    [InlineData(16, 12, 8, 6, false, 1)]
    [InlineData(16, 12, 8, 6, true, 1)]     // Adam7
    [InlineData(1, 1, 1, 0, false, 1)]
    [InlineData(3, 5, 1, 0, true, 1)]       // Adam7 · 빈 패스 포함
    [InlineData(7, 9, 16, 2, false, 3)]     // 16비트 RGB · IDAT 3분할
    [InlineData(10, 4, 4, 3, false, 1)]     // 팔레트 4비트
    [InlineData(5, 5, 8, 4, true, 2)]       // 회색+알파 · Adam7 · 2분할
    public void PngBody_ValidVariants_Pass(int w, int h, byte depth, byte color, bool interlace, int parts)
    {
        var png = Png(w, h, depth, color, interlace, parts);
        Assert.True(BrandOutro.IsPngBodyValid(png));
        Assert.True(BrandOutro.IsLogoFileValid(Bytes("ok_" + w + "_" + color + "_" + interlace + ".png", png)));
    }

    // ───────────── PNG 본문 검사 — 차단 ─────────────

    [Theory]
    [InlineData("idatCrc")]          // IDAT 바이트 손상(CRC 불일치)
    [InlineData("zlibGarbage")]      // CRC 는 맞지만 zlib 스트림 손상
    [InlineData("zlibTruncated")]    // zlib 끝 잘림
    [InlineData("rawShort")]         // 해제 길이 부족(잘린 원본)
    [InlineData("rawLong")]          // 해제 길이 초과
    [InlineData("badFilter")]        // 행 필터 바이트 5
    [InlineData("splitIdat")]        // IDAT 사이 다른 청크(비연속)
    [InlineData("trailing")]         // IEND 뒤 쓰레기
    [InlineData("noIdat")]
    public void PngBody_Corrupt_Rejected(string kind)
    {
        var png = kind switch
        {
            "idatCrc" => Png(badIdatCrc: true),
            "zlibGarbage" => Png(mutateZ: z => { var c = (byte[])z.Clone(); for (var i = 2; i < c.Length - 4; i++) c[i] = 0xFF; return c; }),
            "zlibTruncated" => Png(mutateZ: z => z[..(z.Length / 2)]),
            "rawShort" => Png(rawDelta: -3),
            "rawLong" => Png(rawDelta: 5),
            "badFilter" => Png(filter: 5),
            "splitIdat" => Png(idatParts: 2, ancillaryBetweenIdat: true),
            "trailing" => Png(trailing: true),
            _ => Png(noIdat: true),
        };
        Assert.False(BrandOutro.IsPngBodyValid(png));
        Assert.False(BrandOutro.IsLogoFileValid(Bytes("bad_" + kind + ".png", png)));
    }

    /// <summary>17차 실 ffmpeg 'idat' 패턴(정상 PNG 앞 33바이트 + CRC 0 인 40바이트 IDAT + 정상 IEND) — 헤더는 통과하지만 본문 검사로 차단.</summary>
    [Fact]
    public void SeventeenthIdatPattern_HeaderPasses_BodyRejected()
    {
        var good = Png(64, 64);
        var idat = new List<byte> { 0, 0, 0, 40, (byte)'I', (byte)'D', (byte)'A', (byte)'T' };
        idat.AddRange(new byte[40]);
        idat.AddRange(new byte[4]);
        byte[] bad = [.. good.AsSpan(0, 33).ToArray(), .. idat, .. good.AsSpan(good.Length - 12).ToArray()];
        Assert.True(BrandOutro.IsLogoHeaderValid(bad.AsSpan(0, BrandOutro.LogoHeadBytes), bad.AsSpan(bad.Length - BrandOutro.LogoTailBytes), bad.Length));
        Assert.False(BrandOutro.IsLogoFileValid(Bytes("idat17.png", bad)));
    }

    /// <summary>
    /// 18차: PNG 외 형식은 헤더 검사까지라 본문 손상 JPEG 가 통과(타임아웃 경로)했다. 19차: JPEG 은 구조 검사(마커 길이 파일 밖)로 사전 차단.
    /// 20차: WEBP 도 VP8 키프레임 헤더 검사 — 프레임 태그가 0xFF(인터 프레임 · 시작 코드 없음)인 본문은 사전 차단(종전 = 타임아웃 경로).
    /// </summary>
    [Fact]
    public void NonPng_JpegStructureBlocked_WebpVp8HeaderBlocked()
    {
        byte[] jpeg = [0xFF, 0xD8, 0xFF, 0xE0, .. Enumerable.Repeat((byte)'A', 60), 0xFF, 0xD9];
        Assert.True(BrandOutro.IsLogoHeaderValid(jpeg.AsSpan(0, BrandOutro.LogoHeadBytes), jpeg.AsSpan(jpeg.Length - BrandOutro.LogoTailBytes), jpeg.Length));
        Assert.False(BrandOutro.IsLogoFileValid(Bytes("body_bad.jpg", jpeg)));
        byte[] webp = [.. "RIFF"u8.ToArray(), 56, 0, 0, 0, .. "WEBPVP8 "u8.ToArray(), .. Enumerable.Repeat((byte)0xFF, 52)];
        Assert.True(BrandOutro.IsLogoHeaderValid(webp.AsSpan(0, BrandOutro.LogoHeadBytes), webp.AsSpan(webp.Length - BrandOutro.LogoTailBytes), webp.Length));
        Assert.False(BrandOutro.IsLogoFileValid(Bytes("body_bad.webp", webp)));
    }

    // ───────────── 타임아웃 기본값 현실화 ─────────────

    [Fact]
    public void DefaultOutroTimeout_Realistic_StillCoversLowEnd()
    {
        Assert.Equal(TimeSpan.FromSeconds(132), FFmpegVideoStitchService.DefaultOutroTimeout(24));      // 17차 312초 → 132초
        Assert.True(FFmpegVideoStitchService.DefaultOutroTimeout(24) <= TimeSpan.FromSeconds(150));
        // 실측 2스레드 0.9초/초 × 3배 여유 이상 — 저사양 정상 렌더를 끊지 않는다
        foreach (var main in new[] { 5.0, 24, 60, 300, 1100 })
            Assert.True(FFmpegVideoStitchService.DefaultOutroTimeout(main).TotalSeconds >= main * 0.9 * 3, main.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal(TimeSpan.FromSeconds(3600), FFmpegVideoStitchService.DefaultOutroTimeout(1e9));
        Assert.Equal(TimeSpan.FromSeconds(60), FFmpegVideoStitchService.DefaultOutroTimeout(-5));
    }

    // ───────────── 합본 경로 — IDAT 손상 로고 사전 차단 ─────────────

    [Fact]
    public async Task IdatCorruptLogo_BlockedBeforeFfmpeg_NoTimeoutWait()
    {
        var c1 = Path.Combine(_dir, "i1.mp4"); File.WriteAllText(c1, "v1");
        var c2 = Path.Combine(_dir, "i2.mp4"); File.WriteAllText(c2, "v2");
        var output = Path.Combine(_dir, "i_full.mp4");
        var logo = Bytes("logo_idat.png", Png(mutateZ: z => { var c = (byte[])z.Clone(); for (var i = 2; i < c.Length - 4; i++) c[i] = 0xFF; return c; }));
        var outroCalls = 0;
        var svc = new FFmpegVideoStitchService(() => "ffmpeg", (_, a, _) =>
        {
            var arr = a.ToArray();
            var isOutro = arr[^1].EndsWith(FFmpegVideoStitchService.OutroTempSuffix, StringComparison.Ordinal);
            if (isOutro) outroCalls++;
            File.WriteAllText(arr[^1], isOutro ? "with-outro" : "main");
            return Task.FromResult(true);
        }, (_, _, _) => Task.FromResult<StitchProbe?>(new StitchProbe(1920, 1080, false, 30)))
        {
            SubtitleFontResolver = () => null, OutroFontResolver = () => null, BrandOutroProvider = () => new BrandOutro(logo, "ANG", null),
        };

        var sw = Stopwatch.StartNew();
        var r = await svc.StitchCutsAsync([new StitchCut(c1, 5, null), new StitchCut(c2, 5, null)], output, null, null, null, burnSubtitles: false, videoFilter: null);
        sw.Stop();
        Assert.True(r.Ok, r.Message);
        Assert.False(r.OutroAppended);
        Assert.Equal(0, outroCalls);                                                    // ffmpeg 미실행
        Assert.Equal("main", File.ReadAllText(output));
        Assert.Contains("브랜드 아웃트로 생략(로고 이미지 손상 — 합성 사전 차단)", r.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("시간 초과", r.Message, StringComparison.Ordinal);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(30), sw.Elapsed.ToString());
        Assert.Empty(Directory.GetFiles(_dir, "*.outro*"));
    }

    // ───────────── 실 ffmpeg 산출 PNG — 정상 로고 오탐 없음 ─────────────

    /// <summary>실 ffmpeg 로 만든 다양한 화소 형식 PNG 가 본문 검사를 통과(정상 로고 오탐 0). ffmpeg 없으면 생략(<c>PFS_FFMPEG</c>).</summary>
    [Fact]
    public async Task RealFfmpeg_PngPixelFormats_AllPassBodyCheck()
    {
        var ff = Environment.GetEnvironmentVariable("PFS_FFMPEG") is { Length: > 0 } env && File.Exists(env) ? env : CliPathResolver.GetExecutablePath("ffmpeg", "ffmpeg.exe");
        if (ff is null || !File.Exists(ff)) return;
        foreach (var fmt in new[] { "rgba", "rgb24", "gray", "pal8", "rgb48be", "rgba64be", "gray16be", "ya8", "monob" })
        {
            var p = Path.Combine(_dir, "ff_" + fmt + ".png");
            var psi = new ProcessStartInfo(ff) { UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true, CreateNoWindow = true };
            foreach (var a in new[] { "-y", "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "testsrc2=size=333x101", "-frames:v", "1", "-pix_fmt", fmt, p }) psi.ArgumentList.Add(a);
            using var proc = Process.Start(psi)!;
            var err = proc.StandardError.ReadToEndAsync();
            await proc.StandardOutput.ReadToEndAsync();
            await proc.WaitForExitAsync();
            Assert.True(proc.ExitCode == 0, fmt + ": " + await err);
            Assert.True(BrandOutro.IsLogoFileValid(p), fmt);
        }
    }
}
