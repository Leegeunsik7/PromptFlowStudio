using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PromptFlowStudio.Services.Engines;
using PromptFlowStudio.Services.Export;
using PromptFlowStudio.Services.Render;
using PromptFlowStudio.Services.Storyboard;
using Xunit;

namespace PromptFlowStudio.Tests;

/// <summary>
/// 📸 포토 스토리 완성도 — 🎛 원클릭 시네마틱 스타일 프리셋 · 💬 CF급 모션 자막(페이드인 + 슬라이드업 · 어절 균형 줄바꿈) ·
/// 🧠 2.5D 깊이 맵 마스크 공급자(<see cref="IDepthMaskProvider"/>). 끝의 RealFfmpeg_* 는 실제 ffmpeg 실측(없으면 생략) — 유채색 원본으로 색 보존까지 확인.
/// </summary>
[Collection("SerialHeavyFfmpeg")]   // 실 ffmpeg 실측 포함
public sealed class PhotoStoryStyleKineticDepthTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pfs_photostory_style_" + Guid.NewGuid().ToString("N"));

    public PhotoStoryStyleKineticDepthTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static string Graph(string[] args) => args[Array.IndexOf(args, "-filter_complex") + 1];

    private string Media(string name, string content = "x")
    {
        var p = Path.Combine(_dir, name);
        File.WriteAllText(p, content);
        return p;
    }

    // ───────────── 1. 🎛 원클릭 스타일 프리셋 ─────────────

    private PhotoStoryProject Cards(int n, int videoAt = -1)
    {
        var p = new PhotoStoryProject();
        for (var i = 0; i < n; i++)
            p.Cards.Add(new PhotoStoryCard { ImagePath = Media("c" + i + (i == videoAt ? ".mp4" : ".jpg")), MotionKey = "zoom_in", DurationSec = 2.7 });
        return p;
    }

    [Fact]
    public void Preset_CorporateTrust_StableOrbitParallax_NoHandheld_SubtleFilm_LeakBloomDualOn()
    {
        var p = Cards(5, videoAt: 2);
        var moved = PhotoStoryStylePresets.Apply(p, PhotoStoryStylePreset.CorporateTrust);
        Assert.False(p.DynamicMotion);
        Assert.False(p.HandheldDrift);
        Assert.True(p.FilmTexture && p.FilmGrainSubtle);
        Assert.True(p.LightLeak && p.HighlightBloom && p.DualLayerParallax);
        Assert.False(p.AtmosphereOverlay);
        Assert.True(p.CinematicGrade);
        Assert.Equal(new[] { "orbit", "parallax", "zoom_in", "orbit", "parallax" }, p.Cards.Select(c => c.MotionKey).ToArray());   // 영상 카드(2)는 그대로
        Assert.Equal(4, moved);
        Assert.All(p.Cards, c => Assert.Equal(2.7, c.DurationSec));                                                    // 길이 유지
        Assert.Equal(PhotoStoryStylePreset.CorporateTrust, PhotoStoryStylePresets.Detect(p));
    }

    [Fact]
    public void Preset_DynamicCf_AllSevenOn_PlusWhipTransitionsAndSfx()
    {
        var p = Cards(9);
        p.TransitionSfx = false;
        PhotoStoryStylePresets.Apply(p, PhotoStoryStylePreset.MinimalOriginal);
        PhotoStoryStylePresets.Apply(p, PhotoStoryStylePreset.DynamicCf);
        Assert.True(p.DynamicMotion && p.HandheldDrift && p.FilmTexture && p.LightLeak && p.DualLayerParallax && p.AtmosphereOverlay && p.HighlightBloom);
        Assert.False(p.FilmGrainSubtle);
        Assert.True(p.TransitionSfx);
        Assert.Equal(PhotoStoryComposer.ArrangeRhythm(9).MotionKeys, p.Cards.Select(c => c.MotionKey).ToArray());
        Assert.Equal(new[] { 4, 8 }.Where(i => i < 8).ToArray(), PhotoStoryComposer.WhipCutIndices(p.Cards));          // 전환 가속 = 휩 팬 포인트
        Assert.All(p.Cards, c => Assert.Equal(2.7, c.DurationSec));
        Assert.Equal(PhotoStoryStylePreset.DynamicCf, PhotoStoryStylePresets.Detect(p));
        // 룩 = 7개 토글 전부 반영
        var look = PhotoStoryLook.From(p);
        Assert.True(look.DynamicMotion && look.Handheld && look.FilmTexture && look.LightLeak && look.DualLayer && look.Atmosphere && look.Bloom && !look.SubtleGrain);
    }

    [Fact]
    public void Preset_MinimalOriginal_AllOffBaseGradeOnly_MotionsUntouched_AndCustomIsNoOp()
    {
        var p = Cards(3);
        var moved = PhotoStoryStylePresets.Apply(p, PhotoStoryStylePreset.MinimalOriginal);
        Assert.Equal(0, moved);
        Assert.False(p.DynamicMotion || p.HandheldDrift || p.FilmTexture || p.LightLeak || p.DualLayerParallax || p.AtmosphereOverlay || p.HighlightBloom || p.FilmGrainSubtle);
        Assert.True(p.CinematicGrade);
        Assert.All(p.Cards, c => Assert.Equal("zoom_in", c.MotionKey));
        Assert.Equal(PhotoStoryStylePreset.MinimalOriginal, PhotoStoryStylePresets.Detect(p));
        // 미니멀 = 시네마틱 룩 기본값(종전 그래프)과 동일한 룩
        Assert.Equal(PhotoStoryLook.Classic, PhotoStoryLook.From(p));

        var before = PromptFlowStudio.Services.Render.PhotoStoryComposer.Snapshot(p);
        Assert.Equal(0, PhotoStoryStylePresets.Apply(p, PhotoStoryStylePreset.Custom));
        Assert.Equal(before, PhotoStoryComposer.Snapshot(p));
        // 기본 프로젝트(전부 ON · 기본 그레인)는 어느 프리셋과도 일치하지 않으면 사용자 지정
        var d = new PhotoStoryProject { TransitionSfx = false };
        Assert.Equal(PhotoStoryStylePreset.Custom, PhotoStoryStylePresets.Detect(d));
        Assert.Equal(3, PhotoStoryStylePresets.All.Length);
        Assert.Contains("사용자 지정", PhotoStoryStylePresets.LabelOf(PhotoStoryStylePreset.Custom));
    }

    [Fact]
    public void Preset_ViewModel_AppliesAsSingleUndoStep()
    {
        using var vm = new PromptFlowStudio.ViewModels.PhotoStoryViewModel(new PhotoStoryService(() => null, (_, _, _) => Task.FromResult(false), null));
        foreach (var c in Cards(4).Cards) vm.Project.Cards.Add(c);
        Assert.True(vm.ApplyStylePreset(PhotoStoryStylePreset.MinimalOriginal));
        Assert.Equal(PhotoStoryStylePreset.MinimalOriginal, vm.ActiveStylePreset);
        Assert.True(vm.ApplyStylePreset(PhotoStoryStylePreset.CorporateTrust));
        Assert.Equal(PhotoStoryStylePreset.CorporateTrust, vm.ActiveStylePreset);
        Assert.True(vm.Undo());
        Assert.Equal(PhotoStoryStylePreset.MinimalOriginal, vm.ActiveStylePreset);
        Assert.False(vm.ApplyStylePreset(PhotoStoryStylePreset.Custom));
    }

    [Fact]
    public void SubtleGrain_OnlyChangesGrainStrength_AndOffIsByteIdentical()
    {
        var baseLook = new PhotoStoryLook(true, true, true, true) { DualLayer = true, Atmosphere = true, Bloom = true };
        var normal = PhotoStoryComposer.OverlaySegment(baseLook, true, 3.0, 1920, 1080);
        var subtle = PhotoStoryComposer.OverlaySegment(baseLook with { SubtleGrain = true }, true, 3.0, 1920, 1080);
        Assert.Equal(MotionFilterCompiler.CompileCinematicOverlay(true, false, true, 3.0, 1920, 1080, true, true), normal[1..]);   // 종전 8인자와 동일
        Assert.Contains(MotionFilterCompiler.FilmGrainFilter, normal);
        Assert.Contains(MotionFilterCompiler.FilmGrainSubtleFilter, subtle);
        Assert.Equal(normal.Replace(MotionFilterCompiler.FilmGrainFilter, MotionFilterCompiler.FilmGrainSubtleFilter, StringComparison.Ordinal), subtle);
        // 필름 질감이 꺼져 있으면 미세 그레인 플래그는 무의미
        Assert.Equal(PhotoStoryComposer.OverlaySegment(baseLook with { FilmTexture = false }, true, 3.0, 1920, 1080),
                     PhotoStoryComposer.OverlaySegment(baseLook with { FilmTexture = false, SubtleGrain = true }, true, 3.0, 1920, 1080));
    }

    // ───────────── 2. 💬 모션 자막 · 균형 줄바꿈 ─────────────

    private static int MinWordsPerLine(string s)
        => s.Split('\n').Min(l => l.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length);

    [Theory]
    [InlineData("에이앤지테크놀로지는 고객과 함께 더 나은 내일을 만들어 갑니다 감사")]
    [InlineData("스마트 팩토리 자동화 솔루션으로 생산성을 높이는 우리 회사의 새로운 도전, 시작")]
    [InlineData("우리 가족의 제주 여행 둘째 날 아침 바다를 바라보며 마신 커피 한잔")]
    [InlineData("Building the future of smart manufacturing together with our partners worldwide")]
    [InlineData("A quick brown fox jumps over the lazy dog near the quiet riverbank today")]
    public void BalanceLines_LongCaption_TwoLines_NoOrphanWord_AndBalanced(string text)
    {
        var r = FFmpegVideoStitchService.BalanceCaptionLines(text);
        var lines = r.Split('\n');
        Assert.Equal(2, lines.Length);
        Assert.True(MinWordsPerLine(r) >= 2, "외톨이 줄: " + r);
        Assert.Equal(text.Replace(" ", ""), r.Replace("\n", "").Replace(" ", ""));                                  // 글자 보존
        Assert.True(Math.Abs(lines[0].Length - lines[1].Length) <= Math.Max(8, text.Length / 3), "불균형: " + r);
    }

    [Fact]
    public void BalanceLines_FixesOrphanThatSemanticWrapLeaves_AndShortOrSingleWordUntouched()
    {
        // 의미 단위 줄바꿈(문장부호 우대)이 마지막 줄에 1어절만 남기는 문구 — 균형 줄바꿈은 2어절 이상으로
        const string orphan = "오늘도 최선을 다하는 우리의 모습을 기억해 주세요, 감사";
        var semantic = SubtitlePostProcessor.WrapKorean(orphan);
        var balanced = FFmpegVideoStitchService.BalanceCaptionLines(semantic);
        Assert.True(MinWordsPerLine(balanced) >= 2, balanced);

        Assert.Equal("짧은 자막", FFmpegVideoStitchService.BalanceCaptionLines("짧은   자막"));
        Assert.Equal("Short line\nkept as user typed", FFmpegVideoStitchService.BalanceCaptionLines("Short line\nkept as user typed"));   // 라틴 42자 이하 = 원문
        var noSpace = new string('가', 30);
        Assert.Equal(noSpace, FFmpegVideoStitchService.BalanceCaptionLines(noSpace));
        Assert.Equal("", FFmpegVideoStitchService.BalanceCaptionLines(null));
        // 2어절이면 외톨이 규칙 없이 균형만
        Assert.Equal(2, FFmpegVideoStitchService.BalanceCaptionLines("가나다라마바사아자차카타 파하가나다라마바사아자차카").Split('\n').Length);

        var cuts = FFmpegVideoStitchService.BalanceCaptionCuts(new[] { new SubtitleCut(2, orphan), new SubtitleCut(1.5, null) });
        Assert.Equal(2, cuts[0].DurationSec);
        Assert.Null(cuts[1].Script);
    }

    [Fact]
    public void KineticAss_SameStyleAsFixedSubtitle_FadeSlideTag_AndSrtTimeline()
    {
        var ass = FFmpegVideoStitchService.BuildKineticAss(new[]
        {
            new SubtitleCut(2.5, "첫 장면\n둘째 줄"), new SubtitleCut(1.25, "  "), new SubtitleCut(3.0, "괄호 {x} 와 \\N 보호"),
        }, "Malgun Gothic");
        Assert.Contains("PlayResX: 384\nPlayResY: 288", ass);
        Assert.Contains("Style: Default,Malgun Gothic,16,&H00FFFFFF,&H00FFFFFF,&H73000000,&H73000000,0,0,0,0,100,100,0,0,3,6,0,2,10,10,68,1", ass);
        Assert.Equal("{\\fad(250,0)\\move(192,228,192,220,0,250)}", FFmpegVideoStitchService.KineticOverrideTag());
        // 27차 — 1.0초 이상 자막은 끝 0.15초 퇴장 페이드(위치 이동 없음) · 그보다 짧으면 종전 태그 그대로
        Assert.Equal("{\\fad(250,150)\\move(192,228,192,220,0,250)}", FFmpegVideoStitchService.KineticOverrideTag(2.5));
        Assert.Equal(FFmpegVideoStitchService.KineticOverrideTag(2.5), FFmpegVideoStitchService.KineticOverrideTag(FFmpegVideoStitchService.KineticFadeOutMinSec));
        Assert.Equal(FFmpegVideoStitchService.KineticOverrideTag(), FFmpegVideoStitchService.KineticOverrideTag(0.99));
        Assert.Equal(FFmpegVideoStitchService.KineticOverrideTag(), FFmpegVideoStitchService.KineticOverrideTag(double.NaN));
        Assert.Contains("Dialogue: 0,0:00:00.00,0:00:02.50,Default,,0,0,0,,{\\fad(250,150)\\move(192,228,192,220,0,250)}첫 장면\\N둘째 줄\n", ass);
        Assert.Contains("Dialogue: 0,0:00:03.75,0:00:06.75,Default,,0,0,0,,{\\fad(250,150)\\move(192,228,192,220,0,250)}괄호 ｛x｝ 와 ＼N 보호\n", ass);   // 빈 컷은 시간만 소비
        Assert.Equal(2, ass.Split("Dialogue:").Length - 1);
        Assert.Contains(",Default,,0,0,0,,{\\fad(250,0)\\move(192,228,192,220,0,250)}짧음\n", FFmpegVideoStitchService.BuildKineticAss(new[] { new SubtitleCut(0.8, "짧음") }, "x"));
        Assert.Equal("", FFmpegVideoStitchService.BuildKineticAss(new[] { new SubtitleCut(2, "") }, "x"));
        Assert.Equal("1:02:03.46", FFmpegVideoStitchService.FormatAssTime(3723.456));
        // 스타일 값 정리(구분자 제거)
        Assert.Contains("Style: Default,BadFont,",FFmpegVideoStitchService.BuildKineticAss(new[] { new SubtitleCut(1, "a") }, "Bad,Font"));
    }

    [Fact]
    public void BurnArgs_AssSkipsForceStyle_SrtKeepsIt()
    {
        var srt = FFmpegVideoStitchService.BuildSubtitleBurnArgs("in.mp4", @"C:\a\s.srt", null, "o.mp4", false);
        var ass = FFmpegVideoStitchService.BuildSubtitleBurnArgs("in.mp4", @"C:\a\s.kinetic.ass", null, "o.mp4", false);
        var vf = (string[] a) => a[Array.IndexOf(a, "-vf") + 1];
        Assert.Contains("force_style=", vf(srt));
        Assert.DoesNotContain("force_style", vf(ass));
        Assert.StartsWith("subtitles=filename='C\\:/a/s.kinetic.ass'", vf(ass));
        Assert.Equal(srt.Length, ass.Length);
    }

    private static FfmpegRunner Recorder(List<string[]> calls, Func<string[], bool>? fail = null) => (_, args, _) =>
    {
        var a = args.ToArray();
        lock (calls) calls.Add(a);
        if (fail is not null && fail(a)) return Task.FromResult(false);
        File.WriteAllText(a[^1], "out");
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

    private PhotoStoryProject CaptionProject(bool kinetic)
    {
        var p = new PhotoStoryProject { Title = "자막", BrandOutro = false, TransitionSfx = false, AutoColorHarmonize = false, KineticCaptions = kinetic };
        p.Cards.Add(new PhotoStoryCard { ImagePath = Media("k0.jpg"), MotionKey = "zoom_in", Caption = "오늘도 최선을 다하는 우리의 모습을 기억해 주세요, 감사" });
        p.Cards.Add(new PhotoStoryCard { ImagePath = Media("k1.jpg"), MotionKey = "orbit", Caption = "짧은 자막" });
        return p;
    }

    private static string[] BurnCalls(List<string[]> calls, string ext)
        => calls.Select(a => Array.IndexOf(a, "-vf") is var i and >= 0 ? a[i + 1] : "").Where(v => v.Contains("subtitles=filename=") && v.Contains(ext)).ToArray();

    [Fact]
    public async Task Render_KineticOn_BurnsKineticAss_DeletesIt_AndOffKeepsFixedSrtBurn()
    {
        Assert.True(new PhotoStoryProject().KineticCaptions);                                                         // 기본 ON
        Assert.False(new FFmpegVideoStitchService().KineticCaptions);                                                 // 다른 호출자(스토리보드 등)는 종전 그대로

        var onCalls = new List<string[]>();
        var on = await new PhotoStoryService(() => "ffmpeg", Recorder(onCalls), Stitcher(Recorder(onCalls)))
            .RenderWithProfileAsync(CaptionProject(true), Path.Combine(_dir, "on", "s_full.mp4"), null, null, PhotoStoryRenderProfile.Master);
        Assert.True(on.Ok, on.Message);
        Assert.Single(BurnCalls(onCalls, ".kinetic.ass"));
        Assert.Empty(BurnCalls(onCalls, ".srt"));
        Assert.Contains("💬 모션 자막", on.Message);
        Assert.Empty(Directory.GetFiles(Path.Combine(_dir, "on"), "*.kinetic.ass*"));                              // 임시 ASS 정리
        var srtOn = File.ReadAllText(Path.Combine(_dir, "on", "s_full.srt"));
        Assert.DoesNotContain("\r\n감사\r\n", srtOn);                                                               // 합본 옆 .srt 도 균형 문구

        var offCalls = new List<string[]>();
        var off = await new PhotoStoryService(() => "ffmpeg", Recorder(offCalls), Stitcher(Recorder(offCalls)))
            .RenderWithProfileAsync(CaptionProject(false), Path.Combine(_dir, "off", "s_full.mp4"), null, null, PhotoStoryRenderProfile.Master);
        Assert.True(off.Ok, off.Message);
        Assert.Empty(BurnCalls(offCalls, ".ass"));
        var fixedBurn = Assert.Single(BurnCalls(offCalls, ".srt"));
        Assert.Contains("force_style=", fixedBurn);
        Assert.DoesNotContain("💬", off.Message);
        // OFF = 종전 문구(의미 단위 줄바꿈 그대로)
        Assert.Contains(SubtitlePostProcessor.WrapKorean("오늘도 최선을 다하는 우리의 모습을 기억해 주세요, 감사").Replace("\n", "\r\n"), File.ReadAllText(Path.Combine(_dir, "off", "s_full.srt")));
    }

    [Fact]
    public async Task Render_KineticBurnFails_FallsBackToFixedSrtBurn()
    {
        var calls = new List<string[]>();
        var runner = Recorder(calls, a => Array.IndexOf(a, "-vf") is var i and >= 0 && a[i + 1].Contains(".kinetic.ass"));
        var r = await new PhotoStoryService(() => "ffmpeg", runner, Stitcher(runner))
            .RenderWithProfileAsync(CaptionProject(true), Path.Combine(_dir, "fb", "s_full.mp4"), null, null, PhotoStoryRenderProfile.Master);
        Assert.True(r.Ok, r.Message);
        Assert.Single(BurnCalls(calls, ".kinetic.ass"));
        Assert.Single(BurnCalls(calls, ".srt"));
        Assert.Contains("📝 자막 번인", r.Message);
        Assert.DoesNotContain("💬", r.Message);
        Assert.Empty(Directory.GetFiles(Path.Combine(_dir, "fb"), "*.kinetic.ass*"));
    }

    // ───────────── 3. 🧠 깊이 맵 마스크 공급자 ─────────────

    private static readonly StillMotionStyle Dual = StillMotionStyle.Classic with { DualLayer = true };

    [Fact]
    public void DepthChain_ReplacesEllipseWithTrackedDepthMask_AndNullIsByteIdentical()
    {
        var ellipse = MotionFilterCompiler.CompileStill("parallax", 1920, 1080, 24, 3.0, 0.6, 0.4, Dual)!;
        Assert.Equal(ellipse, MotionFilterCompiler.CompileStill("parallax", 1920, 1080, 24, 3.0, 0.6, 0.4, Dual with { DepthMaskChain = null }));
        Assert.Contains("geq=lum=", ellipse);

        var chain = DepthMaskChain.Build(@"C:\d\p.depth.png", 1920, 1080, fill: false, 0.6, 0.4);
        Assert.StartsWith("movie=filename='C\\:/d/p.depth.png',format=gray,scale=1920:1080:force_original_aspect_ratio=decrease", chain);
        Assert.Contains("pad=1920:1080:(ow-iw)/2:(oh-ih)/2:color=black", chain);
        Assert.Contains("crop=1920:1080:x='clip(iw*0.6", DepthMaskChain.Build(@"C:\d\p.depth.png", 1920, 1080, fill: true, 0.6, 0.4));

        var depth = MotionFilterCompiler.CompileStill("parallax", 1920, 1080, 24, 3.0, 0.6, 0.4, Dual with { DepthMaskChain = chain })!;
        // 31차 — 깊이 맵 컷에는 광원 스윕용 geq 가 하나 생긴다(타원 마스크 geq 는 여전히 없음) · 추적 마스크는 split 로 스윕과 공유
        Assert.Equal(1, depth.Split("geq=lum=").Length - 1);
        Assert.Contains("geq=lum='p(X,Y)*exp(", depth);
        Assert.Contains(chain + ",format=gray,zoompan=z='", depth);
        Assert.Contains(":s=160x90:fps=24,format=gray,gblur=sigma=0.8:steps=1,split=2[pdml][pdsl];[pdml]scale=1920:1080:flags=bicubic[pdm];", depth);   // 1/12 저해상도 추적
        Assert.Equal(3, depth.Split("zoompan=").Length - 1);                                                         // 배경 · 전경 · 마스크
        // 마스크 zoompan 은 전경과 같은 궤적(같은 z/x/y 식)
        var fg = depth[depth.IndexOf("[pdf]zoompan=", StringComparison.Ordinal)..];
        var fgExpr = fg[..fg.IndexOf(":d=", StringComparison.Ordinal)]["[pdf]".Length..];
        Assert.Contains(chain + ",format=gray," + fgExpr, depth);
        Assert.Contains("[pdfo][pdm]alphamerge[pdfa];[pdbo][pdfa]overlay=0:0:shortest=1,setsar=1,format=yuv420p[pdc];[pdc][pdsw]blend=c0_mode=screen", depth);   // 31차 — 합성 뒤 광원 스윕
        Assert.EndsWith(":shortest=1,setsar=1,format=yuv420p", depth);
        // 이중 레이어가 아닌 키 · 꺼짐 = 깊이 체인 무시
        Assert.Equal(MotionFilterCompiler.CompileStill("zoom_in", 1920, 1080, 24, 3.0, 0.6, 0.4, Dual), MotionFilterCompiler.CompileStill("zoom_in", 1920, 1080, 24, 3.0, 0.6, 0.4, Dual with { DepthMaskChain = chain }));
    }

    [Fact]
    public void StillClipArgs_DepthMapOnlyForDualLayerCuts_NullIsIdentical()
    {
        var img = Media("s.jpg");
        var depth = Media("s.depth.png");
        var look = new PhotoStoryLook(true, false, false, false) { DualLayer = true };
        var pv = PhotoStoryRenderProfile.Master;
        var focal = new SubjectFocalPoint(0.6, 0.4, 1.5, 0.9);
        var o = Path.Combine(_dir, "o.mp4");
        Assert.Equal(PhotoStoryComposer.BuildStillClipArgs(img, "orbit", 3, 1920, 1080, true, o, pv, false, focal, null, look),
                     PhotoStoryComposer.BuildStillClipArgs(img, "orbit", 3, 1920, 1080, true, o, pv, false, focal, null, look, depthMapPath: null));
        Assert.Contains("movie=filename=", Graph(PhotoStoryComposer.BuildStillClipArgs(img, "orbit", 3, 1920, 1080, true, o, pv, false, focal, null, look, depth)!));
        Assert.DoesNotContain("movie=", Graph(PhotoStoryComposer.BuildStillClipArgs(img, "zoom_in", 3, 1920, 1080, true, o, pv, false, focal, null, look, depth)!));
        Assert.DoesNotContain("movie=", Graph(PhotoStoryComposer.BuildStillClipArgs(img, "orbit", 3, 1920, 1080, true, o, pv, false, focal, null, look with { DualLayer = false }, depth)!));
    }

    [Fact]
    public async Task Providers_EllipseAlwaysNull_SidecarFindsDepthFile()
    {
        var img = Media("photo.jpg");
        Assert.Null(await EllipseDepthMaskProvider.Instance.TryGetDepthMapAsync("ff", img, _dir, CancellationToken.None));
        Assert.Null(await SidecarDepthMapProvider.Instance.TryGetDepthMapAsync("ff", img, _dir, CancellationToken.None));
        File.WriteAllText(Path.Combine(_dir, "photo_depth.png"), "d");
        Assert.EndsWith("photo_depth.png", await SidecarDepthMapProvider.Instance.TryGetDepthMapAsync("ff", img, _dir, CancellationToken.None));
        File.WriteAllText(Path.Combine(_dir, "photo.depth.png"), "d");
        Assert.EndsWith("photo.depth.png", SidecarDepthMapProvider.FindSidecar(img));                                 // 앞 접미사 우선
        File.WriteAllText(Path.Combine(_dir, "empty.jpg"), "x");
        File.WriteAllText(Path.Combine(_dir, "empty.depth.png"), "");
        Assert.Null(SidecarDepthMapProvider.FindSidecar(Path.Combine(_dir, "empty.jpg")));                         // 빈 파일 무시
        Assert.Null(SidecarDepthMapProvider.FindSidecar(null));
        Assert.Null(await SidecarDepthMapProvider.Instance.TryGetDepthMapAsync("ff", img, _dir, new CancellationToken(true)));
    }

    private sealed class FixedDepth(string? path, bool throws = false) : IDepthMaskProvider
    {
        public int Calls;
        public string Name => "테스트";
        public Task<string?> TryGetDepthMapAsync(string ffmpegPath, string imagePath, string workDir, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            if (throws) throw new InvalidOperationException("model load failed");
            return Task.FromResult(path);
        }
    }

    private PhotoStoryProject DepthProject()
    {
        var p = new PhotoStoryProject { Title = "깊이", BrandOutro = false, TransitionSfx = false, AutoColorHarmonize = false };
        p.Cards.Add(new PhotoStoryCard { ImagePath = Media("d0.jpg"), MotionKey = "parallax" });
        p.Cards.Add(new PhotoStoryCard { ImagePath = Media("d1.jpg"), MotionKey = "zoom_in" });
        p.Cards.Add(new PhotoStoryCard { ImagePath = Media("d2.jpg"), MotionKey = "orbit" });
        return p;
    }

    private static bool IsClip(string[] a) => Path.GetFileName(a[^1]).StartsWith("photo_", StringComparison.Ordinal);

    [Fact]
    public async Task Render_ProviderPlugsIn_DualCutsOnly_ThrowingProviderFallsBackToEllipse()
    {
        var depth = Path.Combine(_dir, "any.depth.png");
        File.WriteAllBytes(depth, PhotoStoryEleventhPassTests.Png(64, 36));   // 11차 — 헤더 검사를 통과하는 PNG(텍스트 파일은 타원 폴백)
        var provider = new FixedDepth(depth);
        var calls = new List<string[]>();
        var r = await new PhotoStoryService(() => "ffmpeg", Recorder(calls), Stitcher(Recorder(calls))) { DepthMaskProvider = provider }
            .RenderWithProfileAsync(DepthProject(), Path.Combine(_dir, "dp", "s_full.mp4"), null, null, PhotoStoryRenderProfile.Master);
        Assert.True(r.Ok, r.Message);
        Assert.Equal(2, provider.Calls);                                                                              // 패럴랙스 · 오빗 컷만
        var clips = calls.Where(IsClip).OrderBy(a => a[^1], StringComparer.Ordinal).ToArray();
        Assert.Contains("movie=filename=", Graph(clips[0]));
        Assert.DoesNotContain("movie=", Graph(clips[1]));
        Assert.Contains("movie=filename=", Graph(clips[2]));
        Assert.Contains("🧠 깊이 맵 2.5D 2컷", r.Message);

        // 공급자 예외 → 타원 폴백(렌더 성공) · null 공급자 = 타원과 같은 인자
        var bad = new List<string[]>();
        var r2 = await new PhotoStoryService(() => "ffmpeg", Recorder(bad), Stitcher(Recorder(bad))) { DepthMaskProvider = new FixedDepth(null, throws: true) }
            .RenderWithProfileAsync(DepthProject(), Path.Combine(_dir, "bad", "s_full.mp4"), null, null, PhotoStoryRenderProfile.Master);
        Assert.True(r2.Ok, r2.Message);
        Assert.DoesNotContain(bad.Where(IsClip), a => Graph(a).Contains("movie="));
        Assert.DoesNotContain("🧠", r2.Message);
        var none = new List<string[]>();
        await new PhotoStoryService(() => "ffmpeg", Recorder(none), Stitcher(Recorder(none))) { DepthMaskProvider = null }
            .RenderWithProfileAsync(DepthProject(), Path.Combine(_dir, "none", "s_full.mp4"), null, null, PhotoStoryRenderProfile.Master);
        var ell = new List<string[]>();
        await new PhotoStoryService(() => "ffmpeg", Recorder(ell), Stitcher(Recorder(ell))) { DepthMaskProvider = EllipseDepthMaskProvider.Instance }
            .RenderWithProfileAsync(DepthProject(), Path.Combine(_dir, "none", "s_full.mp4"), null, null, PhotoStoryRenderProfile.Master);
        Assert.Equal(none.Where(IsClip).Select(Graph).OrderBy(g => g, StringComparer.Ordinal), ell.Where(IsClip).Select(Graph).OrderBy(g => g, StringComparer.Ordinal));
        // 기본 공급자 = 사이드카(파일이 없으면 타원)
        Assert.Same(SidecarDepthMapProvider.Instance, new PhotoStoryService().DepthMaskProvider);
    }

    // ───────────── 4. 실제 ffmpeg 실측(유채색 원본 · 없으면 생략) ─────────────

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

    /// <summary>프레임 <paramref name="frame"/> 의 평면(y/u/v) 64×36 축소 바이트.</summary>
    private async Task<byte[]> PlaneAsync(string ff, string video, int frame, char plane, string name)
    {
        var path = Path.Combine(_dir, name);
        var r = await RunAsync(ff, "-y", "-hide_banner", "-loglevel", "error", "-i", video, "-vf", "select=eq(n\\," + frame + "),scale=64:36,format=yuv444p,extractplanes=" + plane,
            "-frames:v", "1", "-f", "rawvideo", "-pix_fmt", "gray", path);
        Assert.True(r.Code == 0, r.Err);
        var b = await File.ReadAllBytesAsync(path);
        Assert.Equal(64 * 36, b.Length);
        return b;
    }

    private static double Mean(byte[] b) => b.Average(v => (double)v);
    private static double Diff(byte[] a, byte[] b) => a.Zip(b, (x, y) => (double)Math.Abs(x - y)).Average();

    private async Task<int> FrameCountAsync(string ff, string video)
    {
        var path = Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".gray");
        var r = await RunAsync(ff, "-y", "-hide_banner", "-loglevel", "error", "-i", video, "-vf", "scale=16:9,format=gray", "-f", "rawvideo", "-pix_fmt", "gray", path);
        Assert.True(r.Code == 0, r.Err);
        return (int)(new FileInfo(path).Length / (16 * 9));
    }

    [Fact]
    [Trait("Speed", "Slow")]
    public async Task RealFfmpeg_DepthMapMask_RendersExactFrames_KeepsColor_AndDiffersFromEllipse()
    {
        var ff = Ffmpeg();
        if (ff is null) return;
        // 유채색 원본(짙은 파랑 배경 + 주황 피사체 + 격자 — 배경이 화면 대부분이라 평균 U 가 128 에서 확실히 벗어난다) · 피사체 위치만 흰색인 깊이 맵(사이드카)
        var photo = Path.Combine(_dir, "color.png");
        var mk = await RunAsync(ff, "-y", "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "color=c=0x204890:s=1280x720",
            "-vf", "drawgrid=w=80:h=80:t=4:c=0xF0E8D0,drawbox=x=200:y=180:w=320:h=360:color=0xE07830:t=fill", "-frames:v", "1", photo);
        Assert.True(mk.Code == 0, mk.Err);
        var depth = Path.Combine(_dir, "color.depth.png");
        mk = await RunAsync(ff, "-y", "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "color=c=black:s=640x360",
            "-vf", "drawbox=x=100:y=90:w=160:h=180:color=white:t=fill,format=gray", "-frames:v", "1", depth);
        Assert.True(mk.Code == 0, mk.Err);
        Assert.Equal(depth, SidecarDepthMapProvider.FindSidecar(photo));

        var pv = PhotoStoryRenderProfile.Preview;
        var look = new PhotoStoryLook(true, false, false, false) { DualLayer = true };
        var ell = Path.Combine(_dir, "ell.mp4");
        var dep = Path.Combine(_dir, "dep.mp4");
        var a = await RunAsync(ff, PhotoStoryComposer.BuildStillClipArgs(photo, "parallax", 2.0, 854, 480, false, ell, pv, false, SubjectFocalPoint.Center, null, look)!);
        Assert.True(a.Code == 0, a.Err);
        var sw = Stopwatch.StartNew();
        var b = await RunAsync(ff, PhotoStoryComposer.BuildStillClipArgs(photo, "parallax", 2.0, 854, 480, false, dep, pv, false, SubjectFocalPoint.Center, null, look, depth)!);
        sw.Stop();
        Assert.True(b.Code == 0, b.Err);
        Assert.Equal(48, await FrameCountAsync(ff, dep));                                                            // 2.0초 × 24fps 보존
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(60), "초경량 아님: " + sw.Elapsed);

        var yEll = await PlaneAsync(ff, ell, 40, 'y', "ell.y");
        var yDep = await PlaneAsync(ff, dep, 40, 'y', "dep.y");
        Assert.True(Diff(yEll, yDep) > 0.3, "깊이 마스크가 타원과 같은 화면: " + Diff(yEll, yDep));
        // 색 보존 — 원본이 유채색이고(전제) 깊이 마스크 경로도 같은 색을 낸다
        var uEll = Mean(await PlaneAsync(ff, ell, 24, 'u', "ell.u"));
        var uDep = Mean(await PlaneAsync(ff, dep, 24, 'u', "dep.u"));
        var vEll = Mean(await PlaneAsync(ff, ell, 24, 'v', "ell.v"));
        var vDep = Mean(await PlaneAsync(ff, dep, 24, 'v', "dep.v"));
        Assert.True(Math.Abs(uEll - 128) > 8, "전제 오류 — 대조군이 무채색: " + uEll);
        Assert.True(Math.Abs(uDep - uEll) < 3, "깊이 마스크 경로가 색을 바꿈: " + uDep + " vs " + uEll);
        Assert.True(Math.Abs(vDep - vEll) < 3, "깊이 마스크 경로가 V 를 바꿈: " + vDep + " vs " + vEll);
    }

    [Fact]
    [Trait("Speed", "Slow")]
    public async Task RealFfmpeg_KineticCaptions_FadeInThenSettleOnFixedPosition_KeepsColor()
    {
        var ff = Ffmpeg();
        if (ff is null) return;
        var video = Path.Combine(_dir, "bg.mp4");
        var mk = await RunAsync(ff, "-y", "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "color=c=0x2A7A8C:s=854x480:r=24:d=2",
            "-vf", "drawbox=x=0:y=0:w=427:h=480:color=0xE07830:t=fill", "-pix_fmt", "yuv420p", video);
        Assert.True(mk.Code == 0, mk.Err);
        var cuts = new[] { new SubtitleCut(2.0, FFmpegVideoStitchService.BalanceCaptionLines("오늘도 최선을 다하는 우리의 모습을 기억해 주세요, 감사")) };
        var srt = Path.Combine(_dir, "c.srt");
        File.WriteAllText(srt, SubtitleGeneratorService.BuildSrt(cuts));
        var ass = Path.Combine(_dir, "c.kinetic.ass");
        File.WriteAllText(ass, FFmpegVideoStitchService.BuildKineticAss(cuts, FFmpegVideoStitchService.DefaultSubtitleFont));
        var fixedOut = Path.Combine(_dir, "fixed.mp4");
        var kinOut = Path.Combine(_dir, "kin.mp4");
        var f = await RunAsync(ff, FFmpegVideoStitchService.BuildSubtitleBurnArgs(video, srt, null, fixedOut, fastPreview: true));
        Assert.True(f.Code == 0, f.Err);
        var k = await RunAsync(ff, FFmpegVideoStitchService.BuildSubtitleBurnArgs(video, ass, null, kinOut, fastPreview: true));
        Assert.True(k.Code == 0, k.Err);
        Assert.Equal(48, await FrameCountAsync(ff, kinOut));

        var plain = await PlaneAsync(ff, video, 1, 'y', "plain1.y");
        var fixed1 = await PlaneAsync(ff, fixedOut, 1, 'y', "fixed1.y");
        var kin1 = await PlaneAsync(ff, kinOut, 1, 'y', "kin1.y");
        Assert.True(Diff(fixed1, plain) > 1.0, "전제 오류 — 고정 자막이 그려지지 않음: " + Diff(fixed1, plain));
        Assert.True(Diff(kin1, plain) < Diff(fixed1, plain) * 0.5, "등장 페이드인 없음: " + Diff(kin1, plain) + " vs " + Diff(fixed1, plain));   // 첫 프레임 = 거의 투명
        // 0.25초 이후에는 고정 자막과 같은 자리 · 같은 스타일로 안착
        var fixed30 = await PlaneAsync(ff, fixedOut, 30, 'y', "fixed30.y");
        var kin30 = await PlaneAsync(ff, kinOut, 30, 'y', "kin30.y");
        Assert.True(Diff(kin30, fixed30) < 1.0, "안착 위치/스타일이 고정 자막과 다름: " + Diff(kin30, fixed30));
        // 색 보존(유채색 배경)
        var uPlain = Mean(await PlaneAsync(ff, video, 30, 'u', "plain30.u"));
        var uKin = Mean(await PlaneAsync(ff, kinOut, 30, 'u', "kin30.u"));
        Assert.True(Math.Abs(uPlain - 128) > 8, "전제 오류 — 무채색 배경: " + uPlain);
        Assert.True(Math.Abs(uKin - uPlain) < 4, "자막 번인이 색을 바꿈: " + uKin + " vs " + uPlain);
    }
}
