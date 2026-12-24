using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using PromptFlowStudio.Services.Engines;
using PromptFlowStudio.Services.Render;
using PromptFlowStudio.Services.Storyboard;
using Xunit;

namespace PromptFlowStudio.Tests;

/// <summary>
/// 📸 포토 스토리 36차 — ① 🧠 완료 문구 · 상태 칩이 모델 칸 깊이 맵(3레이어 · <c>split=3</c>) 컷과 사이드카 · 휴리스틱(2레이어) 컷을 구분
/// ② 모델 교체(= 모델 칸 깊이 맵 내용 변경)는 그 컷만 다시 렌더하고 나머지 컷 캐시는 그대로 적중.
/// 이 클래스는 가짜 실행기 · 순수 함수만 — 실 ffmpeg · 실 모델 원장은 <see cref="PhotoStoryThirtySixthPassRealFfmpegTests"/>.
/// </summary>
[Trait("Category", "FastUnit")]
public sealed class PhotoStoryThirtySixthPassTests : IDisposable
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pfs_photostory_36th_" + Guid.NewGuid().ToString("N"));

    public PhotoStoryThirtySixthPassTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private string Text(string name, string content)
    {
        var p = Path.Combine(_dir, name);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        File.WriteAllText(p, content);
        return p;
    }

    private static readonly FfmpegProber Probe1080 = (_, _, _) => Task.FromResult<StitchProbe?>(new StitchProbe(1920, 1080, HasAudio: false, Fps: 24));

    private static Func<BrandOutro?, FFmpegVideoStitchService> Stitcher(FfmpegRunner runner)
        => outro => new FFmpegVideoStitchService(() => "ffmpeg", runner, Probe1080)
        {
            StreamSpecProber = static (_, _, _) => Task.FromResult<StitchStreamSpec?>(new StitchStreamSpec("h264", "yuv420p", null, 0, 0)),
            BrandOutroProvider = () => outro, OutroFontResolver = static () => null,
            SubtitlePostProcessorOverride = new PromptFlowStudio.Services.Export.SubtitlePostProcessor(Path.Combine(Path.GetTempPath(), "pfs_no_dict_" + Guid.NewGuid().ToString("N") + ".json")),
        };

    private static FfmpegRunner Recorder(List<string[]> calls) => (_, args, _) =>
    {
        var a = args.ToArray();
        lock (calls) calls.Add(a);
        File.WriteAllText(a[^1], "out");
        return Task.FromResult(true);
    };

    private static bool IsDepthCut(string[] a) => a.Any(static s => s.Contains("movie=filename=", StringComparison.Ordinal));
    private static bool IsThreeLayer(string[] a) => a.Any(static s => s.Contains("split=3[pdb][pdn][pdf]", StringComparison.Ordinal));
    private static bool IsTwoLayer(string[] a) => a.Any(static s => s.Contains("split=2[pdb][pdf]", StringComparison.Ordinal));

    // ───────────── 1. 🧠 상태 칩 · 완료 문구 조각(순수 함수) ─────────────

    [Fact]
    public void DepthState_NamesModelThreeLayerCuts_AndKeepsTheLegacyWordingWithoutThem()
    {
        var report = new PhotoStoryDeliveryReport(true, PhotoStoryDeliveryIssue.None, "요약");
        (string Text, string Level) State(PhotoStoryDepthSource source, int maps, int fallbacks, int model)
        {
            var r = PhotoStoryDeliveryGate.WithDepthState(report, source, true, maps, fallbacks, model);
            Assert.Equal("요약", r.SummaryKo);
            return (r.DepthStateKo, r.DepthStateLevel);
        }
        Assert.Equal(("사이드카 5컷", "ok"), State(PhotoStoryDepthSource.Sidecar, 5, 0, 0));                        // 모델 컷 없음 = 종전 문구 그대로
        Assert.Equal(("모델 3레이어 5컷", "ok"), State(PhotoStoryDepthSource.Sidecar, 5, 0, 5));
        Assert.Equal(("모델 3레이어 3컷 · 사이드카 2컷", "ok"), State(PhotoStoryDepthSource.Sidecar, 5, 0, 3));
        Assert.Equal(("모델 3레이어 3컷 · 사이드카 2컷 · 타원 대체 1컷", "info"), State(PhotoStoryDepthSource.Sidecar, 5, 1, 3));
        Assert.Equal(("모델 3레이어 5컷", "ok"), State(PhotoStoryDepthSource.Sidecar, 5, 0, 9));                    // 깊이 컷 수를 넘지 않는다
        Assert.Equal(("사이드카 5컷", "ok"), State(PhotoStoryDepthSource.Sidecar, 5, 0, -2));
        Assert.Equal(("타원 마스크(사이드카 없음)", "info"), State(PhotoStoryDepthSource.Sidecar, 0, 0, 4));          // 실린 컷이 없으면 모델 문구도 없다

        // 31차 강도 · 사유 구분(보조 문구)은 모델 컷 수와 무관하게 그대로
        var diag = new DepthMaskDiagnostics();
        var full = PhotoStoryDeliveryGate.WithDepthState(report, PhotoStoryDepthSource.Sidecar, true, 5, diag, 5, 5);
        Assert.Equal(("모델 3레이어 5컷", "ok", "분리 강 5컷", ""), (full.DepthStateKo, full.DepthStateLevel, full.DepthStrengthKo, full.DepthFallbackReasonKo));
        var mixed = PhotoStoryDeliveryGate.WithDepthState(report, PhotoStoryDepthSource.Sidecar, true, 3, diag, 5, 2);
        Assert.Equal(("모델 3레이어 2컷 · 사이드카 1컷", "ok", "분리 강 3컷 · 폴백 약 2컷", "사이드카 없음 2컷"),
            (mixed.DepthStateKo, mixed.DepthStateLevel, mixed.DepthStrengthKo, mixed.DepthFallbackReasonKo));
        var legacy = PhotoStoryDeliveryGate.WithDepthState(report, PhotoStoryDepthSource.Sidecar, true, 3, diag, 5);   // 인자 생략 = 35차 호출 그대로
        Assert.Equal("사이드카 3컷", legacy.DepthStateKo);
        var off = PhotoStoryDeliveryGate.WithDepthState(report, PhotoStoryDepthSource.Sidecar, false, 5, diag, 5, 5);
        Assert.Equal(("2.5D 꺼짐", "off"), (off.DepthStateKo, off.DepthStateLevel));
    }

    [Theory]
    [InlineData(5, 0, "")]
    [InlineData(0, 0, "")]
    [InlineData(5, -1, "")]
    [InlineData(5, 5, "(모델 3레이어 5컷)")]
    [InlineData(5, 8, "(모델 3레이어 5컷)")]
    [InlineData(5, 3, "(모델 3레이어 3컷 · 사이드카·휴리스틱 2레이어 2컷)")]
    [InlineData(0, 3, "")]
    public void DepthLayerSplit_IsEmptyWithoutModelCuts_AndCountsBothKindsOtherwise(int depthCuts, int modelCuts, string expected)
        => Assert.Equal(expected, PhotoStoryDeliveryGate.DepthLayerSplitKo(depthCuts, modelCuts));

    // ───────────── 2. 🧠 렌더 완료 문구 — 모델 3레이어 vs 사이드카 · 휴리스틱 2레이어 ─────────────

    /// <summary>패럴랙스 사진 <paramref name="n"/>장 — <paramref name="modelCuts"/> 번 컷은 모델 칸 · <paramref name="heuristicCuts"/> 번 컷은 휴리스틱 칸 깊이 맵, 나머지는 깊이 맵 없음(타원).</summary>
    private (PhotoStoryProject Project, string DepthCache, string[] Photos) Rig(string tag, int n, int[] modelCuts, int[] heuristicCuts)
    {
        var cache = Path.Combine(_dir, tag + "_depth");
        Directory.CreateDirectory(cache);
        var p = new PhotoStoryProject { Title = "36차 " + tag, BrandOutro = false, TransitionSfx = false, AutoColorHarmonize = false, SubjectFraming = false, DualLayerParallax = true };
        var photos = new string[n];
        for (var i = 0; i < n; i++)
        {
            photos[i] = Text(Path.Combine(tag, "IMG_" + i.ToString(Inv) + ".jpg"), tag + "-photo-" + i.ToString(Inv));
            p.Cards.Add(new PhotoStoryCard { ImagePath = photos[i], MotionKey = "parallax", DurationSec = 3 });
            if (Array.IndexOf(modelCuts, i) >= 0) File.WriteAllBytes(DepthSidecarStore.ModelCachePathFor(cache, photos[i])!, PhotoStoryEleventhPassTests.Png(112, 86));
            if (Array.IndexOf(heuristicCuts, i) >= 0) File.WriteAllBytes(DepthSidecarStore.CachePathFor(cache, photos[i])!, PhotoStoryEleventhPassTests.Png(112, 84));
        }
        return (p, cache, photos);
    }

    [Fact]
    public async Task Render_Message_SplitsModelThreeLayerCuts_FromSidecarAndHeuristicCuts()
    {
        // 컷 0 · 1 = 모델 칸(컷 1 은 휴리스틱 칸도 있지만 모델 칸이 우선) · 컷 2 = 휴리스틱 칸 · 컷 3 = 깊이 맵 없음(타원)
        var (p, cache, _) = Rig("mix", 4, modelCuts: [0, 1], heuristicCuts: [1, 2]);
        var calls = new List<string[]>();
        var svc = new PhotoStoryService(() => "ffmpeg", Recorder(calls), Stitcher(Recorder(calls))) { DepthMaskProvider = new SidecarDepthMapProvider(cache) };
        var r = await svc.RenderAsync(p, Path.Combine(_dir, "mix_out", "o.mp4"), null, null);
        Assert.True(r.Ok, r.Message);
        var depthCuts = calls.Where(IsDepthCut).ToList();
        Assert.Equal(3, depthCuts.Count);
        Assert.Equal(2, depthCuts.Count(IsThreeLayer));                        // 문구의 '모델 3레이어 2컷' = 실제 split=3 그래프 수
        Assert.Equal(1, depthCuts.Count(IsTwoLayer));
        Assert.Contains("🧠 깊이 맵 2.5D 3컷(모델 3레이어 2컷 · 사이드카·휴리스틱 2레이어 1컷)", r.Message, StringComparison.Ordinal);

        var (allModel, allCache, _) = Rig("all", 2, modelCuts: [0, 1], heuristicCuts: []);
        var allCalls = new List<string[]>();
        var all = await new PhotoStoryService(() => "ffmpeg", Recorder(allCalls), Stitcher(Recorder(allCalls))) { DepthMaskProvider = new SidecarDepthMapProvider(allCache) }
            .RenderAsync(allModel, Path.Combine(_dir, "all_out", "o.mp4"), null, null);
        Assert.True(all.Ok, all.Message);
        Assert.Contains("🧠 깊이 맵 2.5D 2컷(모델 3레이어 2컷)", all.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("사이드카·휴리스틱 2레이어", all.Message, StringComparison.Ordinal);

        var (noModel, noCache, _) = Rig("none", 2, modelCuts: [], heuristicCuts: [0, 1]);
        var noCalls = new List<string[]>();
        var none = await new PhotoStoryService(() => "ffmpeg", Recorder(noCalls), Stitcher(Recorder(noCalls))) { DepthMaskProvider = new SidecarDepthMapProvider(noCache) }
            .RenderAsync(noModel, Path.Combine(_dir, "none_out", "o.mp4"), null, null);
        Assert.True(none.Ok, none.Message);
        Assert.Contains("🧠 깊이 맵 2.5D 2컷", none.Message, StringComparison.Ordinal);   // 모델 컷 없음 = 35차 문구 그대로(괄호 없음)
        Assert.DoesNotContain("모델 3레이어", none.Message, StringComparison.Ordinal);
        Assert.Equal(0, noCalls.Count(IsThreeLayer));
    }

    // ───────────── 3. ♻ 모델 교체 = 그 컷만 재렌더 ─────────────

    [Fact]
    public async Task ModelSwap_ReRendersOnlyTheCutsWhoseModelMapChanged()
    {
        var (p, depthCache, photos) = Rig("swap", 4, modelCuts: [0, 1], heuristicCuts: [2]);
        var cutCache = Path.Combine(_dir, "swap_cuts");
        async Task<(PhotoStoryResult Result, List<string[]> Cuts)> RenderAsync(string tag)
        {
            var calls = new List<string[]>();
            var svc = new PhotoStoryService(() => "ffmpeg", Recorder(calls), Stitcher(Recorder(calls))) { DepthMaskProvider = new SidecarDepthMapProvider(depthCache), CutCacheDir = cutCache };
            var r = await svc.RenderAsync(p, Path.Combine(_dir, "swap_" + tag, "o.mp4"), null, null);
            Assert.True(r.Ok, r.Message);
            return (r, calls.Where(static a => Path.GetFileName(a[^1]).StartsWith("photo_", StringComparison.Ordinal)).ToList());
        }

        var cold = await RenderAsync("r1");
        Assert.Equal(4, cold.Cuts.Count);
        Assert.DoesNotContain("♻ 컷 캐시", cold.Result.Message, StringComparison.Ordinal);

        var warm = await RenderAsync("r2");
        Assert.Empty(warm.Cuts);
        Assert.Contains("♻ 컷 캐시 4컷 재사용", warm.Result.Message, StringComparison.Ordinal);
        Assert.Contains("(모델 3레이어 2컷 · 사이드카·휴리스틱 2레이어 1컷)", warm.Result.Message, StringComparison.Ordinal);   // 캐시 적중 컷도 구분 문구는 같다

        // 모델 교체 = 컷 1 의 모델 칸 깊이 맵만 다른 내용으로 다시 생성(컷 0 은 같은 바이트 재저장 = 내용 해시 같음)
        File.WriteAllBytes(DepthSidecarStore.ModelCachePathFor(depthCache, photos[1])!, PhotoStoryEleventhPassTests.Png(120, 90));
        File.WriteAllBytes(DepthSidecarStore.ModelCachePathFor(depthCache, photos[0])!, PhotoStoryEleventhPassTests.Png(112, 86));
        var swapped = await RenderAsync("r3");
        Assert.Single(swapped.Cuts);
        Assert.EndsWith("photo_01.mp4", swapped.Cuts[0][^1], StringComparison.Ordinal);
        Assert.True(IsThreeLayer(swapped.Cuts[0]));
        Assert.Contains("♻ 컷 캐시 3컷 재사용", swapped.Result.Message, StringComparison.Ordinal);

        var again = await RenderAsync("r4");                                   // 새 모델 맵 컷도 저장됐다 → 전부 적중
        Assert.Empty(again.Cuts);
        Assert.Contains("♻ 컷 캐시 4컷 재사용", again.Result.Message, StringComparison.Ordinal);
    }

    // ───────────── 4. 🧠 러너 선기동 — 모델 로드와 입력 준비를 겹친다 ─────────────

    private LocalDepthModelOptions Options()
        => new(Text("venv/python.exe", "py"), Text("depth_anything_v2.py", "# runner"), Text("model.onnx", "onnx-v1"));

    /// <summary>
    /// 표지를 지키는 가짜 러너(실 러너 <c>--wait-inputs</c> 와 같은 규약) — 매니페스트 줄마다 입력 옆 <c>.ready</c> · <c>.skip</c> 표지를 기다렸다가 준비된 것만 출력한다.
    /// <paramref name="started"/> = 러너가 뜬 순간 완료.
    /// </summary>
    private static DepthModelRunner MarkerRunner(List<string[]> calls, TaskCompletionSource started, List<string> events) => async (exe, args, ct) =>
    {
        var a = args.ToArray();
        lock (calls) calls.Add([exe, .. a]);
        var lines = await File.ReadAllLinesAsync(a[Array.IndexOf(a, "--manifest") + 1], ct);
        lock (events) events.Add("runner-start:" + lines.Length.ToString(Inv));
        started.TrySetResult();
        foreach (var line in lines)
        {
            var parts = line.Split('\t');
            while (!File.Exists(parts[0] + LocalDepthModelGenerator.ReadySuffix) && !File.Exists(parts[0] + LocalDepthModelGenerator.SkipSuffix)) await Task.Delay(5, ct);
            if (File.Exists(parts[0] + LocalDepthModelGenerator.SkipSuffix)) { lock (events) events.Add("skip"); continue; }
            Assert.True(File.Exists(parts[0]), "준비 완료 표지가 있으면 입력 PNG 도 있어야 합니다");
            File.WriteAllBytes(parts[1], PhotoStoryThirtyFifthPassTests.TinyPng(7));
            lock (events) events.Add("out");
        }
        return true;
    };

    [Fact]
    public void Overlap_IsTheDefault_WithAnEnvironmentSwitch_AndOnlyAddsOneRunnerFlag()
    {
        var o = Options();
        Assert.True(o.OverlapInputPrep);
        var env = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [LocalDepthModelOptions.PythonEnvVar] = o.PythonPath, [LocalDepthModelOptions.ScriptEnvVar] = o.ScriptPath, [LocalDepthModelOptions.ModelEnvVar] = o.ModelPath,
        };
        string? Get(string k) => env.TryGetValue(k, out var v) ? v : null;
        Assert.True(LocalDepthModelOptions.FromValues(Get, out _)!.OverlapInputPrep);
        env[LocalDepthModelOptions.OverlapEnvVar] = "0";
        Assert.False(LocalDepthModelOptions.FromValues(Get, out _)!.OverlapInputPrep);
        Assert.Equal("PFS_DEPTH_OVERLAP", LocalDepthModelOptions.OverlapEnvVar);

        var plain = LocalDepthModelGenerator.BuildRunnerArgs(o, "m.tsv");
        Assert.Equal([.. plain, "--wait-inputs"], LocalDepthModelGenerator.BuildRunnerArgs(o, "m.tsv", waitInputs: true));
        Assert.DoesNotContain("--wait-inputs", plain);
    }

    [Fact]
    public async Task Overlap_StartsTheRunnerBeforeTheInputsExist_AndHandsEachPhotoOverWithAMarker()
    {
        var photos = new[] { Text("o/a.jpg", "photo-a"), Text("o/b.jpg", "photo-b"), Text("o/c.jpg", "photo-c") };
        var cache = Path.Combine(_dir, "o-depth");
        var calls = new List<string[]>();
        var events = new List<string>();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var prepCalls = 0;
        // 가짜 ffmpeg — 러너가 뜬 뒤에야 첫 입력을 만든다(종전 순서였다면 러너가 뜨지 않아 여기서 멈춘다) · 둘째 사진은 준비 실패
        FfmpegRunner prep = async (_, args, ct) =>
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(30), ct);
            lock (events) events.Add("prep");
            if (Interlocked.Increment(ref prepCalls) == 2) return false;
            File.WriteAllBytes(args[^1], PhotoStoryThirtyFifthPassTests.TinyPng());
            return true;
        };
        var o = Options();   // 한 번만 — 모델 파일을 다시 쓰면 수정 시각이 바뀌어 모델 표지가 달라진다(= 모델 교체)
        var batch = await LocalDepthModelGenerator.GenerateAllAsync("ffmpeg", o, photos, cache, MarkerRunner(calls, started, events), prep);

        Assert.Equal("runner-start:3", events[0]);                             // 매니페스트 = 대상 전부 · 러너가 입력 준비보다 먼저
        Assert.Equal(3, events.Count(static e => e == "prep"));
        Assert.Equal(2, events.Count(static e => e == "out"));
        Assert.Equal(1, events.Count(static e => e == "skip"));
        Assert.Single(calls);
        Assert.Equal("--wait-inputs", calls[0][^1]);
        Assert.Equal((2, 0, 1, "깊이 모델 출력 불량"), (batch.Generated, batch.Existing, batch.Failed, batch.NoteKo));
        Assert.NotNull(DepthSidecarStore.FindCachedModel(cache, photos[0]));
        Assert.Null(DepthSidecarStore.FindCachedModel(cache, photos[1]));
        Assert.NotNull(DepthSidecarStore.FindCachedModel(cache, photos[2]));
        Assert.False(Directory.Exists(Path.GetDirectoryName(calls[0][Array.IndexOf(calls[0], "--manifest") + 1])));   // 작업 폴더(매니페스트 · 입력 · 표지) 정리

        // 두 번째 = 만든 2장은 건너뛰고 실패했던 1장만 다시(이번에는 준비 성공)
        var started2 = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var events2 = new List<string>();
        var again = await LocalDepthModelGenerator.GenerateAllAsync("ffmpeg", o, photos, cache, MarkerRunner(calls, started2, events2),
            (_, args, _) => { File.WriteAllBytes(args[^1], PhotoStoryThirtyFifthPassTests.TinyPng()); return Task.FromResult(true); });
        Assert.Equal((1, 2, 0, ""), (again.Generated, again.Existing, again.Failed, again.NoteKo));
        Assert.Equal("runner-start:1", events2[0]);
    }

    [Fact]
    public async Task Overlap_Failures_AreCountedNotThrown_AndTheWaitingRunnerIsAlwaysReleased()
    {
        var photos = new[] { Text("f/a.jpg", "photo-a"), Text("f/b.jpg", "photo-b") };
        var cache = Path.Combine(_dir, "f-depth");
        FfmpegRunner okPrep = (_, args, _) => { File.WriteAllBytes(args[^1], PhotoStoryThirtyFifthPassTests.TinyPng()); return Task.FromResult(true); };

        // 입력 준비 전부 실패 = 러너는 이미 떠 있다 → 건너뜀 표지를 받고 끝난다(멈추지 않음) · 사유는 종전과 같다
        var calls = new List<string[]>();
        var events = new List<string>();
        var noInput = await LocalDepthModelGenerator.GenerateAllAsync("ffmpeg", Options(), photos, cache,
            MarkerRunner(calls, new TaskCompletionSource(), events), (_, _, _) => Task.FromResult(false));
        Assert.Equal((0, 2, "모델 입력 준비 실패(ffmpeg)"), (noInput.Generated, noInput.Failed, noInput.NoteKo));
        Assert.Single(calls);
        Assert.Equal(2, events.Count(static e => e == "skip"));

        // 러너 종료 코드 실패 · 프로세스를 띄우지 못함 = 예외 격리(종전과 같은 사유)
        var failed = await LocalDepthModelGenerator.GenerateAllAsync("ffmpeg", Options(), photos, cache, (_, _, _) => Task.FromResult(false), okPrep);
        Assert.Equal((0, 2, "깊이 모델 실행 실패(종료 코드)"), (failed.Generated, failed.Failed, failed.NoteKo));
        var noPython = await LocalDepthModelGenerator.GenerateAllAsync("ffmpeg", Options(), photos, cache, (_, _, _) => throw new System.ComponentModel.Win32Exception(2), okPrep);
        Assert.Equal((0, 2), (noPython.Generated, noPython.Failed));
        Assert.Contains("깊이 모델 실행 불가(Win32Exception)", noPython.NoteKo);

        // 시간 상한 = 선기동 시점부터(−39 + 20 × 2장 = 1초) → 멈춘 러너를 끊고 실패 집계
        var hung = await LocalDepthModelGenerator.GenerateAllAsync("ffmpeg", Options() with { TimeoutSec = 1 - 2 * LocalDepthModelOptions.PerImageTimeoutSec },
            photos, cache, async (_, _, ct) => { await Task.Delay(Timeout.Infinite, ct); return true; }, okPrep);
        Assert.Equal((0, 2, "깊이 모델 시간 초과"), (hung.Generated, hung.Failed, hung.NoteKo));

        // 입력 준비 중 호출자 취소 = 취소 전파 + 표지를 기다리던 러너도 끊긴다
        using var cts = new CancellationTokenSource();
        var runnerCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        DepthModelRunner waiting = async (_, _, ct) =>
        {
            try { await Task.Delay(Timeout.Infinite, ct); }
            catch (OperationCanceledException) { runnerCancelled.TrySetResult(); throw; }
            return true;
        };
        var run = LocalDepthModelGenerator.GenerateAllAsync("ffmpeg", Options(), photos, cache, waiting, (_, _, _) => { cts.Cancel(); return Task.FromResult(true); }, cts.Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        await runnerCancelled.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.False(Directory.Exists(cache) && Directory.GetFiles(cache).Length > 0);
    }
}

