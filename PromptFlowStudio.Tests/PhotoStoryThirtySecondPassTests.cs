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
using PromptFlowStudio.Services.Storyboard;
using Xunit;

namespace PromptFlowStudio.Tests;

/// <summary>
/// 📸 포토 스토리 32차 — ① 🔗 공동 분석 주입점(<see cref="PhotoStoryService.JointAnalyzer"/> · 주입 실행기 = E2E 벤치도 공동 경로) · 실행 수 보고
/// ② 🗂 깊이 맵 캐시 규약(<see cref="DepthSidecarStore"/> — 원본 폴더 불변 · 내용 지문 이름) · 사이드카 공급자의 캐시 조회 · 🧠 휴리스틱 깊이 맵 생성기.
/// 이 클래스는 가짜 실행기 · 순수 함수만 — 실 ffmpeg 실측은 <see cref="PhotoStoryThirtySecondPassRealFfmpegTests"/>.
/// </summary>
[Trait("Category", "FastUnit")]
public sealed class PhotoStoryThirtySecondPassTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pfs_photostory_32nd_" + Guid.NewGuid().ToString("N"));

    public PhotoStoryThirtySecondPassTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private string Text(string name, string content)
    {
        var p = Path.Combine(_dir, name);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        File.WriteAllText(p, content);
        return p;
    }

    private static readonly FfmpegProber Probe1080 = (_, _, _) => Task.FromResult<StitchProbe?>(new StitchProbe(1920, 1080, HasAudio: false, Fps: 24));

    private static Func<BrandOutro?, FFmpegVideoStitchService> Stitcher(FfmpegRunner runner)
        => outro => new FFmpegVideoStitchService(() => "ffmpeg", runner, Probe1080)
        {
            StreamSpecProber = static (_, _, _) => Task.FromResult<StitchStreamSpec?>(new StitchStreamSpec("h264", "yuv420p", null, 0, 0)),
            BrandOutroProvider = () => outro, OutroFontResolver = static () => null,
            SubtitlePostProcessorOverride = new PromptFlowStudio.Services.Export.SubtitlePostProcessor(Path.Combine(Path.GetTempPath(), "pfs_no_dict_" + Guid.NewGuid().ToString("N") + ".json")),
        };

    private static FfmpegRunner Recorder(List<string[]> calls) => (_, args, _) =>
    {
        var a = args.ToArray();
        lock (calls) calls.Add(a);
        File.WriteAllText(a[^1], "out");
        return Task.FromResult(true);
    };

    // ───────────── 1. 🔗 공동 분석 주입점 ─────────────

    private PhotoStoryProject AnalyzedProject(string tag)
    {
        var p = new PhotoStoryProject { Title = "32차", BrandOutro = false, TransitionSfx = false, AutoColorHarmonize = true, SubjectFraming = true };
        for (var i = 0; i < 3; i++) p.Cards.Add(new PhotoStoryCard { ImagePath = Text(tag + i.ToString(CultureInfo.InvariantCulture) + ".jpg", tag + "-" + i.ToString(CultureInfo.InvariantCulture)), DurationSec = 2 });
        return p;
    }

    [Fact]
    public async Task InjectedJointAnalyzer_RunsOncePerPhoto_OnAnInjectedRunner_AndFeedsBothStages()
    {
        var calls = new List<string[]>();
        var joint = 0;
        var focal = new SubjectFocalPoint(0.25, 0.4, 1.5, 0.9);
        var svc = new PhotoStoryService(() => "ffmpeg", Recorder(calls), Stitcher(Recorder(calls)))
        {
            JointAnalyzer = (_, _, _, _) =>
            {
                Interlocked.Increment(ref joint);
                return Task.FromResult(new PhotoStoryJointResult(focal, new SceneToneStats(0.5, 0.2, 0.5, 0.5, 0.5, 0.3)));
            },
        };
        var project = AnalyzedProject("j");
        var r = await svc.RenderAsync(project, Path.Combine(_dir, "j", "o.mp4"), null, null);
        Assert.True(r.Ok, r.Message);
        Assert.Equal(3, joint);                        // 사진당 1회(색조 단계 + 컷 렌더 단계가 결과 공유)
        Assert.Equal(3, svc.LastJointAnalysisRuns);

        // 피사체 결과가 컷 렌더에 실렸다 — 같은 구성에서 정중앙 결과를 준 렌더와 사진 컷 인자가 다르다
        static string Cut(List<string[]> c) => string.Join("\n", c.Where(static a => a.Any(static s => s.EndsWith("photo_00.mp4", StringComparison.Ordinal))).Select(static a => string.Join(" ", a.Select(static s => s.Contains("photo_00.mp4", StringComparison.Ordinal) ? "<out>" : s))));
        var centerCalls = new List<string[]>();
        var center = new PhotoStoryService(() => "ffmpeg", Recorder(centerCalls), Stitcher(Recorder(centerCalls)))
        {
            JointAnalyzer = (_, _, _, _) => Task.FromResult(new PhotoStoryJointResult(SubjectFocalPoint.Center, new SceneToneStats(0.5, 0.2, 0.5, 0.5, 0.5, 0.3))),
        };
        Assert.True((await center.RenderAsync(project, Path.Combine(_dir, "j", "o.mp4"), null, null)).Ok);
        var again = new List<string[]>();
        var center2 = new PhotoStoryService(() => "ffmpeg", Recorder(again), Stitcher(Recorder(again))) { JointAnalyzer = center.JointAnalyzer };
        Assert.True((await center2.RenderAsync(project, Path.Combine(_dir, "j", "o.mp4"), null, null)).Ok);
        Assert.NotEqual("", Cut(calls));
        Assert.Equal(Cut(centerCalls), Cut(again));   // 대조군 — 같은 분석 결과면 컷 인자가 같다(작업 폴더 이름 등이 차이를 만들지 않음)
        Assert.NotEqual(Cut(calls), Cut(centerCalls));
    }

    [Fact]
    public async Task SeparateInjectedAnalyzers_StillWinOverTheJointAnalyzer()
    {
        var calls = new List<string[]>();
        int joint = 0, focalRuns = 0;
        var svc = new PhotoStoryService(() => "ffmpeg", Recorder(calls), Stitcher(Recorder(calls)))
        {
            FocalAnalyzer = (_, _, _, _) => { Interlocked.Increment(ref focalRuns); return Task.FromResult<SubjectFocalPoint?>(SubjectFocalPoint.Center); },
            JointAnalyzer = (_, _, _, _) => { Interlocked.Increment(ref joint); return Task.FromResult(default(PhotoStoryJointResult)); },
        };
        var r = await svc.RenderAsync(AnalyzedProject("s"), Path.Combine(_dir, "s", "o.mp4"), null, null);
        Assert.True(r.Ok, r.Message);
        Assert.Equal(0, joint);
        Assert.Equal(3, focalRuns);
        Assert.Equal(0, svc.LastJointAnalysisRuns);

        // 주입 실행기 + 공동 분석기 없음 = 종전(분석 생략 · 0회)
        var plain = new PhotoStoryService(() => "ffmpeg", Recorder(calls), Stitcher(Recorder(calls)));
        Assert.True((await plain.RenderAsync(AnalyzedProject("p"), Path.Combine(_dir, "p", "o.mp4"), null, null)).Ok);
        Assert.Equal(0, plain.LastJointAnalysisRuns);
        Assert.Null(plain.JointAnalyzer);
    }

    // ───────────── 2. 🗂 깊이 맵 캐시 규약 ─────────────

    [Theory]
    [InlineData("sha256:0123456789abcdef0123456789abcdef|12345", "depth_0123456789abcdef0123456789abcdef_12345.depth.png")]
    [InlineData("sha256:0123456789ABCDEF0123456789abcdef|1", null)]     // 대문자 = 지문 형식 아님
    [InlineData("sha256:0123|1", null)]                                  // 길이 불일치
    [InlineData("sha256:0123456789abcdef0123456789abcdef|", null)]
    [InlineData("sha256:0123456789abcdef0123456789abcdef|1/2", null)]   // 경로 문자 차단
    [InlineData("md5:0123456789abcdef0123456789abcdef|1", null)]
    [InlineData("C:\\X.JPG|1|2", null)]
    public void DepthCacheFileName_FollowsTheContentFingerprint_Only(string fingerprint, string? expected)
        => Assert.Equal(expected, DepthSidecarStore.FileNameFromFingerprint(fingerprint));

    [Fact]
    public void DepthCachePath_IsTheSameForTheSameContent_AnywhereOnDisk_AndChangesWithContent()
    {
        var cache = Path.Combine(_dir, "depthcache");
        var a = Text("a/IMG_1.jpg", "same-bytes");
        var b = Text("b/renamed.jpg", "same-bytes");
        var c = Text("c/IMG_1.jpg", "other-bytes");
        var pa = DepthSidecarStore.CachePathFor(cache, a);
        Assert.NotNull(pa);
        Assert.Equal(pa, DepthSidecarStore.CachePathFor(cache, b));       // 이름 · 폴더 무관
        Assert.NotEqual(pa, DepthSidecarStore.CachePathFor(cache, c));    // 내용이 다르면 다른 파일
        Assert.StartsWith(cache, pa, StringComparison.Ordinal);
        Assert.EndsWith(DepthSidecarStore.FileSuffix, pa, StringComparison.Ordinal);
        Assert.Null(DepthSidecarStore.CachePathFor(null, a));
        Assert.Null(DepthSidecarStore.CachePathFor(cache, Path.Combine(_dir, "missing.jpg")));
        Assert.Null(DepthSidecarStore.FindCached(cache, a));              // 아직 없음
    }

    [Fact]
    public void DepthCacheDir_HonoursTheEnvironmentOverride()
    {
        var before = Environment.GetEnvironmentVariable(DepthSidecarStore.DirEnvVar);
        try
        {
            Environment.SetEnvironmentVariable(DepthSidecarStore.DirEnvVar, _dir);
            Assert.Equal(Path.GetFullPath(_dir), DepthSidecarStore.DefaultDir());
            Environment.SetEnvironmentVariable(DepthSidecarStore.DirEnvVar, null);
            var d = DepthSidecarStore.DefaultDir();
            Assert.NotNull(d);
            Assert.EndsWith(Path.Combine("PromptFlowStudio", "depth-maps"), d, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("photostory-cuts", d, StringComparison.OrdinalIgnoreCase);   // 컷 캐시 LRU 정리 대상 밖
        }
        finally { Environment.SetEnvironmentVariable(DepthSidecarStore.DirEnvVar, before); }
    }

    [Fact]
    public async Task SidecarProvider_PrefersTheAdjacentSidecar_ThenTheCache_AndKeepsTheOldBehaviourWithoutACache()
    {
        var cache = Path.Combine(_dir, "pc");
        var photo = Text("ph/IMG_9.jpg", "photo-9");
        var cached = DepthSidecarStore.CachePathFor(cache, photo)!;
        Directory.CreateDirectory(cache);
        File.WriteAllBytes(cached, PhotoStoryEleventhPassTests.Png(64, 48));

        var withCache = new SidecarDepthMapProvider(cache);
        Assert.Equal(cached, await withCache.TryGetDepthMapAsync("ffmpeg", photo, _dir, CancellationToken.None));
        Assert.Null(await new SidecarDepthMapProvider().TryGetDepthMapAsync("ffmpeg", photo, _dir, CancellationToken.None));   // 캐시 없음 = 종전(사진 옆만)
        Assert.Null(await withCache.TryGetDepthMapAsync("ffmpeg", photo, _dir, new CancellationToken(true)));

        var adjacent = Path.Combine(_dir, "ph", "IMG_9.depth.png");
        File.WriteAllBytes(adjacent, PhotoStoryEleventhPassTests.Png(32, 24));
        Assert.Equal(Path.GetFullPath(adjacent), await withCache.TryGetDepthMapAsync("ffmpeg", photo, _dir, CancellationToken.None));   // 사진 옆(사람 · 모델이 둔 것) 우선
        Assert.Equal(PhotoStoryDepthSource.Sidecar, PhotoStoryDeliveryGate.DepthSourceOf(withCache));   // 칩 구분 불변
        Assert.Equal(DepthSidecarStore.DefaultDir(), SidecarDepthMapProvider.Instance.CacheDir);
    }

    [Fact]
    public async Task Render_UsesTheCachedDepthMap_InsteadOfTheEllipse_WithoutTouchingThePhotoFolder()
    {
        var cache = Path.Combine(_dir, "rc");
        var p = new PhotoStoryProject { Title = "32차 깊이", BrandOutro = false, TransitionSfx = false, AutoColorHarmonize = false, SubjectFraming = false, DualLayerParallax = true };
        var photos = Path.Combine(_dir, "외관촬영");
        for (var i = 0; i < 2; i++)
        {
            var img = Text(Path.Combine("외관촬영", "IMG_" + i.ToString(CultureInfo.InvariantCulture) + ".jpg"), "exterior-" + i.ToString(CultureInfo.InvariantCulture));
            p.Cards.Add(new PhotoStoryCard { ImagePath = img, MotionKey = "parallax", DurationSec = 3 });
            Directory.CreateDirectory(cache);
            File.WriteAllBytes(DepthSidecarStore.CachePathFor(cache, img)!, PhotoStoryEleventhPassTests.Png(112, 86));
        }
        var before = Directory.GetFiles(photos).OrderBy(static f => f, StringComparer.Ordinal).ToArray();
        var calls = new List<string[]>();
        var svc = new PhotoStoryService(() => "ffmpeg", Recorder(calls), Stitcher(Recorder(calls))) { DepthMaskProvider = new SidecarDepthMapProvider(cache) };
        var r = await svc.RenderAsync(p, Path.Combine(_dir, "out", "o.mp4"), null, null);
        Assert.True(r.Ok, r.Message);
        var cuts = calls.Where(static a => a.Any(static s => s.Contains("movie=filename=", StringComparison.Ordinal))).ToList();
        Assert.Equal(2, cuts.Count);                                           // 두 패럴랙스 컷 모두 깊이 맵 마스크(타원 geq 아님)
        Assert.All(cuts, static a => Assert.Contains(a, static s => s.Contains(DepthSidecarStore.FilePrefix, StringComparison.Ordinal)));
        Assert.Contains("🧠 깊이 맵 2.5D 2컷", r.Message, StringComparison.Ordinal);
        Assert.Equal(before, Directory.GetFiles(photos).OrderBy(static f => f, StringComparer.Ordinal).ToArray());   // 원본 폴더 불변
    }

    [Fact]
    public void HeuristicDepthArgs_DecodeOnce_AndWriteOneGrayPng()
    {
        var args = HeuristicDepthMapGenerator.BuildArgs("in.jpg", "out.png");
        var graph = args[Array.IndexOf(args, "-filter_complex") + 1];
        Assert.Single(args, static a => a == "-i");
        Assert.StartsWith("[0:v]scale=" + HeuristicDepthMapGenerator.Width.ToString(CultureInfo.InvariantCulture) + ":-2:flags=area,format=gray,", graph, StringComparison.Ordinal);
        Assert.Contains("sobel", graph, StringComparison.Ordinal);            // 디테일 밀도
        Assert.Contains("geq=lum='255*Y/H'", graph, StringComparison.Ordinal); // 지면 경사(아래 = 가까움)
        Assert.EndsWith("format=gray[hdo]", graph, StringComparison.Ordinal);
        Assert.Equal(("1", "png", "out.png"), (args[Array.IndexOf(args, "-frames:v") + 1], args[Array.IndexOf(args, "-c:v") + 1], args[^1]));
    }

    [Fact]
    public async Task HeuristicGenerate_NeverOverwritesAnExistingMap_AndFailsSoftly()
    {
        var cache = Path.Combine(_dir, "gc");
        var photo = Text("g/IMG_1.jpg", "g-1");
        var adjacent = Path.Combine(_dir, "g", "IMG_1_depth.png");
        File.WriteAllBytes(adjacent, PhotoStoryEleventhPassTests.Png(40, 30));
        // 사진 옆 사이드카가 있으면 ffmpeg 를 부르지 않고 그 경로(존재하지 않는 실행 파일로 확인)
        Assert.Equal(Path.GetFullPath(adjacent), await HeuristicDepthMapGenerator.GenerateAsync(Path.Combine(_dir, "no-ffmpeg.exe"), photo, cache));
        Assert.Null(await HeuristicDepthMapGenerator.GenerateAsync("ffmpeg", Path.Combine(_dir, "missing.jpg"), cache));
        Assert.Null(await HeuristicDepthMapGenerator.GenerateAsync("ffmpeg", photo, null));
        File.Delete(adjacent);
        Assert.Null(await HeuristicDepthMapGenerator.GenerateAsync(Path.Combine(_dir, "no-ffmpeg.exe"), photo, cache));   // 실행 실패 = null(타원 폴백)
        Assert.True(!Directory.Exists(cache) || Directory.GetFiles(cache).Length == 0);                                   // 임시 파일 남김 없음

        var batch = await HeuristicDepthMapGenerator.GenerateAllAsync(Path.Combine(_dir, "no-ffmpeg.exe"), [photo], cache);
        Assert.Equal(new DepthSidecarBatch(0, 0, 1), batch);
    }
}

