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
/// 📸 포토 스토리 13차 — ♻ 소스 내용이 바뀐 컷이 1개일 때 색조 기준 구간 판정으로 나머지 컷 적중 예측(과대 예측 0 — 무작위 대조),
/// 🧠 깊이 맵 대체 사유(<see cref="PhotoStoryDeliveryReport.DepthNoteKo"/>) · 프리뷰 문구 · 예측 칩(대기 / 계산 중 / 확정)이
/// 실행 취소 · 다시 실행 · 사이드카 삭제 · 다중 mp4 + 스틸 조합에서 중복 · 누락 없이 한 번씩 노출되는지.
/// </summary>
public sealed class PhotoStoryThirteenthPassTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pfs_photostory_13th_" + Guid.NewGuid().ToString("N"));

    public PhotoStoryThirteenthPassTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    // ───────────── 공용 ─────────────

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

    private static int ReusedCuts(PhotoStoryResult r)
        => Reused.Match(r.Message) is { Success: true } m ? int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) : 0;

    /// <summary>문자열 안 부분 문자열 등장 횟수(겹침 없음).</summary>
    private static int Occurrences(string haystack, string needle)
    {
        var n = 0;
        for (var at = haystack.IndexOf(needle, StringComparison.Ordinal); at >= 0; at = haystack.IndexOf(needle, at + needle.Length, StringComparison.Ordinal)) n++;
        return n;
    }

    private const string DepthNotePrefix = "ℹ 깊이 맵 → 타원 마스크 대체";

    // ───────────── 1. 🔮 색조 1컷 미지 — 판정 = 실제 보정(순수 · 무작위 대조) ─────────────

    private static SceneToneStats RandomStats(Random rng)
    {
        var luma = 0.05 + rng.NextDouble() * 0.9;
        var contrast = rng.Next(8) == 0 ? rng.NextDouble() * 0.012 : 0.02 + rng.NextDouble() * 0.3;   // 가끔 대비 문턱(0.01) 근처
        var sat = rng.Next(3) == 0 ? rng.NextDouble() * 0.035 : 0.03 + rng.NextDouble() * 0.45;       // 무채색 · 채도 문턱 근처 포함
        double Ch() => Math.Clamp(luma + (rng.NextDouble() - 0.5) * 0.3, 0, 1);
        return new SceneToneStats(luma, contrast, Ch(), Ch(), Ch(), sat);
    }

    [Fact]
    public void OneUnknown_DeterminedFilters_AlwaysEqualFullHarmonize_ForAnyUnknownValue()
    {
        var rng = new Random(1313);
        int determinedTotal = 0, undeterminedTotal = 0, checks = 0;
        for (var trial = 0; trial < 3000; trial++)
        {
            var n = 2 + rng.Next(7);
            var scenes = new SceneToneStats?[n];
            for (var i = 0; i < n; i++)
            {
                scenes[i] = rng.Next(10) == 0 ? null
                          : i > 0 && rng.Next(3) == 0 && scenes[rng.Next(i)] is { } prev ? prev   // 같은 톤 컷(구간이 한 점으로 모이는 실전 경로)
                          : RandomStats(rng);
            }
            var unknown = rng.Next(n);
            var determined = new bool[n];
            var filters = SceneColorHarmonizer.HarmonizeWithOneUnknown(scenes, unknown, determined);
            Assert.False(determined[unknown]);                                 // 모르는 컷 자신은 절대 확정하지 않는다

            // 모르는 컷 후보 — 분석 실패(null) · 극단값 · 알려진 컷과 같은 값 · 무작위
            var candidates = new List<SceneToneStats?> { null, new SceneToneStats(0, 0, 0, 0, 0, 0), new SceneToneStats(1, 1, 1, 1, 1, 1), new SceneToneStats(1, 0.5, 0, 1, 0, 1) };
            for (var i = 0; i < n; i++) if (scenes[i] is { } s) candidates.Add(s);
            for (var k = 0; k < 6; k++) candidates.Add(RandomStats(rng));
            foreach (var x in candidates)
            {
                var full = (SceneToneStats?[])scenes.Clone();
                full[unknown] = x;
                var actual = SceneColorHarmonizer.Harmonize(full);
                for (var i = 0; i < n; i++)
                {
                    if (!determined[i]) continue;
                    checks++;
                    Assert.Equal(actual[i], filters[i]);                       // 확정했다면 모르는 값이 무엇이든 실제 필터와 같다(과대 예측 0)
                }
            }
            for (var i = 0; i < n; i++)
                if (i != unknown) { if (determined[i]) determinedTotal++; else undeterminedTotal++; }
        }
        Assert.True(determinedTotal > 1000, "확정 경로가 거의 실행되지 않음: " + determinedTotal);   // 공허한 통과 방지
        Assert.True(undeterminedTotal > 1000, "미확정 경로가 거의 실행되지 않음: " + undeterminedTotal);
        Assert.True(checks > 10000);
    }

    [Fact]
    public void OneUnknown_StableMajority_Determined_SpreadKnowns_NotDetermined()
    {
        var a = new SceneToneStats(0.5, 0.2, 0.55, 0.5, 0.45, 0.3);
        var dark = new SceneToneStats(0.3, 0.2, 0.35, 0.3, 0.25, 0.3);
        var stable = new SceneToneStats?[] { a, a, null /*자리*/, a, dark };
        var det = new bool[5];
        var f = SceneColorHarmonizer.HarmonizeWithOneUnknown(stable, 2, det);
        Assert.Equal(new[] { true, true, false, true, true }, det);
        Assert.Null(f[0]);                                                     // 기준 = a → a 컷 보정 없음
        Assert.NotNull(f[4]);                                                  // 어두운 컷은 실제 보정(감마) — 확정된 값
        Assert.StartsWith("eq=gamma=", f[4]);

        var spread = new SceneToneStats?[] { a, null, dark };                  // 알려진 2컷 · 서로 다름 → 기준이 모르는 값에 달림
        var det2 = new bool[3];
        SceneColorHarmonizer.HarmonizeWithOneUnknown(spread, 1, det2);
        Assert.DoesNotContain(true, det2);

        var single = new SceneToneStats?[] { a, null };                       // 알려진 1컷 = 기준 생성 여부가 모르는 값에 달림
        var det3 = new bool[2];
        SceneColorHarmonizer.HarmonizeWithOneUnknown(single, 1, det3);
        Assert.False(det3[0]);
        Assert.Throws<ArgumentOutOfRangeException>(() => SceneColorHarmonizer.HarmonizeWithOneUnknown(single, 2, det3));
    }

    // ───────────── 2. ♻ 하이브리드(mp4 + 스틸 + 깊이 맵) — 내용 변경 1컷 예측 = 실제 ─────────────

    private static readonly SceneToneStats ToneA = new(0.5, 0.2, 0.55, 0.5, 0.45, 0.3);
    private static readonly SceneToneStats ToneDark = new(0.3, 0.2, 0.35, 0.3, 0.25, 0.3);
    private static readonly SceneToneStats ToneChanged = new(0.92, 0.005, 0.9, 0.95, 0.9, 0.01);   // 무채색 · 저대비 — 기준을 최대한 흔드는 값

    private (PhotoStoryService Svc, PhotoStoryProject P, Func<int> ToneRuns, List<string[]> Calls) ContentRig(string tag)
    {
        var p = new PhotoStoryProject { Title = "13차", BrandOutro = false, TransitionSfx = false, AutoColorHarmonize = true, DualLayerParallax = true };
        p.Cards.Add(new PhotoStoryCard { ImagePath = Text(tag + "0.jpg", "a"), MotionKey = "parallax" });
        p.Cards.Add(new PhotoStoryCard { ImagePath = Text(tag + "_clip.mp4", "a-video"), DurationSec = 3.0 });
        p.Cards.Add(new PhotoStoryCard { ImagePath = Text(tag + "2.jpg", "a"), MotionKey = "zoom_in" });
        p.Cards.Add(new PhotoStoryCard { ImagePath = Text(tag + "3.jpg", "a"), MotionKey = "zoom_out" });
        p.Cards.Add(new PhotoStoryCard { ImagePath = Text(tag + "4.jpg", "dark"), MotionKey = "zoom_in" });
        Write(tag + "0.depth.png", PhotoStoryEleventhPassTests.Png(106, 80));
        var toneRuns = 0;
        var calls = new List<string[]>();
        var svc = new PhotoStoryService(() => "ffmpeg", Recorder(calls), Stitcher(Recorder(calls)))
        {
            CutCacheDir = Path.Combine(_dir, tag + "_cache"),
            VideoSourceProber = (_, _, _) => Task.FromResult<StitchProbe?>(new StitchProbe(1280, 720, HasAudio: false, Fps: 24)),
            ToneAnalyzer = (_, media, _, _) =>
            {
                Interlocked.Increment(ref toneRuns);
                var body = File.ReadAllText(media);                          // 내용이 곧 색조(내용 변경 = 다른 통계)
                return Task.FromResult<SceneToneStats?>(body == "dark" ? ToneDark : body == "changed" ? ToneChanged : ToneA);
            },
        };
        return (svc, p, () => Volatile.Read(ref toneRuns), calls);
    }

    private static void ChangeContent(string path, int minutes)
    {
        File.WriteAllText(path, "changed");
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(minutes));
    }

    [Fact]
    public async Task Hybrid_OneStillContentChanged_StableToneReference_PredictsOtherCutsExactly()
    {
        var (svc, p, toneRuns, calls) = ContentRig("sr");
        var first = await svc.RenderWithProfileAsync(p, Path.Combine(_dir, "sr1", "s.mp4"), null, null, PhotoStoryRenderProfile.Master);
        Assert.True(first.Ok, first.Message);
        Assert.Contains(calls.Where(IsClip), a => Graph(a).Contains("eq=gamma="));   // 어두운 컷은 실제 색조 보정이 걸린 키(공허한 null 필터 비교가 아님)
        Assert.Equal(new PhotoStoryCachePlan(5, 5, 0, true, 0), await svc.PredictCutCacheAsync(p, PhotoStoryRenderProfile.Master));

        ChangeContent(p.Cards[2].ImagePath, 3);                               // 스틸 1컷 내용 변경 = 그 컷 색조 미지(분석 ffmpeg 없이는 모름)
        var before = toneRuns();
        var plan = await svc.PredictCutCacheAsync(p, PhotoStoryRenderProfile.Master);
        Assert.Equal(before, toneRuns());                                      // 예측은 분석기를 돌리지 않는다
        Assert.Equal(new PhotoStoryCachePlan(5, 4, 1, true, 0), plan);        // 12차 = 0컷(보수) → 13차 = 기준 구간이 한 점 → 나머지 4컷 확정 적중

        var r = await svc.RenderWithProfileAsync(p, Path.Combine(_dir, "sr2", "s.mp4"), null, null, PhotoStoryRenderProfile.Master);
        Assert.True(r.Ok, r.Message);
        Assert.Equal(before + 1, toneRuns());
        Assert.Equal(plan.Hits, ReusedCuts(r));                                // 예측 = 실제
        Assert.Contains("🧠 깊이 맵 2.5D 1컷", r.Message);
        Assert.Contains("🎬 AI 영상 1컷 + 스틸 4컷 하이브리드", r.Message);
        Assert.Equal(5, (await svc.PredictCutCacheAsync(p, PhotoStoryRenderProfile.Master)).Hits);
    }

    [Fact]
    public async Task Hybrid_VideoContentChanged_OnlyThatCutRerenders_PredictionEqualsActual()
    {
        var (svc, p, _, _) = ContentRig("vc");
        Assert.True((await svc.RenderWithProfileAsync(p, Path.Combine(_dir, "vc1", "s.mp4"), null, null, PhotoStoryRenderProfile.Master)).Ok);
        ChangeContent(p.Cards[1].ImagePath, 2);                               // 🎬 mp4 내용 변경
        var plan = await svc.PredictCutCacheAsync(p, PhotoStoryRenderProfile.Master);
        Assert.Equal((4, 1), (plan.Hits, plan.Misses));
        var r = await svc.RenderWithProfileAsync(p, Path.Combine(_dir, "vc2", "s.mp4"), null, null, PhotoStoryRenderProfile.Master);
        Assert.True(r.Ok, r.Message);
        Assert.Equal(plan.Hits, ReusedCuts(r));
    }

    [Fact]
    public async Task TwoSourcesChanged_StaysConservative_NeverAboveActual()
    {
        var (svc, p, _, _) = ContentRig("tw");
        Assert.True((await svc.RenderWithProfileAsync(p, Path.Combine(_dir, "tw1", "s.mp4"), null, null, PhotoStoryRenderProfile.Master)).Ok);
        ChangeContent(p.Cards[2].ImagePath, 2);
        ChangeContent(p.Cards[3].ImagePath, 2);
        var plan = await svc.PredictCutCacheAsync(p, PhotoStoryRenderProfile.Master);
        Assert.Equal(new PhotoStoryCachePlan(5, 0, 5, true, 0), plan);        // 2컷 미지 = 종전 보수 규칙 유지
        var r = await svc.RenderWithProfileAsync(p, Path.Combine(_dir, "tw2", "s.mp4"), null, null, PhotoStoryRenderProfile.Master);
        Assert.True(r.Ok, r.Message);
        Assert.True(plan.Hits <= ReusedCuts(r));                               // 과소 예측만 허용(실제는 3컷 재사용)
        Assert.Equal(3, ReusedCuts(r));
    }

    // ───────────── 3. ♻ 예측 칩 상태 — 실행 취소 · 다시 실행 ─────────────

    private static async Task WaitForAsync(Func<bool> condition, int timeoutMs = 10000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(sw.ElapsedMilliseconds < timeoutMs, "상태 전환 대기 시간 초과");
            await Task.Delay(20);
        }
    }

    /// <summary>알림마다 (상태, 표시 문구) 기록 — 한 시점에 수치와 '계산 중' 이 겹치거나 상태와 문구가 어긋나면 실패.</summary>
    private static List<(PhotoStoryCachePlanState State, string Display)> Watch(PhotoStoryViewModel vm)
    {
        var log = new List<(PhotoStoryCachePlanState, string)>();
        vm.Changed += () => { lock (log) log.Add((vm.CachePlanState, vm.CachePlanDisplay)); };
        return log;
    }

    private static void AssertConsistent(List<(PhotoStoryCachePlanState State, string Display)> log)
    {
        lock (log)
        {
            foreach (var (state, display) in log)
            {
                switch (state)
                {
                    case PhotoStoryCachePlanState.Pending:
                    case PhotoStoryCachePlanState.Computing:
                        Assert.Equal(PhotoStoryViewModel.CachePlanPendingText, display);   // 대기 · 계산 중엔 숫자 없음
                        break;
                    case PhotoStoryCachePlanState.Ready:
                        Assert.StartsWith("♻ ", display);
                        Assert.DoesNotContain("계산 중", display);
                        Assert.Equal(1, Occurrences(display, "♻"));           // 수치 문구 1개만
                        break;
                    default:
                        Assert.Equal("", display);
                        break;
                }
            }
        }
    }

    private async Task<string> ReadyDisplay(PhotoStoryViewModel vm)
    {
        Assert.NotEqual(PhotoStoryCachePlanState.Ready, vm.CachePlanState);   // 편집 직후 = 확정 아님(직전 수치 숨김)
        Assert.Equal(PhotoStoryViewModel.CachePlanPendingText, vm.CachePlanDisplay);
        await WaitForAsync(() => vm.CachePlanState == PhotoStoryCachePlanState.Ready);
        return vm.CachePlanDisplay;
    }

    [Fact]
    public async Task ViewModel_UndoRedoAfterRender_ChipNeverStale_EachReadyMatchesDirectPrediction()
    {
        var cache = Path.Combine(_dir, "ur_cache");
        var svc = new PhotoStoryService(() => "ffmpeg", Recorder(new List<string[]>()), Stitcher(Recorder(new List<string[]>()))) { CutCacheDir = cache };
        using var vm = new PhotoStoryViewModel(svc, null, static _ => Task.FromResult<TransitionSfxClip?>(null));
        var log = Watch(vm);
        Assert.Equal(3, vm.AddPhotos(new[] { Text("ur0.jpg"), Text("ur1.jpg"), Text("ur2.jpg") }));
        Assert.Equal("♻ 캐시 적중 예상 0컷 · 재렌더 3컷", await ReadyDisplay(vm));

        var r = await vm.RenderAsync(Path.Combine(_dir, "ur", "s.mp4"));
        Assert.True(r!.Ok, r.Message);
        Assert.Equal("♻ 전체 3컷 캐시 적중 예상", await ReadyDisplay(vm));    // 렌더가 캐시를 채움 → 같은 구성도 다시 계산

        vm.SetMotion(1, "zoom_out");
        var edited = await ReadyDisplay(vm);
        Assert.Equal((await svc.PredictCutCacheAsync(vm.Project, PhotoStoryRenderProfile.MasterFor(vm.Project))).Summary, edited);
        Assert.Equal("♻ 캐시 적중 예상 2컷 · 재렌더 1컷", edited);

        Assert.True(vm.Undo());
        Assert.Equal("♻ 전체 3컷 캐시 적중 예상", await ReadyDisplay(vm));
        Assert.True(vm.Redo());
        Assert.Equal(edited, await ReadyDisplay(vm));
        Assert.True(vm.Undo());                                                // 대기 중 연속 취소/재실행 — 마지막 구성 1번만 확정
        Assert.True(vm.Redo());
        Assert.Equal(edited, await ReadyDisplay(vm));
        Assert.False(vm.Redo());                                               // 더 없음 = 상태 그대로(확정 유지)
        Assert.Equal(PhotoStoryCachePlanState.Ready, vm.CachePlanState);
        AssertConsistent(log);
    }

    // ───────────── 4. 🧠 사이드카 삭제 · 다중 mp4 + 스틸 — 사유 문구 1회 ─────────────

    [Fact]
    public async Task ViewModel_SidecarDeleteAndRestore_DepthNoteAndChipFollowFiles_NoStaleNote()
    {
        var cache = Path.Combine(_dir, "sc_cache");
        var runner = Recorder(new List<string[]>());
        var svc = new PhotoStoryService(() => "ffmpeg", runner, Stitcher(runner)) { CutCacheDir = cache };
        using var vm = new PhotoStoryViewModel(svc, null, static _ => Task.FromResult<TransitionSfxClip?>(null));
        var log = Watch(vm);
        var still = Text("sc0.jpg");
        Assert.Equal(3, vm.AddPhotos(new[] { still, Text("sc1.jpg"), Text("sc2.jpg") }));
        vm.SetMotion(0, "parallax");
        vm.Project.DualLayerParallax = true;
        vm.Project.AutoColorHarmonize = false;
        vm.NotifyOptionsChanged();
        var sidecar = Text("sc0.depth.png", "not a png");                    // 헤더 검사 실패 → 타원

        var r1 = await vm.RenderAsync(Path.Combine(_dir, "sc1", "s.mp4"));
        Assert.True(r1!.Ok, r1.Message);
        const string headerNote = "ℹ 깊이 맵 → 타원 마스크 대체 1컷(헤더 검사 실패 1)";
        Assert.Equal(headerNote, vm.LastDelivery!.DepthNoteKo);
        Assert.Equal(1, Occurrences(vm.LastDelivery.SummaryKo, DepthNotePrefix));   // 납품 요약 안 1회
        Assert.Equal(1, Occurrences(vm.Status, DepthNotePrefix));                    // 상태 문구 안 1회(요약을 한 번만 붙임)
        Assert.True(vm.LastDelivery.IsDeliverable);                                  // 타원 대체는 정보 — 납품 판정 불변
        Assert.False(vm.StatusIsError);
        await WaitForAsync(() => vm.CachePlanState == PhotoStoryCachePlanState.Ready);
        Assert.Equal("♻ 전체 3컷 캐시 적중 예상", vm.CachePlanDisplay);

        File.Delete(sidecar);                                                  // 사이드카 삭제 = 구성(스냅샷) 불변 · 파일만 바뀜 → 화면 진입 갱신 경로
        var plan = await vm.RefreshCachePlanAsync();
        Assert.Equal(new PhotoStoryCachePlan(3, 3, 0, true, 0), plan);        // 거부된 사이드카도 삭제도 같은 타원 키 → 전부 적중
        var r2 = await vm.RenderAsync(Path.Combine(_dir, "sc2", "s.mp4"));
        Assert.True(r2!.Ok, r2.Message);
        Assert.Equal(3, ReusedCuts(r2));
        Assert.Equal("", vm.LastDelivery!.DepthNoteKo);                       // 사이드카가 없으면 대체 사유도 없음(직전 사유가 남지 않는다)
        Assert.DoesNotContain(DepthNotePrefix, vm.Status);
        Assert.DoesNotContain(DepthNotePrefix, vm.LastDelivery.SummaryKo);

        Write("sc0.depth.png", PhotoStoryEleventhPassTests.Png(108, 82));    // 정상 깊이 맵 복원 → 그 컷만 재렌더 · 사유 없음 · 🧠 표기
        await WaitForAsync(() => vm.CachePlanState == PhotoStoryCachePlanState.Ready);
        Assert.Equal((2, 1), ((await vm.RefreshCachePlanAsync())!.Value.Hits, vm.CachePlan!.Value.Misses));
        var r3 = await vm.RenderAsync(Path.Combine(_dir, "sc3", "s.mp4"));
        Assert.True(r3!.Ok, r3.Message);
        Assert.Equal(2, ReusedCuts(r3));
        Assert.Equal("", vm.LastDelivery!.DepthNoteKo);
        Assert.Equal(1, Occurrences(vm.Status, "🧠 깊이 맵 2.5D 1컷"));
        AssertConsistent(log);
    }

    [Fact]
    public async Task MultiVideoAndStills_DepthNote_ExactlyOnce_InMasterMessage_DeliverySummary_AndPreview()
    {
        var p = new PhotoStoryProject { Title = "13차 다중", BrandOutro = false, TransitionSfx = false, AutoColorHarmonize = false, DualLayerParallax = true };
        p.Cards.Add(new PhotoStoryCard { ImagePath = Text("mv0.jpg"), MotionKey = "parallax" });
        p.Cards.Add(new PhotoStoryCard { ImagePath = Text("mv_a.mp4", "video-a"), DurationSec = 3.0 });
        p.Cards.Add(new PhotoStoryCard { ImagePath = Text("mv2.jpg"), MotionKey = "parallax" });
        p.Cards.Add(new PhotoStoryCard { ImagePath = Text("mv_b.mp4", "video-b"), DurationSec = 2.5 });
        p.Cards.Add(new PhotoStoryCard { ImagePath = Text("mv4.jpg"), MotionKey = "zoom_in" });
        Text("mv0.depth.png", "broken");                                       // 헤더 검사 실패
        Write("mv2.depth.png", PhotoStoryEleventhPassTests.Png(110, 84));     // 헤더 정상 · ffmpeg 실패(주입) — 내용 고유(실패 기억은 프로세스 전역)
        var calls = new List<string[]>();
        var runner = Recorder(calls, a => IsClip(a) && Graph(a).Contains("movie="));
        var svc = new PhotoStoryService(() => "ffmpeg", runner, Stitcher(runner));

        var master = await svc.RenderWithProfileAsync(p, Path.Combine(_dir, "mv1", "s.mp4"), null, null, PhotoStoryRenderProfile.Master);
        Assert.True(master.Ok, master.Message);
        Assert.Contains("🎬 AI 영상 2컷 + 스틸 3컷 하이브리드", master.Message);
        const string firstNote = "ℹ 깊이 맵 → 타원 마스크 대체 2컷(헤더 검사 실패 1 · 컷 렌더 실패 1)";
        Assert.Equal(firstNote, master.Delivery!.DepthNoteKo);
        Assert.True(master.Delivery.IsDeliverable);
        Assert.Equal(1, Occurrences(master.Message, DepthNotePrefix));
        Assert.Equal(1, Occurrences(master.Delivery.SummaryKo, DepthNotePrefix));
        Assert.EndsWith(" · " + firstNote, master.Delivery.SummaryKo, StringComparison.Ordinal);

        var again = await svc.RenderWithProfileAsync(p, Path.Combine(_dir, "mv2", "s.mp4"), null, null, PhotoStoryRenderProfile.Master);
        Assert.True(again.Ok, again.Message);
        const string knownNote = "ℹ 깊이 맵 → 타원 마스크 대체 2컷(헤더 검사 실패 1 · 실패 기억 1)";   // 렌더마다 새 집계(누적 · 중복 없음)
        Assert.Equal(knownNote, again.Delivery!.DepthNoteKo);
        Assert.Equal(1, Occurrences(again.Message, DepthNotePrefix));

        var preview = await svc.RenderWithProfileAsync(p, Path.Combine(_dir, "mv3", "s.mp4"), null, null, PhotoStoryRenderProfile.Preview);
        Assert.True(preview.Ok, preview.Message);
        Assert.Null(preview.Delivery);                                         // 프리뷰 = 납품 게이트 없음 · 문구에만 1회
        Assert.EndsWith(" · " + knownNote, preview.Message, StringComparison.Ordinal);
        Assert.Equal(1, Occurrences(preview.Message, DepthNotePrefix));
    }
}