/// <summary>
/// 📸 36차 실 ffmpeg · 실 깊이 모델 원장(opt-in) — 실제 사진 폴더로 본 렌더 3회(콜드 → 같은 조건 → 모델 교체)를 돌려 캐시 폴더의
/// 컷 · <c>burn_</c> · <c>bgma_</c> · <c>outro_</c> 항목이 어떻게 바뀌는지 적는다. 환경변수가 없으면 건너뜀.
/// </summary>
[Collection("SerialHeavyFfmpeg")]
public sealed class PhotoStoryThirtySixthPassRealFfmpegTests
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private readonly Xunit.Abstractions.ITestOutputHelper _output;

    public PhotoStoryThirtySixthPassRealFfmpegTests(Xunit.Abstractions.ITestOutputHelper output) => _output = output;

    private static async Task<(int Code, string Err)> RunAsync(string exe, IReadOnlyList<string> args)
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

    private static string Kind(string fileName)
        => fileName.StartsWith(PhotoStoryCutCache.BurnPrefix, StringComparison.Ordinal) ? "burn"
         : fileName.StartsWith(PhotoStoryCutCache.BgmAudioPrefix, StringComparison.Ordinal) ? "bgma"
         : fileName.StartsWith(PhotoStoryCutCache.OutroPrefix, StringComparison.Ordinal) ? "outro"
         : fileName.EndsWith(PhotoStoryCutCache.SegmentExtension, StringComparison.Ordinal) ? "segment"
         : "cut";

    /// <summary>캐시 폴더의 미디어 항목(<c>.mp4</c> · <c>.ts</c>) 이름 → 수정 시각. 보조 파일(프로브 메타 · 무결성 표지)은 세지 않는다.</summary>
    private static SortedDictionary<string, DateTime> Snapshot(string dir)
    {
        var map = new SortedDictionary<string, DateTime>(StringComparer.Ordinal);
        if (!Directory.Exists(dir)) return map;
        foreach (var f in Directory.GetFiles(dir))
        {
            var name = Path.GetFileName(f);
            if (name.EndsWith(PhotoStoryCutCache.Extension, StringComparison.Ordinal) || name.EndsWith(PhotoStoryCutCache.SegmentExtension, StringComparison.Ordinal))
                map[name] = File.GetLastWriteTimeUtc(f);
        }
        return map;
    }

    private static Dictionary<string, int> Added(SortedDictionary<string, DateTime> before, SortedDictionary<string, DateTime> after, StringBuilder ledger)
    {
        var added = new Dictionary<string, int>(StringComparer.Ordinal) { ["cut"] = 0, ["burn"] = 0, ["bgma"] = 0, ["outro"] = 0, ["segment"] = 0 };
        foreach (var kv in after)
        {
            if (before.ContainsKey(kv.Key)) continue;
            added[Kind(kv.Key)]++;
            ledger.Append("  + ").Append(Kind(kv.Key)).Append(' ').Append(kv.Key).Append('\n');
        }
        foreach (var kv in before)
            if (!after.ContainsKey(kv.Key)) ledger.Append("  - ").Append(Kind(kv.Key)).Append(' ').Append(kv.Key).Append('\n');
        return added;
    }

    private static string Totals(SortedDictionary<string, DateTime> snap)
    {
        int cut = 0, burn = 0, bgma = 0, outro = 0, seg = 0;
        foreach (var k in snap.Keys)
        {
            switch (Kind(k)) { case "burn": burn++; break; case "bgma": bgma++; break; case "outro": outro++; break; case "segment": seg++; break; default: cut++; break; }
        }
        return "cut=" + cut.ToString(Inv) + " burn=" + burn.ToString(Inv) + " bgma=" + bgma.ToString(Inv) + " outro=" + outro.ToString(Inv) + " segment=" + seg.ToString(Inv);
    }

    /// <summary>
    /// 🧪 opt-in 측정 — 깊이 모델 일괄 생성(제품 경로 <see cref="LocalDepthModelGenerator.GenerateAllAsync"/>)을 종전 순서(A)와 러너 선기동(B)으로 ABBA 교차 실행.
    /// <c>PFS_PASS36_ABBA_OUT</c>(작업 폴더) · <c>PFS_PASS36_PHOTOS</c> · <c>PFS_PASS36_ROUNDS</c>(기본 3) + <c>PFS_FFMPEG</c> · <c>PFS_DEPTH_*</c>. 매 실행 = 빈 캐시 폴더(콜드 생성).
    /// 결과 = <c>{OUT}/abba.txt</c>(실행별 초 · 생성 수 · 출력 다이제스트 일치 여부).
    /// </summary>
    [Fact]
    public async Task Bench_DepthBatch_RunnerOverlap_Abba()
    {
        var ff = Environment.GetEnvironmentVariable("PFS_FFMPEG");
        var folder = Environment.GetEnvironmentVariable("PFS_PASS36_PHOTOS");
        var outDir = Environment.GetEnvironmentVariable("PFS_PASS36_ABBA_OUT");
        if (string.IsNullOrWhiteSpace(ff) || !File.Exists(ff) || string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder) || string.IsNullOrWhiteSpace(outDir)) return;   // opt-in
        var options = LocalDepthModelOptions.FromEnvironment(out var why);
        Assert.True(options is not null, "깊이 모델 미설정: " + why);
        var rounds = int.TryParse(Environment.GetEnvironmentVariable("PFS_PASS36_ROUNDS"), NumberStyles.Integer, Inv, out var rr) ? Math.Clamp(rr, 1, 8) : 3;
        var photos = Directory.GetFiles(folder)
            .Where(static f => f.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
            .OrderBy(static f => f, StringComparer.OrdinalIgnoreCase).ToArray();
        Assert.NotEmpty(photos);
        Directory.CreateDirectory(outDir);
        var report = new StringBuilder();
        var times = new Dictionary<string, List<double>>(StringComparer.Ordinal) { ["A"] = new(), ["B"] = new() };
        string? digestA = null, digestB = null;
        var serial = 0;

        async Task RunAsync1(string mode, bool record)
        {
            var cache = Path.Combine(outDir, "c" + (serial++).ToString("00", Inv) + "_" + mode);
            var o = options! with { OverlapInputPrep = mode == "B" };
            var sw = Stopwatch.StartNew();
            var batch = await LocalDepthModelGenerator.GenerateAllAsync(ff, o, photos, cache);
            sw.Stop();
            using var sha = System.Security.Cryptography.SHA256.Create();
            var all = new StringBuilder();
            foreach (var p in photos)
                all.Append(DepthSidecarStore.FindCachedModel(cache, p) is { } map ? Convert.ToHexString(sha.ComputeHash(File.ReadAllBytes(map))) : "-").Append('|');
            var digest = Convert.ToHexString(sha.ComputeHash(Encoding.UTF8.GetBytes(all.ToString())))[..16];
            if (mode == "A") digestA ??= digest; else digestB ??= digest;
            report.Append(record ? "run " : "warmup ").Append(mode).Append(' ').Append(sw.Elapsed.TotalSeconds.ToString("0.00", Inv)).Append("s generated=").Append(batch.Generated.ToString(Inv))
                  .Append(" failed=").Append(batch.Failed.ToString(Inv)).Append(" digest=").Append(digest).Append(batch.NoteKo.Length > 0 ? " note=" + batch.NoteKo : "")
                  .Append(" | ").Append(LocalDepthModelGenerator.LastRunnerTiming).Append('\n');   // 37차 — 러너 단계별 시간(느린 실행의 원인 귀속)
            Assert.Equal(photos.Length, batch.Generated);
            if (record) times[mode].Add(sw.Elapsed.TotalSeconds);
            try { Directory.Delete(cache, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        try
        {
            await RunAsync1("A", record: false);   // 파일 캐시 · 드라이버 예열(집계 제외)
            for (var r = 0; r < rounds; r++)
            {
                await RunAsync1("A", true);
                await RunAsync1("B", true);
                await RunAsync1("B", true);
                await RunAsync1("A", true);
            }
            foreach (var mode in new[] { "A", "B" })
            {
                var t = times[mode];
                t.Sort();
                report.Append(mode).Append(mode == "A" ? "(종전 순서)" : "(러너 선기동)").Append(" median=").Append(((t[(t.Count - 1) / 2] + t[t.Count / 2]) / 2).ToString("0.00", Inv))
                      .Append("s min=").Append(t[0].ToString("0.00", Inv)).Append(" max=").Append(t[^1].ToString("0.00", Inv)).Append(" n=").Append(t.Count.ToString(Inv)).Append('\n');
            }
            report.Append("digest A==B: ").Append(digestA == digestB ? "same" : "DIFFERENT").Append('\n');
            Assert.Equal(digestA, digestB);   // 순서만 바뀐다 — 깊이 맵 바이트는 같아야 한다
        }
        finally
        {
            File.WriteAllText(Path.Combine(outDir, "abba.txt"), report.ToString());
            _output.WriteLine(report.ToString());
        }
    }

    /// <summary>
    /// 🧰 opt-in 원장 — <c>PFS_PASS36_PHOTOS</c>(사진 폴더) · <c>PFS_PASS36_OUT</c>(작업 폴더 · 비어 있어야 콜드) · <c>PFS_PASS36_MODEL_B</c>(교체할 두 번째 .onnx) +
    /// <c>PFS_FFMPEG</c> · <c>PFS_DEPTH_PYTHON</c> · <c>PFS_DEPTH_SCRIPT</c> · <c>PFS_DEPTH_MODEL</c>. 깊이 맵 · 컷 캐시는 작업 폴더 아래에만 만든다(원본 폴더 · 앱 기본 캐시 불변).
    /// 결과 = <c>{OUT}/ledger.txt</c>. <c>PFS_BENCH_NVENC=0</c> 이면 CPU 인코딩.
    /// </summary>
    [Fact]
    public async Task Tool_RealRender_ModelSwap_CacheLedger()
    {
        var ff = Environment.GetEnvironmentVariable("PFS_FFMPEG");
        var folder = Environment.GetEnvironmentVariable("PFS_PASS36_PHOTOS");
        var outDir = Environment.GetEnvironmentVariable("PFS_PASS36_OUT");
        var modelB = Environment.GetEnvironmentVariable("PFS_PASS36_MODEL_B");
        if (string.IsNullOrWhiteSpace(ff) || !File.Exists(ff) || string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)
            || string.IsNullOrWhiteSpace(outDir) || string.IsNullOrWhiteSpace(modelB) || !File.Exists(modelB)) return;   // opt-in
        var optionsA = LocalDepthModelOptions.FromEnvironment(out var why);
        Assert.True(optionsA is not null, "깊이 모델 미설정: " + why);
        var optionsB = optionsA! with { ModelPath = modelB };
        Assert.NotEqual(optionsA.ModelTag, optionsB.ModelTag);

        var photos = Directory.GetFiles(folder)
            .Where(static f => f.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
            .Where(static f => !f.Contains(".depth.", StringComparison.OrdinalIgnoreCase) && !f.Contains("_depth.", StringComparison.OrdinalIgnoreCase))
            .OrderBy(static f => f, StringComparer.OrdinalIgnoreCase).ToArray();
        Assert.NotEmpty(photos);
        var sourceFiles = Directory.GetFiles(folder).Length;
        string depthCache = Path.Combine(outDir, "depth"), cutCache = Path.Combine(outDir, "cuts");
        Directory.CreateDirectory(outDir);
        var ledger = new StringBuilder();

        var bgmPath = Path.Combine(outDir, "bgm.wav");
        if (!File.Exists(bgmPath))
        {
            var mk = await RunAsync(ff, ["-y", "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "sine=frequency=220:sample_rate=44100:duration=40",
                                         "-f", "lavfi", "-i", "sine=frequency=330:sample_rate=44100:duration=40", "-filter_complex", "[0:a][1:a]amix=inputs=2,volume=0.5", "-ac", "2", bgmPath]);
            Assert.True(mk.Code == 0, mk.Err);
        }

        var project = new PhotoStoryProject { Title = "외관촬영" };
        for (var k = 0; k < photos.Length; k++)
            project.Cards.Add(new PhotoStoryCard { ImagePath = photos[k], Caption = "외관 촬영 컷 " + (k + 1).ToString(Inv) + " — 자막 번인 확인" });
        PhotoStoryStylePresets.Apply(project, PhotoStoryStylePreset.DynamicCf);
        project.BrandOutro = true;
        project.OutroCompany = "PromptFlow";
        project.OutroSlogan = "36차 캐시 원장";
        project.TransitionSfx = false;   // 전환 효과음은 내려받기 의존 — 원장 대상(컷 · 번인 · BGM · 아웃트로) 밖

        var probe = (Func<string, string, CancellationToken, Task<double?>>)Delegate.CreateDelegate(typeof(Func<string, string, CancellationToken, Task<double?>>),
            typeof(GpuEncodeRunner).GetMethod("ProbeDurationAsync", BindingFlags.NonPublic | BindingFlags.Static)!);
        var gpu = new GpuEncodeRunner(new HardwareAccelDetector(() => ff), null, enabled: Environment.GetEnvironmentVariable("PFS_BENCH_NVENC") != "0", probe);
        var cutCalls = new System.Collections.Concurrent.ConcurrentQueue<string>();
        FfmpegRunner traced = async (exe, args, c) =>
        {
            var name = Path.GetFileName(args[^1]);
            if (name.StartsWith("photo_", StringComparison.Ordinal))
            {
                var layers = "ellipse";
                for (var i = 0; i < args.Count; i++)
                {
                    if (args[i].Contains("split=3[pdb][pdn][pdf]", StringComparison.Ordinal)) { layers = "split=3"; break; }
                    if (args[i].Contains("split=2[pdb][pdf]", StringComparison.Ordinal)) { layers = "split=2"; break; }
                }
                cutCalls.Enqueue(name + ":" + layers);
            }
            return await gpu.RunAsync(exe, args, c);
        };

        async Task<(PhotoStoryResult Result, Dictionary<string, int> Added, string[] Rendered)> RenderAsync(string tag)
        {
            while (cutCalls.TryDequeue(out _)) { }
            var before = Snapshot(cutCache);
            FFmpegVideoStitchService? seen = null;
            var service = new PhotoStoryService(() => ff, traced, outro => seen = new FFmpegVideoStitchService(() => ff, traced, static async (f, v, c) => (await MediaProbeCache.Shared.GetAsync(f, v, c))?.Probe)
            {
                BrandOutroProvider = () => outro,
                DurationProber = static async (f, v, c) => (await MediaProbeCache.Shared.GetAsync(f, v, c))?.DurationSec,
                StreamSpecProber = static async (f, v, c) => (await MediaProbeCache.Shared.GetAsync(f, v, c))?.Spec,
                // 주입 실행기는 합본기의 기본 결선 2개를 끈다 → 앱 기본과 같게 다시 잇는다. 없으면 무손실 아웃트로(아웃트로 캐시)가 돌지 않고,
                // 번인 결과도 '계획 인코더 ≠ 실제 인코더' 로 판정돼 burn_ 항목이 보관되지 않는다(첫 원장 실행에서 burn=0 · outro=0 으로 확인).
                JoinProber = static (f, v, c) => FFmpegVideoStitchService.ProbeOutroJoinAsync(f, v, c),
                SegmentEncodePlanner = gpu.PlanAsync,
            })
            {
                JointAnalyzer = static (f, img, dir, c) => PhotoStoryJointAnalyzer.AnalyzeFileAsync(f, img, dir, c),
                DeliveryProber = static (f, path, c) => PhotoStoryDeliveryGate.ProbeFileAsync(f, path, c),
                DepthMaskProvider = new SidecarDepthMapProvider(depthCache),
                CutCacheDir = cutCache,
            };
            var sw = Stopwatch.StartNew();
            var res = await service.RenderWithProfileAsync(project, Path.Combine(outDir, tag + ".mp4"), new StitchBgm(bgmPath), null, PhotoStoryRenderProfile.MasterFor(project));
            sw.Stop();
            Assert.True(res.Ok, tag + ": " + res.Message);
            var rendered = cutCalls.ToArray();
            Array.Sort(rendered, StringComparer.Ordinal);
            var after = Snapshot(cutCache);
            ledger.Append("== ").Append(tag).Append(' ').Append(sw.Elapsed.TotalSeconds.ToString("0.00", Inv)).Append("s\n");
            ledger.Append("  msg: ").Append(res.Message).Append('\n');
            if (res.Delivery is { } d)
                ledger.Append("  chip: [").Append(d.DepthStateKo).Append(" | ").Append(d.DepthStrengthKo).Append(" | ").Append(d.DepthFallbackReasonKo).Append("] deliverable=").Append(d.IsDeliverable ? "1" : "0").Append('\n');
            ledger.Append("  cut ffmpeg runs(").Append(rendered.Length.ToString(Inv)).Append("): ").Append(string.Join(" ", rendered)).Append('\n');
            ledger.Append("  stitch hits: burn=").Append((seen?.BurnCacheHits ?? -1).ToString(Inv)).Append(" bgma=").Append((seen?.BgmAudioCacheHits ?? -1).ToString(Inv))
                  .Append(" outro=").Append((seen?.OutroCacheHits ?? -1).ToString(Inv)).Append('\n');
            var added = Added(before, after, ledger);
            ledger.Append("  cache totals: ").Append(Totals(after)).Append('\n');
            return (res, added, rendered);
        }

        async Task<string> DepthAsync(LocalDepthModelOptions o, string tag)
        {
            var sw = Stopwatch.StartNew();
            var batch = await DepthMapPipeline.GenerateAllAsync(ff, o, photos, depthCache);
            var line = "== depth " + tag + " modelTag=" + o.ModelTag + " generated model=" + batch.ModelGenerated.ToString(Inv) + " heuristic=" + batch.HeuristicGenerated.ToString(Inv)
                     + " existing=" + batch.Existing.ToString(Inv) + " failed=" + batch.Failed.ToString(Inv) + " " + sw.Elapsed.TotalSeconds.ToString("0.00", Inv) + "s"
                     + (batch.ModelNoteKo.Length > 0 ? " note=" + batch.ModelNoteKo : "");
            ledger.Append(line).Append('\n');
            Assert.Equal(0, batch.Failed);
            return line;
        }

        try
        {
            await DepthAsync(optionsA, "A");
            var r1 = await RenderAsync("r1_cold");
            var r2 = await RenderAsync("r2_same");
            await DepthAsync(optionsB, "B(model swap)");
            var r3 = await RenderAsync("r3_swapped");
            var r4 = await RenderAsync("r4_same");

            // 같은 조건 재렌더 = 새 캐시 항목 0 · 컷 ffmpeg 0회
            Assert.Empty(r2.Rendered);
            Assert.Equal(0, r2.Added.Values.Sum());
            // 모델 교체 = 3레이어 컷만 다시 렌더 → 번인만 새 항목, BGM 마스터 · 아웃트로 항목은 그대로
            Assert.NotEmpty(r3.Rendered);
            Assert.All(r3.Rendered, static s => Assert.EndsWith(":split=3", s, StringComparison.Ordinal));
            Assert.True(r3.Rendered.Length < photos.Length, "모델 교체가 깊이 맵 없는 컷까지 다시 렌더했습니다");
            Assert.Equal(r3.Rendered.Length, r3.Added["cut"]);
            Assert.Equal(1, r3.Added["burn"]);
            Assert.Equal(0, r3.Added["bgma"]);
            Assert.Equal(0, r3.Added["outro"]);
            Assert.Empty(r4.Rendered);
            Assert.Equal(0, r4.Added.Values.Sum());
            Assert.Equal(sourceFiles, Directory.GetFiles(folder).Length);   // 원본 폴더 불변
        }
        finally
        {
            ledger.Append("encoder=").Append(gpu.ActiveEncoder).Append(" gpuRuns=").Append(gpu.GpuRuns.ToString(Inv)).Append(" cpuFallbacks=").Append(gpu.CpuFallbacks.ToString(Inv)).Append('\n');
            File.WriteAllText(Path.Combine(outDir, "ledger.txt"), ledger.ToString());
            _output.WriteLine(ledger.ToString());
        }
    }
}
