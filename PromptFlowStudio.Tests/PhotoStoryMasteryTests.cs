using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PromptFlowStudio.Services.AI;
using PromptFlowStudio.Services.Render;
using PromptFlowStudio.ViewModels;
using Xunit;

namespace PromptFlowStudio.Tests;

/// <summary>
/// 📸 포토 스토리 완성도 4대 과제 회귀 잠금(순수 함수 + 주입 실행기 — 실제 ffmpeg 불필요) —
///   ① 🎬 영상 카드 실제 프레임 썸네일 추출 + 🎙 소리가 있는 영상 컷만 원본 오디오 보존(4트랙 마스터 믹스)
///   ② 🎨 Pure BCL 다중 장면 색감·휘도 자동 통일(<see cref="SceneColorHarmonizer"/>)
///   ④ 🛡 납품 무결성 게이트(요청 요소 누락 경고 · 취소/실패 반제품 정리)
/// 실제 ffmpeg 실측은 <see cref="PhotoStoryMasteryRealFfmpegTests"/>.
/// </summary>
[Trait("Category", "FastUnit")]
public sealed class PhotoStoryMasteryTests : IDisposable
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pfs_photostory_mastery_" + Guid.NewGuid().ToString("N"));

    public PhotoStoryMasteryTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private string Media(string name)
    {
        var p = Path.Combine(_dir, name);
        File.WriteAllText(p, "media");
        return p;
    }

    private static string Graph(string[] args) => args[Array.IndexOf(args, "-filter_complex") + 1];

    private static FfmpegRunner Recorder(List<string[]> calls, Func<string[], bool>? fail = null) => (_, args, _) =>
    {
        var a = args.ToArray();
        lock (calls) calls.Add(a);
        if (fail?.Invoke(a) == true) return Task.FromResult(false);
        File.WriteAllText(a[^1], "out");
        return Task.FromResult(true);
    };

    private static readonly FfmpegProber Probe1080 = (_, _, _) => Task.FromResult<StitchProbe?>(new StitchProbe(1920, 1080, HasAudio: false, Fps: 24));

    private static Func<BrandOutro?, FFmpegVideoStitchService> Stitcher(FfmpegRunner runner)
        => outro => new FFmpegVideoStitchService(() => "ffmpeg", runner, Probe1080)
        {
            StreamSpecProber = static (_, _, _) => Task.FromResult<StitchStreamSpec?>(new StitchStreamSpec("h264", "yuv420p", null, 0, 0)),
            BrandOutroProvider = () => outro, OutroFontResolver = static () => null,
            SubtitlePostProcessorOverride = new PromptFlowStudio.Services.Export.SubtitlePostProcessor(Path.Combine(Path.GetTempPath(), "pfs_no_dict_" + Guid.NewGuid().ToString("N") + ".json")),
        };

    private static bool IsBed(string[] a) => a[^1].EndsWith(FFmpegVideoStitchService.ClipBedSuffix, StringComparison.Ordinal);
    // BGM 믹스 = 종전 직렬(영상 복사 믹스) 또는 ⚡ 병렬 오디오 단독 마스터
    private static bool IsMix(string[] a) => a[^1].EndsWith(FFmpegVideoStitchService.BgmTempSuffix, StringComparison.Ordinal) || a[^1].EndsWith(FFmpegVideoStitchService.BgmAudioTempSuffix, StringComparison.Ordinal);
    private static bool IsClip(string[] a) => Path.GetFileName(a[^1]).StartsWith("photo_", StringComparison.Ordinal);

    // ───────────── 1-A. 🎬 영상 카드 썸네일 ─────────────

    private static readonly byte[] Jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46, 0x00, 0xFF, 0xD9];

    [Fact]
    public void VideoThumbnailArgs_SeekToPointThreeSeconds_BeforeInput_AndEmitOneScaledJpegFrame()
    {
        var a = VideoThumbnailExtractor.BuildArgs("C:\\v\\clip.mp4", "C:\\t\\out.jpg");
        var ss = Array.IndexOf(a, "-ss");
        var input = Array.IndexOf(a, "-i");
        Assert.True(ss >= 0 && ss < input, "-ss 는 입력 앞(빠른 탐색)이어야 한다");
        Assert.Equal("0.3", a[ss + 1]);
        Assert.Equal("C:\\v\\clip.mp4", a[input + 1]);
        Assert.Equal("1", a[Array.IndexOf(a, "-frames:v") + 1]);
        Assert.Equal("scale=240:-2:flags=bilinear", a[Array.IndexOf(a, "-vf") + 1]);
        Assert.Equal("mjpeg", a[Array.IndexOf(a, "-f") + 1]);
        Assert.Equal("C:\\t\\out.jpg", a[^1]);
        // 첫 프레임 폴백 인자에는 -ss 가 없다
        Assert.DoesNotContain("-ss", VideoThumbnailExtractor.BuildArgs("a.mp4", "o.jpg", 0));
    }

    [Fact]
    public void VideoThumbnailDataUri_AcceptsOnlyRealJpegBytes()
    {
        Assert.StartsWith("data:image/jpeg;base64,", VideoThumbnailExtractor.ToDataUri(Jpeg));
        Assert.Null(VideoThumbnailExtractor.ToDataUri(null));
        Assert.Null(VideoThumbnailExtractor.ToDataUri([]));
        Assert.Null(VideoThumbnailExtractor.ToDataUri("not a jpeg"u8.ToArray()));
        Assert.Null(VideoThumbnailExtractor.ToDataUri(new byte[VideoThumbnailExtractor.MaxJpegBytes + 1]));
    }

    [Fact]
    public async Task VideoThumbnail_ExtractsFrame_AndFallsBackToFirstFrameWhenClipIsShorterThanSeek()
    {
        var video = Media("short.mp4");
        var calls = new List<string[]>();
        FfmpegRunner runner = (_, args, _) =>
        {
            var a = args.ToArray();
            lock (calls) calls.Add(a);
            if (a.Contains("-ss")) File.WriteAllBytes(a[^1], []);   // 0.3초 지점에 프레임 없음 → 빈 파일
            else File.WriteAllBytes(a[^1], Jpeg);
            return Task.FromResult(true);
        };
        var uri = await VideoThumbnailExtractor.ExtractDataUriAsync("ffmpeg", video, runner, _dir);
        Assert.Equal("data:image/jpeg;base64," + Convert.ToBase64String(Jpeg), uri);
        Assert.Equal(2, calls.Count);
        Assert.Contains("-ss", calls[0]);
        Assert.DoesNotContain("-ss", calls[1]);
        Assert.Empty(Directory.GetFiles(_dir, "*" + VideoThumbnailExtractor.TempSuffix));   // 임시 JPEG 정리

        // 추출 실패(두 번 다) · 없는 파일 → null(예외 없음)
        Assert.Null(await VideoThumbnailExtractor.ExtractDataUriAsync("ffmpeg", video, (_, _, _) => Task.FromResult(false), _dir));
        Assert.Null(await VideoThumbnailExtractor.ExtractDataUriAsync("ffmpeg", Path.Combine(_dir, "missing.mp4"), runner, _dir));
    }

    [Fact]
    public async Task ThumbnailCache_VideoCard_ExtractsOnceThenServesFromCache_AndDoesNotCacheFailures()
    {
        var video = Media("card_" + Guid.NewGuid().ToString("N") + ".mp4");
        Assert.Null(PhotoStoryThumbnailCache.TryGetCached(video));
        Assert.Null(PhotoStoryThumbnailCache.GetOrCreate(video));                                  // 동기 경로(GDI+)는 동영상을 다루지 않는다

        // FFmpeg 부재 · 추출 실패는 캐시에 남기지 않는다 → 다음 시도에서 다시 추출
        var runs = 0;
        Assert.Null(await PhotoStoryThumbnailCache.GetOrCreateAsync(video, () => null, (_, _, _) => { runs++; return Task.FromResult(false); }));
        Assert.Equal(0, runs);
        Assert.Null(await PhotoStoryThumbnailCache.GetOrCreateAsync(video, () => "ffmpeg", (_, _, _) => { runs++; return Task.FromResult(false); }));
        Assert.Equal(2, runs);                                                                     // 0.3초 + 첫 프레임 폴백
        Assert.Null(PhotoStoryThumbnailCache.TryGetCached(video));

        FfmpegRunner ok = (_, args, _) => { runs++; File.WriteAllBytes(args[^1], Jpeg); return Task.FromResult(true); };
        var uri = await PhotoStoryThumbnailCache.GetOrCreateAsync(video, () => "ffmpeg", ok);
        Assert.StartsWith("data:image/jpeg;base64,", uri);
        Assert.Equal(3, runs);
        Assert.Equal(uri, await PhotoStoryThumbnailCache.GetOrCreateAsync(video, () => "ffmpeg", ok));
        Assert.Equal(3, runs);                                                                     // 캐시 적중 — 재추출 없음
        Assert.Equal(uri, PhotoStoryThumbnailCache.TryGetCached(video));                           // 화면 렌더 경로가 읽는 값
    }

    // ───────────── 1-B. 🎙 오디오 유무·유효 음량 판별 ─────────────

    private const string SilentDetect = "[Parsed_volumedetect_0 @ 000001] n_samples: 264600\n[Parsed_volumedetect_0 @ 000001] mean_volume: -91.0 dB\n[Parsed_volumedetect_0 @ 000001] max_volume: -91.0 dB\n";
    private const string VoiceDetect = "size=N/A time=00:00:03.00\n[Parsed_volumedetect_0 @ 000002] mean_volume: -23.4 dB\n[Parsed_volumedetect_0 @ 000002] max_volume: -5.1 dB\n[Parsed_volumedetect_0 @ 000002] histogram_5db: 12\n";

    [Fact]
    public void ClipAudio_VolumeDetect_SeparatesSilentTracksFromRealNarrationOrAmbience()
    {
        var silent = ClipAudioAnalyzer.ParseVolumeDetect(SilentDetect);
        Assert.NotNull(silent);
        Assert.True(silent.Value.HasAudio);
        Assert.Equal(-91.0, silent.Value.MeanDb);
        Assert.False(silent.Value.IsAudible);                                   // Wan 기본 출력(무음 트랙) → 무시

        var voice = ClipAudioAnalyzer.ParseVolumeDetect(VoiceDetect);
        Assert.NotNull(voice);
        Assert.Equal(-23.4, voice.Value.MeanDb);
        Assert.Equal(-5.1, voice.Value.MaxDb);
        Assert.True(voice.Value.IsAudible);

        Assert.True(new ClipAudioLevel(true, -44, -20).IsAudible);              // 조용한 현장음
        Assert.False(new ClipAudioLevel(true, -62, -40).IsAudible);             // 바닥 잡음
        Assert.False(new ClipAudioLevel(true, -40, -36).IsAudible);             // 피크 없는 험
        Assert.False(ClipAudioLevel.None.IsAudible);
        Assert.False(ClipAudioAnalyzer.ParseVolumeDetect("[x] mean_volume: -inf dB\n[x] max_volume: -inf dB\n")!.Value.IsAudible);
        Assert.Null(ClipAudioAnalyzer.ParseVolumeDetect("frame= 10 fps=0.0"));
        Assert.Null(ClipAudioAnalyzer.ParseVolumeDetect(null));

        Assert.True(ClipAudioAnalyzer.IsNoAudioStreamError("Stream map '0:a:0' matches no streams.\nTo ignore this, add a trailing '?' to the map."));
        Assert.False(ClipAudioAnalyzer.IsNoAudioStreamError("Invalid data found when processing input"));
    }

    [Fact]
    public void ClipAudio_VolumeDetectArgs_MeasureOnlyTheFirstAudioStream_OverTheCardWindow()
    {
        var a = ClipAudioAnalyzer.BuildVolumeDetectArgs("clip.mp4", 3.25);
        Assert.Equal("0:a:0", a[Array.IndexOf(a, "-map") + 1]);
        Assert.Equal("3.25", a[Array.IndexOf(a, "-t") + 1]);
        Assert.Equal("volumedetect", a[Array.IndexOf(a, "-af") + 1]);
        Assert.Equal("-", a[^1]);
        Assert.DoesNotContain("error", a);   // 측정값은 info 수준 로그 — loglevel 을 낮추면 사라진다
    }

    // ───────────── 1-C. 🎚 원본 오디오 베드 + 4트랙 마스터 믹스 인자 ─────────────

    private static StitchCut Cut(double sec) => new("c.mp4", sec, null);

    [Fact]
    public void ClipAudioPlan_PlacesEachVoicedCutAtItsTimelineStart()
    {
        var cuts = new[] { Cut(2.0), Cut(3.0), Cut(1.5), Cut(2.5) };
        var plan = FFmpegVideoStitchService.PlanClipAudio(cuts,
            [new CutSourceAudio(3, "d.mp4"), new CutSourceAudio(1, "b.mp4"), new CutSourceAudio(1, "dup.mp4"), new CutSourceAudio(9, "x.mp4"), new CutSourceAudio(0, " ")]);
        Assert.Equal(2, plan.Length);
        Assert.Equal(("b.mp4", 2.0, 3.0), (plan[0].Path, plan[0].StartSec, plan[0].DurationSec));
        Assert.Equal(("d.mp4", 6.5, 2.5), (plan[1].Path, plan[1].StartSec, plan[1].DurationSec));
        Assert.Empty(FFmpegVideoStitchService.PlanClipAudio(cuts, null));
    }

    [Fact]
    public void ClipAudioBedArgs_TrimFadeDelayEachTrack_ThenPadToWholeTimeline()
    {
        var one = FFmpegVideoStitchService.BuildClipAudioBedArgs([new FFmpegVideoStitchService.ClipAudioPlacement("voice.mp4", 2.0, 3.0)], 9.5, "bed.wav");
        Assert.Equal("[0:a:0]aresample=44100,aformat=sample_fmts=fltp:channel_layouts=stereo,atrim=0:3,asetpts=PTS-STARTPTS,afade=t=in:st=0:d=0.08,afade=t=out:st=2.85:d=0.15,"
                   + "adelay=2000|2000,apad,atrim=0:9.5,asetpts=PTS-STARTPTS[bed]", Graph(one));
        Assert.Equal("pcm_s16le", one[Array.IndexOf(one, "-c:a") + 1]);
        Assert.Equal("bed.wav", one[^1]);

        var two = FFmpegVideoStitchService.BuildClipAudioBedArgs(
            [new FFmpegVideoStitchService.ClipAudioPlacement("a.mp4", 0, 1.5), new FFmpegVideoStitchService.ClipAudioPlacement("b.mp4", 4.25, 2.0)], 8, "bed.wav");
        var g = Graph(two);
        Assert.Equal(2, two.Count(x => x == "-i"));
        Assert.Contains("[0:a:0]", g);
        Assert.Contains("adelay=0|0[cb0];", g);
        Assert.Contains("[1:a:0]", g);
        Assert.Contains("adelay=4250|4250[cb1];", g);
        Assert.EndsWith("[cb0][cb1]amix=inputs=2:duration=longest:dropout_transition=0:normalize=0,apad,atrim=0:8,asetpts=PTS-STARTPTS[bed]", g);
        // FFmpeg < 4.4 — normalize 옵션 없이 입력 수 감쇠를 volume 으로 보정
        Assert.Contains("amix=inputs=2:duration=longest:dropout_transition=0,volume=2,apad", Graph(FFmpegVideoStitchService.BuildClipAudioBedArgs(
            [new FFmpegVideoStitchService.ClipAudioPlacement("a.mp4", 0, 1.5), new FFmpegVideoStitchService.ClipAudioPlacement("b.mp4", 4, 2)], 8, "bed.wav", legacyAmix: true)));
        Assert.Throws<ArgumentException>(() => FFmpegVideoStitchService.BuildClipAudioBedArgs([], 5, "bed.wav"));
    }

    [Fact]
    public void DuckWindows_MergeCaptionWindowsWithVoicedCutWindows_SortedAndCoalesced()
    {
        var merged = FFmpegVideoStitchService.MergeDuckWindows(
            [new AudioDuckWindow(6.0, 8.0), new AudioDuckWindow(0, 1.0)],
            [new FFmpegVideoStitchService.ClipAudioPlacement("v.mp4", 2.0, 3.0), new FFmpegVideoStitchService.ClipAudioPlacement("w.mp4", 5.1, 0.8)]);
        // 0~1 · 2~5 + 5.1~5.9 + 6~8(램프가 겹쳐 하나로) → 2구간
        Assert.Equal(2, merged.Length);
        Assert.Equal(new AudioDuckWindow(0, 1.0), merged[0]);
        Assert.Equal(new AudioDuckWindow(2.0, 8.0), merged[1]);
        Assert.Empty(FFmpegVideoStitchService.MergeDuckWindows(null, null));
        // 소리 나는 컷 구간에서 BGM 이 −8dB 로 내려간다
        Assert.Equal(FFmpegVideoStitchService.DuckGain, FFmpegVideoStitchService.DuckGainAt(merged, 3.5), 3);
        Assert.Equal(1.0, FFmpegVideoStitchService.DuckGainAt(merged, 1.5), 3);
    }

    [Fact]
    public void MasterMixArgs_WithoutClipBed_AreByteIdenticalToThePreviousThreeTrackArgs()
    {
        var sfx = new FFmpegVideoStitchService.TransitionSfxPlan("s.wav", [2.0], 0.5, null);
        var duck = new[] { new AudioDuckWindow(1, 2) };
        Assert.Equal(FFmpegVideoStitchService.BuildMasterMixArgs("v.mp4", "b.mp3", sfx, 9, 40, true, "o.mp4", false, duck),
                     FFmpegVideoStitchService.BuildMasterMixArgs("v.mp4", "b.mp3", sfx, 9, 40, true, "o.mp4", false, duck, clipAudioPath: null));
        Assert.Equal(FFmpegVideoStitchService.BuildBgmMixArgs("v.mp4", "b.mp3", 9, 40, true, "o.mp4", false, duck, masterLimiter: true),
                     FFmpegVideoStitchService.BuildBgmMixArgs("v.mp4", "b.mp3", 9, 40, true, "o.mp4", false, duck, masterLimiter: true, clipAudioPath: " "));
        Assert.Equal(FFmpegVideoStitchService.BuildBgmMixArgs("v.mp4", "b.mp3", 9, 40, false, "o.mp4", true, null, masterLimiter: false),
                     FFmpegVideoStitchService.BuildBgmMixArgs("v.mp4", "b.mp3", 9, 40, false, "o.mp4", true, null, masterLimiter: false, clipAudioPath: null));
    }

    [Fact]
    public void MasterMixArgs_FourTracks_OriginalNarrationPlusClipAudioPlusDuckedBgmPlusSfx_IntoLoudnormMinus14()
    {
        var sfx = new FFmpegVideoStitchService.TransitionSfxPlan("s.wav", [2.0], 0.5, null);
        var duck = new[] { new AudioDuckWindow(2, 5) };
        var a = FFmpegVideoStitchService.BuildMasterMixArgs("v.mp4", "b.mp3", sfx, 9, 40, true, "o.mp4", false, duck, "bed.wav");
        var g = Graph(a);
        // 입력 순서: 0 영상 · 1 BGM(루프) · 2 효과음 · 3 원본 오디오 베드
        var inputs = a.Select((x, i) => (x, i)).Where(t => t.x == "-i").Select(t => a[t.i + 1]).ToArray();
        Assert.Equal(["v.mp4", "b.mp3", "s.wav", "bed.wav"], inputs);
        Assert.Contains("[3:a]aresample=44100,aformat=sample_fmts=fltp:channel_layouts=stereo,apad,atrim=0:9,asetpts=PTS-STARTPTS[clip];", g);
        Assert.Contains("[orig][clip][bgm][sfx]amix=inputs=4:duration=first:dropout_transition=0:normalize=0,", g);
        Assert.EndsWith(FFmpegVideoStitchService.MasterOutputChain + "[aout]", g);
        Assert.Contains("loudnorm=I=-14", g);
        // 덕킹은 BGM 트랙에만 — 원본 오디오 트랙에는 볼륨 식이 없다
        var clipChain = g[g.IndexOf("[3:a]", StringComparison.Ordinal)..g.IndexOf("[clip];", StringComparison.Ordinal)];
        Assert.DoesNotContain("volume=", clipChain);
        var bgmChain = g[g.IndexOf("[1:a]", StringComparison.Ordinal)..g.IndexOf("[bgm];", StringComparison.Ordinal)];
        Assert.Contains("eval=frame", bgmChain);
        Assert.NotNull(FFmpegVideoStitchService.BuildLoudnessMeasureArgs(a));   // 2패스 선형 정규화 측정 가능

        // 무음 영상(나레이션 없음) + BGM 없음 → 베드 입력 번호가 당겨진다
        var noBgm = Graph(FFmpegVideoStitchService.BuildMasterMixArgs("v.mp4", null, sfx, 9, 40, false, "o.mp4", false, null, "bed.wav"));
        Assert.Contains("[2:a]aresample", noBgm);
        Assert.Contains("[clip][sfx]amix=inputs=2:", noBgm);

        // 효과음 없는 BGM 믹스 — 무음 영상이면 [clip][bgm] 2트랙, 나레이션이 있으면 3트랙
        var bgmOnly = FFmpegVideoStitchService.BuildBgmMixArgs("v.mp4", "b.mp3", 9, 40, false, "o.mp4", false, duck, masterLimiter: true, "bed.wav");
        Assert.Equal("bed.wav", bgmOnly[Array.LastIndexOf(bgmOnly, "-i") + 1]);
        Assert.Contains("[bgm];[2:a]aresample=44100,aformat=sample_fmts=fltp:channel_layouts=stereo,apad,atrim=0:9,asetpts=PTS-STARTPTS[clip];[clip][bgm]amix=inputs=2:duration=first:dropout_transition=0:normalize=0[mix];", Graph(bgmOnly));
        Assert.Contains("[orig][clip][bgm]amix=inputs=3:duration=first:dropout_transition=0,volume=3",
            Graph(FFmpegVideoStitchService.BuildBgmMixArgs("v.mp4", "b.mp3", 9, 40, true, "o.mp4", legacyAmix: true, null, masterLimiter: false, "bed.wav")));

        // BGM · 효과음이 모두 없을 때 — 원본 오디오 단독 마스터(−14 LUFS)
        var solo = FFmpegVideoStitchService.BuildClipAudioMasterArgs("v.mp4", "bed.wav", 9, false, "o.mp4");
        Assert.Equal("[1:a]aresample=44100,aformat=sample_fmts=fltp:channel_layouts=stereo,apad,atrim=0:9,asetpts=PTS-STARTPTS," + FFmpegVideoStitchService.MasterOutputChain + "[aout]", Graph(solo));
        Assert.Equal("copy", solo[Array.IndexOf(solo, "-c:v") + 1]);
        Assert.Contains("[orig][clip]amix=inputs=2:duration=first:dropout_transition=0:normalize=0,", Graph(FFmpegVideoStitchService.BuildClipAudioMasterArgs("v.mp4", "bed.wav", 9, true, "o.mp4")));
        Assert.NotNull(FFmpegVideoStitchService.BuildLoudnessMeasureArgs(solo));
    }

    // ───────────── 1-D. 합성 엔진 — 소리가 있는 영상 컷만 원본 오디오 유지 ─────────────

    private PhotoStoryProject HybridProject(out string voiced, out string silent)
    {
        voiced = Media("interview.mp4");
        silent = Media("wan_silent.mp4");
        var project = new PhotoStoryProject { Title = "혼합", BrandOutro = false, TransitionSfx = false, AutoColorHarmonize = false };
        project.Cards.Add(new PhotoStoryCard { ImagePath = Media("a.jpg"), DurationSec = 2.0 });
        project.Cards.Add(new PhotoStoryCard { ImagePath = voiced, DurationSec = 3.0 });
        project.Cards.Add(new PhotoStoryCard { ImagePath = silent, DurationSec = 2.5 });
        project.Cards.Add(new PhotoStoryCard { ImagePath = Media("b.jpg"), DurationSec = 2.0 });
        return project;
    }

    private static Func<string, string, double, CancellationToken, Task<ClipAudioLevel?>> LevelByName(List<(string Path, double Sec)>? asked = null)
        => (_, path, sec, _) =>
        {
            if (asked is not null) lock (asked) asked.Add((path, sec));
            return Task.FromResult<ClipAudioLevel?>(Path.GetFileName(path).StartsWith("interview", StringComparison.Ordinal)
                ? new ClipAudioLevel(true, -22, -4) : new ClipAudioLevel(true, -91, -91));
        };

    [Fact]
    public async Task Render_KeepsOriginalAudioOnlyForVoicedVideoCuts_AndMixesItWithDuckedBgm()
    {
        var project = HybridProject(out var voiced, out var silent);
        var bgm = Media("bgm.wav");
        var calls = new List<string[]>();
        var asked = new List<(string Path, double Sec)>();
        var runner = Recorder(calls);
        var service = new PhotoStoryService(() => "ffmpeg", runner, Stitcher(runner)) { AudioLevelProber = LevelByName(asked) };
        var output = Path.Combine(_dir, "o1", "mix_full.mp4");

        var r = await service.RenderAsync(project, output, new StitchBgm(bgm, 50), null);
        Assert.True(r.Ok, r.Message);

        // 판별은 영상 카드만 · 카드 길이만큼
        Assert.Equal(2, asked.Count);
        Assert.Contains((Path.GetFullPath(voiced), 3.0), asked);
        Assert.Contains((Path.GetFullPath(silent), 2.5), asked);

        // 컷 클립은 여전히 무음 표준 규격(-an) — 직통 복사 조건 유지
        Assert.All(calls.Where(IsClip), a => Assert.Contains("-an", a));

        // 베드에는 소리가 있는 영상만 — 타임라인 2.0초 지점부터 3.0초
        var bed = Assert.Single(calls, IsBed);
        Assert.Equal(1, bed.Count(x => x == "-i"));
        Assert.Equal(Path.GetFullPath(voiced), bed[Array.IndexOf(bed, "-i") + 1]);
        Assert.Contains("atrim=0:3,", Graph(bed));
        Assert.Contains("adelay=2000|2000", Graph(bed));
        Assert.EndsWith("atrim=0:9.5,asetpts=PTS-STARTPTS[bed]", Graph(bed));
        Assert.DoesNotContain(calls, a => a.Contains(Path.GetFullPath(silent)) && IsBed(a));

        // BGM 믹스가 베드를 3번째 입력으로 받고, 그 컷 구간(2.0~5.0초)에서 BGM 을 덕킹한다
        var mix = Assert.Single(calls, IsMix);
        Assert.EndsWith(FFmpegVideoStitchService.ClipBedSuffix, mix[Array.LastIndexOf(mix, "-i") + 1]);
        var g = Graph(mix);
        Assert.Contains("[clip][bgm]amix=inputs=2", g);
        Assert.Contains("between(t,2,5)", g);
        Assert.Contains("loudnorm=I=-14", g);
        Assert.Contains("🎙 영상 원본 오디오 1컷 유지(4트랙 마스터 −14 LUFS)", r.Message);

        // 작업 폴더 · 세션 폴더(베드 포함) 정리
        Assert.Empty(Directory.GetDirectories(Path.GetDirectoryName(output)!));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(output)!, "*" + FFmpegVideoStitchService.ClipBedSuffix));
    }

    [Fact]
    public async Task Render_WithSfxAndBgm_UsesTheFourTrackMasterMix()
    {
        var project = HybridProject(out _, out _);
        project.TransitionSfx = true;
        project.Cards[3].MotionKey = PromptFlowStudio.Services.Storyboard.CinematicMotionPresets.WhipPan.Key;   // 마지막 컷 진입 = 휩 팬 전환 + 효과음
        var calls = new List<string[]>();
        var runner = Recorder(calls);
        var service = new PhotoStoryService(() => "ffmpeg", runner, Stitcher(runner)) { AudioLevelProber = LevelByName() };
        var r = await service.RenderAsync(project, Path.Combine(_dir, "o2", "four_full.mp4"), new StitchBgm(Media("bgm.wav"), 50), new TransitionSfxClip(Media("whoosh.wav"), null, "로컬"));
        Assert.True(r.Ok, r.Message);
        var mix = Assert.Single(calls, IsMix);
        Assert.Equal(4, mix.Count(x => x == "-i"));
        Assert.Contains("[clip][bgm][sfx]amix=inputs=3", Graph(mix));   // 영상 자체는 무음 → 원본 오디오 · BGM · 효과음
        Assert.Contains("🎙 영상 원본 오디오 1컷", r.Message);
        Assert.Contains("전환 효과음 1곳", r.Message);
        Assert.Contains("BGM 믹싱", r.Message);
    }

    [Fact]
    public async Task Render_WithoutBgmOrSfx_StillMastersTheOriginalAudioAlone()
    {
        var project = HybridProject(out _, out _);
        var calls = new List<string[]>();
        var runner = Recorder(calls);
        var service = new PhotoStoryService(() => "ffmpeg", runner, Stitcher(runner)) { AudioLevelProber = LevelByName() };
        var r = await service.RenderAsync(project, Path.Combine(_dir, "o3", "solo_full.mp4"), null, null);
        Assert.True(r.Ok, r.Message);
        Assert.Single(calls, IsBed);
        var mix = Assert.Single(calls, IsMix);
        Assert.StartsWith("[1:a]aresample", Graph(mix));
        Assert.EndsWith(FFmpegVideoStitchService.MasterOutputChain + "[aout]", Graph(mix));
        Assert.Contains("🎙 영상 원본 오디오 1컷", r.Message);
    }

    [Fact]
    public async Task Render_SilentClipsOrToggleOff_NeverTouchOriginalAudio()
    {
        // ① 전부 무음(Wan 기본 출력) → 베드 없음
        var project = HybridProject(out _, out _);
        var calls = new List<string[]>();
        var runner = Recorder(calls);
        var allSilent = new PhotoStoryService(() => "ffmpeg", runner, Stitcher(runner))
        { AudioLevelProber = static (_, _, _, _) => Task.FromResult<ClipAudioLevel?>(ClipAudioLevel.None) };
        var r = await allSilent.RenderAsync(project, Path.Combine(_dir, "o4", "silent_full.mp4"), null, null);
        Assert.True(r.Ok, r.Message);
        Assert.DoesNotContain(calls, IsBed);
        Assert.DoesNotContain(calls, IsMix);
        Assert.DoesNotContain("🎙", r.Message);

        // ② 토글 OFF → 판별 자체를 하지 않는다
        calls.Clear();
        project.KeepVideoAudio = false;
        var asked = new List<(string, double)>();
        var off = new PhotoStoryService(() => "ffmpeg", runner, Stitcher(runner)) { AudioLevelProber = LevelByName(asked) };
        Assert.True((await off.RenderAsync(project, Path.Combine(_dir, "o5", "off_full.mp4"), null, null)).Ok);
        Assert.Empty(asked);
        Assert.DoesNotContain(calls, IsBed);

        // ③ 판별기 예외 → 그 컷만 무음 취급(렌더는 계속)
        calls.Clear();
        project.KeepVideoAudio = true;
        var broken = new PhotoStoryService(() => "ffmpeg", runner, Stitcher(runner))
        { AudioLevelProber = static (_, _, _, _) => throw new InvalidOperationException("probe crash") };
        Assert.True((await broken.RenderAsync(project, Path.Combine(_dir, "o6", "broken_full.mp4"), null, null)).Ok);
        Assert.DoesNotContain(calls, IsBed);
    }

    [Fact]
    public void Project_NewToggles_DefaultOn_RoundTrip_AndOldFilesKeepDefaults()
    {
        var p = new PhotoStoryProject();
        Assert.True(p.AutoColorHarmonize);
        Assert.True(p.KeepVideoAudio);
        p.AutoColorHarmonize = false;
        p.KeepVideoAudio = false;
        p.Cards.Add(new PhotoStoryCard { ImagePath = "a.jpg" });
        var back = PhotoStoryComposer.Deserialize(PhotoStoryComposer.Serialize(p), out var error, out _);
        Assert.Null(error);
        Assert.False(back!.AutoColorHarmonize);
        Assert.False(back.KeepVideoAudio);
        // 이전 버전 저장 파일(두 속성 없음) → 기본 ON
        var old = PhotoStoryComposer.Deserialize("{\"Version\":1,\"Title\":\"예전\",\"Cards\":[{\"ImagePath\":\"a.jpg\"}]}", out error, out _);
        Assert.Null(error);
        Assert.True(old!.AutoColorHarmonize);
        Assert.True(old.KeepVideoAudio);
    }

    // ───────────── 2. 🎨 Scene Color Harmonizer ─────────────

    /// <summary>64×64 rgb24 프레임 — 짝/홀 픽셀이 ±swing 만큼 달라 대비가 생긴다.</summary>
    private static byte[] Frame(int r, int g, int b, int swing = 30)
    {
        var buf = new byte[SceneColorHarmonizer.AnalysisSize * SceneColorHarmonizer.AnalysisSize * 3];
        for (int i = 0, px = 0; i < buf.Length; i += 3, px++)
        {
            var s = (px & 1) == 0 ? swing : -swing;
            buf[i] = (byte)Math.Clamp(r + s, 0, 255);
            buf[i + 1] = (byte)Math.Clamp(g + s, 0, 255);
            buf[i + 2] = (byte)Math.Clamp(b + s, 0, 255);
        }
        return buf;
    }

    private static SceneToneStats Stats(int r, int g, int b, int swing = 30) => SceneColorHarmonizer.Measure(Frame(r, g, b, swing))!.Value;

    [Fact]
    public void Harmonizer_Measure_ComputesLumaContrastChannelMeansAndSaturation()
    {
        var s = Stats(150, 120, 100);
        Assert.Equal((0.2126 * 150 + 0.7152 * 120 + 0.0722 * 100) / 255, s.Luma, 4);
        Assert.Equal(30 / 255.0, s.Contrast, 4);
        Assert.Equal(150 / 255.0, s.R, 4);
        Assert.Equal(120 / 255.0, s.G, 4);
        Assert.Equal(100 / 255.0, s.B, 4);
        Assert.Equal(50 / 255.0, s.Saturation, 4);
        Assert.False(s.IsNeutral);
        Assert.True(Stats(128, 128, 128).IsNeutral);
        Assert.Null(SceneColorHarmonizer.Measure(new byte[10]));
        Assert.Null(SceneColorHarmonizer.Measure(new byte[50]));   // 3의 배수 아님
    }

    [Fact]
    public void Harmonizer_Reference_IsTheMedianTone_NotDraggedByOneExtremeCut()
    {
        var normal = Stats(150, 120, 100);
        var reference = SceneColorHarmonizer.Reference([normal, Stats(152, 121, 99), null, Stats(148, 119, 101), Stats(20, 16, 12, 5), Stats(250, 250, 250, 3)]);
        Assert.NotNull(reference);
        Assert.Equal(normal.Luma, reference.Value.Luma, 2);                    // 어두운 공장 컷 · 날아간 야외 컷이 기준을 끌지 못한다
        Assert.Equal(normal.R - normal.Luma, reference.Value.R - reference.Value.Luma, 2);
        Assert.Null(SceneColorHarmonizer.Reference([normal, null, null]));     // 측정 1장 = 맞출 상대 없음
        Assert.Null(SceneColorHarmonizer.Reference([]));
    }

    [Fact]
    public void Harmonizer_Correct_PullsEachCutTowardReference_WithSafetyCaps()
    {
        var reference = Stats(150, 120, 100);

        // 약간 어두운 컷 → 감마 > 1(밝게) · 상한 안쪽
        var dim = SceneColorHarmonizer.Correct(Stats(135, 108, 90), reference);
        Assert.InRange(dim.Gamma, 1.03, 1.20);

        // 많이 어두운 컷 → 상한(1.25)에서 멈춘다(과보정 방지)
        var dark = SceneColorHarmonizer.Correct(Stats(60, 48, 40, 12), reference);
        Assert.Equal(SceneColorHarmonizer.MaxGamma, dark.Gamma);
        Assert.InRange(dark.Contrast, 1.0, SceneColorHarmonizer.MaxContrast);   // 대비가 낮았던 컷 — 상한 안에서만 올린다

        // 많이 밝은 컷 → 하한(0.80)
        Assert.Equal(SceneColorHarmonizer.MinGamma, SceneColorHarmonizer.Correct(Stats(240, 215, 200, 10), reference).Gamma);

        // 붉은(텅스텐 조명) 컷 → 빨강을 줄이고 파랑을 올린다 · 상한 안쪽
        var warm = SceneColorHarmonizer.Correct(Stats(170, 115, 80), reference);
        Assert.InRange(warm.Red, -SceneColorHarmonizer.MaxBalance, -0.03);
        Assert.InRange(warm.Blue, 0.03, SceneColorHarmonizer.MaxBalance);

        // 극단적인 색 편차 → 상한(±0.10)
        var extreme = SceneColorHarmonizer.Correct(Stats(255, 100, 20, 0), reference);
        Assert.Equal(-SceneColorHarmonizer.MaxBalance, extreme.Red);
        Assert.Equal(SceneColorHarmonizer.MaxBalance, extreme.Blue);

        // 흑백 사진 → 색 균형·채도를 건드리지 않는다(색이 끼지 않게)
        var gray = SceneColorHarmonizer.Correct(Stats(120, 120, 120), reference);
        Assert.Equal((0.0, 0.0, 0.0, 1.0), (gray.Red, gray.Green, gray.Blue, gray.Saturation));

        // 이미 기준과 같은 컷 → 보정 없음(필터 null)
        var same = SceneColorHarmonizer.Correct(reference, reference);
        Assert.True(same.IsIdentity);
        Assert.Null(SceneColorHarmonizer.BuildFilter(same));
        Assert.True(SceneColorHarmonizer.Correct(Stats(151, 120, 100), reference).IsIdentity);   // 불감대
    }

    [Fact]
    public void Harmonizer_BuildFilter_CompilesEqAndColorbalance_InvariantCulture()
    {
        var saved = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("de-DE");   // 소수점 쉼표 문화권에서도 필터 문자열은 점
            // 색 균형은 암부·중간·명부 세 영역에 같은 값(중간 톤만 걸면 FFmpeg 실측상 평균 색조가 움직이지 않는다)
            // ⚡ 8차: colorbalance(세 영역 균일 v) = 채널별 clip(x+round(0.7·v·maxval)) → lutrgb(비트 동일 · 실측은 PhotoStoryEighthPassTests)
            Assert.Equal("eq=gamma=1.25:saturation=1.1,lutrgb=r=val+round(-0.049*maxval):b=val+round(0.0455*maxval)", SceneColorHarmonizer.BuildFilter(new SceneToneCorrection(1.25, 1, 1.1, -0.07, 0, 0.065)));
            Assert.Equal("eq=contrast=0.95", SceneColorHarmonizer.BuildFilter(new SceneToneCorrection(1, 0.95, 1, 0, 0, 0)));
            Assert.Equal("eq=gamma=0.9:contrast=1.05:saturation=0.92", SceneColorHarmonizer.BuildFilter(new SceneToneCorrection(0.9, 1.05, 0.92, 0, 0, 0)));
            Assert.Equal("lutrgb=g=val+round(0.014*maxval)", SceneColorHarmonizer.BuildFilter(new SceneToneCorrection(1, 1, 1, 0, 0.02, 0)));
            Assert.Null(SceneColorHarmonizer.BuildFilter(SceneToneCorrection.Identity));
        }
        finally { CultureInfo.CurrentCulture = saved; }
    }

    [Fact]
    public void Harmonizer_Harmonize_ReturnsPerCutFilters_OnlyWhereNeeded()
    {
        var filters = SceneColorHarmonizer.Harmonize([Stats(150, 120, 100), Stats(150, 120, 100), Stats(60, 48, 40, 12), null, Stats(150, 120, 100)]);
        Assert.Equal(5, filters.Length);
        Assert.Null(filters[0]);
        Assert.Null(filters[1]);
        Assert.StartsWith("eq=gamma=1.25", filters[2]);
        Assert.Null(filters[3]);                                                // 측정 실패 컷은 그대로
        Assert.Null(filters[4]);
        Assert.All(SceneColorHarmonizer.Harmonize([Stats(60, 48, 40), null]), Assert.Null);   // 측정 2장 미만
    }

    [Fact]
    public void Harmonizer_RgbExtractArgs_OneSmallFrame_AndVideoSeek()
    {
        var a = SceneColorHarmonizer.BuildRgbExtractArgs("p.jpg", "o.rgb");
        Assert.DoesNotContain("-ss", a);
        Assert.Equal("scale=64:64:flags=area,format=rgb24", a[Array.IndexOf(a, "-vf") + 1]);
        Assert.Equal("1", a[Array.IndexOf(a, "-frames:v") + 1]);
        Assert.Equal("rgb24", a[Array.IndexOf(a, "-pix_fmt") + 1]);
        var v = SceneColorHarmonizer.BuildRgbExtractArgs("c.mp4", "o.rgb", SceneColorHarmonizer.VideoSeekSec);
        Assert.True(Array.IndexOf(v, "-ss") < Array.IndexOf(v, "-i"));
        Assert.Equal("0.3", v[Array.IndexOf(v, "-ss") + 1]);
    }

    [Fact]
    public void ClipArgs_ToneFilter_SitsAfterMotionBeforeFinishChain_AndNullKeepsThePreviousGraph()
    {
        const string tone = "eq=gamma=1.12,colorbalance=rm=-0.04:gm=0:bm=0.03";
        var plain = PhotoStoryComposer.BuildStillClipArgs("p.jpg", "zoom_in", 2.5, 1920, 1080, true, "o.mp4", PhotoStoryRenderProfile.Master, false, SubjectFocalPoint.Center)!;
        Assert.Equal(plain, PhotoStoryComposer.BuildStillClipArgs("p.jpg", "zoom_in", 2.5, 1920, 1080, true, "o.mp4", PhotoStoryRenderProfile.Master, false, SubjectFocalPoint.Center, toneFilter: null)!);
        var toned = Graph(PhotoStoryComposer.BuildStillClipArgs("p.jpg", "zoom_in", 2.5, 1920, 1080, true, "o.mp4", PhotoStoryRenderProfile.Master, false, SubjectFocalPoint.Center, tone)!);
        var finish = PhotoStoryComposer.BuildFinishChain(true);
        Assert.Contains("," + tone + "," + finish + ",format=yuv420p[psv]", toned);   // 통일된 톤 위에 시네마틱 색보정
        Assert.Equal(Graph(plain).Replace("," + finish, "," + tone + "," + finish, StringComparison.Ordinal), toned);

        var video = PhotoStoryComposer.BuildVideoClipArgs("c.mp4", 3, 1920, 1080, true, "o.mp4", PhotoStoryRenderProfile.Master, false);
        Assert.Equal(video, PhotoStoryComposer.BuildVideoClipArgs("c.mp4", 3, 1920, 1080, true, "o.mp4", PhotoStoryRenderProfile.Master, false, toneFilter: " "));
        Assert.Contains("stop_duration=3," + tone + "," + finish, Graph(PhotoStoryComposer.BuildVideoClipArgs("c.mp4", 3, 1920, 1080, true, "o.mp4", PhotoStoryRenderProfile.Master, false, tone)));
        // ⚡ 프리뷰(마감 체인 없음 · 색보정 OFF)에서도 색감 통일은 유지 — 본 렌더와 같은 톤을 미리 본다
        Assert.Contains("," + tone + ",format=yuv420p[psv]", Graph(PhotoStoryComposer.BuildStillClipArgs("p.jpg", "zoom_in", 2.5, 854, 480, false, "o.mp4", PhotoStoryRenderProfile.Preview, false, SubjectFocalPoint.Center, tone)!));
    }

    [Fact]
    public async Task Render_AutoColorHarmonize_AppliesPerCutFilters_AndToggleOffSkipsAnalysis()
    {
        var project = new PhotoStoryProject { Title = "색감", BrandOutro = false, TransitionSfx = false };
        var names = new[] { "office.jpg", "outdoor.jpg", "factory_dark.jpg", "lobby.jpg" };
        foreach (var n in names) project.Cards.Add(new PhotoStoryCard { ImagePath = Media(n), DurationSec = 2.0 });
        var analyzed = new List<string>();
        Func<string, string, string, CancellationToken, Task<SceneToneStats?>> tone = (_, path, _, _) =>
        {
            lock (analyzed) analyzed.Add(Path.GetFileName(path));
            return Task.FromResult<SceneToneStats?>(Path.GetFileName(path).StartsWith("factory", StringComparison.Ordinal) ? Stats(60, 48, 40, 12) : Stats(150, 120, 100));
        };
        var calls = new List<string[]>();
        var runner = Recorder(calls);
        var service = new PhotoStoryService(() => "ffmpeg", runner, Stitcher(runner)) { ToneAnalyzer = tone };

        var r = await service.RenderAsync(project, Path.Combine(_dir, "h1", "tone_full.mp4"), null, null);
        Assert.True(r.Ok, r.Message);
        Assert.Equal(names.OrderBy(x => x), analyzed.OrderBy(x => x));
        var clips = calls.Where(IsClip).OrderBy(a => a[^1], StringComparer.Ordinal).ToArray();
        Assert.Equal(4, clips.Length);
        Assert.Contains("eq=gamma=1.25", Graph(clips[2]));                       // 어두운 공장 컷만 보정
        Assert.DoesNotContain("eq=gamma", Graph(clips[0]));
        Assert.DoesNotContain("eq=gamma", Graph(clips[1]));
        Assert.DoesNotContain("eq=gamma", Graph(clips[3]));
        Assert.Contains("🎨 색감 통일 1컷", r.Message);

        // 토글 OFF → 분석하지 않고 필터도 없다
        analyzed.Clear();
        calls.Clear();
        project.AutoColorHarmonize = false;
        r = await service.RenderAsync(project, Path.Combine(_dir, "h2", "plain_full.mp4"), null, null);
        Assert.True(r.Ok, r.Message);
        Assert.Empty(analyzed);
        Assert.All(calls.Where(IsClip), a => Assert.DoesNotContain("eq=gamma", Graph(a)));
        Assert.DoesNotContain("🎨 색감 통일", r.Message);

        // 분석기 예외 → 보정 없이 렌더는 계속
        project.AutoColorHarmonize = true;
        var broken = new PhotoStoryService(() => "ffmpeg", runner, Stitcher(runner)) { ToneAnalyzer = static (_, _, _, _) => throw new IOException("decode") };
        Assert.True((await broken.RenderAsync(project, Path.Combine(_dir, "h3", "broken_full.mp4"), null, null)).Ok);
    }

    // ───────────── 4. 🛡 납품 무결성 게이트 ─────────────

    private static VideoStitchResult Stitched(bool bgm = false, bool subs = false, bool outro = false, bool sfx = false, bool clip = false)
        => new(true, false, "o.mp4", 4, "ok") { BgmMixed = bgm, SubtitlesBurned = subs, OutroAppended = outro, SfxMixed = sfx, ClipAudioMixed = clip };

    [Fact]
    public void DeliveryGate_FlagsEveryRequestedElementThatDidNotLand()
    {
        var want = new PhotoStoryDeliveryExpectation(Bgm: true, Subtitles: true, Outro: true, TransitionSfx: true, ClipAudio: true, 1920, 1080, 10);
        var none = PhotoStoryDeliveryGate.Evaluate(want, Stitched(), null, probeAttempted: false);
        Assert.False(none.IsDeliverable);
        Assert.False(none.Probed);
        Assert.Equal(PhotoStoryDeliveryIssue.BgmMissing | PhotoStoryDeliveryIssue.SubtitlesMissing | PhotoStoryDeliveryIssue.OutroMissing
                   | PhotoStoryDeliveryIssue.TransitionSfxMissing | PhotoStoryDeliveryIssue.ClipAudioMissing, none.Issues);
        Assert.StartsWith("⚠ 납품 전 확인 필요 — ", none.SummaryKo);
        foreach (var word in new[] { "배경 음악 누락", "자막 번인 누락", "브랜드 아웃트로 누락", "전환 효과음 누락", "영상 원본 오디오 누락" }) Assert.Contains(word, none.SummaryKo);

        var all = PhotoStoryDeliveryGate.Evaluate(want, Stitched(true, true, true, true, true), null, probeAttempted: false);
        Assert.True(all.IsDeliverable);
        Assert.StartsWith("✅ 납품 검수 통과", all.SummaryKo);

        // 요청하지 않은 요소는 없어도 통과
        var bare = new PhotoStoryDeliveryExpectation(false, false, false, false, false, 1920, 1080, 10);
        Assert.True(PhotoStoryDeliveryGate.Evaluate(bare, Stitched(), null, false).IsDeliverable);
    }

    [Fact]
    public void DeliveryGate_ProbesTheFinishedFile_ForAudioDurationResolutionAndReadability()
    {
        var want = new PhotoStoryDeliveryExpectation(true, false, true, false, false, 1920, 1080, 10);
        var done = Stitched(bgm: true, outro: true);
        Assert.True(PhotoStoryDeliveryGate.Evaluate(want, done, new PhotoStoryDeliveryProbe(1920, 1080, true, 11.52), true).IsDeliverable);   // 본편 10 + 아웃트로 1.5
        Assert.True(PhotoStoryDeliveryGate.Evaluate(want, done, new PhotoStoryDeliveryProbe(1920, 1080, true, 11.52), true).Probed);

        Assert.Equal(PhotoStoryDeliveryIssue.AudioStreamMissing, PhotoStoryDeliveryGate.Evaluate(want, done, new PhotoStoryDeliveryProbe(1920, 1080, false, 11.5), true).Issues);
        Assert.Equal(PhotoStoryDeliveryIssue.DurationDrift, PhotoStoryDeliveryGate.Evaluate(want, done, new PhotoStoryDeliveryProbe(1920, 1080, true, 7.0), true).Issues);   // 컷 누락/잘림
        Assert.Equal(PhotoStoryDeliveryIssue.ResolutionMismatch, PhotoStoryDeliveryGate.Evaluate(want, done, new PhotoStoryDeliveryProbe(1280, 720, true, 11.5), true).Issues);
        Assert.Equal(PhotoStoryDeliveryIssue.Unreadable, PhotoStoryDeliveryGate.Evaluate(want, done, null, true).Issues);
        Assert.Equal(PhotoStoryDeliveryIssue.Unreadable, PhotoStoryDeliveryGate.Evaluate(want, done, new PhotoStoryDeliveryProbe(0, 0, false, 0), true).Issues);
        // 아웃트로가 실제로 붙지 않았으면 길이 기준에서 1.5초를 뺀다 → 누락 1건만 보고(길이 이중 보고 없음)
        Assert.Equal(PhotoStoryDeliveryIssue.OutroMissing, PhotoStoryDeliveryGate.Evaluate(want, Stitched(bgm: true), new PhotoStoryDeliveryProbe(1920, 1080, true, 10.02), true).Issues);
    }

    [Fact]
    public void DeliveryGate_Expect_ReadsTheProjectConfiguration()
    {
        var project = new PhotoStoryProject { BrandOutro = true, OutroCompany = "한빛정밀", TransitionSfx = true, BgmId = BuiltInBgmLibraryService.LocalFileId };
        project.Cards.Add(new PhotoStoryCard { ImagePath = "a.jpg", DurationSec = 2.0, Caption = "창립 30주년" });
        project.Cards.Add(new PhotoStoryCard { ImagePath = "b.jpg", DurationSec = 3.0, MotionKey = PromptFlowStudio.Services.Storyboard.CinematicMotionPresets.WhipPan.Key });
        var e = PhotoStoryDeliveryGate.Expect(project, 1920, 1080, audibleVideoCuts: 1, _ => false);
        Assert.Equal(new PhotoStoryDeliveryExpectation(true, true, true, true, true, 1920, 1080, e.DurationSec), e);
        Assert.Equal(4.7, e.DurationSec, 6);   // 2.0 + 3.0 − 휩 팬 겹침 0.30(아웃트로는 실제로 붙었을 때만 더한다)

        // 음악 없음 · 자막 없음 · 휩 팬 없음(효과음 자리 없음) · 아웃트로 문구/로고 없음 → 아무것도 요구하지 않는다
        var plain = new PhotoStoryProject { BrandOutro = true, TransitionSfx = true };
        plain.Cards.Add(new PhotoStoryCard { ImagePath = "a.jpg", DurationSec = 2.0 });
        Assert.Equal(new PhotoStoryDeliveryExpectation(false, false, false, false, false, 1080, 1920, 2.0), PhotoStoryDeliveryGate.Expect(plain, 1080, 1920, 0, _ => false));
    }

    private PhotoStoryProject BgmProject(out string bgm)
    {
        bgm = Media("corp_bgm.wav");
        var project = new PhotoStoryProject { Title = "납품", BrandOutro = false, TransitionSfx = false, AutoColorHarmonize = false, BgmId = BuiltInBgmLibraryService.LocalFileId, BgmPath = bgm };
        project.Cards.Add(new PhotoStoryCard { ImagePath = Media("d0.jpg"), DurationSec = 2.0, Caption = "신뢰의 30년" });
        project.Cards.Add(new PhotoStoryCard { ImagePath = Media("d1.jpg"), DurationSec = 2.0 });
        return project;
    }

    [Fact]
    public async Task Render_WhenBgmMixSilentlyFails_KeepsTheVideoButReportsItAsNotDeliverable()
    {
        var project = BgmProject(out var bgm);
        var calls = new List<string[]>();
        var runner = Recorder(calls, IsMix);   // BGM 믹스만 실패
        var service = new PhotoStoryService(() => "ffmpeg", runner, Stitcher(runner));
        var output = Path.Combine(_dir, "g1", "deliver_full.mp4");

        var r = await service.RenderAsync(project, output, new StitchBgm(bgm, 40), null);
        Assert.True(r.Ok, r.Message);                                          // 부분 구제 — 영상은 살린다
        Assert.True(File.Exists(output));
        Assert.NotNull(r.Delivery);
        Assert.False(r.Delivery.IsDeliverable);
        Assert.Equal(PhotoStoryDeliveryIssue.BgmMissing, r.Delivery.Issues);
        Assert.Contains("⚠ 납품 전 확인 필요 — 배경 음악 누락", r.Message);
        Assert.StartsWith("📸 포토 스토리 2장", r.Message);

        // 같은 구성이 정상 완료되면 통과
        calls.Clear();
        var okRunner = Recorder(calls);
        var ok = await new PhotoStoryService(() => "ffmpeg", okRunner, Stitcher(okRunner)).RenderAsync(project, Path.Combine(_dir, "g2", "deliver_full.mp4"), new StitchBgm(bgm, 40), null);
        Assert.True(ok.Ok, ok.Message);
        Assert.True(ok.Delivery!.IsDeliverable, ok.Delivery.SummaryKo);
        Assert.False(ok.Delivery.Probed);                                      // 주입 실행기 = 요청/적용 대조만
        Assert.Contains("✅ 납품 검수 통과", ok.Message);

        // 음악을 골랐는데 음원을 준비하지 못해 bgm 이 null 로 넘어온 경우도 누락
        var noBgm = await new PhotoStoryService(() => "ffmpeg", okRunner, Stitcher(okRunner)).RenderAsync(project, Path.Combine(_dir, "g3", "deliver_full.mp4"), null, null);
        Assert.Equal(PhotoStoryDeliveryIssue.BgmMissing, noBgm.Delivery!.Issues);
    }

    [Fact]
    public async Task Render_DeliveryProbe_CatchesTruncatedOrUnreadableFinalFiles_AndPreviewSkipsTheGate()
    {
        var project = BgmProject(out var bgm);
        var calls = new List<string[]>();
        var runner = Recorder(calls);
        PhotoStoryService With(Func<string, string, CancellationToken, Task<PhotoStoryDeliveryProbe?>> prober)
            => new(() => "ffmpeg", runner, Stitcher(runner)) { DeliveryProber = prober };

        var good = await With((_, _, _) => Task.FromResult<PhotoStoryDeliveryProbe?>(new PhotoStoryDeliveryProbe(1920, 1080, true, 4.02)))
            .RenderAsync(project, Path.Combine(_dir, "p1", "x_full.mp4"), new StitchBgm(bgm, 40), null);
        Assert.True(good.Delivery!.IsDeliverable, good.Delivery.SummaryKo);
        Assert.True(good.Delivery.Probed);
        Assert.Contains("완성 파일 실측 일치", good.Message);

        var cut = await With((_, _, _) => Task.FromResult<PhotoStoryDeliveryProbe?>(new PhotoStoryDeliveryProbe(1920, 1080, true, 2.0)))
            .RenderAsync(project, Path.Combine(_dir, "p2", "x_full.mp4"), new StitchBgm(bgm, 40), null);
        Assert.Equal(PhotoStoryDeliveryIssue.DurationDrift, cut.Delivery!.Issues);

        var unreadable = await With((_, _, _) => Task.FromResult<PhotoStoryDeliveryProbe?>(null))
            .RenderAsync(project, Path.Combine(_dir, "p3", "x_full.mp4"), new StitchBgm(bgm, 40), null);
        Assert.Equal(PhotoStoryDeliveryIssue.Unreadable, unreadable.Delivery!.Issues);

        var crash = await With((_, _, _) => throw new InvalidOperationException("ffprobe crash"))
            .RenderAsync(project, Path.Combine(_dir, "p4", "x_full.mp4"), new StitchBgm(bgm, 40), null);
        Assert.True(crash.Ok);
        Assert.Equal(PhotoStoryDeliveryIssue.Unreadable, crash.Delivery!.Issues);

        // ⚡ 프리뷰는 납품물이 아니다 → 게이트 없음
        var probed = 0;
        var preview = await With((_, _, _) => { probed++; return Task.FromResult<PhotoStoryDeliveryProbe?>(null); })
            .RenderWithProfileAsync(project, Path.Combine(_dir, "p5", "x_preview.mp4"), new StitchBgm(bgm, 40), null, PhotoStoryRenderProfile.Preview);
        Assert.True(preview.Ok, preview.Message);
        Assert.Null(preview.Delivery);
        Assert.Equal(0, probed);
    }

    [Fact]
    public async Task Render_CanceledDuringMastering_RemovesTheHalfFinishedFile_SoItCannotBeMistakenForADeliverable()
    {
        var project = BgmProject(out var bgm);
        var output = Path.Combine(_dir, "c1", "cancel_full.mp4");
        using var cts = new CancellationTokenSource();
        var stitchedBeforeCancel = false;
        var calls = new List<string[]>();
        FfmpegRunner runner = (_, args, _) =>
        {
            var a = args.ToArray();
            lock (calls) calls.Add(a);
            if (IsMix(a))
            {
                stitchedBeforeCancel = File.Exists(output);   // 합본(무음 · 자막/BGM 없음)은 이미 최종 파일명으로 존재
                cts.Cancel();
                return Task.FromResult(false);
            }
            File.WriteAllText(a[^1], "out");
            return Task.FromResult(true);
        };
        var r = await new PhotoStoryService(() => "ffmpeg", runner, Stitcher(runner)).RenderAsync(project, output, new StitchBgm(bgm, 40), null, null, cts.Token);
        Assert.False(r.Ok);
        Assert.Equal("취소됨", r.Message);
        Assert.Null(r.Delivery);
        Assert.True(stitchedBeforeCancel, "전제 — 취소 시점에 반제품이 최종 경로에 있어야 한다");
        Assert.False(File.Exists(output), "취소된 반제품이 최종 파일명으로 남았다");
        Assert.Empty(Directory.GetFileSystemEntries(Path.GetDirectoryName(output)!));   // 자막 · 작업/세션 폴더까지 정리
    }

    [Fact]
    public async Task Render_FailedBeforeStitch_LeavesAnEarlierFinishedFileAtTheSamePathUntouched()
    {
        var project = BgmProject(out _);
        var output = Path.Combine(_dir, "k1", "keep_full.mp4");
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        File.WriteAllText(output, "어제 납품한 완성본");
        File.SetLastWriteTimeUtc(output, DateTime.UtcNow.AddHours(-3));
        var calls = new List<string[]>();
        var runner = Recorder(calls, IsClip);   // 사진 클립 렌더부터 실패 → 합본에 도달하지 못함
        var r = await new PhotoStoryService(() => "ffmpeg", runner, Stitcher(runner)).RenderAsync(project, output, null, null);
        Assert.False(r.Ok);
        Assert.True(File.Exists(output));
        Assert.Equal("어제 납품한 완성본", File.ReadAllText(output));

        // 정리 규칙 단위 확인 — 이번 실행 이후에 쓰인 파일만 지운다
        var fresh = Path.Combine(_dir, "k1", "fresh_full.mp4");
        File.WriteAllText(fresh, "partial");
        File.WriteAllText(Path.ChangeExtension(fresh, ".srt"), "1");
        PhotoStoryService.DeletePartialOutput(fresh, DateTime.UtcNow.AddMinutes(-1));
        Assert.False(File.Exists(fresh));
        Assert.False(File.Exists(Path.ChangeExtension(fresh, ".srt")));
        PhotoStoryService.DeletePartialOutput(output, DateTime.UtcNow.AddMinutes(-1));
        Assert.True(File.Exists(output));
    }

    [Fact]
    public async Task ViewModel_ShowsNonDeliverableRenderAsWarning_AndClearsItOnTheNextCleanRender()
    {
        var bgm = Media("vm_bgm.wav");
        var failMix = true;
        var calls = new List<string[]>();
        var runner = Recorder(calls, a => failMix && IsMix(a));
        using var vm = new PhotoStoryViewModel(new PhotoStoryService(() => "ffmpeg", runner, Stitcher(runner)),
            new BuiltInBgmLibraryService(Path.Combine(_dir, "bgmlib"), () => null, null), _ => Task.FromResult<TransitionSfxClip?>(null));
        Assert.Equal(2, vm.AddPhotos([Media("v0.jpg"), Media("v1.jpg")]));
        vm.Project.BgmId = BuiltInBgmLibraryService.LocalFileId;
        vm.Project.BgmPath = bgm;
        vm.Project.AutoColorHarmonize = false;
        vm.NotifyOptionsChanged();

        var r = await vm.RenderAsync(Path.Combine(_dir, "vm1", "vm_full.mp4"));
        Assert.True(r!.Ok, r.Message);
        Assert.NotNull(vm.LastOutputPath);                                     // 영상은 만들어졌지만
        Assert.True(vm.StatusIsError);                                         // 경고색으로 — 납품 전에 반드시 보이게
        Assert.False(vm.LastDelivery!.IsDeliverable);
        Assert.Contains("배경 음악 누락", vm.Status);

        failMix = false;
        r = await vm.RenderAsync(Path.Combine(_dir, "vm2", "vm_full.mp4"));
        Assert.True(r!.Ok, r.Message);
        Assert.False(vm.StatusIsError);
        Assert.True(vm.LastDelivery!.IsDeliverable);

        vm.Clear();
        Assert.Null(vm.LastDelivery);
    }

    // ───────────── 3. 🧪 벽시계 경합 격리 ─────────────

    [Fact]
    public void WallClockBudgetSuites_RunInTheSerialWallClockCollection()
    {
        foreach (var type in new[] { typeof(RenderQueueResilienceTests), typeof(StoryboardRenderPipelineE2eTests) })
        {
            var attr = Assert.Single(type.GetCustomAttributes(typeof(CollectionAttribute), false));
            var name = System.Reflection.CustomAttributeData.GetCustomAttributes(type)
                .Single(d => d.AttributeType == typeof(CollectionAttribute)).ConstructorArguments[0].Value as string;
            Assert.NotNull(attr);
            Assert.Equal("SerialWallClock", name);
        }
        var def = Assert.Single(typeof(SerialWallClockCollection).GetCustomAttributes(typeof(CollectionDefinitionAttribute), false));
        Assert.True(((CollectionDefinitionAttribute)def).DisableParallelization);
    }
}
