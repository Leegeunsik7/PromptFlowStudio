using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using PromptFlowStudio.Services.Engines;
using PromptFlowStudio.Services.Render;
using Xunit;

namespace PromptFlowStudio.Tests;

/// <summary>
/// 🛡 포토 스토리 10차 — 9차 기본값(720p cas 0.25 → lanczos 1080p · 💬 모션 자막 · ♻ 컷 캐시)과 납품 게이트 · 첫 실행 점검 배치의 정합 가드.
/// ① <c>Verify_Before_First_Run.bat</c> [4] 가 앱의 스틸 꼬리 필터와 같은 그래프를 점검하는지(문자열 동기화)
/// ② 컷 캐시 적중 재렌더에서 모션 자막 번인이 전부 실패하면 게이트가 '자막 번인 누락' 으로 잡고(영상은 보존), ASS 만 실패하면 SRT 폴백으로 통과.
/// </summary>
[Trait("Category", "FastUnit")]
public sealed class PhotoStoryTenthPassTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pfs_photostory_10th_" + Guid.NewGuid().ToString("N"));

    public PhotoStoryTenthPassTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    internal static string RepoRoot()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "PromptFlowStudio", "PromptFlowStudio.csproj"))) return d.FullName;
        throw new DirectoryNotFoundException("레포 루트");
    }

    /// <summary>앱 기본(고속 · 가로) 스틸 꼬리 그래프 — 선행 쉼표 제외.</summary>
    internal static string DefaultStillTail()
    {
        var look = new PhotoStoryLook(true, true, FilmTexture: false, LightLeak: false);
        var (w, h) = PhotoStoryRenderProfile.Fast.Size(false);
        return PhotoStoryComposer.BuildUpscaleTail(PhotoStoryRenderProfile.Fast, w, h, look, stillPhoto: true).TrimStart(',');
    }

    [Fact]
    public void VerifyBat_Step4_ChecksTheSameStillTailGraphTheAppRenders()
    {
        var bat = File.ReadAllText(Path.Combine(RepoRoot(), "Verify_Before_First_Run.bat"));
        var tail = DefaultStillTail();
        Assert.Equal(PhotoStoryComposer.StillPreUpscaleSharpenFilter + ",scale=1920:1080:flags=lanczos", tail);   // 전제 — 9차 기본값
        Assert.Contains("testsrc2=size=1280x720", bat);                                    // 연산 해상도 = 고속 프로파일 720p
        Assert.Contains("-vf \"" + tail + "\"", bat);                                      // 앱 그래프가 바뀌면 이 가드가 먼저 깨진다
        Assert.Contains("findstr /r /c:\" subtitles \"", bat);                             // 💬 모션 자막 = libass subtitles 필터
        Assert.Contains("[FAIL] 4. Still tail", bat);
        Assert.Contains("[WARN] 4. Still tail", bat);
        Assert.Contains("[OK  ] 4. Still tail", bat);
        var step4 = bat[bat.IndexOf("rem ---- [4]", StringComparison.Ordinal)..];
        Assert.Contains("set /a FAILS+=1", step4[..step4.IndexOf("[WARN] 4.", StringComparison.Ordinal)]);   // 필터 실패 = 렌더 불가 → FAIL 집계
    }

    private static bool IsClip(string[] a) => Path.GetFileName(a[^1]).StartsWith("photo_", StringComparison.Ordinal);
    private static bool IsBurn(string[] a) => a.Any(x => x.Contains("subtitles=", StringComparison.Ordinal));
    private static bool IsKineticBurn(string[] a) => a.Any(x => x.Contains("subtitles=", StringComparison.Ordinal) && x.Contains(FFmpegVideoStitchService.KineticAssSuffix, StringComparison.Ordinal));

    private static Func<BrandOutro?, FFmpegVideoStitchService> Stitcher(FfmpegRunner runner)
        => outro => new FFmpegVideoStitchService(() => "ffmpeg", runner, (_, _, _) => Task.FromResult<StitchProbe?>(new StitchProbe(1920, 1080, HasAudio: false, Fps: 24)))
        {
            StreamSpecProber = (_, _, _) => Task.FromResult<StitchStreamSpec?>(new StitchStreamSpec("h264", "yuv420p", null, 0, 0)),
            DurationProber = (_, _, _) => Task.FromResult<double?>(null),
            BrandOutroProvider = () => outro, OutroFontResolver = static () => null,
            SubtitlePostProcessorOverride = new PromptFlowStudio.Services.Export.SubtitlePostProcessor(Path.Combine(Path.GetTempPath(), "pfs_no_dict_" + Guid.NewGuid().ToString("N") + ".json")),
        };

    [Fact]
    public async Task Render_DefaultsUpscaleKineticCutCache_GateCatchesLostCaptionsOnCacheHit_AndAcceptsSrtFallback()
    {
        var cache = Path.Combine(_dir, "cutcache");
        var calls = new List<string[]>();
        Func<string[], bool>? fail = null;
        FfmpegRunner runner = (_, args, _) =>
        {
            var a = args.ToArray();
            lock (calls) calls.Add(a);
            if (fail?.Invoke(a) == true) return Task.FromResult(false);
            File.WriteAllText(a[^1], "out");
            return Task.FromResult(true);
        };
        var project = new PhotoStoryProject { Title = "10차", BrandOutro = false, TransitionSfx = false, AutoColorHarmonize = false, SubjectFraming = false };
        for (var i = 0; i < 3; i++)
        {
            var p = Path.Combine(_dir, "p" + i + ".jpg");
            File.WriteAllText(p, "img" + i);
            project.Cards.Add(new PhotoStoryCard { ImagePath = p, MotionKey = i == 1 ? "orbit" : "zoom_in", Caption = "컷 " + i });
        }
        Assert.True(project.KineticCaptions);                                                     // 전제 — 9차 기본값 그대로
        var profile = PhotoStoryRenderProfile.MasterFor(project);
        Assert.Same(PhotoStoryRenderProfile.Fast, profile);
        var want = PhotoStoryDeliveryGate.Expect(project, 1920, 1080, 0, _ => false).DurationSec;
        PhotoStoryService Service() => new(() => "ffmpeg", runner, Stitcher(runner))
        {
            CutCacheDir = cache,
            DeliveryProber = (_, _, _) => Task.FromResult<PhotoStoryDeliveryProbe?>(new PhotoStoryDeliveryProbe(1920, 1080, false, want)),
        };

        // ① 첫 렌더 — 720p cas → lanczos · 모션 자막 번인 · 실측 1080p → 납품 가능
        var r1 = await Service().RenderWithProfileAsync(project, Path.Combine(_dir, "o1", "s_full.mp4"), null, null, profile);
        Assert.True(r1.Ok, r1.Message);
        Assert.All(calls.Where(IsClip), a => Assert.Contains("," + DefaultStillTail() + ",", a[Array.IndexOf(a, "-filter_complex") + 1]));
        Assert.Contains(calls, IsKineticBurn);
        Assert.Contains("💬 모션 자막", r1.Message);
        Assert.True(r1.Delivery!.IsDeliverable, r1.Delivery.SummaryKo);
        Assert.True(r1.Delivery.Probed);

        // ② 자막만 바꾼 캐시 적중 재렌더 + 자막 번인 전부 실패(ASS · SRT) → 영상은 남고 게이트가 '자막 번인 누락'
        calls.Clear();
        foreach (var c in project.Cards) c.Caption = "수정 " + c.Caption;
        fail = IsBurn;
        var out2 = Path.Combine(_dir, "o2", "s_full.mp4");
        var r2 = await Service().RenderWithProfileAsync(project, out2, null, null, profile);
        Assert.True(r2.Ok, r2.Message);                                                          // 부분 구제
        Assert.True(File.Exists(out2));
        Assert.Empty(calls.Where(IsClip));                                                       // 컷 캐시 적중
        Assert.Contains("♻ 컷 캐시 3컷 재사용", r2.Message);
        Assert.Contains(calls, IsKineticBurn);                                                   // 모션 자막 먼저 시도
        Assert.Contains(calls, a => IsBurn(a) && !IsKineticBurn(a));                             // SRT 폴백도 시도
        Assert.Equal(PhotoStoryDeliveryIssue.SubtitlesMissing, r2.Delivery!.Issues);
        Assert.Contains("⚠ 납품 전 확인 필요 — 자막 번인 누락", r2.Message);

        // ③ 모션 자막(ASS)만 실패 → 고정 자막(SRT) 폴백 번인 → 납품 가능(오경보 없음)
        calls.Clear();
        foreach (var c in project.Cards) c.Caption = "재수정 " + c.Caption;
        fail = IsKineticBurn;
        var r3 = await Service().RenderWithProfileAsync(project, Path.Combine(_dir, "o3", "s_full.mp4"), null, null, profile);
        Assert.True(r3.Ok, r3.Message);
        Assert.Empty(calls.Where(IsClip));
        Assert.Contains("📝 자막 번인", r3.Message);
        Assert.DoesNotContain("💬 모션 자막", r3.Message);
        Assert.True(r3.Delivery!.IsDeliverable, r3.Delivery.SummaryKo);
    }
}

