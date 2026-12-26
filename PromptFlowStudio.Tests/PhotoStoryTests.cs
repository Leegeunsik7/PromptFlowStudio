using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PromptFlowStudio.Services.AI;
using PromptFlowStudio.Services.Engines;
using PromptFlowStudio.Services.Render;
using PromptFlowStudio.Services.Storyboard;
using PromptFlowStudio.ViewModels;
using Xunit;

namespace PromptFlowStudio.Tests;

/// <summary>
/// 📸 포토 스토리 회귀 잠금 — 최대 20장 상한 · ✨ 스토리 리듬 자동 배분 · 정지 사진 모션 식 · FFmpeg 합성 인자 ·
/// 합성 엔진(작업 폴더 정리 · 실패/취소 격리 · 휩 팬 경계에만 효과음) · 뷰모델 · 메뉴/DI 결선.
/// </summary>
[Trait("Category", "FastUnit")]
public sealed class PhotoStoryTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pfs_photostory_" + Guid.NewGuid().ToString("N"));

    public PhotoStoryTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private string Photo(string name)
    {
        var p = Path.Combine(_dir, name);
        File.WriteAllText(p, "img");
        return p;
    }

    private List<PhotoStoryCard> Cards(int n)
    {
        var list = new List<PhotoStoryCard>(n);
        for (var i = 0; i < n; i++) list.Add(new PhotoStoryCard { ImagePath = Photo("p" + i.ToString("00", CultureInfo.InvariantCulture) + ".jpg") });
        return list;
    }

    private static string Graph(string[] args) => args[Array.IndexOf(args, "-filter_complex") + 1];

    private static int CountOf(string haystack, string needle)
    {
        var n = 0;
        for (var i = haystack.IndexOf(needle, StringComparison.Ordinal); i >= 0; i = haystack.IndexOf(needle, i + needle.Length, StringComparison.Ordinal)) n++;
        return n;
    }

    // 실행 인자를 기록하고 출력 파일을 만들어 주는 가짜 ffmpeg(병렬 호출 안전).
    private static FfmpegRunner Recorder(List<string[]> calls, Func<string[], bool>? fail = null) => (_, args, _) =>
    {
        var a = args.ToArray();
        lock (calls) calls.Add(a);
        if (fail is not null && fail(a)) return Task.FromResult(false);
        File.WriteAllText(a[^1], "out");
        return Task.FromResult(true);
    };

    private static bool IsStill(string[] a) => Path.GetFileName(a[^1]).StartsWith("photo_", StringComparison.Ordinal);

    // ───────────── 1. 최대 20장 상한 ─────────────

    [Fact]
    public void AddPhotos_CapsAtTwenty_RejectsUnsupportedFormatsAndDuplicates()
    {
        Assert.Equal(20, PhotoStoryComposer.MaxPhotos);
        var cards = new List<PhotoStoryCard>();
        var paths = Enumerable.Range(0, 25).Select(i => Path.Combine(_dir, "a" + i + (i % 3 == 0 ? ".jpg" : i % 3 == 1 ? ".PNG" : ".webp"))).ToList();
        paths.Insert(3, Path.Combine(_dir, "clip.avi"));      // 형식 불가(mp4 는 🎬 AI 영상 카드로 받는다)
        paths.Insert(5, paths[0]);                            // 중복
        paths.Insert(6, Path.Combine(_dir, "doc.gif"));       // 형식 불가

        var (added, over, rejected) = PhotoStoryComposer.AddPhotos(cards, paths);

        Assert.Equal(20, added);
        Assert.Equal(5, over);                                // 25장 중 20장 초과분
        Assert.Equal(3, rejected);
        Assert.Equal(20, cards.Count);
        Assert.All(cards, c =>
        {
            Assert.Equal(PhotoStoryComposer.DefaultCutSec, c.DurationSec);            // 기본 2.5초
            Assert.Equal(MotionFilterCompiler.ZoomInKey, c.MotionKey);
            Assert.True(PhotoStoryComposer.IsSupportedImage(c.ImagePath));
        });

        // 꽉 찬 뒤에는 한 장도 더 들어가지 않는다
        Assert.Equal((0, 1, 0), PhotoStoryComposer.AddPhotos(cards, new[] { Path.Combine(_dir, "extra.jpg") }));
        Assert.Equal(20, cards.Count);
        Assert.Equal((0, 0, 0), PhotoStoryComposer.AddPhotos(cards, null));
    }

    [Fact]
    public void Validate_RejectsEmpty_OverLimit_UnsupportedAndMissingFiles()
    {
        Assert.NotNull(PhotoStoryComposer.Validate(null));
        Assert.NotNull(PhotoStoryComposer.Validate(new List<PhotoStoryCard>()));

        var ok = Cards(20);
        Assert.Null(PhotoStoryComposer.Validate(ok));

        var tooMany = Cards(20);
        tooMany.Add(new PhotoStoryCard { ImagePath = Photo("p20.jpg") });
        Assert.Contains("최대 20장", PhotoStoryComposer.Validate(tooMany));
        Assert.Contains("21장", PhotoStoryComposer.Validate(tooMany));

        var missing = Cards(3);
        missing[1].ImagePath = Path.Combine(_dir, "gone.jpg");
        Assert.StartsWith("2번 사진 파일을 찾을 수 없습니다", PhotoStoryComposer.Validate(missing));

        var badFormat = Cards(2);
        badFormat[0].ImagePath = Photo("movie.avi");
        Assert.StartsWith("1번 사진 형식", PhotoStoryComposer.Validate(badFormat));
    }

    [Theory]
    [InlineData(0.2, 1.5)]
    [InlineData(1.5, 1.5)]
    [InlineData(2.544, 2.54)]
    [InlineData(4.5, 4.5)]
    [InlineData(9.0, 4.5)]
    [InlineData(double.NaN, 2.5)]
    public void ClampDuration_KeepsCutsBetween1p5And4p5Seconds_AtCentisecondPrecision(double input, double expected)
        => Assert.Equal(expected, PhotoStoryComposer.ClampDuration(input), 6);

    [Fact]
    public void MotionOptions_AreFivePresetsPlusSmoothZoomInAndOut()
    {
        var keys = PhotoStoryComposer.MotionOptions.Select(o => o.Key).ToArray();
        Assert.Equal(new[] { "zoom_in", "zoom_out", "overshoot", "stagger", "orbit", "parallax", "whip_pan" }, keys);
        Assert.Equal(CinematicMotionPresets.All.Count + 2, keys.Length);
        Assert.Equal("zoom_in", PhotoStoryComposer.NormalizeMotionKey("nope"));
        Assert.Equal("whip_pan", PhotoStoryComposer.NormalizeMotionKey("WHIP_PAN"));
        Assert.Equal("가 나 다", PhotoStoryComposer.CleanCaption("  가\r\n나\t다  ").Replace("  ", " "));
        Assert.Equal(PhotoStoryComposer.MaxCaptionChars, PhotoStoryComposer.CleanCaption(new string('가', 200)).Length);
    }

    // ───────────── 2. 저장 / 불러오기 ─────────────

    [Fact]
    public void SaveLoad_RoundTrips_AndLoadTrimsToTwenty_ClampsValues_RejectsBrokenOrNewerFiles()
    {
        var project = new PhotoStoryProject
        {
            Title = "제주 여행", Vertical = true, CinematicGrade = false, BgmId = "local", BgmPath = @"C:\music\a.mp3", BgmVolumePct = 55,
            TransitionSfx = false, BrandOutro = true, OutroCompany = "ANG", OutroSlogan = "함께한 여름",
        };
        project.Cards.Add(new PhotoStoryCard { ImagePath = @"C:\p\1.jpg", DurationSec = 3.2, Caption = "첫 장면", MotionKey = "orbit" });
        project.Cards.Add(new PhotoStoryCard { ImagePath = @"C:\p\2.png", DurationSec = 1.5, Caption = "", MotionKey = "whip_pan" });
        var path = Path.Combine(_dir, "s" + PhotoStoryComposer.ProjectExtension);

        Assert.True(PhotoStoryComposer.SaveProject(project, path));
        Assert.Empty(Directory.GetFiles(_dir, "*.tmp"));                                   // 원자적 저장 — 임시 파일 잔류 없음
        var loaded = PhotoStoryComposer.LoadProject(path, out var error, out var dropped);

        Assert.Null(error);
        Assert.Equal(0, dropped);
        Assert.NotNull(loaded);
        Assert.Equal("제주 여행", loaded!.Title);
        Assert.True(loaded.Vertical);
        Assert.False(loaded.CinematicGrade);
        Assert.Equal("local", loaded.BgmId);
        Assert.Equal(@"C:\music\a.mp3", loaded.BgmPath);
        Assert.Equal(55, loaded.BgmVolumePct);
        Assert.False(loaded.TransitionSfx);
        Assert.True(loaded.BrandOutro);
        Assert.Equal("함께한 여름", loaded.OutroSlogan);
        Assert.Equal(2, loaded.Cards.Count);
        Assert.Equal((3.2, "첫 장면", "orbit"), (loaded.Cards[0].DurationSec, loaded.Cards[0].Caption, loaded.Cards[0].MotionKey));
        Assert.Equal("whip_pan", loaded.Cards[1].MotionKey);

        // 손으로 고친 파일 — 25장 · 범위 밖 길이 · 모르는 모션 · 음량 과대
        var raw = new PhotoStoryProject { BgmVolumePct = 900 };
        for (var i = 0; i < 25; i++) raw.Cards.Add(new PhotoStoryCard { ImagePath = "p" + i + ".jpg", DurationSec = i % 2 == 0 ? 0.1 : 99, MotionKey = "spin" });
        var trimmed = PhotoStoryComposer.Deserialize(PhotoStoryComposer.Serialize(raw), out error, out dropped);
        Assert.Null(error);
        Assert.Equal(5, dropped);
        Assert.Equal(20, trimmed!.Cards.Count);
        Assert.Equal("p19.jpg", trimmed.Cards[^1].ImagePath);                              // 앞 20장 유지
        Assert.All(trimmed.Cards, c => Assert.InRange(c.DurationSec, PhotoStoryComposer.MinCutSec, PhotoStoryComposer.MaxCutSec));
        Assert.All(trimmed.Cards, c => Assert.Equal("zoom_in", c.MotionKey));
        Assert.Equal(StitchBgm.MaxVolumePct, trimmed.BgmVolumePct);

        Assert.Null(PhotoStoryComposer.Deserialize("{ not json", out error, out _));
        Assert.NotNull(error);
        Assert.Null(PhotoStoryComposer.Deserialize("{\"Version\":99,\"Cards\":[]}", out error, out _));
        Assert.Contains("새 버전", error);
        Assert.Null(PhotoStoryComposer.Deserialize("", out error, out _));
        Assert.Null(PhotoStoryComposer.LoadProject(Path.Combine(_dir, "none.json"), out error, out _));
        Assert.NotNull(error);
    }

    // ───────────── 3. ✨ 스토리 리듬 자동 배분 ─────────────

    [Fact]
    public void ArrangeRhythm_TwentyPhotos_OpensWithOvershoot_AlternatesOrbitParallax_WhipsEveryFourth_EndsWithZoomOutAndOutro()
    {
        var plan = PhotoStoryComposer.ArrangeRhythm(20);

        Assert.Equal(20, plan.MotionKeys.Length);
        Assert.Equal("overshoot", plan.MotionKeys[0]);                                      // 오프닝
        Assert.Equal("zoom_in", plan.MotionKeys[1]);
        Assert.Equal("zoom_out", plan.MotionKeys[^1]);                                      // 엔딩
        Assert.Equal(new[] { 4, 8, 12, 16 }, plan.WhipCutIndices);                          // 전환 포인트
        foreach (var w in plan.WhipCutIndices) Assert.Equal("whip_pan", plan.MotionKeys[w]);
        Assert.True(plan.TransitionSfx);                                                    // 전환 효과음 ON
        Assert.True(plan.BrandOutro);                                                       // 1.5초 브랜드 아웃트로 ON

        // 전개 구간 = 오빗 ↔ 패럴랙스 교차(같은 모션 연속 없음)
        var develop = Enumerable.Range(2, 17).Where(i => !plan.WhipCutIndices.Contains(i)).Select(i => plan.MotionKeys[i]).ToArray();
        Assert.All(develop, k => Assert.Contains(k, new[] { "orbit", "parallax" }));
        for (var i = 1; i < develop.Length; i++) Assert.NotEqual(develop[i - 1], develop[i]);
        Assert.Equal("orbit", develop[0]);

        // 길이 — 전 구간 1.5~4.5초 · 구간별로 박자가 다르다
        Assert.All(plan.DurationsSec, d => Assert.InRange(d, PhotoStoryComposer.MinCutSec, PhotoStoryComposer.MaxCutSec));
        Assert.Equal(PhotoStoryComposer.OpeningSec, plan.DurationsSec[0]);
        Assert.Equal(PhotoStoryComposer.WhipCutSec, plan.DurationsSec[4]);
        Assert.Equal(PhotoStoryComposer.EndingSec, plan.DurationsSec[^1]);
        Assert.True(plan.DurationsSec.Distinct().Count() >= 4, "길이가 한 가지 박자로 반복됨");
        for (var i = 1; i < 20; i++) Assert.False(plan.MotionKeys[i] == plan.MotionKeys[i - 1] && plan.MotionKeys[i] != "zoom_in", "같은 모션 연속: " + i);

        // 휩 팬 전환은 양쪽 컷이 최소 길이 이상이어야 실제로 걸린다
        foreach (var w in plan.WhipCutIndices)
            Assert.True(plan.DurationsSec[w] >= MotionFilterCompiler.WhipPanMinCutSec && plan.DurationsSec[w - 1] >= MotionFilterCompiler.WhipPanMinCutSec);
    }

    [Theory]
    [InlineData(0, new string[0])]
    [InlineData(1, new[] { "zoom_in" })]
    [InlineData(2, new[] { "overshoot", "zoom_out" })]
    [InlineData(3, new[] { "overshoot", "orbit", "zoom_out" })]
    [InlineData(6, new[] { "overshoot", "zoom_in", "orbit", "parallax", "whip_pan", "zoom_out" })]
    public void ArrangeRhythm_SmallDecks_StillOpenAndClose(int count, string[] expected)
    {
        var plan = PhotoStoryComposer.ArrangeRhythm(count);
        Assert.Equal(expected, plan.MotionKeys);
        Assert.Equal(count > 0, plan.BrandOutro);
        Assert.Equal(plan.WhipCutIndices.Length > 0, plan.TransitionSfx);
        Assert.DoesNotContain(count - 1, plan.WhipCutIndices);                              // 엔딩 컷은 전환 포인트가 아니다
    }

    [Fact]
    public void ArrangeRhythm_ClampsToTwenty_AndApplyRhythmWritesCards_EstimateSubtractsWhipOverlapAndAddsOutro()
    {
        Assert.Equal(20, PhotoStoryComposer.ArrangeRhythm(500).MotionKeys.Length);

        var cards = Cards(20);
        var plan = PhotoStoryComposer.ArrangeRhythm(cards.Count);
        PhotoStoryComposer.ApplyRhythm(cards, plan);
        Assert.Equal(plan.MotionKeys, cards.Select(c => c.MotionKey).ToArray());
        Assert.Equal(plan.DurationsSec, cards.Select(c => c.DurationSec).ToArray());
        Assert.Equal(plan.WhipCutIndices, PhotoStoryComposer.WhipCutIndices(cards));

        var sum = plan.DurationsSec.Sum();
        Assert.Equal(sum - 4 * 0.30, PhotoStoryComposer.EstimateSeconds(cards, brandOutro: false), 6);
        Assert.Equal(sum - 4 * 0.30 + 1.5, PhotoStoryComposer.EstimateSeconds(cards, brandOutro: true), 6);

        cards[0].MotionKey = "whip_pan";                                                    // 첫 카드 휩 팬은 '전환'이 아니다(앞 컷 없음)
        Assert.DoesNotContain(0, PhotoStoryComposer.WhipCutIndices(cards));
    }

    // ───────────── 4. 정지 사진 모션 식 ─────────────

    [Fact]
    public void CompileStill_SmoothZoom_SpansWholeCut_AndPresetsLoseSupersampleAndGainDrift()
    {
        Assert.Equal(60, MotionFilterCompiler.StillFrameCount(2.5, 24));
        Assert.Equal(1, MotionFilterCompiler.StillFrameCount(0, 24));

        var zin = MotionFilterCompiler.CompileStill("zoom_in", 1920, 1080, 24, 2.5)!;
        Assert.Equal("zoompan=z='1+0.12*(1-cos(PI*clip(on/59,0,1)))/2':x='(iw-iw/zoom)/2':y='(ih-ih/zoom)/2':d=60:s=1920x1080:fps=24,setsar=1,format=yuv420p", zin);
        var zout = MotionFilterCompiler.CompileStill("ZOOM_OUT", 1080, 1920, 24, 4.0)!;
        Assert.Contains("z='1+0.12*(1-(1-cos(PI*clip(on/95,0,1)))/2)'", zout);
        Assert.Contains(":d=96:s=1080x1920:fps=24", zout);

        // C# 기준 구현 — 줌인 1.00 → 1.12 · 줌아웃 1.12 → 1.00 · 단조
        Assert.Equal(1.0, MotionFilterCompiler.SmoothZoomAt(false, 0, 60), 9);
        Assert.Equal(1.12, MotionFilterCompiler.SmoothZoomAt(false, 59, 60), 9);
        Assert.Equal(1.12, MotionFilterCompiler.SmoothZoomAt(true, 0, 60), 9);
        Assert.Equal(1.0, MotionFilterCompiler.SmoothZoomAt(true, 59, 60), 9);
        for (var f = 1; f < 60; f++) Assert.True(MotionFilterCompiler.SmoothZoomAt(false, f, 60) > MotionFilterCompiler.SmoothZoomAt(false, f - 1, 60));

        // 프리셋 5종 — 사진 1프레임에서 컷 전체 프레임 생성(d=프레임 수) · 자체 2배 확대 제거(캔버스가 이미 2배)
        foreach (var p in CinematicMotionPresets.All)
        {
            var f = MotionFilterCompiler.CompileStill(p.Key, 1080, 1920, 24, 2.0)!;
            Assert.StartsWith("zoompan=z='", f);
            Assert.DoesNotContain("scale=iw*2", f);
            Assert.Contains(":d=48:s=1080x1920:fps=24", f);
            Assert.DoesNotContain(":d=1:", f);
            var drift = f.StartsWith("zoompan=z='0.04*on/48+", StringComparison.Ordinal);
            Assert.Equal(p.Kind is CinematicMotionKind.Overshoot or CinematicMotionKind.Stagger or CinematicMotionKind.WhipPan, drift);   // 짧은 모션만 안착 뒤 미세 푸시 인
        }
        Assert.Contains("gblur=sigma=18", MotionFilterCompiler.CompileStill("whip_pan", 1920, 1080, 24, 2.0));

        Assert.Null(MotionFilterCompiler.CompileStill("unknown", 1920, 1080, 24, 2.5));
        Assert.Null(MotionFilterCompiler.CompileStill("zoom_in", 8, 8, 24, 2.5));
        Assert.Null(MotionFilterCompiler.CompileStill("zoom_in", 1920, 1080, 24, 0));
        Assert.Null(MotionFilterCompiler.CompileStill("zoom_in", 1920, 1080, double.NaN, 2.5));
    }

    // ───────────── 5. FFmpeg 포토 스토리 합성 인자 ─────────────

    [Fact]
    public void BuildStillClipArgs_DecodesPhotoOnce_FitsOnBlurredBackdrop_AppliesMotionAndMastering_EncodesStandardSilentClip()
    {
        var args = PhotoStoryComposer.BuildStillClipArgs(@"C:\in\a.jpg", "orbit", 3.0, 1920, 1080, cinematicGrade: true, @"C:\out\photo_00.mp4")!;

        Assert.Equal(new[] { "-y", "-hide_banner", "-loglevel", "error", "-i", @"C:\in\a.jpg", "-filter_complex" }, args[..7]);
        Assert.DoesNotContain("-loop", args);                                               // 사진은 1프레임만 디코딩(zoompan 이 프레임 생성)
        Assert.Single(args, a => a == "-i");
        var g = Graph(args);
        Assert.StartsWith("[0:v]split=2[psb][psf];[psb]scale=3840:2160:force_original_aspect_ratio=increase:flags=bilinear:out_range=tv,crop=3840:2160,gblur=sigma=48,eq=brightness=-0.06[psbg];", g);
        Assert.Contains("[psf]scale=3840:2160:force_original_aspect_ratio=decrease:flags=lanczos:out_range=tv[psfg];[psbg][psfg]overlay=(W-w)/2:(H-h)/2,setsar=1,zoompan=", g);   // 2배 슈퍼샘플 캔버스 · 원본 비율 유지
        Assert.Contains(":d=72:s=1920x1080:fps=24", g);                                     // 3.0초 × 24fps
        var order = new[] { "zoompan=", StoryboardStitchService.GradingFilter, FFmpegVideoStitchService.DebandFilter, FFmpegVideoStitchService.AdaptiveSharpenFilter };
        for (var i = 1; i < order.Length; i++) Assert.True(g.IndexOf(order[i - 1], StringComparison.Ordinal) < g.IndexOf(order[i], StringComparison.Ordinal), order[i]);
        Assert.EndsWith(",gradfun=strength=1.2:radius=8,cas=strength=0.35,format=yuv420p[psv]", g);

        Assert.Equal("[psv]", args[Array.IndexOf(args, "-map") + 1]);
        Assert.Equal("72", args[Array.IndexOf(args, "-frames:v") + 1]);
        Assert.Equal("libx264", args[Array.IndexOf(args, "-c:v") + 1]);
        Assert.Equal("veryfast", args[Array.IndexOf(args, "-preset") + 1]);
        Assert.Equal("17", args[Array.IndexOf(args, "-crf") + 1]);
        Assert.Equal("yuv420p", args[Array.IndexOf(args, "-pix_fmt") + 1]);
        Assert.Equal("24", args[Array.IndexOf(args, "-r") + 1]);
        Assert.Equal("24000", args[Array.IndexOf(args, "-video_track_timescale") + 1]);     // 하이브리드 합본 직통 복사 규격
        Assert.Contains("-an", args);
        Assert.Equal(@"C:\out\photo_00.mp4", args[^1]);

        // 세로 · 색보정 OFF · 길이 클램프(9초 → 4.5초 = 108프레임)
        var v = PhotoStoryComposer.BuildStillClipArgs("a.png", "zoom_out", 9, 1080, 1920, cinematicGrade: false, "o.mp4")!;
        var vg = Graph(v);
        Assert.Contains("scale=2160:3840:force_original_aspect_ratio=increase", vg);
        Assert.Contains(":d=108:s=1080x1920:fps=24", vg);
        Assert.DoesNotContain("curves=", vg);
        Assert.EndsWith(",gradfun=strength=1.2:radius=8,cas=strength=0.35,format=yuv420p[psv]", vg);
        Assert.Equal("108", v[Array.IndexOf(v, "-frames:v") + 1]);

        // 모르는 모션 키는 부드러운 줌인으로 정규화
        Assert.Contains("z='1+0.12*(1-cos(", Graph(PhotoStoryComposer.BuildStillClipArgs("a.jpg", "???", 2.5, 1920, 1080, true, "o.mp4")!));
    }

    [Fact]
    public void BuildStitchCuts_MarksOnlyLaterWhipCardsAsBoundaryTransitions_AndCarriesCaptions()
    {
        var cards = Cards(4);
        cards[0].MotionKey = "whip_pan"; cards[0].Caption = "  시작  ";
        cards[1].MotionKey = "orbit"; cards[1].DurationSec = 99;
        cards[2].MotionKey = "whip_pan"; cards[2].Caption = "전환";
        cards[3].MotionKey = "zoom_out";
        var clips = new[] { "c0.mp4", "c1.mp4", "c2.mp4", "c3.mp4" };

        var cuts = PhotoStoryComposer.BuildStitchCuts(cards, clips);

        Assert.Equal(clips, cuts.Select(c => c.VideoPath).ToArray());
        Assert.Equal(new string?[] { null, null, "whip_pan", null }, cuts.Select(c => c.MotionKey).ToArray());   // 첫 카드 휩 팬은 컷 내 모션(클립에 이미 반영)
        Assert.Equal(new string?[] { "시작", null, "전환", null }, cuts.Select(c => c.Caption).ToArray());
        Assert.All(cuts, c => Assert.Null(c.Script));                                       // 나레이션 없음
        Assert.Equal(4.5, cuts[1].DurationSec);
        Assert.Equal("whip_pan", PhotoStoryComposer.InCutMotionKey(cards, 0));
        Assert.Equal("zoom_in", PhotoStoryComposer.InCutMotionKey(cards, 2));               // 전환 카드는 컷 안에서 부드러운 줌인
        Assert.True(PhotoStoryComposer.HasAnyCaption(cards));
        Assert.Throws<ArgumentException>(() => PhotoStoryComposer.BuildStitchCuts(cards, new[] { "only-one.mp4" }));
    }

    // ───────────── 6. 합성 엔진 ─────────────

    private static readonly FfmpegProber Probe1080 = (_, _, _) => Task.FromResult<StitchProbe?>(new StitchProbe(1920, 1080, HasAudio: false, Fps: 24));
    private static readonly FFmpegVideoStitchService.FfmpegStreamSpecProber StandardSpec =
        (_, _, _) => Task.FromResult<StitchStreamSpec?>(new StitchStreamSpec("h264", "yuv420p", null, 0, 0));

    private static PhotoStoryService Service(FfmpegRunner runner)
        => new(() => "ffmpeg", runner, outro => new FFmpegVideoStitchService(() => "ffmpeg", runner, Probe1080)
        {
            StreamSpecProber = StandardSpec, BrandOutroProvider = () => outro, OutroFontResolver = static () => null,
            SubtitlePostProcessorOverride = new PromptFlowStudio.Services.Export.SubtitlePostProcessor(Path.Combine(Path.GetTempPath(), "pfs_no_dict_" + Guid.NewGuid().ToString("N") + ".json")),
        });

    [Fact]
    public async Task RenderAsync_TwentyPhotos_RendersEveryStillThenStitches_SfxOnlyOnWhipBoundaries_AndLeavesNoWorkFiles()
    {
        var project = new PhotoStoryProject { Title = "스무 장", BrandOutro = false };
        project.Cards.AddRange(Cards(20));
        PhotoStoryComposer.ApplyRhythm(project.Cards, PhotoStoryComposer.ArrangeRhythm(20));
        project.Cards[2].Caption = "바다에 도착";
        var outDir = Path.Combine(_dir, "out");
        var output = Path.Combine(outDir, "story_full.mp4");
        var sfxFile = Photo("whoosh.wav");
        var calls = new List<string[]>();
        var progress = new List<PhotoStoryProgress>();
        var sink = new SyncProgress(progress);

        var r = await Service(Recorder(calls)).RenderAsync(project, output, null, new TransitionSfxClip(sfxFile, null, "로컬 효과음"), sink);

        Assert.True(r.Ok, r.Message);
        Assert.Equal(output, r.OutputPath);
        Assert.Equal(20, r.Photos);
        Assert.True(File.Exists(output));
        Assert.StartsWith("📸 포토 스토리 20장", r.Message);

        // ① 사진 20장 = 클립 렌더 20회(전부 작업 폴더 안 · 카드 모션 반영)
        var stills = calls.Where(IsStill).OrderBy(a => a[^1], StringComparer.Ordinal).ToList();
        Assert.Equal(20, stills.Count);
        var workDirs = stills.Select(a => Path.GetDirectoryName(a[^1])!).Distinct().ToList();
        var workDir = Assert.Single(workDirs);
        Assert.Equal(outDir, Path.GetDirectoryName(workDir));
        Assert.StartsWith(".story_full.mp4" + PhotoStoryService.WorkDirInfix, Path.GetFileName(workDir));
        Assert.Contains("pow(", Graph(stills[0]));                                          // 오프닝 오버슈트
        Assert.Contains("cos(2*PI*(", Graph(stills[2]));                                    // 전개 오빗
        // 31차 — 🎚 경계 가감속 기본 ON: 줌 컷의 3차 가감속(if(lt(…) 이 경계 속도를 잇는 에르미트 식으로 바뀐다
        Assert.Contains("+1+0.2*(", Graph(stills[4]));                                      // 휩 팬 '전환' 카드는 컷 안에서 줌인(🎥 다이내믹 기본 ON)
        Assert.Contains("*(1.2+", Graph(stills[4]));                                        //   머리 속도 = 휩 팬 전환 관성(CutEase.WhipVelocity)
        Assert.DoesNotContain("+1+0.2*(if(lt(", Graph(stills[4]));
        Assert.Contains("+1+0.2*(1-(", Graph(stills[19]));                                  // 엔딩 줌아웃
        Assert.DoesNotContain("+1+0.2*(1-(if(lt(", Graph(stills[19]));
        Assert.All(stills, a => Assert.Contains("z='0.03+0.006*sin(", Graph(a)));            // 🤲 핸드헬드 기본 ON
        Assert.All(stills, a => Assert.Contains(":eval=frame,format=yuv420p,split=2[pbm][pbg];", Graph(a)));   // ✨ 라이트 릭 + 🌟 블룸 기본 ON
        Assert.All(stills, a => Assert.Contains(":shortest=1,format=yuv420p[psv]", Graph(a)));   // 🌫 대기 → (🎞 그레인은 자막 번인 패스로)
        Assert.All(stills, a => Assert.DoesNotContain("noise=", Graph(a)));
        Assert.Contains("split=2[pdb][pdf];", Graph(stills[2]));                            // 🧊 오빗 = 2.5D 이중 레이어 기본 ON
        Assert.All(stills, a => Assert.EndsWith("[psv]", Graph(a)));

        // ② 합본 — 휩 팬 4곳 하이브리드 전환 · 효과음은 그 4곳에만 · 자막 번인
        var stitch = calls.Where(a => !IsStill(a)).ToList();
        Assert.Equal(4, stitch.Where(a => a.Contains("-filter_complex")).Sum(a => CountOf(Graph(a), "xfade=transition=wiperight")));
        var mix = Assert.Single(stitch, a => a.Contains("-filter_complex") && Graph(a).Contains("[sfx]", StringComparison.Ordinal));
        Assert.Equal(4, CountOf(Graph(mix), "adelay="));
        Assert.EndsWith(FFmpegVideoStitchService.MasterOutputChain + "[aout]", Graph(mix));
        Assert.Single(stitch, a => a.Contains("-vf") && a[Array.IndexOf(a, "-vf") + 1].StartsWith(MotionFilterCompiler.FilmGrainFilter + ",subtitles=", StringComparison.Ordinal));   // 🎞 그레인 → 자막 아래
        Assert.Contains("휩 팬 전환 4곳", r.Message);
        Assert.Contains("전환 효과음 4곳", r.Message);
        Assert.Contains("자막 번인", r.Message);

        // ③ 정리 — 작업 폴더·세션 폴더 없음, 결과물(영상 + 자막)만 남는다
        Assert.Empty(Directory.GetDirectories(outDir));
        Assert.Equal(new[] { "story_full.mp4", "story_full.srt" }, Directory.GetFiles(outDir).Select(Path.GetFileName).OrderBy(n => n, StringComparer.Ordinal).ToArray());
        Assert.Equal(20, progress.Where(p => p.Stage == "사진 클립 렌더").Max(p => p.Done));
        Assert.Contains(progress, p => p.Stage == "합본 · 마스터링");
    }

    [Fact]
    public async Task RenderAsync_NoWhipPan_StitchesWithoutSfxMix_AndBrandOutroUsesTitleWhenCompanyBlank()
    {
        var project = new PhotoStoryProject { Title = "우리 가족", BrandOutro = true };
        project.Cards.AddRange(Cards(3));
        var output = Path.Combine(_dir, "o2", "plain_full.mp4");
        var calls = new List<string[]>();

        var r = await Service(Recorder(calls)).RenderAsync(project, output, null, new TransitionSfxClip(Photo("w.wav"), null, "로컬"));

        Assert.True(r.Ok, r.Message);
        Assert.Equal(3, calls.Count(IsStill));
        Assert.DoesNotContain(calls, a => a.Contains("-filter_complex") && Graph(a).Contains("[sfx]", StringComparison.Ordinal));   // 전환 포인트가 없으면 효과음도 없다
        Assert.Contains("전환 효과음 생략(넣을 경계 없음)", r.Message);
        Assert.Contains("브랜드 아웃트로 1.5초", r.Message);
        Assert.Single(calls, a => a[^1].EndsWith(FFmpegVideoStitchService.OutroTempSuffix, StringComparison.Ordinal));
        Assert.Empty(Directory.GetDirectories(Path.GetDirectoryName(output)!));

        var outro = PhotoStoryService.BuildBrandOutro(project)!;
        Assert.Equal("우리 가족", outro.Company);
        project.OutroCompany = "ANG"; project.OutroSlogan = "함께";
        Assert.Equal(("ANG", "함께"), (PhotoStoryService.BuildBrandOutro(project)!.Company, PhotoStoryService.BuildBrandOutro(project)!.Slogan));
        project.BrandOutro = false;
        Assert.Null(PhotoStoryService.BuildBrandOutro(project));
    }

    [Fact]
    public async Task RenderAsync_StillFailure_ReportsWhichPhoto_SkipsStitch_AndCleansWorkFolder()
    {
        var project = new PhotoStoryProject();
        project.Cards.AddRange(Cards(5));
        var outDir = Path.Combine(_dir, "o3");
        var output = Path.Combine(outDir, "fail_full.mp4");
        var calls = new List<string[]>();

        var r = await Service(Recorder(calls, a => a[^1].EndsWith("photo_02.mp4", StringComparison.Ordinal))).RenderAsync(project, output, null, null);

        Assert.False(r.Ok);
        Assert.Null(r.OutputPath);
        Assert.StartsWith("3번 사진을 영상으로 변환하지 못했습니다(p02.jpg)", r.Message);
        Assert.All(calls, a => Assert.True(IsStill(a)));                                    // 합본 단계 진입 없음
        Assert.False(File.Exists(output));
        Assert.Empty(Directory.GetFileSystemEntries(outDir));                               // 작업 폴더 100% 정리
    }

    [Fact]
    public async Task RenderAsync_Canceled_ReturnsCanceled_AndCleansWorkFolder()
    {
        var project = new PhotoStoryProject();
        project.Cards.AddRange(Cards(8));
        var outDir = Path.Combine(_dir, "o4");
        var output = Path.Combine(outDir, "cancel_full.mp4");
        using var cts = new CancellationTokenSource();
        var n = 0;
        FfmpegRunner runner = (_, args, _) =>
        {
            File.WriteAllText(args[^1], "out");
            if (Interlocked.Increment(ref n) == 3) cts.Cancel();
            return Task.FromResult(true);
        };

        var r = await Service(runner).RenderAsync(project, output, null, null, null, cts.Token);

        Assert.False(r.Ok);
        Assert.Equal("취소됨", r.Message);
        Assert.False(File.Exists(output));
        Assert.Empty(Directory.GetFileSystemEntries(outDir));
    }

    [Fact]
    public async Task RenderAsync_RejectsOverLimitAndMissingFfmpeg_WithoutRunningAnything()
    {
        var calls = new List<string[]>();
        var project = new PhotoStoryProject();
        project.Cards.AddRange(Cards(20));
        project.Cards.Add(new PhotoStoryCard { ImagePath = Photo("p20.jpg") });             // 21장

        var over = await Service(Recorder(calls)).RenderAsync(project, Path.Combine(_dir, "o5", "x_full.mp4"), null, null);
        Assert.False(over.Ok);
        Assert.Contains("최대 20장", over.Message);
        Assert.Empty(calls);
        Assert.False(Directory.Exists(Path.Combine(_dir, "o5")));

        project.Cards.RemoveAt(20);
        var noFfmpeg = await new PhotoStoryService(() => null, Recorder(calls), null).RenderAsync(project, Path.Combine(_dir, "o5", "x_full.mp4"), null, null);
        Assert.False(noFfmpeg.Ok);
        Assert.Contains("FFmpeg", noFfmpeg.Message);
        Assert.Empty(calls);

        Assert.False((await Service(Recorder(calls)).RenderAsync(project, " ", null, null)).Ok);
    }

    private sealed class SyncProgress(List<PhotoStoryProgress> sink) : IProgress<PhotoStoryProgress>
    {
        public void Report(PhotoStoryProgress value) { lock (sink) sink.Add(value); }
    }

    // ───────────── 7. 뷰모델 ─────────────

    [Fact]
    public async Task ViewModel_EditsCards_CapsAtTwenty_ArrangesRhythm_RendersAndResolvesSfxOnlyForWhipTransitions()
    {
        var calls = new List<string[]>();
        var sfxAsked = 0;
        var sfxFile = Photo("vm.wav");
        using var vm = new PhotoStoryViewModel(Service(Recorder(calls)), new BuiltInBgmLibraryService(Path.Combine(_dir, "bgm"), () => null, null),
            _ => { Interlocked.Increment(ref sfxAsked); return Task.FromResult<TransitionSfxClip?>(new TransitionSfxClip(sfxFile, null, "로컬")); });
        var changed = 0;
        vm.Changed += () => Interlocked.Increment(ref changed);

        var paths = Enumerable.Range(0, 23).Select(i => Photo("v" + i.ToString("00", CultureInfo.InvariantCulture) + ".jpg")).ToArray();
        Assert.Equal(20, vm.AddPhotos(paths));
        Assert.Equal(20, vm.Count);
        Assert.False(vm.CanAddMore);
        Assert.Contains("최대 20장 상한으로 3장 제외", vm.Status);
        Assert.Equal(0, vm.AddPhotos(new[] { Photo("late.jpg") }));
        Assert.True(vm.StatusIsError);

        // 순서 변경 · 삭제 · 편집
        var first = vm.Cards[0].ImagePath;
        Assert.True(vm.Move(0, 1));
        Assert.Equal(first, vm.Cards[1].ImagePath);
        Assert.False(vm.Move(0, -1));                                                       // 맨 앞에서 더 앞으로는 불가
        Assert.False(vm.Move(19, 1));
        Assert.True(vm.Remove(19));
        Assert.False(vm.Remove(99));
        Assert.Equal(19, vm.Count);
        vm.SetDuration(0, 0.3); vm.SetCaption(0, " 첫 컷\n"); vm.SetMotion(0, "parallax");
        Assert.Equal((1.5, "첫 컷", "parallax"), (vm.Cards[0].DurationSec, vm.Cards[0].Caption, vm.Cards[0].MotionKey));
        vm.SetMotion(0, "bogus");
        Assert.Equal("zoom_in", vm.Cards[0].MotionKey);

        // 휩 팬이 없으면 효과음 음원을 찾지 않는다
        Assert.Equal(0, vm.WhipTransitionCount);
        var plain = await vm.RenderAsync(Path.Combine(_dir, "vm1", "a_full.mp4"));
        Assert.True(plain!.Ok, plain.Message);
        Assert.Equal(0, sfxAsked);
        Assert.Equal(plain.OutputPath, vm.LastOutputPath);
        Assert.False(vm.IsBusy);

        // ✨ 리듬 자동 배치 → 전환 포인트 생김 → 효과음 1회 조회
        Assert.True(vm.AutoArrangeRhythm());
        Assert.True(vm.Project.TransitionSfx);
        Assert.True(vm.Project.BrandOutro);
        Assert.Equal(4, vm.WhipTransitionCount);
        Assert.Contains("휩 팬 전환 4곳", vm.Status);
        var rhythm = await vm.RenderAsync(Path.Combine(_dir, "vm2", "b_full.mp4"));
        Assert.True(rhythm!.Ok, rhythm.Message);
        Assert.Equal(1, sfxAsked);
        Assert.False(vm.StatusIsError);
        Assert.Equal(vm.ProgressTotal, vm.ProgressDone);

        vm.Project.TransitionSfx = false;                                                   // 효과음 OFF 면 조회 안 함
        Assert.True((await vm.RenderAsync(Path.Combine(_dir, "vm3", "c_full.mp4")))!.Ok);
        Assert.Equal(1, sfxAsked);

        // 저장 → 비우기 → 불러오기
        var saved = Path.Combine(_dir, "vm" + PhotoStoryComposer.ProjectExtension);
        Assert.True(vm.Save(saved));
        vm.Clear();
        Assert.Equal(0, vm.Count);
        var empty = await vm.RenderAsync(Path.Combine(_dir, "vm4", "d_full.mp4"));
        Assert.False(empty!.Ok);                                                            // 사진 없음 → 실행 안 함
        Assert.True(vm.Load(saved));
        Assert.Equal(19, vm.Count);
        Assert.False(vm.Load(Path.Combine(_dir, "missing.json")));
        Assert.Equal(19, vm.Count);                                                         // 실패 시 현재 구성 유지
        Assert.True(changed > 10);
    }

    // ───────────── 8. 메뉴 · 페이지 · DI 결선(소스 가드) ─────────────

    private static string Root
    {
        get
        {
            var d = new DirectoryInfo(AppContext.BaseDirectory);
            while (d is not null && !File.Exists(Path.Combine(d.FullName, "CLAUDE.md"))) d = d.Parent;
            Assert.True(d is not null, "레포 루트(CLAUDE.md)를 찾을 수 없습니다.");
            return d!.FullName;
        }
    }

    [Fact]
    public void SideMenu_ExposesPhotoStoryRoute_PageAndGuideExist_AndDiIsWiredOnDesktopAndMobile()
    {
        var layout = File.ReadAllText(Path.Combine(Root, "PromptFlowStudio", "Blazor", "MainLayout.razor"));
        var navStart = layout.IndexOf("<nav class=\"nav\"", StringComparison.Ordinal);
        var nav = layout[navStart..layout.IndexOf("</nav>", navStart, StringComparison.Ordinal)];
        var at = nav.IndexOf("data-nav-core=\"photo-story\"", StringComparison.Ordinal);
        Assert.True(at > 0 && at < nav.IndexOf("data-nav-dev-tools", StringComparison.Ordinal), "포토 스토리 메뉴가 핵심 그룹(개발자 도구 위)에 없음");
        var tag = nav[nav.LastIndexOf("<NavLink", at, StringComparison.Ordinal)..nav.IndexOf("</NavLink>", at, StringComparison.Ordinal)];
        Assert.Contains("href=\"photo-story\"", tag);
        Assert.Contains("📸", tag);
        Assert.Contains("포토 스토리", tag);
        Assert.Contains("ShowSideGuide(\"photo-story\"", nav);

        var page = File.ReadAllText(Path.Combine(Root, "PromptFlowStudio", "Blazor", "Pages", "PhotoStory.razor"));
        Assert.Contains("@page \"/photo-story\"", page);
        Assert.Contains("@inject PhotoStoryViewModel Vm", page);
        foreach (var marker in new[] { "data-pst-add", "data-pst-rhythm", "data-pst-save", "data-pst-load", "data-pst-render", "data-pst-reveal", "✨ 스토리 리듬 자동 배치", "💾 스토리 저장", "📂 불러오기", "📁 결과 폴더 열기" })
            Assert.Contains(marker, page);
        Assert.Contains("Vm.Changed += OnVmChanged", page);                                 // 구독/해제 쌍
        Assert.Contains("Vm.Changed -= OnVmChanged", page);
        Assert.Contains("InvokeAsync(StateHasChanged)", page);                              // 백그라운드 알림 마샬링
        Assert.Contains("@@media", page);
        Assert.True(File.Exists(Path.Combine(Root, "PromptFlowStudio", "ViewModels", "PhotoStoryViewModel.cs")));

        Assert.NotNull(new PromptFlowStudio.Services.Ui.SidebarGuideService().Get("photo-story"));

        var desktop = File.ReadAllText(Path.Combine(Root, "PromptFlowStudio", "MainForm.cs"));
        Assert.Contains("new PromptFlowStudio.Services.Render.PhotoStoryService()", desktop);
        Assert.Contains("new PromptFlowStudio.ViewModels.PhotoStoryViewModel(", desktop);
        var mobile = File.ReadAllText(Path.Combine(Root, "PromptFlowStudio.Mobile", "MauiProgram.cs"));
        Assert.Contains("new PromptFlowStudio.Services.Render.PhotoStoryService()", mobile);
    }
}

