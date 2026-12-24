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
/// 📸 포토 스토리 40차 실 ffmpeg 원장(opt-in) — ① 아웃트로 캐시가 있는 상태의 재렌더(<c>outro_</c> 재사용 · 무손실 덧붙임 · <c>bgma_</c> 적중)
/// ② 15초 CF(5컷) — 자막 번인(<c>\fad</c>) · 경계 가감속 · 사진 ↔ 영상 디졸브를 거친 완성 파일의 프레임 수 · 24/1 · 균일 PTS
/// ③ 아웃트로 없는 9컷 마스터(<c>pass40_full.mp4</c>)의 납품 불변식. 환경변수가 없으면 건너뜀. 제품 코드는 건드리지 않는다.
/// </summary>
[Collection("SerialHeavyFfmpeg")]
public sealed class PhotoStoryFortiethPassRealFfmpegTests
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private readonly Xunit.Abstractions.ITestOutputHelper _output;

    public PhotoStoryFortiethPassRealFfmpegTests(Xunit.Abstractions.ITestOutputHelper output) => _output = output;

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

    private sealed record Pass(string Tag, PhotoStoryResult Result, int Frames, int Expected, FFmpegVideoStitchService.OutroJoinSpec? Spec, double Lufs, double? TruePeak,
        int CutRuns, int BurnHits, int BgmaHits, int OutroHits, int LosslessJoins, Dictionary<string, int> Added);

    /// <summary>
    /// 🧰 opt-in 원장 — <c>PFS_PASS40_PHOTOS</c>(사진 폴더) · <c>PFS_PASS40_OUT</c>(작업 폴더 · 비어 있어야 콜드) · <c>PFS_FFMPEG</c> · 선택 <c>PFS_PASS40_DEPTH</c>(깊이 맵 캐시 — 읽기만).
    /// 앱과 같은 구성(GPU 라우팅 실행기 · 실측 프로브 · 🧯 부하 가드 · ♻ 컷 캐시)으로 🎬 다이내믹 CF 마스터를 돌린다. 결과 = <c>{OUT}/ledger40.txt</c>.
    /// </summary>
    [Fact]
    public async Task Tool_OutroCacheReRender_AndFifteenSecondCf_Ledger()
    {
        var ff = Environment.GetEnvironmentVariable("PFS_FFMPEG");
        var folder = Environment.GetEnvironmentVariable("PFS_PASS40_PHOTOS");
        var outDir = Environment.GetEnvironmentVariable("PFS_PASS40_OUT");
        if (string.IsNullOrWhiteSpace(ff) || !File.Exists(ff) || string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder) || string.IsNullOrWhiteSpace(outDir)) return;   // opt-in
        var depthDir = Environment.GetEnvironmentVariable("PFS_PASS40_DEPTH");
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
        var graphNotes = new SortedSet<string>(StringComparer.Ordinal);
        var fades = new int[2];   // [0] = 읽은 ASS 파일 수 · [1] = 그 안의 \fad( 수
        FfmpegRunner traced = async (exe, args, c) =>
        {
            if (Path.GetFileName(args[^1]).StartsWith("photo_", StringComparison.Ordinal)) Interlocked.Increment(ref cutRuns);
            for (var i = 0; i < args.Count; i++)
            {
                var a = args[i];
                for (var at = a.IndexOf("alimiter=", StringComparison.Ordinal); at >= 0; at = a.IndexOf("alimiter=", at + 1, StringComparison.Ordinal))
                {
                    var end = a.IndexOfAny([',', '[', ';'], at);   // 한 인자에 리미터가 둘(마스터 + 트루 피크 가드) 들어간다 → 전부 모은다
                    lock (limiters) limiters.Add(end < 0 ? a[at..] : a[at..end]);
                }
                if (a.Contains("xfade=", StringComparison.Ordinal)) lock (graphNotes) graphNotes.Add("xfade");
                if (a.Contains("-sseof", StringComparison.Ordinal)) lock (graphNotes) graphNotes.Add("edge(-sseof)");
                foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(a, @"[A-Za-z]\\?:[^'\[\];,=]*?\.ass"))
                {
                    var path = m.Value.Replace("\\:", ":", StringComparison.Ordinal).Replace("\\\\", "\\", StringComparison.Ordinal);
                    try
                    {
                        if (!File.Exists(path)) continue;
                        var text = File.ReadAllText(path);
                        var n = 0;
                        for (var k = text.IndexOf("\\fad(", StringComparison.Ordinal); k >= 0; k = text.IndexOf("\\fad(", k + 1, StringComparison.Ordinal)) n++;
                        lock (fades) { fades[0]++; fades[1] += n; }
                    }
                    catch (IOException) { }
                }
            }
            return await gpu.RunAsync(exe, args, c);
        };

        async Task<Pass> RenderAsync(string tag, PhotoStoryProject project, string bgmId)
        {
            var bgm = await bgmLib.EnsurePresetAsync(bgmId);
            Assert.NotNull(bgm);
            Interlocked.Exchange(ref cutRuns, 0);
            var before = Snapshot(cutCache);
            var stitchers = new List<FFmpegVideoStitchService>();
            var service = new PhotoStoryService(() => ff, traced, outro =>
            {
                var s = new FFmpegVideoStitchService(() => ff, traced, static async (f, v, c) => (await MediaProbeCache.Shared.GetAsync(f, v, c))?.Probe)
                {
                    BrandOutroProvider = () => outro,
                    DurationProber = static async (f, v, c) => (await MediaProbeCache.Shared.GetAsync(f, v, c))?.DurationSec,
                    StreamSpecProber = static async (f, v, c) => (await MediaProbeCache.Shared.GetAsync(f, v, c))?.Spec,
                    // 주입 실행기는 합본기의 기본 결선 2개를 끈다 → 앱 기본과 같게 다시 잇는다(36차 원장과 같은 이유 — 없으면 무손실 아웃트로 · burn_ 보관이 돌지 않는다)
                    JoinProber = static (f, v, c) => FFmpegVideoStitchService.ProbeOutroJoinAsync(f, v, c),
                    SegmentEncodePlanner = gpu.PlanAsync,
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
            var totals = new Dictionary<string, int>(StringComparer.Ordinal) { ["cut"] = 0, ["burn"] = 0, ["bgma"] = 0, ["outro"] = 0, ["edge"] = 0, ["segment"] = 0 };
            foreach (var name in after) totals[Kind(name)]++;
            int burnHits = 0, bgmaHits = 0, outroHits = 0, joins = 0;
            lock (stitchers)
                foreach (var s in stitchers) { burnHits += s.BurnCacheHits; bgmaHits += s.BgmAudioCacheHits; outroHits += s.OutroCacheHits; joins += s.OutroLosslessJoins; }
            var runs = Volatile.Read(ref cutRuns);

            ledger.Append("== ").Append(tag).Append(' ').Append(sw.Elapsed.TotalSeconds.ToString("0.00", Inv)).Append("s cards=").Append(project.Cards.Count.ToString(Inv))
                  .Append(" outro=").Append(project.BrandOutro ? "on" : "off").Append(" bgm=").Append(bgmId).Append('\n')
                  .Append("  frames=").Append(frames.ToString(Inv)).Append('/').Append(expected.ToString(Inv))
                  .Append(" packets=").Append((spec?.Frames ?? -1).ToString(Inv)).Append(" ptsUniform=").Append(spec?.PtsUniform.ToString() ?? "n/a")
                  .Append(" rate=").Append(spec?.FrameRate ?? "n/a").Append(" tb=").Append(spec?.TimeBase ?? "n/a")
                  .Append(" lufs=").Append(lufs.ToString("0.0", Inv)).Append(" tp=").Append(tp?.ToString("0.0", Inv) ?? "n/a").Append(" deliverable=").Append(d.IsDeliverable).Append('\n')
                  .Append("  cut ffmpeg runs=").Append(runs.ToString(Inv)).Append(" stitch hits: burn=").Append(burnHits.ToString(Inv)).Append(" bgma=").Append(bgmaHits.ToString(Inv))
                  .Append(" outro=").Append(outroHits.ToString(Inv)).Append(" losslessJoins=").Append(joins.ToString(Inv)).Append('\n')
                  .Append("  cache added: ").Append(string.Join(' ', added.Select(static kv => kv.Key + "=" + kv.Value.ToString(Inv))))
                  .Append(" | totals: ").Append(string.Join(' ', totals.Select(static kv => kv.Key + "=" + kv.Value.ToString(Inv)))).Append('\n')
                  .Append("  chip: [").Append(d.DepthStateKo).Append(" | ").Append(d.DepthStrengthKo).Append(" | ").Append(d.DepthFallbackReasonKo).Append("] mix=[").Append(d.VideoMixNoteKo).Append("]\n")
                  .Append("  msg: ").Append(res.Message.Replace('\n', ' ')).Append('\n');
            return new Pass(tag, res, frames, expected, spec, lufs, tp, runs, burnHits, bgmaHits, outroHits, joins, added);
        }

        PhotoStoryProject Project(int count, bool outro, string? videoAtIndex2 = null)
        {
            var p = new PhotoStoryProject { Title = "외관촬영" };
            for (var k = 0; k < count; k++)
                p.Cards.Add(new PhotoStoryCard { ImagePath = k == 2 && videoAtIndex2 is not null ? videoAtIndex2 : photos[k], Caption = "외관 컷 " + (k + 1).ToString(Inv) + " — 설비 외관 점검" });
            PhotoStoryStylePresets.Apply(p, PhotoStoryStylePreset.DynamicCf);
            p.TransitionSfx = false;   // 전환 효과음은 내려받기 의존 — 원장 대상 밖
            p.BrandOutro = outro;
            if (outro) { p.OutroCompany = "PromptFlow"; p.OutroSlogan = "40차 아웃트로 캐시"; }
            return p;
        }

        var passes = new List<Pass>();
        try
        {
            var nine = Math.Min(9, photos.Length);
            // ① 아웃트로 캐시 — 콜드 → 같은 조건 재렌더
            passes.Add(await RenderAsync("outro_cold", Project(nine, outro: true), "future_tech_pulse"));
            passes.Add(await RenderAsync("outro_same", Project(nine, outro: true), "future_tech_pulse"));
            // ③ 아웃트로 없는 마스터(39차와 같은 구성) — 컷 캐시는 위 렌더와 공유
            passes.Add(await RenderAsync("pass40_full", Project(nine, outro: false), "future_tech_pulse"));
            // ② 15초 CF(5컷 · 템포 미검출 음원 = 39차 비트 스냅 상한 경로) — 사진만 → 셋째 컷을 30fps 영상으로 바꿔 경계 디졸브까지
            passes.Add(await RenderAsync("cf15_photos", Project(5, outro: false), "calm_piano_pad"));
            var clip = Path.Combine(outDir, "clip30fps.mp4");
            var mk = await RunAsync(ff, ["-y", "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "testsrc2=size=1920x1080:rate=30:duration=4",
                                         "-c:v", "libx264", "-preset", "veryfast", "-pix_fmt", "yuv420p", clip]);
            Assert.True(mk.Code == 0, mk.Err);
            passes.Add(await RenderAsync("cf15_video", Project(5, outro: false, videoAtIndex2: clip), "calm_piano_pad"));
        }
        finally
        {
            ledger.Append("alimiter args seen: ").Append(limiters.Count == 0 ? "(none)" : string.Join(" | ", limiters)).Append('\n')
                  .Append("graph notes: ").Append(graphNotes.Count == 0 ? "(none)" : string.Join(" | ", graphNotes)).Append('\n')
                  .Append("ass files read=").Append(fades[0].ToString(Inv)).Append(" \\fad( count=").Append(fades[1].ToString(Inv)).Append('\n');
            File.WriteAllText(Path.Combine(outDir, "ledger40.txt"), ledger.ToString());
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
        Assert.Contains(FFmpegVideoStitchService.MasterTruePeakGuardFilter, limiters);   // 트루 피크 가드 = alimiter=limit=0.75:attack=1…
        Assert.StartsWith("alimiter=limit=0.75:attack=1:", FFmpegVideoStitchService.MasterTruePeakGuardFilter, StringComparison.Ordinal);

        // ① 아웃트로 캐시가 있는 재렌더 = 아웃트로 클립 재사용 + 무손실 덧붙임 + BGM 마스터 적중 · 새 항목 0 · 컷 ffmpeg 0회
        Pass cold = passes[0], same = passes[1], full = passes[2];
        Assert.Equal(0, cold.OutroHits);
        Assert.Equal(1, cold.LosslessJoins);
        Assert.Equal(1, cold.Added["outro"]);
        Assert.Equal(1, same.OutroHits);
        Assert.Equal(1, same.LosslessJoins);
        Assert.Equal(1, same.BgmaHits);
        Assert.Equal(0, same.CutRuns);
        Assert.Equal(0, same.Added.Values.Sum());
        Assert.Equal(cold.Expected, same.Expected);
        Assert.Equal(full.Expected + FFmpegVideoStitchService.OutroFrames, same.Expected);
        Assert.Equal(0, full.CutRuns);   // 아웃트로만 끈 재렌더 = 컷 캐시 전량 적중
    }
}