/// <summary>🔬 실 ffmpeg — 첫 실행 점검 배치 [4] 그래프가 실제로 1080p 1프레임을 내고, 모션 자막용 libass subtitles 필터가 있는지(없으면 생략 · <c>PFS_FFMPEG</c>).</summary>
[Collection("SerialHeavyFfmpeg")]
public sealed class PhotoStoryTenthPassRealFfmpegTests
{
    private static string? Ffmpeg()
    {
        if (Environment.GetEnvironmentVariable("PFS_FFMPEG") is { Length: > 0 } env && File.Exists(env)) return env;
        return CliPathResolver.GetExecutablePath("ffmpeg", "ffmpeg.exe");
    }

    private static async Task<(int Code, string Out, string Err)> Run(string exe, params string[] args)
    {
        var psi = new ProcessStartInfo(exe) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var so = p.StandardOutput.ReadToEndAsync();
        var se = p.StandardError.ReadToEndAsync();
        using var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(60));
        await p.WaitForExitAsync(cts.Token);
        return (p.ExitCode, await so, await se);
    }

    [Fact]
    public async Task RealFfmpeg_VerifyBatStep4Graph_Emits1080pFrame_AndLibassIsPresent()
    {
        var ff = Ffmpeg();
        if (ff is null || !File.Exists(Path.Combine(Path.GetDirectoryName(ff) ?? "", "ffprobe" + Path.GetExtension(ff)))) return;
        var dir = Path.Combine(Path.GetTempPath(), "pfs_10th_bat_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var png = Path.Combine(dir, "f.png");
            var r = await Run(ff, "-y", "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "testsrc2=size=1280x720:rate=30", "-frames:v", "1",
                        "-vf", PhotoStoryTenthPassTests.DefaultStillTail(), png);
            Assert.True(r.Code == 0, r.Err);
            var probe = await Run(Path.Combine(Path.GetDirectoryName(ff)!, "ffprobe.exe"), "-v", "error", "-select_streams", "v:0", "-show_entries", "stream=width,height", "-of", "csv=p=0", png);
            Assert.Equal("1920,1080", probe.Out.Trim());
            var filters = await Run(ff, "-hide_banner", "-filters");
            Assert.Contains(" subtitles ", filters.Out);                                           // 배치 [4] 의 findstr 패턴과 같은 모양
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
