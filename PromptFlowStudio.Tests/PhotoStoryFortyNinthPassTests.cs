using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;
using PromptFlowStudio.Services.Render;
using Xunit;
using Xunit.Abstractions;

namespace PromptFlowStudio.Tests;

/// <summary>
/// 📐 49차 — 세로 사진 프레이밍(B축). 45차 평가 p1 · p2 의 3:4 세로 사진은 가로 16:9 캔버스에서 사진 띠가 화면 폭의 42%뿐이고 58%가 흐린 배경이었다.
/// 제품 렌더 경로(<see cref="PhotoStoryComposer.PortraitFitScaleFor"/>)가 세로 사진 컷만 띠를 <see cref="PhotoStoryComposer.PortraitFitScale"/> 배로 키우고 높이를 피사체 기준으로 자른다.
/// 사진 체인 · 깊이 마스크 체인 · 모션 고정점이 같은 기하를 쓰고(마스크 경계 = 피사체), 가로 사진 · 비율 불명 · 채움 · 미니멀 원본형 · 세로 출력 · 다른 호출자는 종전 인자와 문자열까지 같다(그 컷 캐시 키 유지).
/// </summary>
[Trait("Category", "FastUnit")]
public sealed class PhotoStoryFortyNinthPassTests : IDisposable
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pfs_p49_" + Guid.NewGuid().ToString("N"));
    private readonly ITestOutputHelper _output;

    public PhotoStoryFortyNinthPassTests(ITestOutputHelper output)
    {
        _output = output;
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static string Graph(string[] args) => args[Array.IndexOf(args, "-filter_complex") + 1];

    private static readonly SubjectFocalPoint Portrait = new(0.3, 0.2, 0.75, 0.9);   // 3:4 세로 사진 · 위쪽 피사체

    private static PhotoStoryProject Project(PhotoStoryStylePreset preset)
    {
        var p = new PhotoStoryProject();
        p.Cards.Add(new PhotoStoryCard { ImagePath = "p49.jpg", DurationSec = 3.0 });
        PhotoStoryStylePresets.Apply(p, preset);
        return p;
    }

    // ───────────── 1. 적용 범위 ─────────────

    [Fact]
    public void PortraitFitScaleFor_PortraitPhotoOnLandscapeCanvas_ExceptFillMinimalVerticalAndUnknown()
    {
        var cf = Project(PhotoStoryStylePreset.DynamicCf);
        Assert.Equal(PhotoStoryComposer.PortraitFitScale, PhotoStoryComposer.PortraitFitScaleFor(cf, Portrait, 1920, 1080));
        Assert.Equal(PhotoStoryComposer.PortraitFitScale, PhotoStoryComposer.PortraitFitScaleFor(cf, Portrait, 1280, 720));    // ⚡ 고속 컷(720p 연산)
        Assert.Equal(PhotoStoryComposer.PortraitFitScale, PhotoStoryComposer.PortraitFitScaleFor(cf, Portrait, 854, 480));     // ⚡ 프리뷰 = 본 렌더와 같은 프레이밍
        Assert.Equal(PhotoStoryComposer.PortraitFitScale, PhotoStoryComposer.PortraitFitScaleFor(Project(PhotoStoryStylePreset.CorporateTrust), Portrait, 1920, 1080));
        var custom = Project(PhotoStoryStylePreset.DynamicCf);
        custom.HighlightBloom = false;
        Assert.Equal(PhotoStoryStylePreset.Custom, PhotoStoryStylePresets.Detect(custom));
        Assert.Equal(PhotoStoryComposer.PortraitFitScale, PhotoStoryComposer.PortraitFitScaleFor(custom, Portrait, 1920, 1080));
        Assert.Equal(1.25, PhotoStoryComposer.PortraitFitScale);

        Assert.Equal(1.0, PhotoStoryComposer.PortraitFitScaleFor(Project(PhotoStoryStylePreset.MinimalOriginal), Portrait, 1920, 1080));   // 원본 그대로
        var fill = Project(PhotoStoryStylePreset.DynamicCf);
        fill.FillFrame = true;
        Assert.Equal(1.0, PhotoStoryComposer.PortraitFitScaleFor(fill, Portrait, 1920, 1080));                                            // 화면 채움은 이미 꽉 참
        Assert.Equal(1.0, PhotoStoryComposer.PortraitFitScaleFor(cf, Portrait, 1080, 1920));                                              // 세로 출력
        foreach (var aspect in new[] { 4 / 3.0, 1.0, 16 / 9.0, 0.0, double.NaN })                                                         // 가로 · 정사각 · 비율 불명
            Assert.Equal(1.0, PhotoStoryComposer.PortraitFitScaleFor(cf, Portrait with { Aspect = aspect }, 1920, 1080));
        Assert.Equal(1.0, PhotoStoryComposer.PortraitFitScaleFor(cf, SubjectFocalPoint.Center, 1920, 1080));                               // 분석 끔 · 실패
    }

    // ───────────── 2. 사진 체인 · 깊이 마스크 체인 · 고정점 = 같은 기하 ─────────────

    [Fact]
    public void FitChain_ScaleOneOrFill_IsLegacyString_PortraitBandScalesAndCropsForegroundOnly()
    {
        var legacy = PhotoStoryComposer.BuildFitChain(1920, 1080, 2, false, 0.3, 0.2, null);
        Assert.Equal(legacy, PhotoStoryComposer.BuildFitChain(1920, 1080, 2, false, 0.3, 0.2, null, 1.0));
        Assert.Equal(legacy, PhotoStoryComposer.BuildFitChain(1920, 1080, 2, false, 0.3, 0.2, null, double.NaN));
        Assert.Equal(legacy, PhotoStoryComposer.BuildFitChain(1920, 1080, 2, false, 0.3, 0.2, null, 0.9));
        Assert.Equal(PhotoStoryComposer.BuildFitChain(1920, 1080, 2, true, 0.3, 0.2, null), PhotoStoryComposer.BuildFitChain(1920, 1080, 2, true, 0.3, 0.2, null, 1.25));
        Assert.Equal(PhotoStoryComposer.BuildStillFitChain(1920, 1080), PhotoStoryComposer.BuildFitChain(1920, 1080, PhotoStoryComposer.SupersampleFactor, false, 0.5, 0.5, null));

        var band = PhotoStoryComposer.BuildFitChain(1920, 1080, 2, false, 0.3, 0.2, null, 1.25);
        Assert.Contains("[psf]scale=3840:2700:force_original_aspect_ratio=decrease:force_divisible_by=2:flags=lanczos:out_range=tv,crop=w=iw:h='min(ih,2160)':x=0:y='clip(ih*0.2-oh/2,0,ih-oh)'[psfg];", band);
        var fgAt = band.IndexOf("[psf]scale", StringComparison.Ordinal);
        Assert.Equal(legacy[..legacy.IndexOf("[psf]scale", StringComparison.Ordinal)], band[..fgAt]);                       // 흐린 배경 그대로
        Assert.EndsWith("[psfg];[psbg][psfg]overlay=(W-w)/2:(H-h)/2,setsar=1", band);                                       // 가운데 합성 그대로
        Assert.Equal(2700, PhotoStoryComposer.PortraitBandHeight(2160, 1.25));
        Assert.Equal(1350, PhotoStoryComposer.PortraitBandHeight(1080, 1.25));
        Assert.Equal(900, PhotoStoryComposer.PortraitBandHeight(720, 1.25));
    }

    [Fact]
    public void DepthMaskChain_PortraitBand_SameScaleRatioAndSameCropAsPhotoChain()
    {
        var legacy = DepthMaskChain.Build("d.png", 1920, 1080, false, 0.3, 0.2, null);
        Assert.Equal(legacy, DepthMaskChain.Build("d.png", 1920, 1080, false, 0.3, 0.2, null, 1.0));
        Assert.Equal(DepthMaskChain.Build("d.png", 1920, 1080, true, 0.3, 0.2, null), DepthMaskChain.Build("d.png", 1920, 1080, true, 0.3, 0.2, null, 1.25));

        var mask = DepthMaskChain.Build("d.png", 1920, 1080, false, 0.3, 0.2, null, 1.25);
        Assert.EndsWith("scale=1920:1350:force_original_aspect_ratio=decrease:force_divisible_by=2:flags=bilinear,crop=w=iw:h='min(ih,1080)':x=0:y='clip(ih*0.2-oh/2,0,ih-oh)',pad=1920:1080:(ow-iw)/2:(oh-ih)/2:color=black,setsar=1", mask);
        Assert.True(MotionFilterCompiler.IsSafeDepthMaskChain(mask));                                                       // 이중 레이어 그래프에 그대로 실린다
        var photo = PhotoStoryComposer.BuildFitChain(1920, 1080, 2, false, 0.3, 0.2, null, 1.25);
        const string sameY = "y='clip(ih*0.2-oh/2,0,ih-oh)'";
        Assert.Contains(sameY, mask);
        Assert.Contains(sameY, photo);
        Assert.Equal(PhotoStoryComposer.PortraitBandHeight(2160, 1.25) / 2160.0, PhotoStoryComposer.PortraitBandHeight(1080, 1.25) / 1080.0, 9);   // 같은 배율
    }

    [Fact]
    public void MapToCanvas_PortraitBand_MatchesCropExpression_AndScaleOneIsLegacy()
    {
        foreach (var f in new[] { Portrait, Portrait with { X = 0.9, Y = 0.3, Aspect = 9 / 16.0 }, new SubjectFocalPoint(0.4, 0.7, 1.5, 0.9) })
            Assert.Equal(ImageFocalPointAnalyzer.MapToCanvas(f, 1920, 1080, false), ImageFocalPointAnalyzer.MapToCanvas(f, 1920, 1080, false, 1.0));
        Assert.Equal(ImageFocalPointAnalyzer.MapToCanvas(Portrait, 1920, 1080, true), ImageFocalPointAnalyzer.MapToCanvas(Portrait, 1920, 1080, true, 1.25));

        // 가로: 띠 폭 = 1.25 ÷ ratio → 정중앙에서 1.25배 멀어진다
        var ratio = (16 / 9.0) / 0.75;
        var p = ImageFocalPointAnalyzer.MapToCanvas(Portrait with { Y = 0.5 }, 1920, 1080, false, 1.25);
        Assert.Equal(Math.Round(0.5 + (0.3 - 0.5) * 1.25 / ratio, 4), p.X, 9);
        Assert.Equal(0.5, p.Y, 9);
        // 세로: 창 안 피사체 좌표 — 창이 움직일 수 있으면 한가운데, 위/아래 끝이면 그쪽에 남는다(안전 여백 제한)
        Assert.Equal(0.5, ImageFocalPointAnalyzer.MapToCanvas(Portrait with { Y = 0.45 }, 1920, 1080, false, 1.25).Y, 9);
        Assert.Equal(0.5, ImageFocalPointAnalyzer.MapToCanvas(Portrait with { Y = 0.6 }, 1920, 1080, false, 1.25).Y, 9);
        Assert.Equal(ImageFocalPointAnalyzer.SafeMargin, ImageFocalPointAnalyzer.MapToCanvas(Portrait with { Y = 0.1 }, 1920, 1080, false, 1.25).Y, 9);
        Assert.Equal(0.25 * 1.25, ImageFocalPointAnalyzer.MapToCanvas(Portrait with { Y = 0.25 }, 1920, 1080, false, 1.25).Y, 4);   // 창 맨 위(오프셋 0)

        // ffmpeg 크롭 식 clip(ih*fy-oh/2,0,ih-oh) 의 오프셋 ÷ (ih−oh) = C# CoverCropFraction (ih 2700 · oh 2160)
        for (var fy = 0.0; fy <= 1.0001; fy += 0.05)
            Assert.Equal(Math.Clamp(2700 * fy - 1080, 0, 540) / 540, ImageFocalPointAnalyzer.CoverCropFraction(fy, 2700 / 2160.0), 9);
    }

    [Fact]
    public void StillClipArgs_ScaleOneIsLegacy_PortraitBandMovesAnchorAndDepthMaskTogether()
    {
        var look = PhotoStoryLook.From(Project(PhotoStoryStylePreset.DynamicCf));
        Assert.True(look.DualLayer);
        var profile = PhotoStoryRenderProfile.Master;
        string[]? Args(string key, double scale) => PhotoStoryComposer.BuildStillClipArgs("a.jpg", key, 3.0, 1920, 1080, true, "o.mp4", profile, false, Portrait, null, look, "d.png", CutEase.None, scale);
        foreach (var key in new[] { "zoom_in", "orbit", "parallax", "overshoot" })
            Assert.Equal(PhotoStoryComposer.BuildStillClipArgs("a.jpg", key, 3.0, 1920, 1080, true, "o.mp4", profile, false, Portrait, null, look, "d.png", CutEase.None), Args(key, 1.0));

        // 줌인(기본 룩 — 핸드헬드 항 없음) — 고정점 = 띠 배율을 반영한 캔버스 좌표
        var zoom = Graph(PhotoStoryComposer.BuildStillClipArgs("a.jpg", "zoom_in", 3.0, 1920, 1080, true, "o.mp4", profile, false, Portrait, null, PhotoStoryLook.Classic, null, CutEase.None, 1.25)!);
        var (mx, my) = ImageFocalPointAnalyzer.MapToCanvas(Portrait, 1920, 1080, false, 1.25);
        Assert.Contains("x='(iw-iw/zoom)*" + mx.ToString("0.#####", Inv) + "':y='(ih-ih/zoom)*" + my.ToString("0.#####", Inv) + "'", zoom);
        Assert.NotEqual(ImageFocalPointAnalyzer.MapToCanvas(Portrait, 1920, 1080, false), (mx, my));
        Assert.Contains("[psf]scale=3840:2700:", zoom);

        // 오빗(이중 레이어) — 깊이 마스크가 사진과 같은 배율 · 크롭으로 놓인다
        var orbit = Graph(Args("orbit", 1.25)!);
        Assert.Contains("[psf]scale=3840:2700:force_original_aspect_ratio=decrease:force_divisible_by=2:flags=lanczos:out_range=tv,crop=w=iw:h='min(ih,2160)':x=0:y='clip(ih*0.2-oh/2,0,ih-oh)'", orbit);
        Assert.Contains("scale=1920:1350:force_original_aspect_ratio=decrease:force_divisible_by=2:flags=bilinear,crop=w=iw:h='min(ih,1080)':x=0:y='clip(ih*0.2-oh/2,0,ih-oh)',pad=1920:1080", orbit);
        // 채움이면 배율을 줘도 종전(채움 체인 · 채움 마스크)
        Assert.Equal(PhotoStoryComposer.BuildStillClipArgs("a.jpg", "orbit", 3.0, 1920, 1080, true, "o.mp4", profile, true, Portrait, null, look, "d.png", CutEase.None),
                     PhotoStoryComposer.BuildStillClipArgs("a.jpg", "orbit", 3.0, 1920, 1080, true, "o.mp4", profile, true, Portrait, null, look, "d.png", CutEase.None, 1.25));
    }

    // ───────────── 3. 실 ffmpeg — 사진 띠와 깊이 마스크 띠가 같은 화소를 덮는다(opt-in · PFS_FFMPEG) ─────────────

    private static async Task<int> RunAsync(string exe, IReadOnlyList<string> args)
    {
        var psi = new ProcessStartInfo(exe) { UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true, CreateNoWindow = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var o = p.StandardOutput.ReadToEndAsync();
        var e = p.StandardError.ReadToEndAsync();
        await p.WaitForExitAsync();
        await o;
        await e;
        return p.ExitCode;
    }

    private async Task<byte[]> RenderGrayAsync(string ff, string? input, string chain, string name)
    {
        var raw = Path.Combine(_dir, name + ".raw");
        var args = new List<string> { "-y", "-hide_banner", "-loglevel", "error" };
        if (input is not null) { args.Add("-i"); args.Add(input); }
        args.AddRange(["-filter_complex", chain + ",format=gray", "-frames:v", "1", "-f", "rawvideo", "-pix_fmt", "gray", raw]);
        Assert.Equal(0, await RunAsync(ff, args));
        return await File.ReadAllBytesAsync(raw);
    }

    // 960x540 한 줄(row)에서 문턱보다 밝은 열 수 · 가운데 열(480)에서 위에서부터 처음 문턱을 넘는 행
    private static int BandWidth(byte[] px, int row, double threshold)
    {
        var n = 0;
        for (var x = 0; x < 960; x++) if (px[row * 960 + x] > threshold) n++;
        return n;
    }

    private static int StepRow(byte[] px, double threshold)
    {
        for (var y = 0; y < 540; y++) if (px[y * 960 + 480] > threshold) return y;
        return -1;
    }

    [Fact]
    public async Task RealFfmpeg_PortraitBand_PhotoAndDepthMaskCoverTheSamePixels()
    {
        var ff = Environment.GetEnvironmentVariable("PFS_FFMPEG");
        if (string.IsNullOrWhiteSpace(ff) || !File.Exists(ff)) return;   // opt-in
        var white = Path.Combine(_dir, "white.png");
        var step = Path.Combine(_dir, "step.png");   // 3:4 세로 · 위 절반 검정 / 아래 절반 흰색(원본 400행에서 바뀜)
        Assert.Equal(0, await RunAsync(ff, ["-y", "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "color=c=white:s=600x800", "-frames:v", "1", white]));
        Assert.Equal(0, await RunAsync(ff, ["-y", "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "color=c=black:s=600x800", "-vf", "drawbox=x=0:y=400:w=600:h=400:color=white:t=fill", "-frames:v", "1", step]));

        // 띠 폭 — 흰 사진: 띠 vs 흐린 배경(밝기 −0.06) · 흰 깊이 맵: 띠(255) vs 검은 여백(0)
        var bands = new List<(double Scale, int Photo, int Mask)>();
        foreach (var scale in new[] { 1.0, 1.25 })
        {
            var photo = await RenderGrayAsync(ff, white, PhotoStoryComposer.BuildFitChain(960, 540, 1, false, 0.5, 0.5, null, scale), "photo_w_" + scale.ToString("0.00", Inv));
            var mask = await RenderGrayAsync(ff, null, DepthMaskChain.Build(white, 960, 540, false, 0.5, 0.5, null, scale), "mask_w_" + scale.ToString("0.00", Inv));
            bands.Add((scale, BandWidth(photo, 270, (photo[270 * 960] + photo[270 * 960 + 480]) / 2.0), BandWidth(mask, 270, 127.5)));
            _output.WriteLine("band " + scale.ToString("0.00", Inv) + ": photo " + bands[^1].Photo.ToString(Inv) + " mask " + bands[^1].Mask.ToString(Inv)
                              + " (bg " + photo[270 * 960].ToString(Inv) + " fg " + photo[270 * 960 + 480].ToString(Inv) + ")");
        }
        // 세로 크롭 — 원본 400행 경계가 출력 몇 행에 오는지(가운데 열): 사진 체인 = 깊이 마스크 체인
        var steps = new List<(double Fy, int Photo, int Mask)>();
        foreach (var fy in new[] { 0.2, 0.5, 0.8 })
        {
            var photo = await RenderGrayAsync(ff, step, PhotoStoryComposer.BuildFitChain(960, 540, 1, false, 0.5, fy, null, 1.25), "photo_s_" + fy.ToString("0.0", Inv));
            var mask = await RenderGrayAsync(ff, null, DepthMaskChain.Build(step, 960, 540, false, 0.5, fy, null, 1.25), "mask_s_" + fy.ToString("0.0", Inv));
            steps.Add((fy, StepRow(photo, (photo[480] + photo[539 * 960 + 480]) / 2.0), StepRow(mask, 127.5)));
            _output.WriteLine("step fy " + fy.ToString("0.0", Inv) + ": photo " + steps[^1].Photo.ToString(Inv) + " mask " + steps[^1].Mask.ToString(Inv));
        }

        foreach (var b in bands) Assert.InRange(Math.Abs(b.Photo - b.Mask), 0, 2);
        foreach (var s in steps) Assert.InRange(Math.Abs(s.Photo - s.Mask), 0, 1);
        // 첫 측정 실행 값 — 960 폭의 405 px(42.2%) → 506 px(52.7%) · 경계 행 337(피사체 위 = 창 맨 위) / 203(피사체 아래 = 창 맨 아래)
        Assert.Equal(405, bands[0].Photo);
        Assert.Equal(506, bands[1].Photo);
        Assert.Equal(337, steps[0].Photo);
        Assert.Equal(203, steps[2].Photo);
    }
}
