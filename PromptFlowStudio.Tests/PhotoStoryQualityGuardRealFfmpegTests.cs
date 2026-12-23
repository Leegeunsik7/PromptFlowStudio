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

    /// <summary>사진 전경(4:3 사진이 놓인 화면 중앙 · 흐린 배경 제외) 크롭.</summary>
    private const string CenterCrop = "crop=1200:900:360:90,";

    /// <summary>
    /// 윤곽 선명도 지표 — 중앙 전경 크롭의 소벨(Y) 평균 밝기(프레임 평균). 높을수록 윤곽이 또렷하다(같은 장면끼리만 비교). 실패는 NaN.
    /// </summary>
    private static async Task<double> EdgeMeanAsync(string ff, string path)
    {
        var r = await RunAsync(ff, ["-hide_banner", "-nostats", "-i", path, "-vf", CenterCrop + "format=gray,sobel,signalstats,metadata=print:key=lavfi.signalstats.YAVG", "-f", "null", "-"]);
        double sum = 0;
        var n = 0;
        foreach (var line in r.Err.Split('\n'))
        {
            var i = line.IndexOf("YAVG=", StringComparison.Ordinal);
            if (i >= 0 && double.TryParse(line[(i + 5)..].Trim(), NumberStyles.Float, Inv, out var v)) { sum += v; n++; }
        }
        return n == 0 ? double.NaN : sum / n;
    }

    /// <summary>전체 평균 SSIM(Y·U·V 가중 All) — 프레임 순서 정렬(<c>setpts=PTS-STARTPTS</c>) · 실패는 NaN.</summary>
    private static async Task<double> SsimAsync(string ff, string distorted, string reference, string crop = "")
    {
        var r = await RunAsync(ff, ["-hide_banner", "-nostats", "-i", distorted, "-i", reference, "-lavfi",
                                    "[0:v]" + crop + "setpts=PTS-STARTPTS[a];[1:v]" + crop + "setpts=PTS-STARTPTS[b];[a][b]ssim", "-f", "null", "-"]);
        var i = r.Err.LastIndexOf("All:", StringComparison.Ordinal);
        if (r.Code != 0 || i < 0) return double.NaN;
        var s = r.Err[(i + 4)..].TrimStart();
        var end = s.IndexOf(' ');
        return double.TryParse(end < 0 ? s : s[..end], NumberStyles.Float, Inv, out var v) ? v : double.NaN;
    }

    private async Task<PhotoStoryProject> MakeProjectAsync(string ff, bool captions, bool fineGrid = false)
    {
        var project = new PhotoStoryProject { Title = "qguard" };
        for (var k = 0; k < 8; k++)
        {
            // 컬러 사진(색상 회전) — 무채색 사진은 색 손실 회귀를 못 잡는다 · fineGrid = 가는 격자(1px · 9px 간격) 를 덮은 선예도 시험 사진
            var photo = Path.Combine(_dir, (fineGrid ? "grid_" : "photo_") + k.ToString(Inv) + ".jpg");
            if (!File.Exists(photo))
            {
                var mk = await RunAsync(ff, ["-y", "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "testsrc2=size=2016x1512:rate=1",
                                             "-vf", "hue=h=" + (k * 40).ToString(Inv) + (fineGrid ? ",drawgrid=w=9:h=9:t=1:c=white@0.8" : ""),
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
                                                                                     PhotoStoryRenderProfile profile, bool intermediate, StringBuilder? diag, bool lossless = false,
                                                                                     StitchBgm? bgm = null, bool baseline = false, int cutLimit = 0, string? cacheDir = null, bool atmosphereLayers = true,
                                                                                     Action<string, string, double, double>? span = null, Stopwatch? clock = null, TimeSpan? outroTimeout = null,
                                                                                     bool losslessOutro = true)
    {
        // ⏱ 비-ffmpeg 단계 타임라인(프로브 · 라우드니스 · 분석 · 진행 보고) — span(단계, 이름, 시작초, 끝초). 없으면 그대로 통과.
        async Task<T> Timed<T>(string stage, string name, Func<Task<T>> body)
        {
            if (span is null || clock is null) return await body();
            var s = clock.Elapsed.TotalSeconds;
            try { return await body(); }
            finally { span(stage, name, s, clock.Elapsed.TotalSeconds); }
        }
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
            var p = await Timed("x:probe", Path.GetFileName(v), async () => (await MediaProbeCache.Shared.GetAsync(f, v, c))?.Probe);
            if (diag is not null) lock (diag) diag.Append("probe ").Append(Path.GetFileName(v)).Append(p is null ? " NULL " : " ok ").Append(sw.Elapsed.TotalSeconds.ToString("0.00", Inv)).Append("s\n");
            return p;
        })
        {
            BrandOutroProvider = () => outro,
            OutroTimeout = outroTimeout,
            SegmentEncodePlanner = (e, a, c) => gpu.PlanAsync(e, lossless ? Lossless(a) : a, c),   // 앱 기본 실행기와 같은 인코더별 세그먼트 캐시 키
            ParallelAudioMastering = !baseline,   // baseline = dceaeaa 동작(BGM 직렬 믹스)
            DurationProber = async (f, v, c) => await Timed("x:dur", Path.GetFileName(v), async () => (await MediaProbeCache.Shared.GetAsync(f, v, c))?.DurationSec),
            StreamSpecProber = async (f, v, c) => await Timed("x:spec", Path.GetFileName(v), async () => (await MediaProbeCache.Shared.GetAsync(f, v, c))?.Spec),
            // 24차 — 앱 기본 실행기와 같은 결합 프로브(주입 실행기는 프로브가 꺼져 무손실 아웃트로 대신 종전 재인코딩으로 빠진다)
            JoinProber = losslessOutro ? (f, v, c) => Timed("x:join", Path.GetFileName(v), () => FFmpegVideoStitchService.ProbeOutroJoinAsync(f, v, c)) : null,
            // 앱 기본 실행기와 같은 2패스 라운드니스 실측(주입 실행기는 실측기가 꺼져 1패스로 빠진다)
            LoudnessProber = async (f, measureArgs, c) => await Timed("x:loud", Path.GetFileName(measureArgs[^1]), async () =>
            {
                var r = await RunAsync(f, measureArgs);
                return r.Code == 0 ? FFmpegVideoStitchService.ParseLoudnormJson(r.Err) : null;
            }),
        };
        var service = new PhotoStoryService(() => ff, run, stitcher)
        {
            FocalAnalyzer = (f, img, dir, c) => Timed("x:focal", Path.GetFileName(img), () => ImageFocalPointAnalyzer.AnalyzeFileAsync(f, img, dir, c)),
            ToneAnalyzer = (f, media, dir, c) => Timed("x:tone", Path.GetFileName(media), () => SceneColorHarmonizer.AnalyzeFileAsync(f, media, dir, c)),
            DeliveryProber = (f, path, c) => Timed("x:deliv", Path.GetFileName(path), () => PhotoStoryDeliveryGate.ProbeFileAsync(f, path, c)),
            PrewarmClipProbes = true,
            PrerenderAtmosphereLayers = atmosphereLayers,   // 앱 기본 실행기와 같은 경로(주입 실행기 기본값은 꺼짐)
            IntermediateCutEncoding = intermediate,
            GrainAtBurnPass = !baseline,   // baseline = dceaeaa 동작(그레인은 컷에)
            CutRenderLimit = cutLimit,
            CutCacheDir = cacheDir,
        };
        var sw = Stopwatch.StartNew();
        var progress = span is null || clock is null ? null
            : new SyncProgress<PhotoStoryProgress>(p => { var t = clock.Elapsed.TotalSeconds; span("x:stage", p.Stage + " " + p.Done.ToString(Inv) + "/" + p.Total.ToString(Inv), t, t); });
        var res = await service.RenderWithProfileAsync(project, output, bgm, null, profile, progress);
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

    private const string Grain = MotionFilterCompiler.FilmGrainFilter;

    /// <summary>실행 경계 인자 치환 — 스틸 컷 업스케일 마감의 스케일러 · cas 강도 · 그레인 위치(컷 → 번인 패스). 컷 출력 크기 합계도 집계.</summary>
    private static List<string> Rewrite(IReadOnlyList<string> args, string scaler, string? cas, bool grainAtBurn, bool stripGrain)
    {
        var a = new List<string>(args);
        var isCut = a.Count > 0 && Path.GetFileName(a[^1]).StartsWith("photo_", StringComparison.Ordinal);
        for (var i = 0; i + 1 < a.Count; i++)
        {
            if (a[i] == "-filter_complex" && isCut)
            {
                var g = a[i + 1];
                if (scaler == "spline36") g = g.Replace(",scale=1920:1080:flags=lanczos,cas=", ",zscale=w=1920:h=1080:filter=spline36,cas=", StringComparison.Ordinal);   // swscale 에는 spline36 없음 → zimg
                else if (scaler != "lanczos") g = g.Replace(":flags=lanczos,cas=", ":flags=" + scaler + ",cas=", StringComparison.Ordinal);
                if (cas is not null)
                    g = g.Replace(",cas=strength=0.35,", ",cas=strength=" + cas + ",", StringComparison.Ordinal)
                         .Replace("," + PhotoStoryComposer.StillUpscaleSharpenFilter + ",", ",cas=strength=" + cas + ",", StringComparison.Ordinal);
                if (grainAtBurn || stripGrain) g = g.Replace("," + Grain, "", StringComparison.Ordinal);
                a[i + 1] = g;
            }
            else if (a[i] == "-vf" && grainAtBurn && !stripGrain && a[^1].EndsWith(".sub.mp4", StringComparison.OrdinalIgnoreCase))
                a[i + 1] = Grain + "," + a[i + 1];
        }
        return a;
    }

    private GpuEncodeRunner RewritingGpu(string ff, bool nvenc, string scaler, string? cas, bool grainAtBurn, bool stripGrain, long[]? cutBytes)
        => new(new HardwareAccelDetector(() => ff), async (exe, args, c) =>
        {
            var a = Rewrite(args, scaler, cas, grainAtBurn, stripGrain);
            var run = await RunAsync(exe, a);
            var ok = run.Code == 0;
            if (!ok) _output.WriteLine("FFMPEG FAIL " + Path.GetFileName(a[^1]) + ": " + run.Err);
            if (ok && cutBytes is not null && Path.GetFileName(a[^1]).StartsWith("photo_", StringComparison.Ordinal) && File.Exists(a[^1]))
                Interlocked.Add(ref cutBytes[0], new FileInfo(a[^1]).Length);
            return ok;
        }, nvenc, ProbeViaCache);

    /// <summary>
    /// 🔬 opt-in 선예도 충실도 벤치(<c>PFS_QG_BENCH4F</c>=1) — 그레인을 뺀 전 단계 무손실 렌더로, 1080p 직접 연산(본 렌더) 기준본 대비
    /// 고속 렌더(720p 연산 → 1080p 업스케일)의 스케일러 × 스틸 cas 강도별 SSIM/PSNR. 값이 높을수록 1080p 직접 연산의 디테일(윤곽·문자)에 가깝다.
    /// </summary>
    [Fact]
    public async Task Bench4_UpscaleFidelity_ScalerAndCas()
    {
        var ff = Ffmpeg();
        if (ff is null || !File.Exists(Ffprobe(ff)) || Environment.GetEnvironmentVariable("PFS_QG_BENCH4F") is not { Length: > 0 }) return;
        var project = await MakeProjectAsync(ff, captions: false);
        project.FastCutRender = false;
        var native = Path.Combine(_dir, "f_native.mp4");
        var diag = new StringBuilder();
        var nat = (await RenderAsync(ff, project, native, RewritingGpu(ff, false, "lanczos", null, false, true, null),
                                     PhotoStoryRenderProfile.Master with { Preset = "ultrafast", Crf = 0 }, intermediate: false, diag, lossless: true)).Result;
        Diag("bench4f_native", diag);
        Assert.True(nat.Ok, nat.Message);
        var nativeEdge = await EdgeMeanAsync(ff, native);
        project.FastCutRender = true;
        var report = new StringBuilder();
        foreach (var scaler in new[] { "lanczos", "spline36", "spline" })
            foreach (var cas in new[] { "0.35", "0.45", "0.50", "0.55" })
            {
                var o = Path.Combine(_dir, "f_" + scaler + "_" + cas + ".mp4");
                var (res, _) = await RenderAsync(ff, project, o, RewritingGpu(ff, false, scaler, cas, false, true, null),
                                                 PhotoStoryRenderProfile.Fast with { Preset = "ultrafast", Crf = 0 }, intermediate: false, null, lossless: true);
                if (!res.Ok) { report.Append(scaler).Append(" cas=").Append(cas).Append(" FAIL ").Append(res.Message).Append('\n'); continue; }
                report.Append(scaler).Append(" cas=").Append(cas).Append(" ssim=").Append((await SsimAsync(ff, o, native)).ToString("0.0000", Inv))
                      .Append(" psnr=").Append((await PsnrAsync(ff, o, native)).ToString("0.00", Inv))
                      .Append(" centerSsim=").Append((await SsimAsync(ff, o, native, CenterCrop)).ToString("0.0000", Inv))
                      .Append(" edge=").Append((await EdgeMeanAsync(ff, o)).ToString("0.000", Inv)).Append(" nativeEdge=").Append(nativeEdge.ToString("0.000", Inv)).Append('\n');
                File.Delete(o);
            }
        _output.WriteLine(report.ToString());
        if (Environment.GetEnvironmentVariable("PFS_QG_DIAG") is { Length: > 0 } dir) { Directory.CreateDirectory(dir); File.WriteAllText(Path.Combine(dir, "bench4f.txt"), report.ToString()); }
    }

    /// <summary>9차 스틸 업스케일 마감 선예도 대안 — 1080p 직접 렌더 기준 비교용(종전 꼬리 → 대체 꼬리).</summary>
    private static readonly (string Name, string To)[] Bench9Tails =
    {
        ("cas1080_50", StillTail),
        ("cas720_25", AppStillTail),
        ("cas720_30", ",cas=strength=0.30,scale=1920:1080:flags=lanczos"),
        ("casY1080_50", StillTail + ":planes=1"),
        ("nocas", ",scale=1920:1080:flags=lanczos"),
    };

    /// <summary>
    /// 🔬 opt-in 9차 선예도 공정 비교(<c>PFS_QG_BENCH9</c>=1) — 기준본 = 1080p 직접 렌더(중간 다운스케일 없음 · 그레인 제외 · 전 단계 무손실).
    /// 고속 렌더(720p 연산 → 1080p 업스케일)의 스틸 마감 꼬리만 바꾼 무손실 렌더를 기준본과 SSIM · PSNR · 중앙 SSIM · 윤곽 지표(중앙 소벨 평균)로 비교한다.
    /// </summary>
    [Fact]
    public async Task Bench9_StillSharpen_AgainstNative1080Reference()
    {
        var ff = Ffmpeg();
        if (ff is null || !File.Exists(Ffprobe(ff)) || Environment.GetEnvironmentVariable("PFS_QG_BENCH9") is not { Length: > 0 }) return;
        var report = new StringBuilder();
        await FixtureAsync(fineGrid: false);   // testsrc2 색상 회전 사진
        await FixtureAsync(fineGrid: true);    // + 가는 격자(1px · 9px 간격)
        _output.WriteLine(report.ToString());
        if (Environment.GetEnvironmentVariable("PFS_QG_DIAG") is { Length: > 0 } dir) { Directory.CreateDirectory(dir); File.WriteAllText(Path.Combine(dir, "bench9.txt"), report.ToString()); }

        async Task FixtureAsync(bool fineGrid)
        {
            var project = await MakeProjectAsync(ff, captions: false, fineGrid);
            project.FastCutRender = false;
            var native = Path.Combine(_dir, "n9_native.mp4");
            var nat = (await RenderAsync(ff, project, native, RewritingGpu(ff, false, "lanczos", null, false, true, null),
                                         PhotoStoryRenderProfile.Master with { Preset = "ultrafast", Crf = 0 }, intermediate: false, null, lossless: true)).Result;
            Assert.True(nat.Ok, nat.Message);
            report.Append(fineGrid ? "[grid] " : "[photo] ").Append("native edge=").Append((await EdgeMeanAsync(ff, native)).ToString("0.000", Inv))
                  .Append(" frames=").Append((await CountFramesAsync(ff, native)).ToString(Inv)).Append('\n');
            project.FastCutRender = true;
            foreach (var (name, to) in Bench9Tails) await TailAsync(project, native, name, to);
            File.Delete(native);
        }

        async Task TailAsync(PhotoStoryProject project, string native, string name, string to)
        {
            var o = Path.Combine(_dir, "n9_" + name + ".mp4");
            var gpu = new GpuEncodeRunner(new HardwareAccelDetector(() => ff), async (exe, args, c) =>
            {
                var a = Rewrite(args, "lanczos", null, false, true);
                if (StageOf(a[^1]) == "cut")
                    for (var i = 0; i + 1 < a.Count; i++)
                        if (a[i] == "-filter_complex")
                        {
                            Assert.Contains(AppStillTail, a[i + 1], StringComparison.Ordinal);   // 치환 대상이 없으면 변형이 앱과 같은 그래프를 잰다
                            a[i + 1] = a[i + 1].Replace(AppStillTail, to, StringComparison.Ordinal);
                        }
                return (await RunAsync(exe, a)).Code == 0;
            }, false, ProbeViaCache);
            var (res, _) = await RenderAsync(ff, project, o, gpu, PhotoStoryRenderProfile.Fast with { Preset = "ultrafast", Crf = 0 }, intermediate: false, null, lossless: true);
            Assert.True(res.Ok, name + ": " + res.Message);
            report.Append(name).Append(" ssim=").Append((await SsimAsync(ff, o, native)).ToString("0.0000", Inv))
                  .Append(" psnr=").Append((await PsnrAsync(ff, o, native)).ToString("0.00", Inv))
                  .Append(" centerSsim=").Append((await SsimAsync(ff, o, native, CenterCrop)).ToString("0.0000", Inv))
                  .Append(" edge=").Append((await EdgeMeanAsync(ff, o)).ToString("0.000", Inv))
                  .Append(" frames=").Append((await CountFramesAsync(ff, o)).ToString(Inv)).Append('\n');
            File.Delete(o);
        }
    }

    /// <summary>
    /// ⏱ opt-in 4차 변형 벤치(<c>PFS_QG_BENCH4</c>=라운드 · <c>PFS_QG_CAS</c>=스틸 cas · <c>PFS_QG_BGM</c>=1 이면 BGM 믹스 포함) — 자막 8컷 NVENC 최종 렌더를
    /// app(앱 기본 그대로) · cas · cas+spline36 · cas+그레인 번인 패스 이동 변형으로 교차 측정. 각 변형은 같은 치환을 건 전 단계 무손실 기준본과 비교(부호화 손실만).
    /// </summary>
    [Fact]
    public async Task Bench4_Variants_TimeSsimPsnrCutSize()
    {
        var ff = Ffmpeg();
        if (ff is null || !File.Exists(Ffprobe(ff)) || !int.TryParse(Environment.GetEnvironmentVariable("PFS_QG_BENCH4"), NumberStyles.Integer, Inv, out var rounds)) return;
        rounds = Math.Clamp(rounds, 1, 7);
        var cas = Environment.GetEnvironmentVariable("PFS_QG_CAS") is { Length: > 0 } cv ? cv : "0.50";
        var only = Environment.GetEnvironmentVariable("PFS_QG_ONLY");
        var project = await MakeProjectAsync(ff, captions: true);
        var profile = PhotoStoryRenderProfile.MasterFor(project);
        StitchBgm? bgm = null;
        if (Environment.GetEnvironmentVariable("PFS_QG_BGM") is { Length: > 0 })
        {
            var wav = Path.Combine(_dir, "bgm.wav");
            var mk = await RunAsync(ff, ["-y", "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "aevalsrc='0.3*sin(2*PI*220*t)*(0.6+0.4*sin(2*PI*2*t))|0.3*sin(2*PI*277*t)':s=44100:d=40",
                                         "-c:a", "pcm_s16le", wav]);
            Assert.True(mk.Code == 0, mk.Err);
            bgm = new StitchBgm(wav);
        }
        // base = dceaeaa 동작(스틸 cas 0.35 · 그레인 컷 · BGM 직렬) · app = 현재 앱 기본(스틸 cas 0.50 · 그레인 번인 패스 · BGM 병렬)
        var variants = new (string Name, string Scaler, string? Cas, bool GrainAtBurn, bool Baseline)[]
        {
            ("base", "lanczos", "0.35", false, true), ("app", "lanczos", null, false, false), ("cas" + cas + "_spline36", "spline36", cas, false, false),
        };
        var times = new Dictionary<string, List<double>>(StringComparer.Ordinal);
        var report = new StringBuilder();
        foreach (var v in variants) times[v.Name] = new List<double>();
        for (var r = 0; r < rounds; r++)
            foreach (var v in variants)
            {
                if (only is { Length: > 0 } && Array.IndexOf(only.Split(','), v.Name) < 0) continue;
                var bytes = new long[1];
                var output = Path.Combine(_dir, "b4_" + v.Name + "_" + r.ToString(Inv) + ".mp4");
                var (res, sec) = await RenderAsync(ff, project, output, RewritingGpu(ff, true, v.Scaler, v.Cas, v.GrainAtBurn, false, bytes), profile, intermediate: true, null, bgm: bgm, baseline: v.Baseline);
                Assert.True(res.Ok, v.Name + ": " + res.Message);
                times[v.Name].Add(sec);
                if (r == 0)
                {
                    var reference = Path.Combine(_dir, "b4ref_" + v.Name + ".mp4");
                    // 그레인(시간축 난수 노이즈)은 위치가 다르면 실현값이 달라 SSIM 이 노이즈 불일치를 잰다 → 기준본도 비교 대상과 같은 위치(앱 = 번인 패스)
                    Assert.True((await RenderAsync(ff, project, reference, RewritingGpu(ff, false, v.Scaler, v.Cas, v.GrainAtBurn || !v.Baseline, false, null),
                                                   profile with { Preset = "ultrafast", Crf = 0 }, intermediate: false, null, lossless: true, baseline: v.Baseline)).Result.Ok);
                    var (distinct, uniform) = await PtsIntegrityAsync(ff, output);
                    report.Append(v.Name).Append(" frames=").Append((await CountFramesAsync(ff, output)).ToString(Inv)).Append(" pts=").Append(distinct.ToString(Inv)).Append(uniform ? "/uniform" : "/GAP")
                          .Append(" ssim=").Append((await SsimAsync(ff, output, reference)).ToString("0.0000", Inv))
                          .Append(" psnr=").Append((await PsnrAsync(ff, output, reference)).ToString("0.00", Inv))
                          .Append(" cuts=").Append((bytes[0] / 1024).ToString(Inv)).Append("KB out=").Append((new FileInfo(output).Length / 1024).ToString(Inv)).Append("KB")
                          .Append(" bgm=").Append(res.Message.Contains("BGM 믹싱", StringComparison.Ordinal)).Append('\n');
                    File.Delete(reference);
                }
                else File.Delete(output);
            }
        foreach (var v in variants)
        {
            var t = times[v.Name];
            if (t.Count == 0) continue;
            t.Sort();
            report.Append(v.Name).Append(" median=").Append(t[t.Count / 2].ToString("0.00", Inv)).Append("s runs=")
                  .Append(string.Join(",", t.ConvertAll(x => x.ToString("0.00", Inv)))).Append('\n');
        }
        _output.WriteLine(report.ToString());
        if (Environment.GetEnvironmentVariable("PFS_QG_DIAG") is { Length: > 0 } dir) { Directory.CreateDirectory(dir); File.WriteAllText(Path.Combine(dir, "bench4_" + (bgm is null ? "nobgm" : "bgm") + ".txt"), report.ToString()); }
    }

    /// <summary>5차 벤치 변형 — 실행 경계 인자 치환(번인 필터 스레드 · 그레인 문자열 · 컷 프리셋/스레드) + 컷 동시 렌더 상한.</summary>
    private sealed record V5(string Name, int BurnFilterThreads = 0, string? Noise = null, string? CutPreset = null, int CutThreads = 0, int CutFilterThreads = 0, int CutLimit = 0, int BurnThreads = 0, bool NoLayer = false,
                             string? CutFrom = null, string? CutTo = null);

    /// <summary>8차까지의 스틸 업스케일 마감 꼬리(1080p cas 0.50) — 벤치 비교 기준.</summary>
    private const string StillTail = ",scale=1920:1080:flags=lanczos," + PhotoStoryComposer.StillUpscaleSharpenFilter;

    /// <summary>현재 앱 스틸 꼬리(9차 — 720p cas 0.25 → lanczos) · 벤치 치환의 원본 문자열.</summary>
    private const string AppStillTail = "," + PhotoStoryComposer.StillPreUpscaleSharpenFilter + ",scale=1920:1080:flags=lanczos";

    private static readonly V5[] V5Catalog =
    {
        // old = 68d1504 동작(대기 geq 컷마다 · 컷 상한 4) · app = 현재 앱 기본(대기 레이어 선렌더 · 컷 상한 = CutRenderConcurrency)
        new("app"), new("old", NoLayer: true, CutLimit: 4), new("old_par8", NoLayer: true, CutLimit: 8), new("par4", CutLimit: 4),
        new("bft2", BurnFilterThreads: 2), new("bft4", BurnFilterThreads: 4), new("bft8", BurnFilterThreads: 8),
        new("bth4", BurnThreads: 4),
        new("noise_t", Noise: "noise=c0s=5:c0f=t"), new("noise_tp", Noise: "noise=c0s=5:c0f=t+u+p"),
        new("cut_sf", CutPreset: "superfast"),
        new("cut_th2", CutThreads: 2), new("cut_th4", CutThreads: 4), new("cut_th6", CutThreads: 6),
        new("cut_ft2", CutFilterThreads: 2), new("cut_ft4", CutFilterThreads: 4),
        new("par3", CutLimit: 3), new("par6", CutLimit: 6), new("par8", CutLimit: 8),
        new("par8_th2", CutThreads: 2, CutLimit: 8), new("par8_ft2", CutFilterThreads: 2, CutLimit: 8),
        new("par8_th2_ft2", CutThreads: 2, CutFilterThreads: 2, CutLimit: 8),
        // 🔬 8차 — 1080p cas 대안: ① cas 를 720p 로 옮긴 뒤 lanczos ② 고속 unsharp ③ 휘도 cas + 색차 unsharp
        //    (9차부터 앱 꼬리 = AppStillTail — 치환 원본도 그것)
        new("cas720_30", CutFrom: AppStillTail, CutTo: ",cas=strength=0.30,scale=1920:1080:flags=lanczos"),
        new("unsharp5", CutFrom: AppStillTail, CutTo: ",scale=1920:1080:flags=lanczos,unsharp=5:5:0.35:3:3:0.3"),
        new("casY_usC", CutFrom: AppStillTail, CutTo: StillTail + ":planes=1,unsharp=3:3:0:3:3:0.3"),
        // ⏪ 9차 — 8차(8106e37) 스틸 꼬리 그대로(그 외 그래프는 동일) · 같은 프로세스 교차 측정용
        new("cas1080_50", CutFrom: AppStillTail, CutTo: StillTail),
    };

    private static string StageOf(string output)
    {
        var f = Path.GetFileName(output);
        return f.StartsWith("photo_", StringComparison.Ordinal) ? "cut"
             : f.EndsWith(FFmpegVideoStitchService.SubtitleTempSuffix, StringComparison.OrdinalIgnoreCase) ? "burn"
             : f.EndsWith(".ts", StringComparison.OrdinalIgnoreCase) ? "seg"
             : f.EndsWith(".wav", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".m4a", StringComparison.OrdinalIgnoreCase) ? "audio"
             : f.EndsWith(".nut", StringComparison.OrdinalIgnoreCase) ? "layer"
             : f == "-" ? "probe" : "other:" + f;
    }

    private static List<string> RewriteV5(IReadOnlyList<string> args, V5 v)
    {
        var a = new List<string>(args);
        var stage = StageOf(a[^1]);
        for (var i = 0; i + 1 < a.Count; i++)
        {
            if (v.Noise is not null && a[i] is "-vf" or "-filter_complex") a[i + 1] = a[i + 1].Replace(Grain, v.Noise, StringComparison.Ordinal);
            if (stage == "cut" && v.CutPreset is not null && a[i] == "-preset" && a[i + 1] == PhotoStoryRenderProfile.IntermediatePreset) a[i + 1] = v.CutPreset;
            if (stage == "cut" && v.CutFrom is not null && a[i] == "-filter_complex")
            {
                Assert.Contains(v.CutFrom, a[i + 1], StringComparison.Ordinal);   // 치환 대상이 없으면 변형이 앱과 같은 그래프를 잰다
                a[i + 1] = a[i + 1].Replace(v.CutFrom, v.CutTo, StringComparison.Ordinal);
            }
        }
        if (stage == "cut" && v.CutThreads > 0) a.Insert(a.Count - 1, "-threads");
        if (stage == "cut" && v.CutThreads > 0) a.Insert(a.Count - 1, v.CutThreads.ToString(Inv));
        if (stage == "cut" && v.CutFilterThreads > 0) { a.Insert(0, v.CutFilterThreads.ToString(Inv)); a.Insert(0, "-filter_complex_threads"); }
        if (stage == "burn" && v.BurnFilterThreads > 0) { a.Insert(0, v.BurnFilterThreads.ToString(Inv)); a.Insert(0, "-filter_threads"); }
        if (stage == "burn" && v.BurnThreads > 0) { a.Insert(a.Count - 1, "-threads"); a.Insert(a.Count - 1, v.BurnThreads.ToString(Inv)); }
        return a;
    }

    /// <summary>
    /// ⏱ opt-in 5차 벤치(<c>PFS_QG_BENCH5</c>=라운드 · <c>PFS_QG_V5</c>=변형 이름 쉼표 목록 · 없으면 app 만 · <c>PFS_QG_BGM</c>=1 BGM 포함) —
    /// 자막 8컷 NVENC 앱 경로를 변형별 교차 측정. 첫 라운드는 단계별 타임라인(시작~끝 초)과, 같은 그레인을 쓴 전 단계 무손실 기준본 대비 SSIM/PSNR · 프레임 · PTS 를 남긴다.
    /// <c>PFS_QG_CACHE</c>=1 이면 app 변형으로 ♻ 컷 캐시 적중 재렌더(자막 문구만 변경 · 8컷 적중 + 프로브 JSON)를 같은 라운드 수만큼 잰다.
    /// </summary>
    [Fact]
    public async Task Bench5_BurnAndCutTuning_TimelineSsimPsnr()
    {
        var ff = Ffmpeg();
        if (ff is null || !File.Exists(Ffprobe(ff)) || !int.TryParse(Environment.GetEnvironmentVariable("PFS_QG_BENCH5"), NumberStyles.Integer, Inv, out var rounds)) return;
        rounds = Math.Clamp(rounds, 1, 9);
        var names = (Environment.GetEnvironmentVariable("PFS_QG_V5") is { Length: > 0 } sel ? sel : "app").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var variants = new List<V5>();
        foreach (var n in names) variants.Add(Array.Find(V5Catalog, x => x.Name == n) ?? throw new ArgumentException("unknown variant " + n));
        var project = await MakeProjectAsync(ff, captions: true);
        var profile = PhotoStoryRenderProfile.MasterFor(project);
        StitchBgm? bgm = null;
        if (Environment.GetEnvironmentVariable("PFS_QG_BGM") is { Length: > 0 })
        {
            var wav = Path.Combine(_dir, "bgm.wav");
            var mk = await RunAsync(ff, ["-y", "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "aevalsrc='0.3*sin(2*PI*220*t)*(0.6+0.4*sin(2*PI*2*t))|0.3*sin(2*PI*277*t)':s=44100:d=40",
                                         "-c:a", "pcm_s16le", wav]);
            Assert.True(mk.Code == 0, mk.Err);
            bgm = new StitchBgm(wav);
        }
        var report = new StringBuilder();
        var times = new Dictionary<string, List<double>>(StringComparer.Ordinal);
        foreach (var v in variants) times[v.Name] = new List<double>();
        var refs = new Dictionary<string, string>(StringComparer.Ordinal);

        // 🔥 인코더 감지 1회 선행(앱은 시작 때 EnableForApp 로 미리 감지) — 렌더마다 새 감지기면 ffmpeg 이 늦게 시작되는 캐시 적중 재렌더에서
        //    감지(-encoders + 1프레임 NVENC 검증 ≈1.5초)가 측정에 그대로 든다(앱에 없는 비용)
        var detector = new HardwareAccelDetector(() => ff);
        if (Environment.GetEnvironmentVariable("PFS_QG_COLDDETECT") is not { Length: > 0 }) await detector.DetectAsync();
        GpuEncodeRunner Traced(V5 v, List<(string Stage, double S, double E, string Out)>? tl, Stopwatch clock)
            => new(Environment.GetEnvironmentVariable("PFS_QG_COLDDETECT") is { Length: > 0 } ? new HardwareAccelDetector(() => ff) : detector, async (exe, args, c) =>
            {
                var a = RewriteV5(args, v);
                var s = clock.Elapsed.TotalSeconds;
                var run = await RunAsync(exe, a);
                var e = clock.Elapsed.TotalSeconds;
                if (tl is not null) lock (tl) tl.Add((StageOf(a[^1]), s, e, Path.GetFileName(a[^1]) + (a.Contains("h264_nvenc") ? " [nvenc]" : "")));
                if (tl is not null && Environment.GetEnvironmentVariable("PFS_QG_DIAG") is { Length: > 0 } argDir)   // 🔬 단계별 인자 보관(필터 분해 실측 재현용)
                {
                    Directory.CreateDirectory(argDir);
                    File.WriteAllText(Path.Combine(argDir, "args_" + Path.GetFileName(a[^1]) + ".json"), System.Text.Json.JsonSerializer.Serialize(a));
                }
                if (run.Code != 0) _output.WriteLine("FFMPEG FAIL " + v.Name + " " + Path.GetFileName(a[^1]) + ": " + run.Err);
                return run.Code == 0;
            }, true, async (f, vp, c) =>
            {
                var s = clock.Elapsed.TotalSeconds;
                var d = await ProbeViaCache(f, vp, c);
                if (tl is not null) lock (tl) tl.Add(("x:gpuprobe", s, clock.Elapsed.TotalSeconds, Path.GetFileName(vp)));
                return d;
            });

        static Action<string, string, double, double>? SpanTo(List<(string Stage, double S, double E, string Out)>? tl)
            => tl is null ? null : (stage, name, s, e) => { lock (tl) tl.Add((stage, s, e, name)); };

        for (var r = 0; r < rounds; r++)
            foreach (var v in variants)
            {
                var tl = r == 0 ? new List<(string Stage, double S, double E, string Out)>() : null;
                var clock = Stopwatch.StartNew();
                var output = Path.Combine(_dir, "b5_" + v.Name + "_" + r.ToString(Inv) + ".mp4");
                MediaProbeCache.Shared.Clear();   // 라운드마다 같은 조건(첫 렌더 = 프로브 캐시 없음)
                var (res, sec) = await RenderAsync(ff, project, output, Traced(v, tl, clock), profile, intermediate: true, null, bgm: bgm, cutLimit: v.CutLimit, atmosphereLayers: !v.NoLayer,
                                                   span: SpanTo(tl), clock: clock);
                Assert.True(res.Ok, v.Name + ": " + res.Message);
                foreach (var bad in new[] { "카메라 모션 생략", "자막 번인 생략", "마스터 필터 생략", "BGM 생략" })
                    Assert.DoesNotContain(bad, res.Message, StringComparison.Ordinal);   // 경로 저하 표식 = 앱과 다른 단계를 잰 실패한 측정
                times[v.Name].Add(sec);
                if (tl is null) { File.Delete(output); continue; }
                tl.Sort((x, y) => x.S.CompareTo(y.S));
                double cutS = double.MaxValue, cutE = 0;
                foreach (var t in tl) if (t.Stage == "cut") { cutS = Math.Min(cutS, t.S); cutE = Math.Max(cutE, t.E); }
                report.Append("== ").Append(v.Name).Append(" total=").Append(sec.ToString("0.00", Inv)).Append("s cuts=").Append(cutS.ToString("0.00", Inv)).Append("~").Append(cutE.ToString("0.00", Inv)).Append('\n');
                foreach (var t in tl)
                    report.Append("   ").Append(t.Stage).Append(' ').Append(t.S.ToString("0.00", Inv)).Append("~").Append(t.E.ToString("0.00", Inv))
                                                .Append(" (").Append((t.E - t.S).ToString("0.00", Inv)).Append("s) ").Append(t.Out).Append('\n');
                var noise = (v.Noise ?? Grain) + "\u001f" + v.CutTo;
                if (!refs.TryGetValue(noise, out var reference))
                {
                    reference = Path.Combine(_dir, "b5ref_" + refs.Count.ToString(Inv) + ".mp4");
                    var refV = new V5("ref", Noise: v.Noise, CutFrom: v.CutFrom, CutTo: v.CutTo);
                    var refRun = new GpuEncodeRunner(new HardwareAccelDetector(() => ff), async (exe, args, c) =>
                        // 기준본 = 변형과 같은 체인(그레인 · 스틸 꼬리 포함)의 전 단계 무손실 — SSIM/PSNR = 부호화 · 파이프라인 손실만(원본 충실도는 Bench9)
                        (await RunAsync(exe, RewriteV5(Rewrite(args, "lanczos", "0.50", grainAtBurn: true, stripGrain: false), refV))).Code == 0, false, ProbeViaCache);
                    Assert.True((await RenderAsync(ff, project, reference, refRun, profile with { Preset = "ultrafast", Crf = 0 }, intermediate: false, null, lossless: true, bgm: bgm)).Result.Ok);
                    refs[noise] = reference;
                }
                var (distinct, uniform) = await PtsIntegrityAsync(ff, output);
                report.Append("   frames=").Append((await CountFramesAsync(ff, output)).ToString(Inv)).Append(" pts=").Append(distinct.ToString(Inv)).Append(uniform ? "/uniform" : "/GAP")
                      .Append(" ssim=").Append((await SsimAsync(ff, output, reference)).ToString("0.0000", Inv))
                      .Append(" psnr=").Append((await PsnrAsync(ff, output, reference)).ToString("0.00", Inv))
                      .Append(" out=").Append((new FileInfo(output).Length / 1024).ToString(Inv)).Append("KB\n");
                File.Delete(output);
            }

        if (Environment.GetEnvironmentVariable("PFS_QG_CACHE") is { Length: > 0 })
        {
            // ♻ 캐시 적중 재렌더 — 1회 채운 뒤 자막 문구만 바꿔 라운드마다 재렌더(8컷 전부 적중 + .probe.json 시드 · 프로브 캐시는 비운 상태에서 시작)
            var cacheDir = Path.Combine(_dir, "cutcache");
            var app = Array.Find(V5Catalog, x => x.Name == "app")!;
            var fill = await RenderAsync(ff, project, Path.Combine(_dir, "b5_fill.mp4"), Traced(app, null, Stopwatch.StartNew()), profile, intermediate: true, null, bgm: bgm, cacheDir: cacheDir);
            Assert.True(fill.Result.Ok, fill.Result.Message);
            times["cachehit"] = new List<double>();
            for (var r = 0; r < rounds; r++)
            {
                foreach (var card in project.Cards) card.Caption = "자막 수정 " + r.ToString(Inv) + " — " + card.Caption;
                MediaProbeCache.Shared.Clear();
                var tl = r == 0 ? new List<(string Stage, double S, double E, string Out)>() : null;
                var clock = Stopwatch.StartNew();
                var output = Path.Combine(_dir, "b5_hit_" + r.ToString(Inv) + ".mp4");
                var (res, sec) = await RenderAsync(ff, project, output, Traced(app, tl, clock), profile, intermediate: true, null, bgm: bgm, cacheDir: cacheDir,
                                                   span: SpanTo(tl), clock: clock);
                Assert.True(res.Ok, res.Message);
                times["cachehit"].Add(sec);
                if (tl is not null)
                {
                    var cutRuns = 0;
                    foreach (var t in tl) if (t.Stage == "cut") cutRuns++;
                    report.Append("== cachehit total=").Append(sec.ToString("0.00", Inv)).Append("s cutRuns=").Append(cutRuns.ToString(Inv))
                          .Append(" frames=").Append((await CountFramesAsync(ff, output)).ToString(Inv)).Append(" msg=").Append(res.Message.Replace('\n', ' ')).Append('\n');
                    tl.Sort((x, y) => x.S.CompareTo(y.S));
                    foreach (var t in tl) report.Append("   ").Append(t.Stage).Append(' ').Append(t.S.ToString("0.00", Inv)).Append("~").Append(t.E.ToString("0.00", Inv))
                                                .Append(" (").Append((t.E - t.S).ToString("0.00", Inv)).Append("s) ").Append(t.Out).Append('\n');
                }
                File.Delete(output);
            }
        }

        foreach (var (name, t) in times)
        {
            if (t.Count == 0) continue;
            t.Sort();
            report.Append(name).Append(" median=").Append(t[t.Count / 2].ToString("0.00", Inv)).Append("s runs=").Append(string.Join(",", t.ConvertAll(x => x.ToString("0.00", Inv)))).Append('\n');
        }
        _output.WriteLine(report.ToString());
        if (Environment.GetEnvironmentVariable("PFS_QG_DIAG") is { Length: > 0 } dir) { Directory.CreateDirectory(dir); File.WriteAllText(Path.Combine(dir, "bench5_" + string.Join("_", names) + ".txt"), report.ToString()); }
    }

    /// <summary>19차 벤치 단계 분류 — 컷 · 합본 세그먼트/연결 · 번인 · 아웃트로 · 오디오(BGM 믹스·먹스) · 대기 레이어 · 기타.</summary>
    private static string Stage19(string output)
    {
        var f = Path.GetFileName(output);
        if (f.EndsWith(FFmpegVideoStitchService.OutroTempSuffix, StringComparison.OrdinalIgnoreCase)) return "outro";
        if (f.EndsWith(".bgm.mp4", StringComparison.OrdinalIgnoreCase) || f.EndsWith(FFmpegVideoStitchService.BgmMuxTempSuffix, StringComparison.OrdinalIgnoreCase)
            || f.EndsWith(".m4a", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".wav", StringComparison.OrdinalIgnoreCase)) return "mux";
        var s = StageOf(output);
        return s == "seg" || (s.StartsWith("other:", StringComparison.Ordinal) && f.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase)) ? "concat" : s;
    }

    /// <summary>
    /// ⏱ opt-in 19차 벤치(<c>PFS_B19</c>=라운드 · <c>PFS_B19_OUT</c>=결과 폴더 · <c>PFS_B19_TAG</c>=코드 표식) — 8컷 전체(💬 모션 자막 · NVENC · BGM · 로고+문구 아웃트로)의
    /// ① 첫 렌더(빈 컷 캐시) ② ♻ 캐시 적중 재렌더(자막 문구만 변경 · 8컷 적중)를 라운드마다 재고, 하위 단계(컷 · 연결 · 번인 · 아웃트로 · 먹스 · 비-ffmpeg 프로브) 합계 ·
    /// 프레임(이론 569+36=605) · PTS 균일 · 전 단계 무손실 기준본(같은 구성 · 폴더에 1회 생성 후 재사용) 대비 SSIM/PSNR 을 결과 파일에 덧붙인다.
    /// 이전 커밋 빌드에서도 같은 파일로 돌 수 있게 공개 API 만 쓴다(교차 측정).
    /// </summary>
    [Fact]
    public async Task Bench19_FullPipelineWithOutro_FirstAndCacheHit_StagesFramesSsim()
    {
        var ff = Ffmpeg();
        var outDir = Environment.GetEnvironmentVariable("PFS_B19_OUT");
        if (ff is null || !File.Exists(Ffprobe(ff)) || string.IsNullOrWhiteSpace(outDir)
            || !int.TryParse(Environment.GetEnvironmentVariable("PFS_B19"), NumberStyles.Integer, Inv, out var rounds)) return;
        rounds = Math.Clamp(rounds, 1, 9);
        var tag = Environment.GetEnvironmentVariable("PFS_B19_TAG") is { Length: > 0 } t0 ? t0 : "cur";
        Directory.CreateDirectory(outDir);

        var project = await MakeProjectAsync(ff, captions: true);
        project.TransitionSfx = false;
        project.BrandOutro = true;
        project.OutroCompany = "포토 스토리 벤치";
        project.OutroSlogan = "19차 속도 실측";
        var logo = Path.Combine(outDir, "b19_logo.png");
        if (!File.Exists(logo))
        {
            var mkl = await RunAsync(ff, ["-y", "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "testsrc2=size=480x240:rate=1", "-frames:v", "1", logo]);
            Assert.True(mkl.Code == 0, mkl.Err);
        }
        project.OutroLogoPath = logo;
        var wav = Path.Combine(outDir, "b19_bgm.wav");
        if (!File.Exists(wav))
        {
            var mk = await RunAsync(ff, ["-y", "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "aevalsrc='0.3*sin(2*PI*220*t)*(0.6+0.4*sin(2*PI*2*t))|0.3*sin(2*PI*277*t)':s=44100:d=40",
                                         "-c:a", "pcm_s16le", wav]);
            Assert.True(mk.Code == 0, mk.Err);
        }
        var bgm = new StitchBgm(wav);
        var profile = PhotoStoryRenderProfile.MasterFor(project);

        // 기준본(전 단계 무손실 · CPU) — 폴더에 1회 생성 · 양쪽 코드가 같은 파일과 비교
        // 26차 — 필터 체인이 다른 코드끼리 잴 때는 코드별 기준본(PFS_B19_REF=파일 이름 · 확장자 제외)을 따로 둔다(다른 체인의 기준본 = 필터 차이를 손실로 잰다)
        var reference = Path.Combine(outDir, (Environment.GetEnvironmentVariable("PFS_B19_REF") is { Length: > 0 } refName ? refName : "b19_ref") + ".mp4");
        if (!File.Exists(reference))
        {
            // ⚠ 26차 실측 — 종전 기준본(intermediate: false)은 그레인이 컷마다 따로 걸려(컷별 난수열) 측정 대상(번인 패스에서 타임라인 전체에 1회)과 그레인 실현값이 다르다.
            //    그 기준본 대비 SSIM/PSNR 은 그레인을 뭉갤수록 높아진다(무그레인 0.9735 > 무손실 번인 0.9604) → 같은 바이트끼리의 회귀 비교로만 유효하고 화질 우열 판정에는 쓸 수 없다.
            //    PFS_B19_REFGRAIN=burn = 그레인을 측정 대상과 같은 자리(번인 패스)에 건 전 단계 무손실 기준본(파이프라인 손실만 잰다) — 기본은 19 · 24차 수치와 이어지는 종전 기준본.
            var grainAtBurn = Environment.GetEnvironmentVariable("PFS_B19_REFGRAIN") == "burn";
            var rr = await RenderAsync(ff, project, reference, AppGpu(ff, enabled: false), profile with { Preset = "ultrafast", Crf = 0 }, intermediate: grainAtBurn, null, lossless: true, bgm: bgm);
            Assert.True(rr.Result.Ok, rr.Result.Message);
        }

        var detector = new HardwareAccelDetector(() => ff);
        await detector.DetectAsync();   // 앱은 시작 때 미리 감지
        var argDump = Environment.GetEnvironmentVariable("PFS_B19_ARGS") == "1" ? new StringBuilder() : null;
        var keep = Environment.GetEnvironmentVariable("PFS_B19_KEEP") == "1";   // 산출물 · 캐시 폴더 · 번인 입력 보존(화질 · 크기 점검용)
        GpuEncodeRunner Traced(List<(string Stage, double S, double E, string Out)> tl, Stopwatch clock)
            => new(detector, async (exe, args, c) =>
            {
                if (keep && args[^1].EndsWith(".sub.mp4", StringComparison.OrdinalIgnoreCase))   // 번인 입력(합본 결과 · 모션 자막 ASS) 보존 — 번인 인코딩 변형 재현용
                    for (var i = 0; i + 1 < args.Count; i++)
                    {
                        if (args[i] == "-i") File.Copy(args[i + 1], Path.Combine(outDir, "b19_burnin_" + tag + ".mp4"), true);
                        else if (args[i] == "-vf" && args[i + 1].IndexOf("filename='", StringComparison.Ordinal) is >= 0 and var at)
                        {
                            var ass = args[i + 1][(at + 10)..];
                            ass = ass[..ass.IndexOf('\'')].Replace("\\:", ":", StringComparison.Ordinal);
                            if (File.Exists(ass)) File.Copy(ass, Path.Combine(outDir, "b19_burnin_" + tag + ".ass"), true);
                        }
                    }
                var s = clock.Elapsed.TotalSeconds;
                var run = await RunAsync(exe, args);
                lock (tl) tl.Add((Stage19(args[^1]), s, clock.Elapsed.TotalSeconds, Path.GetFileName(args[^1]) + (args.Contains("h264_nvenc") ? " [nvenc]" : "")));
                if (argDump is not null) lock (argDump) argDump.Append(string.Join("\n", args)).Append("\n----\n");   // 재현용 실제 실행 인자(1줄 1인자)
                if (run.Code != 0) _output.WriteLine("FFMPEG FAIL " + Path.GetFileName(args[^1]) + ": " + run.Err);
                return run.Code == 0;
            }, true, async (f, vp, c) =>
            {
                var s = clock.Elapsed.TotalSeconds;
                var d = await ProbeViaCache(f, vp, c);
                lock (tl) tl.Add(("x:gpuprobe", s, clock.Elapsed.TotalSeconds, Path.GetFileName(vp)));
                return d;
            });

        var results = new StringBuilder();
        var timeline = new StringBuilder();
        for (var r = 0; r < rounds; r++)
        {
            var cacheDir = Path.Combine(outDir, "b19_cache_" + tag + "_" + r.ToString(Inv));
            if (Directory.Exists(cacheDir)) Directory.Delete(cacheDir, recursive: true);
            foreach (var kind in new[] { "first", "hit" })
            {
                // 재렌더도 같은 자막(컷 캐시는 자막과 무관하게 8컷 적중) — 기준본과 같은 문구라 SSIM/PSNR 이 화질만 잰다
                MediaProbeCache.Shared.Clear();
                var tl = new List<(string Stage, double S, double E, string Out)>();
                var clock = Stopwatch.StartNew();
                var output = Path.Combine(outDir, "b19_" + tag + "_" + kind + "_" + r.ToString(Inv) + ".mp4");
                var (res, sec) = await RenderAsync(ff, project, output, Traced(tl, clock), profile, intermediate: true, null, bgm: bgm, cacheDir: cacheDir,
                                                   span: (stage, name, s, e) => { lock (tl) tl.Add((stage, s, e, name)); }, clock: clock);
                Assert.True(res.Ok, kind + ": " + res.Message);
                foreach (var bad in new[] { "카메라 모션 생략", "자막 번인 생략", "마스터 필터 생략", "BGM 생략", "브랜드 아웃트로 생략", "브랜드 아웃트로 누락" })
                    Assert.DoesNotContain(bad, res.Message, StringComparison.Ordinal);   // 경로 저하 = 다른 단계를 잰 측정
                Assert.Contains("🏁 브랜드 아웃트로 1.5초", res.Message, StringComparison.Ordinal);
                Assert.Contains("💬 모션 자막", res.Message, StringComparison.Ordinal);

                var sums = new SortedDictionary<string, double>(StringComparer.Ordinal);
                tl.Sort((x, y) => x.S.CompareTo(y.S));
                double cutS = double.MaxValue, cutE = 0;
                foreach (var x in tl)
                {
                    sums[x.Stage] = (sums.TryGetValue(x.Stage, out var v) ? v : 0) + (x.E - x.S);
                    if (x.Stage == "cut") { cutS = Math.Min(cutS, x.S); cutE = Math.Max(cutE, x.E); }
                }
                var frames = await CountFramesAsync(ff, output);
                var (distinct, uniform) = await PtsIntegrityAsync(ff, output);
                var ssim = await SsimAsync(ff, output, reference);
                var psnr = await PsnrAsync(ff, output, reference);
                var (rRate, avgRate) = await FrameRatesAsync(ff, output);
                var (lufs, truePeak) = await LoudnessAsync(ff, output);
                results.Append(tag).Append(' ').Append(kind).Append(" r=").Append(r.ToString(Inv)).Append(" total=").Append(sec.ToString("0.000", Inv))
                       .Append(" cutWall=").Append(cutS == double.MaxValue ? "0" : (cutE - cutS).ToString("0.000", Inv));
                foreach (var (k, v) in sums) results.Append(' ').Append(k).Append('=').Append(v.ToString("0.000", Inv));
                results.Append(" frames=").Append(frames.ToString(Inv)).Append(" pts=").Append(distinct.ToString(Inv)).Append(uniform ? "/uniform" : "/GAP")
                       .Append(" ssim=").Append(ssim.ToString("0.0000", Inv)).Append(" psnr=").Append(psnr.ToString("0.00", Inv))
                       .Append(" reused=").Append(ReusedCuts(res).ToString(Inv))
                       .Append(" rfr=").Append(rRate).Append(" afr=").Append(avgRate)
                       .Append(" lufs=").Append(lufs.ToString("0.00", Inv)).Append(" tp=").Append(truePeak.ToString("0.00", Inv)).Append('\n');
                timeline.Append("== ").Append(tag).Append(' ').Append(kind).Append(" r=").Append(r.ToString(Inv)).Append(" total=").Append(sec.ToString("0.00", Inv)).Append('\n');
                foreach (var x in tl)
                    timeline.Append("   ").Append(x.Stage).Append(' ').Append(x.S.ToString("0.00", Inv)).Append('~').Append(x.E.ToString("0.00", Inv))
                            .Append(" (").Append((x.E - x.S).ToString("0.00", Inv)).Append("s) ").Append(x.Out).Append('\n');
                timeline.Append("   msg=").Append(res.Message.Replace('\n', ' ')).Append('\n');
                if (!keep) File.Delete(output);
            }
            if (!keep) Directory.Delete(cacheDir, recursive: true);
        }
        _output.WriteLine(results.ToString());
        File.AppendAllText(Path.Combine(outDir, "b19_results.txt"), results.ToString());
        File.AppendAllText(Path.Combine(outDir, "b19_timeline_" + tag + ".txt"), timeline.ToString());
        if (argDump is not null) File.WriteAllText(Path.Combine(outDir, "b19_args_" + tag + ".txt"), argDump.ToString());
    }

    /// <summary>
    /// ⏱ opt-in 19차 로고 검사 비용 벤치(<c>PFS_B19_LOGO</c>=1 · <c>PFS_B19_OUT</c> · <c>PFS_B19_TAG</c>) — 실 ffmpeg 정상 로고(PNG rgba · JPEG · BMP · WEBP · 480x240)별
    /// <see cref="BrandOutro.IsLogoFileValid"/> 평균(ms)을 결과 파일에 덧붙인다(이전 커밋 빌드와 교차 비교 · 공개 API 만).
    /// </summary>
    [Fact]
    public async Task Bench19_LogoValidateCost_PerFormat()
    {
        var ff = Ffmpeg();
        var outDir = Environment.GetEnvironmentVariable("PFS_B19_OUT");
        if (ff is null || string.IsNullOrWhiteSpace(outDir) || Environment.GetEnvironmentVariable("PFS_B19_LOGO") is not { Length: > 0 }) return;
        var tag = Environment.GetEnvironmentVariable("PFS_B19_TAG") is { Length: > 0 } t0 ? t0 : "cur";
        Directory.CreateDirectory(outDir);
        var sb = new StringBuilder(tag + " logo-cost");
        foreach (var ext in new[] { "png", "jpg", "bmp", "webp" })
        {
            var p = Path.Combine(outDir, "b19_cost." + ext);
            if (!File.Exists(p))
            {
                string[] codec = ext == "webp" ? ["-c:v", "libwebp"] : [];
                var mk = await RunAsync(ff, ["-y", "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "testsrc2=size=480x240", "-frames:v", "1", .. codec, p]);
                Assert.True(mk.Code == 0, mk.Err);
            }
            for (var w = 0; w < 50; w++) Assert.True(BrandOutro.IsLogoFileValid(p));   // 예열(JIT · 파일 캐시)
            const int N = 2000;
            var sw = Stopwatch.StartNew();
            for (var i = 0; i < N; i++) BrandOutro.IsLogoFileValid(p);
            sb.Append(' ').Append(ext).Append('=').Append((sw.Elapsed.TotalMilliseconds / N).ToString("0.0000", Inv)).Append("ms(").Append((new FileInfo(p).Length / 1024).ToString(Inv)).Append("KB)");
        }
        sb.Append('\n');
        _output.WriteLine(sb.ToString());
        File.AppendAllText(Path.Combine(outDir, "b19_results.txt"), sb.ToString());
    }

    /// <summary>동기 진행 보고(<see cref="Progress{T}"/> 는 동기화 컨텍스트로 미뤄 시각이 어긋난다).</summary>
    private sealed class SyncProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }

    private static async Task<bool> DefaultRun(string exe, IReadOnlyList<string> args, CancellationToken ct) => (await RunAsync(exe, args)).Code == 0;

    private static Task<double?> ProbeViaCache(string f, string v, CancellationToken c)
        => (Task<double?>)typeof(GpuEncodeRunner).GetMethod("ProbeDurationAsync", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, new object[] { f, v, c })!;

    /// <summary>첫 영상 스트림의 (<c>r_frame_rate</c>, <c>avg_frame_rate</c>) — 실패는 ("?", "?").</summary>
    private static async Task<(string R, string Avg)> FrameRatesAsync(string ff, string path)
    {
        var r = await RunAsync(Ffprobe(ff), ["-v", "error", "-select_streams", "v:0", "-show_entries", "stream=r_frame_rate,avg_frame_rate", "-of", "csv=p=0", path]);
        var parts = r.Out.Trim().Split('\n')[0].Trim().TrimEnd(',').Split(',');
        return r.Code == 0 && parts.Length >= 2 ? (parts[0].Trim(), parts[1].Trim()) : ("?", "?");
    }

    /// <summary>EBU R128 실측(<c>ebur128=peak=true</c> 요약) — (통합 라우드니스 LUFS, 트루 피크 dBTP). 오디오 없음 · 실패는 NaN.</summary>
    private static async Task<(double Lufs, double TruePeak)> LoudnessAsync(string ff, string path)
    {
        var r = await RunAsync(ff, ["-hide_banner", "-nostats", "-i", path, "-vn", "-af", "ebur128=peak=true", "-f", "null", "-"]);
        var at = r.Err.LastIndexOf("Summary:", StringComparison.Ordinal);
        if (r.Code != 0 || at < 0) return (double.NaN, double.NaN);
        var summary = r.Err[at..];
        static double After(string text, string label)
        {
            var i = text.IndexOf(label, StringComparison.Ordinal);
            if (i < 0) return double.NaN;
            var s = text[(i + label.Length)..].TrimStart();
            var end = s.IndexOf(' ');
            return double.TryParse(end < 0 ? s : s[..end], NumberStyles.Float, Inv, out var v) ? v : double.NaN;
        }
        return (After(summary, "I:"), After(summary, "Peak:"));
    }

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
        // 🎞 그레인은 앱 고속 경로와 같은 자리(자막 번인 패스)에 건다 — 시간축 난수 노이즈는 위치가 다르면 실현값이 달라 SSIM 이 노이즈 불일치를 재게 된다
        //    (실측: 컷 그레인 기준본 대비 0.9667 · 같은 위치 기준본 대비 0.9701).
        var reference = Path.Combine(_dir, "ref.mp4");
        var diagRef = Environment.GetEnvironmentVariable("PFS_QG_DIAG") is { Length: > 0 } ? new StringBuilder() : null;
        var refRes = await RenderAsync(ff, project, reference, RewritingGpu(ff, false, "lanczos", null, grainAtBurn: true, stripGrain: false, null),
                                       profile with { Preset = "ultrafast", Crf = 0 }, intermediate: false, diagRef, lossless: true);
        Diag("ssim_ref", diagRef);
        Assert.True(refRes.Result.Ok, refRes.Result.Message);

        var fast = Path.Combine(_dir, "fast.mp4");
        var diagFast = diagRef is null ? null : new StringBuilder();
        var (res, sec) = await RenderAsync(ff, project, fast, AppGpu(ff, enabled: true), profile, intermediate: true, diagFast);
        Diag("ssim_fast", diagFast);
        Assert.True(res.Ok, res.Message);

        // 화질 기준선 — 속도 최적화 이전 CPU 표준 경로(veryfast crf17 컷 · libx264 crf18 번인 · NVENC 끔)
        var baseline = Path.Combine(_dir, "baseline.mp4");
        var baseRes = await RenderAsync(ff, project, baseline, RewritingGpu(ff, false, "lanczos", null, grainAtBurn: true, stripGrain: false, null), profile, intermediate: false, null);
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

    /// <summary>
    /// ♻ 6차 — 캐시 적중 재렌더(8컷 · 🌫 대기 레이어 영구 캐시 · 휩 팬 묶음 세그먼트 캐시)가 첫 렌더와 같은 납품본을 만든다:
    /// 프레임 569 · PTS 균일 · 첫 렌더 대비 SSIM ≥ 0.999(같은 컷 · 같은 세그먼트 바이트 → 번인 입력 동일).
    /// </summary>
    [Fact]
    public async Task RealFfmpeg_CacheHitRerender_ReusesLayerAndWhipSegment_FramesAndQualityUnchanged()
    {
        var ff = Ffmpeg();
        if (ff is null || !File.Exists(Ffprobe(ff))) return;
        var project = await MakeProjectAsync(ff, captions: true);
        var profile = PhotoStoryRenderProfile.MasterFor(project);
        var cacheDir = Path.Combine(_dir, "cutcache");

        var first = Path.Combine(_dir, "hit_first.mp4");
        var r1 = await RenderAsync(ff, project, first, AppGpu(ff, enabled: true), profile, intermediate: true, null, cacheDir: cacheDir);
        Assert.True(r1.Result.Ok, r1.Result.Message);
        Assert.DoesNotContain("합본 세그먼트", r1.Result.Message, StringComparison.Ordinal);
        Assert.Single(Directory.GetFiles(cacheDir, PhotoStoryCutCache.LayerPattern));
        Assert.NotEmpty(Directory.GetFiles(cacheDir, "*" + PhotoStoryCutCache.SegmentExtension));

        var second = Path.Combine(_dir, "hit_second.mp4");
        var r2 = await RenderAsync(ff, project, second, AppGpu(ff, enabled: true), profile, intermediate: true, null, cacheDir: cacheDir);
        Assert.True(r2.Result.Ok, r2.Result.Message);
        Assert.Contains("♻ 컷 캐시 8컷 재사용", r2.Result.Message, StringComparison.Ordinal);
        Assert.Contains("♻ 합본 세그먼트 1개 재사용", r2.Result.Message, StringComparison.Ordinal);
        Assert.Contains("🌫 대기 레이어 캐시 재사용", r2.Result.Message, StringComparison.Ordinal);

        Assert.Equal(ExpectedFrames, await CountFramesAsync(ff, first));
        Assert.Equal(ExpectedFrames, await CountFramesAsync(ff, second));
        var (distinct, uniform) = await PtsIntegrityAsync(ff, second);
        Assert.Equal(ExpectedFrames, distinct);
        Assert.True(uniform, "캐시 적중 재렌더 PTS 간격 불균일");
        var ssim = await SsimAsync(ff, second, first);
        _output.WriteLine("cache-hit vs first ssim=" + ssim.ToString("0.0000", Inv) + " first=" + r1.Seconds.ToString("0.00", Inv) + "s hit=" + r2.Seconds.ToString("0.00", Inv) + "s");
        Assert.True(ssim >= 0.999, "캐시 적중 재렌더 SSIM " + ssim.ToString("0.0000", Inv) + " < 0.999");
    }

    /// <summary>
    /// 🧠 11차 — AI 비디오(.mp4 2컷) + 스틸 6컷 하이브리드 · 자막 번인 · 깊이 맵 사이드카 2종(1:1 비율 불일치 = 정규화 · 손상 파일 = 헤더 검사 거부 → 타원)에서도
    /// 프레임 569 · PTS 균일 · 납품 검수 통과(자막 번인 누락 없음). 렌더 전 캐시 예측 = 첫 렌더 0컷 → 재렌더 8컷 적중.
    /// </summary>
    [Fact]
    public async Task RealFfmpeg_HybridVideoStill_DepthSidecars_FramesPtsAndCaptionsIntact()
    {
        var ff = Ffmpeg();
        if (ff is null || !File.Exists(Ffprobe(ff))) return;
        var project = await MakeProjectAsync(ff, captions: true);
        project.DualLayerParallax = true;
        var whips = PhotoStoryComposer.WhipCutIndices(project.Cards);
        // 🎬 AI 비디오 2컷(768×432 · 24fps · 3초)
        foreach (var k in new[] { 1, 5 })
        {
            var clip = Path.Combine(_dir, "ai_" + k.ToString(Inv) + ".mp4");
            var mk = await RunAsync(ff, ["-y", "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "testsrc2=size=768x432:rate=24:duration=3",
                                         "-vf", "hue=h=" + (k * 50).ToString(Inv), "-c:v", "libx264", "-pix_fmt", "yuv420p", clip]);
            Assert.True(mk.Code == 0, mk.Err);
            project.Cards[k].ImagePath = clip;
        }
        // 🧠 패럴랙스 스틸 2컷(휩 팬 경계 제외) — 하나는 1:1 깊이 맵(4:3 사진과 비율 불일치), 하나는 헤더만 정상인 손상 PNG
        var targets = new List<int>();
        for (var k = 0; k < project.Cards.Count && targets.Count < 2; k++)
            if (!project.Cards[k].IsVideo && Array.IndexOf(whips, k) < 0 && Array.IndexOf(whips, k - 1) < 0 && Array.IndexOf(whips, k + 1) < 0) targets.Add(k);
        Assert.Equal(2, targets.Count);
        foreach (var k in targets) project.Cards[k].MotionKey = "parallax";
        Assert.Equal(whips, PhotoStoryComposer.WhipCutIndices(project.Cards));   // 전제 — 휩 팬 배치 불변(이론 프레임 569 유지)
        var square = Path.ChangeExtension(project.Cards[targets[0]].ImagePath, null) + ".depth.png";
        var mkd = await RunAsync(ff, ["-y", "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "color=c=black:s=512x512",
                                      "-vf", "drawbox=x=128:y=128:w=256:h=256:color=white:t=fill,format=gray", "-frames:v", "1", square]);
        Assert.True(mkd.Code == 0, mkd.Err);
        // 손상 사이드카(이름만 png) = 헤더 검사에서 거부 → 타원. ※ 헤더만 정상인 손상 PNG 는 ffmpeg 9 가 실패 없이 디코딩해(실측) ffmpeg 실패 → 타원 재시도 경로는 주입 실행기 테스트가 맡는다
        File.WriteAllText(Path.ChangeExtension(project.Cards[targets[1]].ImagePath, null) + ".depth.png", "not a png");
        project.TransitionSfx = false;   // 하네스는 효과음 클립을 넘기지 않는다(10차 확인) — 납품 검수는 자막·BGM 등 나머지로 판정

        var cacheDir = Path.Combine(_dir, "hybridcache");
        var profile = PhotoStoryRenderProfile.MasterFor(project);
        var output = Path.Combine(_dir, "hybrid.mp4");
        var (res, sec) = await RenderAsync(ff, project, output, AppGpu(ff, enabled: true), profile, intermediate: true, null, cacheDir: cacheDir);
        Assert.True(res.Ok, res.Message);
        Assert.True(res.Message.Contains("🧠 깊이 맵 2.5D 1컷", StringComparison.Ordinal), res.Message);   // 정규화 컷만 깊이 마스크 · 손상 컷 = 타원 재시도
        Assert.Contains("📝 자막 번인", res.Message, StringComparison.Ordinal);
        Assert.NotNull(res.Delivery);
        Assert.True(res.Delivery!.IsDeliverable, res.Message);
        var frames = await CountFramesAsync(ff, output);
        var (distinct, uniform) = await PtsIntegrityAsync(ff, output);
        _output.WriteLine("hybrid frames=" + frames.ToString(Inv) + " distinct=" + distinct.ToString(Inv) + " uniform=" + uniform + " render=" + sec.ToString("0.00", Inv) + "s");
        Assert.Equal(ExpectedFrames, frames);
        Assert.Equal(frames, distinct);
        Assert.True(uniform, "하이브리드 PTS 간격 불균일");

        // ♻ 렌더 전 예측 = 실제 재렌더 적중(앱과 같은 서비스 구성 · 분석 캐시는 첫 렌더가 채움)
        var predictor = new PhotoStoryService(() => ff, (_, _, _) => Task.FromResult(false), null)
        {
            CutCacheDir = cacheDir,
            FocalAnalyzer = (f, img, dir, c) => ImageFocalPointAnalyzer.AnalyzeFileAsync(f, img, dir, c),
            ToneAnalyzer = (f, media, dir, c) => SceneColorHarmonizer.AnalyzeFileAsync(f, media, dir, c),   // 영상 실측기는 렌더 하네스처럼 끔(같은 인자)
        };
        var plan = await predictor.PredictCutCacheAsync(project, profile);
        Assert.Equal(new PhotoStoryCachePlan(8, 8, 0, true, 0), plan);
        var (res2, _) = await RenderAsync(ff, project, Path.Combine(_dir, "hybrid2.mp4"), AppGpu(ff, enabled: true), profile, intermediate: true, null, cacheDir: cacheDir);
        Assert.True(res2.Ok, res2.Message);
        Assert.Contains("♻ 컷 캐시 8컷 재사용", res2.Message, StringComparison.Ordinal);
    }

    private static int ReusedCuts(PhotoStoryResult r)
        => System.Text.RegularExpressions.Regex.Match(r.Message, @"♻ 컷 캐시 (\d+)컷 재사용") is { Success: true } m ? int.Parse(m.Groups[1].Value, Inv) : 0;

    /// <summary>
    /// 🧠 12차 — 11차 하이브리드(mp4 2컷 + 스틸 6컷 · 자막 번인 · 깊이 맵 사이드카: 1:1 = 비율 보정 · 손상 = 헤더 검사 거부) 위에서 무효화 경계를 실측:
    /// ① 첫 렌더 납품 요약에 타원 대체 사유 · 비율 보정이 남는다 ② 깊이 맵 · 스틸 · mp4 를 같은 바이트로 재저장 → 예측 6컷 = 실제 재사용 6컷
    /// ③ 비율 보정 사이드카 삭제 → 예측 7컷 = 실제 7컷. 매 렌더 프레임 569 · PTS 균일 · 납품 검수 통과(720p cas 0.25 → lanczos 1080p · 모션 자막 경로 그대로).
    /// </summary>
    [Fact]
    public async Task RealFfmpeg_Hybrid_DepthResaveAndSidecarDelete_PredictionEqualsActual_FramesIntact()
    {
        var ff = Ffmpeg();
        if (ff is null || !File.Exists(Ffprobe(ff))) return;
        var project = await MakeProjectAsync(ff, captions: true);
        project.DualLayerParallax = true;
        project.TransitionSfx = false;   // 하네스는 효과음 클립을 넘기지 않는다(10차 확인)
        var whips = PhotoStoryComposer.WhipCutIndices(project.Cards);
        foreach (var k in new[] { 1, 5 })
        {
            var clip = Path.Combine(_dir, "ai12_" + k.ToString(Inv) + ".mp4");
            var mk = await RunAsync(ff, ["-y", "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "testsrc2=size=768x432:rate=24:duration=3",
                                         "-vf", "hue=h=" + (k * 40).ToString(Inv), "-c:v", "libx264", "-pix_fmt", "yuv420p", clip]);
            Assert.True(mk.Code == 0, mk.Err);
            project.Cards[k].ImagePath = clip;
        }
        var targets = new List<int>();
        for (var k = 0; k < project.Cards.Count && targets.Count < 2; k++)
            if (!project.Cards[k].IsVideo && Array.IndexOf(whips, k) < 0 && Array.IndexOf(whips, k - 1) < 0 && Array.IndexOf(whips, k + 1) < 0) targets.Add(k);
        Assert.Equal(2, targets.Count);
        foreach (var k in targets) project.Cards[k].MotionKey = "parallax";
        Assert.Equal(whips, PhotoStoryComposer.WhipCutIndices(project.Cards));   // 휩 팬 배치 불변(이론 프레임 569)
        var square = Path.ChangeExtension(project.Cards[targets[0]].ImagePath, null) + ".depth.png";
        var mkd = await RunAsync(ff, ["-y", "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "color=c=black:s=512x512",
                                      "-vf", "drawbox=x=96:y=160:w=320:h=224:color=white:t=fill,format=gray", "-frames:v", "1", square]);
        Assert.True(mkd.Code == 0, mkd.Err);
        File.WriteAllText(Path.ChangeExtension(project.Cards[targets[1]].ImagePath, null) + ".depth.png", "not a png");
        var plainStill = -1;
        for (var k = 0; k < project.Cards.Count && plainStill < 0; k++)
            if (!project.Cards[k].IsVideo && !targets.Contains(k)) plainStill = k;
        Assert.True(plainStill >= 0);

        var cacheDir = Path.Combine(_dir, "boundarycache");
        var profile = PhotoStoryRenderProfile.MasterFor(project);
        var predictor = new PhotoStoryService(() => ff, (_, _, _) => Task.FromResult(false), null)
        {
            CutCacheDir = cacheDir,
            FocalAnalyzer = (f, img, dir, c) => ImageFocalPointAnalyzer.AnalyzeFileAsync(f, img, dir, c),
            ToneAnalyzer = (f, media, dir, c) => SceneColorHarmonizer.AnalyzeFileAsync(f, media, dir, c),
        };

        async Task<PhotoStoryResult> RenderChecked(string name, int expectReused)
        {
            var plan = await predictor.PredictCutCacheAsync(project, profile);
            Assert.Equal(0, plan.Unknown);
            Assert.Equal(expectReused, plan.Hits);
            var output = Path.Combine(_dir, name + ".mp4");
            var (res, sec) = await RenderAsync(ff, project, output, AppGpu(ff, enabled: true), profile, intermediate: true, null, cacheDir: cacheDir);
            Assert.True(res.Ok, res.Message);
            Assert.Equal(plan.Hits, ReusedCuts(res));                         // 예측 = 실제
            Assert.Contains("📝 자막 번인", res.Message, StringComparison.Ordinal);
            Assert.True(res.Delivery is { IsDeliverable: true }, res.Message);
            var frames = await CountFramesAsync(ff, output);
            var (distinct, uniform) = await PtsIntegrityAsync(ff, output);
            _output.WriteLine(name + " predicted=" + plan.Hits.ToString(Inv) + " reused=" + ReusedCuts(res).ToString(Inv) + " frames=" + frames.ToString(Inv)
                              + " distinct=" + distinct.ToString(Inv) + " uniform=" + uniform + " render=" + sec.ToString("0.00", Inv) + "s note=" + res.Delivery!.DepthNoteKo);
            Assert.Equal(ExpectedFrames, frames);
            Assert.Equal(frames, distinct);
            Assert.True(uniform, name + " PTS 간격 불균일");
            return res;
        }

        var first = await RenderChecked("b1", 0);
        Assert.Contains("🧠 깊이 맵 2.5D 1컷", first.Message, StringComparison.Ordinal);
        Assert.Equal("ℹ 깊이 맵 → 타원 마스크 대체 1컷(헤더 검사 실패 1) · 📐 깊이 맵 비율 보정 1컷", first.Delivery!.DepthNoteKo);

        static void Resave(string path, int minutes)
        {
            File.WriteAllBytes(path, File.ReadAllBytes(path));
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(minutes));
        }
        Resave(square, 2);                                  // 깊이 맵 같은 바이트 = 내용 해시 같음 → 적중 유지
        Resave(project.Cards[plainStill].ImagePath, 3);     // 스틸 같은 바이트 = 그 컷만 재렌더(색조 · 피사체는 재저장 별칭)
        Resave(project.Cards[1].ImagePath, 4);              // 🎬 mp4 같은 바이트 = 그 컷만 재렌더
        await RenderChecked("b2", 6);

        File.Delete(square);                                // 비율 보정 사이드카 삭제 → 그 컷 = 타원 인자(처음 보는 키)
        var third = await RenderChecked("b3", 7);
        Assert.DoesNotContain("🧠", third.Message, StringComparison.Ordinal);
        Assert.Equal("ℹ 깊이 맵 → 타원 마스크 대체 1컷(헤더 검사 실패 1)", third.Delivery!.DepthNoteKo);
    }

    private static int Count(string haystack, string needle)
    {
        var n = 0;
        for (var at = haystack.IndexOf(needle, StringComparison.Ordinal); at >= 0; at = haystack.IndexOf(needle, at + needle.Length, StringComparison.Ordinal)) n++;
        return n;
    }

    /// <summary>
    /// 🛡 14차 — 실측 납품 요약: mp4 2컷 + 스틸 6컷 · 자막 번인 · 깊이 맵 사이드카(정상 1 · 손상 1)에서 앱 기본 실측기(<see cref="PhotoStoryDeliveryGate.ProbeFileAsync"/>)가
    /// 🎞 프레임 569/569 균일(독립 ffprobe 실측과 일치) · ♻ 캐시 적중/재렌더 비율(첫 0/8 → 재렌더 8/8) · 🧠 대체 사유를 요약 · 마스터 문구에 각 1회 고정 순서로 남긴다.
    /// 720p cas 0.25 → lanczos 1080p · 모션 자막 경로 그대로.
    /// </summary>
    [Fact]
    public async Task RealFfmpeg_Hybrid_DeliverySummary_CacheRatioFramesDepth_EachOnce()
    {
        var ff = Ffmpeg();
        if (ff is null || !File.Exists(Ffprobe(ff))) return;
        var project = await MakeProjectAsync(ff, captions: true);
        project.DualLayerParallax = true;
        project.TransitionSfx = false;   // 하네스는 효과음 클립을 넘기지 않는다(10차 확인)
        var whips = PhotoStoryComposer.WhipCutIndices(project.Cards);
        foreach (var k in new[] { 1, 5 })
        {
            var clip = Path.Combine(_dir, "ai14_" + k.ToString(Inv) + ".mp4");
            var mk = await RunAsync(ff, ["-y", "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "testsrc2=size=768x432:rate=24:duration=3",
                                         "-vf", "hue=h=" + (k * 30).ToString(Inv), "-c:v", "libx264", "-pix_fmt", "yuv420p", clip]);
            Assert.True(mk.Code == 0, mk.Err);
            project.Cards[k].ImagePath = clip;
        }
        var targets = new List<int>();
        for (var k = 0; k < project.Cards.Count && targets.Count < 2; k++)
            if (!project.Cards[k].IsVideo && Array.IndexOf(whips, k) < 0 && Array.IndexOf(whips, k - 1) < 0 && Array.IndexOf(whips, k + 1) < 0) targets.Add(k);
        Assert.Equal(2, targets.Count);
        foreach (var k in targets) project.Cards[k].MotionKey = "parallax";
        Assert.Equal(whips, PhotoStoryComposer.WhipCutIndices(project.Cards));
        var depth = Path.ChangeExtension(project.Cards[targets[0]].ImagePath, null) + ".depth.png";
        var mkd = await RunAsync(ff, ["-y", "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "color=c=black:s=640x480",
                                      "-vf", "drawbox=x=160:y=120:w=320:h=240:color=white:t=fill,format=gray", "-frames:v", "1", depth]);   // 4:3 = 비율 보정 없음
        Assert.True(mkd.Code == 0, mkd.Err);
        File.WriteAllText(Path.ChangeExtension(project.Cards[targets[1]].ImagePath, null) + ".depth.png", "not a png");
        Assert.Equal(ExpectedFrames, PhotoStoryDeliveryGate.ExpectedFrames(project.Cards, outroAppended: false));   // 이론식 = 가드 상수

        var cacheDir = Path.Combine(_dir, "summarycache");
        var profile = PhotoStoryRenderProfile.MasterFor(project);
        const string depthNote = "ℹ 깊이 맵 → 타원 마스크 대체 1컷(헤더 검사 실패 1)";

        async Task<PhotoStoryResult> RenderOnce(string name, int expectReused)
        {
            var output = Path.Combine(_dir, name + ".mp4");
            var (res, sec) = await RenderAsync(ff, project, output, AppGpu(ff, enabled: true), profile, intermediate: true, null, cacheDir: cacheDir);
            Assert.True(res.Ok, res.Message);
            var d = res.Delivery;
            Assert.NotNull(d);
            Assert.True(d!.IsDeliverable, res.Message);
            Assert.Equal(expectReused, ReusedCuts(res));
            var frames = await CountFramesAsync(ff, output);
            var (distinct, uniform) = await PtsIntegrityAsync(ff, output);
            _output.WriteLine(name + " frames=" + frames.ToString(Inv) + " distinct=" + distinct.ToString(Inv) + " uniform=" + uniform + " render=" + sec.ToString("0.00", Inv) + "s summary=" + d.SummaryKo);
            Assert.Equal(ExpectedFrames, frames);
            Assert.Equal(frames, distinct);
            Assert.True(uniform, name + " PTS 간격 불균일");
            Assert.Equal("🎞 프레임 569/569 균일", d.FrameNoteKo);                     // 앱 실측기 = 독립 실측
            var pct = (int)Math.Round(expectReused * 100.0 / 8, MidpointRounding.AwayFromZero);
            Assert.Equal("♻ 캐시 적중 " + expectReused.ToString(Inv) + "/8컷 · 재렌더 " + (8 - expectReused).ToString(Inv) + "/8컷(적중률 " + pct.ToString(Inv) + "%)", d.CacheNoteKo);
            Assert.Equal(depthNote, d.DepthNoteKo);
            Assert.Equal("✅ 납품 검수 통과(요청 구성 · 완성 파일 실측 일치) · " + d.CacheNoteKo + " · " + d.FrameNoteKo + " · " + d.DepthNoteKo, d.SummaryKo);
            foreach (var note in new[] { d.CacheNoteKo, d.FrameNoteKo, d.DepthNoteKo, "✅ 납품 검수 통과" }) Assert.Equal(1, Count(res.Message, note));
            Assert.Contains("📝 자막 번인", res.Message, StringComparison.Ordinal);
            Assert.Contains("🧠 깊이 맵 2.5D 1컷", res.Message, StringComparison.Ordinal);
            return res;
        }

        await RenderOnce("s1", 0);
        await RenderOnce("s2", 8);
    }

    /// <summary>
    /// 🏁 15차 — 아웃트로가 붙은 납품본 실측: mp4 2컷 + 스틸 6컷 · 자막 번인 · 깊이 맵(정상 1 · 손상 1) · 브랜드 아웃트로 1.5초.
    /// 이론 프레임 569 + 36 = 605 를 독립 ffprobe(디코딩 카운트 · PTS)와 앱 실측기(<see cref="PhotoStoryDeliveryGate.ProbeFileAsync"/>) 양쪽으로 확인하고,
    /// 요약 순서(판정 → ♻ → 🎞 → 🧠)와 각 1회를 캐시 0/8 → 8/8 재렌더 모두에서 고정한다. 같은 실측을 아웃트로 없는 이론값(569)과 대조하면
    /// ⚠ 불일치 문구만 생기고 납품 판정은 그대로(정보 문구 — 판정 규칙 불변).
    /// </summary>
    [Fact]
    public async Task RealFfmpeg_Hybrid_WithOutro_Frames605_SummaryOrder_EachOnce()
    {
        var ff = Ffmpeg();
        if (ff is null || !File.Exists(Ffprobe(ff))) return;
        var project = await MakeOutroProjectAsync(ff, "ai15_");

        const int OutroFrames = 36;                                                                              // 1.5초 × 24
        Assert.Equal(ExpectedFrames, PhotoStoryDeliveryGate.ExpectedFrames(project.Cards, outroAppended: false));   // 본편 569 불변
        var withOutro = PhotoStoryDeliveryGate.ExpectedFrames(project.Cards, outroAppended: true);
        Assert.Equal(ExpectedFrames + OutroFrames, withOutro);

        var cacheDir = Path.Combine(_dir, "outrocache");
        var profile = PhotoStoryRenderProfile.MasterFor(project);
        var frameNote = "🎞 프레임 " + withOutro.ToString(Inv) + "/" + withOutro.ToString(Inv) + " 균일";

        async Task RenderOnce(string name, int expectReused)
        {
            var output = Path.Combine(_dir, name + ".mp4");
            var (res, sec) = await RenderAsync(ff, project, output, AppGpu(ff, enabled: true), profile, intermediate: true, null, cacheDir: cacheDir);
            Assert.True(res.Ok, res.Message);
            var d = res.Delivery;
            Assert.NotNull(d);
            Assert.True(d!.IsDeliverable, res.Message);
            Assert.Contains("🏁 브랜드 아웃트로 1.5초", res.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("브랜드 아웃트로 누락", res.Message, StringComparison.Ordinal);
            Assert.Equal(expectReused, ReusedCuts(res));
            var frames = await CountFramesAsync(ff, output);
            var (distinct, uniform) = await PtsIntegrityAsync(ff, output);
            _output.WriteLine(name + " frames=" + frames.ToString(Inv) + " distinct=" + distinct.ToString(Inv) + " uniform=" + uniform + " render=" + sec.ToString("0.00", Inv) + "s summary=" + d.SummaryKo);
            Assert.Equal(withOutro, frames);                                                                      // 독립 실측 = 이론(+36)
            Assert.Equal(frames, distinct);
            Assert.True(uniform, name + " PTS 간격 불균일(아웃트로 이음매)");
            Assert.Equal(frameNote, d.FrameNoteKo);                                                               // 앱 실측기 = 독립 실측
            var pct = (int)Math.Round(expectReused * 100.0 / 8, MidpointRounding.AwayFromZero);
            Assert.Equal("♻ 캐시 적중 " + expectReused.ToString(Inv) + "/8컷 · 재렌더 " + (8 - expectReused).ToString(Inv) + "/8컷(적중률 " + pct.ToString(Inv) + "%)", d.CacheNoteKo);
            Assert.Equal(OutroDepthNote, d.DepthNoteKo);
            Assert.Equal("✅ 납품 검수 통과(요청 구성 · 완성 파일 실측 일치) · " + d.CacheNoteKo + " · " + d.FrameNoteKo + " · " + d.DepthNoteKo, d.SummaryKo);
            foreach (var note in new[] { d.CacheNoteKo, d.FrameNoteKo, d.DepthNoteKo, "✅ 납품 검수 통과", "🏁 브랜드 아웃트로" }) Assert.Equal(1, Count(res.Message, note));
            Assert.EndsWith(" · " + d.SummaryKo, res.Message, StringComparison.Ordinal);
            AssertKineticBurned(res.Message, output);                                                           // 18차 — 💬 모션 자막 번인 경로(아웃트로 성공)
            Assert.Contains("📝 자막 번인", res.Message, StringComparison.Ordinal);
            Assert.Contains("🧠 깊이 맵 2.5D 1컷", res.Message, StringComparison.Ordinal);

            // 같은 완성 파일을 앱 실측기로 다시 재고 '아웃트로 없는 이론값' 과 대조 → ⚠ 불일치 문구만, 판정 불변
            var probe = await PhotoStoryDeliveryGate.ProbeFileAsync(ff, output);
            Assert.NotNull(probe);
            Assert.Equal(withOutro, probe!.Frames);
            Assert.True(probe.PtsUniform);
            var pass = new PhotoStoryDeliveryReport(true, PhotoStoryDeliveryIssue.None, PhotoStoryDeliveryGate.Describe(PhotoStoryDeliveryIssue.None, true));
            var wrong = PhotoStoryDeliveryGate.WithFrameNote(pass, probe, ExpectedFrames);
            Assert.Equal("⚠ 프레임 " + withOutro.ToString(Inv) + "/" + ExpectedFrames.ToString(Inv) + " 불일치", wrong.FrameNoteKo);
            Assert.True(wrong.IsDeliverable);
            Assert.Equal(PhotoStoryDeliveryIssue.None, wrong.Issues);
        }

        await RenderOnce("o1", 0);
        await RenderOnce("o2", 8);
    }

    private const string OutroDepthNote = "ℹ 깊이 맵 → 타원 마스크 대체 1컷(헤더 검사 실패 1)";

    /// <summary>
    /// 🧯 16차 — 아웃트로 합성 실패 경로 실측: 15차와 같은 구성(mp4 2 + 스틸 6 · 자막 번인 · 깊이 맵 정상 1/손상 1 · 아웃트로 요청)에서
    /// 아웃트로 임시 출력 자리(<c>출력.mp4.outro.mp4</c>)를 폴더로 막아 실제 ffmpeg 가 출력 열기에서 실패하게 한다(Permission denied · 즉시 종료 —
    /// 주입 실행기 없이 진짜 실패). 본편은 부분 구제로 남고, 납품 판정은 '⚠ 브랜드 아웃트로 누락' 불가, 🎞 이론값은 실제로 붙은 구성(아웃트로 없음 569)
    /// 기준이라 독립 ffprobe 실측 569 와 균일 일치. 요약 순서(판정 → ♻ → 🎞 → 🧠) · 각 1회 · 아웃트로 문구는 '생략' 1회만.
    /// (폰트 누락 · 비폰트 파일은 ffmpeg 가 fontconfig 폴백으로 성공하고, 손상 로고 PNG 는 <c>-loop 1</c> 입력이 끝나지 않아 안전한 재현이 아니다.)
    /// </summary>
    [Fact]
    public async Task RealFfmpeg_Hybrid_OutroAppendFails_OutroMissingVerdict_Frames569_SummaryOrder()
    {
        var ff = Ffmpeg();
        if (ff is null || !File.Exists(Ffprobe(ff))) return;
        var project = await MakeOutroProjectAsync(ff, "ai16_");
        Assert.Equal(ExpectedFrames, PhotoStoryDeliveryGate.ExpectedFrames(project.Cards, outroAppended: false));

        var output = Path.Combine(_dir, "of1.mp4");
        var blocker = output + FFmpegVideoStitchService.OutroTempSuffix;
        Directory.CreateDirectory(blocker);   // 정리 루틴(File.Exists 기준)은 폴더를 건드리지 않는다 → 아웃트로 ffmpeg 출력 열기 실패
        try
        {
            var (res, sec) = await RenderAsync(ff, project, output, AppGpu(ff, enabled: true), PhotoStoryRenderProfile.MasterFor(project), intermediate: true, null,
                                               cacheDir: Path.Combine(_dir, "outrofailcache"));
            Assert.True(res.Ok, res.Message);                                                                     // 부분 구제 — 본편은 살린다
            var d = res.Delivery;
            Assert.NotNull(d);
            Assert.False(d!.IsDeliverable, res.Message);
            Assert.Equal(PhotoStoryDeliveryIssue.OutroMissing, d.Issues);

            var frames = await CountFramesAsync(ff, output);
            var (distinct, uniform) = await PtsIntegrityAsync(ff, output);
            _output.WriteLine("of1 frames=" + frames.ToString(Inv) + " distinct=" + distinct.ToString(Inv) + " uniform=" + uniform + " render=" + sec.ToString("0.00", Inv) + "s summary=" + d.SummaryKo);
            Assert.Equal(ExpectedFrames, frames);                                                                 // 독립 실측 = 아웃트로 없는 본편
            Assert.Equal(frames, distinct);
            Assert.True(uniform, "of1 PTS 간격 불균일");
            var frameNote = "🎞 프레임 " + ExpectedFrames.ToString(Inv) + "/" + ExpectedFrames.ToString(Inv) + " 균일";
            Assert.Equal(frameNote, d.FrameNoteKo);                                                               // 이론값 = 실제로 붙은 구성
            Assert.Equal("♻ 캐시 적중 0/8컷 · 재렌더 8/8컷(적중률 0%)", d.CacheNoteKo);
            Assert.Equal(OutroDepthNote, d.DepthNoteKo);
            const string verdict = "⚠ 납품 전 확인 필요 — 브랜드 아웃트로 누락";
            Assert.Equal(verdict + " · " + d.CacheNoteKo + " · " + d.FrameNoteKo + " · " + d.DepthNoteKo, d.SummaryKo);
            Assert.EndsWith(" · " + d.SummaryKo, res.Message, StringComparison.Ordinal);
            foreach (var note in new[] { verdict, d.CacheNoteKo, d.FrameNoteKo, d.DepthNoteKo, "브랜드 아웃트로 생략(ffmpeg 합성 실패)" }) Assert.Equal(1, Count(res.Message, note));
            Assert.Equal(0, Count(res.Message, "🏁 브랜드 아웃트로 1.5초"));
            Assert.Equal(0, Count(res.Message, "✅ 납품 검수 통과"));
            Assert.Equal(0, Count(res.Message, "⚠ 프레임 "));
            Assert.Contains("📝 자막 번인", res.Message, StringComparison.Ordinal);
            AssertKineticBurned(res.Message, output);                                                           // 18차 — 💬 모션 자막 번인 경로(아웃트로 실패)
            Assert.Contains("🧠 깊이 맵 2.5D 1컷", res.Message, StringComparison.Ordinal);

            // 🧯 잔여물 없음 — 막은 폴더는 비어 있고 아웃트로 문구 파일도 지워졌다
            Assert.Empty(Directory.EnumerateFileSystemEntries(blocker));
            Assert.False(File.Exists(output + ".outro1.txt"));
            Assert.False(File.Exists(output + ".outro2.txt"));
        }
        finally { Directory.Delete(blocker, recursive: true); }
    }

    /// <summary>
    /// 🧯 17차 — 손상 로고 PNG 로 아웃트로 ffmpeg 가 멈추던 문제(<c>-loop 1</c> 입력이 디코드 실패로 끝나지 않음 · 실측 15초 타임아웃까지 무한 대기) 차단 실측.
    /// "text": 헤더 검사로 사전 차단(아웃트로 ffmpeg 미실행). "idat": 헤더는 정상(시그니처 · IHDR · IEND)이나 IDAT 가 손상 → 18차 PNG 본문 검사(CRC · zlib)로 사전 차단.
    /// "jpeg": SOI + 쓰레기 + EOI — 18차까지는 헤더 검사를 통과해 ffmpeg 가 멈췄다(15초 무한 대기 → 타임아웃) · 19차 JPEG 구조 검사(마커 길이 파일 밖)로 사전 차단.
    /// "webp": ffmpeg 가 만든 정상 WEBP(손실 · VP8)의 본문(33바이트 뒤 ~ 끝 12바이트 앞)을 0xFF 로 — 19차까지는 헤더 검사만 통과해 ffmpeg 가 멈췄다(타임아웃) ·
    /// 20차 VP8 키프레임 헤더 · 파티션 검사("Invalid partitions" 재현)로 사전 차단. "gif": 정상 GIF 본문 0xFF — 20차 GIF 블록 체인 검사로 사전 차단.
    /// "webpl": 무손실(VP8L) WEBP 본문 0xFF — VP8L 은 여전히 헤더 검사까지라 통과 → 실제 ffmpeg 가 멈춤 → 아웃트로 타임아웃(8초)이 프로세스를 종료(타임아웃 경로 실측 유지).
    /// 모든 경우 본편 569 프레임 유지 · '⚠ 브랜드 아웃트로 누락' 납품 불가 · 요약 순서(판정 → ♻ → 🎞 → 🧠) 각 1회 · 임시 산출물(.outro.mp4 · 문구 파일) 없음.
    /// </summary>
    [Theory]
    [InlineData("text")]
    [InlineData("idat")]
    [InlineData("jpeg")]
    [InlineData("webp")]
    [InlineData("gif")]
    [InlineData("webpl")]
    public async Task RealFfmpeg_Hybrid_CorruptLogo_OutroGuarded_NoHang_Frames569_OutroMissing(string kind)
    {
        var ff = Ffmpeg();
        if (ff is null || !File.Exists(Ffprobe(ff))) return;
        var project = await MakeOutroProjectAsync(ff, "ai17" + kind + "_");
        var logo = Path.Combine(_dir, "logo17_" + kind + (kind switch { "jpeg" => ".jpg", "webp" or "webpl" => ".webp", "gif" => ".gif", _ => ".png" }));
        if (kind == "text") File.WriteAllText(logo, "not a png");
        else if (kind == "jpeg") File.WriteAllBytes(logo, [0xFF, 0xD8, 0xFF, 0xE0, .. System.Linq.Enumerable.Repeat((byte)'A', 60), 0xFF, 0xD9]);
        else if (kind is "webp" or "webpl" or "gif")
        {
            string[] codec = kind switch { "webp" => ["-c:v", "libwebp"], "webpl" => ["-c:v", "libwebp", "-lossless", "1"], _ => [] };
            var mk = await RunAsync(ff, ["-y", "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "testsrc2=size=480x240", "-frames:v", "1", .. codec, logo]);
            Assert.True(mk.Code == 0, mk.Err);
            var w = File.ReadAllBytes(logo);
            w.AsSpan(BrandOutro.LogoHeadBytes, w.Length - BrandOutro.LogoHeadBytes - BrandOutro.LogoTailBytes).Fill(0xFF);
            File.WriteAllBytes(logo, w);
        }
        else
        {
            var good = Path.Combine(_dir, "logo17_good.png");
            var mk = await RunAsync(ff, ["-y", "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "color=c=0xFF6A00:s=64x64", "-frames:v", "1", good]);
            Assert.True(mk.Code == 0, mk.Err);
            var g = File.ReadAllBytes(good);
            var bad = new byte[40];
            var idat = new List<byte> { 0, 0, 0, (byte)bad.Length, (byte)'I', (byte)'D', (byte)'A', (byte)'T' };
            idat.AddRange(bad);
            idat.AddRange(new byte[4]);   // CRC(무의미)
            File.WriteAllBytes(logo, [.. g.AsSpan(0, 33).ToArray(), .. idat, .. g.AsSpan(g.Length - 12).ToArray()]);
        }
        Assert.Equal(kind == "webpl", BrandOutro.IsLogoFileValid(logo));              // text·idat·jpeg·webp·gif = 사전 차단 · webpl = 검사 통과(타임아웃이 막는다)
        project.OutroLogoPath = logo;

        var output = Path.Combine(_dir, "cl17" + kind + ".mp4");
        var timeout = TimeSpan.FromSeconds(8);
        var (res, sec) = await RenderAsync(ff, project, output, AppGpu(ff, enabled: true), PhotoStoryRenderProfile.MasterFor(project), intermediate: true, null,
                                           cacheDir: Path.Combine(_dir, "cl17cache" + kind), outroTimeout: timeout);
        Assert.True(res.Ok, res.Message);                                                                     // 부분 구제 — 본편은 살린다
        var d = res.Delivery;
        Assert.NotNull(d);
        Assert.False(d!.IsDeliverable, res.Message);
        // 29차 — 사전 검사가 잡는 손상 로고는 아웃트로 누락 + 그 원인(로고)을 함께 보고. "webpl" 은 검사를 통과해(헤더만) 타임아웃으로 빠지므로 종전대로 아웃트로 누락만.
        var logoFlagged = kind != "webpl";
        Assert.Equal(logoFlagged ? PhotoStoryDeliveryIssue.OutroMissing | PhotoStoryDeliveryIssue.OutroLogoMissing : PhotoStoryDeliveryIssue.OutroMissing, d.Issues);

        var frames = await CountFramesAsync(ff, output);
        var (distinct, uniform) = await PtsIntegrityAsync(ff, output);
        _output.WriteLine("cl17" + kind + " frames=" + frames.ToString(Inv) + " uniform=" + uniform + " render=" + sec.ToString("0.00", Inv) + "s summary=" + d.SummaryKo);
        Assert.Equal(ExpectedFrames, frames);
        Assert.Equal(frames, distinct);
        Assert.True(uniform, "cl17 PTS 간격 불균일");
        var frameNote = "🎞 프레임 " + ExpectedFrames.ToString(Inv) + "/" + ExpectedFrames.ToString(Inv) + " 균일";
        Assert.Equal(frameNote, d.FrameNoteKo);
        Assert.Equal("♻ 캐시 적중 0/8컷 · 재렌더 8/8컷(적중률 0%)", d.CacheNoteKo);
        Assert.Equal(OutroDepthNote, d.DepthNoteKo);
        var verdict = "⚠ 납품 전 확인 필요 — 브랜드 아웃트로 누락" + (logoFlagged ? " · 아웃트로 로고 누락(파일 없음 · 손상)" : "");
        Assert.Equal(verdict + " · " + d.CacheNoteKo + " · " + d.FrameNoteKo + " · " + d.DepthNoteKo, d.SummaryKo);
        Assert.EndsWith(" · " + d.SummaryKo, res.Message, StringComparison.Ordinal);
        var skip = kind != "webpl" ? "브랜드 아웃트로 생략(로고 이미지 손상 — 합성 사전 차단)" : "브랜드 아웃트로 생략(합성 시간 초과 8초)";
        foreach (var note in new[] { verdict, d.CacheNoteKo, d.FrameNoteKo, d.DepthNoteKo, skip }) Assert.Equal(1, Count(res.Message, note));
        Assert.Equal(0, Count(res.Message, "ffmpeg 합성 실패"));
        Assert.Equal(0, Count(res.Message, "🏁 브랜드 아웃트로 1.5초"));
        Assert.Equal(0, Count(res.Message, "✅ 납품 검수 통과"));
        Assert.Contains("📝 자막 번인", res.Message, StringComparison.Ordinal);
        Assert.Contains("🧠 깊이 맵 2.5D 1컷", res.Message, StringComparison.Ordinal);
        AssertKineticBurned(res.Message, output);                                                               // 18차 — 💬 모션 자막 번인 경로(손상 로고)

        Assert.False(File.Exists(output + FFmpegVideoStitchService.OutroTempSuffix));                         // 🧯 잔여물 없음
        Assert.False(File.Exists(output + ".outro1.txt"));
        Assert.False(File.Exists(output + ".outro2.txt"));
    }

    /// <summary>
    /// 🎞 20차 — GIF 로고 아웃트로 실측: 19차까지는 ffmpeg gif 디먹서가 image2 의 <c>-loop 1</c> 을 몰라("Option loop not found") 정상 GIF 도 아웃트로가 항상
    /// 실패('ffmpeg 합성 실패' → ⚠ 브랜드 아웃트로 누락)했다. 20차는 GIF 를 <c>-stream_loop -1 -t 1.5</c> 로 반복 → 정지 · 움직이는 GIF 모두
    /// 🏁 아웃트로 1회 · 납품 통과 · 프레임 569 + 36 = 605 균일 · 요약 순서(판정 → ♻ → 🎞 → 🧠) · 아웃트로 한가운데 로고가 실제로 보임(배경 네이비와 다른 화소).
    /// 로고 파일 이름을 .png 로 바꿔도(내용은 GIF) 시그니처로 판정해 같은 경로를 탄다.
    /// </summary>
    [Theory]
    [InlineData("still", ".gif")]
    [InlineData("anim", ".gif")]
    [InlineData("still", ".png")]
    public async Task RealFfmpeg_Hybrid_GifLogo_OutroAppended_Frames605(string kind, string ext)
    {
        var ff = Ffmpeg();
        if (ff is null || !File.Exists(Ffprobe(ff))) return;
        var project = await MakeOutroProjectAsync(ff, "ai20" + kind + ext.TrimStart('.') + "_");
        var gif = Path.Combine(_dir, "logo20_" + kind + ".gif");
        string[] src = kind == "anim" ? ["-f", "lavfi", "-i", "testsrc2=size=480x240:rate=10", "-t", "0.6"] : ["-f", "lavfi", "-i", "testsrc2=size=480x240", "-frames:v", "1"];
        var mk = await RunAsync(ff, ["-y", "-hide_banner", "-loglevel", "error", .. src, gif]);
        Assert.True(mk.Code == 0, mk.Err);
        var logo = Path.ChangeExtension(gif, ext);
        if (logo != gif) File.Move(gif, logo);
        Assert.True(BrandOutro.IsLogoFileValid(logo));
        Assert.True(BrandOutro.IsGifFile(logo));
        project.OutroLogoPath = logo;

        var output = Path.Combine(_dir, "gl20" + kind + ext.TrimStart('.') + ".mp4");
        var (res, sec) = await RenderAsync(ff, project, output, AppGpu(ff, enabled: true), PhotoStoryRenderProfile.MasterFor(project), intermediate: true, null,
                                           cacheDir: Path.Combine(_dir, "gl20cache" + kind + ext.TrimStart('.')));
        Assert.True(res.Ok, res.Message);
        var d = res.Delivery;
        Assert.NotNull(d);
        Assert.True(d!.IsDeliverable, res.Message);
        const int withOutro = ExpectedFrames + 36;
        var frames = await CountFramesAsync(ff, output);
        var (distinct, uniform) = await PtsIntegrityAsync(ff, output);
        _output.WriteLine("gl20" + kind + ext + " frames=" + frames.ToString(Inv) + " uniform=" + uniform + " render=" + sec.ToString("0.00", Inv) + "s summary=" + d.SummaryKo);
        Assert.Equal(withOutro, frames);
        Assert.Equal(frames, distinct);
        Assert.True(uniform, "gl20 PTS 간격 불균일(아웃트로 이음매)");
        Assert.Equal("🎞 프레임 " + withOutro.ToString(Inv) + "/" + withOutro.ToString(Inv) + " 균일", d.FrameNoteKo);
        Assert.Equal("✅ 납품 검수 통과(요청 구성 · 완성 파일 실측 일치) · " + d.CacheNoteKo + " · " + d.FrameNoteKo + " · " + d.DepthNoteKo, d.SummaryKo);
        foreach (var note in new[] { d.CacheNoteKo, d.FrameNoteKo, d.DepthNoteKo, "✅ 납품 검수 통과", "🏁 브랜드 아웃트로" }) Assert.Equal(1, Count(res.Message, note));
        Assert.EndsWith(" · " + d.SummaryKo, res.Message, StringComparison.Ordinal);
        Assert.Equal(0, Count(res.Message, "브랜드 아웃트로 생략"));
        Assert.Equal(0, Count(res.Message, "브랜드 아웃트로 누락"));
        AssertKineticBurned(res.Message, output);

        // 아웃트로 한가운데(끝에서 0.75초 · 페이드 밖) 로고 자리 화소 — 배경 네이비(0B 1A 33)와 달라야 로고가 실제로 합성된 것
        var px = await RunBytesAsync(ff, ["-hide_banner", "-loglevel", "error", "-sseof", "-0.75", "-i", output,
                                          "-vf", "crop=16:16:952:446,scale=1:1", "-frames:v", "1", "-f", "rawvideo", "-pix_fmt", "rgb24", "-"]);
        Assert.Equal(3, px.Length);
        Assert.True(Math.Abs(px[0] - 0x0B) + Math.Abs(px[1] - 0x1A) + Math.Abs(px[2] - 0x33) > 40, "로고 자리 화소 " + px[0].ToString(Inv) + "," + px[1].ToString(Inv) + "," + px[2].ToString(Inv));
        Assert.False(File.Exists(output + FFmpegVideoStitchService.OutroTempSuffix));
    }

    /// <summary>
    /// ♻ 24차 — 아웃트로 단독 클립 캐시 + 무손실 덧붙임 · 번인 결과 캐시 실측.
    /// ① 첫 렌더: 아웃트로가 stream copy 로 붙고(605프레임 · PTS 균일 · 디코드 무결) 번인/클립이 캐시에 보관된다.
    /// ② BGM 추가 + 아웃트로 문구 변경 재렌더: 컷 8/8 적중 + 번인 캐시 적중(재인코딩 생략) → 오디오 마스터 · 먹스 · 아웃트로 결합만.
    /// ③ 같은 구성 재렌더: 번인 + 아웃트로 클립 모두 캐시. ④ 손상된 번인 캐시: 무효화 후 정상 재번인. ⑤ 자막 변경: 번인 키가 달라 재번인.
    /// </summary>
    [Fact]
    public async Task RealFfmpeg_Hybrid_LosslessOutro_BurnCache_BgmAndLogoOnlyRerender_SkipsBurn()
    {
        var ff = Ffmpeg();
        if (ff is null || !File.Exists(Ffprobe(ff))) return;
        var project = await MakeOutroProjectAsync(ff, "ai24_");
        var cacheDir = Path.Combine(_dir, "cache24");
        var profile = PhotoStoryRenderProfile.MasterFor(project);
        const int withOutro = ExpectedFrames + 36;
        const string burnHit = "♻ 번인 캐시 재사용(재인코딩 생략)";
        const string lossless = "아웃트로 무손실 결합";
        var wav = Path.Combine(_dir, "bgm24.wav");
        var mkWav = await RunAsync(ff, ["-y", "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "aevalsrc='0.3*sin(2*PI*220*t)|0.3*sin(2*PI*277*t)':s=44100:d=40", "-c:a", "pcm_s16le", wav]);
        Assert.True(mkWav.Code == 0, mkWav.Err);

        async Task<(PhotoStoryResult Res, double Sec)> RenderOnce(string name, StitchBgm? bgm, int expectReused, bool expectBurnHit, bool expectClipHit, bool expectAudio)
        {
            var output = Path.Combine(_dir, name + ".mp4");
            var (res, sec) = await RenderAsync(ff, project, output, AppGpu(ff, enabled: true), profile, intermediate: true, null, bgm: bgm, cacheDir: cacheDir);
            _output.WriteLine(name + " render=" + sec.ToString("0.00", Inv) + "s msg=" + res.Message);
            Assert.True(res.Ok, res.Message);
            Assert.True(res.Delivery!.IsDeliverable, res.Message);
            Assert.Equal(expectReused, ReusedCuts(res));
            Assert.Equal(1, Count(res.Message, "🏁 브랜드 아웃트로"));
            Assert.Equal(0, Count(res.Message, "브랜드 아웃트로 누락"));
            Assert.Equal(1, Count(res.Message, lossless));
            Assert.Equal(expectClipHit, res.Message.Contains(lossless + "(클립 캐시 재사용)", StringComparison.Ordinal));
            Assert.Equal(expectBurnHit ? 1 : 0, Count(res.Message, burnHit));
            Assert.EndsWith(" · " + res.Delivery.SummaryKo, res.Message, StringComparison.Ordinal);       // 요약(판정 → ♻ → 🎞 → 🧠)은 여전히 맨 끝
            AssertKineticBurned(res.Message, output);
            Assert.Equal(withOutro, await CountFramesAsync(ff, output));
            var (distinct, uniform) = await PtsIntegrityAsync(ff, output);
            Assert.Equal(withOutro, distinct);
            Assert.True(uniform, name + " PTS 간격 불균일(무손실 이음매)");
            var spec = await FFmpegVideoStitchService.ProbeOutroJoinAsync(ff, output);
            Assert.NotNull(spec);
            Assert.Equal(expectAudio, spec!.HasAudio);
            Assert.Equal(("h264", "yuv420p", 1920, 1080, "24/1"), (spec.VideoCodec, spec.PixFmt, spec.Width, spec.Height, spec.FrameRate));
            // 이음매를 포함한 전체 디코드에 오류가 없어야 한다(코덱 설정이 다른 스트림을 복사로 이으면 여기서 깨진다)
            var dec = await RunAsync(ff, ["-v", "error", "-xerror", "-i", output, "-f", "null", "-"]);
            Assert.True(dec.Code == 0 && string.IsNullOrWhiteSpace(dec.Err), name + " 디코드 오류: " + dec.Err);
            // 아웃트로 한가운데 배경 = 네이비(0B 1A 33) 근처 — 카드가 실제로 붙었다
            var px = await RunBytesAsync(ff, ["-hide_banner", "-loglevel", "error", "-sseof", "-0.75", "-i", output, "-vf", "crop=16:16:8:8,scale=1:1", "-frames:v", "1", "-f", "rawvideo", "-pix_fmt", "rgb24", "-"]);
            Assert.Equal(3, px.Length);
            Assert.True(Math.Abs(px[0] - 0x0B) + Math.Abs(px[1] - 0x1A) + Math.Abs(px[2] - 0x33) < 24, name + " 아웃트로 배경 화소 " + px[0].ToString(Inv) + "," + px[1].ToString(Inv) + "," + px[2].ToString(Inv));
            foreach (var f in Directory.GetFiles(_dir))
                Assert.False(f.EndsWith(FFmpegVideoStitchService.OutroTempSuffix, StringComparison.Ordinal) || f.EndsWith(FFmpegVideoStitchService.OutroClipTempSuffix, StringComparison.Ordinal)
                             || f.EndsWith(FFmpegVideoStitchService.OutroListTempSuffix, StringComparison.Ordinal), f);
            return (res, sec);
        }

        // ① 첫 렌더 — 전부 새로
        var first = await RenderOnce("ll24_a", null, expectReused: 0, expectBurnHit: false, expectClipHit: false, expectAudio: false);
        var burnEntry = Assert.Single(Directory.GetFiles(cacheDir, PhotoStoryCutCache.BurnPrefix + "*" + PhotoStoryCutCache.Extension));
        Assert.Single(Directory.GetFiles(cacheDir, PhotoStoryCutCache.OutroPrefix + "*" + PhotoStoryCutCache.Extension));

        // ② BGM 추가 + 아웃트로 문구 변경 — 컷 렌더 · 번인 생략
        project.OutroSlogan = "24차 문구 변경";
        var second = await RenderOnce("ll24_b", new StitchBgm(wav), expectReused: 8, expectBurnHit: true, expectClipHit: false, expectAudio: true);
        Assert.Contains("BGM 믹싱", second.Res.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("BGM 생략", second.Res.Message, StringComparison.Ordinal);

        // ③ 같은 구성 — 번인 + 아웃트로 클립 모두 캐시
        var third = await RenderOnce("ll24_c", new StitchBgm(wav), expectReused: 8, expectBurnHit: true, expectClipHit: true, expectAudio: true);
        _output.WriteLine("24차 실측 first=" + first.Sec.ToString("0.00", Inv) + "s bgm+logo=" + second.Sec.ToString("0.00", Inv) + "s same=" + third.Sec.ToString("0.00", Inv) + "s");

        // ④ 손상된 번인 캐시 — 무효화 후 정상 재번인(결과 규격은 RenderOnce 가 그대로 검증), 다음 렌더는 다시 적중
        var bytes = File.ReadAllBytes(burnEntry);
        File.WriteAllBytes(burnEntry, bytes[..(bytes.Length / 2)]);
        await RenderOnce("ll24_d", new StitchBgm(wav), expectReused: 8, expectBurnHit: false, expectClipHit: true, expectAudio: true);
        await RenderOnce("ll24_e", new StitchBgm(wav), expectReused: 8, expectBurnHit: true, expectClipHit: true, expectAudio: true);

        // ⑤ 자막 변경 — 번인 키 불일치 → 재번인(해당 컷도 재렌더될 수 있어 컷 적중 수는 고정하지 않는다)
        var captioned = project.Cards.First(c => !string.IsNullOrWhiteSpace(c.Caption));
        captioned.Caption += " 수정";
        var output6 = Path.Combine(_dir, "ll24_f.mp4");
        var (res6, _) = await RenderAsync(ff, project, output6, AppGpu(ff, enabled: true), profile, intermediate: true, null, bgm: new StitchBgm(wav), cacheDir: cacheDir);
        Assert.True(res6.Ok, res6.Message);
        Assert.Equal(0, Count(res6.Message, burnHit));
        Assert.Equal(1, Count(res6.Message, lossless));
        Assert.Equal(withOutro, await CountFramesAsync(ff, output6));
    }

    private static async Task<byte[]> RunBytesAsync(string exe, IReadOnlyList<string> args)
    {
        var psi = new ProcessStartInfo(exe) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var err = p.StandardError.ReadToEndAsync();
        using var ms = new MemoryStream();
        await p.StandardOutput.BaseStream.CopyToAsync(ms);
        await p.WaitForExitAsync();
        await err;
        return ms.ToArray();
    }

    /// <summary>
    /// 💬 18차 — 모션 자막(기본 ON) 번인 경로 회귀 가드: '📝 자막 번인 · 💬 모션 자막' 이 붙어서 정확히 1회(SRT 폴백이면 💬 없음) ·
    /// 고정 자막 폴백 문구 없음 · 임시 ASS(<see cref="FFmpegVideoStitchService.KineticAssSuffix"/>) 잔여 없음.
    /// </summary>
    private static void AssertKineticBurned(string message, string output)
    {
        Assert.Matches(@" · 📝 자막 번인(\(⚡ 마스터 필터와 단일 패스\))? · 💬 모션 자막", message);
        Assert.Equal(1, Count(message, "💬"));
        Assert.Equal(1, Count(message, "📝 자막 번인"));
        Assert.Equal(0, Count(message, "자막 번인 생략"));
        Assert.False(File.Exists(output + FFmpegVideoStitchService.KineticAssSuffix));
    }

    /// <summary>15·16차 공용 — mp4 2컷 + 스틸 6컷 · 자막 · 깊이 맵(정상 1 · 손상 1) · 듀얼 레이어 · 브랜드 아웃트로 요청.</summary>
    private async Task<PhotoStoryProject> MakeOutroProjectAsync(string ff, string clipPrefix)
    {
        var project = await MakeProjectAsync(ff, captions: true);
        project.DualLayerParallax = true;
        project.TransitionSfx = false;   // 하네스는 효과음 클립을 넘기지 않는다(10차 확인)
        project.BrandOutro = true;
        project.OutroCompany = "포토 스토리 가드";
        project.OutroSlogan = "15차 아웃트로 실측";
        var whips = PhotoStoryComposer.WhipCutIndices(project.Cards);
        foreach (var k in new[] { 1, 5 })
        {
            var clip = Path.Combine(_dir, clipPrefix + k.ToString(Inv) + ".mp4");
            var mk = await RunAsync(ff, ["-y", "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "testsrc2=size=768x432:rate=24:duration=3",
                                         "-vf", "hue=h=" + (k * 30).ToString(Inv), "-c:v", "libx264", "-pix_fmt", "yuv420p", clip]);
            Assert.True(mk.Code == 0, mk.Err);
            project.Cards[k].ImagePath = clip;
        }
        var targets = new List<int>();
        for (var k = 0; k < project.Cards.Count && targets.Count < 2; k++)
            if (!project.Cards[k].IsVideo && Array.IndexOf(whips, k) < 0 && Array.IndexOf(whips, k - 1) < 0 && Array.IndexOf(whips, k + 1) < 0) targets.Add(k);
        Assert.Equal(2, targets.Count);
        foreach (var k in targets) project.Cards[k].MotionKey = "parallax";
        Assert.Equal(whips, PhotoStoryComposer.WhipCutIndices(project.Cards));
        var depth = Path.ChangeExtension(project.Cards[targets[0]].ImagePath, null) + ".depth.png";
        var mkd = await RunAsync(ff, ["-y", "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "color=c=black:s=640x480",
                                      "-vf", "drawbox=x=160:y=120:w=320:h=240:color=white:t=fill,format=gray", "-frames:v", "1", depth]);
        Assert.True(mkd.Code == 0, mkd.Err);
        File.WriteAllText(Path.ChangeExtension(project.Cards[targets[1]].ImagePath, null) + ".depth.png", "not a png");
        return project;
    }
}
