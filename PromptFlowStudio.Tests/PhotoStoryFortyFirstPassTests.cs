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
/// 📸 포토 스토리 41차 실 ffmpeg 원장(opt-in) — 라우드니스 방식 가르기. 40차 원장은 주입 실행기라 합본기의 라우드니스 실측기가 꺼져
/// <b>1패스(동적) <c>loudnorm</c></b> 으로 돌았다(앱 기본 실행기 = 2패스 선형). 같은 구성을 실측기 유무로 나란히 돌려
/// ① 15초 CF(5컷 · 잔잔한 음원)의 통합 라우드니스가 방식에 따라 어떻게 다른지 ② 2패스 선형이 실제로 유지되는지
/// (<c>measured_TP + 게인 ≤ −1.0</c> · <c>measured_LRA ≤ 11</c> — 아니면 <c>loudnorm</c> 이 조용히 동적 모드로 떨어진다)
/// ③ 앱과 같은 2패스 구성의 9컷 마스터(<c>pass41_full.mp4</c>) 납품 불변식과 캐시 적중을 기록한다. 환경변수가 없으면 건너뜀. 제품 코드는 건드리지 않는다.
/// </summary>
[Collection("SerialHeavyFfmpeg")]
public sealed class PhotoStoryFortyFirstPassRealFfmpegTests
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private readonly Xunit.Abstractions.ITestOutputHelper _output;

    public PhotoStoryFortyFirstPassRealFfmpegTests(Xunit.Abstractions.ITestOutputHelper output) => _output = output;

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

    /// <summary><c>loudnorm</c> 이 2패스 선형을 유지하는 조건(af_loudnorm 의 판정과 같은 식) — 게인을 건 뒤 트루 피크가 목표 이하이고 측정 범위가 목표 범위 이하.</summary>
    internal static bool LinearHolds(FFmpegVideoStitchService.LoudnessMeasurement m, double targetI = -14, double targetTp = -1.0, double targetLra = 11)
        => m.InputTp + (targetI - m.InputI) <= targetTp && m.InputLra <= targetLra;

    [Theory]
    [InlineData(-30.0, -18.0, 5.0, true)]    // 게인 +16 → 피크 −2.0 ≤ −1.0
    [InlineData(-30.0, -16.5, 5.0, false)]   // 게인 +16 → 피크 −0.5 > −1.0 → 동적 모드로 떨어진다
    [InlineData(-30.0, -18.0, 12.0, false)]  // 범위 12 LU > 11
    [InlineData(-14.0, -1.0, 11.0, true)]    // 경계 포함
    public void LinearHolds_FollowsTruePeakHeadroomAndRange(double inputI, double inputTp, double inputLra, bool expected)
        => Assert.Equal(expected, LinearHolds(new FFmpegVideoStitchService.LoudnessMeasurement(inputI, inputTp, inputLra, inputI - 10, 0)));

    private sealed record Pass(string Tag, bool TwoPass, PhotoStoryResult Result, int Frames, int Expected, FFmpegVideoStitchService.OutroJoinSpec? Spec, double Lufs, double? TruePeak,
        int CutRuns, int CutHits, int BurnHits, int BgmaHits, int OutroHits, int LosslessJoins, Dictionary<string, int> Added,
        FFmpegVideoStitchService.LoudnessMeasurement? Measured, string Loudnorm);

    /// <summary>
    /// 🧰 opt-in 원장 — <c>PFS_PASS41_PHOTOS</c>(사진 폴더) · <c>PFS_PASS41_OUT</c>(작업 폴더 · 비어 있어야 콜드) · <c>PFS_FFMPEG</c> · 선택 <c>PFS_PASS41_DEPTH</c>(깊이 맵 캐시 — 읽기만).
    /// 결과 = <c>{OUT}/ledger41.txt</c>.
    /// </summary>
    [Fact]
    public async Task Tool_LoudnessOnePassVsTwoPass_AndAppEquivalentMaster_Ledger()
    {
        var ff = Environment.GetEnvironmentVariable("PFS_FFMPEG");
        var folder = Environment.GetEnvironmentVariable("PFS_PASS41_PHOTOS");
        var outDir = Environment.GetEnvironmentVariable("PFS_PASS41_OUT");
        if (string.IsNullOrWhiteSpace(ff) || !File.Exists(ff) || string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder) || string.IsNullOrWhiteSpace(outDir)) return;   // opt-in
        var depthDir = Environment.GetEnvironmentVariable("PFS_PASS41_DEPTH");
        var photos = Directory.GetFiles(folder)
            .Where(static f => f.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase))
            .OrderBy(static f => f, StringComparer.OrdinalIgnoreCase).ToArray();
        Assert.True(photos.Length >= 5, "사진 5장 이상 필요: " + photos.Length.ToString(Inv));
        Directory.CreateDirectory(outDir);
        var cutCache = Path.Combine(outDir, "cuts");
        var ledger = new StringBuilder();
        var bgmLib = new BuiltInBgmLibraryService(Path.Combine(outDir, "bgm"), () => ff, null);

        var probe = (Func<string, string, CancellationToken, Task<double?>>)Delegate.CreateDelegate(typeof(Func<string, string, CancellationToken, Task<double?>>),
            typeof(GpuEncodeRunner).GetMethod("ProbeDurationAsync", BindingFlags.NonPublic | BindingFlags.Static)!);
        var gpu = new GpuEncodeRunner(new HardwareAccelDetector(() => ff), null, enabled: true, probe);
        var cutRuns = 0;
        var limiters = new SortedSet<string>(StringComparer.Ordinal);
        var loudnorms = new List<string>();                                           // 이번 렌더의 믹스 인자에 실제로 들어간 loudnorm 필터
        var measurements = new List<FFmpegVideoStitchService.LoudnessMeasurement>();  // 이번 렌더의 1차 실측값
        FfmpegRunner traced = async (exe, args, c) =>
        {
            if (Path.GetFileName(args[^1]).StartsWith("photo_", StringComparison.Ordinal)) Interlocked.Increment(ref cutRuns);
            for (var i = 0; i < args.Count; i++)
            {
                var a = args[i];
                for (var at = a.IndexOf("alimiter=", StringComparison.Ordinal); at >= 0; at = a.IndexOf("alimiter=", at + 1, StringComparison.Ordinal))
                {
                    var end = a.IndexOfAny([',', '[', ';'], at);
                    lock (limiters) limiters.Add(end < 0 ? a[at..] : a[at..end]);
                }
                for (var at = a.IndexOf("loudnorm=", StringComparison.Ordinal); at >= 0; at = a.IndexOf("loudnorm=", at + 1, StringComparison.Ordinal))
                {
                    var end = a.IndexOfAny([',', '[', ';'], at);
                    lock (loudnorms) loudnorms.Add(end < 0 ? a[at..] : a[at..end]);
                }
            }
            return await gpu.RunAsync(exe, args, c);
        };
        // 앱 기본 실행기와 같은 2패스 실측(주입 실행기는 실측기가 꺼져 1패스로 빠진다 — 40차 원장이 그 상태였다)
        FFmpegVideoStitchService.FfmpegLoudnessProber prober = async (f, measureArgs, c) =>
        {
            var r = await RunAsync(f, measureArgs);
            var m = r.Code == 0 ? FFmpegVideoStitchService.ParseLoudnormJson(r.Err) : null;
            if (m is not null) lock (measurements) measurements.Add(m);
            return m;
        };

        async Task<Pass> RenderAsync(string tag, PhotoStoryProject project, string bgmId, bool twoPass)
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
                    LoudnessProber = twoPass ? prober : null,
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

            var fc = await RunAsync(ff, ["-hide_banner", "-i", output, "-map", "0:v:0", "-f", "null", "-"]);   // 실제 디코드 프레임 수
            var fm = System.Text.RegularExpressions.Regex.Matches(fc.Err, @"frame=\s*(\d+)");
            var frames = fm.Count == 0 ? -1 : int.Parse(fm[^1].Groups[1].Value, Inv);
            var loud = await RunAsync(ff, ["-hide_banner", "-nostats", "-i", output, "-map", "0:a:0", "-af", "ebur128=peak=true", "-f", "null", "-"]);
            var sum = loud.Err.LastIndexOf("Summary:", StringComparison.Ordinal);
            var iAt = sum < 0 ? -1 : loud.Err.IndexOf("I:", sum, StringComparison.Ordinal);
            var lufs = iAt < 0 ? double.NaN : double.Parse(loud.Err[(iAt + 2)..].TrimStart().Split(' ')[0], NumberStyles.Float, Inv);
            var tp = PhotoStoryDeliveryGate.ParseEbur128TruePeak(loud.Err);
            var spec = await FFmpegVideoStitchService.ProbeOutroJoinAsync(ff, output);
            var d = res.Delivery!;
            var outroAppended = project.BrandOutro && res.Message.Contains("아웃트로 무손실 결합", StringComparison.Ordinal);
            var expected = PhotoStoryDeliveryGate.ExpectedFrames(project.Cards, outroAppended);

            var after = Snapshot(cutCache);
            var added = new Dictionary<string, int>(StringComparer.Ordinal) { ["cut"] = 0, ["burn"] = 0, ["bgma"] = 0, ["outro"] = 0, ["edge"] = 0, ["segment"] = 0 };
            foreach (var name in after) if (!before.Contains(name)) added[Kind(name)]++;
            int burnHits = 0, bgmaHits = 0, outroHits = 0, joins = 0;
            lock (stitchers)
                foreach (var s in stitchers) { burnHits += s.BurnCacheHits; bgmaHits += s.BgmAudioCacheHits; outroHits += s.OutroCacheHits; joins += s.OutroLosslessJoins; }
            var runs = Volatile.Read(ref cutRuns);
            var cutHits = project.Cards.Count - runs;
            FFmpegVideoStitchService.LoudnessMeasurement? measured;
            lock (measurements) measured = measurements.Count == 0 ? null : measurements[^1];
            string loudnorm;
            lock (loudnorms) loudnorm = loudnorms.Count == 0 ? "(캐시 적중 — 이번 실행에 믹스 없음)" : loudnorms[^1];

            ledger.Append("== ").Append(tag).Append(' ').Append(sw.Elapsed.TotalSeconds.ToString("0.00", Inv)).Append("s cards=").Append(project.Cards.Count.ToString(Inv))
                  .Append(" outro=").Append(project.BrandOutro ? "on" : "off").Append(" bgm=").Append(bgmId).Append(" loudness=").Append(twoPass ? "2pass" : "1pass").Append('\n')
                  .Append("  frames=").Append(frames.ToString(Inv)).Append('/').Append(expected.ToString(Inv))
                  .Append(" packets=").Append((spec?.Frames ?? -1).ToString(Inv)).Append(" ptsUniform=").Append(spec?.PtsUniform.ToString() ?? "n/a")
                  .Append(" rate=").Append(spec?.FrameRate ?? "n/a").Append(" tb=").Append(spec?.TimeBase ?? "n/a")
                  .Append(" lufs=").Append(lufs.ToString("0.0", Inv)).Append(" tp=").Append(tp?.ToString("0.0", Inv) ?? "n/a").Append(" deliverable=").Append(d.IsDeliverable).Append('\n')
                  .Append("  cut ffmpeg runs=").Append(runs.ToString(Inv)).Append(" cut hits=").Append(cutHits.ToString(Inv)).Append('/').Append(project.Cards.Count.ToString(Inv))
                  .Append(" stitch hits: burn=").Append(burnHits.ToString(Inv)).Append(" bgma=").Append(bgmaHits.ToString(Inv))
                  .Append(" outro=").Append(outroHits.ToString(Inv)).Append(" losslessJoins=").Append(joins.ToString(Inv)).Append('\n')
                  .Append("  cache added: ").Append(string.Join(' ', added.Select(static kv => kv.Key + "=" + kv.Value.ToString(Inv)))).Append('\n');
            if (measured is not null)
            {
                var gain = -14 - measured.InputI;
                ledger.Append("  measured: I=").Append(measured.InputI.ToString("0.00", Inv)).Append(" TP=").Append(measured.InputTp.ToString("0.00", Inv))
                      .Append(" LRA=").Append(measured.InputLra.ToString("0.00", Inv)).Append(" thresh=").Append(measured.InputThresh.ToString("0.00", Inv))
                      .Append(" gain=").Append(gain.ToString("0.00", Inv)).Append(" TP+gain=").Append((measured.InputTp + gain).ToString("0.00", Inv))
                      .Append(" linearHolds=").Append(LinearHolds(measured)).Append('\n');
            }
            ledger.Append("  loudnorm: ").Append(loudnorm).Append('\n')
                  .Append("  msg: ").Append(res.Message.Replace('\n', ' ')).Append('\n');
            return new Pass(tag, twoPass, res, frames, expected, spec, lufs, tp, runs, cutHits, burnHits, bgmaHits, outroHits, joins, added, measured, loudnorm);
        }

        PhotoStoryProject Project(int count, bool outro)
        {
            var p = new PhotoStoryProject { Title = "외관촬영" };
            for (var k = 0; k < count; k++)
                p.Cards.Add(new PhotoStoryCard { ImagePath = photos[k], Caption = "외관 컷 " + (k + 1).ToString(Inv) + " — 설비 외관 점검" });
            PhotoStoryStylePresets.Apply(p, PhotoStoryStylePreset.DynamicCf);
            p.TransitionSfx = false;   // 전환 효과음은 내려받기 의존 — 원장 대상 밖
            p.BrandOutro = outro;
            if (outro) { p.OutroCompany = "PromptFlow"; p.OutroSlogan = "41차 라우드니스 방식"; }
            return p;
        }

        var passes = new List<Pass>();
        try
        {
            var nine = Math.Min(9, photos.Length);
            // ① 앱과 같은 2패스 — 아웃트로 포함 콜드 → 아웃트로 없는 마스터 2회(둘째 = 납품본 · 캐시 적중 내역)
            passes.Add(await RenderAsync("outro_2pass", Project(nine, outro: true), "future_tech_pulse", twoPass: true));
            passes.Add(await RenderAsync("full_first", Project(nine, outro: false), "future_tech_pulse", twoPass: true));
            passes.Add(await RenderAsync("pass41_full", Project(nine, outro: false), "future_tech_pulse", twoPass: true));
            // ② 같은 마스터를 1패스로(40차 원장 상태) — 방식 차이만 남는다
            passes.Add(await RenderAsync("full_1pass", Project(nine, outro: false), "future_tech_pulse", twoPass: false));
            // ③ 15초 CF(5컷 · 잔잔한 음원) — 1패스 vs 2패스
            passes.Add(await RenderAsync("cf15_1pass", Project(5, outro: false), "calm_piano_pad", twoPass: false));
            passes.Add(await RenderAsync("cf15_2pass", Project(5, outro: false), "calm_piano_pad", twoPass: true));
        }
        finally
        {
            ledger.Append("alimiter args seen: ").Append(limiters.Count == 0 ? "(none)" : string.Join(" | ", limiters)).Append('\n');
            File.WriteAllText(Path.Combine(outDir, "ledger41.txt"), ledger.ToString());
            _output.WriteLine(ledger.ToString());
        }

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
        Assert.Contains(FFmpegVideoStitchService.MasterTruePeakGuardFilter, limiters);
        Assert.Contains(FFmpegVideoStitchService.MasterLimiterFilter, limiters);

        // 방식 결선 — 2패스 실행의 믹스에는 실측값이 들어간 선형 필터, 1패스 실행에는 실측값 없는 단일 필터
        Pass outro = passes[0], first = passes[1], full = passes[2], full1 = passes[3], cf1 = passes[4], cf2 = passes[5];
        Assert.Contains(":linear=true", first.Loudnorm, StringComparison.Ordinal);
        Assert.Contains(":linear=true", cf2.Loudnorm, StringComparison.Ordinal);
        Assert.Equal(FFmpegVideoStitchService.LoudnessNormalizeFilter, full1.Loudnorm);
        Assert.Equal(FFmpegVideoStitchService.LoudnessNormalizeFilter, cf1.Loudnorm);
        Assert.NotNull(first.Measured);
        Assert.NotNull(cf2.Measured);
        Assert.NotNull(outro.Measured);
        // 실측(41차): 아웃트로 없는 마스터 · 15초 CF 는 선형 유지(TP+게인 −2.57 · −2.16). 아웃트로 포함은 TP+게인 +1.51 로 동적 모드로 떨어진다 — 원장에만 남기고 고정하지 않는다(제품 쪽 과제).
        Assert.True(LinearHolds(first.Measured!), "9컷 마스터가 2패스 선형을 유지하지 못함");
        Assert.True(LinearHolds(cf2.Measured!), "15초 CF 가 2패스 선형을 유지하지 못함");
        // 15초 CF 하한(−14.5 LUFS)은 1패스(동적) 쪽 값 — 앱과 같은 2패스는 그보다 크다(실측 −13.7 vs −14.5)
        Assert.True(cf2.Lufs > cf1.Lufs, "cf15 2pass " + cf2.Lufs.ToString("0.0", Inv) + " <= 1pass " + cf1.Lufs.ToString("0.0", Inv));
        // 같은 구성 재렌더 = 캐시만으로 같은 바이트
        Assert.True(File.ReadAllBytes(Path.Combine(outDir, "full_first.mp4")).AsSpan().SequenceEqual(File.ReadAllBytes(Path.Combine(outDir, "pass41_full.mp4"))), "재렌더 바이트 불일치");

        // 캐시 — 납품본(둘째 렌더)은 컷 · 번인 · BGM 마스터 전량 적중, 방식이 다르면 BGM 마스터 키가 갈린다
        Assert.Equal(0, full.CutRuns);
        Assert.Equal(1, full.BurnHits);
        Assert.Equal(1, full.BgmaHits);
        Assert.Equal(0, full.Added.Values.Sum());
        Assert.Equal(0, full1.BgmaHits);
        Assert.Equal(1, full1.Added["bgma"]);
        Assert.Equal(1, outro.LosslessJoins);
        Assert.Equal(first.Expected + FFmpegVideoStitchService.OutroFrames, outro.Expected);
    }
}
