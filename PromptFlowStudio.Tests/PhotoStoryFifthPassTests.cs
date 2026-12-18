using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PromptFlowStudio.Services.Engines;
using PromptFlowStudio.Services.Render;
using Xunit;

namespace PromptFlowStudio.Tests;

/// <summary>
/// 🔬 포토 스토리 5차 — 🌫 대기 레이어 1회 선렌더(컷마다 같은 geq 재계산 제거 · 출력 프레임 동일) · 컷 동시 렌더 상한.
/// </summary>
[Trait("Category", "FastUnit")]
[Collection("SerialHeavyFfmpeg")]
public sealed class PhotoStoryFifthPassTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pfs_photostory_5th_" + Guid.NewGuid().ToString("N"));

    public PhotoStoryFifthPassTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static string Graph(string[] args) => args[Array.IndexOf(args, "-filter_complex") + 1];

    private static PhotoStoryLook AtmoLook(bool atmosphere) => new PhotoStoryLook(true, true, FilmTexture: true, LightLeak: true) { Atmosphere = atmosphere, Bloom = true };

    private static string[] StillArgs(PhotoStoryLook look, string image = "p.jpg", string output = "o.mp4", double sec = 3.0)
    {
        var profile = PhotoStoryRenderProfile.Fast.AsIntermediate();
        var (w, h) = profile.Size(false);
        return PhotoStoryComposer.BuildStillClipArgs(image, "zoom_in", sec, w, h, true, output, profile, false, SubjectFocalPoint.Center, null, look)!;
    }

    [Fact]
    public void FindSources_MatchesCompiledAtmosphereChain_AndNothingWhenOff()
    {
        var on = PhotoStoryAtmosphereLayers.FindSources(Graph(StillArgs(AtmoLook(true))));
        Assert.Single(on);
        Assert.StartsWith("color=c=black:s=", on[0], StringComparison.Ordinal);
        Assert.Contains(MotionFilterCompiler.AtmosphereExpr(3.0), on[0], StringComparison.Ordinal);
        Assert.EndsWith(":cb=128:cr=128", on[0], StringComparison.Ordinal);
        Assert.Empty(PhotoStoryAtmosphereLayers.FindSources(Graph(StillArgs(AtmoLook(false)))));
        Assert.Empty(PhotoStoryAtmosphereLayers.FindSources(null));

        // 사진 · 초점과 무관 — 같은 길이 · 해상도면 컷이 달라도 같은 체인(= 렌더당 1회로 충분)
        var other = PhotoStoryAtmosphereLayers.FindSources(Graph(StillArgs(AtmoLook(true), "q.jpg", "o2.mp4")));
        Assert.Equal(on[0], other[0]);
        Assert.NotEqual(on[0], PhotoStoryAtmosphereLayers.FindSources(Graph(StillArgs(AtmoLook(true), sec: 4.0)))[0]);
    }

    [Fact]
    public void LayerArgs_AreLosslessRawvideoOfTheSameLavfiChain()
    {
        const string src = "color=c=black:s=240x134:r=24:d=4,format=yuv420p,geq=lum='1':cb=128:cr=128";
        var a = PhotoStoryAtmosphereLayers.BuildLayerArgs(src, "x.nut");
        Assert.Equal(src, a[Array.IndexOf(a, "-i") + 1]);
        Assert.Equal("lavfi", a[Array.IndexOf(a, "-i") - 1]);
        Assert.Equal("rawvideo", a[Array.IndexOf(a, "-c:v") + 1]);
        Assert.Equal("x.nut", a[^1]);
        Assert.Equal(PhotoStoryAtmosphereLayers.LayerFileName(src), PhotoStoryAtmosphereLayers.LayerFileName(src));
        Assert.Matches("^atmo_[0-9a-f]{16}\\.nut$", PhotoStoryAtmosphereLayers.LayerFileName(src));
    }

    [Fact]
    public async Task Rewrite_RendersOncePerChain_SwapsToMovieSource_AndKeepsOtherArgs()
    {
        var calls = 0;
        FfmpegRunner run = (exe, args, ct) =>
        {
            Interlocked.Increment(ref calls);
            File.WriteAllBytes(args[^1], new byte[] { 1 });
            return Task.FromResult(true);
        };
        var layers = new PhotoStoryAtmosphereLayers("ffmpeg", _dir, run, CancellationToken.None);
        var a1 = StillArgs(AtmoLook(true));
        var a2 = StillArgs(AtmoLook(true), "q.jpg", "o2.mp4");
        layers.Prime(Graph(a1));
        var r1 = await layers.RewriteAsync(a1);
        var r2 = await layers.RewriteAsync(a2);
        await layers.DrainAsync();
        Assert.Equal(1, calls);
        Assert.Equal(1, layers.Rendered);
        Assert.Equal(2, layers.Rewritten);
        Assert.Empty(PhotoStoryAtmosphereLayers.FindSources(Graph(r1)));
        Assert.Contains("movie=filename='", Graph(r1), StringComparison.Ordinal);
        Assert.Contains(PhotoStoryAtmosphereLayers.LayerFileName(PhotoStoryAtmosphereLayers.FindSources(Graph(a1))[0]), Graph(r2), StringComparison.Ordinal);
        Assert.Equal(a1.Length, r1.Length);
        for (var i = 0; i < a1.Length; i++) if (a1[i] != Graph(a1)) Assert.Equal(a1[i], r1[i]);   // 그래프 외 인자 불변
        Assert.Contains(MotionFilterCompiler.AtmosphereExpr(3.0), Graph(a1), StringComparison.Ordinal);   // 원본 인자(캐시 키 입력)는 건드리지 않는다
    }

    [Fact]
    public async Task Rewrite_FailedPrerender_FallsBackToInlineGeq_AndNoSourceIsNoOp()
    {
        FfmpegRunner fail = (exe, args, ct) => Task.FromResult(false);
        var layers = new PhotoStoryAtmosphereLayers("ffmpeg", _dir, fail, CancellationToken.None);
        var a = StillArgs(AtmoLook(true));
        Assert.Same(a, await layers.RewriteAsync(a));
        var plain = StillArgs(AtmoLook(false));
        Assert.Same(plain, await layers.RewriteAsync(plain));
        Assert.Equal(0, layers.Rendered);
        Assert.Equal(0, layers.Rewritten);

        FfmpegRunner throws = (exe, args, ct) => throw new IOException("disk");
        var l2 = new PhotoStoryAtmosphereLayers("ffmpeg", _dir, throws, CancellationToken.None);
        Assert.Same(a, await l2.RewriteAsync(a));
        await l2.DrainAsync();
    }

    [Fact]
    public void Service_LayerPrerender_DefaultsOnlyForDefaultRunner_AndCutLimitOverride()
    {
        FfmpegRunner run = (exe, args, ct) => Task.FromResult(true);
        Assert.False(new PhotoStoryService(() => "ffmpeg", run, null).PrerenderAtmosphereLayers);
        Assert.True(new PhotoStoryService().PrerenderAtmosphereLayers);
        Assert.Equal(0, new PhotoStoryService().CutRenderLimit);
    }

    // ───────────── 실 ffmpeg — 선렌더 레이어 컷 = 인라인 geq 컷(프레임 MD5 동일) ─────────────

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
        await o;
        return (p.ExitCode, await e);
    }

    private static string[] ToFrameMd5(string[] args, string md5Path)
    {
        // 인코딩 없이 필터 출력 프레임 자체를 비교 — -map 뒤 출력 옵션을 framemd5 로 교체
        var at = Array.IndexOf(args, "-map");
        var head = args.Take(at + 2).ToList();
        head.AddRange(["-frames:v", args[Array.IndexOf(args, "-frames:v") + 1], "-f", "framemd5", md5Path]);
        return head.ToArray();
    }

    [Fact]
    public async Task RealFfmpeg_PrerenderedAtmosphereLayer_CutFramesBitExact()
    {
        var ff = Ffmpeg();
        if (ff is null) return;
        var photo = Path.Combine(_dir, "photo.jpg");
        var mk = await RunAsync(ff, ["-y", "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "testsrc2=size=2016x1512:rate=1", "-vf", "hue=h=120", "-frames:v", "1", "-q:v", "2", photo]);
        Assert.True(mk.Code == 0, mk.Err);
        var args = StillArgs(AtmoLook(true), photo, Path.Combine(_dir, "cut.mp4"));
        FfmpegRunner run = async (exe, a, ct) => (await RunAsync(exe, a)).Code == 0;
        var layers = new PhotoStoryAtmosphereLayers(ff, _dir, run, CancellationToken.None);
        var rewritten = await layers.RewriteAsync(args);
        Assert.Equal(1, layers.Rendered);
        Assert.NotSame(args, rewritten);

        string inline = Path.Combine(_dir, "inline.md5"), layer = Path.Combine(_dir, "layer.md5");
        var r1 = await RunAsync(ff, ToFrameMd5(args, inline));
        Assert.True(r1.Code == 0, r1.Err);
        var r2 = await RunAsync(ff, ToFrameMd5(rewritten, layer));
        Assert.True(r2.Code == 0, r2.Err);
        string[] f1 = File.ReadAllLines(inline).Where(l => !l.StartsWith('#')).ToArray(), f2 = File.ReadAllLines(layer).Where(l => !l.StartsWith('#')).ToArray();
        Assert.Equal(MotionFilterCompiler.StillFrameCount(3.0, MotionFilterCompiler.StandardFps), f1.Length);
        Assert.Equal(f1, f2);
    }
}
