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
using PromptFlowStudio.Services.Export;
using PromptFlowStudio.Services.Render;
using Xunit;

namespace PromptFlowStudio.Tests;

/// <summary>
/// 📺 44차 — 2패스 선형 게인의 계측 정렬(<see cref="FFmpegVideoStitchService.ParseMeasuredLoudness"/>).
/// 43차 마스터 −13.7 LUFS(상단 여유 0.2 LU)의 원인: 완성 파일을 <c>loudnorm</c> 내장 계측으로 재면 −14.01 · LRA 8.70(1차 측정과 같음 — 게인은 정확),
/// <c>ebur128</c> · 독립 BS.1770-4 구현으로 재면 −13.7 / −13.69 — <c>loudnorm</c> 계측이 페이드 있는 믹스를 0.2~0.3 LU 낮게 읽어 게인이 그만큼 컸다.
/// 1차 측정 그래프에 <see cref="FFmpegVideoStitchService.LoudnessMeterFilter"/> 를 함께 걸고 BS.1770 값이 더 높을 때만 measured_I 를 올린다.
/// </summary>
public sealed class PhotoStoryFortyFourthPassTests
{
    // 실 ffmpeg 9.0.2 stderr 꼴(ebur128 요약이 loudnorm JSON 보다 먼저 나온다) — 값은 43차 원장 마스터(full_2pass) 1차 측정
    private const string LoudnormJson =
        "[Parsed_loudnorm_3 @ 000001] \n{\n\t\"input_i\" : \"-36.19\",\n\t\"input_tp\" : \"-24.76\",\n\t\"input_lra\" : \"8.70\",\n\t\"input_thresh\" : \"-46.67\",\n"
      + "\t\"output_i\" : \"-14.11\",\n\t\"output_tp\" : \"-1.00\",\n\t\"output_lra\" : \"3.10\",\n\t\"output_thresh\" : \"-24.38\",\n\t\"normalization_type\" : \"dynamic\",\n\t\"target_offset\" : \"0.09\"\n}\n";

    private static string Summary(string integrated)
        => "[Parsed_ebur128_1 @ 000002] Summary:\n\n  Integrated loudness:\n    I:         " + integrated + " LUFS\n    Threshold: -46.3 LUFS\n\n"
         + "  Loudness range:\n    LRA:         2.7 LU\n    Threshold: -56.0 LUFS\n    LRA low:   -37.4 LUFS\n    LRA high:  -34.7 LUFS\n";

    private static string Graph(string[] args) => args[Array.IndexOf(args, "-filter_complex") + 1];

    [Theory]
    [InlineData("-35.9", -35.9)]
    [InlineData(" -9.0", -9.0)]
    [InlineData("-69.9", -69.9)]
    public void ParseEbur128Integrated_ReadsTheLastSummary(string text, double expected)
    {
        var stale = Summary("-20.0");
        Assert.Equal(expected, FFmpegVideoStitchService.ParseEbur128Integrated(stale + Summary(text) + LoudnormJson));
        Assert.Equal(expected, FFmpegVideoStitchService.ParseEbur128Integrated((stale + Summary(text)).Replace("\n", "\r\n")));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("no summary here")]
    [InlineData("[Parsed_ebur128_0 @ 0] Summary:\n\n  Loudness range:\n    LRA:  2.7 LU\n")]   // 통합 구간 없음
    public void ParseEbur128Integrated_ReturnsNull_WhenThereIsNoUsableValue(string? stderr)
        => Assert.Null(FFmpegVideoStitchService.ParseEbur128Integrated(stderr));

    [Theory]
    [InlineData("-70.0")]   // 무음(절대 게이트)
    [InlineData("-inf")]
    [InlineData("nan")]
    [InlineData("abc")]
    [InlineData("1.5")]     // 0 LUFS 초과 = 형식 위반
    public void ParseEbur128Integrated_RejectsSilenceAndGarbage(string text)
        => Assert.Null(FFmpegVideoStitchService.ParseEbur128Integrated(Summary(text)));

