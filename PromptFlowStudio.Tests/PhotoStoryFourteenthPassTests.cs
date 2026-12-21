using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using PromptFlowStudio.Services.AI;
using PromptFlowStudio.Services.Export;
using PromptFlowStudio.Services.Render;
using PromptFlowStudio.Services.Storyboard;
using Xunit;

namespace PromptFlowStudio.Tests;

/// <summary>
/// 📸 포토 스토리 14차 — ① ♻ 색조 의존 캐시 예측 경계(2컷 이상 변경 · 바뀐 컷 값이 기준을 움직이는 구성 = 보수 · 과대 예측 0, 색조 OFF = 정확 예측)
/// ② 🛡 납품 요약 = 판정 · ♻ 캐시 적중/재렌더 비율 · 🎞 프레임 균일성(569/569) · 🧠 깊이 맵 대체 사유가 다중 mp4 + 스틸 + 깊이 맵 조합에서 각 1회 · 고정 순서.
/// </summary>
public sealed class PhotoStoryFourteenthPassTests : IDisposable
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pfs_photostory_14th_" + Guid.NewGuid().ToString("N"));

    public PhotoStoryFourteenthPassTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    // ───────────── 공용 ─────────────

    private string Text(string name, string content = "x")
    {
        var p = Path.Combine(_dir, name);
        File.WriteAllText(p, content);
        return p;
    }

    private static FfmpegRunner Recorder(Func<string[], bool>? fail = null) => (_, args, _) =>
    {
        var a = args.ToArray();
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

    private static readonly Regex Reused = new(@"♻ 컷 캐시 (\d+)컷 재사용", RegexOptions.CultureInvariant);

    private static int ReusedCuts(PhotoStoryResult r)
        => Reused.Match(r.Message) is { Success: true } m ? int.Parse(m.Groups[1].Value, Inv) : 0;

    private static int Occurrences(string haystack, string needle)
    {
        var n = 0;
        for (var at = haystack.IndexOf(needle, StringComparison.Ordinal); at >= 0; at = haystack.IndexOf(needle, at + needle.Length, StringComparison.Ordinal)) n++;
        return n;
    }

    private const string CachePrefix = "♻ 캐시 적중 ";
    private const string FramePrefix = "🎞 프레임 ";
    private const string DepthPrefix = "ℹ 깊이 맵 → 타원 마스크 대체";

    // ───────────── 1. 🎞 이론 프레임 · PTS 파서(순수) ─────────────

    private static PhotoStoryCard Card(double sec, string motion = "zoom_in") => new() { ImagePath = "c.jpg", DurationSec = sec, MotionKey = motion };

    [Fact]
    public void ExpectedFrames_EightCutsOneWhip_Is569_AndBoundaries()
    {
        var cards = new List<PhotoStoryCard>();
        for (var i = 0; i < 8; i++) cards.Add(Card(3.0, i == 4 ? CinematicMotionPresets.WhipPan.Key : "zoom_in"));
        Assert.Equal(569, PhotoStoryDeliveryGate.ExpectedFrames(cards, outroAppended: false));                   // 8 × 72 − 7 = 실 ffmpeg 가드와 같은 값
        Assert.Equal(569 + 36, PhotoStoryDeliveryGate.ExpectedFrames(cards, outroAppended: true));               // 아웃트로 1.5초 = 36프레임
        cards[0].MotionKey = CinematicMotionPresets.WhipPan.Key;                                                  // 첫 컷 휩 팬 = 전환 아님(겹칠 앞 컷 없음)
        Assert.Equal(569, PhotoStoryDeliveryGate.ExpectedFrames(cards, false));
        cards[4].MotionKey = "zoom_out";
        Assert.Equal(576, PhotoStoryDeliveryGate.ExpectedFrames(cards, false));
        Assert.Equal(0, PhotoStoryDeliveryGate.ExpectedFrames(new List<PhotoStoryCard>(), true));                 // 빈 구성 = 0(문구 생략)
        var odd = new List<PhotoStoryCard> { Card(2.5), Card(double.NaN), Card(1000) };                          // 길이는 렌더와 같은 ClampDuration
        var want = 0;
        foreach (var c in odd) want += MotionFilterCompiler.StillFrameCount(PhotoStoryComposer.ClampDuration(c.DurationSec), 24);
        Assert.Equal(want, PhotoStoryDeliveryGate.ExpectedFrames(odd, false));
    }

    [Fact]
    public void ParsePacketPts_CountsDistinct_DetectsGapsAndReorder()
    {
        Assert.Equal((4, true), PhotoStoryDeliveryGate.ParsePacketPts("0\n1000\n2000\n3000\n"));
        Assert.Equal((4, true), PhotoStoryDeliveryGate.ParsePacketPts("0,\r\n2000,\r\n1000,\r\n3000,\r\nN/A\r\n\r\n"));   // B 프레임 재정렬 · CRLF · N/A
        Assert.Equal((4, false), PhotoStoryDeliveryGate.ParsePacketPts("0\n1000\n2000\n4000\n"));                         // 1프레임 구멍 = 불균일
        Assert.Equal((3, true), PhotoStoryDeliveryGate.ParsePacketPts("0\n1000\n1000\n2000\n"));                          // 중복 PTS = 한 프레임으로(겹침 검출은 개수 불일치가 맡는다)
        Assert.Equal((1, false), PhotoStoryDeliveryGate.ParsePacketPts("42\n"));
        Assert.Equal((0, false), PhotoStoryDeliveryGate.ParsePacketPts(""));
        Assert.Equal((0, false), PhotoStoryDeliveryGate.ParsePacketPts(null));
    }

    // ───────────── 2. 🛡 요약 구성(순수) — 판정 불변 · 각 1회 · 고정 순서 ─────────────

    private static PhotoStoryDeliveryReport Pass() => new(true, PhotoStoryDeliveryIssue.None, PhotoStoryDeliveryGate.Describe(PhotoStoryDeliveryIssue.None, true));

    [Fact]
    public void CacheNote_Format_Clamp_Disabled_Idempotent_NotMistakenForRenderTail()
    {
        var r = PhotoStoryDeliveryGate.WithCacheNote(Pass(), cacheEnabled: true, reusedCuts: 3, totalCuts: 5);
        Assert.Equal("♻ 캐시 적중 3/5컷 · 재렌더 2/5컷(적중률 60%)", r.CacheNoteKo);
        Assert.EndsWith(" · " + r.CacheNoteKo, r.SummaryKo, StringComparison.Ordinal);
        Assert.Same(r, PhotoStoryDeliveryGate.WithCacheNote(r, true, 5, 5));                                     // 두 번 불러도 1회
        Assert.False(Reused.IsMatch(r.SummaryKo));                                                                // 렌더 문구 파서(♻ 컷 캐시 N컷 재사용)와 겹치지 않음
        Assert.Equal("♻ 캐시 적중 0/8컷 · 재렌더 8/8컷(적중률 0%)", PhotoStoryDeliveryGate.WithCacheNote(Pass(), true, 0, 8).CacheNoteKo);
        Assert.Equal("♻ 캐시 적중 8/8컷 · 재렌더 0/8컷(적중률 100%)", PhotoStoryDeliveryGate.WithCacheNote(Pass(), true, 9, 8).CacheNoteKo);   // 과대 집계 = 전체로 자름
        Assert.Equal("♻ 캐시 적중 1/8컷 · 재렌더 7/8컷(적중률 13%)", PhotoStoryDeliveryGate.WithCacheNote(Pass(), true, 1, 8).CacheNoteKo);  // 12.5 → 13(반올림 고정)
        Assert.Equal("♻ 캐시 적중 0/3컷 · 재렌더 3/3컷(적중률 0%)", PhotoStoryDeliveryGate.WithCacheNote(Pass(), true, -2, 3).CacheNoteKo);
        var off = Pass();
        Assert.Same(off, PhotoStoryDeliveryGate.WithCacheNote(off, cacheEnabled: false, 3, 5));                  // 캐시 꺼짐 = 문구 없음
        Assert.Same(off, PhotoStoryDeliveryGate.WithCacheNote(off, true, 0, 0));
    }

    [Fact]
    public void FrameNote_Match_Mismatch_NonUniform_Unmeasured_NeverChangesVerdict()
    {
        var full = new PhotoStoryDeliveryProbe(1920, 1080, false, 23.7);
        var ok = PhotoStoryDeliveryGate.WithFrameNote(Pass(), full with { Frames = 569, PtsUniform = true }, 569);
        Assert.Equal("🎞 프레임 569/569 균일", ok.FrameNoteKo);
        Assert.Same(ok, PhotoStoryDeliveryGate.WithFrameNote(ok, full with { Frames = 1, PtsUniform = false }, 569));   // 1회만
        var lost = PhotoStoryDeliveryGate.WithFrameNote(Pass(), full with { Frames = 568, PtsUniform = true }, 569);
        Assert.Equal("⚠ 프레임 568/569 불일치", lost.FrameNoteKo);
        Assert.True(lost.IsDeliverable);                                                                          // 정보 — 판정은 종전 게이트 규칙(길이 · 해상도 · 오디오)만
        Assert.Equal("⚠ 프레임 569/569 · PTS 불균일", PhotoStoryDeliveryGate.WithFrameNote(Pass(), full with { Frames = 569 }, 569).FrameNoteKo);
        Assert.Equal("⚠ 프레임 570/569 불일치 · PTS 불균일", PhotoStoryDeliveryGate.WithFrameNote(Pass(), full with { Frames = 570 }, 569).FrameNoteKo);
        var p = Pass();
        Assert.Same(p, PhotoStoryDeliveryGate.WithFrameNote(p, full, 569));                                       // 프레임 미실측(0)
        Assert.Same(p, PhotoStoryDeliveryGate.WithFrameNote(p, null, 569));                                       // 실측 실패
        Assert.Same(p, PhotoStoryDeliveryGate.WithFrameNote(p, full with { Frames = 569, PtsUniform = true }, 0));   // 이론값 없음
    }

    [Fact]
    public void Summary_FixedOrder_EachNoteOnce_DefectsUntouched()
    {
        var expected = new PhotoStoryDeliveryExpectation(Bgm: true, Subtitles: false, Outro: false, TransitionSfx: false, ClipAudio: false, 1920, 1080, 23.7);
        var stitch = new VideoStitchResult(true, false, "out.mp4", 8, "ok");
        var probe = new PhotoStoryDeliveryProbe(1920, 1080, false, 23.7) { Frames = 569, PtsUniform = true };
        var bad = PhotoStoryDeliveryGate.Evaluate(expected, stitch, probe, probeAttempted: true);
        Assert.Equal(PhotoStoryDeliveryIssue.BgmMissing, bad.Issues);
        var depth = new DepthMaskDiagnostics();
        depth.Record(DepthMaskFallbackReason.HeaderRejected);
        var r = PhotoStoryDeliveryGate.WithDepthNote(PhotoStoryDeliveryGate.WithFrameNote(PhotoStoryDeliveryGate.WithCacheNote(bad, true, 2, 8), probe, 569), depth);
        Assert.Equal(bad.Issues, r.Issues);                                                                       // 문구가 판정을 바꾸지 않는다
        Assert.False(r.IsDeliverable);
        Assert.Equal(bad.SummaryKo + " · " + r.CacheNoteKo + " · " + r.FrameNoteKo + " · " + r.DepthNoteKo, r.SummaryKo);
        foreach (var prefix in new[] { CachePrefix, FramePrefix, DepthPrefix, "⚠ 납품 전 확인 필요" }) Assert.Equal(1, Occurrences(r.SummaryKo, prefix));
    }

    // ───────────── 3. 🛡 서비스 — 다중 mp4 + 스틸 + 깊이 맵 · 요약 누락/중복 없음 ─────────────

    private (PhotoStoryService Svc, PhotoStoryProject P, Func<int> ProbeCalls) HybridRig(string tag, int frameDelta = 0)
    {
        var p = new PhotoStoryProject { Title = "14차", BrandOutro = false, TransitionSfx = false, AutoColorHarmonize = false, DualLayerParallax = true };
        p.Cards.Add(new PhotoStoryCard { ImagePath = Text(tag + "0.jpg", tag + "-s0"), MotionKey = "parallax", DurationSec = 3.0 });
        p.Cards.Add(new PhotoStoryCard { ImagePath = Text(tag + "_a.mp4", tag + "-va"), DurationSec = 3.0 });
        p.Cards.Add(new PhotoStoryCard { ImagePath = Text(tag + "2.jpg", tag + "-s2"), MotionKey = "parallax", DurationSec = 3.0 });
        p.Cards.Add(new PhotoStoryCard { ImagePath = Text(tag + "_b.mp4", tag + "-vb"), DurationSec = 2.5 });
        p.Cards.Add(new PhotoStoryCard { ImagePath = Text(tag + "4.jpg", tag + "-s4"), MotionKey = CinematicMotionPresets.WhipPan.Key, DurationSec = 3.0 });
        Text(tag + "0.depth.png", "broken");                                             // 헤더 검사 실패 → 타원
        File.WriteAllBytes(Path.Combine(_dir, tag + "2.depth.png"), PhotoStoryEleventhPassTests.Png(112, 86));   // 정상 깊이 맵 → 🧠 2.5D
        var probes = 0;
        var svc = new PhotoStoryService(() => "ffmpeg", Recorder(), Stitcher(Recorder()))
        {
            CutCacheDir = Path.Combine(_dir, tag + "_cache"),
            VideoSourceProber = (_, _, _) => Task.FromResult<StitchProbe?>(new StitchProbe(1280, 720, HasAudio: false, Fps: 24)),
            DeliveryProber = (_, _, _) =>
            {
                Interlocked.Increment(ref probes);
                var frames = PhotoStoryDeliveryGate.ExpectedFrames(p.Cards, false) + frameDelta;
                return Task.FromResult<PhotoStoryDeliveryProbe?>(new PhotoStoryDeliveryProbe(1920, 1080, false, PhotoStoryComposer.EstimateSeconds(p.Cards, false))
                {
                    Frames = frames, PtsUniform = true,
                });
            },
        };
        return (svc, p, () => Volatile.Read(ref probes));
    }

    private static void AssertSummaryOnce(PhotoStoryResult r)
    {
        var d = r.Delivery!;
        Assert.Equal(d.SummaryKo, "✅ 납품 검수 통과(요청 구성 · 완성 파일 실측 일치) · " + d.CacheNoteKo + " · " + d.FrameNoteKo + " · " + d.DepthNoteKo);
        foreach (var prefix in new[] { CachePrefix, DepthPrefix, "✅ 납품 검수 통과" })
        {
            Assert.Equal(1, Occurrences(d.SummaryKo, prefix));
            Assert.Equal(1, Occurrences(r.Message, prefix));                                 // 마스터 문구에도 요약을 한 번만 붙임
        }
        Assert.Equal(1, Occurrences(r.Message, d.FrameNoteKo));
        Assert.EndsWith(" · " + d.SummaryKo, r.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Hybrid_MultiVideoStillDepth_Summary_CacheFrameDepth_EachOnce_AcrossRerenderAndPreview()
    {
        var (svc, p, probes) = HybridRig("hy");
        var expectedFrames = PhotoStoryDeliveryGate.ExpectedFrames(p.Cards, false);
        Assert.Equal(341, expectedFrames);                                                   // 3+3+3+2.5+3초 = 348프레임 − 휩 팬 7 = 341
        const string depthNote = "ℹ 깊이 맵 → 타원 마스크 대체 1컷(헤더 검사 실패 1)";

        var r1 = await svc.RenderWithProfileAsync(p, Path.Combine(_dir, "hy1", "s.mp4"), null, null, PhotoStoryRenderProfile.Master);
        Assert.True(r1.Ok, r1.Message);
        Assert.Contains("🎬 AI 영상 2컷 + 스틸 3컷 하이브리드", r1.Message);
        Assert.Contains("🧠 깊이 맵 2.5D 1컷", r1.Message);
        Assert.True(r1.Delivery!.IsDeliverable, r1.Delivery.SummaryKo);
        Assert.Equal("♻ 캐시 적중 0/5컷 · 재렌더 5/5컷(적중률 0%)", r1.Delivery.CacheNoteKo);
        Assert.Equal("🎞 프레임 341/341 균일", r1.Delivery.FrameNoteKo);
        Assert.Equal(depthNote, r1.Delivery.DepthNoteKo);
        AssertSummaryOnce(r1);

        var plan = await svc.PredictCutCacheAsync(p, PhotoStoryRenderProfile.Master);
        Assert.Equal(new PhotoStoryCachePlan(5, 5, 0, true, 0), plan);
        var r2 = await svc.RenderWithProfileAsync(p, Path.Combine(_dir, "hy2", "s.mp4"), null, null, PhotoStoryRenderProfile.Master);
        Assert.True(r2.Ok, r2.Message);
        Assert.Equal(plan.Hits, ReusedCuts(r2));                                             // 렌더 문구 파서와 요약 비율이 같은 값
        Assert.Equal("♻ 캐시 적중 5/5컷 · 재렌더 0/5컷(적중률 100%)", r2.Delivery!.CacheNoteKo);
        Assert.Equal("🎞 프레임 341/341 균일", r2.Delivery.FrameNoteKo);
        Assert.Equal(depthNote, r2.Delivery.DepthNoteKo);                                    // 캐시 적중 재렌더도 사유를 잃지 않는다
        AssertSummaryOnce(r2);

        p.Cards[3].DurationSec = 3.0;                                                       // mp4 1컷 길이 변경 → 그 컷만 재렌더 · 이론 프레임 갱신
        var r3 = await svc.RenderWithProfileAsync(p, Path.Combine(_dir, "hy3", "s.mp4"), null, null, PhotoStoryRenderProfile.Master);
        Assert.True(r3.Ok, r3.Message);
        Assert.Equal("♻ 캐시 적중 4/5컷 · 재렌더 1/5컷(적중률 80%)", r3.Delivery!.CacheNoteKo);
        Assert.Equal("🎞 프레임 353/353 균일", r3.Delivery.FrameNoteKo);
        AssertSummaryOnce(r3);
        Assert.Equal(3, probes());

        var preview = await svc.RenderWithProfileAsync(p, Path.Combine(_dir, "hy4", "s.mp4"), null, null, PhotoStoryRenderProfile.Preview);
        Assert.True(preview.Ok, preview.Message);
        Assert.Null(preview.Delivery);                                                       // 프리뷰 = 납품 게이트 없음 → 비율 · 프레임 문구도 없음
        Assert.DoesNotContain(CachePrefix, preview.Message);
        Assert.DoesNotContain(FramePrefix, preview.Message);
        Assert.Equal(1, Occurrences(preview.Message, DepthPrefix));
        Assert.Equal(3, probes());
    }

    [Fact]
    public async Task Hybrid_FrameMismatch_ShownAsWarning_VerdictUnchanged_NoCacheNoteWhenCacheOff()
    {
        var (svc, p, _) = HybridRig("fm", frameDelta: -1);
        var r = await svc.RenderWithProfileAsync(p, Path.Combine(_dir, "fm1", "s.mp4"), null, null, PhotoStoryRenderProfile.Master);
        Assert.True(r.Ok, r.Message);
        Assert.Equal("⚠ 프레임 340/341 불일치", r.Delivery!.FrameNoteKo);
        Assert.True(r.Delivery.IsDeliverable);                                               // 판정 규칙 불변(길이 오차 허용 안)
        Assert.Equal(1, Occurrences(r.Message, "⚠ 프레임 "));

        var off = new PhotoStoryService(() => "ffmpeg", Recorder(), Stitcher(Recorder()))
        {
            VideoSourceProber = (_, _, _) => Task.FromResult<StitchProbe?>(new StitchProbe(1280, 720, HasAudio: false, Fps: 24)),
        };
        var r2 = await off.RenderWithProfileAsync(p, Path.Combine(_dir, "fm2", "s.mp4"), null, null, PhotoStoryRenderProfile.Master);
        Assert.True(r2.Ok, r2.Message);
        Assert.Equal("", r2.Delivery!.CacheNoteKo);                                          // 캐시 꺼짐 = 비율 문구 없음
        Assert.Equal("", r2.Delivery.FrameNoteKo);                                           // 주입 실행기 · 실측기 없음 = 프레임 문구 없음(가짜 수치 금지)
        Assert.Equal(1, Occurrences(r2.Delivery.SummaryKo, DepthPrefix));
        Assert.DoesNotContain(CachePrefix, r2.Message);
    }

    // ───────────── 4. ♻ 색조 의존 예측 경계 — 과대 예측 0 ─────────────

    private static readonly Dictionary<string, SceneToneStats> Tones = new(StringComparer.Ordinal)
    {
        ["a"] = new(0.5, 0.2, 0.55, 0.5, 0.45, 0.3),
        ["dark"] = new(0.3, 0.2, 0.35, 0.3, 0.25, 0.3),
        ["bright"] = new(0.78, 0.25, 0.8, 0.78, 0.74, 0.28),
        ["flat"] = new(0.92, 0.005, 0.9, 0.95, 0.9, 0.01),                                    // 무채색 · 저대비(문턱 아래)
        ["mid"] = new(0.45, 0.15, 0.47, 0.45, 0.43, 0.2),
    };

    private static string ToneOf(string body) => body.Split('|')[0];

    private (PhotoStoryService Svc, PhotoStoryProject P) ToneRig(string tag, string[] tones, bool harmonize, bool withVideo)
    {
        var p = new PhotoStoryProject { Title = "14차 색조", BrandOutro = false, TransitionSfx = false, AutoColorHarmonize = harmonize };
        for (var i = 0; i < tones.Length; i++)
        {
            var video = withVideo && i == 1;
            var path = Text(tag + "_" + i.ToString(Inv) + (video ? ".mp4" : ".jpg"), tones[i] + "|" + tag + i.ToString(Inv));   // 내용 고유(분석 메모 공유 없음)
            p.Cards.Add(new PhotoStoryCard { ImagePath = path, MotionKey = video ? "" : (i % 2 == 0 ? "zoom_in" : "zoom_out"), DurationSec = 3.0 });
        }
        var svc = new PhotoStoryService(() => "ffmpeg", Recorder(), Stitcher(Recorder()))
        {
            CutCacheDir = Path.Combine(_dir, tag + "_cache"),
            VideoSourceProber = (_, _, _) => Task.FromResult<StitchProbe?>(new StitchProbe(1280, 720, HasAudio: false, Fps: 24)),
            ToneAnalyzer = (_, media, _, _) => Task.FromResult<SceneToneStats?>(Tones[ToneOf(File.ReadAllText(media))]),
        };
        return (svc, p);
    }

    private static void Change(PhotoStoryCard card, string tone, string salt, int minutes)
    {
        File.WriteAllText(card.ImagePath, tone + "|" + salt);
        File.SetLastWriteTimeUtc(card.ImagePath, DateTime.UtcNow.AddMinutes(minutes));
    }

    [Theory]
    [InlineData(new[] { "a", "dark", "a", "dark" }, 1, "bright")]     // 알려진 톤이 갈라진 구성 · 바뀐 컷 = 기준을 움직이는 값
    [InlineData(new[] { "a", "dark", "a", "dark" }, 0, "flat")]       // 무채색 · 저대비로 바뀜(대비 · 채도 문턱 교차)
    [InlineData(new[] { "a", "bright" }, 0, "dark")]                  // 알려진 1컷 = 기준 생성 여부가 미지 값에 달림
    [InlineData(new[] { "a", "a", "a", "dark", "bright" }, 4, "a")]   // 바뀐 값이 다수 톤과 같아도(내용만 다름) 예측은 확정 컷만
    public async Task OneChanged_ReferenceDependsOnUnknown_PredictionNeverAboveActual(string[] tones, int changed, string newTone)
    {
        var tag = "oc" + string.Join("", tones.Select(t => t[0])) + changed.ToString(Inv) + newTone[0];
        var (svc, p) = ToneRig(tag, tones, harmonize: true, withVideo: tones.Length >= 4);
        Assert.True((await svc.RenderWithProfileAsync(p, Path.Combine(_dir, tag + "1", "s.mp4"), null, null, PhotoStoryRenderProfile.Master)).Ok);
        Change(p.Cards[changed], newTone, tag + "chg", 3);
        var plan = await svc.PredictCutCacheAsync(p, PhotoStoryRenderProfile.Master);
        Assert.Equal(p.Cards.Count, plan.Total);
        Assert.Equal(plan.Total, plan.Hits + plan.Misses);
        Assert.True(plan.Hits <= plan.Total - 1, "바뀐 컷은 적중으로 셀 수 없다");
        var r = await svc.RenderWithProfileAsync(p, Path.Combine(_dir, tag + "2", "s.mp4"), null, null, PhotoStoryRenderProfile.Master);
        Assert.True(r.Ok, r.Message);
        Assert.True(plan.Hits <= ReusedCuts(r), "과대 예측: 예측 " + plan.Hits.ToString(Inv) + " > 실제 " + ReusedCuts(r).ToString(Inv));
        Assert.Equal("♻ 캐시 적중 " + ReusedCuts(r).ToString(Inv) + "/" + p.Cards.Count.ToString(Inv) + "컷", r.Delivery!.CacheNoteKo[..r.Delivery.CacheNoteKo.IndexOf(" · ", StringComparison.Ordinal)]);
    }

    [Fact]
    public async Task TwoOrMoreChanged_ToneOn_ZeroPrediction_ToneOff_ExactPrediction()
    {
        // 색조 ON · 2컷 변경 = 보수 0(실제는 기준이 안 움직여 재사용 발생 → 과소 예측만)
        var (on, p) = ToneRig("two_on", new[] { "a", "a", "a", "a", "dark" }, harmonize: true, withVideo: true);
        Assert.True((await on.RenderWithProfileAsync(p, Path.Combine(_dir, "two_on1", "s.mp4"), null, null, PhotoStoryRenderProfile.Master)).Ok);
        Change(p.Cards[1], "a", "v-chg", 2);                                                // 🎬 mp4 + 스틸 동시 변경
        Change(p.Cards[2], "a", "s-chg", 2);
        var plan = await on.PredictCutCacheAsync(p, PhotoStoryRenderProfile.Master);
        Assert.Equal(new PhotoStoryCachePlan(5, 0, 5, true, 0), plan);
        var r = await on.RenderWithProfileAsync(p, Path.Combine(_dir, "two_on2", "s.mp4"), null, null, PhotoStoryRenderProfile.Master);
        Assert.True(r.Ok, r.Message);
        Assert.Equal(3, ReusedCuts(r));                                                     // 0 ≤ 3

        // 2컷 변경 · 바뀐 값이 기준을 실제로 움직임 = 실제 재사용도 줄어든다 — 예측은 여전히 0(그 이하로는 못 내려감 · 위로도 안 감)
        var (mv, q) = ToneRig("two_mv", new[] { "a", "a", "dark", "bright" }, harmonize: true, withVideo: false);
        Assert.True((await mv.RenderWithProfileAsync(q, Path.Combine(_dir, "two_mv1", "s.mp4"), null, null, PhotoStoryRenderProfile.Master)).Ok);
        Change(q.Cards[0], "bright", "m0", 2);
        Change(q.Cards[1], "bright", "m1", 2);
        Assert.Equal(0, (await mv.PredictCutCacheAsync(q, PhotoStoryRenderProfile.Master)).Hits);
        var rm = await mv.RenderWithProfileAsync(q, Path.Combine(_dir, "two_mv2", "s.mp4"), null, null, PhotoStoryRenderProfile.Master);
        Assert.True(rm.Ok, rm.Message);
        Assert.True(ReusedCuts(rm) < 2, "기준 이동 구성에서 나머지 컷 보정이 바뀌지 않았음 — 시험 전제 붕괴: " + rm.Message);

        // 색조 OFF = 색조 의존 없음 → 2컷 변경도 정확 예측(보수 규칙은 색조가 켜졌을 때만)
        var (off, o) = ToneRig("two_off", new[] { "a", "a", "a", "a", "dark" }, harmonize: false, withVideo: true);
        Assert.True((await off.RenderWithProfileAsync(o, Path.Combine(_dir, "two_off1", "s.mp4"), null, null, PhotoStoryRenderProfile.Master)).Ok);
        Change(o.Cards[1], "a", "v-chg", 2);
        Change(o.Cards[2], "a", "s-chg", 2);
        var exact = await off.PredictCutCacheAsync(o, PhotoStoryRenderProfile.Master);
        Assert.Equal(new PhotoStoryCachePlan(5, 3, 2, true, 0), exact);
        var ro = await off.RenderWithProfileAsync(o, Path.Combine(_dir, "two_off2", "s.mp4"), null, null, PhotoStoryRenderProfile.Master);
        Assert.True(ro.Ok, ro.Message);
        Assert.Equal(exact.Hits, ReusedCuts(ro));
    }

    [Fact]
    public async Task Randomized_ChangedCuts_PredictionNeverAboveActual_BothBranchesExercised()
    {
        var rng = new Random(1414);
        var names = Tones.Keys.ToArray();
        int oneWithHits = 0, underPredicted = 0, twoOrMore = 0;
        for (var trial = 0; trial < 24; trial++)
        {
            var n = 3 + rng.Next(4);
            var tones = new string[n];
            for (var i = 0; i < n; i++) tones[i] = names[rng.Next(names.Length)];
            var tag = "rz" + trial.ToString(Inv);
            var (svc, p) = ToneRig(tag, tones, harmonize: true, withVideo: rng.Next(2) == 0);
            Assert.True((await svc.RenderWithProfileAsync(p, Path.Combine(_dir, tag + "a", "s.mp4"), null, null, PhotoStoryRenderProfile.Master)).Ok);
            var k = 1 + rng.Next(Math.Min(3, n - 1));                                         // 1 ~ 3컷 변경
            var picked = Enumerable.Range(0, n).OrderBy(_ => rng.Next()).Take(k).ToArray();
            foreach (var i in picked) Change(p.Cards[i], names[rng.Next(names.Length)], tag + "c" + i.ToString(Inv), 2 + trial);
            var plan = await svc.PredictCutCacheAsync(p, PhotoStoryRenderProfile.Master);
            var r = await svc.RenderWithProfileAsync(p, Path.Combine(_dir, tag + "b", "s.mp4"), null, null, PhotoStoryRenderProfile.Master);
            Assert.True(r.Ok, r.Message);
            var actual = ReusedCuts(r);
            Assert.True(plan.Hits <= actual, "trial " + trial.ToString(Inv) + " 과대 예측 " + plan.Hits.ToString(Inv) + " > " + actual.ToString(Inv));
            Assert.True(plan.Hits <= n - k, "바뀐 컷을 적중으로 셈");
            if (k >= 2) { twoOrMore++; Assert.Equal(0, plan.Hits); }
            else if (plan.Hits > 0) oneWithHits++;
            if (plan.Hits < actual) underPredicted++;
        }
        Assert.True(twoOrMore > 0 && oneWithHits > 0 && underPredicted > 0,
            "경계 경로가 실행되지 않음 — 2컷+ " + twoOrMore.ToString(Inv) + " · 1컷 적중 " + oneWithHits.ToString(Inv) + " · 과소 " + underPredicted.ToString(Inv));
    }
}
