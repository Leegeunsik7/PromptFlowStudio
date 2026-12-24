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
using PromptFlowStudio.Services.Storyboard;
using Xunit;

namespace PromptFlowStudio.Tests;

/// <summary>
/// 🏁 42차 — 아웃트로 덕킹 연장(<see cref="FFmpegVideoStitchService.ExtendDuckOverOutro"/>). 마지막 컷이 덕킹 중이면 아웃트로 1.5초도 같은 덕킹으로 잇는다.
/// 41차 원장: 아웃트로 포함 9컷은 아웃트로 첫 프레임에서 BGM 이 덕킹에서 풀려 measured_TP −24.76 → −19.88 · TP+게인 +1.51 → <c>loudnorm</c> 동적 모드.
/// </summary>
public sealed class PhotoStoryFortySecondPassTests
{
    private static readonly AudioDuckWindow[] Two = [new(0, 4), new(6, 10)];

    [Fact]
    public void ExtendDuckOverOutro_LastWindowAtMainEnd_StretchesToOutroEnd()
    {
        var r = FFmpegVideoStitchService.ExtendDuckOverOutro(Two, 10, 1.5);
        Assert.Equal(2, r.Length);
        Assert.Equal(new AudioDuckWindow(0, 4), r[0]);
        Assert.Equal(new AudioDuckWindow(6, 11.5), r[1]);
        Assert.Equal(10, Two[1].EndSec);   // 원본 배열 불변
        // 아웃트로 구간 안 게인 = 덕킹 게인(풀리지 않는다)
        Assert.Equal(FFmpegVideoStitchService.DuckGain, FFmpegVideoStitchService.DuckGainAt(r, 10.75), 9);
        Assert.Equal(1.0, FFmpegVideoStitchService.DuckGainAt(Two, 10.75), 9);
    }

    [Fact]
    public void ExtendDuckOverOutro_LastCutUnducked_KeepsWindows()
    {
        AudioDuckWindow[] w = [new(0, 4)];
        Assert.Same(w, FFmpegVideoStitchService.ExtendDuckOverOutro(w, 10, 1.5));
        AudioDuckWindow[] none = [];
        Assert.Same(none, FFmpegVideoStitchService.ExtendDuckOverOutro(none, 10, 1.5));
        Assert.Same(Two, FFmpegVideoStitchService.ExtendDuckOverOutro(Two, 10, 0));
        Assert.Same(Two, FFmpegVideoStitchService.ExtendDuckOverOutro(Two, double.NaN, 1.5));
    }

    [Fact]
    public void ExtendDuckOverOutro_WindowEndPastMain_NeverShrinks()
    {
        AudioDuckWindow[] w = [new(0, 12)];
        Assert.Equal(new AudioDuckWindow(0, 12), FFmpegVideoStitchService.ExtendDuckOverOutro(w, 10, 1.5)[0]);
        Assert.Throws<ArgumentNullException>(() => FFmpegVideoStitchService.ExtendDuckOverOutro(null!, 10, 1.5));
    }

    [Fact]
    public void BuildDuckWindows_AllCaptionedPlusOutro_EndsDuckedThroughOutro()
    {
        var cuts = new List<StitchCut> { new("a.mp4", 2.5, null), new("b.mp4", 2.5, null) };
        var subs = new List<SubtitleCut> { new(2.5, "하나"), new(2.5, "둘") };
        var duck = FFmpegVideoStitchService.BuildDuckWindows(cuts, narrationMuxed: false, subs);
        var ext = FFmpegVideoStitchService.ExtendDuckOverOutro(duck, FFmpegVideoStitchService.TotalDurationOf(cuts), BrandOutro.DurationSec);
        Assert.Single(ext);
        Assert.Equal(5 + BrandOutro.DurationSec, ext[0].EndSec, 9);
        var filter = FFmpegVideoStitchService.BuildDuckVolumeFilter(ext)!;
        Assert.Contains("(6.65-t)/0.15", filter, StringComparison.Ordinal);   // 끝 = 5 + 1.5 + 릴리즈 0.15
    }
}