/// <summary>
/// 📸 포토 스토리 실제 ffmpeg 실측 — 합성 시간 벽시계 상한(120초) 단언 → SerialWallClock(docs/rules_testing.md).
/// 병렬 풀 경합에서만 상한을 넘는 간헐 실패 차단: 예산·단언 값은 그대로, 격리만.
/// </summary>
[Trait("Category", "FastUnit")]
[Collection("SerialWallClock")]
public sealed class PhotoStoryRealFfmpegTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pfs_photostory_real_" + Guid.NewGuid().ToString("N"));

    public PhotoStoryRealFfmpegTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    // ───────────── 9. 실제 ffmpeg 실측(없으면 생략) ─────────────

    private static string? Ffmpeg()
    {
        if (Environment.GetEnvironmentVariable("PFS_FFMPEG") is { Length: > 0 } env && File.Exists(env)) return env;
        return CliPathResolver.GetExecutablePath("ffmpeg", "ffmpeg.exe");
    }

    private static async Task<(int Code, string Out, string Err)> RunAsync(string exe, params string[] args)
    {
        var psi = new ProcessStartInfo(exe) { UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true, CreateNoWindow = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var o = p.StandardOutput.ReadToEndAsync();
        var e = p.StandardError.ReadToEndAsync();
        await p.WaitForExitAsync();
        return (p.ExitCode, await o, await e);
    }

    [Fact]
    [Trait("Speed", "Slow")]
    public async Task RealFfmpeg_PhotoStory_ProducesMovingStandardClipsAndFinishedStoryWithSubtitlesBgmAndWhipTransition()
    {
        var ff = Ffmpeg();
        if (ff is null) return;   // ffmpeg 미설치 환경은 생략(인자·흐름은 위 테스트가 잠근다)
        var probe = Path.Combine(Path.GetDirectoryName(ff)!, OperatingSystem.IsWindows() ? "ffprobe.exe" : "ffprobe");
        if (!File.Exists(probe)) return;

        // 가로·세로·정사각 사진 4장 + 5초 사인파 BGM
        var sizes = new[] { "1600x1200", "900x1600", "1000x1000", "2400x1350" };
        var project = new PhotoStoryProject { Title = "실측", BrandOutro = false, TransitionSfx = false };
        for (var i = 0; i < sizes.Length; i++)
        {
            var img = Path.Combine(_dir, "real" + i + (i % 2 == 0 ? ".jpg" : ".png"));
            var made = await RunAsync(ff, "-y", "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "testsrc2=s=" + sizes[i], "-frames:v", "1", img);
            Assert.True(made.Code == 0 && File.Exists(img), made.Err);
            project.Cards.Add(new PhotoStoryCard { ImagePath = img, DurationSec = 2.0 });
        }
        project.Cards[0].MotionKey = "overshoot";
        project.Cards[1].MotionKey = "orbit"; project.Cards[1].Caption = "두 번째 장면";
        project.Cards[2].MotionKey = "whip_pan";
        project.Cards[3].MotionKey = "zoom_out";
        var bgm = Path.Combine(_dir, "tone.wav");
        Assert.Equal(0, (await RunAsync(ff, "-y", "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "sine=frequency=330:duration=5", "-ac", "2", bgm)).Code);

        // ① 클립 1개 — 표준 규격 · 정확한 프레임 수 · 첫/끝 프레임이 다르다(실제로 움직임)
        var clip = Path.Combine(_dir, "one.mp4");
        var clipArgs = PhotoStoryComposer.BuildStillClipArgs(project.Cards[0].ImagePath, "zoom_in", 2.0, 1920, 1080, true, clip)!;
        var cr = await RunAsync(ff, clipArgs);
        Assert.True(cr.Code == 0, cr.Err);
        var info = await RunAsync(probe, "-v", "error", "-count_frames", "-select_streams", "v:0", "-show_entries", "stream=codec_name,pix_fmt,width,height,r_frame_rate,nb_read_frames,time_base", "-of", "default=nw=1", clip);
        foreach (var expect in new[] { "codec_name=h264", "pix_fmt=yuv420p", "width=1920", "height=1080", "r_frame_rate=24/1", "nb_read_frames=48", "time_base=1/24000" })
            Assert.Contains(expect, info.Out);
        var hashes = await RunAsync(ff, "-hide_banner", "-loglevel", "error", "-i", clip, "-vf", "select='eq(n,0)+eq(n,47)'", "-fps_mode", "passthrough", "-f", "framemd5", "-");
        var md5 = hashes.Out.Split('\n').Where(l => l.Length > 0 && l[0] != '#').Select(l => l.Trim().Split(',')[^1].Trim()).ToArray();
        Assert.Equal(2, md5.Length);
        Assert.NotEqual(md5[0], md5[1]);

        // ② 전체 합성 — 기본 실행기(ffprobe 실측 · 하이브리드 휩 팬 · 자막 번인 · BGM 덕킹/EQ/−14 LUFS)
        var outDir = Path.Combine(_dir, "realout");
        var output = Path.Combine(outDir, "real_full.mp4");
        var sw = Stopwatch.StartNew();
        var r = await new PhotoStoryService(() => ff, null, null).RenderAsync(project, output, new StitchBgm(bgm, 60), null);
        sw.Stop();
        Assert.True(r.Ok, r.Message);
        Assert.Contains("휩 팬 전환 1곳", r.Message);
        Assert.Contains("직통 복사 2컷", r.Message);                                        // 사진 클립이 표준 규격 → 재인코딩 없이 합본
        Assert.Contains("자막 번인", r.Message);
        Assert.Contains("BGM 믹싱", r.Message);
        Assert.Empty(Directory.GetDirectories(outDir));                                     // 작업/세션 폴더 정리
        Assert.DoesNotContain(Directory.GetFiles(outDir), f => f.EndsWith(".ts", StringComparison.OrdinalIgnoreCase) || f.Contains(".bgm.", StringComparison.Ordinal));

        var fin = await RunAsync(probe, "-v", "error", "-show_entries", "format=duration:stream=codec_type,codec_name,width,height,sample_rate", "-of", "default=nw=1", output);
        Assert.Contains("codec_name=h264", fin.Out);
        Assert.Contains("codec_name=aac", fin.Out);
        Assert.Contains("sample_rate=44100", fin.Out);                                      // loudnorm 내부 192kHz 가 출력으로 새지 않음
        Assert.Contains("width=1920", fin.Out);
        var durLine = fin.Out.Split('\n').First(l => l.StartsWith("duration=", StringComparison.Ordinal)).Trim();
        var dur = double.Parse(durLine["duration=".Length..], CultureInfo.InvariantCulture);
        Assert.InRange(dur, 8.0 - 0.30 - 0.25, 8.0 - 0.30 + 0.25);                          // 4 × 2.0초 − 휩 팬 겹침 0.30초

        // 통합 라우드니스 실측 — −14 LUFS 목표 근처(단일 패스 · 짧은 클립 오차 허용) · 트루 피크 −1 dBTP 이하
        var loud = await RunAsync(ff, "-hide_banner", "-nostats", "-i", output, "-af", "loudnorm=print_format=json", "-f", "null", "-");
        var json = loud.Err[loud.Err.LastIndexOf('{')..(loud.Err.LastIndexOf('}') + 1)];
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        var inputI = double.Parse(doc.RootElement.GetProperty("input_i").GetString()!, CultureInfo.InvariantCulture);
        var inputTp = double.Parse(doc.RootElement.GetProperty("input_tp").GetString()!, CultureInfo.InvariantCulture);
        Assert.InRange(inputI, -17.5, -11.5);
        Assert.True(inputTp <= -0.5, "트루 피크 " + inputTp.ToString(CultureInfo.InvariantCulture));
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(120), "합성 시간 " + sw.Elapsed);
    }
}
