using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PromptFlowStudio.Services.Render;
using Xunit;

namespace PromptFlowStudio.Tests;

/// <summary>
/// 📸 포토 스토리 17차 — 🧯 손상 로고로 아웃트로 ffmpeg 가 멈추는 문제 차단.
/// (1) 로고 헤더 경량 검사로 ffmpeg 실행 전 사전 차단, (2) 아웃트로 ffmpeg 는 취소 토큰과 연동된 타임아웃 아래 실행.
/// 두 경로 모두 임시 산출물 정리 · 본편 유지 · OutroAppended=false(납품 게이트에서 '브랜드 아웃트로 누락').
/// </summary>
public sealed class PhotoStorySeventeenthPassTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pfs_photostory_17th_" + Guid.NewGuid().ToString("N"));

    public PhotoStorySeventeenthPassTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static readonly byte[] PngSig = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
    private static readonly byte[] Iend = [0x00, 0x00, 0x00, 0x00, (byte)'I', (byte)'E', (byte)'N', (byte)'D', 0xAE, 0x42, 0x60, 0x82];

    /// <summary>유효 PNG(시그니처 + IHDR + 0 화소 zlib IDAT + IEND · CRC 정상) — 18차 본문 검사까지 통과 대상.</summary>
    private static byte[] Png(uint w = 64, uint h = 64, byte depth = 8, byte color = 6, bool withIend = true)
    {
        var ihdr = new byte[] { (byte)(w >> 24), (byte)(w >> 16), (byte)(w >> 8), (byte)w, (byte)(h >> 24), (byte)(h >> 16), (byte)(h >> 8), (byte)h, depth, color, 0, 0, 0 };
        var channels = color switch { 2 => 3, 4 => 2, 6 => 4, _ => 1 };
        var raw = new byte[(int)h * (1 + (int)(((long)w * channels * depth + 7) / 8))];
        var b = new List<byte>(PngSig);
        PhotoStoryEighteenthPassTests.Chunk(b, "IHDR", ihdr);
        PhotoStoryEighteenthPassTests.Chunk(b, "IDAT", PhotoStoryEighteenthPassTests.Zlib(raw));
        if (withIend) b.AddRange(Iend);
        return b.ToArray();
    }

    private string Bytes(string name, byte[] data)
    {
        var p = Path.Combine(_dir, name);
        File.WriteAllBytes(p, data);
        return p;
    }

    private static bool Valid(byte[] data)
    {
        var head = data.AsSpan(0, Math.Min(BrandOutro.LogoHeadBytes, data.Length));
        var tail = data.AsSpan(Math.Max(0, data.Length - BrandOutro.LogoTailBytes));
        return BrandOutro.IsLogoHeaderValid(head, tail, data.Length);
    }

    // ───────────── 로고 헤더 검사 ─────────────

    [Fact]
    public void LogoHeader_ValidPng_Passes()
    {
        Assert.True(Valid(Png()));
        Assert.True(Valid(Png(1, 1, 1, 0)));
        Assert.True(Valid(Png(BrandOutro.MaxLogoDimension, 10, 16, 2)));
    }

    [Theory]
    [InlineData("text")]       // "not a png" — 16차에서 ffmpeg 무한 대기를 만든 형태
    [InlineData("sigOnly")]    // 시그니처 뒤 쓰레기
    [InlineData("noIend")]     // 잘린 PNG
    [InlineData("zeroW")]
    [InlineData("hugeH")]
    [InlineData("badDepth")]
    [InlineData("badColor")]
    [InlineData("tiny")]
    public void LogoHeader_CorruptPng_Rejected(string kind)
    {
        byte[] data = kind switch
        {
            "text" => "not a png, just some text padding here"u8.ToArray(),
            "sigOnly" => [.. PngSig, .. "garbagegarbagegarbagegarbagegarbagegarbage"u8.ToArray()],
            "noIend" => Png(withIend: false),
            "zeroW" => Png(w: 0),
            "hugeH" => Png(h: BrandOutro.MaxLogoDimension + 1),
            "badDepth" => Png(depth: 3),
            "badColor" => Png(color: 5),
            _ => PngSig,
        };
        Assert.False(Valid(data));
    }

    [Fact]
    public void LogoHeader_OtherFormats_JpegWebpGifBmp()
    {
        var jpeg = new byte[64]; jpeg[0] = 0xFF; jpeg[1] = 0xD8; jpeg[2] = 0xFF; jpeg[^2] = 0xFF; jpeg[^1] = 0xD9;
        Assert.True(Valid(jpeg));
        jpeg[^2] = 0; jpeg[^1] = 0;
        Assert.False(Valid(jpeg));                                                     // EOI 없음 = 잘린 JPEG

        var webp = new byte[64]; "RIFF"u8.CopyTo(webp); BitConverter.GetBytes(56u).CopyTo(webp, 4); "WEBP"u8.CopyTo(webp.AsSpan(8));
        Assert.True(Valid(webp));
        BitConverter.GetBytes(4000u).CopyTo(webp, 4);
        Assert.False(Valid(webp));                                                     // 선언 크기 > 파일

        var gif = new byte[64]; "GIF89a"u8.CopyTo(gif); gif[^1] = 0x3B;
        Assert.True(Valid(gif));
        gif[^1] = 0;
        Assert.False(Valid(gif));

        var bmp = new byte[64]; bmp[0] = (byte)'B'; bmp[1] = (byte)'M'; BitConverter.GetBytes(64u).CopyTo(bmp, 2);
        Assert.True(Valid(bmp));
        BitConverter.GetBytes(65u).CopyTo(bmp, 2);
        Assert.False(Valid(bmp));
    }

    [Fact]
    public void LogoFile_ReadsFromDisk_MissingOrEmptyIsInvalid()
    {
        Assert.True(BrandOutro.IsLogoFileValid(Bytes("ok.png", Png())));
        Assert.False(BrandOutro.IsLogoFileValid(Bytes("bad.png", "not a png"u8.ToArray())));
        Assert.False(BrandOutro.IsLogoFileValid(Bytes("empty.png", [])));
        Assert.False(BrandOutro.IsLogoFileValid(Path.Combine(_dir, "none.png")));
        Assert.False(BrandOutro.IsLogoFileValid(null));
        Assert.False(BrandOutro.IsLogoFileValid(_dir));                                // 폴더
    }

    // ───────────── 타임아웃 기본값 · 메시지 ─────────────

    [Fact]
    public void DefaultOutroTimeout_ScalesWithMain_FloorAndCap()
    {
        Assert.Equal(TimeSpan.FromSeconds(60), FFmpegVideoStitchService.DefaultOutroTimeout(0));
        Assert.Equal(TimeSpan.FromSeconds(60), FFmpegVideoStitchService.DefaultOutroTimeout(double.NaN));
        Assert.Equal(TimeSpan.FromSeconds(60 + 24 * 3), FFmpegVideoStitchService.DefaultOutroTimeout(24));   // 18차: 24초 본편 312초 → 132초
        Assert.Equal(TimeSpan.FromSeconds(3600), FFmpegVideoStitchService.DefaultOutroTimeout(36000));
        Assert.True(FFmpegVideoStitchService.DefaultOutroTimeout(60) >= TimeSpan.FromSeconds(60 * 4));   // 저사양(실시간 1/4) 재인코딩도 덮음
    }

    [Fact]
    public void OutroMessage_PerOutcome_FailedWordingUnchanged()
    {
        var t = TimeSpan.FromSeconds(2.5);
        Assert.Equal(" · 🏁 브랜드 아웃트로 1.5초", FFmpegVideoStitchService.OutroMessageOf(BrandOutroOutcome.Appended, false, t));
        Assert.Equal(" · 🏁 브랜드 아웃트로 1.5초(BGM 연장·페이드아웃)", FFmpegVideoStitchService.OutroMessageOf(BrandOutroOutcome.Appended, true, t));
        Assert.Equal(" · 브랜드 아웃트로 생략(ffmpeg 합성 실패)", FFmpegVideoStitchService.OutroMessageOf(BrandOutroOutcome.Failed, false, t));
        Assert.Equal(" · 브랜드 아웃트로 생략(로고 이미지 손상 — 합성 사전 차단)", FFmpegVideoStitchService.OutroMessageOf(BrandOutroOutcome.LogoInvalid, false, t));
        Assert.Equal(" · 브랜드 아웃트로 생략(합성 시간 초과 3초)", FFmpegVideoStitchService.OutroMessageOf(BrandOutroOutcome.TimedOut, true, t));
    }

    // ───────────── 합본 경로(주입 실행기) ─────────────

    private (string[] Cuts, string Output) Inputs(string tag)
    {
        var c1 = Path.Combine(_dir, tag + "1.mp4"); File.WriteAllText(c1, "v1");
        var c2 = Path.Combine(_dir, tag + "2.mp4"); File.WriteAllText(c2, "v2");
        return ([c1, c2], Path.Combine(_dir, tag + "_full.mp4"));
    }

    private static FFmpegVideoStitchService Make(BrandOutro outro, FfmpegRunner run, TimeSpan? timeout)
        => new(() => "ffmpeg", run, (_, _, _) => Task.FromResult<StitchProbe?>(new StitchProbe(1920, 1080, false, 30)))
        {
            SubtitleFontResolver = () => null, OutroFontResolver = () => null, BrandOutroProvider = () => outro, OutroTimeout = timeout,
        };

    private static bool IsOutro(string[] a) => a[^1].EndsWith(FFmpegVideoStitchService.OutroTempSuffix, StringComparison.Ordinal);

    [Fact]
    public async Task CorruptLogo_BlockedBeforeFfmpeg_MasterKept_NoTemps()
    {
        var (cuts, output) = Inputs("lg");
        var logo = Bytes("logo_bad.png", "not a png"u8.ToArray());
        var calls = new List<string[]>();
        var svc = Make(new BrandOutro(logo, "ANG", "슬로건"), (_, a, _) =>
        {
            var arr = a.ToArray(); calls.Add(arr);
            File.WriteAllText(arr[^1], IsOutro(arr) ? "with-outro" : "main");
            return Task.FromResult(true);
        }, null);

        var r = await svc.StitchCutsAsync([new StitchCut(cuts[0], 5, null), new StitchCut(cuts[1], 5, null)], output, null, null, null, burnSubtitles: false, videoFilter: null);
        Assert.True(r.Ok, r.Message);                                                 // 본편 유지(부분 구제)
        Assert.False(r.OutroAppended);
        Assert.DoesNotContain(calls, IsOutro);                                        // ffmpeg 미실행(사전 차단)
        Assert.Equal("main", File.ReadAllText(output));
        Assert.Contains("브랜드 아웃트로 생략(로고 이미지 손상 — 합성 사전 차단)", r.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("🏁", r.Message, StringComparison.Ordinal);
        Assert.Empty(Directory.GetFiles(_dir, "*.outro*"));
    }

    [Fact]
    public async Task ValidLogo_PassesPrecheck_Appended()
    {
        var (cuts, output) = Inputs("ok");
        var logo = Bytes("logo_ok.png", Png());
        var svc = Make(new BrandOutro(logo, null, null), (_, a, _) =>
        {
            var arr = a.ToArray();
            File.WriteAllText(arr[^1], IsOutro(arr) ? "with-outro" : "main");
            return Task.FromResult(true);
        }, null);

        var r = await svc.StitchCutsAsync([new StitchCut(cuts[0], 5, null), new StitchCut(cuts[1], 5, null)], output, null, null, null, burnSubtitles: false, videoFilter: null);
        Assert.True(r.OutroAppended, r.Message);
        Assert.Equal("with-outro", File.ReadAllText(output));
        Assert.Contains("🏁 브랜드 아웃트로 1.5초", r.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HungOutroFfmpeg_TimesOut_PartialTempCleaned_MasterKept()
    {
        var (cuts, output) = Inputs("to");
        var logo = Bytes("logo_hdr_ok.png", Png());                                   // 헤더는 정상 → 사전 검사 통과 · 실행기가 멈춤
        var sawToken = false;
        var svc = Make(new BrandOutro(logo, "ANG", null), async (_, a, ct) =>
        {
            var arr = a.ToArray();
            if (!IsOutro(arr)) { File.WriteAllText(arr[^1], "main"); return true; }
            File.WriteAllText(arr[^1], "partial");                                    // 부분 산출물 남긴 채 멈춤
            sawToken = ct.CanBeCanceled;
            await Task.Delay(Timeout.Infinite, ct);
            return true;
        }, TimeSpan.FromMilliseconds(300));

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var r = await svc.StitchCutsAsync([new StitchCut(cuts[0], 5, null), new StitchCut(cuts[1], 5, null)], output, null, null, null, burnSubtitles: false, videoFilter: null);
        sw.Stop();
        Assert.True(sawToken);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(20), sw.Elapsed.ToString());   // 멈추지 않고 종료
        Assert.True(r.Ok, r.Message);
        Assert.False(r.OutroAppended);
        Assert.Equal("main", File.ReadAllText(output));
        Assert.Contains("브랜드 아웃트로 생략(합성 시간 초과 1초)", r.Message, StringComparison.Ordinal);
        Assert.Empty(Directory.GetFiles(_dir, "*.outro*"));
    }

    [Fact]
    public async Task HungRunnerReturningFalse_AfterTimeout_IsTimedOutNotFailed()
    {
        var (cuts, output) = Inputs("tf");
        var svc = Make(new BrandOutro(null, "ANG", null), async (_, a, ct) =>
        {
            var arr = a.ToArray();
            if (!IsOutro(arr)) { File.WriteAllText(arr[^1], "main"); return true; }
            try { await Task.Delay(Timeout.Infinite, ct); } catch (OperationCanceledException) { }
            return false;                                                             // 기본 실행기처럼 취소 시 false 반환(-2)
        }, TimeSpan.FromMilliseconds(200));

        var r = await svc.StitchCutsAsync([new StitchCut(cuts[0], 5, null), new StitchCut(cuts[1], 5, null)], output, null, null, null, burnSubtitles: false, videoFilter: null);
        Assert.True(r.Ok, r.Message);
        Assert.Contains("합성 시간 초과", r.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("ffmpeg 합성 실패", r.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UserCancelDuringOutro_IsCancelNotTimeout()
    {
        var (cuts, output) = Inputs("uc");
        using var cts = new CancellationTokenSource();
        var svc = Make(new BrandOutro(null, "ANG", null), async (_, a, ct) =>
        {
            var arr = a.ToArray();
            if (!IsOutro(arr)) { File.WriteAllText(arr[^1], "main"); return true; }
            File.WriteAllText(arr[^1], "partial");
            cts.Cancel();
            await Task.Delay(Timeout.Infinite, ct);
            return true;
        }, TimeSpan.FromMinutes(10));

        var r = await svc.StitchCutsAsync([new StitchCut(cuts[0], 5, null), new StitchCut(cuts[1], 5, null)], output, null, null, null, burnSubtitles: false, videoFilter: null, cts.Token);
        Assert.False(r.Ok);
        Assert.Equal("취소됨", r.Message);
        Assert.Empty(Directory.GetFiles(_dir, "*.outro*"));
    }

    [Fact]
    public async Task ZeroTimeout_MeansNoTimeout_LegacyBehavior()
    {
        var (cuts, output) = Inputs("zt");
        var svc = Make(new BrandOutro(null, "ANG", null), async (_, a, ct) =>
        {
            var arr = a.ToArray();
            if (IsOutro(arr)) await Task.Delay(400, ct);                              // 0 = 무제한 → 400ms 걸려도 성공
            File.WriteAllText(arr[^1], IsOutro(arr) ? "with-outro" : "main");
            return true;
        }, TimeSpan.Zero);

        var r = await svc.StitchCutsAsync([new StitchCut(cuts[0], 5, null), new StitchCut(cuts[1], 5, null)], output, null, null, null, burnSubtitles: false, videoFilter: null);
        Assert.True(r.OutroAppended, r.Message);
        Assert.Equal("with-outro", File.ReadAllText(output));
    }
}
