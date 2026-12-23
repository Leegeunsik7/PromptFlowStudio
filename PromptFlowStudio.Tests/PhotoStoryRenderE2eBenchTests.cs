using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using PromptFlowStudio.Services.Render;
using Xunit;

namespace PromptFlowStudio.Tests;

/// <summary>
/// ⏱ 포토 스토리 전체 파이프라인 실측 벤치 — opt-in(<c>PFS_FFMPEG</c> + <c>PFS_BENCH_OUT</c> + <c>PFS_BENCH_E2E</c>=프로파일 이름 목록, 예 <c>Master,Fast</c>).
/// 🎬 다이내믹 CF형 8컷 × 3초(자막 포함) 를 앱과 같은 실행 경로(<see cref="GpuEncodeRunner.Shared"/> 활성 · 5초 미만 컷 CPU / 합본·마스터 NVENC)로 렌더해
/// 프로파일별 총 시간을 교차 측정한다. 프로파일은 이름(정적 필드)으로 찾는다 — 이전 커밋 빌드에서도 같은 파일로 기준값을 잴 수 있게.
/// </summary>
[Trait("Category", "FastUnit")]
[Collection("SerialHeavyFfmpeg")]
public sealed class PhotoStoryRenderE2eBenchTests
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private readonly Xunit.Abstractions.ITestOutputHelper _output;

    public PhotoStoryRenderE2eBenchTests(Xunit.Abstractions.ITestOutputHelper output) => _output = output;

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

    private static void SetIfExists(object target, string name, bool value)
        => target.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.Instance)?.SetValue(target, value);

    [Fact]
    public async Task Bench_PhotoStoryE2E_8Cuts3s_TotalSeconds()
    {
        var ff = Environment.GetEnvironmentVariable("PFS_FFMPEG");
        var outDir = Environment.GetEnvironmentVariable("PFS_BENCH_OUT");
        var names = Environment.GetEnvironmentVariable("PFS_BENCH_E2E");
        if (string.IsNullOrWhiteSpace(ff) || !File.Exists(ff) || string.IsNullOrWhiteSpace(outDir) || string.IsNullOrWhiteSpace(names)) return;   // opt-in 벤치
        Directory.CreateDirectory(outDir);
        var runs = int.TryParse(Environment.GetEnvironmentVariable("PFS_BENCH_RUNS"), NumberStyles.Integer, Inv, out var rr) ? Math.Clamp(rr, 1, 5) : 2;

        var project = new PhotoStoryProject { Title = "bench" };
        for (var k = 0; k < 8; k++)
        {
            var photo = Path.Combine(outDir, "e2e_photo_" + k.ToString(Inv) + ".jpg");
            var mk = await RunAsync(ff, ["-y", "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "testsrc2=size=4032x3024:rate=1", "-vf", "hue=h=" + (k * 40).ToString(Inv),
                                         "-frames:v", "1", "-q:v", "2", photo]);
            Assert.True(mk.Code == 0, mk.Err);
            project.Cards.Add(new PhotoStoryCard { ImagePath = photo, Caption = "포토 스토리 벤치 컷 " + (k + 1).ToString(Inv) + " — 자막 번인 확인" });
        }
        PhotoStoryStylePresets.Apply(project, PhotoStoryStylePreset.DynamicCf);
        for (var k = 0; k < project.Cards.Count; k++) project.Cards[k].DurationSec = 3.0;

        var profiles = new List<(string Name, PhotoStoryRenderProfile Profile)>();
        foreach (var n in names.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var p = typeof(PhotoStoryRenderProfile).GetField(n, BindingFlags.Public | BindingFlags.Static)?.GetValue(null) as PhotoStoryRenderProfile;
            Assert.True(p is not null, "프로파일 없음: " + n);
            profiles.Add((n, p!));
        }

        // 앱과 같은 라우팅(MainForm EnableForApp) — 감지기에 벤치 ffmpeg 경로를 주입한 전용 인스턴스 · 길이 프로브는 앱과 같은 내부 구현
        var probe = (Func<string, string, CancellationToken, Task<double?>>)Delegate.CreateDelegate(typeof(Func<string, string, CancellationToken, Task<double?>>),
            typeof(GpuEncodeRunner).GetMethod("ProbeDurationAsync", BindingFlags.NonPublic | BindingFlags.Static)!);
        var gpu = new GpuEncodeRunner(new HardwareAccelDetector(() => ff), null, enabled: Environment.GetEnvironmentVariable("PFS_BENCH_NVENC") != "0", probe);
        var times = new Dictionary<string, List<double>>(StringComparer.Ordinal);
        var report = new StringBuilder();
        var trace = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var dumpArgs = Environment.GetEnvironmentVariable("PFS_BENCH_ARGS") == "1";
        var argDump = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var t0 = Stopwatch.StartNew();
        FfmpegRunner traced = async (exe, args, c) =>
        {
            var start = t0.Elapsed.TotalSeconds;
            var ok = await gpu.RunAsync(exe, args, c);
            var vf = "";
            for (var i = 0; i + 1 < args.Count; i++) if (args[i] is "-vf" or "-filter_complex") { vf = args[i + 1].Length > 70 ? args[i + 1][..70] : args[i + 1]; break; }
            trace.Enqueue(start.ToString("0.00", Inv) + "+" + (t0.Elapsed.TotalSeconds - start).ToString("0.00", Inv) + "s " + Path.GetFileName(args[^1]) + " | " + vf);
            if (dumpArgs) argDump.Enqueue(string.Join("\n", args));   // 재현용 원본 인자(1줄 1인자 · 명령 사이 구분선)
            return ok;
        };
        {
            foreach (var pr in profiles) times[pr.Name] = new List<double>();
            for (var r = 0; r < runs; r++)
            {
                foreach (var pr in profiles)   // 교차 실행
                {
                    // 🌀 합본기도 앱 기본과 같은 실측 프로브(해상도·길이·스트림 규격)로 — 주입 실행기 기본값(프로브 null)이면 휩 팬 하이브리드가 해상도 불명으로 빠져
                    //    '카메라 모션 생략'이 되고, 앱이 실제로 도는 휩 팬 묶음 렌더·직통 복사 시간이 측정에서 빠진다(ddd5930 벤치의 과소 측정 원인).
                    Func<BrandOutro?, FFmpegVideoStitchService>? stitcher = Environment.GetEnvironmentVariable("PFS_BENCH_APPSTITCH") == "0" ? null
                        : outro => new FFmpegVideoStitchService(() => ff, traced, static async (f, v, c) => (await MediaProbeCache.Shared.GetAsync(f, v, c))?.Probe)
                        {
                            BrandOutroProvider = () => outro,
                            DurationProber = static async (f, v, c) => (await MediaProbeCache.Shared.GetAsync(f, v, c))?.DurationSec,
                            StreamSpecProber = static async (f, v, c) => (await MediaProbeCache.Shared.GetAsync(f, v, c))?.Spec,
                        };
                    // 🔗 32차 — 앱 기본(기본 실행기)은 공동 분석(사진당 ffmpeg 1회) · PFS_BENCH_JOINT=0 = 종전 개별 분석기 2개(대조용)
                    var jointOn = Environment.GetEnvironmentVariable("PFS_BENCH_JOINT") != "0";
                    var service = new PhotoStoryService(() => ff, traced, stitcher)   // 캐시 끔 · GPU 라우팅 실행기 · 앱 기본과 같은 분석기
                    {
                        FocalAnalyzer = jointOn ? null : static (f, img, dir, c) => ImageFocalPointAnalyzer.AnalyzeFileAsync(f, img, dir, c),
                        ToneAnalyzer = jointOn ? null : static (f, media, dir, c) => SceneColorHarmonizer.AnalyzeFileAsync(f, media, dir, c),
                        JointAnalyzer = jointOn ? static (f, img, dir, c) => PhotoStoryJointAnalyzer.AnalyzeFileAsync(f, img, dir, c) : null,
                        DeliveryProber = static (f, path, c) => PhotoStoryDeliveryGate.ProbeFileAsync(f, path, c),
                    };
                    // 앱 기본(기본 실행기)과 같은 토글 — 이름으로 찾아 없으면 무시(이전 커밋 빌드에서도 같은 파일로 기준값 측정)
                    SetIfExists(service, "PrewarmClipProbes", Environment.GetEnvironmentVariable("PFS_BENCH_PREWARM") != "0");
                    SetIfExists(service, "IntermediateCutEncoding", Environment.GetEnvironmentVariable("PFS_BENCH_INTERMEDIATE") != "0");
                    var output = Path.Combine(outDir, "e2e_" + pr.Name + "_" + r.ToString(Inv) + ".mp4");
                    trace.Enqueue("== " + pr.Name + " run " + r.ToString(Inv) + " @" + t0.Elapsed.TotalSeconds.ToString("0.00", Inv));
                    var sw = Stopwatch.StartNew();
                    var res = await service.RenderWithProfileAsync(project, output, null, null, pr.Profile);
                    sw.Stop();
                    trace.Enqueue("== end @" + t0.Elapsed.TotalSeconds.ToString("0.00", Inv));
                    Assert.True(res.Ok, pr.Name + ": " + res.Message);
                    times[pr.Name].Add(sw.Elapsed.TotalSeconds);
                    if (r == 0) report.Append(pr.Name).Append(" joint=").Append(service.LastJointAnalysisRuns.ToString(Inv)).Append(" msg=").Append(res.Message).Append('\n');
                }
            }
            report.Append("encoder=").Append(gpu.ActiveEncoder);
        }

        report.Append(" gpuRuns=").Append(gpu.GpuRuns.ToString(Inv)).Append(" shortCpuRuns=").Append(gpu.ShortClipCpuRuns.ToString(Inv))
              .Append(" cpuFallbacks=").Append(gpu.CpuFallbacks.ToString(Inv)).Append('\n');
        foreach (var pr in profiles)
        {
            var t = times[pr.Name];
            t.Sort();
            report.Append("e2e_").Append(pr.Name).Append(" median=").Append(t[t.Count / 2].ToString("0.00", Inv)).Append("s runs=")
                  .Append(string.Join(",", t.ConvertAll(x => x.ToString("0.00", Inv)))).Append('\n');
        }
        _output.WriteLine(report.ToString());
        File.WriteAllText(Path.Combine(outDir, "e2e.txt"), report.ToString());
        File.WriteAllLines(Path.Combine(outDir, "e2e_trace.txt"), trace);
        if (dumpArgs) File.WriteAllText(Path.Combine(outDir, "e2e_args.txt"), string.Join("\n----\n", argDump) + "\n----\n");
    }
}
