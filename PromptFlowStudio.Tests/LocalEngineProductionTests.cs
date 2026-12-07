using Microsoft.Extensions.Configuration;
using PromptFlowStudio.Services.Batch;
using PromptFlowStudio.Services.Engines;
using PromptFlowStudio.Services.Render;
using PromptFlowStudio.Services.Wan;

namespace PromptFlowStudio.Tests;

/// <summary>
/// 🚀 로컬 엔진 프로덕션 마감 — ComfyUI 자동 기동 워치독 · 단건 재렌더 VRAM 즉시 해제 · ffprobe 자막/BGM 싱크 ·
/// UI 토글(engines.json) · Auto-QC 결선 · ⚡ 3초 사전 진단.
/// </summary>
[Trait("Category", "FastUnit")]
[Collection("SerialWallClock")]   // 벽시계 예산 단언 2건(워치독 타임아웃 · 진단 3초) — 병렬 풀 경합 차단
public sealed class LocalEngineProductionTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pfs_localprod_" + Guid.NewGuid().ToString("N"));

    public LocalEngineProductionTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private string Bat()
    {
        var p = Path.Combine(_dir, "run_nvidia_gpu.bat");
        File.WriteAllText(p, "@echo off");
        return p;
    }

    // ── 1. ComfyUI 자동 기동 워치독 ──

    [Fact]
    public async Task Watchdog_AlreadyRunning_DoesNotLaunch()
    {
        var launched = 0;
        var wd = new ComfyUiLaunchWatchdog(_ => Task.FromResult(true), _ => { launched++; return true; }, TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(10));
        Assert.Equal(ComfyLaunchOutcome.AlreadyRunning, await wd.EnsureRunningAsync(Bat(), CancellationToken.None));
        Assert.Equal(0, launched);
        Assert.Equal(0, wd.LaunchCount);
    }

    [Fact]
    public async Task Watchdog_Down_LaunchesScript_ThenPollsUntilUp()
    {
        var up = false; var polls = 0; string? launchedPath = null;
        var wd = new ComfyUiLaunchWatchdog(_ => { if (launchedPath is not null && ++polls >= 3) up = true; return Task.FromResult(up); },
            p => { launchedPath = p; return true; }, TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(10));
        var bat = Bat();
        Assert.Equal(ComfyLaunchOutcome.Launched, await wd.EnsureRunningAsync(bat, CancellationToken.None));
        Assert.Equal(bat, launchedPath);
        Assert.Equal(1, wd.LaunchCount);
        Assert.Equal(ComfyUiLaunchWatchdog.DefaultWait, new ComfyUiLaunchWatchdog().MaxWait);   // 기본 90초
        Assert.True(ComfyUiLaunchWatchdog.DefaultWait >= TimeSpan.FromMilliseconds(90_000));
    }

    [Fact]
    public async Task Watchdog_NoScript_LaunchFailure_AndTimeout_AreReportedNotThrown()
    {
        var down = new Func<CancellationToken, Task<bool>>(_ => Task.FromResult(false));
        Assert.Equal(ComfyLaunchOutcome.NoScript, await new ComfyUiLaunchWatchdog(down, _ => true, TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(10)).EnsureRunningAsync(null, CancellationToken.None));
        Assert.Equal(ComfyLaunchOutcome.NoScript, await new ComfyUiLaunchWatchdog(down, _ => true, TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(10)).EnsureRunningAsync(Path.Combine(_dir, "none.bat"), CancellationToken.None));
        Assert.Equal(ComfyLaunchOutcome.LaunchFailed, await new ComfyUiLaunchWatchdog(down, _ => throw new InvalidOperationException("x"), TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(10)).EnsureRunningAsync(Bat(), CancellationToken.None));
        var sw = System.Diagnostics.Stopwatch.StartNew();
        Assert.Equal(ComfyLaunchOutcome.Timeout, await new ComfyUiLaunchWatchdog(down, _ => true, TimeSpan.FromMilliseconds(250), TimeSpan.FromMilliseconds(20)).EnsureRunningAsync(Bat(), CancellationToken.None));
        Assert.InRange(sw.Elapsed.TotalMilliseconds, 200, 5000);
        using var cts = new CancellationTokenSource(50);
        Assert.Equal(ComfyLaunchOutcome.Canceled, await new ComfyUiLaunchWatchdog(down, _ => true, TimeSpan.FromSeconds(10), TimeSpan.FromMilliseconds(20)).EnsureRunningAsync(Bat(), cts.Token));
    }

    [Fact]
    public async Task Watchdog_ConcurrentCuts_LaunchOnce()
    {
        var launched = 0; var up = false;
        var wd = new ComfyUiLaunchWatchdog(_ => Task.FromResult(Volatile.Read(ref up)),
            path => { Interlocked.Increment(ref launched); _ = Task.Delay(60).ContinueWith(t => Volatile.Write(ref up, true), TaskScheduler.Default); return true; },
            TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(10));
        var bat = Bat();
        var r = await Task.WhenAll(wd.EnsureRunningAsync(bat, CancellationToken.None), wd.EnsureRunningAsync(bat, CancellationToken.None), wd.EnsureRunningAsync(bat, CancellationToken.None));
        Assert.Equal(1, launched);
        Assert.Contains(ComfyLaunchOutcome.Launched, r);
    }

    [Fact]
    public void LocalRenderTimeout_CoversAutoQcRerender()
    {
        Assert.True(ComfyUiVideoEngine.LocalRenderTimeout.TotalSeconds >= ComfyUiVideoEngine.MinLocalRenderTimeoutSeconds);
        Assert.True(ComfyUiVideoEngine.MinLocalRenderTimeoutSeconds >= 1500);   // Auto-QC 재렌더 2회×5분 + 콜드 로드
    }

    [Fact]
    public void ComfyBacked_AndQcTemplate_WiredOnlyForWanWrapper()
    {
        var wan = new[] { @"D:\Project\PromptFlowStudioTools\comfy_wan_cli.py", "--prompt", "{prompt}" };
        Assert.True(ComfyUiVideoEngine.IsComfyBacked(wan, "python.exe"));
        Assert.False(ComfyUiVideoEngine.IsComfyBacked(new[] { "--prompt", "{prompt}" }, @"C:\cog\cogvideox.exe"));

        var on = ComfyUiVideoEngine.BuildQcTemplate(wan, "python.exe", qcOn: true);
        Assert.Equal(new[] { "--qc", "on" }, on.Skip(on.Count - 2));
        var off = ComfyUiVideoEngine.BuildQcTemplate(wan, "python.exe", qcOn: false);
        Assert.Equal("off", off[^1]);
        var other = new[] { "--prompt", "{prompt}" };
        Assert.Same(other, ComfyUiVideoEngine.BuildQcTemplate(other, @"C:\cog\cog.exe", true));          // 타 CLI 원본 유지
        var explicitQc = new[] { "comfy_wan_cli.py", "--qc", "off" };
        Assert.Same(explicitQc, ComfyUiVideoEngine.BuildQcTemplate(explicitQc, "python.exe", true));     // 사용자 지정 우선
    }

    // ── 2. 단건 재렌더 VRAM 즉시 해제 ──

    [Fact]
    public void VramRelease_FinalCut_OrSingleCutRerender()
    {
        var meta3 = new Dictionary<string, string> { [MultiDurationPlanner.MetaShots] = "3" };
        Assert.False(VideoEngineRenderExecutionEngine.ShouldReleaseVramAfter(new BatchRenderJob { CutIndex = 1, Metadata = meta3 }));
        Assert.True(VideoEngineRenderExecutionEngine.ShouldReleaseVramAfter(new BatchRenderJob { CutIndex = 3, Metadata = meta3 }));
        Assert.True(VideoEngineRenderExecutionEngine.ShouldReleaseVramAfter(new BatchRenderJob { CutIndex = 1, Metadata = meta3, UserRetryCount = 1 }));   // '이 컷만 재생성'
        var regen = new Dictionary<string, string>(meta3) { [MultiCutContinuity.MetaRegenCount] = "1" };
        Assert.True(VideoEngineRenderExecutionEngine.IsSingleCutRerender(new BatchRenderJob { CutIndex = 2, Metadata = regen }));
        Assert.False(VideoEngineRenderExecutionEngine.IsSingleCutRerender(new BatchRenderJob { CutIndex = 2, Metadata = meta3 }));
    }

    // ── 2b. ffprobe 실측 길이 → 자막 · BGM 싱크 ──

    [Fact]
    public void ApplyMeasuredDurations_ReplacesOnlyValidDifferingValues()
    {
        var cuts = new[] { new StitchCut("a", 5, "가"), new StitchCut("b", 5, "나"), new StitchCut("c", 5, "다") };
        var (fixedCuts, n) = FFmpegVideoStitchService.ApplyMeasuredDurations(cuts, new double?[] { 4.958, null, 5.0 });
        Assert.Equal(1, n);
        Assert.Equal(4.958, fixedCuts[0].DurationSec, 3);
        Assert.Equal(5, fixedCuts[1].DurationSec);
        var (same, zero) = FFmpegVideoStitchService.ApplyMeasuredDurations(cuts, new double?[] { double.NaN, -1, 0 });
        Assert.Equal(0, zero);
        Assert.Same(cuts, same);
    }

    [Fact]
    public async Task StitchCuts_ProbedDurations_AlignSrtAndBgmFadeToRealClipEnds()
    {
        var a = Path.Combine(_dir, "c1.mp4"); var b = Path.Combine(_dir, "c2.mp4");
        File.WriteAllText(a, "v1"); File.WriteAllText(b, "v2");
        var cuts = new[] { new StitchCut(a, 5, "첫 컷"), new StitchCut(b, 5, "둘째 컷") };
        var bgm = Path.Combine(_dir, "bgm.mp3");
        File.WriteAllText(bgm, "mp3");
        var calls = new List<string[]>();
        var measured = new Dictionary<string, double> { [a] = 4.5, [b] = 5.25 };
        var svc = new FFmpegVideoStitchService(() => "ffmpeg", (_, args, _) =>
        {
            var arr = args.ToArray();
            calls.Add(arr);
            File.WriteAllText(arr[^1], "out");
            return Task.FromResult(true);
        }, (_, _, _) => Task.FromResult<StitchProbe?>(new StitchProbe(1280, 720, HasAudio: false, Fps: 24)))
        {
            SubtitleFontResolver = () => @"C:\Windows\Fonts\malgun.ttf",
            DurationProber = (_, path, _) => Task.FromResult<double?>(measured[path]),
        };

        var r = await svc.StitchCutsAsync(cuts, Path.Combine(_dir, "deck_full.mp4"), null, null, new StitchBgm(bgm, 40), burnSubtitles: true);

        Assert.True(r.Ok, r.Message);
        Assert.Contains("ffprobe 싱크 보정 2컷", r.Message);
        var srt = File.ReadAllText(r.SubtitlePath!);
        Assert.Contains("00:00:00,000 --> 00:00:04,500\r\n첫 컷", srt);
        Assert.Contains("00:00:04,500 --> 00:00:09,750\r\n둘째 컷", srt);
        var mix = calls.First(c => c.Contains("-stream_loop"));
        var graph = mix[Array.IndexOf(mix, "-filter_complex") + 1];
        Assert.Contains("atrim=0:9.75", graph);
        Assert.Contains("afade=t=out:st=8.25:d=1.5", graph);   // 실제 끝 9.75s 기준 마지막 1.5초 페이드 아웃
    }

    // ── 3. UI 토글 영속 · 자동 탐색 · 합성 서비스 라이브 반영 ──

    [Fact]
    public void LocalRenderToggles_DefaultOn_PersistToEnginesJson_AndRestore()
    {
        var cfg = new EngineConfigService(new ConfigurationBuilder().Build());
        var before = (cfg.WatermarkCropEnabled, cfg.CinematicMasteringEnabled, cfg.AutoQcRerenderEnabled, cfg.ComfyAutoLaunchEnabled, cfg.ComfyUiLaunchScriptPathSetting);
        try
        {
            Assert.True(cfg.SetLocalRenderToggle(EngineConfigService.ToggleAutoQcRerender, false));
            Assert.True(cfg.SetLocalRenderToggle(EngineConfigService.ToggleWatermarkCrop, false));
            Assert.False(cfg.SetLocalRenderToggle("Nope", true));
            var bat = Bat();
            cfg.SetComfyUiLaunchScriptPath("\"" + bat + "\"");
            var fresh = new EngineConfigService(new ConfigurationBuilder().Build());
            Assert.False(fresh.AutoQcRerenderEnabled);
            Assert.False(fresh.WatermarkCropEnabled);
            Assert.Equal(bat, fresh.ComfyUiLaunchScriptPathSetting);
            Assert.Equal(bat, fresh.ComfyUiLaunchScriptPath);                       // 사용자 지정(존재) 우선
        }
        finally
        {
            cfg.SetLocalRenderToggle(EngineConfigService.ToggleWatermarkCrop, before.Item1);
            cfg.SetLocalRenderToggle(EngineConfigService.ToggleCinematicMastering, before.Item2);
            cfg.SetLocalRenderToggle(EngineConfigService.ToggleAutoQcRerender, before.Item3);
            cfg.SetLocalRenderToggle(EngineConfigService.ToggleComfyAutoLaunch, before.Item4);
            cfg.SetComfyUiLaunchScriptPath(before.Item5);
        }
    }

    [Fact]
    public void LowVramTurboToggle_PersistsToEnginesJson_AndRestores()
    {
        // engines.json 을 쓰는 토글 테스트는 이 클래스(직렬)에 모아 둔다 — 다른 클래스와 파일 경합 방지
        var cfg = new EngineConfigService(new ConfigurationBuilder().Build());
        var before = cfg.LowVramTurboEnabled;
        try
        {
            Assert.True(cfg.SetLocalRenderToggle(EngineConfigService.ToggleLowVramTurbo, true));
            Assert.True(cfg.LowVramTurboEnabled);
            Assert.True(new EngineConfigService(new ConfigurationBuilder().Build()).LowVramTurboEnabled);
            Assert.True(cfg.SetLocalRenderToggle(EngineConfigService.ToggleLowVramTurbo, false));
            Assert.False(new EngineConfigService(new ConfigurationBuilder().Build()).LowVramTurboEnabled);
        }
        finally { cfg.SetLocalRenderToggle(EngineConfigService.ToggleLowVramTurbo, before); }
    }

    [Fact]
    public void AutoDetectLaunchScript_FirstExistingCandidate_ExceptionsIsolated()
    {
        Assert.Null(EngineConfigService.AutoDetectComfyLaunchScript(_ => false));
        var target = @"D:\ComfyUI\run_nvidia_gpu.bat";
        Assert.Contains(target, EngineConfigService.ComfyLaunchScriptCandidates);
        Assert.Equal(target, EngineConfigService.AutoDetectComfyLaunchScript(p => p == target));
        Assert.Equal(target, EngineConfigService.AutoDetectComfyLaunchScript(p => p == target ? true : throw new UnauthorizedAccessException()));
    }

    [Fact]
    public void StoryboardStitch_LiveToggles_OverrideAtCallTime()
    {
        var wm = true; var ms = true;
        var svc = new StoryboardStitchService { WatermarkCrop = true, Upscale1080 = true, CinematicGrading = true, WatermarkCropLive = () => wm, MasteringLive = () => ms };
        Assert.True(svc.WatermarkCrop && svc.Upscale1080 && svc.CinematicGrading);
        wm = false; ms = false;
        Assert.False(svc.WatermarkCrop);
        Assert.False(svc.Upscale1080);
        Assert.False(svc.CinematicGrading);
        var legacy = new StoryboardStitchService { WatermarkCrop = true };   // 라이브 미지정 → init 값
        Assert.True(legacy.WatermarkCrop);
        Assert.False(new StoryboardStitchService { WatermarkCropLive = () => true }.WatermarkCrop);   // init OFF 는 유지(AND)
        Assert.True(new StoryboardStitchService { WatermarkCrop = true, WatermarkCropLive = () => throw new InvalidOperationException() }.WatermarkCrop);   // 예외 격리
    }

    // ── 3b. ⚡ 3초 사전 진단 ──

    [Fact]
    public void Diag_Parsers()
    {
        var g = LocalEngineDiagnostics.ParseNvidiaSmi("NVIDIA GeForce RTX 5050 Laptop GPU, 7210, 8151\r\n");
        Assert.NotNull(g);
        Assert.Equal("NVIDIA GeForce RTX 5050 Laptop GPU", g!.Value.Name);
        Assert.Equal(7210, g.Value.FreeMb);
        Assert.Null(LocalEngineDiagnostics.ParseNvidiaSmi("garbage"));
        Assert.Equal(" · NVIDIA RTX · 여유 6.0GB", LocalEngineDiagnostics.DescribeSystemStats("{\"devices\":[{\"name\":\"NVIDIA RTX\",\"vram_free\":6442450944}]}"));
        Assert.Equal("", LocalEngineDiagnostics.DescribeSystemStats("{not json"));

        var ok = LocalEngineDiagnostics.ParseCliCheck(new ProcessResult(true, 0, "CHECK root D:\\x ok\nCHECK unet a ok\nCHECK clip b ok\nCHECK vae c ok\n", ""), "comfy_wan_cli.py");
        Assert.Equal(DiagLevel.Ok, ok.Level);
        Assert.Contains("모델 3/3", ok.Detail);
        var miss = LocalEngineDiagnostics.ParseCliCheck(new ProcessResult(true, 2, "CHECK root D:\\x ok\nCHECK unet a ok\nCHECK clip b missing\nCHECK vae c missing\n", ""), "x.py");
        Assert.Equal(DiagLevel.Fail, miss.Level);
        Assert.Equal("모델 누락: clip, vae", miss.Detail);
        var syntax = LocalEngineDiagnostics.ParseCliCheck(new ProcessResult(true, 1, "", "  File \"x.py\", line 3\nSyntaxError: invalid syntax\n"), "x.py");
        Assert.Equal(DiagLevel.Fail, syntax.Level);
        Assert.StartsWith("문법 오류", syntax.Detail);
        Assert.Equal(DiagLevel.Fail, LocalEngineDiagnostics.ParseCliCheck(new ProcessResult(false, -1, "", ""), "x.py").Level);
    }

    [Fact]
    public async Task Diag_RunAsync_ParallelWithinThreeSeconds_HangingProbeTimesOut()
    {
        var diag = new LocalEngineDiagnostics(null,
            async ct => { await Task.Delay(Timeout.Infinite, ct); return null; },    // ComfyUI 무응답(행)
            (exe, args, ct) => Task.FromResult(exe == "nvidia-smi"
                ? new ProcessResult(true, 0, "NVIDIA GeForce RTX 5050, 7000, 8151", "")
                : new ProcessResult(true, 0, "CHECK unet a ok\nCHECK clip b ok\nCHECK vae c ok", "")));
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var r = await diag.RunAsync();
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(3.5), sw.Elapsed.ToString());
        Assert.Equal(DiagLevel.Fail, r.Comfy.Level);
        Assert.Contains("시간 초과", r.Comfy.Detail);
        Assert.Equal(DiagLevel.Ok, r.Gpu.Level);
        Assert.Contains("RTX 5050", r.Gpu.Detail);
        // CLI 스크립트가 기본 경로에 없으면 미발견, 있으면 --check 결과(OK) — 두 경우 모두 결정적
        Assert.Equal(File.Exists(LocalEngineDiagnostics.DefaultCliPath) ? DiagLevel.Ok : DiagLevel.Fail, r.Cli.Level);

        var lowVram = await new LocalEngineDiagnostics(null, _ => Task.FromResult<string?>("{\"devices\":[]}"),
            (_, _, _) => Task.FromResult(new ProcessResult(true, 0, "RTX, 1200, 8151", ""))).RunAsync();
        Assert.Equal(DiagLevel.Ok, lowVram.Comfy.Level);
        // ComfyUI 실행 중 + 여유 부족 → 캐시 점유로 보고 렌더 직전 /free 가 회수하므로 경고 대신 안내(Ok)
        Assert.Equal(DiagLevel.Ok, lowVram.Gpu.Level);
        Assert.Equal("RTX · VRAM 여유 1.2GB (렌더 시 캐시 자동 해제)", lowVram.Gpu.Detail);

        // ComfyUI 미실행 + 여유 부족 → 다른 앱 점유 — 기존 경고 유지
        var lowVramNoComfy = await new LocalEngineDiagnostics(null, _ => Task.FromResult<string?>(null),
            (_, _, _) => Task.FromResult(new ProcessResult(true, 0, "RTX, 1200, 8151", ""))).RunAsync();
        Assert.Equal(DiagLevel.Warn, lowVramNoComfy.Gpu.Level);
        Assert.Contains("여유 VRAM 부족", lowVramNoComfy.Gpu.Detail);
    }

    [Fact]
    public async Task Diag_ComfyBadge_LowVram_ShowsAutoFlushNote()
    {
        var r = await new LocalEngineDiagnostics(null,
            _ => Task.FromResult<string?>("{\"devices\":[{\"name\":\"cuda:0\",\"vram_free\":2040109465}]}"),   // ≈1.9GB
            (_, _, _) => Task.FromResult(new ProcessResult(true, 0, "RTX, 7000, 8151", ""))).RunAsync();
        Assert.Equal(DiagLevel.Ok, r.Comfy.Level);
        Assert.Equal("연결됨 · VRAM 여유 1.9GB (렌더 시 캐시 자동 해제)", r.Comfy.Detail);
    }

    // ── 4. 렌더 직전 VRAM 선제 회수 ──

    private sealed class FakeComfy(string? stats, int status = 200) : HttpMessageHandler
    {
        public readonly List<string> Calls = new();
        public string? FreeBody;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            Calls.Add(req.Method.Method + " " + req.RequestUri!.AbsolutePath);
            if (req.RequestUri.AbsolutePath == "/free") { FreeBody = await req.Content!.ReadAsStringAsync(ct); return new HttpResponseMessage(System.Net.HttpStatusCode.OK); }
            if (stats is null) throw new HttpRequestException("connection refused");
            return new HttpResponseMessage((System.Net.HttpStatusCode)status) { Content = new StringContent(stats) };
        }
    }

    private static string Stats(long freeBytes) => "{\"devices\":[{\"name\":\"cuda:0\",\"vram_free\":" + freeBytes.ToString(System.Globalization.CultureInfo.InvariantCulture) + "}]}";

    [Fact]
    public async Task PreFlush_LowVram_PostsFreeOnce()
    {
        var h = new FakeComfy(Stats(1900L * 1048576));
        using var http = new HttpMessageInvoker(h);
        var (free, flushed) = await ComfyVramKeeper.FlushIfLowAsync(http, "http://127.0.0.1:8188/", ComfyVramKeeper.PreRenderFreeThresholdMb, CancellationToken.None);
        Assert.Equal(1900, free);
        Assert.True(flushed);
        Assert.Equal(new[] { "GET /system_stats", "POST /free" }, h.Calls);
        Assert.Equal(ComfyVramKeeper.FreeJson, h.FreeBody);
    }

    [Fact]
    public async Task PreFlush_EnoughVram_OrServerDown_OrBadJson_DoesNotFree()
    {
        var enough = new FakeComfy(Stats(6000L * 1048576));
        using (var http = new HttpMessageInvoker(enough))
            Assert.Equal((6000, false), await ComfyVramKeeper.FlushIfLowAsync(http, "http://x:8188", 4096, CancellationToken.None));
        Assert.Equal(new[] { "GET /system_stats" }, enough.Calls);

        var down = new FakeComfy(null);
        using (var http = new HttpMessageInvoker(down))
            Assert.Equal(((int?)null, false), await ComfyVramKeeper.FlushIfLowAsync(http, "http://x:8188", 4096, CancellationToken.None));

        var bad = new FakeComfy("{oops");
        using (var http = new HttpMessageInvoker(bad))
            Assert.Equal(((int?)null, false), await ComfyVramKeeper.FlushIfLowAsync(http, "http://x:8188", 4096, CancellationToken.None));
        Assert.DoesNotContain("POST /free", bad.Calls);

        var err = new FakeComfy(Stats(100), 500);
        using (var http = new HttpMessageInvoker(err))
            Assert.Equal(((int?)null, false), await ComfyVramKeeper.FlushIfLowAsync(http, "http://x:8188", 4096, CancellationToken.None));

        Assert.Equal(1900, ComfyVramKeeper.ParseFreeVramMb(Stats(1900L * 1048576)));
        Assert.Null(ComfyVramKeeper.ParseFreeVramMb("{\"devices\":[]}"));
    }
}
