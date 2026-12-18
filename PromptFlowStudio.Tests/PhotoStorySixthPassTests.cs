using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using PromptFlowStudio.Services.Engines;
using PromptFlowStudio.Services.Render;
using Xunit;

namespace PromptFlowStudio.Tests;

/// <summary>
/// 🔬 포토 스토리 6차 — 🌫 대기 레이어 영구 캐시(같은 조건 재렌더 = 생성 0회) · ♻ 합본 렌더 세그먼트 캐시(입력 컷 내용 키 + 인자).
/// </summary>
[Trait("Category", "FastUnit")]
public sealed class PhotoStorySixthPassTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pfs_photostory_6th_" + Guid.NewGuid().ToString("N"));

    public PhotoStorySixthPassTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static string Graph(string[] args) => args[Array.IndexOf(args, "-filter_complex") + 1];

    private static string[] StillArgs(string image, string output, double sec = 3.0)
    {
        var profile = PhotoStoryRenderProfile.Fast.AsIntermediate();
        var (w, h) = profile.Size(false);
        var look = new PhotoStoryLook(true, true, FilmTexture: true, LightLeak: true) { Atmosphere = true, Bloom = true };
        return PhotoStoryComposer.BuildStillClipArgs(image, "zoom_in", sec, w, h, true, output, profile, false, SubjectFocalPoint.Center, null, look)!;
    }

    private string NewWorkDir()
    {
        var d = Path.Combine(_dir, "work_" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(d);
        return d;
    }

    [Fact]
    public async Task AtmosphereLayer_PersistentCache_SecondRenderReusesWithoutFfmpeg_AndLeavesNoTemp()
    {
        var cache = Path.Combine(_dir, "cuts");
        var calls = 0;
        FfmpegRunner run = (exe, args, ct) =>
        {
            Interlocked.Increment(ref calls);
            File.WriteAllBytes(args[^1], new byte[] { 1, 2, 3 });
            return Task.FromResult(true);
        };
        var a = StillArgs("p.jpg", "o.mp4");
        var source = PhotoStoryAtmosphereLayers.FindSources(Graph(a))[0];
        var cached = Path.Combine(cache, PhotoStoryAtmosphereLayers.LayerFileName(source));

        var first = new PhotoStoryAtmosphereLayers("ffmpeg", NewWorkDir(), run, CancellationToken.None, cache);
        var r1 = await first.RewriteAsync(a);
        await first.DrainAsync();
        Assert.Equal(1, calls);
        Assert.Equal(1, first.Rendered);
        Assert.Equal(0, first.Reused);
        Assert.True(File.Exists(cached));
        Assert.Contains(FFmpegVideoStitchService.EscapeFilterPath(cached), Graph(r1), StringComparison.Ordinal);
        Assert.Single(Directory.GetFiles(cache));   // 임시 렌더본은 교체로 사라짐

        // 다른 렌더(다른 작업 폴더 · 다른 사진) — 같은 해상도 · 길이 · fps 면 ffmpeg 없이 재사용
        var second = new PhotoStoryAtmosphereLayers("ffmpeg", NewWorkDir(), run, CancellationToken.None, cache);
        second.Prime(Graph(StillArgs("q.jpg", "o2.mp4")));
        var r2 = await second.RewriteAsync(StillArgs("q.jpg", "o2.mp4"));
        await second.DrainAsync();
        Assert.Equal(1, calls);
        Assert.Equal(0, second.Rendered);
        Assert.Equal(1, second.Reused);
        Assert.Contains(FFmpegVideoStitchService.EscapeFilterPath(cached), Graph(r2), StringComparison.Ordinal);

        // 길이가 다르면 다른 레이어(키에 길이 포함)
        var third = new PhotoStoryAtmosphereLayers("ffmpeg", NewWorkDir(), run, CancellationToken.None, cache);
        await third.RewriteAsync(StillArgs("q.jpg", "o3.mp4", sec: 4.0));
        Assert.Equal(2, calls);
        Assert.Equal(1, third.Rendered);
    }

    [Fact]
    public async Task AtmosphereLayer_PersistentCache_FailedRenderKeepsCacheClean_AndInlineFallback()
    {
        var cache = Path.Combine(_dir, "cuts_fail");
        FfmpegRunner partial = (exe, args, ct) =>
        {
            File.WriteAllBytes(args[^1], new byte[] { 9 });   // 반쪽 출력 후 실패
            return Task.FromResult(false);
        };
        var a = StillArgs("p.jpg", "o.mp4");
        var layers = new PhotoStoryAtmosphereLayers("ffmpeg", NewWorkDir(), partial, CancellationToken.None, cache);
        Assert.Same(a, await layers.RewriteAsync(a));   // 인라인 geq 폴백
        await layers.DrainAsync();
        Assert.Empty(Directory.GetFiles(cache));        // 반쪽 레이어가 캐시에 남지 않음

        // 빈 캐시 파일(손상)은 재사용하지 않고 다시 렌더
        var source = PhotoStoryAtmosphereLayers.FindSources(Graph(a))[0];
        File.WriteAllBytes(Path.Combine(cache, PhotoStoryAtmosphereLayers.LayerFileName(source)), Array.Empty<byte>());
        var calls = 0;
        FfmpegRunner ok = (exe, args, ct) => { Interlocked.Increment(ref calls); File.WriteAllBytes(args[^1], new byte[] { 1 }); return Task.FromResult(true); };
        var again = new PhotoStoryAtmosphereLayers("ffmpeg", NewWorkDir(), ok, CancellationToken.None, cache);
        await again.RewriteAsync(a);
        Assert.Equal(1, calls);
        Assert.Equal(0, again.Reused);
    }

    [Fact]
    public void LayerFileName_IncludesSchema_ButKeepsShape()
    {
        const string src = "color=c=black:s=240x134:r=24:d=4,format=yuv420p,geq=lum='1':cb=128:cr=128";
        Assert.Matches("^atmo_[0-9a-f]{16}\\.nut$", PhotoStoryAtmosphereLayers.LayerFileName(src));
        Assert.NotEqual(PhotoStoryAtmosphereLayers.LayerFileName(src), PhotoStoryAtmosphereLayers.LayerFileName(src.Replace("d=4", "d=5", StringComparison.Ordinal)));
        Assert.Equal("pfs-atmo-v1", PhotoStoryAtmosphereLayers.LayerSchema);
    }

    [Fact]
    public void SegmentKey_IgnoresSessionPaths_TracksInputContentAndArgs()
    {
        string[] Args(string a, string b, string o, string extra = "crf=17") => ["-i", a, "-i", b, "-filter_complex", "xfade " + extra, o];
        var k1 = PhotoStoryCutCache.ComputeSegmentKey(Args(@"C:\w1\photo_03.mp4", @"C:\w1\photo_04.mp4", @"C:\s1\x.motion3.ts"),
                                                      new[] { @"C:\w1\photo_03.mp4", @"C:\w1\photo_04.mp4" }, new[] { "ka", "kb" }, @"C:\s1\x.motion3.ts");
        var k2 = PhotoStoryCutCache.ComputeSegmentKey(Args(@"D:\w2\photo_03.mp4", @"D:\w2\photo_04.mp4", @"D:\s2\y.motion3.ts"),
                                                      new[] { @"D:\w2\photo_03.mp4", @"D:\w2\photo_04.mp4" }, new[] { "ka", "kb" }, @"D:\s2\y.motion3.ts");
        Assert.NotNull(k1);
        Assert.Equal(k1, k2);   // 작업 폴더 · 세션 경로가 달라도 같은 내용 · 같은 인자 = 같은 키
        Assert.Matches("^[0-9a-f]{64}$", k1!);
        Assert.NotEqual(k1, PhotoStoryCutCache.ComputeSegmentKey(Args("a", "b", "o"), new[] { "a", "b" }, new[] { "ka", "kc" }, "o"));               // 입력 내용 변경
        Assert.NotEqual(k1, PhotoStoryCutCache.ComputeSegmentKey(Args("a", "b", "o", "crf=18"), new[] { "a", "b" }, new[] { "ka", "kb" }, "o"));   // 인자 변경
        Assert.NotEqual(k1, PhotoStoryCutCache.ComputeSegmentKey(Args("a", "b", "o"), new[] { "a", "b" }, new[] { "kb", "ka" }, "o"));               // 입력 순서
        Assert.Null(PhotoStoryCutCache.ComputeSegmentKey(Args("a", "b", "o"), new[] { "a", "b" }, new string?[] { "ka", null }, "o"));            // 내용 보증 불가 입력
        Assert.Null(PhotoStoryCutCache.ComputeSegmentKey(Args("a", "b", "o"), Array.Empty<string>(), Array.Empty<string?>(), "o"));
    }

    [Fact]
    public void SegmentStoreRestore_RoundTrip_AndTrimCountsSegmentsAndLayers()
    {
        var cache = Path.Combine(_dir, "cuts_trim");
        var seg = Path.Combine(_dir, "seg.ts");
        File.WriteAllBytes(seg, new byte[] { 1, 2, 3, 4 });
        var key = new string('a', 64);
        Assert.True(PhotoStoryCutCache.Store(cache, key, seg, PhotoStoryCutCache.SegmentExtension));
        Assert.True(File.Exists(Path.Combine(cache, key + PhotoStoryCutCache.SegmentExtension)));
        Assert.False(File.Exists(PhotoStoryCutCache.EntryPath(cache, key)));   // 컷(.mp4) 항목과 섞이지 않음
        var back = Path.Combine(_dir, "back.ts");
        Assert.True(PhotoStoryCutCache.TryRestore(cache, key, back, PhotoStoryCutCache.SegmentExtension));
        Assert.Equal(File.ReadAllBytes(seg), File.ReadAllBytes(back));
        Assert.False(PhotoStoryCutCache.TryRestore(cache, key, back));   // 컷 조회는 세그먼트를 보지 않음

        File.WriteAllBytes(Path.Combine(cache, "atmo_0123456789abcdef.nut"), new byte[] { 5 });
        File.WriteAllBytes(PhotoStoryCutCache.EntryPath(cache, new string('b', 64)), new byte[] { 6 });
        var old = DateTime.UtcNow.AddHours(-2);
        File.SetLastWriteTimeUtc(Path.Combine(cache, key + PhotoStoryCutCache.SegmentExtension), old);
        Assert.Equal(1, PhotoStoryCutCache.Trim(cache, maxBytes: 1 << 20, maxFiles: 2));   // 3개(컷 · 세그먼트 · 레이어) 중 가장 오래된 세그먼트 1개
        Assert.False(File.Exists(Path.Combine(cache, key + PhotoStoryCutCache.SegmentExtension)));
        Assert.True(File.Exists(Path.Combine(cache, "atmo_0123456789abcdef.nut")));
    }
}
