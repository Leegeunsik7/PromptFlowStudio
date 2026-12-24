using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PromptFlowStudio.Services.Engines;
using PromptFlowStudio.Services.Render;
using PromptFlowStudio.Services.Storyboard;
using Xunit;

namespace PromptFlowStudio.Tests;

/// <summary>
/// 📸 포토 스토리 37차 — ① 🧠 3레이어 경계 곡선이 선형 램프 → S자(구간 · 중점 그대로 · 반반 섞이는 깊이 폭 축소) ② 상태 칩이 휴리스틱 칸 컷을 사이드카와 구분
/// ③ 선기동한 러너가 표지를 다 받기 전에 죽으면 남은 입력 준비를 멈춤 ④ 러너 단계별 시간 줄(느린 실행의 원인 귀속용).
/// 가짜 실행기 · 순수 함수만 — 실 ffmpeg 는 35차 실 ffmpeg 스위트가 3레이어 그래프를 그대로 렌더한다.
/// </summary>
[Trait("Category", "FastUnit")]
public sealed class PhotoStoryThirtySeventhPassTests : IDisposable
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pfs_photostory_37th_" + Guid.NewGuid().ToString("N"));
    private readonly Xunit.Abstractions.ITestOutputHelper _output;

    public PhotoStoryThirtySeventhPassTests(Xunit.Abstractions.ITestOutputHelper output)
    {
        _output = output;
        Directory.CreateDirectory(_dir);
    }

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

    private static string RepoRoot()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "PromptFlowStudio", "PromptFlowStudio.csproj"))) return d.FullName;
        throw new DirectoryNotFoundException("레포 루트");
    }

    // ───────────── 1. 🧠 3레이어 경계 — S자 곡선 ─────────────

    /// <summary>알파가 5% ~ 95% 사이(두 레이어가 눈에 띄게 섞이는 구간)인 정수 깊이 값의 수.</summary>
    private static int MixedLevels(Func<double, double> alpha)
    {
        var n = 0;
        for (var d = 0; d <= 255; d++)
        {
            var a = alpha(d);
            if (a > 255 * 0.05 && a < 255 * 0.95) n++;
        }
        return n;
    }

    [Fact]
    public void DepthLayerAlpha_IsAnSCurve_WithFlatEnds_SameMidpoint_AndANarrowerMixedBand()
    {
        int lo = MotionFilterCompiler.DepthMidLow, hi = MotionFilterCompiler.DepthMidHigh;
        double A(double d) => MotionFilterCompiler.DepthLayerAlpha(d, lo, hi);
        static double Linear(double d, int low, int high) => Math.Clamp((d - low) * 255.0 / (high - low), 0, 255);

        // 구간 끝 · 중점 = 종전 선형 램프와 같다
        Assert.Equal(0, A(lo), 9);
        Assert.Equal(255, A(hi), 9);
        Assert.Equal(127.5, A((lo + hi) / 2.0), 9);
        // 단조 증가 + 중점 대칭
        for (var d = lo; d < hi; d++) Assert.True(A(d + 1) > A(d), "단조 증가 d=" + d.ToString(Inv));
        for (var k = 0; k <= (hi - lo) / 2; k++) Assert.Equal(255, A(lo + k) + A(hi - k), 9);
        // 구간 끝 기울기 ≈ 0(선형은 1칸에 5) · 가운데는 선형보다 가파르다
        var endStep = A(lo + 1) - A(lo);
        var midStep = A((lo + hi) / 2.0 + 0.5) - A((lo + hi) / 2.0 - 0.5);
        _output.WriteLine("endStep=" + endStep.ToString("0.0000", Inv) + " midStep=" + midStep.ToString("0.0000", Inv));
        Assert.True(endStep < 0.5, "끝 기울기 " + endStep.ToString(Inv));
        Assert.True(midStep > 5.0 * 1.4, "가운데 기울기 " + midStep.ToString(Inv));
        // 반반 섞이는 깊이 폭(알파 5 ~ 95%) — 선형 대비 축소
        int linearBand = MixedLevels(d => Linear(d, lo, hi)), curveBand = MixedLevels(A);
        _output.WriteLine("mixed levels linear=" + linearBand.ToString(Inv) + " curve=" + curveBand.ToString(Inv));
        Assert.Equal(46, linearBand);
        Assert.Equal(38, curveBand);
        // 범위 밖 · 퇴화 구간
        Assert.Equal(0, A(-10), 9);
        Assert.Equal(255, A(999), 9);
        Assert.Equal(255, MotionFilterCompiler.DepthLayerAlpha(90, 90, 90), 9);
        Assert.Equal(0, MotionFilterCompiler.DepthLayerAlpha(89, 90, 90), 9);
    }

    [Fact]
    public void ThreeLayerGraph_UsesTheSCurveForBothBands_AndOtherGraphsAreUntouched()
    {
        const string chain = "movie=filename=d.png,format=gray,scale=1920:1080";
        var dual = new StillMotionStyle(true, false) { DualLayer = true };
        var two = MotionFilterCompiler.CompileStill("parallax", 1920, 1080, 24, 3.0, 0.5, 0.5, dual with { DepthMaskChain = chain })!;
        var three = MotionFilterCompiler.CompileStill("parallax", 1920, 1080, 24, 3.0, 0.5, 0.5, dual with { DepthMaskChain = chain, DepthLayers = 3 })!;
        var ellipse = MotionFilterCompiler.CompileStill("parallax", 1920, 1080, 24, 3.0, 0.5, 0.5, dual)!;

        Assert.Contains("lut=y='" + MotionFilterCompiler.DepthLayerAlphaExpr(MotionFilterCompiler.DepthMidLow, MotionFilterCompiler.DepthMidHigh) + "',gblur=", three);
        Assert.Contains("lut=y='" + MotionFilterCompiler.DepthLayerAlphaExpr(MotionFilterCompiler.DepthFgLow, MotionFilterCompiler.DepthFgHigh) + "',gblur=", three);
        Assert.Equal(2, three.Split("lut=y='255*pow(clip((val-").Length - 1);
        Assert.DoesNotContain("*255/51,0,255)", three);                                // 종전 선형 램프 식은 남지 않는다
        Assert.StartsWith("split=3[pdb][pdn][pdf];", three);
        // 2레이어(사이드카 · 휴리스틱) · 타원 그래프에는 구간 곡선이 없다 = 그 컷들의 캐시 키는 그대로
        Assert.DoesNotContain("lut=y=", two);
        Assert.DoesNotContain("lut=y=", ellipse);
    }

    // ───────────── 2. 🧠 상태 칩 — 휴리스틱 칸을 사이드카와 구분 ─────────────

    [Fact]
    public void DepthState_NamesHeuristicCuts_ApartFromSidecarCuts_AndKeepsLegacyWordingWithoutThem()
    {
        var report = new PhotoStoryDeliveryReport(true, PhotoStoryDeliveryIssue.None, "요약");
        (string Text, string Level) State(PhotoStoryDepthSource source, int maps, int fallbacks, int model, int heuristic)
        {
            var r = PhotoStoryDeliveryGate.WithDepthState(report, source, true, maps, fallbacks, model, heuristic);
            Assert.Equal("요약", r.SummaryKo);
            return (r.DepthStateKo, r.DepthStateLevel);
        }
        Assert.Equal(("모델 3레이어 3컷 · 사이드카 2컷", "ok"), State(PhotoStoryDepthSource.Sidecar, 5, 0, 3, 0));           // 휴리스틱 없음 = 36차 문구 그대로
        Assert.Equal(("모델 3레이어 3컷 · 사이드카 1컷 · 휴리스틱 1컷", "ok"), State(PhotoStoryDepthSource.Sidecar, 5, 0, 3, 1));
        Assert.Equal(("모델 3레이어 3컷 · 휴리스틱 2컷", "ok"), State(PhotoStoryDepthSource.Sidecar, 5, 0, 3, 2));
        Assert.Equal(("모델 3레이어 3컷 · 휴리스틱 2컷", "ok"), State(PhotoStoryDepthSource.Sidecar, 5, 0, 3, 9));           // 나머지 컷 수를 넘지 않는다
        Assert.Equal(("휴리스틱 5컷", "ok"), State(PhotoStoryDepthSource.Sidecar, 5, 0, 0, 5));                             // 모델 없음 · 전부 휴리스틱 = '사이드카' 로 읽히지 않는다
        Assert.Equal(("사이드카 3컷 · 휴리스틱 2컷 · 타원 대체 1컷", "info"), State(PhotoStoryDepthSource.Sidecar, 5, 1, 0, 2));
        Assert.Equal(("사이드카 5컷", "ok"), State(PhotoStoryDepthSource.Sidecar, 5, 0, 0, -3));
        Assert.Equal(("모델 3레이어 5컷", "ok"), State(PhotoStoryDepthSource.Sidecar, 5, 0, 5, 4));                         // 전부 모델이면 휴리스틱 칸은 실리지 않았다
        Assert.Equal(("실측 5컷", "ok"), State(PhotoStoryDepthSource.Measured, 5, 0, 0, 2));                                // 실측 공급자 = 칸 구분 없음(종전)
        Assert.Equal(("타원 마스크(사이드카 없음)", "info"), State(PhotoStoryDepthSource.Sidecar, 0, 0, 0, 3));

        // 31차 강도 · 사유 보조 문구는 그대로
        var mixed = PhotoStoryDeliveryGate.WithDepthState(report, PhotoStoryDepthSource.Sidecar, true, 4, new DepthMaskDiagnostics(), 5, 2, 1);
        Assert.Equal(("모델 3레이어 2컷 · 사이드카 1컷 · 휴리스틱 1컷", "ok", "분리 강 4컷 · 폴백 약 1컷", "사이드카 없음 1컷"),
            (mixed.DepthStateKo, mixed.DepthStateLevel, mixed.DepthStrengthKo, mixed.DepthFallbackReasonKo));
        Assert.Equal("휴리스틱", PhotoStoryDeliveryGate.HeuristicLabelKo);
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

    /// <summary>패럴랙스 사진 <paramref name="n"/>장 — 컷마다 모델 칸 · 휴리스틱 칸 · 사진 옆 사이드카 깊이 맵을 골라 둔다(없으면 타원).</summary>
    private (PhotoStoryProject Project, string DepthCache) Rig(string tag, int n, int[] modelCuts, int[] heuristicCuts, int[] sidecarCuts)
    {
        var cache = Path.Combine(_dir, tag + "_depth");
        Directory.CreateDirectory(cache);
        var p = new PhotoStoryProject { Title = "37차 " + tag, BrandOutro = false, TransitionSfx = false, AutoColorHarmonize = false, SubjectFraming = false, DualLayerParallax = true };
        for (var i = 0; i < n; i++)
        {
            var photo = Text(Path.Combine(tag, "IMG_" + i.ToString(Inv) + ".jpg"), tag + "-photo-" + i.ToString(Inv));
            p.Cards.Add(new PhotoStoryCard { ImagePath = photo, MotionKey = "parallax", DurationSec = 3 });
            if (Array.IndexOf(modelCuts, i) >= 0) File.WriteAllBytes(DepthSidecarStore.ModelCachePathFor(cache, photo)!, PhotoStoryEleventhPassTests.Png(112, 86));
            if (Array.IndexOf(heuristicCuts, i) >= 0) File.WriteAllBytes(DepthSidecarStore.CachePathFor(cache, photo)!, PhotoStoryEleventhPassTests.Png(112, 84));
            if (Array.IndexOf(sidecarCuts, i) >= 0) File.WriteAllBytes(Path.ChangeExtension(photo, null) + ".depth.png", PhotoStoryEleventhPassTests.Png(112, 84));
        }
        return (p, cache);
    }

    [Fact]
    public async Task Render_Chip_CountsModelSidecarAndHeuristicCutsSeparately()
    {
        // 컷 0 · 1 = 모델 칸 · 컷 2 = 휴리스틱 칸 · 컷 3 = 사진 옆 사이드카 · 컷 4 = 깊이 맵 없음(타원)
        var (p, cache) = Rig("mix", 5, modelCuts: [0, 1], heuristicCuts: [1, 2], sidecarCuts: [3]);
        var calls = new List<string[]>();
        var r = await new PhotoStoryService(() => "ffmpeg", Recorder(calls), Stitcher(Recorder(calls))) { DepthMaskProvider = new SidecarDepthMapProvider(cache) }
            .RenderAsync(p, Path.Combine(_dir, "mix_out", "o.mp4"), null, null);
        Assert.True(r.Ok, r.Message);
        Assert.NotNull(r.Delivery);
        _output.WriteLine("mix chip=" + r.Delivery!.DepthStateKo + " | " + r.Delivery.DepthStrengthKo + " | " + r.Delivery.DepthFallbackReasonKo);
        Assert.Equal("모델 3레이어 2컷 · 사이드카 1컷 · 휴리스틱 1컷", r.Delivery.DepthStateKo);
        Assert.Equal(2, calls.Count(static a => a.Any(static s => s.Contains("split=3[pdb][pdn][pdf]", StringComparison.Ordinal))));   // 칩의 '모델 3레이어 2컷' = 실제 split=3 그래프 수
        Assert.Contains("🧠 깊이 맵 2.5D 4컷(모델 3레이어 2컷 · 사이드카·휴리스틱 2레이어 2컷)", r.Message, StringComparison.Ordinal);   // 완료 문구는 36차 그대로

        // 모델 없음 · 전부 휴리스틱 = 칩이 '사이드카' 라고 하지 않는다
        var (h, hCache) = Rig("heur", 2, modelCuts: [], heuristicCuts: [0, 1], sidecarCuts: []);
        var hCalls = new List<string[]>();
        var hr = await new PhotoStoryService(() => "ffmpeg", Recorder(hCalls), Stitcher(Recorder(hCalls))) { DepthMaskProvider = new SidecarDepthMapProvider(hCache) }
            .RenderAsync(h, Path.Combine(_dir, "heur_out", "o.mp4"), null, null);
        Assert.True(hr.Ok, hr.Message);
        _output.WriteLine("heur chip=" + hr.Delivery!.DepthStateKo);
        Assert.Equal("휴리스틱 2컷", hr.Delivery.DepthStateKo);

        // 사진 옆 사이드카만 = 종전 문구 그대로
        var (s, sCache) = Rig("side", 2, modelCuts: [], heuristicCuts: [], sidecarCuts: [0, 1]);
        var sCalls = new List<string[]>();
        var sr = await new PhotoStoryService(() => "ffmpeg", Recorder(sCalls), Stitcher(Recorder(sCalls))) { DepthMaskProvider = new SidecarDepthMapProvider(sCache) }
            .RenderAsync(s, Path.Combine(_dir, "side_out", "o.mp4"), null, null);
        Assert.True(sr.Ok, sr.Message);
        Assert.Equal("사이드카 2컷", sr.Delivery!.DepthStateKo);
    }

    // ───────────── 3. 🧠 선기동 러너가 먼저 죽으면 남은 입력 준비를 멈춘다 ─────────────

    private LocalDepthModelOptions Options()
        => new(Text("venv/python.exe", "py"), Text("depth_anything_v2.py", "# runner"), Text("model.onnx", "onnx-v1"));

    [Fact]
    public async Task Overlap_StopsPreparingInputs_OnceTheEarlyRunnerHasAlreadyExited()
    {
        var photos = new[] { Text("g/a.jpg", "photo-a"), Text("g/b.jpg", "photo-b"), Text("g/c.jpg", "photo-c"), Text("g/d.jpg", "photo-d") };
        var cache = Path.Combine(_dir, "g-depth");
        var o = Options();
        Assert.True(o.OverlapInputPrep);

        // 러너 = 뜨자마자 종료 코드 실패(모델 로드 실패와 같은 모양). 입력 준비는 러너가 끝난 뒤에야 첫 장을 마친다
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var prepCalls = 0;
        FfmpegRunner slowPrep = async (_, args, ct) =>
        {
            Interlocked.Increment(ref prepCalls);
            await exited.Task.WaitAsync(TimeSpan.FromSeconds(30), ct);
            await Task.Delay(300, ct);   // 러너 작업이 완료 상태로 바뀔 여유
            File.WriteAllBytes(args[^1], PhotoStoryThirtyFifthPassTests.TinyPng());
            return true;
        };
        var dead = await LocalDepthModelGenerator.GenerateAllAsync("ffmpeg", o, photos, cache, (_, _, _) => { exited.TrySetResult(); return Task.FromResult(false); }, slowPrep);
        _output.WriteLine("dead runner: prepCalls=" + prepCalls.ToString(Inv) + " batch=" + dead);
        Assert.Equal((0, 0, 4, "깊이 모델 실행 실패(종료 코드)"), (dead.Generated, dead.Existing, dead.Failed, dead.NoteKo));   // 사유 = 러너 결과(입력 준비 실패가 아니다)
        Assert.InRange(prepCalls, 0, 1);                                               // 4장 중 많아야 1장만 준비(종전 = 4장 전부)
        Assert.False(Directory.Exists(cache) && Directory.GetFiles(cache).Length > 0);

        // 러너가 살아 있으면 종전과 같다 — 전부 준비 · 전부 생성
        var calls = 0;
        DepthModelRunner alive = async (_, args, ct) =>
        {
            var a = args.ToArray();
            foreach (var line in await File.ReadAllLinesAsync(a[Array.IndexOf(a, "--manifest") + 1], ct))
            {
                var parts = line.Split('\t');
                while (!File.Exists(parts[0] + LocalDepthModelGenerator.ReadySuffix) && !File.Exists(parts[0] + LocalDepthModelGenerator.SkipSuffix)) await Task.Delay(5, ct);
                if (File.Exists(parts[0] + LocalDepthModelGenerator.ReadySuffix)) File.WriteAllBytes(parts[1], PhotoStoryThirtyFifthPassTests.TinyPng(7));
            }
            return true;
        };
        var ok = await LocalDepthModelGenerator.GenerateAllAsync("ffmpeg", o, photos, cache, alive,
            (_, args, _) => { Interlocked.Increment(ref calls); File.WriteAllBytes(args[^1], PhotoStoryThirtyFifthPassTests.TinyPng()); return Task.FromResult(true); });
        Assert.Equal((4, 0, 0, ""), (ok.Generated, ok.Existing, ok.Failed, ok.NoteKo));
        Assert.Equal(4, calls);
    }

    // ───────────── 4. 🧠 러너 단계별 시간 줄 ─────────────

    [Fact]
    public void RunnerTiming_IsTheLastTimingLine_AndTheScriptPrintsThatContract()
    {
        Assert.Equal("PFS_DEPTH TIMING ", LocalDepthModelGenerator.TimingPrefix);
        Assert.Equal(12.0, LocalDepthModelGenerator.SlowRunnerSec);
        const string line = "import=0.61 session=0.84 wait=1.20 first=1.33 rest=0.52 total=4.71 jobs=9";
        Assert.Equal(line, LocalDepthModelGenerator.ExtractRunnerTiming("PFS_DEPTH RUNNER v1 provider=CUDAExecutionProvider\r\nPFS_DEPTH DONE ok=9 total=9\r\nPFS_DEPTH TIMING " + line + "\r\n"));
        Assert.Equal(line, LocalDepthModelGenerator.ExtractRunnerTiming("PFS_DEPTH TIMING import=9 total=9 jobs=1\nPFS_DEPTH TIMING " + line));   // 마지막 줄
        Assert.Equal("", LocalDepthModelGenerator.ExtractRunnerTiming("PFS_DEPTH ERROR model load failed: x\n"));
        Assert.Equal("", LocalDepthModelGenerator.ExtractRunnerTiming(""));
        Assert.Equal("", LocalDepthModelGenerator.ExtractRunnerTiming(null));

        // 러너 스크립트가 같은 접두사 · 같은 칸으로 찍는다(C# 쪽과 규약이 어긋나면 느린 실행 기록이 '단계 기록 없음' 이 된다)
        var script = File.ReadAllText(Path.Combine(RepoRoot(), "scripts", "depth_anything_v2.py"));
        Assert.Contains("log(\"" + LocalDepthModelGenerator.TimingPrefix + "import=%.2f session=%.2f wait=%.2f first=%.2f rest=%.2f total=%.2f jobs=%d\"", script, StringComparison.Ordinal);
        Assert.Contains("--wait-inputs", script, StringComparison.Ordinal);
    }
}
