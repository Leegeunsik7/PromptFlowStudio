using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using PromptFlowStudio.Services.Engines;
using PromptFlowStudio.Services.Render;
using PromptFlowStudio.Services.Storyboard;
using Xunit;

namespace PromptFlowStudio.Tests;

/// <summary>
/// 📸 포토 스토리 입체감·생동감·고속화 — 🧊 2.5D 이중 레이어 패럴랙스 · 🌫 독립 대기 오버레이 · 🌟 라이트 릭 하이라이트 블룸 ·
/// ⚡ 제한 병렬 컷 렌더(SemaphoreSlim) · ♻ 컷 캐시(적중 · 무효화). 끝의 RealFfmpeg_* 는 실제 ffmpeg 실측(없으면 생략).
/// </summary>
[Collection("SerialHeavyFfmpeg")]   // 실 ffmpeg 실측 포함
public sealed class PhotoStoryDepthAtmosphereCacheTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pfs_photostory_depth_" + Guid.NewGuid().ToString("N"));

    public PhotoStoryDepthAtmosphereCacheTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static string Graph(string[] args) => args[Array.IndexOf(args, "-filter_complex") + 1];

    private static readonly StillMotionStyle Dual = StillMotionStyle.Classic with { DualLayer = true };

    // ───────────── 1. 🧊 2.5D 이중 레이어 ─────────────

    [Fact]
    public void DualLayer_OnlyAppliesToParallaxAndOrbit_AndOffIsByteIdentical()
    {
        Assert.True(MotionFilterCompiler.IsDualLayerKey("parallax"));
        Assert.True(MotionFilterCompiler.IsDualLayerKey("ORBIT"));
        foreach (var key in new[] { "zoom_in", "zoom_out", "overshoot", "stagger", "whip_pan", null })
        {
            Assert.False(MotionFilterCompiler.IsDualLayerKey(key));
            // 대상이 아닌 프리셋은 이중 레이어를 켜도 종전 식과 문자열까지 동일
            Assert.Equal(MotionFilterCompiler.CompileStill(key, 1920, 1080, 24, 3.0, 0.6, 0.4), MotionFilterCompiler.CompileStill(key, 1920, 1080, 24, 3.0, 0.6, 0.4, Dual));
            Assert.Equal(MotionFilterCompiler.CompileStill(key, 1920, 1080, 24, 3.0, 0.6, 0.4, StillMotionStyle.Cinematic),
                         MotionFilterCompiler.CompileStill(key, 1920, 1080, 24, 3.0, 0.6, 0.4, StillMotionStyle.Cinematic with { DualLayer = true }));
        }
        // 꺼짐 = 종전
        Assert.Equal(MotionFilterCompiler.CompileStill("orbit", 1920, 1080, 24, 3.0, 0.6, 0.4), MotionFilterCompiler.CompileStill("orbit", 1920, 1080, 24, 3.0, 0.6, 0.4, StillMotionStyle.Classic));
        Assert.Null(MotionFilterCompiler.CompileStill("orbit", 8, 8, 24, 3.0, 0.5, 0.5, Dual));
    }

    [Fact]
    public void DualLayer_SplitsIntoDampedBlurredBackgroundAndPushedForeground_WithFocalMask()
    {
        var f = MotionFilterCompiler.CompileStill("parallax", 1920, 1080, 24, 3.0, 0.62, 0.35, Dual)!;
        Assert.StartsWith("split=2[pdb][pdf];[pdb]zoompan=z='1.08+0.04*(", f);                            // 배경 = 원래 궤적
        Assert.Contains(",gblur=sigma=1.2:steps=1,setsar=1,format=yuv420p[pdbo];", f);                     // 배경 피사계 심도
        Assert.Contains("[pdf]zoompan=z='(1.08+0.04*(", f);
        Assert.Contains(")*(1+0.03*clip(on/71,0,1))':", f);                                                // 전경 = 컷 전체 추가 배율
        Assert.Contains("format=yuva420p[pdfo];color=c=black:s=160x90:r=24:d=4,format=gray,geq=lum='" + MotionFilterCompiler.DualLayerMaskExpr(0.62, 0.35) + "'", f);
        Assert.Contains("hypot((X/W-0.62)/0.3,(Y/H-0.35)/0.38)", MotionFilterCompiler.DualLayerMaskExpr(0.62, 0.35));
        Assert.EndsWith("[pdfo][pdm]alphamerge[pdfa];[pdbo][pdfa]overlay=0:0:shortest=1,setsar=1,format=yuv420p", f);
        Assert.Equal(2, f.Split("zoompan=").Length - 1);
        Assert.Equal(2, f.Split(":d=72:s=1920x1080:fps=24").Length - 1);                                   // 두 레이어 모두 컷 프레임 수 보존

        var orbit = MotionFilterCompiler.CompileStill("orbit", 1080, 1920, 24, 2.5, 0.5, 0.5, StillMotionStyle.Cinematic with { DualLayer = true })!;
        Assert.Contains("color=c=black:s=90x160:", orbit);                                                  // 세로 마스크
        Assert.Contains("sin(2*PI*on/", orbit);                                                             // 핸드헬드 식이 두 레이어에 그대로 실림

        // 사진 클립 그래프 결선 — 모션 자리에 조각이 들어가고 뒤 체인은 그대로
        var look = new PhotoStoryLook(false, false, false, false) { DualLayer = true };
        var g = Graph(PhotoStoryComposer.BuildStillClipArgs("p.jpg", "orbit", 3.0, 1920, 1080, true, "o.mp4", PhotoStoryRenderProfile.Master, false, SubjectFocalPoint.Center, null, look)!);
        Assert.Contains("overlay=(W-w)/2:(H-h)/2,setsar=1,split=2[pdb][pdf];", g);
        Assert.EndsWith(",format=yuv420p[psv]", g);
        var zin = Graph(PhotoStoryComposer.BuildStillClipArgs("p.jpg", "zoom_in", 3.0, 1920, 1080, true, "o.mp4", PhotoStoryRenderProfile.Master, false, SubjectFocalPoint.Center, null, look)!);
        Assert.DoesNotContain("[pdb]", zin);
    }

    [Fact]
    public void DualLayer_CSharpReference_MaskPeaksAtSubject_AndForegroundOutrunsBackground()
    {
        Assert.Equal(1, MotionFilterCompiler.DualLayerMaskAlpha(0.62, 0.35, 0.62, 0.35), 9);
        Assert.Equal(0, MotionFilterCompiler.DualLayerMaskAlpha(0.0, 1.0, 0.62, 0.35), 9);
        Assert.Equal(0, MotionFilterCompiler.DualLayerMaskAlpha(0.62 + MotionFilterCompiler.DualMaskRadiusX, 0.35, 0.62, 0.35), 9);   // 타원 경계 = 0
        var prev = 2.0;
        for (var u = 0.62; u <= 0.95; u += 0.03)
        {
            var a = MotionFilterCompiler.DualLayerMaskAlpha(u, 0.35, 0.62, 0.35);
            Assert.True(a <= prev + 1e-12);                                                                 // 중심에서 멀어질수록 단조 감소(페더)
            prev = a;
        }
        Assert.Equal(MotionFilterCompiler.DualLayerMaskAlpha(0.5, 0.5, 0.5, 0.5), MotionFilterCompiler.DualLayerMaskAlpha(0.5, 0.5, double.NaN, double.NaN), 9);

        for (var p = 0.0; p <= 1.0; p += 0.1)
        {
            var z = 1.12 + 0.10 * p;
            var (bg, fg) = MotionFilterCompiler.DualLayerZoom(z, p);
            Assert.Equal(z, bg, 12);
            Assert.True(fg >= z);
            // 같은 진행도 팬(x = (iw - iw/zoom)·e)에서 전경의 픽셀 이동량이 배경보다 크다 = 패럴랙스 깊이 · 단 고스트 상한(1080p 폭 기준 ≤ 50px)
            var gap = ((1 - 1 / fg) - (1 - 1 / bg)) * 1920;
            Assert.InRange(gap, p > 0 ? 1e-9 : -1e-9, 50);
        }
        Assert.Equal((1.0, 1.0), MotionFilterCompiler.DualLayerZoom(double.NaN, double.NaN));
    }

    // ───────────── 2. 🌫 대기 오버레이 · 🌟 블룸 ─────────────

    [Fact]
    public void Overlay_NewTogglesOff_IsByteIdenticalToLegacy_AndClassicLookUnchanged()
    {
        foreach (var film in new[] { false, true })
            foreach (var vig in new[] { false, true })
                foreach (var leak in new[] { false, true })
                    Assert.Equal(MotionFilterCompiler.CompileCinematicOverlay(film, vig, leak, 2.5),
                                 MotionFilterCompiler.CompileCinematicOverlay(film, vig, leak, 2.5, 1920, 1080, atmosphere: false, bloom: false));
        var old = new PhotoStoryLook(true, true, true, true);
        Assert.Equal(PhotoStoryComposer.OverlaySegment(old, true, 3.0), PhotoStoryComposer.OverlaySegment(old, true, 3.0, 854, 480));
        Assert.Equal("", MotionFilterCompiler.CompileCinematicOverlay(false, false, false, 3.0, 1920, 1080, atmosphere: false, bloom: true));   // 블룸은 라이트 릭에 종속
        Assert.Equal("", MotionFilterCompiler.CompileCinematicOverlay(false, false, false, double.NaN, 1920, 1080, atmosphere: true, bloom: true));
    }

    [Fact]
    public void Overlay_BloomAndAtmosphere_AreLowResCpuLayersScreenedOnLumaOnly()
    {
        var all = MotionFilterCompiler.CompileCinematicOverlay(true, false, true, 2.5, 1920, 1080, atmosphere: true, bloom: true);
        Assert.StartsWith("eq=brightness='0.1*min(1,", all);                                                // 라이트 릭 eq 는 그대로 맨 앞
        // 🌟 블룸 — 1/4 해상도 문턱 추출 × 라이트 릭 포락선(T) → gblur → 휘도 screen · ⚡ geq·gblur·blend 모두 릭 구간만 enable(Fast Bloom)
        Assert.Contains(":eval=frame,format=yuv420p,split=2[pbm][pbg];[pbg]scale=480:270:flags=fast_bilinear,geq=lum='clip((p(X,Y)-150)*2.2,0,255)*min(1,pow(max(0,1-T/0.2),2)+pow(max(0,1-(2.5-T)/0.2),2))':cb=128:cr=128:enable='lt(t,0.2)+gt(t,2.3)',gblur=sigma=6:steps=1:enable='lt(t,0.2)+gt(t,2.3)',scale=1920:1080:flags=bilinear[pbl];", all);
        Assert.Contains("[pbm][pbl]blend=c0_mode=screen:c0_opacity=0.65:c1_mode=normal:c1_opacity=1:c2_mode=normal:c2_opacity=1:shortest=1:enable='lt(t,0.2)+gt(t,2.3)'", all);
        // 🌫 대기 — 1/8 해상도 geq(라이트 스윕 + 부유 먼지) → 휘도 screen · 카메라 모션과 무관(모션 뒤 클립 로컬 T)
        Assert.Contains(",format=yuv420p[pam];color=c=black:s=240x134:r=24:d=3.5,format=yuv420p,geq=lum='" + MotionFilterCompiler.AtmosphereExpr(2.5) + "':cb=128:cr=128,scale=1920:1080:flags=bicubic[paa];", all);
        Assert.Contains("[pam][paa]blend=c0_mode=screen:c0_opacity=0.45:c1_mode=normal:c1_opacity=1:c2_mode=normal:c2_opacity=1:shortest=1,noise=c0s=5:c0f=t+u", all);
        Assert.True(all.IndexOf("[pbm]", StringComparison.Ordinal) < all.IndexOf("[pam]", StringComparison.Ordinal));   // 블룸 → 대기 → 그레인
        Assert.DoesNotContain("zoompan", all);

        var atmoOnly = MotionFilterCompiler.CompileCinematicOverlay(false, false, false, 3.0, 854, 480, atmosphere: true, bloom: true);
        Assert.StartsWith("format=yuv420p[pam];color=c=black:s=106x60:", atmoOnly);
        Assert.DoesNotContain("[pbm]", atmoOnly);

        // 영상 카드에도 대기 · 블룸이 같은 자리(마감 뒤)에 걸린다
        var look = new PhotoStoryLook(false, false, true, true) { Atmosphere = true, Bloom = true };
        var video = Graph(PhotoStoryComposer.BuildVideoClipArgs("c.mp4", 3.0, 1920, 1080, true, "o.mp4", PhotoStoryRenderProfile.Master, false, null, false, look));
        Assert.Contains("[pbm][pbl]blend=", video);
        Assert.Contains("[pam][paa]blend=", video);
        Assert.EndsWith(",noise=c0s=5:c0f=t+u,format=yuv420p[psv]", video);
    }

    [Fact]
    public void Atmosphere_CSharpReference_SweepCrossesOncePerCut_AndDustIsSparse()
    {
        Assert.Equal(-0.25, MotionFilterCompiler.LightSweepCenter(0, 3.0), 9);
        Assert.Equal(1.25, MotionFilterCompiler.LightSweepCenter(3.0, 3.0), 9);
        Assert.Equal(-0.25, MotionFilterCompiler.LightSweepCenter(1, 0), 9);
        // 띠 중심 위 밝기 ≈ 피크(먼지 가산 허용) · 띠에서 먼 곳은 거의 0
        const double w = 240, h = 134;
        var t = 1.5;
        var c = MotionFilterCompiler.LightSweepCenter(t, 3.0);   // 0.5
        var onBand = MotionFilterCompiler.AtmosphereLevel(c / 0.75 * w * 0.999, 0, w, h, t, 3.0);
        Assert.InRange(onBand, MotionFilterCompiler.LightSweepPeak * 0.9, 255);
        var lit = 0;
        var total = 0;
        for (var y = 0; y < h; y += 2)
            for (var x = 0; x < w; x += 2)
            {
                total++;
                var off = MotionFilterCompiler.AtmosphereLevel(x, y, w, h, 0, 3.0);   // 스윕이 화면 밖(−0.25)일 때 = 먼지만
                Assert.InRange(off, 0, 255);
                if (off > 64) lit++;
            }
        Assert.InRange(lit / (double)total, 0.0005, 0.08);                                                // 희소한 반짝임(화면을 뒤덮지 않음)
        Assert.Contains("1.5*T/3-0.25", MotionFilterCompiler.AtmosphereExpr(3.0));
        Assert.Contains("230*pow(max(0,sin(0.9*X+0.37*Y+0.7*T)*sin(-0.41*X+1.1*Y-0.45*T)*sin(0.31*X-0.83*Y+0.25*T+0.8)*sin(1.37*X+0.21*Y-0.33*T+2.1)),6)", MotionFilterCompiler.AtmosphereExpr(3.0));
    }

    [Fact]
    public void Project_NewTogglesDefaultOn_RoundTrip_AndAllOffMatchesPreviousLook()
    {
        var p = new PhotoStoryProject();
        Assert.True(p.DualLayerParallax && p.AtmosphereOverlay && p.HighlightBloom);
        var old = JsonSerializer.Deserialize<PhotoStoryProject>("{\"Title\":\"t\"}")!;
        Assert.True(old.DualLayerParallax && old.AtmosphereOverlay && old.HighlightBloom);
        p.DualLayerParallax = false;
        p.AtmosphereOverlay = false;
        p.HighlightBloom = false;
        var back = JsonSerializer.Deserialize<PhotoStoryProject>(JsonSerializer.Serialize(p))!;
        Assert.False(back.DualLayerParallax || back.AtmosphereOverlay || back.HighlightBloom);
        // 신규 3종을 끄면 직전 릴리스의 룩(4토글)과 같은 값 → 같은 그래프
        Assert.Equal(new PhotoStoryLook(true, true, true, true), PhotoStoryLook.From(back));
        Assert.Equal(StillMotionStyle.Cinematic, PhotoStoryLook.From(back).MotionStyle);
    }

    // ───────────── 3. ♻ 컷 캐시 · ⚡ 제한 병렬 ─────────────

    [Fact]
    public void CutCacheKey_IgnoresWorkDirPaths_AndChangesWithRenderInputsOrSourceFile()
    {
        var src = Path.Combine(_dir, "a.jpg");
        File.WriteAllText(src, "v1");
        var fp = PhotoStoryCutCache.SourceFingerprint(src)!;
        Assert.NotNull(fp);
        Assert.Null(PhotoStoryCutCache.SourceFingerprint(Path.Combine(_dir, "missing.jpg")));
        Assert.Null(PhotoStoryCutCache.SourceFingerprint(" "));

        string[] Args(string motion, double dur, string outPath, int w = 1920) => PhotoStoryComposer.BuildStillClipArgs(src, motion, dur, w, 1080, true, outPath,
            PhotoStoryRenderProfile.Master, false, SubjectFocalPoint.Center, null, new PhotoStoryLook(true, true, true, true))!;
        var o1 = Path.Combine(_dir, ".x.photos-aaaa1111", "photo_00.mp4");
        var o2 = Path.Combine(_dir, ".x.photos-bbbb2222", "photo_00.mp4");
        var k1 = PhotoStoryCutCache.ComputeKey(fp, Args("orbit", 3.0, o1), src, o1);
        Assert.Equal(64, k1.Length);
        Assert.Equal(k1, PhotoStoryCutCache.ComputeKey(fp, Args("orbit", 3.0, o2), src, o2));                  // 작업 폴더가 달라도 같은 키
        Assert.NotEqual(k1, PhotoStoryCutCache.ComputeKey(fp, Args("parallax", 3.0, o1), src, o1));             // 모션 프리셋
        Assert.NotEqual(k1, PhotoStoryCutCache.ComputeKey(fp, Args("orbit", 3.5, o1), src, o1));                // 길이
        Assert.NotEqual(k1, PhotoStoryCutCache.ComputeKey(fp, Args("orbit", 3.0, o1, 1280), src, o1));          // 해상도
        var lookOff = PhotoStoryComposer.BuildStillClipArgs(src, "orbit", 3.0, 1920, 1080, true, o1, PhotoStoryRenderProfile.Master, false, SubjectFocalPoint.Center, null,
            new PhotoStoryLook(true, true, true, true) { Atmosphere = true })!;
        Assert.NotEqual(k1, PhotoStoryCutCache.ComputeKey(fp, lookOff, src, o1));                               // 시네마틱 토글

        File.WriteAllText(src, "v2-longer");                                                                    // 소스 교체 = 지문 변경
        File.SetLastWriteTimeUtc(src, DateTime.UtcNow.AddMinutes(1));
        var fp2 = PhotoStoryCutCache.SourceFingerprint(src)!;
        Assert.NotEqual(fp, fp2);
        Assert.NotEqual(k1, PhotoStoryCutCache.ComputeKey(fp2, Args("orbit", 3.0, o1), src, o1));
    }

    [Fact]
    public void CutCache_StoreRestoreAndTrim_EvictOldestFirst()
    {
        var cache = Path.Combine(_dir, "cache");
        var clip = Path.Combine(_dir, "clip.mp4");
        File.WriteAllText(clip, "clip-bytes");
        Assert.False(PhotoStoryCutCache.TryRestore(cache, "k0", Path.Combine(_dir, "r0.mp4")));               // 빈 캐시
        Assert.True(PhotoStoryCutCache.Store(cache, "k1", clip));
        var restored = Path.Combine(_dir, "r1.mp4");
        Assert.True(PhotoStoryCutCache.TryRestore(cache, "k1", restored));
        Assert.Equal("clip-bytes", File.ReadAllText(restored));
        Assert.Empty(Directory.GetFiles(cache, "*.tmp-*"));                                                     // 임시 파일 잔존 없음

        for (var i = 2; i <= 5; i++)
        {
            Assert.True(PhotoStoryCutCache.Store(cache, "k" + i, clip));
            File.SetLastWriteTimeUtc(PhotoStoryCutCache.EntryPath(cache, "k" + i), DateTime.UtcNow.AddMinutes(-60 + i));
        }
        File.SetLastWriteTimeUtc(PhotoStoryCutCache.EntryPath(cache, "k1"), DateTime.UtcNow);                   // 최근 사용(LRU)
        Assert.Equal(0, PhotoStoryCutCache.Trim(cache, maxBytes: 1 << 20, maxFiles: 10));
        Assert.Equal(2, PhotoStoryCutCache.Trim(cache, maxBytes: 1 << 20, maxFiles: 3));
        Assert.False(File.Exists(PhotoStoryCutCache.EntryPath(cache, "k2")));                                   // 가장 오래된 것부터
        Assert.False(File.Exists(PhotoStoryCutCache.EntryPath(cache, "k3")));
        Assert.True(File.Exists(PhotoStoryCutCache.EntryPath(cache, "k1")));
        Assert.Equal(0, PhotoStoryCutCache.Trim(Path.Combine(_dir, "nope")));
    }

    private string Media(string name, string content = "media")
    {
        var p = Path.Combine(_dir, name);
        File.WriteAllText(p, content);
        return p;
    }

    private static bool IsClip(string[] a) => Path.GetFileName(a[^1]).StartsWith("photo_", StringComparison.Ordinal);

    private static FfmpegRunner Recorder(List<string[]> calls, Func<Task>? delay = null) => async (_, args, _) =>
    {
        var a = args.ToArray();
        lock (calls) calls.Add(a);
        if (delay is not null) await delay();
        File.WriteAllText(a[^1], "out");
        return true;
    };

    private static Func<BrandOutro?, FFmpegVideoStitchService> Stitcher(FfmpegRunner runner)
        => outro => new FFmpegVideoStitchService(() => "ffmpeg", runner, (_, _, _) => Task.FromResult<StitchProbe?>(new StitchProbe(1920, 1080, HasAudio: false, Fps: 24)))
        {
            StreamSpecProber = (_, _, _) => Task.FromResult<StitchStreamSpec?>(new StitchStreamSpec("h264", "yuv420p", null, 0, 0)),
            DurationProber = (_, _, _) => Task.FromResult<double?>(null),
            BrandOutroProvider = () => outro, OutroFontResolver = static () => null,
            SubtitlePostProcessorOverride = new PromptFlowStudio.Services.Export.SubtitlePostProcessor(Path.Combine(Path.GetTempPath(), "pfs_no_dict_" + Guid.NewGuid().ToString("N") + ".json")),
        };

    private PhotoStoryProject Project(int n)
    {
        var p = new PhotoStoryProject { Title = "캐시", BrandOutro = false, TransitionSfx = false, AutoColorHarmonize = false };
        for (var i = 0; i < n; i++)
            p.Cards.Add(new PhotoStoryCard { ImagePath = Media("p" + i + ".jpg", "img" + i), MotionKey = i % 2 == 0 ? "orbit" : "parallax", Caption = "컷 " + i });
        return p;
    }

    [Fact]
    public async Task Render_CaptionOnlyChange_SkipsAllCuts_AndMotionChangeRerendersOnlyThatCut()
    {
        var cache = Path.Combine(_dir, "cutcache");
        var calls = new List<string[]>();
        var focalCalls = 0;
        var service = new PhotoStoryService(() => "ffmpeg", Recorder(calls), Stitcher(Recorder(calls)))
        {
            CutCacheDir = cache,
            FocalAnalyzer = (_, _, _, _) => { Interlocked.Increment(ref focalCalls); return Task.FromResult<SubjectFocalPoint?>(new SubjectFocalPoint(0.6, 0.4, 1.5, 0.9)); },
        };
        var project = Project(4);
        var r1 = await service.RenderWithProfileAsync(project, Path.Combine(_dir, "o1", "s_full.mp4"), null, null, PhotoStoryRenderProfile.Master);
        Assert.True(r1.Ok, r1.Message);
        Assert.Equal(4, calls.Count(IsClip));
        Assert.Equal(4, Directory.GetFiles(cache, "*.mp4").Length);
        Assert.Equal(4, focalCalls);
        Assert.DoesNotContain("재사용", r1.Message);   // 14차 — 납품 요약의 '♻ 캐시 적중 0/4컷' 비율 문구는 재사용이 아님
        Assert.Contains("♻ 캐시 적중 0/4컷", r1.Message);

        // 자막만 변경 → 컷 렌더 0회 · 피사체 분석 0회(메모) · 곧바로 합본/마스터링
        calls.Clear();
        project.Cards[0].Caption = "바뀐 자막";
        project.Cards[3].Caption = "";
        var r2 = await service.RenderWithProfileAsync(project, Path.Combine(_dir, "o2", "s_full.mp4"), null, null, PhotoStoryRenderProfile.Master);
        Assert.True(r2.Ok, r2.Message);
        Assert.Empty(calls.Where(IsClip));
        Assert.NotEmpty(calls);                                                                                  // 합본 단계는 실행
        Assert.Equal(4, focalCalls);
        Assert.Contains("♻ 컷 캐시 4컷 재사용", r2.Message);

        // 모션 1장 변경 → 그 컷만 재생성(무효화) · 나머지 3컷 적중
        calls.Clear();
        project.Cards[1].MotionKey = "zoom_out";
        var r3 = await service.RenderWithProfileAsync(project, Path.Combine(_dir, "o3", "s_full.mp4"), null, null, PhotoStoryRenderProfile.Master);
        Assert.True(r3.Ok, r3.Message);
        var clipCalls = calls.Where(IsClip).ToList();
        Assert.Single(clipCalls);
        Assert.EndsWith("photo_01.mp4", clipCalls[0][^1]);
        Assert.Contains("♻ 컷 캐시 3컷 재사용", r3.Message);

        // 시네마틱 토글 변경 → 전 컷 무효화
        calls.Clear();
        project.AtmosphereOverlay = false;
        var r4 = await service.RenderWithProfileAsync(project, Path.Combine(_dir, "o4", "s_full.mp4"), null, null, PhotoStoryRenderProfile.Master);
        Assert.True(r4.Ok, r4.Message);
        Assert.Equal(4, calls.Count(IsClip));

        // 캐시 미설정(주입 생성자 기본) = 매번 렌더
        Assert.Null(new PhotoStoryService(() => "ffmpeg", Recorder(calls), null).CutCacheDir);
        Assert.NotNull(new PhotoStoryService().CutCacheDir);
    }

    [Fact]
    public async Task Render_CutsRunInBoundedParallel_NeverAboveSemaphoreLimit()
    {
        var limit = PhotoStoryService.CutRenderConcurrency(fastPreview: false);
        Assert.InRange(limit, 2, PhotoStoryService.MaxParallelStills);
        Assert.True(limit <= Math.Max(2, Environment.ProcessorCount / 2));
        Assert.InRange(PhotoStoryService.CutRenderConcurrency(fastPreview: true), 2, PhotoStoryService.MaxParallelPreviewStills);

        var live = 0;
        var peak = 0;
        var calls = new List<string[]>();
        var clipRunner = Recorder(calls, async () =>
        {
            var now = Interlocked.Increment(ref live);
            int seen;
            while ((seen = Volatile.Read(ref peak)) < now && Interlocked.CompareExchange(ref peak, now, seen) != seen) { }
            await Task.Delay(60);
            Interlocked.Decrement(ref live);
        });
        var stitchCalls = new List<string[]>();
        var service = new PhotoStoryService(() => "ffmpeg", clipRunner, Stitcher(Recorder(stitchCalls)));
        var r = await service.RenderWithProfileAsync(Project(10), Path.Combine(_dir, "par", "s_full.mp4"), null, null, PhotoStoryRenderProfile.Master);
        Assert.True(r.Ok, r.Message);
        Assert.Equal(10, calls.Count(IsClip));
        Assert.InRange(peak, 2, limit);                                                                          // 실제로 겹치되 상한을 넘지 않음
    }

    // ───────────── 4. 실제 ffmpeg 실측(없으면 생략) ─────────────

    private static string? Ffmpeg()
    {
        if (Environment.GetEnvironmentVariable("PFS_FFMPEG") is { Length: > 0 } env && File.Exists(env)) return env;
        return CliPathResolver.GetExecutablePath("ffmpeg", "ffmpeg.exe");
    }

    private static async Task<(int Code, string Err)> RunAsync(string exe, params string[] args)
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

    private async Task<byte[]> GrayFramesAsync(string ff, string video, string name)
    {
        var path = Path.Combine(_dir, name);
        var r = await RunAsync(ff, "-y", "-hide_banner", "-loglevel", "error", "-i", video, "-vf", "scale=64:36,format=gray", "-f", "rawvideo", "-pix_fmt", "gray", path);
        Assert.True(r.Code == 0, r.Err);
        return await File.ReadAllBytesAsync(path);
    }

    private static double FrameMean(byte[] gray, int frame)
    {
        double s = 0;
        for (var i = frame * 64 * 36; i < (frame + 1) * 64 * 36; i++) s += gray[i];
        return s / (64 * 36);
    }

    private static double FrameDiff(byte[] a, byte[] b, int frame)
    {
        double s = 0;
        for (var i = frame * 64 * 36; i < (frame + 1) * 64 * 36; i++) s += Math.Abs(a[i] - b[i]);
        return s / (64 * 36);
    }

    private async Task<string> GridPhotoAsync(string ff)
    {
        var photo = Path.Combine(_dir, "grid.png");
        var mk = await RunAsync(ff, "-y", "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "color=c=0x305070:s=1280x720",
            "-vf", "drawgrid=w=80:h=80:t=4:c=white,drawbox=x=520:y=260:w=240:h=200:color=0xE0C090:t=fill", "-frames:v", "1", photo);
        Assert.True(mk.Code == 0, mk.Err);
        return photo;
    }

    /// <summary>프레임 <paramref name="frame"/> 의 U(Cb) 평면 평균 — 128 = 무채색.</summary>
    private async Task<double> ChromaUMeanAsync(string ff, string video, int frame, string name)
    {
        var path = Path.Combine(_dir, name);
        var r = await RunAsync(ff, "-y", "-hide_banner", "-loglevel", "error", "-i", video, "-vf", "select=eq(n\\," + frame + "),scale=64:36,format=yuv444p,extractplanes=u",
            "-frames:v", "1", "-f", "rawvideo", "-pix_fmt", "gray", path);
        Assert.True(r.Code == 0, r.Err);
        var b = await File.ReadAllBytesAsync(path);
        Assert.Equal(64 * 36, b.Length);
        double s = 0;
        foreach (var v in b) s += v;
        return s / b.Length;
    }

    [Fact]
    [Trait("Speed", "Slow")]
    public async Task RealFfmpeg_DualLayerAtmosphereBloom_RenderWithExactFrames_AndChangePicture()
    {
        var ff = Ffmpeg();
        if (ff is null) return;
        var photo = await GridPhotoAsync(ff);
        var pv = PhotoStoryRenderProfile.Preview;
        var plainLook = new PhotoStoryLook(false, false, false, true);
        var richLook = plainLook with { DualLayer = true, Atmosphere = true, Bloom = true };
        var plain = Path.Combine(_dir, "plain.mp4");
        var rich = Path.Combine(_dir, "rich.mp4");
        var a = await RunAsync(ff, PhotoStoryComposer.BuildStillClipArgs(photo, "parallax", 2.0, 854, 480, false, plain, pv, false, SubjectFocalPoint.Center, null, plainLook)!);
        Assert.True(a.Code == 0, a.Err);
        var sw = Stopwatch.StartNew();
        var b = await RunAsync(ff, PhotoStoryComposer.BuildStillClipArgs(photo, "parallax", 2.0, 854, 480, false, rich, pv, false, SubjectFocalPoint.Center, null, richLook)!);
        sw.Stop();
        Assert.True(b.Code == 0, b.Err);

        var pg = await GrayFramesAsync(ff, plain, "plain.gray");
        var rg = await GrayFramesAsync(ff, rich, "rich.gray");
        Assert.Equal(48 * 64 * 36, rg.Length);                                                               // 2.0초 × 24fps — 이중 레이어 · 오버레이 후에도 프레임 수 보존
        Assert.Equal(pg.Length, rg.Length);
        Assert.True(FrameDiff(rg, pg, 24) > 1.5, "이중 레이어/대기 오버레이가 화면을 바꾸지 않음: " + FrameDiff(rg, pg, 24));
        // 🌟 블룸 — 라이트 릭 진입 프레임이 단순 밝기 상승(대조군)보다 더 밝다
        Assert.True(FrameMean(rg, 0) > FrameMean(pg, 0) + 1, "블룸 없음: " + FrameMean(rg, 0) + " vs " + FrameMean(pg, 0));
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(60), "초경량 아님: " + sw.Elapsed);
        // 색 보존 — 휘도 전용 screen 합성이 원본 색(U/V)을 그대로 둔다(회귀: 불투명도 0 꼬리는 화면을 흑백으로 만들었다)
        var uPlain = await ChromaUMeanAsync(ff, plain, 24, "plain.u");
        var uRich = await ChromaUMeanAsync(ff, rich, 24, "rich.u");
        Assert.True(Math.Abs(uPlain - 128) > 8, "전제 오류 — 대조군이 무채색: " + uPlain);
        Assert.True(Math.Abs(uRich - uPlain) < 3, "색이 바뀜(채도 손실): " + uRich + " vs " + uPlain);

        // 영상 카드 + 대기/블룸 — 같은 프레임 수
        var video = Path.Combine(_dir, "v.mp4");
        var mk = await RunAsync(ff, "-y", "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "testsrc2=s=640x360:r=16:d=1.5", "-pix_fmt", "yuv420p", video);
        Assert.True(mk.Code == 0, mk.Err);
        var vout = Path.Combine(_dir, "vout.mp4");
        var v = await RunAsync(ff, PhotoStoryComposer.BuildVideoClipArgs(video, 1.5, 854, 480, true, vout, pv, false, null, false, richLook));
        Assert.True(v.Code == 0, v.Err);
        Assert.Equal(36 * 64 * 36, (await GrayFramesAsync(ff, vout, "vout.gray")).Length);
    }

    [Fact]
    [Trait("Speed", "Slow")]
    public async Task RealFfmpeg_CutCache_SecondRenderWithNewCaptionsReusesEveryCut()
    {
        var ff = Ffmpeg();
        if (ff is null) return;
        var photo = await GridPhotoAsync(ff);
        var project = new PhotoStoryProject { Title = "캐시 실측", BrandOutro = false, TransitionSfx = false };
        for (var i = 0; i < 3; i++)
        {
            var copy = Path.Combine(_dir, "shot" + i + ".png");
            File.Copy(photo, copy);
            project.Cards.Add(new PhotoStoryCard { ImagePath = copy, DurationSec = 1.5, MotionKey = i == 1 ? "parallax" : "orbit", Caption = "장면 " + i });
        }
        var service = new PhotoStoryService(() => ff, null, null) { CutCacheDir = Path.Combine(_dir, "realcache") };
        var r1 = await service.RenderWithProfileAsync(project, Path.Combine(_dir, "c1", "a_preview.mp4"), null, null, PhotoStoryRenderProfile.Preview);
        Assert.True(r1.Ok, r1.Message);
        // 컷 항목 3개 — 24차부터 같은 폴더에 번인 결과(burn_) 항목이 함께 보관되므로 접두로 걸러 센다
        Assert.Equal(3, Directory.GetFiles(Path.Combine(_dir, "realcache"), "*.mp4").Count(f => !Path.GetFileName(f).StartsWith(PhotoStoryCutCache.BurnPrefix, StringComparison.Ordinal)));
        Assert.Single(Directory.GetFiles(Path.Combine(_dir, "realcache"), PhotoStoryCutCache.BurnPrefix + "*.mp4"));

        project.Cards[2].Caption = "자막만 바꿈";
        var r2 = await service.RenderWithProfileAsync(project, Path.Combine(_dir, "c2", "a_preview.mp4"), null, null, PhotoStoryRenderProfile.Preview);
        Assert.True(r2.Ok, r2.Message);
        Assert.Contains("♻ 컷 캐시 3컷 재사용", r2.Message);
        Assert.True(new FileInfo(r2.OutputPath!).Length > 0);
        Assert.Empty(Directory.GetDirectories(Path.Combine(_dir, "c2"), ".*photos-*"));                         // 작업 폴더 정리 유지
    }
}