    [Fact]
    public void ParseMeasuredLoudness_Master_AlignsUp_GainShrinks()
    {
        var raw = FFmpegVideoStitchService.ParseLoudnormJson(Summary("-35.9") + LoudnormJson)!;
        var m = FFmpegVideoStitchService.ParseMeasuredLoudness(Summary("-35.9") + LoudnormJson)!;
        Assert.Equal(-36.19, raw.InputI, 9);                                   // JSON 파서는 그대로(종전 하네스 · 원장 값 불변)
        Assert.Equal(raw with { InputI = -35.9 }, m);                          // measured_I 만 BS.1770 값으로
        Assert.Equal("loudnorm=I=-14:TP=-1.0:LRA=11:measured_I=-35.9:measured_TP=-24.76:measured_LRA=8.7:measured_thresh=-46.67:offset=0.09:linear=true",
            FFmpegVideoStitchService.BuildLinearLoudnessFilter(m));
        Assert.Equal(FFmpegVideoStitchService.LoudnessTargetI, FFmpegVideoStitchService.LinearHoldTargetI(m));
        // 선형 게인 22.19 → 21.90 dB · TP+게인 −2.57 → −2.86
        Assert.Equal(21.9, FFmpegVideoStitchService.LoudnessTargetI - m.InputI, 9);
        Assert.True(PhotoStoryFortyFirstPassRealFfmpegTests.LinearHolds(m));
    }

    [Theory]
    [InlineData("-36.4")]    // BS.1770 이 더 낮다 → 올리지도 내리지도 않는다(게인을 키우지 않는다)
    [InlineData("-36.2")]    // 반올림 범위(−0.01)
    [InlineData("-36.15")]   // 문턱 미만(+0.04)
    public void ParseMeasuredLoudness_KeepsLoudnormValue_WhenMeterIsNotClearlyHigher(string meter)
    {
        var stderr = Summary(meter) + LoudnormJson;
        Assert.Equal(FFmpegVideoStitchService.ParseLoudnormJson(stderr), FFmpegVideoStitchService.ParseMeasuredLoudness(stderr));
        Assert.Equal(-36.19, FFmpegVideoStitchService.ParseMeasuredLoudness(stderr)!.InputI, 9);
    }

    [Fact]
    public void ParseMeasuredLoudness_NoMeterOrNoJson_FallsBack()
    {
        Assert.Equal(FFmpegVideoStitchService.ParseLoudnormJson(LoudnormJson), FFmpegVideoStitchService.ParseMeasuredLoudness(LoudnormJson));   // 계측기 없는 측정(종전 인자)
        Assert.Null(FFmpegVideoStitchService.ParseMeasuredLoudness(Summary("-35.9")));                                                        // JSON 없음 = 측정 실패
        Assert.Null(FFmpegVideoStitchService.ParseMeasuredLoudness(null));
        Assert.Equal(FFmpegVideoStitchService.ParseLoudnormJson(LoudnormJson), FFmpegVideoStitchService.ParseMeasuredLoudness(Summary("-70.0") + LoudnormJson));   // 무음 요약
    }

    // 43차 원장 1차 실측(마스터 · 아웃트로 · 부분 자막) × BS.1770 계측 차이
    [Theory]
    [InlineData(-36.19, -24.76, 8.7, 0.3)]
    [InlineData(-36.19, -24.76, 8.7, 1.5)]
    [InlineData(-36.0, -24.76, 2.6, 0.1)]
    [InlineData(-29.91, -16.71, 8.1, 0.1)]    // 43차 TP 트림 구간(초과 0.20)
    [InlineData(-29.91, -16.71, 8.1, 0.2)]    // 트림이 0 으로 — 경계 TP+게인 −1.00(af_loudnorm ≤ 판정 = 선형)
    [InlineData(-29.91, -16.71, 8.1, 0.5)]
    [InlineData(-30.0, -15.9, 8.0, 0.2)]      // 종전 초과 1.10(동적) → 정렬 후 0.90 → 선형으로 돌아온다
    public void Alignment_NeverLosesLinear_AndStaysAtOrBelowTarget(double inputI, double inputTp, double lra, double meterAbove)
    {
        var raw = new FFmpegVideoStitchService.LoudnessMeasurement(inputI, inputTp, lra, inputI - 10.5, 0.1);
        var aligned = raw with { InputI = Math.Round(inputI + meterAbove, 2) };
        var target = FFmpegVideoStitchService.LinearHoldTargetI(aligned);
        // 정렬 뒤에는 전 행이 선형(종전 선형이면 그대로 · 종전 초과 1.10 동적 행도 0.90 으로 줄어 43차 트림 범위 안)
        Assert.True(PhotoStoryFortyFirstPassRealFfmpegTests.LinearHolds(aligned, targetI: target), "정렬 후 선형 이탈");
        Assert.True(target <= FFmpegVideoStitchService.LoudnessTargetI);                                   // BS.1770 기준 결과(정렬값 + 게인 = 목표 I)는 −14 이하
        Assert.True(aligned.InputTp + (target - aligned.InputI) <= FFmpegVideoStitchService.LoudnessTargetTp); // 게인 뒤 트루 피크 ≤ −1.0
        Assert.True(FFmpegVideoStitchService.LoudnessTargetI - aligned.InputI < FFmpegVideoStitchService.LoudnessTargetI - raw.InputI);   // 같은 목표에서 게인은 준다
    }

