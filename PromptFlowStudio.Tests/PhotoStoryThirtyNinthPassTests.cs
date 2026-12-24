using System;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using PromptFlowStudio.Services.ProcessBridge;
using PromptFlowStudio.Services.Render;
using PromptFlowStudio.Services.Storyboard;
using Xunit;
using Xunit.Abstractions;

namespace PromptFlowStudio.Tests;

/// <summary>
/// 📸 포토 스토리 39차 — ① 모델 3레이어 전경 구간 상향(실사진 컷 6 구리 부스바 이중 윤곽) · 2레이어 · 타원 그래프 불변
/// ② 15초 CF(5컷) 리듬의 비트 스냅 · 자막 퇴장 타이밍.
/// </summary>
[Trait("Category", "FastUnit")]
public sealed class PhotoStoryThirtyNinthPassTests
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private readonly ITestOutputHelper _output;

    public PhotoStoryThirtyNinthPassTests(ITestOutputHelper output) => _output = output;

    // ───────────── 1. 🧠 모델 3레이어 전경 구간 ─────────────

    private static readonly StillMotionStyle Dual = new(true, false) { DualLayer = true };
    private const string Chain = "movie=filename=d.png,format=gray,scale=1920:1080";

    [Fact]
    public void ThreeLayer_ForegroundBandIsRaised_MidBandAndParallaxRangeStay()
    {
        Assert.Equal(140, MotionFilterCompiler.DepthFgLow);
        Assert.Equal(191, MotionFilterCompiler.DepthFgHigh);
        Assert.Equal(38, MotionFilterCompiler.DepthMidLow);                            // 중경 구간 · 시차 범위는 그대로
        Assert.Equal(89, MotionFilterCompiler.DepthMidHigh);
        Assert.Equal(0.03, MotionFilterCompiler.DualLayerFgPush);
        Assert.Equal(0.015, MotionFilterCompiler.DualLayerMidPush);
        Assert.Equal(MotionFilterCompiler.DepthMidHigh - MotionFilterCompiler.DepthMidLow, MotionFilterCompiler.DepthFgHigh - MotionFilterCompiler.DepthFgLow);   // 구간 폭(깊이 방향 페더) 유지

        // 종전 전경 구간(115..166)의 한가운데 = 전경 알파 절반이던 깊이 → 이제 전경 알파 0 · 중경 알파 1(한 궤적만 보인다)
        Assert.Equal(0, MotionFilterCompiler.DepthLayerAlpha(140, MotionFilterCompiler.DepthFgLow, MotionFilterCompiler.DepthFgHigh), 9);
        Assert.Equal(255, MotionFilterCompiler.DepthLayerAlpha(140, MotionFilterCompiler.DepthMidLow, MotionFilterCompiler.DepthMidHigh), 9);
        Assert.Equal(127.5, MotionFilterCompiler.DepthLayerAlpha(165.5, MotionFilterCompiler.DepthFgLow, MotionFilterCompiler.DepthFgHigh), 9);
        Assert.Equal(255, MotionFilterCompiler.DepthLayerAlpha(191, MotionFilterCompiler.DepthFgLow, MotionFilterCompiler.DepthFgHigh), 9);

        var three = MotionFilterCompiler.CompileStill("parallax", 1920, 1080, 24, 3.0, 0.5, 0.5, Dual with { DepthMaskChain = Chain, DepthLayers = 3 })!;
        Assert.StartsWith("split=3[pdb][pdn][pdf];", three);
        Assert.Contains("lut=y='255*pow(clip((val-140)/51,0,1),2)*(3-2*clip((val-140)/51,0,1))',gblur=sigma=0.8:steps=1,split=2[pdml][pdsl];", three);
        Assert.Contains("lut=y='255*pow(clip((val-38)/51,0,1),2)*(3-2*clip((val-38)/51,0,1))',gblur=sigma=0.8:steps=1,scale=1920:1080:flags=bicubic[pdnm];", three);
        Assert.DoesNotContain("val-115", three);
    }

    [Fact]
    public void EllipseAndTwoLayerGraphs_DoNotCarryTheBand_SoTheirCutCacheKeysStay()
    {
        var ellipse = MotionFilterCompiler.CompileStill("parallax", 1920, 1080, 24, 3.0, 0.5, 0.5, Dual)!;
        var two = MotionFilterCompiler.CompileStill("parallax", 1920, 1080, 24, 3.0, 0.5, 0.5, Dual with { DepthMaskChain = Chain })!;
        foreach (var g in new[] { ellipse, two })
        {
            Assert.StartsWith("split=2[pdb][pdf];[pdb]zoompan=z='", g);
            Assert.DoesNotContain("lut=y=", g);                                        // 구간 상수는 3레이어 그래프에만 들어간다
            Assert.DoesNotContain("val-", g);
        }
        Assert.Equal(two, MotionFilterCompiler.CompileStill("parallax", 1920, 1080, 24, 3.0, 0.5, 0.5, Dual with { DepthMaskChain = Chain, DepthLayers = 2 }));
    }

    // ───────────── 2. 🥁 15초 CF 비트 스냅 — 먼 비트로 끌려가지 않는다 ─────────────

    /// <summary>실측 음원(차분한 피아노 패드 · 템포 미검출 · 비트 5개)의 비트 열 — 15초 CF(5컷)가 종전 +1.5초 늘어졌다. 기대 값은 측정 실행 출력에서 옮긴 것.</summary>
    [Fact]
    public void SparseBeats_KeepThePlannedLength_InsteadOfStretchingTheFifteenSecondCf()
    {
        var plan = PhotoStoryComposer.ArrangeRhythm(5);
        Assert.Equal(new[] { 3.0, 2.5, 3.0, 2.5, 3.5 }, plan.DurationsSec);
        var beats = new[] { 3.996, 5.996, 9.996, 13.996, 15.996 };
        var before = PhotoStoryComposer.SnapDurationsToBeats(plan.DurationsSec, plan.WhipCutIndices, AudioBeatDetector.ExtendLooped(new BeatAnalysis(beats, beats, 0, 20), 23.5));
        Assert.Equal(new[] { 4.0, 2.0, 4.0, 4.0, 2.0 }, before.DurationsSec);          // 상한 없는 호출 = 종전(본편 16.0초)
        Assert.Equal(1.5, before.TotalDriftSec, 3);

        var snapped = PhotoStoryComposer.SnapRhythmToBeats(plan, new BeatAnalysis(beats, beats, 0, 20));   // 템포 미검출(Bpm 0) → 상한 적용
        Assert.NotNull(snapped);
        var snap = snapped!.Value.Snap;
        Assert.Equal(new[] { 3.0, 3.0, 3.0, 2.5, 2.5 }, snap.DurationsSec);
        Assert.Equal(new[] { false, true, false, false, true }, snap.SnappedCuts);
        Assert.Equal(2, snap.Snapped);
        Assert.Equal(-0.5, snap.TotalDriftSec, 3);                                     // 종전 +1.5
        Assert.True(Math.Abs(snap.TotalDriftSec) <= PhotoStoryComposer.MaxBeatSnapShiftSec + 0.5 / 24);
        Assert.Equal(0.5, PhotoStoryComposer.MaxBeatSnapShiftSec);
        Assert.Equal(60, AudioBeatDetector.MinBpm);                                    // 상한 = 최저 템포 박자의 절반
    }

    /// <summary>템포가 잡힌 음원(60 BPM · 비트 간격 1초)은 상한을 받지 않아 종전 결과 그대로. 기대 값은 수정 전 측정 출력에서 옮긴 것.</summary>
    [Fact]
    public void RegularBeats_SnapExactlyAsBefore()
    {
        var beats = new double[25];
        for (var i = 0; i < beats.Length; i++) beats[i] = 0.996 + i;
        var plan = PhotoStoryComposer.ArrangeRhythm(5);
        var snap = PhotoStoryComposer.SnapDurationsToBeats(plan.DurationsSec, plan.WhipCutIndices, beats);
        Assert.Equal(new[] { 3.0, 3.0, 3.0, 2.0, 4.0 }, snap.DurationsSec);
        Assert.Equal(5, snap.Snapped);
        Assert.Equal(0.5, snap.TotalDriftSec, 3);
        var viaRhythm = PhotoStoryComposer.SnapRhythmToBeats(plan, new BeatAnalysis(beats, beats, 60, 25));
        Assert.Equal(snap.DurationsSec, viaRhythm!.Value.Snap.DurationsSec);

        // 느린 정박(2초 간격 · 템포 검출) — 경계가 1초 옮겨져도 종전처럼 맞춘다(29차 고정 값)
        var slowBeats = new double[11];
        for (var i = 0; i < slowBeats.Length; i++) slowBeats[i] = i * 2.0;
        Assert.Equal(new[] { 2.0, 4.0, 2.0 }, PhotoStoryComposer.SnapDurationsToBeats(new[] { 3.0, 3.0, 3.0 }, null, slowBeats).DurationsSec);

        var six = PhotoStoryComposer.ArrangeRhythm(6);                                 // 🌀 휩 팬 1곳
        var snap6 = PhotoStoryComposer.SnapDurationsToBeats(six.DurationsSec, six.WhipCutIndices, beats);
        Assert.Equal(new[] { 3.0, 3.0, 3.0, 2.17, 2.13, 3.0 }, snap6.DurationsSec);
        Assert.Equal(6, snap6.Snapped);
    }

    /// <summary>
    /// 🧪 opt-in 실측(<c>PFS_BENCH_OUT</c> = 결과 폴더 · <c>PFS_FFMPEG</c>) — 내장 BGM 4종 × 15초 CF(5컷) · 6컷 리듬에 비트 스냅을 걸어
    /// 경계 시각 · 비트 오차 · 길이 편차를 <c>measure39_beat.txt</c> 에 적는다(수정 축을 실측으로 고르기 위한 표). 기본 꺼짐.
    /// </summary>
    [Fact]
    public async Task Measure_BeatSnap_OnTheFifteenSecondCfRhythm()
    {
        var outDir = Environment.GetEnvironmentVariable("PFS_BENCH_OUT");
        var ff = Environment.GetEnvironmentVariable("PFS_FFMPEG");
        if (string.IsNullOrWhiteSpace(outDir) || string.IsNullOrWhiteSpace(ff) || !File.Exists(ff)) return;   // opt-in
        Directory.CreateDirectory(outDir);
        var lib = new BuiltInBgmLibraryService(Path.Combine(outDir, "bgm"), () => ff, null);
        var sb = new StringBuilder();
        foreach (var id in new[] { "blue_hour_ambient", "future_tech_pulse", "calm_piano_pad", "bright_brand_opener" })
        {
            var path = await lib.EnsurePresetAsync(id);
            Assert.NotNull(path);
            var a = await AudioBeatDetector.AnalyzeFileAsync(ff, path!, outDir);
            sb.Append(id).Append(" bpm=").Append((a?.Bpm ?? 0).ToString("0.0", Inv)).Append(" beats=").Append((a?.Beats.Length ?? 0).ToString(Inv))
              .Append(" onsets=").Append((a?.Onsets.Length ?? 0).ToString(Inv)).Append(" dur=").Append((a?.DurationSec ?? 0).ToString("0.000", Inv)).Append('\n');
            if (a is null) continue;
            sb.Append("  first beats:");
            for (var i = 0; i < Math.Min(12, a.Beats.Length); i++) sb.Append(' ').Append(a.Beats[i].ToString("0.000", Inv));
            sb.Append('\n');
            foreach (var n in new[] { 5, 6 })
            {
                var plan = PhotoStoryComposer.ArrangeRhythm(n);
                var fixedSnap = PhotoStoryComposer.SnapDurationsToBeats(plan.DurationsSec, plan.WhipCutIndices, null);
                var beats = AudioBeatDetector.ExtendLooped(a, n * PhotoStoryComposer.MaxCutSec + 1);
                var snap = PhotoStoryComposer.SnapDurationsToBeats(plan.DurationsSec, plan.WhipCutIndices, beats,
                    maxShiftSec: a.Bpm > 0 ? double.PositiveInfinity : PhotoStoryComposer.MaxBeatSnapShiftSec);   // 제품(SnapRhythmToBeats)과 같은 규칙
                sb.Append("  n=").Append(n.ToString(Inv)).Append(" snapped=").Append(snap.Snapped.ToString(Inv)).Append(" drift=").Append(snap.TotalDriftSec.ToString("0.000", Inv))
                  .Append(" maxErr=").Append(snap.MaxBeatErrorSec.ToString("0.0000", Inv)).Append('\n');
                for (var k = 0; k < n; k++)
                {
                    double pb = fixedSnap.BoundariesSec[k], sbd = snap.BoundariesSec[k];
                    sb.Append("    cut ").Append((k + 1).ToString(Inv)).Append(' ').Append(plan.MotionKeys[k]).Append(" planned=").Append(plan.DurationsSec[k].ToString("0.00", Inv))
                      .Append(" dur=").Append(snap.DurationsSec[k].ToString("0.00", Inv)).Append(" boundary planned=").Append(pb.ToString("0.000", Inv))
                      .Append(" (nearest beat ").Append(NearestDist(beats, pb).ToString("+0.000;-0.000", Inv)).Append(") snapped=").Append(sbd.ToString("0.000", Inv))
                      .Append(" (nearest beat ").Append(NearestDist(beats, sbd).ToString("+0.000;-0.000", Inv)).Append(") hit=").Append(snap.SnappedCuts[k]).Append('\n');
                }
            }
        }
        _output.WriteLine(sb.ToString());
        File.WriteAllText(Path.Combine(outDir, "measure39_beat.txt"), sb.ToString());
    }

    /// <summary>가장 가까운 비트까지의 부호 있는 거리(비트 − 시각).</summary>
    private static double NearestDist(double[] beats, double t)
    {
        var best = double.MaxValue;
        for (var i = 0; i < beats.Length; i++)
            if (Math.Abs(beats[i] - t) < Math.Abs(best)) best = beats[i] - t;
        return best;
    }
}
