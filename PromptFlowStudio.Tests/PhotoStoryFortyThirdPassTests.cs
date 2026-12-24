using System;
using PromptFlowStudio.Services.Render;
using Xunit;

namespace PromptFlowStudio.Tests;

/// <summary>
/// 🎚 43차 — 부분 자막 구성의 2패스 선형 유지(<see cref="FFmpegVideoStitchService.LinearHoldTargetI"/>).
/// 42차 원장 duck_contrast(앞 4컷만 자막): measured I −29.91 · TP −16.71 · LRA 8.1 → TP+게인 −0.80(선형 조건 −1.0 을 0.20 초과) → 동적 모드 · 덕킹 2.31 dB.
/// 근소 초과(≤ 1 dB)만 목표 I 를 초과분 + 0.05 dB 낮춰 선형을 지키고, 이미 선형인 마스터 · 아웃트로 2패스 문자열은 바이트 단위로 그대로다.
/// </summary>
public sealed class PhotoStoryFortyThirdPassTests
{
    // 42차 원장(_smoke/pass42/render/ledger42.txt) 1차 실측값 그대로
    private static readonly FFmpegVideoStitchService.LoudnessMeasurement Contrast = new(-29.91, -16.71, 8.1, -40.21, -2.01);
    private static readonly FFmpegVideoStitchService.LoudnessMeasurement Master = new(-36.19, -24.76, 8.7, -46.67, 0.09);
    private static readonly FFmpegVideoStitchService.LoudnessMeasurement Outro = new(-36, -24.76, 2.6, -46.35, 0.08);

    [Fact]
    public void PartialCaptionContrast_TrimsTargetJustEnough_LinearHolds()
    {
        Assert.False(PhotoStoryFortyFirstPassRealFfmpegTests.LinearHolds(Contrast));   // 42차: 종전 목표 −14 로는 동적 모드
        var ti = FFmpegVideoStitchService.LinearHoldTargetI(Contrast);
        Assert.Equal(-14.25, ti, 9);
        Assert.True(PhotoStoryFortyFirstPassRealFfmpegTests.LinearHolds(Contrast, targetI: ti));
        Assert.Equal("loudnorm=I=-14.25:TP=-1.0:LRA=11:measured_I=-29.91:measured_TP=-16.71:measured_LRA=8.1:measured_thresh=-40.21:offset=-2.01:linear=true",
            FFmpegVideoStitchService.BuildLinearLoudnessFilter(Contrast));
    }

    [Fact]
    public void AlreadyLinearMasterAndOutro_FilterStringUnchanged()
    {
        // 42차 원장 loudnorm 줄 그대로(마스터 −13.7 LUFS · 아웃트로 −13.9 LUFS 경로 불변)
        Assert.Equal(FFmpegVideoStitchService.LoudnessTargetI, FFmpegVideoStitchService.LinearHoldTargetI(Master));
        Assert.Equal("loudnorm=I=-14:TP=-1.0:LRA=11:measured_I=-36.19:measured_TP=-24.76:measured_LRA=8.7:measured_thresh=-46.67:offset=0.09:linear=true",
            FFmpegVideoStitchService.BuildLinearLoudnessFilter(Master));
        Assert.Equal("loudnorm=I=-14:TP=-1.0:LRA=11:measured_I=-36:measured_TP=-24.76:measured_LRA=2.6:measured_thresh=-46.35:offset=0.08:linear=true",
            FFmpegVideoStitchService.BuildLinearLoudnessFilter(Outro));
        Assert.Equal("loudnorm=I=-14:TP=-1.0:LRA=11", FFmpegVideoStitchService.LoudnessNormalizeFilter);   // 1패스 · 측정 경로 목표 불변
    }

    [Theory]
    [InlineData(-30.0, -17.0, 8.0, -14.0)]     // TP+게인 −1.00 = 경계 → 이미 선형
    [InlineData(-30.0, -16.05, 8.0, -15.0)]    // 초과 0.95 + 여유 0.05 = 1.00 → 상한까지 낮춤
    [InlineData(-30.0, -16.04, 8.0, -14.0)]    // 초과 0.96 → 상한 초과 → 종전(동적 모드 허용)
    [InlineData(-29.91, -16.71, 11.5, -14.0)]  // LRA 초과 → 목표 I 로 못 고침 → 종전
    [InlineData(-23.47, -6.02, 7.8, -14.0)]    // 큰 초과(+4.45) → 종전
    public void LinearHoldTargetI_Bounds(double i, double tp, double lra, double expected)
        => Assert.Equal(expected, FFmpegVideoStitchService.LinearHoldTargetI(new(i, tp, lra, -40, 0)), 9);

    [Fact]
    public void ApplyMeasuredLoudness_Contrast_KeepsLimiterChainAndGuard()
    {
        var sfx = new FFmpegVideoStitchService.TransitionSfxPlan("w.wav", [3.0], 0.42, null);
        var mix = FFmpegVideoStitchService.BuildMasterMixArgs("v.mp4", "bgm.mp3", sfx, 9, 35, false, "o.mp4", false, [new AudioDuckWindow(0, 4)]);
        var applied = FFmpegVideoStitchService.ApplyMeasuredLoudness(mix, Contrast);
        var g = applied[Array.IndexOf(applied, "-filter_complex") + 1];
        Assert.EndsWith(FFmpegVideoStitchService.MasterLimiterFilter + ",loudnorm=I=-14.25:TP=-1.0:LRA=11:measured_I=-29.91", g[..(g.IndexOf(":measured_TP", StringComparison.Ordinal))]);
        Assert.EndsWith(":linear=true,aresample=44100," + FFmpegVideoStitchService.MasterTruePeakGuardFilter + "[aout]", g);
        Assert.Throws<ArgumentNullException>(() => FFmpegVideoStitchService.LinearHoldTargetI(null!));
    }
}
