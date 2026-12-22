using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using PromptFlowStudio.Services.Engines;
using PromptFlowStudio.Services.Render;
using PromptFlowStudio.Services.Storyboard;
using Xunit;

namespace PromptFlowStudio.Tests;

/// <summary>
/// 📸 포토 스토리 20차 — 연결(concat) 단계 · 로고 경계.
/// ① 하이브리드 합본: 휩 팬 묶음 렌더를 기다리지 않고 직통 복사 · 정규화와 겹친다(실패 · 취소 시 끝까지 기다린 뒤 정리 · 결과는 종전과 같음).
/// ② GIF 로고: gif 디먹서는 <c>-loop 1</c> 을 모름("Option loop not found") → <c>-stream_loop -1</c> · GIF 블록 체인 구조 검사로 본문 손상(프레임 0장 = 무한 대기) 사전 차단.
/// ③ WEBP 로고: VP8 키프레임 헤더 · 파티션 검사(ffmpeg "Invalid partitions" 재현)로 본문 손상 사전 차단 · VP8L 은 헤더 검사까지(타임아웃 경로 유지).
/// </summary>
public sealed class PhotoStoryTwentiethPassTests : IDisposable
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pfs_photostory_20th_" + Guid.NewGuid().ToString("N"));
    private readonly Xunit.Abstractions.ITestOutputHelper _output;

    public PhotoStoryTwentiethPassTests(Xunit.Abstractions.ITestOutputHelper output)
    {
        _output = output;
        Directory.CreateDirectory(_dir);
    }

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

    // ───────────── ① 연결 단계 — 휩 팬 묶음 렌더 ↔ 직통 복사 겹침 ─────────────

    private static bool IsCopy(string[] a) => Array.IndexOf(a, "h264_mp4toannexb") >= 0;
    private static bool IsGroup(string[] a) => Array.IndexOf(a, "-filter_complex") >= 0 && a.Count(x => x == "-i") >= 2 && a[^1].EndsWith(".ts", StringComparison.OrdinalIgnoreCase);

    private (FFmpegVideoStitchService Stitcher, StitchCut[] Cuts, string Output) HybridSetup(FfmpegRunner run)
    {
        var work = Path.Combine(_dir, "w_" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(work);
        var cuts = new StitchCut[3];
        for (var i = 0; i < 3; i++)
        {
            var p = Path.Combine(work, "photo_0" + i.ToString(Inv) + ".mp4");
            File.WriteAllText(p, "clip" + i.ToString(Inv));
            cuts[i] = new StitchCut(p, 3.0, null, MotionKey: i == 2 ? CinematicMotionPresets.WhipPan.Key : null);   // 0 = 직통 복사 · 1→2 = 휩 팬 묶음
        }
        var s = new FFmpegVideoStitchService(() => "ffmpeg", run, (_, _, _) => Task.FromResult<StitchProbe?>(new StitchProbe(1280, 720, HasAudio: false, Fps: 24)))
        {
            StreamSpecProber = (_, _, _) => Task.FromResult<StitchStreamSpec?>(new StitchStreamSpec("h264", "yuv420p", null, 0, 0)),
            DurationProber = (_, _, _) => Task.FromResult<double?>(3.0),
            OutroFontResolver = static () => null,
        };
        return (s, cuts, Path.Combine(work, "out_full.mp4"));
    }

    [Fact]
    public async Task Hybrid_WhipGroupRender_OverlapsDirectCopies()
    {
        var copyStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var overlapped = false;
        var order = new List<string>();
        FfmpegRunner run = async (_, args, ct) =>
        {
            var a = args.ToArray();
            if (IsCopy(a)) { lock (order) order.Add("copy"); copyStarted.TrySetResult(); }
            else if (IsGroup(a))
            {
                lock (order) order.Add("group");
                // 종전(묶음 렌더를 기다린 뒤 복사) 이면 복사가 시작되지 않아 5초 뒤 겹침 없음으로 끝난다
                try { await copyStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct); overlapped = true; }
                catch (TimeoutException) { }
            }
            else if (Array.IndexOf(a, "concat") >= 0) lock (order) order.Add("concat");
            if (a[^1] != "-") File.WriteAllText(a[^1], "out");
            return true;
        };
        var (s, cuts, output) = HybridSetup(run);
        var res = await s.StitchCutsAsync(cuts, output, null, null);
        Assert.True(res.Ok, res.Message);
        Assert.Contains("⚡ 하이브리드 — 직통 복사 1컷 · 렌더 2컷", res.Message, StringComparison.Ordinal);
        Assert.True(overlapped, "휩 팬 묶음 렌더가 끝나기 전에 직통 복사가 시작돼야 한다: " + string.Join(",", order));
        Assert.Equal("concat", order.Last(x => x is "copy" or "group" or "concat"));   // 최종 연결은 묶음 렌더 · 복사가 모두 끝난 뒤
    }

    [Fact]
    public async Task Hybrid_WhipGroupFails_AfterCopies_FallsBackToLegacyPath()
    {
        var copyStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var groupRuns = 0;
        FfmpegRunner run = async (_, args, ct) =>
        {
            var a = args.ToArray();
            if (IsCopy(a)) copyStarted.TrySetResult();
            else if (IsGroup(a))
            {
                Interlocked.Increment(ref groupRuns);
                try { await copyStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), ct); } catch (TimeoutException) { }
                return false;   // 묶음 렌더 실패 → 하이브리드 전체 폴백
            }
            if (a[^1] != "-") File.WriteAllText(a[^1], "out");
            return true;
        };
        var (s, cuts, output) = HybridSetup(run);
        var res = await s.StitchCutsAsync(cuts, output, null, null);
        Assert.True(res.Ok, res.Message);                                           // 합본 자체는 종전 경로로 살린다
        Assert.DoesNotContain("하이브리드", res.Message, StringComparison.Ordinal);
        Assert.True(groupRuns >= 1);
        Assert.True(File.Exists(output));
    }

    [Fact]
    public async Task Hybrid_CanceledWhileGroupRenders_WaitsForGroupBeforeReturning()
    {
        using var cts = new CancellationTokenSource();
        var groupExited = false;
        var groupSawCancel = false;
        FfmpegRunner run = async (_, args, ct) =>
        {
            var a = args.ToArray();
            if (IsGroup(a))
            {
                try { await Task.Delay(Timeout.Infinite, ct); }
                catch (OperationCanceledException) { groupSawCancel = true; }
                finally { Volatile.Write(ref groupExited, true); }
                return false;
            }
            if (IsCopy(a)) cts.Cancel();   // 묶음 렌더가 도는 중에 사용자 취소
            if (a[^1] != "-") File.WriteAllText(a[^1], "out");
            return true;
        };
        var (s, cuts, output) = HybridSetup(run);
        var res = await s.StitchCutsAsync(cuts, output, null, null, cts.Token).WaitAsync(TimeSpan.FromSeconds(20));
        Assert.False(res.Ok, res.Message);
        Assert.True(Volatile.Read(ref groupExited), "반환 전에 묶음 렌더가 끝나 있어야 한다(쓰는 중인 임시본 삭제 · 잔존 방지)");
        Assert.True(groupSawCancel);
        Assert.False(File.Exists(output));
    }

    // ───────────── ② GIF 로고 ─────────────

    [Fact]
    public void OutroArgs_Gif_UsesStreamLoop_OthersUnchanged()
    {
        var plain = FFmpegVideoStitchService.BuildBrandOutroArgs("main.mp4", "logo.gif", 1920, 1080, 24, true, null, null, null, "o.mp4");
        Assert.Equal(plain, FFmpegVideoStitchService.BuildBrandOutroArgs("main.mp4", "logo.gif", 1920, 1080, 24, true, null, null, null, "o.mp4", logoIsGif: false));
        var gif = FFmpegVideoStitchService.BuildBrandOutroArgs("main.mp4", "logo.gif", 1920, 1080, 24, true, null, null, null, "o.mp4", logoIsGif: true);
        Assert.DoesNotContain("-loop", gif);
        var i = Array.IndexOf(gif, "-stream_loop");
        Assert.True(i > 0);
        Assert.Equal(new[] { "-stream_loop", "-1", "-t", "1.5", "-i", "logo.gif" }, gif[i..(i + 6)]);
        // 나머지(필터 · 인코딩)는 문자열까지 동일 — 로고 입력 옵션만 다르다
        Assert.Equal(plain.Length, gif.Length);
        Assert.Equal(plain[Array.IndexOf(plain, "-filter_complex")..], gif[Array.IndexOf(gif, "-filter_complex")..]);
        Assert.Null(GpuEncodeRunner.ExplicitOutputSeconds(gif));   // 아웃트로 = 본편 길이(실측) — 1.5초 단편으로 오인하지 않음(19차 라우팅 유지)
        // 로고 없음 = GIF 플래그 무시
        Assert.Equal(FFmpegVideoStitchService.BuildBrandOutroArgs("m.mp4", null, 1920, 1080, 24, false, null, null, null, "o.mp4"),
                     FFmpegVideoStitchService.BuildBrandOutroArgs("m.mp4", null, 1920, 1080, 24, false, null, null, null, "o.mp4", logoIsGif: true));
    }

    [Fact]
    public void IsGifFile_BySignature_NotExtension()
    {
        Assert.True(BrandOutro.IsGifFile(Bytes("a.png", Gif())));
        Assert.True(BrandOutro.IsGifFile(Bytes("b.gif", [.. "GIF87a"u8.ToArray(), 1, 2, 3])));
        Assert.False(BrandOutro.IsGifFile(Bytes("c.gif", [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A])));
        Assert.False(BrandOutro.IsGifFile(Bytes("d.gif", "GIF8"u8.ToArray())));
        Assert.False(BrandOutro.IsGifFile(Path.Combine(_dir, "missing.gif")));
        Assert.False(BrandOutro.IsGifFile(null));
    }

    /// <summary>최소 GIF — 2x2 · 전역 팔레트 2색 · GCE · 이미지 서술자 · LZW 2 · 데이터 블록 · 종료.</summary>
    private static byte[] Gif(Action<List<byte>>? mutate = null)
    {
        List<byte> g = [.. "GIF89a"u8.ToArray(), 2, 0, 2, 0, 0x80, 0, 0, 0, 0, 0, 255, 255, 255,
                        0x21, 0xF9, 4, 0, 0, 0, 0, 0,
                        0x2C, 0, 0, 0, 0, 2, 0, 2, 0, 0,
                        2, 2, 0x4C, 0x01, 0,
                        0x3B];
        mutate?.Invoke(g);
        return [.. g];
    }

    private const int GifGce = 19, GifImage = 27, GifLzw = 37;

    [Fact]
    public void GifStructure_MatchesFfmpegDecoderFailures()
    {
        static bool V(byte[] b) => BrandOutro.IsGifStructureValid(b, b.Length);
        Assert.True(V(Gif()));
        Assert.True(BrandOutro.IsLogoFileValid(Bytes("ok.gif", Gif())));
        Assert.False(V(Gif(g => g[6] = 0)));                                    // 화면 가로 0
        Assert.False(V(Gif(g => g[8] = 0)));                                    // 화면 세로 0
        Assert.False(V(Gif(g => g[GifGce] = 0x3B)));                            // 이미지 전 종료 = 프레임 없음
        Assert.False(V(Gif(g => g[GifGce] = 0x00)));                            // 잘못된 블록 소개자
        Assert.False(V(Gif(g => g[GifGce] = 0xFF)));
        Assert.False(V(Gif(g => g[GifImage + 1] = 2)));                         // left ≥ 화면 가로
        Assert.False(V(Gif(g => g[GifImage + 3] = 2)));                         // top ≥ 화면 세로
        Assert.True(V(Gif(g => g[GifImage + 5] = 0)));                          // 이미지 가로 0 = ffmpeg 가 화면 크기로 보정(통과)
        Assert.False(V(Gif(g => g[GifLzw] = 0)));                               // LZW 최소 코드 크기 1~11
        Assert.False(V(Gif(g => g[GifLzw] = 12)));
        Assert.True(V(Gif(g => g[GifLzw] = 11)));
        Assert.False(V(Gif(g => g[GifGce + 2] = 200)));                         // 확장 하위 블록이 파일 밖 → 이미지 없음
        Assert.True(V(Gif(g => g.InsertRange(GifGce, new byte[] { 0x21, 0xFE, 3, (byte)'a', (byte)'b', (byte)'c', 0 }))));   // 주석 확장 건너뜀
        Assert.True(V(Gif(g => { g[GifGce + 2] = 3; g.RemoveAt(GifGce + 3); })));   // GCE 길이 ≠ 4 = ffmpeg 도 버리고 진행
        Assert.True(V(Gif(g => { g[10] = 0; g.RemoveRange(13, 6); })));        // 전역 팔레트 없음
        Assert.True(V(Gif(g => { g[GifImage + 9] = 0x80; g.InsertRange(GifLzw, new byte[6]); })));   // 지역 팔레트 2색
        Assert.False(V(Gif(g => g[10] = 0x87)));                                // 전역 팔레트 256색 선언 — 파일 밖
        var big = Gif();
        Assert.True(BrandOutro.IsGifStructureValid(big.AsSpan(0, GifGce + 2), 1_000_000));   // 창 밖 = 판정 보류
        Assert.False(BrandOutro.IsLogoFileValid(Bytes("bad.gif", Gif(g => g[GifGce] = 0))));
    }

    // ───────────── ③ WEBP(VP8) 로고 ─────────────

    /// <summary>RFC 6386 7.3 불 인코더(테스트 전용) — VP8 1차 파티션 헤더를 비트 단위로 만든다.</summary>
    private sealed class BoolEncoder
    {
        private readonly List<byte> _out = new();
        private uint _range = 255, _bottom;
        private int _bitCount = 24;

        public BoolEncoder Bit(bool b)
        {
            var split = 1 + (((_range - 1) * 128) >> 8);
            if (b) { _bottom += split; _range -= split; }
            else _range = split;
            while (_range < 128)
            {
                _range <<= 1;
                if ((_bottom & (1u << 31)) != 0)
                {
                    var i = _out.Count - 1;
                    while (i >= 0 && _out[i] == 255) { _out[i] = 0; i--; }
                    _out[i]++;
                }
                _bottom <<= 1;
                if (--_bitCount == 0) { _out.Add((byte)(_bottom >> 24)); _bottom &= (1u << 24) - 1; _bitCount = 8; }
            }
            return this;
        }

        public BoolEncoder Uint(int v, int n)
        {
            for (var i = n - 1; i >= 0; i--) Bit(((v >> i) & 1) != 0);
            return this;
        }

        public byte[] Finish()
        {
            for (var i = 0; i < 32; i++) Bit(false);
            return [.. _out];
        }
    }

    /// <summary>1차 헤더: 색 공간 · 클램핑 · 세그먼트(선택) · 필터 · 레벨 · 선명도 · 루프 필터 델타(선택) · 계수 파티션 log2.</summary>
    private static byte[] FirstPartition(int log2Parts, bool segmentation = false, bool lfDelta = false)
    {
        var e = new BoolEncoder().Bit(false).Bit(false).Bit(segmentation);
        if (segmentation)
        {
            e.Bit(true).Bit(true).Bit(false);                                    // 맵 갱신 · 특성 갱신 · 절대값 아님
            for (var i = 0; i < 4; i++) { e.Bit(true).Uint(i * 9 + 3, 7).Bit(i % 2 == 0); }
            for (var i = 0; i < 4; i++) { e.Bit(i != 2); if (i != 2) e.Uint(i * 7 + 1, 6).Bit(false); }
            for (var i = 0; i < 3; i++) { e.Bit(i != 1); if (i != 1) e.Uint(200 + i, 8); }
        }
        e.Bit(false).Uint(33, 6).Uint(5, 3).Bit(lfDelta);
        if (lfDelta)
        {
            e.Bit(true);
            for (var i = 0; i < 8; i++) { e.Bit(i % 3 != 0); if (i % 3 != 0) e.Uint(i + 10, 6).Bit(i % 2 == 1); }
        }
        return e.Uint(log2Parts, 2).Finish();
    }

    private static byte[] Vp8(byte[] first, byte[] afterFirst, bool keyframe = true, int w = 64, int h = 32, byte[]? startCode = null, int? headerSize = null)
    {
        // 청크 길이가 홀수면 RIFF 패딩 1바이트가 ffmpeg 패킷(= 짝수 길이)에 붙어 마지막 계수 파티션이 된다 → 1차 파티션 안쪽에 0 을 덧대 짝수로 맞춘다
        if (((10 + first.Length + afterFirst.Length) & 1) != 0) first = [.. first, 0];
        var hs = headerSize ?? first.Length;
        var tag = (hs << 5) | 0x10 | (keyframe ? 0 : 1);
        return [(byte)tag, (byte)(tag >> 8), (byte)(tag >> 16), .. startCode ?? [0x9D, 0x01, 0x2A], (byte)w, (byte)(w >> 8), (byte)h, (byte)(h >> 8), .. first, .. afterFirst];
    }

    private static byte[] Riff(string fourcc, byte[] payload, uint? declared = null)
    {
        var size = declared ?? (uint)payload.Length;
        var body = new List<byte>();
        body.AddRange("WEBP"u8.ToArray());
        body.AddRange(Encoding.ASCII.GetBytes(fourcc));
        body.AddRange(BitConverter.GetBytes(size));
        body.AddRange(payload);
        if ((payload.Length & 1) != 0) body.Add(0);
        while (body.Count < 33) body.Add(0);   // 헤더 검사 최소 길이
        return [.. "RIFF"u8.ToArray(), .. BitConverter.GetBytes((uint)body.Count), .. body];
    }

    private static byte[] Sizes(params int[] s) => s.SelectMany(x => new[] { (byte)x, (byte)(x >> 8), (byte)(x >> 16) }).ToArray();

    [Fact]
    public void WebpVp8Header_MatchesFfmpegFrameHeaderFailures()
    {
        static bool V(byte[] b) => BrandOutro.IsWebpStructureValid(b, b.Length);
        var one = FirstPartition(0);
        Assert.True(V(Riff("VP8 ", Vp8(one, [0x55, 0x55]))));                                           // 파티션 1개 · 데이터 있음
        Assert.True(BrandOutro.IsLogoFileValid(Bytes("ok.webp", Riff("VP8 ", Vp8(one, [0x55, 0x55])))));
        Assert.False(V(Riff("VP8 ", Vp8(one, []))));                                                    // 마지막 계수 파티션 0바이트
        Assert.False(V(Riff("VP8 ", Vp8(one, [1], keyframe: false))));                                  // 인터 프레임
        Assert.False(V(Riff("VP8 ", Vp8(one, [1], startCode: [0x9D, 0x01, 0x2B]))));                    // 시작 코드
        Assert.False(V(Riff("VP8 ", Vp8(one, [1], w: 0))));                                              // 가로 0
        Assert.False(V(Riff("VP8 ", Vp8(one, [1], h: 0x4000))));                                         // 14비트 세로 0(배율 비트만)
        Assert.False(V(Riff("VP8 ", Vp8(one, [1], headerSize: 500))));                                  // 1차 파티션 > 데이터
        Assert.False(V(Riff("VP8 ", Vp8(one, [1], headerSize: 0))));                                    // 1차 파티션 0바이트

        // 계수 파티션 8개 — 길이 표(3바이트 × 7)가 없으면 ffmpeg "Invalid partitions"
        var eight = FirstPartition(3);
        Assert.False(V(Riff("VP8 ", Vp8(eight, [1, 2, 3]))));
        Assert.True(V(Riff("VP8 ", Vp8(eight, [.. Sizes(1, 1, 1, 1, 1, 1, 1), 9, 9, 9, 9, 9, 9, 9, 9]))));
        Assert.False(V(Riff("VP8 ", Vp8(eight, [.. Sizes(1, 1, 1, 0, 1, 1, 1), 9, 9, 9, 9, 9, 9, 9, 9]))));   // 0바이트 파티션
        Assert.False(V(Riff("VP8 ", Vp8(eight, [.. Sizes(1, 1, 1, 1, 1, 1, 9), 9, 9, 9, 9, 9, 9, 9, 9]))));   // 길이 합 > 남은 데이터
        Assert.False(V(Riff("VP8 ", Vp8(eight, [.. Sizes(1, 1, 1, 1, 1, 1, 2), 9, 9, 9, 9, 9, 9, 9, 9]))));   // 마지막 파티션 0바이트

        // 세그먼트 · 루프 필터 델타를 모두 읽은 뒤의 파티션 비트 — 파서가 비트 수를 틀리면 파티션 수가 어긋나 판정이 뒤집힌다
        var full = FirstPartition(2, segmentation: true, lfDelta: true);
        Assert.True(V(Riff("VP8 ", Vp8(full, [.. Sizes(2, 2, 2), 7, 7, 7, 7, 7, 7, 7]))));
        Assert.False(V(Riff("VP8 ", Vp8(full, [.. Sizes(2, 2, 2), 7, 7, 7, 7, 7, 7]))));
        Assert.True(V(Riff("VP8 ", Vp8(FirstPartition(1, segmentation: true), [.. Sizes(3), 1, 1, 1, 1]))));
        Assert.True(V(Riff("VP8 ", Vp8(FirstPartition(1, lfDelta: true), [.. Sizes(3), 1, 1, 1, 1]))));

        // 청크 체인
        Assert.False(V(Riff("VP8 ", Vp8(one, [1]), declared: 4000)));                                   // 청크 > 남은 길이
        Assert.True(V(Riff("VP8L", Enumerable.Repeat((byte)0xFF, 40).ToArray())));                       // 무손실 = 헤더 검사까지
        Assert.True(V(Riff("ANIM", new byte[6])));                                                       // VP8 없음(애니메이션 등) = 판정 보류
        var lossy = Riff("VP8 ", Vp8(one, [0x55, 0x55]));
        Assert.True(BrandOutro.IsWebpStructureValid(lossy.AsSpan(0, 24), 1_000_000));                    // 창 밖 = 판정 보류
    }

    // ───────────── ②③ 실 ffmpeg — 검사 판정 ↔ ffmpeg 디코드(프레임 1장) 일치 ─────────────

    private static string? Ff()
    {
        var ff = Environment.GetEnvironmentVariable("PFS_FFMPEG") is { Length: > 0 } env && File.Exists(env) ? env : CliPathResolver.GetExecutablePath("ffmpeg", "ffmpeg.exe");
        return ff is not null && File.Exists(ff) ? ff : null;
    }

    private static async Task<(int Code, string Out)> RunFfAsync(string ff, params string[] args)
    {
        var psi = new ProcessStartInfo(ff) { UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true, CreateNoWindow = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var e = p.StandardError.ReadToEndAsync();
        var o = await p.StandardOutput.ReadToEndAsync();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try { await p.WaitForExitAsync(guard.Token); }
        catch (OperationCanceledException) { p.Kill(entireProcessTree: true); throw; }
        await e;
        return (p.ExitCode, o);
    }

    /// <summary>ffmpeg 가 첫 프레임을 디코드하는가 — 0장이면 아웃트로의 반복 입력(<c>-loop 1</c> · <c>-stream_loop -1</c>)이 끝나지 않는다(19·20차 실측 일치).</summary>
    private static async Task<bool> DecodesAsync(string ff, string path)
    {
        var (_, o) = await RunFfAsync(ff, "-hide_banner", "-loglevel", "quiet", "-i", path, "-frames:v", "1", "-f", "framecrc", "-");
        foreach (var line in o.Split('\n')) if (line.StartsWith("0,", StringComparison.Ordinal)) return true;
        return false;
    }

    /// <summary>
    /// 실 ffmpeg 산출 GIF(정지 · 움직임 · 작은 팔레트) · WEBP(손실 3종 · 알파 · 무손실) 정상본은 전부 통과 · 디코드(오탐 0).
    /// 본문 변형(33바이트 뒤 ~ 끝 12바이트 앞: 쓰레기 4종 · 0xFF · 0 · 뒤 절반 쓰레기 · 임의 16바이트 반전 2종) 전부에 대해
    /// 검사가 막은 파일은 ffmpeg 도 프레임 0장(= 무한 대기)이어야 한다(오탐 0 · 핵심). GIF · 손실 WEBP 의 쓰레기/FF/0 본문은 놓침도 0(전부 사전 차단).
    /// 무손실(VP8L)은 헤더 검사까지라 놓침을 기록만 한다(타임아웃 경로).
    /// </summary>
    [Fact]
    public async Task RealFfmpeg_GifWebp_LogoCheck_NoFalsePositive_BlocksDecodeFailures()
    {
        var ff = Ff();
        if (ff is null) return;
        var bases = new List<(string Name, string Path, bool Modeled)>();
        foreach (var (name, args) in new (string, string[])[]
        {
            ("still.gif", ["-f", "lavfi", "-i", "testsrc2=size=480x240", "-frames:v", "1"]),
            ("anim.gif", ["-f", "lavfi", "-i", "testsrc2=size=320x160:rate=10", "-t", "0.5"]),
            ("small.gif", ["-f", "lavfi", "-i", "color=c=0xFF6A00:s=64x64", "-frames:v", "1"]),
            ("lossy.webp", ["-f", "lavfi", "-i", "testsrc2=size=480x240", "-frames:v", "1", "-c:v", "libwebp"]),
            ("odd.webp", ["-f", "lavfi", "-i", "testsrc2=size=333x101", "-frames:v", "1", "-c:v", "libwebp", "-quality", "40"]),
            ("big.webp", ["-f", "lavfi", "-i", "testsrc2=size=1280x720", "-frames:v", "1", "-c:v", "libwebp", "-quality", "90"]),
            ("alpha.webp", ["-f", "lavfi", "-i", "testsrc2=size=480x240", "-frames:v", "1", "-pix_fmt", "yuva420p", "-c:v", "libwebp"]),
            ("lossless.webp", ["-f", "lavfi", "-i", "testsrc2=size=480x240", "-frames:v", "1", "-c:v", "libwebp", "-lossless", "1"]),
        })
        {
            var p = Path.Combine(_dir, name);
            var (code, _) = await RunFfAsync(ff, ["-y", "-hide_banner", "-loglevel", "error", .. args, p]);
            Assert.Equal(0, code);
            Assert.True(BrandOutro.IsLogoFileValid(p), name + " 정상본 오탐");
            Assert.True(await DecodesAsync(ff, p), name + " 정상본 디코드");
            bases.Add((name, p, !name.StartsWith("lossless", StringComparison.Ordinal)));
        }

        var report = new StringBuilder();
        int blocked = 0, misses = 0;
        var kinds = new[] { "garbage1", "garbage2", "garbage3", "garbage4", "ff", "zero", "half", "flip1", "flip2" };
        for (var bi = 0; bi < bases.Count; bi++)
        {
            var (name, path, modeled) = bases[bi];
            var b = File.ReadAllBytes(path);
            for (var ki = 0; ki < kinds.Length; ki++)
            {
                var kind = kinds[ki];
                var v = (byte[])b.Clone();
                var end = v.Length - BrandOutro.LogoTailBytes;
                var rnd = new Random(20_000 + bi * 100 + ki);   // 고정 시드(재현)
                if (kind.StartsWith("flip", StringComparison.Ordinal))
                    for (var k = 0; k < 16; k++) { var at = rnd.Next(BrandOutro.LogoHeadBytes, end); v[at] ^= (byte)(1 + rnd.Next(255)); }
                else
                    for (var i = kind == "half" ? v.Length / 2 : BrandOutro.LogoHeadBytes; i < end; i++)
                        v[i] = kind switch { "ff" => (byte)0xFF, "zero" => (byte)0, _ => (byte)rnd.Next(256) };
                var file = Bytes("c_" + kind + "_" + name, v);
                var valid = BrandOutro.IsLogoFileValid(file);
                var decodes = await DecodesAsync(ff, file);
                report.Append(name).Append(' ').Append(kind).Append(" valid=").Append(valid).Append(" decodes=").Append(decodes).Append('\n');
                Assert.False(!valid && decodes, name + " " + kind + " — 검사가 막았는데 ffmpeg 는 디코드(오탐)");
                if (!valid) blocked++;
                if (valid && !decodes)
                {
                    misses++;
                    if (modeled && kind is "ff" or "zero" or "garbage1" or "garbage2" or "garbage3" or "garbage4")
                        Assert.Fail(name + " " + kind + " — 본문 전체 손상인데 사전 차단 못 함(타임아웃까지 대기)");
                }
            }
        }
        report.Append("blocked=").Append(blocked.ToString(Inv)).Append(" misses(timeout path)=").Append(misses.ToString(Inv));
        _output.WriteLine(report.ToString());
        Assert.True(blocked > 0);
    }
}
