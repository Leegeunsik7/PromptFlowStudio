using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using PromptFlowStudio.Services.Engines;
using PromptFlowStudio.Services.ProcessBridge;
using PromptFlowStudio.Services.Render;
using PromptFlowStudio.Services.Storyboard;
using Xunit;

namespace PromptFlowStudio.Tests;

/// <summary>
/// 📸 포토 스토리 38차 — 깊이 모델 러너의 시간 상한과 실행 게이트 대기: ① 앱의 장중 게이트는 ffmpeg 계열만 잡는다(러너 = python 은 통과)
/// ② 게이트를 거치는 실행기는 슬롯을 얻은 시점에 상한을 다시 센다(대기가 러너 몫을 깎지 않는다) ③ 게이트를 모르는 주입 실행기 · 상한보다 긴 대기는 종전 그대로 끊긴다.
/// 가짜 실행기만 — 초 단위 벽시계 예산이라 직렬 컬렉션에서 돈다.
/// </summary>
[Trait("Category", "FastUnit")]
[Collection("SerialWallClock")]
public sealed class PhotoStoryThirtyEighthPassTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pfs_photostory_38th_" + Guid.NewGuid().ToString("N"));

    public PhotoStoryThirtyEighthPassTests() => Directory.CreateDirectory(_dir);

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

    /// <summary>상한 = <paramref name="budgetSec"/> 초가 되도록 사진 수만큼 뺀 설정(상한 = TimeoutSec + 20 × 사진 수).</summary>
    private LocalDepthModelOptions Options(int budgetSec, int photos, bool overlap)
        => new LocalDepthModelOptions(Text("venv/python.exe", "py"), Text("depth_anything_v2.py", "# runner"), Text("model.onnx", "onnx-v1"))
        {
            TimeoutSec = budgetSec - photos * LocalDepthModelOptions.PerImageTimeoutSec,
            OverlapInputPrep = overlap,
        };

    private static readonly FfmpegRunner OkPrep = static (_, args, _) => { File.WriteAllBytes(args[^1], PhotoStoryThirtyFifthPassTests.TinyPng()); return Task.FromResult(true); };

    /// <summary>매니페스트의 출력 칸마다 작은 PNG 를 쓴다(러너가 일을 마친 모양).</summary>
    private static async Task WriteOutputsAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        var a = args.ToArray();
        foreach (var line in await File.ReadAllLinesAsync(a[Array.IndexOf(a, "--manifest") + 1], ct))
            File.WriteAllBytes(line.Split('\t')[1], PhotoStoryThirtyFifthPassTests.TinyPng(7));
    }

    [Fact]
    public void AppGate_HoldsOnlyFfmpeg_SoThePythonRunnerNeverWaitsForTheEncoderSlot()
    {
        Assert.True(TradingSafetyGuardService.IsEncoderExecutable(@"C:\tools\ffmpeg\bin\ffmpeg.exe"));
        Assert.False(TradingSafetyGuardService.IsEncoderExecutable(@"D:\Project\PromptFlowStudioTools\depth-anything\venv\Scripts\python.exe"));
        Assert.False(TradingSafetyGuardService.IsEncoderExecutable("python"));
        // 입력 PNG 준비는 1프레임 출력 = 경량 프로브(중량 슬롯을 기다리지 않는다)
        Assert.Equal(ProcessCategory.LightweightProbe, ProcessRunner.Classify("ffmpeg.exe", LocalDepthModelGenerator.BuildInputArgs("a.jpg", "a.png")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GateWait_DoesNotEatTheRunnerLimit_WhenTheRunnerReportsGateEntry(bool overlap)
    {
        var photos = new[] { Text("w/a.jpg", "photo-a") };
        var cache = Path.Combine(_dir, "w-depth-" + (overlap ? "o" : "s"));
        var entered = 0;
        // 상한 3초 · 게이트 대기 2초 + 러너 2초 = 4초. 한 번만 세면 3초에서 끊긴다 — 슬롯을 얻은 시점에 다시 세면 러너가 3초를 온전히 받는다
        DepthModelGatedRunner gated = async (_, args, onGateEntered, ct) =>
        {
            await Task.Delay(2000, ct);
            Interlocked.Increment(ref entered);
            onGateEntered();
            await Task.Delay(2000, ct);
            await WriteOutputsAsync(args, ct);
            return true;
        };
        var sw = Stopwatch.StartNew();
        var batch = await LocalDepthModelGenerator.GenerateAllAsync("ffmpeg", Options(3, photos.Length, overlap), photos, cache, null, OkPrep, default, gated);
        Assert.Equal((1, 0, 0, ""), (batch.Generated, batch.Existing, batch.Failed, batch.NoteKo));
        Assert.Equal(1, entered);
        Assert.True(sw.Elapsed.TotalSeconds >= 3.5, "대기 2초 + 러너 2초를 다 돌지 않았습니다: " + sw.Elapsed.TotalSeconds.ToString("0.00", CultureInfo.InvariantCulture));
        Assert.NotNull(DepthSidecarStore.FindCachedModel(cache, photos[0]));
    }

    [Fact]
    public async Task Limit_StillCutsARunnerThatNeverReportsEntry_AndAGateWaitLongerThanTheLimit()
    {
        var photos = new[] { Text("x/a.jpg", "photo-a") };
        var cache = Path.Combine(_dir, "x-depth");

        // 게이트를 모르는 주입 실행기 = 종전 그대로 한 번만 센다(같은 4초 작업이 3초에서 끊긴다)
        var plain = await LocalDepthModelGenerator.GenerateAllAsync("ffmpeg", Options(3, 1, overlap: true), photos, cache,
            async (_, args, ct) => { await Task.Delay(4000, ct); await WriteOutputsAsync(args, ct); return true; }, OkPrep);
        Assert.Equal((0, 1, "깊이 모델 시간 초과"), (plain.Generated, plain.Failed, plain.NoteKo));

        // 슬롯을 끝내 못 얻는 대기 = 상한 1회분(1초)에서 끊긴다 — 진입 보고가 없으니 다시 세지 않는다
        var entered = 0;
        var sw = Stopwatch.StartNew();
        var stuck = await LocalDepthModelGenerator.GenerateAllAsync("ffmpeg", Options(1, 1, overlap: true), photos, cache, null, OkPrep, default,
            async (_, _, onGateEntered, ct) => { await Task.Delay(Timeout.Infinite, ct); Interlocked.Increment(ref entered); onGateEntered(); return true; });
        Assert.Equal((0, 1, "깊이 모델 시간 초과"), (stuck.Generated, stuck.Failed, stuck.NoteKo));
        Assert.Equal(0, entered);
        Assert.True(sw.Elapsed.TotalSeconds < 30, "멈춘 게이트 대기가 끊기지 않았습니다");
        Assert.False(Directory.Exists(cache) && Directory.GetFiles(cache).Length > 0);
    }

    [Fact]
    public async Task GateEntryReport_AfterTheLimitAlreadyFired_DoesNotReviveTheRun_OrThrow()
    {
        var photos = new[] { Text("y/a.jpg", "photo-a") };
        var cache = Path.Combine(_dir, "y-depth");
        Action? late = null;
        // 상한 1초가 지난 뒤에야 진입을 보고한다(취소를 무시하는 게이트 모양) → 이미 끊긴 상한은 되살아나지 않는다
        var batch = await LocalDepthModelGenerator.GenerateAllAsync("ffmpeg", Options(1, 1, overlap: false), photos, cache, null, OkPrep, default,
            async (_, _, onGateEntered, ct) =>
            {
                late = onGateEntered;
                await Task.Delay(1500, CancellationToken.None);
                onGateEntered();
                ct.ThrowIfCancellationRequested();
                return true;
            });
        Assert.Equal((0, 1, "깊이 모델 시간 초과"), (batch.Generated, batch.Failed, batch.NoteKo));
        Assert.NotNull(late);
        late!();   // 생성기가 정리된 뒤의 늦은 보고 = 예외 없음
    }
}

/// <summary>
/// 📸 38차 실 ffmpeg · 실 깊이 모델 측정(opt-in) — 실제 사진 폴더로 깊이 모델 일괄 생성을 세 조건에서 돌려 러너가 실행 게이트를 기다린 시간과 상한 대비 비율을 적는다:
/// 게이트 없음 · 앱 게이트(장중 제한 중 + 중량 슬롯을 다른 ffmpeg 인코딩이 점유) · 실행 파일을 가리지 않는 게이트(슬롯 점유).
/// <c>PFS_PASS38_OUT</c>(작업 폴더) · <c>PFS_PASS38_PHOTOS</c>(사진 폴더) · 선택 <c>PFS_PASS38_HOLD_SEC</c>(슬롯 점유 초 · 기본 6) + <c>PFS_FFMPEG</c> · <c>PFS_DEPTH_*</c>. 결과 = <c>{OUT}/gate.txt</c>.
/// </summary>
[Collection("SerialHeavyFfmpeg")]
public sealed class PhotoStoryThirtyEighthPassRealFfmpegTests
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private readonly Xunit.Abstractions.ITestOutputHelper _output;

    public PhotoStoryThirtyEighthPassRealFfmpegTests(Xunit.Abstractions.ITestOutputHelper output) => _output = output;

    [Fact]
    public async Task Measure_RunnerGateWait_AgainstTheRunnerLimit()
    {
        var ff = Environment.GetEnvironmentVariable("PFS_FFMPEG");
        var folder = Environment.GetEnvironmentVariable("PFS_PASS38_PHOTOS");
        var outDir = Environment.GetEnvironmentVariable("PFS_PASS38_OUT");
        if (string.IsNullOrWhiteSpace(ff) || !File.Exists(ff) || string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder) || string.IsNullOrWhiteSpace(outDir)) return;   // opt-in
        var options = LocalDepthModelOptions.FromEnvironment(out var why);
        Assert.True(options is not null, "깊이 모델 미설정: " + why);
        var hold = double.TryParse(Environment.GetEnvironmentVariable("PFS_PASS38_HOLD_SEC"), NumberStyles.Float, Inv, out var h) ? Math.Clamp(h, 1, 120) : 6.0;
        var photos = Directory.GetFiles(folder)
            .Where(static f => f.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
            .OrderBy(static f => f, StringComparer.OrdinalIgnoreCase).ToArray();
        Assert.NotEmpty(photos);
        Directory.CreateDirectory(outDir);
        var budget = options!.TimeoutSec + (double)LocalDepthModelOptions.PerImageTimeoutSec * photos.Length;
        var report = new StringBuilder();
        report.Append("photos=").Append(photos.Length.ToString(Inv)).Append(" limit=").Append(budget.ToString("0", Inv)).Append("s hold=").Append(hold.ToString("0.0", Inv)).Append("s\n");
        var serial = 0;

        async Task CaseAsync(string name)
        {
            var cache = Path.Combine(outDir, "g" + (serial++).ToString("00", Inv) + "_" + name);
            var sw = Stopwatch.StartNew();
            var batch = await LocalDepthModelGenerator.GenerateAllAsync(ff, options, photos, cache);
            sw.Stop();
            var wait = LocalDepthModelGenerator.LastRunnerGateWaitSec;
            report.Append(name).Append(" total=").Append(sw.Elapsed.TotalSeconds.ToString("0.00", Inv)).Append("s gateWait=").Append(wait.ToString("0.00", Inv))
                  .Append("s (").Append((wait / budget * 100).ToString("0.00", Inv)).Append("% of limit) generated=").Append(batch.Generated.ToString(Inv))
                  .Append(" failed=").Append(batch.Failed.ToString(Inv)).Append(batch.NoteKo.Length > 0 ? " note=" + batch.NoteKo : "")
                  .Append(" | ").Append(LocalDepthModelGenerator.LastRunnerTiming).Append('\n');
            Assert.Equal(photos.Length, batch.Generated);
            try { Directory.Delete(cache, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        var savedGate = ProcessRunner.EncoderGate;
        try
        {
            await CaseAsync("warmup");
            await CaseAsync("no_gate");

            // 앱 게이트 — 장중(수요일 10:00 KST) 제한 중 · 중량 슬롯을 다른 ffmpeg 인코딩이 hold 초 동안 점유
            using (var guard = new TradingSafetyGuardService(static () => true, static () => new DateTimeOffset(2026, 12, 23, 10, 0, 0, TimeSpan.FromHours(9))))
            {
                guard.Attach();
                Assert.True(guard.IsThrottling);
                var holding = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var holder = Task.Run(() => ProcessRunner.RunGatedAsync("ffmpeg.exe", async c =>
                {
                    holding.TrySetResult();
                    await Task.Delay(TimeSpan.FromSeconds(hold), c);
                    return new ProcessResult(true, 0, "", "");
                }));
                await holding.Task;
                await CaseAsync("app_gate_slot_held");
                await holder;
            }

            // 실행 파일을 가리지 않는 게이트 — 어떤 중량 실행이든 hold 초 뒤에야 슬롯을 얻는다
            ProcessRunner.EncoderGate = async (_, body, c) => { await Task.Delay(TimeSpan.FromSeconds(hold), c); return await body(c); };
            await CaseAsync("generic_gate_slot_held");
        }
        finally
        {
            ProcessRunner.EncoderGate = savedGate;
            File.WriteAllText(Path.Combine(outDir, "gate.txt"), report.ToString());
            _output.WriteLine(report.ToString());
        }
    }
}
