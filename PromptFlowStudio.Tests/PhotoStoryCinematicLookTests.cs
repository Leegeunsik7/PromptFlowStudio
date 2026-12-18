using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using PromptFlowStudio.Services.Engines;
using PromptFlowStudio.Services.Render;
using PromptFlowStudio.Services.Storyboard;
using Xunit;

namespace PromptFlowStudio.Tests;

/// <summary>🎬 순수 로컬 시네마틱 룩 — 다이내믹 스틸 모션 · 핸드헬드 호흡 · 필름 질감 · 라이트 릭 전환.</summary>
[Collection("SerialHeavyFfmpeg")]   // 실 ffmpeg 실측 1건 포함
public sealed class PhotoStoryCinematicLookTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pfs_photostory_look_" + Guid.NewGuid().ToString("N"));

    public PhotoStoryCinematicLookTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static string Graph(string[] args) => args[Array.IndexOf(args, "-filter_complex") + 1];

    // ───────────── 1. 종전 그래프 보존 ─────────────

    [Fact]
    public void ClassicStyle_IsByteIdenticalToLegacyCompileStill_AndClassicLookKeepsLegacyClipGraphs()
    {
        foreach (var key in new[] { "zoom_in", "zoom_out", "overshoot", "stagger", "orbit", "parallax", "whip_pan" })
            Assert.Equal(MotionFilterCompiler.CompileStill(key, 1920, 1080, 24, 3.0, 0.7, 0.4),
                         MotionFilterCompiler.CompileStill(key, 1920, 1080, 24, 3.0, 0.7, 0.4, StillMotionStyle.Classic));

        var legacy = PhotoStoryComposer.BuildStillClipArgs("p.jpg", "orbit", 3.0, 1920, 1080, true, "o.mp4", PhotoStoryRenderProfile.Master, false, SubjectFocalPoint.Center, null)!;
        Assert.Equal(legacy, PhotoStoryComposer.BuildStillClipArgs("p.jpg", "orbit", 3.0, 1920, 1080, true, "o.mp4", PhotoStoryRenderProfile.Master, false, SubjectFocalPoint.Center, null, PhotoStoryLook.Classic)!);
        var legacyVideo = PhotoStoryComposer.BuildVideoClipArgs("c.mp4", 3.0, 1920, 1080, true, "o.mp4", PhotoStoryRenderProfile.Master, false, null, false);
        Assert.Equal(legacyVideo, PhotoStoryComposer.BuildVideoClipArgs("c.mp4", 3.0, 1920, 1080, true, "o.mp4", PhotoStoryRenderProfile.Master, false, null, false, PhotoStoryLook.Classic));
        Assert.Equal("", MotionFilterCompiler.CompileCinematicOverlay(false, true, false, 3.0));
    }

    // ───────────── 2. 다이내믹 모션 · 핸드헬드 ─────────────

    [Fact]
    public void DynamicEase_IsCubicInOut_SlowerStartFasterMiddleThanSine()
    {
        Assert.Equal(0, MotionFilterCompiler.DynamicEase(0), 9);
        Assert.Equal(0.5, MotionFilterCompiler.DynamicEase(0.5), 9);
        Assert.Equal(1, MotionFilterCompiler.DynamicEase(1), 9);
        Assert.Equal(0, MotionFilterCompiler.DynamicEase(double.NaN), 9);
        double Sine(double p) => (1 - Math.Cos(Math.PI * p)) / 2;
        Assert.True(MotionFilterCompiler.DynamicEase(0.15) < Sine(0.15));                                  // 출발은 더 묵직하게
        Assert.True(MotionFilterCompiler.DynamicEase(0.55) - MotionFilterCompiler.DynamicEase(0.45) > Sine(0.55) - Sine(0.45));   // 가운데는 더 빠르게
        Assert.True(MotionFilterCompiler.DynamicEase(0.85) > Sine(0.85));                                  // 안착은 더 일찍
    }

    [Fact]
    public void DynamicStyle_WidensOrbitParallaxOvershootAndZoom_OverLegacyPresets()
    {
        var dyn = new StillMotionStyle(Dynamic: true, Handheld: false);
        var zin = MotionFilterCompiler.CompileStill("zoom_in", 1920, 1080, 24, 3.0, 0.5, 0.5, dyn)!;
        Assert.Contains("z='1+0.2*(if(lt(clip(on/71,0,1),0.5),4*pow(clip(on/71,0,1),3),1-pow(-2*clip(on/71,0,1)+2,3)/2))'", zin);
        Assert.Contains(":d=72:s=1920x1080:fps=24,setsar=1,format=yuv420p", zin);
        Assert.DoesNotContain("scale=iw*2", zin);                                                          // 스틸은 호출자 슈퍼샘플

        var orbit = MotionFilterCompiler.CompileStill("orbit", 1920, 1080, 24, 3.0, 0.5, 0.5, dyn)!;
        Assert.StartsWith("zoompan=z='1.16+0.05*sin(PI*(", orbit);                                         // 1.10 고정 → 1.16 + 중반 호흡 푸시
        Assert.Contains("*cos(2*PI*(if(lt(clip(on/71,0,1)", orbit);                                         // 컷 전체에 걸친 가감속 회전

        var parallax = MotionFilterCompiler.CompileStill("parallax", 1920, 1080, 24, 3.0, 0.5, 0.3, dyn)!;
        Assert.StartsWith("zoompan=z='1.12+0.1*(", parallax);                                               // 1.08+0.04 → 1.12+0.10
        Assert.Contains(":y='(ih-ih/zoom)*0.3'", parallax);

        var over = MotionFilterCompiler.CompileStill("overshoot", 1920, 1080, 24, 3.0, 0.5, 0.5, dyn)!;
        Assert.StartsWith("zoompan=z='0.07*on/72+1.012+0.18*(1-(", over);                                  // 진입 0.10 → 0.18 · 안착 뒤 푸시 0.04 → 0.07

        // 스태거·휩 팬은 다이내믹에서도 종전 식(스타일 차이 없음)
        Assert.Equal(MotionFilterCompiler.CompileStill("stagger", 1920, 1080, 24, 3.0), MotionFilterCompiler.CompileStill("stagger", 1920, 1080, 24, 3.0, 0.5, 0.5, dyn));
        Assert.Equal(MotionFilterCompiler.CompileStill("whip_pan", 1920, 1080, 24, 3.0), MotionFilterCompiler.CompileStill("whip_pan", 1920, 1080, 24, 3.0, 0.5, 0.5, dyn));

        Assert.Null(MotionFilterCompiler.CompileStill("unknown", 1920, 1080, 24, 3.0, 0.5, 0.5, StillMotionStyle.Cinematic));
        Assert.Null(MotionFilterCompiler.CompileStill("orbit", 8, 8, 24, 3.0, 0.5, 0.5, StillMotionStyle.Cinematic));
        Assert.Null(MotionFilterCompiler.CompileStill("orbit", 1920, 1080, 24, 0, 0.5, 0.5, StillMotionStyle.Cinematic));
    }

    [Fact]
    public void Handheld_AddsHeadroomBreathAndClampedDrift_MatchingCSharpReference()
    {
        var hh = MotionFilterCompiler.CompileStill("zoom_in", 1920, 1080, 24, 3.0, 0.5, 0.5, new StillMotionStyle(false, true))!;
        Assert.StartsWith("zoompan=z='0.03+0.006*sin(2*PI*on/88.8)+1+0.12*", hh);                         // 헤드룸 + 줌 호흡(3.7초) + 종전 부드러운 줌
        Assert.Contains(":x='clip((iw-iw/zoom)/2+iw*0.0045*(sin(2*PI*on/103.2)+0.5*sin(2*PI*on/69.6+1.3)),0,iw-iw/zoom)'", hh);
        Assert.Contains(":y='clip((ih-ih/zoom)/2+ih*0.0035*(sin(2*PI*on/122.4+0.7)+0.5*sin(2*PI*on/79.2+2.1)),0,ih-ih/zoom)'", hh);

        // C# 기준 구현 — 진폭 상한 · 헤드룸 하한 · 0초 지점
        var maxDx = 0.0;
        var maxDy = 0.0;
        for (var t = 0.0; t <= 12; t += 1 / 24.0)
        {
            var (dx, dy, dz) = MotionFilterCompiler.HandheldOffset(t);
            maxDx = Math.Max(maxDx, Math.Abs(dx));
            maxDy = Math.Max(maxDy, Math.Abs(dy));
            Assert.InRange(dz, MotionFilterCompiler.HandheldHeadroomZoom - MotionFilterCompiler.HandheldBreathZoom - 1e-12, MotionFilterCompiler.HandheldHeadroomZoom + MotionFilterCompiler.HandheldBreathZoom + 1e-12);
        }
        Assert.InRange(maxDx, 0.004, 1.5 * MotionFilterCompiler.HandheldAmpX);                              // 실제로 흔들리되 ±0.68% 이내
        Assert.InRange(maxDy, 0.003, 1.5 * MotionFilterCompiler.HandheldAmpY);
        // 흔들림 폭이 헤드룸(줌 +0.03 → 여유 폭 2.9%의 절반)을 넘지 않아 clip 에 막히지 않는다
        Assert.True(1.5 * MotionFilterCompiler.HandheldAmpX < (1 - 1 / (1 + MotionFilterCompiler.HandheldHeadroomZoom)) / 2);
        Assert.Equal(MotionFilterCompiler.HandheldOffset(0), MotionFilterCompiler.HandheldOffset(double.NaN));   // 이상치 = 0초 지점
        Assert.Equal(MotionFilterCompiler.HandheldAmpX * 0.5 * Math.Sin(1.3), MotionFilterCompiler.HandheldOffset(0).DX, 12);
    }

    // ───────────── 3. 시네마틱 오버레이 ─────────────

    [Fact]
    public void LightLeakEnvelope_FlashesAtCutEntryAndExit_ForPointFourSecondsTotal()
    {
        Assert.Equal(1, MotionFilterCompiler.LightLeakEnvelope(0, 3.0), 9);
        Assert.Equal(0.25, MotionFilterCompiler.LightLeakEnvelope(0.1, 3.0), 9);
        Assert.Equal(0, MotionFilterCompiler.LightLeakEnvelope(0.2, 3.0), 9);
        Assert.Equal(0, MotionFilterCompiler.LightLeakEnvelope(1.5, 3.0), 9);
        Assert.Equal(0.25, MotionFilterCompiler.LightLeakEnvelope(2.9, 3.0), 9);
        Assert.Equal(1, MotionFilterCompiler.LightLeakEnvelope(3.0, 3.0), 9);
        Assert.Equal(1, MotionFilterCompiler.LightLeakEnvelope(0.05, 0.1), 9);                               // 짧은 컷 겹침(0.5625 + 0.5625) → 상한 1
        Assert.Equal(0, MotionFilterCompiler.LightLeakEnvelope(double.NaN, 3.0), 9);
        Assert.Equal(MotionFilterCompiler.LightLeakSec, 2 * MotionFilterCompiler.LightLeakHalfSec, 9);
    }

    [Fact]
    public void CinematicOverlay_ChainsLeakVignetteGrain_AfterFinishChain()
    {
        var all = MotionFilterCompiler.CompileCinematicOverlay(filmTexture: true, addVignette: true, lightLeak: true, 2.5);
        Assert.StartsWith("eq=brightness='0.1*min(1,pow(max(0,1-t/0.2),2)+pow(max(0,1-(2.5-t)/0.2),2))'", all);
        Assert.Contains(":gamma_r='1+0.3*min(1,", all);
        Assert.Contains(":gamma_b='1-0.15*min(1,", all);
        Assert.EndsWith(":eval=frame,vignette=angle=PI/7,noise=c0s=5:c0f=t+u", all);
        Assert.Equal("noise=c0s=5:c0f=t+u", MotionFilterCompiler.CompileCinematicOverlay(true, false, false, 2.5));
        Assert.DoesNotContain("vignette", MotionFilterCompiler.CompileCinematicOverlay(false, true, true, 2.5));   // 질감 꺼짐 = 비네팅도 없음

        var look = new PhotoStoryLook(true, true, true, true);
        var g = Graph(PhotoStoryComposer.BuildStillClipArgs("p.jpg", "orbit", 3.0, 1920, 1080, true, "o.mp4", PhotoStoryRenderProfile.Master, false, SubjectFocalPoint.Center, null, look)!);
        Assert.Contains("zoompan=z='0.03+0.006*sin(", g);
        Assert.Contains(",cas=strength=0.35,eq=brightness='0.1*min(1,", g);                                   // 선명화 뒤 → 그레인이 거칠어지지 않음
        Assert.EndsWith(":eval=frame,noise=c0s=5:c0f=t+u,format=yuv420p[psv]", g);                         // 색보정 켜짐 = 비네팅 중복 없음
        Assert.Single(g.Split("vignette").Skip(1));

        var noGrade = Graph(PhotoStoryComposer.BuildStillClipArgs("p.jpg", "zoom_in", 3.0, 1920, 1080, false, "o.mp4", PhotoStoryRenderProfile.Master, false, SubjectFocalPoint.Center, null, look)!);
        Assert.EndsWith(",vignette=angle=PI/7,noise=c0s=5:c0f=t+u,format=yuv420p[psv]", noGrade);

        var video = Graph(PhotoStoryComposer.BuildVideoClipArgs("c.mp4", 3.0, 1920, 1080, true, "o.mp4", PhotoStoryRenderProfile.Master, false, null, false, look));
        Assert.DoesNotContain("zoompan", video);                                                           // 영상은 모션 없이 오버레이만
        Assert.Contains("(3-t)/0.2", video);
        Assert.EndsWith(",noise=c0s=5:c0f=t+u,format=yuv420p[psv]", video);
    }

    [Fact]
    public void Project_LookTogglesDefaultOn_RoundTripAndOldJsonStaysOn()
    {
        var p = new PhotoStoryProject();
        Assert.Equal(new PhotoStoryLook(true, true, true, true) { DualLayer = true, Atmosphere = true, Bloom = true }, PhotoStoryLook.From(p));   // 🧊🌫🌟 신규 토글도 기본 ON
        Assert.Equal(StillMotionStyle.Cinematic with { DualLayer = true }, PhotoStoryLook.From(p).MotionStyle);
        p.LightLeak = false;
        p.HandheldDrift = false;
        var back = JsonSerializer.Deserialize<PhotoStoryProject>(JsonSerializer.Serialize(p))!;
        Assert.False(back.LightLeak);
        Assert.False(back.HandheldDrift);
        Assert.True(back.DynamicMotion && back.FilmTexture);
        var old = JsonSerializer.Deserialize<PhotoStoryProject>("{\"Title\":\"t\"}")!;                     // 필드 없는 종전 프로젝트 = 기본 ON
        Assert.True(old.DynamicMotion && old.HandheldDrift && old.FilmTexture && old.LightLeak);
        Assert.Throws<ArgumentNullException>(() => PhotoStoryLook.From(null!));
    }

    // ───────────── 4. 실제 ffmpeg 실측(없으면 생략) ─────────────

    private static string? Ffmpeg()
    {
        if (Environment.GetEnvironmentVariable("PFS_FFMPEG") is { Length: > 0 } env && File.Exists(env)) return env;
        return CliPathResolver.GetExecutablePath("ffmpeg", "ffmpeg.exe");
    }

    private static async Task<(int Code, string Err)> RunAsync(string exe, params string[] args)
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

    private async Task<byte[]> GrayFramesAsync(string ff, string video, string name)
    {
        var path = Path.Combine(_dir, name);
        var r = await RunAsync(ff, "-y", "-hide_banner", "-loglevel", "error", "-i", video, "-vf", "scale=64:36,format=gray", "-f", "rawvideo", "-pix_fmt", "gray", path);
        Assert.True(r.Code == 0, r.Err);
        return await File.ReadAllBytesAsync(path);
    }

    private static double FrameMean(byte[] gray, int frame) => gray.Skip(frame * 64 * 36).Take(64 * 36).Average(b => (double)b);

    [Fact]
    [Trait("Speed", "Slow")]
    public async Task RealFfmpeg_CinematicLook_RendersFlashAtCutEdges_AndHandheldMovesFrame()
    {
        var ff = Ffmpeg();
        if (ff is null) return;
        var photo = Path.Combine(_dir, "grid.png");
        var mk = await RunAsync(ff, "-y", "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "color=c=0x606060:s=1280x720",
            "-vf", "drawgrid=w=80:h=80:t=4:c=white,drawbox=x=560:y=300:w=160:h=120:color=black:t=fill", "-frames:v", "1", photo);
        Assert.True(mk.Code == 0, mk.Err);

        var pv = PhotoStoryRenderProfile.Preview;
        var look = Path.Combine(_dir, "look.mp4");
        var plain = Path.Combine(_dir, "plain.mp4");
        var a = await RunAsync(ff, PhotoStoryComposer.BuildStillClipArgs(photo, "parallax", 2.0, 854, 480, false, look, pv, false, SubjectFocalPoint.Center, null, new PhotoStoryLook(true, true, true, true))!);
        Assert.True(a.Code == 0, a.Err);
        var b = await RunAsync(ff, PhotoStoryComposer.BuildStillClipArgs(photo, "parallax", 2.0, 854, 480, false, plain, pv, false, SubjectFocalPoint.Center, null, PhotoStoryLook.Classic)!);
        Assert.True(b.Code == 0, b.Err);

        var lg = await GrayFramesAsync(ff, look, "look.gray");
        var pg = await GrayFramesAsync(ff, plain, "plain.gray");
        Assert.Equal(48 * 64 * 36, lg.Length);                                                             // 2.0초 × 24fps — 프레임 수 보존
        Assert.Equal(pg.Length, lg.Length);
        // 라이트 릭: 컷 진입·이탈 프레임이 한가운데보다 밝다(t 가 클립 로컬 초로 평가됨)
        var mid = FrameMean(lg, 24);
        Assert.True(FrameMean(lg, 0) > mid + 4, "진입 플래시 없음: " + FrameMean(lg, 0) + " vs " + mid);
        Assert.True(FrameMean(lg, 47) > mid + 4, "이탈 플래시 없음: " + FrameMean(lg, 47) + " vs " + mid);
        Assert.True(Math.Abs(FrameMean(pg, 0) - FrameMean(pg, 24)) < 4, "대조군이 이미 밝기 변화를 가짐(전제 오류)");
        // 다이내믹 패럴랙스 + 핸드헬드는 종전과 다른 화면을 만든다
        var diff = 0L;
        for (var i = 24 * 64 * 36; i < 25 * 64 * 36; i++) diff += Math.Abs(lg[i] - pg[i]);
        Assert.True(diff / (64.0 * 36) > 2, "다이내믹 모션이 종전과 같은 화면");
    }
}
