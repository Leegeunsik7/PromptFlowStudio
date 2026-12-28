using System;
using System.Globalization;
using System.Linq;
using PromptFlowStudio.Services.Render;
using PromptFlowStudio.Services.Storyboard;
using Xunit;

namespace PromptFlowStudio.Tests;

/// <summary>
/// 🏢🎚 47차 — (1) 🏢 기업 신뢰형 오빗을 더 차분하게: 46차 원장의 같은 사진(IMG_1651) 오빗 중간 속도 CF 13.98 / 🏢 9.79 = 1.43배(톤 분리 기준 ≥ 1.5 미달) →
/// 🏢 룩(토글 조합 = <see cref="PhotoStoryStylePresets.Detect"/>)의 비다이내믹 오빗 반경만 <see cref="MotionFilterCompiler.CalmOrbitRadiusScale"/> 배. 줌 · 각도 곡선 · 프레임 수 · 다른 모션 · CF 는 그대로.
/// (2) p3(부분 자막 + 아웃트로) 베드 라우드니스 보정 범위 점검 — 베드 자체 PLR 이 선형 목표 상한을 정한다(효과음 감쇠로 못 올림) → 제품 수정 없음, 근거 고정.
/// </summary>
[Trait("Category", "FastUnit")]
public sealed class PhotoStoryFortySeventhPassTests
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    private static string Graph(string[] args) => args[Array.IndexOf(args, "-filter_complex") + 1];

    private static PhotoStoryProject Project(PhotoStoryStylePreset preset, int n = 5)
    {
        var p = new PhotoStoryProject();
        for (var i = 0; i < n; i++) p.Cards.Add(new PhotoStoryCard { ImagePath = "p47_" + i.ToString(Inv) + ".jpg", DurationSec = 3.0 });
        PhotoStoryStylePresets.Apply(p, preset);
        return p;
    }

    [Fact]
    public void Look_CalmOrbit_OnlyWhenTogglesMatchCorporateTrust()
    {
        var corp = Project(PhotoStoryStylePreset.CorporateTrust);
        Assert.True(PhotoStoryLook.From(corp).CalmOrbit);
        Assert.True(PhotoStoryLook.From(corp).MotionStyle.CalmOrbit);
        Assert.False(PhotoStoryLook.From(Project(PhotoStoryStylePreset.DynamicCf)).CalmOrbit);
        Assert.False(PhotoStoryLook.From(Project(PhotoStoryStylePreset.MinimalOriginal)).CalmOrbit);
        Assert.False(PhotoStoryLook.From(new PhotoStoryProject()).CalmOrbit);   // 기본 토글(사용자 지정)
        corp.HighlightBloom = false;                                            // 🏢 에서 토글 하나만 바꾸면 사용자 지정 = 종전 오빗
        Assert.Equal(PhotoStoryStylePreset.Custom, PhotoStoryStylePresets.Detect(corp));
        Assert.False(PhotoStoryLook.From(corp).CalmOrbit);
        Assert.False(PhotoStoryLook.Classic.MotionStyle.CalmOrbit);
    }

    [Theory]
    [InlineData(0.5, 0.5, "0.425", "0.425", "0.5", "0.5")]
    [InlineData(0.3, 0.6, "0.255", "0.34", "0.3", "0.4")]
    public void CompileStill_CalmOrbit_ScalesOnlyTheRadius(double fx, double fy, string calmRx, string calmRy, string rx, string ry)
    {
        var plain = MotionFilterCompiler.CompileStill("orbit", 1920, 1080, 24, 3.0, fx, fy)!;                                   // 종전(단일 레이어)
        var calm = MotionFilterCompiler.CompileStill("orbit", 1920, 1080, 24, 3.0, fx, fy, new StillMotionStyle(false, false) { CalmOrbit = true })!;
        Assert.Contains(calmRx + "*cos(", calm, StringComparison.Ordinal);
        Assert.Contains(calmRy + "*sin(", calm, StringComparison.Ordinal);
        Assert.Equal(plain, calm.Replace(calmRx + "*cos(", rx + "*cos(", StringComparison.Ordinal).Replace(calmRy + "*sin(", ry + "*sin(", StringComparison.Ordinal));

        // 🧊 2.5D 이중 레이어(🏢 룩 기본 ON) — 두 레이어 모두 같은 반경 축소, 나머지 문자열 동일
        var dual = MotionFilterCompiler.CompileStill("orbit", 1920, 1080, 24, 3.0, fx, fy, new StillMotionStyle(false, false) { DualLayer = true })!;
        var dualCalm = MotionFilterCompiler.CompileStill("orbit", 1920, 1080, 24, 3.0, fx, fy, new StillMotionStyle(false, false) { DualLayer = true, CalmOrbit = true })!;
        Assert.DoesNotContain(rx + "*cos(", dualCalm, StringComparison.Ordinal);
        Assert.Equal(dual, dualCalm.Replace(calmRx + "*cos(", rx + "*cos(", StringComparison.Ordinal).Replace(calmRy + "*sin(", ry + "*sin(", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("orbit", true)]       // 다이내믹 오빗(CF) — 반경 축소 없음
    [InlineData("parallax", false)]
    [InlineData("zoom_in", false)]
    [InlineData("overshoot", false)]
    [InlineData("whip_pan", false)]
    public void CompileStill_CalmOrbit_LeavesDynamicOrbitAndOtherMotionsByteIdentical(string key, bool dynamic)
    {
        var style = new StillMotionStyle(dynamic, false) { DualLayer = true };
        Assert.False(MotionFilterCompiler.CalmOrbitApplies(key, style with { CalmOrbit = true }));
        Assert.Equal(MotionFilterCompiler.CompileStill(key, 1920, 1080, 24, 2.5, 0.5, 0.5, style),
                     MotionFilterCompiler.CompileStill(key, 1920, 1080, 24, 2.5, 0.5, 0.5, style with { CalmOrbit = true }));
    }

    [Fact]
    public void ClipArgs_CorporateTrustOrbit_CalmRadius_SameFramesAndZoom_CfUntouched()
    {
        var corpLook = PhotoStoryLook.From(Project(PhotoStoryStylePreset.CorporateTrust));
        var plainLook = corpLook with { CalmOrbit = false };
        var calm = PhotoStoryComposer.BuildStillClipArgs("p.jpg", "orbit", 3.0, 1920, 1080, true, "o.mp4", PhotoStoryRenderProfile.Master, false, SubjectFocalPoint.Center, null, corpLook)!;
        var plain = PhotoStoryComposer.BuildStillClipArgs("p.jpg", "orbit", 3.0, 1920, 1080, true, "o.mp4", PhotoStoryRenderProfile.Master, false, SubjectFocalPoint.Center, null, plainLook)!;
        Assert.Contains("0.425*cos(", Graph(calm), StringComparison.Ordinal);
        Assert.Contains("0.5*cos(", Graph(plain), StringComparison.Ordinal);
        Assert.Equal(Graph(plain), Graph(calm).Replace("0.425*cos(", "0.5*cos(", StringComparison.Ordinal).Replace("0.425*sin(", "0.5*sin(", StringComparison.Ordinal));
        Assert.Equal(plain.Where(a => !a.Contains("zoompan", StringComparison.Ordinal)), calm.Where(a => !a.Contains("zoompan", StringComparison.Ordinal)));   // 프레임 수 · 인코딩 인자 동일

        // 🏢 패럴랙스 컷 · 🎬 CF 오빗 컷은 종전 그래프 그대로
        Assert.Equal(PhotoStoryComposer.BuildStillClipArgs("p.jpg", "parallax", 2.5, 1920, 1080, true, "o.mp4", PhotoStoryRenderProfile.Master, false, SubjectFocalPoint.Center, null, plainLook),
                     PhotoStoryComposer.BuildStillClipArgs("p.jpg", "parallax", 2.5, 1920, 1080, true, "o.mp4", PhotoStoryRenderProfile.Master, false, SubjectFocalPoint.Center, null, corpLook));
        var cfLook = PhotoStoryLook.From(Project(PhotoStoryStylePreset.DynamicCf));
        Assert.False(cfLook.CalmOrbit);
        Assert.DoesNotContain("0.425*cos(", Graph(PhotoStoryComposer.BuildStillClipArgs("p.jpg", "orbit", 2.58, 1920, 1080, true, "o.mp4", PhotoStoryRenderProfile.Master, false, SubjectFocalPoint.Center, null, cfLook)!), StringComparison.Ordinal);
    }

    [Fact]
    public void CorporateTrust_ArrangeStillCalm_NoOvershootNoWhip_CfFifteenSecondsUnchanged()
    {
        var corp = PhotoStoryComposer.ArrangeRhythm(5, PhotoStoryStylePreset.CorporateTrust, 0);
        Assert.DoesNotContain(CinematicMotionPresets.Overshoot.Key, corp.MotionKeys);
        Assert.DoesNotContain(CinematicMotionPresets.WhipPan.Key, corp.MotionKeys);
        Assert.False(corp.TransitionSfx);

        // p1 🎬 15초 CF — 오빗 변경은 그래프만: 6컷 + 아웃트로 = 360 프레임 그대로
        var cf = PhotoStoryComposer.ArrangeRhythm(6, PhotoStoryStylePreset.DynamicCf, 15);
        var cards = Enumerable.Range(0, 6).Select(i => new PhotoStoryCard { ImagePath = "p" + i.ToString(Inv) + ".jpg" }).ToList();
        PhotoStoryComposer.ApplyRhythm(cards, cf);
        Assert.Equal(360, PhotoStoryDeliveryGate.ExpectedFrames(cards, outroAppended: true));   // 납품 게이트 기대 프레임(원장 frames=360/360 과 같은 계산)
    }

    // 46차 원장(eval46 · 46b · 46c 동일) p3_partial_outro 최종 믹스 측정 · 45차 진단(eval45d · 효과음 0) 베드 단독 측정
    private static readonly FFmpegVideoStitchService.LoudnessMeasurement P3Mix = new(-30.3, -16.56, 9.7, -40.97, -1.33);
    private static readonly FFmpegVideoStitchService.LoudnessMeasurement P3Bed = new(-30.4, -16.71, 9.5, -40.97, -1.33);   // thresh · offset 은 목표 계산에 쓰이지 않음

    [Fact]
    public void P3Bed_LinearTargetCeilingIsSetByTheBed_NotBySfx()
    {
        // 원장 문자열 그대로 — 효과음 12.7 dB 감쇠 뒤 목표 −14.79(보정 범위 1.0 dB 중 0.79)
        Assert.Equal("loudnorm=I=-14.79:TP=-1.0:LRA=11:measured_I=-30.3:measured_TP=-16.56:measured_LRA=9.7:measured_thresh=-40.97:offset=-1.33:linear=true",
                     FFmpegVideoStitchService.BuildLinearLoudnessFilter(P3Mix));
        Assert.True(FFmpegVideoStitchService.LinearLoudnessHolds(P3Mix));
        // 효과음을 0 으로 해도(베드 단독) 목표 상한은 −14.74 — 효과음 추가 감쇠로 얻는 건 최대 0.05 LU
        Assert.Equal(-14.74, FFmpegVideoStitchService.LinearHoldTargetI(P3Bed), 9);
        Assert.True(FFmpegVideoStitchService.LinearLoudnessHolds(P3Bed));
        Assert.Equal(0, FFmpegVideoStitchService.SfxLinearTrimDb(P3Bed));
        Assert.InRange(FFmpegVideoStitchService.LinearHoldMaxTrimDb - (FFmpegVideoStitchService.LoudnessTargetI - FFmpegVideoStitchService.LinearHoldTargetI(P3Mix)), 0.2, 0.22);   // 보정 범위 여유 0.21 dB
    }

    [Theory]
    [InlineData(-16.95, -14.5)]    // PLR 13.45 — ±0.5 창(−14.5)에 드는 베드 상한
    [InlineData(-16.94, -14.51)]   // PLR 13.46 — 창 밖
    [InlineData(-16.71, -14.74)]   // 실측 베드 PLR 13.69
    public void P3Bed_HalfLuWindowNeedsPlrAtMost13_45(double tp, double expectedTarget)
    {
        var m = P3Bed with { InputTp = tp };
        Assert.Equal(expectedTarget, FFmpegVideoStitchService.LinearHoldTargetI(m), 9);
        Assert.True(FFmpegVideoStitchService.LinearLoudnessHolds(m));
    }
}
