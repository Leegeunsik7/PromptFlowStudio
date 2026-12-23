using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PromptFlowStudio.Services.AI;
using PromptFlowStudio.Services.Engines;
using PromptFlowStudio.Services.Render;
using PromptFlowStudio.Services.SmartPublishing;
using PromptFlowStudio.Services.Storyboard;
using PromptFlowStudio.ViewModels;
using Xunit;

namespace PromptFlowStudio.Tests;

/// <summary>
/// 📸 포토 스토리 30차 — ① 📺 납품 게이트 트루 피크 판정(완성 파일 실측 &gt; −1.0 dBTP → '확인 필요') · 마스터 체인 끝 트루 피크 안전 리미터
/// ② 🔊 첫 본 렌더 전환 효과음 누락 차단(Openverse 캐시 없음 + 로컬 Sfx 없음 → 내장 합성 폴백) ③ 화면: 아웃트로 로고 지정 진입점 · 4칩 → 구분자 묶음.
/// 이 클래스는 가짜 실행기 · 순수 함수만 — 실 ffmpeg 실측은 <see cref="PhotoStoryThirtiethPassRealFfmpegTests"/>.
/// </summary>
[Trait("Category", "FastUnit")]
public sealed class PhotoStoryThirtiethPassTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pfs_photostory_30th_" + Guid.NewGuid().ToString("N"));

    public PhotoStoryThirtiethPassTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private string Media(string name)
    {
        var p = Path.Combine(_dir, name);
        File.WriteAllText(p, "media");
        return p;
    }

    private static readonly FfmpegRunner Runner = (_, args, _) =>
    {
        File.WriteAllText(args.ToArray()[^1], "out");
        return Task.FromResult(true);
    };

    private static readonly FfmpegProber Probe1080 = (_, _, _) => Task.FromResult<StitchProbe?>(new StitchProbe(1920, 1080, HasAudio: false, Fps: 24));

    private static Func<BrandOutro?, FFmpegVideoStitchService> Stitcher()
        => outro => new FFmpegVideoStitchService(() => "ffmpeg", Runner, Probe1080)
        {
            StreamSpecProber = static (_, _, _) => Task.FromResult<StitchStreamSpec?>(new StitchStreamSpec("h264", "yuv420p", null, 0, 0)),
            BrandOutroProvider = () => outro, OutroFontResolver = static () => null,
            SubtitlePostProcessorOverride = new PromptFlowStudio.Services.Export.SubtitlePostProcessor(Path.Combine(Path.GetTempPath(), "pfs_no_dict_" + Guid.NewGuid().ToString("N") + ".json")),
        };

    private static readonly PhotoStoryDeliveryExpectation Plain = new(Bgm: true, Subtitles: false, Outro: false, TransitionSfx: false, ClipAudio: false, 1920, 1080, 9.0);
    private static readonly VideoStitchResult MixedOk = new(true, false, "full.mp4", 1, "ok", BgmMixed: true);

    // ───────────── 1. 📺 트루 피크 게이트 ─────────────

    private const string EburSummary = "[Parsed_ebur128_0 @ 000001] Summary:\n\n  Integrated loudness:\n    I:         -14.3 LUFS\n    Threshold: -24.6 LUFS\n\n"
        + "  Loudness range:\n    LRA:         3.1 LU\n    Threshold: -34.6 LUFS\n    LRA low:   -16.2 LUFS\n    LRA high:  -13.1 LUFS\n\n  True peak:\n    Peak:       {0} dBFS\n";

    [Theory]
    [InlineData("-1.2", -1.2)]
    [InlineData("-0.3", -0.3)]
    [InlineData("0.9", 0.9)]
    public void ParseEbur128TruePeak_ReadsThePeakOfTheLastSummary(string text, double expected)
    {
        var stale = string.Format(CultureInfo.InvariantCulture, EburSummary, "-9.9");   // 앞선 요약(다른 스트림 · 이전 실행 로그)은 무시
        Assert.Equal(expected, PhotoStoryDeliveryGate.ParseEbur128TruePeak(stale + "\r\n" + string.Format(CultureInfo.InvariantCulture, EburSummary, text).Replace("\n", "\r\n")));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("frame=  10 fps=0.0 q=-0.0 size=N/A time=00:00:01.00")]                 // 요약 없음(오디오 없음 · 실패)
    [InlineData("Summary:\n  Integrated loudness:\n    I: -70.0 LUFS\n  True peak:\n    Peak: -inf dBFS\n")]   // 무음
    [InlineData("Summary:\n  True peak:\n    Peak: abc dBFS\n")]
    [InlineData("    Peak: -0.1 dBFS\nSummary:\n  Integrated loudness:\n    I: -14.0 LUFS\n")]   // 요약 앞의 값은 쓰지 않는다
    public void ParseEbur128TruePeak_ReturnsNull_WhenThereIsNoUsableValue(string? stderr)
        => Assert.Null(PhotoStoryDeliveryGate.ParseEbur128TruePeak(stderr));

    [Fact]
    public void Gate_DowngradesToCheckNeeded_WhenMeasuredTruePeakIsAboveMinusOne()
    {
        Assert.Equal(-1.0, PhotoStoryDeliveryGate.MaxTruePeakDb);
        var probe = new PhotoStoryDeliveryProbe(1920, 1080, HasAudio: true, 9.0);

        var hot = PhotoStoryDeliveryGate.Evaluate(Plain, MixedOk, probe with { TruePeakDb = -0.3 }, probeAttempted: true);
        Assert.Equal(PhotoStoryDeliveryIssue.TruePeakExceeded, hot.Issues);
        Assert.False(hot.IsDeliverable);
        Assert.StartsWith("⚠ 납품 전 확인 필요 — ", hot.SummaryKo);
        Assert.Contains("트루 피크 -0.3 dBTP(상한 −1.0 초과)", hot.SummaryKo);
        Assert.Equal(-0.3, hot.TruePeakDb);
        Assert.Equal(hot.SummaryKo, PhotoStoryDeliveryGate.Describe(hot.Issues, hot.Probed, hot.TruePeakDb));   // 화면 판정 칩 툴팁과 같은 문구
        Assert.Equal("⚠ 납품 전 확인 필요 — 트루 피크 상한 −1.0 dBTP 초과", PhotoStoryDeliveryGate.Describe(hot.Issues, probed: true));

        // 경계: 상한과 같으면 통과 · 바로 위는 결함
        Assert.True(PhotoStoryDeliveryGate.Evaluate(Plain, MixedOk, probe with { TruePeakDb = -1.0 }, true).IsDeliverable);
        Assert.False(PhotoStoryDeliveryGate.Evaluate(Plain, MixedOk, probe with { TruePeakDb = -0.9 }, true).IsDeliverable);
        var ok = PhotoStoryDeliveryGate.Evaluate(Plain, MixedOk, probe with { TruePeakDb = -1.6 }, true);
        Assert.True(ok.IsDeliverable, ok.SummaryKo);
        Assert.Equal(-1.6, ok.TruePeakDb);
        Assert.Equal("✅ 납품 검수 통과(요청 구성 · 완성 파일 실측 일치)", ok.SummaryKo);   // 통과 문구는 종전 그대로
    }

    [Fact]
    public void Gate_SkipsTheTruePeakVerdict_WhenItWasNotMeasured()
    {
        var probe = new PhotoStoryDeliveryProbe(1920, 1080, HasAudio: true, 9.0);
        var unmeasured = PhotoStoryDeliveryGate.Evaluate(Plain, MixedOk, probe, probeAttempted: true);     // 측정 실패 = null → 판정 생략(종전 판정 유지)
        Assert.True(unmeasured.IsDeliverable, unmeasured.SummaryKo);
        Assert.Null(unmeasured.TruePeakDb);

        // 오디오 스트림이 없으면 값이 있어도 쓰지 않는다(오디오 누락은 종전 AudioStreamMissing 이 판정)
        var silent = PhotoStoryDeliveryGate.Evaluate(Plain, MixedOk, new PhotoStoryDeliveryProbe(1920, 1080, HasAudio: false, 9.0) { TruePeakDb = 0.5 }, true);
        Assert.Equal(PhotoStoryDeliveryIssue.AudioStreamMissing, silent.Issues);
        Assert.Null(silent.TruePeakDb);

        // 실측을 하지 않는 경로(주입 실행기)는 프로브가 있어도 판정하지 않는다
        var notProbed = PhotoStoryDeliveryGate.Evaluate(Plain, MixedOk, probe with { TruePeakDb = 0.5 }, probeAttempted: false);
        Assert.True(notProbed.IsDeliverable);
        Assert.Null(notProbed.TruePeakDb);

        // 다른 결함과 함께 — 기존 문구 뒤에 붙는다
        var both = PhotoStoryDeliveryGate.Evaluate(Plain, MixedOk with { BgmMixed = false, AudioMuxed = true }, probe with { TruePeakDb = 0.2 }, true);
        Assert.Equal(PhotoStoryDeliveryIssue.BgmMissing | PhotoStoryDeliveryIssue.TruePeakExceeded, both.Issues);
        Assert.Equal("⚠ 납품 전 확인 필요 — 배경 음악 누락 · 트루 피크 0.2 dBTP(상한 −1.0 초과)", both.SummaryKo);
    }

    [Fact]
    public void MasterChain_EndsWithTheTruePeakGuard_OnEveryMasteredPath_IncludingTheBgmSwapAudioMaster()
    {
        const string guard = "alimiter=limit=0.75:attack=1:release=50:level=0";
        Assert.Equal(guard, FFmpegVideoStitchService.MasterTruePeakGuardFilter);
        Assert.Equal("loudnorm=I=-14:TP=-1.0:LRA=11", FFmpegVideoStitchService.LoudnessNormalizeFilter);   // 목표는 그대로(낮추면 2패스 선형 → 동적 전환으로 덕킹이 줄어든다)
        Assert.EndsWith(",aresample=44100," + guard, FFmpegVideoStitchService.MasterOutputChain);
        static string Graph(string[] a) => a[Array.IndexOf(a, "-filter_complex") + 1];

        // BGM 교체 재렌더가 쓰는 경로(번인 캐시 적중 → BGM 오디오 단독 마스터 → 무손실 먹스)
        var audioOnly = FFmpegVideoStitchService.BuildBgmAudioOnlyArgs("bgm.mp3", 9, 35, null, "o.m4a");
        Assert.EndsWith("," + guard + "[aout]", Graph(audioOnly));

        // 2패스 선형 정규화(본 렌더 기본)로 출력단을 바꿔도 안전 리미터가 남는다
        var m = new FFmpegVideoStitchService.LoudnessMeasurement(-20.1, -3.2, 6.5, -30.4, 0.1);
        var linear = Graph(FFmpegVideoStitchService.ApplyMeasuredLoudness(audioOnly, m));
        Assert.EndsWith(":linear=true,aresample=44100," + guard + "[aout]", linear);
        // 1차 측정 인자는 정규화 전 값을 재므로 안전 리미터를 넣지 않는다(측정값 불변)
        var measure = Graph(FFmpegVideoStitchService.BuildLoudnessMeasureArgs(audioOnly)!);
        Assert.DoesNotContain(guard, measure);

        // 효과음 3트랙 마스터 · 직렬 BGM 믹스
        var sfx = new FFmpegVideoStitchService.TransitionSfxPlan("w.wav", [3.0], 0.42, null);
        Assert.EndsWith("," + guard + "[aout]", Graph(FFmpegVideoStitchService.BuildMasterMixArgs("v.mp4", "bgm.mp3", sfx, 9, 35, false, "o.mp4", false, null)));
        Assert.EndsWith("," + guard + "[aout]", Graph(FFmpegVideoStitchService.BuildBgmMixArgs("v.mp4", "bgm.mp3", 9, 35, false, "o.mp4", false, null, masterLimiter: true)));
        // 리미터 없는 폴백 인자에는 없다(그 경로는 게이트 실측이 유일한 방어)
        Assert.DoesNotContain("alimiter", Graph(FFmpegVideoStitchService.BuildBgmMixArgs("v.mp4", "bgm.mp3", 9, 35, false, "o.mp4", legacyAmix: true)));
    }

    // ───────────── 2. 🔊 첫 본 렌더 전환 효과음 ─────────────

    [Fact]
    public void BuiltInTransitionSfx_IsAValidDeterministicWav_AndRepairsATruncatedFile()
    {
        var dir = Path.Combine(_dir, "sfx");
        var path = AudioSfxEngine.EnsureBuiltInTransitionSfx(dir);
        Assert.NotNull(path);
        Assert.Equal(Path.Combine(dir, AudioSfxEngine.BuiltInTransitionSfxFile), path);
        var wav = File.ReadAllBytes(path);
        var samples = ProceduralViralSoundFxSynthesizer.LengthSamples[(int)ViralSfxKind.Whoosh];
        Assert.Equal(44 + samples * 2, wav.Length);
        Assert.Equal("RIFF", System.Text.Encoding.ASCII.GetString(wav, 0, 4));
        Assert.Equal("WAVEfmt ", System.Text.Encoding.ASCII.GetString(wav, 8, 8));
        Assert.Equal(wav.Length - 8, BitConverter.ToInt32(wav, 4));
        Assert.Equal(1, BitConverter.ToInt16(wav, 20));                                   // PCM
        Assert.Equal(1, BitConverter.ToInt16(wav, 22));                                   // 모노
        Assert.Equal(ProceduralViralSoundFxSynthesizer.Fs, BitConverter.ToInt32(wav, 24));
        Assert.Equal(16, BitConverter.ToInt16(wav, 34));
        Assert.Equal(samples * 2, BitConverter.ToInt32(wav, 40));
        var peak = 0;
        for (var i = 44; i < wav.Length; i += 2) peak = Math.Max(peak, Math.Abs((int)BitConverter.ToInt16(wav, i)));
        Assert.InRange(peak, 8000, 23500);                                                // 무음이 아니고 클리핑도 없다(정규화 0.9 × 0.7)
        Assert.InRange(samples / (double)ProceduralViralSoundFxSynthesizer.Fs, AudioSfxEngine.TransitionMinClipSec, AudioSfxEngine.TransitionMaxClipSec);   // 배치 계획이 받는 길이

        var stamp = File.GetLastWriteTimeUtc(path);
        Assert.Equal(path, AudioSfxEngine.EnsureBuiltInTransitionSfx(dir));               // 이미 있으면 다시 쓰지 않는다
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(path));

        File.WriteAllBytes(path, wav.AsSpan(0, 100).ToArray());                           // 잘린 파일(쓰다 중단) → 다시 만든다
        Assert.Equal(path, AudioSfxEngine.EnsureBuiltInTransitionSfx(dir));
        Assert.Equal(wav, File.ReadAllBytes(path));                                       // 결정적 합성
        Assert.Single(Directory.GetFiles(dir));                                           // 임시 파일(.part) 잔존 없음
    }

    [Fact]
    public async Task ResolveOrBuiltIn_FillsTheFirstRunGap_ButKeepsLocalFilesFirst()
    {
        var dir = Path.Combine(_dir, "resolve");
        // 첫 실행 조건: Openverse 를 쓸 수 없고(캐시 없음 · 예산 초과와 같은 결과) 로컬 Sfx 폴더도 비어 있다
        Assert.Null(await AudioSfxEngine.ResolveTransitionSfxAsync(null, dir, static () => null));          // 종전 확보 = null(효과음 생략)
        var builtIn = await AudioSfxEngine.ResolveTransitionSfxOrBuiltInAsync(null, dir, static () => null);
        Assert.NotNull(builtIn);
        Assert.Equal(Path.Combine(dir, AudioSfxEngine.BuiltInTransitionSfxFile), builtIn.Path);
        Assert.True(File.Exists(builtIn.Path));
        Assert.Null(builtIn.Credit);                                                                         // 외부 출처 없음 → credits.md 기록 없음
        Assert.Equal("내장 합성 효과음", builtIn.Source);

        var local = Media("whoosh_local.wav");
        var picked = await AudioSfxEngine.ResolveTransitionSfxOrBuiltInAsync(null, dir, () => local);
        Assert.Equal(local, picked!.Path);                                                                   // 사용자 · 번들 효과음이 있으면 그쪽이 먼저

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => AudioSfxEngine.ResolveTransitionSfxOrBuiltInAsync(null, Path.Combine(_dir, "never"), static () => null, cts.Token));
        Assert.False(Directory.Exists(Path.Combine(_dir, "never")));                                         // 취소 뒤에는 만들지 않는다
    }

    [Fact]
    public async Task FirstMasterRender_CarriesTransitionSfx_WhenNoOpenverseCacheAndNoLocalFileExist()
    {
        async Task<(PhotoStoryResult Result, PhotoStoryDeliveryReport Delivery)> RenderAsync(string tag, Func<CancellationToken, Task<TransitionSfxClip?>> resolve)
        {
            using var vm = new PhotoStoryViewModel(new PhotoStoryService(() => "ffmpeg", Runner, Stitcher()), null, resolve);
            Assert.Equal(3, vm.AddPhotos([Media(tag + "0.jpg"), Media(tag + "1.jpg"), Media(tag + "2.jpg")]));
            vm.Project.AutoColorHarmonize = false;
            vm.Project.BrandOutro = false;
            vm.Project.BgmId = BuiltInBgmLibraryService.NoneId;
            vm.Project.TransitionSfx = true;
            vm.SetMotion(2, CinematicMotionPresets.WhipPan.Key);
            Assert.Equal(1, vm.WhipTransitionCount);
            var r = await vm.RenderAsync(Path.Combine(_dir, tag, "full.mp4"));   // 이 ViewModel 의 '첫' 본 렌더
            Assert.True(r!.Ok, r.Message);
            Assert.NotNull(vm.LastDelivery);
            return (r, vm.LastDelivery);
        }

        var sfxDir = Path.Combine(_dir, "first-run-cache");
        // 종전 확보기(Openverse 없음 · 로컬 없음) — 효과음 없이 끝나고 게이트가 누락으로 보고한다
        var before = await RenderAsync("old", ct => AudioSfxEngine.ResolveTransitionSfxAsync(null, sfxDir, static () => null, ct));
        Assert.True(before.Delivery.Issues.HasFlag(PhotoStoryDeliveryIssue.TransitionSfxMissing), before.Delivery.SummaryKo);
        Assert.DoesNotContain("🔊 전환 효과음", before.Result.Message);

        // 30차 기본 확보기 — 같은 조건의 첫 렌더에 내장 합성 효과음이 실린다
        var after = await RenderAsync("new", ct => AudioSfxEngine.ResolveTransitionSfxOrBuiltInAsync(null, sfxDir, static () => null, ct));
        Assert.Contains("🔊 전환 효과음 1곳", after.Result.Message);
        Assert.False(after.Delivery.Issues.HasFlag(PhotoStoryDeliveryIssue.TransitionSfxMissing), after.Delivery.SummaryKo);
        Assert.True(after.Delivery.IsDeliverable, after.Delivery.SummaryKo);
    }

    // ───────────── 3. 화면 결선(소스 가드) ─────────────

    private static string Root
    {
        get
        {
            var d = new DirectoryInfo(AppContext.BaseDirectory);
            while (d is not null && !File.Exists(Path.Combine(d.FullName, "CLAUDE.md"))) d = d.Parent;
            Assert.True(d is not null, "레포 루트(CLAUDE.md)를 찾을 수 없습니다.");
            return d!.FullName;
        }
    }

    [Fact]
    public void ViewModelDefault_UsesTheBuiltInFallbackResolver()
    {
        var vm = File.ReadAllText(Path.Combine(Root, "PromptFlowStudio", "ViewModels", "PhotoStoryViewModel.cs"));
        Assert.Contains("AudioSfxEngine.ResolveTransitionSfxOrBuiltInAsync(OpenverseSfxProvider.Shared, ct: ct)", vm);
        Assert.DoesNotContain("AudioSfxEngine.ResolveTransitionSfxAsync(OpenverseSfxProvider.Shared", vm);
    }

    [Fact]
    public void Page_OffersAnOutroLogoPicker_AndKeepsEachArrowWithItsChip()
    {
        var page = File.ReadAllText(Path.Combine(Root, "PromptFlowStudio", "Blazor", "Pages", "PhotoStory.razor"));
        // 🏁 로고 지정 진입점 · 지우기 · 상태 안내
        Assert.Contains("data-pst-outro-logo-pick=", page);
        Assert.Contains("@onclick=\"PickOutroLogo\"", page);
        Assert.Contains("@onclick=\"ClearOutroLogo\"", page);
        Assert.Contains("Vm.Project.OutroLogoPath = p;", page);
        Assert.Contains("OutroLogoHint(cfLogo)", page);
        // 판정 칩 툴팁 · 경고 줄에 실측 트루 피크가 실린다
        Assert.Contains("PhotoStoryDeliveryGate.Describe(delivery.Issues, delivery.Probed, delivery.TruePeakDb)", page);

        // 4칩: → 3개가 전부 '뒤따르는 칩' 과 같은 묶음 안(묶음 밖에 홀로 선 → 없음) · 묶음은 줄바꿈하지 않는다
        var open = "<span class=\"pst-chip-step\">";
        var arrow = "<span class=\"pst-chip-arrow\" aria-hidden=\"true\">→</span>";
        var steps = page.Split(open);
        Assert.Equal(4, steps.Length);                                                   // 묶음 3개
        Assert.DoesNotContain(arrow, steps[0]);                                          // 첫 묶음 앞(판정 칩 주변)에는 화살표 없음
        string[] order = ["data-pst-chip=\"cache\"", "data-pst-chip=\"frames\"", "data-pst-chip=\"depth\""];
        for (var i = 1; i < steps.Length; i++)
        {
            var a = steps[i].IndexOf(arrow, StringComparison.Ordinal);
            var c = steps[i].IndexOf(order[i - 1], StringComparison.Ordinal);
            Assert.True(a >= 0 && c > a, "묶음 " + i + " 에 → 와 칩이 순서대로 있어야 합니다.");
            Assert.Equal(a, steps[i].LastIndexOf(arrow, StringComparison.Ordinal));      // 묶음당 화살표 1개
        }
        Assert.Contains(".pst-chip-step{display:inline-flex; align-items:center; gap:6px; flex-wrap:nowrap; min-width:0; max-width:100%}", page);
        Assert.Contains(".pst-chip-step .pst-chip{min-width:0; flex:0 1 auto}", page);   // 긴 값은 칩 안에서 줄바꿈(묶음이 넘치지 않게)
        Assert.Contains(".pst-chip-arrow{display:none}", page);                          // 720px 이하 분기는 종전 그대로
    }
}

