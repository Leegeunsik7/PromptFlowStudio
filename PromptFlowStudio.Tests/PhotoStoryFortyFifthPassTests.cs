using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PromptFlowStudio.Services.AI;
using PromptFlowStudio.Services.Render;
using Xunit;

namespace PromptFlowStudio.Tests;

/// <summary>
/// 🎚 45차 — 전환 효과음이 붙은 마스터 믹스의 2패스 선형 유지. 프롬프트 3종 블라인드 평가(<see cref="PhotoStoryPromptEvalRealFfmpegTests"/>)에서
/// 효과음 1곳이 들어간 CF(measured_TP −8.52 / I −31.7)와 부분 자막 9컷(−8.03 / −29.2 · LRA 12.8)이 <c>linear=true</c> 인자에도 ffmpeg 판정 Dynamic —
/// 부분 자막 덕킹 대비 1.30 dB(44차 효과음 없는 같은 구성 7.30 dB). 선형이 깨지면 효과음 트랙만 낮춰 한 번 더 재고, 선형이 되면 그 믹스를 쓴다.
/// </summary>
[Trait("Category", "FastUnit")]
public sealed class PhotoStoryFortyFifthPassTests : IDisposable
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pfs_p45_" + Guid.NewGuid().ToString("N"));

    public PhotoStoryFortyFifthPassTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static FFmpegVideoStitchService.LoudnessMeasurement M(double i, double tp, double lra, double thresh, double offset) => new(i, tp, lra, thresh, offset);

    // 평가 원장(2026-12-28 · ffmpeg 9.0.2) 실측값 — 같은 인자를 ffmpeg loudnorm 에 주고 읽은 Normalization Type 과 함께
    private static readonly FFmpegVideoStitchService.LoudnessMeasurement Cf15Sfx = M(-31.7, -8.52, 11, -42.46, 0.72);        // ffmpeg: Dynamic
    private static readonly FFmpegVideoStitchService.LoudnessMeasurement PartialSfx = M(-29.2, -8.03, 12.8, -39.94, -0.49);  // ffmpeg: Dynamic
    private static readonly FFmpegVideoStitchService.LoudnessMeasurement CloseupNoSfx = M(-36.2, -24.86, 2, -46.62, 0.24);   // ffmpeg: Linear
    private static readonly FFmpegVideoStitchService.LoudnessMeasurement DuckContrast44 = M(-29.91, -16.71, 8.1, -40.21, -2.01);   // 44차 원장 · 목표 −14.25 로 선형

    [Fact]
    public void LinearLoudnessHolds_MatchesFfmpegVerdictOnLedgerMeasurements()
    {
        Assert.False(FFmpegVideoStitchService.LinearLoudnessHolds(Cf15Sfx));
        Assert.False(FFmpegVideoStitchService.LinearLoudnessHolds(PartialSfx));
        Assert.True(FFmpegVideoStitchService.LinearLoudnessHolds(CloseupNoSfx));
        Assert.True(FFmpegVideoStitchService.LinearLoudnessHolds(DuckContrast44));                  // 43차 목표 I 보정으로 선형
        Assert.False(FFmpegVideoStitchService.LinearLoudnessHolds(M(-30, -20, 0, -40, 0)));       // LRA 0 = ffmpeg 가 선형을 쓰지 않는다
    }

    [Fact]
    public void SfxLinearTrimDb_OnlyForTruePeakOverflowBeyondTargetTrim()
    {
        // 첫 측정 실행 값(TP 초과 10.18 / 8.17 dB + 여유 0.05 → 0.1 dB 올림)
        Assert.Equal(10.3, FFmpegVideoStitchService.SfxLinearTrimDb(Cf15Sfx), 6);
        Assert.Equal(8.3, FFmpegVideoStitchService.SfxLinearTrimDb(PartialSfx), 6);
        Assert.Equal(0, FFmpegVideoStitchService.SfxLinearTrimDb(CloseupNoSfx));                    // 이미 선형
        Assert.Equal(0, FFmpegVideoStitchService.SfxLinearTrimDb(DuckContrast44));                  // 목표 I 보정(≤ 1 dB)으로 해결
        Assert.Equal(0, FFmpegVideoStitchService.SfxLinearTrimDb(M(-30, -26, 14, -40, 0)));         // TP 는 여유 · LRA 만 초과 → 효과음 감쇠로 못 고침
        Assert.Equal(0, FFmpegVideoStitchService.SfxLinearTrimDb(M(-40, -5, 8, -50, 0)));           // 초과 30 dB → 상한(15 dB) 밖
    }

    [Fact]
    public void TransitionSfxChain_DefaultGainIsByteIdentical_TrimLowersOnlyVolume()
    {
        var legacy = AudioSfxEngine.BuildTransitionSfxChain("2:a", [3.0, 5.0], 0.5, 9, "sfx");
        Assert.Equal(legacy, AudioSfxEngine.BuildTransitionSfxChain("2:a", [3.0, 5.0], 0.5, 9, "sfx", false, AudioSfxEngine.TransitionGain));
        Assert.Equal(legacy, AudioSfxEngine.BuildTransitionSfxChain("2:a", [3.0, 5.0], 0.5, 9, "sfx", false, double.NaN));   // 비유한 = 기본
        var plan = new FFmpegVideoStitchService.TransitionSfxPlan("w.wav", [3.0], 0.42, null);
        Assert.Equal(AudioSfxEngine.TransitionGain, plan.Gain);
        var trimmed = plan with { TrimDb = 10.3 };
        var a = FFmpegVideoStitchService.BuildMasterMixArgs("v.mp4", "b.mp3", plan, 9, 35, false, "o.mp4", false, null);
        var b = FFmpegVideoStitchService.BuildMasterMixArgs("v.mp4", "b.mp3", trimmed, 9, 35, false, "o.mp4", false, null);
        var ga = a[Array.IndexOf(a, "-filter_complex") + 1];
        var gb = b[Array.IndexOf(b, "-filter_complex") + 1];
        Assert.Equal(0.244394, trimmed.Gain, 6);                                                     // 첫 측정 실행 값(0.8 × 10^(−10.3/20))
        Assert.Contains(",volume=0.8,afade", ga, StringComparison.Ordinal);
        Assert.Equal(ga.Replace(",volume=0.8,afade", ",volume=0.2444,afade", StringComparison.Ordinal), gb);   // 효과음 볼륨만 다르다
    }

    private string Touch(string name)
    {
        var p = Path.Combine(_dir, name);
        File.WriteAllText(p, "x");
        return p;
    }

    private async Task<(VideoStitchResult R, FFmpegVideoStitchService Svc, List<string[]> Calls, List<string> Probed)> MixAsync(string tag, Func<string, FFmpegVideoStitchService.LoudnessMeasurement?> measure)
    {
        var a = Touch(tag + "_a.mp4"); var b = Touch(tag + "_b.mp4");
        var sfx = Touch(tag + "_w.wav"); var bgm = Touch(tag + "_bgm.mp3");
        var calls = new List<string[]>();
        var probed = new List<string>();
        FfmpegRunner run = (_, args, _) =>
        {
            var arr = args.ToArray();
            lock (calls) calls.Add(arr);
            File.WriteAllText(arr[^1], "out");
            return Task.FromResult(true);
        };
        var svc = new FFmpegVideoStitchService(() => "ffmpeg", run, (_, _, _) => Task.FromResult<StitchProbe?>(new StitchProbe(1280, 720, HasAudio: false, Fps: 24)))
        {
            DurationProber = (_, p, _) => Task.FromResult<double?>(p == a ? 3 : p == b ? 4 : p == sfx ? 0.4 : null),
            LoudnessProber = (_, measureArgs, _) =>
            {
                var g = measureArgs[Array.IndexOf(measureArgs.ToArray(), "-filter_complex") + 1];
                lock (probed) probed.Add(g);
                return Task.FromResult(measure(g));
            },
        };
        var r = await svc.StitchCutsAsync(new[] { new StitchCut(a, 3, null), new StitchCut(b, 4, null) }, Path.Combine(_dir, tag + "_full.mp4"), null, null,
            new StitchBgm(bgm, 35), false, null, new TransitionSfxClip(sfx, null, "로컬 효과음"));
        return (r, svc, calls, probed);
    }

    private static string MixGraph(List<string[]> calls)
    {
        var mix = Assert.Single(calls, k => k.Contains("-stream_loop") && k.Contains("-filter_complex") && string.Join(" ", k).Contains("[sfx]", StringComparison.Ordinal));
        return mix[Array.IndexOf(mix, "-filter_complex") + 1];
    }

    [Fact]
    public async Task SfxMaster_TruePeakOverflow_TrimsSfxOnly_AndUsesSecondLinearMeasurement()
    {
        var cool = M(-31.9, -18.95, 9.6, -42.6, 0.4);   // 효과음을 낮춘 믹스 — 선형
        var (r, svc, calls, probed) = await MixAsync("trim", g => g.Contains(",volume=0.8,afade", StringComparison.Ordinal) ? Cf15Sfx : cool);
        Assert.True(r.Ok && r.BgmMixed, r.Message);
        Assert.Equal(2, probed.Count);
        var trim = FFmpegVideoStitchService.SfxLinearTrimDb(Cf15Sfx);
        Assert.Equal(trim, svc.LastSfxLinearTrimDb);
        var gain = (AudioSfxEngine.TransitionGain * Math.Pow(10, -trim / 20)).ToString("0.####", Inv);
        Assert.Contains(",volume=" + gain + ",afade", probed[1], StringComparison.Ordinal);       // 2차 측정은 효과음만 낮춘 같은 그래프
        var graph = MixGraph(calls);
        Assert.Contains(",volume=" + gain + ",afade", graph, StringComparison.Ordinal);
        Assert.Contains(FFmpegVideoStitchService.BuildLinearLoudnessFilter(cool), graph, StringComparison.Ordinal);
        Assert.Contains(FFmpegVideoStitchService.MasterTruePeakGuardFilter + "[aout]", graph, StringComparison.Ordinal);
        Assert.Contains("volume=0.35", graph, StringComparison.Ordinal);                         // BGM 볼륨 · 덕킹 체인은 그대로
    }

    [Fact]
    public async Task SfxMaster_FirstTrimLowersIntegratedToo_AccumulatesSecondStep()
    {
        // eval45c 원장 — 효과음 10.3 dB 감쇠 뒤 재측정(I −35.2 · TP −17.91 · LRA 4)은 게인이 커져 여전히 선형 불가 → 초과분 4.4 dB 를 더해 14.7 dB
        var round2 = M(-35.2, -17.91, 4, -45.6, 0.3);
        var lin = M(-35.9, -23.4, 4.1, -46.3, 0.3);
        Assert.Equal(4.4, FFmpegVideoStitchService.SfxLinearTrimDb(round2), 6);
        var (r, svc, calls, probed) = await MixAsync("acc", g =>
            g.Contains(",volume=0.8,afade", StringComparison.Ordinal) ? Cf15Sfx
            : g.Contains(",volume=0.2444,afade", StringComparison.Ordinal) ? round2
            : lin);
        Assert.True(r.Ok && r.BgmMixed, r.Message);
        Assert.Equal(3, probed.Count);
        Assert.Equal(14.7, svc.LastSfxLinearTrimDb, 6);
        var gain = (AudioSfxEngine.TransitionGain * Math.Pow(10, -14.7 / 20)).ToString("0.####", Inv);
        Assert.Contains(",volume=" + gain + ",afade", probed[2], StringComparison.Ordinal);
        var graph = MixGraph(calls);
        Assert.Contains(",volume=" + gain + ",afade", graph, StringComparison.Ordinal);
        Assert.Contains(FFmpegVideoStitchService.BuildLinearLoudnessFilter(lin), graph, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SfxMaster_TrimDoesNotRestoreLinear_KeepsOriginalMixAndMeasurement()
    {
        var (r, svc, calls, probed) = await MixAsync("keep", _ => Cf15Sfx);   // 베드 자체가 원인 — 낮춰도 같은 측정
        Assert.True(r.Ok && r.BgmMixed, r.Message);
        Assert.Equal(2, probed.Count);
        Assert.Equal(0, svc.LastSfxLinearTrimDb);
        var graph = MixGraph(calls);
        Assert.Contains(",volume=0.8,afade", graph, StringComparison.Ordinal);
        Assert.Contains(FFmpegVideoStitchService.BuildLinearLoudnessFilter(Cf15Sfx), graph, StringComparison.Ordinal);   // 종전 문자열 그대로
    }

    [Fact]
    public async Task SfxMaster_AlreadyLinear_MeasuresOnce_NoTrim()
    {
        var (r, svc, calls, probed) = await MixAsync("lin", _ => CloseupNoSfx);
        Assert.True(r.Ok && r.BgmMixed, r.Message);
        Assert.Single(probed);
        Assert.Equal(0, svc.LastSfxLinearTrimDb);
        var graph = MixGraph(calls);
        Assert.Contains(",volume=0.8,afade", graph, StringComparison.Ordinal);
        Assert.Contains(FFmpegVideoStitchService.BuildLinearLoudnessFilter(CloseupNoSfx), graph, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SfxMaster_MeasurementFails_SinglePass_NoSecondProbe()
    {
        var (r, svc, calls, probed) = await MixAsync("fail", _ => null);
        Assert.True(r.Ok && r.BgmMixed, r.Message);
        Assert.Single(probed);
        Assert.Equal(0, svc.LastSfxLinearTrimDb);
        var graph = MixGraph(calls);
        Assert.EndsWith(FFmpegVideoStitchService.MasterOutputChain + "[aout]", graph, StringComparison.Ordinal);
        Assert.DoesNotContain("linear=true", graph, StringComparison.Ordinal);
    }
}
