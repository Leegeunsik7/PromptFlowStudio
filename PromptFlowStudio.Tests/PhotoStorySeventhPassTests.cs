using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using PromptFlowStudio.Services.Render;
using PromptFlowStudio.Services.Storyboard;
using Xunit;

namespace PromptFlowStudio.Tests;

/// <summary>
/// ⚡ 포토 스토리 7차 — 스틸 업스케일 꼬리 종전 유지 확인 · 🎛 세그먼트 캐시 키의 인코더(NVENC/x264) 구분 · 🔎 사전 분석(피사체 · 색조) 영구 메모.
/// </summary>
[Trait("Category", "FastUnit")]
public sealed class PhotoStorySeventhPassTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pfs_photostory_7th_" + Guid.NewGuid().ToString("N"));

    public PhotoStorySeventhPassTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private const string Listing = " V....D h264_nvenc           NVIDIA NVENC H.264 encoder (codec h264)\n V....D libx264              libx264 H.264 / AVC / MPEG-4 AVC / MPEG-4 part 10 (codec h264)\n";

    private static GpuEncodeRunner NvencRunner(bool enabled, List<IReadOnlyList<string>>? ran = null)
        => new(new HardwareAccelDetector(() => "ff", (_, _) => Task.FromResult<string?>(Listing), (_, _, _) => Task.FromResult(true)),
               (_, a, _) => { if (ran is not null) lock (ran) ran.Add(a); return Task.FromResult(true); }, enabled);

    private static string[] SegmentArgs(double sec) =>
        ["-y", "-i", "a.mp4", "-i", "b.mp4", "-filter_complex", "[0:v][1:v]xfade", "-t", sec.ToString(System.Globalization.CultureInfo.InvariantCulture),
         "-c:v", "libx264", "-preset", "veryfast", "-crf", "17", "-bf", "0", "-pix_fmt", "yuv420p", "o.ts"];

    // ───────────── ① 스틸 업스케일 꼬리 — 7차 실측 후 종전 유지(휘도 전용 cas 는 PSNR 기준 미달) · 9차에서 720p 전 평면 cas 0.25 → lanczos 로 교체 ─────────────

    [Fact]
    public void StillUpscaleTail_KeepsLanczosAndAllPlaneCas()
    {
        Assert.Equal("cas=strength=0.50", PhotoStoryComposer.StillUpscaleSharpenFilter);
        var look = new PhotoStoryLook(true, true, FilmTexture: false, LightLeak: false);
        var (w, h) = PhotoStoryRenderProfile.Fast.Size(false);
        Assert.Equal(",cas=strength=0.25,scale=1920:1080:flags=lanczos", PhotoStoryComposer.BuildUpscaleTail(PhotoStoryRenderProfile.Fast, w, h, look, stillPhoto: true));   // 전 평면(planes 미지정)
        Assert.Equal(",scale=1920:1080:flags=lanczos," + FFmpegVideoStitchService.AdaptiveSharpenFilter, PhotoStoryComposer.BuildUpscaleTail(PhotoStoryRenderProfile.Fast, w, h, look, stillPhoto: false));
        Assert.Equal("", PhotoStoryComposer.BuildUpscaleTail(PhotoStoryRenderProfile.Master, 1920, 1080, look, stillPhoto: true));   // 1080p 직접 연산 = 업스케일 없음
    }

    // ───────────── ② 세그먼트 캐시 키 = 실행 계획 인자(인코더별) ─────────────

    [Fact]
    public async Task PlanAsync_MirrorsRunAsyncRouting_WithoutTouchingCounters()
    {
        var args = SegmentArgs(10);
        Assert.Same(args, await NvencRunner(enabled: false).PlanAsync("ff", args, CancellationToken.None));   // 치환 꺼짐 = 원본 그대로

        var ran = new List<IReadOnlyList<string>>();
        var gpu = NvencRunner(enabled: true, ran);
        var planned = await gpu.PlanAsync("ff", args, CancellationToken.None);
        Assert.True(PhotoStoryCutCache.UsesNvenc(planned));
        Assert.Contains("-cq", planned);
        Assert.Empty(ran);   // 계획은 실행하지 않는다
        Assert.True(await gpu.RunAsync("ff", args, CancellationToken.None));
        Assert.Equal(planned, ran.Single());   // 계획 = RunAsync 가 처음 실행한 인자

        var shortArgs = SegmentArgs(3);   // ⏱ 5초 미만 = libx264 그대로
        Assert.Same(shortArgs, await gpu.PlanAsync("ff", shortArgs, CancellationToken.None));
        Assert.Equal(0, gpu.ShortClipCpuRuns);   // 계획은 카운터를 올리지 않는다
        await gpu.RunAsync("ff", shortArgs, CancellationToken.None);
        Assert.Equal(1, gpu.ShortClipCpuRuns);
    }

    [Fact]
    public async Task SegmentKey_DiffersByEncoder_AndByNvencSettings()
    {
        var args = SegmentArgs(10);
        string?[] keys = ["ka", "kb"];
        string[] inputs = ["a.mp4", "b.mp4"];
        var x264 = PhotoStoryCutCache.ComputeSegmentKey(args, inputs, keys, "o.ts");
        var planned = await NvencRunner(enabled: true).PlanAsync("ff", args, CancellationToken.None);
        var nvenc = PhotoStoryCutCache.ComputeSegmentKey(planned, inputs, keys, "o.ts");
        Assert.NotNull(x264);
        Assert.NotNull(nvenc);
        Assert.NotEqual(x264, nvenc);
        var cq20 = planned.ToArray();
        cq20[Array.IndexOf(cq20, "-cq") + 1] = "20";
        Assert.NotEqual(nvenc, PhotoStoryCutCache.ComputeSegmentKey(cq20, inputs, keys, "o.ts"));   // NVENC 설정(CQ)이 바뀌어도 다른 키
        Assert.Equal("pfs-seg-v2", PhotoStoryCutCache.SegmentKeySchema);   // v1(인코더 구분 없음) 항목은 전부 무효
        Assert.False(PhotoStoryCutCache.UsesNvenc(args));
    }

    [Fact]
    public void IsX264Bitstream_FindsSeiMarker_EvenWhenOneMarkerIsSplitByTsHeader()
    {
        string Write(string name, byte[] bytes) { var p = Path.Combine(_dir, name); File.WriteAllBytes(p, bytes); return p; }
        byte[] Pad(string s) => [.. new byte[300], .. Encoding.ASCII.GetBytes(s), .. new byte[300]];
        const string sei = "x264 - core 164 r3108 31e19f9 - H.264/MPEG-4 AVC codec - Copyleft 2003-2023 - http://www.videolan.org/x264.html - options: cabac=0 ref=1 rc_lookahead=0";
        Assert.True(PhotoStoryCutCache.IsX264Bitstream(Write("x.ts", Pad(sei))));
        var split = sei.Insert(3, "G\u0001\u0000\u0010");   // "x26|G...|4 - core" — TS 패킷 헤더가 첫 표식을 끊어도 나머지 표식으로 판별
        Assert.True(PhotoStoryCutCache.IsX264Bitstream(Write("split.ts", Pad(split))));
        Assert.False(PhotoStoryCutCache.IsX264Bitstream(Write("nvenc.ts", Pad("NVENC no sei"))));
        Assert.Null(PhotoStoryCutCache.IsX264Bitstream(Write("empty.ts", [])));
        Assert.Null(PhotoStoryCutCache.IsX264Bitstream(Path.Combine(_dir, "missing.ts")));
    }

    [Theory]
    [InlineData(true, true)]     // 계획 NVENC · 실제 NVENC → 보관
    [InlineData(false, false)]   // 계획 x264 · 실제 x264 → 보관
    [InlineData(true, false)]    // 계획 NVENC · 실제 x264(세션 부족 · GPU 실패 폴백) → 보관 안 함
    [InlineData(false, true)]    // 계획 x264 · 실제 NVENC(치환하는 주입 실행기) → 보관 안 함
    public async Task SegmentCache_StoresOnlyWhenActualEncoderMatchesPlan(bool plannedNvenc, bool actualNvenc)
    {
        var cache = Path.Combine(_dir, "seg_" + plannedNvenc + "_" + actualNvenc);
        var (stitcher, project) = HybridSetup(cache, plannedNvenc, actualNvenc, out var calls);
        var r = await stitcher.StitchCutsAsync(project.Cuts, project.Output, null, null);
        Assert.True(r.Ok, r.Message);
        Assert.Contains("휩 팬", r.Message);
        var stored = Directory.Exists(cache) ? Directory.GetFiles(cache, "*" + PhotoStoryCutCache.SegmentExtension).Length : 0;
        Assert.Equal(plannedNvenc == actualNvenc ? 1 : 0, stored);
        Assert.Equal(plannedNvenc == actualNvenc ? 0 : 1, stitcher.SegmentCacheEncoderSkips);
        if (plannedNvenc != actualNvenc) return;

        // 같은 계획 = 적중(휩 팬 묶음 렌더 0회) · 계획 인코더가 바뀌면(NVENC ↔ x264) 미적중 → 다시 렌더
        var (again, p2) = HybridSetup(cache, plannedNvenc, actualNvenc, out var calls2);
        Assert.True((await again.StitchCutsAsync(p2.Cuts, p2.Output, null, null)).Ok);
        Assert.Equal(1, again.SegmentCacheHits);
        Assert.Equal(calls.Count - 1, calls2.Count);   // 휩 팬 묶음 렌더 1회만 빠진다
        var (flipped, p3) = HybridSetup(cache, !plannedNvenc, actualNvenc, out _);
        Assert.True((await flipped.StitchCutsAsync(p3.Cuts, p3.Output, null, null)).Ok);
        Assert.Equal(0, flipped.SegmentCacheHits);
    }

    private (FFmpegVideoStitchService Stitcher, (StitchCut[] Cuts, string Output) Project) HybridSetup(string cache, bool plannedNvenc, bool actualNvenc, out List<string[]> calls)
    {
        var work = Path.Combine(_dir, "w_" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(work);
        var cuts = new StitchCut[3];
        for (var i = 0; i < 3; i++)
        {
            var p = Path.Combine(work, "photo_0" + i + ".mp4");
            File.WriteAllText(p, "clip" + i);
            cuts[i] = new StitchCut(p, 3.0, null, MotionKey: i == 2 ? CinematicMotionPresets.WhipPan.Key : null);
        }
        var log = new List<string[]>();
        calls = log;
        var sei = Encoding.ASCII.GetBytes("x264 - core 164 - Copyleft - videolan.org - options: cabac=0 rc_lookahead=0");
        FfmpegRunner run = (_, args, _) =>
        {
            lock (log) log.Add(args.ToArray());
            File.WriteAllBytes(args[^1], actualNvenc ? Encoding.ASCII.GetBytes("nvenc-bitstream") : sei);
            return Task.FromResult(true);
        };
        var keys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < 3; i++) keys[Path.GetFullPath(cuts[i].VideoPath)] = "content" + i;
        var s = new FFmpegVideoStitchService(() => "ffmpeg", run, (_, _, _) => Task.FromResult<StitchProbe?>(new StitchProbe(1280, 720, HasAudio: false, Fps: 24)))
        {
            StreamSpecProber = (_, _, _) => Task.FromResult<StitchStreamSpec?>(new StitchStreamSpec("h264", "yuv420p", null, 0, 0)),
            DurationProber = (_, _, _) => Task.FromResult<double?>(3.0),
            OutroFontResolver = static () => null,
            SegmentCacheDir = cache,
            SegmentSourceKey = p => keys.TryGetValue(p, out var k) ? k : null,
            SegmentEncodePlanner = plannedNvenc ? NvencRunner(enabled: true).PlanAsync : null,
        };
        return (s, (cuts, Path.Combine(work, "out_full.mp4")));
    }

    // ───────────── ③ 사전 분석 영구 메모 ─────────────

    [Fact]
    public void AnalysisMemo_RoundTrips_InvalidatesBySourceFingerprint_AndCorruptIsMiss_AndTrimCountsIt()
    {
        var cache = Path.Combine(_dir, "ana");
        var focal = new SubjectFocalPoint(0.31, 0.62, 1.5, 0.8);
        var tone = new SceneToneStats(0.45, 0.2, 0.5, 0.48, 0.52, double.NaN);
        Assert.True(PhotoStoryCutCache.StoreAnalysis(cache, "focal", "fp1", focal));
        Assert.True(PhotoStoryCutCache.StoreAnalysis(cache, "tone", "fp1", tone));
        Assert.True(PhotoStoryCutCache.TryReadAnalysis<SubjectFocalPoint>(cache, "focal", "fp1", out var f));
        Assert.Equal(focal, f);
        Assert.True(PhotoStoryCutCache.TryReadAnalysis<SceneToneStats>(cache, "tone", "fp1", out var t));
        Assert.Equal(tone.Luma, t.Luma);
        Assert.True(double.IsNaN(t.Saturation));
        Assert.False(PhotoStoryCutCache.TryReadAnalysis<SubjectFocalPoint>(cache, "focal", "fp2", out _));   // 소스가 바뀌면(지문) 미적중
        Assert.NotEqual(PhotoStoryCutCache.AnalysisPath(cache, "focal", "fp1"), PhotoStoryCutCache.AnalysisPath(cache, "tone", "fp1"));
        File.WriteAllText(PhotoStoryCutCache.AnalysisPath(cache, "focal", "fp1"), "{broken");
        Assert.False(PhotoStoryCutCache.TryReadAnalysis<SubjectFocalPoint>(cache, "focal", "fp1", out _));   // 손상 = 미적중(다시 분석)
        Assert.Empty(Directory.GetFiles(cache, "*.tmp-*"));
        Assert.Equal(2, PhotoStoryCutCache.Trim(cache, maxBytes: long.MaxValue, maxFiles: 0));   // 상한에 함께 든다
    }

    [Fact]
    public async Task Render_NewServiceInstance_ReusesPersistedFocalAndToneAnalysis_UntilPhotoChanges()
    {
        var cache = Path.Combine(_dir, "cutcache");
        var project = new PhotoStoryProject { Title = "메모", BrandOutro = false, TransitionSfx = false, AutoColorHarmonize = true, SubjectFraming = true };
        for (var i = 0; i < 3; i++)
        {
            var p = Path.Combine(_dir, "p" + i + ".jpg");
            File.WriteAllText(p, "img" + i);
            project.Cards.Add(new PhotoStoryCard { ImagePath = p, MotionKey = "zoom_in", Caption = "컷 " + i });
        }
        int focalCalls = 0, toneCalls = 0;
        PhotoStoryService NewService() => new(() => "ffmpeg", (_, a, _) => { File.WriteAllText(a[^1], "out"); return Task.FromResult(true); },
            outro => new FFmpegVideoStitchService(() => "ffmpeg", (_, a, _) => { File.WriteAllText(a[^1], "out"); return Task.FromResult(true); },
                                                  (_, _, _) => Task.FromResult<StitchProbe?>(new StitchProbe(1920, 1080, HasAudio: false, Fps: 24)))
            {
                StreamSpecProber = (_, _, _) => Task.FromResult<StitchStreamSpec?>(new StitchStreamSpec("h264", "yuv420p", null, 0, 0)),
                DurationProber = (_, _, _) => Task.FromResult<double?>(null),
                BrandOutroProvider = () => outro, OutroFontResolver = static () => null,
                SubtitlePostProcessorOverride = new PromptFlowStudio.Services.Export.SubtitlePostProcessor(Path.Combine(Path.GetTempPath(), "pfs_no_dict_" + Guid.NewGuid().ToString("N") + ".json")),
            })
        {
            CutCacheDir = cache,
            FocalAnalyzer = (_, _, _, _) => { Interlocked.Increment(ref focalCalls); return Task.FromResult<SubjectFocalPoint?>(new SubjectFocalPoint(0.3, 0.4, 1.33, 0.9)); },
            ToneAnalyzer = (_, _, _, _) => { Interlocked.Increment(ref toneCalls); return Task.FromResult<SceneToneStats?>(new SceneToneStats(0.5, 0.2, 0.5, 0.5, 0.5, 0.3)); },
            DeliveryProber = (_, _, _) => Task.FromResult<PhotoStoryDeliveryProbe?>(new PhotoStoryDeliveryProbe(1920, 1080, false, 9)),
        };

        var r1 = await NewService().RenderWithProfileAsync(project, Path.Combine(_dir, "o1", "s_full.mp4"), null, null, PhotoStoryRenderProfile.MasterFor(project));
        Assert.True(r1.Ok, r1.Message);
        Assert.Equal(3, focalCalls);
        Assert.Equal(3, toneCalls);

        // 앱 재시작(새 인스턴스 = 메모리 메모 없음) + 자막만 변경 → 분석 0회 · 컷 캐시 전부 적중
        project.Cards[0].Caption = "바뀐 자막";
        var r2 = await NewService().RenderWithProfileAsync(project, Path.Combine(_dir, "o2", "s_full.mp4"), null, null, PhotoStoryRenderProfile.MasterFor(project));
        Assert.True(r2.Ok, r2.Message);
        Assert.Equal(3, focalCalls);
        Assert.Equal(3, toneCalls);
        Assert.Contains("♻ 컷 캐시 3컷 재사용", r2.Message);

        // 사진 1장 교체(크기 · 수정 시각 변경) → 그 사진만 다시 분석
        File.WriteAllText(project.Cards[1].ImagePath, "replaced image bytes");
        File.SetLastWriteTimeUtc(project.Cards[1].ImagePath, DateTime.UtcNow.AddMinutes(1));
        var r3 = await NewService().RenderWithProfileAsync(project, Path.Combine(_dir, "o3", "s_full.mp4"), null, null, PhotoStoryRenderProfile.MasterFor(project));
        Assert.True(r3.Ok, r3.Message);
        Assert.Equal(4, focalCalls);
        Assert.Equal(4, toneCalls);
    }
}
