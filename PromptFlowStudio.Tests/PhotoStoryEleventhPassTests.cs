using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PromptFlowStudio.Services.AI;
using PromptFlowStudio.Services.Export;
using PromptFlowStudio.Services.Render;
using PromptFlowStudio.Services.Storyboard;
using PromptFlowStudio.ViewModels;
using Xunit;

namespace PromptFlowStudio.Tests;

/// <summary>
/// 📸 포토 스토리 11차 — ♻ 렌더 전 컷 캐시 예측(적중/재렌더 예상 컷 수 · 깊이 맵 내용 해시 키) · 🔁 분석 단일 실행 ·
/// 🛡 사이드카 깊이 맵 헤더 검사 · 📐 비율 정규화 · 깊이 컷 실패 시 타원 재시도 · 필터그래프 안전 검사.
/// </summary>
public sealed class PhotoStoryEleventhPassTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pfs_photostory_11th_" + Guid.NewGuid().ToString("N"));

    public PhotoStoryEleventhPassTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    // ───────────── 헤더 바이트 생성기(CRC 미검사 — 헤더 파서 전용) ─────────────

    private static void Be32(List<byte> b, int v) { b.Add((byte)(v >> 24)); b.Add((byte)(v >> 16)); b.Add((byte)(v >> 8)); b.Add((byte)v); }

    private static void Chunk(List<byte> b, string type, byte[] data)
    {
        Be32(b, data.Length);
        foreach (var c in type) b.Add((byte)c);
        b.AddRange(data);
        Be32(b, 0);
    }

    /// <summary>최소 PNG 헤더(IHDR · [acTL] · IDAT · IEND).</summary>
    internal static byte[] Png(int w, int h, byte depth = 8, byte color = 0, bool animated = false)
    {
        var b = new List<byte> { 0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A };
        var ihdr = new List<byte>();
        Be32(ihdr, w);
        Be32(ihdr, h);
        ihdr.AddRange(new byte[] { depth, color, 0, 0, 0 });
        Chunk(b, "IHDR", ihdr.ToArray());
        if (animated) Chunk(b, "acTL", new byte[8]);
        Chunk(b, "IDAT", new byte[] { 0x78, 0x9C, 0x03, 0x00 });
        Chunk(b, "IEND", Array.Empty<byte>());
        return b.ToArray();
    }

    /// <summary>최소 JPEG 헤더(SOI · APP0 · SOF0/2).</summary>
    private static byte[] Jpeg(int w, int h, int components = 1, int precision = 8, byte sof = 0xC0)
    {
        var b = new List<byte> { 0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10 };
        b.AddRange(new byte[14]);
        b.AddRange(new byte[] { 0xFF, sof });
        var len = 8 + 3 * components;
        b.Add((byte)(len >> 8)); b.Add((byte)len);
        b.Add((byte)precision);
        b.Add((byte)(h >> 8)); b.Add((byte)h);
        b.Add((byte)(w >> 8)); b.Add((byte)w);
        b.Add((byte)components);
        for (var i = 0; i < components; i++) b.AddRange(new byte[] { (byte)(i + 1), 0x11, 0 });
        b.AddRange(new byte[] { 0xFF, 0xD9 });
        return b.ToArray();
    }

    private string Write(string name, byte[] bytes)
    {
        var p = Path.Combine(_dir, name);
        File.WriteAllBytes(p, bytes);
        return p;
    }

    private string Text(string name, string content = "x")
    {
        var p = Path.Combine(_dir, name);
        File.WriteAllText(p, content);
        return p;
    }

    // ───────────── 1. 🛡 깊이 맵 헤더 검사 ─────────────

    [Theory]
    [InlineData((byte)8, (byte)0, 1)]    // 회색 8비트
    [InlineData((byte)16, (byte)0, 1)]   // 회색 16비트(깊이 도구 기본 출력)
    [InlineData((byte)8, (byte)2, 3)]    // RGB
    [InlineData((byte)4, (byte)3, 1)]    // 팔레트
    [InlineData((byte)8, (byte)4, 2)]    // 회색 + 알파
    [InlineData((byte)16, (byte)6, 4)]   // RGBA 16비트
    public void Inspector_AcceptsEveryStillPngChannelLayout(byte depth, byte color, int channels)
    {
        Assert.True(DepthMapInspector.TryInspect(Write("d.png", Png(640, 480, depth, color)), out var info));
        Assert.Equal(new DepthMapInfo(640, 480, "png", channels), info);
    }

    [Fact]
    public void Inspector_RejectsCorruptAnimatedOddDepthAndOutOfRangeSizes()
    {
        Assert.False(DepthMapInspector.TryInspect(Text("t.png", "depth"), out _));                     // 텍스트(이름만 png)
        Assert.False(DepthMapInspector.TryInspect(Write("a.png", Png(64, 64, animated: true)), out _)); // APNG = 다중 프레임
        Assert.False(DepthMapInspector.TryInspect(Write("b.png", Png(64, 64, depth: 16, color: 3)), out _)); // 팔레트 16비트 = 규격 위반
        Assert.False(DepthMapInspector.TryInspect(Write("c.png", Png(64, 64, color: 5)), out _));       // 없는 색 형식
        Assert.False(DepthMapInspector.TryInspect(Write("s.png", Png(4, 4)), out _));                   // 한 변 < 8
        Assert.False(DepthMapInspector.TryInspect(Write("l.png", Png(20000, 64)), out _));              // 한 변 > 16384
        Assert.False(DepthMapInspector.TryInspect(Write("tr.png", Png(64, 64)[..20]), out _));          // IHDR 잘림
        Assert.False(DepthMapInspector.TryInspect(Path.Combine(_dir, "none.png"), out _));
        Assert.False(DepthMapInspector.TryInspect(null, out _));
    }

    [Fact]
    public void Inspector_Jpeg_GrayAndRgbPass_CmykAnd12BitRejected_ButSourceSizeStillReadable()
    {
        Assert.True(DepthMapInspector.TryInspect(Write("g.jpg", Jpeg(320, 240)), out var g));
        Assert.Equal(new DepthMapInfo(320, 240, "jpeg", 1), g);
        Assert.True(DepthMapInspector.TryInspect(Write("p.jpg", Jpeg(320, 240, 3, sof: 0xC2)), out var p));   // 프로그레시브
        Assert.Equal(3, p.Channels);
        var cmyk = Write("k.jpg", Jpeg(400, 300, 4));
        Assert.False(DepthMapInspector.TryInspect(cmyk, out _));                                     // CMYK = 반전 위험
        Assert.False(DepthMapInspector.TryInspect(Write("12.jpg", Jpeg(320, 240, precision: 12)), out _));
        Assert.True(DepthMapInspector.TryReadSize(cmyk, out var w, out var h));                      // 원본 사진 크기 읽기는 느슨하게
        Assert.Equal((400, 300), (w, h));
        Assert.False(DepthMapInspector.TryReadSize(Text("x.webp"), out _, out _));                   // 미지원 형식 = 정규화 생략
    }

    // ───────────── 2. 📐 비율 정규화 ─────────────

    [Fact]
    public void AspectNormalize_OnlyWhenRatiosDiffer_RotatedRatioCountsAsSame()
    {
        Assert.Null(DepthMaskChain.AspectNormalizeSize(640, 480, 4032, 3024));          // 4:3 = 4:3
        Assert.Null(DepthMaskChain.AspectNormalizeSize(642, 480, 4032, 3024));          // 0.3% 차 = 허용
        Assert.Null(DepthMaskChain.AspectNormalizeSize(480, 640, 4032, 3024));          // EXIF 90° 회전 비율
        Assert.Equal((512, 384), DepthMaskChain.AspectNormalizeSize(512, 512, 4032, 3024));   // 1:1 깊이 맵 → 4:3
        Assert.Equal((518, 292), DepthMaskChain.AspectNormalizeSize(518, 518, 1920, 1080));   // 짝수 · 가로 유지
        Assert.Null(DepthMaskChain.AspectNormalizeSize(0, 480, 4032, 3024));
    }

    [Fact]
    public void DepthChain_WithSource_NormalizesMismatchedDepth_MatchedIsByteIdenticalToLegacy()
    {
        var photo = Write("p.png", Png(1600, 1200, color: 2));
        var square = Write("p.depth.png", Png(512, 512));
        var chain = DepthMaskChain.Build(square, 1920, 1080, fill: true, 0.5, 0.5, photo);
        Assert.Contains(",format=gray,scale=512:384:flags=bilinear,setsar=1,scale=1920:1080:force_original_aspect_ratio=increase", chain);
        Assert.True(MotionFilterCompiler.IsSafeDepthMaskChain(chain));

        var matched = Write("q.depth.png", Png(800, 600));
        Assert.Equal(DepthMaskChain.Build(matched, 1920, 1080, false, 0.5, 0.5), DepthMaskChain.Build(matched, 1920, 1080, false, 0.5, 0.5, photo));
        Assert.Equal(DepthMaskChain.Build(square, 1920, 1080, false, 0.5, 0.5), DepthMaskChain.Build(square, 1920, 1080, false, 0.5, 0.5, Text("u.webp")));   // 원본 크기 모름 = 종전
    }

    // ───────────── 3. 🛡 필터그래프 안전 검사 ─────────────

    [Fact]
    public void SafeChain_AcceptsEscapedPathsWithBracketsAndQuotes_RejectsLabelsSeparatorsAndUnclosedQuotes()
    {
        Assert.True(MotionFilterCompiler.IsSafeDepthMaskChain(DepthMaskChain.Build(@"C:\a [1]\b;c.depth.png", 1920, 1080, false, 0.5, 0.5)));
        Assert.True(MotionFilterCompiler.IsSafeDepthMaskChain(DepthMaskChain.Build(@"C:\it's\d.depth.png", 1920, 1080, true, 0.5, 0.5)));
        Assert.False(MotionFilterCompiler.IsSafeDepthMaskChain(null));
        Assert.False(MotionFilterCompiler.IsSafeDepthMaskChain("color=c=white:s=16x16"));                // movie= 아님
        Assert.False(MotionFilterCompiler.IsSafeDepthMaskChain("movie=filename='a.png'[x];[x]null"));   // 라벨 · 체인 구분자 노출
        Assert.False(MotionFilterCompiler.IsSafeDepthMaskChain("movie=filename='a.png,format=gray"));   // 닫히지 않은 따옴표

        var dual = StillMotionStyle.Classic with { DualLayer = true };
        var ellipse = MotionFilterCompiler.CompileStill("parallax", 1920, 1080, 24, 3.0, 0.5, 0.5, dual);
        Assert.Equal(ellipse, MotionFilterCompiler.CompileStill("parallax", 1920, 1080, 24, 3.0, 0.5, 0.5, dual with { DepthMaskChain = "movie=filename='a.png'[x];[x]null" }));
    }

    // ───────────── 4. 렌더 경로 폴백(주입 실행기) ─────────────

    private static string Graph(string[] args) => args[Array.IndexOf(args, "-filter_complex") + 1];

    private static FfmpegRunner Recorder(List<string[]> calls, Func<string[], bool>? fail = null) => (_, args, _) =>
    {
        var a = args.ToArray();
        lock (calls) calls.Add(a);
        if (fail is not null && fail(a)) return Task.FromResult(false);
        File.WriteAllText(a[^1], "out-" + Guid.NewGuid().ToString("N"));
        return Task.FromResult(true);
    };

    private static Func<BrandOutro?, FFmpegVideoStitchService> Stitcher(FfmpegRunner runner)
        => outro => new FFmpegVideoStitchService(() => "ffmpeg", runner, (_, _, _) => Task.FromResult<StitchProbe?>(new StitchProbe(1920, 1080, HasAudio: false, Fps: 24)))
        {
            StreamSpecProber = (_, _, _) => Task.FromResult<StitchStreamSpec?>(new StitchStreamSpec("h264", "yuv420p", null, 0, 0)),
            DurationProber = (_, _, _) => Task.FromResult<double?>(null),
            BrandOutroProvider = () => outro, OutroFontResolver = static () => null, SubtitleFontResolver = static () => null,
            SubtitlePostProcessorOverride = new SubtitlePostProcessor(Path.Combine(Path.GetTempPath(), "pfs_no_dict_" + Guid.NewGuid().ToString("N") + ".json")),
        };

    private static bool IsClip(string[] a) => Path.GetFileName(a[^1]).StartsWith("photo_", StringComparison.Ordinal);

    private PhotoStoryProject DepthProject(string tag)
    {
        var p = new PhotoStoryProject { Title = "깊이", BrandOutro = false, TransitionSfx = false, AutoColorHarmonize = false, DualLayerParallax = true };
        p.Cards.Add(new PhotoStoryCard { ImagePath = Text(tag + "0.jpg"), MotionKey = "parallax" });
        p.Cards.Add(new PhotoStoryCard { ImagePath = Text(tag + "1.jpg"), MotionKey = "zoom_in" });
        p.Cards.Add(new PhotoStoryCard { ImagePath = Text(tag + "2.jpg"), MotionKey = "orbit" });
        return p;
    }

    [Fact]
    public async Task Render_CorruptSidecar_IsRejectedBeforeFfmpeg_EllipseFallback()
    {
        var p = DepthProject("c");
        Text("c0.depth.png", "not a png");                      // 사이드카 존재 · 헤더 불량
        var calls = new List<string[]>();
        var r = await new PhotoStoryService(() => "ffmpeg", Recorder(calls), Stitcher(Recorder(calls)))
            .RenderWithProfileAsync(p, Path.Combine(_dir, "c", "s.mp4"), null, null, PhotoStoryRenderProfile.Master);
        Assert.True(r.Ok, r.Message);
        Assert.DoesNotContain(calls.Where(IsClip), a => Graph(a).Contains("movie="));
        Assert.DoesNotContain("🧠", r.Message);
    }

    [Fact]
    public async Task Render_DepthCutFailsInFfmpeg_RetriesThatCutWithEllipse_RenderSucceeds()
    {
        var p = DepthProject("f");
        Write("f0.depth.png", Png(80, 60));                      // 헤더는 정상 → ffmpeg 단계에서 실패하는 경우(디코딩 불가 등) 재현 · 다른 테스트와 겹치지 않는 내용(실패 지문은 프로세스 전역)
        var calls = new List<string[]>();
        var runner = Recorder(calls, a => IsClip(a) && Graph(a).Contains("movie="));
        var r = await new PhotoStoryService(() => "ffmpeg", runner, Stitcher(runner))
            .RenderWithProfileAsync(p, Path.Combine(_dir, "f", "s.mp4"), null, null, PhotoStoryRenderProfile.Master);
        Assert.True(r.Ok, r.Message);
        var clip0 = calls.Where(a => IsClip(a) && a[^1].EndsWith("photo_00.mp4", StringComparison.Ordinal)).ToArray();
        Assert.Equal(2, clip0.Length);                            // 깊이 시도 1 + 타원 재시도 1
        Assert.Contains("movie=", Graph(clip0[0]));
        Assert.Contains("geq=lum=", Graph(clip0[1]));
        Assert.DoesNotContain("🧠", r.Message);                  // 실제로 깊이 마스크를 쓴 컷 0

        // 같은 내용 재렌더 = 실패할 깊이 시도 없이 곧바로 타원(ffmpeg 1회)
        calls.Clear();
        var r2 = await new PhotoStoryService(() => "ffmpeg", runner, Stitcher(runner))
            .RenderWithProfileAsync(p, Path.Combine(_dir, "f2", "s.mp4"), null, null, PhotoStoryRenderProfile.Master);
        Assert.True(r2.Ok, r2.Message);
        Assert.Single(calls, a => IsClip(a) && a[^1].EndsWith("photo_00.mp4", StringComparison.Ordinal));
        Assert.DoesNotContain(calls.Where(IsClip), a => Graph(a).Contains("movie="));
    }

    // ───────────── 5. ♻ 렌더 전 캐시 예측 ─────────────

    private PhotoStoryService CachedService(List<string[]> calls, string cache)
        => new(() => "ffmpeg", Recorder(calls), Stitcher(Recorder(calls))) { CutCacheDir = cache };

    [Fact]
    public async Task Predict_CountsHitsAndMisses_ExactlyLikeTheRenderCache()
    {
        var cache = Path.Combine(_dir, "cache");
        var p = DepthProject("k");
        var profile = PhotoStoryRenderProfile.Master;
        var calls = new List<string[]>();
        var svc = CachedService(calls, cache);

        var cold = await svc.PredictCutCacheAsync(p, profile);
        Assert.Equal(new PhotoStoryCachePlan(3, 0, 3, true, 0), cold);
        Assert.Equal("♻ 캐시 적중 예상 0컷 · 재렌더 3컷", cold.Summary);
        Assert.True((await svc.RenderWithProfileAsync(p, Path.Combine(_dir, "k1", "s.mp4"), null, null, profile)).Ok);

        Assert.Equal(new PhotoStoryCachePlan(3, 3, 0, true, 0), await svc.PredictCutCacheAsync(p, profile));
        p.Cards[0].Caption = "자막만 바꿈";                            // 자막 없음 → 있음 = 중간 컷 프로파일로 바뀌어 전부 재렌더(렌더 규칙과 같게)
        var captioned = await svc.PredictCutCacheAsync(p, profile);
        p.Cards[0].Caption = "";
        Assert.Equal(0, captioned.Hits);
        p.Cards[1].MotionKey = "zoom_out";                             // 1컷만 모션 변경
        var oneMiss = await svc.PredictCutCacheAsync(p, profile);
        Assert.Equal((2, 1), (oneMiss.Hits, oneMiss.Misses));

        // 예측이 맞는지 — 실제 렌더의 캐시 적중 수와 같다
        var r = await svc.RenderWithProfileAsync(p, Path.Combine(_dir, "k2", "s.mp4"), null, null, profile);
        Assert.Contains("♻ 컷 캐시 2컷 재사용", r.Message);
        Assert.Equal(new PhotoStoryCachePlan(3, 0, 3, false, 0), await new PhotoStoryService(() => "ffmpeg", Recorder(calls), Stitcher(Recorder(calls))).PredictCutCacheAsync(p, profile));
        Assert.Equal("", new PhotoStoryCachePlan(3, 0, 3, false, 0).Summary);
    }

    [Fact]
    public async Task CutKey_IncludesSidecarDepthPresenceAndContentHash_TouchOnlyStillHits()
    {
        var cache = Path.Combine(_dir, "dcache");
        var p = DepthProject("h");
        var profile = PhotoStoryRenderProfile.Master;
        var svc = CachedService(new List<string[]>(), cache);
        Assert.True((await svc.RenderWithProfileAsync(p, Path.Combine(_dir, "h1", "s.mp4"), null, null, profile)).Ok);
        Assert.Equal(3, (await svc.PredictCutCacheAsync(p, profile)).Hits);

        var depth = Write("h0.depth.png", Png(64, 48));                 // 사이드카 등장 → 패럴랙스 컷만 재렌더 예상
        var appeared = await svc.PredictCutCacheAsync(p, profile);
        Assert.Equal((2, 1), (appeared.Hits, appeared.Misses));
        var r = await svc.RenderWithProfileAsync(p, Path.Combine(_dir, "h2", "s.mp4"), null, null, profile);
        Assert.Contains("🧠 깊이 맵 2.5D 1컷", r.Message);
        Assert.Equal(3, (await svc.PredictCutCacheAsync(p, profile)).Hits);

        File.WriteAllBytes(depth, Png(64, 48, depth: 16));               // 같은 경로 · 내용 변경 → 재렌더
        File.SetLastWriteTimeUtc(depth, DateTime.UtcNow.AddMinutes(-5));
        Assert.Equal(2, (await svc.PredictCutCacheAsync(p, profile)).Hits);
        File.WriteAllBytes(depth, Png(64, 48));                          // 원래 내용으로 되돌림(시각은 새로) → 다시 적중
        File.SetLastWriteTimeUtc(depth, DateTime.UtcNow.AddMinutes(1));
        Assert.Equal(3, (await svc.PredictCutCacheAsync(p, profile)).Hits);

        File.Delete(depth);                                              // 사이드카 제거 → 타원 컷 키(처음 렌더한 항목) 적중
        Assert.Equal(3, (await svc.PredictCutCacheAsync(p, profile)).Hits);
    }

    [Fact]
    public async Task Predict_UncachedFocalAnalysis_CountsAsUnknownMiss_NoAnalyzerRun()
    {
        var cache = Path.Combine(_dir, "fcache");
        var p = DepthProject("a");
        p.SubjectFraming = true;
        var runs = 0;
        var svc = new PhotoStoryService(() => "ffmpeg", Recorder(new List<string[]>()), Stitcher(Recorder(new List<string[]>())))
        {
            CutCacheDir = cache,
            FocalAnalyzer = (_, _, _, _) => { Interlocked.Increment(ref runs); return Task.FromResult<SubjectFocalPoint?>(new SubjectFocalPoint(0.3, 0.4, 1.5, 0.9)); },
        };
        var plan = await svc.PredictCutCacheAsync(p, PhotoStoryRenderProfile.Master);
        Assert.Equal(new PhotoStoryCachePlan(3, 0, 3, true, 3), plan);
        Assert.Equal(0, runs);                                           // 예측은 분석 ffmpeg 를 돌리지 않는다
        Assert.True((await svc.RenderWithProfileAsync(p, Path.Combine(_dir, "a1", "s.mp4"), null, null, PhotoStoryRenderProfile.Master)).Ok);
        Assert.Equal(new PhotoStoryCachePlan(3, 3, 0, true, 0), await svc.PredictCutCacheAsync(p, PhotoStoryRenderProfile.Master));
    }

    [Fact]
    public async Task Predict_HybridVideoCard_UsesInjectedProbe_AndMatchesRender()
    {
        var cache = Path.Combine(_dir, "vcache");
        var p = DepthProject("v");
        p.Cards.Insert(1, new PhotoStoryCard { ImagePath = Text("v_clip.mp4"), DurationSec = 3.0 });
        var probes = 0;
        var svc = new PhotoStoryService(() => "ffmpeg", Recorder(new List<string[]>()), Stitcher(Recorder(new List<string[]>())))
        {
            CutCacheDir = cache,
            VideoSourceProber = (_, _, _) => { Interlocked.Increment(ref probes); return Task.FromResult<StitchProbe?>(new StitchProbe(768, 432, HasAudio: false, Fps: 24)); },
        };
        Assert.Equal(0, (await svc.PredictCutCacheAsync(p, PhotoStoryRenderProfile.Master)).Hits);
        Assert.True((await svc.RenderWithProfileAsync(p, Path.Combine(_dir, "v1", "s.mp4"), null, null, PhotoStoryRenderProfile.Master)).Ok);
        Assert.Equal(new PhotoStoryCachePlan(4, 4, 0, true, 0), await svc.PredictCutCacheAsync(p, PhotoStoryRenderProfile.Master));
        Assert.True(probes >= 2);
    }

    // ───────────── 6. 🔁 분석 단일 실행 ─────────────

    [Fact]
    public async Task SamePhotoInTwoCuts_FocalAndToneAnalysisRunOnce_WithCacheOn()
    {
        var cache = Path.Combine(_dir, "scache");
        var img = Text("same.jpg");
        var p = new PhotoStoryProject { Title = "중복", BrandOutro = false, TransitionSfx = false, AutoColorHarmonize = true, SubjectFraming = true };
        for (var i = 0; i < 4; i++) p.Cards.Add(new PhotoStoryCard { ImagePath = img, MotionKey = "zoom_in" });
        int focal = 0, tone = 0;
        var svc = new PhotoStoryService(() => "ffmpeg", Recorder(new List<string[]>()), Stitcher(Recorder(new List<string[]>())))
        {
            CutCacheDir = cache,
            CutRenderLimit = 4,
            FocalAnalyzer = async (_, _, _, c) => { Interlocked.Increment(ref focal); await Task.Delay(150, c); return new SubjectFocalPoint(0.4, 0.5, 1.5, 0.9); },
            ToneAnalyzer = async (_, _, _, c) => { Interlocked.Increment(ref tone); await Task.Delay(150, c); return new SceneToneStats(0.5, 0.2, 0.5, 0.5, 0.5, 0.3); },
        };
        var r = await svc.RenderWithProfileAsync(p, Path.Combine(_dir, "s1", "s.mp4"), null, null, PhotoStoryRenderProfile.Master);
        Assert.True(r.Ok, r.Message);
        Assert.Equal(1, focal);
        Assert.Equal(1, tone);
    }

    // ───────────── 7. 뷰모델 노출 ─────────────

    [Fact]
    public async Task ViewModel_RefreshCachePlan_ExposesSummary_CacheOffServiceStaysSilent()
    {
        var cache = Path.Combine(_dir, "vmcache");
        var svc = CachedService(new List<string[]>(), cache);
        using var vm = new PhotoStoryViewModel(svc, null, static _ => Task.FromResult<TransitionSfxClip?>(null));
        Assert.Equal(2, vm.AddPhotos(new[] { Text("m0.jpg"), Text("m1.jpg") }));
        var plan = await vm.RefreshCachePlanAsync();
        Assert.NotNull(plan);
        Assert.Equal(2, plan!.Value.Total);
        Assert.Equal(plan.Value.Misses, plan.Value.Total);
        Assert.Equal(plan.Value.Summary, vm.CachePlanSummary);
        Assert.StartsWith("♻ ", vm.CachePlanSummary);

        using var off = new PhotoStoryViewModel(new PhotoStoryService(() => "ffmpeg", Recorder(new List<string[]>()), null), null, static _ => Task.FromResult<TransitionSfxClip?>(null));
        var raised = 0;
        off.Changed += () => Interlocked.Increment(ref raised);
        off.AddPhotos(new[] { Text("o0.jpg") });
        var before = raised;
        await Task.Delay(PhotoStoryViewModel.CachePlanDebounce + TimeSpan.FromMilliseconds(200));
        Assert.Equal(before, raised);                                    // 캐시 꺼진 서비스 = 예측 예약 없음(추가 알림 0)
        Assert.Null(off.CachePlan);
        Assert.Equal("", off.CachePlanSummary);
    }
}
