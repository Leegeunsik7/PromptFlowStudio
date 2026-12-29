using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using PromptFlowStudio.Services.AI;
using PromptFlowStudio.Services.Engines;
using PromptFlowStudio.Services.Export;
using PromptFlowStudio.Services.Render;
using PromptFlowStudio.Services.Storyboard;
using PromptFlowStudio.ViewModels;
using Xunit;

namespace PromptFlowStudio.Tests;

/// <summary>
/// 🧪 프롬프트 3종 블라인드 평가 원장(opt-in · 실 ffmpeg) — 결이 다른 요청 3개를 앱 화면 순서(사진 · 자막 → 🎛 스타일 → BGM → ✨ 리듬 배치(비트 스냅) → 🚀 본 렌더)
/// 그대로 <see cref="PhotoStoryViewModel"/> 로 구동해 카메라/이징 · 깊이 경계 · 자막-비트 호흡 · 덕킹/선형을 계측하고, 문구/톤만 바꾼 재렌더의 캐시 적중 · 벽시계를 기록한다.
/// 채점 기준은 렌더 전에 고정(원장 머리말). 환경변수 <c>PFS_FFMPEG</c> · <c>PFS_EVAL_PHOTOS</c> · <c>PFS_EVAL_OUT</c>(비어 있어야 콜드) · 선택 <c>PFS_EVAL_DEPTH</c>(깊이 맵 캐시 · 읽기만)가 없으면 건너뜀.
/// </summary>
[Collection("SerialHeavyFfmpeg")]
public sealed class PhotoStoryPromptEvalRealFfmpegTests
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private const double Fps = MotionFilterCompiler.StandardFps;
    private readonly Xunit.Abstractions.ITestOutputHelper _output;

    public PhotoStoryPromptEvalRealFfmpegTests(Xunit.Abstractions.ITestOutputHelper output) => _output = output;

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

    private static string F(double v, string fmt = "0.00") => double.IsFinite(v) ? v.ToString(fmt, Inv) : "n/a";

    private static bool IsWhip(PhotoStoryCard c) => string.Equals(c.MotionKey, CinematicMotionPresets.WhipPan.Key, StringComparison.OrdinalIgnoreCase);

    /// <summary>계획 컷 경계(초) — 비트 스냅과 같은 규칙(휩 팬 겹침 0.30초 · 다음이 휩 팬이면 겹침 한가운데).</summary>
    internal static double[] PlannedBounds(IReadOnlyList<PhotoStoryCard> cards)
    {
        var n = cards.Count;
        var b = new double[n];
        double el = 0;
        for (var k = 0; k < n; k++)
        {
            if (k > 0 && IsWhip(cards[k])) el -= MotionFilterCompiler.WhipPanTransitionSec;
            var lead = k + 1 < n && IsWhip(cards[k + 1]) ? MotionFilterCompiler.WhipPanHalfSec : 0;
            el += MotionFilterCompiler.StillFrameCount(PhotoStoryComposer.ClampDuration(cards[k].DurationSec), Fps) / Fps;
            b[k] = el - lead;
        }
        return b;
    }

    private static List<(double A, double B, string Text)> Srt(string path)
    {
        var list = new List<(double, double, string)>();
        if (!File.Exists(path)) return list;
        static double Sec(string g) => TimeSpan.ParseExact(g, @"hh\:mm\:ss\,fff", Inv).TotalSeconds;
        foreach (Match m in Regex.Matches(File.ReadAllText(path).Replace("\r\n", "\n"), @"(\d\d:\d\d:\d\d,\d\d\d) --> (\d\d:\d\d:\d\d,\d\d\d)\n(.*?)(?:\n\n|\n?$)", RegexOptions.Singleline))
            list.Add((Sec(m.Groups[1].Value), Sec(m.Groups[2].Value), m.Groups[3].Value.Replace('\n', ' ').Trim()));
        return list;
    }

    private static List<(double T, double M)> Momentary(string err)
    {
        var list = new List<(double, double)>();
        foreach (Match m in Regex.Matches(err, @"t:\s*([0-9.]+)\s+TARGET:[^M]*M:\s*(-?[0-9.]+|-inf)"))
            if (double.TryParse(m.Groups[2].Value, NumberStyles.Float, Inv, out var v)) list.Add((double.Parse(m.Groups[1].Value, Inv), v));
        return list;
    }

    private static double PowerMean(IEnumerable<double> lufs)
    {
        double sum = 0; var n = 0;
        foreach (var m in lufs) if (m > -70) { sum += Math.Pow(10, m / 10); n++; }
        return n == 0 ? double.NaN : 10 * Math.Log10(sum / n);
    }

    private static double Avg(double[] d, int from, int to)
    {
        from = Math.Max(0, from); to = Math.Min(d.Length, to);
        if (to <= from) return double.NaN;
        double s = 0;
        for (var i = from; i < to; i++) s += d[i];
        return s / (to - from);
    }

    private sealed record PromptSpec(string Tag, string Prompt, int[] Photos, string[] Captions, PhotoStoryStylePreset Preset, string BgmId, bool BrandOutro, bool PresetAfterArrange, double TargetSec = 0);

    /// <summary>
    /// 📐 49차 — 사진 띠 점유(0..1): 프레임 <paramref name="frame"/> 의 상단 60%(자막 밖)를 회색조 소벨 에지로 바꿔 열 480개 평균 →
    /// <see cref="BandSpanFraction"/>(51차 — 이동 평균 없이 원 열 값). 파일 · 측정 실패 = NaN.
    /// </summary>
    internal static async Task<double> BandOccupancyAsync(string ff, string mp4, int frame, string raw)
    {
        const int Cols = 480;
        if (!File.Exists(mp4)) return double.NaN;
        var r = await RunAsync(ff, ["-hide_banner", "-loglevel", "error", "-y", "-i", mp4, "-vf", "select='eq(n\\," + frame.ToString(Inv) + ")',crop=iw:ih*6/10:0:0,format=gray,sobel,scale=" + Cols.ToString(Inv) + ":1:flags=area",
            "-frames:v", "1", "-f", "rawvideo", "-pix_fmt", "gray", raw]);
        if (r.Code != 0 || !File.Exists(raw)) return double.NaN;
        var px = await File.ReadAllBytesAsync(raw);
        return px.Length < Cols ? double.NaN : BandSpanFraction(px.AsSpan(0, Cols));
    }

    /// <summary>
    /// 📐 51차 — 열 에지 프로필 → 띠 폭(0..1): 하위 10% 값(흐린 배경)과 상위 10% 값 사이 30% 문턱보다 큰 첫 열 ~ 끝 열 범위 ÷ 열 수.
    /// 흐린 배경(시그마 48)은 에지가 거의 없고, 눈송이 점은 세로 648행 평균에서 이미 0 으로 희석되므로 열 방향 평활이 필요 없다.
    /// 띠 경계는 1~2열 폭의 밝기 단차라 <paramref name="smoothRadius"/> 열 이동 평균(49~50차 = 2)이 값을 1/5 로 깎아, 경계 안쪽이 매끈한 패널이면
    /// (eval48 p3 IMG_1654 오른쪽 경계 22 · 34 → 11.2 &lt; 문턱) 범위 끝이 경계가 아닌 마지막 질감 열에 걸려 띠가 과소 측정됐다. 기본 0 = 원 열 값.
    /// 값 없음 · 평평한 프로필 = NaN.
    /// </summary>
    internal static double BandSpanFraction(ReadOnlySpan<byte> px, int smoothRadius = 0)
    {
        var n = px.Length;
        if (n < 10) return double.NaN;
        var sm = new double[n];
        var rad = Math.Max(0, smoothRadius);
        for (var x = 0; x < n; x++)
        {
            double s = 0; var c = 0;
            for (var j = Math.Max(0, x - rad); j <= Math.Min(n - 1, x + rad); j++) { s += px[j]; c++; }
            sm[x] = s / c;
        }
        var sorted = (double[])sm.Clone();
        Array.Sort(sorted);
        double lo = sorted[n / 10], hi = sorted[n * 9 / 10];
        if (!(hi > lo)) return double.NaN;
        var t = lo + 0.3 * (hi - lo);
        int first = -1, last = -1;
        for (var x = 0; x < n; x++) if (sm[x] > t) { if (first < 0) first = x; last = x; }
        return first < 0 ? double.NaN : (last - first + 1) / (double)n;
    }

    private static string Kind(string fileName)
        => fileName.StartsWith(PhotoStoryCutCache.BurnPrefix, StringComparison.Ordinal) ? "burn"
         : fileName.StartsWith(PhotoStoryCutCache.BgmAudioPrefix, StringComparison.Ordinal) ? "bgma"
         : fileName.StartsWith(PhotoStoryCutCache.OutroPrefix, StringComparison.Ordinal) ? "outro"
         : fileName.StartsWith(PhotoStoryCutCache.EdgePrefix, StringComparison.Ordinal) ? "edge"
         : fileName.EndsWith(PhotoStoryCutCache.SegmentExtension, StringComparison.Ordinal) ? "segment"
         : "cut";

    private static SortedSet<string> Snapshot(string dir)
    {
        var set = new SortedSet<string>(StringComparer.Ordinal);
        if (!Directory.Exists(dir)) return set;
        foreach (var f in Directory.GetFiles(dir))
        {
            var name = Path.GetFileName(f);
            if (name.EndsWith(PhotoStoryCutCache.Extension, StringComparison.Ordinal) || name.EndsWith(PhotoStoryCutCache.SegmentExtension, StringComparison.Ordinal)) set.Add(name);
        }
        return set;
    }

    [Fact]
    public async Task Tool_PromptBlindEval_ThreePrompts_RerenderLedger()
    {
        var ff = Environment.GetEnvironmentVariable("PFS_FFMPEG");
        var folder = Environment.GetEnvironmentVariable("PFS_EVAL_PHOTOS");
        var outDir = Environment.GetEnvironmentVariable("PFS_EVAL_OUT");
        if (string.IsNullOrWhiteSpace(ff) || !File.Exists(ff) || string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder) || string.IsNullOrWhiteSpace(outDir)) return;   // opt-in
        var depthDir = Environment.GetEnvironmentVariable("PFS_EVAL_DEPTH");
        var photos = Directory.GetFiles(folder)
            .Where(static f => f.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase))
            .OrderBy(static f => f, StringComparer.OrdinalIgnoreCase).ToArray();
        Assert.True(photos.Length >= 9, "사진 9장 필요: " + photos.Length.ToString(Inv));
        Directory.CreateDirectory(outDir);
        var cutCache = Path.Combine(outDir, "cuts");
        var ledgerPath = Path.Combine(outDir, "eval_ledger.txt");
        var ledger = new StringBuilder();
        void L(string line) { ledger.Append(line).Append('\n'); File.WriteAllText(ledgerPath, ledger.ToString()); }

        L("# 채점 기준(렌더 전 고정)");
        L("#  A 카메라/이징: 컷 내부 속도(160x56 회색 프레임 차 평균 · 자막 영역 제외 상단 70%) — 머리/꼬리/중간 · 정지 프레임(<25% 평균) · 요동(|Δ속도|/평균) · 프롬프트 간 속도 대비(CF/클로즈업 ≥1.5 = 톤 분리)");
        L("#  B 깊이 경계·잔상: 이중 레이어 컷 끝 프레임(변위 최대) 육안 — 후광 · 늘어짐 · 이중 윤곽 · 마스크 경계 떨림");
        L("#  B 세로 사진 띠(49차): 세로 사진 컷 한가운데 프레임 · 상단 60% 열별 소벨 에지 → 흐린 배경보다 뚜렷한 열 범위 ÷ 폭(점유 · 51차 열 평활 없음 = 경계 단차까지) · 선택 PFS_EVAL_BASELINE(이전 원장 폴더 · 읽기만) 같은 프레임 대비");
        var baselineDir = Environment.GetEnvironmentVariable("PFS_EVAL_BASELINE");
        if (string.IsNullOrWhiteSpace(baselineDir) || !Directory.Exists(baselineDir)) baselineDir = null;
        var portraitBands = new List<(string Tag, double New, double Old)>();
        L("#  C 자막-비트 호흡: 컷 경계 실측(프레임 차 최대) vs 비트 오차 · 자막 시작 = 경계 일치 · CPS(공백 제외 글자/초) · 자막 사이 쉼(초)");
        L("#  D 덕킹/선형: loudnorm linear=true · −14 LUFS(±0.5) · TP ≤ −1.0 · 자막 구간 vs 비자막 구간 BGM 차(부분 자막 ≥ 6 dB)");

        var bgmLib = new BuiltInBgmLibraryService(Path.Combine(outDir, "bgm"), () => ff, null);
        var sfxDir = Path.Combine(outDir, "sfx");
        Func<CancellationToken, Task<TransitionSfxClip?>> sfx = _ => Task.FromResult(AudioSfxEngine.EnsureBuiltInTransitionSfx(sfxDir) is { } p ? new TransitionSfxClip(p, null, "내장 합성 효과음") : null);

        var probe = (Func<string, string, CancellationToken, Task<double?>>)Delegate.CreateDelegate(typeof(Func<string, string, CancellationToken, Task<double?>>),
            typeof(GpuEncodeRunner).GetMethod("ProbeDurationAsync", BindingFlags.NonPublic | BindingFlags.Static)!);
        var gpu = new GpuEncodeRunner(new HardwareAccelDetector(() => ff), null, enabled: true, probe);
        var cutRuns = 0;
        var loudnorms = new List<string>();
        var limiterSeen = 0;
        FfmpegRunner traced = async (exe, args, c) =>
        {
            if (Path.GetFileName(args[^1]).StartsWith("photo_", StringComparison.Ordinal)) Interlocked.Increment(ref cutRuns);
            for (var i = 0; i < args.Count; i++)
            {
                if (args[i].Contains(FFmpegVideoStitchService.MasterTruePeakGuardFilter, StringComparison.Ordinal)) Interlocked.Increment(ref limiterSeen);
                for (var at = args[i].IndexOf("loudnorm=", StringComparison.Ordinal); at >= 0; at = args[i].IndexOf("loudnorm=", at + 1, StringComparison.Ordinal))
                {
                    var end = args[i].IndexOfAny([',', '[', ';'], at);
                    lock (loudnorms) loudnorms.Add(end < 0 ? args[i][at..] : args[i][at..end]);
                }
            }
            return await gpu.RunAsync(exe, args, c);
        };
        var measures = new List<string>();
        var measureCount = 0;
        long measureTicks = 0;
        var diag = Environment.GetEnvironmentVariable("PFS_EVAL_DIAG") == "1";   // 진단 패스는 제품이 하지 않는 측정 — 시간 표에 섞이지 않게 기본 끔
        // 🧯 52차 — 옵트인 컷 동시 렌더 상한(커밋 여유가 낮은 PC · 미지정/0 = 앱과 같은 부하 가드). 컷 출력은 같고 시간만 달라진다(원장 머리말에 기록)
        var cutLimit = int.TryParse(Environment.GetEnvironmentVariable("PFS_EVAL_CUT_LIMIT"), NumberStyles.Integer, Inv, out var cl) && cl > 0 ? cl : 0;
        if (cutLimit > 0) L("# PFS_EVAL_CUT_LIMIT=" + cutLimit.ToString(Inv) + " (컷 동시 렌더 고정 · 부하 가드 끔 → 시간 열은 기본 실행과 비교 불가)");
        FFmpegVideoStitchService.FfmpegLoudnessProber prober = async (f, measureArgs, c) =>
        {
            var msw = Stopwatch.StartNew();
            var r = await RunAsync(f, measureArgs);
            msw.Stop();
            Interlocked.Increment(ref measureCount);
            Interlocked.Add(ref measureTicks, msw.Elapsed.Ticks);
            var m = r.Code == 0 ? FFmpegVideoStitchService.ParseMeasuredLoudness(r.Err) : null;
            var g = string.Join(" ", measureArgs);
            var vols = string.Join("/", Regex.Matches(g, @"asetpts=PTS-STARTPTS,volume=([0-9.]+),afade=t=in:st=0:d=").Select(x => x.Groups[1].Value));
            lock (measures) measures.Add("measure " + msw.Elapsed.TotalMilliseconds.ToString("0", Inv) + " ms vols=" + (vols.Length > 0 ? vols : "-") + " I=" + (m?.InputI.ToString("0.##", Inv) ?? "n/a") + " TP=" + (m?.InputTp.ToString("0.##", Inv) ?? "n/a")
                + " LRA=" + (m?.InputLra.ToString("0.##", Inv) ?? "n/a") + " holds=" + (m is null ? "n/a" : FFmpegVideoStitchService.LinearLoudnessHolds(m).ToString()) + " trim=" + (m is null ? "n/a" : FFmpegVideoStitchService.SfxLinearTrimDb(m).ToString("0.0", Inv)));
            if (diag && m is not null && g.Contains(",volume=0.8,afade", StringComparison.Ordinal) && !FFmpegVideoStitchService.LinearLoudnessHolds(m))
            {
                // 진단 전용 — 효과음 볼륨 0(베드 단독)으로 같은 측정
                var bedArgs = measureArgs.Select(a => a.Replace(",volume=0.8,afade", ",volume=0,afade", StringComparison.Ordinal)).ToArray();
                var rb = await RunAsync(f, bedArgs);
                var mb = rb.Code == 0 ? FFmpegVideoStitchService.ParseMeasuredLoudness(rb.Err) : null;
                lock (measures) measures.Add("diag bed-only I=" + (mb?.InputI.ToString("0.##", Inv) ?? "n/a") + " TP=" + (mb?.InputTp.ToString("0.##", Inv) ?? "n/a") + " LRA=" + (mb?.InputLra.ToString("0.##", Inv) ?? "n/a")
                    + " holds=" + (mb is null ? "n/a" : FFmpegVideoStitchService.LinearLoudnessHolds(mb).ToString()));
            }
            return m;
        };
        var stitchers = new List<FFmpegVideoStitchService>();
        var service = new PhotoStoryService(() => ff, traced, outro =>
        {
            var s = new FFmpegVideoStitchService(() => ff, traced, static async (f, v, c) => (await MediaProbeCache.Shared.GetAsync(f, v, c))?.Probe)
            {
                BrandOutroProvider = () => outro,
                DurationProber = static async (f, v, c) => (await MediaProbeCache.Shared.GetAsync(f, v, c))?.DurationSec,
                StreamSpecProber = static async (f, v, c) => (await MediaProbeCache.Shared.GetAsync(f, v, c))?.Spec,
                JoinProber = static (f, v, c) => FFmpegVideoStitchService.ProbeOutroJoinAsync(f, v, c),
                SegmentEncodePlanner = gpu.PlanAsync,
                LoudnessProber = prober,
            };
            lock (stitchers) stitchers.Add(s);
            return s;
        })
        {
            JointAnalyzer = static (f, img, dir, c) => PhotoStoryJointAnalyzer.AnalyzeFileAsync(f, img, dir, c),
            BeatAnalyzer = static (f, audio, c) => AudioBeatDetector.AnalyzeFileAsync(f, audio, null, c),
            DeliveryProber = static (f, path, c) => PhotoStoryDeliveryGate.ProbeFileAsync(f, path, c),
            LoadSampler = RenderLoadGovernor.Sample,
            PrewarmClipProbes = true, PrerenderAtmosphereLayers = true, VideoEdgeDissolve = true,
            CutCacheDir = cutCache,
            DepthMaskProvider = new SidecarDepthMapProvider(string.IsNullOrWhiteSpace(depthDir) ? null : depthDir),
            CutRenderLimit = cutLimit,
        };

        async Task<PhotoStoryViewModel> BuildAsync(PromptSpec p)
        {
            var vm = new PhotoStoryViewModel(service, bgmLib, sfx);
            Assert.Equal(p.Photos.Length, vm.AddPhotos(p.Photos.Select(i => photos[i]).ToArray()));
            for (var i = 0; i < p.Captions.Length; i++) vm.SetCaption(i, p.Captions[i]);
            if (!p.PresetAfterArrange && p.Preset != PhotoStoryStylePreset.Custom) Assert.True(vm.ApplyStylePreset(p.Preset));
            vm.Project.BgmId = p.BgmId;
            vm.Project.TargetSeconds = p.TargetSec;   // 🎯 46차 — 요청에 길이가 있으면(p1 "15초") 리듬 배치에 목표 길이로
            vm.NotifyOptionsChanged();
            Assert.True(await vm.AutoArrangeRhythmAsync());
            var arrangeNote = vm.Status;
            if (p.PresetAfterArrange && p.Preset != PhotoStoryStylePreset.Custom) Assert.True(vm.ApplyStylePreset(p.Preset));
            vm.Project.BrandOutro = p.BrandOutro;
            if (p.BrandOutro) { vm.Project.OutroCompany = "PromptFlow"; vm.Project.OutroSlogan = "현장을 움직이는 제어"; }
            vm.NotifyOptionsChanged();
            L("== " + p.Tag + " · \"" + p.Prompt + "\"");
            L("  flow: " + (p.PresetAfterArrange ? "리듬 배치 → 스타일" : "스타일 → 리듬 배치") + " · preset=" + p.Preset + " (detected " + PhotoStoryStylePresets.Detect(vm.Project) + ") · bgm=" + p.BgmId + " · outro=" + vm.Project.BrandOutro + " · sfx=" + vm.Project.TransitionSfx + " · target=" + F(p.TargetSec, "0.0") + "s");
            L("  arrange: " + arrangeNote.Replace('\n', ' '));
            var cards = vm.Project.Cards;
            L("  cards: " + string.Join(" | ", cards.Select((c, i) => i.ToString(Inv) + ":" + Path.GetFileNameWithoutExtension(c.ImagePath) + " " + c.MotionKey + " " + c.DurationSec.ToString("0.00", Inv) + "s" + (c.BeatSnapped ? "♪" : "") + (c.Caption.Length > 0 ? " cap" : ""))));
            return vm;
        }

        var renders = new List<(string Tag, double Sec, int CutRuns, int Cards, PhotoStoryCachePlan? Plan, int Burn, int Bgma, int Outro, Dictionary<string, int> Added, string Msg, double Cpu, double SfxTrim, int Measures, double MeasureSec, int MeasureHits, long CommitMb)>();

        async Task<(PhotoStoryResult Res, string Output, double Sec)> RenderAsync(string tag, PhotoStoryViewModel vm, bool preview = false)
        {
            // ♻ 50차 — 프리뷰는 ViewModel 의 버튼별 예측(렌더와 같은 PhotoStoryRenderProfile.For) · 칩(본 렌더 기준) 예측은 대비로만 기록
            var plan = preview ? await vm.PredictCachePlanAsync(preview: true) : await vm.RefreshCachePlanAsync();
            var chip = preview ? await vm.PredictCachePlanAsync(preview: false) : null;
            Interlocked.Exchange(ref cutRuns, 0);
            Interlocked.Exchange(ref limiterSeen, 0);
            lock (loudnorms) loudnorms.Clear();
            lock (measures) measures.Clear();
            Interlocked.Exchange(ref measureCount, 0);
            Interlocked.Exchange(ref measureTicks, 0);
            lock (stitchers) stitchers.Clear();
            var before = Snapshot(cutCache);
            var load = RenderLoadGovernor.Sample();
            var output = Path.Combine(outDir, tag + ".mp4");
            var sw = Stopwatch.StartNew();
            var res = preview ? await vm.RenderPreviewAsync(output) : await vm.RenderAsync(output);
            sw.Stop();
            Assert.NotNull(res);
            Assert.True(res!.Ok, tag + ": " + res.Message);
            var after = Snapshot(cutCache);
            var added = new Dictionary<string, int>(StringComparer.Ordinal) { ["cut"] = 0, ["burn"] = 0, ["bgma"] = 0, ["outro"] = 0, ["edge"] = 0, ["segment"] = 0 };
            foreach (var name in after) if (!before.Contains(name)) added[Kind(name)]++;
            int burn = 0, bgma = 0, outro = 0;
            double sfxTrim = 0;
            var mhits = 0;
            lock (stitchers) foreach (var s in stitchers) { burn += s.BurnCacheHits; bgma += s.BgmAudioCacheHits; outro += s.OutroCacheHits; sfxTrim = Math.Max(sfxTrim, s.LastSfxLinearTrimDb); mhits += s.LoudnessMeasureCacheHits; }
            renders.Add((tag, sw.Elapsed.TotalSeconds, Volatile.Read(ref cutRuns), vm.Count, plan, burn, bgma, outro, added, res.Message.Replace('\n', ' '), load.CpuBusyPct, sfxTrim, Volatile.Read(ref measureCount), TimeSpan.FromTicks(Interlocked.Read(ref measureTicks)).TotalSeconds, mhits,
                load.AvailableCommitBytes < 0 ? -1 : load.AvailableCommitBytes >> 20));
            if (preview)
            {
                // ♻ 50차 — 프리뷰 예측 정확도: 예측 재렌더 수 = 실제 컷 렌더 수(분석 미확정 0) · 칩(본 렌더) 예측과 나란히
                L("  [cache] " + tag + " preview predict hits/misses/unknown " + (plan is { } pp ? pp.Hits.ToString(Inv) + "/" + pp.Misses.ToString(Inv) + "/" + pp.Unknown.ToString(Inv) : "n/a")
                  + " · master chip " + (chip is { } cp ? cp.Hits.ToString(Inv) + "/" + cp.Misses.ToString(Inv) : "n/a") + " · cut runs " + Volatile.Read(ref cutRuns).ToString(Inv) + "/" + vm.Count.ToString(Inv));
                Assert.True(plan.HasValue, tag + ": 프리뷰 예측 없음");
                Assert.Equal(0, plan!.Value.Unknown);
                Assert.Equal(plan.Value.Misses, Volatile.Read(ref cutRuns));
            }
            else if (plan is { } mp)
            {
                // ♻ 52차 — 본 렌더 칩 예측 ↔ 실제 컷 렌더(p1–p3 · r0–r4): 분석 미확정 0 이면 같은 수 · 미확정이 있으면 과대 예측 없음(재렌더 ≤ 예측 재렌더)
                if (mp.Unknown == 0) Assert.Equal(mp.Misses, Volatile.Read(ref cutRuns));
                else Assert.InRange(Volatile.Read(ref cutRuns), 0, mp.Misses);
            }
            return (res, res.OutputPath ?? output, sw.Elapsed.TotalSeconds);
        }

        var orbitMids = new List<(string Tag, string Photo, double Mid)>();   // 🏢 47차 — 오빗 컷 중간 속도(프롬프트 간 같은 사진 비교)

        async Task AnalyzeAsync(string tag, PhotoStoryViewModel vm, PhotoStoryResult res, string output, string bgmId)
        {
            var cards = vm.Project.Cards;
            var n = cards.Count;
            var spec = await FFmpegVideoStitchService.ProbeOutroJoinAsync(ff, output);
            var outroAppended = vm.Project.BrandOutro && res.Message.Contains("아웃트로 무손실 결합", StringComparison.Ordinal);
            var expected = PhotoStoryDeliveryGate.ExpectedFrames(cards, outroAppended);
            var loud = await RunAsync(ff, ["-hide_banner", "-nostats", "-i", output, "-map", "0:a:0", "-af", "ebur128=peak=true", "-f", "null", "-"]);
            var lufs = FFmpegVideoStitchService.ParseEbur128Integrated(loud.Err) ?? double.NaN;
            var tp = PhotoStoryDeliveryGate.ParseEbur128TruePeak(loud.Err);
            string ln;
            lock (loudnorms) ln = loudnorms.Count == 0 ? "(캐시 적중 — 믹스 없음)" : loudnorms[^1];
            L("  [invariants] frames=" + (spec?.Frames ?? -1).ToString(Inv) + "/" + expected.ToString(Inv) + " ptsUniform=" + (spec?.PtsUniform.ToString() ?? "n/a") + " rate=" + (spec?.FrameRate ?? "n/a")
              + " lufs=" + F(lufs, "0.0") + " tp=" + (tp?.ToString("0.0", Inv) ?? "n/a") + " limiter(0.75)=" + Volatile.Read(ref limiterSeen).ToString(Inv) + " deliverable=" + res.Delivery?.IsDeliverable
              + " linear=" + ln.Contains(":linear=true", StringComparison.Ordinal) + " dur=" + F(expected / Fps) + "s");
            // ffmpeg 자체 판정 — 같은 2패스 인자를 loudnorm 에 그대로 주고 요약의 Normalization Type 을 읽는다(판정은 인자값만으로 정해진다)
            var mode = "n/a";
            if (ln.Contains(":linear=true", StringComparison.Ordinal))
            {
                var chk = await RunAsync(ff, ["-hide_banner", "-nostats", "-f", "lavfi", "-i", "anoisesrc=d=3:a=0.02", "-af", ln + ":print_format=summary", "-f", "null", "-"]);
                mode = Regex.Match(chk.Err, @"Normalization Type:\s*(\w+)").Groups[1].Value;
            }
            L("  loudnorm: " + ln + " · ffmpeg mode=" + mode + " · sfx trim=" + F(renders[^1].SfxTrim, "0.0") + " dB");
            lock (measures) foreach (var line in measures) L("    " + line);
            L("  msg: " + res.Message.Replace('\n', ' '));

            // A — 프레임 차 속도 곡선(자막 영역 제외)
            var mv = await RunAsync(ff, ["-hide_banner", "-nostats", "-i", output, "-map", "0:v:0", "-vf",
                "crop=iw:ih*7/10:0:0,scale=160:56:flags=area,format=gray,tblend=all_mode=difference,signalstats,metadata=mode=print:key=lavfi.signalstats.YAVG", "-f", "null", "-"]);
            var diff = Regex.Matches(mv.Err, @"lavfi\.signalstats\.YAVG=([0-9.]+)").Select(m => double.Parse(m.Groups[1].Value, Inv)).ToArray();   // diff[j] = |F(j+1) − F(j)|
            File.WriteAllText(Path.Combine(outDir, tag + "_motion.csv"), "frame,diff\n" + string.Concat(diff.Select((d, j) => (j + 1).ToString(Inv) + "," + d.ToString("0.###", Inv) + "\n")));
            var planned = PlannedBounds(cards);
            var detected = new double[n];
            for (var k = 0; k < n - 1; k++)
            {
                var c = (int)Math.Round(planned[k] * Fps);
                var best = -1; var bestV = -1.0;
                for (var j = c - 10; j <= c + 10; j++) if (j - 1 >= 0 && j - 1 < diff.Length && diff[j - 1] > bestV) { bestV = diff[j - 1]; best = j; }
                detected[k] = best / Fps;   // 컷 k+1 첫 프레임 시각
            }
            detected[n - 1] = planned[n - 1];
            var beatAn = await service.AnalyzeBeatsAsync(await bgmLib.EnsurePresetAsync(bgmId));
            var beats = beatAn is { HasBeats: true } ? AudioBeatDetector.ExtendLooped(beatAn, planned[^1] + 2) : Array.Empty<double>();
            double NearestBeat(double t) { var d = double.MaxValue; foreach (var b in beats) d = Math.Min(d, Math.Abs(b - t)); return beats.Length == 0 ? double.NaN : d; }
            var sb = new StringBuilder("  [A] cut motion(head/mid/tail · stall · jerk): ");
            var cutMeans = new List<double>();
            for (var k = 0; k < n; k++)
            {
                var whipIn = k > 0 && IsWhip(cards[k]);
                var whipOut = k + 1 < n && IsWhip(cards[k + 1]);
                var s = (int)Math.Round((k == 0 ? 0 : detected[k - 1]) * Fps) + (whipIn ? 6 : 2);
                var e = (int)Math.Round((k == n - 1 ? planned[k] : detected[k]) * Fps) - (whipOut ? 6 : 2) - 1;
                var mean = Avg(diff, s, e);
                cutMeans.Add(mean);
                var len = e - s;
                if (string.Equals(cards[k].MotionKey, CinematicMotionPresets.Orbit.Key, StringComparison.OrdinalIgnoreCase))
                    orbitMids.Add((tag, Path.GetFileNameWithoutExtension(cards[k].ImagePath), Avg(diff, s + len / 3, e - len / 3)));
                var stall = 0; double jerk = 0;
                for (var j = s; j < e && j < diff.Length; j++) { if (diff[j] < 0.25 * mean) stall++; if (j + 1 < e && j + 1 < diff.Length) jerk += Math.Abs(diff[j + 1] - diff[j]); }
                sb.Append(k.ToString(Inv)).Append('(').Append(cards[k].MotionKey).Append(") ").Append(F(Avg(diff, s, s + 5))).Append('/').Append(F(Avg(diff, s + len / 3, e - len / 3))).Append('/').Append(F(Avg(diff, e - 5, e)))
                  .Append(" st").Append(stall.ToString(Inv)).Append(" j").Append(F(len > 1 ? jerk / (len - 1) / mean : double.NaN)).Append(" · ");
            }
            L(sb.ToString());
            L("  [A] mean in-cut speed=" + F(cutMeans.Where(double.IsFinite).DefaultIfEmpty(double.NaN).Average(), "0.000") + " · whips=" + cards.Count(IsWhip).ToString(Inv));

            // C — 경계 실측 vs 비트 · 자막
            var bsb = new StringBuilder("  [C] bounds planned→detected (err ms · beat ms): ");
            var beatErrs = new List<double>();
            for (var k = 0; k < n - 1; k++)
            {
                var be = NearestBeat(detected[k]) * 1000;
                beatErrs.Add(be);
                bsb.Append(F(planned[k])).Append("→").Append(F(detected[k])).Append(" (").Append(F((detected[k] - planned[k]) * 1000, "0")).Append(" · ").Append(F(be, "0")).Append(") ");
            }
            L(bsb.ToString());
            L("  [C] bpm=" + F(beatAn?.Bpm ?? double.NaN, "0.0") + " beats=" + beats.Length.ToString(Inv) + " boundary→beat mean " + F(beatErrs.DefaultIfEmpty(double.NaN).Average(), "0") + " ms · ≤42ms " + beatErrs.Count(e => e <= 42).ToString(Inv) + "/" + beatErrs.Count.ToString(Inv));
            var spans = Srt(Path.ChangeExtension(output, ".srt"));
            var csb = new StringBuilder("  [C] captions(start-end · cps · onset→beat ms · gap s): ");
            double prevEnd = double.NaN;
            foreach (var (a, b, text) in spans)
            {
                var chars = text.Count(ch => !char.IsWhiteSpace(ch));
                csb.Append(F(a)).Append('-').Append(F(b)).Append(" cps").Append(F(chars / Math.Max(0.01, b - a), "0.0")).Append(" b").Append(F(NearestBeat(a) * 1000, "0")).Append(" g").Append(F(a - prevEnd)).Append(" · ");
                prevEnd = b;
            }
            L(csb.ToString());
            // 💬 48차 — 자막 호흡: 이웃 자막(컷 1개 차이) 사이 쉼만 — 빈 컷을 건넌 긴 공백(p3 12.21초)은 제외
            var breaths = new List<double>();
            var cpsMax = 0.0;
            for (var si = 0; si < spans.Count; si++)
            {
                cpsMax = Math.Max(cpsMax, spans[si].Text.Count(ch => !char.IsWhiteSpace(ch)) / Math.Max(0.01, spans[si].B - spans[si].A));
                if (si > 0 && spans[si].A - spans[si - 1].B < 1.0) breaths.Add(spans[si].A - spans[si - 1].B);
            }
            L("  [C] caption breath: rule=" + F(PhotoStoryComposer.CaptionBreathSecFor(vm.Project)) + "s · adjacent gaps=" + breaths.Count.ToString(Inv) + " zero(<10ms)=" + breaths.Count(gap => gap < 0.01).ToString(Inv)
              + " min=" + F(breaths.DefaultIfEmpty(double.NaN).Min()) + " mean=" + F(breaths.DefaultIfEmpty(double.NaN).Average()) + " · cps max=" + F(cpsMax, "0.0"));

            // D — 덕킹(자막 구간 vs 비자막 구간)
            var mom = Momentary(loud.Err);
            var mainEnd = planned[^1];
            bool InCap(double t) { foreach (var (a, b, _) in spans) if (t >= a + 0.4 && t <= b) return true; return false; }
            bool OutCap(double t) { foreach (var (a, b, _) in spans) if (t >= a - 0.2 && t <= b + 0.6) return false; return true; }
            var inL = PowerMean(mom.Where(m => m.T >= 1 && m.T <= mainEnd - 2 && InCap(m.T)).Select(m => m.M));
            var outL = PowerMean(mom.Where(m => m.T >= 1 && m.T <= mainEnd - 2 && OutCap(m.T)).Select(m => m.M));
            L("  [D] momentary in-caption " + F(inL, "0.0") + " · out-of-caption " + F(outL, "0.0") + " · duck depth " + F(outL - inL, "0.00") + " dB");
            // 효과음 돌출도 — 휩 팬 경계 ±(−0.3, +0.5)초 최대 순간 라우드니스 − 주변(경계 −2.0~−0.5 · +1.0~+2.5초) 평균
            for (var k = 1; k < n; k++)
            {
                if (!IsWhip(cards[k])) continue;
                var b = planned[k - 1];
                var peak = mom.Where(m => m.T >= b - 0.3 && m.T <= b + 0.5 && m.M > -70).Select(m => m.M).DefaultIfEmpty(double.NaN).Max();
                var bed = PowerMean(mom.Where(m => (m.T >= b - 2.0 && m.T <= b - 0.5) || (m.T >= b + 1.0 && m.T <= b + 2.5)).Select(m => m.M));
                L("  [D] sfx@" + F(b) + "s peak M " + F(peak, "0.0") + " · bed " + F(bed, "0.0") + " · prominence " + F(peak - bed, "0.0") + " LU");
            }

            // B — 이중 레이어 컷 끝 프레임(변위 최대) 추출
            var look = PhotoStoryLook.From(vm.Project);
            var picks = new List<int>();
            for (var k = 0; k < n; k++)
                if (!cards[k].IsVideo && look.DualLayer && MotionFilterCompiler.IsDualLayerKey(PhotoStoryComposer.InCutMotionKey(cards, k)))
                    picks.Add((int)Math.Round((k == n - 1 ? planned[k] : detected[k]) * Fps) - 4);
            L("  [B] dual-layer cuts=" + picks.Count.ToString(Inv) + " frames=" + string.Join(",", picks.Select(p => p.ToString(Inv))));
            if (picks.Count > 0)
            {
                var sel = string.Join("+", picks.Select(p => "eq(n\\," + p.ToString(Inv) + ")"));
                await RunAsync(ff, ["-hide_banner", "-loglevel", "error", "-y", "-i", output, "-vf", "select='" + sel + "'", "-fps_mode", "vfr", Path.Combine(outDir, tag + "_depth_%02d.png")]);
            }

            // 📐 49차 — 세로 사진 컷 띠 점유(컷 한가운데 프레임) · 규칙 배율 · 이전 원장 같은 프레임(선택)
            var psb = new StringBuilder("  [B] portrait band(cut · photo · rule scale · occupancy" + (baselineDir is null ? "" : " · baseline · ratio") + "): ");
            var mids = new List<int>();
            for (var k = 0; k < n; k++)
            {
                if (cards[k].IsVideo || !DepthMapInspector.TryReadSize(cards[k].ImagePath, out var iw, out var ih) || iw >= ih) continue;
                var mid = ((int)Math.Round((k == 0 ? 0 : detected[k - 1]) * Fps) + (int)Math.Round((k == n - 1 ? planned[k] : detected[k]) * Fps)) / 2;
                mids.Add(mid);
                var scale = PhotoStoryComposer.PortraitFitScaleFor(vm.Project, new SubjectFocalPoint(0.5, 0.5, iw / (double)ih, 1), 1920, 1080);
                var occ = await BandOccupancyAsync(ff, output, mid, Path.Combine(outDir, tag + "_band_" + k.ToString(Inv) + ".raw"));
                var old = baselineDir is null ? double.NaN : await BandOccupancyAsync(ff, Path.Combine(baselineDir, tag + ".mp4"), mid, Path.Combine(outDir, tag + "_band_base_" + k.ToString(Inv) + ".raw"));
                portraitBands.Add((tag, occ, old));
                psb.Append(k.ToString(Inv)).Append('(').Append(Path.GetFileNameWithoutExtension(cards[k].ImagePath)).Append(' ').Append(cards[k].MotionKey).Append(" f").Append(mid.ToString(Inv)).Append(") x")
                   .Append(F(scale)).Append(' ').Append(F(occ, "0.000"));
                if (baselineDir is not null) psb.Append(" / ").Append(F(old, "0.000")).Append(" = ").Append(F(occ / old));
                psb.Append(" · ");
            }
            L(psb.ToString());
            if (mids.Count > 0)
            {
                var sel = string.Join("+", mids.Select(p => "eq(n\\," + p.ToString(Inv) + ")"));
                await RunAsync(ff, ["-hide_banner", "-loglevel", "error", "-y", "-i", output, "-vf", "select='" + sel + "'", "-fps_mode", "vfr", Path.Combine(outDir, tag + "_portrait_%02d.png")]);
            }
        }

        var specs = new[]
        {
            new PromptSpec("p1_cf15", "15초 하이테크 CF — 빠른 컷 · 미래적 BGM · 강한 카메라 무브 · 짧은 임팩트 자막", [0, 2, 3, 7, 1, 8],
                ["현장을 바꾸는 제어 기술", "PLC 정밀 제어", "안전한 전력 분배", "원터치 비상 정지", "모듈형 제어반 설계", "스마트 팩토리의 시작"], PhotoStoryStylePreset.DynamicCf, "future_tech_pulse", true, false, 15),
            new PromptSpec("p2_closeup", "설비 클로즈업 스토리 — 차분하게 디테일을 따라가는 신뢰감 있는 톤", [1, 2, 3, 5, 7],
                ["제어반 내부, 배선 한 줄까지 정리했습니다", "PLC 모듈은 확장을 고려해 배치했습니다", "차단기는 회로별로 나눠 점검이 쉽습니다", "접지 바는 동선을 따라 단단히 고정했습니다", "비상 정지 스위치는 손이 먼저 닿는 곳에"],
                PhotoStoryStylePreset.CorporateTrust, "calm_piano_pad", false, false),
            new PromptSpec("p3_partial_outro", "9컷 설비 소개 — 앞 3컷과 마지막 컷만 자막, 브랜드 아웃트로로 마무리", [0, 1, 2, 3, 4, 5, 6, 7, 8],
                ["에이스 제어반 라인업", "내부 배선 정리", "PLC 제어 모듈", "", "", "", "", "", "현장에 맞춘 맞춤 설계"], PhotoStoryStylePreset.Custom, "future_tech_pulse", true, false),
            new PromptSpec("p2b_closeup_presetlast", "(대조) 같은 클로즈업 요청 — 리듬 배치 뒤에 스타일 적용", [1, 2, 3, 5, 7],
                ["제어반 내부, 배선 한 줄까지 정리했습니다", "PLC 모듈은 확장을 고려해 배치했습니다", "차단기는 회로별로 나눠 점검이 쉽습니다", "접지 바는 동선을 따라 단단히 고정했습니다", "비상 정지 스위치는 손이 먼저 닿는 곳에"],
                PhotoStoryStylePreset.CorporateTrust, "calm_piano_pad", false, true),
        };

        var vms = new List<PhotoStoryViewModel>();
        try
        {
            PhotoStoryViewModel? cf = null;
            foreach (var p in specs)
            {
                var vm = await BuildAsync(p);
                vms.Add(vm);
                var (res, output, sec) = await RenderAsync(p.Tag, vm);
                L("  render " + F(sec) + " s (cold)");
                await AnalyzeAsync(p.Tag, vm, res, output, p.BgmId);
                if (p.Tag == "p1_cf15") cf = vm;
            }

            // 🏢 47차 — 오빗 중간 속도 대비(CF ÷ 프롬프트): 같은 사진끼리 · 오빗 컷 평균끼리(톤 분리 기준 ≥ 1.5)
            var cfOrbits = orbitMids.Where(o => o.Tag == "p1_cf15").ToList();
            var cfMean = cfOrbits.Select(o => o.Mid).DefaultIfEmpty(double.NaN).Average();
            foreach (var p in specs)
            {
                if (p.Tag == "p1_cf15") continue;
                var mine = orbitMids.Where(o => o.Tag == p.Tag).ToList();
                var mineMean = mine.Select(o => o.Mid).DefaultIfEmpty(double.NaN).Average();
                var same = string.Join(" ", cfOrbits.SelectMany(c => mine.Where(m => m.Photo == c.Photo).Select(m => c.Photo + " " + F(c.Mid) + "/" + F(m.Mid) + "=" + F(c.Mid / m.Mid))));
                L("  [A] orbit mid CF/" + p.Tag + ": same photo " + (same.Length > 0 ? same : "n/a") + " · orbit mean " + F(cfMean) + "/" + F(mineMean) + "=" + F(cfMean / mineMean));
            }

            // 📐 49차 — 세로 사진 띠 점유 요약(프롬프트별 평균 · 이전 원장 대비)
            foreach (var p in specs)
            {
                var mine = portraitBands.Where(b => b.Tag == p.Tag).ToList();
                if (mine.Count == 0) continue;
                var nw = mine.Select(b => b.New).Where(double.IsFinite).DefaultIfEmpty(double.NaN).Average();
                var od = mine.Select(b => b.Old).Where(double.IsFinite).DefaultIfEmpty(double.NaN).Average();
                L("  [B] portrait band mean " + p.Tag + ": cuts=" + mine.Count.ToString(Inv) + " occupancy " + F(nw, "0.000") + (baselineDir is null ? "" : " · baseline " + F(od, "0.000") + " · ratio " + F(nw / od)));
            }

            // 3 — 문구/톤만 바꾼 재렌더(p1 기준 · 같은 서비스 · 같은 컷 캐시)
            L("== rerender (p1_cf15 기준)");
            var v = cf!;
            var r0 = await RenderAsync("r0_same", v);
            v.SetCaption(1, "PLC 초정밀 제어");
            var r1 = await RenderAsync("r1_caption1", v);
            string[] casual = ["제어 기술이 현장을 바꿔요", "PLC로 정밀하게", "전력은 안전하게 나눠요", "비상 정지는 한 번에", "제어반은 모듈형으로", "스마트 팩토리, 여기서 시작"];
            for (var i = 0; i < casual.Length; i++) v.SetCaption(i, casual[i]);
            var r2 = await RenderAsync("r2_caption_all_tone", v);
            v.Project.BgmId = "calm_piano_pad";
            v.NotifyOptionsChanged();
            var r3 = await RenderAsync("r3_bgm_tone", v);
            Assert.True(v.ApplyStylePreset(PhotoStoryStylePreset.CorporateTrust));
            var r4 = await RenderAsync("r4_style_tone", v);
            v.SetCaption(0, "제어 기술이 현장을 바꿉니다");
            await RenderAsync("r5_preview_caption", v, preview: true);
            await RenderAsync("r6_preview_same", v, preview: true);   // ♻ 50차 — 같은 구성 프리뷰 재실행(웜 프리뷰 캐시 예측)
            foreach (var (tag, res, output) in new[] { ("r0_same", r0.Res, r0.Output), ("r1_caption1", r1.Res, r1.Output), ("r2_caption_all_tone", r2.Res, r2.Output), ("r3_bgm_tone", r3.Res, r3.Output), ("r4_style_tone", r4.Res, r4.Output) })
            {
                var spec = await FFmpegVideoStitchService.ProbeOutroJoinAsync(ff, output);
                var loud = await RunAsync(ff, ["-hide_banner", "-nostats", "-i", output, "-map", "0:a:0", "-af", "ebur128=peak=true", "-f", "null", "-"]);
                L("  " + tag + " frames=" + (spec?.Frames ?? -1).ToString(Inv) + " pts=" + (spec?.PtsUniform.ToString() ?? "n/a") + " rate=" + (spec?.FrameRate ?? "n/a")
                  + " lufs=" + F(FFmpegVideoStitchService.ParseEbur128Integrated(loud.Err) ?? double.NaN, "0.0") + " tp=" + (PhotoStoryDeliveryGate.ParseEbur128TruePeak(loud.Err)?.ToString("0.0", Inv) ?? "n/a") + " deliverable=" + res.Delivery?.IsDeliverable);
            }
            // 🧯 53차 — 렌더 직전 커밋 여유(MB)와 메시지의 부하 가드 조각(동시 축소 · 메모리 대기)을 같은 행에
            L("== render table: tag · wall s · cut runs/cards · predicted hits/misses · burn/bgma/outro hits · added · cpu% · sfx trim dB · loudness measures n/s · measure cache hits · start commit MB · guard");
            foreach (var r in renders)
                L("  " + r.Tag + " · " + F(r.Sec) + " · " + r.CutRuns.ToString(Inv) + "/" + r.Cards.ToString(Inv) + " · " + (r.Plan is { } pl ? pl.Hits.ToString(Inv) + "/" + pl.Misses.ToString(Inv) : "n/a")
                  + " · " + r.Burn.ToString(Inv) + "/" + r.Bgma.ToString(Inv) + "/" + r.Outro.ToString(Inv) + " · " + string.Join(' ', r.Added.Where(kv => kv.Value > 0).Select(kv => kv.Key + "=" + kv.Value.ToString(Inv))) + " · " + F(r.Cpu, "0") + " · " + F(r.SfxTrim, "0.0") + " · " + r.Measures.ToString(Inv) + "/" + F(r.MeasureSec) + " · " + r.MeasureHits.ToString(Inv)
                  + " · " + r.CommitMb.ToString(Inv) + " · " + (string.Join(" ", r.Msg.Split(" · ").Where(static s => s.StartsWith("🧯", StringComparison.Ordinal))) is { Length: > 0 } g ? g : "-"));

            // ♻ 52차 — r0–r6 측정 키 정합(효과음 2패스): 오디오 입력이 같은 재렌더(r0 동일 · r1/r2 문구만)는 p1 의 측정을 전부 정확 키로 재사용(측정 0 · 감쇠량 동일),
            //    BGM 교체(r3)는 정확 키 미적중(재측정 · 힌트 없음), 프리뷰(r5/r6)는 1패스(측정 · 캐시 조회 없음)
            var p1Row = renders.Single(x => x.Tag == "p1_cf15");
            L("  [cache] measure keys: p1 " + p1Row.Measures.ToString(Inv) + " measures · trim " + F(p1Row.SfxTrim, "0.0") + " · "
              + string.Join(" · ", renders.Where(x => x.Tag.StartsWith('r')).Select(x => x.Tag + " " + x.Measures.ToString(Inv) + "/" + x.MeasureHits.ToString(Inv) + " trim " + F(x.SfxTrim, "0.0"))));
            Assert.True(p1Row.Measures > 0, "p1: 2패스 측정 없음");
            foreach (var t in new[] { "r0_same", "r1_caption1", "r2_caption_all_tone" })
            {
                var row = renders.Single(x => x.Tag == t);
                Assert.Equal(0, row.Measures);
                Assert.Equal(p1Row.Measures, row.MeasureHits);
                Assert.Equal(p1Row.SfxTrim, row.SfxTrim);
            }
            var r3Row = renders.Single(x => x.Tag == "r3_bgm_tone");
            Assert.True(r3Row.Measures > 0, "r3: BGM 교체인데 측정 없음");
            Assert.Equal(0, r3Row.MeasureHits);
            foreach (var t in new[] { "r5_preview_caption", "r6_preview_same" })
            {
                var row = renders.Single(x => x.Tag == t);
                Assert.Equal((0, 0), (row.Measures, row.MeasureHits));
            }
        }
        finally
        {
            foreach (var vm in vms) vm.Dispose();
            File.WriteAllText(ledgerPath, ledger.ToString());
            _output.WriteLine(ledger.ToString());
        }
    }
}
