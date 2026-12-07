using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using PromptFlowStudio.Services.Engines;
using PromptFlowStudio.Services.Render;
using Xunit;

namespace PromptFlowStudio.Tests;

/// <summary>
/// 저사양 렌더 병목 해소 과제 — 실제 ffmpeg/ffprobe 실측(없으면 생략 · <c>PFS_FFMPEG</c> 로 경로 지정 · NVENC 항목은 GPU 가 없으면 생략).
///   ▸ 🗂 통합 프로브 1회로 해상도·규격·길이를 모두 얻는지 · 재질의가 캐시에서 나오는지.
///   ▸ ⚡ h264_nvenc 로 만든 세그먼트와 libx264 세그먼트를 섞어 concat copy 해도 끝까지 디코딩되는지(하이브리드 합본 전제).
///   ▸ 🛟 NVENC 가 거부하는 입력에서 같은 작업이 libx264 로 구제되는지.
/// 다중 프로세스 실측이라 병렬 풀 밖(<c>SerialHeavyFfmpeg</c>)에서 단독 실행한다.
/// </summary>
[Trait("Category", "FastUnit")]
[Collection("SerialHeavyFfmpeg")]
public sealed class LowSpecNvencRealFfmpegTests : IDisposable
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pfs_lowspec_real_" + Guid.NewGuid().ToString("N"));
    private readonly Xunit.Abstractions.ITestOutputHelper _output;

    public LowSpecNvencRealFfmpegTests(Xunit.Abstractions.ITestOutputHelper output)
    {
        _output = output;
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static string? Ffmpeg()
    {
        if (Environment.GetEnvironmentVariable("PFS_FFMPEG") is { Length: > 0 } env && File.Exists(env)) return env;
        return CliPathResolver.GetExecutablePath("ffmpeg", "ffmpeg.exe");
    }

    private static async Task<(int Code, string Err)> RunAsync(string exe, IReadOnlyList<string> args)
    {
        var psi = new ProcessStartInfo(exe) { UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true, CreateNoWindow = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var o = p.StandardOutput.ReadToEndAsync();
        var e = p.StandardError.ReadToEndAsync();
        await p.WaitForExitAsync();
        _ = await o;
        return (p.ExitCode, await e);
    }

    private static async Task<bool> RealRunner(string exe, IReadOnlyList<string> args, CancellationToken ct) => (await RunAsync(exe, args)).Code == 0;

    private async Task<string> MakeClipAsync(string ff, string name, string source)
    {
        var path = Path.Combine(_dir, name);
        var (code, err) = await RunAsync(ff, ["-y", "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", source, "-c:v", "libx264", "-preset", "veryfast", "-crf", "20", "-pix_fmt", "yuv420p", "-an", path]);
        Assert.True(code == 0, err);
        return path;
    }

    /// <summary>실제 GPU 로 NVENC 가 되는지(목록 + 1프레임 실검증) — 안 되면 NVENC 항목 생략.</summary>
    private static async Task<HardwareAccelDetector?> RealNvencAsync(string ff)
    {
        var d = new HardwareAccelDetector(() => ff);
        return await d.DetectAsync() == GpuEncoderVendor.Nvenc ? d : null;
    }

    [Fact]
    public async Task RealFfprobe_UnifiedProbe_ReturnsResolutionSpecAndDuration_ThenServesFromCache()
    {
        var ff = Ffmpeg();
        if (ff is null) return;
        var clip = await MakeClipAsync(ff, "probe.mp4", "testsrc2=size=640x360:rate=24:duration=2");
        var cache = new MediaProbeCache();

        var sw = Stopwatch.StartNew();
        var first = await cache.GetAsync(ff, clip);
        var coldMs = sw.Elapsed.TotalMilliseconds;
        sw.Restart();
        var second = await cache.GetAsync(ff, clip);
        var warmMs = sw.Elapsed.TotalMilliseconds;

        Assert.NotNull(first);
        Assert.Equal(640, first!.Probe!.Width);
        Assert.Equal(360, first.Probe.Height);
        Assert.Equal(24, first.Probe.Fps, 2);
        Assert.False(first.Probe.HasAudio);
        Assert.Equal("h264", first.Spec!.VideoCodec);
        Assert.Equal("yuv420p", first.Spec.PixFmt);
        Assert.Null(first.Spec.AudioCodec);
        Assert.InRange(first.DurationSec!.Value, 1.9, 2.1);
        Assert.Same(first, second);
        Assert.Equal((1L, 1L), (cache.Misses, cache.Hits));
        _output.WriteLine("ffprobe 1회 " + coldMs.ToString("0.0", Inv) + " ms · 캐시 적중 " + warmMs.ToString("0.000", Inv) + " ms (종전: 파일당 ffprobe 3회)");
    }

    [Fact]
    public async Task RealNvenc_SegmentsMixedWithLibx264_ConcatCopyDecodesCleanly()
    {
        var ff = Ffmpeg();
        if (ff is null) return;
        var detector = await RealNvencAsync(ff);
        if (detector is null) { _output.WriteLine("NVENC 사용 불가 — 생략"); return; }

        var a = await MakeClipAsync(ff, "a.mp4", "testsrc2=size=640x360:rate=24:duration=2");
        var b = await MakeClipAsync(ff, "b.mp4", "smptebars=size=640x360:rate=24:duration=2");
        var segA = Path.Combine(_dir, "a.ts");
        var segB = Path.Combine(_dir, "b.ts");
        var gpu = new GpuEncodeRunner(detector, RealRunner, enabled: true);

        var sw = Stopwatch.StartNew();
        Assert.True(await gpu.RunAsync(ff, MotionFilterCompiler.BuildStandardSegmentArgs(a, null, 640, 360, includeAudio: false, segA), CancellationToken.None));
        var gpuMs = sw.Elapsed.TotalMilliseconds;
        Assert.Equal(1, gpu.GpuRuns);
        Assert.Equal(0, gpu.CpuFallbacks);
        sw.Restart();
        Assert.True(await RealRunner(ff, MotionFilterCompiler.BuildStandardSegmentArgs(b, null, 640, 360, includeAudio: false, segB), CancellationToken.None));   // libx264 세그먼트
        var cpuMs = sw.Elapsed.TotalMilliseconds;

        var list = Path.Combine(_dir, "concat.txt");
        File.WriteAllText(list, "file '" + segA.Replace('\\', '/') + "'\nfile '" + segB.Replace('\\', '/') + "'\n");
        var merged = Path.Combine(_dir, "merged.mp4");
        Assert.True(await RealRunner(ff, MotionFilterCompiler.BuildHybridConcatArgs(list, merged), CancellationToken.None));

        // 끝까지 디코딩 — 인코더가 섞인 경계에서 오류가 한 줄도 없어야 한다
        var (code, err) = await RunAsync(ff, ["-v", "error", "-i", merged, "-f", "null", "-"]);
        Assert.True(code == 0 && string.IsNullOrWhiteSpace(err), err);
        var info = await new MediaProbeCache().GetAsync(ff, merged);
        Assert.Equal("h264", info!.Spec!.VideoCodec);
        Assert.Equal(24, info.Probe!.Fps, 2);
        Assert.InRange(info.DurationSec!.Value, 3.9, 4.1);
        _output.WriteLine("세그먼트 인코딩 h264_nvenc " + gpuMs.ToString("0", Inv) + " ms · libx264 " + cpuMs.ToString("0", Inv) + " ms · 혼합 concat copy 디코딩 오류 0");
    }

    [Fact]
    public async Task RealNvenc_EncoderRejectsInput_SameJobIsRescuedOnLibx264()
    {
        var ff = Ffmpeg();
        if (ff is null) return;
        var detector = await RealNvencAsync(ff);
        if (detector is null) { _output.WriteLine("NVENC 사용 불가 — 생략"); return; }

        // 폭 8192 — H.264 NVENC 한도를 넘어 GPU 인코딩이 거부되는 입력(드라이버가 받아 주면 GPU 로 끝난다 · 어느 쪽이든 결과물은 나와야 한다)
        var outPath = Path.Combine(_dir, "wide.mp4");
        string[] args = ["-y", "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "color=c=red:s=8192x144:d=0.5:r=24",
                         "-c:v", "libx264", "-preset", "veryfast", "-crf", "20", "-pix_fmt", "yuv420p", "-an", outPath];
        var runner = new GpuEncodeRunner(detector, RealRunner, enabled: true);

        Assert.True(await runner.RunAsync(ff, args, CancellationToken.None));

        Assert.True(File.Exists(outPath) && new FileInfo(outPath).Length > 0);
        Assert.Equal(1, runner.GpuRuns + runner.CpuFallbacks);
        var info = await new MediaProbeCache().GetAsync(ff, outPath);
        Assert.Equal(8192, info!.Probe!.Width);
        _output.WriteLine(runner.CpuFallbacks == 1 ? "NVENC 거부 → libx264 폴백으로 구제" : "이 드라이버는 폭 8192 를 NVENC 로 인코딩함(폴백 미발생)");
    }
}
