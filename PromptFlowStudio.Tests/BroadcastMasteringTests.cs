using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using PromptFlowStudio.Services.Batch;
using PromptFlowStudio.Services.Engines;
using PromptFlowStudio.Services.Export;
using PromptFlowStudio.Services.Render;
using PromptFlowStudio.Services.Storyboard;
using PromptFlowStudio.ViewModels;
using Xunit;

namespace PromptFlowStudio.Tests;

/// <summary>
/// 🎥 이징 → FFmpeg 모션 컴파일러 + 스토리보드 컷 드롭다운 · 🎚 BGM 사이드체인 덕킹(−8dB) + 마스터 리미터 ·
/// 📖 로컬 고유명사 사전 + 한국어 2줄 줄바꿈 · 🗂 RepoSourceSnapshot(저장소 1회 스캔 공유) 회귀 잠금.
/// </summary>
[Trait("Category", "FastUnit")]
public sealed class BroadcastMasteringTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pfs_master_" + Guid.NewGuid().ToString("N"));

    public BroadcastMasteringTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static readonly FfmpegProber Probe832 = (_, _, _) => Task.FromResult<StitchProbe?>(new StitchProbe(832, 480, HasAudio: false, Fps: 24));

    private string Cut(string name)
    {
        var p = Path.Combine(_dir, name);
        File.WriteAllText(p, "v");
        return p;
    }

    // ───────────── 1. 모션 컴파일러 ─────────────

    [Fact]
    public void MotionCompiler_AllFivePresets_CompileToZoompan_WithPresetDurationsInFrames()
    {
        foreach (var preset in CinematicMotionPresets.All)
        {
            var f = MotionFilterCompiler.Compile(preset.Key, 1920, 1080, 30);
            Assert.NotNull(f);
            Assert.Contains("zoompan=z='", f);
            Assert.Contains(":d=1:s=1920x1080:fps=30", f);        // 입력 1프레임 = 출력 1프레임 · 해상도/FPS 보존
            Assert.EndsWith(",setsar=1,format=yuv420p", f);
            Assert.DoesNotContain("scale=iw*2", f);               // 1080p 는 슈퍼샘플 생략
        }
        // 길이(초) × FPS = 진행도 분모 프레임 수: 오버슈트 0.5s → 15f · 오빗/패럴랙스 3.0s → 90f · 휩 팬 0.3s → 9f
        Assert.Contains("clip(on/15,0,1)", MotionFilterCompiler.Compile("overshoot", 1920, 1080, 30));
        Assert.Contains("clip(on/90,0,1)", MotionFilterCompiler.Compile("orbit", 1920, 1080, 30));
        Assert.Contains("clip(on/90,0,1)", MotionFilterCompiler.Compile("parallax", 1920, 1080, 30));
        Assert.Contains("clip(on/9,0,1)", MotionFilterCompiler.Compile("whip_pan", 1920, 1080, 30));
        // 스태거: 기본 간격 0.1s(범위 0.07~0.16) → 30fps 에서 3f·6f 지연, 단계 길이 0.35s = 10.5f
        var stagger = MotionFilterCompiler.Compile("stagger", 1920, 1080, 30)!;
        Assert.Contains("clip(on/10.5,0,1)", stagger);
        Assert.Contains("clip((on-3)/10.5,0,1)", stagger);
        Assert.Contains("clip((on-6)/10.5,0,1)", stagger);
    }

    [Fact]
    public void MotionCompiler_Expressions_MirrorEasingFormulas()
    {
        Assert.Contains("1+2.70158*pow(", MotionFilterCompiler.Compile("overshoot", 1280, 720, 30));     // easeOutBack(c3 = 1.70158 + 1)
        Assert.Contains("+1.70158*pow(", MotionFilterCompiler.Compile("overshoot", 1280, 720, 30));
        Assert.Contains("(1-cos(PI*", MotionFilterCompiler.Compile("orbit", 1280, 720, 30));              // easeInOutSine
        Assert.Contains("x='(iw-iw/zoom)*(0.5+0.5*cos(2*PI*(", MotionFilterCompiler.Compile("orbit", 1280, 720, 30));
        Assert.Contains("y='(ih-ih/zoom)*(0.5+0.5*sin(2*PI*(", MotionFilterCompiler.Compile("orbit", 1280, 720, 30));
        Assert.Contains("1-pow(-2*", MotionFilterCompiler.Compile("parallax", 1280, 720, 30));            // easeInOutQuad
        var whip = MotionFilterCompiler.Compile("whip_pan", 1280, 720, 30)!;
        Assert.Contains("pow(2,20*", whip);                                                               // easeInOutExpo
        Assert.Contains(",gblur=sigma=18:sigmaV=0:steps=1:enable='lt(t,0.3)'", whip);                     // 0.3초 수평 모션 블러
        Assert.StartsWith("scale=iw*2:ih*2:flags=bicubic,zoompan=", whip);                                // 720p 이하 슈퍼샘플
        Assert.Equal("xfade=transition=slideleft:duration=0.3:offset=4.7", MotionFilterCompiler.CompileWhipPanXfade(4.7));
    }

    [Fact]
    public void MotionCompiler_Sample_FollowsPresetEasing_AndNeverZoomsBelowOne()
    {
        // 오버슈트: 진입 1.112 → 0.5초에 안착 1.012, 그 사이 되튐으로 안착값 아래를 지나지만 줌 ≥ 1
        Assert.Equal(1.112, MotionFilterCompiler.Sample(CinematicMotionKind.Overshoot, 0).Zoom, 6);
        Assert.Equal(MotionFilterCompiler.OvershootRestZoom, MotionFilterCompiler.Sample(CinematicMotionKind.Overshoot, 0.5).Zoom, 6);
        var dipped = false;
        foreach (var kind in Enum.GetValues<CinematicMotionKind>())
            for (var t = 0.0; t <= 4.0; t += 0.01)
            {
                var s = MotionFilterCompiler.Sample(kind, t);
                Assert.True(s.Zoom >= 1.0, kind + " t=" + t.ToString(CultureInfo.InvariantCulture) + " zoom=" + s.Zoom.ToString(CultureInfo.InvariantCulture));
                Assert.InRange(s.XFrac, 0.0, 1.0);
                Assert.InRange(s.YFrac, 0.0, 1.0);
                if (kind == CinematicMotionKind.Overshoot && s.Zoom < MotionFilterCompiler.OvershootRestZoom - 1e-6) dipped = true;
            }
        Assert.True(dipped, "오버슈트가 안착값을 넘는 되튐 구간이 없음");

        // 오빗: 3초에 1회전(시작점 복귀) · 1.5초에 반대편
        var o0 = MotionFilterCompiler.Sample(CinematicMotionKind.Orbit, 0);
        var oMid = MotionFilterCompiler.Sample(CinematicMotionKind.Orbit, 1.5);
        var oEnd = MotionFilterCompiler.Sample(CinematicMotionKind.Orbit, 3.0);
        Assert.Equal(1.0, o0.XFrac, 6);
        Assert.Equal(0.0, oMid.XFrac, 6);
        Assert.Equal(o0.XFrac, oEnd.XFrac, 6);
        // 패럴랙스: 3초 동안 좌 → 우, 줌 1.08 → 1.12
        Assert.Equal(0.0, MotionFilterCompiler.Sample(CinematicMotionKind.Parallax, 0).XFrac, 6);
        Assert.Equal(1.0, MotionFilterCompiler.Sample(CinematicMotionKind.Parallax, 3).XFrac, 6);
        Assert.Equal(1.12, MotionFilterCompiler.Sample(CinematicMotionKind.Parallax, 3).Zoom, 6);
        // 휩 팬: 0.3초 뒤 원본 프레이밍(줌 1 · 중앙 · 블러 해제)
        Assert.True(MotionFilterCompiler.Sample(CinematicMotionKind.WhipPan, 0.1).Blur);
        Assert.Equal(new MotionSample(1, 0.5, 0.5, false), MotionFilterCompiler.Sample(CinematicMotionKind.WhipPan, 0.3));
        // 스태거: 3단계 누적 줌 1.09
        Assert.Equal(1.09, MotionFilterCompiler.Sample(CinematicMotionKind.Stagger, 2).Zoom, 6);
    }

    [Theory]
    [InlineData(null)] [InlineData("")] [InlineData("  ")] [InlineData("dolly")] [InlineData("'; rm -rf")]
    public void MotionCompiler_UnknownKey_ReturnsNull(string? key)
        => Assert.Null(MotionFilterCompiler.Compile(key, 1920, 1080, 30));

    [Fact]
    public void MotionCompiler_BadProbeValues_ReturnNull_AndLabelsShowDurations()
    {
        Assert.Null(MotionFilterCompiler.Compile("orbit", 0, 1080, 30));
        Assert.Null(MotionFilterCompiler.Compile("orbit", 1920, 1080, double.NaN));
        Assert.Null(MotionFilterCompiler.Compile("orbit", 1920, 1080, 0));
        Assert.Contains("s=832x480", MotionFilterCompiler.Compile("orbit", 833, 481, 24));   // 홀수 해상도 → 짝수(yuv420p)
        Assert.Equal("오버슈트 (0.5초)", MotionFilterCompiler.DisplayLabel(CinematicMotionPresets.Overshoot));
        Assert.Equal("스태거 (간격 0.07~0.16초)", MotionFilterCompiler.DisplayLabel(CinematicMotionPresets.Stagger));
        Assert.Equal("오빗 (3.0초)", MotionFilterCompiler.DisplayLabel(CinematicMotionPresets.Orbit));
        Assert.Equal("패럴랙스 (3.0초)", MotionFilterCompiler.DisplayLabel(CinematicMotionPresets.Parallax));
        Assert.Equal("휩 팬 (0.3초)", MotionFilterCompiler.DisplayLabel(CinematicMotionPresets.WhipPan));
    }

    [Fact]
    public async Task StitchCuts_MotionKey_RendersThatCutToStandard_ThenHybridCopyConcat_AndCleansTemps()
    {
        var a = Cut("m1.mp4"); var b = Cut("m2.mp4");
        var cuts = new[] { new StitchCut(a, 3, null, MotionKey: "orbit"), new StitchCut(b, 3, null) };
        var calls = new List<string[]>();
        var svc = new FFmpegVideoStitchService(() => "ffmpeg", (_, args, _) => { calls.Add(args.ToArray()); File.WriteAllText(args[^1], "out"); return Task.FromResult(true); }, Probe832);
        var output = Path.Combine(_dir, "motion_full.mp4");

        var r = await svc.StitchCutsAsync(cuts, output, null, null);

        Assert.True(r.Ok, r.Message);
        Assert.Contains("🎥 카메라 모션 1컷", r.Message);
        Assert.Contains("⚡ 하이브리드", r.Message);
        var motion = Assert.Single(calls, c => c[^1].EndsWith("motion_full.mp4.motion0.ts", StringComparison.Ordinal));
        Assert.Equal(a, motion[Array.IndexOf(motion, "-i") + 1]);
        var vf = motion[Array.IndexOf(motion, "-vf") + 1];
        Assert.Contains("zoompan=z='1.1'", vf);
        Assert.Contains(":s=832x480:fps=24", vf);
        Assert.Contains("clip(on/72,0,1)", vf);                                             // 3.0초 × 24fps
        Assert.EndsWith(",setpts=N/(24*TB)," + MotionFilterCompiler.StandardNormalizeFilter(832, 480), vf);  // 모션 → 타임스탬프 재부여 → 단일 표준 정규화
        // 단일 표준 인코딩(yuv420p · 24fps · timescale 24000 · crf 17) — 모든 렌더 세그먼트 공통
        foreach (var seg in calls.Where(c => c[^1].Contains(MotionFilterCompiler.TempInfix, StringComparison.Ordinal)))
        {
            Assert.Equal("17", seg[Array.IndexOf(seg, "-crf") + 1]);
            Assert.Equal("24000", seg[Array.IndexOf(seg, "-video_track_timescale") + 1]);
            Assert.Equal("24", seg[Array.IndexOf(seg, "-r") + 1]);
            Assert.Equal("yuv420p", seg[Array.IndexOf(seg, "-pix_fmt") + 1]);
        }
        // 규격 불명 컷(스트림 규격 측정기 없음)은 직통 복사 불가 → 모션 없이 표준 정규화만 1회
        var norm = Assert.Single(calls, c => c[^1].EndsWith("motion_full.mp4.motion1.ts", StringComparison.Ordinal));
        Assert.Equal(MotionFilterCompiler.StandardNormalizeFilter(832, 480), norm[Array.IndexOf(norm, "-vf") + 1]);
        // 최종 결합은 재인코딩 없는 concat copy
        var stitch = Assert.Single(calls, c => c[^1] == Path.GetFullPath(output));
        Assert.Contains("concat", stitch);
        Assert.Equal("copy", stitch[Array.IndexOf(stitch, "-c") + 1]);
        Assert.DoesNotContain("libx264", stitch);
        Assert.Equal(3, calls.Count);
        Assert.Empty(Directory.GetFiles(_dir, "*.motion*"));                            // 임시본 정리
        Assert.Equal("v", File.ReadAllText(a));                                             // 원본 컷 파일 불변(캐시 재합본 보호)
    }

    [Fact]
    public async Task StitchCuts_MotionRenderFails_KeepsOriginalCut_AndStillStitchesLossless()
    {
        var a = Cut("f1.mp4"); var b = Cut("f2.mp4");
        var cuts = new[] { new StitchCut(a, 3, null, MotionKey: "whip_pan"), new StitchCut(b, 3, null) };
        var calls = new List<string[]>();
        var svc = new FFmpegVideoStitchService(() => "ffmpeg", (_, args, _) =>
        {
            calls.Add(args.ToArray());
            if (args[^1].Contains(MotionFilterCompiler.TempInfix, StringComparison.Ordinal)) return Task.FromResult(false);   // 모션 인코딩 실패
            File.WriteAllText(args[^1], "out");
            return Task.FromResult(true);
        }, Probe832);

        var r = await svc.StitchCutsAsync(cuts, Path.Combine(_dir, "fail_full.mp4"), null, null);

        Assert.True(r.Ok, r.Message);
        Assert.Contains("카메라 모션 생략 1컷(원본 유지)", r.Message);
        Assert.DoesNotContain("🎥 카메라 모션", r.Message);
        Assert.Contains(calls, c => c.Contains("concat") && c.Contains("copy"));            // 모션 0컷 → 종전 무손실 경로
        Assert.Empty(Directory.GetFiles(_dir, "*.motion*"));
    }

    [Fact]
    public async Task StitchCuts_NoMotionKey_MakesNoExtraFfmpegCalls()
    {
        var cuts = new[] { new StitchCut(Cut("n1.mp4"), 3, null), new StitchCut(Cut("n2.mp4"), 3, null) };
        var calls = 0;
        var svc = new FFmpegVideoStitchService(() => "ffmpeg", (_, args, _) => { calls++; File.WriteAllText(args[^1], "out"); return Task.FromResult(true); }, Probe832);
        var r = await svc.StitchCutsAsync(cuts, Path.Combine(_dir, "plain_full.mp4"), null, null);
        Assert.True(r.Ok, r.Message);
        Assert.Equal(1, calls);                                                             // 무손실 concat 1회뿐(종전 동작)
        Assert.DoesNotContain("카메라 모션", r.Message);
    }

    [Fact]
    public void SweepStaleIntermediates_RemovesOrphanMotionTemps()
    {
        var output = Path.Combine(_dir, "sweep_full.mp4");
        File.WriteAllText(output + MotionFilterCompiler.TempInfix + "0.mp4", "x");
        File.WriteAllText(output + MotionFilterCompiler.TempInfix + "12.mp4", "x");
        var keep = Path.Combine(_dir, "other_full.mp4.motion0.mp4");
        File.WriteAllText(keep, "x");
        FFmpegVideoStitchService.SweepStaleIntermediates(output);
        Assert.Equal(new[] { keep }, Directory.GetFiles(_dir, "*.motion*.mp4"));           // 다른 합본의 임시본은 건드리지 않음
    }

    [Fact]
    public void StoryboardCut_MotionPreset_NormalizesToKnownKey_AndVmAttachesInDeckOrder()
    {
        var cut = new StoryboardCut { MotionPreset = "ORBIT" };
        Assert.Equal("orbit", cut.MotionPreset);
        cut.MotionPreset = "not-a-preset";
        Assert.Equal("", cut.MotionPreset);
        cut.MotionPreset = null!;
        Assert.Equal("", cut.MotionPreset);

        using var vm = new StoryboardViewModel(new StoryboardSequencerService());
        vm.AddCut("shot 1"); vm.AddCut("shot 2"); vm.AddCut("shot 3");
        var loose = new[] { new StitchCut("x.mp4", 3, null) };
        Assert.Same(loose, vm.ApplyStitchMotions(loose));                                   // 전송 이력 없음 → 원본

        using var q = new RenderQueueService(TimeSpan.Zero, autoStart: false);
        Assert.Equal(3, vm.DispatchToRenderQueue(q));
        var jobs = q.Snapshot();
        for (var i = 0; i < jobs.Length; i++)
        {
            jobs[i].ResultPath = Cut("vm" + i.ToString(CultureInfo.InvariantCulture) + ".mp4");
            jobs[i].Status = BatchJobStatus.Completed;
        }
        Assert.True(FFmpegVideoStitchService.TryCollectCompletedCuts(q.Snapshot(), vm.LastDispatchGroupId, out var cuts));
        var plain = StoryboardViewModel.ApplyStitchOrder(cuts, vm.BuildStitchOrder());
        Assert.Same(plain, vm.ApplyStitchMotions(plain));                                   // 프리셋 미지정 → 할당 없이 원본

        vm.Cuts[2].MotionPreset = "whip_pan";
        Assert.True(vm.MoveEarlier(vm.Cuts[2]));                                            // 덱: 1, 3, 2
        var ordered = StoryboardViewModel.ApplyStitchOrder(cuts, vm.BuildStitchOrder());
        var withMotion = vm.ApplyStitchMotions(ordered);
        Assert.Equal(3, withMotion[1].CutIndex);
        Assert.Equal("whip_pan", withMotion[1].MotionKey);
        Assert.Null(withMotion[0].MotionKey);
        Assert.Null(withMotion[2].MotionKey);
    }

    [Fact]
    public void StoryboardPreset_RoundTripsMotionKey_AndOmitsItWhenUnset()
    {
        var preset = new StoryboardPreset("모션", new[]
        {
            new StoryboardPresetCut(null, "컷 1", "자막", 5, "Parallax"),
            new StoryboardPresetCut(null, "컷 2", null, 5),
            new StoryboardPresetCut(null, "컷 3", null, 5, "unknown-motion"),
        }, null, null, 40, true);
        var json = StoryboardPresetService.Serialize(preset);
        Assert.Equal(1, CountOf(json, "\"motion\""));                                       // 지정·유효한 컷만 기록
        Assert.Contains("\"motion\": \"parallax\"", json);
        Assert.True(StoryboardPresetService.TryDeserialize(json, out var back, out var error), error);
        Assert.Equal(new string?[] { "parallax", null, null }, back!.Cuts.Select(c => c.Motion).ToArray());
        // 손으로 고친 파일의 모르는 키는 조용히 '없음'
        Assert.True(StoryboardPresetService.TryDeserialize(json.Replace("\"parallax\"", "\"teleport\"", StringComparison.Ordinal), out var odd, out _));
        Assert.Null(odd!.Cuts[0].Motion);
    }

    [Fact]
    public async Task StitchCuts_NonSquarePixelCut_SkipsMotion_KeepsOriginal()
    {
        var cuts = new[] { new StitchCut(Cut("sar.mp4"), 3, null, MotionKey: "orbit") };
        FfmpegProber anamorphic = (_, _, _) => Task.FromResult<StitchProbe?>(new StitchProbe(720, 480, HasAudio: false, Fps: 30, NonSquareSar: true));
        var calls = new List<string[]>();
        var svc = new FFmpegVideoStitchService(() => "ffmpeg", (_, args, _) => { calls.Add(args.ToArray()); File.WriteAllText(args[^1], "out"); return Task.FromResult(true); }, anamorphic);
        var r = await svc.StitchCutsAsync(cuts, Path.Combine(_dir, "sar_full.mp4"), null, null);
        Assert.True(r.Ok, r.Message);
        Assert.Contains("카메라 모션 생략 1컷(원본 유지)", r.Message);
        Assert.DoesNotContain(calls, c => c.Contains("-vf") && c[Array.IndexOf(c, "-vf") + 1].Contains("zoompan", StringComparison.Ordinal));
    }

    [Fact]
    public void StoryboardRazor_CutCard_HasMotionPresetDropdown_WiredIntoBothStitchPaths()
    {
        var razor = RepoSourceSnapshot.Read("PromptFlowStudio", "Blazor", "Pages", "Storyboard.razor");
        Assert.Contains("data-cut-motion=", razor);
        Assert.Contains("@bind=\"cut.MotionPreset\"", razor);
        Assert.Contains("StoryboardPresetService.DefaultMotionPresets", razor);
        Assert.Contains("aria-label=\"카메라 모션 프리셋\"", razor);
        Assert.Equal(2, CountOf(razor, "cuts = Vm.ApplyStitchMotions(cuts);"));             // 자동 합본 + 수동 합본
        Assert.Contains("data-noun-dict=\"open\"", razor);
    }

    private static int CountOf(string haystack, string needle)
    {
        var n = 0;
        for (var i = haystack.IndexOf(needle, StringComparison.Ordinal); i >= 0; i = haystack.IndexOf(needle, i + needle.Length, StringComparison.Ordinal)) n++;
        return n;
    }

    // ───────────── 2. 덕킹 · 리미터 ─────────────

    [Fact]
    public void DuckWindows_CoverSubtitleAndNarrationCuts_MergeAdjacent_AndKeepGaps()
    {
        var cuts = new[]
        {
            new StitchCut("a", 3, "대본"), new StitchCut("b", 2, null), new StitchCut("c", 4, null), new StitchCut("d", 0, null), new StitchCut("e", 2, "끝"),
        };
        var subs = new[] { new SubtitleCut(3, null), new SubtitleCut(2, null), new SubtitleCut(4, "자막"), new SubtitleCut(5, "자막2"), new SubtitleCut(2, null) };

        // 나레이션 미믹싱 + 자막만: c(5~9) + d(9~14, 길이 0 → 기본 5초) 병합
        Assert.Equal(new[] { new AudioDuckWindow(5, 14) }, FFmpegVideoStitchService.BuildDuckWindows(cuts, narrationMuxed: false, subs));
        // 나레이션 믹싱: a(0~3) · c+d+e(5~16) — 사이 b(2초)는 복원 구간으로 유지
        Assert.Equal(new[] { new AudioDuckWindow(0, 3), new AudioDuckWindow(5, 16) }, FFmpegVideoStitchService.BuildDuckWindows(cuts, narrationMuxed: true, subs));
        Assert.Empty(FFmpegVideoStitchService.BuildDuckWindows(cuts, narrationMuxed: false, null));

        // 구간이 상한을 넘으면 식 길이 폭주 대신 한 구간으로 수렴
        var many = new StitchCut[FFmpegVideoStitchService.MaxDuckWindows * 2 + 2];
        for (var i = 0; i < many.Length; i++) many[i] = new StitchCut("x", 1, i % 2 == 0 ? "말" : null);
        var merged = Assert.Single(FFmpegVideoStitchService.BuildDuckWindows(many, narrationMuxed: true, null));
        Assert.Equal(0, merged.StartSec);
    }

    [Fact]
    public void DuckFilter_IsMinus8dB_WithLinearAttackAndRelease()
    {
        var w = new[] { new AudioDuckWindow(2, 5) };
        Assert.Equal("volume='1-0.602*clip(clip(min((t-1.85)/0.15,(5.15-t)/0.15),0,1),0,1)':eval=frame", FFmpegVideoStitchService.BuildDuckVolumeFilter(w));
        Assert.Null(FFmpegVideoStitchService.BuildDuckVolumeFilter(null));
        Assert.Null(FFmpegVideoStitchService.BuildDuckVolumeFilter(Array.Empty<AudioDuckWindow>()));
        Assert.Null(FFmpegVideoStitchService.BuildDuckVolumeFilter(new[] { new AudioDuckWindow(3, 3), new AudioDuckWindow(double.NaN, 4) }));

        Assert.InRange(20 * Math.Log10(FFmpegVideoStitchService.DuckGain), -8.05, -7.95);    // −8dB
        Assert.Equal(1.0, FFmpegVideoStitchService.DuckGainAt(w, 1.0), 6);                   // 구간 전
        Assert.Equal(1.0, FFmpegVideoStitchService.DuckGainAt(w, 1.85), 6);                  // 어택 시작
        Assert.Equal(1 - 0.602 / 2, FFmpegVideoStitchService.DuckGainAt(w, 1.925), 6);       // 어택 중간
        Assert.Equal(FFmpegVideoStitchService.DuckGain, FFmpegVideoStitchService.DuckGainAt(w, 2.0), 6);   // 자막 시작 = 완전 감쇠
        Assert.Equal(FFmpegVideoStitchService.DuckGain, FFmpegVideoStitchService.DuckGainAt(w, 5.0), 6);   // 자막 종료까지 유지
        Assert.Equal(1.0, FFmpegVideoStitchService.DuckGainAt(w, 5.15), 6);                  // 릴리즈 0.15초 뒤 복원
        Assert.Equal(1.0, FFmpegVideoStitchService.DuckGainAt(null, 3), 6);
    }

    [Fact]
    public void BgmMixArgs_Mastering_AddsDuckOnBgmOnly_AndLimiterAfterMix_LegacyOverloadsUnchanged()
    {
        var w = new[] { new AudioDuckWindow(0, 3) };
        var g = Graph(FFmpegVideoStitchService.BuildBgmMixArgs("v.mp4", "b.mp3", 8, 50, videoHasAudio: true, "o.mp4", legacyAmix: false, w, masterLimiter: true));
        var bgmChain = g[..g.IndexOf("[bgm]", StringComparison.Ordinal)];
        var origChain = g[g.IndexOf("[0:a]", StringComparison.Ordinal)..g.IndexOf("[orig];", StringComparison.Ordinal)];
        Assert.Contains(",volume='1-0.602*clip(", bgmChain);                                 // 덕킹은 BGM 트랙에만
        Assert.Contains(":eval=frame", bgmChain);
        Assert.DoesNotContain("eval=frame", origChain);                                      // 나레이션/원본 오디오는 그대로
        Assert.True(bgmChain.IndexOf("afade=t=out", StringComparison.Ordinal) < bgmChain.IndexOf("eval=frame", StringComparison.Ordinal));
        Assert.EndsWith("amix=inputs=2:duration=first:dropout_transition=0:normalize=0[mix];[mix]" + FFmpegVideoStitchService.MasterLimiterFilter + "[aout]", g);
        Assert.Contains("alimiter=limit=0.95", FFmpegVideoStitchService.MasterLimiterFilter);
        Assert.Contains("level=0", FFmpegVideoStitchService.MasterLimiterFilter);            // 자동 메이크업 게인 금지

        var silent = Graph(FFmpegVideoStitchService.BuildBgmMixArgs("v.mp4", "b.mp3", 8, 50, videoHasAudio: false, "o.mp4", legacyAmix: false, w, masterLimiter: true));
        Assert.EndsWith("eval=frame[mix];[mix]" + FFmpegVideoStitchService.MasterLimiterFilter + "[aout]", silent);
        var legacy = Graph(FFmpegVideoStitchService.BuildBgmMixArgs("v.mp4", "b.mp3", 8, 50, videoHasAudio: true, "o.mp4", legacyAmix: true, null, masterLimiter: true));
        Assert.EndsWith("dropout_transition=0,volume=2[mix];[mix]" + FFmpegVideoStitchService.MasterLimiterFilter + "[aout]", legacy);

        // 종전 오버로드 = 마스터링 없음(바이트 동일)
        var old = Graph(FFmpegVideoStitchService.BuildBgmMixArgs("v.mp4", "b.mp3", 8, 50, videoHasAudio: true, "o.mp4"));
        Assert.DoesNotContain("alimiter", old);
        Assert.DoesNotContain("eval=frame", old);
        Assert.EndsWith("normalize=0[aout]", old);
        Assert.Equal(old, Graph(FFmpegVideoStitchService.BuildBgmMixArgs("v.mp4", "b.mp3", 8, 50, videoHasAudio: true, "o.mp4", legacyAmix: false, null, masterLimiter: false)));
    }

    private static string Graph(string[] args) => args[Array.IndexOf(args, "-filter_complex") + 1];

    [Fact]
    public async Task StitchCuts_BgmWithSubtitles_DucksDuringCaptionCuts_AndReportsMastering()
    {
        var cuts = new[] { new StitchCut(Cut("d1.mp4"), 3, null, Caption: "첫 자막"), new StitchCut(Cut("d2.mp4"), 4, null) };
        var bgm = Path.Combine(_dir, "bgm.mp3");
        File.WriteAllText(bgm, "mp3");
        var calls = new List<string[]>();
        var svc = new FFmpegVideoStitchService(() => "ffmpeg", (_, a, _) => { calls.Add(a.ToArray()); File.WriteAllText(a[^1], "out"); return Task.FromResult(true); }, Probe832)
        { SubtitlePostProcessorOverride = new SubtitlePostProcessor(Path.Combine(_dir, "none.json")) };

        var r = await svc.StitchCutsAsync(cuts, Path.Combine(_dir, "duck_full.mp4"), null, null, new StitchBgm(bgm, 40), burnSubtitles: true);

        Assert.True(r.BgmMixed, r.Message);
        Assert.Contains("🎚 BGM 덕킹 −8dB + 리미터", r.Message);
        var mix = Assert.Single(calls, a => a.Contains("-stream_loop"));
        var g = Graph(mix);
        Assert.Contains("clip(min((t--0.15)/0.15,(3.15-t)/0.15),0,1)", g);                   // 컷 1(0~3초)만 덕킹 — 프롬프트 요약도 없는 컷 2 는 원음량
        Assert.Contains(FFmpegVideoStitchService.MasterLimiterFilter, g);
    }

    [Fact]
    public async Task StitchCuts_MasteringMixFails_FallsBackToPlainBgmMix()
    {
        var cuts = new[] { new StitchCut(Cut("p1.mp4"), 3, null), new StitchCut(Cut("p2.mp4"), 4, null) };
        var bgm = Path.Combine(_dir, "bgm.mp3");
        File.WriteAllText(bgm, "mp3");
        var mixCalls = new List<string>();
        var svc = new FFmpegVideoStitchService(() => "ffmpeg", (_, a, _) =>
        {
            var arr = a.ToArray();
            if (arr.Contains("-stream_loop"))
            {
                var g = Graph(arr);
                mixCalls.Add(g);
                if (g.Contains("alimiter", StringComparison.Ordinal)) return Task.FromResult(false);   // 리미터 미지원 ffmpeg 시뮬레이션
            }
            File.WriteAllText(arr[^1], "out");
            return Task.FromResult(true);
        }, Probe832);

        var r = await svc.StitchCutsAsync(cuts, Path.Combine(_dir, "fb_full.mp4"), null, null, new StitchBgm(bgm, 40));

        Assert.True(r.BgmMixed, r.Message);                                                  // BGM 은 유지
        Assert.Equal(2, mixCalls.Count);
        Assert.DoesNotContain("alimiter", mixCalls[1]);
        Assert.DoesNotContain("🎚", r.Message);                                              // 마스터링 미적용을 숨기지 않음
        Assert.Contains("BGM 믹싱(40%)", r.Message);
    }

    // ───────────── 3. 고유명사 사전 · 한국어 줄바꿈 ─────────────

    [Fact]
    public void ProperNouns_BuiltIn_ReplaceWithoutAnyFile()
    {
        var p = new SubtitlePostProcessor(Path.Combine(_dir, "missing", SubtitlePostProcessor.DictionaryFileName));
        Assert.Equal("에이앤지 소개", p.Process("에이엔지 소개"));
        Assert.Equal("에이앤지테크놀로지 비전", p.Process("ANG 테크놀로지 비전"));
        Assert.Equal("에이앤지테크놀로지 비전", p.Process("ang 테크놀로지 비전"));           // 라틴 대소문자 흔들림 흡수
        Assert.Equal("에이앤지테크놀로지", p.Process("에이엔지테크놀로지"));                 // 부분 일치도 교정
        Assert.Equal("", p.Process(null));
        Assert.Equal("", p.Process("   "));
        Assert.False(File.Exists(p.DictionaryPath));                                         // 읽기만으로 파일을 만들지 않음
    }

    [Fact]
    public void ProperNouns_UserFile_OverridesBuiltIn_ReloadsOnEdit_AndFallsBackWhenCorrupt()
    {
        var path = Path.Combine(_dir, SubtitlePostProcessor.DictionaryFileName);
        var p = new SubtitlePostProcessor(path);
        Assert.True(p.EnsureDictionaryFile());
        var seeded = File.ReadAllText(path);
        Assert.Contains("\"에이엔지\": \"에이앤지\"", seeded);
        Assert.Contains("\"ANG 테크놀로지\": \"에이앤지테크놀로지\"", seeded);
        var parsed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        SubtitlePostProcessor.MergeJson(seeded, parsed);                                     // 생성 파일은 유효 JSON · 주석 키 제외
        Assert.Equal(2, parsed.Count);
        Assert.True(p.EnsureDictionaryFile());
        Assert.Equal(seeded, File.ReadAllText(path));                                        // 기존 파일은 덮어쓰지 않음
        Assert.Empty(Directory.GetFiles(_dir, "*.tmp"));

        File.WriteAllText(path, "{ \"replacements\": { \"플루토 스튜디오\": \"Pluto Studio\", \"에이엔지\": \"A&G\", \"_memo\": \"무시\", \"숫자\": 3 } }");
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(1));
        Assert.Equal("Pluto Studio 와 A&G", p.Process("플루토 스튜디오 와 에이엔지"));       // 사용자 항목 우선 + 신규 항목
        Assert.Equal("에이앤지테크놀로지", p.Process("ANG 테크놀로지"));                     // 파일에 없는 내장 항목은 유지

        File.WriteAllText(path, "{ 깨진 JSON");
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(2));
        Assert.Equal("에이앤지 소개", p.Process("에이엔지 소개"));                           // 손상 → 내장 기본값 폴백(예외 없음)

        File.WriteAllText(path, "{ \"에이엔지\": \"평면형\" }");                             // 평면 객체도 수용
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(3));
        Assert.Equal("평면형", p.Process("에이엔지"));
    }

    [Theory]
    [InlineData("짧은 자막입니다")]
    [InlineData("정확히 스물두 글자짜리 자막 한 줄입니다")]
    public void WrapKorean_ShortText_StaysSingleLine(string text)
    {
        Assert.True(text.Length <= SubtitlePostProcessor.MaxLineChars);
        Assert.Equal(text, SubtitlePostProcessor.WrapKorean(text));
    }

    [Theory]
    [InlineData("혁신이 시작되는 곳에서 우리는 새로운 내일의 기술을 함께 만들어 갑니다")]
    [InlineData("에이앤지테크놀로지는 고객과 함께 성장하는 든든한 기술 파트너입니다")]
    [InlineData("오늘 소개할 제품은 작지만 강력한 성능을 가진 차세대 무선 이어폰입니다")]
    [InlineData("아침 햇살이 비치는 주방에서 갓 내린 커피 한 잔으로 하루를 시작합니다")]
    public void WrapKorean_LongText_SplitsIntoTwoBalancedLines_AtWordBoundary(string text)
    {
        var wrapped = SubtitlePostProcessor.WrapKorean(text);
        var lines = wrapped.Split('\n');
        Assert.Equal(SubtitlePostProcessor.MaxLines, lines.Length);
        Assert.Equal(text, wrapped.Replace('\n', ' '));                                      // 글자 손실·어절 절단 없음
        foreach (var line in lines)
        {
            Assert.InRange(line.Length, 1, SubtitlePostProcessor.MaxLineChars);              // 44자 이하 문구는 두 줄 모두 22자 이내
            Assert.Equal(line.Trim(), line);
        }
        Assert.True(Math.Abs(lines[0].Length - lines[1].Length) <= 8, wrapped);
    }

    [Fact]
    public void WrapKorean_PrefersParticleOrPunctuation_AvoidsGenitiveAndDependentNoun()
    {
        // 쉼표 뒤가 가장 자연스러운 경계
        Assert.Equal("혁신이 시작되는 곳,\n에이앤지테크놀로지와 함께", SubtitlePostProcessor.WrapKorean("혁신이 시작되는 곳, 에이앤지테크놀로지와 함께"));
        // 관형격 '의' 뒤(…의 / 명사)에서는 끊지 않는다
        var genitive = SubtitlePostProcessor.WrapKorean("우리는 오늘도 변함없이 고객의 소중한 일상을 지켜 나갑니다");
        Assert.DoesNotContain("고객의\n", genitive);
        // 의존명사 '수' 앞에서 끊지 않는다(할 수 / 있습니다)
        var dependent = SubtitlePostProcessor.WrapKorean("누구나 쉽고 빠르게 영상을 만들 수 있는 시대가 열렸습니다");
        Assert.DoesNotContain("\n수 ", dependent);
        Assert.DoesNotContain("\n있는", dependent);
        // 기존 줄바꿈(24자 탐욕 분할 결과)은 다시 합쳐 의미 단위로 재분할
        var rewrapped = SubtitlePostProcessor.WrapKorean("혁신이 시작되는 곳에서 우리는 새로운 내일의\n기술을 함께 만들어 갑니다");
        Assert.Single(rewrapped, '\n');
        Assert.DoesNotContain("내일의\n", rewrapped);
        // 공백 없는 긴 문구 → 가운데 분할(무한 루프·예외 없음)
        var solid = SubtitlePostProcessor.WrapKorean(new string('가', 30));
        Assert.Equal(new[] { 15, 15 }, solid.Split('\n').Select(l => l.Length).ToArray());
        // 한글 없는 문구는 기존 줄바꿈 그대로
        const string latin = "Where innovation begins,\nANG Technology";
        Assert.Equal(latin, SubtitlePostProcessor.WrapKorean(latin));
    }

    [Fact]
    public async Task StitchCuts_SubtitlesArePostProcessed_BeforeSrtAndBurn()
    {
        var dict = Path.Combine(_dir, SubtitlePostProcessor.DictionaryFileName);
        File.WriteAllText(dict, "{ \"replacements\": { \"플루토\": \"Pluto\" } }");
        var cuts = new[]
        {
            new StitchCut(Cut("s1.mp4"), 3, null, Caption: "에이엔지 플루토가 만드는 새로운 영상 제작의 기준을 지금 만나 보세요"),
            new StitchCut(Cut("s2.mp4"), 3, null, Caption: "ANG 테크놀로지"),
        };
        string? burnedSrt = null;
        var svc = new FFmpegVideoStitchService(() => "ffmpeg", (_, a, _) =>
        {
            var vfAt = a.ToList().IndexOf("-vf");
            if (vfAt >= 0 && a[vfAt + 1].StartsWith("subtitles=", StringComparison.Ordinal))
                burnedSrt = File.ReadAllText(Directory.GetFiles(_dir, "*.srt").Single());        // 번인 시점의 SRT 내용
            File.WriteAllText(a[^1], "out");
            return Task.FromResult(true);
        }, Probe832)
        { SubtitlePostProcessorOverride = new SubtitlePostProcessor(dict), SubtitleFontResolver = () => null };

        var r = await svc.StitchCutsAsync(cuts, Path.Combine(_dir, "sub_full.mp4"), null, null, null, burnSubtitles: true);

        Assert.True(r.SubtitlesBurned, r.Message);
        var srt = File.ReadAllText(r.SubtitlePath!);
        Assert.Equal(srt, burnedSrt);                                                        // 번인 '직전'에 이미 후처리된 문구
        Assert.DoesNotContain("에이엔지", srt);
        Assert.DoesNotContain("ANG 테크놀로지", srt);
        Assert.Contains("에이앤지 Pluto가", srt);
        Assert.Contains("에이앤지테크놀로지", srt);
        var first = srt.Replace("\r\n", "\n").Split("\n\n")[0].Split('\n').Skip(2).ToArray();   // 번호 · 타임코드 제외
        Assert.Equal(2, first.Length);
        Assert.All(first, l => Assert.InRange(l.Length, 1, SubtitlePostProcessor.MaxLineChars));
    }

    // ───────────── 4. RepoSourceSnapshot ─────────────

    [Fact]
    public void RepoSnapshot_ScansTreeOnce_PrunesBuildOutput_AndSharesFileText()
    {
        var cs = RepoSourceSnapshot.Files("*.cs");
        Assert.True(cs.Count > 500, "소스 모수 이상: " + cs.Count.ToString(CultureInfo.InvariantCulture));
        var pruned = new List<string>();
        foreach (var f in RepoSourceSnapshot.AllFiles)
        {
            var rel = "/" + RepoSourceSnapshot.Rel(f);
            foreach (var d in RepoSourceSnapshot.PrunedDirectories)
                if (rel.Contains("/" + d + "/", StringComparison.OrdinalIgnoreCase)) pruned.Add(rel);
        }
        RepoSourceSnapshot.AssertNoOffenders(pruned, "가지치기 폴더가 스냅샷에 포함됨");

        var services = Path.Combine(RepoSourceSnapshot.Root, "PromptFlowStudio", "Services");
        var cached = RepoSourceSnapshot.Files(services, "*.cs");
        var disk = Directory.EnumerateFiles(services, "*.cs", SearchOption.AllDirectories).Where(f => !f.Contains("\\bin\\") && !f.Contains("\\obj\\")).ToList();
        Assert.Equal(disk.OrderBy(f => f, StringComparer.OrdinalIgnoreCase), cached.OrderBy(f => f, StringComparer.OrdinalIgnoreCase));   // 캐시 = 디스크 진실

        var target = Path.Combine(services, "Render", "MotionFilterCompiler.cs");
        var a = RepoSourceSnapshot.Read(target);
        var readsAfterFirst = RepoSourceSnapshot.DiskReads;
        var b = RepoSourceSnapshot.Read(target);
        var c = RepoSourceSnapshot.Read("PromptFlowStudio", "Services", "Render", "MotionFilterCompiler.cs");
        Assert.Same(a, b);                                                                   // 같은 문자열 인스턴스 = 디스크 재읽기 없음
        Assert.Same(a, c);
        Assert.Equal(File.ReadAllText(target), a);
        Assert.Equal(File.ReadAllLines(target), RepoSourceSnapshot.ReadLines(target));
        Assert.Same(RepoSourceSnapshot.ReadLines(target), RepoSourceSnapshot.ReadLines(target));
        // 다른 테스트가 병렬로 다른 파일을 읽을 수 있으므로 이 파일의 재읽기 0회는 인스턴스 동일성으로, 트리 순회는 전역 1회로 검증
        Assert.True(readsAfterFirst >= 1);
        Assert.Equal(1, RepoSourceSnapshot.TreeScans);
    }

    [Fact]
    public void RepoSnapshot_NeverCachesFilesOutsideRepoOrInPrunedFolders()
    {
        var tmp = Path.Combine(_dir, "live.cs");
        File.WriteAllText(tmp, "v1");
        Assert.Equal("v1", RepoSourceSnapshot.Read(tmp));
        File.WriteAllText(tmp, "v2");
        Assert.Equal("v2", RepoSourceSnapshot.Read(tmp));                                    // 테스트가 쓰고 다시 읽는 파일은 항상 최신
        Assert.Equal(new[] { "v2" }, RepoSourceSnapshot.ReadLines(tmp));
        Assert.Equal(new[] { tmp }, RepoSourceSnapshot.Files(_dir, "*.cs"));                 // 레포 밖 폴더는 디스크 직접 순회
        Assert.Empty(RepoSourceSnapshot.Files(Path.Combine(_dir, "absent"), "*.cs"));
    }

    [Fact]
    public void RepoSnapshot_AssertNoOffenders_ReportsEveryOffenderInOneMessage()
    {
        RepoSourceSnapshot.AssertNoOffenders(Array.Empty<string>(), "없음");
        var ex = Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => RepoSourceSnapshot.AssertNoOffenders(new[] { "a.cs:1", "b.razor:7", "c.cs:9" }, "금지 패턴"));
        Assert.Contains("금지 패턴 — 위반 3건", ex.Message);
        Assert.Contains("a.cs:1", ex.Message);
        Assert.Contains("b.razor:7", ex.Message);
        Assert.Contains("c.cs:9", ex.Message);
    }

    // ───────────── 5. 실제 ffmpeg 실측(없으면 생략 · PFS_REQUIRE_FFMPEG=1 이면 필수) ─────────────

    private static string? Ffmpeg()
    {
        if (Environment.GetEnvironmentVariable("PFS_FFMPEG") is { Length: > 0 } env && File.Exists(env)) return env;
        if (CliPathResolver.GetExecutablePath("ffmpeg", "ffmpeg.exe") is { } p) return p;
        var local = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PromptFlowStudio", "Tools", "ffmpeg", "bin", OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg");
        return File.Exists(local) ? local : null;
    }

    private static async Task<(int Code, byte[] Out, string Err)> RunAsync(string exe, params string[] args)
    {
        var psi = new ProcessStartInfo(exe) { UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true, CreateNoWindow = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        using var ms = new MemoryStream();
        var o = p.StandardOutput.BaseStream.CopyToAsync(ms);
        var e = p.StandardError.ReadToEndAsync();
        await p.WaitForExitAsync();
        await o;
        return (p.ExitCode, ms.ToArray(), await e);
    }

    private static async Task MakeAsync(string ff, params string[] args)
    {
        var r = await RunAsync(ff, ["-y", "-hide_banner", "-loglevel", "error", .. args]);
        Assert.True(r.Code == 0, "테스트 소재 생성 실패: " + r.Err);
    }

    // t 초 프레임을 64x36 회색조 raw 로 추출.
    private static async Task<byte[]> GrayFrameAsync(string ff, string video, double t)
    {
        var r = await RunAsync(ff, "-hide_banner", "-loglevel", "error", "-ss", t.ToString("0.###", CultureInfo.InvariantCulture), "-i", video,
            "-frames:v", "1", "-vf", "scale=64:36,format=gray", "-f", "rawvideo", "-");
        Assert.True(r.Code == 0 && r.Out.Length == 64 * 36, "프레임 추출 실패: " + r.Err);
        return r.Out;
    }

    private static double MeanAbsDiff(byte[] a, byte[] b)
    {
        long sum = 0;
        for (var i = 0; i < a.Length; i++) sum += Math.Abs(a[i] - b[i]);
        return (double)sum / a.Length;
    }

    private static double MeanVolumeDb(string stderr)
    {
        const string key = "mean_volume:";
        var i = stderr.LastIndexOf(key, StringComparison.Ordinal);
        if (i < 0) return double.NegativeInfinity;
        var s = stderr[(i + key.Length)..];
        var end = s.IndexOf(" dB", StringComparison.Ordinal);
        return double.Parse((end < 0 ? s : s[..end]).Trim(), CultureInfo.InvariantCulture);
    }

    private static bool SkipWithoutFfmpeg(string? ff)
    {
        if (ff is not null) return false;
        Assert.True(Environment.GetEnvironmentVariable("PFS_REQUIRE_FFMPEG") != "1", "PFS_REQUIRE_FFMPEG=1 인데 ffmpeg 미발견");
        return true;
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RealFfmpeg_EveryMotionPreset_ParsesAndMovesPixels_WhipPanSettlesToOriginalFraming()
    {
        var ff = Ffmpeg();
        if (SkipWithoutFfmpeg(ff)) return;
        var src = Path.Combine(_dir, "src.mp4");
        await MakeAsync(ff!, "-f", "lavfi", "-i", "testsrc2=size=640x360:rate=24", "-t", "2", "-c:v", "libx264", "-pix_fmt", "yuv420p", "-an", src);
        var srcEarly = await GrayFrameAsync(ff!, src, 0.0);
        var srcLate = await GrayFrameAsync(ff!, src, 1.5);

        foreach (var preset in CinematicMotionPresets.All)
        {
            var output = Path.Combine(_dir, preset.Key + "_full.mp4");
            var svc = new FFmpegVideoStitchService(() => ff, null);
            var r = await svc.StitchCutsAsync(new[] { new StitchCut(src, 2, null, MotionKey: preset.Key) }, output, null, null);
            Assert.True(r.Ok && !r.IsVirtual, preset.Key + ": " + r.Message);
            Assert.Contains("🎥 카메라 모션 1컷", r.Message);                                  // 실제 ffmpeg 가 식을 파싱·인코딩함
            Assert.Empty(Directory.GetFiles(_dir, "*.motion*"));

            var probe = await RunAsync(ff!, "-hide_banner", "-i", output, "-map", "0:v:0", "-c", "copy", "-f", "null", "-");
            Assert.Contains("frame=   48", probe.Err.Replace("frame=  48", "frame=   48", StringComparison.Ordinal));   // 2초 × 24fps 프레임 수 보존

            // 스태거는 0프레임 줌이 정확히 1.0(단계 누적형)이라 3단계가 끝난 1.5초 프레임(줌 1.09)으로 비교, 나머지는 시작 프레임
            var early = preset.Kind == CinematicMotionKind.Stagger
                ? MeanAbsDiff(srcLate, await GrayFrameAsync(ff!, output, 1.5))
                : MeanAbsDiff(srcEarly, await GrayFrameAsync(ff!, output, 0.0));
            Assert.True(early > 2.0, preset.Key + " 프레임이 원본과 동일 — 모션 미적용(diff " + early.ToString("0.##", CultureInfo.InvariantCulture) + ")");
            if (preset.Kind == CinematicMotionKind.WhipPan)
            {
                var late = MeanAbsDiff(srcLate, await GrayFrameAsync(ff!, output, 1.5));
                Assert.True(late < early / 3 && late < 6.0, "휩 팬이 0.3초 뒤 원본 프레이밍으로 돌아오지 않음(early " + early.ToString("0.##", CultureInfo.InvariantCulture)
                    + " · late " + late.ToString("0.##", CultureInfo.InvariantCulture) + ")");
            }
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RealFfmpeg_BgmDucksAbout8dB_DuringSubtitleCut_ThenRecovers_WithoutClipping()
    {
        var ff = Ffmpeg();
        if (SkipWithoutFfmpeg(ff)) return;
        var c1 = Path.Combine(_dir, "k1.mp4"); var c2 = Path.Combine(_dir, "k2.mp4"); var bgm = Path.Combine(_dir, "tone.wav");
        await MakeAsync(ff!, "-f", "lavfi", "-i", "testsrc2=size=320x180:rate=24", "-t", "4", "-c:v", "libx264", "-pix_fmt", "yuv420p", "-an", c1);
        await MakeAsync(ff!, "-f", "lavfi", "-i", "smptebars=size=320x180:rate=24", "-t", "4", "-c:v", "libx264", "-pix_fmt", "yuv420p", "-an", c2);
        await MakeAsync(ff!, "-f", "lavfi", "-i", "sine=frequency=440:sample_rate=44100", "-t", "10", bgm);

        // 컷 1 = 대본 자막(0~4초) · 컷 2 = 자막 없음(4~8초). TTS 없음 → 자막 구간만으로 덕킹.
        var cuts = new[] { new StitchCut(c1, 4, "에이엔지 소개 영상입니다"), new StitchCut(c2, 4, null) };
        var svc = new FFmpegVideoStitchService(() => ff, null) { SubtitlePostProcessorOverride = new SubtitlePostProcessor(Path.Combine(_dir, "none.json")) };
        var output = Path.Combine(_dir, "duck_real_full.mp4");
        var r = await svc.StitchCutsAsync(cuts, output, null, new SubtitleGeneratorService(), new StitchBgm(bgm, 100));

        Assert.True(r.Ok && r.BgmMixed, r.Message);
        Assert.Contains("🎚 BGM 덕킹 −8dB + 리미터", r.Message);
        Assert.Contains("에이앤지 소개 영상입니다", File.ReadAllText(r.SubtitlePath!));        // 사전 치환이 SRT 에 반영

        async Task<double> VolAsync(double ss, double len)
        {
            var v = await RunAsync(ff!, "-hide_banner", "-ss", ss.ToString("0.###", CultureInfo.InvariantCulture), "-t", len.ToString("0.###", CultureInfo.InvariantCulture),
                "-i", output, "-vn", "-af", "volumedetect", "-f", "null", "-");
            return MeanVolumeDb(v.Err);
        }
        var ducked = await VolAsync(1.5, 2.0);        // 자막 구간(페이드 인 1초 이후)
        var restored = await VolAsync(4.6, 1.6);      // 릴리즈(4.15초) 이후 · 페이드 아웃(6.5초) 이전
        Assert.InRange(restored - ducked, 7.0, 9.0);  // ≈ 8dB
        var whole = await RunAsync(ff!, "-hide_banner", "-i", output, "-vn", "-af", "volumedetect", "-f", "null", "-");
        var maxAt = whole.Err.LastIndexOf("max_volume:", StringComparison.Ordinal);
        Assert.True(maxAt >= 0, whole.Err);
        var maxDb = double.Parse(whole.Err[(maxAt + 11)..whole.Err.IndexOf(" dB", maxAt, StringComparison.Ordinal)].Trim(), CultureInfo.InvariantCulture);
        Assert.True(maxDb <= -0.2, "리미터 천장(0.95) 초과 피크: " + maxDb.ToString(CultureInfo.InvariantCulture) + " dB");
    }
}
