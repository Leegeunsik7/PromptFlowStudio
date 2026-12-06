using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using PromptFlowStudio.Services.AI;
using PromptFlowStudio.Services.Batch;
using PromptFlowStudio.Services.Engines;
using PromptFlowStudio.Services.Export;
using PromptFlowStudio.Services.Render;
using PromptFlowStudio.Services.Storyboard;
using PromptFlowStudio.ViewModels;
using Xunit;

namespace PromptFlowStudio.Tests;

/// <summary>
/// 🌀 휩 팬 컷 경계 전환(wiperight + 수평 블러 피크) · ⚡ 하이브리드 합본(표준 컷 직통 복사 + 모션 컷만 렌더) ·
/// 🔊 컷 경계 효과음 타임라인(adelay · afade 0.12초 · 3트랙 마스터 믹스) · 💾 Storyboard 구성/사전 왕복 회귀 잠금.
/// </summary>
[Trait("Category", "FastUnit")]
public sealed class HybridWhipPanSfxTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pfs_hybrid_" + Guid.NewGuid().ToString("N"));

    public HybridWhipPanSfxTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static readonly FfmpegProber Probe720 = (_, _, _) => Task.FromResult<StitchProbe?>(new StitchProbe(1280, 720, HasAudio: false, Fps: 24));
    private static readonly FFmpegVideoStitchService.FfmpegStreamSpecProber StandardSpec =
        (_, _, _) => Task.FromResult<StitchStreamSpec?>(new StitchStreamSpec("h264", "yuv420p", null, 0, 0));

    private string Cut(string name)
    {
        var p = Path.Combine(_dir, name);
        File.WriteAllText(p, "v");
        return p;
    }

    private sealed record Call(string[] Args, string? ConcatList);

    // 실행 인자를 기록하고 출력 파일을 만들어 주는 가짜 ffmpeg. concat demuxer 호출은 목록 파일 본문도 보관(호출 뒤 서비스가 지운다).
    private static FfmpegRunner Recorder(List<Call> calls, Func<string[], bool>? fail = null) => (_, args, _) =>
    {
        var a = args.ToArray();
        string? list = null;
        var f = Array.IndexOf(a, "-f");
        if (f >= 0 && a[f + 1] == "concat") list = File.ReadAllText(a[Array.IndexOf(a, "-i") + 1]);
        calls.Add(new Call(a, list));
        if (fail is not null && fail(a)) return Task.FromResult(false);
        File.WriteAllText(a[^1], "out");
        return Task.FromResult(true);
    };

    private static string Graph(string[] args) => args[Array.IndexOf(args, "-filter_complex") + 1];

    private static int CountOf(string haystack, string needle)
    {
        var n = 0;
        for (var i = haystack.IndexOf(needle, StringComparison.Ordinal); i >= 0; i = haystack.IndexOf(needle, i + needle.Length, StringComparison.Ordinal)) n++;
        return n;
    }

    // ───────────── 1. 휩 팬 전환 식 ─────────────

    [Fact]
    public void WhipPanTransition_IsWiperightXfade_WithHorizontalBlurPeakingAtTheCutBoundary()
    {
        var t = MotionFilterCompiler.CompileWhipPanTransition(2.7, 1920);
        Assert.StartsWith("xfade=transition=wiperight:duration=0.30:offset=2.7,avgblur=sizeX=", t);
        Assert.Equal(MotionFilterCompiler.WhipBlurSteps, CountOf(t, "avgblur=sizeX="));
        Assert.Equal(MotionFilterCompiler.WhipBlurSteps, CountOf(t, ":sizeY=1:enable='gte(t,"));       // 수평 방향만(세로 반경 1)
        Assert.Equal(77, MotionFilterCompiler.WhipBlurPeakSize(1920));
        // 계단 5개 × 0.06초 = 전환 0.30초. 경계(= offset + 0.15)는 한가운데 계단 — 피크
        Assert.Contains("avgblur=sizeX=24:sizeY=1:enable='gte(t,2.7)*lt(t,2.76)'", t);
        Assert.Contains("avgblur=sizeX=62:sizeY=1:enable='gte(t,2.76)*lt(t,2.82)'", t);
        Assert.Contains("avgblur=sizeX=77:sizeY=1:enable='gte(t,2.82)*lt(t,2.88)'", t);
        Assert.Contains("avgblur=sizeX=62:sizeY=1:enable='gte(t,2.88)*lt(t,2.94)'", t);
        Assert.Contains("avgblur=sizeX=24:sizeY=1:enable='gte(t,2.94)*lt(t,3)'", t);

        // C# 기준 곡선: 전환 밖 0 · 경계에서 피크 · 좌우 대칭 · 경계까지 단조 증가
        Assert.Equal(0, MotionFilterCompiler.WhipBlurSizeAt(-0.01, 1920));
        Assert.Equal(0, MotionFilterCompiler.WhipBlurSizeAt(MotionFilterCompiler.WhipPanTransitionSec, 1920));
        Assert.Equal(77, MotionFilterCompiler.WhipBlurSizeAt(MotionFilterCompiler.WhipPanHalfSec, 1920));
        var prev = 0;
        for (var k = 0; k < 15; k++)
        {
            var tau = 0.005 + k * 0.01;                                                                 // 계단 경계(0.06 배수)를 피한 표본
            var s = MotionFilterCompiler.WhipBlurSizeAt(tau, 1920);
            Assert.True(s >= prev && s > 0, "tau=" + tau.ToString(CultureInfo.InvariantCulture));
            Assert.Equal(s, MotionFilterCompiler.WhipBlurSizeAt(MotionFilterCompiler.WhipPanTransitionSec - tau, 1920));
            prev = s;
        }
        Assert.Equal(4, MotionFilterCompiler.WhipBlurPeakSize(64));                                    // 작은 화면 하한
        Assert.Equal("xfade=transition=slideleft:duration=0.3:offset=4.7", MotionFilterCompiler.CompileWhipPanXfade(4.7));   // 종전 식 불변
    }

    [Fact]
    public void WhipPanGroupArgs_ChainOffsetsByOverlap_AndEncodeToTheSingleStandard()
    {
        var args = MotionFilterCompiler.BuildWhipPanGroupArgs(new[] { "a.mp4", "b.mp4", "c.mp4" }, new string?[] { "zoompan=z='1.1'", null, null },
            new[] { 3.0, 2.0, 4.0 }, 1280, 720, includeAudio: false, "o.mp4");
        var g = Graph(args);
        var norm = MotionFilterCompiler.StandardNormalizeFilter(1280, 720);
        Assert.Equal("scale=1280:720:force_original_aspect_ratio=decrease,pad=1280:720:(ow-iw)/2:(oh-ih)/2,setsar=1,fps=24,format=yuv420p", norm);
        Assert.Contains("[0:v]zoompan=z='1.1'," + norm + ",settb=AVTB[v0];", g);                       // 묶음 첫 컷의 컷 내 모션은 전환 앞에
        Assert.Contains("[1:v]" + norm + ",settb=AVTB[v1];", g);
        Assert.Contains("[v0][v1]xfade=transition=wiperight:duration=0.30:offset=2.7,", g);            // 3.0 − 0.30
        Assert.Contains("[xv1][v2]xfade=transition=wiperight:duration=0.30:offset=4.4,", g);           // 3.0 + 2.0 − 2 × 0.30
        Assert.EndsWith("[vout]", g);
        Assert.DoesNotContain("acrossfade", g);
        Assert.Contains("-an", args);
        Assert.Equal("17", args[Array.IndexOf(args, "-crf") + 1]);
        Assert.Equal("24000", args[Array.IndexOf(args, "-video_track_timescale") + 1]);
        Assert.Equal("yuv420p", args[Array.IndexOf(args, "-pix_fmt") + 1]);
        Assert.Equal("24", args[Array.IndexOf(args, "-r") + 1]);

        var withAudio = MotionFilterCompiler.BuildWhipPanGroupArgs(new[] { "a.mp4", "b.mp4" }, new string?[] { null, null }, new[] { 3.0, 2.0 }, 1280, 720, includeAudio: true, "o.mp4");
        Assert.Contains("[a0][a1]acrossfade=d=0.30[aout]", Graph(withAudio));
        Assert.Contains("[aout]", withAudio);
        Assert.DoesNotContain("-an", withAudio);

        var concat = MotionFilterCompiler.BuildHybridConcatArgs("list.txt", "full.mp4");
        Assert.Equal("copy", concat[Array.IndexOf(concat, "-c") + 1]);                                  // 최종 결합은 재인코딩 없음
        Assert.Equal("24000", concat[Array.IndexOf(concat, "-video_track_timescale") + 1]);
    }

    // ───────────── 2. 하이브리드 합본 ─────────────

    [Fact]
    public void StreamSpec_Parse_AndConformance_OnlyTheSingleStandardIsCopied()
    {
        var spec = FFmpegVideoStitchService.ParseStreamSpecJson(
            "{\"programs\":[],\"streams\":[{\"codec_name\":\"h264\",\"codec_type\":\"video\",\"pix_fmt\":\"yuv420p\"},{\"codec_name\":\"aac\",\"codec_type\":\"audio\",\"sample_rate\":\"44100\",\"channels\":2}]}");
        Assert.Equal(new StitchStreamSpec("h264", "yuv420p", "aac", 44100, 2), spec);
        Assert.Null(FFmpegVideoStitchService.ParseStreamSpecJson("{not json"));
        Assert.Null(FFmpegVideoStitchService.ParseStreamSpecJson("{\"streams\":{}}"));
        Assert.Null(FFmpegVideoStitchService.ParseStreamSpecJson("{\"streams\":[{\"codec_type\":\"audio\",\"codec_name\":\"aac\"}]}"));   // 영상 스트림 없음
        Assert.Null(FFmpegVideoStitchService.ParseStreamSpecJson(null));

        var silent = new StitchStreamSpec("h264", "yuv420p", null, 0, 0);
        var p = new StitchProbe(1280, 720, HasAudio: false, Fps: 24);
        Assert.True(FFmpegVideoStitchService.IsStandardConformant(p, silent, 1280, 720, planAudio: false));
        Assert.False(FFmpegVideoStitchService.IsStandardConformant(p, null, 1280, 720, false));                                  // 규격 불명
        Assert.False(FFmpegVideoStitchService.IsStandardConformant(null, silent, 1280, 720, false));
        Assert.False(FFmpegVideoStitchService.IsStandardConformant(p with { Fps = 30 }, silent, 1280, 720, false));              // 24fps 아님
        Assert.False(FFmpegVideoStitchService.IsStandardConformant(p with { Width = 832, Height = 480 }, silent, 1280, 720, false));
        Assert.False(FFmpegVideoStitchService.IsStandardConformant(p with { NonSquareSar = true }, silent, 1280, 720, false));
        Assert.False(FFmpegVideoStitchService.IsStandardConformant(p, silent with { VideoCodec = "hevc" }, 1280, 720, false));
        Assert.False(FFmpegVideoStitchService.IsStandardConformant(p, silent with { PixFmt = "yuv444p" }, 1280, 720, false));
        Assert.False(FFmpegVideoStitchService.IsStandardConformant(p with { HasAudio = true }, spec, 1280, 720, false));         // 오디오 구성이 계획과 다름
        Assert.True(FFmpegVideoStitchService.IsStandardConformant(p with { HasAudio = true }, spec, 1280, 720, true));
        Assert.False(FFmpegVideoStitchService.IsStandardConformant(p with { HasAudio = true }, spec! with { AudioSampleRate = 48000 }, 1280, 720, true));
    }

    [Fact]
    public async Task Hybrid_MotionCutIsRendered_StandardCutsAreCopiedUntouched()
    {
        var a = Cut("h1.mp4"); var b = Cut("h2.mp4"); var c = Cut("h3.mp4");
        var cuts = new[] { new StitchCut(a, 3, null), new StitchCut(b, 3, null, MotionKey: "orbit"), new StitchCut(c, 3, null) };
        var calls = new List<Call>();
        var svc = new FFmpegVideoStitchService(() => "ffmpeg", Recorder(calls), Probe720) { StreamSpecProber = StandardSpec };
        var output = Path.Combine(_dir, "hy_full.mp4");

        var r = await svc.StitchCutsAsync(cuts, output, null, null);

        Assert.True(r.Ok, r.Message);
        Assert.Contains("⚡ 하이브리드 — 직통 복사 2컷 · 렌더 1컷 · 1280x720 · 24fps", r.Message);
        Assert.Contains("🎥 카메라 모션 1컷", r.Message);
        Assert.Equal(4, calls.Count);                                                                   // 모션 컷 렌더 1 + 직통 복사 2 + concat copy 1
        Assert.Equal(b, calls[0].Args[Array.IndexOf(calls[0].Args, "-i") + 1]);
        Assert.Contains("zoompan", calls[0].Args[Array.IndexOf(calls[0].Args, "-vf") + 1]);
        Assert.Single(calls, k => k.Args.Contains("libx264"));                                          // 인코더를 거치는 것은 모션 컷뿐
        foreach (var (src, idx) in new[] { (a, 1), (c, 2) })
        {
            var copy = calls[idx].Args;                                                                 // ⚡ 직통 복사 = 스트림 복사로 TS 세그먼트에 옮겨 담기만
            Assert.Equal(src, copy[Array.IndexOf(copy, "-i") + 1]);
            Assert.Equal("copy", copy[Array.IndexOf(copy, "-c") + 1]);
            Assert.Equal("h264_mp4toannexb", copy[Array.IndexOf(copy, "-bsf:v") + 1]);
            Assert.DoesNotContain("-vf", copy);
            Assert.Equal("mpegts", copy[Array.IndexOf(copy, "-f") + 1]);
        }
        var list = calls[3].ConcatList!;
        Assert.Equal(3, CountOf(list, "file '"));
        Assert.True(list.IndexOf("hy_full.mp4.motion0.ts", StringComparison.Ordinal) < list.IndexOf("hy_full.mp4.motion1.ts", StringComparison.Ordinal)
                 && list.IndexOf("hy_full.mp4.motion1.ts", StringComparison.Ordinal) < list.IndexOf("hy_full.mp4.motion2.ts", StringComparison.Ordinal), list);   // 컷 순서 유지
        Assert.Equal("copy", calls[3].Args[Array.IndexOf(calls[3].Args, "-c") + 1]);
        Assert.Equal("v", File.ReadAllText(a));
        Assert.Empty(Directory.GetFiles(_dir, "*.motion*"));
        Assert.Empty(Directory.GetFiles(_dir, "*.concat.txt"));
    }

    [Fact]
    public async Task Hybrid_WhipPanOnSecondCut_RendersBoundaryAsTransition_AndShiftsTimelineByHalfOverlap()
    {
        var a = Cut("w1.mp4"); var b = Cut("w2.mp4"); var c = Cut("w3.mp4");
        var cuts = new[] { new StitchCut(a, 3, "첫 컷"), new StitchCut(b, 3, "둘째 컷", MotionKey: "whip_pan"), new StitchCut(c, 3, "셋째 컷") };
        var calls = new List<Call>();
        var svc = new FFmpegVideoStitchService(() => "ffmpeg", Recorder(calls), Probe720)
        { StreamSpecProber = StandardSpec, SubtitlePostProcessorOverride = new SubtitlePostProcessor(Path.Combine(_dir, "none.json")) };
        var output = Path.Combine(_dir, "whip_full.mp4");

        var r = await svc.StitchCutsAsync(cuts, output, null, new SubtitleGeneratorService());

        Assert.True(r.Ok, r.Message);
        Assert.Contains("🌀 휩 팬 전환 1곳", r.Message);
        Assert.Contains("직통 복사 1컷 · 렌더 2컷", r.Message);
        Assert.DoesNotContain("카메라 모션", r.Message);                                               // 전환으로 결선 — 컷 내 줌 모션이 아님
        Assert.Equal(3, calls.Count);                                                                   // 전환 묶음 렌더 + 직통 복사 + concat copy
        var group = calls[0].Args;
        Assert.Equal(new[] { a, b }, group.Where((_, i) => i > 0 && group[i - 1] == "-i").ToArray());   // 경계 양쪽 컷만 렌더
        var g = Graph(group);
        Assert.Contains("[v0][v1]xfade=transition=wiperight:duration=0.30:offset=2.7,avgblur=sizeX=", g);
        Assert.DoesNotContain("zoompan", g);
        Assert.Equal(c, calls[1].Args[Array.IndexOf(calls[1].Args, "-i") + 1]);                         // 세 번째 컷은 직통 복사(재인코딩 없음)
        Assert.DoesNotContain("libx264", calls[1].Args);
        Assert.Equal(2, CountOf(calls[2].ConcatList!, "file '"));
        // 겹침 0.30초 → 경계가 2.85초(= 3.0 − 0.15), 총 길이 8.7초. 자막 타임코드가 실제 전환 한가운데에 정렬
        var srt = File.ReadAllText(r.SubtitlePath!);
        Assert.Contains("00:00:00,000 --> 00:00:02,850", srt);
        Assert.Contains("00:00:02,850 --> 00:00:05,700", srt);
        Assert.Contains("00:00:05,700 --> 00:00:08,700", srt);
    }

    [Fact]
    public async Task Hybrid_ConcatFails_FallsBackToLegacyMotionPath_WithoutLeavingTemps()
    {
        var a = Cut("x1.mp4"); var b = Cut("x2.mp4");
        var cuts = new[] { new StitchCut(a, 3, null, MotionKey: "parallax"), new StitchCut(b, 3, null) };
        var calls = new List<Call>();
        var svc = new FFmpegVideoStitchService(() => "ffmpeg", Recorder(calls, args => args.Contains("-video_track_timescale") && args.Contains("concat")), Probe720)
        { StreamSpecProber = StandardSpec };

        var r = await svc.StitchCutsAsync(cuts, Path.Combine(_dir, "fb_full.mp4"), null, null);

        Assert.True(r.Ok, r.Message);                                                                   // 합본 자체는 잃지 않는다
        Assert.DoesNotContain("하이브리드", r.Message);
        Assert.Contains("🎥 카메라 모션 1컷", r.Message);                                              // 종전 경로(모션 선렌더 + 정규화 재인코딩)
        Assert.Contains(calls, k => k.Args.Contains("-filter_complex") && Graph(k.Args).Contains("concat=n=2", StringComparison.Ordinal));
        Assert.Empty(Directory.GetFiles(_dir, "*.motion*"));
        Assert.Empty(Directory.GetFiles(_dir, "*.concat.txt"));
    }

    [Fact]
    public async Task Hybrid_WhipPanOnTooShortCut_IsNotATransition_LegacyInCutMotionStillApplies()
    {
        var cuts = new[] { new StitchCut(Cut("s1.mp4"), 0.5, null), new StitchCut(Cut("s2.mp4"), 3, null, MotionKey: "whip_pan") };
        var calls = new List<Call>();
        var svc = new FFmpegVideoStitchService(() => "ffmpeg", Recorder(calls), Probe720) { StreamSpecProber = StandardSpec };
        var r = await svc.StitchCutsAsync(cuts, Path.Combine(_dir, "short_full.mp4"), null, null);
        Assert.True(r.Ok, r.Message);
        Assert.DoesNotContain("휩 팬 전환", r.Message);
        Assert.DoesNotContain(calls, k => k.Args.Contains("-filter_complex") && Graph(k.Args).Contains("wiperight", StringComparison.Ordinal));
        Assert.Contains("🎥 카메라 모션 1컷", r.Message);                                              // 0.75초 미만 컷 옆에서는 종전 컷 내 휩 모션
    }

    // ───────────── 3. 효과음 타임라인 ─────────────

    [Fact]
    public void TransitionSfx_Boundaries_ClipLength_AndDelays_FollowMeasuredCutDurations()
    {
        Assert.Equal(new[] { 3.0, 5.0 }, AudioSfxEngine.TransitionBoundaries(new[] { 3.0, 2.0, 4.0 }));  // 마지막 컷 끝(영상 끝)은 경계가 아님
        Assert.Empty(AudioSfxEngine.TransitionBoundaries(new[] { 3.0 }));
        Assert.Equal(new[] { 3.0 }, AudioSfxEngine.TransitionBoundaries(new[] { 3.0, double.NaN, 4.0, 1.0 }));   // 길이 불명 컷 뒤 경계는 신뢰 불가
        Assert.Equal(0.5, AudioSfxEngine.PlanTransitionClipSeconds(new[] { 3.0, 5.0 }, 9, 0.5), 6);      // 음원 실측 길이
        Assert.Equal(AudioSfxEngine.TransitionMaxClipSec, AudioSfxEngine.PlanTransitionClipSeconds(new[] { 3.0, 5.0 }, 9, null), 6);
        Assert.Equal(0.8, AudioSfxEngine.PlanTransitionClipSeconds(new[] { 3.0, 3.8 }, 9, null), 6);     // 인접 경계 간격 이하 → 복제본끼리 겹치지 않음
        Assert.Equal(0.6, AudioSfxEngine.PlanTransitionClipSeconds(new[] { 0.3 }, 9, null), 6);          // 첫 경계까지 거리 × 2(중앙 정렬)
        Assert.Equal(0.4, AudioSfxEngine.PlanTransitionClipSeconds(new[] { 3.0 }, 3.2, null), 6);        // 끝까지 거리 × 2
        Assert.Equal(0, AudioSfxEngine.PlanTransitionClipSeconds(new[] { 0.02 }, 9, null));              // 넣을 자리 없음
        Assert.Equal(2750, AudioSfxEngine.TransitionDelayMs(3.0, 0.5));                                  // 효과음 한가운데 = 컷 경계
        Assert.Equal(0, AudioSfxEngine.TransitionDelayMs(0.1, 0.5));

        Assert.Equal(
            "[2:a]aresample=44100,aformat=sample_fmts=fltp:channel_layouts=stereo,atrim=0:0.5,asetpts=PTS-STARTPTS,volume=0.8,afade=t=in:st=0:d=0.12,afade=t=out:st=0.38:d=0.12,"
          + "asplit=2[sfs0][sfs1];[sfs0]adelay=2750|2750[sfd0];[sfs1]adelay=4750|4750[sfd1];[sfd0][sfd1]amix=inputs=2:duration=longest:dropout_transition=0:normalize=0,"
          + "apad,atrim=0:9,asetpts=PTS-STARTPTS[sfx]",
            AudioSfxEngine.BuildTransitionSfxChain("2:a", new[] { 3.0, 5.0 }, 0.5, 9, "sfx"));
        var one = AudioSfxEngine.BuildTransitionSfxChain("1:a", new[] { 3.0 }, 0.2, 6, "sfx");
        Assert.Contains("afade=t=in:st=0:d=0.08,afade=t=out:st=0.12:d=0.08,adelay=2900|2900,apad", one);   // 짧은 음원은 페이드를 길이의 40% 로
        Assert.DoesNotContain("asplit", one);
    }

    [Fact]
    public void MasterMixArgs_ThreeTracks_DuckOnlyBgm_SfxUntouched_LimiterLast()
    {
        var plan = new FFmpegVideoStitchService.TransitionSfxPlan("whoosh.wav", new[] { 3.0, 5.0 }, 0.5, null);
        var duck = new[] { new AudioDuckWindow(0, 3) };
        var args = FFmpegVideoStitchService.BuildMasterMixArgs("v.mp4", "bgm.mp3", plan, 9, 40, videoHasAudio: true, "o.mp4", legacyAmix: false, duck);
        Assert.Equal(new[] { "v.mp4", "bgm.mp3", "whoosh.wav" }, args.Where((_, i) => i > 0 && args[i - 1] == "-i").ToArray());
        Assert.Equal("-1", args[Array.IndexOf(args, "-stream_loop") + 1]);
        Assert.True(Array.IndexOf(args, "-stream_loop") < Array.IndexOf(args, "bgm.mp3") && Array.IndexOf(args, "bgm.mp3") < Array.IndexOf(args, "whoosh.wav"));   // 루프는 BGM 에만
        var g = Graph(args);
        var bgm = g[g.IndexOf("[1:a]", StringComparison.Ordinal)..g.IndexOf("[bgm];", StringComparison.Ordinal)];
        var sfx = g[g.IndexOf("[2:a]", StringComparison.Ordinal)..g.IndexOf("[sfx];", StringComparison.Ordinal)];
        Assert.Contains("volume=0.4,", bgm);
        Assert.Contains(FFmpegVideoStitchService.BuildDuckVolumeFilter(duck)!, bgm);                     // −8dB 덕킹은 BGM 트랙에만
        Assert.DoesNotContain("eval=frame", sfx);
        Assert.Contains("adelay=2750|2750", sfx);
        Assert.EndsWith("[orig][bgm][sfx]amix=inputs=3:duration=first:dropout_transition=0:normalize=0," + FFmpegVideoStitchService.MasterLimiterFilter + "[aout]", g);
        Assert.Equal("copy", args[Array.IndexOf(args, "-c:v") + 1]);                                     // 영상 무손실

        var legacy = Graph(FFmpegVideoStitchService.BuildMasterMixArgs("v.mp4", "bgm.mp3", plan, 9, 40, true, "o.mp4", legacyAmix: true, null));
        Assert.DoesNotContain("normalize", legacy);
        Assert.Contains("amix=inputs=3:duration=first:dropout_transition=0,volume=3,", legacy);

        var solo = FFmpegVideoStitchService.BuildMasterMixArgs("v.mp4", null, plan, 9, 40, videoHasAudio: false, "o.mp4", false, null);   // 무음 영상 · BGM 없음 = 효과음 단독
        Assert.DoesNotContain("-stream_loop", solo);
        Assert.StartsWith("[1:a]aresample", Graph(solo));
        Assert.EndsWith("[sfx]" + FFmpegVideoStitchService.MasterLimiterFilter + "[aout]", Graph(solo));
    }

    [Fact]
    public async Task StitchCuts_TransitionSfx_IsPlacedAtMeasuredBoundary_MixedWithBgm_AndCredited()
    {
        var a = Cut("q1.mp4"); var b = Cut("q2.mp4");
        var sfx = Path.Combine(_dir, "openverse_abc.mp3"); File.WriteAllText(sfx, "sfx");
        var bgm = Path.Combine(_dir, "bgm.mp3"); File.WriteAllText(bgm, "mp3");
        var track = new OpenverseSfxTrack("abc", "Free Whoosh", "Alice", "cc0", "1.0", "https://cdn.example.org/whoosh.mp3", "https://freesound.example.org/s/abc", "mp3");
        var calls = new List<Call>();
        var svc = new FFmpegVideoStitchService(() => "ffmpeg", Recorder(calls), Probe720)
        {
            // 계획 3초/4초 컷의 실측 길이 2.5초/3.5초 · 효과음 0.4초
            DurationProber = (_, p, _) => Task.FromResult<double?>(p == a ? 2.5 : p == b ? 3.5 : p == sfx ? 0.4 : null),
        };
        var outDir = Path.Combine(_dir, "out");
        var output = Path.Combine(outDir, "sfx_full.mp4");

        var r = await svc.StitchCutsAsync(new[] { new StitchCut(a, 3, null), new StitchCut(b, 4, null) }, output, null, null, new StitchBgm(bgm, 40), false, null,
            new TransitionSfxClip(sfx, track, "Openverse 캐시 사용"));

        Assert.True(r.Ok && r.BgmMixed, r.Message);
        Assert.Contains("🔊 전환 효과음 1곳(Openverse CC0)", r.Message);
        Assert.Contains("⏱ ffprobe 싱크 보정 2컷", r.Message);
        var mix = Assert.Single(calls, k => k.Args.Contains("-stream_loop")).Args;
        Assert.Equal(3, mix.Count(x => x == "-i"));
        Assert.Contains("atrim=0:0.4,", Graph(mix));
        Assert.Contains("adelay=2300|2300", Graph(mix));                                                 // 실측 경계 2.5초 − 0.4/2 (0초도, 계획 3초도 아님)
        Assert.Equal("6", mix[Array.IndexOf(mix, "-t") + 1]);                                            // 실측 총 길이
        var credits = File.ReadAllText(Path.Combine(outDir, SfxCreditsWriter.FileName));
        Assert.Contains("Free Whoosh", credits);
        Assert.Contains("CC0 1.0", credits);
        Assert.Contains("<https://freesound.example.org/s/abc>", credits);
    }

    [Fact]
    public async Task StitchCuts_TransitionSfxMixFails_KeepsBgm_ReportsSkip_AndWritesNoCredits()
    {
        var sfx = Path.Combine(_dir, "local_whoosh.wav"); File.WriteAllText(sfx, "sfx");
        var bgm = Path.Combine(_dir, "bgm.mp3"); File.WriteAllText(bgm, "mp3");
        var calls = new List<Call>();
        var svc = new FFmpegVideoStitchService(() => "ffmpeg", Recorder(calls, args => args.Contains("-filter_complex") && Graph(args).Contains("[sfx]", StringComparison.Ordinal)), Probe720);
        var r = await svc.StitchCutsAsync(new[] { new StitchCut(Cut("z1.mp4"), 3, null), new StitchCut(Cut("z2.mp4"), 4, null) }, Path.Combine(_dir, "sfxfail_full.mp4"),
            null, null, new StitchBgm(bgm, 40), false, null, new TransitionSfxClip(sfx, null, "로컬 효과음"));
        Assert.True(r.Ok && r.BgmMixed, r.Message);                                                      // BGM 은 종전 경로로 유지
        Assert.Contains("전환 효과음 생략(ffmpeg 믹싱 실패)", r.Message);
        Assert.DoesNotContain("🔊", r.Message);
        Assert.False(File.Exists(Path.Combine(_dir, SfxCreditsWriter.FileName)));
        Assert.True(File.Exists(sfx));                                                                   // 로컬 음원은 폐기 대상이 아님
    }

    [Fact]
    public async Task StitchCuts_TransitionSfx_WithoutBgm_MixesSfxOnly_SingleCutSkips()
    {
        var sfx = Path.Combine(_dir, "pop.wav"); File.WriteAllText(sfx, "sfx");
        var clip = new TransitionSfxClip(sfx, null, "로컬 효과음");
        var calls = new List<Call>();
        var svc = new FFmpegVideoStitchService(() => "ffmpeg", Recorder(calls), Probe720);
        var r = await svc.StitchCutsAsync(new[] { new StitchCut(Cut("n1.mp4"), 3, null), new StitchCut(Cut("n2.mp4"), 3, null), new StitchCut(Cut("n3.mp4"), 3, null) },
            Path.Combine(_dir, "sfxonly_full.mp4"), null, null, null, false, null, clip);
        Assert.True(r.Ok, r.Message);
        Assert.Contains("🔊 전환 효과음 2곳", r.Message);
        var mix = Assert.Single(calls, k => k.Args.Contains("-filter_complex") && Graph(k.Args).Contains("[sfx]", StringComparison.Ordinal)).Args;
        Assert.DoesNotContain("-stream_loop", mix);
        Assert.Contains("adelay=2400|2400", Graph(mix));                                                 // 3초 − 1.2/2
        Assert.Contains("adelay=5400|5400", Graph(mix));

        calls.Clear();
        var single = await svc.StitchCutsAsync(new[] { new StitchCut(Cut("only.mp4"), 3, null) }, Path.Combine(_dir, "one_full.mp4"), null, null, null, false, null, clip);
        Assert.True(single.Ok, single.Message);
        Assert.Contains("전환 효과음 생략(넣을 경계 없음)", single.Message);
        Assert.Single(calls);                                                                            // 합본 1회뿐
    }

    [Fact]
    public async Task ResolveTransitionSfx_PrefersOpenverseCacheHit_ThenLocalFallback_ThenNull()
    {
        var local = Path.Combine(_dir, "whoosh_local.wav"); File.WriteAllText(local, "x");
        Assert.Null(await AudioSfxEngine.ResolveTransitionSfxAsync(null, null, () => null));
        Assert.Null(await AudioSfxEngine.ResolveTransitionSfxAsync(null, null, () => Path.Combine(_dir, "missing.wav")));
        var viaLocal = await AudioSfxEngine.ResolveTransitionSfxAsync(null, null, () => local);
        Assert.Equal(local, viaLocal!.Path);
        Assert.Null(viaLocal.Credit);
        Assert.Equal("whoosh sound effect", AudioSfxEngine.OpenverseQueryFor(AudioSfxEngine.TransitionSfxKey));
    }

    // ───────────── 4. Storyboard UI 계약 — 모션 드롭다운 · 사전 편집 모달 · 저장/불러오기/재합성 왕복 ─────────────

    [Fact]
    public async Task Storyboard_MotionPresets_AndDictionary_RoundTripThroughSaveLoadAndRestitch_WithoutLoss()
    {
        // 드롭다운 선택지 = 기본값('없음') + 프리셋 5종
        var keys = new[] { "", "overshoot", "stagger", "orbit", "parallax", "whip_pan" };
        Assert.Equal(keys.Skip(1), StoryboardPresetService.DefaultMotionPresets.Select(p => p.Key));

        using var vm = new StoryboardViewModel(new StoryboardSequencerService());
        for (var i = 0; i < keys.Length; i++)
        {
            var cut = vm.AddCut("shot " + (i + 1).ToString(CultureInfo.InvariantCulture));
            cut.MotionPreset = keys[i];
            cut.Caption = "에이엔지 컷 " + (i + 1).ToString(CultureInfo.InvariantCulture);
        }
        vm.AutoSubtitles = true;

        // 💾 구성 저장 → 📂 구성 불러오기(파일 왕복)
        var presetDir = Path.Combine(_dir, StoryboardPresetService.PresetFolderName);
        var saved = vm.BuildPreset("왕복 검증", null);
        var file = StoryboardPresetService.Save(presetDir, saved, new DateTime(2026, 12, 6, 9, 0, 0));
        Assert.NotNull(file);
        Assert.True(StoryboardPresetService.TryLoad(file, out var loaded, out var error), error);
        using var vm2 = new StoryboardViewModel(new StoryboardSequencerService());
        vm2.AddCut("불러오기 전에 있던 컷");
        Assert.Equal(0, vm2.ApplyPresetCuts(loaded!, File.Exists));
        vm2.AutoSubtitles = loaded!.AutoSubtitles;
        Assert.Equal(keys, vm2.Cuts.Select(c => c.MotionPreset).ToArray());
        Assert.Equal(vm.Cuts.Select(c => c.Caption), vm2.Cuts.Select(c => c.Caption));
        Assert.Equal(vm.Cuts.Select(c => c.RawPrompt), vm2.Cuts.Select(c => c.RawPrompt));
        Assert.Equal(vm.Cuts.Select(c => c.DurationSec), vm2.Cuts.Select(c => c.DurationSec));
        Assert.True(vm2.AutoSubtitles);
        Assert.Equal(StoryboardPresetService.Serialize(saved), StoryboardPresetService.Serialize(vm2.BuildPreset("왕복 검증", null)));   // 다시 저장해도 같은 바이트

        // 📖 사전 편집 모달 저장 → 다른 인스턴스가 같은 내용을 같은 순서로 읽는다
        var dictPath = Path.Combine(_dir, "dict", SubtitlePostProcessor.DictionaryFileName);
        var editor = new SubtitlePostProcessor(dictPath);
        Assert.Equal(SubtitlePostProcessor.BuiltIn, editor.LoadUserEntries());                           // 파일 없음 → 모달은 내장 기본값으로 시작
        var rows = new[]
        {
            new KeyValuePair<string, string>(" 에이엔지 ", "에이앤지"),
            new KeyValuePair<string, string>("컷", "장면"),
            new KeyValuePair<string, string>("", "빈 키는 버림"),
            new KeyValuePair<string, string>("같음", "같음"),
        };
        Assert.Equal(2, editor.SaveUserEntries(rows));
        var reopened = new SubtitlePostProcessor(dictPath).LoadUserEntries();
        Assert.Equal(new[] { new KeyValuePair<string, string>("에이엔지", "에이앤지"), new KeyValuePair<string, string>("컷", "장면") }, reopened);
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(dictPath)!, "*.tmp"));

        // 🎬 기존 컷으로 즉시 재합성 — 불러온 덱 그대로 합본 경로(순서 → 자막 → 모션)를 탄다
        using var q = new RenderQueueService(TimeSpan.Zero, autoStart: false);
        Assert.Equal(keys.Length, vm2.DispatchToRenderQueue(q));
        var jobs = q.Snapshot();
        for (var i = 0; i < jobs.Length; i++)
        {
            jobs[i].ResultPath = Cut("rt" + i.ToString(CultureInfo.InvariantCulture) + ".mp4");
            jobs[i].Status = BatchJobStatus.Completed;
        }
        async Task<(VideoStitchResult Result, List<Call> Calls, StitchCut[] Cuts)> RestitchAsync(string name)
        {
            Assert.True(FFmpegVideoStitchService.TryCollectCompletedCuts(q.Snapshot(), vm2.LastDispatchGroupId, out var cuts));
            cuts = StoryboardViewModel.ApplyStitchOrder(cuts, vm2.BuildStitchOrder());
            cuts = vm2.ApplyStitchCaptions(cuts);
            cuts = vm2.ApplyStitchMotions(cuts);
            var calls = new List<Call>();
            var svc = new FFmpegVideoStitchService(() => "ffmpeg", Recorder(calls), Probe720)
            { StreamSpecProber = StandardSpec, SubtitlePostProcessorOverride = new SubtitlePostProcessor(dictPath), SubtitleFontResolver = static () => null };
            var result = await svc.StitchCutsAsync(cuts, Path.Combine(_dir, name), null, new SubtitleGeneratorService(), null, burnSubtitles: vm2.AutoSubtitles);
            return (result, calls, cuts);
        }

        var first = await RestitchAsync("rt1_full.mp4");
        Assert.True(first.Result.Ok, first.Result.Message);
        Assert.Equal(new string?[] { null, "overshoot", "stagger", "orbit", "parallax", "whip_pan" }, first.Cuts.Select(c => c.MotionKey).ToArray());
        Assert.Contains("🎥 카메라 모션 4컷", first.Result.Message);                                   // 오버슈트 · 스태거 · 오빗 · 패럴랙스
        Assert.Contains("🌀 휩 팬 전환 1곳", first.Result.Message);                                    // 휩 팬 = 5번째 → 6번째 컷 경계 전환
        Assert.Contains("직통 복사 1컷", first.Result.Message);                                        // 기본값('없음') 컷은 그대로
        var rendered = first.Calls.Where(k => k.Args[^1].Contains(MotionFilterCompiler.TempInfix, StringComparison.Ordinal) && k.Args.Contains("libx264")).ToList();
        Assert.Equal(4, rendered.Count);                                                                // 모션 3컷 단독 + (패럴랙스 → 휩 팬) 묶음 1
        var whipGroup = Assert.Single(rendered, k => k.Args.Contains("-filter_complex")).Args;
        Assert.Contains("[v0][v1]xfade=transition=wiperight", Graph(whipGroup));
        Assert.Contains("zoompan", Graph(whipGroup));                                           // 묶음 첫 컷(패럴랙스)의 컷 내 모션 유지
        var srt1 = File.ReadAllText(first.Result.SubtitlePath!);
        Assert.Equal(keys.Length, CountOf(srt1, "에이앤지 장면 "));                                     // 사전 2쌍이 전 컷 자막에 적용
        Assert.DoesNotContain("에이엔지", srt1);
        Assert.True(first.Result.SubtitlesBurned, first.Result.Message);

        // 모달에서 값을 고쳐 다시 저장 → 재합성만으로 즉시 반영(구성·모션은 그대로)
        Assert.Equal(2, new SubtitlePostProcessor(dictPath).SaveUserEntries(new[] { reopened[0], new KeyValuePair<string, string>("컷", "씬") }));
        var second = await RestitchAsync("rt2_full.mp4");
        Assert.Equal(first.Cuts.Select(c => c.MotionKey), second.Cuts.Select(c => c.MotionKey));
        Assert.Equal(keys.Length, CountOf(File.ReadAllText(second.Result.SubtitlePath!), "에이앤지 씬 "));
    }

    [Fact]
    public void StoryboardRazor_MotionDropdown_DictionaryModal_AndPresetButtons_AreWiredToTheRoundTripPaths()
    {
        var razor = RepoSourceSnapshot.Read("PromptFlowStudio", "Blazor", "Pages", "Storyboard.razor");
        // 컷 카드 드롭다운: 기본값 1 + 프리셋 목록(5종) 반복
        Assert.Contains("@bind=\"cut.MotionPreset\"", razor);
        Assert.Contains("<option value=\"\">없음</option>", razor);
        Assert.Contains("@foreach (var mp in PromptFlowStudio.Services.Storyboard.StoryboardPresetService.DefaultMotionPresets)", razor);
        Assert.Equal(5, StoryboardPresetService.DefaultMotionPresets.Count);
        // 📖 사전 편집 모달: 열기 → 행 편집 → 저장(SaveUserEntries) · 닫기 2경로
        Assert.Contains("data-noun-dict=\"open\" @onclick=\"OpenNounDictEditor\"", razor);
        Assert.Contains("data-noun-dict=\"modal\" @onclick=\"CloseNounDictEditor\"", razor);
        Assert.Contains("<span>📖 사전 편집</span>", razor);
        Assert.Contains("data-noun-dict=\"save\" @onclick=\"SaveNounDictEditor\"", razor);
        Assert.Contains("SubtitlePostProcessor.Shared.LoadUserEntries()", razor);
        Assert.Contains("SubtitlePostProcessor.Shared.SaveUserEntries(entries)", razor);
        // 💾 구성 저장 · 📂 구성 불러오기 · 🎬 재합성이 ViewModel 왕복 경로를 그대로 쓴다
        Assert.Contains("data-sb-preset-save=\"1\" @onclick=\"SavePreset\"", razor);
        Assert.Contains("data-sb-preset-load=\"1\" @onclick=\"LoadPresetAsync\"", razor);
        Assert.Contains("data-qs-restitch=\"1\" @onclick=\"RestitchFromExistingCutsAsync\"", razor);
        Assert.Contains("Vm.BuildPreset(_project.Title, BgmChoiceValue)", razor);
        Assert.Contains("Vm.ApplyPresetCuts(preset, File.Exists)", razor);
        Assert.Equal(2, CountOf(razor, "cuts = Vm.ApplyStitchMotions(cuts);"));
        Assert.Equal(2, CountOf(razor, "await ResolveTransitionSfxAsync("));                             // 🔊 자동 합본 + 수동 합본
        Assert.Contains("_project.EnableSmartSfx", razor);
    }

    // ───────────── 5. 실제 ffmpeg 실측(없으면 생략 · PFS_REQUIRE_FFMPEG=1 이면 필수) ─────────────

    private static string? Ffmpeg()
    {
        if (Environment.GetEnvironmentVariable("PFS_FFMPEG") is { Length: > 0 } env && File.Exists(env)) return env;
        if (CliPathResolver.GetExecutablePath("ffmpeg", "ffmpeg.exe") is { } p) return p;
        var local = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PromptFlowStudio", "Tools", "ffmpeg", "bin", OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg");
        return File.Exists(local) ? local : null;
    }

    private static bool SkipWithoutFfmpeg(string? ff)
    {
        if (ff is not null) return false;
        Assert.True(Environment.GetEnvironmentVariable("PFS_REQUIRE_FFMPEG") != "1", "PFS_REQUIRE_FFMPEG=1 인데 ffmpeg 미발견");
        return true;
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

    private static string Ffprobe(string ff) => Path.Combine(Path.GetDirectoryName(ff)!, OperatingSystem.IsWindows() ? "ffprobe.exe" : "ffprobe");

    private static async Task<string> ProbeAsync(string ff, string video, string entries, string stream = "v:0")
    {
        var r = await RunAsync(Ffprobe(ff), "-v", "error", "-select_streams", stream, "-show_entries", entries, "-of", "default=nw=1:nk=1", video);
        Assert.True(r.Code == 0, r.Err);
        return Encoding.UTF8.GetString(r.Out).Trim();
    }

    // t 초 프레임을 64x36 회색조 raw 로 추출(정확 탐색).
    private static async Task<byte[]> GrayFrameAsync(string ff, string video, double t)
    {
        var r = await RunAsync(ff, "-hide_banner", "-loglevel", "error", "-i", video, "-ss", t.ToString("0.###", CultureInfo.InvariantCulture),
            "-frames:v", "1", "-vf", "scale=64:36,format=gray", "-f", "rawvideo", "-");
        Assert.True(r.Code == 0 && r.Out.Length == 64 * 36, "프레임 추출 실패: " + r.Err);
        return r.Out;
    }

    // 가로 방향 인접 픽셀 차이의 제곱 평균(고주파 에너지) — 수평 블러가 걸리면 급감한다. (절댓값 합은 계단 모서리에서 블러에 불변이라 쓰지 않는다.)
    private static double HorizontalDetail(byte[] gray)
    {
        long sum = 0;
        for (var y = 0; y < 36; y++)
            for (var x = 1; x < 64; x++)
            {
                var d = gray[y * 64 + x] - gray[y * 64 + x - 1];
                sum += d * d;
            }
        return (double)sum / (36 * 63);
    }

    private static double DbAfter(string stderr, string key)
    {
        var i = stderr.LastIndexOf(key, StringComparison.Ordinal);
        if (i < 0) return double.NegativeInfinity;
        var s = stderr[(i + key.Length)..];
        var end = s.IndexOf(" dB", StringComparison.Ordinal);
        var v = (end < 0 ? s : s[..end]).Trim();
        return v.StartsWith("-inf", StringComparison.Ordinal) ? double.NegativeInfinity : double.Parse(v, CultureInfo.InvariantCulture);
    }

    private static async Task<double> MeanDbAsync(string ff, string video, double ss, double len)
    {
        var v = await RunAsync(ff, "-hide_banner", "-ss", ss.ToString("0.###", CultureInfo.InvariantCulture), "-t", len.ToString("0.###", CultureInfo.InvariantCulture),
            "-i", video, "-vn", "-af", "volumedetect", "-f", "null", "-");
        return DbAfter(v.Err, "mean_volume:");
    }

    private static Task StandardCutAsync(string ff, string source, string path, double seconds, int fps = 24)
        => MakeAsync(ff, "-f", "lavfi", "-i", source + "=size=640x360:rate=" + fps.ToString(CultureInfo.InvariantCulture), "-t", seconds.ToString("0.###", CultureInfo.InvariantCulture),
            "-c:v", "libx264", "-pix_fmt", "yuv420p", "-an", path);

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RealFfmpeg_Hybrid_WhipPanTransition_CopiesStandardCut_BlursBoundary_AndDecodesCleanly()
    {
        var ff = Ffmpeg();
        if (SkipWithoutFfmpeg(ff)) return;
        var c1 = Path.Combine(_dir, "r1.mp4"); var c2 = Path.Combine(_dir, "r2.mp4"); var c3 = Path.Combine(_dir, "r3.mp4"); var c4 = Path.Combine(_dir, "r4.mp4");
        await StandardCutAsync(ff!, "testsrc2", c1, 2);
        await StandardCutAsync(ff!, "testsrc2", c2, 2);                                                 // 경계 양쪽이 같은 무늬 → 경계 프레임의 디테일 손실은 블러 때문
        await StandardCutAsync(ff!, "testsrc", c3, 2);
        await StandardCutAsync(ff!, "testsrc2", c4, 2, fps: 30);                                        // 표준(24fps)이 아닌 컷 → 정규화 렌더 대상
        var cuts = new[] { new StitchCut(c1, 2, null), new StitchCut(c2, 2, null, MotionKey: "whip_pan"), new StitchCut(c3, 2, null), new StitchCut(c4, 2, null) };
        var output = Path.Combine(_dir, "real_hybrid_full.mp4");
        var svc = new FFmpegVideoStitchService(() => ff, null);

        var r = await svc.StitchCutsAsync(cuts, output, null, null);

        Assert.True(r.Ok && !r.IsVirtual, r.Message);
        Assert.Contains("🌀 휩 팬 전환 1곳", r.Message);
        Assert.Contains("직통 복사 1컷 · 렌더 3컷", r.Message);                                        // c3 만 직통 복사 · (c1 → c2) 전환 묶음 + c4 정규화
        Assert.Empty(Directory.GetFiles(_dir, "*.motion*"));

        // 단일 표준: h264 · yuv420p · 24fps · 타임스케일 24000
        Assert.Equal("h264", await ProbeAsync(ff!, output, "stream=codec_name"));
        Assert.Equal("yuv420p", await ProbeAsync(ff!, output, "stream=pix_fmt"));
        Assert.Equal("24/1", await ProbeAsync(ff!, output, "stream=r_frame_rate"));
        Assert.Equal("1/24000", await ProbeAsync(ff!, output, "stream=time_base"));
        // 서로 다른 인코딩 세그먼트(원본 직통 + 렌더)가 섞여도 끝까지 오류 없이 디코딩 · 프레임 수 = (8초 − 겹침 0.30초) × 24
        var decode = await RunAsync(ff!, "-hide_banner", "-v", "error", "-i", output, "-map", "0:v:0", "-f", "null", "-");
        Assert.True(decode.Code == 0 && decode.Err.Trim().Length == 0, "디코딩 오류: " + decode.Err);
        var frames = int.Parse(await ProbeAsync(ff!, output, "stream=nb_frames"), CultureInfo.InvariantCulture);
        Assert.InRange(frames, 183, 186);
        var duration = double.Parse(await ProbeAsync(ff!, output, "format=duration"), CultureInfo.InvariantCulture);
        Assert.InRange(duration, 7.6, 7.8);

        // 경계(1.85초 = 2.0 − 0.15)에서 가로 디테일이 무너지고(수평 모션 블러 피크) 전환 밖(1.0초)은 원본 그대로
        var before = HorizontalDetail(await GrayFrameAsync(ff!, output, 1.0));
        var atBoundary = HorizontalDetail(await GrayFrameAsync(ff!, output, 1.85));
        var source = HorizontalDetail(await GrayFrameAsync(ff!, c1, 1.0));
        Assert.True(atBoundary < before * 0.6, "경계 프레임에 수평 블러 없음(before " + before.ToString("0.##", CultureInfo.InvariantCulture) + " · boundary " + atBoundary.ToString("0.##", CultureInfo.InvariantCulture) + ")");
        Assert.InRange(before, source * 0.85, source * 1.15);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RealFfmpeg_TransitionSfx_LandsOnMeasuredCutBoundary_NotAtZero_AndStaysUnderLimiter()
    {
        var ff = Ffmpeg();
        if (SkipWithoutFfmpeg(ff)) return;
        var c1 = Path.Combine(_dir, "t1.mp4"); var c2 = Path.Combine(_dir, "t2.mp4"); var sfx = Path.Combine(_dir, "beep.wav"); var bgm = Path.Combine(_dir, "pad.wav");
        await StandardCutAsync(ff!, "testsrc2", c1, 2.5);                                               // 계획은 3초라고 넘기지만 실제 2.5초
        await StandardCutAsync(ff!, "smptebars", c2, 3);
        await MakeAsync(ff!, "-f", "lavfi", "-i", "sine=frequency=1000:sample_rate=44100", "-t", "0.4", sfx);
        await MakeAsync(ff!, "-f", "lavfi", "-i", "sine=frequency=220:sample_rate=44100", "-t", "8", bgm);
        var clip = new TransitionSfxClip(sfx, null, "테스트 음원");

        // (1) BGM 없음 — 효과음만: 경계 2.5초 ± 0.2초에만 소리
        var solo = Path.Combine(_dir, "sfx_solo_full.mp4");
        var r1 = await new FFmpegVideoStitchService(() => ff, null).StitchCutsAsync(new[] { new StitchCut(c1, 3, null), new StitchCut(c2, 3, null) }, solo, null, null, null, false, null, clip);
        Assert.True(r1.Ok, r1.Message);
        Assert.Contains("🔊 전환 효과음 1곳", r1.Message);
        Assert.True(await MeanDbAsync(ff!, solo, 0.0, 2.0) < -80, "0~2초에 소리가 있음 — 효과음이 0초에 깔림");
        Assert.True(await MeanDbAsync(ff!, solo, 2.35, 0.3) > -35, "실측 경계(2.5초)에 효과음 없음");
        Assert.True(await MeanDbAsync(ff!, solo, 3.0, 2.0) < -80, "경계 뒤에 효과음이 남음");
        // 양끝 0.12초 페이드: 효과음 시작 직후 40ms 는 한가운데보다 뚜렷이 작다
        Assert.True(await MeanDbAsync(ff!, solo, 2.3, 0.04) < await MeanDbAsync(ff!, solo, 2.48, 0.04) - 6, "페이드 인 없음");

        // (2) BGM + 자막 덕킹 + 효과음 3트랙: 덕킹은 BGM 에만, 효과음은 경계에서 BGM 위로 올라오고 리미터 천장을 넘지 않는다
        var full = Path.Combine(_dir, "sfx_master_full.mp4");
        var svc = new FFmpegVideoStitchService(() => ff, null) { SubtitlePostProcessorOverride = new SubtitlePostProcessor(Path.Combine(_dir, "none.json")) };
        var r2 = await svc.StitchCutsAsync(new[] { new StitchCut(c1, 3, "첫 컷 자막"), new StitchCut(c2, 3, null) }, full, null, new SubtitleGeneratorService(), new StitchBgm(bgm, 20), false, null, clip);
        Assert.True(r2.Ok && r2.BgmMixed, r2.Message);
        Assert.Contains("🔊 전환 효과음 1곳", r2.Message);
        Assert.Contains("🎚 BGM 덕킹 −8dB + 리미터", r2.Message);
        var ducked = await MeanDbAsync(ff!, full, 1.2, 0.9);                                             // 자막 컷(덕킹) · 효과음 이전
        var restored = await MeanDbAsync(ff!, full, 3.2, 0.8);                                           // 덕킹 해제 · 효과음 이후 · 페이드 아웃 이전
        var boundary = await MeanDbAsync(ff!, full, 2.4, 0.2);
        Assert.InRange(restored - ducked, 7.0, 9.0);
        Assert.True(boundary > restored + 4, "경계에서 효과음이 BGM 위로 들리지 않음(boundary " + boundary.ToString("0.#", CultureInfo.InvariantCulture) + " · bgm " + restored.ToString("0.#", CultureInfo.InvariantCulture) + ")");
        var whole = await RunAsync(ff!, "-hide_banner", "-i", full, "-vn", "-af", "volumedetect", "-f", "null", "-");
        Assert.True(DbAfter(whole.Err, "max_volume:") <= -0.2, "리미터 천장 초과: " + whole.Err);
        Assert.InRange(double.Parse(await ProbeAsync(ff!, full, "format=duration"), CultureInfo.InvariantCulture), 5.4, 5.6);   // 실측 총 길이(2.5 + 3.0)
    }

    // ───────────── 6. 실 Openverse 종단간(PFS_RUN_LIVE_OPENVERSE=1 일 때만 · 네트워크 + ffmpeg 필요) ─────────────

    private sealed class CountingHandler : DelegatingHandler
    {
        public int Requests;
        public CountingHandler() : base(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(2) }) { }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Requests);
            return base.SendAsync(request, cancellationToken);
        }
    }

    [Fact]
    [Trait("Category", "LiveNetwork")]
    public async Task LiveOpenverse_DownloadsOneCc0OrPdmTrack_ThenCacheHit_MixesAtBoundary_AndWritesCredits()
    {
        if (Environment.GetEnvironmentVariable("PFS_RUN_LIVE_OPENVERSE") != "1") return;                 // 기본 스위트는 네트워크를 타지 않는다
        var ff = Ffmpeg();
        Assert.True(ff is not null, "PFS_RUN_LIVE_OPENVERSE=1 에는 실제 ffmpeg 가 필요합니다(PFS_FFMPEG).");
        var cache = Path.Combine(_dir, "ov-cache");
        using var handler = new CountingHandler();
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("PromptFlowStudio-Tests/1.0");
        // 실 API 는 1.1~1.8초(실측) — 운영 예산(1초)은 폴백 검증용이라 여기서는 넉넉히
        var provider = new OpenverseSfxProvider(http) { SearchBudget = TimeSpan.FromSeconds(20), AttemptTimeout = TimeSpan.FromSeconds(8), DownloadTimeout = TimeSpan.FromSeconds(30) };

        // ① 캐시 미스 → 검색 + 다운로드
        var first = await AudioSfxEngine.ResolveTransitionSfxAsync(provider, cache, () => null);
        Assert.True(first is { Credit: not null }, "Openverse 에서 CC0/PDM 음원을 받지 못함");
        Assert.True(OpenverseSfxProvider.IsCommercialSafeLicense(first!.Credit!.License), first.Credit.License);
        Assert.True(new FileInfo(first.Path).Length > 1024);
        Assert.StartsWith("openverse_", Path.GetFileName(first.Path));
        var networkCalls = handler.Requests;
        Assert.True(networkCalls >= 2, "검색 + 다운로드 요청이 있어야 함");

        // ② 캐시 적중 → 네트워크 0
        var second = await AudioSfxEngine.ResolveTransitionSfxAsync(provider, cache, () => null);
        Assert.Equal(first.Path, second!.Path);
        Assert.Equal(first.Credit, second.Credit);
        Assert.Equal("Openverse 캐시 사용", second.Source);
        Assert.Equal(networkCalls, handler.Requests);

        // ③ 실제 합본에 병합 — 경계(2초)에 소리, 앞 구간은 무음
        var c1 = Path.Combine(_dir, "l1.mp4"); var c2 = Path.Combine(_dir, "l2.mp4");
        await StandardCutAsync(ff!, "testsrc2", c1, 2);
        await StandardCutAsync(ff!, "smptebars", c2, 2);
        var outDir = Path.Combine(_dir, "live-out");
        var output = Path.Combine(outDir, "live_full.mp4");
        var r = await new FFmpegVideoStitchService(() => ff, null).StitchCutsAsync(new[] { new StitchCut(c1, 2, null), new StitchCut(c2, 2, null) }, output, null, null, null, false, null, second);
        Assert.True(r.Ok, r.Message);
        Assert.Contains("🔊 전환 효과음 1곳(Openverse " + second.Credit!.License.ToUpperInvariant() + ")", r.Message);
        Assert.Equal("aac", await ProbeAsync(ff!, output, "stream=codec_name", "a:0"));
        var lead = await MeanDbAsync(ff!, output, 0.0, 1.2);
        var boundary = await MeanDbAsync(ff!, output, 1.5, 1.0);
        Assert.True(boundary > lead + 10 || double.IsNegativeInfinity(lead), "경계 구간이 앞 구간보다 크지 않음(lead " + lead.ToString("0.#", CultureInfo.InvariantCulture) + " · boundary " + boundary.ToString("0.#", CultureInfo.InvariantCulture) + ")");
        Assert.True(boundary > -70, "경계에 효과음 없음");

        // ④ credits.md — 제목 · 라이선스 · 원본 URL
        var credits = File.ReadAllText(Path.Combine(outDir, SfxCreditsWriter.FileName));
        Assert.Contains("<" + second.Credit.LandingUrl.Replace("<", "", StringComparison.Ordinal).Replace(">", "", StringComparison.Ordinal) + ">", credits);
        Assert.Contains(SfxCreditsWriter.LicenseLabel(second.Credit.License), credits);
        Assert.True(File.Exists(second.Path), "병합에 성공한 캐시 음원이 폐기됨");
    }
}
