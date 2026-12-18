using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using PromptFlowStudio.Services.Engines;
using PromptFlowStudio.Services.Render;
using Xunit;

namespace PromptFlowStudio.Tests;

/// <summary>
/// 🛡 포토 스토리 화질·프레임 무결성 회귀 가드 — 실제 ffmpeg 실측(없으면 생략 · <c>PFS_FFMPEG</c> 로 경로 지정).
/// 🎬 다이내믹 CF형 8컷 × 3초(컬러 사진 · 휩 팬 1곳)를 앱과 같은 실행 경로(<see cref="GpuEncodeRunner"/> 활성 · 실측 프로브 합본기)로 렌더해
///   ▸ 자막 있음/없음 두 경로 모두 최종본 프레임 수가 이론치(<see cref="ExpectedFrames"/>)와 정확히 같은지,
///   ▸ 고속 경로 결과가 전 단계 무손실 기준본 대비 SSIM ≥ <see cref="MinSsim"/> 이고, CPU 표준 기준선보다 <see cref="MaxSsimDropVsBaseline"/> 넘게 낮지 않은지 단언한다.
/// 속도 최적화가 화질·프레임을 몰래 깎으면 여기서 막힌다. 다중 프로세스 실측이라 <c>SerialHeavyFfmpeg</c> 에서 단독 실행.
/// <c>PFS_QG_DIAG</c>=폴더 지정 시 단계별 ffmpeg 인자 · 출력 프레임 수를 남긴다(원인 추적용).
/// </summary>
[Trait("Category", "FastUnit")]
[Collection("SerialHeavyFfmpeg")]
public sealed class PhotoStoryQualityGuardRealFfmpegTests : IDisposable
{
    /// <summary>8컷 × 72프레임(3초 · 24fps) − 휩 팬 겹침 7프레임(0.30초) = 569.</summary>
    public const int ExpectedFrames = 569;
    /// <summary>
    /// 납품 화질 절대 하한 — 전 단계 무손실 기준본 대비 전체 평균 SSIM. 실측(필름 그레인 포함 8컷): CPU 표준 경로 0.9702 · 중간 컷 0.9728 ·
    /// NVENC p4 cq20 0.9701 · p2 cq20 0.9698 · p2 cq18 0.9706 — 손실 경로는 모두 0.97 부근이라 0.985 는 어떤 경로도 넘지 못한다(그레인이 SSIM 을 지배).
    /// </summary>
    public const double MinSsim = 0.965;
    /// <summary>상대 하한 — 고속 경로 SSIM 이 속도 최적화 이전 CPU 표준 경로보다 이 값 넘게 낮으면 실패(몰래 깎인 화질 차단).</summary>
    public const double MaxSsimDropVsBaseline = 0.002;

    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pfs_qguard_real_" + Guid.NewGuid().ToString("N"));
    private readonly Xunit.Abstractions.ITestOutputHelper _output;

