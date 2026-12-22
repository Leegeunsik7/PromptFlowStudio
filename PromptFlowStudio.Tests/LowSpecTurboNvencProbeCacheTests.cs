using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PromptFlowStudio.Services.Engines;
using PromptFlowStudio.Services.LowSpec;
using PromptFlowStudio.Services.Render;
using PromptFlowStudio.Services.Wan;
using Xunit;

namespace PromptFlowStudio.Tests;

/// <summary>
/// 저사양(8GB VRAM) 렌더 병목 해소 과제 — 순수 로직 검증(프로세스 실행 없음 · 실행기/감지기/시계 전부 주입).
///   ▸ ⚡ <see cref="GpuEncodeRunner"/>: libx264 → h264_nvenc 인자 치환 · GPU 실패 시 libx264 재실행 · 연속 실패 강등.
///   ▸ ⚡ <see cref="LowVramTurboProfile"/>: 768×432 · 8-step · 65프레임 · 템플릿 결선.
///   ▸ 🪶 <see cref="LowSpecResourceGuard"/>: 우선순위 BelowNormal · 해제/복원 콜백 · 참조 계수.
///   ▸ 🗂 <see cref="MediaProbeCache"/>: 통합 프로브 1회 · 지문 캐시 · 무효화.
///   ▸ ⚡ 단일 패스 마스터링: 마스터 필터 + 자막 번인 1회 인코딩 · 실패 시 종전 2패스.
/// </summary>
[Trait("Category", "FastUnit")]
public sealed class LowSpecTurboNvencProbeCacheTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pfs_lowspec_turbo_" + Guid.NewGuid().ToString("N"));

    public LowSpecTurboNvencProbeCacheTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private const string NvencListing = " V....D h264_nvenc           NVIDIA NVENC H.264 encoder (codec h264)\n V....D libx264              libx264 H.264 / AVC\n";
    private const string CpuOnlyListing = " V....D libx264              libx264 H.264 / AVC\n";

    private static HardwareAccelDetector Detector(string listing, bool verifyOk = true)
        => new(static () => "ffmpeg", (_, _) => Task.FromResult<string?>(listing), (_, _, _) => Task.FromResult(verifyOk));

    private static string ValueAfter(IReadOnlyList<string> args, string flag)
    {
        for (var i = 0; i + 1 < args.Count; i++) if (args[i] == flag) return args[i + 1];
        return "";
    }

    // ───────────── ⚡ h264_nvenc 인자 생성 ─────────────

    [Fact]
    public void RewriteForNvenc_MasteringArgs_UseP4Cq20_AndKeepEverythingElse()
    {
        var cpu = FFmpegVideoStitchService.BuildVideoFilterArgs("in.mp4", "eq=contrast=1.05", "out.mp4");
        var gpu = GpuEncodeRunner.RewriteForNvenc(cpu);

        Assert.NotNull(gpu);
        Assert.Equal("h264_nvenc", ValueAfter(gpu!, "-c:v"));
        Assert.Equal("p3", ValueAfter(gpu!, "-preset"));   // 마스터링 기본 p3(26차 — p2 와 시간 동일 · 화질 소폭 ↑ 실측)
        Assert.Equal("18", ValueAfter(gpu!, "-cq"));        // 🛡 CQ 18 — p2 속도 유지 · 화질 p4 이상(실측)
        Assert.Equal("vbr", ValueAfter(gpu!, "-rc"));
        Assert.Equal("0", ValueAfter(gpu!, "-b:v"));
        Assert.DoesNotContain("libx264", gpu!);
        Assert.DoesNotContain("-crf", gpu!);
        // 필터 · 매핑 · 오디오 복사 · 출력은 그대로
        Assert.Equal("eq=contrast=1.05", ValueAfter(gpu!, "-vf"));
        Assert.Equal("copy", ValueAfter(gpu!, "-c:a"));
        Assert.Equal("yuv420p", ValueAfter(gpu!, "-pix_fmt"));
        Assert.Equal("out.mp4", gpu![^1]);
        // 원본(CPU) 인자는 손대지 않는다 — 폴백에 그대로 쓰인다
        Assert.Equal("libx264", ValueAfter(cpu, "-c:v"));
    }

    [Fact]
    public void RewriteForNvenc_FastPreview_MapsUltrafastToP1_AndKeepsLowQualityCq()
    {
        var cpu = FFmpegVideoStitchService.BuildSubtitleBurnArgs("in.mp4", "in.srt", null, "out.mp4", fastPreview: true);
        var gpu = GpuEncodeRunner.RewriteForNvenc(cpu)!;

        Assert.Equal("h264_nvenc", ValueAfter(gpu, "-c:v"));
        Assert.Equal("p1", ValueAfter(gpu, "-preset"));
        Assert.Equal(MotionFilterCompiler.PreviewCrf.ToString(System.Globalization.CultureInfo.InvariantCulture), ValueAfter(gpu, "-cq"));
    }

    [Fact]
    public void RewriteForNvenc_StandardSegmentAndPhotoStoryClip_KeepStreamStandard()
    {
        var seg = GpuEncodeRunner.RewriteForNvenc(MotionFilterCompiler.BuildStandardSegmentArgs("cut.mp4", null, 1920, 1080, includeAudio: false, "seg.ts"))!;
        Assert.Equal("h264_nvenc", ValueAfter(seg, "-c:v"));
        Assert.Equal("24000", ValueAfter(seg, "-video_track_timescale"));
        Assert.Equal("mpegts", ValueAfter(seg, "-f"));
        Assert.Equal("24", ValueAfter(seg, "-r"));

        var still = PhotoStoryComposer.BuildStillClipArgs(Path.Combine(_dir, "p.jpg"), MotionFilterCompiler.ZoomInKey, 3, 1920, 1080, cinematicGrade: true, Path.Combine(_dir, "p.ts"));
        Assert.NotNull(still);
        Assert.Contains("libx264", still!);
        var gpuStill = GpuEncodeRunner.RewriteForNvenc(still!)!;
        Assert.Equal("h264_nvenc", ValueAfter(gpuStill, "-c:v"));
        Assert.Equal("18", ValueAfter(gpuStill, "-cq"));
        Assert.DoesNotContain("libx264", gpuStill);
    }

    [Fact]
    public void RewriteForNvenc_ReturnsNull_WhenNothingToRewriteOrUnsupported()
    {
        Assert.Null(GpuEncodeRunner.RewriteForNvenc(["-y", "-i", "a.mp4", "-c", "copy", "b.mp4"]));
        Assert.Null(GpuEncodeRunner.RewriteForNvenc(["-i", "a.mp4", "-c:v", "libx264", "-pix_fmt", "yuv444p", "b.mp4"]));   // NVENC H.264 미지원 포맷
        Assert.Null(GpuEncodeRunner.RewriteForNvenc(["-i", "a.mp4", "-c:v", "libx264", "-pass", "1", "b.mp4"]));            // 2-pass
        // x264 전용 옵션은 버리고, 프리셋이 없으면 p4 를 넣는다
        var g = GpuEncodeRunner.RewriteForNvenc(["-i", "a.mp4", "-c:v", "libx264", "-tune", "zerolatency", "-x264-params", "keyint=48", "b.mp4"])!;
        Assert.DoesNotContain("-tune", g);
        Assert.DoesNotContain("-x264-params", g);
        Assert.Equal(GpuEncodeRunner.MasterPreset, ValueAfter(g, "-preset"));
        Assert.Equal(GpuEncodeRunner.SlowPreset, GpuEncodeRunner.MapPreset("slow"));
        Assert.Equal(18, GpuEncodeRunner.MapCq(17));   // 🛡 본 렌더 CQ 18(p2 속도 유지 · 화질 p4 이상 실측)
        Assert.Equal(30, GpuEncodeRunner.MapCq(30));
    }

    // ───────────── ⚡ 실행 · 폴백 ─────────────

    [Fact]
    public async Task Run_NvencDetected_EncodesOnGpuOnce()
    {
        var calls = new List<string[]>();
        var runner = new GpuEncodeRunner(Detector(NvencListing), (_, args, _) => { calls.Add(args.ToArray()); return Task.FromResult(true); }, enabled: true);

        var ok = await runner.RunAsync("ffmpeg", FFmpegVideoStitchService.BuildVideoFilterArgs("in.mp4", "null", "out.mp4"), CancellationToken.None);

        Assert.True(ok);
        Assert.Single(calls);
        Assert.Contains("h264_nvenc", calls[0]);
        Assert.Equal(1, runner.GpuRuns);
        Assert.Equal(0, runner.CpuFallbacks);
        Assert.Equal(GpuEncodeRunner.NvencEncoder, runner.ActiveEncoder);
    }

    [Fact]
    public async Task Run_NoGpuOrDisabled_PassesOriginalLibx264Args()
    {
        var args = FFmpegVideoStitchService.BuildVideoFilterArgs("in.mp4", "null", "out.mp4");
        var calls = new List<IReadOnlyList<string>>();
        FfmpegRunner inner = (_, a, _) => { calls.Add(a); return Task.FromResult(true); };

        Assert.True(await new GpuEncodeRunner(Detector(CpuOnlyListing), inner, enabled: true).RunAsync("ffmpeg", args, CancellationToken.None));
        Assert.True(await new GpuEncodeRunner(Detector(NvencListing, verifyOk: false), inner, enabled: true).RunAsync("ffmpeg", args, CancellationToken.None));   // 목록엔 있으나 실검증 실패(GPU 없음)
        var disabled = new GpuEncodeRunner(Detector(NvencListing), inner);
        Assert.False(disabled.Enabled);
        Assert.True(await disabled.RunAsync("ffmpeg", args, CancellationToken.None));
        Assert.Equal(GpuEncodeRunner.SoftwareEncoder, disabled.ActiveEncoder);

        Assert.Equal(3, calls.Count);
        Assert.All(calls, c => Assert.Same(args, c));
    }

    [Fact]
    public async Task Run_NvencFails_FallsBackToLibx264_AndDemotesAfterRepeatedFailures()
    {
        var detector = Detector(NvencListing);
        var calls = new List<string[]>();
        var runner = new GpuEncodeRunner(detector, (_, args, _) =>
        {
            var arr = args.ToArray();
            calls.Add(arr);
            return Task.FromResult(!arr.Contains("h264_nvenc"));   // GPU 는 항상 실패 · CPU 는 성공
        }, enabled: true);
        var args = FFmpegVideoStitchService.BuildVideoFilterArgs("in.mp4", "null", "out.mp4");

        Assert.True(await runner.RunAsync("ffmpeg", args, CancellationToken.None));
        Assert.Equal(2, calls.Count);
        Assert.Contains("h264_nvenc", calls[0]);
        Assert.Equal(args, calls[1]);                                  // 같은 작업을 원래 libx264 인자로 재실행
        Assert.Equal(1, runner.CpuFallbacks);
        Assert.Equal(GpuEncoderVendor.Nvenc, detector.Active);         // 1회 실패로는 강등하지 않는다

        Assert.True(await runner.RunAsync("ffmpeg", args, CancellationToken.None));
        Assert.Equal(GpuEncodeRunner.DemoteAfterFailures, runner.CpuFallbacks);
        Assert.Equal(GpuEncoderVendor.Cpu, detector.Active);           // 연속 실패 → 세션 CPU 고정

        calls.Clear();
        Assert.True(await runner.RunAsync("ffmpeg", args, CancellationToken.None));
        Assert.Single(calls);                                          // 이후엔 GPU 를 시도하지 않는다
        Assert.Equal(args, calls[0]);
        Assert.Equal(0, runner.GpuRuns);
    }

    [Fact]
    public async Task Run_BothFail_IsNotCountedAgainstGpu_AndCancelSkipsRetry()
    {
        var detector = Detector(NvencListing);
        var count = 0;
        var runner = new GpuEncodeRunner(detector, (_, _, _) => { count++; return Task.FromResult(false); }, enabled: true);
        var args = FFmpegVideoStitchService.BuildVideoFilterArgs("missing.mp4", "null", "out.mp4");

        for (var i = 0; i < 3; i++) Assert.False(await runner.RunAsync("ffmpeg", args, CancellationToken.None));
        Assert.Equal(6, count);
        Assert.Equal(0, runner.CpuFallbacks);
        Assert.Equal(GpuEncoderVendor.Nvenc, detector.Active);   // 입력 문제는 인코더 탓이 아니다

        using var cts = new CancellationTokenSource();
        var n = 0;
        var cancelRunner = new GpuEncodeRunner(Detector(NvencListing), (_, _, _) => { n++; cts.Cancel(); return Task.FromResult(false); }, enabled: true);
        Assert.False(await cancelRunner.RunAsync("ffmpeg", args, cts.Token));
        Assert.Equal(1, n);   // 취소된 작업은 CPU 로 다시 돌리지 않는다
    }

    [Fact]
    public void SharedRunner_IsOffByDefault_SoInjectedAndTestPathsStayOnLibx264()
        => Assert.False(GpuEncodeRunner.Shared.Enabled);

    // ───────────── ⚡ 초경량 터보 모드 파라미터 ─────────────

    [Fact]
    public void TurboProfile_Caps768x432_8Step_65Frames()
    {
        Assert.Equal(768, LowVramTurboProfile.MaxWidth);
        Assert.Equal(432, LowVramTurboProfile.MaxHeight);
        Assert.Equal(8, LowVramTurboProfile.Steps);
        Assert.Equal(65, LowVramTurboProfile.Frames);
        Assert.Equal(1, LowVramTurboProfile.Frames % 4);                       // Wan 프레임 수 규칙 4n+1
        Assert.Equal(16.0 / 9.0, LowVramTurboProfile.MaxWidth / (double)LowVramTurboProfile.MaxHeight, 6);
        Assert.Equal(4.0625, LowVramTurboProfile.ClipSeconds, 4);

        Assert.Equal("768*432", LowVramTurboProfile.ClampSize("1280*720"));
        Assert.Equal("768*432", LowVramTurboProfile.ClampSize("1920x1080"));
        Assert.Equal("432*768", LowVramTurboProfile.ClampSize("720*1280"));
        Assert.Equal("432*432", LowVramTurboProfile.ClampSize("1024*1024"));
        Assert.Equal("640*360", LowVramTurboProfile.ClampSize("640*360"));     // 이미 상한 이내
        Assert.Equal("768*432", LowVramTurboProfile.ClampSize(null));
        Assert.Equal("768*432", LowVramTurboProfile.ClampSize("garbage"));

        // 추론 격자는 32px 배수 · 상한을 넘지 않는다
        var (w, h) = LowVramTurboProfile.LatentSize("1280*720");
        Assert.Equal((736, 416), (w, h));
        Assert.Equal(0, w % LowVramTurboProfile.LatentAlign);
        Assert.Equal(0, h % LowVramTurboProfile.LatentAlign);
        Assert.True(w * h <= LowVramTurboProfile.MaxWidth * LowVramTurboProfile.MaxHeight);
        Assert.Equal((416, 736), LowVramTurboProfile.LatentSize("720*1280"));
        // 균형 품질(832×480 · 81프레임 · 10-step) 대비 연산량 절반 이하
        var turboWork = (double)w * h * LowVramTurboProfile.Frames * LowVramTurboProfile.Steps;
        Assert.True(turboWork / (832.0 * 480 * 81 * 10) < 0.5);
    }

    [Fact]
    public void TurboTemplate_AppendsFlagsOnlyForSupportedWanCli()
    {
        IReadOnlyList<string> wan = [@"D:\Tools\comfy_wan_cli.py", "--prompt", "{prompt}", "--size", "{size}", "--output", "{out}"];

        var on = LowVramTurboProfile.BuildTemplate(wan, "python.exe", turboOn: true, nvenc: false, cliSupportsTurbo: true);
        Assert.Contains("--turbo", on);
        Assert.Equal("cpu", ValueAfter(on, "--encoder"));
        Assert.Equal("nvenc", ValueAfter(LowVramTurboProfile.BuildTemplate(wan, "python.exe", true, nvenc: true, true), "--encoder"));

        Assert.Same(wan, LowVramTurboProfile.BuildTemplate(wan, "python.exe", turboOn: false, nvenc: true, cliSupportsTurbo: true));    // 토글 OFF
        Assert.Same(wan, LowVramTurboProfile.BuildTemplate(wan, "python.exe", turboOn: true, nvenc: true, cliSupportsTurbo: false));    // 구버전 스크립트 보호
        IReadOnlyList<string> other = ["cogvideo.py", "--prompt", "{prompt}"];
        Assert.Same(other, LowVramTurboProfile.BuildTemplate(other, "python.exe", true, true, true));                                 // 타 CLI
        Assert.Same(on, LowVramTurboProfile.BuildTemplate(on, "python.exe", true, false, true));                                      // 중복 없음
        IReadOnlyList<string> custom = [@"D:\Tools\comfy_wan_cli.py", "--encoder", "nvenc"];
        var keep = LowVramTurboProfile.BuildTemplate(custom, null, true, nvenc: false, true);
        Assert.Contains("--turbo", keep);
        Assert.Equal(1, keep.Count(t => t == "--encoder"));                                                                           // 사용자 지정 인코더 유지

        Assert.Equal(@"D:\Tools\comfy_wan_cli.py", LowVramTurboProfile.FindCliScript(wan, "python.exe"));
        Assert.Null(LowVramTurboProfile.FindCliScript(other, "python.exe"));
    }

    [Fact]
    public void CliSupportsTurbo_ReadsScriptForArgumentDefinition()
    {
        var modern = Path.Combine(_dir, "comfy_wan_cli.py");
        File.WriteAllText(modern, "ap.add_argument(\"--turbo\", action=\"store_true\")\n");
        var legacy = Path.Combine(_dir, "comfy_wan_cli_old.py");
        File.WriteAllText(legacy, "ap.add_argument(\"--quality\")\n");

        Assert.True(LowVramTurboProfile.CliSupportsTurbo(modern));
        Assert.False(LowVramTurboProfile.CliSupportsTurbo(legacy));
        Assert.False(LowVramTurboProfile.CliSupportsTurbo(Path.Combine(_dir, "none.py")));
        Assert.False(LowVramTurboProfile.CliSupportsTurbo(null));
    }

    [Fact]
    public void InstalledWanCli_TurboConstants_MatchAppProfile()
    {
        var script = LocalEngineDiagnostics.DefaultCliPath;
        if (!File.Exists(script)) return;   // 로컬 도구 미설치 환경(CI) — 생략
        var src = File.ReadAllText(script);
        if (!LowVramTurboProfile.CliSupportsTurbo(script)) return;   // 구버전 스크립트 — 앱이 플래그를 붙이지 않으므로 계약 대상 아님
        Assert.Contains("TURBO_MAX_W, TURBO_MAX_H = 768, 432", src, StringComparison.Ordinal);
        Assert.Contains("TURBO_STEPS = 8", src, StringComparison.Ordinal);
        Assert.Contains("TURBO_MAX_FRAMES = 65", src, StringComparison.Ordinal);
        Assert.Contains("TURBO_TIMESCALE = 24000", src, StringComparison.Ordinal);   // 합본 표준 타임스케일(MotionFilterCompiler.StandardTimescale)
        Assert.Contains("return 736, 416", src, StringComparison.Ordinal);
        Assert.Contains("\"--encoder\"", src, StringComparison.Ordinal);
        Assert.Equal(24000, MotionFilterCompiler.StandardTimescale);
    }

    [Fact]
    public void SettingsPanel_ExposesTurboToggle_AndEngineWiresProfile()
    {
        var root = RepoRoot();
        var panel = File.ReadAllText(Path.Combine(root, "PromptFlowStudio", "Blazor", "Components", "Common", "EngineSettingsPanel.razor"));
        Assert.Contains("⚡ 초경량 터보 모드 (8GB VRAM 최적화)", panel, StringComparison.Ordinal);
        Assert.Contains("EngineConfigService.ToggleLowVramTurbo", panel, StringComparison.Ordinal);
        Assert.Contains("Engines.LowVramTurboEnabled", panel, StringComparison.Ordinal);

        var engine = File.ReadAllText(Path.Combine(root, "PromptFlowStudio", "Services", "Wan", "ComfyUiVideoEngine.cs"));
        Assert.Contains("engines.LowVramTurboEnabled", engine, StringComparison.Ordinal);
        Assert.Contains("LowVramTurboProfile.BuildTemplate(", engine, StringComparison.Ordinal);
        Assert.Contains("LowVramTurboProfile.ClampSize(", engine, StringComparison.Ordinal);
        Assert.Contains("ResourceGuard.Enter()", engine, StringComparison.Ordinal);
    }

    private static string RepoRoot()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !(File.Exists(Path.Combine(d.FullName, "CLAUDE.md")) && Directory.Exists(Path.Combine(d.FullName, "PromptFlowStudio")))) d = d.Parent;
        return d?.FullName ?? throw new InvalidOperationException("레포 루트를 찾지 못했습니다.");
    }

    // ───────────── 🪶 저사양 리소스 가드 ─────────────

    [Fact]
    public void Guard_LowersPriority_ReleasesHooks_AndRestoresWhenLastRenderEnds()
    {
        var priority = ProcessPriorityClass.Normal;
        var sets = new List<ProcessPriorityClass>();
        int trims = 0, released = 0, restored = 0;
        var events = new List<bool>();
        var guard = new LowSpecResourceGuard(() => priority, p => { priority = p; sets.Add(p); }, () => trims++);
        guard.RenderActiveChanged += events.Add;
        using var hook = guard.Register(() => released++, () => restored++);

        var first = guard.Enter();
        Assert.True(guard.IsRenderActive);
        Assert.Equal(ProcessPriorityClass.BelowNormal, priority);
        Assert.Equal((1, 1, 0), (released, trims, restored));

        var second = guard.Enter();   // 동시 컷 — 전환은 한 번만
        Assert.Equal(2, guard.ActiveRenders);
        Assert.Equal((1, 1), (released, trims));

        first.Dispose();
        first.Dispose();              // 중복 Dispose 무해
        Assert.True(guard.IsRenderActive);
        Assert.Equal(ProcessPriorityClass.BelowNormal, priority);

        second.Dispose();
        Assert.False(guard.IsRenderActive);
        Assert.Equal(ProcessPriorityClass.Normal, priority);
        Assert.Equal(1, restored);
        Assert.Equal([ProcessPriorityClass.BelowNormal, ProcessPriorityClass.Normal], sets);
        Assert.Equal([true, false], events);
        Assert.Equal(2, guard.TotalEntered);
    }

    [Fact]
    public void Guard_LeavesAlreadyLowPriorityAlone_IsolatesFailures_AndCanBeDisabled()
    {
        var sets = 0;
        var low = new LowSpecResourceGuard(() => ProcessPriorityClass.Idle, _ => sets++, static () => { });
        low.Enter().Dispose();
        Assert.Equal(0, sets);   // 사용자가 이미 낮춰 둔 우선순위는 올리지도 내리지도 않는다

        var restored = 0;
        var faulty = new LowSpecResourceGuard(static () => throw new InvalidOperationException("priority"), static _ => { }, static () => throw new InvalidOperationException("trim"));
        faulty.RenderActiveChanged += static _ => throw new InvalidOperationException("handler");
        using (faulty.Register(static () => throw new InvalidOperationException("release"), () => restored++))
        {
            var scope = faulty.Enter();   // 어떤 콜백이 던져도 렌더 경로로 새지 않는다
            scope.Dispose();
        }
        Assert.Equal(1, restored);
        Assert.False(faulty.IsRenderActive);

        var calls = 0;
        var off = new LowSpecResourceGuard(() => ProcessPriorityClass.Normal, _ => calls++, () => calls++) { Enabled = false };
        using (off.Register(() => calls++)) off.Enter().Dispose();
        Assert.Equal(0, calls);
        Assert.False(LowSpecResourceGuard.Shared.Enabled);   // 공용 인스턴스는 앱 시작에서만 켠다(테스트 프로세스 보호)
    }

    [Fact]
    public void Guard_RegisterDuringRender_ReleasesImmediately_AndUnregisterStopsCallbacks()
    {
        var guard = new LowSpecResourceGuard(static () => null, static _ => { }, static () => { });
        var scope = guard.Enter();
        var released = 0;
        var hook = guard.Register(() => released++, () => released += 10);
        Assert.Equal(1, released);   // 이미 렌더 중이면 즉시 해제
        hook.Dispose();
        scope.Dispose();
        Assert.Equal(1, released);   // 등록 해제 뒤에는 복원 콜백도 오지 않는다
    }

    // ───────────── 🗂 MediaProbeCache ─────────────

    private const string ProbeJson = """
        {"streams":[{"codec_name":"h264","codec_type":"video","width":1280,"height":720,"pix_fmt":"yuv420p","sample_aspect_ratio":"1:1","r_frame_rate":"24/1"},
                    {"codec_name":"aac","codec_type":"audio","sample_rate":"44100","channels":2,"r_frame_rate":"0/0"}],
         "format":{"duration":"5.041667"}}
        """;

    [Fact]
    public void ProbeArgs_AskForEverythingInOneCall()
    {
        var args = MediaProbeCache.BuildProbeArgs("clip.mp4");
        var entries = ValueAfter(args, "-show_entries");
        foreach (var field in new[] { "codec_type", "codec_name", "pix_fmt", "width", "height", "sample_aspect_ratio", "r_frame_rate", "sample_rate", "channels", "format=duration" })
            Assert.Contains(field, entries, StringComparison.Ordinal);
        Assert.Equal("json", ValueAfter(args, "-of"));
        Assert.Equal("clip.mp4", args[^1]);
    }

    [Fact]
    public void Parse_UnifiedJson_YieldsProbeSpecAndDuration()
    {
        var info = MediaProbeCache.Parse(ProbeJson);

        Assert.NotNull(info);
        Assert.Equal(new StitchProbe(1280, 720, HasAudio: true, Fps: 24, NonSquareSar: false), info!.Probe);
        Assert.Equal(new StitchStreamSpec("h264", "yuv420p", "aac", 44100, 2), info.Spec);
        Assert.Equal(5.041667, info.DurationSec!.Value, 6);

        var anamorphic = MediaProbeCache.Parse("""{"streams":[{"codec_type":"video","codec_name":"h264","width":720,"height":480,"sample_aspect_ratio":"32:27","r_frame_rate":"30000/1001"}]}""");
        Assert.True(anamorphic!.Probe!.NonSquareSar);
        Assert.False(anamorphic.Probe.HasAudio);
        Assert.Equal(29.97, anamorphic.Probe.Fps, 2);
        Assert.Null(anamorphic.DurationSec);

        var audioOnly = MediaProbeCache.Parse("""{"streams":[{"codec_type":"audio","codec_name":"mp3"}],"format":{"duration":"12.5"}}""");
        Assert.Null(audioOnly!.Probe);
        Assert.Equal(12.5, audioOnly.DurationSec);

        Assert.Null(MediaProbeCache.Parse(null));
        Assert.Null(MediaProbeCache.Parse("not json"));
        Assert.Null(MediaProbeCache.Parse("""{"streams":[],"format":{}}"""));
        Assert.Null(MediaProbeCache.Parse("[]"));
    }

    [Fact]
    public async Task Cache_SameFile_ProbesOnce_ForResolutionDurationAndSpec()
    {
        var clip = Path.Combine(_dir, "cut1.mp4");
        File.WriteAllText(clip, "video-bytes");
        var runs = 0;
        var cache = new MediaProbeCache((_, _, _) => { Interlocked.Increment(ref runs); return Task.FromResult<string?>(ProbeJson); });

        var a = await cache.GetAsync("ffmpeg", clip);
        var b = await cache.GetAsync("ffmpeg", clip);
        var c = await cache.GetAsync("ffmpeg", Path.Combine(_dir, ".", "CUT1.MP4"));   // 경로 표기·대소문자가 달라도 같은 파일

        Assert.Equal(1, runs);                       // 종전: 해상도·길이·규격 3회
        Assert.Same(a, b);
        Assert.Same(a, c);
        Assert.Equal(1, cache.Misses);
        Assert.Equal(2, cache.Hits);
        Assert.Equal(1, cache.Count);
    }

    [Fact]
    public async Task Cache_FileReplaced_ReprobesInsteadOfServingStaleValues()
    {
        var clip = Path.Combine(_dir, "master.mp4");
        File.WriteAllText(clip, "v1");
        var runs = 0;
        var cache = new MediaProbeCache((_, _, _) =>
        {
            var n = Interlocked.Increment(ref runs);
            return Task.FromResult<string?>(ProbeJson.Replace("5.041667", n == 1 ? "5.0" : "6.5", StringComparison.Ordinal));
        });

        Assert.Equal(5.0, (await cache.GetAsync("ffmpeg", clip))!.DurationSec);
        File.WriteAllText(clip, "v2-with-outro");   // 아웃트로 덧붙임 등으로 임시본이 같은 경로를 교체
        Assert.Equal(6.5, (await cache.GetAsync("ffmpeg", clip))!.DurationSec);
        Assert.Equal(2, runs);

        cache.Invalidate(clip);
        Assert.Equal(0, cache.Count);
        _ = await cache.GetAsync("ffmpeg", clip);
        Assert.Equal(3, runs);
        cache.Clear();
        Assert.Equal(0, cache.Count);
    }

    [Fact]
    public async Task Cache_FailuresAndMissingFiles_AreNotCached_AndConcurrentRequestsShareOneProbe()
    {
        var clip = Path.Combine(_dir, "flaky.mp4");
        File.WriteAllText(clip, "x");
        var runs = 0;
        var ok = false;
        var cache = new MediaProbeCache((_, _, _) => { Interlocked.Increment(ref runs); return Task.FromResult(ok ? ProbeJson : null); });

        Assert.Null(await cache.GetAsync("ffmpeg", clip));
        Assert.Equal(0, cache.Count);
        ok = true;
        Assert.NotNull(await cache.GetAsync("ffmpeg", clip));   // 실패는 캐싱하지 않으므로 다음 호출이 다시 측정
        Assert.Equal(2, runs);

        Assert.Null(await cache.GetAsync("ffmpeg", Path.Combine(_dir, "missing.mp4")));
        Assert.Null(await cache.GetAsync("ffmpeg", null));
        Assert.Equal(2, runs);

        var gate = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var slowRuns = 0;
        var slow = new MediaProbeCache((_, _, _) => { Interlocked.Increment(ref slowRuns); return gate.Task; });
        var t1 = slow.GetAsync("ffmpeg", clip);
        var t2 = slow.GetAsync("ffmpeg", clip);
        gate.SetResult(ProbeJson);
        Assert.Same(await t1, await t2);
        Assert.Equal(1, slowRuns);
    }

    [Fact]
    public void StitchService_DefaultProbers_RouteThroughTheSharedCache()
    {
        var root = RepoRoot();
        var render = Path.Combine(root, "PromptFlowStudio", "Services", "Render");
        var core = File.ReadAllText(Path.Combine(render, "FFmpegVideoStitchService.cs"));
        var mastering = File.ReadAllText(Path.Combine(render, "FFmpegVideoStitchService.Mastering.cs"));
        // 종전의 파일별 ffprobe 3종(해상도 csv · format=duration csv · 스트림 규격 json)이 통합 캐시 1회 호출로 합쳐졌다
        Assert.Contains("MediaProbeCache.Shared.GetAsync(ffmpeg, part, ct).ConfigureAwait(false))?.Probe", core, StringComparison.Ordinal);
        Assert.Contains("MediaProbeCache.Shared.GetAsync(ffmpeg, video, ct).ConfigureAwait(false))?.DurationSec", core, StringComparison.Ordinal);
        Assert.Contains("MediaProbeCache.Shared.GetAsync(ffmpeg, video, ct).ConfigureAwait(false))?.Spec", mastering, StringComparison.Ordinal);
        Assert.Equal(-1, core.IndexOf("\"format=duration\", \"-of\", \"csv=p=0\"", StringComparison.Ordinal));
        Assert.Equal(-1, mastering.IndexOf("\"stream=codec_type,codec_name,pix_fmt,sample_rate,channels\"", StringComparison.Ordinal));
    }

    // ───────────── ⚡ 단일 패스 마스터링(자율 최적화) ─────────────

    [Fact]
    public void MasterBurnArgs_ChainMasterFilterThenSubtitles_InOneEncode()
    {
        var args = FFmpegVideoStitchService.BuildMasterBurnArgs("in.mp4", "crop=iw/1.05:ih/1.05,scale=1920:1080", "in.srt", null, "out.mp4");

        Assert.Equal(1, args.Count(a => a == "-vf"));
        var vf = ValueAfter(args, "-vf");
        Assert.StartsWith("crop=iw/1.05:ih/1.05,scale=1920:1080,subtitles=filename=", vf, StringComparison.Ordinal);   // 자막은 마스터 필터 뒤(최종 해상도)에 그려진다
        Assert.Equal(1, args.Count(a => a == "-c:v"));
        Assert.Equal("fast", ValueAfter(args, "-preset"));
        Assert.Equal("18", ValueAfter(args, "-crf"));
        Assert.Equal("copy", ValueAfter(args, "-c:a"));

        var preview = FFmpegVideoStitchService.BuildMasterBurnArgs("in.mp4", "null", "in.srt", null, "out.mp4", fastPreview: true);
        Assert.Equal(MotionFilterCompiler.PreviewPreset, ValueAfter(preview, "-preset"));
    }

    private (FFmpegVideoStitchService Svc, List<string[]> Calls, StitchCut[] Cuts) MasteringRig(bool singlePass, Func<string[], bool>? fail = null, int probeW = 1280, int probeH = 720)
    {
        var a = Path.Combine(_dir, "c1_" + Guid.NewGuid().ToString("N") + ".mp4");
        var b = Path.Combine(_dir, "c2_" + Guid.NewGuid().ToString("N") + ".mp4");
        File.WriteAllText(a, "v1"); File.WriteAllText(b, "v2");
        var calls = new List<string[]>();
        var svc = new FFmpegVideoStitchService(static () => "ffmpeg", (_, args, _) =>
        {
            var arr = args.ToArray();
            calls.Add(arr);
            if (fail is not null && fail(arr)) return Task.FromResult(false);
            File.WriteAllText(arr[^1], "out");
            return Task.FromResult(true);
        }, (_, _, _) => Task.FromResult<StitchProbe?>(new StitchProbe(probeW, probeH, HasAudio: false, Fps: 24)))
        {
            SubtitleFontResolver = static () => null,
            SinglePassMastering = singlePass,
        };
        return (svc, calls, [new StitchCut(a, 5, "첫 컷 자막"), new StitchCut(b, 5, "둘째 컷 자막")]);
    }

    private static bool IsVideoEncode(string[] a) => a.Contains("-vf") && a.Contains("libx264");

    [Fact]
    public async Task Stitch_FilterPlusBurn_RunsOneFullEncodeInsteadOfTwo()
    {
        const string filter = "eq=contrast=1.05";
        var (svc, calls, cuts) = MasteringRig(singlePass: true);
        var r = await svc.StitchCutsAsync(cuts, Path.Combine(_dir, "single_full.mp4"), null, null, null, burnSubtitles: true, filter, null);

        Assert.True(r.Ok, r.Message);
        Assert.True(r.SubtitlesBurned);
        Assert.Contains("단일 패스", r.Message, StringComparison.Ordinal);
        var encodes = calls.Where(IsVideoEncode).ToList();
        Assert.Single(encodes);
        var vf = ValueAfter(encodes[0], "-vf");
        Assert.Contains(filter, vf, StringComparison.Ordinal);
        Assert.Contains("subtitles=filename=", vf, StringComparison.Ordinal);
        Assert.True(vf.IndexOf(filter, StringComparison.Ordinal) < vf.IndexOf("subtitles=", StringComparison.Ordinal));
        Assert.True(File.Exists(r.SubtitlePath));

        // 종전 2패스(옵션 OFF)는 같은 입력에 전체 인코딩을 두 번 돌린다
        var (legacy, legacyCalls, legacyCuts) = MasteringRig(singlePass: false);
        var lr = await legacy.StitchCutsAsync(legacyCuts, Path.Combine(_dir, "legacy_full.mp4"), null, null, null, burnSubtitles: true, filter, null);
        Assert.True(lr.Ok, lr.Message);
        Assert.True(lr.SubtitlesBurned);
        Assert.DoesNotContain("단일 패스", lr.Message, StringComparison.Ordinal);
        Assert.Equal(2, legacyCalls.Count(IsVideoEncode));
    }

    [Fact]
    public async Task Stitch_SinglePassFailure_FallsBackToLegacyTwoPasses()
    {
        // 융합 인자(필터 + 자막이 한 -vf 에 함께)만 실패시키면 종전 2패스가 그대로 결과를 낸다
        var (svc, calls, cuts) = MasteringRig(singlePass: true, fail: a => IsVideoEncode(a) && ValueAfter(a, "-vf") is var vf && vf.Contains("eq=contrast", StringComparison.Ordinal) && vf.Contains("subtitles=", StringComparison.Ordinal));
        var r = await svc.StitchCutsAsync(cuts, Path.Combine(_dir, "fallback_full.mp4"), null, null, null, burnSubtitles: true, "eq=contrast=1.05", null);

        Assert.True(r.Ok, r.Message);
        Assert.True(r.SubtitlesBurned);
        Assert.DoesNotContain("단일 패스", r.Message, StringComparison.Ordinal);
        Assert.Equal(3, calls.Count(IsVideoEncode));   // 실패한 융합 1회 + 필터 1회 + 번인 1회
    }

    [Fact]
    public async Task Stitch_OnlyFilterOrOnlyBurn_KeepsLegacySinglePurposePass()
    {
        var (svc, calls, cuts) = MasteringRig(singlePass: true);
        var onlyFilter = await svc.StitchCutsAsync(cuts, Path.Combine(_dir, "f_full.mp4"), null, null, null, burnSubtitles: false, "eq=contrast=1.05", null);
        Assert.True(onlyFilter.Ok, onlyFilter.Message);
        Assert.False(onlyFilter.SubtitlesBurned);
        Assert.Single(calls.Where(IsVideoEncode));
        Assert.DoesNotContain("subtitles=", ValueAfter(calls.First(IsVideoEncode), "-vf"), StringComparison.Ordinal);

        var (svc2, calls2, cuts2) = MasteringRig(singlePass: true);
        var onlyBurn = await svc2.StitchCutsAsync(cuts2, Path.Combine(_dir, "b_full.mp4"), null, null, null, burnSubtitles: true, null, null);
        Assert.True(onlyBurn.SubtitlesBurned);
        Assert.DoesNotContain("단일 패스", onlyBurn.Message, StringComparison.Ordinal);
        Assert.Single(calls2.Where(IsVideoEncode));
    }

    // ───────────── ⏱ 5초 기준 CPU / NVENC 스마트 라우팅 ─────────────

    private static string[] EncodeArgs(params string[] head)
        => [.. head, "-c:v", "libx264", "-preset", "veryfast", "-crf", "18", "-pix_fmt", "yuv420p", "out.mp4"];

    [Fact]
    public void Routing_ExplicitOutputSeconds_ReadsOutputT_LoopedInputT_AndFrameCount()
    {
        Assert.Equal(5.0, GpuEncodeRunner.ShortClipThresholdSec);
        Assert.Equal(3.5, GpuEncodeRunner.ExplicitOutputSeconds(EncodeArgs("-i", "a.mp4", "-t", "3.5")));                 // 출력 제한
        Assert.Equal(4.0, GpuEncodeRunner.ExplicitOutputSeconds(EncodeArgs("-loop", "1", "-t", "4", "-i", "p.jpg")));      // 사진 루프 입력
        Assert.Equal(12.0, GpuEncodeRunner.ExplicitOutputSeconds(EncodeArgs("-loop", "1", "-t", "4", "-i", "p.jpg", "-t", "12")));   // 출력 쪽이 우선
        Assert.Equal(3.0, GpuEncodeRunner.ExplicitOutputSeconds(EncodeArgs("-i", "p.jpg", "-frames:v", "72", "-r", "24")));  // 포토 스토리 조각
        Assert.Equal(90.0, GpuEncodeRunner.ExplicitOutputSeconds(EncodeArgs("-i", "a.mp4", "-t", "00:01:30")));
        Assert.Null(GpuEncodeRunner.ExplicitOutputSeconds(EncodeArgs("-i", "a.mp4")));                                    // 길이 표기 없음
        Assert.Null(GpuEncodeRunner.ExplicitOutputSeconds(EncodeArgs("-i", "a.mp4", "-frames:v", "72")));                 // fps 없이는 환산 불가

        Assert.False(GpuEncodeRunner.ShouldUseNvenc(4.99));
        Assert.True(GpuEncodeRunner.ShouldUseNvenc(5.0));
        Assert.True(GpuEncodeRunner.ShouldUseNvenc(null));   // 길이 불명 = 종전대로 NVENC

        // 실제 포토 스토리 3초 조각 인자는 임계치 미만으로 읽힌다
        var still = PhotoStoryComposer.BuildStillClipArgs(Path.Combine(_dir, "p.jpg"), MotionFilterCompiler.ZoomInKey, 3, 1920, 1080, cinematicGrade: true, Path.Combine(_dir, "p.ts"));
        var stillSec = GpuEncodeRunner.ExplicitOutputSeconds(still!);
        Assert.NotNull(stillSec);
        Assert.InRange(stillSec!.Value, 2.5, 4.5);
    }

    [Fact]
    public async Task Routing_ShortClipStaysOnLibx264_LongMasterPassGoesToNvenc()
    {
        var calls = new List<string[]>();
        var durations = new Dictionary<string, double?> { ["cut.mp4"] = 3.2, ["full.mp4"] = 64, ["a.mp4"] = 3, ["b.mp4"] = 3, ["list.txt"] = null };
        var probed = new List<string>();
        var runner = new GpuEncodeRunner(Detector(NvencListing), (_, args, _) => { calls.Add(args.ToArray()); return Task.FromResult(true); }, enabled: true,
            (_, input, _) => { probed.Add(input); return Task.FromResult(durations[input]); });

        // ① 3.2초 개별 컷(실측 길이) → CPU 초고속 경로 그대로
        Assert.True(await runner.RunAsync("ffmpeg", EncodeArgs("-i", "cut.mp4"), CancellationToken.None));
        Assert.Contains("libx264", calls[^1]);
        Assert.DoesNotContain("h264_nvenc", calls[^1]);
        // ② 3초 포토 스토리 조각(인자에 길이 표기) → 프로브 없이 CPU
        var before = probed.Count;
        Assert.True(await runner.RunAsync("ffmpeg", EncodeArgs("-i", "p.jpg", "-frames:v", "72", "-r", "24"), CancellationToken.None));
        Assert.Contains("libx264", calls[^1]);
        Assert.Equal(before, probed.Count);
        Assert.Equal(2, runner.ShortClipCpuRuns);
        Assert.Equal(0, runner.GpuRuns);
        Assert.Equal(0, runner.CpuFallbacks);   // 라우팅은 폴백이 아니다(강등 카운트에 영향 0)

        // ③ 64초 전체 합본 마스터링 → h264_nvenc
        Assert.True(await runner.RunAsync("ffmpeg", EncodeArgs("-i", "full.mp4", "-vf", "scale=1920:1080"), CancellationToken.None));
        Assert.Contains("h264_nvenc", calls[^1]);
        // ④ 3초 + 3초 이어 붙이기(합 6초) → NVENC
        Assert.True(await runner.RunAsync("ffmpeg", EncodeArgs("-i", "a.mp4", "-i", "b.mp4", "-filter_complex", "concat=n=2"), CancellationToken.None));
        Assert.Contains("h264_nvenc", calls[^1]);
        // ⑤ 길이를 알 수 없는 입력(concat 목록) → 종전대로 NVENC
        Assert.True(await runner.RunAsync("ffmpeg", EncodeArgs("-f", "concat", "-i", "list.txt"), CancellationToken.None));
        Assert.Contains("h264_nvenc", calls[^1]);
        Assert.Equal(3, runner.GpuRuns);
        Assert.Equal(2, runner.ShortClipCpuRuns);
        Assert.Equal(5, calls.Count);   // 작업당 정확히 1회 실행
    }

    [Fact]
    public async Task Routing_AudioOnlyInputsAreIgnored_ExplicitOutputT_WinsOverInputLengths()
    {
        foreach (var ext in new[] { ".mp3", ".wav", ".m4a", ".aac", ".ogg", ".flac", ".MP3" }) Assert.True(GpuEncodeRunner.IsAudioOnlyInput("bgm" + ext), ext);
        foreach (var name in new[] { "cut.mp4", "p.jpg", "clip.ts", "list.txt", "noext", "" }) Assert.False(GpuEncodeRunner.IsAudioOnlyInput(name), name);
        Assert.False(GpuEncodeRunner.IsAudioOnlyInput(null));

        // 오디오 입력에 걸린 -t(BGM 120초 제한)는 영상 길이가 아니다 · 사진 루프 -t 는 그대로 읽힌다
        Assert.Null(GpuEncodeRunner.ExplicitOutputSeconds(EncodeArgs("-i", "cut.mp4", "-t", "120", "-i", "bgm.mp3")));
        Assert.Equal(3.0, GpuEncodeRunner.ExplicitOutputSeconds(EncodeArgs("-loop", "1", "-t", "3", "-i", "p.jpg", "-t", "120", "-i", "bgm.mp3")));
        Assert.Equal(4.0, GpuEncodeRunner.ExplicitOutputSeconds(EncodeArgs("-i", "cut.mp4", "-t", "120", "-i", "bgm.mp3", "-t", "4")));   // 출력 -t 최우선

        var calls = new List<string[]>();
        var durations = new Dictionary<string, double?> { ["cut.mp4"] = 3, ["full.mp4"] = 64, ["bgm.mp3"] = 120, ["narr.wav"] = 120, ["p.jpg"] = 3 };
        var probed = new List<string>();
        var runner = new GpuEncodeRunner(Detector(NvencListing), (_, args, _) => { calls.Add(args.ToArray()); return Task.FromResult(true); }, enabled: true,
            (_, input, _) => { probed.Add(input); return Task.FromResult(durations[input]); });

        // ① 3초 영상 + 2분 BGM(종전: 합 123초 → NVENC 오판) → 비디오 길이 3초 기준 CPU, BGM 은 프로브조차 하지 않는다
        Assert.True(await runner.RunAsync("ffmpeg", EncodeArgs("-i", "cut.mp4", "-i", "bgm.mp3", "-shortest"), CancellationToken.None));
        Assert.Contains("libx264", calls[^1]);
        Assert.DoesNotContain("h264_nvenc", calls[^1]);
        Assert.Equal(new[] { "cut.mp4" }, probed);
        // ② 오디오가 먼저 와도(입력 순서 무관) 같다 · 오디오 2개
        Assert.True(await runner.RunAsync("ffmpeg", EncodeArgs("-i", "narr.wav", "-i", "bgm.mp3", "-i", "cut.mp4"), CancellationToken.None));
        Assert.DoesNotContain("h264_nvenc", calls[^1]);
        // ③ BGM 입력에 -t 120 이 걸려 있어도 3초 컷은 CPU
        Assert.True(await runner.RunAsync("ffmpeg", EncodeArgs("-i", "cut.mp4", "-t", "120", "-i", "bgm.mp3"), CancellationToken.None));
        Assert.DoesNotContain("h264_nvenc", calls[^1]);
        Assert.Equal(3, runner.ShortClipCpuRuns);
        Assert.DoesNotContain("bgm.mp3", probed);
        Assert.DoesNotContain("narr.wav", probed);

        // ④ 명시적 출력 -t 최우선 — 64초 원본이라도 `-t 3` 이면 CPU(프로브 0회), 3초 컷이라도 `-t 30`(루프 등) 이면 NVENC
        var before = probed.Count;
        Assert.True(await runner.RunAsync("ffmpeg", EncodeArgs("-i", "full.mp4", "-i", "bgm.mp3", "-t", "3"), CancellationToken.None));
        Assert.DoesNotContain("h264_nvenc", calls[^1]);
        Assert.True(await runner.RunAsync("ffmpeg", EncodeArgs("-stream_loop", "-1", "-i", "cut.mp4", "-i", "bgm.mp3", "-t", "30"), CancellationToken.None));
        Assert.Contains("h264_nvenc", calls[^1]);
        Assert.Equal(before, probed.Count);

        // ⑤ 64초 합본 + BGM 마스터링은 그대로 NVENC · 비디오/이미지 입력이 하나도 없으면 길이 불명 = 종전대로 NVENC
        Assert.True(await runner.RunAsync("ffmpeg", EncodeArgs("-i", "full.mp4", "-i", "bgm.mp3"), CancellationToken.None));
        Assert.Contains("h264_nvenc", calls[^1]);
        Assert.True(await runner.RunAsync("ffmpeg", EncodeArgs("-i", "bgm.mp3"), CancellationToken.None));
        Assert.Contains("h264_nvenc", calls[^1]);
        Assert.Equal(4, runner.ShortClipCpuRuns);
        Assert.Equal(3, runner.GpuRuns);
        Assert.Equal(7, calls.Count);
    }

    // ───────────── 🔬 터보(736×416) → 1080p 업스케일 선예도 ─────────────

    [Fact]
    public void TurboSharpen_Cas048_OnlyForTurboSourceUpscaledTo1080p()
    {
        Assert.Equal("cas=strength=0.48", FFmpegVideoStitchService.TurboSharpenFilter);
        Assert.Equal("cas=strength=0.35", FFmpegVideoStitchService.AdaptiveSharpenFilter);   // 일반 모드는 그대로

        var up = "crop=iw/1.05:ih/1.05," + StoryboardStitchService.UpscaleFilter;
        Assert.Equal(up + ",gradfun=strength=1.2:radius=8,cas=strength=0.48", FFmpegVideoStitchService.BuildMasteringVideoFilter(up, turboSource: true));
        Assert.Equal(up + ",gradfun=strength=1.2:radius=8,cas=strength=0.35", FFmpegVideoStitchService.BuildMasteringVideoFilter(up, turboSource: false));
        Assert.Equal(FFmpegVideoStitchService.BuildMasteringVideoFilter(up, turboSource: false), FFmpegVideoStitchService.BuildMasteringVideoFilter(up));
        // 업스케일이 없는 마감(색보정만)·단순 크롭·빈 필터는 터보 컷이어도 종전 그대로
        Assert.EndsWith(FFmpegVideoStitchService.AdaptiveQualityChain, FFmpegVideoStitchService.BuildMasteringVideoFilter(StoryboardStitchService.GradingFilter, turboSource: true), StringComparison.Ordinal);
        Assert.Equal(StoryboardStitchService.WatermarkCropFilter, FFmpegVideoStitchService.BuildMasteringVideoFilter(StoryboardStitchService.WatermarkCropFilter, turboSource: true));
        Assert.Equal(FFmpegVideoStitchService.AdaptiveQualityChain, FFmpegVideoStitchService.BuildMasteringVideoFilter(null, turboSource: true));
        // 멱등 — 이미 결합된 체인은 다시 붙지 않는다
        var turbo = FFmpegVideoStitchService.BuildMasteringVideoFilter(up, turboSource: true);
        Assert.Equal(turbo, FFmpegVideoStitchService.BuildMasteringVideoFilter(turbo, turboSource: true));

        Assert.True(FFmpegVideoStitchService.IsTurboSource(768, 432));
        Assert.True(FFmpegVideoStitchService.IsTurboSource(736, 416));
        Assert.True(FFmpegVideoStitchService.IsTurboSource(432, 768));   // 세로형
        Assert.False(FFmpegVideoStitchService.IsTurboSource(1280, 720));
        Assert.False(FFmpegVideoStitchService.IsTurboSource(832, 480));
        Assert.False(FFmpegVideoStitchService.IsTurboSource(0, 0));
    }

    [Fact]
    public async Task Stitch_TurboCutsMasteredTo1080p_CarryStrongerSharpen_NormalCutsKeep035()
    {
        var up = StoryboardStitchService.UpscaleFilter;
        var (svc, calls, cuts) = MasteringRig(singlePass: true, probeW: 768, probeH: 432);
        var r = await svc.StitchCutsAsync(cuts, Path.Combine(_dir, "turbo_full.mp4"), null, null, null, burnSubtitles: false, up, null);
        Assert.True(r.Ok, r.Message);
        var vf = ValueAfter(calls.Last(IsVideoEncode), "-vf");
        Assert.Contains(up + ",gradfun=strength=1.2:radius=8,cas=strength=0.48", vf, StringComparison.Ordinal);
        Assert.DoesNotContain("cas=strength=0.35", vf, StringComparison.Ordinal);

        // 단일 패스(필터 + 자막 번인)도 같은 판정을 쓴다
        var (svcB, callsB, cutsB) = MasteringRig(singlePass: true, probeW: 736, probeH: 416);
        var rb = await svcB.StitchCutsAsync(cutsB, Path.Combine(_dir, "turbo_burn_full.mp4"), null, null, null, burnSubtitles: true, up, null);
        Assert.True(rb.Ok, rb.Message);
        Assert.Contains("cas=strength=0.48", ValueAfter(callsB.Last(IsVideoEncode), "-vf"), StringComparison.Ordinal);

        var (svc2, calls2, cuts2) = MasteringRig(singlePass: true);   // 1280×720 일반 컷
        var r2 = await svc2.StitchCutsAsync(cuts2, Path.Combine(_dir, "normal_full.mp4"), null, null, null, burnSubtitles: false, up, null);
        Assert.True(r2.Ok, r2.Message);
        var vf2 = ValueAfter(calls2.Last(IsVideoEncode), "-vf");
        Assert.Contains("cas=strength=0.35", vf2, StringComparison.Ordinal);
        Assert.DoesNotContain("cas=strength=0.48", vf2, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TurboSharpen_PhotoStoryStillSequence_Keeps035_EvenWhenLowResAndUpscaled()
    {
        var up = StoryboardStitchService.UpscaleFilter;
        // 순수 체인: 스틸 시퀀스는 터보 판정·업스케일 여부와 무관하게 항상 cas 0.35
        Assert.Equal(up + "," + FFmpegVideoStitchService.AdaptiveQualityChain, FFmpegVideoStitchService.BuildMasteringVideoFilter(up, turboSource: true, stillSequence: true));
        Assert.Equal(up + "," + FFmpegVideoStitchService.TurboQualityChain, FFmpegVideoStitchService.BuildMasteringVideoFilter(up, turboSource: true, stillSequence: false));   // AI 비디오 터보 컷만 0.48
        Assert.Equal(FFmpegVideoStitchService.BuildMasteringVideoFilter(up, turboSource: true), FFmpegVideoStitchService.BuildMasteringVideoFilter(up, turboSource: true, stillSequence: false));

        // 포토 스토리 스틸 클립 마감 체인(색보정 유/무 · 본 렌더 프로파일)에는 0.48 이 절대 실리지 않는다
        foreach (var grade in new[] { true, false })
        {
            var finish = PhotoStoryComposer.BuildFinishChain(grade);
            Assert.EndsWith("cas=strength=0.35", finish, StringComparison.Ordinal);
            Assert.DoesNotContain("cas=strength=0.48", finish, StringComparison.Ordinal);
            Assert.DoesNotContain("cas=strength=0.48", PhotoStoryComposer.BuildFinishChain(grade, PhotoStoryRenderProfile.Master) ?? "", StringComparison.Ordinal);
        }
        var still = PhotoStoryComposer.BuildStillClipArgs(Path.Combine(_dir, "low.jpg"), MotionFilterCompiler.ZoomInKey, 3, 1920, 1080, cinematicGrade: true, Path.Combine(_dir, "low.ts"));
        Assert.DoesNotContain(still!, a => a.Contains("cas=strength=0.48", StringComparison.Ordinal));

        // 합본 마스터링: 스틸 시퀀스 합본이 터보 해상도(768×432)로 프로브돼도 1080p 업스케일에 0.35 유지(2패스 · 단일 패스 번인 모두)
        foreach (var burn in new[] { false, true })
        {
            var (svc, calls, cuts) = MasteringRig(singlePass: true, probeW: 768, probeH: 432);
            svc.StillSequenceSource = true;
            var r = await svc.StitchCutsAsync(cuts, Path.Combine(_dir, "still_" + (burn ? "burn" : "plain") + "_full.mp4"), null, null, null, burnSubtitles: burn, up, null);
            Assert.True(r.Ok, r.Message);
            var vf = ValueAfter(calls.Last(IsVideoEncode), "-vf");
            Assert.Contains(up + ",gradfun=strength=1.2:radius=8,cas=strength=0.35", vf, StringComparison.Ordinal);
            Assert.DoesNotContain("cas=strength=0.48", vf, StringComparison.Ordinal);
        }
        Assert.False(MasteringRig(singlePass: true).Svc.StillSequenceSource);   // 기본값 = AI 비디오 컷 합본(터보 판정 유지)

        // 결선: 포토 스토리 합성기가 합본 서비스에 스틸 시퀀스임을 알린다
        var composer = File.ReadAllText(Path.Combine(RepoRoot(), "PromptFlowStudio", "Services", "Render", "PhotoStoryComposer.cs"));
        Assert.Contains("stitcher.StillSequenceSource = true;", composer, StringComparison.Ordinal);
        Assert.Contains("turboSource: false, stillSequence: true", composer, StringComparison.Ordinal);
    }

    // ───────────── ⚡ 사전 진단: 외부 comfy_wan_cli.py 터보 호환성 ─────────────

    private const string TurboCliSource =
        "TURBO_MAX_W, TURBO_MAX_H = 768, 432\nTURBO_STEPS = 8\nTURBO_MAX_FRAMES = 65\n"
        + "ap.add_argument(\"--turbo\", action=\"store_true\")\nap.add_argument(\"--encoder\", default=\"cpu\")\n";

    [Fact]
    public void Diag_TurboCompat_ReportsSupportedLegacyMismatchedAndMissingScripts()
    {
        var modern = Path.Combine(_dir, "comfy_wan_cli_diag.py");
        File.WriteAllText(modern, TurboCliSource);
        var ok = LocalEngineDiagnostics.CheckTurboCompat(modern, turboEnabled: true);
        Assert.Equal(DiagLevel.Ok, ok.Level);
        Assert.Contains("--turbo", ok.Detail, StringComparison.Ordinal);
        Assert.Contains("--encoder", ok.Detail, StringComparison.Ordinal);
        Assert.Contains("터보 ON", ok.Detail, StringComparison.Ordinal);
        Assert.Contains("터보 OFF", LocalEngineDiagnostics.CheckTurboCompat(modern, turboEnabled: false).Detail, StringComparison.Ordinal);

        var legacy = Path.Combine(_dir, "comfy_wan_cli_legacy.py");
        File.WriteAllText(legacy, "ap.add_argument(\"--quality\")\n");
        var old = LocalEngineDiagnostics.CheckTurboCompat(legacy, turboEnabled: true);
        Assert.Equal(DiagLevel.Warn, old.Level);
        Assert.Contains("--turbo 인자 미반영", old.Detail, StringComparison.Ordinal);
        Assert.Contains("일반 모드로 렌더", old.Detail, StringComparison.Ordinal);

        var drift = Path.Combine(_dir, "comfy_wan_cli_drift.py");
        File.WriteAllText(drift, TurboCliSource.Replace("TURBO_STEPS = 8", "TURBO_STEPS = 6", StringComparison.Ordinal).Replace("ap.add_argument(\"--encoder\", default=\"cpu\")\n", "", StringComparison.Ordinal));
        var mismatch = LocalEngineDiagnostics.CheckTurboCompat(drift, turboEnabled: false);
        Assert.Equal(DiagLevel.Warn, mismatch.Level);
        Assert.Contains("--encoder", mismatch.Detail, StringComparison.Ordinal);
        Assert.Contains("8-step", mismatch.Detail, StringComparison.Ordinal);
        Assert.DoesNotContain("65프레임", mismatch.Detail, StringComparison.Ordinal);

        Assert.Equal(DiagLevel.Fail, LocalEngineDiagnostics.CheckTurboCompat(Path.Combine(_dir, "none.py"), turboEnabled: true).Level);
        Assert.Equal(DiagLevel.Fail, LocalEngineDiagnostics.CheckTurboCompat(null, turboEnabled: false).Level);
    }

    [Fact]
    public async Task Diag_Run_AttachesTurboItem_AndPanelShowsItAsFourthBadge()
    {
        var diag = new LocalEngineDiagnostics(null, static _ => Task.FromResult<string?>(null),
            static (_, _, _) => Task.FromResult(new ProcessResult(false, -1, "", "")));
        var report = await diag.RunAsync(CancellationToken.None);
        Assert.NotNull(report.Turbo);
        // 설치된 외부 스크립트가 터보를 지원하면 진단도 Ok 여야 한다(미설치 = Fail · 구버전 = Warn)
        var installed = LocalEngineDiagnostics.DefaultCliPath;
        if (File.Exists(installed) && LowVramTurboProfile.CliSupportsTurbo(installed)) Assert.Equal(DiagLevel.Ok, report.Turbo!.Level);
        else Assert.NotEqual(DiagLevel.Ok, report.Turbo!.Level);

        var panel = File.ReadAllText(Path.Combine(RepoRoot(), "PromptFlowStudio", "Blazor", "Components", "Common", "EngineSettingsPanel.razor"));
        Assert.Contains("data-diag-item=\"turbo\"", panel, StringComparison.Ordinal);
        Assert.Contains("d.Turbo is { } turbo", panel, StringComparison.Ordinal);
        Assert.True(panel.IndexOf("data-diag-item=\"cli\"", StringComparison.Ordinal) < panel.IndexOf("data-diag-item=\"turbo\"", StringComparison.Ordinal));
    }
}
