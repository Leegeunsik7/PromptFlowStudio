using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using PromptFlowStudio.Services.AI;
using PromptFlowStudio.Services.Engines;
using PromptFlowStudio.Services.Render;
using Xunit;

namespace PromptFlowStudio.Tests;

/// <summary>
/// 📸 포토 스토리 완성도 과제 — 실제 ffmpeg 실측(없으면 생략 · <c>PFS_FFMPEG</c> 로 경로 지정).
///   ▸ 🎬 0.3초 지점 실제 프레임 썸네일 · 🎙 무음/유음 판별 · 🎚 원본 오디오 4트랙 마스터(−14 LUFS) · 🎨 색감 통일 전후 휘도 편차.
/// 다중 프로세스 실측이라 병렬 풀 밖(<c>SerialHeavyFfmpeg</c>)에서 단독 실행한다.
/// </summary>
[Trait("Category", "FastUnit")]
[Collection("SerialHeavyFfmpeg")]
public sealed class PhotoStoryMasteryRealFfmpegTests : IDisposable
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pfs_photostory_mastery_real_" + Guid.NewGuid().ToString("N"));
    private readonly Xunit.Abstractions.ITestOutputHelper _output;

    public PhotoStoryMasteryRealFfmpegTests(Xunit.Abstractions.ITestOutputHelper output)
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

    private async Task<string> MakeAsync(string ff, string name, params string[] args)
    {
        var path = Path.Combine(_dir, name);
        var all = new List<string> { "-y", "-hide_banner", "-loglevel", "error" };
        all.AddRange(args);
        all.Add(path);
        var r = await RunAsync(ff, all.ToArray());
        Assert.True(r.Code == 0 && File.Exists(path), name + ": " + r.Err);
        return path;
    }

    /// <summary>출력 구간의 평균 음량(dBFS) — <paramref name="filter"/> 가 있으면 그 필터를 거친 뒤 측정.</summary>
    private static async Task<double> MeanVolumeAsync(string ff, string file, double start, double length, string? filter = null)
    {
        var af = filter is null ? "volumedetect" : filter + ",volumedetect";
        var r = await RunAsync(ff, "-hide_banner", "-nostats", "-ss", start.ToString("0.###", Inv), "-t", length.ToString("0.###", Inv), "-i", file, "-vn", "-af", af, "-f", "null", "-");
        var level = ClipAudioAnalyzer.ParseVolumeDetect(r.Err);
        Assert.True(level is not null, "volumedetect 출력 없음: " + r.Err);
        return level!.Value.MeanDb;
    }

    // ───────────── 🎬 썸네일 ─────────────

    [Fact]
    public async Task RealFfmpeg_VideoThumbnail_IsARealDecodedFrame_AndShortClipsFallBackToTheFirstFrame()
    {
        var ff = Ffmpeg();
        if (ff is null) return;
        var clip = await MakeAsync(ff, "thumb.mp4", "-f", "lavfi", "-i", "testsrc2=s=832x480:r=16:d=1.5", "-c:v", "libx264", "-pix_fmt", "yuv420p");
        var tiny = await MakeAsync(ff, "tiny.mp4", "-f", "lavfi", "-i", "smptebars=s=320x240:r=25:d=0.2", "-c:v", "libx264", "-pix_fmt", "yuv420p");

        foreach (var video in new[] { clip, tiny })
        {
            var uri = await VideoThumbnailExtractor.ExtractDataUriAsync(ff, video, null, _dir);
            Assert.NotNull(uri);
            Assert.StartsWith(VideoThumbnailExtractor.DataUriPrefix, uri);
            var jpeg = Convert.FromBase64String(uri[VideoThumbnailExtractor.DataUriPrefix.Length..]);
            Assert.True(jpeg.Length > 500 && jpeg[0] == 0xFF && jpeg[1] == 0xD8, "JPEG 아님");

            // 썸네일을 다시 디코딩 — 폭 240 · 검은 화면이 아닌 실제 프레임
            var jpgFile = Path.Combine(_dir, Path.GetFileNameWithoutExtension(video) + "_t.jpg");
            await File.WriteAllBytesAsync(jpgFile, jpeg);
            var gray = jpgFile + ".gray";
            var d = await RunAsync(ff, "-y", "-hide_banner", "-loglevel", "error", "-i", jpgFile, "-frames:v", "1", "-vf", "format=gray", "-f", "rawvideo", "-pix_fmt", "gray", gray);
            Assert.True(d.Code == 0, d.Err);
            var px = await File.ReadAllBytesAsync(gray);
            Assert.Equal(0, px.Length % 240);
            Assert.True(px.Average(v => (double)v) > 40, "썸네일이 비어 있음");
        }
        Assert.Empty(Directory.GetFiles(_dir, "*" + VideoThumbnailExtractor.TempSuffix));

        // 캐시 결선 — 실제 실행기로 뽑아 화면 렌더 경로(TryGetCached)에서 읽힌다
        var cached = await PromptFlowStudio.ViewModels.PhotoStoryThumbnailCache.GetOrCreateAsync(clip, () => ff);
        Assert.NotNull(cached);
        Assert.Equal(cached, PromptFlowStudio.ViewModels.PhotoStoryThumbnailCache.TryGetCached(clip));
    }

    // ───────────── 🎙 오디오 유무·유효 음량 ─────────────

    [Fact]
    public async Task RealFfmpeg_ClipAudioAnalyzer_TellsVoicedClipsFromSilentTracksAndNoAudio()
    {
        var ff = Ffmpeg();
        if (ff is null) return;
        var voiced = await MakeAsync(ff, "voiced.mp4", "-f", "lavfi", "-i", "testsrc=s=320x240:r=16:d=2", "-f", "lavfi", "-i", "sine=frequency=440:duration=2",
            "-c:v", "libx264", "-pix_fmt", "yuv420p", "-c:a", "aac", "-shortest");
        var silentTrack = await MakeAsync(ff, "silent_track.mp4", "-f", "lavfi", "-i", "testsrc=s=320x240:r=16:d=2", "-f", "lavfi", "-i", "anullsrc=r=44100:cl=stereo",
            "-c:v", "libx264", "-pix_fmt", "yuv420p", "-c:a", "aac", "-shortest");
        var noAudio = await MakeAsync(ff, "no_audio.mp4", "-f", "lavfi", "-i", "testsrc=s=320x240:r=16:d=2", "-c:v", "libx264", "-pix_fmt", "yuv420p", "-an");

        var v = await ClipAudioAnalyzer.AnalyzeFileAsync(ff, voiced, 2);
        Assert.NotNull(v);
        Assert.True(v.Value.IsAudible, "유음 클립이 무음으로 판정됨: " + v);
        Assert.InRange(v.Value.MeanDb, -30, -10);

        var s = await ClipAudioAnalyzer.AnalyzeFileAsync(ff, silentTrack, 2);
        Assert.NotNull(s);
        Assert.True(s.Value.HasAudio);
        Assert.False(s.Value.IsAudible, "무음 트랙이 유음으로 판정됨: " + s);

        Assert.Equal(ClipAudioLevel.None, await ClipAudioAnalyzer.AnalyzeFileAsync(ff, noAudio, 2));
        Assert.Null(await ClipAudioAnalyzer.AnalyzeFileAsync(ff, Path.Combine(_dir, "missing.mp4"), 2));
    }

    // ───────────── 🎚 원본 오디오 4트랙 마스터 ─────────────

    [Fact]
    [Trait("Speed", "Slow")]
    public async Task RealFfmpeg_Master_KeepsVoicedClipAudio_DropsSilentOnes_AndMixesWithDuckedBgmAndSfxAtMinus14Lufs()
    {
        var ff = Ffmpeg();
        if (ff is null) return;
        var s0 = await MakeAsync(ff, "m0.jpg", "-f", "lavfi", "-i", "testsrc2=s=1280x720", "-frames:v", "1");
        var s1 = await MakeAsync(ff, "m1.jpg", "-f", "lavfi", "-i", "smptebars=s=1280x720", "-frames:v", "1");
        // 880Hz 톤 = '나레이션/현장음' 대역 표지 · 무음 트랙 영상 = Wan 기본 출력
        var voiced = await MakeAsync(ff, "interview.mp4", "-f", "lavfi", "-i", "testsrc=s=832x480:r=16:d=3", "-f", "lavfi", "-i", "sine=frequency=880:duration=3",
            "-c:v", "libx264", "-pix_fmt", "yuv420p", "-c:a", "aac", "-shortest");
        var silent = await MakeAsync(ff, "wan_silent.mp4", "-f", "lavfi", "-i", "testsrc2=s=832x480:r=16:d=2", "-f", "lavfi", "-i", "anullsrc=r=44100:cl=stereo",
            "-c:v", "libx264", "-pix_fmt", "yuv420p", "-c:a", "aac", "-shortest");
        var bgm = await MakeAsync(ff, "bgm.wav", "-f", "lavfi", "-i", "aevalsrc='0.25*sin(2*PI*220*t)+0.15*sin(2*PI*330*t)':s=44100:d=12", "-ac", "2");
        var whoosh = await MakeAsync(ff, "whoosh.wav", "-f", "lavfi", "-i", "anoisesrc=d=0.5:c=pink:a=0.4", "-ac", "2");

        PhotoStoryProject Project(bool withMusic)
        {
            var p = new PhotoStoryProject { Title = "4트랙", BrandOutro = false, TransitionSfx = withMusic, AutoColorHarmonize = false, SubjectFraming = false, CinematicGrade = false };
            if (withMusic) { p.BgmId = BuiltInBgmLibraryService.LocalFileId; p.BgmPath = bgm; }
            p.Cards.Add(new PhotoStoryCard { ImagePath = s0, DurationSec = 2.0 });
            p.Cards.Add(new PhotoStoryCard { ImagePath = voiced, DurationSec = 3.0 });                                  // 2.0~5.0초 — 원본 오디오 유지
            p.Cards.Add(new PhotoStoryCard { ImagePath = silent, DurationSec = 2.0 });                                  // 무음 → 무시
            p.Cards.Add(new PhotoStoryCard { ImagePath = s1, DurationSec = 2.0, MotionKey = withMusic ? "whip_pan" : "zoom_out" });
            return p;
        }
        var service = new PhotoStoryService(() => ff, null, null);
        const string band = "bandpass=f=880:width_type=h:w=60";

        // ① BGM · 효과음 없음 — 원본 오디오 단독 마스터: 영상 컷 구간만 소리가 나고 나머지는 무음
        var soloDir = Path.Combine(_dir, "solo");
        var soloOut = Path.Combine(soloDir, "solo_full.mp4");
        var solo = await service.RenderAsync(Project(false), soloOut, null, null);
        Assert.True(solo.Ok, solo.Message);
        Assert.Contains("🎙 영상 원본 오디오 1컷 유지", solo.Message);
        Assert.True(solo.Delivery!.IsDeliverable, solo.Delivery.SummaryKo);
        Assert.True(solo.Delivery.Probed);
        var voicedLevel = await MeanVolumeAsync(ff, soloOut, 2.5, 2.0);
        var stillLevel = await MeanVolumeAsync(ff, soloOut, 0.2, 1.5);
        var silentClipLevel = await MeanVolumeAsync(ff, soloOut, 5.4, 1.4);
        _output.WriteLine("단독 — 유음 컷 " + voicedLevel.ToString("0.0", Inv) + "dB · 스틸 " + stillLevel.ToString("0.0", Inv) + "dB · 무음 영상 컷 " + silentClipLevel.ToString("0.0", Inv) + "dB");
        Assert.True(voicedLevel > -35, "유음 컷 구간이 들리지 않음: " + voicedLevel.ToString(Inv));
        Assert.True(stillLevel < -60, "스틸 구간에 소리가 샘: " + stillLevel.ToString(Inv));
        Assert.True(silentClipLevel < -60, "무음 영상 컷 구간에 소리가 샘: " + silentClipLevel.ToString(Inv));
        Assert.Empty(Directory.GetDirectories(soloDir));

        // ② BGM(덕킹) + 전환 효과음 + 원본 오디오 — 4트랙 마스터
        var mixDir = Path.Combine(_dir, "mix");
        var mixOut = Path.Combine(mixDir, "mix_full.mp4");
        var mix = await service.RenderAsync(Project(true), mixOut, new StitchBgm(bgm, 60), new TransitionSfxClip(whoosh, null, "로컬"));
        Assert.True(mix.Ok, mix.Message);
        Assert.Contains("🎙 영상 원본 오디오 1컷 유지(4트랙 마스터 −14 LUFS)", mix.Message);
        Assert.Contains("BGM 믹싱", mix.Message);
        Assert.Contains("전환 효과음 1곳", mix.Message);
        Assert.Contains("BGM 덕킹", mix.Message);
        Assert.True(mix.Delivery!.IsDeliverable, mix.Delivery.SummaryKo);
        Assert.Empty(Directory.GetDirectories(mixDir));

        // 880Hz 대역 — 원본 오디오가 실린 구간이 BGM 만 있는 구간보다 뚜렷하게 크다
        var toneIn = await MeanVolumeAsync(ff, mixOut, 2.5, 2.0, band);
        var toneOut = await MeanVolumeAsync(ff, mixOut, 0.2, 1.5, band);
        // 220Hz 대역(BGM) — 원본 오디오 구간에서 덕킹으로 내려간다
        const string bgmBand = "bandpass=f=220:width_type=h:w=40";
        var bgmDucked = await MeanVolumeAsync(ff, mixOut, 2.6, 1.8, bgmBand);
        var bgmFull = await MeanVolumeAsync(ff, mixOut, 0.9, 0.9, bgmBand);
        _output.WriteLine("믹스 — 880Hz 유음 " + toneIn.ToString("0.0", Inv) + "dB / 스틸 " + toneOut.ToString("0.0", Inv) + "dB · 220Hz 덕킹 " + bgmDucked.ToString("0.0", Inv) + "dB / 평상 " + bgmFull.ToString("0.0", Inv) + "dB");
        Assert.True(toneIn - toneOut > 15, "원본 오디오가 믹스에 실리지 않음");
        Assert.True(bgmFull - bgmDucked > 4, "원본 오디오 구간에서 BGM 이 덕킹되지 않음");

        // 통합 라우드니스 ≈ −14 LUFS
        var loud = await RunAsync(ff, "-hide_banner", "-nostats", "-i", mixOut, "-vn", "-af", "loudnorm=I=-14:TP=-1.0:LRA=11:print_format=json", "-f", "null", "-");
        var measured = FFmpegVideoStitchService.ParseLoudnormJson(loud.Err);
        Assert.NotNull(measured);
        _output.WriteLine("통합 라우드니스 " + measured.InputI.ToString("0.0", Inv) + " LUFS");
        Assert.InRange(measured.InputI, -16.0, -12.0);
    }

    // ───────────── 🎨 색감 통일 ─────────────

    [Fact]
    [Trait("Speed", "Slow")]
    public async Task RealFfmpeg_ColorHarmonizer_ShrinksLumaAndColorSpreadAcrossDifferentlyLitCuts()
    {
        var ff = Ffmpeg();
        if (ff is null) return;
        // 같은 장면을 조명만 달리 — 보통 3장 · 어두운 공장 · 밝고 붉은 야외
        // 바탕 = 테스트 패턴을 중간 톤 위주(실사 사진에 가까운 분포)로 눌러 만든 장면. 붉은 컷 = 파랑 채널 감쇠 + 빨강 채널 증폭(텅스텐 조명).
        const string scene = "testsrc2=s=960x540,eq=contrast=0.5:saturation=0.6";
        var sources = new[]
        {
            await MakeAsync(ff, "n0.png", "-f", "lavfi", "-i", scene, "-frames:v", "1"),
            await MakeAsync(ff, "dark.png", "-f", "lavfi", "-i", scene + ",eq=gamma=0.55", "-frames:v", "1"),
            await MakeAsync(ff, "n1.png", "-f", "lavfi", "-i", scene + ",eq=brightness=0.02", "-frames:v", "1"),
            await MakeAsync(ff, "warm.png", "-f", "lavfi", "-i", scene + ",eq=gamma=1.3,format=gbrp,colorchannelmixer=rr=1.15:bb=0.75", "-frames:v", "1"),
            await MakeAsync(ff, "n2.png", "-f", "lavfi", "-i", scene + ",eq=brightness=-0.02", "-frames:v", "1"),
        };

        // 분석기 실측 — 어두운 컷 · 붉은 컷이 통계로 구분된다
        var stats = new SceneToneStats?[sources.Length];
        for (var i = 0; i < sources.Length; i++) stats[i] = await SceneColorHarmonizer.AnalyzeFileAsync(ff, sources[i], _dir);
        Assert.All(stats, s => Assert.NotNull(s));
        Assert.True(stats[1]!.Value.Luma < stats[0]!.Value.Luma - 0.05, "어두운 컷 휘도 측정 이상");
        Assert.True(stats[3]!.Value.R - stats[3]!.Value.B > stats[0]!.Value.R - stats[0]!.Value.B + 0.05, "붉은 컷 채널 편차 측정 이상");
        var filters = SceneColorHarmonizer.Harmonize(stats);
        Assert.Contains("eq=gamma=", filters[1]);
        Assert.Contains("colorbalance=", filters[3]);
        Assert.Empty(Directory.GetFiles(_dir, "*" + SceneColorHarmonizer.RgbSuffix));

        async Task<SceneToneStats[]> RenderAndMeasureAsync(bool harmonize, string name)
        {
            var project = new PhotoStoryProject { Title = name, BrandOutro = false, TransitionSfx = false, CinematicGrade = false, SubjectFraming = false, FillFrame = true, AutoColorHarmonize = harmonize };
            foreach (var s in sources) project.Cards.Add(new PhotoStoryCard { ImagePath = s, DurationSec = 1.5 });
            var dir = Path.Combine(_dir, name);
            var output = Path.Combine(dir, name + "_preview.mp4");
            var r = await new PhotoStoryService(() => ff, null, null).RenderWithProfileAsync(project, output, null, null, PhotoStoryRenderProfile.Preview);
            Assert.True(r.Ok, r.Message);
            if (harmonize) Assert.Contains("🎨 색감 통일", r.Message); else Assert.DoesNotContain("🎨 색감 통일", r.Message);
            var measured = new SceneToneStats[sources.Length];
            for (var i = 0; i < sources.Length; i++)
            {
                var raw = Path.Combine(_dir, name + i.ToString(Inv) + ".rgb");
                var x = await RunAsync(ff, SceneColorHarmonizer.BuildRgbExtractArgs(output, raw, 0.75 + 1.5 * i));   // 각 컷 한가운데
                Assert.True(x.Code == 0, x.Err);
                measured[i] = SceneColorHarmonizer.Measure(await File.ReadAllBytesAsync(raw))!.Value;
            }
            return measured;
        }

        var off = await RenderAndMeasureAsync(false, "plain");
        var on = await RenderAndMeasureAsync(true, "harmonized");

        static double Spread(SceneToneStats[] s, Func<SceneToneStats, double> pick) => s.Max(pick) - s.Min(pick);
        double lumaOff = Spread(off, s => s.Luma), lumaOn = Spread(on, s => s.Luma);
        double castOff = Spread(off, s => s.R - s.B), castOn = Spread(on, s => s.R - s.B);
        _output.WriteLine("휘도 편차 " + lumaOff.ToString("0.000", Inv) + " → " + lumaOn.ToString("0.000", Inv) + " · R−B 편차 " + castOff.ToString("0.000", Inv) + " → " + castOn.ToString("0.000", Inv));
        Assert.True(lumaOn < lumaOff * 0.85, "휘도 편차가 줄지 않음");
        Assert.True(castOn < castOff * 0.90, "색 편차가 줄지 않음");
        // 과보정 방지 — 어두운 컷이 기준(보통 컷)을 넘어 밝아지지 않고, 붉은 컷이 푸르게 뒤집히지 않는다
        Assert.True(on[1].Luma <= on[0].Luma + 0.01, "어두운 컷 과보정");
        Assert.True(on[3].R - on[3].B >= on[0].R - on[0].B - 0.01, "붉은 컷 과보정");
        // 기준에 가까운 컷(보통 3장)은 사실상 그대로
        Assert.InRange(on[0].Luma - off[0].Luma, -0.02, 0.02);
    }
}