    public PhotoStoryQualityGuardRealFfmpegTests(Xunit.Abstractions.ITestOutputHelper output)
    {
        _output = output;
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        if (Environment.GetEnvironmentVariable("PFS_QG_DIAG") is { Length: > 0 }) return;   // 진단 모드는 중간 산출물 보존
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static string? Ffmpeg()
    {
        if (Environment.GetEnvironmentVariable("PFS_FFMPEG") is { Length: > 0 } env && File.Exists(env)) return env;
        return CliPathResolver.GetExecutablePath("ffmpeg", "ffmpeg.exe");
    }

    private static string Ffprobe(string ff) => Path.Combine(Path.GetDirectoryName(ff) ?? "", "ffprobe" + Path.GetExtension(ff));

    private static async Task<(int Code, string Out, string Err)> RunAsync(string exe, IReadOnlyList<string> args)
    {
        var psi = new ProcessStartInfo(exe) { UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true, CreateNoWindow = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var o = p.StandardOutput.ReadToEndAsync();
        var e = p.StandardError.ReadToEndAsync();
        await p.WaitForExitAsync();
        return (p.ExitCode, await o, await e);
    }

    /// <summary>실제 디코딩 프레임 수(<c>-count_frames</c>) — 실패는 −1.</summary>
    private static async Task<int> CountFramesAsync(string ff, string path)
    {
        var r = await RunAsync(Ffprobe(ff), ["-v", "error", "-count_frames", "-select_streams", "v:0", "-show_entries", "stream=nb_read_frames", "-of", "csv=p=0", path]);
        var line = r.Out.Trim().Split('\n')[0].Trim().TrimEnd(',');
        return r.Code == 0 && int.TryParse(line, NumberStyles.Integer, Inv, out var n) ? n : -1;
    }

    /// <summary>전체 평균 SSIM(Y·U·V 가중 All) — 프레임 순서 정렬(<c>setpts=PTS-STARTPTS</c>) · 실패는 NaN.</summary>
    private static async Task<double> SsimAsync(string ff, string distorted, string reference)
    {
        var r = await RunAsync(ff, ["-hide_banner", "-nostats", "-i", distorted, "-i", reference, "-lavfi",
                                    "[0:v]setpts=PTS-STARTPTS[a];[1:v]setpts=PTS-STARTPTS[b];[a][b]ssim", "-f", "null", "-"]);
        var i = r.Err.LastIndexOf("All:", StringComparison.Ordinal);
        if (r.Code != 0 || i < 0) return double.NaN;
        var s = r.Err[(i + 4)..].TrimStart();
        var end = s.IndexOf(' ');
        return double.TryParse(end < 0 ? s : s[..end], NumberStyles.Float, Inv, out var v) ? v : double.NaN;
    }

    private async Task<PhotoStoryProject> MakeProjectAsync(string ff, bool captions)
    {
        var project = new PhotoStoryProject { Title = "qguard" };
        for (var k = 0; k < 8; k++)
        {
            // 컬러 사진(색상 회전) — 무채색 사진은 색 손실 회귀를 못 잡는다
            var photo = Path.Combine(_dir, "photo_" + k.ToString(Inv) + ".jpg");
            if (!File.Exists(photo))
            {
                var mk = await RunAsync(ff, ["-y", "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "testsrc2=size=2016x1512:rate=1", "-vf", "hue=h=" + (k * 40).ToString(Inv),
                                             "-frames:v", "1", "-q:v", "2", photo]);
                Assert.True(mk.Code == 0, mk.Err);
            }
            project.Cards.Add(new PhotoStoryCard { ImagePath = photo, Caption = captions ? "포토 스토리 가드 컷 " + (k + 1).ToString(Inv) + " — 얇은 한글 자막 외곽선" : "" });
        }
        PhotoStoryStylePresets.Apply(project, PhotoStoryStylePreset.DynamicCf);
        for (var k = 0; k < project.Cards.Count; k++) project.Cards[k].DurationSec = 3.0;
        return project;
    }

    /// <summary>
    /// 앱과 같은 경로로 렌더 — <paramref name="gpu"/> 실행기 · 실측 프로브 합본기(주입 실행기 기본값은 프로브가 꺼져 휩 팬 하이브리드가 빠진다).
    /// <paramref name="diag"/> 가 있으면 매 ffmpeg 호출의 인자 · 출력 프레임 수를 기록.
    /// </summary>
    private static async Task<(PhotoStoryResult Result, double Seconds)> RenderAsync(string ff, PhotoStoryProject project, string output, GpuEncodeRunner gpu,
                                                                                     PhotoStoryRenderProfile profile, bool intermediate, StringBuilder? diag, bool lossless = false)
    {
        FfmpegRunner run = async (exe, a0, c) =>
        {
            try { return await RunTraced(exe, a0, c); }
            catch (Exception ex) when (diag is not null)
            {
                lock (diag) diag.Append("EXC ").Append(ex.GetType().Name).Append(": ").Append(ex.Message).Append(" @ ").Append(Path.GetFileName(a0[^1])).Append('\n');
                throw;
            }
        };
        async Task<bool> RunTraced(string exe, IReadOnlyList<string> a0, CancellationToken c)
        {
            var args = lossless ? Lossless(a0) : a0;
            if (diag is not null && args[^1].EndsWith(".sub.mp4", StringComparison.OrdinalIgnoreCase)
                && Environment.GetEnvironmentVariable("PFS_QG_DIAG") is { Length: > 0 } keep)   // 번인 입력(합본 결과) 보존 — 번인 단계 손실 재현용
                for (var i = 0; i + 1 < args.Count; i++)
                    if (args[i] == "-i") { Directory.CreateDirectory(keep); File.Copy(args[i + 1], Path.Combine(keep, Path.GetFileName(args[i + 1])), true); break; }
            var ok = await gpu.RunAsync(exe, args, c);
            if (diag is not null)
            {
                var outPath = args[^1];
                var frames = File.Exists(outPath) && (outPath.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) || outPath.EndsWith(".ts", StringComparison.OrdinalIgnoreCase))
                    ? await CountFramesAsync(ff, outPath) : -2;
                if (outPath.EndsWith(".ts", StringComparison.OrdinalIgnoreCase) && File.Exists(outPath)
                    && Environment.GetEnvironmentVariable("PFS_QG_DIAG") is { Length: > 0 } segDir)   // 합본 세그먼트 보존(세션 임시 폴더는 서비스가 지운다)
                {
                    Directory.CreateDirectory(segDir);   // 없으면 IOException → 하이브리드가 종전 경로로 폴백해 측정이 왜곡된다(실측 576프레임)
                    File.Copy(outPath, Path.Combine(segDir, Path.GetFileName(outPath)), true);
                }
                lock (diag) diag.Append("ok=").Append(ok).Append(" frames=").Append(frames.ToString(Inv)).Append(' ').Append(Path.GetFileName(outPath)).Append('\n')
                                .Append(string.Join(" ", args)).Append("\n----\n");
            }
            return ok;
        }
        Func<BrandOutro?, FFmpegVideoStitchService> stitcher = outro => new FFmpegVideoStitchService(() => ff, run, async (f, v, c) =>
        {
            var sw = Stopwatch.StartNew();
            var p = (await MediaProbeCache.Shared.GetAsync(f, v, c))?.Probe;
            if (diag is not null) lock (diag) diag.Append("probe ").Append(Path.GetFileName(v)).Append(p is null ? " NULL " : " ok ").Append(sw.Elapsed.TotalSeconds.ToString("0.00", Inv)).Append("s\n");
            return p;
        })
        {
            BrandOutroProvider = () => outro,
            DurationProber = static async (f, v, c) => (await MediaProbeCache.Shared.GetAsync(f, v, c))?.DurationSec,
            StreamSpecProber = static async (f, v, c) => (await MediaProbeCache.Shared.GetAsync(f, v, c))?.Spec,
        };
        var service = new PhotoStoryService(() => ff, run, stitcher)
        {
            FocalAnalyzer = static (f, img, dir, c) => ImageFocalPointAnalyzer.AnalyzeFileAsync(f, img, dir, c),
            ToneAnalyzer = static (f, media, dir, c) => SceneColorHarmonizer.AnalyzeFileAsync(f, media, dir, c),
            DeliveryProber = static (f, path, c) => PhotoStoryDeliveryGate.ProbeFileAsync(f, path, c),
            PrewarmClipProbes = true,
            IntermediateCutEncoding = intermediate,
        };
        var sw = Stopwatch.StartNew();
        var res = await service.RenderWithProfileAsync(project, output, null, null, profile);
        sw.Stop();
        return (res, sw.Elapsed.TotalSeconds);
    }

    /// <summary>
    /// 기준본용 무손실 치환 — 모든 libx264 출력을 <c>-preset ultrafast -crf 0</c>(-tune 제거). 컷·휩 팬 묶음·번인 전 단계가 무손실이라
    /// 비교 대상의 손실만 드러난다(손실 기준본은 매끈한 쪽을 편애해 고비트 결과를 오히려 낮게 잰다 — 실측 cq18 0.9847 &lt; cq20 0.9854).
    /// </summary>
    private static List<string> Lossless(IReadOnlyList<string> args)
    {
        var o = new List<string>(args.Count);
        for (var i = 0; i < args.Count; i++)
        {
            var a = args[i];
            if (i + 1 < args.Count && a is "-crf" or "-crf:v") { o.Add("-crf"); o.Add("0"); i++; continue; }
            if (i + 1 < args.Count && a is "-preset" or "-preset:v") { o.Add("-preset"); o.Add("ultrafast"); i++; continue; }
            if (i + 1 < args.Count && a is "-tune" or "-tune:v") { i++; continue; }
            o.Add(a);
        }
        return o;
    }

    private static GpuEncodeRunner AppGpu(string ff, bool enabled)
    {
        var probe = (Func<string, string, CancellationToken, Task<double?>>)Delegate.CreateDelegate(typeof(Func<string, string, CancellationToken, Task<double?>>),
            typeof(GpuEncodeRunner).GetMethod("ProbeDurationAsync", BindingFlags.NonPublic | BindingFlags.Static)!);
        return new GpuEncodeRunner(new HardwareAccelDetector(() => ff), null, enabled, probe);
    }

    private void Diag(string name, StringBuilder? diag)
    {
        if (diag is null || Environment.GetEnvironmentVariable("PFS_QG_DIAG") is not { Length: > 0 } dir) return;
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, name + ".txt"), diag.ToString());
    }

    /// <summary>
    /// 자막 있음/없음 × NVENC 켬/끔(GPU 없는 PC = libx264 B프레임 세그먼트 · 직통 복사 경계) 전 조합에서 최종본 프레임 수 = 이론치.
    /// 종전 결함: B프레임 TS 세그먼트 길이 1프레임 부족 → concat PTS 겹침 → 번인/먹스 CFR 에서 1~2프레임 유실(567·568).
    /// </summary>
    [Theory]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, false, true)]   // 무손실 컷 + libx264 휩 팬 묶음 — 종전 결함이 결정적으로 재현되던 조합(PTS 겹침 · 번인 시 568)
    [InlineData(true, false, true)]
    public async Task RealFfmpeg_PhotoStoryMaster_FrameCountMatchesTheory_WithAndWithoutCaptions(bool captions, bool nvenc, bool losslessCuts)
    {
        var ff = Ffmpeg();
        if (ff is null || !File.Exists(Ffprobe(ff))) return;
        var tag = (captions ? "cap" : "nocap") + (nvenc ? "_gpu" : "_cpu") + (losslessCuts ? "_lossless" : "");
        var diag = Environment.GetEnvironmentVariable("PFS_QG_DIAG") is { Length: > 0 } ? new StringBuilder() : null;
        var project = await MakeProjectAsync(ff, captions);
        var profile = PhotoStoryRenderProfile.MasterFor(project);
        if (losslessCuts) profile = profile with { Preset = "ultrafast", Crf = 0 };
        var output = Path.Combine(_dir, "guard_" + tag + ".mp4");
        var (res, sec) = await RenderAsync(ff, project, output, AppGpu(ff, nvenc), profile, intermediate: !losslessCuts, diag);
        Diag("frames_" + tag, diag);
        Assert.True(res.Ok, res.Message);
        var frames = await CountFramesAsync(ff, output);
        var (distinct, uniform) = await PtsIntegrityAsync(ff, output);
        _output.WriteLine(tag + " frames=" + frames.ToString(Inv) + " distinctPts=" + distinct.ToString(Inv) + " uniform=" + uniform + " render=" + sec.ToString("0.00", Inv) + "s");
        Assert.Equal(ExpectedFrames, frames);
        Assert.Equal(frames, distinct);   // 겹친 PTS = 재생기·후속 CFR 인코딩이 프레임을 버린다
        Assert.True(uniform, "PTS 간격이 1프레임으로 균일하지 않음(빈칸 또는 겹침)");
    }

    /// <summary>
    /// ⏱ opt-in 벤치(<c>PFS_QG_BENCH</c>=라운드 수) — 자막 8컷 최종 렌더를 NVENC 변형(p4 cq20 기준 · p2 cq20 · p2 cq18)으로 교차 측정해
    /// 렌더 시간 중앙값 · 무손실 컷 기준본 대비 SSIM/PSNR 을 <c>PFS_QG_DIAG</c>(없으면 출력만)에 남긴다. 변형은 실행 경계에서 NVENC 인자만 바꾼다.
    /// </summary>
    [Fact]
    public async Task Bench_PhotoStoryMaster_NvencVariants_TimeSsimPsnr()
    {
        var ff = Ffmpeg();
        if (ff is null || !File.Exists(Ffprobe(ff)) || !int.TryParse(Environment.GetEnvironmentVariable("PFS_QG_BENCH"), NumberStyles.Integer, Inv, out var rounds)) return;
        rounds = Math.Clamp(rounds, 1, 7);
        var project = await MakeProjectAsync(ff, captions: true);
        var profile = PhotoStoryRenderProfile.MasterFor(project);
        var reference = Path.Combine(_dir, "bench_ref.mp4");
        Assert.True((await RenderAsync(ff, project, reference, AppGpu(ff, enabled: false), profile with { Preset = "ultrafast", Crf = 0 }, intermediate: false, null, lossless: true)).Result.Ok);

        // cpu_* = NVENC 끔(단계별 손실 분해: 표준 컷 veryfast crf17 / 중간 컷 ultrafast crf16 · 번인 libx264 crf18)
        var variants = new[] { ("cpu_std", "", ""), ("cpu_inter", "", ""), ("p4_cq20", "p4", "20"), ("p2_cq20", "p2", "20"), ("p2_cq18", "p2", "18") };
        var times = new Dictionary<string, List<double>>(StringComparer.Ordinal);
        var report = new StringBuilder();
        foreach (var v in variants) times[v.Item1] = new List<double>();
        for (var r = 0; r < rounds; r++)
            foreach (var (name, preset, cq) in variants)
            {
                // GpuEncodeRunner 가 치환한 NVENC 인자(-preset/-cq)를 바꿔야 하므로 내부 실행기를 감싼 전용 인스턴스를 만든다
                var inner = new GpuEncodeRunner(new HardwareAccelDetector(() => ff), (exe, args, c) =>
                {
                    var a = new List<string>(args);
                    var nvenc = false;
                    for (var i = 0; i + 1 < a.Count; i++) if (a[i] == "-c:v" && a[i + 1] == "h264_nvenc") nvenc = true;
                    if (nvenc)
                        for (var i = 0; i + 1 < a.Count; i++)
                        {
                            if (a[i] == "-preset" && a[i + 1] == GpuEncodeRunner.MasterPreset) a[i + 1] = preset;
                            else if (a[i] == "-cq" && a[i + 1] == GpuEncodeRunner.MasterCq.ToString(Inv)) a[i + 1] = cq;
                        }
                    return DefaultRun(exe, a, c);
                }, enabled: preset.Length > 0, ProbeViaCache);
                var output = Path.Combine(_dir, "bench_" + name + "_" + r.ToString(Inv) + ".mp4");
                var (res, sec) = await RenderAsync(ff, project, output, inner, profile, intermediate: name != "cpu_std", null);
                Assert.True(res.Ok, name + ": " + res.Message);
                times[name].Add(sec);
                if (r == 0)
                {
                    var frames = await CountFramesAsync(ff, output);
                    var ssim = await SsimAsync(ff, output, reference);
                    var psnr = await PsnrAsync(ff, output, reference);
                    report.Append(name).Append(" frames=").Append(frames.ToString(Inv)).Append(" ssim=").Append(ssim.ToString("0.0000", Inv))
                          .Append(" psnr=").Append(psnr.ToString("0.00", Inv)).Append(" size=").Append((new FileInfo(output).Length / 1024).ToString(Inv)).Append("KB\n");
                }
                else File.Delete(output);
            }
        foreach (var v in variants)
        {
            var t = times[v.Item1];
            t.Sort();
            report.Append(v.Item1).Append(" median=").Append(t[t.Count / 2].ToString("0.00", Inv)).Append("s runs=")
                  .Append(string.Join(",", t.ConvertAll(x => x.ToString("0.00", Inv)))).Append('\n');
        }
        _output.WriteLine(report.ToString());
        if (Environment.GetEnvironmentVariable("PFS_QG_DIAG") is { Length: > 0 } dir) { Directory.CreateDirectory(dir); File.WriteAllText(Path.Combine(dir, "bench.txt"), report.ToString()); }
    }

    private static async Task<bool> DefaultRun(string exe, IReadOnlyList<string> args, CancellationToken ct) => (await RunAsync(exe, args)).Code == 0;

    private static Task<double?> ProbeViaCache(string f, string v, CancellationToken c)
        => (Task<double?>)typeof(GpuEncodeRunner).GetMethod("ProbeDurationAsync", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, new object[] { f, v, c })!;

    /// <summary>전체 평균 PSNR(dB) — 실패는 NaN.</summary>
    private static async Task<double> PsnrAsync(string ff, string distorted, string reference)
    {
        var r = await RunAsync(ff, ["-hide_banner", "-nostats", "-i", distorted, "-i", reference, "-lavfi",
                                    "[0:v]setpts=PTS-STARTPTS[a];[1:v]setpts=PTS-STARTPTS[b];[a][b]psnr", "-f", "null", "-"]);
        var i = r.Err.LastIndexOf("average:", StringComparison.Ordinal);
        if (r.Code != 0 || i < 0) return double.NaN;
        var s = r.Err[(i + 8)..].TrimStart();
        var end = s.IndexOf(' ');
        return double.TryParse(end < 0 ? s : s[..end], NumberStyles.Float, Inv, out var v) ? v : double.NaN;
    }

    [Fact]
    public void HybridSegments_AreBFrameFree_AndCopiedCutsCarryExplicitConcatDuration()
    {
        // 렌더 세그먼트(단일 컷 · 휩 팬 묶음) = B프레임 0 → TS 길이 추정 정확(NVENC 치환 뒤에도 유지)
        var seg = MotionFilterCompiler.BuildStandardSegmentArgs("a.mp4", null, 1920, 1080, includeAudio: false, "a.ts");
        Assert.Equal("0", seg[Array.IndexOf(seg, "-bf") + 1]);
        var grp = MotionFilterCompiler.BuildWhipPanGroupArgs(new[] { "a.mp4", "b.mp4" }, new string?[] { null, null }, new[] { 3.0, 3.0 }, 1920, 1080, false, "g.ts");
        Assert.Equal("0", grp[Array.IndexOf(grp, "-bf") + 1]);
        var nv = GpuEncodeRunner.RewriteForNvenc(grp)!;
        Assert.Equal("0", nv[Array.IndexOf(nv, "-bf") + 1]);

        // 직통 복사 세그먼트만 duration 명시(0 · NaN = 생략) · 소수점은 InvariantCulture
        var list = FFmpegVideoStitchService.BuildConcatList(new[] { @"C:\w\s0.ts", @"C:\w\s1.ts", @"C:\w\it's.ts" }, new[] { 3.0, 0, 3.041667 });
        Assert.Equal("file 'C:/w/s0.ts'\nduration 3\nfile 'C:/w/s1.ts'\nfile 'C:/w/it'\\''s.ts'\nduration 3.041667\n", list);
        Assert.Equal(FFmpegVideoStitchService.BuildConcatList(new[] { "a.ts" }), FFmpegVideoStitchService.BuildConcatList(new[] { "a.ts" }, null));
        Assert.Equal(18, GpuEncodeRunner.MasterCq);
    }

    /// <summary>패킷 PTS 무결성 — (서로 다른 PTS 수, 정렬 후 모든 간격이 같은지).</summary>
    private static async Task<(int Distinct, bool Uniform)> PtsIntegrityAsync(string ff, string path)
    {
        var r = await RunAsync(Ffprobe(ff), ["-v", "error", "-select_streams", "v:0", "-show_entries", "packet=pts", "-of", "csv=p=0", path]);
        if (r.Code != 0) return (-1, false);
        var set = new SortedSet<long>();
        foreach (var raw in r.Out.Split('\n'))
        {
            var t = raw.Trim().TrimEnd(',');
            if (long.TryParse(t, NumberStyles.Integer, Inv, out var v)) set.Add(v);
        }
        long prev = long.MinValue, step = 0;
        var uniform = set.Count > 1;
        foreach (var v in set)
        {
            if (prev != long.MinValue)
            {
                var d = v - prev;
                if (step == 0) step = d;
                else if (d != step) { uniform = false; break; }
            }
            prev = v;
        }
        return (set.Count, uniform);
    }

    [Fact]
    public async Task RealFfmpeg_PhotoStoryMaster_FastPath_SsimAboveFloor_AgainstLosslessCutReference_AndFramesMatch()
    {
        var ff = Ffmpeg();
        if (ff is null || !File.Exists(Ffprobe(ff))) return;
        var project = await MakeProjectAsync(ff, captions: true);
        var profile = PhotoStoryRenderProfile.MasterFor(project);

        // 기준본 — 전 단계 무손실(컷 · 휩 팬 묶음 · 번인 libx264 crf 0) · 중간 컷 경량화 끔 · NVENC 끔. 고속 경로가 깎은 화질만 드러난다.
        var reference = Path.Combine(_dir, "ref.mp4");
        var diagRef = Environment.GetEnvironmentVariable("PFS_QG_DIAG") is { Length: > 0 } ? new StringBuilder() : null;
        var refRes = await RenderAsync(ff, project, reference, AppGpu(ff, enabled: false), profile with { Preset = "ultrafast", Crf = 0 }, intermediate: false, diagRef, lossless: true);
        Diag("ssim_ref", diagRef);
        Assert.True(refRes.Result.Ok, refRes.Result.Message);

        var fast = Path.Combine(_dir, "fast.mp4");
        var diagFast = diagRef is null ? null : new StringBuilder();
        var (res, sec) = await RenderAsync(ff, project, fast, AppGpu(ff, enabled: true), profile, intermediate: true, diagFast);
        Diag("ssim_fast", diagFast);
        Assert.True(res.Ok, res.Message);

        // 화질 기준선 — 속도 최적화 이전 CPU 표준 경로(veryfast crf17 컷 · libx264 crf18 번인 · NVENC 끔)
        var baseline = Path.Combine(_dir, "baseline.mp4");
        var baseRes = await RenderAsync(ff, project, baseline, AppGpu(ff, enabled: false), profile, intermediate: false, null);
        Assert.True(baseRes.Result.Ok, baseRes.Result.Message);

        int fFast = await CountFramesAsync(ff, fast), fRef = await CountFramesAsync(ff, reference), fBase = await CountFramesAsync(ff, baseline);
        double ssim = await SsimAsync(ff, fast, reference), ssimBase = await SsimAsync(ff, baseline, reference);
        _output.WriteLine("fast frames=" + fFast.ToString(Inv) + " ref frames=" + fRef.ToString(Inv) + " ssim=" + ssim.ToString("0.0000", Inv)
                          + " baseline ssim=" + ssimBase.ToString("0.0000", Inv) + " render=" + sec.ToString("0.00", Inv) + "s");
        Assert.Equal(ExpectedFrames, fRef);
        Assert.Equal(fRef, fFast);   // 프레임이 어긋나면 SSIM 정렬 자체가 무의미
        Assert.Equal(fRef, fBase);
        Assert.True(ssim >= MinSsim, "SSIM " + ssim.ToString("0.0000", Inv) + " < 절대 하한 " + MinSsim.ToString("0.000", Inv));
        Assert.True(ssim >= ssimBase - MaxSsimDropVsBaseline,
            "고속 경로 SSIM " + ssim.ToString("0.0000", Inv) + " 이 CPU 표준 기준선 " + ssimBase.ToString("0.0000", Inv) + " 보다 " + MaxSsimDropVsBaseline.ToString("0.000", Inv) + " 넘게 낮음");
    }
}
