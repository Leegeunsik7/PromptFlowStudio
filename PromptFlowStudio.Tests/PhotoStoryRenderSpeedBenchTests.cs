using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using PromptFlowStudio.Services.Engines;
using PromptFlowStudio.Services.Render;
using PromptFlowStudio.Services.Storyboard;
using Xunit;

namespace PromptFlowStudio.Tests;

/// <summary>
/// ⏱ 포토 스토리 컷 렌더 속도 실측 벤치 — opt-in(<c>PFS_FFMPEG</c> + <c>PFS_BENCH_OUT</c> 폴더 지정 시에만 실행, 없으면 즉시 통과).
/// 🎬 다이내믹 CF형 룩(2.5D · 블룸 · 대기 · 그레인 · 라이트 릭) 3초 패럴랙스 컷을 변형별로 교차 실행(같은 부하 조건)해 중앙값을 기록한다.
/// 결과·인자는 <c>PFS_BENCH_OUT</c> 에 <c>bench.json</c> 으로 남긴다.
/// </summary>
[Trait("Category", "FastUnit")]
[Collection("SerialHeavyFfmpeg")]
public sealed class PhotoStoryRenderSpeedBenchTests
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private readonly Xunit.Abstractions.ITestOutputHelper _output;

    public PhotoStoryRenderSpeedBenchTests(Xunit.Abstractions.ITestOutputHelper output) => _output = output;

    private static string? Ffmpeg()
        => Environment.GetEnvironmentVariable("PFS_FFMPEG") is { Length: > 0 } env && File.Exists(env) ? env : null;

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

    private static PhotoStoryLook DynamicCfLook()
    {
        var project = new PhotoStoryProject();
        PhotoStoryStylePresets.Apply(project, PhotoStoryStylePreset.DynamicCf);
        return PhotoStoryLook.From(project);
    }

    [Fact]
    public async Task Bench_PhotoStoryCut_1080p3s_RenderSeconds()
    {
        var ff = Ffmpeg();
        var outDir = Environment.GetEnvironmentVariable("PFS_BENCH_OUT");
        if (ff is null || string.IsNullOrWhiteSpace(outDir)) return;   // opt-in 벤치
        Directory.CreateDirectory(outDir);
        var runs = int.TryParse(Environment.GetEnvironmentVariable("PFS_BENCH_RUNS"), NumberStyles.Integer, Inv, out var rr) ? Math.Clamp(rr, 1, 9) : 3;

        // 유채색 12MP 사진(무채색 테스트 사진은 색 손실을 숨긴다)
        var photo = Path.Combine(outDir, "bench_photo.jpg");
        var mk = await RunAsync(ff, ["-y", "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "testsrc2=size=4032x3024:rate=1", "-frames:v", "1", "-q:v", "2", photo]);
        Assert.True(mk.Code == 0, mk.Err);

        var look = DynamicCfLook();
        var key = Environment.GetEnvironmentVariable("PFS_BENCH_KEY") is { Length: > 0 } envKey ? envKey : CinematicMotionPresets.Parallax.Key;
        var variants = new List<(string Name, string[] Args)>();
        foreach (var (name, profile) in BenchProfiles())
        {
            var (w, h) = profile.Size(vertical: false);
            var clip = Path.Combine(outDir, "cut_" + name + ".mp4");
            var args = PhotoStoryComposer.BuildStillClipArgs(photo, key, 3.0, w, h, cinematicGrade: true, clip, profile, fill: false, SubjectFocalPoint.Center, toneFilter: null, look);
            Assert.NotNull(args);
            variants.Add((name, args!));
        }

        // 패치 전 기준 그래프(이전 실행의 bench.json · 첫 항목) — 같은 실행 안에서 교차 측정해 부하 차이를 상쇄
        if (Environment.GetEnvironmentVariable("PFS_BENCH_BASELINE") is { Length: > 0 } basePath && File.Exists(basePath))
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(basePath));
            var arr = doc.RootElement[0].GetProperty("Args");
            var a = new string[arr.GetArrayLength()];
            for (var i = 0; i < a.Length; i++) a[i] = arr[i].GetString()!;
            a[^1] = Path.Combine(outDir, "cut_before1080.mp4");
            variants.Insert(0, ("before_master1080", a));
        }

        var times = new Dictionary<string, List<double>>(StringComparer.Ordinal);
        foreach (var v in variants) times[v.Name] = new List<double>();
        for (var r = 0; r < runs; r++)
        {
            foreach (var v in variants)   // 교차 실행 — 같은 시점의 부하 조건을 공유
            {
                var sw = Stopwatch.StartNew();
                var res = await RunAsync(ff, v.Args);
                sw.Stop();
                Assert.True(res.Code == 0, v.Name + ": " + res.Err);
                times[v.Name].Add(sw.Elapsed.TotalSeconds);
            }
        }

        // 🧵 병렬 처리량 — 같은 컷 8개를 동시 실행 상한 L 로 렌더한 총 시간(벽시계)
        if (Environment.GetEnvironmentVariable("PFS_BENCH_PARALLEL") is { Length: > 0 } par)
        {
            foreach (var prof in new[] { "master1080", "fast720" })
            {
                var baseArgs = variants.Find(x => x.Name == prof).Args;
                foreach (var part in par.Split(','))
                {
                    var limit = int.Parse(part, Inv);
                    using var gate = new System.Threading.SemaphoreSlim(limit, limit);
                    var sw = Stopwatch.StartNew();
                    var tasks = new Task[8];
                    for (var k = 0; k < tasks.Length; k++)
                    {
                        var a = (string[])baseArgs.Clone();
                        a[^1] = Path.Combine(outDir, "par_" + prof + "_" + k.ToString(Inv) + ".mp4");
                        tasks[k] = Task.Run(async () =>
                        {
                            await gate.WaitAsync();
                            try { var res = await RunAsync(ff, a); Assert.True(res.Code == 0, res.Err); }
                            finally { gate.Release(); }
                        });
                    }
                    await Task.WhenAll(tasks);
                    sw.Stop();
                    var name = "par8_" + prof + "_L" + limit.ToString(Inv);
                    times[name] = new List<double> { sw.Elapsed.TotalSeconds };
                    variants.Add((name, Array.Empty<string>()));
                }
            }
        }

        var report = new StringBuilder();
        var json = new List<object>();
        foreach (var v in variants)
        {
            var t = times[v.Name];
            t.Sort();
            var median = t[t.Count / 2];
            report.Append(v.Name).Append(" median=").Append(median.ToString("0.00", Inv)).Append("s runs=").Append(string.Join(",", t.ConvertAll(x => x.ToString("0.00", Inv)))).Append('\n');
            json.Add(new { v.Name, MedianSec = median, Runs = t, v.Args });
        }
        _output.WriteLine(report.ToString());
        File.WriteAllText(Path.Combine(outDir, "bench.json"), JsonSerializer.Serialize(json, new JsonSerializerOptions { WriteIndented = true }));
    }

    private static IEnumerable<(string Name, PhotoStoryRenderProfile Profile)> BenchProfiles()
    {
        yield return ("master1080", PhotoStoryRenderProfile.Master);
        yield return ("fast720", PhotoStoryRenderProfile.Fast);
        yield return ("preview480", PhotoStoryRenderProfile.Preview);
    }
}