/// <summary>
/// 📺 30차 실 ffmpeg 실측(없으면 생략 · <c>PFS_FFMPEG</c> 로 경로 지정) — 과도음이 큰 BGM(킥 드럼형)을 마스터 체인으로 믹싱한 완성 파일의 트루 피크.
/// 실측(이 PC · ffmpeg 9.0.2 · AAC 192k): 종전 체인은 1패스 −0.3 / 2패스 0.0 dBTP 로 상한 초과 → 출력단 안전 리미터 뒤 −1.3 / −1.4 dBTP(셸 실측).
/// 잡음 버스트처럼 극단적인 소스는 안전 리미터 뒤에도 넘을 수 있다 — 그 경우를 게이트가 '확인 필요' 로 잡는지도 여기서 고정한다(리미터 없는 폴백 믹스로 재현).
/// </summary>
[Trait("Category", "FastUnit")]
[Collection("SerialHeavyFfmpeg")]
public sealed class PhotoStoryThirtiethPassRealFfmpegTests : IDisposable
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pfs_photostory_30th_real_" + Guid.NewGuid().ToString("N"));
    private readonly Xunit.Abstractions.ITestOutputHelper _output;

    public PhotoStoryThirtiethPassRealFfmpegTests(Xunit.Abstractions.ITestOutputHelper output)
    {
        _output = output;
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static string? Ffmpeg()
    {
        if (Environment.GetEnvironmentVariable("PFS_FFMPEG") is { Length: > 0 } env && File.Exists(env)) return env;
        return CliPathResolver.GetExecutablePath("ffmpeg", "ffmpeg.exe");
    }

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

    private const double Seconds = 12;
    /// <summary>킥 드럼형(0.5초마다 60Hz 감쇠 사인 + 짧은 잡음 어택) — 평균 음량에 비해 피크가 커서 정규화 뒤 리미터가 실제로 걸린다.</summary>
    private const string KickExpr = "0.95*sin(2*PI*60*t)*exp(-9*mod(t,0.5))+0.5*random(0)*exp(-60*mod(t,0.5))";
    /// <summary>교체용 BGM(플럭 음형) — 피크 여유가 큰 평범한 소스.</summary>
    private const string PluckExpr = "0.8*sin(2*PI*(220+110*floor(mod(2*t,4)))*t)*exp(-6*mod(t,0.5))+0.3*random(1)*exp(-80*mod(t,0.25))";

    private async Task<string> MakeAsync(string ff, string name, string[] input, params string[] encode)
    {
        var path = Path.Combine(_dir, name);
        var r = await RunAsync(ff, ["-y", "-hide_banner", "-loglevel", "error", .. input, .. encode, path]);
        Assert.True(r.Code == 0 && File.Exists(path), r.Err);
        return path;
    }

    private Task<string> BgmAsync(string ff, string name, string expr)
        => MakeAsync(ff, name, ["-f", "lavfi", "-i", "aevalsrc='" + expr + "':s=44100:d=" + Seconds.ToString(Inv) + ":c=stereo"], "-c:a", "pcm_s16le");

    /// <summary>실 ffmpeg 2패스 — 1차 측정(<see cref="FFmpegVideoStitchService.BuildLoudnessMeasureArgs"/>) → 선형 정규화 인자. 측정 실패는 단언 실패.</summary>
    private static async Task<string[]> TwoPassAsync(string ff, string[] mixArgs)
    {
        var measureArgs = FFmpegVideoStitchService.BuildLoudnessMeasureArgs(mixArgs);
        Assert.NotNull(measureArgs);
        var measured = await RunAsync(ff, measureArgs);
        Assert.True(measured.Code == 0, measured.Err);
        var m = FFmpegVideoStitchService.ParseLoudnormJson(measured.Err);
        Assert.NotNull(m);
        return FFmpegVideoStitchService.ApplyMeasuredLoudness(mixArgs, m);
    }

    [Fact]
    [Trait("Speed", "Slow")]
    public async Task RealFfmpeg_MasteredBgmMix_StaysAtOrBelowMinusOneTruePeak_AlsoAfterABgmSwap_AndTheGateFlagsAnUnlimitedMix()
    {
        var ff = Ffmpeg();
        if (ff is null) return;   // ffmpeg 부재 환경은 생략
        var video = await MakeAsync(ff, "silent.mp4", ["-f", "lavfi", "-i", "color=c=gray:s=320x180:r=24:d=" + Seconds.ToString(Inv)], "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p");
        var kick = await BgmAsync(ff, "kick.wav", KickExpr);
        var pluck = await BgmAsync(ff, "pluck.wav", PluckExpr);
        var expected = new PhotoStoryDeliveryExpectation(Bgm: true, Subtitles: false, Outro: false, TransitionSfx: false, ClipAudio: false, 320, 180, Seconds);
        var stitch = new VideoStitchResult(true, false, "x", 1, "ok", BgmMixed: true);

        async Task<PhotoStoryDeliveryReport> MixAndJudgeAsync(string tag, string bgm, bool mastered, bool twoPass)
        {
            var output = Path.Combine(_dir, tag + ".mp4");
            var args = FFmpegVideoStitchService.BuildBgmMixArgs(video, bgm, Seconds, StitchBgm.MaxVolumePct, videoHasAudio: false, output, legacyAmix: false, duckWindows: null, masterLimiter: mastered);
            if (twoPass) args = await TwoPassAsync(ff, args);
            var run = await RunAsync(ff, args);
            Assert.True(run.Code == 0 && File.Exists(output), run.Err);
            var probe = await PhotoStoryDeliveryGate.ProbeFileAsync(ff, output);
            Assert.NotNull(probe);
            Assert.True(probe.HasAudio);
            Assert.True(probe.TruePeakDb.HasValue, tag + ": 트루 피크를 실측하지 못했습니다.");   // 게이트가 실제로 잰다(판정 생략이 아님)
            var report = PhotoStoryDeliveryGate.Evaluate(expected, stitch, probe, probeAttempted: true);
            _output.WriteLine(tag + " TP=" + probe.TruePeakDb.Value.ToString("0.0", Inv) + " dBTP → " + report.SummaryKo);
            return report;
        }

        // ① 첫 본 렌더(2패스 선형) · 프리뷰/측정 실패 폴백(1패스) — 과도음이 큰 BGM 도 상한 아래
        foreach (var twoPass in new[] { true, false })
        {
            var first = await MixAndJudgeAsync("kick_" + (twoPass ? "2pass" : "1pass"), kick, mastered: true, twoPass);
            Assert.True(first.TruePeakDb <= PhotoStoryDeliveryGate.MaxTruePeakDb, "TP " + first.TruePeakDb!.Value.ToString("0.0", Inv));
            Assert.True(first.IsDeliverable, first.SummaryKo);
        }

        // ② BGM 교체 재렌더 — 다른 음원으로 같은 체인을 다시 돌려도 상한 아래
        var swapped = await MixAndJudgeAsync("swap_pluck", pluck, mastered: true, twoPass: true);
        Assert.True(swapped.TruePeakDb <= PhotoStoryDeliveryGate.MaxTruePeakDb, "TP " + swapped.TruePeakDb!.Value.ToString("0.0", Inv));
        Assert.True(swapped.IsDeliverable, swapped.SummaryKo);

        // ③ 리미터 · 정규화 없는 폴백 믹스(구버전 ffmpeg 폴백 경로와 같은 인자) — 상한 초과 → '납품 가능' 이 아니라 '확인 필요'
        var hot = await MixAndJudgeAsync("kick_unlimited", kick, mastered: false, twoPass: false);
        Assert.True(hot.TruePeakDb > PhotoStoryDeliveryGate.MaxTruePeakDb, "TP " + hot.TruePeakDb!.Value.ToString("0.0", Inv));
        Assert.Equal(PhotoStoryDeliveryIssue.TruePeakExceeded, hot.Issues);
        Assert.False(hot.IsDeliverable);
        Assert.StartsWith("⚠ 납품 전 확인 필요 — 트루 피크 ", hot.SummaryKo);
    }

    [Fact]
    [Trait("Speed", "Slow")]
    public async Task RealFfmpeg_BuiltInTransitionSfx_DecodesAsAudio()
    {
        var ff = Ffmpeg();
        if (ff is null) return;
        var path = AudioSfxEngine.EnsureBuiltInTransitionSfx(Path.Combine(_dir, "sfx"));
        Assert.NotNull(path);
        var r = await RunAsync(ff, ["-hide_banner", "-nostats", "-i", path, "-af", "volumedetect", "-f", "null", "-"]);
        Assert.True(r.Code == 0, r.Err);
        Assert.Contains("pcm_s16le", r.Err);
        Assert.Contains("48000 Hz", r.Err);
        var at = r.Err.IndexOf("max_volume:", StringComparison.Ordinal);
        Assert.True(at >= 0, r.Err);
        var text = r.Err[(at + "max_volume:".Length)..].TrimStart();
        Assert.True(double.TryParse(text[..text.IndexOf(' ')], NumberStyles.Float, Inv, out var maxDb));
        Assert.InRange(maxDb, -9.0, -2.5);   // 들리는 음량 · 클리핑 여유(0.9 × 0.7 ≈ −4 dBFS)
    }
}
