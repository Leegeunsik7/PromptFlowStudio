using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using PromptFlowStudio.Services.Render;
using Xunit;

namespace PromptFlowStudio.Tests;

/// <summary>
/// ⚡ 포토 스토리 번인·중간 컷 고속화 — ① 시스템 폰트 폴더 fontsdir 생략(libass 폴더 전체 스캔 제거) ② NVENC 마스터 프리셋 p2
/// ③ 자막 번인이 확정일 때만 중간 컷 ultrafast · crf 16 · fastdecode ④ 컷 클립 프로브 선행(PrewarmClipProbes) 기본값.
/// </summary>
[Collection("SerialHeavyFfmpeg")]
public sealed class PhotoStoryBurnSpeedTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pfs_photostory_burn_" + Guid.NewGuid().ToString("N"));

    public PhotoStoryBurnSpeedTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    // ───────────── ① fontsdir ─────────────

    [Fact]
    public void NeedsFontsDir_SystemFontsFolder_False_OtherFolders_True()
    {
        const string sys = @"C:\Windows\Fonts";
        Assert.False(FFmpegVideoStitchService.NeedsFontsDir(@"C:\Windows\Fonts\malgun.ttf", sys));
        Assert.False(FFmpegVideoStitchService.NeedsFontsDir(@"c:\windows\FONTS\NanumGothic.ttf", sys + @"\"));   // 대소문자 · 끝 구분자 무시
        Assert.True(FFmpegVideoStitchService.NeedsFontsDir(@"D:\Tools\fonts\NanumGothic.ttf", sys));          // 동봉 폰트 폴더 = 종전대로
        Assert.True(FFmpegVideoStitchService.NeedsFontsDir(@"C:\Windows\Fonts\sub\x.ttf", sys));              // 하위 폴더는 시스템 폰트 아님
        Assert.True(FFmpegVideoStitchService.NeedsFontsDir(null, sys));
        Assert.True(FFmpegVideoStitchService.NeedsFontsDir(@"C:\Windows\Fonts\malgun.ttf", null));            // 시스템 폰트 폴더 불명(모바일) = 종전대로
        Assert.True(FFmpegVideoStitchService.NeedsFontsDir(@"C:\Windows\Fonts\malgun.ttf", ""));
    }

    [Fact]
    public void BurnArgs_WithoutFontsDir_KeepsStyleAndFamily_DefaultOverloadsUnchanged()
    {
        const string font = @"C:\Windows\Fonts\NanumGothic.ttf";
        var off = FFmpegVideoStitchService.BuildSubtitleBurnArgs(@"C:\o\v.mp4", @"C:\o\v.srt", font, @"C:\o\v.sub.mp4", fastPreview: false, fontsDir: false);
        var vf = off[Array.IndexOf(off, "-vf") + 1];
        Assert.DoesNotContain("fontsdir", vf);
        Assert.Contains(":force_style='FontName=NanumGothic,", vf);   // 패밀리는 폰트 파일명으로 그대로 고른다
        var on = FFmpegVideoStitchService.BuildSubtitleBurnArgs(@"C:\o\v.mp4", @"C:\o\v.srt", font, @"C:\o\v.sub.mp4", fastPreview: false);
        Assert.Contains(":fontsdir='C\\:/Windows/Fonts'", on[Array.IndexOf(on, "-vf") + 1]);   // 종전 오버로드 = 종전 인자

        var master = FFmpegVideoStitchService.BuildMasterBurnArgs("v.mp4", "gradfun", "s.ass", font, "o.mp4", fastPreview: false, fontsDir: false);
        var mvf = master[Array.IndexOf(master, "-vf") + 1];
        Assert.StartsWith("gradfun,subtitles=filename='s.ass':charenc=UTF-8", mvf);
        Assert.DoesNotContain("fontsdir", mvf);
        Assert.Contains("fontsdir", FFmpegVideoStitchService.BuildMasterBurnArgs("v.mp4", "gradfun", "s.ass", font, "o.mp4")[7]);
    }

    // ───────────── ② NVENC 마스터 프리셋 ─────────────

    [Fact]
    public void Nvenc_MasterPreset_IsP3_FastAndSlowMappingsUnchanged()
    {
        Assert.Equal("p3", GpuEncodeRunner.MasterPreset);   // 26차 p2 → p3(시간 동일 · SSIM/PSNR 소폭 ↑ 실측)
        Assert.Equal("p3", GpuEncodeRunner.MapPreset("veryfast"));
        Assert.Equal("p3", GpuEncodeRunner.MapPreset("fast"));
        Assert.Equal("p1", GpuEncodeRunner.MapPreset("ultrafast"));
        Assert.Equal("p6", GpuEncodeRunner.MapPreset("slow"));
        var burn = FFmpegVideoStitchService.BuildSubtitleBurnArgs("v.mp4", "s.srt", null, "o.mp4");
        var gpu = GpuEncodeRunner.RewriteForNvenc(burn)!;
        Assert.Equal("p3", gpu[Array.IndexOf(gpu, "-preset") + 1]);
        Assert.Equal("18", gpu[Array.IndexOf(gpu, "-cq") + 1]);   // 🛡 CQ 18 — 납품본 화질 p4 이상(얇은 자막 띠 · 어두운 계조)
        Assert.DoesNotContain("-spatial-aq", gpu);                  // spatial AQ 는 얇은 자막 외곽선 띠 SSIM 을 깎는다(실측)
        Assert.DoesNotContain("-rc-lookahead", gpu);                // lookahead 는 번인 +1초 이상 — p2 속도 유지
        Assert.Single(gpu, "-pix_fmt");                             // 픽셀 포맷 지정 1회(중복 변환 없음)
    }

    // ───────────── ③ 중간 컷 프로파일 ─────────────

    [Fact]
    public void AsIntermediate_SpeedFirstEncoding_KeepsResolutionAndUpscale_PreviewUnchanged()
    {
        var i = PhotoStoryRenderProfile.Fast.AsIntermediate();
        Assert.Equal(("ultrafast", 16, "fastdecode"), (i.Preset, i.Crf, i.Tune));
        Assert.Equal(PhotoStoryRenderProfile.Fast.Size(false), i.Size(false));
        Assert.Equal((1920, 1080), i.OutputSize(false));
        Assert.True(i.UpscaleMaster);
        Assert.Null(PhotoStoryRenderProfile.Fast.Tune);
        Assert.Equal(("veryfast", 17), (PhotoStoryRenderProfile.Fast.Preset, PhotoStoryRenderProfile.Fast.Crf));   // 원본 불변
        Assert.Same(PhotoStoryRenderProfile.Preview, PhotoStoryRenderProfile.Preview.AsIntermediate());

        var src = Path.Combine(_dir, "a.jpg");
        var plain = PhotoStoryComposer.BuildStillClipArgs(src, "zoom_in", 3.0, 1280, 720, true, "o.mp4", PhotoStoryRenderProfile.Fast, false, SubjectFocalPoint.Center)!;
        Assert.DoesNotContain("-tune", plain);
        var mid = PhotoStoryComposer.BuildStillClipArgs(src, "zoom_in", 3.0, 1280, 720, true, "o.mp4", i, false, SubjectFocalPoint.Center)!;
        var t = Array.IndexOf(mid, "-tune");
        Assert.True(t > Array.IndexOf(mid, "-preset") && t < Array.IndexOf(mid, "-crf"));
        Assert.Equal("fastdecode", mid[t + 1]);
        Assert.Equal("ultrafast", mid[Array.IndexOf(mid, "-preset") + 1]);
        Assert.Equal("16", mid[Array.IndexOf(mid, "-crf") + 1]);
        Assert.Equal(plain.Length + 2, mid.Length);   // 나머지 인자(그래프·프레임 수·규격)는 같다
        Assert.Equal(plain[Array.IndexOf(plain, "-filter_complex") + 1], mid[Array.IndexOf(mid, "-filter_complex") + 1]);
    }

    [Fact]
    public async Task Render_CaptionsBurned_CutsUseIntermediate_NoCaptionsOrOptOut_KeepStandard()
    {
        var calls = new List<string[]>();
        var project = Project(captions: true);
        var r = await new PhotoStoryService(() => "ffmpeg", Recorder(calls), Stitcher(Recorder(calls)))
            .RenderWithProfileAsync(project, Path.Combine(_dir, "o1", "s_full.mp4"), null, null, PhotoStoryRenderProfile.Fast);
        Assert.True(r.Ok, r.Message);
        Assert.Equal(3, calls.Count(IsClip));
        Assert.All(calls.Where(IsClip), a => Assert.Equal(("ultrafast", "16", "fastdecode"), (ValueAfter(a, "-preset"), ValueAfter(a, "-crf"), ValueAfter(a, "-tune"))));
        Assert.Contains(calls, a => a[^1].EndsWith(FFmpegVideoStitchService.SubtitleTempSuffix, StringComparison.Ordinal));   // 번인이 실제로 뒤따른다

        calls.Clear();   // 자막 없음 → 컷이 납품본에 그대로 복사되므로 종전 veryfast crf 17
        var r2 = await new PhotoStoryService(() => "ffmpeg", Recorder(calls), Stitcher(Recorder(calls)))
            .RenderWithProfileAsync(Project(captions: false), Path.Combine(_dir, "o2", "s_full.mp4"), null, null, PhotoStoryRenderProfile.Fast);
        Assert.True(r2.Ok, r2.Message);
        Assert.All(calls.Where(IsClip), a => Assert.Equal(("veryfast", "17"), (ValueAfter(a, "-preset"), ValueAfter(a, "-crf"))));
        Assert.All(calls.Where(IsClip), a => Assert.DoesNotContain("-tune", a));

        calls.Clear();   // 끄기 = 종전 인자
        var r3 = await new PhotoStoryService(() => "ffmpeg", Recorder(calls), Stitcher(Recorder(calls))) { IntermediateCutEncoding = false }
            .RenderWithProfileAsync(project, Path.Combine(_dir, "o3", "s_full.mp4"), null, null, PhotoStoryRenderProfile.Fast);
        Assert.True(r3.Ok, r3.Message);
        Assert.All(calls.Where(IsClip), a => Assert.Equal("veryfast", ValueAfter(a, "-preset")));

        calls.Clear();   // ⚡ 프리뷰는 자막이 있어도 프리뷰 인코딩 그대로
        var r4 = await new PhotoStoryService(() => "ffmpeg", Recorder(calls), Stitcher(Recorder(calls)))
            .RenderWithProfileAsync(project, Path.Combine(_dir, "o4", "s_preview.mp4"), null, null, PhotoStoryRenderProfile.Preview);
        Assert.True(r4.Ok, r4.Message);
        Assert.All(calls.Where(IsClip), a => Assert.Equal(PhotoStoryRenderProfile.Preview.Preset, ValueAfter(a, "-preset")));
        Assert.All(calls.Where(IsClip), a => Assert.DoesNotContain("-tune", a));
    }

    [Fact]
    public void PrewarmClipProbes_DefaultRunnerOnly()
    {
        Assert.True(new PhotoStoryService().PrewarmClipProbes);
        Assert.False(new PhotoStoryService(() => "ffmpeg", Recorder(new List<string[]>()), null).PrewarmClipProbes);   // 주입 실행기 = 프로세스 0회 유지
        Assert.True(new PhotoStoryService(() => "ffmpeg", Recorder(new List<string[]>()), null) { PrewarmClipProbes = true }.PrewarmClipProbes);
    }

    private PhotoStoryProject Project(bool captions)
    {
        var project = new PhotoStoryProject { Title = "번인", BrandOutro = false, TransitionSfx = false, AutoColorHarmonize = false, SubjectFraming = false };
        for (var i = 0; i < 3; i++)
        {
            var p = Path.Combine(_dir, "p" + i + ".jpg");
            File.WriteAllText(p, "img" + i);
            project.Cards.Add(new PhotoStoryCard { ImagePath = p, MotionKey = "zoom_in", Caption = captions ? "컷 " + i : "" });
        }
        return project;
    }

    private static string? ValueAfter(string[] a, string flag)
    {
        var i = Array.IndexOf(a, flag);
        return i >= 0 && i + 1 < a.Length ? a[i + 1] : null;
    }

    private static bool IsClip(string[] a) => Path.GetFileName(a[^1]).StartsWith("photo_", StringComparison.Ordinal);

    private static FfmpegRunner Recorder(List<string[]> calls) => (_, args, _) =>
    {
        var a = args.ToArray();
        lock (calls) calls.Add(a);
        File.WriteAllText(a[^1], "out");
        return Task.FromResult(true);
    };

    private static Func<BrandOutro?, FFmpegVideoStitchService> Stitcher(FfmpegRunner runner)
        => outro => new FFmpegVideoStitchService(() => "ffmpeg", runner, (_, _, _) => Task.FromResult<StitchProbe?>(new StitchProbe(1920, 1080, HasAudio: false, Fps: 24)))
        {
            StreamSpecProber = (_, _, _) => Task.FromResult<StitchStreamSpec?>(new StitchStreamSpec("h264", "yuv420p", null, 0, 0)),
            DurationProber = (_, _, _) => Task.FromResult<double?>(null),
            BrandOutroProvider = () => outro, OutroFontResolver = static () => null,
            SubtitleFontResolver = static () => null,
            SubtitlePostProcessorOverride = new PromptFlowStudio.Services.Export.SubtitlePostProcessor(Path.Combine(Path.GetTempPath(), "pfs_no_dict_" + Guid.NewGuid().ToString("N") + ".json")),
        };
}
