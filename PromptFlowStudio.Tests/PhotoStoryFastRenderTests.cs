using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using PromptFlowStudio.Services.Render;
using Xunit;

namespace PromptFlowStudio.Tests;

/// <summary>
/// ⚡ 포토 스토리 고속화 — ① Fast Bloom(1/4 해상도 · 릭 구간만 연산) ② 고속 렌더(720p 연산 → 컷 끝 1080p 업스케일 + cas + 그레인 · 컷 캐시 키 반영)
/// ③ 무거운 컷 우선(LPT) 시작 순서 · NVENC 동시 세션 2.
/// </summary>
[Collection("SerialHeavyFfmpeg")]
public sealed class PhotoStoryFastRenderTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pfs_photostory_fast_" + Guid.NewGuid().ToString("N"));

    public PhotoStoryFastRenderTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static string Graph(string[] args) => args[Array.IndexOf(args, "-filter_complex") + 1];

    private static PhotoStoryLook FullLook()
    {
        var p = new PhotoStoryProject();
        PhotoStoryStylePresets.Apply(p, PhotoStoryStylePreset.DynamicCf);
        return PhotoStoryLook.From(p);
    }

    // ───────────── ① Fast Bloom ─────────────

    [Fact]
    public void FastBloom_QuarterResLayer_HeavyFiltersOnlyInsideLightLeakWindow()
    {
        var o = MotionFilterCompiler.CompileCinematicOverlay(false, false, true, 3.0, 1920, 1080, atmosphere: false, bloom: true);
        const string window = "enable='lt(t,0.2)+gt(t,2.8)'";
        Assert.Contains("[pbg]scale=480:270:flags=fast_bilinear,geq=", o);                       // 1/4 다운스케일 → 문턱 추출
        Assert.Contains(":cb=128:cr=128:" + window + ",gblur=sigma=6:steps=1:" + window + ",scale=1920:1080:flags=bilinear[pbl]", o);   // 릭 구간만 geq·gblur → 원 해상도
        Assert.EndsWith(":shortest=1:" + window, o);                                             // 합성도 같은 구간
        Assert.Equal(3, CountOf(o, window));
        // 블룸 OFF · 라이트 릭 OFF = 블룸 그래프 없음(종전)
        Assert.DoesNotContain("[pbm]", MotionFilterCompiler.CompileCinematicOverlay(false, false, true, 3.0, 1920, 1080, atmosphere: false, bloom: false));
        Assert.Equal("", MotionFilterCompiler.CompileCinematicOverlay(false, false, false, 3.0, 1920, 1080, atmosphere: false, bloom: true));
    }

    private static int CountOf(string s, string part)
    {
        var n = 0;
        for (var i = s.IndexOf(part, StringComparison.Ordinal); i >= 0; i = s.IndexOf(part, i + part.Length, StringComparison.Ordinal)) n++;
        return n;
    }

    // ───────────── ② 고속 렌더 프로파일 ─────────────

    [Fact]
    public void FastProfile_720pCompute_1080pOutput_MasterAndPreviewUnchanged()
    {
        var f = PhotoStoryRenderProfile.Fast;
        Assert.Equal((1280, 720), f.Size(false));
        Assert.Equal((720, 1280), f.Size(true));
        Assert.Equal((1920, 1080), f.OutputSize(false));
        Assert.Equal((1080, 1920), f.OutputSize(true));
        Assert.True(f.UpscaleMaster);
        Assert.False(f.FastPreview);
        Assert.Equal(PhotoStoryComposer.SupersampleFactor, f.Supersample);
        Assert.Equal(FFmpegVideoStitchService.FullSuffix, f.FileSuffix);

        Assert.False(PhotoStoryRenderProfile.Master.UpscaleMaster);
        Assert.Equal(PhotoStoryRenderProfile.Master.Size(false), PhotoStoryRenderProfile.Master.OutputSize(false));
        Assert.False(PhotoStoryRenderProfile.Preview.UpscaleMaster);
        Assert.Equal((854, 480), PhotoStoryRenderProfile.Preview.OutputSize(false));
    }

    [Fact]
    public void MasterFor_FollowsProjectToggle_DefaultOn_AndSurvivesJsonRoundTrip()
    {
        var p = new PhotoStoryProject();
        Assert.True(p.FastCutRender);
        Assert.Same(PhotoStoryRenderProfile.Fast, PhotoStoryRenderProfile.MasterFor(p));
        p.FastCutRender = false;
        Assert.Same(PhotoStoryRenderProfile.Master, PhotoStoryRenderProfile.MasterFor(p));

        p.Cards.Add(new PhotoStoryCard { ImagePath = Path.Combine(_dir, "a.jpg") });
        var back = PhotoStoryComposer.Deserialize(PhotoStoryComposer.Serialize(p), out var err, out _);
        Assert.Null(err);
        Assert.False(back!.FastCutRender);
        var legacy = PhotoStoryComposer.Deserialize("{\"Version\":1,\"Cards\":[{\"ImagePath\":\"" + Path.Combine(_dir, "a.jpg").Replace("\\", "\\\\") + "\"}]}", out err, out _);
        Assert.Null(err);
        Assert.True(legacy!.FastCutRender);                                                    // 이전 프로젝트 파일 = 기본 ON
        Assert.Throws<ArgumentNullException>(() => PhotoStoryRenderProfile.MasterFor(null!));
    }

    [Fact]
    public void FastStillClip_HeavyGraphAt720p_TailUpscalesThenSharpensThenGrains()
    {
        var look = FullLook();
        var (w, h) = PhotoStoryRenderProfile.Fast.Size(false);
        var g = Graph(PhotoStoryComposer.BuildStillClipArgs("p.jpg", "parallax", 3.0, w, h, true, "o.mp4", PhotoStoryRenderProfile.Fast, false, SubjectFocalPoint.Center, null, look)!);
        Assert.Contains("scale=2560:1440:", g);                                                 // 2배 슈퍼샘플 캔버스 = 720p × 2
        Assert.Contains(":s=1280x720:", g);                                                     // zoompan 연산 해상도
        Assert.DoesNotContain("3840:2160", g);
        Assert.Contains(StoryboardStitchService.GradingFilter + "," + FFmpegVideoStitchService.DebandFilter + ",eq=brightness=", g);   // 밴딩 제거는 720p(색보정 뒤)
        Assert.EndsWith(",cas=strength=0.25,scale=1920:1080:flags=lanczos," + MotionFilterCompiler.FilmGrainFilter + ",format=yuv420p[psv]", g);   // ⚡ 9차 스틸 = 720p cas 0.25 → 업스케일
        Assert.Equal(1, CountOf(g, "cas="));                                                    // 선명화는 업스케일 직전 1회
        Assert.Equal(1, CountOf(g, "noise="));                                                  // 그레인은 업스케일 뒤 1회
        // 블룸 · 대기 레이어는 최종 출력(1080p) 기준 크기 → 연산 해상도(720p)로 합성(먼지 밀도 · 블룸 반경 = 본 렌더와 동일)
        Assert.Contains("[pbg]scale=480:270:flags=fast_bilinear,", g);
        Assert.Contains(",scale=1280:720:flags=bilinear[pbl]", g);
        Assert.Contains("color=c=black:s=240x134:", g);
        Assert.Contains(",scale=1280:720:flags=bicubic[paa]", g);

        // 🏢 미세 그레인 · 필름 질감 OFF
        var subtle = look with { SubtleGrain = true };
        Assert.EndsWith(",cas=strength=0.25,scale=1920:1080:flags=lanczos," + MotionFilterCompiler.FilmGrainSubtleFilter + ",format=yuv420p[psv]",
            Graph(PhotoStoryComposer.BuildStillClipArgs("p.jpg", "zoom_in", 3.0, w, h, true, "o.mp4", PhotoStoryRenderProfile.Fast, false, SubjectFocalPoint.Center, null, subtle)!));
        var noFilm = look with { FilmTexture = false };
        Assert.EndsWith(",cas=strength=0.25,scale=1920:1080:flags=lanczos,format=yuv420p[psv]",
            Graph(PhotoStoryComposer.BuildStillClipArgs("p.jpg", "zoom_in", 3.0, w, h, true, "o.mp4", PhotoStoryRenderProfile.Fast, false, SubjectFocalPoint.Center, null, noFilm)!));
        // 세로형 = 720x1280 연산 → 1080x1920 마감
        var (vw, vh) = PhotoStoryRenderProfile.Fast.Size(true);
        Assert.Contains(",cas=strength=0.25,scale=1080:1920:flags=lanczos,",
            Graph(PhotoStoryComposer.BuildStillClipArgs("p.jpg", "zoom_in", 3.0, vw, vh, true, "o.mp4", PhotoStoryRenderProfile.Fast, false, SubjectFocalPoint.Center, null, look)!));
    }

    [Fact]
    public void MasterAndPreviewClips_HaveNoUpscaleTail_AndKeepTheirFinishChains()
    {
        var look = FullLook();
        var master = Graph(PhotoStoryComposer.BuildStillClipArgs("p.jpg", "parallax", 3.0, 1920, 1080, true, "o.mp4", PhotoStoryRenderProfile.Master, false, SubjectFocalPoint.Center, null, look)!);
        Assert.Contains(FFmpegVideoStitchService.AdaptiveQualityChain, master);                 // 1080p 직접: 밴딩 제거 + cas 0.35 그대로
        Assert.DoesNotContain(":flags=lanczos,cas=", master);
        Assert.EndsWith("," + MotionFilterCompiler.FilmGrainFilter + ",format=yuv420p[psv]", master);
        Assert.Equal("", PhotoStoryComposer.BuildUpscaleTail(PhotoStoryRenderProfile.Master, 1920, 1080, look));
        Assert.Equal("", PhotoStoryComposer.BuildUpscaleTail(PhotoStoryRenderProfile.Preview, 854, 480, look));
        // OverlaySegment(프로파일) — 업스케일이 아니면 5인자와 문자열까지 동일
        Assert.Equal(PhotoStoryComposer.OverlaySegment(look, true, 3.0, 1920, 1080), PhotoStoryComposer.OverlaySegment(look, true, 3.0, 1920, 1080, PhotoStoryRenderProfile.Master));
        Assert.Equal(PhotoStoryComposer.OverlaySegment(look, true, 3.0, 854, 480), PhotoStoryComposer.OverlaySegment(look, true, 3.0, 854, 480, PhotoStoryRenderProfile.Preview));
        // 오버레이 확장 오버로드 — grain:true · 레이어 0 = 9인자와 동일
        Assert.Equal(MotionFilterCompiler.CompileCinematicOverlay(true, false, true, 3.0, 1920, 1080, true, true, false),
                     MotionFilterCompiler.CompileCinematicOverlay(true, false, true, 3.0, 1920, 1080, true, true, false, grain: true, 0, 0));
    }

    [Fact]
    public void FastVideoClip_LowResAiCard_UsesSingleUpscaleSharpen_NoDoubleCas()
    {
        var look = FullLook();
        var (w, h) = PhotoStoryRenderProfile.Fast.Size(false);
        var g = Graph(PhotoStoryComposer.BuildVideoClipArgs("c.mp4", 3.0, w, h, true, "o.mp4", PhotoStoryRenderProfile.Fast, false, null, lowResAiVideo: true, look));
        Assert.Equal(1, CountOf(g, "cas="));
        Assert.DoesNotContain(FFmpegVideoStitchService.TurboSharpenFilter, g);
        Assert.Contains(",scale=1920:1080:flags=lanczos,cas=strength=0.35,", g);
        // 본 렌더는 종전대로 cas 0.48
        Assert.Contains(FFmpegVideoStitchService.TurboSharpenFilter,
            Graph(PhotoStoryComposer.BuildVideoClipArgs("c.mp4", 3.0, 1920, 1080, true, "o.mp4", PhotoStoryRenderProfile.Master, false, null, lowResAiVideo: true, look)));
    }

    // ───────────── ② 컷 캐시 키 ─────────────

    [Fact]
    public void CutCacheKey_DiffersBetweenFastAndMaster_ButNotForCaptionsBgmOrOutro()
    {
        var src = Path.Combine(_dir, "p.jpg");
        File.WriteAllText(src, "img");
        var fp = PhotoStoryCutCache.SourceFingerprint(src)!;
        var look = FullLook();
        string Key(PhotoStoryRenderProfile prof, string outPath)
        {
            var (w, h) = prof.Size(false);
            var a = PhotoStoryComposer.BuildStillClipArgs(src, "orbit", 3.0, w, h, true, outPath, prof, false, SubjectFocalPoint.Center, null, look)!;
            return PhotoStoryCutCache.ComputeKey(fp, a, src, outPath);
        }
        var fast = Key(PhotoStoryRenderProfile.Fast, Path.Combine(_dir, "w1", "photo_00.mp4"));
        Assert.Equal(fast, Key(PhotoStoryRenderProfile.Fast, Path.Combine(_dir, "w2", "photo_00.mp4")));   // 작업 폴더가 달라도 같은 키
        Assert.NotEqual(fast, Key(PhotoStoryRenderProfile.Master, Path.Combine(_dir, "w1", "photo_00.mp4")));
        Assert.NotEqual(fast, Key(PhotoStoryRenderProfile.Preview, Path.Combine(_dir, "w1", "photo_00.mp4")));
    }

    [Fact]
    public async Task Render_Fast_CaptionBgmOutroChangesReuseCache_ResolutionSwitchRerenders_DeliveryIs1080p()
    {
        var cache = Path.Combine(_dir, "cutcache");
        var calls = new List<string[]>();
        var probeSize = (W: 1920, H: 1080);
        var service = new PhotoStoryService(() => "ffmpeg", Recorder(calls), Stitcher(Recorder(calls)))
        {
            CutCacheDir = cache,
            DeliveryProber = (_, _, _) => Task.FromResult<PhotoStoryDeliveryProbe?>(new PhotoStoryDeliveryProbe(probeSize.W, probeSize.H, false, 7.5)),
        };
        var project = new PhotoStoryProject { Title = "고속", BrandOutro = false, TransitionSfx = false, AutoColorHarmonize = false, SubjectFraming = false };
        for (var i = 0; i < 3; i++)
        {
            var p = Path.Combine(_dir, "p" + i + ".jpg");
            File.WriteAllText(p, "img" + i);
            project.Cards.Add(new PhotoStoryCard { ImagePath = p, MotionKey = i == 1 ? "orbit" : "zoom_in", Caption = "컷 " + i });
        }
        var profile = PhotoStoryRenderProfile.MasterFor(project);
        Assert.Same(PhotoStoryRenderProfile.Fast, profile);

        var r1 = await service.RenderWithProfileAsync(project, Path.Combine(_dir, "o1", "s_full.mp4"), null, null, profile);
        Assert.True(r1.Ok, r1.Message);
        Assert.Equal(3, calls.Count(IsClip));
        Assert.All(calls.Where(IsClip), a => Assert.Contains(",cas=strength=0.25,scale=1920:1080:flags=lanczos", Graph(a)));   // 스틸 컷 = 720p cas → 업스케일(9차)
        Assert.Contains("⚡ 고속 렌더(1280x720 연산 → 1920x1080 업스케일 마감)", r1.Message);
        Assert.NotNull(r1.Delivery);
        Assert.True(r1.Delivery!.Probed);
        Assert.False(r1.Delivery.Issues.HasFlag(PhotoStoryDeliveryIssue.ResolutionMismatch));   // 납품 기대 해상도 = 최종 1080p(연산 720p 아님)
        probeSize = (1280, 720);
        var r1b = await service.RenderWithProfileAsync(project, Path.Combine(_dir, "o1b", "s_full.mp4"), null, null, profile);
        Assert.True(r1b.Delivery!.Issues.HasFlag(PhotoStoryDeliveryIssue.ResolutionMismatch));   // 720p 로 남으면 납품 게이트가 잡는다
        probeSize = (1920, 1080);

        // 자막 · BGM · 아웃트로만 변경 → 컷 렌더 0회
        calls.Clear();
        project.Cards[0].Caption = "바뀐 자막";
        project.BgmId = "local";
        project.BrandOutro = true;
        project.OutroCompany = "회사";
        var r2 = await service.RenderWithProfileAsync(project, Path.Combine(_dir, "o2", "s_full.mp4"), null, null, PhotoStoryRenderProfile.MasterFor(project));
        Assert.True(r2.Ok, r2.Message);
        Assert.Empty(calls.Where(IsClip));
        Assert.Contains("♻ 컷 캐시 3컷 재사용", r2.Message);

        // 해상도 옵션 전환(고속 OFF = 1080p 직접) → 키가 달라 전 컷 재렌더
        calls.Clear();
        project.FastCutRender = false;
        var r3 = await service.RenderWithProfileAsync(project, Path.Combine(_dir, "o3", "s_full.mp4"), null, null, PhotoStoryRenderProfile.MasterFor(project));
        Assert.True(r3.Ok, r3.Message);
        Assert.Equal(3, calls.Count(IsClip));
        Assert.DoesNotContain("재사용", r3.Message);   // 14차 — 납품 요약의 '♻ 캐시 적중 0/3컷' 비율 문구는 재사용이 아님
        Assert.Contains("♻ 캐시 적중 0/3컷", r3.Message);
        Assert.DoesNotContain("고속 렌더", r3.Message);
    }

    // ───────────── ③ 병렬 · 인코더 ─────────────

    [Fact]
    public void CutRenderOrder_DualLayerCutsFirst_StableOtherwise()
    {
        var cards = new List<PhotoStoryCard>
        {
            new() { ImagePath = "a.jpg", MotionKey = "zoom_in", DurationSec = 3.0 },
            new() { ImagePath = "b.jpg", MotionKey = "orbit", DurationSec = 3.0 },
            new() { ImagePath = "c.jpg", MotionKey = "zoom_out", DurationSec = 3.0 },
            new() { ImagePath = "d.jpg", MotionKey = "parallax", DurationSec = 2.5 },
            new() { ImagePath = "e.mp4", MotionKey = "orbit", DurationSec = 4.0 },   // 영상 카드는 이중 레이어 없음
        };
        var dual = new PhotoStoryLook(true, true, true, true) { DualLayer = true };
        Assert.Equal(new[] { 1, 3, 4, 0, 2 }, PhotoStoryComposer.CutRenderOrder(cards, dual));   // 6.0 · 5.0 · 4.0 · 3.0 · 3.0(원래 순서)
        Assert.Equal(new[] { 4, 0, 1, 2, 3 }, PhotoStoryComposer.CutRenderOrder(cards, dual with { DualLayer = false }));
        Assert.Empty(PhotoStoryComposer.CutRenderOrder(new List<PhotoStoryCard>(), dual));
        Assert.Equal(6.0, PhotoStoryComposer.EstimateCutCost(cards, 1, dual));
    }

    [Fact]
    public void Concurrency_CutLimitEightWithMemoryCap_NvencSessionsCappedAtTwo()
    {
        // 종전 실측(16스레드 · 8컷 · 대기 geq 컷마다 재계산): 상한 4 가 6·8 보다 빠름(4.54s / 4.75s / 4.99s).
        // 5차: 대기 레이어 선렌더로 컷 CPU −35~40% → 상한 8 이 빠름(전체 11.50s → 10.91s) · 저메모리 PC 는 2GB 당 1 로 제한
        Assert.Equal(8, PhotoStoryService.MaxParallelStills);
        Assert.Equal(PhotoStoryService.CutRenderConcurrency(false, Environment.ProcessorCount, GC.GetGCMemoryInfo().TotalAvailableMemoryBytes),
                     PhotoStoryService.CutRenderConcurrency(fastPreview: false));
        Assert.Equal(8, PhotoStoryService.CutRenderConcurrency(false, 16, 48L << 30));
        Assert.Equal(8, PhotoStoryService.CutRenderConcurrency(false, 16, 16L << 30));
        Assert.Equal(4, PhotoStoryService.CutRenderConcurrency(false, 16, 8L << 30));
        Assert.Equal(2, PhotoStoryService.CutRenderConcurrency(false, 16, 2L << 30));
        Assert.Equal(4, PhotoStoryService.CutRenderConcurrency(false, 8, 0));        // 메모리 불명 = 코어 기준만
        Assert.Equal(2, PhotoStoryService.CutRenderConcurrency(false, 2, 64L << 30));
        Assert.Equal(8, PhotoStoryService.CutRenderConcurrency(true, 32, 2L << 30));  // ⚡ 프리뷰(480p)는 메모리 상한 없음(종전)
        Assert.Equal(2, GpuEncodeRunner.MaxConcurrentGpuEncodes);
        Assert.True(GpuEncodeRunner.ShortClipThresholdSec > PhotoStoryComposer.MaxCutSec);       // 포토 스토리 컷(≤4.5초)은 항상 CPU — NVENC 세션은 합본·번인 패스만
    }

    [Fact]
    public async Task GpuRunner_ThirdConcurrentNvencJob_RunsOnCpuWithoutWaiting()
    {
        var detector = new HardwareAccelDetector(() => "ffmpeg", (_, _) => Task.FromResult<string?>(" V....D h264_nvenc"), (_, _, _) => Task.FromResult(true));
        var gate = new TaskCompletionSource();
        var seen = new List<string>();
        var gpu = new GpuEncodeRunner(detector, async (_, args, _) =>
        {
            var enc = args[args.ToList().IndexOf("-c:v") + 1];
            lock (seen) seen.Add(enc);
            if (enc == GpuEncodeRunner.NvencEncoder) await gate.Task;
            return true;
        }, enabled: true);
        string[] Job(int k) => ["-y", "-i", "in.mp4", "-c:v", "libx264", "-preset", "fast", "-crf", "18", "-pix_fmt", "yuv420p", "out" + k + ".mp4"];   // 길이 불명 = NVENC 대상
        var a = gpu.RunAsync("ffmpeg", Job(1), default);
        var b = gpu.RunAsync("ffmpeg", Job(2), default);
        await Task.Delay(50);
        Assert.True(await gpu.RunAsync("ffmpeg", Job(3), default));                              // 세 번째는 기다리지 않고 CPU 로 즉시 완료
        gate.SetResult();
        Assert.True(await a);
        Assert.True(await b);
        Assert.Equal(2, seen.Count(e => e == GpuEncodeRunner.NvencEncoder));
        Assert.Equal(1, seen.Count(e => e == GpuEncodeRunner.SoftwareEncoder));
    }

    // ───────────── 실 ffmpeg ─────────────

    [Fact]
    [Trait("Speed", "Slow")]
    public async Task RealFfmpeg_FastCut_Is1080p_KeepsColor_AndFastBloomGraphRuns()
    {
        var ff = Environment.GetEnvironmentVariable("PFS_FFMPEG") is { Length: > 0 } env && File.Exists(env) ? env : PromptFlowStudio.Services.Engines.CliPathResolver.GetExecutablePath("ffmpeg", "ffmpeg.exe");
        if (ff is null || !File.Exists(ff)) return;   // ffmpeg 없음 = 생략
        var photo = Path.Combine(_dir, "color.jpg");
        Assert.Equal(0, (await Run(ff, "-y", "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "testsrc2=size=1600x1200:rate=1", "-frames:v", "1", photo)).Code);   // 유채색 사진
        var look = FullLook();
        var (w, h) = PhotoStoryRenderProfile.Fast.Size(false);
        var clip = Path.Combine(_dir, "fast.mp4");
        var args = PhotoStoryComposer.BuildStillClipArgs(photo, "parallax", 2.0, w, h, true, clip, PhotoStoryRenderProfile.Fast, false, SubjectFocalPoint.Center, null, look)!;
        var r = await Run(ff, args);
        Assert.True(r.Code == 0, r.Err);
        // 0.1초(블룸 구간) 프레임 — 해상도 1920x1080 · 채도 유지(무채색으로 바뀌지 않음)
        var s = await Run(ff, "-hide_banner", "-ss", "0.1", "-i", clip, "-frames:v", "1", "-vf", "signalstats,metadata=print:key=lavfi.signalstats.SATAVG", "-f", "null", "-");
        Assert.Contains("1920x1080", s.Err);
        var m = System.Text.RegularExpressions.Regex.Match(s.Err, @"SATAVG=([0-9.]+)");
        Assert.True(m.Success, s.Err);
        Assert.True(double.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) > 20, "채도 손실: " + m.Value);
    }

    private static async Task<(int Code, string Err)> Run(string exe, params string[] args)
    {
        var psi = new System.Diagnostics.ProcessStartInfo(exe) { UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true, CreateNoWindow = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = System.Diagnostics.Process.Start(psi)!;
        var o = p.StandardOutput.ReadToEndAsync();
        var e = p.StandardError.ReadToEndAsync();
        await p.WaitForExitAsync();
        await o;
        return (p.ExitCode, await e);
    }

    // ───────────── 도우미 ─────────────

    private static bool IsClip(string[] a) => Path.GetFileName(a[^1]).StartsWith("photo_", StringComparison.Ordinal);

    private static FfmpegRunner Recorder(List<string[]> calls) => (_, args, _) =>
    {
        var a = args.ToArray();
        lock (calls) calls.Add(a);
        File.WriteAllText(a[^1], "out");
        return Task.FromResult(true);
    };

    private static Func<BrandOutro?, FFmpegVideoStitchService> Stitcher(FfmpegRunner runner)
        => outro => new FFmpegVideoStitchService(() => "ffmpeg", runner, (_, _, _) => Task.FromResult<StitchProbe?>(new StitchProbe(1920, 1080, HasAudio: false, Fps: 24)))
        {
            StreamSpecProber = (_, _, _) => Task.FromResult<StitchStreamSpec?>(new StitchStreamSpec("h264", "yuv420p", null, 0, 0)),
            DurationProber = (_, _, _) => Task.FromResult<double?>(null),
            BrandOutroProvider = () => outro, OutroFontResolver = static () => null,
            SubtitlePostProcessorOverride = new PromptFlowStudio.Services.Export.SubtitlePostProcessor(Path.Combine(Path.GetTempPath(), "pfs_no_dict_" + Guid.NewGuid().ToString("N") + ".json")),
        };
}