    [Fact]
    public void MeasureArgs_MeterSitsBeforeLimiter_OnlyInTheMeasurePass()
    {
        var sfx = new FFmpegVideoStitchService.TransitionSfxPlan("w.wav", [3.0], 0.42, null);
        var mix = FFmpegVideoStitchService.BuildMasterMixArgs("v.mp4", "bgm.mp3", sfx, 9, 35, false, "o.mp4", false, [new AudioDuckWindow(0, 4)]);
        var measure = Graph(FFmpegVideoStitchService.BuildLoudnessMeasureArgs(mix)!);
        Assert.EndsWith("normalize=0," + FFmpegVideoStitchService.LoudnessMeterFilter + "," + FFmpegVideoStitchService.MasterLimiterFilter
                        + ",loudnorm=I=-14:TP=-1.0:LRA=11:print_format=json[aout]", measure);
        Assert.Equal(1, CountOf(measure, "ebur128="));
        // 완성 믹스 · 2패스 적용 인자에는 계측기가 없다(출력 신호 · 인코딩 비용 불변)
        Assert.DoesNotContain("ebur128", Graph(mix), StringComparison.Ordinal);
        var m = FFmpegVideoStitchService.ParseMeasuredLoudness(Summary("-35.9") + LoudnormJson)!;
        Assert.DoesNotContain("ebur128", Graph(FFmpegVideoStitchService.ApplyMeasuredLoudness(mix, m)), StringComparison.Ordinal);
        // 직렬 BGM 믹스(라벨 뒤)도 같은 자리
        var bgm = FFmpegVideoStitchService.BuildBgmMixArgs("v.mp4", "b.mp3", 8, 50, true, "o.bgm.mp4", false, [new AudioDuckWindow(0, 3)], masterLimiter: true);
        Assert.Contains("[mix];[mix]" + FFmpegVideoStitchService.LoudnessMeterFilter + "," + FFmpegVideoStitchService.MasterLimiterFilter + ",", Graph(FFmpegVideoStitchService.BuildLoudnessMeasureArgs(bgm)!), StringComparison.Ordinal);
    }

    private static int CountOf(string s, string token)
    {
        var n = 0;
        for (var at = s.IndexOf(token, StringComparison.Ordinal); at >= 0; at = s.IndexOf(token, at + token.Length, StringComparison.Ordinal)) n++;
        return n;
    }

