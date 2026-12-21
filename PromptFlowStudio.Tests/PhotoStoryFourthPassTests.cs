using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using PromptFlowStudio.Services.Render;
using Xunit;

namespace PromptFlowStudio.Tests;

/// <summary>
/// 🔬 포토 스토리 4차 — ① 스틸 업스케일 마감 cas 0.50(영상 카드 0.35 유지) ② 그레인 자막 번인 패스 이동 ③ BGM 오디오 병렬 마스터 · 컷 캐시 적중 시 프로브 메타 재사용.
/// </summary>
public sealed class PhotoStoryFourthPassTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pfs_photostory_4th_" + Guid.NewGuid().ToString("N"));

    public PhotoStoryFourthPassTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static string Graph(string[] args) => args[Array.IndexOf(args, "-filter_complex") + 1];

    private static PhotoStoryLook FilmLook() => new(false, false, FilmTexture: true, false);

    private const string ProbeJson = """
        {"streams":[{"codec_name":"h264","codec_type":"video","width":1920,"height":1080,"pix_fmt":"yuv420p","sample_aspect_ratio":"1:1","r_frame_rate":"24/1"}],
         "format":{"duration":"3.000000"}}
        """;

    // ───────────── ① 스틸 cas(9차: 720p 0.25 → lanczos) · 영상 카드 0.35 ─────────────

    [Fact]
    public void FastRender_StillUsesOwnCas_VideoCardKeepsCas035()
    {
        Assert.Equal("cas=strength=0.25", PhotoStoryComposer.StillPreUpscaleSharpenFilter);
        var (w, h) = PhotoStoryRenderProfile.Fast.Size(false);
        var still = Graph(PhotoStoryComposer.BuildStillClipArgs("p.jpg", "zoom_in", 3.0, w, h, true, "o.mp4", PhotoStoryRenderProfile.Fast, false, SubjectFocalPoint.Center, null, FilmLook())!);
        Assert.Contains(",cas=strength=0.25,scale=1920:1080:flags=lanczos,", still);
        Assert.DoesNotContain("cas=strength=0.35", still);
        var video = Graph(PhotoStoryComposer.BuildVideoClipArgs("c.mp4", 3.0, w, h, true, "o.mp4", PhotoStoryRenderProfile.Fast, false, null, lowResAiVideo: false, FilmLook()));
        Assert.Contains(",scale=1920:1080:flags=lanczos,cas=strength=0.35,", video);
        // 4인자 = 영상 기본(종전 문자열)
        Assert.Equal(PhotoStoryComposer.BuildUpscaleTail(PhotoStoryRenderProfile.Fast, w, h, FilmLook(), stillPhoto: false), PhotoStoryComposer.BuildUpscaleTail(PhotoStoryRenderProfile.Fast, w, h, FilmLook()));
        // 본 렌더(1080p 직접 연산) 는 업스케일 마감이 없어 영향 없음
        Assert.Equal("", PhotoStoryComposer.BuildUpscaleTail(PhotoStoryRenderProfile.Master, 1920, 1080, FilmLook(), stillPhoto: true));
    }

    // ───────────── ② 그레인 번인 패스 이동 ─────────────

    [Fact]
    public void GrainAtMaster_RemovesGrainFromCutGraphs_KeepsVignette_AndExposesDeferredFilter()
    {
        var look = FilmLook();
        Assert.Null(look.DeferredGrainFilter);
        var deferred = look with { GrainAtMaster = true };
        Assert.Equal(MotionFilterCompiler.FilmGrainFilter, deferred.DeferredGrainFilter);
        Assert.Equal(MotionFilterCompiler.FilmGrainSubtleFilter, (deferred with { SubtleGrain = true }).DeferredGrainFilter);
        Assert.Null((deferred with { FilmTexture = false }).DeferredGrainFilter);   // 질감 OFF = 미룰 그레인 없음

        var (w, h) = PhotoStoryRenderProfile.Fast.Size(false);
        foreach (var profile in new[] { PhotoStoryRenderProfile.Fast, PhotoStoryRenderProfile.Master })
        {
            var (cw, ch) = profile.UpscaleMaster ? (w, h) : (1920, 1080);
            var before = Graph(PhotoStoryComposer.BuildStillClipArgs("p.jpg", "zoom_in", 3.0, cw, ch, false, "o.mp4", profile, false, SubjectFocalPoint.Center, null, look)!);
            var after = Graph(PhotoStoryComposer.BuildStillClipArgs("p.jpg", "zoom_in", 3.0, cw, ch, false, "o.mp4", profile, false, SubjectFocalPoint.Center, null, deferred)!);
            Assert.Contains("noise=", before);
            Assert.DoesNotContain("noise=", after);
            Assert.Contains(MotionFilterCompiler.FilmVignetteFilter, after);                                 // 비네팅은 컷에 유지
            Assert.Equal(before.Replace("," + MotionFilterCompiler.FilmGrainFilter, "", StringComparison.Ordinal), after);   // 그레인만 빠짐
            var video = Graph(PhotoStoryComposer.BuildVideoClipArgs("c.mp4", 3.0, cw, ch, false, "o.mp4", profile, false, null, false, deferred));
            Assert.DoesNotContain("noise=", video);
        }
    }

    [Fact]
    public void WithBurnPreFilter_InsertsBeforeSubtitles_AfterMasterFilter_NullKeepsArgs()
    {
        var burn = FFmpegVideoStitchService.BuildSubtitleBurnArgs("in.mp4", "s.srt", null, "out.mp4");
        Assert.Same(burn, FFmpegVideoStitchService.WithBurnPreFilter(burn, null));
        var g = FFmpegVideoStitchService.WithBurnPreFilter(burn, MotionFilterCompiler.FilmGrainFilter);
        Assert.NotSame(burn, g);
        Assert.StartsWith(MotionFilterCompiler.FilmGrainFilter + ",subtitles=", g[Array.IndexOf(g, "-vf") + 1]);   // 자막 아래(먼저)
        Assert.StartsWith("subtitles=", burn[Array.IndexOf(burn, "-vf") + 1]);                                         // 원본 불변

        var master = FFmpegVideoStitchService.BuildMasterBurnArgs("in.mp4", "scale=1920:1080,cas=strength=0.35", "s.srt", null, "out.mp4");
        var mg = FFmpegVideoStitchService.WithBurnPreFilter(master, MotionFilterCompiler.FilmGrainFilter);
        Assert.StartsWith("scale=1920:1080,cas=strength=0.35," + MotionFilterCompiler.FilmGrainFilter + ",subtitles=", mg[Array.IndexOf(mg, "-vf") + 1]);   // 선명화 뒤
    }

    // ───────────── ③ BGM 오디오 병렬 마스터 ─────────────

    [Fact]
    public void BgmAudioOnlyArgs_SameGraphAsSilentMasterMix_NoVideoInputRead_Measurable()
    {
        var duck = new[] { new AudioDuckWindow(1.0, 2.5) };
        var mix = FFmpegVideoStitchService.BuildBgmMixArgs("v.mp4", "b.mp3", 12.0, 40, false, "o.mp4", false, duck, masterLimiter: true, clipAudioPath: null);
        var a = FFmpegVideoStitchService.BuildBgmAudioOnlyArgs("b.mp3", 12.0, 40, duck, "o.m4a");
        Assert.Equal(Graph(mix), Graph(a));                                       // 덕킹 · 리미터 · −14 LUFS 그래프 동일
        Assert.DoesNotContain("v.mp4", a);
        Assert.DoesNotContain("0:v:0", a);
        Assert.DoesNotContain("-c:v", a);
        Assert.Contains("-vn", a);
        Assert.Equal("anullsrc=r=44100:cl=stereo", a[Array.IndexOf(a, "lavfi") + 2]);
        Assert.Equal("b.mp3", a[Array.LastIndexOf(a, "-i") + 1]);                   // 입력 1 = BGM(그래프의 [1:a])
        Assert.Equal("o.m4a", a[^1]);
        Assert.NotNull(FFmpegVideoStitchService.BuildLoudnessMeasureArgs(a));       // 2패스 실측 가능
        Assert.Contains(":linear=true", Graph(FFmpegVideoStitchService.ApplyMeasuredLoudness(a, new(-20, -3, 5, -30, 0.2))));

        var mux = FFmpegVideoStitchService.BuildAudioMuxArgs("v.mp4", "o.m4a", 12.0, "x.mp4");
        Assert.Equal(new[] { "-y", "-hide_banner", "-loglevel", "error", "-i", "v.mp4", "-i", "o.m4a", "-map", "0:v:0", "-map", "1:a:0", "-c", "copy", "-t", "12", "-movflags", "+faststart", "x.mp4" }, mux);
    }

    // ───────────── ③ 컷 캐시 적중 시 프로브 메타 재사용 ─────────────

    [Fact]
    public async Task ProbeCache_SeedServesWithoutProbe_RawJsonTracksFingerprint()
    {
        var clip = Path.Combine(_dir, "cut.mp4");
        File.WriteAllText(clip, "video-bytes");
        var runs = 0;
        var cache = new MediaProbeCache((_, _, _) => { Interlocked.Increment(ref runs); return Task.FromResult<string?>(ProbeJson); });
        Assert.Null(cache.RawJsonFor(clip));                    // 측정 전
        Assert.False(cache.Seed(clip, "not json"));             // 손상 메타 = 아무것도 안 바꿈
        Assert.False(cache.Seed(Path.Combine(_dir, "none.mp4"), ProbeJson));
        Assert.True(cache.Seed(clip, ProbeJson));
        var info = await cache.GetAsync("ffmpeg", clip);
        Assert.Equal(0, runs);                                  // 🗂 ffprobe 0회
        Assert.Equal(3.0, info!.DurationSec);
        Assert.Equal(1920, info.Probe!.Width);
        Assert.Equal(ProbeJson, cache.RawJsonFor(clip));

        File.WriteAllText(clip, "changed-bytes-longer");       // 파일이 바뀌면 메타 무효
        Assert.Null(cache.RawJsonFor(clip));
        await cache.GetAsync("ffmpeg", clip);
        Assert.Equal(1, runs);
        Assert.Equal(ProbeJson, cache.RawJsonFor(clip));       // 실측 결과의 원본 JSON 보관
        cache.Invalidate(clip);
        Assert.Null(cache.RawJsonFor(clip));
    }

    [Fact]
    public void CutCache_ProbeSidecar_StoreReadReplaceAndTrim()
    {
        var cache = Path.Combine(_dir, "cache");
        var clip = Path.Combine(_dir, "clip.mp4");
        File.WriteAllText(clip, "clip-bytes");
        Assert.False(PhotoStoryCutCache.StoreProbe(cache, "k1", ProbeJson));     // 클립 없는 키 = 저장 안 함
        Assert.True(PhotoStoryCutCache.Store(cache, "k1", clip));
        Assert.Null(PhotoStoryCutCache.TryReadProbe(cache, "k1"));
        Assert.False(PhotoStoryCutCache.StoreProbe(cache, "k1", " "));
        Assert.True(PhotoStoryCutCache.StoreProbe(cache, "k1", ProbeJson));
        Assert.Equal(ProbeJson, PhotoStoryCutCache.TryReadProbe(cache, "k1"));
        Assert.True(PhotoStoryCutCache.Store(cache, "k1", clip));               // 클립 재저장 = 낡은 메타 폐기
        Assert.Null(PhotoStoryCutCache.TryReadProbe(cache, "k1"));
        Assert.True(PhotoStoryCutCache.StoreProbe(cache, "k1", ProbeJson));

        File.SetLastWriteTimeUtc(PhotoStoryCutCache.EntryPath(cache, "k1"), DateTime.UtcNow.AddHours(-1));   // 가장 오래된 항목
        Assert.True(PhotoStoryCutCache.Store(cache, "k2", clip));
        Assert.Equal(1, PhotoStoryCutCache.Trim(cache, maxBytes: 1 << 20, maxFiles: 1));
        Assert.False(File.Exists(PhotoStoryCutCache.EntryPath(cache, "k1")));
        Assert.False(File.Exists(PhotoStoryCutCache.ProbePath(cache, "k1")));   // 사이드카도 함께 정리
        Assert.True(File.Exists(PhotoStoryCutCache.EntryPath(cache, "k2")));
    }
}