/// <summary>
/// 📸 32차 실 ffmpeg 실측(없으면 생략 · <c>PFS_FFMPEG</c>) — 휴리스틱 깊이 맵(디테일 · 아래쪽 = 밝음) · 생성 맵으로 패럴랙스 컷 렌더 성공(프레임 수 불변) ·
/// opt-in 도구(<c>PFS_DEPTH_GEN</c> = 사진 폴더 → 깊이 맵 캐시 일괄 생성 · 원본 폴더 불변).
/// </summary>
[Trait("Category", "FastUnit")]
[Collection("SerialHeavyFfmpeg")]
public sealed class PhotoStoryThirtySecondPassRealFfmpegTests : IDisposable
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pfs_photostory_32nd_real_" + Guid.NewGuid().ToString("N"));
    private readonly Xunit.Abstractions.ITestOutputHelper _output;

    public PhotoStoryThirtySecondPassRealFfmpegTests(Xunit.Abstractions.ITestOutputHelper output)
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
        await o;
        return (p.ExitCode, await e);
    }

    [Fact]
    [Trait("Speed", "Slow")]
    public async Task RealFfmpeg_HeuristicDepth_IsBrighterOnTheDetailedLowerHalf_AndDrivesAParallaxCut()
    {
        if (Ffmpeg() is not { } ff) return;
        // 위 = 평평한 하늘색(먼 배경) · 아래 = 질감 많은 패턴(가까운 피사체)
        var photo = Path.Combine(_dir, "IMG_0001.jpg");
        var mk = await RunAsync(ff, ["-y", "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "color=c=0x87a8d0:s=1600x600", "-f", "lavfi", "-i", "testsrc2=s=1600x600",
                                     "-filter_complex", "[0:v][1:v]vstack=inputs=2", "-frames:v", "1", "-q:v", "2", photo]);
        Assert.True(mk.Code == 0, mk.Err);
        var cache = Path.Combine(_dir, "depth-maps");
        var map = await HeuristicDepthMapGenerator.GenerateAsync(ff, photo, cache);
        Assert.NotNull(map);
        Assert.Equal(DepthSidecarStore.CachePathFor(cache, photo), map);
        Assert.True(DepthMapInspector.TryInspect(map, out var info));
        Assert.Equal((HeuristicDepthMapGenerator.Width, 384, "png", 1), (info.Width, info.Height, info.Format, info.Channels));   // 4:3 비율 유지 · 회색조
        Assert.Single(Directory.GetFiles(cache));                                                                                 // 임시 파일 정리

        var raw = Path.Combine(_dir, "d.gray");
        var rr = await RunAsync(ff, ["-y", "-hide_banner", "-loglevel", "error", "-i", map!, "-f", "rawvideo", "-pix_fmt", "gray", raw]);
        Assert.True(rr.Code == 0, rr.Err);
        var px = await File.ReadAllBytesAsync(raw);
        double Mean(int y0, int y1)
        {
            double s = 0;
            for (var y = y0; y < y1; y++) for (var x = 0; x < info.Width; x++) s += px[y * info.Width + x];
            return s / ((y1 - y0) * info.Width);
        }
        double top = Mean(20, 150), bottom = Mean(234, 364);
        _output.WriteLine("heuristic depth top/bottom " + top.ToString("0.0", Inv) + "/" + bottom.ToString("0.0", Inv));
        Assert.True(bottom - top >= 60, "질감 많은 아래쪽이 가깝게(밝게) 나와야 합니다: " + top.ToString(Inv) + " vs " + bottom.ToString(Inv));

        // 두 번째 호출 = 캐시 적중(같은 파일 · 다시 만들지 않음)
        var stamp = File.GetLastWriteTimeUtc(map!);
        Assert.Equal(map, await HeuristicDepthMapGenerator.GenerateAsync(ff, photo, cache));
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(map!));

        // 생성 맵으로 실제 패럴랙스 컷(깊이 마스크 + 광원 스윕 경로) — ffmpeg 가 받아들이고 프레임 수 = 2초 × 24
        var depthChain = new SidecarDepthMapProvider(cache);
        var found = await depthChain.TryGetDepthMapAsync(ff, photo, _dir, CancellationToken.None);
        Assert.Equal(map, found);
        var clip = Path.Combine(_dir, "cut.mp4");
        var look = new PhotoStoryLook(true, false, false, false) { DualLayer = true };
        var args = PhotoStoryComposer.BuildStillClipArgs(photo, "parallax", 2.0, 1280, 720, false, clip, PhotoStoryRenderProfile.Master, fill: true, SubjectFocalPoint.Center, null, look, found, CutEase.Carry);
        Assert.NotNull(args);
        Assert.Contains(args!, static a => a.Contains("movie=filename=", StringComparison.Ordinal));
        var cut = await RunAsync(ff, args!);
        Assert.True(cut.Code == 0 && File.Exists(clip), cut.Err);
        var count = await RunAsync(ff, ["-hide_banner", "-i", clip, "-map", "0:v:0", "-c", "copy", "-f", "null", "-"]);
        var m = System.Text.RegularExpressions.Regex.Matches(count.Err, @"frame=\s*(\d+)");
        Assert.True(m.Count > 0, count.Err);
        Assert.Equal(48, int.Parse(m[^1].Groups[1].Value, Inv));
    }

    /// <summary>
    /// 🧪 34차 측정 전용 실행기 — 컷 렌더 호출(<c>photo_NN.mp4</c> · libx264)만 가로채 NVENC 로 돌린다. 그 밖의 호출은 <see cref="GpuEncodeRunner.RunAsync"/> 그대로.
    /// 세션 모드: 컷마다 1프로세스 · 동시 세션 상한(넘치면 대기 없이 libx264). 묶음 모드: 창 안에 모인 컷을 ffmpeg 1프로세스 · 출력 여러 개로 합친다
    /// (입력 번호 · 필터 라벨을 컷별로 밀어 그래프를 컷마다 따로 둔다 = 그래프별 스레드 유지). NVENC 실패 = 그 컷(묶음)만 원본 인자로 재실행.
    /// </summary>
    private sealed class MeasureCutExperiment(GpuEncodeRunner gpu, FfmpegRunner inner, int sessions, int bundle, int windowMs)
    {
        private readonly SemaphoreSlim? _sessions = sessions > 0 ? new SemaphoreSlim(sessions, sessions) : null;
        private readonly List<(IReadOnlyList<string> Orig, string[] Nv, TaskCompletionSource<bool> Done)> _pending = [];
        private readonly List<int> _bundleSizes = [];
        private int _stamp, _nvencCuts, _overflow, _fallback;

        public bool Enabled => sessions > 0 || bundle > 0;

        /// <summary>이번 패스 집계 한 줄 — 읽고 나면 0 으로 되돌린다(첫 렌더 · 재렌더 구분).</summary>
        public string TakeSummary()
        {
            string sizes;
            lock (_bundleSizes) { sizes = string.Join(',', _bundleSizes); _bundleSizes.Clear(); }
            return "sessions=" + sessions.ToString(Inv) + " bundle=" + bundle.ToString(Inv) + " nvencCuts=" + Interlocked.Exchange(ref _nvencCuts, 0).ToString(Inv)
                + " overflowX264=" + Interlocked.Exchange(ref _overflow, 0).ToString(Inv) + " fallback=" + Interlocked.Exchange(ref _fallback, 0).ToString(Inv) + " bundles=[" + sizes + "]";
        }

        private static bool IsCut(IReadOnlyList<string> a)
        {
            if (a.Count < 8) return false;
            var name = Path.GetFileName(a[^1]);
            return name.StartsWith("photo_", StringComparison.Ordinal) && name.EndsWith(".mp4", StringComparison.Ordinal);
        }

        public async Task<bool> RunAsync(string exe, IReadOnlyList<string> a, CancellationToken ct)
        {
            if (!IsCut(a) || GpuEncodeRunner.RewriteForNvenc(a) is not { } nv) return await gpu.RunAsync(exe, a, ct);
            if (bundle > 0) return await EnqueueAsync(exe, a, nv, ct);
            if (!_sessions!.Wait(0, CancellationToken.None)) { Interlocked.Increment(ref _overflow); return await gpu.RunAsync(exe, a, ct); }
            bool ok;
            try { ok = await inner(exe, nv, ct); }
            finally { _sessions.Release(); }
            if (ok) { Interlocked.Increment(ref _nvencCuts); return true; }
            if (ct.IsCancellationRequested) return false;
            Interlocked.Increment(ref _fallback);
            return await gpu.RunAsync(exe, a, ct);
        }

        private Task<bool> EnqueueAsync(string exe, IReadOnlyList<string> orig, string[] nv, CancellationToken ct)
        {
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            List<(IReadOnlyList<string> Orig, string[] Nv, TaskCompletionSource<bool> Done)>? full = null;
            int stamp;
            lock (_pending)
            {
                _pending.Add((orig, nv, tcs));
                stamp = ++_stamp;
                if (_pending.Count >= bundle) { full = [.. _pending]; _pending.Clear(); }
            }
            if (full is not null) _ = FlushAsync(exe, full, ct);
            else
                _ = Task.Run(async () =>
                {
                    try { await Task.Delay(windowMs, ct); } catch (OperationCanceledException) { }
                    List<(IReadOnlyList<string> Orig, string[] Nv, TaskCompletionSource<bool> Done)>? late = null;
                    lock (_pending) { if (_stamp == stamp && _pending.Count > 0) { late = [.. _pending]; _pending.Clear(); } }   // 창 동안 새 컷이 없었다 → 모인 만큼 실행
                    if (late is not null) await FlushAsync(exe, late, ct);
                }, CancellationToken.None);
            return tcs.Task;
        }

        private async Task FlushAsync(string exe, List<(IReadOnlyList<string> Orig, string[] Nv, TaskCompletionSource<bool> Done)> batch, CancellationToken ct)
        {
            var ok = false;
            try
            {
                lock (_bundleSizes) _bundleSizes.Add(batch.Count);
                ok = await inner(exe, batch.Count == 1 ? batch[0].Nv : Merge(batch), ct);
                if (ok) foreach (var b in batch) ok &= File.Exists(b.Orig[^1]) && new FileInfo(b.Orig[^1]).Length > 0;
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or InvalidOperationException or OperationCanceledException) { ok = false; }
            if (ok)
            {
                Interlocked.Add(ref _nvencCuts, batch.Count);
                foreach (var b in batch) b.Done.TrySetResult(true);
                return;
            }
            if (!ct.IsCancellationRequested) Interlocked.Add(ref _fallback, batch.Count);
            await Task.WhenAll(batch.Select(async b =>
            {
                var r = false;
                try { r = !ct.IsCancellationRequested && await gpu.RunAsync(exe, b.Orig, ct); }
                catch (OperationCanceledException) { }
                b.Done.TrySetResult(r);
            }));
        }

        /// <summary>컷 인자 여러 벌 → 1프로세스 인자: 공통 머리 1회 · 입력 이어 붙임 · 컷별 <c>-filter_complex</c>(입력 번호 += 앞 컷 입력 수 · 라벨 뒤에 <c>_bN</c>) · 컷별 출력 옵션.</summary>
        private static string[] Merge(List<(IReadOnlyList<string> Orig, string[] Nv, TaskCompletionSource<bool> Done)> batch)
        {
            string[] head = ["-y", "-hide_banner", "-loglevel", "error"];
            var inputs = new List<string>();
            var graphs = new List<string>();
            var outs = new List<string>();
            var offset = 0;
            for (var j = 0; j < batch.Count; j++)
            {
                var a = batch[j].Nv;
                var fc = Array.IndexOf(a, "-filter_complex");
                if (fc < head.Length || !a.AsSpan(0, head.Length).SequenceEqual(head) || Array.LastIndexOf(a, "-filter_complex") != fc) throw new InvalidDataException("묶을 수 없는 컷 인자");
                var off = offset;
                var tag = "_b" + j.ToString(Inv);
                string Shift(string s) => System.Text.RegularExpressions.Regex.Replace(
                    System.Text.RegularExpressions.Regex.Replace(s, @"\[(\d+)(:[^\]]*)?\]", m => "[" + (int.Parse(m.Groups[1].Value, Inv) + off).ToString(Inv) + m.Groups[2].Value + "]"),
                    @"\[([A-Za-z_]\w*)\]", "[$1" + tag + "]");
                for (var i = head.Length; i < fc; i++) { inputs.Add(a[i]); if (a[i] is "-i") offset++; }
                graphs.Add("-filter_complex");
                graphs.Add(Shift(a[fc + 1]));
                for (var i = fc + 2; i < a.Length; i++) outs.Add(a[i - 1] is "-map" ? Shift(a[i]) : a[i]);
            }
            return [.. head, .. inputs, .. graphs, .. outs];
        }
    }

    /// <summary>
    /// ⏱ opt-in 실사진 실측(<c>PFS_PHOTO_DIR</c> = 사진 폴더 · <c>PFS_BENCH_OUT</c> = 결과 폴더 · 선택 <c>PFS_MEASURE_DEPTH_DIR</c> = 깊이 맵 캐시: 있으면 렌더 전에 휴리스틱 깊이 맵 생성).
    /// 원본 경로 그대로 🎬 다이내믹 CF 마스터(앱 렌더 버튼과 같은 <see cref="PhotoStoryRenderProfile.MasterFor"/>)를 앱과 같은 구성
    /// (GPU 라우팅 실행기 · 실측 프로브 합본기 · 🔗 공동 분석 · 🥁 비트 · 프로브 선예열 · 대기 레이어 선렌더 · 🧯 부하 가드 · ♻ 컷 캐시(빈 폴더에서 시작))으로
    /// 첫 렌더 1회 → BGM 교체 + 자막 1컷 수정 재렌더 1회. 보고: 시간 · 공동 분석 수 · 🧠 칩 · 프레임/기대 · 통합 LUFS · 트루 피크. 전환 효과음은 네트워크 확보라 제외.
    /// </summary>
    [Fact]
    public async Task Measure_RealPhotoFolder_FirstRenderThenEditReRender()
    {
        var folder = Environment.GetEnvironmentVariable("PFS_PHOTO_DIR");
        var outDir = Environment.GetEnvironmentVariable("PFS_BENCH_OUT");
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder) || string.IsNullOrWhiteSpace(outDir) || Ffmpeg() is not { } ff) return;   // opt-in
        Directory.CreateDirectory(outDir);
        var photos = Directory.GetFiles(folder)
            .Where(static f => f.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase))
            .OrderBy(static f => f, StringComparer.OrdinalIgnoreCase).ToArray();
        Assert.NotEmpty(photos);
        var report = new System.Text.StringBuilder();
        var depthDir = Environment.GetEnvironmentVariable("PFS_MEASURE_DEPTH_DIR");
        if (!string.IsNullOrWhiteSpace(depthDir))
        {
            var dsw = Stopwatch.StartNew();
            var batch = await HeuristicDepthMapGenerator.GenerateAllAsync(ff, photos, depthDir);
            report.Append("depth gen=").Append(batch.Generated.ToString(Inv)).Append(" existing=").Append(batch.Existing.ToString(Inv)).Append(" failed=").Append(batch.Failed.ToString(Inv))
                  .Append(" ").Append(dsw.Elapsed.TotalSeconds.ToString("0.00", Inv)).Append("s\n");
        }

        var project = new PhotoStoryProject { Title = "외관촬영" };
        for (var k = 0; k < photos.Length; k++)
            project.Cards.Add(new PhotoStoryCard { ImagePath = photos[k], Caption = "외관 컷 " + (k + 1).ToString(Inv) + " — 설비 외관 점검" });
        PhotoStoryStylePresets.Apply(project, PhotoStoryStylePreset.DynamicCf);
        project.TransitionSfx = false;
        var profile = PhotoStoryRenderProfile.MasterFor(project);
        var bgmLib = new BuiltInBgmLibraryService(Path.Combine(outDir, "bgm"), () => ff, null);

        var probe = (Func<string, string, CancellationToken, Task<double?>>)Delegate.CreateDelegate(typeof(Func<string, string, CancellationToken, Task<double?>>),
            typeof(GpuEncodeRunner).GetMethod("ProbeDurationAsync", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!);
        // ⏱ 구간 추적(PFS_MEASURE_TRACE=1) — 실제로 실행된 ffmpeg 호출별 시작 시각 · 소요 · 인코더 · 출력 파일(병목 구간 확정용 · 기본 꺼짐 = 종전 실행기 그대로)
        var trace = Environment.GetEnvironmentVariable("PFS_MEASURE_TRACE") is "1" ? new List<(double Start, double Sec, string Enc, string Out, string Args)>() : null;
        var traceClock = Stopwatch.StartNew();
        FfmpegRunner? timed = trace is null ? null : async (exe, a, c) =>
        {
            var t0 = traceClock.Elapsed.TotalSeconds;
            var r = await ProcessRunner.RunAsync(exe, a, ct: c);
            var enc = "-";
            var nvOut = 0;   // 한 프로세스가 연 NVENC 출력(= 인코더 초기화) 수 — 묶음은 2 이상
            for (var i = 0; i + 1 < a.Count; i++) if (a[i] is "-c:v") { enc = a[i + 1]; if (enc == GpuEncodeRunner.NvencEncoder) nvOut++; }
            if (nvOut > 1) enc += "x" + nvOut.ToString(Inv);
            lock (trace) trace.Add((t0, traceClock.Elapsed.TotalSeconds - t0, enc, Path.GetFileName(a[^1]), string.Join(' ', a)));
            return r.Ok && r.ExitCode == 0;
        };
        void Mark(double t0, string kind, string path)
        {
            if (trace is null) return;
            lock (trace) trace.Add((t0, traceClock.Elapsed.TotalSeconds - t0, kind, Path.GetFileName(path), kind + " " + path));
        }
        var gpu = new GpuEncodeRunner(new HardwareAccelDetector(() => ff), timed, enabled: true, probe);
        // 🧪 34차 실험 스위치(기본 꺼짐 = 종전 실행기 그대로 · 제품 코드 무변경 · 컷 캐시 키는 원본 libx264 인자 기준 그대로)
        //    PFS_MEASURE_NVENC_CUTS=N   : 컷(photo_NN.mp4)을 컷마다 h264_nvenc 로 — 동시 세션 상한 N, 넘치면 기다리지 않고 libx264(제품 실행기와 같은 규칙)
        //    PFS_MEASURE_NVENC_BUNDLE=K : 같은 때 도착한 캐시 미스 컷 최대 K개를 ffmpeg 1프로세스(출력 K개 · h264_nvenc)로 묶음(모으는 창 PFS_MEASURE_BUNDLE_WINDOW_MS · 기본 300)
        static int EnvInt(string name) => int.TryParse(Environment.GetEnvironmentVariable(name), NumberStyles.Integer, Inv, out var v) && v > 0 ? v : 0;
        FfmpegRunner plain = static async (exe, a, c) => { var r = await ProcessRunner.RunAsync(exe, a, ct: c); return r.Ok && r.ExitCode == 0; };
        var exp = new MeasureCutExperiment(gpu, timed ?? plain, EnvInt("PFS_MEASURE_NVENC_CUTS"), EnvInt("PFS_MEASURE_NVENC_BUNDLE"), EnvInt("PFS_MEASURE_BUNDLE_WINDOW_MS") is > 0 and var wms ? wms : 300);
        FfmpegRunner run = exp.Enabled ? exp.RunAsync : gpu.RunAsync;
        var cutLimit = int.TryParse(Environment.GetEnvironmentVariable("PFS_MEASURE_CUT_LIMIT"), NumberStyles.Integer, Inv, out var cl) && cl > 0 ? cl : 0;
        var cutCache = Path.Combine(outDir, "cutcache_" + Guid.NewGuid().ToString("N")[..8]);   // 빈 캐시에서 시작 = 첫 렌더
        PhotoStoryService Service() => new(() => ff, run, outro => new FFmpegVideoStitchService(() => ff, run, static async (f, v, c) => (await MediaProbeCache.Shared.GetAsync(f, v, c))?.Probe)
        {
            BrandOutroProvider = () => outro,
            DurationProber = static async (f, v, c) => (await MediaProbeCache.Shared.GetAsync(f, v, c))?.DurationSec,
            StreamSpecProber = static async (f, v, c) => (await MediaProbeCache.Shared.GetAsync(f, v, c))?.Spec,
        })
        {
            JointAnalyzer = async (f, img, dir, c) => { var t0 = traceClock.Elapsed.TotalSeconds; var r = await PhotoStoryJointAnalyzer.AnalyzeFileAsync(f, img, dir, c); Mark(t0, "joint", img); return r; },
            BeatAnalyzer = async (f, audio, c) => { var t0 = traceClock.Elapsed.TotalSeconds; var r = await AudioBeatDetector.AnalyzeFileAsync(f, audio, null, c); Mark(t0, "beat", audio); return r; },
            DeliveryProber = async (f, path, c) => { var t0 = traceClock.Elapsed.TotalSeconds; var r = await PhotoStoryDeliveryGate.ProbeFileAsync(f, path, c); Mark(t0, "gate", path); return r; },
            LoadSampler = RenderLoadGovernor.Sample,
            PrewarmClipProbes = true, PrerenderAtmosphereLayers = true, VideoEdgeDissolve = true,
            CutCacheDir = cutCache,
            CutRenderLimit = cutLimit,   // 0 = 앱과 같은 계산(코어/2 ∧ 🧯 부하 가드) · PFS_MEASURE_CUT_LIMIT=N = 컷 동시 실행 고정(ABBA)
            DepthMaskProvider = new SidecarDepthMapProvider(string.IsNullOrWhiteSpace(depthDir) ? null : depthDir),
        };

        async Task Pass(string name, string bgmId)
        {
            var path = await bgmLib.EnsurePresetAsync(bgmId);
            Assert.NotNull(path);
            var svc = Service();
            var output = Path.Combine(outDir, "m32_" + name + ".mp4");
            traceClock.Restart();
            var sw = Stopwatch.StartNew();
            var res = await svc.RenderWithProfileAsync(project, output, new StitchBgm(path!), null, profile);
            sw.Stop();
            Assert.True(res.Ok, name + ": " + res.Message);
            var loud = await RunAsync(ff, ["-hide_banner", "-nostats", "-i", output, "-map", "0:a:0", "-af", "ebur128=peak=true", "-f", "null", "-"]);
            var sum = loud.Err.LastIndexOf("Summary:", StringComparison.Ordinal);
            var iAt = sum < 0 ? -1 : loud.Err.IndexOf("I:", sum, StringComparison.Ordinal);
            var lufs = iAt < 0 ? double.NaN : double.Parse(loud.Err[(iAt + 2)..].TrimStart().Split(' ')[0], NumberStyles.Float, Inv);
            var tp = PhotoStoryDeliveryGate.ParseEbur128TruePeak(loud.Err);
            var d = res.Delivery!;
            var fc = await RunAsync(ff, ["-hide_banner", "-i", output, "-map", "0:v:0", "-f", "null", "-"]);   // 실제 디코드 프레임 수
            var fm = System.Text.RegularExpressions.Regex.Matches(fc.Err, @"frame=\s*(\d+)");
            var frames = fm.Count == 0 ? -1 : int.Parse(fm[^1].Groups[1].Value, Inv);
            report.Append(name).Append(" sec=").Append(sw.Elapsed.TotalSeconds.ToString("0.00", Inv))
                  .Append(" joint=").Append(svc.LastJointAnalysisRuns.ToString(Inv))
                  .Append(" frames=").Append(frames.ToString(Inv)).Append('/').Append(PhotoStoryDeliveryGate.ExpectedFrames(project.Cards, project.BrandOutro && d.SummaryKo.Contains("아웃트로", StringComparison.Ordinal)).ToString(Inv))
                  .Append(" lufs=").Append(lufs.ToString("0.0", Inv)).Append(" tp=").Append(tp?.ToString("0.0", Inv) ?? "n/a")
                  .Append(" deliverable=").Append(d.IsDeliverable)
                  .Append(" depth=[").Append(d.DepthStateKo).Append(" | ").Append(d.DepthStrengthKo).Append(" | ").Append(d.DepthFallbackReasonKo).Append(']')
                  .Append(" encoder=").Append(gpu.ActiveEncoder).Append('\n')
                  .Append("  msg=").Append(res.Message.Replace('\n', ' ')).Append('\n');
            if (exp.Enabled) report.Append("  exp ").Append(name).Append(' ').Append(exp.TakeSummary()).Append('\n');
            if (trace is null) return;
            var full = new System.Text.StringBuilder();
            lock (trace)
            {
                foreach (var t in trace.OrderBy(static t => t.Start))
                {
                    report.Append("  trace ").Append(name).Append(" t=").Append(t.Start.ToString("0.00", Inv)).Append(" sec=").Append(t.Sec.ToString("0.00", Inv))
                          .Append(" enc=").Append(t.Enc).Append(" out=").Append(t.Out).Append('\n');
                    full.Append(name).Append(" t=").Append(t.Start.ToString("0.00", Inv)).Append(" sec=").Append(t.Sec.ToString("0.00", Inv)).Append(" :: ").Append(t.Args).Append('\n');
                }
                trace.Clear();
            }
            File.AppendAllText(Path.Combine(outDir, "trace32_args.txt"), full.ToString());
        }

        await Pass("first", "future_tech_pulse");
        project.Cards[4].Caption = "외관 컷 5 — 자막 수정 후 재렌더";   // ✏ 자막 1컷 수정
        await Pass("edit", "calm_piano_pad");                            // 🎵 BGM 교체
        _output.WriteLine(report.ToString());
        File.WriteAllText(Path.Combine(outDir, "measure32" + (string.IsNullOrWhiteSpace(depthDir) ? "" : "_depth") + ".txt"), report.ToString());
        try { Directory.Delete(cutCache, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    /// <summary>
    /// 🧰 opt-in 도구 — <c>PFS_DEPTH_GEN</c> = 사진 폴더(하위 폴더 제외) → 깊이 맵 캐시(<c>PFS_DEPTH_DIR</c> 또는 기본 폴더)에 일괄 생성. 원본 폴더에는 쓰지 않는다.
    /// 실행: <c>scripts/make_depth_maps.ps1 -Folder &lt;사진 폴더&gt;</c>.
    /// </summary>
    [Fact]
    public async Task Tool_GenerateDepthMaps_ForAPhotoFolder()
    {
        var folder = Environment.GetEnvironmentVariable("PFS_DEPTH_GEN");
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder) || Ffmpeg() is not { } ff) return;   // opt-in
        var photos = Directory.GetFiles(folder)
            .Where(static f => f.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
            .Where(static f => !f.Contains(".depth.", StringComparison.OrdinalIgnoreCase) && !f.Contains("_depth.", StringComparison.OrdinalIgnoreCase))
            .OrderBy(static f => f, StringComparer.OrdinalIgnoreCase).ToArray();
        var before = Directory.GetFiles(folder).Length;
        var cache = DepthSidecarStore.DefaultDir();
        Assert.NotNull(cache);
        var sw = Stopwatch.StartNew();
        var batch = await HeuristicDepthMapGenerator.GenerateAllAsync(ff, photos, cache);
        _output.WriteLine("depth maps → " + cache + " · photos=" + photos.Length.ToString(Inv) + " generated=" + batch.Generated.ToString(Inv)
                        + " existing=" + batch.Existing.ToString(Inv) + " failed=" + batch.Failed.ToString(Inv) + " · " + sw.Elapsed.TotalSeconds.ToString("0.00", Inv) + "s");
        Assert.Equal(0, batch.Failed);
        Assert.Equal(before, Directory.GetFiles(folder).Length);   // 원본 폴더 불변
        foreach (var p in photos) Assert.NotNull(new SidecarDepthMapProvider(cache).Find(p));
    }
}
