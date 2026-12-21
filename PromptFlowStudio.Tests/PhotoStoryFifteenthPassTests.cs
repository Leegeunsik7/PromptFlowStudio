using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using PromptFlowStudio.Services.Export;
using PromptFlowStudio.Services.Render;
using PromptFlowStudio.Services.Storyboard;
using Xunit;

namespace PromptFlowStudio.Tests;

/// <summary>
/// 📸 포토 스토리 15차 — 🏁 아웃트로가 붙은 납품본의 이론 프레임(+36)과 납품 요약 회귀 가드.
/// 요약 순서(판정 → ♻ 캐시 적중/재렌더 비율 → 🎞 프레임 균일성 → 🧠 깊이 맵 사유) · 각 1회 · 프리뷰 분리(납품 게이트 없음)를
/// mp4 2컷 + 스틸 + 깊이 맵 + 아웃트로 조합에서 고정한다. 프레임 문구는 정보 — 납품 판정 규칙은 종전 그대로.
/// </summary>
public sealed class PhotoStoryFifteenthPassTests : IDisposable
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pfs_photostory_15th_" + Guid.NewGuid().ToString("N"));

    public PhotoStoryFifteenthPassTests() => Directory.CreateDirectory(_dir);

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
    private const string FrameWarnPrefix = "⚠ 프레임 ";
    private const string DepthNote = "ℹ 깊이 맵 → 타원 마스크 대체 1컷(헤더 검사 실패 1)";
    private const string OutroTag = "🏁 브랜드 아웃트로 1.5초";
    private const string OutroSkipped = "브랜드 아웃트로 생략(ffmpeg 합성 실패)";
    private const int OutroFrames = 36;

    private static PhotoStoryCard Card(double sec, string motion = "zoom_in") => new() { ImagePath = "c.jpg", DurationSec = sec, MotionKey = motion };

    private static PhotoStoryDeliveryReport Pass() => new(true, PhotoStoryDeliveryIssue.None, PhotoStoryDeliveryGate.Describe(PhotoStoryDeliveryIssue.None, true));

    // ───────────── 1. 🎞 아웃트로 이론 프레임(순수) ─────────────

    [Fact]
    public void ExpectedFrames_Outro_AddsExactly36_ForAnyNonEmptyComposition()
    {
        Assert.Equal(OutroFrames, MotionFilterCompiler.StillFrameCount(BrandOutro.DurationSec, MotionFilterCompiler.StandardFps));   // 1.5초 × 24
        var eight = new List<PhotoStoryCard>();
        for (var i = 0; i < 8; i++) eight.Add(Card(3.0, i == 4 ? CinematicMotionPresets.WhipPan.Key : "zoom_in"));
        Assert.Equal(569, PhotoStoryDeliveryGate.ExpectedFrames(eight, outroAppended: false));                 // 기본 본편 569 불변
        Assert.Equal(605, PhotoStoryDeliveryGate.ExpectedFrames(eight, outroAppended: true));
        var compositions = new List<List<PhotoStoryCard>>
        {
            eight,
            new() { Card(2.5) },
            new() { Card(3.0), Card(3.0, CinematicMotionPresets.WhipPan.Key), Card(3.0, CinematicMotionPresets.WhipPan.Key) },   // 연속 휩 팬
            new() { Card(double.NaN), Card(1000), Card(0.1) },                                                                      // ClampDuration 경계
        };
        foreach (var cards in compositions)
            Assert.Equal(PhotoStoryDeliveryGate.ExpectedFrames(cards, false) + OutroFrames, PhotoStoryDeliveryGate.ExpectedFrames(cards, true));
        Assert.Equal(0, PhotoStoryDeliveryGate.ExpectedFrames(new List<PhotoStoryCard>(), outroAppended: true));   // 빈 구성 = 0(아웃트로만으로 문구 만들지 않음)
    }

    [Fact]
    public void FrameNote_WithOutro_MatchMismatch_VerdictRulesUnchanged()
    {
        var probe = new PhotoStoryDeliveryProbe(1920, 1080, false, 25.2) { Frames = 605, PtsUniform = true };
        Assert.Equal("🎞 프레임 605/605 균일", PhotoStoryDeliveryGate.WithFrameNote(Pass(), probe, 605).FrameNoteKo);
        var lostOutro = PhotoStoryDeliveryGate.WithFrameNote(Pass(), probe with { Frames = 569 }, 605);      // 아웃트로 프레임 유실
        Assert.Equal("⚠ 프레임 569/605 불일치", lostOutro.FrameNoteKo);
        Assert.True(lostOutro.IsDeliverable);                                                                 // 정보 문구 — 판정은 길이 · 해상도 · 오디오 · 구성
        Assert.Equal(PhotoStoryDeliveryIssue.None, lostOutro.Issues);
        Assert.Equal("⚠ 프레임 605/569 불일치", PhotoStoryDeliveryGate.WithFrameNote(Pass(), probe, 569).FrameNoteKo);   // 아웃트로 미반영 이론값
        Assert.Equal("⚠ 프레임 605/605 · PTS 불균일", PhotoStoryDeliveryGate.WithFrameNote(Pass(), probe with { PtsUniform = false }, 605).FrameNoteKo);
    }

    [Fact]
    public void Evaluate_Outro_DurationIncludesOutroOnlyWhenAppended_FrameNoteNeverFlipsVerdict()
    {
        var expected = new PhotoStoryDeliveryExpectation(Bgm: false, Subtitles: false, Outro: true, TransitionSfx: false, ClipAudio: false, 1920, 1080, 23.7);
        var appended = new VideoStitchResult(true, false, "out.mp4", 8, "ok") { OutroAppended = true };
        var full = new PhotoStoryDeliveryProbe(1920, 1080, false, 23.7 + BrandOutro.DurationSec) { Frames = 605, PtsUniform = true };
        var ok = PhotoStoryDeliveryGate.Evaluate(expected, appended, full, probeAttempted: true);
        Assert.True(ok.IsDeliverable, ok.SummaryKo);
        Assert.Equal("🎞 프레임 605/605 균일", PhotoStoryDeliveryGate.WithFrameNote(ok, full, 605).FrameNoteKo);

        var missing = PhotoStoryDeliveryGate.Evaluate(expected, appended with { OutroAppended = false }, full with { DurationSec = 23.7, Frames = 569 }, true);
        Assert.Equal(PhotoStoryDeliveryIssue.OutroMissing, missing.Issues);                                   // 종전 규칙: 요청했는데 안 붙음 = 납품 불가
        var noted = PhotoStoryDeliveryGate.WithFrameNote(missing, full with { DurationSec = 23.7, Frames = 569 }, 569);
        Assert.Equal("🎞 프레임 569/569 균일", noted.FrameNoteKo);                                             // 이론값은 실제로 붙은 것 기준 → 균일해도
        Assert.False(noted.IsDeliverable);                                                                    // 판정은 그대로 불가
        Assert.StartsWith("⚠ 납품 전 확인 필요 — 브랜드 아웃트로 누락 · 🎞", noted.SummaryKo, StringComparison.Ordinal);

        var drift = PhotoStoryDeliveryGate.Evaluate(expected, appended, full with { DurationSec = 23.7, Frames = 569 }, true);   // 붙었다는데 파일은 본편 길이뿐
        Assert.Equal(PhotoStoryDeliveryIssue.DurationDrift, drift.Issues);                                    // 1.5초 차 > 허용 max(0.75, 3%) → 종전 길이 규칙이 판정
        var driftNoted = PhotoStoryDeliveryGate.WithFrameNote(drift, full with { DurationSec = 23.7, Frames = 569 }, 605);
        Assert.Equal("⚠ 프레임 569/605 불일치", driftNoted.FrameNoteKo);
        Assert.Equal(drift.Issues, driftNoted.Issues);                                                        // 프레임 문구는 결함을 더하지도 빼지도 않는다
        Assert.StartsWith(drift.SummaryKo + " · ⚠ 프레임 ", driftNoted.SummaryKo, StringComparison.Ordinal);
    }

    // ───────────── 2. 🛡 서비스 — mp4 2 + 스틸 3 + 깊이 맵 + 아웃트로 ─────────────

    private sealed class Rig
    {
        public required PhotoStoryService Svc { get; init; }
        public required PhotoStoryProject P { get; init; }
        public int Probes;
    }

    /// <param name="frames">완성 파일 프레임 수를 만드는 규칙(카드, 아웃트로 붙었는지 → 프레임). null = 이론값 그대로.</param>
    /// <param name="failOutro">아웃트로 합성 ffmpeg 실패(부분 구제 — 본편은 유지).</param>
    private Rig OutroRig(string tag, Func<IReadOnlyList<PhotoStoryCard>, bool, int>? frames = null, bool failOutro = false)
    {
        var p = new PhotoStoryProject
        {
            Title = "15차", BrandOutro = true, OutroCompany = "포토 스토리", OutroSlogan = "15차 아웃트로",
            TransitionSfx = false, AutoColorHarmonize = false, DualLayerParallax = true,
        };
        p.Cards.Add(new PhotoStoryCard { ImagePath = Text(tag + "0.jpg", tag + "-s0"), MotionKey = "parallax", DurationSec = 3.0 });
        p.Cards.Add(new PhotoStoryCard { ImagePath = Text(tag + "_a.mp4", tag + "-va"), DurationSec = 3.0 });
        p.Cards.Add(new PhotoStoryCard { ImagePath = Text(tag + "2.jpg", tag + "-s2"), MotionKey = "parallax", DurationSec = 3.0 });
        p.Cards.Add(new PhotoStoryCard { ImagePath = Text(tag + "_b.mp4", tag + "-vb"), DurationSec = 2.5 });
        p.Cards.Add(new PhotoStoryCard { ImagePath = Text(tag + "4.jpg", tag + "-s4"), MotionKey = CinematicMotionPresets.WhipPan.Key, DurationSec = 3.0 });
        Text(tag + "0.depth.png", "broken");                                                                  // 헤더 검사 실패 → 타원
        File.WriteAllBytes(Path.Combine(_dir, tag + "2.depth.png"), PhotoStoryEleventhPassTests.Png(112, 86));   // 정상 → 🧠 2.5D
        var stitchRunner = Recorder(failOutro ? a => a[^1].EndsWith(FFmpegVideoStitchService.OutroTempSuffix, StringComparison.OrdinalIgnoreCase) : null);
        Rig? rig = null;
        var svc = new PhotoStoryService(() => "ffmpeg", Recorder(), Stitcher(stitchRunner))
        {
            CutCacheDir = Path.Combine(_dir, tag + "_cache"),
            VideoSourceProber = (_, _, _) => Task.FromResult<StitchProbe?>(new StitchProbe(1280, 720, HasAudio: false, Fps: 24)),
            DeliveryProber = (_, _, _) =>
            {
                Interlocked.Increment(ref rig!.Probes);
                var appended = !failOutro;
                var n = frames is null ? PhotoStoryDeliveryGate.ExpectedFrames(p.Cards, appended) : frames(p.Cards, appended);
                return Task.FromResult<PhotoStoryDeliveryProbe?>(new PhotoStoryDeliveryProbe(1920, 1080, false, PhotoStoryComposer.EstimateSeconds(p.Cards, appended))
                {
                    Frames = n, PtsUniform = true,
                });
            },
        };
        rig = new Rig { Svc = svc, P = p };
        return rig;
    }

    /// <summary>요약 = 판정 → ♻ → 🎞(또는 ⚠ 프레임) → 🧠 · 각 1회 · 마스터 문구 끝에 요약 한 번 · 아웃트로 문구 1회.</summary>
    private static void AssertSummary(PhotoStoryResult r, string verdict, bool outroOk)
    {
        var d = r.Delivery!;
        Assert.Equal(verdict + " · " + d.CacheNoteKo + " · " + d.FrameNoteKo + " · " + d.DepthNoteKo, d.SummaryKo);
        Assert.StartsWith(CachePrefix, d.CacheNoteKo, StringComparison.Ordinal);
        Assert.Equal(DepthNote, d.DepthNoteKo);
        Assert.EndsWith(" · " + d.SummaryKo, r.Message, StringComparison.Ordinal);
        foreach (var piece in new[] { verdict, d.CacheNoteKo, d.FrameNoteKo, d.DepthNoteKo })
        {
            Assert.Equal(1, Occurrences(d.SummaryKo, piece));
            Assert.Equal(1, Occurrences(r.Message, piece));
        }
        Assert.Equal(1, Occurrences(r.Message, CachePrefix));
        Assert.Equal(1, Occurrences(r.Message, DepthNote));
        Assert.Equal(1, Occurrences(r.Message, FramePrefix) + Occurrences(r.Message, FrameWarnPrefix));
        Assert.Equal(outroOk ? 1 : 0, Occurrences(r.Message, OutroTag));
        Assert.Equal(outroOk ? 0 : 1, Occurrences(r.Message, OutroSkipped));
        // 순서: 판정 < ♻ < 🎞 < 🧠 (마스터 문구 안에서도)
        var at = new[] { verdict, d.CacheNoteKo, d.FrameNoteKo, d.DepthNoteKo }.Select(s => r.Message.LastIndexOf(s, StringComparison.Ordinal)).ToArray();
        for (var i = 1; i < at.Length; i++) Assert.True(at[i - 1] < at[i], "요약 순서 깨짐: " + r.Message);
    }

    private const string Verdict = "✅ 납품 검수 통과(요청 구성 · 완성 파일 실측 일치)";

    [Fact]
    public async Task Outro_MultiVideoStillDepth_Summary_EachOnce_FixedOrder_AcrossRerenderAndPreview()
    {
        var rig = OutroRig("ou");
        var p = rig.P;
        Assert.Equal(341, PhotoStoryDeliveryGate.ExpectedFrames(p.Cards, false));                          // 3+3+3+2.5+3초 = 348 − 휩 팬 7
        Assert.Equal(377, PhotoStoryDeliveryGate.ExpectedFrames(p.Cards, true));                           // + 아웃트로 36

        var r1 = await rig.Svc.RenderWithProfileAsync(p, Path.Combine(_dir, "ou1", "s.mp4"), null, null, PhotoStoryRenderProfile.Master);
        Assert.True(r1.Ok, r1.Message);
        Assert.Contains("🎬 AI 영상 2컷 + 스틸 3컷 하이브리드", r1.Message);
        Assert.Contains("🧠 깊이 맵 2.5D 1컷", r1.Message);
        Assert.True(r1.Delivery!.IsDeliverable, r1.Delivery.SummaryKo);
        Assert.Equal("♻ 캐시 적중 0/5컷 · 재렌더 5/5컷(적중률 0%)", r1.Delivery.CacheNoteKo);
        Assert.Equal("🎞 프레임 377/377 균일", r1.Delivery.FrameNoteKo);
        AssertSummary(r1, Verdict, outroOk: true);

        var r2 = await rig.Svc.RenderWithProfileAsync(p, Path.Combine(_dir, "ou2", "s.mp4"), null, null, PhotoStoryRenderProfile.Master);
        Assert.True(r2.Ok, r2.Message);
        Assert.Equal(5, ReusedCuts(r2));                                                                    // 아웃트로는 컷 캐시 키 밖
        Assert.Equal("♻ 캐시 적중 5/5컷 · 재렌더 0/5컷(적중률 100%)", r2.Delivery!.CacheNoteKo);
        Assert.Equal("🎞 프레임 377/377 균일", r2.Delivery.FrameNoteKo);
        AssertSummary(r2, Verdict, outroOk: true);
        Assert.Equal(2, rig.Probes);

        var preview = await rig.Svc.RenderWithProfileAsync(p, Path.Combine(_dir, "ou3", "s.mp4"), null, null, PhotoStoryRenderProfile.Preview);
        Assert.True(preview.Ok, preview.Message);
        Assert.Null(preview.Delivery);                                                                     // 프리뷰 = 납품 게이트 없음
        foreach (var prefix in new[] { CachePrefix, FramePrefix, FrameWarnPrefix, "납품 검수", "납품 전 확인" }) Assert.DoesNotContain(prefix, preview.Message);
        Assert.Equal(1, Occurrences(preview.Message, DepthNote));                                         // 깊이 맵 사유는 프리뷰에도 1회
        Assert.Equal(1, Occurrences(preview.Message, OutroTag));                                          // 아웃트로도 프리뷰에 그대로(구성 확인용)
        Assert.Equal(2, rig.Probes);                                                                        // 프리뷰는 실측하지 않음
    }

    [Fact]
    public async Task Outro_FramesMissingOutro_WarnsOnly_VerdictUnchanged()
    {
        var rig = OutroRig("om", frames: (cards, _) => PhotoStoryDeliveryGate.ExpectedFrames(cards, outroAppended: false));   // 아웃트로 프레임 유실
        var r = await rig.Svc.RenderWithProfileAsync(rig.P, Path.Combine(_dir, "om1", "s.mp4"), null, null, PhotoStoryRenderProfile.Master);
        Assert.True(r.Ok, r.Message);
        Assert.Equal("⚠ 프레임 341/377 불일치", r.Delivery!.FrameNoteKo);
        Assert.True(r.Delivery.IsDeliverable);                                                              // 길이 · 구성 규칙은 그대로 → 통과
        Assert.Equal(PhotoStoryDeliveryIssue.None, r.Delivery.Issues);
        AssertSummary(r, Verdict, outroOk: true);
        Assert.Equal(0, Occurrences(r.Message, FramePrefix));
    }

    [Fact]
    public async Task Outro_AppendFails_OutroMissingVerdict_FrameNoteAgainstActualComposition()
    {
        var rig = OutroRig("of", failOutro: true);
        var r = await rig.Svc.RenderWithProfileAsync(rig.P, Path.Combine(_dir, "of1", "s.mp4"), null, null, PhotoStoryRenderProfile.Master);
        Assert.True(r.Ok, r.Message);                                                                      // 부분 구제 — 본편은 살린다
        Assert.False(r.Delivery!.IsDeliverable);
        Assert.Equal(PhotoStoryDeliveryIssue.OutroMissing, r.Delivery.Issues);
        Assert.Equal("🎞 프레임 341/341 균일", r.Delivery.FrameNoteKo);                                     // 이론값 = 실제로 붙은 구성(아웃트로 없음)
        AssertSummary(r, "⚠ 납품 전 확인 필요 — 브랜드 아웃트로 누락", outroOk: false);
    }

    [Fact]
    public async Task Outro_OnlyStillsNoDepth_NoDepthNote_NoDuplicateSeparators()
    {
        var p = new PhotoStoryProject { Title = "15차 스틸", BrandOutro = true, TransitionSfx = false, AutoColorHarmonize = false };
        for (var i = 0; i < 3; i++) p.Cards.Add(new PhotoStoryCard { ImagePath = Text("st" + i.ToString(Inv) + ".jpg", "st" + i.ToString(Inv)), MotionKey = "zoom_in", DurationSec = 3.0 });
        var svc = new PhotoStoryService(() => "ffmpeg", Recorder(), Stitcher(Recorder()))
        {
            CutCacheDir = Path.Combine(_dir, "st_cache"),
            DeliveryProber = (_, _, _) => Task.FromResult<PhotoStoryDeliveryProbe?>(new PhotoStoryDeliveryProbe(1920, 1080, false, PhotoStoryComposer.EstimateSeconds(p.Cards, true))
            {
                Frames = PhotoStoryDeliveryGate.ExpectedFrames(p.Cards, true), PtsUniform = true,
            }),
        };
        var r = await svc.RenderWithProfileAsync(p, Path.Combine(_dir, "st1", "s.mp4"), null, null, PhotoStoryRenderProfile.Master);
        Assert.True(r.Ok, r.Message);
        var d = r.Delivery!;
        Assert.Equal("", d.DepthNoteKo);                                                                    // 깊이 맵 없음 = 사유 없음
        Assert.Equal("🎞 프레임 252/252 균일", d.FrameNoteKo);                                              // 3 × 72 + 36
        Assert.Equal(Verdict + " · " + d.CacheNoteKo + " · " + d.FrameNoteKo, d.SummaryKo);
        Assert.DoesNotContain(" ·  · ", r.Message, StringComparison.Ordinal);
        Assert.False(d.SummaryKo.EndsWith(" · ", StringComparison.Ordinal));
        Assert.Equal(1, Occurrences(r.Message, OutroTag));
    }
}
