using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PromptFlowStudio.Services.Engines;
using PromptFlowStudio.Services.Render;
using PromptFlowStudio.Services.Storyboard;
using Xunit;

namespace PromptFlowStudio.Tests;

/// <summary>
/// 📸 포토 스토리 31차 — ① 🎚 컷 경계 속도를 잇는 에르미트 가감속(🥁 비트 스냅 경계 = 감속 진입) · 🧠 깊이 맵 컷 전용 광원 스윕 + 칩의 강도/사유 구분
/// ② 🔗 피사체 + 색조 공동 분석(디코드 1회) · 🧯 부하 가드 자기 부하 제외 · 프로파일별 메모리 예산
/// ③ 🎬 Wan 슬롯 가드(버전 파일 이름 · 캐시 키 분리 · 규격 대조 · 프레임 수 불변 경계 디졸브).
/// 이 클래스는 가짜 실행기 · 순수 함수만 — 실 ffmpeg 실측은 <see cref="PhotoStoryThirtyFirstPassRealFfmpegTests"/>.
/// </summary>
[Trait("Category", "FastUnit")]
public sealed class PhotoStoryThirtyFirstPassTests : IDisposable
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pfs_photostory_31st_" + Guid.NewGuid().ToString("N"));

    public PhotoStoryThirtyFirstPassTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private string Media(string name, string content = "media")
    {
        var p = Path.Combine(_dir, name);
        File.WriteAllText(p, content);
        return p;
    }

    private static List<PhotoStoryCard> Cards(params string[] motionKeys)
        => motionKeys.Select((k, i) => new PhotoStoryCard { ImagePath = "p" + i.ToString(Inv) + ".jpg", MotionKey = k, DurationSec = 2.5 }).ToList();

    // ───────────── 1. 🎚 경계 가감속 ─────────────

    [Fact]
    public void HermiteEase_RunsZeroToOne_Monotonically_WithTheRequestedBoundarySlopes()
    {
        double[] velocities = [0, CutEase.OpenVelocity, CutEase.CarryVelocity, CutEase.BeatTailVelocity, CutEase.WhipVelocity, CutEase.BeatHeadVelocity, CutEase.MaxVelocity];
        foreach (var v0 in velocities)
            foreach (var v1 in velocities)
            {
                var ease = new CutEase(true, v0, v1);
                Assert.Equal(0, MotionFilterCompiler.HermiteEase(0, ease), 9);
                Assert.Equal(1, MotionFilterCompiler.HermiteEase(1, ease), 9);
                var prev = 0.0;
                for (var k = 1; k <= 200; k++)
                {
                    var e = MotionFilterCompiler.HermiteEase(k / 200.0, ease);
                    Assert.True(e >= prev - 1e-12, "역주행 v0=" + v0.ToString(Inv) + " v1=" + v1.ToString(Inv) + " p=" + (k / 200.0).ToString(Inv));
                    prev = e;
                }
                const double h = 1e-6;
                Assert.Equal(v0, MotionFilterCompiler.HermiteEase(h, ease) / h, 3);                 // 시작 기울기 = 머리 속도
                Assert.Equal(v1, (1 - MotionFilterCompiler.HermiteEase(1 - h, ease)) / h, 3);       // 끝 기울기 = 꼬리 속도
            }
        Assert.Equal(CutEase.MaxVelocity, new CutEase(true, 99, double.NaN).V0);   // 상한 · 비정상 값은 묶는다
        Assert.Equal(0, new CutEase(true, 99, double.NaN).V1);
    }

    [Fact]
    public void CompileStill_UsesTheEaseOnlyOnFullCutMotions_AndIsUnchangedWithoutIt()
    {
        var ease = new CutEase(true, CutEase.BeatHeadVelocity, CutEase.CarryVelocity);
        foreach (var style in new[] { StillMotionStyle.Classic, StillMotionStyle.Cinematic, new StillMotionStyle(true, false) { DualLayer = true } })
            foreach (var key in new[] { MotionFilterCompiler.ZoomInKey, MotionFilterCompiler.ZoomOutKey, "orbit", "parallax", "overshoot", "stagger", "whip_pan" })
            {
                var before = MotionFilterCompiler.CompileStill(key, 1280, 720, 24, 2.5, 0.4, 0.6, style);
                var after = MotionFilterCompiler.CompileStill(key, 1280, 720, 24, 2.5, 0.4, 0.6, style with { Ease = ease });
                Assert.NotNull(before);
                Assert.NotNull(after);
                if (MotionFilterCompiler.EaseApplies(key, style)) Assert.NotEqual(before, after);
                else Assert.Equal(before, after);   // 대상이 아닌 모션(짧은 프리셋 · 비다이내믹 오빗/패럴랙스)은 문자열까지 그대로
            }
        // 줌 인: 종전 사인 가감속 대신 에르미트 식 — 계수는 E(p) = p·(V0 + p·((3 − 2·V0 − V1) + p·(V0 + V1 − 2)))
        var zoom = MotionFilterCompiler.CompileStill(MotionFilterCompiler.ZoomInKey, 1280, 720, 24, 2.5, 0.5, 0.5, StillMotionStyle.Classic with { Ease = ease })!;
        Assert.DoesNotContain("cos(PI*", zoom);
        Assert.Contains("*(1.6+clip(on/59,0,1)*(-0.75+clip(on/59,0,1)*(0.15)))", zoom);
        Assert.True(MotionFilterCompiler.EaseApplies("zoom_in", StillMotionStyle.Classic));
        Assert.False(MotionFilterCompiler.EaseApplies("orbit", StillMotionStyle.Classic));
        Assert.True(MotionFilterCompiler.EaseApplies("orbit", StillMotionStyle.Cinematic));
        Assert.False(MotionFilterCompiler.EaseApplies("overshoot", StillMotionStyle.Cinematic));
    }

    [Fact]
    public void CutEaseFor_OpensSlow_SettlesAtTheEnd_AndKicksAfterABeatSnappedBoundary()
    {
        var cards = Cards("zoom_in", "orbit", "whip_pan", "parallax", "zoom_out");
        Assert.Equal(CutEase.None, PhotoStoryComposer.CutEaseFor(cards, 1, enabled: false));
        Assert.Equal(CutEase.None, PhotoStoryComposer.CutEaseFor(cards, 9, enabled: true));
        Assert.Equal(new CutEase(true, CutEase.OpenVelocity, CutEase.CarryVelocity), PhotoStoryComposer.CutEaseFor(cards, 0, true));
        Assert.Equal(new CutEase(true, CutEase.CarryVelocity, CutEase.WhipVelocity), PhotoStoryComposer.CutEaseFor(cards, 1, true));     // 다음이 휩 팬 = 전환으로 가속
        Assert.Equal(new CutEase(true, CutEase.WhipVelocity, CutEase.CarryVelocity), PhotoStoryComposer.CutEaseFor(cards, 2, true));     // 휩 팬 진입 = 전환 관성
        Assert.Equal(new CutEase(true, CutEase.CarryVelocity, CutEase.SettleVelocity), PhotoStoryComposer.CutEaseFor(cards, 4, true));   // 마지막 = 안착

        cards[2].BeatSnapped = true;   // 3번 카드의 끝 경계가 비트
        Assert.Equal(CutEase.BeatTailVelocity, PhotoStoryComposer.CutEaseFor(cards, 2, true).TailVelocity);   // 박자를 향해 가속
        Assert.Equal(CutEase.BeatHeadVelocity, PhotoStoryComposer.CutEaseFor(cards, 3, true).HeadVelocity);   // 박자에 감속 진입
        Assert.InRange(CutEase.Carry.V0, 0.01, 0.99);                         // 이어 달리기 = 0 이 아닌 경계 속도(정지 출발 아님) · 평균 속도 미만
        Assert.InRange(new CutEase(true, CutEase.BeatHeadVelocity, 0).V0, 1.01, CutEase.MaxVelocity);   // 비트 임팩트 = 평균 속도보다 빠른 진입
    }

    [Fact]
    public void BeatSnap_ReportsPerCutHits_AndRhythmApplyKeepsTheFlagsInStep()
    {
        var snap = PhotoStoryComposer.SnapDurationsToBeats([2.5, 2.5, 2.5, 2.5], null, [2.4, 5.1, 7.4, 30.0]);
        Assert.Equal(4, snap.SnappedCuts.Length);
        Assert.Equal(snap.Snapped, snap.SnappedCuts.Count(static x => x));
        Assert.True(snap.SnappedCuts[0] && snap.SnappedCuts[1] && snap.SnappedCuts[2]);
        Assert.False(snap.SnappedCuts[3]);   // 범위(1.5~4.5초) 안에 비트 없음 = 계획 길이 유지

        var cards = Cards("zoom_in", "zoom_in", "zoom_in", "zoom_in");
        PhotoStoryComposer.ApplyBeatSnapFlags(cards, snap);
        Assert.Equal(new[] { true, true, true, false }, cards.Select(static c => c.BeatSnapped));
        PhotoStoryComposer.ApplyRhythm(cards, PhotoStoryComposer.ArrangeRhythm(cards.Count));   // 고정 리듬으로 다시 배치 = 표지 해제
        Assert.All(cards, static c => Assert.False(c.BeatSnapped));
        Assert.Empty(PhotoStoryComposer.SnapDurationsToBeats([2.5], null, null).SnappedCuts.Where(static x => x));
    }

    [Fact]
    public void StillClipArgs_CarryTheEase_OnlyWhenAsked()
    {
        var look = PhotoStoryLook.Classic;
        var legacy = PhotoStoryComposer.BuildStillClipArgs("a.jpg", "zoom_in", 2.5, 1280, 720, true, "o.mp4", PhotoStoryRenderProfile.Master, false, SubjectFocalPoint.Center, null, look, null)!;
        var none = PhotoStoryComposer.BuildStillClipArgs("a.jpg", "zoom_in", 2.5, 1280, 720, true, "o.mp4", PhotoStoryRenderProfile.Master, false, SubjectFocalPoint.Center, null, look, null, CutEase.None)!;
        var eased = PhotoStoryComposer.BuildStillClipArgs("a.jpg", "zoom_in", 2.5, 1280, 720, true, "o.mp4", PhotoStoryRenderProfile.Master, false, SubjectFocalPoint.Center, null, look, null, CutEase.Carry)!;
        Assert.Equal(legacy, none);
        Assert.NotEqual(legacy, eased);
        Assert.Equal(legacy.Length, eased.Length);   // 그래프 문자열만 다르다(인코딩 인자 · 프레임 수 불변)
        Assert.True(new PhotoStoryProject().BoundaryEasing);
    }

    // ───────────── 2. 🧠 깊이 맵 컷: 광원 스윕 + 칩 ─────────────

    [Fact]
    public void DualLayer_AddsTheLightSweep_OnlyWhenARealDepthMaskIsUsed()
    {
        var style = new StillMotionStyle(true, false) { DualLayer = true };
        var ellipse = MotionFilterCompiler.CompileStill("parallax", 1280, 720, 24, 3, 0.5, 0.5, style)!;
        var depth = MotionFilterCompiler.CompileStill("parallax", 1280, 720, 24, 3, 0.5, 0.5, style with { DepthMaskChain = "movie=filename=d.png,format=gray,scale=1280:720" })!;
        var unsafeChain = MotionFilterCompiler.CompileStill("parallax", 1280, 720, 24, 3, 0.5, 0.5, style with { DepthMaskChain = "movie=filename=d.png[x];[x]null" })!;

        Assert.DoesNotContain("pdsw", ellipse);   // 타원 폴백 = 스윕 없음(종전 그래프)
        Assert.EndsWith("[pdfo][pdm]alphamerge[pdfa];[pdbo][pdfa]overlay=0:0:shortest=1,setsar=1,format=yuv420p", ellipse);
        Assert.Equal(ellipse, unsafeChain);       // 🛡 위험한 체인 = 타원 폴백 그대로

        Assert.Contains("split=2[pdml][pdsl];[pdml]scale=1280:720:flags=bicubic[pdm];", depth);
        Assert.Contains("[pdsl]format=yuv420p,geq=lum='" + MotionFilterCompiler.DepthSweepExpr(3) + "':cb=128:cr=128,scale=1280:720:flags=bilinear[pdsw];", depth);
        Assert.EndsWith("[pdc][pdsw]blend=c0_mode=screen:c0_opacity=0.3" + MotionFilterCompiler.LumaOnlyChromaKeep + ":shortest=1,setsar=1,format=yuv420p", depth);
        Assert.Empty(PhotoStoryAtmosphereLayers.FindSources(depth));   // 🌫 대기 레이어 선렌더가 스윕 레이어를 자기 소스로 오인하지 않는다
    }

    [Fact]
    public void DepthSweep_CrossesTheFrameOnce_AndOnlyLightsTheForeground()
    {
        Assert.Equal(-MotionFilterCompiler.DepthSweepMargin, MotionFilterCompiler.DepthSweepCenter(0, 3), 9);
        Assert.Equal(1 + MotionFilterCompiler.DepthSweepMargin, MotionFilterCompiler.DepthSweepCenter(3, 3), 9);
        Assert.Equal(0.5, MotionFilterCompiler.DepthSweepCenter(1.5, 3), 9);
        Assert.Equal(0, MotionFilterCompiler.DepthSweepLevel(0, 0.5, 0.5, 1.5, 3), 9);        // 배경(깊이 0) = 빛 없음
        Assert.Equal(255, MotionFilterCompiler.DepthSweepLevel(255, 0.5, 0.5, 1.5, 3), 6);    // 전경 · 띠 한가운데
        Assert.True(MotionFilterCompiler.DepthSweepLevel(255, 0.5, 0.5, 0, 3) < 1);           // 컷 시작에는 띠가 화면 가운데에 없다
        Assert.Contains("p(X,Y)*exp(-pow((X/W*0.75+Y/H*0.25-(1.4*T/3-0.2))/0.16,2))", MotionFilterCompiler.DepthSweepExpr(3));
    }

    [Fact]
    public void DepthChip_SeparatesStrength_FromFallbackReasons()
    {
        var report = new PhotoStoryDeliveryReport(true, PhotoStoryDeliveryIssue.None, "요약");
        var none = new DepthMaskDiagnostics();

        var off = PhotoStoryDeliveryGate.WithDepthState(report, PhotoStoryDepthSource.Sidecar, dualLayer: false, 0, none, 3);
        Assert.Equal(("2.5D 꺼짐", "off", "", ""), (off.DepthStateKo, off.DepthStateLevel, off.DepthStrengthKo, off.DepthFallbackReasonKo));

        var noTarget = PhotoStoryDeliveryGate.WithDepthState(report, PhotoStoryDepthSource.Sidecar, true, 0, none, 0);
        Assert.Equal(("2.5D 대상 컷 없음", "off", ""), (noTarget.DepthStateKo, noTarget.DepthStateLevel, noTarget.DepthStrengthKo));

        var full = PhotoStoryDeliveryGate.WithDepthState(report, PhotoStoryDepthSource.Sidecar, true, 3, none, 3);
        Assert.Equal(("사이드카 3컷", "ok", "분리 강 3컷", ""), (full.DepthStateKo, full.DepthStateLevel, full.DepthStrengthKo, full.DepthFallbackReasonKo));

        var noSidecar = PhotoStoryDeliveryGate.WithDepthState(report, PhotoStoryDepthSource.Sidecar, true, 0, none, 2);
        Assert.Equal(("타원 마스크(사이드카 없음)", "info", "폴백 약 2컷", "사이드카 없음 2컷"),
            (noSidecar.DepthStateKo, noSidecar.DepthStateLevel, noSidecar.DepthStrengthKo, noSidecar.DepthFallbackReasonKo));

        var mixedDiag = new DepthMaskDiagnostics();
        mixedDiag.Record(DepthMaskFallbackReason.HeaderRejected);
        mixedDiag.Record(DepthMaskFallbackReason.CutRenderFailed);
        var mixed = PhotoStoryDeliveryGate.WithDepthState(report, PhotoStoryDepthSource.Sidecar, true, 2, mixedDiag, 5);
        Assert.Equal("사이드카 2컷 · 타원 대체 2컷", mixed.DepthStateKo);   // 종전 칩 문구는 그대로
        Assert.Equal("분리 강 2컷 · 폴백 약 3컷", mixed.DepthStrengthKo);
        Assert.Equal("사이드카 없음 1컷 · 헤더 검사 실패 1컷 · 컷 렌더 실패 1컷", mixed.DepthFallbackReasonKo);
        Assert.Equal("요약", mixed.SummaryKo);   // 요약 문구 불변(칩 전용)

        var measured = PhotoStoryDeliveryGate.WithDepthState(report, PhotoStoryDepthSource.Measured, true, 0, none, 1);
        Assert.Equal("실측 결과 없음 1컷", measured.DepthFallbackReasonKo);
    }

    // ───────────── 3. 🔗 공동 분석 · 🧯 부하 가드 ─────────────

    [Fact]
    public void JointAnalyzer_RunsBothAnalyzerFilters_InOneFfmpegCall()
    {
        var args = PhotoStoryJointAnalyzer.BuildArgs("photo.jpg", "g.gray", "t.rgb");
        var gray = ImageFocalPointAnalyzer.BuildGrayExtractArgs("photo.jpg", "g.gray");
        var rgb = SceneColorHarmonizer.BuildRgbExtractArgs("photo.jpg", "t.rgb");
        var graph = args[Array.IndexOf(args, "-filter_complex") + 1];
        Assert.Single(args, static a => a == "-i");                                        // 디코드 1회
        Assert.Contains("]" + gray[Array.IndexOf(gray, "-vf") + 1] + "[", graph);          // 분석기별 필터 그대로
        Assert.Contains("]" + rgb[Array.IndexOf(rgb, "-vf") + 1] + "[", graph);
        Assert.Equal(2, args.Count(static a => a == "rawvideo"));
        Assert.Contains("g.gray", args);
        Assert.Equal("t.rgb", args[^1]);
    }

    [Fact]
    public async Task JointAnalysis_SharesOneRun_BetweenTheToneAndFocalStages()
    {
        var calls = 0;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var focal = new SubjectFocalPoint(0.3, 0.6, 0.8, 1.5);
        var joint = new PhotoStoryJointAnalysis(async (_, _, _, _) =>
        {
            Interlocked.Increment(ref calls);
            await gate.Task;
            return new PhotoStoryJointResult(focal, null);
        });
        var tone = joint.ToneAsync("ffmpeg", "A.jpg", _dir, CancellationToken.None);
        var point = joint.FocalAsync("ffmpeg", "a.jpg", _dir, CancellationToken.None);   // 같은 사진(대소문자 무시)
        var other = joint.FocalAsync("ffmpeg", "b.jpg", _dir, CancellationToken.None);
        gate.SetResult();
        Assert.Null(await tone);
        Assert.Equal(focal, await point);
        Assert.Equal(focal, await other);
        Assert.Equal(2, calls);
        Assert.Equal(2, joint.Runs);
        Assert.True(new PhotoStoryService(() => "ffmpeg", null, null).JointPhotoAnalysis);
    }

    [Fact]
    public void LoadGovernor_IgnoresOurOwnCpu_AndBudgetsFastCutsBelowMasterCuts()
    {
        const long GB = 1L << 30;
        // 구간 총 200 · 유휴 20 → 90% — 그중 60 이 이 앱 = 다른 프로그램 부하는 60%
        Assert.Equal(90, RenderLoadGovernor.BusyPct(0, 0, 0, 20, 100, 100), 6);
        Assert.Equal(60, RenderLoadGovernor.BusyPct(0, 0, 0, 20, 100, 100, 60), 6);
        Assert.Equal(0, RenderLoadGovernor.BusyPct(0, 0, 0, 20, 100, 100, 9999), 6);    // 과대 값 = 0 으로 묶는다
        Assert.Equal(90, RenderLoadGovernor.BusyPct(0, 0, 0, 20, 100, 100, -5), 6);     // 음수 = 빼지 않음
        Assert.True(RenderLoadGovernor.BusyPct(0, 0, 0, 0, 0, 0, 10) < 0);

        Assert.Equal(RenderLoadGovernor.PreviewCutFreeBytes, RenderLoadGovernor.CutFreeBytes(fastPreview: true, upscaleMaster: false));
        Assert.Equal(RenderLoadGovernor.FastCutFreeBytes, RenderLoadGovernor.CutFreeBytes(false, true));
        Assert.Equal(RenderLoadGovernor.MasterCutFreeBytes, RenderLoadGovernor.CutFreeBytes(false, false));
        Assert.InRange(RenderLoadGovernor.FastCutFreeBytes, RenderLoadGovernor.PreviewCutFreeBytes + 1, RenderLoadGovernor.MasterCutFreeBytes - 1);

        var load = new RenderLoadSample(10, 3 * GB);
        Assert.Equal(3, RenderLoadGovernor.ThrottleCutLimit(8, load, RenderLoadGovernor.MasterCutFreeBytes));
        Assert.Equal((int)(3 * GB / RenderLoadGovernor.FastCutFreeBytes), RenderLoadGovernor.ThrottleCutLimit(8, load, RenderLoadGovernor.FastCutFreeBytes));   // ⚡ 고속 렌더는 덜 깎는다
        Assert.Equal(RenderLoadGovernor.ThrottleCutLimit(8, load, false), RenderLoadGovernor.ThrottleCutLimit(8, load, RenderLoadGovernor.MasterCutFreeBytes));   // 종전 오버로드 = 종전 값
        Assert.True(RenderLoadGovernor.MemoryAllowsAnotherCut(RenderLoadGovernor.FastCutFreeBytes, RenderLoadGovernor.FastCutFreeBytes));
        Assert.False(RenderLoadGovernor.MemoryAllowsAnotherCut(RenderLoadGovernor.FastCutFreeBytes - 1, RenderLoadGovernor.FastCutFreeBytes));
        Assert.True(PhotoStoryRenderProfile.Fast.UpscaleMaster && !PhotoStoryRenderProfile.Master.UpscaleMaster);
    }

    // ───────────── 4. 🎬 Wan 슬롯 가드 ─────────────

    [Theory]
    [InlineData("slot01_v1.mp4", 1, 1)]
    [InlineData("SLOT7_V12.MP4", 7, 12)]
    [InlineData(@"C:\wan\slot99_v9999.mp4", 99, 9999)]
    public void WanSlotName_Parses(string path, int slot, int version)
    {
        Assert.True(WanCutSlotGuard.TryParse(path, out var n));
        Assert.Equal(new WanSlotName(slot, version), n);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("slot01_v1.jpg")]      // 영상 아님
    [InlineData("slot00_v1.mp4")]      // 슬롯 0
    [InlineData("slot100_v1.mp4")]     // 3자리 슬롯
    [InlineData("slot01_v0.mp4")]
    [InlineData("slot01_v10000.mp4")]
    [InlineData("slot01.mp4")]
    [InlineData("slot01_v1_final.mp4")]
    [InlineData("myslot01_v1.mp4")]
    [InlineData("slot-1_v1.mp4")]
    public void WanSlotName_RejectsEverythingElse(string? path)
    {
        Assert.False(WanCutSlotGuard.TryParse(path, out _));
        Assert.Null(WanCutSlotGuard.CacheTag(path));
    }

    [Fact]
    public void WanSlot_NextVersion_NeverPointsAtAnExistingFile()
    {
        Assert.Equal("slot03_v1.mp4", WanCutSlotGuard.FileName(3, 1));
        Assert.Equal("wan:slot03:v2", WanCutSlotGuard.CacheTag(Path.Combine(_dir, "slot03_v2.mp4")));
        Assert.Equal(Path.Combine(_dir, "slot03_v1.mp4"), WanCutSlotGuard.NextVersionPath(_dir, 3));
        Assert.Equal(Path.Combine(_dir, "none", "slot03_v1.mp4"), WanCutSlotGuard.NextVersionPath(Path.Combine(_dir, "none"), 3));   // 폴더 없음 = v1

        Media("slot03_v1.mp4");
        Media("slot03_v4.mp4");
        Media("slot04_v9.mp4");          // 다른 슬롯은 세지 않는다
        Media("slot03_v7.jpg");          // 영상이 아니면 세지 않는다
        var next = WanCutSlotGuard.NextVersionPath(_dir, 3)!;
        Assert.Equal(Path.Combine(_dir, "slot03_v5.mp4"), next);   // 최고 버전 + 1(빈 번호 v2 · v3 을 되살리지 않는다 = 이전 결과와 혼동 없음)
        Assert.False(File.Exists(next));
        Assert.Throws<ArgumentOutOfRangeException>(() => WanCutSlotGuard.NextVersionPath(_dir, 0));
    }

    [Fact]
    public void WanMix_Inspect_CountsSlots_Adjacency_Duplicates_AndTheRecommendedLimit()
    {
        var cards = new List<PhotoStoryCard>();
        foreach (var name in new[] { "a.jpg", "slot01_v1.mp4", "b.jpg", "c.jpg", "clip.mp4", "slot01_v2.mp4", "d.jpg", "e.jpg", "f.jpg" })
            cards.Add(new PhotoStoryCard { ImagePath = name, DurationSec = 2 });
        var mix = WanCutSlotGuard.Inspect(cards);
        Assert.Equal((9, 3, 2, 1, 1, 1, 2), (mix.TotalCuts, mix.VideoCuts, mix.SlotCuts, mix.UnversionedCuts, mix.AdjacentPairs, mix.DuplicateSlots, mix.RecommendedMax));
        Assert.Equal(1, mix.OverRecommended);
        Assert.True(mix.HasWarning);
        Assert.StartsWith("⚠ 영상 컷 3/9컷 · 24fps 무음 정규화 · 슬롯 캐시 분리 2컷", mix.SummaryKo);
        Assert.Contains("슬롯 이름 아님 1컷(slotNN_vK.mp4 권장)", mix.SummaryKo);
        Assert.Contains("권장 2컷 초과", mix.SummaryKo);
        Assert.Contains("영상 컷 연속 1곳", mix.SummaryKo);
        Assert.Contains("같은 슬롯 중복 1개", mix.SummaryKo);

        var clean = WanCutSlotGuard.Inspect(cards.Take(4).ToList()) with { EdgeDissolvedCuts = 1 };
        Assert.False(clean.HasWarning);
        Assert.Equal("🎬 영상 컷 1/4컷 · 24fps 무음 정규화 · 슬롯 캐시 분리 1컷 · 경계 디졸브 1컷", clean.SummaryKo);
        Assert.Equal("", WanCutSlotGuard.Inspect(Cards("zoom_in")).SummaryKo);
        Assert.Equal(2, WanCutSlotGuard.RecommendedMaxVideoCuts(5));
        Assert.Equal(4, WanCutSlotGuard.RecommendedMaxVideoCuts(18));

        var report = new PhotoStoryDeliveryReport(true, PhotoStoryDeliveryIssue.None, "요약");
        Assert.Equal("요약", PhotoStoryDeliveryGate.WithVideoMixNote(report, clean).SummaryKo);            // 정보만 = 요약 불변
        Assert.Equal(clean.SummaryKo, PhotoStoryDeliveryGate.WithVideoMixNote(report, clean).VideoMixNoteKo);
        Assert.Equal("요약 · " + mix.SummaryKo, PhotoStoryDeliveryGate.WithVideoMixNote(report, mix).SummaryKo);   // 확인 항목 = 요약 끝에도
        Assert.True(PhotoStoryDeliveryGate.WithVideoMixNote(report, mix).IsDeliverable);                    // 납품 판정은 불변
        Assert.Same(report, PhotoStoryDeliveryGate.WithVideoMixNote(report, null));
    }

    [Fact]
    public void WanCutClip_MustBeSilent_24Fps_AtTheCutResolution()
    {
        Assert.True(WanCutSlotGuard.IsNormalized(null, 1920, 1080));   // 실측 안 함 = 판정 생략
        Assert.True(WanCutSlotGuard.IsNormalized(new StitchProbe(1920, 1080, HasAudio: false, Fps: 24), 1920, 1080));
        Assert.True(WanCutSlotGuard.IsNormalized(new StitchProbe(1920, 1080, HasAudio: false), 1920, 1080));           // fps 모름
        Assert.False(WanCutSlotGuard.IsNormalized(new StitchProbe(1920, 1080, HasAudio: true, Fps: 24), 1920, 1080));   // 소리가 남았다
        Assert.False(WanCutSlotGuard.IsNormalized(new StitchProbe(1920, 1080, HasAudio: false, Fps: 16), 1920, 1080));  // Wan 원본 16fps 그대로
        Assert.False(WanCutSlotGuard.IsNormalized(new StitchProbe(832, 480, HasAudio: false, Fps: 24), 1920, 1080));
        var mix = WanCutSlotGuard.Inspect([new PhotoStoryCard { ImagePath = "slot01_v1.mp4" }]) with { SpecViolations = 1 };
        Assert.True(mix.HasWarning);
        Assert.Contains("규격 위반 1컷", mix.SummaryKo);
    }

    [Fact]
    public void WanSlotCut_CacheKey_SeparatesVersions_AndFollowsContent_NotPathOrTimestamp()
    {
        var v1 = Media("slot01_v1.mp4", "generation-one");
        var v2 = Media("slot01_v2.mp4", "generation-one");   // 같은 내용 · 다른 버전
        var plain = Media("clip.mp4", "generation-one");
        var k1 = PhotoStoryService.CutCacheKey(v1, null, ["-i", v1, "-filter_complex", "g", "o.mp4"], "o.mp4")!;
        var k2 = PhotoStoryService.CutCacheKey(v2, null, ["-i", v2, "-filter_complex", "g", "o.mp4"], "o.mp4")!;
        Assert.NotEqual(k1, k2);   // 슬롯 · 버전 표지가 키에 들어간다

        // 같은 버전 파일을 다른 내용으로 덮어쓰면 다른 키
        File.WriteAllText(v1, "generation-two-regenerated");
        var k1b = PhotoStoryService.CutCacheKey(v1, null, ["-i", v1, "-filter_complex", "g", "o.mp4"], "o.mp4")!;
        Assert.NotEqual(k1, k1b);
        // 원래 내용을 다시 저장(수정 시각만 달라짐 — 종전 경로 · 시각 지문이면 다른 키) = 같은 키: 불필요한 재렌더 없음
        File.WriteAllText(v1, "generation-one");
        File.SetLastWriteTimeUtc(v1, DateTime.UtcNow.AddMinutes(7));
        Assert.Equal(k1, PhotoStoryService.CutCacheKey(v1, null, ["-i", v1, "-filter_complex", "g", "o.mp4"], "o.mp4"));

        // 슬롯 이름이 아닌 영상 = 종전 키(소스 지문 + 인자) 그대로
        var expected = PhotoStoryCutCache.ComputeKey(PhotoStoryCutCache.SourceFingerprint(plain)!, ["-i", plain, "-filter_complex", "g", "o.mp4"], plain, "o.mp4");
        Assert.Equal(expected, PhotoStoryService.CutCacheKey(plain, null, ["-i", plain, "-filter_complex", "g", "o.mp4"], "o.mp4"));
        Assert.NotEqual(PhotoStoryCutCache.EdgePrefix, PhotoStoryCutCache.BurnPrefix);
        Assert.DoesNotContain(PhotoStoryCutCache.EdgePrefix, new[] { PhotoStoryCutCache.BurnPrefix, PhotoStoryCutCache.BgmAudioPrefix, PhotoStoryCutCache.OutroPrefix });
    }

    [Fact]
    public void EdgeDissolve_TargetsOnlyPhotoVideoBoundaries_WithoutAWhipPan()
    {
        var cards = new List<PhotoStoryCard>
        {
            new() { ImagePath = "a.jpg" }, new() { ImagePath = "slot01_v1.mp4" }, new() { ImagePath = "b.jpg" },
            new() { ImagePath = "slot02_v1.mp4" }, new() { ImagePath = "slot03_v1.mp4" }, new() { ImagePath = "c.jpg", MotionKey = "whip_pan" },
        };
        Assert.Equal((false, false), WanCutSlotGuard.EdgeDissolveSides(cards, 0));   // 사진 컷은 다시 쓰지 않는다
        Assert.Equal((true, true), WanCutSlotGuard.EdgeDissolveSides(cards, 1));
        Assert.Equal((true, false), WanCutSlotGuard.EdgeDissolveSides(cards, 3));    // 뒤가 영상 = 그 경계는 그대로
        Assert.Equal((false, false), WanCutSlotGuard.EdgeDissolveSides(cards, 4));   // 앞이 영상 · 뒤가 휩 팬 전환
        Assert.Equal((false, false), WanCutSlotGuard.EdgeDissolveSides(cards, 9));

        // 영상 자신의 비중: 머리 1/7 → 6/7 · 본문 1 · 꼬리 6/7 → 1/7 (0 · 1 로 시작/끝나지 않아 이웃 경계 프레임이 두 번 나오지 않는다)
        const int k = WanCutSlotGuard.EdgeDissolveFrames;
        Assert.Equal(1.0 / (k + 1), WanCutSlotGuard.EdgeSelfWeight(0, 48, true, true), 9);
        Assert.Equal((double)k / (k + 1), WanCutSlotGuard.EdgeSelfWeight(k - 1, 48, true, true), 9);
        Assert.Equal(1, WanCutSlotGuard.EdgeSelfWeight(k, 48, true, true));
        Assert.Equal(1, WanCutSlotGuard.EdgeSelfWeight(48 - k - 1, 48, true, true));
        Assert.Equal((double)k / (k + 1), WanCutSlotGuard.EdgeSelfWeight(48 - k, 48, true, true), 9);
        Assert.Equal(1.0 / (k + 1), WanCutSlotGuard.EdgeSelfWeight(47, 48, true, true), 9);
        Assert.Equal(1, WanCutSlotGuard.EdgeSelfWeight(0, 48, false, true));
    }

    [Fact]
    public void EdgeDissolveArgs_KeepTheFrameCount_AndTheSilentStandardClipSpec()
    {
        var p = PhotoStoryRenderProfile.Master;
        Assert.Null(PhotoStoryComposer.BuildVideoEdgeDissolveArgs("v.mp4", null, null, 48, p, "o.mp4"));
        Assert.Null(PhotoStoryComposer.BuildVideoEdgeDissolveArgs("v.mp4", "a.mp4", "c.mp4", 12, p, "o.mp4"));   // 머리 + 꼬리가 겹칠 길이

        var both = PhotoStoryComposer.BuildVideoEdgeDissolveArgs("v.mp4", "a.mp4", "c.mp4", 48, p, "o.mp4")!;
        var graph = both[Array.IndexOf(both, "-filter_complex") + 1];
        Assert.Equal(3, both.Count(static a => a == "-i"));
        Assert.Equal("a.mp4", both[Array.IndexOf(both, "-sseof") + 3]);   // 앞 컷은 끝 0.5초만 읽는다
        Assert.Contains("[1:v]reverse,trim=end_frame=1,", graph);
        Assert.Contains("blend=all_expr='A*(T*24+1)/7+B*(1-(T*24+1)/7)':enable='lt(n,6)'", graph);   // 프레임 번호 = T×24(식의 N 은 1부터 센다 — 실 ffmpeg 테스트가 비중을 실측)
        Assert.Contains("[2:v]trim=end_frame=1,", graph);
        Assert.Contains("blend=all_expr='A*(48-T*24)/7+B*(1-(48-T*24)/7)':enable='gte(n,42)'", graph);
        Assert.Equal("48", both[Array.IndexOf(both, "-frames:v") + 1]);
        Assert.Contains("-an", both);
        Assert.Equal(MotionFilterCompiler.StandardTimescale.ToString(Inv), both[Array.IndexOf(both, "-video_track_timescale") + 1]);
        Assert.Equal("o.mp4", both[^1]);

        var tailOnly = PhotoStoryComposer.BuildVideoEdgeDissolveArgs("v.mp4", null, "c.mp4", 48, p, "o.mp4")!;
        var tailGraph = tailOnly[Array.IndexOf(tailOnly, "-filter_complex") + 1];
        Assert.Equal(2, tailOnly.Count(static a => a == "-i"));
        Assert.DoesNotContain("-sseof", tailOnly);
        Assert.Contains("[1:v]trim=end_frame=1,", tailGraph);
        Assert.DoesNotContain("lt(n,6)", tailGraph);
    }

    private static readonly FfmpegProber Probe1080 = (_, _, _) => Task.FromResult<StitchProbe?>(new StitchProbe(1920, 1080, HasAudio: false, Fps: 24));

    private static Func<BrandOutro?, FFmpegVideoStitchService> Stitcher(FfmpegRunner runner)
        => outro => new FFmpegVideoStitchService(() => "ffmpeg", runner, Probe1080)
        {
            StreamSpecProber = static (_, _, _) => Task.FromResult<StitchStreamSpec?>(new StitchStreamSpec("h264", "yuv420p", null, 0, 0)),
            BrandOutroProvider = () => outro, OutroFontResolver = static () => null,
            SubtitlePostProcessorOverride = new PromptFlowStudio.Services.Export.SubtitlePostProcessor(Path.Combine(Path.GetTempPath(), "pfs_no_dict_" + Guid.NewGuid().ToString("N") + ".json")),
        };

    [Fact]
    public async Task Render_RunsTheEdgeDissolvePass_OnlyWhenEnabled_AndReportsTheWanMix()
    {
        var calls = new List<string[]>();
        FfmpegRunner runner = (_, args, _) =>
        {
            var a = args.ToArray();
            lock (calls) calls.Add(a);
            File.WriteAllText(a[^1], "out");
            return Task.FromResult(true);
        };
        var project = new PhotoStoryProject { Title = "혼용", BrandOutro = false, TransitionSfx = false, AutoColorHarmonize = false, SubjectFraming = false };
        project.Cards.Add(new PhotoStoryCard { ImagePath = Media("a.jpg"), DurationSec = 2 });
        project.Cards.Add(new PhotoStoryCard { ImagePath = Media("slot01_v1.mp4"), DurationSec = 2 });
        project.Cards.Add(new PhotoStoryCard { ImagePath = Media("b.jpg"), DurationSec = 2 });

        // 주입 실행기 기본 = 디졸브 패스 없음(종전 실행 횟수 · 인자 유지)
        var off = await new PhotoStoryService(() => "ffmpeg", runner, Stitcher(runner)).RenderAsync(project, Path.Combine(_dir, "off", "o.mp4"), null, null);
        Assert.True(off.Ok, off.Message);
        Assert.DoesNotContain(calls, static a => a.Contains("-sseof"));
        Assert.Contains("슬롯 캐시 분리 1컷", off.Message);
        Assert.DoesNotContain("경계 디졸브", off.Message);

        calls.Clear();
        var on = await new PhotoStoryService(() => "ffmpeg", runner, Stitcher(runner)) { VideoEdgeDissolve = true }.RenderAsync(project, Path.Combine(_dir, "on", "o.mp4"), null, null);
        Assert.True(on.Ok, on.Message);
        var edge = Assert.Single(calls, static a => a.Contains("-sseof"));
        Assert.Equal(3, edge.Count(static a => a == "-i"));                    // 영상 컷 + 앞 사진 컷 + 뒤 사진 컷
        Assert.EndsWith("photo_01.mp4", edge[Array.IndexOf(edge, "-i") + 1]);  // 다시 쓰는 것은 영상 컷 클립뿐
        Assert.EndsWith("photo_01.mp4.edge.mp4", edge[^1]);
        Assert.Contains("🎬 영상 컷 1/3컷 · 24fps 무음 정규화 · 슬롯 캐시 분리 1컷 · 경계 디졸브 1컷", on.Message);
        Assert.Equal("🎬 영상 컷 1/3컷 · 24fps 무음 정규화 · 슬롯 캐시 분리 1컷 · 경계 디졸브 1컷", on.Delivery!.VideoMixNoteKo);
        Assert.Equal("2.5D 대상 컷 없음", on.Delivery.DepthStateKo);            // 줌 인만 있는 구성
    }

    // ───────────── 5. 화면 결선(소스 가드) ─────────────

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
    public void Page_ShowsDepthStrength_AndTheViewModelCarriesBeatFlags()
    {
        var page = File.ReadAllText(Path.Combine(Root, "PromptFlowStudio", "Blazor", "Pages", "PhotoStory.razor"));
        Assert.Contains("data-pst-depth-strength=", page);
        Assert.Contains("@(delivery.DepthStrengthKo)", page);
        Assert.Contains("delivery.DepthFallbackReasonKo", page);
        Assert.Contains(".pst-chip-sub{", page);
        var vm = File.ReadAllText(Path.Combine(Root, "PromptFlowStudio", "ViewModels", "PhotoStoryViewModel.cs"));
        Assert.Contains("PhotoStoryComposer.ApplyBeatSnapFlags(Project.Cards, snapped.Snap);", vm);
    }
}

