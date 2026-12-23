using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PromptFlowStudio.Services.AI;
using PromptFlowStudio.Services.Export;
using PromptFlowStudio.Services.Render;
using Xunit;

namespace PromptFlowStudio.Tests;

/// <summary>
/// 📺 EBU R128(−14 LUFS) 라우드니스 정규화 · 🌈 gradfun + 🔬 cas 적응형 화질 · 🎙 2.2kHz 대사 대역 EQ 덕킹 ·
/// 🧪 원자적 합본 샌드박스(TS 세그먼트·중간 오디오 믹스 = 전용 세션 디렉터리 · 모든 종료 경로 정리) 회귀 잠금.
/// </summary>
[Trait("Category", "FastUnit")]
public sealed class MasteringLoudnessEqSandboxTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pfs_master_" + Guid.NewGuid().ToString("N"));

    public MasteringLoudnessEqSandboxTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private string Cut(string name)
    {
        var p = Path.Combine(_dir, name);
        File.WriteAllText(p, "v");
        return p;
    }

    private static string Graph(string[] args) => args[Array.IndexOf(args, "-filter_complex") + 1];

    private static readonly FfmpegProber Probe1080 = (_, _, _) => Task.FromResult<StitchProbe?>(new StitchProbe(1920, 1080, HasAudio: false, Fps: 24));
    private static readonly FFmpegVideoStitchService.FfmpegStreamSpecProber StandardSpec =
        (_, _, _) => Task.FromResult<StitchStreamSpec?>(new StitchStreamSpec("h264", "yuv420p", null, 0, 0));

    private FFmpegVideoStitchService Service(FfmpegRunner runner) => new(() => "ffmpeg", runner, Probe1080)
    {
        StreamSpecProber = StandardSpec,
        SubtitlePostProcessorOverride = new SubtitlePostProcessor(Path.Combine(_dir, "no-dict.json")),
    };

    // ───────────── 1. 방송 표준 라우드니스 · 적응형 화질 필터 ─────────────

    [Fact]
    public void MasteringConstants_AreBroadcastTargets_AndOutputChainEndsAt44100()
    {
        Assert.Equal("loudnorm=I=-14:TP=-1.0:LRA=11", FFmpegVideoStitchService.LoudnessNormalizeFilter);
        Assert.Equal("gradfun=strength=1.2:radius=8", FFmpegVideoStitchService.DebandFilter);
        Assert.Equal("cas=strength=0.35", FFmpegVideoStitchService.AdaptiveSharpenFilter);
        Assert.Equal("gradfun=strength=1.2:radius=8,cas=strength=0.35", FFmpegVideoStitchService.AdaptiveQualityChain);
        // 리미터(피크 안전망) → loudnorm → 표준 샘플레이트 복원(loudnorm 내부 192kHz 가 AAC 출력으로 새지 않게)
        // 📺 30차 — 끝에 트루 피크 안전 리미터(AAC 오버슈트 마진 · loudnorm 목표는 그대로 → 2패스 선형 판정 불변)
        Assert.Equal(FFmpegVideoStitchService.MasterLimiterFilter + ",loudnorm=I=-14:TP=-1.0:LRA=11,aresample=44100," + FFmpegVideoStitchService.MasterTruePeakGuardFilter, FFmpegVideoStitchService.MasterOutputChain);
    }

    [Fact]
    public void BuildMasteringVideoFilter_AppendsDebandThenSharpen_OnlyToMasterFinishChains()
    {
        var master = new StoryboardStitchService(PromptFlowStudio.Services.Engines.SystemProcessRunner.Shared) { Upscale1080 = true, CinematicGrading = true };
        var extras = master.BuildExtrasVideoFilter(8)!;
        var combined = FFmpegVideoStitchService.BuildMasteringVideoFilter(extras);

        Assert.Equal(extras + ",gradfun=strength=1.2:radius=8,cas=strength=0.35", combined);
        Assert.True(combined.IndexOf(StoryboardStitchService.UpscaleFilter, StringComparison.Ordinal) < combined.IndexOf("gradfun", StringComparison.Ordinal));
        Assert.True(combined.IndexOf("gradfun", StringComparison.Ordinal) < combined.IndexOf("cas=", StringComparison.Ordinal));   // 밴딩 제거 → 선명화
        Assert.Equal(combined, FFmpegVideoStitchService.BuildMasteringVideoFilter(combined));                                       // 멱등(중복 결합 없음)

        Assert.Equal(StoryboardStitchService.GradingFilter + "," + FFmpegVideoStitchService.AdaptiveQualityChain, FFmpegVideoStitchService.BuildMasteringVideoFilter(StoryboardStitchService.GradingFilter));
        Assert.Equal(FFmpegVideoStitchService.AdaptiveQualityChain, FFmpegVideoStitchService.BuildMasteringVideoFilter(null));
        Assert.Equal(FFmpegVideoStitchService.AdaptiveQualityChain, FFmpegVideoStitchService.BuildMasteringVideoFilter("  "));
        // 마스터 마감이 아닌 단순 필터(워터마크 크롭만)는 건드리지 않는다
        Assert.Equal(StoryboardStitchService.WatermarkCropFilter, FFmpegVideoStitchService.BuildMasteringVideoFilter(StoryboardStitchService.WatermarkCropFilter));
    }

    [Fact]
    public async Task StitchCutsAsync_MasterVideoPass_CarriesAdaptiveQualityChain_WhileBareCropStaysUntouched()
    {
        var cuts = new[] { new StitchCut(Cut("a.mp4"), 2, null), new StitchCut(Cut("b.mp4"), 2, null) };
        var extras = StoryboardStitchService.UpscaleFilter + ",setsar=1," + StoryboardStitchService.GradingFilter;

        var calls = new List<string[]>();
        var r = await Service(Record(calls)).StitchCutsAsync(cuts, Path.Combine(_dir, "m_full.mp4"), null, null, null, false, extras);
        Assert.True(r.Ok, r.Message);
        var pass = Assert.Single(calls, a => a[^1].EndsWith(FFmpegVideoStitchService.CropTempSuffix, StringComparison.Ordinal));
        Assert.Equal(extras + ",gradfun=strength=1.2:radius=8,cas=strength=0.35", pass[Array.IndexOf(pass, "-vf") + 1]);

        calls.Clear();
        r = await Service(Record(calls)).StitchCutsAsync(cuts, Path.Combine(_dir, "c_full.mp4"), null, null, null, false, watermarkCrop: true);
        Assert.True(r.Ok, r.Message);
        pass = Assert.Single(calls, a => a[^1].EndsWith(FFmpegVideoStitchService.CropTempSuffix, StringComparison.Ordinal));
        Assert.Equal(StoryboardStitchService.WatermarkCropFilter, pass[Array.IndexOf(pass, "-vf") + 1]);
    }

    // ───────────── 2. 대사 대역 EQ 덕킹 ─────────────

    [Fact]
    public void BuildDuckEqFilter_Cuts2200HzBy6dB_OnlyInsideSubtitleWindows()
    {
        var w = new[] { new AudioDuckWindow(0, 3), new AudioDuckWindow(5.25, 8.5), new AudioDuckWindow(9, 9), new AudioDuckWindow(double.NaN, 2) };

        Assert.Equal("equalizer=f=2200:t=q:w=1.2:g=-6:enable='between(t,0,3)+between(t,5.25,8.5)'", FFmpegVideoStitchService.BuildDuckEqFilter(w));
        Assert.Null(FFmpegVideoStitchService.BuildDuckEqFilter(null));
        Assert.Null(FFmpegVideoStitchService.BuildDuckEqFilter(Array.Empty<AudioDuckWindow>()));
        Assert.Null(FFmpegVideoStitchService.BuildDuckEqFilter(new[] { new AudioDuckWindow(4, 4) }));      // 길이 0 구간뿐
        Assert.Equal((2200, 1.2, -6.0), (FFmpegVideoStitchService.DuckEqFrequencyHz, FFmpegVideoStitchService.DuckEqQ, FFmpegVideoStitchService.DuckEqGainDb));

        // 체인 = EQ → 전체 볼륨(같은 구간) · 구간 없으면 둘 다 없음
        var chain = FFmpegVideoStitchService.BuildDuckChain(w)!;
        Assert.Equal(FFmpegVideoStitchService.BuildDuckEqFilter(w) + "," + FFmpegVideoStitchService.BuildDuckVolumeFilter(w), chain);
        Assert.Null(FFmpegVideoStitchService.BuildDuckChain(null));
    }

    [Fact]
    public void BgmAndMasterMixArgs_PutEqAndVolumeDuckOnBgmTrackOnly_ThenLimiterAndLoudnorm_LegacyOverloadsStayPlain()
    {
        var w = new[] { new AudioDuckWindow(1, 4) };
        const string eq = "equalizer=f=2200:t=q:w=1.2:g=-6:enable='between(t,1,4)'";

        var g = Graph(FFmpegVideoStitchService.BuildBgmMixArgs("v.mp4", "b.mp3", 8, 50, videoHasAudio: true, "o.mp4", legacyAmix: false, w, masterLimiter: true));
        var bgm = g[..g.IndexOf("[bgm]", StringComparison.Ordinal)];
        var orig = g[g.IndexOf("[0:a]", StringComparison.Ordinal)..g.IndexOf("[orig];", StringComparison.Ordinal)];
        Assert.Contains(eq + ",volume='1-0.602*clip(", bgm);                                 // 페이드 → EQ → 전체 −8dB
        Assert.True(bgm.IndexOf("afade=t=out", StringComparison.Ordinal) < bgm.IndexOf("equalizer=", StringComparison.Ordinal));
        Assert.DoesNotContain("equalizer", orig);                                            // 대사/원본 트랙의 2.2kHz 는 그대로
        Assert.EndsWith("[mix];[mix]" + FFmpegVideoStitchService.MasterOutputChain + "[aout]", g);
        Assert.Equal(1, Count(g, "loudnorm="));
        Assert.True(g.IndexOf("alimiter=", StringComparison.Ordinal) < g.IndexOf("loudnorm=", StringComparison.Ordinal));

        // 구간이 없으면 EQ·덕킹은 없고 출력단 정규화만
        var noDuck = Graph(FFmpegVideoStitchService.BuildBgmMixArgs("v.mp4", "b.mp3", 8, 50, true, "o.mp4", false, null, masterLimiter: true));
        Assert.DoesNotContain("equalizer", noDuck);
        Assert.EndsWith(FFmpegVideoStitchService.MasterOutputChain + "[aout]", noDuck);

        // 종전(폴백) 인자 = 마스터링 없음 — 구버전 ffmpeg 재시도 경로가 그대로 통과해야 한다
        foreach (var plain in new[]
        {
            Graph(FFmpegVideoStitchService.BuildBgmMixArgs("v.mp4", "b.mp3", 8, 50, true, "o.mp4")),
            Graph(FFmpegVideoStitchService.BuildBgmMixArgs("v.mp4", "b.mp3", 8, 50, true, "o.mp4", legacyAmix: true)),
            Graph(FFmpegVideoStitchService.BuildBgmMixArgs("v.mp4", "b.mp3", 8, 50, true, "o.mp4", false, w, masterLimiter: false)),
        })
        {
            Assert.DoesNotContain("equalizer", plain);
            Assert.DoesNotContain("loudnorm", plain);
            Assert.DoesNotContain("alimiter", plain);
        }

        // 3트랙(원본 · BGM · 효과음) 마스터 믹스도 같은 규칙
        var plan = new FFmpegVideoStitchService.TransitionSfxPlan("whoosh.wav", new[] { 3.0 }, 0.6, null);
        var m = Graph(FFmpegVideoStitchService.BuildMasterMixArgs("v.mp4", "b.mp3", plan, 9, 40, true, "o.mp4", false, w));
        var mBgm = m[m.IndexOf("[1:a]", StringComparison.Ordinal)..m.IndexOf("[bgm];", StringComparison.Ordinal)];
        var mSfx = m[m.IndexOf("[2:a]", StringComparison.Ordinal)..m.IndexOf("[sfx];", StringComparison.Ordinal)];
        Assert.Contains(eq, mBgm);
        Assert.DoesNotContain("equalizer", mSfx);
        Assert.EndsWith("normalize=0," + FFmpegVideoStitchService.MasterOutputChain + "[aout]", m);
    }

    [Fact]
    public async Task StitchCutsAsync_SubtitleCut_DucksBgmWithEq_OverExactlyThatCutWindow()
    {
        var cuts = new[] { new StitchCut(Cut("s1.mp4"), 3, null, Caption: "첫 자막"), new StitchCut(Cut("s2.mp4"), 3, null), new StitchCut(Cut("s3.mp4"), 2, null, Caption: "끝 자막") };
        var bgm = Path.Combine(_dir, "bgm.mp3");
        File.WriteAllText(bgm, "a");
        var calls = new List<string[]>();

        var r = await Service(Record(calls)).StitchCutsAsync(cuts, Path.Combine(_dir, "eq_full.mp4"), null, new SubtitleGeneratorService(), new StitchBgm(bgm, 40), burnSubtitles: true);

        Assert.True(r.Ok && r.BgmMixed, r.Message);
        // 무음 합본 + 자막 번인 → ⚡ BGM 오디오 단독 마스터가 번인과 병렬(같은 그래프) 후 무손실 먹스
        var mix = Assert.Single(calls, a => a[^1].EndsWith(FFmpegVideoStitchService.BgmAudioTempSuffix, StringComparison.Ordinal));
        Assert.Single(calls, a => a[^1].EndsWith(FFmpegVideoStitchService.BgmMuxTempSuffix, StringComparison.Ordinal));
        Assert.DoesNotContain(calls, a => a[^1].EndsWith(FFmpegVideoStitchService.BgmTempSuffix, StringComparison.Ordinal));
        Assert.Contains("equalizer=f=2200:t=q:w=1.2:g=-6:enable='between(t,0,3)+between(t,6,8)'", Graph(mix));   // 자막 있는 컷 1·3 구간만
        Assert.EndsWith(FFmpegVideoStitchService.MasterOutputChain + "[aout]", Graph(mix));
        Assert.Contains("BGM 덕킹 −8dB + 리미터", r.Message);
    }

    // ───────────── 3. 2패스 선형 라우드니스(덕킹 보존) ─────────────

    private const string LoudnormStderr = """
        Input #0, mov,mp4,m4a,3gp,3g2,mj2, from 'x.mp4':
          Stream #0:0: Video: h264 { not json }
        [Parsed_loudnorm_3 @ 000001]
        {
        	"input_i" : "-23.47",
        	"input_tp" : "-6.02",
        	"input_lra" : "7.80",
        	"input_thresh" : "-33.91",
        	"output_i" : "-14.21",
        	"output_tp" : "-1.00",
        	"output_lra" : "6.10",
        	"output_thresh" : "-24.62",
        	"normalization_type" : "dynamic",
        	"target_offset" : "0.21"
        }
        """;

    [Fact]
    public void LoudnessTwoPass_ParsesMeasurement_BuildsMeasureArgs_AndRewritesOnlyTheOutputStage()
    {
        var m = FFmpegVideoStitchService.ParseLoudnormJson(LoudnormStderr)!;
        Assert.Equal((-23.47, -6.02, 7.8, -33.91, 0.21), (m.InputI, m.InputTp, m.InputLra, m.InputThresh, m.TargetOffset));
        Assert.Null(FFmpegVideoStitchService.ParseLoudnormJson(null));
        Assert.Null(FFmpegVideoStitchService.ParseLoudnormJson("no json here"));
        Assert.Null(FFmpegVideoStitchService.ParseLoudnormJson("{ \"input_i\" : \"-inf\", \"input_tp\" : \"-inf\", \"input_lra\" : \"0.00\", \"input_thresh\" : \"-70.00\", \"target_offset\" : \"inf\" }"));   // 무음
        Assert.Null(FFmpegVideoStitchService.ParseLoudnormJson("{ \"input_i\" : \"-20\" }"));               // 필드 누락
        Assert.Null(FFmpegVideoStitchService.ParseLoudnormJson("{ broken"));

        Assert.Equal("loudnorm=I=-14:TP=-1.0:LRA=11:measured_I=-23.47:measured_TP=-6.02:measured_LRA=7.8:measured_thresh=-33.91:offset=0.21:linear=true",
            FFmpegVideoStitchService.BuildLinearLoudnessFilter(m));

        var mix = FFmpegVideoStitchService.BuildBgmMixArgs("v.mp4", "b.mp3", 8, 50, true, "o.bgm.mp4", false, new[] { new AudioDuckWindow(0, 3) }, masterLimiter: true);
        var measure = FFmpegVideoStitchService.BuildLoudnessMeasureArgs(mix)!;
        Assert.Equal("info", measure[Array.IndexOf(measure, "-loglevel") + 1]);                             // 측정 JSON 은 info 로그
        Assert.EndsWith(FFmpegVideoStitchService.MasterLimiterFilter + ",loudnorm=I=-14:TP=-1.0:LRA=11:print_format=json[aout]", Graph(measure));
        Assert.StartsWith(Graph(mix)[..Graph(mix).IndexOf("[mix];[mix]", StringComparison.Ordinal)], Graph(measure));   // 같은 믹스를 잰다
        Assert.Equal(new[] { "-map", "[aout]", "-vn", "-t", "8", "-nostats", "-f", "null", "-" }, measure[(Array.IndexOf(measure, "-filter_complex") + 2)..]);
        Assert.DoesNotContain("o.bgm.mp4", measure);                                                        // 측정은 파일을 만들지 않는다

        var applied = FFmpegVideoStitchService.ApplyMeasuredLoudness(mix, m);
        Assert.EndsWith(FFmpegVideoStitchService.MasterLimiterFilter + "," + FFmpegVideoStitchService.BuildLinearLoudnessFilter(m) + ",aresample=44100," + FFmpegVideoStitchService.MasterTruePeakGuardFilter + "[aout]", Graph(applied));
        Assert.Equal(mix.Length, applied.Length);
        for (var i = 0; i < mix.Length; i++) if (mix[i] != Graph(mix)) Assert.Equal(mix[i], applied[i]);     // 그래프 출력단 외에는 동일
        Assert.NotSame(mix, applied);

        // 마스터 출력단이 없는 종전 인자는 측정 대상이 아니다
        var plain = FFmpegVideoStitchService.BuildBgmMixArgs("v.mp4", "b.mp3", 8, 50, true, "o.mp4");
        Assert.Null(FFmpegVideoStitchService.BuildLoudnessMeasureArgs(plain));
        Assert.Equal(plain, FFmpegVideoStitchService.ApplyMeasuredLoudness(plain, m));
    }

    [Fact]
    public async Task StitchCutsAsync_WithLoudnessProber_MixesWithLinearGain_AndFallsBackToSinglePassWhenMeasurementFails()
    {
        var cuts = new[] { new StitchCut(Cut("l1.mp4"), 3, null), new StitchCut(Cut("l2.mp4"), 3, null) };
        var bgm = Path.Combine(_dir, "l.mp3");
        File.WriteAllText(bgm, "a");
        var measured = new FFmpegVideoStitchService.LoudnessMeasurement(-20.5, -3.2, 5, -30.6, 0.1);
        string[]? probed = null;

        var calls = new List<string[]>();
        var svc = new FFmpegVideoStitchService(() => "ffmpeg", Record(calls), Probe1080)
        {
            LoudnessProber = (_, a, _) => { probed = a.ToArray(); return Task.FromResult<FFmpegVideoStitchService.LoudnessMeasurement?>(measured); },
        };
        var r = await svc.StitchCutsAsync(cuts, Path.Combine(_dir, "lin_full.mp4"), null, null, new StitchBgm(bgm, 40));
        Assert.True(r.Ok && r.BgmMixed, r.Message);
        Assert.NotNull(probed);
        Assert.Contains("print_format=json", Graph(probed!));
        var mix = Assert.Single(calls, a => a[^1].EndsWith(FFmpegVideoStitchService.BgmTempSuffix, StringComparison.Ordinal));
        Assert.Contains("measured_I=-20.5:measured_TP=-3.2:measured_LRA=5:measured_thresh=-30.6:offset=0.1:linear=true,aresample=44100," + FFmpegVideoStitchService.MasterTruePeakGuardFilter + "[aout]", Graph(mix));

        // 측정 실패(null) · 측정기 예외 → 단일 패스 loudnorm 으로 계속(합본은 성공)
        foreach (var prober in new FFmpegVideoStitchService.FfmpegLoudnessProber[]
        {
            (_, _, _) => Task.FromResult<FFmpegVideoStitchService.LoudnessMeasurement?>(null),
            (_, _, _) => throw new IOException("probe failed"),
        })
        {
            calls.Clear();
            svc = new FFmpegVideoStitchService(() => "ffmpeg", Record(calls), Probe1080) { LoudnessProber = prober };
            r = await svc.StitchCutsAsync(cuts, Path.Combine(_dir, "dyn_full.mp4"), null, null, new StitchBgm(bgm, 40));
            Assert.True(r.Ok && r.BgmMixed, r.Message);
            mix = Assert.Single(calls, a => a[^1].EndsWith(FFmpegVideoStitchService.BgmTempSuffix, StringComparison.Ordinal));
            Assert.EndsWith(FFmpegVideoStitchService.MasterOutputChain + "[aout]", Graph(mix));
            Assert.DoesNotContain("linear=true", Graph(mix));
        }
    }

    // ───────────── 4. 원자적 합본 샌드박스 ─────────────

    private static int Count(string haystack, string needle)
    {
        var n = 0;
        for (var i = haystack.IndexOf(needle, StringComparison.Ordinal); i >= 0; i = haystack.IndexOf(needle, i + needle.Length, StringComparison.Ordinal)) n++;
        return n;
    }

    private static FfmpegRunner Record(List<string[]> calls, Func<string[], bool>? fail = null) => (_, args, _) =>
    {
        var a = args.ToArray();
        lock (calls) calls.Add(a);
        if (fail is not null && fail(a)) return Task.FromResult(false);
        File.WriteAllText(a[^1], "out");
        return Task.FromResult(true);
    };

    private static bool IsIntermediate(string path)
        => path.EndsWith(MotionFilterCompiler.SegmentExtension, StringComparison.Ordinal) || path.EndsWith(".concat.txt", StringComparison.Ordinal)
        || path.EndsWith(FFmpegVideoStitchService.BgmTempSuffix, StringComparison.Ordinal) || path.EndsWith(FFmpegVideoStitchService.MuxTempSuffix, StringComparison.Ordinal);

    /// <summary>호출 인자에서 중간 산출물(TS 세그먼트 · concat 목록 · .bgm/.mux 임시본) 경로를 모은다(출력 + concat 입력).</summary>
    private static List<string> Intermediates(List<string[]> calls)
    {
        var list = new List<string>();
        foreach (var a in calls)
        {
            if (IsIntermediate(a[^1])) list.Add(a[^1]);
            var f = Array.IndexOf(a, "-f");
            if (f >= 0 && a[f + 1] == "concat") list.Add(a[Array.IndexOf(a, "-i") + 1]);
        }
        return list;
    }

    private StitchCut[] WhipCuts(string prefix) =>
    [
        new StitchCut(Cut(prefix + "1.mp4"), 3, "나레이션 하나"),
        new StitchCut(Cut(prefix + "2.mp4"), 3, null, MotionKey: "whip_pan"),
        new StitchCut(Cut(prefix + "3.mp4"), 3, null),
    ];

    private sealed class SilentTts : PromptFlowStudio.Services.Audio.ITtsSynthesisService
    {
        public string LastBackend => "Silent";
        public Task<bool> SynthesizeToFileAsync(string text, string outputPath, CancellationToken ct) => Task.FromResult(false);   // 실패 → 컷 길이 무음 WAV 대체
    }

    [Fact]
    public async Task Sandbox_Success_RunsSegmentsAndAudioMixesInsideOneSessionDir_ThenLeavesOnlyTheResult()
    {
        var outDir = Path.Combine(_dir, "ok");
        var output = Path.Combine(outDir, "sb_full.mp4");
        var bgm = Path.Combine(_dir, "sb.mp3");
        File.WriteAllText(bgm, "a");
        var calls = new List<string[]>();
        var seenDuringRun = new List<string>();
        FfmpegRunner runner = (exe, args, ct) =>
        {
            lock (seenDuringRun) seenDuringRun.AddRange(Directory.Exists(outDir) ? Directory.GetDirectories(outDir) : []);
            return Record(calls)(exe, args, ct);
        };

        var r = await Service(runner).StitchCutsAsync(WhipCuts("ok"), output, new SilentTts(), null, new StitchBgm(bgm, 40));

        Assert.True(r.Ok && r.BgmMixed && r.AudioMuxed, r.Message);
        var temps = Intermediates(calls);
        Assert.Contains(temps, p => p.EndsWith(".ts", StringComparison.Ordinal));           // TS 세그먼트
        Assert.Contains(temps, p => p.EndsWith(".concat.txt", StringComparison.Ordinal));
        Assert.Contains(temps, p => p.EndsWith(FFmpegVideoStitchService.MuxTempSuffix, StringComparison.Ordinal));   // 나레이션 믹스
        Assert.Contains(temps, p => p.EndsWith(FFmpegVideoStitchService.BgmTempSuffix, StringComparison.Ordinal));   // BGM 믹스
        var session = Assert.Single(temps.Select(p => Path.GetDirectoryName(p)!).Distinct());                          // 전부 같은 세션 디렉터리
        Assert.Equal(outDir, Path.GetDirectoryName(session));                                                         // 합본과 같은 폴더(같은 볼륨 → 원자적 이동)
        Assert.StartsWith(FFmpegVideoStitchService.SessionDirPrefix(output), Path.GetFileName(session));
        Assert.StartsWith(".sb_full.mp4.stitch-", Path.GetFileName(session));
        Assert.Equal(new[] { session }, seenDuringRun.Distinct().ToArray());                                          // 실행 중 세션은 정확히 1개

        Assert.False(Directory.Exists(session));                                                                      // 성공 종료 → 세션 삭제
        Assert.Equal(new[] { output }, Directory.GetFileSystemEntries(outDir));                                       // 결과물만 남는다
    }

    [Fact]
    public async Task Sandbox_FailureCancelAndException_AllCleanTheSessionDir()
    {
        var bgm = Path.Combine(_dir, "f.mp3");
        File.WriteAllText(bgm, "a");

        // ① 실패 — BGM 믹스가 마스터링·폴백 모두 실패(합본 본편은 유지)
        var failDir = Path.Combine(_dir, "fail");
        var failOut = Path.Combine(failDir, "f_full.mp4");
        var calls = new List<string[]>();
        var r = await Service(Record(calls, a => a[^1].EndsWith(FFmpegVideoStitchService.BgmTempSuffix, StringComparison.Ordinal)))
            .StitchCutsAsync(WhipCuts("fail"), failOut, null, null, new StitchBgm(bgm, 40));
        Assert.True(r.Ok);
        Assert.False(r.BgmMixed);
        Assert.Contains("BGM 생략(ffmpeg BGM 믹싱 실패)", r.Message);
        Assert.Equal(new[] { failOut }, Directory.GetFileSystemEntries(failDir));

        // ② 실패 — 하이브리드 세그먼트 렌더 실패 → 종전 경로 폴백 성공(세션 안 부분 세그먼트는 정리)
        var segDir = Path.Combine(_dir, "seg");
        var segOut = Path.Combine(segDir, "g_full.mp4");
        r = await Service(Record(calls, a => a[^1].EndsWith(".ts", StringComparison.Ordinal))).StitchCutsAsync(WhipCuts("seg"), segOut, null, null, null);
        Assert.True(r.Ok, r.Message);
        Assert.Equal(new[] { segOut }, Directory.GetFileSystemEntries(segDir));

        // ③ 취소 — 세그먼트 렌더 도중
        var cancelDir = Path.Combine(_dir, "cancel");
        using var cts = new CancellationTokenSource();
        FfmpegRunner cancelRunner = (_, args, _) =>
        {
            File.WriteAllText(args[^1], "partial");
            if (args[^1].EndsWith(".ts", StringComparison.Ordinal)) cts.Cancel();
            return Task.FromResult(true);
        };
        r = await Service(cancelRunner).StitchCutsAsync(WhipCuts("cancel"), Path.Combine(cancelDir, "c_full.mp4"), null, null, new StitchBgm(bgm, 40), cts.Token);
        Assert.False(r.Ok);
        Assert.Equal("취소됨", r.Message);
        Assert.Empty(Directory.GetFileSystemEntries(cancelDir));

        // ④ 예외 — 실행기가 예상 밖 예외를 던져 호출자까지 전파돼도 finally 가 세션을 지운다
        var throwDir = Path.Combine(_dir, "throw");
        FfmpegRunner throwing = (_, args, _) =>
        {
            File.WriteAllText(args[^1], "partial");
            if (args[^1].EndsWith(FFmpegVideoStitchService.BgmTempSuffix, StringComparison.Ordinal)) throw new InvalidOperationException("boom");
            return Task.FromResult(true);
        };
        await Assert.ThrowsAsync<InvalidOperationException>(() => Service(throwing).StitchCutsAsync(WhipCuts("throw"), Path.Combine(throwDir, "t_full.mp4"), null, null, new StitchBgm(bgm, 40)));
        Assert.Empty(Directory.GetDirectories(throwDir));
        Assert.DoesNotContain(Directory.GetFiles(throwDir), f => IsIntermediate(f));
    }

    [Fact]
    public async Task Sandbox_SweepsStaleSessionOfSameOutput_KeepsOtherOutputsSession_AndConcurrentStitchesStayIsolated()
    {
        var outDir = Path.Combine(_dir, "sweep");
        Directory.CreateDirectory(outDir);
        var output = Path.Combine(outDir, "a_full.mp4");
        var stale = Path.Combine(outDir, FFmpegVideoStitchService.SessionDirPrefix(output) + "deadbeef");   // 강제 종료 잔류
        Directory.CreateDirectory(stale);
        File.WriteAllText(Path.Combine(stale, "a_full.mp4.motion0.ts"), "x");
        var other = Path.Combine(outDir, FFmpegVideoStitchService.SessionDirPrefix(Path.Combine(outDir, "b_full.mp4")) + "cafef00d");   // 다른 합본의 진행 중 세션
        Directory.CreateDirectory(other);

        var r = await Service(Record(new List<string[]>())).StitchCutsAsync(WhipCuts("sw"), output, null, null, null);

        Assert.True(r.Ok, r.Message);
        Assert.False(Directory.Exists(stale));
        Assert.True(Directory.Exists(other));
        Directory.Delete(other);

        // 동시 합본 2건(같은 폴더 · 다른 합본) — 세션이 섞이지 않고 둘 다 깨끗이 끝난다
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = 0;
        var perOutput = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        FfmpegRunner slow = async (_, args, _) =>
        {
            var target = args[^1];
            if (IsIntermediate(target))
            {
                var dir = Path.GetDirectoryName(target)!;
                var key = Path.GetFileName(dir).Contains("x_full", StringComparison.Ordinal) ? "x" : "y";
                lock (perOutput) { if (!perOutput.TryGetValue(key, out var set)) perOutput[key] = set = new(StringComparer.Ordinal); set.Add(dir); }
                if (Interlocked.Increment(ref entered) == 2) gate.TrySetResult();
                await gate.Task.WaitAsync(TimeSpan.FromSeconds(5));                          // 두 합본이 모두 세션 안에 들어온 뒤 진행
            }
            File.WriteAllText(target, "out");
            return true;
        };
        var svc = Service(slow);
        var both = await Task.WhenAll(
            svc.StitchCutsAsync(WhipCuts("cx"), Path.Combine(outDir, "x_full.mp4"), null, null, null),
            svc.StitchCutsAsync(WhipCuts("cy"), Path.Combine(outDir, "y_full.mp4"), null, null, null));

        Assert.All(both, x => Assert.True(x.Ok, x.Message));
        Assert.Equal(2, perOutput.Count);
        Assert.Single(perOutput["x"]);
        Assert.Single(perOutput["y"]);
        Assert.NotEqual(perOutput["x"].Single(), perOutput["y"].Single());
        Assert.Empty(Directory.GetDirectories(outDir));
        Assert.Equal(3, Directory.GetFiles(outDir, "*_full.mp4").Length);
    }

    [Fact]
    public void SourceGuard_StitchEntry_WrapsSessionInTryFinally_AndTempBuildersGoThroughTheSandbox()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !File.Exists(Path.Combine(d.FullName, "CLAUDE.md"))) d = d.Parent;
        Assert.True(d is not null, "레포 루트(CLAUDE.md)를 찾을 수 없습니다.");
        var render = Path.Combine(d!.FullName, "PromptFlowStudio", "Services", "Render");
        var main = File.ReadAllText(Path.Combine(render, "FFmpegVideoStitchService.cs"));
        var mastering = File.ReadAllText(Path.Combine(render, "FFmpegVideoStitchService.Mastering.cs"));

        var entry = main.IndexOf("var session = TryCreateSessionDir(outputPath);", StringComparison.Ordinal);
        Assert.True(entry > 0, "합본 진입점에 세션 생성이 없음");
        var block = main[entry..main.IndexOf("private async Task<VideoStitchResult> StitchCutsInSessionAsync", entry, StringComparison.Ordinal)];
        Assert.Contains("try { return await StitchCutsInSessionAsync(", block);
        Assert.Contains("finally", block);
        Assert.Contains("DeleteSessionDir(session);", block);
        Assert.True(block.IndexOf("finally", StringComparison.Ordinal) < block.IndexOf("DeleteSessionDir(session);", StringComparison.Ordinal));

        Assert.Contains("SessionTemp(full + \".concat.txt\")", main);
        Assert.Contains("SessionTemp(videoPath + BgmTempSuffix)", main);
        Assert.Contains("SessionTemp(videoPath + MuxTempSuffix)", main);
        Assert.Contains("SessionTemp(full + \".concat.txt\")", mastering);
        Assert.Contains("MotionFilterCompiler.SegmentExtension)", mastering);
        Assert.Contains("SessionTemp(videoPath + BgmTempSuffix)", mastering);
        Assert.Equal(0, Count(main, "= videoPath + BgmTempSuffix;") + Count(mastering, "= videoPath + BgmTempSuffix;"));   // 합본 옆 직접 경로 금지
    }
}
