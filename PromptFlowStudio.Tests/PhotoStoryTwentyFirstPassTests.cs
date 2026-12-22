using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using PromptFlowStudio.Services.Render;
using Xunit;

namespace PromptFlowStudio.Tests;

/// <summary>
/// 📸 포토 스토리 21차 — 무손실 WEBP(VP8L) 경계 고정(실 ffmpeg 없이 결정적으로).
/// 20차 결정: VP8L 은 헤더 검사(RIFF · WEBP · 길이)까지만 하고 본문은 검사하지 않는다 → 본문 손상 VP8L 은 사전 검사를 통과하고
/// 아웃트로 ffmpeg 가 멈추면 아웃트로 타임아웃이 종료시킨다('브랜드 아웃트로 생략(합성 시간 초과 N초)' → ⚠ 브랜드 아웃트로 누락).
/// 이 파일은 그 경계를 양쪽에서 고정한다: VP8L 은 어떤 본문이든 통과(타임아웃 경로) · 같은 컨테이너의 손실 VP8 손상본은 사전 차단.
/// VP8L 본문 검사를 새로 넣는다면 이 테스트를 의도적으로 갱신해야 한다(STATUS.md '알려진 격차'와 함께).
/// </summary>
public sealed class PhotoStoryTwentyFirstPassTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pfs_photostory_21st_" + Guid.NewGuid().ToString("N"));

    public PhotoStoryTwentyFirstPassTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private string Bytes(string name, byte[] data)
    {
        var p = Path.Combine(_dir, name);
        File.WriteAllBytes(p, data);
        return p;
    }

    /// <summary>RIFF/WEBP 컨테이너 — 청크 순서대로(홀수 길이는 짝수 패딩) · <c>declared</c> 로 청크 길이 필드만 바꿀 수 있다.</summary>
    private static byte[] Webp(params (string FourCc, byte[] Payload, uint? Declared)[] chunks)
    {
        var body = new List<byte>();
        body.AddRange("WEBP"u8.ToArray());
        foreach (var (fourcc, payload, declared) in chunks)
        {
            body.AddRange(Encoding.ASCII.GetBytes(fourcc));
            body.AddRange(BitConverter.GetBytes(declared ?? (uint)payload.Length));
            body.AddRange(payload);
            if ((payload.Length & 1) != 0) body.Add(0);
        }
        while (body.Count < 64) body.Add(0);   // 헤더 검사 최소 길이(33) 위
        return [.. "RIFF"u8.ToArray(), .. BitConverter.GetBytes((uint)body.Count), .. body];
    }

    /// <summary>VP8L 비트스트림 — 시그니처 0x2F + 14비트 가로-1 · 14비트 세로-1 · 알파 · 버전 3비트, 뒤에 본문.</summary>
    private static byte[] Vp8l(byte[] body, byte signature = 0x2F, int w = 64, int h = 32)
    {
        var bits = (uint)(w - 1) | ((uint)(h - 1) << 14);
        return [signature, (byte)bits, (byte)(bits >> 8), (byte)(bits >> 16), (byte)(bits >> 24), .. body];
    }

    /// <summary>손실 VP8 키프레임 — 1차 파티션 길이(500)가 남은 데이터보다 커서 ffmpeg 가 프레임 0장인 본문 손상본.</summary>
    private static byte[] Vp8Corrupt()
    {
        const int hs = 500;
        var tag = (hs << 5) | 0x10;
        return [(byte)tag, (byte)(tag >> 8), (byte)(tag >> 16), 0x9D, 0x01, 0x2A, 64, 0, 32, 0, .. Fill(24, 0xFF)];
    }

    private static byte[] Fill(int n, byte v)
    {
        var a = new byte[n];
        Array.Fill(a, v);
        return a;
    }

    private static byte[] Noise(int n, int seed)
    {
        var a = new byte[n];
        new Random(seed).NextBytes(a);
        return a;
    }

    private static bool V(byte[] b) => BrandOutro.IsWebpStructureValid(b, b.Length);

    // ───────────── ① 구조 검사 경계(순수 함수) ─────────────

    [Fact]
    public void Vp8l_AnyBody_PassesHeaderOnlyCheck_TimeoutPathKept()
    {
        Assert.True(V(Webp(("VP8L", Vp8l(Fill(40, 0xFF)), null))));                       // 본문 0xFF(20차 실측 'webpl' 과 같은 손상)
        Assert.True(V(Webp(("VP8L", Vp8l(Fill(40, 0x00)), null))));                       // 본문 0
        Assert.True(V(Webp(("VP8L", Vp8l(Noise(40, 21)), null))));                        // 본문 쓰레기
        Assert.True(V(Webp(("VP8L", Vp8l(Fill(40, 0xFF), signature: 0x00), null))));      // 시그니처(0x2F)조차 검사하지 않음 = 헤더 검사까지
        Assert.True(V(Webp(("VP8L", Vp8l([]), null))));                                   // 본문 없음
        Assert.True(V(Webp(("VP8L", Vp8l(Fill(8, 0xFF)), 4000u))));                       // 청크 길이 > 남은 길이 — VP8 이면 차단(아래 대조)인 자리
    }

    [Fact]
    public void SameContainer_LossyVp8Corrupt_IsBlocked_SoTheBoundaryIsTheCodecNotTheWalk()
    {
        Assert.False(V(Webp(("VP8 ", Vp8Corrupt(), null))));                               // 손실 VP8 손상 = 사전 차단(20차)
        Assert.False(V(Webp(("VP8 ", Vp8Corrupt(), 4000u))));                              // VP8 청크 > 남은 길이 = 프레임 없음
        Assert.True(V(Webp(("ICCP", Fill(8, 1), 4000u))));                                 // 이미지 청크 아님 + 길이 초과 = 판정 보류(종전)
    }

    [Fact]
    public void ExtendedChunks_AreWalked_Vp8lAfterThemPasses_Vp8AfterThemIsChecked()
    {
        var vp8x = new byte[10];
        Assert.True(V(Webp(("VP8X", vp8x, null), ("ICCP", Fill(3, 7), null), ("VP8L", Vp8l(Fill(40, 0xFF)), null))));   // 홀수 ICCP 패딩 넘어 VP8L = 통과
        Assert.False(V(Webp(("VP8X", vp8x, null), ("ICCP", Fill(3, 7), null), ("VP8 ", Vp8Corrupt(), null))));           // 같은 체인 끝 VP8 손상 = 차단(체인은 끝까지 걷는다)
        Assert.True(V(Webp(("VP8L", Vp8l(Fill(8, 0xFF)), null), ("VP8 ", Vp8Corrupt(), null))));                         // 첫 이미지 청크가 판정(VP8L 에서 종료)
    }

    [Fact]
    public void Vp8lTagOutsideScanWindow_IsDeferred()
    {
        var file = Webp(("VP8X", new byte[10], null), ("VP8L", Vp8l(Fill(40, 0xFF)), null));
        Assert.True(BrandOutro.IsWebpStructureValid(file.AsSpan(0, 30), file.Length));      // VP8L 태그가 창 밖 = 판정 보류
    }

    [Fact]
    public void LogoFile_Vp8lCorrupt_Valid_Vp8Corrupt_Invalid_NotSniffedAsGif()
    {
        var lossless = Bytes("vp8l_ff.webp", Webp(("VP8L", Vp8l(Fill(200, 0xFF)), null)));
        var lossy = Bytes("vp8_bad.webp", Webp(("VP8 ", Vp8Corrupt(), null)));
        Assert.True(BrandOutro.IsLogoFileValid(lossless));                                  // 무손실 손상본 = 검사 통과(타임아웃이 막는다)
        Assert.False(BrandOutro.IsLogoFileValid(lossy));                                    // 손실 손상본 = 사전 차단
        Assert.False(BrandOutro.IsGifFile(lossless));                                       // WEBP 는 -loop 1 경로(-stream_loop 는 GIF 전용)
    }

    // ───────────── ② 합본 경로 — VP8L 손상 = 타임아웃 · VP8 손상 = 사전 차단 ─────────────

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
    public async Task Vp8lCorruptLogo_PassesPreCheck_HungOutroTimesOut_MasterKept_NoTemps()
    {
        var (cuts, output) = Inputs("l");
        var logo = Bytes("logo_vp8l_ff.webp", Webp(("VP8L", Vp8l(Fill(200, 0xFF)), null)));
        string[]? outroArgs = null;
        var svc = Make(new BrandOutro(logo, "ANG", null), async (_, a, ct) =>
        {
            var arr = a.ToArray();
            if (!IsOutro(arr)) { File.WriteAllText(arr[^1], "main"); return true; }
            outroArgs = arr;
            File.WriteAllText(arr[^1], "partial");                                      // 실 ffmpeg 처럼 부분 산출물을 남긴 채 멈춤
            await Task.Delay(Timeout.Infinite, ct);
            return true;
        }, TimeSpan.FromMilliseconds(300));

        var r = await svc.StitchCutsAsync([new StitchCut(cuts[0], 5, null), new StitchCut(cuts[1], 5, null)], output, null, null, null, burnSubtitles: false, videoFilter: null);
        Assert.True(r.Ok, r.Message);                                                   // 부분 구제 — 본편 유지
        Assert.False(r.OutroAppended);
        Assert.Equal("main", File.ReadAllText(output));
        Assert.NotNull(outroArgs);                                                      // 사전 검사 통과 → 아웃트로 ffmpeg 실행됨
        var i = Array.IndexOf(outroArgs!, logo);
        Assert.True(i >= 5, string.Join(' ', outroArgs!));
        Assert.Equal(new[] { "-loop", "1", "-t" }, outroArgs![(i - 5)..(i - 2)]);       // WEBP = -loop 1 (GIF 만 -stream_loop -1)
        Assert.DoesNotContain("-stream_loop", outroArgs);
        Assert.Contains("브랜드 아웃트로 생략(합성 시간 초과 1초)", r.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("합성 사전 차단", r.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("ffmpeg 합성 실패", r.Message, StringComparison.Ordinal);
        Assert.Empty(Directory.GetFiles(_dir, "*.outro*"));
    }

    [Fact]
    public async Task Vp8CorruptLogo_BlockedBeforeFfmpeg_OutroNeverRuns()
    {
        var (cuts, output) = Inputs("y");
        var logo = Bytes("logo_vp8_bad.webp", Webp(("VP8 ", Vp8Corrupt(), null)));
        var outroRuns = 0;
        var svc = Make(new BrandOutro(logo, "ANG", null), (_, a, _) =>
        {
            var arr = a.ToArray();
            if (IsOutro(arr)) { Interlocked.Increment(ref outroRuns); return Task.FromResult(false); }
            File.WriteAllText(arr[^1], "main");
            return Task.FromResult(true);
        }, TimeSpan.FromMilliseconds(300));

        var r = await svc.StitchCutsAsync([new StitchCut(cuts[0], 5, null), new StitchCut(cuts[1], 5, null)], output, null, null, null, burnSubtitles: false, videoFilter: null);
        Assert.True(r.Ok, r.Message);
        Assert.False(r.OutroAppended);
        Assert.Equal(0, outroRuns);
        Assert.Contains("브랜드 아웃트로 생략(로고 이미지 손상 — 합성 사전 차단)", r.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("합성 시간 초과", r.Message, StringComparison.Ordinal);
        Assert.Empty(Directory.GetFiles(_dir, "*.outro*"));
    }
}