/// <summary>
/// 📸 31차 실 ffmpeg 실측(없으면 생략 · <c>PFS_FFMPEG</c> 로 경로 지정) — 깊이 컷 광원 스윕(전경만 · 색 유지) · 공동 분석 = 개별 분석 · 경계 디졸브(프레임 수 불변 · 섞임 비중).
/// </summary>
[Trait("Category", "FastUnit")]
[Collection("SerialHeavyFfmpeg")]
public sealed class PhotoStoryThirtyFirstPassRealFfmpegTests : IDisposable
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pfs_photostory_31st_real_" + Guid.NewGuid().ToString("N"));
    private readonly Xunit.Abstractions.ITestOutputHelper _output;

    public PhotoStoryThirtyFirstPassRealFfmpegTests(Xunit.Abstractions.ITestOutputHelper output)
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

    private async Task<string> MakeAsync(string ff, string name, params string[] args)
    {
        var path = Path.Combine(_dir, name);
        var r = await RunAsync(ff, ["-y", "-hide_banner", "-loglevel", "error", .. args, path]);
        Assert.True(r.Code == 0 && File.Exists(path) && new FileInfo(path).Length > 0, r.Err);
        return path;
    }

    /// <summary>영상 전체 프레임을 <paramref name="w"/>×<paramref name="h"/> 원시 프레임 열로 디코드(<paramref name="pixFmt"/> = rgb24 · yuv444p).</summary>
    private async Task<byte[]> FramesAsync(string ff, string video, int w, int h, string pixFmt)
    {
        var raw = Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".raw");
        var r = await RunAsync(ff, ["-y", "-hide_banner", "-loglevel", "error", "-i", video,
            "-vf", "scale=" + w.ToString(Inv) + ":" + h.ToString(Inv) + ":flags=area", "-f", "rawvideo", "-pix_fmt", pixFmt, raw]);
        Assert.True(r.Code == 0 && File.Exists(raw), r.Err);
        return await File.ReadAllBytesAsync(raw);
    }

    [Fact]
    [Trait("Speed", "Slow")]
    public async Task RealFfmpeg_DepthCut_SweepsLightOverTheForegroundOnly_AndKeepsColor()
    {
        if (Ffmpeg() is not { } ff) return;
        // 단색(채도 있는 파랑) 사진 + 가운데 흰 원 깊이 맵 → 화면 밝기 차이는 광원 스윕에서만 나온다
        var photo = await MakeAsync(ff, "flat.png", "-f", "lavfi", "-i", "color=c=0x3060a0:s=1280x720", "-frames:v", "1");
        var depthMap = await MakeAsync(ff, "flat.depth.png", "-f", "lavfi", "-i", "color=c=black:s=640x360,format=gray,geq=lum='255*lt(hypot(X-320,Y-180),110)'", "-frames:v", "1");
        var look = new PhotoStoryLook(true, false, false, false) { DualLayer = true };
        const double seconds = 2.0;
        var dump = Environment.GetEnvironmentVariable("PFS_BENCH_OUT") is { Length: > 0 } d && Directory.Exists(d) ? d : null;   // 눈으로 확인할 클립 보관(opt-in)
        async Task<byte[]> RenderAsync(string source, string name, string? depth)
        {
            var clip = Path.Combine(_dir, name);
            var args = PhotoStoryComposer.BuildStillClipArgs(source, "parallax", seconds, 1280, 720, false, clip, PhotoStoryRenderProfile.Master, fill: true, SubjectFocalPoint.Center, null, look, depth, CutEase.Carry);
            Assert.NotNull(args);
            var r = await RunAsync(ff, args);
            Assert.True(r.Code == 0 && File.Exists(clip), r.Err);
            if (dump is not null) File.Copy(clip, Path.Combine(dump, "p31_" + name), overwrite: true);
            return await FramesAsync(ff, clip, 16, 9, "yuv444p");
        }
        var withDepth = await RenderAsync(photo, "depth.mp4", depthMap);
        var ellipse = await RenderAsync(photo, "ellipse.mp4", null);

        // 채색 · 질감 장면에서도 색이 남는다 — 휘도 전용 합성 그래프가 단색 사진에서만 통과하고 실제 장면을 흑백으로 만드는 사고 방지(화면 전체 평균 채도 대조)
        var scene = await MakeAsync(ff, "scene.jpg", "-f", "lavfi", "-i", "testsrc2=s=1280x720", "-frames:v", "1", "-q:v", "2");
        var sceneDepth = await RenderAsync(scene, "scene_depth.mp4", depthMap);
        var sceneEllipse = await RenderAsync(scene, "scene_ellipse.mp4", null);
        static double Chroma(byte[] data, int f)
        {
            double sum = 0;
            for (var i = 0; i < 16 * 9; i++) sum += Math.Abs(data[f * 432 + 144 + i] - 128) + Math.Abs(data[f * 432 + 288 + i] - 128);
            return sum / (16 * 9);
        }
        double chromaDepth = Chroma(sceneDepth, 24), chromaEllipse = Chroma(sceneEllipse, 24);
        _output.WriteLine("scene chroma depth/ellipse " + chromaDepth.ToString("0.0", Inv) + "/" + chromaEllipse.ToString("0.0", Inv));
        Assert.True(chromaEllipse > 8, "기준 컷 채도가 너무 낮습니다: " + chromaEllipse.ToString(Inv));
        Assert.InRange(chromaDepth / chromaEllipse, 0.9, 1.1);

        const int w = 16, h = 9, plane = w * h, frame = plane * 3, frames = 48;
        Assert.Equal(frames * frame, withDepth.Length);   // 프레임 수 = 길이 × 24(스윕 합성이 프레임을 늘리거나 줄이지 않는다)
        Assert.Equal(frames * frame, ellipse.Length);
        static int At(byte[] data, int f, int p, int x, int y) => data[f * frame + p * plane + y * w + x];

        // 띠가 화면 가운데를 지나는 컷 중앙 프레임: 전경(가운데) 휘도가 배경(모서리)보다 뚜렷이 밝다 · 타원 컷은 차이가 없다
        const int mid = frames / 2;
        int centerY = At(withDepth, mid, 0, 8, 4), cornerY = At(withDepth, mid, 0, 1, 7);
        int ellipseCenterY = At(ellipse, mid, 0, 8, 4), ellipseCornerY = At(ellipse, mid, 0, 1, 7);
        _output.WriteLine("depth mid Y center/corner " + centerY.ToString(Inv) + "/" + cornerY.ToString(Inv) + " · ellipse " + ellipseCenterY.ToString(Inv) + "/" + ellipseCornerY.ToString(Inv)
                        + " · depth first-frame center " + At(withDepth, 0, 0, 8, 4).ToString(Inv));
        Assert.True(centerY - cornerY >= 12, "전경에 광원 스윕이 실리지 않았습니다: " + centerY.ToString(Inv) + " vs " + cornerY.ToString(Inv));
        Assert.InRange(ellipseCenterY - ellipseCornerY, -4, 4);
        Assert.InRange(cornerY - ellipseCornerY, -4, 4);                    // 배경(깊이 0)은 스윕 없는 컷과 같은 밝기
        Assert.True(centerY - At(withDepth, 0, 0, 8, 4) >= 8);              // 컷 시작에는 띠가 아직 가운데에 없다(시간에 따라 이동)
        // 색 유지: 스윕이 지나는 전경도 색차(U · V)는 스윕 없는 컷과 같고, 무채색(128)이 아니다 — 휘도 전용 합성이 화면을 흑백으로 만들지 않는다
        for (var p = 1; p <= 2; p++)
        {
            Assert.InRange(At(withDepth, mid, p, 8, 4) - At(ellipse, mid, p, 8, 4), -4, 4);
            Assert.True(Math.Abs(At(withDepth, mid, p, 8, 4) - 128) >= 10, "색차가 중립입니다(흑백화): plane " + p.ToString(Inv));
        }
    }

    [Fact]
    [Trait("Speed", "Slow")]
    public async Task RealFfmpeg_JointAnalysis_MatchesTheSeparateAnalyzers()
    {
        if (Ffmpeg() is not { } ff) return;
        var photo = await MakeAsync(ff, "scene.jpg", "-f", "lavfi", "-i", "testsrc2=s=1600x1066,eq=saturation=0.7", "-frames:v", "1");
        var joint = await PhotoStoryJointAnalyzer.AnalyzeFileAsync(ff, photo, _dir);
        var focal = await ImageFocalPointAnalyzer.AnalyzeFileAsync(ff, photo, _dir);
        var tone = await SceneColorHarmonizer.AnalyzeFileAsync(ff, photo, _dir);
        Assert.NotNull(focal);
        Assert.NotNull(tone);
        Assert.Equal(focal, joint.Focal);   // 같은 디코드 · 같은 필터 = 같은 결과(컷 캐시 키가 흔들리지 않는다)
        Assert.Equal(tone, joint.Tone);
        Assert.Empty(Directory.GetFiles(_dir, "pfs_*"));   // 임시 원시 프레임 정리
        Assert.Equal(default, await PhotoStoryJointAnalyzer.AnalyzeFileAsync(ff, Path.Combine(_dir, "missing.jpg"), _dir));
    }

    [Fact]
    [Trait("Speed", "Slow")]
    public async Task RealFfmpeg_EdgeDissolve_KeepsEveryFrame_AndBlendsTheNeighbourEdgeFrames()
    {
        if (Ffmpeg() is not { } ff) return;
        const int frames = 48;
        Task<string> ClipAsync(string name, string color) => MakeAsync(ff, name, "-f", "lavfi", "-i", "color=c=" + color + ":s=320x180:r=24:d=2",
            "-c:v", "libx264", "-preset", "ultrafast", "-crf", "12", "-pix_fmt", "yuv420p", "-video_track_timescale", "24000", "-an");
        var prev = await ClipAsync("prev.mp4", "red");
        var video = await ClipAsync("video.mp4", "blue");
        var next = await ClipAsync("next.mp4", "0x00ff00");
        var output = Path.Combine(_dir, "edge.mp4");
        var args = PhotoStoryComposer.BuildVideoEdgeDissolveArgs(video, prev, next, frames, PhotoStoryRenderProfile.Master, output);
        Assert.NotNull(args);
        var run = await RunAsync(ff, args);
        Assert.True(run.Code == 0 && File.Exists(output), run.Err);

        var rgb = await FramesAsync(ff, output, 1, 1, "rgb24");
        Assert.Equal(frames * 3, rgb.Length);   // 프레임 수 불변(48 → 48)
        (int R, int G, int B) Px(int f) => (rgb[f * 3], rgb[f * 3 + 1], rgb[f * 3 + 2]);
        _output.WriteLine(string.Join(" ", Enumerable.Range(0, frames).Select(f => f.ToString(Inv) + ":" + Px(f).R.ToString(Inv) + "/" + Px(f).G.ToString(Inv) + "/" + Px(f).B.ToString(Inv))));
        const int k = WanCutSlotGuard.EdgeDissolveFrames;
        // 머리: 앞 컷(빨강)이 프레임마다 줄고 영상(파랑)이 는다 — 첫 프레임도 영상이 조금 섞여 있다(앞 컷의 마지막 프레임과 같은 화면이 아님)
        Assert.True(Px(0).R > Px(0).B && Px(0).B > 15, "첫 프레임 섞임 비중");
        for (var f = 1; f < k; f++) Assert.True(Px(f).R < Px(f - 1).R && Px(f).B > Px(f - 1).B, "머리 디졸브 단조 " + f.ToString(Inv));
        // 본문: 영상 그대로
        for (var f = k; f < frames - k; f++) Assert.True(Px(f).B > 200 && Px(f).R < 30 && Px(f).G < 30, "본문 프레임 " + f.ToString(Inv));
        // 꼬리: 뒤 컷(초록)이 늘고 마지막 프레임도 영상이 조금 남는다
        for (var f = frames - k + 1; f < frames; f++) Assert.True(Px(f).G > Px(f - 1).G && Px(f).B < Px(f - 1).B, "꼬리 디졸브 단조 " + f.ToString(Inv));
        Assert.True(Px(frames - 1).G > Px(frames - 1).B && Px(frames - 1).B > 15, "마지막 프레임 섞임 비중");
        // 규격: 무음 · 24fps · 원래 해상도(합본 직통 복사 조건 유지)
        var probe = (await MediaProbeCache.Shared.GetAsync(ff, output, CancellationToken.None))?.Probe;
        Assert.NotNull(probe);
        Assert.True(WanCutSlotGuard.IsNormalized(probe, 320, 180), "규격 이탈: " + probe);
    }
}