/// <summary>
/// 🏁 42차 실 ffmpeg 원장(opt-in) — 아웃트로 포함 2패스가 선형을 유지하는지 · 덕킹 깊이가 보존되는지 · 아웃트로 없는 마스터가 41차와 같은 실측값인지.
/// 환경변수(<c>PFS_FFMPEG</c> · <c>PFS_PASS42_PHOTOS</c> · <c>PFS_PASS42_OUT</c>)가 없으면 건너뜀.
/// </summary>
[Collection("SerialHeavyFfmpeg")]
public sealed class PhotoStoryFortySecondPassRealFfmpegTests
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private readonly Xunit.Abstractions.ITestOutputHelper _output;

    public PhotoStoryFortySecondPassRealFfmpegTests(Xunit.Abstractions.ITestOutputHelper output) => _output = output;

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

    /// <summary>ebur128 프레임 로그(<c>t: … M: …</c>)에서 순간 라우드니스(400ms) 시계열.</summary>
    private static List<(double T, double M)> Momentary(string err)
    {
        var list = new List<(double, double)>();
        foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(err, @"t:\s*([0-9.]+)\s+TARGET:[^M]*M:\s*(-?[0-9.]+|-inf)"))
            if (double.TryParse(m.Groups[2].Value, NumberStyles.Float, Inv, out var v)) list.Add((double.Parse(m.Groups[1].Value, Inv), v));
        return list;
    }

    /// <summary>[a, b] 구간 순간 라우드니스의 전력 평균(dB). 표본 없음 = NaN.</summary>
    private static double MeanLoudness(List<(double T, double M)> s, double a, double b)
    {
        double sum = 0; var n = 0;
        foreach (var (t, m) in s) if (t >= a && t <= b && m > -70) { sum += Math.Pow(10, m / 10); n++; }
        return n == 0 ? double.NaN : 10 * Math.Log10(sum / n);
    }

    /// <summary>SRT 자막 구간(초).</summary>
    private static List<(double A, double B)> SrtSpans(string path)
    {
        var list = new List<(double, double)>();
        static double Sec(System.Text.RegularExpressions.Group g) => TimeSpan.ParseExact(g.Value, @"hh\:mm\:ss\,fff", Inv).TotalSeconds;
        foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(File.ReadAllText(path), @"(\d\d:\d\d:\d\d,\d\d\d) --> (\d\d:\d\d:\d\d,\d\d\d)"))
            list.Add((Sec(m.Groups[1]), Sec(m.Groups[2])));
        return list;
    }

    private sealed record Pass(string Tag, PhotoStoryResult Result, int Frames, int Expected, FFmpegVideoStitchService.OutroJoinSpec? Spec, double Lufs, double? TruePeak,
        FFmpegVideoStitchService.LoudnessMeasurement? Measured, string Loudnorm, List<(double T, double M)> Momentary, string Output);

    [Fact]
    public async Task Tool_OutroTwoPassLinear_DuckDepth_MasterUnchanged_Ledger()
    {
        var ff = Environment.GetEnvironmentVariable("PFS_FFMPEG");
        var folder = Environment.GetEnvironmentVariable("PFS_PASS42_PHOTOS");
        var outDir = Environment.GetEnvironmentVariable("PFS_PASS42_OUT");
        if (string.IsNullOrWhiteSpace(ff) || !File.Exists(ff) || string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder) || string.IsNullOrWhiteSpace(outDir)) return;   // opt-in
        var depthDir = Environment.GetEnvironmentVariable("PFS_PASS42_DEPTH");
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
        var loudnorms = new List<string>();
        var measurements = new List<FFmpegVideoStitchService.LoudnessMeasurement>();
        FfmpegRunner traced = async (exe, args, c) =>
        {
            for (var i = 0; i < args.Count; i++)
                for (var at = args[i].IndexOf("loudnorm=", StringComparison.Ordinal); at >= 0; at = args[i].IndexOf("loudnorm=", at + 1, StringComparison.Ordinal))
                {
                    var end = args[i].IndexOfAny([',', '[', ';'], at);
                    lock (loudnorms) loudnorms.Add(end < 0 ? args[i][at..] : args[i][at..end]);
                }
            return await gpu.RunAsync(exe, args, c);
        };
        FFmpegVideoStitchService.FfmpegLoudnessProber prober = async (f, measureArgs, c) =>   // 앱 기본 실행기와 같은 2패스 실측
        {
            var r = await RunAsync(f, measureArgs);
            var m = r.Code == 0 ? FFmpegVideoStitchService.ParseLoudnormJson(r.Err) : null;
            if (m is not null) lock (measurements) measurements.Add(m);
            return m;
        };

        async Task<Pass> RenderAsync(string tag, PhotoStoryProject project)
        {
            var bgm = await bgmLib.EnsurePresetAsync("future_tech_pulse");
            Assert.NotNull(bgm);
            lock (loudnorms) loudnorms.Clear();
            lock (measurements) measurements.Clear();
            var service = new PhotoStoryService(() => ff, traced, outro => new FFmpegVideoStitchService(() => ff, traced, static async (f, v, c) => (await MediaProbeCache.Shared.GetAsync(f, v, c))?.Probe)
            {
                BrandOutroProvider = () => outro,
                DurationProber = static async (f, v, c) => (await MediaProbeCache.Shared.GetAsync(f, v, c))?.DurationSec,
                StreamSpecProber = static async (f, v, c) => (await MediaProbeCache.Shared.GetAsync(f, v, c))?.Spec,
                JoinProber = static (f, v, c) => FFmpegVideoStitchService.ProbeOutroJoinAsync(f, v, c),
                SegmentEncodePlanner = gpu.PlanAsync,
                LoudnessProber = prober,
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
            var sum = loud.Err.LastIndexOf("Summary:", StringComparison.Ordinal);
            var iAt = sum < 0 ? -1 : loud.Err.IndexOf("I:", sum, StringComparison.Ordinal);
            var lufs = iAt < 0 ? double.NaN : double.Parse(loud.Err[(iAt + 2)..].TrimStart().Split(' ')[0], NumberStyles.Float, Inv);
            var tp = PhotoStoryDeliveryGate.ParseEbur128TruePeak(loud.Err);
            var spec = await FFmpegVideoStitchService.ProbeOutroJoinAsync(ff, output);
            var outroAppended = project.BrandOutro && res.Message.Contains("아웃트로 무손실 결합", StringComparison.Ordinal);
            var expected = PhotoStoryDeliveryGate.ExpectedFrames(project.Cards, outroAppended);
            FFmpegVideoStitchService.LoudnessMeasurement? measured;
            lock (measurements) measured = measurements.Count == 0 ? null : measurements[^1];
            string loudnorm;
            lock (loudnorms) loudnorm = loudnorms.Count == 0 ? "(캐시 적중 — 이번 실행에 믹스 없음)" : loudnorms[^1];

            ledger.Append("== ").Append(tag).Append(' ').Append(sw.Elapsed.TotalSeconds.ToString("0.00", Inv)).Append("s outro=").Append(project.BrandOutro ? "on" : "off").Append('\n')
                  .Append("  frames=").Append(frames.ToString(Inv)).Append('/').Append(expected.ToString(Inv))
                  .Append(" packets=").Append((spec?.Frames ?? -1).ToString(Inv)).Append(" ptsUniform=").Append(spec?.PtsUniform.ToString() ?? "n/a")
                  .Append(" rate=").Append(spec?.FrameRate ?? "n/a")
                  .Append(" lufs=").Append(lufs.ToString("0.0", Inv)).Append(" tp=").Append(tp?.ToString("0.0", Inv) ?? "n/a").Append(" deliverable=").Append(res.Delivery!.IsDeliverable).Append('\n');
            if (measured is not null)
            {
                var gain = -14 - measured.InputI;
                ledger.Append("  measured: I=").Append(measured.InputI.ToString("0.00", Inv)).Append(" TP=").Append(measured.InputTp.ToString("0.00", Inv))
                      .Append(" LRA=").Append(measured.InputLra.ToString("0.00", Inv)).Append(" gain=").Append(gain.ToString("0.00", Inv))
                      .Append(" TP+gain=").Append((measured.InputTp + gain).ToString("0.00", Inv))
                      .Append(" linearHolds=").Append(PhotoStoryFortyFirstPassRealFfmpegTests.LinearHolds(measured)).Append('\n');
            }
            ledger.Append("  loudnorm: ").Append(loudnorm).Append('\n').Append("  msg: ").Append(res.Message.Replace('\n', ' ')).Append('\n');
            return new Pass(tag, res, frames, expected, spec, lufs, tp, measured, loudnorm, Momentary(loud.Err), output);
        }

        PhotoStoryProject Project(bool outro, int captioned)
        {
            var p = new PhotoStoryProject { Title = "외관촬영" };
            for (var k = 0; k < 9; k++)
                p.Cards.Add(new PhotoStoryCard { ImagePath = photos[k], Caption = k < captioned ? "외관 컷 " + (k + 1).ToString(Inv) + " — 설비 외관 점검" : "" });
            PhotoStoryStylePresets.Apply(p, PhotoStoryStylePreset.DynamicCf);
            p.TransitionSfx = false;
            p.BrandOutro = outro;
            if (outro) { p.OutroCompany = "PromptFlow"; p.OutroSlogan = "42차 아웃트로 덕킹"; }
            return p;
        }

        var passes = new List<Pass>();
        try
        {
            passes.Add(await RenderAsync("outro_2pass", Project(outro: true, captioned: 9)));    // 41차와 같은 구성 — 아웃트로까지 덕킹
            passes.Add(await RenderAsync("full_2pass", Project(outro: false, captioned: 9)));    // 아웃트로 없는 마스터 — 41차와 같은 실측값이어야 한다
            passes.Add(await RenderAsync("duck_contrast", Project(outro: true, captioned: 4)));  // 앞 4컷만 자막 — 덕킹 깊이 실측 · 마지막 컷 무덕킹이라 연장 없음
        }
        finally
        {
            File.WriteAllText(Path.Combine(outDir, "ledger42.txt"), ledger.ToString());
            _output.WriteLine(ledger.ToString());
        }

        foreach (var p in passes)
        {
            Assert.True(p.Frames == p.Expected, p.Tag + " frames " + p.Frames.ToString(Inv) + "/" + p.Expected.ToString(Inv));
            Assert.True(p.Spec is { PtsUniform: true }, p.Tag + " PTS 불균일");
            Assert.Equal(FFmpegVideoStitchService.OutroFrameRate, p.Spec!.FrameRate);
            Assert.True(p.Result.Delivery!.IsDeliverable, p.Tag + " 납품 검수 실패: " + p.Result.Message);
            Assert.InRange(p.Lufs, -14.5, -13.5);
            Assert.True(p.TruePeak is <= -1.0, p.Tag + " TP " + (p.TruePeak?.ToString("0.0", Inv) ?? "n/a"));
            Assert.NotNull(p.Measured);
            Assert.Contains(":linear=true", p.Loudnorm, StringComparison.Ordinal);
        }
        Pass outroP = passes[0], full = passes[1], contrast = passes[2];
        // 42차 수정 대상: 아웃트로 포함(마지막 컷 덕킹) · 아웃트로 없는 마스터는 선형 유지.
        // duck_contrast(무덕킹 5컷)는 아웃트로와 무관하게 무덕킹 BGM 의 TP − I 가 13 dB 를 넘어 목표 −14 로는 동적 모드(실측 TP+게인 −0.80).
        // 43차: 근소 초과는 목표 I 를 −14.25 로 낮춰 선형 유지(LinearHoldTargetI) — 덕킹 깊이 2.31 → 7.30 dB 실측.
        Assert.True(PhotoStoryFortyFirstPassRealFfmpegTests.LinearHolds(contrast.Measured!, targetI: FFmpegVideoStitchService.LinearHoldTargetI(contrast.Measured!)), "부분 자막 2패스 선형 이탈");
        Assert.True(PhotoStoryFortyFirstPassRealFfmpegTests.LinearHolds(outroP.Measured!), "아웃트로 포함 2패스 선형 이탈");
        Assert.True(PhotoStoryFortyFirstPassRealFfmpegTests.LinearHolds(full.Measured!), "마스터 2패스 선형 이탈");
        Assert.Equal(full.Measured!.InputTp, outroP.Measured!.InputTp, 2);   // 아웃트로가 피크를 더하지 않는다(41차: −24.76 → −19.88)

        // 아웃트로 없는 마스터 = 41차 원장과 같은 1차 실측(measured I −36.19 · TP −24.76) · 같은 −13.7 LUFS
        Assert.Equal(-36.19, full.Measured!.InputI, 2);
        Assert.Equal(-24.76, full.Measured.InputTp, 2);
        Assert.Equal(-13.7, Math.Round(full.Lufs, 1));

        // 아웃트로 포함: 본편 구간 순간 라우드니스가 아웃트로 없는 마스터와 같은 꼴(선형 = 일정 게인 차)
        var mainEnd = full.Expected / (double)MotionFilterCompiler.StandardFps;
        var shift = MeanLoudness(outroP.Momentary, 1, mainEnd - 0.5) - MeanLoudness(full.Momentary, 1, mainEnd - 0.5);
        double worst = 0;
        for (var t = 1.0; t + 1 <= mainEnd - 0.5; t += 1)
            worst = Math.Max(worst, Math.Abs(MeanLoudness(outroP.Momentary, t, t + 1) - MeanLoudness(full.Momentary, t, t + 1) - shift));
        // 덕킹 깊이(자막 구간 vs 자막 없는 구간 · 릴리즈 램프 0.3초 떼고)
        var spans = SrtSpans(Path.ChangeExtension(contrast.Output, ".srt"));
        Assert.NotEmpty(spans);
        var duckEnd = spans.Max(static s => s.B);
        var contrastEnd = contrast.Expected / (double)MotionFilterCompiler.StandardFps - BrandOutro.DurationSec;
        var depth = MeanLoudness(contrast.Momentary, duckEnd + 0.6, contrastEnd - 0.2) - MeanLoudness(contrast.Momentary, 1, duckEnd - 0.2);
        var line = "outro vs master: main shift " + shift.ToString("0.00", Inv) + " dB · worst 1s deviation " + worst.ToString("0.00", Inv)
                 + " dB | duck_contrast: duckEnd " + duckEnd.ToString("0.00", Inv) + " s · depth " + depth.ToString("0.00", Inv) + " dB";
        File.AppendAllText(Path.Combine(outDir, "ledger42.txt"), line + "\n");
        _output.WriteLine(line);
        Assert.True(worst <= 1.0, "아웃트로 포함 본편 음량 꼴이 마스터와 다름: " + line);
        Assert.True(double.IsFinite(depth), "덕킹 깊이 측정 불가: " + line);
        Assert.True(depth >= 6.0, "부분 자막 덕킹 깊이 부족(43차 실측 7.30 · 동적 모드 2.31): " + line);
    }
}
