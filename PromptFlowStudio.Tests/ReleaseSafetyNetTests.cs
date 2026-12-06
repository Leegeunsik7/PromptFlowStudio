using System.Diagnostics;
using System.Globalization;
using PromptFlowStudio.Services.Engines;
using PromptFlowStudio.Services.Render;

namespace PromptFlowStudio.Tests;

/// <summary>
/// 🛡️ 상용 배포 전 실전 안전장치 — 🎵 BGM 루프 + 아웃트로 실측 길이 정렬 · 🚀 원클릭 런처 · 🎬 실제 ffmpeg 마스터링 합본 실측.
/// </summary>
public sealed class ReleaseSafetyNetTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pfs_safetynet_" + Guid.NewGuid().ToString("N"));

    public ReleaseSafetyNetTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private (StitchCut[] Cuts, string Bgm) FakeInputs()
    {
        var c1 = Path.Combine(_dir, "s1.mp4"); File.WriteAllText(c1, "v1");
        var c2 = Path.Combine(_dir, "s2.mp4"); File.WriteAllText(c2, "v2");
        var bgm = Path.Combine(_dir, "bgm.wav"); File.WriteAllBytes(bgm, new byte[2048]);
        return (new[] { new StitchCut(c1, 5, null, "하나"), new StitchCut(c2, 5, null, "둘") }, bgm);
    }

    private FFmpegVideoStitchService FakeSvc(List<string[]> calls, FFmpegVideoStitchService.FfmpegDurationProber prober) => new(() => "ffmpeg", (_, a, _) =>
    {
        var arr = a.ToArray();
        calls.Add(arr);
        File.WriteAllText(arr[^1], "out");
        return Task.FromResult(true);
    }, (_, _, _) => Task.FromResult<StitchProbe?>(new StitchProbe(1920, 1080, false, 30)))
    {
        SubtitleFontResolver = () => null, OutroFontResolver = () => null,
        BrandOutroProvider = () => new BrandOutro(null, "ANG", null),
        DurationProber = prober,
    };

    // ── 1. 🎵 BGM: -stream_loop -1 + 본편+1.5초 아웃트로 실측 길이 트림 + 마지막 1.5초 afade=t=out ──

    [Fact]
    [Trait("Category", "FastUnit")]
    public async Task BgmWithOutro_LoopsInfinitely_TrimsToMeasuredTotal_FadesLastOutroSeconds()
    {
        var (cuts, bgm) = FakeInputs();
        var calls = new List<string[]>();
        var output = Path.Combine(_dir, "full.mp4");
        // 컷 실측 = 계획(5초) · 아웃트로 덧붙인 최종본 실측 = 11.54초(인코더 프레임 반올림 등으로 계획 11.5초와 미세 차이)
        var svc = FakeSvc(calls, (_, path, _) => Task.FromResult<double?>(path == Path.GetFullPath(output) || path == output ? 11.54 : 5));

        var r = await svc.StitchCutsAsync(cuts, output, null, null, new StitchBgm(bgm, 40), burnSubtitles: false, videoFilter: null);

        Assert.True(r.Ok && r.BgmMixed, r.Message);
        var mix = calls.Single(a => a[^1].EndsWith(FFmpegVideoStitchService.BgmTempSuffix, StringComparison.Ordinal));
        var loop = Array.IndexOf(mix, "-stream_loop");
        Assert.True(loop >= 0, "BGM 입력에 -stream_loop 없음");
        Assert.Equal("-1", mix[loop + 1]);
        Assert.Equal(bgm, mix[loop + 3]);                                                 // -stream_loop -1 -i <bgm>
        Assert.Equal("11.54", mix[Array.IndexOf(mix, "-t") + 1]);                         // 실측 최종 길이로 절단
        var graph = mix[Array.IndexOf(mix, "-filter_complex") + 1];
        Assert.Contains("atrim=0:11.54", graph, StringComparison.Ordinal);
        Assert.Contains("afade=t=out:st=10.04:d=1.5", graph, StringComparison.Ordinal);    // 마지막 1.5초(아웃트로 구간) 페이드 아웃
        Assert.Contains("BGM 연장", r.Message, StringComparison.Ordinal);
    }

    [Theory]
    [Trait("Category", "FastUnit")]
    [InlineData(null)]     // 측정 실패
    [InlineData(0.0)]      // 0초
    [InlineData(40.0)]     // 이상치(계획 대비 2초 초과)
    public async Task BgmWithOutro_MeasurementFailureOrOutlier_FallsBackToPlannedTotal(double? measured)
    {
        var (cuts, bgm) = FakeInputs();
        var calls = new List<string[]>();
        var output = Path.Combine(_dir, "full_fb.mp4");
        var svc = FakeSvc(calls, (_, path, _) => Task.FromResult(path == Path.GetFullPath(output) || path == output ? measured : 5));

        var r = await svc.StitchCutsAsync(cuts, output, null, null, new StitchBgm(bgm, 40), burnSubtitles: false, videoFilter: null);

        Assert.True(r.BgmMixed, r.Message);
        var mix = calls.Single(a => a[^1].EndsWith(FFmpegVideoStitchService.BgmTempSuffix, StringComparison.Ordinal));
        Assert.Equal("11.5", mix[Array.IndexOf(mix, "-t") + 1]);                          // 10초 본편 + 1.5초 아웃트로
        Assert.Contains("afade=t=out:st=10:d=1.5", mix[Array.IndexOf(mix, "-filter_complex") + 1], StringComparison.Ordinal);
    }

    // ── 2. 🚀 원클릭 런처 ──

    [Fact]
    [Trait("Category", "FastUnit")]
    public void StartLauncherBat_RunsReleaseExe_OrBuildsReleaseThenRuns()
    {
        var root = FindRepoRoot();
        var bat = File.ReadAllText(Path.Combine(root, "Start_PromptFlowStudio.bat"));
        Assert.Contains(@"bin\Release\net8.0-windows\PromptFlowStudio.exe", bat, StringComparison.Ordinal);
        Assert.Contains("if exist \"%PFS_EXE%\" goto run", bat, StringComparison.Ordinal);                          // 빌드본 있으면 즉시 실행
        Assert.Contains("dotnet build \"%~dp0PromptFlowStudio\\PromptFlowStudio.csproj\" -c Release", bat, StringComparison.Ordinal);   // 없으면 Release 빌드
        Assert.Contains("if errorlevel 1", bat, StringComparison.Ordinal);                                           // 빌드 실패 시 실행 안 함
        Assert.Contains("start \"\" /D \"%PFS_DIR%\" \"%PFS_EXE%\"", bat, StringComparison.Ordinal);
        Assert.True(bat.IndexOf("dotnet build", StringComparison.Ordinal) < bat.IndexOf(":run", StringComparison.Ordinal), "빌드 → 실행 순서");
        Assert.DoesNotContain("\n", bat.Replace("\r\n", "", StringComparison.Ordinal), StringComparison.Ordinal);   // cmd 레이블/goto 안정성: CRLF 전용
    }

    private static string FindRepoRoot()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "Launcher.csproj"))) return d.FullName;
        throw new InvalidOperationException("레포 루트(Launcher.csproj) 미발견");
    }

    // ── 3. 🎬 실제 ffmpeg.exe 실측 — 무음 2컷 + 짧은 BGM(루프 필요) + 로고 아웃트로 + 자막 + 105% 크롭 + 1080p 색보정 ──

    private static string? Ffmpeg()
    {
        var p = CliPathResolver.GetExecutablePath("ffmpeg", "ffmpeg.exe");
        if (p is not null) return p;
        if (Environment.GetEnvironmentVariable("PFS_FFMPEG") is { Length: > 0 } env && File.Exists(env)) return env;
        var local = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PromptFlowStudio", "Tools", "ffmpeg", "bin", OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg");
        return File.Exists(local) ? local : null;
    }

    private static async Task<(int Code, string Out, string Err)> RunAsync(string exe, params string[] args)
    {
        var psi = new ProcessStartInfo(exe) { UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true, CreateNoWindow = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var o = p.StandardOutput.ReadToEndAsync();
        var e = p.StandardError.ReadToEndAsync();
        await p.WaitForExitAsync();
        return (p.ExitCode, await o, await e);
    }

    private static async Task MakeAsync(string ff, params string[] args)
    {
        var r = await RunAsync(ff, ["-y", "-hide_banner", "-loglevel", "error", .. args]);
        Assert.True(r.Code == 0, "테스트 소재 생성 실패: " + r.Err);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RealFfmpeg_ExtrasStitch_SubtitlesBgmOutroCropGrade_ProducesAvStreamsAndTotalDuration()
    {
        var ff = Ffmpeg();
        if (ff is null)
        {
            Assert.True(Environment.GetEnvironmentVariable("PFS_REQUIRE_FFMPEG") != "1", "PFS_REQUIRE_FFMPEG=1 인데 ffmpeg 미발견");
            return;
        }
        var probe = Path.Combine(Path.GetDirectoryName(ff)!, OperatingSystem.IsWindows() ? "ffprobe.exe" : "ffprobe");
        if (!File.Exists(probe))
        {
            Assert.True(Environment.GetEnvironmentVariable("PFS_REQUIRE_FFMPEG") != "1", "PFS_REQUIRE_FFMPEG=1 인데 ffprobe 미발견: " + probe);
            return;
        }

        var c1 = Path.Combine(_dir, "silent1.mp4");
        var c2 = Path.Combine(_dir, "silent2.mp4");
        var bgm = Path.Combine(_dir, "short_bgm.wav");
        var logo = Path.Combine(_dir, "logo_test.png");
        await MakeAsync(ff, "-f", "lavfi", "-i", "testsrc2=size=832x480:rate=24", "-t", "3", "-c:v", "libx264", "-pix_fmt", "yuv420p", "-an", c1);   // 무음 영상
        await MakeAsync(ff, "-f", "lavfi", "-i", "smptebars=size=832x480:rate=24", "-t", "3", "-c:v", "libx264", "-pix_fmt", "yuv420p", "-an", c2);
        await MakeAsync(ff, "-f", "lavfi", "-i", "sine=frequency=330:sample_rate=44100", "-t", "2", bgm);                                          // 총 7.5초보다 짧은 2초 BGM → 루프 필수
        await MakeAsync(ff, "-f", "lavfi", "-i", "color=c=0xFF6A00:s=256x256", "-frames:v", "1", logo);

        var cuts = new[] { new StitchCut(c1, 3, "p1") { Caption = "첫 번째 장면" }, new StitchCut(c2, 3, "p2") { Caption = "두 번째 장면" } };
        var master = new StoryboardStitchService(() => ff, null) { WatermarkCrop = true, Upscale1080 = true, CinematicGrading = true };
        var svc = new FFmpegVideoStitchService(() => ff, null) { BrandOutroProvider = () => new BrandOutro(logo, "PromptFlow", "Safety Net") };
        var output = Path.Combine(_dir, "extras_full.mp4");

        // Storyboard.TryStitchWithExtrasAsync 와 동일 호출: 자막 번인 + BGM + 마스터 필터(105% 크롭 · 1080p · 색보정 · 페이드) + 아웃트로
        var r = await svc.StitchCutsAsync(cuts, output, null, null, new StitchBgm(bgm, 40), burnSubtitles: true,
            master.BuildExtrasVideoFilter(FFmpegVideoStitchService.TotalDurationOf(cuts)));

        Assert.True(r.Ok, r.Message);
        Assert.False(r.IsVirtual, r.Message);
        Assert.True(r.BgmMixed, r.Message);
        Assert.True(r.SubtitlesBurned, r.Message);
        Assert.Contains("워터마크 크롭 105%", r.Message, StringComparison.Ordinal);
        Assert.Contains("시네마틱 마스터(1080p)", r.Message, StringComparison.Ordinal);
        Assert.Contains("브랜드 아웃트로 1.5초(BGM 연장·페이드아웃)", r.Message, StringComparison.Ordinal);
        Assert.True(new FileInfo(output).Length > 10_240, "결과 mp4 가 10KB 이하");

        var v = await RunAsync(probe, "-v", "error", "-select_streams", "v:0", "-show_entries", "stream=codec_name,width,height", "-of", "default=nw=1", output);
        Assert.Contains("codec_name=h264", v.Out, StringComparison.Ordinal);
        Assert.Contains("width=1920", v.Out, StringComparison.Ordinal);
        Assert.Contains("height=1080", v.Out, StringComparison.Ordinal);
        var a = await RunAsync(probe, "-v", "error", "-select_streams", "a:0", "-show_entries", "stream=codec_name,duration", "-of", "default=nw=1", output);
        Assert.Contains("codec_name=aac", a.Out, StringComparison.Ordinal);
        var fmt = await RunAsync(probe, "-v", "error", "-show_entries", "format=duration", "-of", "csv=p=0", output);
        var total = double.Parse(fmt.Out.Trim(), CultureInfo.InvariantCulture);
        Assert.InRange(total, 7.3, 7.8);                                                        // 6초 본편 + 1.5초 아웃트로
        var audioDur = double.Parse(a.Out.Split('\n').First(l => l.StartsWith("duration=", StringComparison.Ordinal))[9..].Trim(), CultureInfo.InvariantCulture);
        Assert.InRange(audioDur, total - 0.35, total + 0.1);                                   // 오디오가 영상 끝(아웃트로 포함)까지 이어짐

        // 2초 BGM 이 끊기지 않고 루프됨: 원본 길이 이후 구간(3~5초)도 유음
        var mid = await RunAsync(ff, "-hide_banner", "-ss", "3", "-t", "2", "-i", output, "-vn", "-af", "volumedetect", "-f", "null", "-");
        Assert.True(MeanVolumeDb(mid.Err) > -45, "BGM 루프 구간 무음: " + mid.Err);
        // 아웃트로 구간 중반(6.2~6.7초)도 BGM 지속, 마지막 0.2초는 페이드 아웃으로 감쇠
        var outro = await RunAsync(ff, "-hide_banner", "-ss", "6.2", "-t", "0.5", "-i", output, "-vn", "-af", "volumedetect", "-f", "null", "-");
        var tail = await RunAsync(ff, "-hide_banner", "-ss", (total - 0.2).ToString("0.###", CultureInfo.InvariantCulture), "-i", output, "-vn", "-af", "volumedetect", "-f", "null", "-");
        Assert.True(MeanVolumeDb(outro.Err) > -45, "아웃트로 구간 BGM 끊김: " + outro.Err);
        Assert.True(MeanVolumeDb(tail.Err) < MeanVolumeDb(outro.Err) - 6, "마지막 구간 페이드 아웃 미적용: " + tail.Err);
    }

    private static double MeanVolumeDb(string ffmpegStderr)
    {
        const string key = "mean_volume:";
        var i = ffmpegStderr.LastIndexOf(key, StringComparison.Ordinal);
        if (i < 0) return double.NegativeInfinity;
        var s = ffmpegStderr[(i + key.Length)..];
        var end = s.IndexOf(" dB", StringComparison.Ordinal);
        var num = (end < 0 ? s : s[..end]).Trim();
        return num == "-inf" ? double.NegativeInfinity : double.Parse(num, CultureInfo.InvariantCulture);
    }
}