    [Fact]
    public void BgmAudioKey_TwoPassEntriesFromTheOldMeterNeverHit_OnePassKeyUnchanged()
    {
        string[] args = ["-f", "lavfi", "-i", "anullsrc=r=44100:cl=stereo", "-stream_loop", "-1", "-i", @"C:\a\bgm.mp3", "-filter_complex", "[1:a]volume=0.35[aout]", "-map", "[aout]", "-t", "11.5", @"C:\a\o.bgma.m4a"];
        string Old(string marker)
        {
            var parts = new List<string> { "sha256:b|1", "ff|1|1", marker };
            foreach (var a in args) parts.Add(a == @"C:\a\bgm.mp3" ? "<bgm>" : a == @"C:\a\o.bgma.m4a" ? "<out>" : a);
            return PhotoStoryCutCache.ComputeBlobKey(PhotoStoryCutCache.BgmAudioPrefix, PhotoStoryCutCache.BgmAudioKeySchema, parts);
        }
        var two = FFmpegVideoStitchService.ComputeBgmAudioKey(args, @"C:\a\bgm.mp3", @"C:\a\o.bgma.m4a", "sha256:b|1", "ff|1|1", twoPass: true);
        var one = FFmpegVideoStitchService.ComputeBgmAudioKey(args, @"C:\a\bgm.mp3", @"C:\a\o.bgma.m4a", "sha256:b|1", "ff|1|1", twoPass: false);
        Assert.Equal("2pass-r128", FFmpegVideoStitchService.TwoPassLoudnessKeyMarker);
        Assert.Equal(Old(FFmpegVideoStitchService.TwoPassLoudnessKeyMarker), two);
        Assert.NotEqual(Old("2pass"), two);    // 43차 이전 2패스 캐시(내장 계측 게인)는 적중하지 않는다
        Assert.Equal(Old("1pass"), one);       // 1패스(프리뷰 · 주입 실행기) 캐시는 그대로
    }
}

