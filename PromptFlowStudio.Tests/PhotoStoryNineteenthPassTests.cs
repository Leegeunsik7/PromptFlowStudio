using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PromptFlowStudio.Services.Engines;
using PromptFlowStudio.Services.Render;
using Xunit;

namespace PromptFlowStudio.Tests;

/// <summary>
/// 📸 포토 스토리 19차 — ⚡ 아웃트로 · 합본 경로 속도.
/// ① GPU 길이 라우팅: 아웃트로 인자(본편 + 로고 <c>-loop 1 -t 1.5</c> · 무음 <c>-t 1.5</c>)를 1.5초 단편으로 오인해 본편 전체 재인코딩이 libx264 로 빠지던 결함(실측 7.3초 → NVENC 1.4초).
/// ② 아웃트로 ON + BGM 에서도 BGM 오디오를 번인 · 아웃트로와 동시에 마스터(계획 = 본편 + 1.5초) → 실측 길이가 허용오차 안이면 무손실 먹스, 아니면 종전 직렬.
/// ③ 로고 검사: PNG 는 파일 1회 순차 읽기 · JPEG/BMP 는 앞부분 창 구조 검사로 본문 쓰레기(ffmpeg 무한 대기)를 사전 차단.
/// </summary>
public sealed class PhotoStoryNineteenthPassTests : IDisposable
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pfs_photostory_19th_" + Guid.NewGuid().ToString("N"));
    private readonly Xunit.Abstractions.ITestOutputHelper _output;

    public PhotoStoryNineteenthPassTests(Xunit.Abstractions.ITestOutputHelper output)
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

    // ───────────── ① GPU 길이 라우팅 ─────────────

    private static string[] EncodeArgs(params string[] head)
        => [.. head, "-c:v", "libx264", "-preset", "fast", "-crf", "18", "-pix_fmt", "yuv420p", "out.mp4"];

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void OutroArgs_AreNotReadAsShortClip(bool logo, bool audio)
    {
        var args = FFmpegVideoStitchService.BuildBrandOutroArgs("main.mp4", logo ? "logo.png" : null, 1920, 1080, 24, audio, null, null, null, "main.mp4.outro.mp4");
        Assert.Null(GpuEncodeRunner.ExplicitOutputSeconds(args));   // 본편 길이는 인자에 없다 → 실측 합산으로
    }

    [Fact]
    public void ExplicitOutputSeconds_UnboundedVideoInput_Only()
    {
        Assert.Null(GpuEncodeRunner.ExplicitOutputSeconds(EncodeArgs("-i", "a.mp4", "-loop", "1", "-t", "5", "-i", "logo.png")));
        Assert.Null(GpuEncodeRunner.ExplicitOutputSeconds(EncodeArgs("-loop", "1", "-t", "1.5", "-i", "logo.png", "-i", "main.mov")));
        // 종전 그대로 — 사진 루프 · 정지 이미지 보조 입력 · lavfi · 오디오 · 출력 -t 우선 · 프레임 수
        Assert.Equal(4.0, GpuEncodeRunner.ExplicitOutputSeconds(EncodeArgs("-loop", "1", "-t", "4", "-i", "p.jpg")));
        Assert.Equal(3.0, GpuEncodeRunner.ExplicitOutputSeconds(EncodeArgs("-loop", "1", "-t", "3", "-i", "p.jpg", "-i", "p.depth.png")));
        Assert.Equal(3.0, GpuEncodeRunner.ExplicitOutputSeconds(EncodeArgs("-f", "lavfi", "-t", "2", "-i", "anullsrc", "-loop", "1", "-t", "3", "-i", "p.jpg")));
        Assert.Equal(3.0, GpuEncodeRunner.ExplicitOutputSeconds(EncodeArgs("-loop", "1", "-t", "3", "-i", "p.jpg", "-t", "120", "-i", "bgm.mp3")));
        Assert.Equal(12.0, GpuEncodeRunner.ExplicitOutputSeconds(EncodeArgs("-i", "main.mp4", "-loop", "1", "-t", "1.5", "-i", "logo.png", "-t", "12")));
        Assert.Equal(3.0, GpuEncodeRunner.ExplicitOutputSeconds(EncodeArgs("-i", "main.mp4", "-loop", "1", "-t", "1.5", "-i", "logo.png", "-frames:v", "72", "-r", "24")));
        Assert.Null(GpuEncodeRunner.ExplicitOutputSeconds(EncodeArgs("-i", "a.mp4")));
    }

    [Fact]
    public async Task OutroEncode_RoutesToNvenc_WhenMainIsLong()
    {
        var calls = new List<string[]>();
        var probed = new List<string>();
        var detector = new HardwareAccelDetector(static () => "ffmpeg",
            (_, _) => Task.FromResult<string?>(" V....D h264_nvenc NVIDIA NVENC H.264 encoder (codec h264)\n V....D libx264 libx264 H.264 / AVC\n"), (_, _, _) => Task.FromResult(true));
        var runner = new GpuEncodeRunner(detector, (_, a, _) => { calls.Add(a.ToArray()); return Task.FromResult(true); }, enabled: true,
            (_, input, _) => { probed.Add(input); return Task.FromResult<double?>(input == "main.mp4" ? 23.7 : null); });
        var args = FFmpegVideoStitchService.BuildBrandOutroArgs("main.mp4", "logo.png", 1920, 1080, 24, true, null, null, null, "main.mp4.outro.mp4");
        Assert.True(await runner.RunAsync("ffmpeg", args, CancellationToken.None));
        Assert.Contains("h264_nvenc", calls[^1]);
        Assert.DoesNotContain("libx264", calls[^1]);
        Assert.Equal(new[] { "main.mp4" }, probed);   // 본편 하나로 임계치 확인 — 로고 · lavfi 는 프로브하지 않음
        Assert.Equal(0L, runner.ShortClipCpuRuns);
    }

    // ───────────── ② 아웃트로 + BGM 병렬 오디오 ─────────────

    private sealed record StitchRun(VideoStitchResult Result, List<string[]> Calls, string Output);

    private async Task<StitchRun> StitchWithOutroBgmAsync(string tag, double finalDurationSec, bool parallelOutroAudio = true, bool outroFails = false)
    {
        var dir = Path.Combine(_dir, tag);
        Directory.CreateDirectory(dir);
        var c1 = Path.Combine(dir, "c1.mp4"); File.WriteAllText(c1, "v1");
        var c2 = Path.Combine(dir, "c2.mp4"); File.WriteAllText(c2, "v2");
        var bgm = Path.Combine(dir, "bgm.wav"); File.WriteAllText(bgm, "riff");
        var output = Path.Combine(dir, "full.mp4");
        var calls = new List<string[]>();
        var svc = new FFmpegVideoStitchService(() => "ffmpeg", (_, a, _) =>
        {
            var arr = a.ToArray();
            lock (calls) calls.Add(arr);
            if (outroFails && arr[^1].EndsWith(FFmpegVideoStitchService.OutroTempSuffix, StringComparison.Ordinal)) return Task.FromResult(false);
            if (arr[^1] != "-") File.WriteAllText(arr[^1], "out");
            return Task.FromResult(true);
        }, (_, _, _) => Task.FromResult<StitchProbe?>(new StitchProbe(1920, 1080, HasAudio: false, Fps: 24)))
        {
            DurationProber = (_, v, _) => Task.FromResult<double?>(string.Equals(Path.GetFullPath(v), Path.GetFullPath(output), StringComparison.OrdinalIgnoreCase) ? finalDurationSec : 5),
            BrandOutroProvider = () => new BrandOutro(null, "ANG", "19차"),
            OutroFontResolver = static () => null,
            SubtitleFontResolver = static () => null,
            SubtitlePostProcessorOverride = new PromptFlowStudio.Services.Export.SubtitlePostProcessor(Path.Combine(dir, "no_dict.json")),
            ParallelOutroAudio = parallelOutroAudio,
        };
        var r = await svc.StitchCutsAsync([new StitchCut(c1, 5, "첫 컷 자막"), new StitchCut(c2, 5, "둘째 컷 자막")], output, null, null, new StitchBgm(bgm),
                                          burnSubtitles: true, videoFilter: null);
        return new StitchRun(r, calls, output);
    }

    private static int IndexOf(List<string[]> calls, string suffix) => calls.FindIndex(a => a[^1].EndsWith(suffix, StringComparison.OrdinalIgnoreCase));

    private static string? ValueAfter(string[] a, string flag)
    {
        var i = Array.IndexOf(a, flag);
        return i >= 0 && i + 1 < a.Length ? a[i + 1] : null;
    }

    [Fact]
    public async Task OutroBgm_AudioMasteredInParallel_MuxedLosslessAfterOutro()
    {
        var run = await StitchWithOutroBgmAsync("par", 11.5);
        Assert.True(run.Result.Ok, run.Result.Message);
        Assert.True(run.Result.OutroAppended);
        var audio = IndexOf(run.Calls, FFmpegVideoStitchService.BgmAudioTempSuffix);
        var burn = IndexOf(run.Calls, FFmpegVideoStitchService.SubtitleTempSuffix);
        var outro = IndexOf(run.Calls, FFmpegVideoStitchService.OutroTempSuffix);
        var mux = IndexOf(run.Calls, FFmpegVideoStitchService.BgmMuxTempSuffix);
        Assert.True(audio >= 0 && burn > audio && outro > burn && mux > outro, string.Join(" | ", run.Calls.Select(a => Path.GetFileName(a[^1]))));
        Assert.Contains("11.5", string.Join(" ", run.Calls[audio]), StringComparison.Ordinal);          // 계획 길이 = 본편 10 + 1.5
        Assert.Equal("11.5", ValueAfter(run.Calls[mux], "-t"));                                              // 먹스는 실측 길이
        Assert.Equal(-1, IndexOf(run.Calls, FFmpegVideoStitchService.BgmTempSuffix));                        // 종전 직렬 믹스 없음
        Assert.False(File.Exists(run.Calls[audio][^1]));                                                     // 오디오 임시 파일 정리
        Assert.Contains("🏁 브랜드 아웃트로 1.5초(BGM 연장·페이드아웃)", run.Result.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("BGM 생략", run.Result.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0.04, true)]    // 1프레임 안 = 병렬 먹스
    [InlineData(0.3, false)]    // 허용오차 밖 = 버리고 종전 직렬(실측 길이 정렬)
    [InlineData(-0.3, false)]
    public async Task OutroBgm_MeasuredDrift_DecidesParallelOrSerial(double drift, bool parallel)
    {
        var run = await StitchWithOutroBgmAsync("drift" + (drift * 100).ToString("0", Inv), 11.5 + drift);
        Assert.True(run.Result.Ok, run.Result.Message);
        var audio = IndexOf(run.Calls, FFmpegVideoStitchService.BgmAudioTempSuffix);
        Assert.True(audio >= 0);
        Assert.Equal(parallel, IndexOf(run.Calls, FFmpegVideoStitchService.BgmMuxTempSuffix) >= 0);
        var serial = IndexOf(run.Calls, FFmpegVideoStitchService.BgmTempSuffix);
        Assert.Equal(!parallel, serial > IndexOf(run.Calls, FFmpegVideoStitchService.OutroTempSuffix));
        Assert.False(File.Exists(run.Calls[audio][^1]));                                                     // 버린 오디오도 정리
        Assert.Contains("🏁 브랜드 아웃트로 1.5초(BGM 연장·페이드아웃)", run.Result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OutroBgm_ParallelOff_Is18thSerialPath()
    {
        var run = await StitchWithOutroBgmAsync("off", 11.5, parallelOutroAudio: false);
        Assert.True(run.Result.Ok, run.Result.Message);
        Assert.Equal(-1, IndexOf(run.Calls, FFmpegVideoStitchService.BgmAudioTempSuffix));
        Assert.Equal(-1, IndexOf(run.Calls, FFmpegVideoStitchService.BgmMuxTempSuffix));
        Assert.True(IndexOf(run.Calls, FFmpegVideoStitchService.BgmTempSuffix) > IndexOf(run.Calls, FFmpegVideoStitchService.OutroTempSuffix));
    }

    [Fact]
    public async Task OutroBgm_OutroFails_DiscardsParallelAudio_SerialMixOnMainLength()
    {
        var run = await StitchWithOutroBgmAsync("fail", 10, outroFails: true);
        Assert.True(run.Result.Ok, run.Result.Message);                                                      // 부분 구제
        Assert.False(run.Result.OutroAppended);
        var audio = IndexOf(run.Calls, FFmpegVideoStitchService.BgmAudioTempSuffix);
        Assert.True(audio >= 0);
        Assert.False(File.Exists(run.Calls[audio][^1]));
        Assert.Equal(-1, IndexOf(run.Calls, FFmpegVideoStitchService.BgmMuxTempSuffix));
        Assert.True(IndexOf(run.Calls, FFmpegVideoStitchService.BgmTempSuffix) > IndexOf(run.Calls, FFmpegVideoStitchService.OutroTempSuffix));
        Assert.Contains("브랜드 아웃트로 생략(ffmpeg 합성 실패)", run.Result.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("BGM 생략", run.Result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ParallelOutroAudio_DefaultOn_ToleranceAboutOneFrame()
    {
        Assert.True(new FFmpegVideoStitchService().ParallelOutroAudio);
        Assert.InRange(FFmpegVideoStitchService.ParallelOutroAudioToleranceSec, 1.0 / 24, 0.06);
    }

    // ───────────── ③ 로고 검사 — JPEG/BMP 구조 · 파일 1회 ─────────────

    private static void Seg(List<byte> b, byte marker, int payload, byte fill = 0x11)
    {
        b.AddRange([0xFF, marker, (byte)((payload + 2) >> 8), (byte)(payload + 2)]);
        for (var i = 0; i < payload; i++) b.Add(fill);
    }

    /// <summary>최소 JPEG 마커 체인 — SOI · APP0 · DQT · SOF0 · DHT · SOS · 엔트로피(FF00 포함) · EOI.</summary>
    private static byte[] Jpeg(Action<List<byte>>? afterApp0 = null, bool sof = true, bool sosBeforeSof = false)
    {
        var b = new List<byte> { 0xFF, 0xD8 };
        Seg(b, 0xE0, 14);
        afterApp0?.Invoke(b);
        Seg(b, 0xDB, 65);
        if (sosBeforeSof) Seg(b, 0xDA, 10);
        if (sof) Seg(b, 0xC0, 15);
        Seg(b, 0xC4, 29);
        Seg(b, 0xDA, 10);
        b.AddRange([0x12, 0x34, 0xFF, 0x00, 0x56, 0x78, 0x9A, 0xBC]);
        b.AddRange([0xFF, 0xD9]);
        return [.. b];
    }

    private static bool JpegOk(byte[] j) => BrandOutro.IsJpegStructureValid(j, j.Length);

    [Fact]
    public void JpegStructure_ValidChains_Pass()
    {
        Assert.True(JpegOk(Jpeg()));
        Assert.True(JpegOk(Jpeg(b => b.AddRange([0x00, 0x00, 0x00]))));          // 마커 사이 군더더기(ffmpeg 처럼 건너뜀)
        Assert.True(JpegOk(Jpeg(b => b.AddRange([0xFF, 0xFF]))));                // 채움 바이트
        Assert.True(JpegOk(Jpeg(b => Seg(b, 0xE1, 1000))));                     // EXIF 등 APPn
        var prog = Jpeg();
        prog[Array.IndexOf(prog, (byte)0xC0)] = 0xC2;                            // 프로그레시브 SOF2
        Assert.True(JpegOk(prog));
    }

    [Fact]
    public void JpegStructure_BrokenChains_Rejected()
    {
        Assert.False(JpegOk(Jpeg(sof: false)));                                  // SOF 없이 SOS
        Assert.False(JpegOk(Jpeg(sosBeforeSof: true)));                          // SOS 가 SOF 보다 먼저
        Assert.False(JpegOk(Jpeg(b => b.AddRange([0xFF, 0xD9]))));                // SOS 전 EOI
        Assert.False(JpegOk(Jpeg(b => b.AddRange([0xFF, 0xD8]))));                // SOS 전 SOI
        Assert.False(JpegOk(Jpeg(b => b.AddRange([0xFF, 0xE2, 0x00, 0x01]))));    // 길이 < 2
        Assert.False(JpegOk(Jpeg(b => b.AddRange([0xFF, 0xE2, 0x7F, 0xFF]))));    // 길이가 파일 밖
        Assert.False(JpegOk([0xFF, 0xD8, 0xFF, 0xE0, .. Enumerable.Repeat((byte)'A', 60), 0xFF, 0xD9]));   // 17·18차 실측 패턴
        var j = Jpeg();
        Assert.False(BrandOutro.IsJpegStructureValid(j.AsSpan(0, 3), j.Length));
    }

    [Fact]
    public void JpegStructure_BeyondWindow_Deferred_NoFalsePositive()
    {
        // 창(256KB) 안에 SOS 가 없는 큰 APPn 묶음 — 판정 보류 = 통과(종전 동작)
        var big = new List<byte> { 0xFF, 0xD8 };
        for (var i = 0; i < 5; i++) Seg(big, (byte)(0xE1 + i), 65533);
        var tailPart = Jpeg();
        big.AddRange(tailPart.AsSpan(2).ToArray());
        var bytes = big.ToArray();
        Assert.True(bytes.Length > BrandOutro.LogoScanWindowBytes);
        Assert.True(BrandOutro.IsLogoFileValid(Bytes("big_app.jpg", bytes)));
    }

    /// <summary>최소 BMP — 14 파일 헤더 + DIB(40 · 또는 12) + 화소.</summary>
    private static byte[] Bmp(int w = 4, int h = 2, ushort bpp = 24, uint comp = 0, uint colors = 0, int dib = 40, uint? offOverride = null, int trimPixels = 0)
    {
        var stride = (w * bpp + 31) / 32 * 4;
        var palette = bpp <= 8 ? (int)(colors == 0 ? 1u << bpp : colors) * 4 : 0;
        var off = 14 + dib + palette;
        var size = off + stride * Math.Abs(h) - trimPixels;
        var b = new byte[size];
        b[0] = (byte)'B'; b[1] = (byte)'M';
        BitConverter.GetBytes((uint)size).CopyTo(b, 2);
        BitConverter.GetBytes(offOverride ?? (uint)off).CopyTo(b, 10);
        BitConverter.GetBytes((uint)dib).CopyTo(b, 14);
        if (dib == 12)
        {
            BitConverter.GetBytes((ushort)w).CopyTo(b, 18); BitConverter.GetBytes((short)h).CopyTo(b, 20);
            BitConverter.GetBytes((ushort)1).CopyTo(b, 22); BitConverter.GetBytes(bpp).CopyTo(b, 24);
        }
        else
        {
            BitConverter.GetBytes(w).CopyTo(b, 18); BitConverter.GetBytes(h).CopyTo(b, 22);
            BitConverter.GetBytes((ushort)1).CopyTo(b, 26); BitConverter.GetBytes(bpp).CopyTo(b, 28);
            BitConverter.GetBytes(comp).CopyTo(b, 30); BitConverter.GetBytes(colors).CopyTo(b, 46);
        }
        return b;
    }

    private static bool BmpOk(byte[] b) => BrandOutro.IsBmpStructureValid(b, b.Length);

    [Fact]
    public void BmpStructure_ValidHeaders_Pass()
    {
        Assert.True(BmpOk(Bmp()));
        Assert.True(BmpOk(Bmp(h: -2)));                                         // 위→아래 저장
        Assert.True(BmpOk(Bmp(bpp: 32, comp: 3)));                              // BITFIELDS
        Assert.True(BmpOk(Bmp(bpp: 8)));                                        // 팔레트 256
        Assert.True(BmpOk(Bmp(bpp: 8, colors: 16)));
        Assert.True(BmpOk(Bmp(bpp: 1)));
        Assert.True(BmpOk(Bmp(dib: 12)));                                       // OS/2 코어 헤더
        Assert.True(BmpOk(Bmp(bpp: 8, comp: 1, trimPixels: 4)));                // RLE8 — 압축 길이는 헤더로 판정 안 함
    }

    [Fact]
    public void BmpStructure_CorruptFields_Rejected()
    {
        Assert.False(BmpOk(Bmp(comp: 0xA5000000)));                             // 압축 필드 쓰레기(19차 실측 무한 대기 패턴)
        Assert.False(BmpOk(Bmp(bpp: 8, colors: 0xFFFFFFFF)));                   // 팔레트 수 쓰레기
        Assert.False(BmpOk(Bmp(bpp: 7)));
        Assert.False(BmpOk(Bmp(dib: 41)));
        Assert.False(BmpOk(Bmp(offOverride: 10)));                              // 오프셋이 헤더 안
        Assert.False(BmpOk(Bmp(offOverride: 1_000_000)));                       // 오프셋이 파일 밖
        Assert.False(BmpOk(Bmp(trimPixels: 4)));                                // 화소가 파일보다 김(잘림)
        Assert.False(BmpOk(Bmp(w: 0)));
        Assert.False(BmpOk(Bmp(h: 0)));
        var p = Bmp(); BitConverter.GetBytes((ushort)2).CopyTo(p, 26);
        Assert.False(BmpOk(p));                                                 // 평면 ≠ 1
    }

    [Fact]
    public void LogoFile_PngStillReadOnce_ResultsUnchanged()
    {
        // 18차 픽스처(정상 · 잘림 · IDAT 손상)와 같은 결과 — 읽기 경로만 1회로
        var png = File.ReadAllBytes(Bytes("seed.png", PngFixture()));
        Assert.True(BrandOutro.IsLogoFileValid(Bytes("ok.png", png)));
        Assert.False(BrandOutro.IsLogoFileValid(Bytes("trunc.png", png.AsSpan(0, png.Length - 1).ToArray())));
        var bad = (byte[])png.Clone();
        bad[45] ^= 0xFF;                                                        // IDAT 데이터(CRC 불일치)
        Assert.False(BrandOutro.IsLogoFileValid(Bytes("idat.png", bad)));
        Assert.True(BrandOutro.IsLogoFileValid(Bytes("ok.jpg", Jpeg())));
        Assert.True(BrandOutro.IsLogoFileValid(Bytes("ok.bmp", Bmp())));
        Assert.False(BrandOutro.IsLogoFileValid(Bytes("bad.bmp", Bmp(comp: 0xA5000000))));
    }

    private static byte[] PngFixture()
    {
        var b = new List<byte> { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
        PhotoStoryEighteenthPassTests.Chunk(b, "IHDR", [0, 0, 0, 4, 0, 0, 0, 2, 8, 2, 0, 0, 0]);
        PhotoStoryEighteenthPassTests.Chunk(b, "IDAT", PhotoStoryEighteenthPassTests.Zlib(new byte[2 * (1 + 4 * 3)]));
        PhotoStoryEighteenthPassTests.Chunk(b, "IEND", []);
        return [.. b];
    }

    // ───────────── 실 ffmpeg — 정상 로고 오탐 0 · 손상 본문 판정 = ffmpeg 실측 ─────────────

    private static string? Ff()
    {
        var ff = Environment.GetEnvironmentVariable("PFS_FFMPEG") is { Length: > 0 } env && File.Exists(env) ? env : CliPathResolver.GetExecutablePath("ffmpeg", "ffmpeg.exe");
        return ff is not null && File.Exists(ff) ? ff : null;
    }

    private static async Task<int> RunFfAsync(string ff, params string[] args)
    {
        var psi = new ProcessStartInfo(ff) { UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true, CreateNoWindow = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var e = p.StandardError.ReadToEndAsync();
        await p.StandardOutput.ReadToEndAsync();
        await p.WaitForExitAsync();
        await e;
        return p.ExitCode;
    }

    /// <summary>
    /// 실 ffmpeg 산출 JPEG(4:2:0 · 4:2:2 · 4:4:4 · 회색) · BMP(bgr24 · bgra · pal8 · gray · monob · rgb555) · WEBP 정상본 전부 통과(오탐 0).
    /// 본문 변형(33바이트 뒤 ~ 끝 12바이트 앞): 쓰레기 · 0xFF · 0 · 뒤 절반 쓰레기 — 19차 실측에서 ffmpeg <c>-loop 1</c> 이 멈춘 조합(JPEG 쓰레기/FF/0 · BMP 쓰레기/FF)만 차단,
    /// ffmpeg 가 디코드한 조합(JPEG 뒤 절반 · BMP 0/뒤 절반 · WEBP 쓰레기/0/뒤 절반)은 통과. WEBP FF(멈춤)는 20차 VP8 헤더 검사로 차단.
    /// 정상본 검사 비용도 기록한다(PNG 와 같은 자릿수).
    /// </summary>
    [Fact]
    public async Task RealFfmpeg_JpegBmpWebp_NormalPass_CorruptBodyMatchesFfmpegHang()
    {
        var ff = Ff();
        if (ff is null) return;
        var normals = new List<string>();
        foreach (var (ext, fmt) in new[] { ("jpg", "yuvj420p"), ("jpg", "yuvj422p"), ("jpg", "yuvj444p"), ("jpg", "gray"),
                                          ("bmp", "bgr24"), ("bmp", "bgra"), ("bmp", "pal8"), ("bmp", "gray"), ("bmp", "monob"), ("bmp", "rgb555le"),
                                          ("webp", "yuv420p"), ("png", "rgba") })
        {
            var p = Path.Combine(_dir, "n_" + fmt + "." + ext);
            string[] codec = ext == "webp" ? ["-c:v", "libwebp"] : [];
            Assert.Equal(0, await RunFfAsync(ff, ["-y", "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "testsrc2=size=333x101", "-frames:v", "1", "-pix_fmt", fmt, .. codec, p]));
            Assert.True(BrandOutro.IsLogoFileValid(p), ext + " " + fmt);
            normals.Add(p);
        }

        var rnd = new Random(19);
        foreach (var ext in new[] { "jpg", "bmp", "webp" })
        {
            var ok = Path.Combine(_dir, "base." + ext);
            string[] codec = ext == "webp" ? ["-c:v", "libwebp"] : [];
            Assert.Equal(0, await RunFfAsync(ff, ["-y", "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "testsrc2=size=480x240", "-frames:v", "1", .. codec, ok]));
            var b = File.ReadAllBytes(ok);
            foreach (var kind in new[] { "garbage", "ff", "zero", "half" })
            {
                var v = (byte[])b.Clone();
                var from = kind == "half" ? v.Length / 2 : BrandOutro.LogoHeadBytes;
                for (var i = from; i < v.Length - BrandOutro.LogoTailBytes; i++) v[i] = kind switch { "ff" => (byte)0xFF, "zero" => (byte)0, _ => (byte)rnd.Next(256) };
                // 20차 — WEBP FF(ffmpeg "Invalid partitions" 멈춤)도 VP8 헤더 검사로 차단
                var expectBlocked = (ext, kind) is ("jpg", "garbage" or "ff" or "zero") or ("bmp", "garbage" or "ff") or ("webp", "ff");
                Assert.True(expectBlocked != BrandOutro.IsLogoFileValid(Bytes("c_" + kind + "." + ext, v)), ext + " " + kind);
            }
        }

        var sw = Stopwatch.StartNew();
        const int Rounds = 200;
        for (var r = 0; r < Rounds; r++) foreach (var p in normals) Assert.True(BrandOutro.IsLogoFileValid(p));
        _output.WriteLine("IsLogoFileValid avg=" + (sw.Elapsed.TotalMilliseconds / (Rounds * normals.Count)).ToString("0.000", Inv) + "ms per file (" + normals.Count.ToString(Inv) + " formats)");
    }
}
