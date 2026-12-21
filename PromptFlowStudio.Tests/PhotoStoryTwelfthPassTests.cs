using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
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
/// 📸 포토 스토리 12차 — 🧠 깊이 맵 타원 대체 사유(헤더 검사 실패 · 실패 기억 · 컷 렌더 실패) · 📐 비율 보정의 진단/납품 요약 노출,
/// ♻ 캐시 예측 표시 상태(대기 · 계산 중 · 확정), 하이브리드(mp4 + 스틸) · 깊이 맵 경로의 무효화 경계(동일 소스 재저장 · 사이드카 삭제 · 컷 길이 변경 · 앱 재시작)에서
/// 예측 적중 수 = 실제 재사용 컷 수.
/// </summary>
public sealed class PhotoStoryTwelfthPassTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pfs_photostory_12th_" + Guid.NewGuid().ToString("N"));

    public PhotoStoryTwelfthPassTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    // ───────────── 공용 ─────────────

    /// <summary>최소 JPEG 헤더(SOI · APP0 · SOF0) — 원본 사진 크기 판독용.</summary>
    private static byte[] Jpeg(int w, int h, int components = 3)
    {
        var b = new List<byte> { 0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10 };
        b.AddRange(new byte[14]);
        b.AddRange(new byte[] { 0xFF, 0xC0 });
        var len = 8 + 3 * components;
        b.Add((byte)(len >> 8)); b.Add((byte)len);
        b.Add(8);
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

    /// <summary>같은 바이트로 다시 저장(수정 시각만 앞으로).</summary>
    private static void Resave(string path, int minutes)
    {
        var bytes = File.ReadAllBytes(path);
        File.WriteAllBytes(path, bytes);
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(minutes));
    }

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

    private static readonly Regex Reused = new(@"♻ 컷 캐시 (\d+)컷 재사용", RegexOptions.CultureInvariant);

    /// <summary>렌더 결과 문구의 컷 캐시 재사용 수(문구 없음 = 0).</summary>
    private static int ReusedCuts(PhotoStoryResult r)
        => Reused.Match(r.Message) is { Success: true } m ? int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) : 0;

    private static PhotoStoryProject Project() => new() { Title = "12차", BrandOutro = false, TransitionSfx = false, AutoColorHarmonize = false, DualLayerParallax = true };

    // ───────────── 1. 🧠 진단 집계 · 납품 요약(순수) ─────────────

    [Fact]
    public void Diagnostics_Summary_ListsOnlyPresentReasons_AndAspectSeparately()
    {
        var d = new DepthMaskDiagnostics();
        Assert.Equal("", d.SummaryKo);
        d.Record(DepthMaskFallbackReason.HeaderRejected);
        d.Record(DepthMaskFallbackReason.CutRenderFailed);
        d.Record(DepthMaskFallbackReason.CutRenderFailed);
        Assert.Equal(3, d.EllipseFallbacks);
        Assert.Equal("ℹ 깊이 맵 → 타원 마스크 대체 3컷(헤더 검사 실패 1 · 컷 렌더 실패 2)", d.SummaryKo);
        d.RecordAspectNormalized();
        d.RecordAspectNormalized();
        d.RetractAspectNormalized();
        Assert.Equal("ℹ 깊이 맵 → 타원 마스크 대체 3컷(헤더 검사 실패 1 · 컷 렌더 실패 2) · 📐 깊이 맵 비율 보정 1컷", d.SummaryKo);

        var onlyAspect = new DepthMaskDiagnostics();
        onlyAspect.RecordAspectNormalized();
        Assert.Equal("📐 깊이 맵 비율 보정 1컷", onlyAspect.SummaryKo);
        var known = new DepthMaskDiagnostics();
        known.Record(DepthMaskFallbackReason.KnownBadContent);
        Assert.Equal("ℹ 깊이 맵 → 타원 마스크 대체 1컷(실패 기억 1)", known.SummaryKo);
    }

    [Fact]
    public void DeliveryGate_WithDepthNote_AppendsReason_IssuesAndVerdictUnchanged()
    {
        var pass = new PhotoStoryDeliveryReport(true, PhotoStoryDeliveryIssue.None, PhotoStoryDeliveryGate.Describe(PhotoStoryDeliveryIssue.None, true));
        Assert.Same(pass, PhotoStoryDeliveryGate.WithDepthNote(pass, null));
        Assert.Same(pass, PhotoStoryDeliveryGate.WithDepthNote(pass, new DepthMaskDiagnostics()));
        var d = new DepthMaskDiagnostics();
        d.Record(DepthMaskFallbackReason.HeaderRejected);
        var noted = PhotoStoryDeliveryGate.WithDepthNote(pass, d);
        Assert.True(noted.IsDeliverable);                                   // 타원 대체 컷도 정상 영상 — 납품 판정 불변
        Assert.Equal(d.SummaryKo, noted.DepthNoteKo);
        Assert.Equal(pass.SummaryKo + " · " + d.SummaryKo, noted.SummaryKo);

        var bad = new PhotoStoryDeliveryReport(true, PhotoStoryDeliveryIssue.SubtitlesMissing, PhotoStoryDeliveryGate.Describe(PhotoStoryDeliveryIssue.SubtitlesMissing, true));
        var badNoted = PhotoStoryDeliveryGate.WithDepthNote(bad, d);
        Assert.False(badNoted.IsDeliverable);
        Assert.Equal(PhotoStoryDeliveryIssue.SubtitlesMissing, badNoted.Issues);
        Assert.StartsWith("⚠ 납품 전 확인 필요 — 자막 번인 누락", badNoted.SummaryKo);
    }

    // ───────────── 2. 🧠 렌더 경로 사유 기록(주입 실행기) ─────────────

    [Fact]
    public async Task Render_HeaderRejectedAndCutFailed_ReasonsInDeliveryNote_ThenKnownBadOnRerender()
    {
        var p = Project();
        p.Cards.Add(new PhotoStoryCard { ImagePath = Text("r0.jpg"), MotionKey = "parallax" });
        p.Cards.Add(new PhotoStoryCard { ImagePath = Text("r1.jpg"), MotionKey = "zoom_in" });
        p.Cards.Add(new PhotoStoryCard { ImagePath = Text("r2.jpg"), MotionKey = "parallax" });
        Text("r0.depth.png", "not a png");                                    // 헤더 검사 실패
        Write("r2.depth.png", PhotoStoryEleventhPassTests.Png(86, 66));       // 헤더 정상 · ffmpeg 실패(주입) — 내용 고유(실패 기억은 프로세스 전역)
        var calls = new List<string[]>();
        var runner = Recorder(calls, a => IsClip(a) && Graph(a).Contains("movie="));
        var r = await new PhotoStoryService(() => "ffmpeg", runner, Stitcher(runner))
            .RenderWithProfileAsync(p, Path.Combine(_dir, "r", "s.mp4"), null, null, PhotoStoryRenderProfile.Master);
        Assert.True(r.Ok, r.Message);
        Assert.NotNull(r.Delivery);
        Assert.Equal("ℹ 깊이 맵 → 타원 마스크 대체 2컷(헤더 검사 실패 1 · 컷 렌더 실패 1)", r.Delivery!.DepthNoteKo);
        Assert.Contains(r.Delivery.DepthNoteKo, r.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("🧠", r.Message);                              // 실제로 실린 깊이 마스크 0컷(11차 규칙 유지)

        // 같은 내용 재렌더 = 실패 기억으로 곧바로 타원(ffmpeg 깊이 시도 없음) — 사유가 '실패 기억' 으로 바뀐다
        calls.Clear();
        var r2 = await new PhotoStoryService(() => "ffmpeg", runner, Stitcher(runner))
            .RenderWithProfileAsync(p, Path.Combine(_dir, "r2", "s.mp4"), null, null, PhotoStoryRenderProfile.Master);
        Assert.True(r2.Ok, r2.Message);
        Assert.DoesNotContain(calls.Where(IsClip), a => Graph(a).Contains("movie="));
        Assert.Equal("ℹ 깊이 맵 → 타원 마스크 대체 2컷(헤더 검사 실패 1 · 실패 기억 1)", r2.Delivery!.DepthNoteKo);
    }

    [Fact]
    public async Task Render_AspectNormalizedDepth_IsReported_AndRetractedWhenThatCutFallsBack()
    {
        var p = Project();
        p.Cards.Add(new PhotoStoryCard { ImagePath = Write("n0.jpg", Jpeg(400, 300)), MotionKey = "parallax" });   // 4:3 원본
        p.Cards.Add(new PhotoStoryCard { ImagePath = Text("n1.jpg"), MotionKey = "zoom_in" });
        Write("n0.depth.png", PhotoStoryEleventhPassTests.Png(88, 88));                                          // 1:1 깊이 맵 → 비율 보정
        var calls = new List<string[]>();
        var ok = await new PhotoStoryService(() => "ffmpeg", Recorder(calls), Stitcher(Recorder(calls)))
            .RenderWithProfileAsync(p, Path.Combine(_dir, "n", "s.mp4"), null, null, PhotoStoryRenderProfile.Master);
        Assert.True(ok.Ok, ok.Message);
        Assert.Contains("🧠 깊이 맵 2.5D 1컷", ok.Message);
        Assert.Equal("📐 깊이 맵 비율 보정 1컷", ok.Delivery!.DepthNoteKo);
        Assert.Contains(calls.Where(IsClip), a => Graph(a).Contains("movie=") && Graph(a).Contains("scale=88:66:flags=bilinear"));

        // 같은 사진 · 다른 내용(고유)의 보정 대상 깊이 맵이 ffmpeg 에서 실패 → 보정 집계에서 빠지고 '컷 렌더 실패' 로 남는다
        Write("n0.depth.png", PhotoStoryEleventhPassTests.Png(90, 90));
        File.SetLastWriteTimeUtc(Path.Combine(_dir, "n0.depth.png"), DateTime.UtcNow.AddMinutes(2));
        var failing = Recorder(new List<string[]>(), a => IsClip(a) && Graph(a).Contains("movie="));
        var fb = await new PhotoStoryService(() => "ffmpeg", failing, Stitcher(failing))
            .RenderWithProfileAsync(p, Path.Combine(_dir, "n2", "s.mp4"), null, null, PhotoStoryRenderProfile.Master);
        Assert.True(fb.Ok, fb.Message);
        Assert.Equal("ℹ 깊이 맵 → 타원 마스크 대체 1컷(컷 렌더 실패 1)", fb.Delivery!.DepthNoteKo);
    }

    [Fact]
    public async Task FastPreview_CarriesDepthNoteInMessage()
    {
        var p = Project();
        p.Cards.Add(new PhotoStoryCard { ImagePath = Text("q0.jpg"), MotionKey = "parallax" });
        p.Cards.Add(new PhotoStoryCard { ImagePath = Text("q1.jpg"), MotionKey = "zoom_in" });
        Text("q0.depth.png", "broken");
        var calls = new List<string[]>();
        var r = await new PhotoStoryService(() => "ffmpeg", Recorder(calls), Stitcher(Recorder(calls)))
            .RenderWithProfileAsync(p, Path.Combine(_dir, "q", "s.mp4"), null, null, PhotoStoryRenderProfile.Preview);
        Assert.True(r.Ok, r.Message);
        Assert.Null(r.Delivery);
        Assert.EndsWith(" · ℹ 깊이 맵 → 타원 마스크 대체 1컷(헤더 검사 실패 1)", r.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Predict_DoesNotRecordOrLog_OnlyRenderCollectsReasons()
    {
        // 예측은 판정만 렌더와 같게 — 결과 구조상 사유가 렌더 결과에만 실린다(예측 반환값에는 사유 필드 없음) · 예측 후 렌더 사유 수는 1회분
        var p = Project();
        p.Cards.Add(new PhotoStoryCard { ImagePath = Text("z0.jpg"), MotionKey = "parallax" });
        p.Cards.Add(new PhotoStoryCard { ImagePath = Text("z1.jpg"), MotionKey = "zoom_in" });
        Text("z0.depth.png", "broken");
        var svc = new PhotoStoryService(() => "ffmpeg", Recorder(new List<string[]>()), Stitcher(Recorder(new List<string[]>()))) { CutCacheDir = Path.Combine(_dir, "zc") };
        for (var i = 0; i < 3; i++) Assert.Equal(0, (await svc.PredictCutCacheAsync(p, PhotoStoryRenderProfile.Master)).Hits);
        var r = await svc.RenderWithProfileAsync(p, Path.Combine(_dir, "z", "s.mp4"), null, null, PhotoStoryRenderProfile.Master);
        Assert.Equal("ℹ 깊이 맵 → 타원 마스크 대체 1컷(헤더 검사 실패 1)", r.Delivery!.DepthNoteKo);
    }

    // ───────────── 3. ♻ 무효화 경계 — 예측 = 실제 ─────────────

    /// <summary>예측 적중 수와 곧이은 실제 렌더의 재사용 컷 수가 같은지(그리고 기대값인지).</summary>
    private async Task<PhotoStoryResult> AssertPredictedEqualsActual(PhotoStoryService svc, PhotoStoryProject p, string tag, int expectedHits)
    {
        var plan = await svc.PredictCutCacheAsync(p, PhotoStoryRenderProfile.Master);
        Assert.Equal(0, plan.Unknown);
        Assert.Equal(expectedHits, plan.Hits);
        var r = await svc.RenderWithProfileAsync(p, Path.Combine(_dir, tag, "s.mp4"), null, null, PhotoStoryRenderProfile.Master);
        Assert.True(r.Ok, r.Message);
        Assert.Equal(plan.Hits, ReusedCuts(r));
        Assert.Equal(plan.Total, (await svc.PredictCutCacheAsync(p, PhotoStoryRenderProfile.Master)).Hits);   // 렌더 직후 = 전부 적중
        return r;
    }

    private (PhotoStoryService Svc, PhotoStoryProject P, string Depth, Func<int> ToneRuns) HybridRig(string tag)
    {
        var p = Project();
        p.AutoColorHarmonize = true;                                           // 🎨 전체 컷 기준 색조 — 한 컷의 분석 누락이 전 컷 예측을 흔드는 경로
        p.Cards.Add(new PhotoStoryCard { ImagePath = Text(tag + "0.jpg"), MotionKey = "parallax" });
        p.Cards.Add(new PhotoStoryCard { ImagePath = Text(tag + "_clip.mp4", "video-" + tag), DurationSec = 3.0 });
        p.Cards.Add(new PhotoStoryCard { ImagePath = Text(tag + "2.jpg"), MotionKey = "zoom_in" });
        p.Cards.Add(new PhotoStoryCard { ImagePath = Text(tag + "3.jpg"), MotionKey = "zoom_out" });
        var depth = Write(tag + "0.depth.png", PhotoStoryEleventhPassTests.Png(64, 48));
        var toneRuns = 0;
        var calls = new List<string[]>();
        var svc = new PhotoStoryService(() => "ffmpeg", Recorder(calls), Stitcher(Recorder(calls)))
        {
            CutCacheDir = Path.Combine(_dir, tag + "_cache"),
            VideoSourceProber = (_, _, _) => Task.FromResult<StitchProbe?>(new StitchProbe(768, 432, HasAudio: false, Fps: 24)),
            ToneAnalyzer = (_, media, _, _) =>
            {
                Interlocked.Increment(ref toneRuns);
                var k = Path.GetFileName(media).Length % 3;                   // 컷마다 다른 통계(색조 보정값이 실제로 컷별로 갈린다)
                return Task.FromResult<SceneToneStats?>(new SceneToneStats(0.45 + 0.05 * k, 0.2, 0.5, 0.5, 0.5, 0.3));
            },
        };
        return (svc, p, depth, () => Volatile.Read(ref toneRuns));
    }

    [Fact]
    public async Task Hybrid_SameContentResave_OfDepthSidecarSourceStillAndVideo_PredictionEqualsActual()
    {
        var (svc, p, depth, toneRuns) = HybridRig("rs");
        var first = await AssertPredictedEqualsActual(svc, p, "rs1", 0);
        Assert.Contains("🧠 깊이 맵 2.5D 1컷", first.Message);
        Assert.Contains("🎬 AI 영상 1컷 + 스틸 3컷 하이브리드", first.Message);
        var analyzed = toneRuns();

        Resave(depth, 3);                                                      // 깊이 맵 같은 바이트 재저장 = 내용 해시 같음 → 전부 적중
        await AssertPredictedEqualsActual(svc, p, "rs2", 4);

        Resave(p.Cards[2].ImagePath, 4);                                       // 스틸 같은 바이트 재저장 = 그 컷만 재렌더 · 색조는 재저장 별칭으로 재사용
        await AssertPredictedEqualsActual(svc, p, "rs3", 3);
        Assert.Equal(analyzed, toneRuns());                                    // 색조 분석 ffmpeg 재실행 없음

        Resave(p.Cards[1].ImagePath, 5);                                       // 🎬 mp4 같은 바이트 재저장 = 영상 컷만 재렌더
        await AssertPredictedEqualsActual(svc, p, "rs4", 3);
        Assert.Equal(analyzed, toneRuns());

        Resave(p.Cards[0].ImagePath, 6);                                       // 깊이 맵 컷의 원본 재저장 = 그 컷만(깊이 맵 내용 해시는 그대로)
        await AssertPredictedEqualsActual(svc, p, "rs5", 3);
    }

    [Fact]
    public async Task Hybrid_ContentChangeOfStill_RetonesEveryCut_PredictionStillEqualsActual()
    {
        var (svc, p, _, toneRuns) = HybridRig("cc");
        await AssertPredictedEqualsActual(svc, p, "cc1", 0);
        var before = toneRuns();
        File.WriteAllText(p.Cards[2].ImagePath, "changed-content");          // 내용 변경 = 별칭도 불일치 → 색조 분석 필요 → 예측은 전부 재렌더(보수적) · 실제는 새 색조로 계산
        File.SetLastWriteTimeUtc(p.Cards[2].ImagePath, DateTime.UtcNow.AddMinutes(3));
        var plan = await svc.PredictCutCacheAsync(p, PhotoStoryRenderProfile.Master);
        Assert.Equal((0, 4), (plan.Hits, plan.Misses));
        var r = await svc.RenderWithProfileAsync(p, Path.Combine(_dir, "cc2", "s.mp4"), null, null, PhotoStoryRenderProfile.Master);
        Assert.True(r.Ok, r.Message);
        Assert.Equal(before + 1, toneRuns());
        // 이 리그의 색조 통계는 파일 이름 길이로만 갈려 보정값이 그대로 → 실제로는 3컷 적중. 예측(0)은 '분석 없이 알 수 없음' 쪽으로 보수적 — 그 뒤 예측 = 전부 적중
        Assert.Equal(3, ReusedCuts(r));                                       // 문서화된 보수적 격차: 내용이 바뀐 소스가 있으면 예측 0 ≤ 실제 3(과대 예측은 없음)
        Assert.Equal(4, (await svc.PredictCutCacheAsync(p, PhotoStoryRenderProfile.Master)).Hits);
    }

    [Fact]
    public async Task Hybrid_SidecarDeleteAndRestore_PredictionEqualsActual()
    {
        var (svc, p, depth, _) = HybridRig("sd");
        await AssertPredictedEqualsActual(svc, p, "sd1", 0);
        var bytes = File.ReadAllBytes(depth);
        File.Delete(depth);                                                    // 사이드카 삭제 → 패럴랙스 컷 = 타원 인자(처음 보는 키) → 그 컷만 재렌더
        var r = await AssertPredictedEqualsActual(svc, p, "sd2", 3);
        Assert.DoesNotContain("🧠", r.Message);
        File.WriteAllBytes(depth, bytes);                                      // 같은 내용으로 복원(새 시각) → 깊이 키 항목 그대로 적중
        File.SetLastWriteTimeUtc(depth, DateTime.UtcNow.AddMinutes(7));
        var back = await AssertPredictedEqualsActual(svc, p, "sd3", 4);
        Assert.Contains("🧠 깊이 맵 2.5D 1컷", back.Message);
        File.Delete(depth);                                                    // 다시 삭제 → 타원 키도 이제 캐시에 있다
        await AssertPredictedEqualsActual(svc, p, "sd4", 4);
    }

    [Fact]
    public async Task Hybrid_CutDurationChange_OnlyThatCutRerenders_ForStillDepthAndVideo()
    {
        var (svc, p, _, _) = HybridRig("du");
        await AssertPredictedEqualsActual(svc, p, "du1", 0);
        p.Cards[2].DurationSec += 1.0;                                         // 스틸 1컷 길이
        await AssertPredictedEqualsActual(svc, p, "du2", 3);
        p.Cards[0].DurationSec += 0.5;                                         // 🧠 깊이 맵 컷 길이
        await AssertPredictedEqualsActual(svc, p, "du3", 3);
        p.Cards[1].DurationSec = 2.0;                                          // 🎬 영상 컷 길이
        await AssertPredictedEqualsActual(svc, p, "du4", 3);
        p.Cards[2].DurationSec -= 1.0;                                         // 원래 길이로 되돌림 = 처음 항목 적중
        await AssertPredictedEqualsActual(svc, p, "du5", 4);
    }

    [Fact]
    public async Task AppRestart_DepthCutFailureMemory_PersistsInCacheFolder_PredictionEqualsActual()
    {
        var p = Project();
        p.Cards.Add(new PhotoStoryCard { ImagePath = Text("ar0.jpg"), MotionKey = "parallax" });
        p.Cards.Add(new PhotoStoryCard { ImagePath = Text("ar1.jpg"), MotionKey = "zoom_in" });
        p.Cards.Add(new PhotoStoryCard { ImagePath = Text("ar2.jpg"), MotionKey = "zoom_out" });
        var depth = Write("ar0.depth.png", PhotoStoryEleventhPassTests.Png(92, 70));   // 고유 내용 · 헤더 정상 · ffmpeg 실패(주입)
        var cache = Path.Combine(_dir, "ar_cache");
        var calls = new List<string[]>();
        var runner = Recorder(calls, a => IsClip(a) && Graph(a).Contains("movie="));
        var first = await new PhotoStoryService(() => "ffmpeg", runner, Stitcher(runner)) { CutCacheDir = cache }
            .RenderWithProfileAsync(p, Path.Combine(_dir, "ar1", "s.mp4"), null, null, PhotoStoryRenderProfile.Master);
        Assert.True(first.Ok, first.Message);
        Assert.True(File.Exists(PhotoStoryCutCache.AnalysisPath(cache, PhotoStoryService.BadDepthKind, PhotoStoryCutCache.ContentFingerprint(depth)!)));

        Assert.True(PhotoStoryService.ForgetBadDepthMapInProcess(depth));    // 앱 재시작 재현(이 내용의 프로세스 메모만 비움)
        calls.Clear();
        var restarted = new PhotoStoryService(() => "ffmpeg", runner, Stitcher(runner)) { CutCacheDir = cache };
        var plan = await restarted.PredictCutCacheAsync(p, PhotoStoryRenderProfile.Master);
        Assert.Equal(new PhotoStoryCachePlan(3, 3, 0, true, 0), plan);         // 디스크 표지 → 타원 키 = 첫 렌더가 저장한 항목
        var r = await restarted.RenderWithProfileAsync(p, Path.Combine(_dir, "ar2", "s.mp4"), null, null, PhotoStoryRenderProfile.Master);
        Assert.True(r.Ok, r.Message);
        Assert.Equal(3, ReusedCuts(r));
        Assert.DoesNotContain(calls.Where(IsClip), a => Graph(a).Contains("movie="));   // 실패할 깊이 컷 재시도 없음
        Assert.Equal("ℹ 깊이 맵 → 타원 마스크 대체 1컷(실패 기억 1)", r.Delivery!.DepthNoteKo);

        File.WriteAllBytes(depth, PhotoStoryEleventhPassTests.Png(94, 70));   // 내용이 바뀌면 다시 시도(표지는 내용 지문 기준)
        File.SetLastWriteTimeUtc(depth, DateTime.UtcNow.AddMinutes(4));
        Assert.Equal(2, (await restarted.PredictCutCacheAsync(p, PhotoStoryRenderProfile.Master)).Hits);
    }

    [Fact]
    public void ResaveAlias_IsPathScoped_SameBytesDifferentPhotosDoNotShare()
    {
        var a = Text("al_a.jpg", "same-bytes");
        var b = Text("al_b.jpg", "same-bytes");
        Assert.NotNull(PhotoStoryService.ResaveAlias(a));
        Assert.NotEqual(PhotoStoryService.ResaveAlias(a), PhotoStoryService.ResaveAlias(b));
        var before = PhotoStoryService.ResaveAlias(a);
        Resave(a, 2);
        Assert.Equal(before, PhotoStoryService.ResaveAlias(a));                // 같은 경로 · 같은 내용 = 같은 별칭(수정 시각 무관)
        Assert.Null(PhotoStoryService.ResaveAlias(Path.Combine(_dir, "missing.jpg")));
    }

    // ───────────── 4. ♻ 예측 표시 상태(뷰모델) ─────────────

    private static async Task WaitForAsync(Func<bool> condition, int timeoutMs = 10000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(sw.ElapsedMilliseconds < timeoutMs, "상태 전환 대기 시간 초과");
            await Task.Delay(20);
        }
    }

    [Fact]
    public async Task ViewModel_PendingAndReady_NeverShowStaleNumbersWhileEditing()
    {
        var svc = new PhotoStoryService(() => "ffmpeg", Recorder(new List<string[]>()), Stitcher(Recorder(new List<string[]>()))) { CutCacheDir = Path.Combine(_dir, "vm_cache") };
        using var vm = new PhotoStoryViewModel(svc, null, static _ => Task.FromResult<TransitionSfxClip?>(null));
        Assert.Equal(PhotoStoryCachePlanState.None, vm.CachePlanState);
        Assert.Equal("", vm.CachePlanDisplay);

        Assert.Equal(2, vm.AddPhotos(new[] { Text("vm0.jpg"), Text("vm1.jpg") }));
        Assert.Equal(PhotoStoryCachePlanState.Pending, vm.CachePlanState);   // 편집 직후 = 디바운스 대기
        Assert.Equal(PhotoStoryViewModel.CachePlanPendingText, vm.CachePlanDisplay);
        await WaitForAsync(() => vm.CachePlanState == PhotoStoryCachePlanState.Ready);
        Assert.Equal(vm.CachePlanSummary, vm.CachePlanDisplay);
        Assert.Equal("♻ 캐시 적중 예상 0컷 · 재렌더 2컷", vm.CachePlanDisplay);

        var states = new List<PhotoStoryCachePlanState>();
        vm.Changed += () => { lock (states) states.Add(vm.CachePlanState); };
        Assert.Equal(1, vm.AddPhotos(new[] { Text("vm2.jpg") }));
        Assert.Equal(PhotoStoryCachePlanState.Pending, vm.CachePlanState);
        Assert.Equal(PhotoStoryViewModel.CachePlanPendingText, vm.CachePlanDisplay);   // 직전 '2컷' 수치는 숨김(겹쳐 보이지 않음)
        Assert.Equal("♻ 캐시 적중 예상 0컷 · 재렌더 2컷", vm.CachePlanSummary);        // 확정 값 자체는 유지(표시만 대기)
        await WaitForAsync(() => vm.CachePlanState == PhotoStoryCachePlanState.Ready);
        Assert.Equal("♻ 캐시 적중 예상 0컷 · 재렌더 3컷", vm.CachePlanDisplay);
        lock (states)
        {
            Assert.Contains(PhotoStoryCachePlanState.Computing, states);
            Assert.Equal(PhotoStoryCachePlanState.Ready, states[^1]);
            var ready = states.IndexOf(PhotoStoryCachePlanState.Ready);
            Assert.True(ready > states.IndexOf(PhotoStoryCachePlanState.Computing));   // 계산 중 → 확정 순서
        }

        Assert.True(vm.Undo());                                                // 되돌리기도 예측을 다시(직전 수치가 남지 않게)
        Assert.Equal(PhotoStoryCachePlanState.Pending, vm.CachePlanState);
        await WaitForAsync(() => vm.CachePlanState == PhotoStoryCachePlanState.Ready);
        Assert.Equal("♻ 캐시 적중 예상 0컷 · 재렌더 2컷", vm.CachePlanDisplay);
    }

    [Fact]
    public async Task ViewModel_RapidEdits_CollapseToOneComputation_DisplayStaysPendingUntilFinal()
    {
        var svc = new PhotoStoryService(() => "ffmpeg", Recorder(new List<string[]>()), Stitcher(Recorder(new List<string[]>()))) { CutCacheDir = Path.Combine(_dir, "vm2_cache") };
        using var vm = new PhotoStoryViewModel(svc, null, static _ => Task.FromResult<TransitionSfxClip?>(null));
        var computing = 0;
        vm.Changed += () => { if (vm.CachePlanState == PhotoStoryCachePlanState.Computing) Interlocked.Increment(ref computing); };
        for (var i = 0; i < 4; i++)
        {
            Assert.Equal(1, vm.AddPhotos(new[] { Text("rp" + i.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".jpg") }));
            Assert.Equal(PhotoStoryViewModel.CachePlanPendingText, vm.CachePlanDisplay);
        }
        await WaitForAsync(() => vm.CachePlanState == PhotoStoryCachePlanState.Ready);
        Assert.Equal(1, Volatile.Read(ref computing));                         // 디바운스 = 마지막 편집 1번만 계산
        Assert.Equal("♻ 캐시 적중 예상 0컷 · 재렌더 4컷", vm.CachePlanDisplay);
    }
}
