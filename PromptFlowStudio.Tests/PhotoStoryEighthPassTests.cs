using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;
using PromptFlowStudio.Services.Engines;
using PromptFlowStudio.Services.Render;
using PromptFlowStudio.Services.Storyboard;
using Xunit;

namespace PromptFlowStudio.Tests;

/// <summary>
/// ⚡ 포토 스토리 8차 — 🎨 색감 통일 색 균형을 <c>colorbalance</c>(픽셀 부동소수) → <c>lutrgb</c>(채널 1D 룩업)로 비트 동일 치환 ·
/// 🔬 스틸 업스케일 마감(1080p cas 0.50)은 대안 실측 후 종전 유지.
/// </summary>
[Trait("Category", "FastUnit")]
public sealed class PhotoStoryEighthPassTests
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    private static string? Ffmpeg()
    {
        if (Environment.GetEnvironmentVariable("PFS_FFMPEG") is { Length: > 0 } env && File.Exists(env)) return env;
        return CliPathResolver.GetExecutablePath("ffmpeg", "ffmpeg.exe");
    }

    private static async Task<(int Code, string Out, string Err)> RunAsync(string exe, IReadOnlyList<string> args)
    {
        var psi = new ProcessStartInfo(exe) { UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true, CreateNoWindow = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var o = p.StandardOutput.ReadToEndAsync();
        var e = p.StandardError.ReadToEndAsync();
        await p.WaitForExitAsync();
        return (p.ExitCode, await o, await e);
    }

    /// <summary>7차까지의 색 균형 문자열(세 영역 균일) — 비트 동일 비교 기준.</summary>
    private static string LegacyColorbalance(double r, double g, double b)
    {
        string R = r.ToString("0.###", Inv), G = g.ToString("0.###", Inv), B = b.ToString("0.###", Inv);
        return "colorbalance=rs=" + R + ":gs=" + G + ":bs=" + B + ":rm=" + R + ":gm=" + G + ":bm=" + B + ":rh=" + R + ":gh=" + G + ":bh=" + B;
    }

    // ───────────── ① 색 균형 → lutrgb 문자열 ─────────────

    [Fact]
    public void BalanceShift_CompilesLutrgb_PerNonZeroChannel_InvariantCulture_NoCommas()
    {
        var saved = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("de-DE");
            Assert.Equal("lutrgb=r=val+round(0.0105*maxval):b=val+round(0.0077*maxval)", SceneColorHarmonizer.BuildBalanceShift(0.015, 0, 0.011));
            Assert.Equal("lutrgb=g=val+round(-0.07*maxval)", SceneColorHarmonizer.BuildBalanceShift(0, -0.1, 0));
            Assert.Equal("lutrgb=r=val+round(0.0056*maxval):g=val+round(-0.0056*maxval):b=val+round(0.07*maxval)", SceneColorHarmonizer.BuildBalanceShift(0.008, -0.008, 0.1));
            Assert.DoesNotContain(',', SceneColorHarmonizer.BuildBalanceShift(-0.037, 0.021, 0.099));   // 필터 그래프 이스케이프 불필요
            Assert.Equal(0.7m, SceneColorHarmonizer.ColorBalanceShiftScale);
        }
        finally { CultureInfo.CurrentCulture = saved; }
    }

    [Fact]
    public void Harmonize_NeverEmitsColorbalance_AndClipGraphCarriesLutrgbBeforeFinishChain()
    {
        static SceneToneStats S(double r, double g, double b) => new((0.2126 * r + 0.7152 * g + 0.0722 * b) / 255, 0.2, r / 255, g / 255, b / 255, (Math.Max(r, Math.Max(g, b)) - Math.Min(r, Math.Min(g, b))) / 255);
        var filters = SceneColorHarmonizer.Harmonize([S(150, 120, 100), S(150, 120, 100), S(170, 110, 90), S(120, 125, 160)]);
        var any = false;
        foreach (var f in filters)
        {
            if (f is null) continue;
            Assert.DoesNotContain("colorbalance", f, StringComparison.Ordinal);
            any |= f.Contains("lutrgb=", StringComparison.Ordinal);
        }
        Assert.True(any, "색 편차 컷에 lutrgb 이동이 없음");

        var tone = SceneColorHarmonizer.BuildFilter(new SceneToneCorrection(1, 0.92, 0.88, 0.015, 0, 0.011))!;
        var args = PhotoStoryComposer.BuildStillClipArgs("p.jpg", "zoom_in", 3, 1280, 720, true, "o.mp4", PhotoStoryRenderProfile.Fast, false, SubjectFocalPoint.Center, tone)!;
        var g = args[Array.IndexOf(args, "-filter_complex") + 1];
        Assert.Contains(",eq=contrast=0.92:saturation=0.88,lutrgb=r=val+round(0.0105*maxval):b=val+round(0.0077*maxval)," + StoryboardStitchService.GradingFilter, g);
        Assert.DoesNotContain("colorbalance", g, StringComparison.Ordinal);
    }

    // ───────────── ② 실 ffmpeg — 종전 colorbalance 와 비트 동일 ─────────────

    /// <summary>
    /// 하모나이저 값 범위(±<see cref="SceneColorHarmonizer.MaxBalance"/>) 전반 · 불감대 경계에서 종전 <c>colorbalance</c> 와 <c>lutrgb</c> 가
    /// 컷 그래프 문맥(yuv420p → 톤 eq → 색 균형 → [S-커브 · 비네팅] → 밴딩 제거 → yuv420p)에서 프레임 MD5 까지 같다. 시네마틱 색보정 ON/OFF 둘 다.
    /// </summary>
    [Fact]
    public async Task RealFfmpeg_LutrgbShift_IsBitIdenticalToLegacyColorbalance_InCutContext()
    {
        var ff = Ffmpeg();
        if (ff is null) return;
        var values = new List<double> { -0.1, -0.099, -0.051, -0.008, 0.008, 0.013, 0.037, 0.064, 0.1 };
        for (var n = -90; n <= 90; n += 15) values.Add(n / 1000.0);
        var checkedRuns = 0;
        foreach (var grade in new[] { true, false })
            foreach (var v in values)
            {
                double r = v, g = Math.Round(-v * 0.6, 3), b = Math.Round(v * 0.45, 3);
                var tail = (grade ? "," + StoryboardStitchService.GradingFilter : "") + "," + FFmpegVideoStitchService.DebandFilter + ",format=yuv420p";
                async Task<string> Md5(string balance)
                {
                    var res = await RunAsync(ff, ["-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "testsrc2=size=320x180:rate=24,hue=h=50", "-frames:v", "3",
                                                  "-vf", "format=yuv420p,eq=contrast=0.92:saturation=0.88," + balance + tail, "-f", "framemd5", "-"]);
                    Assert.True(res.Code == 0, res.Err);
                    return res.Out;
                }
                var legacy = await Md5(LegacyColorbalance(r, g, b));
                Assert.Equal(legacy, await Md5(SceneColorHarmonizer.BuildBalanceShift(r, g, b)));
                checkedRuns++;
            }
        Assert.Equal(2 * 22, checkedRuns);
    }

    // ───────────── ③ 스틸 업스케일 마감 — 8차 실측 후 종전 유지 ─────────────

    [Fact]
    public void StillUpscaleTail_StaysLanczosThen1080pCas050_AfterEighthPassMeasurement()
    {
        Assert.Equal("cas=strength=0.50", PhotoStoryComposer.StillUpscaleSharpenFilter);
        var look = new PhotoStoryLook(true, true, FilmTexture: false, LightLeak: false);
        var (w, h) = PhotoStoryRenderProfile.Fast.Size(false);
        Assert.Equal(",scale=1920:1080:flags=lanczos,cas=strength=0.50", PhotoStoryComposer.BuildUpscaleTail(PhotoStoryRenderProfile.Fast, w, h, look, stillPhoto: true));
    }
}