/// <summary>
/// 📺 44차 실 ffmpeg 원장(opt-in) — 앱 기본 실행기와 같은 2패스(1차 측정 + <see cref="FFmpegVideoStitchService.ParseMeasuredLoudness"/>)로
/// 아웃트로 포함 · 부분 자막 4컷 · 9컷 마스터(콜드 → 납품본 <c>pass44_full.mp4</c> 캐시 적중) · 15초 CF 를 렌더해 라우드니스 · 덕킹 · 납품 불변식 · 캐시를 기록한다.
/// 환경변수(<c>PFS_FFMPEG</c> · <c>PFS_PASS44_PHOTOS</c> · <c>PFS_PASS44_OUT</c>(비어 있어야 콜드 — 2패스 실측 단언) · 선택 <c>PFS_PASS44_DEPTH</c> = 깊이 사이드카 · 읽기만)가 없으면 건너뜀.
/// </summary>
[Collection("SerialHeavyFfmpeg")]
public sealed class PhotoStoryFortyFourthPassRealFfmpegTests
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private readonly Xunit.Abstractions.ITestOutputHelper _output;

    public PhotoStoryFortyFourthPassRealFfmpegTests(Xunit.Abstractions.ITestOutputHelper output) => _output = output;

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

    private static List<(double T, double M)> Momentary(string err)
    {
        var list = new List<(double, double)>();
        foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(err, @"t:\s*([0-9.]+)\s+TARGET:[^M]*M:\s*(-?[0-9.]+|-inf)"))
            if (double.TryParse(m.Groups[2].Value, NumberStyles.Float, Inv, out var v)) list.Add((double.Parse(m.Groups[1].Value, Inv), v));
        return list;
    }

    private static double MeanLoudness(List<(double T, double M)> s, double a, double b)
    {
        double sum = 0; var n = 0;
        foreach (var (t, m) in s) if (t >= a && t <= b && m > -70) { sum += Math.Pow(10, m / 10); n++; }
        return n == 0 ? double.NaN : 10 * Math.Log10(sum / n);
    }

    private static List<(double A, double B)> SrtSpans(string path)
    {
        var list = new List<(double, double)>();
        static double Sec(System.Text.RegularExpressions.Group g) => TimeSpan.ParseExact(g.Value, @"hh\:mm\:ss\,fff", Inv).TotalSeconds;
        foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(File.ReadAllText(path), @"(\d\d:\d\d:\d\d,\d\d\d) --> (\d\d:\d\d:\d\d,\d\d\d)"))
            list.Add((Sec(m.Groups[1]), Sec(m.Groups[2])));
        return list;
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

    private sealed record Measure(FFmpegVideoStitchService.LoudnessMeasurement? Raw, double? Meter, FFmpegVideoStitchService.LoudnessMeasurement? Aligned);

    private sealed record Pass(string Tag, PhotoStoryResult Result, int Frames, int Expected, FFmpegVideoStitchService.OutroJoinSpec? Spec, double Lufs, double? TruePeak,
        int CutRuns, int CutHits, int BurnHits, int BgmaHits, int OutroHits, int LosslessJoins, Dictionary<string, int> Added, Measure? Measured, string Loudnorm,
        List<(double T, double M)> Momentary, string Output);

    [Fact]
    public async Task Tool_MeterAlignedTwoPass_Headroom_DuckDepth_Cache_Ledger()
    {
        var ff = Environment.GetEnvironmentVariable("PFS_FFMPEG");
        var folder = Environment.GetEnvironmentVariable("PFS_PASS44_PHOTOS");
        var outDir = Environment.GetEnvironmentVariable("PFS_PASS44_OUT");
        if (string.IsNullOrWhiteSpace(ff) || !File.Exists(ff) || string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder) || string.IsNullOrWhiteSpace(outDir)) return;   // opt-in
        var depthDir = Environment.GetEnvironmentVariable("PFS_PASS44_DEPTH");
        var photos = Directory.GetFiles(folder)
            .Where(static f => f.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase))
            .OrderBy(static f => f, StringComparer.OrdinalIgnoreCase).ToArray();
        Assert.True(photos.Length >= 9, "사진 9장 필요: " + photos.Length.ToString(Inv));
        Directory.CreateDirectory(outDir);
        var cutCache = Path.Combine(outDir, "cuts");
        var ledger = new StringBuilder();
        var bgmLib = new BuiltInBgmLibraryService(Path.Combine(outDir, "bgm"), () => ff, null);

        var probe = (Func<string, string, CancellationToken, Task<double?>>)Delegate.CreateDelegate(typeof(Func<string, string, CancellationToken, Task<double?>>),
            typeof(GpuEncodeRunner).GetMethod("ProbeDurationAsync", BindingFlags.NonPublic | BindingFlags.Static)!);
        var gpu = new GpuEncodeRunner(new HardwareAccelDetector(() => ff), null, enabled: true, probe);
        var cutRuns = 0;
        var loudnorms = new List<string>();
        var measurements = new List<Measure>();
        FfmpegRunner traced = async (exe, args, c) =>
        {
            if (Path.GetFileName(args[^1]).StartsWith("photo_", StringComparison.Ordinal)) Interlocked.Increment(ref cutRuns);
            for (var i = 0; i < args.Count; i++)
                for (var at = args[i].IndexOf("loudnorm=", StringComparison.Ordinal); at >= 0; at = args[i].IndexOf("loudnorm=", at + 1, StringComparison.Ordinal))
                {
                    var end = args[i].IndexOfAny([',', '[', ';'], at);
                    lock (loudnorms) loudnorms.Add(end < 0 ? args[i][at..] : args[i][at..end]);
                }
            return await gpu.RunAsync(exe, args, c);
        };
        // 앱 기본 실행기(DefaultLoudnessProbeAsync)와 같은 파서 — 원장에는 정렬 전 JSON 값 · BS.1770 계측값도 남긴다
        FFmpegVideoStitchService.FfmpegLoudnessProber prober = async (f, measureArgs, c) =>
        {
            var r = await RunAsync(f, measureArgs);
            var aligned = r.Code == 0 ? FFmpegVideoStitchService.ParseMeasuredLoudness(r.Err) : null;
            lock (measurements) measurements.Add(new Measure(FFmpegVideoStitchService.ParseLoudnormJson(r.Err), FFmpegVideoStitchService.ParseEbur128Integrated(r.Err), aligned));
            return aligned;
        };

        async Task<Pass> RenderAsync(string tag, PhotoStoryProject project, string bgmId)
        {
            var bgm = await bgmLib.EnsurePresetAsync(bgmId);
            Assert.NotNull(bgm);
            Interlocked.Exchange(ref cutRuns, 0);
            lock (loudnorms) loudnorms.Clear();
            lock (measurements) measurements.Clear();
            var before = Snapshot(cutCache);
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
            };
            var output = Path.Combine(outDir, tag + ".mp4");
            var sw = Stopwatch.StartNew();
            var res = await service.RenderWithProfileAsync(project, output, new StitchBgm(bgm!), null, PhotoStoryRenderProfile.MasterFor(project));
            sw.Stop();
            Assert.True(res.Ok, tag + ": " + res.Message);

            var fc = await RunAsync(ff, ["-hide_banner", "-i", output, "-map", "0:v:0", "-f", "null", "-"]);
            var fm = System.Text.RegularExpressions.Regex.Matches(fc.Err, @"frame=\s*(\d+)");
            var frames = fm.Count == 0 ? -1 : int.Parse(fm[^1].Groups[1].Value, Inv);
            var loud = await RunAsync(ff, ["-hide_banner", "-nostats", "-i", output, "-map", "0:a:0", "-af", "ebur128=peak=true", "-f", "null", "-"]);
            var lufs = FFmpegVideoStitchService.ParseEbur128Integrated(loud.Err) ?? double.NaN;
            var tp = PhotoStoryDeliveryGate.ParseEbur128TruePeak(loud.Err);
            var spec = await FFmpegVideoStitchService.ProbeOutroJoinAsync(ff, output);
            var outroAppended = project.BrandOutro && res.Message.Contains("아웃트로 무손실 결합", StringComparison.Ordinal);
            var expected = PhotoStoryDeliveryGate.ExpectedFrames(project.Cards, outroAppended);

            var after = Snapshot(cutCache);
            var added = new Dictionary<string, int>(StringComparer.Ordinal) { ["cut"] = 0, ["burn"] = 0, ["bgma"] = 0, ["outro"] = 0, ["edge"] = 0, ["segment"] = 0 };
            foreach (var name in after) if (!before.Contains(name)) added[Kind(name)]++;
            int burnHits = 0, bgmaHits = 0, outroHits = 0, joins = 0;
            lock (stitchers)
                foreach (var s in stitchers) { burnHits += s.BurnCacheHits; bgmaHits += s.BgmAudioCacheHits; outroHits += s.OutroCacheHits; joins += s.OutroLosslessJoins; }
            var runs = Volatile.Read(ref cutRuns);
            Measure? measured;
            lock (measurements) measured = measurements.Count == 0 ? null : measurements[^1];
            string loudnorm;
            lock (loudnorms) loudnorm = loudnorms.Count == 0 ? "(캐시 적중 — 이번 실행에 믹스 없음)" : loudnorms[^1];

            ledger.Append("== ").Append(tag).Append(' ').Append(sw.Elapsed.TotalSeconds.ToString("0.00", Inv)).Append("s cards=").Append(project.Cards.Count.ToString(Inv))
                  .Append(" outro=").Append(project.BrandOutro ? "on" : "off").Append(" bgm=").Append(bgmId).Append('\n')
                  .Append("  frames=").Append(frames.ToString(Inv)).Append('/').Append(expected.ToString(Inv))
                  .Append(" packets=").Append((spec?.Frames ?? -1).ToString(Inv)).Append(" ptsUniform=").Append(spec?.PtsUniform.ToString() ?? "n/a")
                  .Append(" rate=").Append(spec?.FrameRate ?? "n/a").Append(" tb=").Append(spec?.TimeBase ?? "n/a")
                  .Append(" lufs=").Append(lufs.ToString("0.0", Inv)).Append(" tp=").Append(tp?.ToString("0.0", Inv) ?? "n/a").Append(" deliverable=").Append(res.Delivery!.IsDeliverable).Append('\n')
                  .Append("  cut ffmpeg runs=").Append(runs.ToString(Inv)).Append(" cut hits=").Append((project.Cards.Count - runs).ToString(Inv)).Append('/').Append(project.Cards.Count.ToString(Inv))
                  .Append(" stitch hits: burn=").Append(burnHits.ToString(Inv)).Append(" bgma=").Append(bgmaHits.ToString(Inv))
                  .Append(" outro=").Append(outroHits.ToString(Inv)).Append(" losslessJoins=").Append(joins.ToString(Inv)).Append('\n')
                  .Append("  cache added: ").Append(string.Join(' ', added.Select(static kv => kv.Key + "=" + kv.Value.ToString(Inv)))).Append('\n');
            if (measured is { Raw: { } raw, Aligned: { } al })
            {
                var target = FFmpegVideoStitchService.LinearHoldTargetI(al);
                var gain = target - al.InputI;
                ledger.Append("  measured: loudnormI=").Append(raw.InputI.ToString("0.00", Inv)).Append(" r128I=").Append(measured.Meter?.ToString("0.0", Inv) ?? "n/a")
                      .Append(" alignedI=").Append(al.InputI.ToString("0.00", Inv)).Append(" TP=").Append(al.InputTp.ToString("0.00", Inv)).Append(" LRA=").Append(al.InputLra.ToString("0.00", Inv))
                      .Append(" targetI=").Append(target.ToString("0.00", Inv)).Append(" gain=").Append(gain.ToString("0.00", Inv)).Append(" (loudnorm-only gain ")
                      .Append((FFmpegVideoStitchService.LinearHoldTargetI(raw) - raw.InputI).ToString("0.00", Inv)).Append(") TP+gain=").Append((al.InputTp + gain).ToString("0.00", Inv))
                      .Append(" linearHolds=").Append(PhotoStoryFortyFirstPassRealFfmpegTests.LinearHolds(al, targetI: target)).Append('\n');
            }
            ledger.Append("  loudnorm: ").Append(loudnorm).Append('\n').Append("  msg: ").Append(res.Message.Replace('\n', ' ')).Append('\n');
            return new Pass(tag, res, frames, expected, spec, lufs, tp, runs, project.Cards.Count - runs, burnHits, bgmaHits, outroHits, joins, added, measured, loudnorm, Momentary(loud.Err), output);
        }

        PhotoStoryProject Project(int count, bool outro, int captioned)
        {
            var p = new PhotoStoryProject { Title = "외관촬영" };
            for (var k = 0; k < count; k++)
                p.Cards.Add(new PhotoStoryCard { ImagePath = photos[k], Caption = k < captioned ? "외관 컷 " + (k + 1).ToString(Inv) + " — 설비 외관 점검" : "" });
            PhotoStoryStylePresets.Apply(p, PhotoStoryStylePreset.DynamicCf);
            p.TransitionSfx = false;   // 전환 효과음은 내려받기 의존 — 원장 대상 밖
            p.BrandOutro = outro;
            if (outro) { p.OutroCompany = "PromptFlow"; p.OutroSlogan = "44차 계측 정렬"; }
            return p;
        }

        var passes = new List<Pass>();
        try
        {
            passes.Add(await RenderAsync("outro_2pass", Project(9, outro: true, captioned: 9), "future_tech_pulse"));
            passes.Add(await RenderAsync("duck_contrast", Project(9, outro: true, captioned: 4), "future_tech_pulse"));
            passes.Add(await RenderAsync("full_first", Project(9, outro: false, captioned: 9), "future_tech_pulse"));
            passes.Add(await RenderAsync("pass44_full", Project(9, outro: false, captioned: 9), "future_tech_pulse"));   // 납품본 = 캐시 적중
            passes.Add(await RenderAsync("cf15_2pass", Project(5, outro: false, captioned: 5), "calm_piano_pad"));
        }
        finally
        {
            File.WriteAllText(Path.Combine(outDir, "ledger44.txt"), ledger.ToString());
            _output.WriteLine(ledger.ToString());
        }

        Pass outroP = passes[0], contrast = passes[1], first = passes[2], full = passes[3], cf15 = passes[4];
        var spans = SrtSpans(Path.ChangeExtension(contrast.Output, ".srt"));
        Assert.NotEmpty(spans);
        var duckEnd = spans.Max(static s => s.B);
        var contrastEnd = contrast.Expected / (double)MotionFilterCompiler.StandardFps - BrandOutro.DurationSec;
        var depth = MeanLoudness(contrast.Momentary, duckEnd + 0.6, contrastEnd - 0.2) - MeanLoudness(contrast.Momentary, 1, duckEnd - 0.2);
        var line = "duck_contrast: duckEnd " + duckEnd.ToString("0.00", Inv) + " s · depth " + depth.ToString("0.00", Inv) + " dB";
        File.AppendAllText(Path.Combine(outDir, "ledger44.txt"), line + "\n");
        _output.WriteLine(line);

        // 납품 불변식 — 모든 완성 파일
        foreach (var p in passes)
        {
            Assert.True(p.Frames == p.Expected, p.Tag + " frames " + p.Frames.ToString(Inv) + "/" + p.Expected.ToString(Inv));
            Assert.True(p.Spec is { PtsUniform: true }, p.Tag + " PTS 불균일");
            Assert.Equal(p.Expected, p.Spec!.Frames);
            Assert.Equal(FFmpegVideoStitchService.OutroFrameRate, p.Spec.FrameRate);
            Assert.True(p.Result.Delivery!.IsDeliverable, p.Tag + " 납품 검수 실패: " + p.Result.Message);
            Assert.InRange(p.Lufs, -14.5, -13.5);
            Assert.True(p.TruePeak is <= -1.0, p.Tag + " TP " + (p.TruePeak?.ToString("0.0", Inv) ?? "n/a"));
        }
        foreach (var p in new[] { outroP, contrast, first, cf15 })
        {
            Assert.Contains(":linear=true", p.Loudnorm, StringComparison.Ordinal);
            Assert.True(p.Measured is { Raw: not null, Meter: not null, Aligned: not null }, p.Tag + " 1차 측정 · 계측 누락");
            Assert.True(p.Measured!.Aligned!.InputI >= p.Measured.Raw!.InputI, p.Tag + " 정렬이 measured_I 를 내렸다");
            Assert.True(PhotoStoryFortyFirstPassRealFfmpegTests.LinearHolds(p.Measured.Aligned, targetI: FFmpegVideoStitchService.LinearHoldTargetI(p.Measured.Aligned)), p.Tag + " 2패스 선형 이탈");
        }
        Assert.True(double.IsFinite(depth), "덕킹 깊이 측정 불가: " + line);
        Assert.True(depth >= 6.0, "부분 자막 덕킹 깊이 부족(43차 실측 7.30 · 동적 모드 2.31): " + line);

        // 44차 첫 측정 실행(2026-12-27 · ffmpeg 9.0.2 · ebur128 요약 소수 1자리) 값 — 43차: 마스터 −13.7 · 아웃트로 −13.9 · 부분 자막 −14.3 · cf15 −13.7
        Assert.Equal(-36.19, first.Measured!.Raw!.InputI, 2);        // loudnorm JSON 은 43차와 같다(계측기 삽입 무영향)
        Assert.Equal(-35.9, first.Measured.Meter!.Value, 2);
        Assert.Equal(-35.9, first.Measured.Aligned!.InputI, 2);
        Assert.Equal(-14.0, Math.Round(first.Lufs, 1));                // 상단 여유(−13.5 까지) 0.2 → 0.5 LU
        Assert.Equal(-14.0, Math.Round(outroP.Lufs, 1));
        Assert.Equal(-14.0, Math.Round(cf15.Lufs, 1));
        Assert.Equal(-14.3, Math.Round(contrast.Lufs, 1));
        // 부분 자막(TP 트림 구간)은 계측 차이가 문턱(0.05) 안 — 43차 문자열 그대로
        Assert.Equal("loudnorm=I=-14.25:TP=-1.0:LRA=11:measured_I=-29.91:measured_TP=-16.71:measured_LRA=8.1:measured_thresh=-40.21:offset=-2.01:linear=true", contrast.Loudnorm);

        // 납품본 = 컷 · 번인 · BGM 마스터 전량 캐시 적중 · 콜드 렌더와 같은 바이트
        Assert.Equal(0, full.CutRuns);
        Assert.Equal(1, full.BurnHits);
        Assert.Equal(1, full.BgmaHits);
        Assert.Equal(0, full.Added.Values.Sum());
        Assert.True(File.ReadAllBytes(first.Output).AsSpan().SequenceEqual(File.ReadAllBytes(full.Output)), "재렌더 바이트 불일치");
        Assert.Equal(1, outroP.LosslessJoins);
        Assert.Equal(first.Expected + FFmpegVideoStitchService.OutroFrames, outroP.Expected);
    }
}
