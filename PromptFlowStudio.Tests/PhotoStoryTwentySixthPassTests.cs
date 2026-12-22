using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PromptFlowStudio.Services.Render;
using Xunit;
using LoudnessMeasurement = PromptFlowStudio.Services.Render.FFmpegVideoStitchService.LoudnessMeasurement;

namespace PromptFlowStudio.Tests;

/// <summary>
/// 📸 포토 스토리 26차 — ① BGM 마스터 오디오 캐시(<c>bgma_</c>) ② 아웃트로 준비(본편 프로브 · 클립)와 BGM 오디오 마스터 꼬리 겹침.
/// 가짜 실행기 · 가짜 결합 프로브로 흐름(호출 유무 · 순서 · 적중 집계 · 무효화 · 제한 시간 의미)을 고정한다. 실 ffmpeg 실측은 <see cref="PhotoStoryQualityGuardRealFfmpegTests"/>.
/// </summary>
public sealed class PhotoStoryTwentySixthPassTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pfs_photostory_26th_" + Guid.NewGuid().ToString("N"));

    public PhotoStoryTwentySixthPassTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private const string X264 = "x264 - core|";   // 가짜 산출물에 넣는 libx264 표식(인코더 판별용)

    private static FFmpegVideoStitchService.OutroJoinSpec Spec(int frames)
        => new("h264", "High", "yuv420p", 1920, 1080, "24/1", "1/12288", null, null, null, null, "MD5:aa", frames, true, null, 0, 0, "v");

    private sealed record StitchRun(VideoStitchResult Result, List<string[]> Calls, string Output, FFmpegVideoStitchService Service);

    private sealed class Options
    {
        public string? CacheDir;
        public string BgmBytes = "riff";
        public int Volume = StitchBgm.DefaultVolumePct;
        public double CutSec = 5;
        public string Caption = "첫 컷 자막";
        public string Slogan = "26차";
        public bool Outro = true;
        public bool ClipMismatch;
        public Func<string[], bool>? Fail;
        /// <summary>실행 직전 훅(비동기) — 특정 호출을 늦추거나 다른 호출을 기다리게 한다.</summary>
        public Func<string[], Task>? Before;
        public FFmpegVideoStitchService.FfmpegLoudnessProber? Loudness;
        public TimeSpan? OutroTimeout;
    }

    /// <summary>자막 2컷 + BGM + 아웃트로 합본 — 가짜 실행기는 출력 자리에 표식 파일만 쓴다. 본편 = 컷 길이 × 2.</summary>
    private async Task<StitchRun> StitchAsync(string tag, Options? o = null)
    {
        o ??= new Options();
        var dir = Path.Combine(_dir, tag);
        Directory.CreateDirectory(dir);
        var c1 = Path.Combine(dir, "c1.mp4"); File.WriteAllText(c1, "v1");
        var c2 = Path.Combine(dir, "c2.mp4"); File.WriteAllText(c2, "v2");
        var bgm = Path.Combine(dir, "bgm.wav"); File.WriteAllText(bgm, o.BgmBytes);
        var ffmpeg = Path.Combine(_dir, "ffmpeg.exe");   // 캐시 키의 ffmpeg 지문용 실재 파일
        if (!File.Exists(ffmpeg)) File.WriteAllText(ffmpeg, "fake ffmpeg");
        var font = Path.Combine(_dir, "fake.ttf");
        if (!File.Exists(font)) File.WriteAllText(font, "fake font");
        var output = Path.Combine(dir, "full.mp4");
        var mainFrames = (int)Math.Round(o.CutSec * 2 * 24);
        var calls = new List<string[]>();
        var svc = new FFmpegVideoStitchService(() => ffmpeg, async (_, a, _) =>
        {
            var arr = a.ToArray();
            lock (calls) calls.Add(arr);
            if (o.Before is not null) await o.Before(arr);
            if (o.Fail is not null && o.Fail(arr)) return false;
            if (arr[^1] != "-") File.WriteAllText(arr[^1], X264 + Path.GetFileName(arr[^1])[^8..] + (Array.IndexOf(arr, "1:a:0") >= 0 ? "|audio" : ""));
            return true;
        }, (_, _, _) => Task.FromResult<StitchProbe?>(new StitchProbe(1920, 1080, HasAudio: false, Fps: 24)))
        {
            DurationProber = (_, v, _) => Task.FromResult<double?>(string.Equals(Path.GetFullPath(v), Path.GetFullPath(output), StringComparison.OrdinalIgnoreCase) ? o.CutSec * 2 + 1.5 : o.CutSec),
            BrandOutroProvider = () => o.Outro ? new BrandOutro(null, "ANG", o.Slogan) : null,
            OutroFontResolver = () => font,
            SubtitleFontResolver = static () => null,
            SubtitlePostProcessorOverride = new PromptFlowStudio.Services.Export.SubtitlePostProcessor(Path.Combine(dir, "no_dict.json")),
            LoudnessProber = o.Loudness,
            OutroTimeout = o.OutroTimeout,
            JoinProber = (_, path, _) =>
            {
                var name = Path.GetFileName(path);
                if (name.EndsWith(FFmpegVideoStitchService.OutroClipTempSuffix, StringComparison.Ordinal))
                    return Task.FromResult<FFmpegVideoStitchService.OutroJoinSpec?>(o.ClipMismatch ? Spec(35) : Spec(FFmpegVideoStitchService.OutroFrames));
                if (name.EndsWith(FFmpegVideoStitchService.OutroTempSuffix, StringComparison.Ordinal))
                    return Task.FromResult<FFmpegVideoStitchService.OutroJoinSpec?>(File.ReadAllText(path).Contains("|audio", StringComparison.Ordinal)
                        ? Spec(mainFrames + 36) with { AudioCodec = "aac", AudioSampleRate = 44100, AudioChannels = 2, Layout = "va" } : Spec(mainFrames + 36));
                return Task.FromResult<FFmpegVideoStitchService.OutroJoinSpec?>(Spec(mainFrames));
            },
        };
        svc.LosslessOutro = true;
        svc.OutroCacheDir = o.CacheDir;
        svc.BurnCacheDir = o.CacheDir;
        svc.BgmAudioCacheDir = o.CacheDir;
        var r = await svc.StitchCutsAsync([new StitchCut(c1, o.CutSec, o.Caption), new StitchCut(c2, o.CutSec, "둘째 컷 자막")], output, null, null, new StitchBgm(bgm, o.Volume),
                                          burnSubtitles: true, videoFilter: null);
        return new StitchRun(r, calls, output, svc);
    }

    private static int IndexOf(List<string[]> calls, string suffix) => calls.FindIndex(a => a[^1].EndsWith(suffix, StringComparison.OrdinalIgnoreCase));
    private static int CountOf(List<string[]> calls, string suffix) => calls.Count(a => a[^1].EndsWith(suffix, StringComparison.OrdinalIgnoreCase));
    private static string[] BgmEntries(string cache) => Directory.Exists(cache) ? Directory.GetFiles(cache, PhotoStoryCutCache.BgmAudioPrefix + "*" + PhotoStoryCutCache.Extension) : [];

    private static void AssertNoTemps(StitchRun run)
    {
        var dir = Path.GetDirectoryName(run.Output)!;
        foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
        {
            Assert.False(f.EndsWith(FFmpegVideoStitchService.BgmAudioTempSuffix, StringComparison.Ordinal), f);
            Assert.False(f.EndsWith(FFmpegVideoStitchService.OutroClipTempSuffix, StringComparison.Ordinal), f);
            Assert.False(f.EndsWith(FFmpegVideoStitchService.OutroTempSuffix, StringComparison.Ordinal), f);
        }
        Assert.Empty(Directory.EnumerateDirectories(dir));   // 세션 폴더 정리
    }

    // ───────────── ① BGM 마스터 오디오 캐시 ─────────────

    [Fact]
    public async Task BgmAudioCache_SameInputs_SkipsMaster_OutroTextChangeStillHits()
    {
        var cache = Path.Combine(_dir, "acache");
        var a = await StitchAsync("a1", new Options { CacheDir = cache });
        Assert.True(a.Result.BgmMixed, a.Result.Message);
        Assert.Equal(1, CountOf(a.Calls, FFmpegVideoStitchService.BgmAudioTempSuffix));
        Assert.Equal(0, a.Service.BgmAudioCacheHits);
        Assert.Single(BgmEntries(cache));

        // 아웃트로 문구 · 합본 파일만 다름 — 오디오 입력(BGM · 길이 · 볼륨 · 덕킹 구간)은 그대로 → 마스터 생략, 결합에서 그대로 먹스
        var b = await StitchAsync("a2", new Options { CacheDir = cache, Slogan = "문구만 변경" });
        Assert.True(b.Result.Ok, b.Result.Message);
        Assert.Equal(0, CountOf(b.Calls, FFmpegVideoStitchService.BgmAudioTempSuffix));
        Assert.Equal(1, b.Service.BgmAudioCacheHits);
        Assert.True(b.Result.BgmMixed);
        Assert.True(b.Result.OutroAppended);
        Assert.Contains("1:a:0", b.Calls[IndexOf(b.Calls, FFmpegVideoStitchService.OutroTempSuffix)]);
        Assert.Equal(-1, IndexOf(b.Calls, FFmpegVideoStitchService.BgmTempSuffix));   // 직렬 믹스 없음
        Assert.Contains("BGM 믹싱(", b.Result.Message, StringComparison.Ordinal);
        Assert.Contains("🎚", b.Result.Message, StringComparison.Ordinal);            // 복원본도 마스터(덕킹 · 리미터) 표기 그대로
        Assert.Single(BgmEntries(cache));
        AssertNoTemps(b);

        // 아웃트로 없는 경로(번인 뒤 별도 먹스)도 같은 항목을 쓴다 — 길이가 달라(본편만) 키가 다르므로 새로 만들고, 다시 돌리면 적중
        var c = await StitchAsync("a3", new Options { CacheDir = cache, Outro = false });
        Assert.Equal(0, c.Service.BgmAudioCacheHits);
        Assert.Equal(2, BgmEntries(cache).Length);
        var d = await StitchAsync("a4", new Options { CacheDir = cache, Outro = false });
        Assert.Equal(1, d.Service.BgmAudioCacheHits);
        Assert.Equal(0, CountOf(d.Calls, FFmpegVideoStitchService.BgmAudioTempSuffix));
        Assert.Equal(1, CountOf(d.Calls, FFmpegVideoStitchService.BgmMuxTempSuffix));
        Assert.True(d.Result.BgmMixed);
    }

    [Fact]
    public async Task BgmAudioCache_BgmContentVolumeLengthOrDuckChange_Remasters()
    {
        var cache = Path.Combine(_dir, "akey");
        Assert.Equal(0, (await StitchAsync("k1", new Options { CacheDir = cache })).Service.BgmAudioCacheHits);

        var content = await StitchAsync("k2", new Options { CacheDir = cache, BgmBytes = "riff-other-track" });   // 같은 이름 · 다른 내용
        Assert.Equal(1, CountOf(content.Calls, FFmpegVideoStitchService.BgmAudioTempSuffix));
        Assert.Equal(0, content.Service.BgmAudioCacheHits);

        var volume = await StitchAsync("k3", new Options { CacheDir = cache, Volume = StitchBgm.DefaultVolumePct + 10 });
        Assert.Equal(0, volume.Service.BgmAudioCacheHits);

        var length = await StitchAsync("k4", new Options { CacheDir = cache, CutSec = 6 });
        Assert.Equal(0, length.Service.BgmAudioCacheHits);

        var duck = await StitchAsync("k5", new Options { CacheDir = cache, Caption = "" });   // 첫 컷 자막 없음 → 덕킹 구간이 달라진다
        Assert.Equal(0, duck.Service.BgmAudioCacheHits);
        Assert.Equal(1, CountOf(duck.Calls, FFmpegVideoStitchService.BgmAudioTempSuffix));

        Assert.Equal(5, BgmEntries(cache).Length);
        // 각각 다시 돌리면 적중
        Assert.Equal(1, (await StitchAsync("k6", new Options { CacheDir = cache, BgmBytes = "riff-other-track" })).Service.BgmAudioCacheHits);
        Assert.Equal(1, (await StitchAsync("k7", new Options { CacheDir = cache, CutSec = 6 })).Service.BgmAudioCacheHits);
        Assert.Equal(1, (await StitchAsync("k8", new Options { CacheDir = cache, Caption = "" })).Service.BgmAudioCacheHits);
        // 자막 문구만 바꾸면 덕킹 구간(시간)은 그대로 → 오디오는 같은 바이트(적중) · 번인만 다시
        var text = await StitchAsync("k9", new Options { CacheDir = cache, Caption = "문구만 수정" });
        Assert.Equal(1, text.Service.BgmAudioCacheHits);
        Assert.Equal(1, CountOf(text.Calls, FFmpegVideoStitchService.SubtitleTempSuffix));
        Assert.Equal(0, text.Service.BurnCacheHits);
    }

    [Theory]
    [InlineData("truncate")]
    [InlineData("flip")]
    [InlineData("nosum")]
    public async Task BgmAudioCache_CorruptEntry_Invalidated_RemastersNormally_ThenHitsAgain(string kind)
    {
        var cache = Path.Combine(_dir, "acorrupt_" + kind);
        await StitchAsync("c1", new Options { CacheDir = cache });
        var entry = Assert.Single(BgmEntries(cache));
        var sum = Path.ChangeExtension(entry, null) + PhotoStoryCutCache.IntegrityExtension;
        var bytes = File.ReadAllBytes(entry);
        if (kind == "truncate") File.WriteAllBytes(entry, bytes[..(bytes.Length / 2)]);
        else if (kind == "flip") { bytes[^1] ^= 0xFF; File.WriteAllBytes(entry, bytes); }   // 길이는 같고 내용만 다름
        else File.Delete(sum);

        var again = await StitchAsync("c2", new Options { CacheDir = cache });
        Assert.Equal(1, CountOf(again.Calls, FFmpegVideoStitchService.BgmAudioTempSuffix));   // 정상 재마스터
        Assert.Equal(0, again.Service.BgmAudioCacheHits);
        Assert.True(again.Result.BgmMixed);
        Assert.True(File.Exists(sum));                                                        // 새 항목 + 사이드카
        Assert.Equal(1, (await StitchAsync("c3", new Options { CacheDir = cache })).Service.BgmAudioCacheHits);
    }

    [Fact]
    public async Task BgmAudioCache_Off_ByDefault_FailedMasterNotStored_SerialFallbackStillMixes()
    {
        Assert.Null(new FFmpegVideoStitchService().BgmAudioCacheDir);
        var off = await StitchAsync("o1");
        Assert.Equal(0, off.Service.BgmAudioCacheHits);

        var cache = Path.Combine(_dir, "afail");
        var run = await StitchAsync("f1", new Options { CacheDir = cache, Fail = a => a[^1].EndsWith(FFmpegVideoStitchService.BgmAudioTempSuffix, StringComparison.Ordinal) });
        Assert.Empty(BgmEntries(cache));
        Assert.True(run.Result.BgmMixed, run.Result.Message);                             // 종전 직렬 믹스로 구제
        Assert.True(IndexOf(run.Calls, FFmpegVideoStitchService.BgmTempSuffix) >= 0);
        AssertNoTemps(run);
    }

    [Fact]
    public async Task BgmAudioCache_TwoPass_StoredOnlyWhenMeasured_AndModeIsPartOfKey()
    {
        var cache = Path.Combine(_dir, "apass");
        var measured = new LoudnessMeasurement(-20.5, -3.2, 5.1, -30.7, 0.3);
        // 2패스 계획인데 실측 실패 → 1패스로 떨어진 결과는 보관하지 않는다(다음 실행이 2패스를 다시 시도)
        var failed = await StitchAsync("p1", new Options { CacheDir = cache, Loudness = (_, _, _) => Task.FromResult<LoudnessMeasurement?>(null) });
        Assert.True(failed.Result.BgmMixed);
        Assert.Empty(BgmEntries(cache));

        var ok = await StitchAsync("p2", new Options { CacheDir = cache, Loudness = (_, _, _) => Task.FromResult<LoudnessMeasurement?>(measured) });
        Assert.Single(BgmEntries(cache));
        Assert.Contains("measured_I=", string.Join(" ", ok.Calls[IndexOf(ok.Calls, FFmpegVideoStitchService.BgmAudioTempSuffix)]), StringComparison.Ordinal);

        // 적중 = 실측도 렌더도 없다
        var probes = 0;
        var hit = await StitchAsync("p3", new Options { CacheDir = cache, Loudness = (_, _, _) => { Interlocked.Increment(ref probes); return Task.FromResult<LoudnessMeasurement?>(measured); } });
        Assert.Equal(1, hit.Service.BgmAudioCacheHits);
        Assert.Equal(0, probes);
        Assert.Equal(0, CountOf(hit.Calls, FFmpegVideoStitchService.BgmAudioTempSuffix));

        // 실측기 없는 실행(1패스 계획)은 2패스 항목을 쓰지 않는다
        var onePass = await StitchAsync("p4", new Options { CacheDir = cache });
        Assert.Equal(0, onePass.Service.BgmAudioCacheHits);
        Assert.Equal(2, BgmEntries(cache).Length);
    }

    [Fact]
    public async Task BgmAudioCache_RestoredButNotMuxed_IsNotCountedAsReuse()
    {
        var cache = Path.Combine(_dir, "anomux");
        await StitchAsync("n1", new Options { CacheDir = cache });
        // 결합(stream copy + 오디오 먹스)만 실패 → 본편 유지 · 아웃트로 누락 · BGM 은 종전 직렬 믹스 — 복원한 오디오는 최종본에 쓰이지 않았다
        var run = await StitchAsync("n2", new Options { CacheDir = cache, Fail = a => a[^1].EndsWith(FFmpegVideoStitchService.OutroTempSuffix, StringComparison.Ordinal) });
        Assert.Equal(0, CountOf(run.Calls, FFmpegVideoStitchService.BgmAudioTempSuffix));   // 복원은 됐다(마스터 실행 없음)
        Assert.False(run.Result.OutroAppended);
        Assert.True(run.Result.BgmMixed);
        Assert.True(IndexOf(run.Calls, FFmpegVideoStitchService.BgmTempSuffix) >= 0);
        Assert.Equal(0, run.Service.BgmAudioCacheHits);
        AssertNoTemps(run);
    }

    [Fact]
    public void BgmAudioKey_Normalization_AndSensitivity()
    {
        static string[] Args(string bgm, string output, string filter = "[1:a]volume=0.35[aout]", string dur = "11.5")
            => ["-f", "lavfi", "-i", "anullsrc=r=44100:cl=stereo", "-stream_loop", "-1", "-i", bgm, "-filter_complex", filter, "-map", "[aout]", "-t", dur, output];
        string? Key(string bgm = @"C:\a\bgm.mp3", string output = @"C:\a\o.bgma.m4a", string? hash = "sha256:b|1", string? ff = "ff|1|1", bool twoPass = true, string filter = "[1:a]volume=0.35[aout]", string dur = "11.5")
            => FFmpegVideoStitchService.ComputeBgmAudioKey(Args(bgm, output, filter, dur), bgm, output, hash, ff, twoPass);

        var k = Key();
        Assert.NotNull(k);
        Assert.StartsWith(PhotoStoryCutCache.BgmAudioPrefix, k, StringComparison.Ordinal);
        Assert.Equal(k, Key(bgm: @"D:\other\track.mp3", output: @"D:\w\x.bgma.m4a"));   // 경로는 키에 없다(내용 해시만)
        Assert.NotEqual(k, Key(hash: "sha256:c|1"));                                     // BGM 내용
        Assert.NotEqual(k, Key(ff: "ff|2|2"));                                           // ffmpeg 교체
        Assert.NotEqual(k, Key(twoPass: false));                                         // 라우드니스 방식
        Assert.NotEqual(k, Key(filter: "[1:a]volume=0.45[aout]"));                       // 볼륨 · 덕킹(필터 그래프)
        Assert.NotEqual(k, Key(dur: "13.5"));                                            // 길이
        Assert.Null(Key(hash: null));
        Assert.Null(Key(ff: ""));
        // 컷 · 세그먼트 · 번인 · 아웃트로 키와 접두가 겹치지 않는다
        Assert.NotEqual(PhotoStoryCutCache.BurnPrefix, PhotoStoryCutCache.BgmAudioPrefix);
        Assert.NotEqual(PhotoStoryCutCache.OutroPrefix, PhotoStoryCutCache.BgmAudioPrefix);
    }

    // ───────────── ② 아웃트로 준비 ∥ BGM 오디오 마스터 꼬리 ─────────────

    [Fact]
    public async Task OutroPrep_StartsBeforeBgmAudioFinishes_JoinStillMuxesAudio()
    {
        // 오디오 마스터는 아웃트로 클립 렌더가 시작될 때까지 끝나지 않는다 — 종전(오디오를 먼저 다 기다림)이면 여기서 5초 대기 후 실패한다
        var clipStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var audioSawClip = false;
        var run = await StitchAsync("par", new Options
        {
            Before = async a =>
            {
                if (a[^1].EndsWith(FFmpegVideoStitchService.OutroClipTempSuffix, StringComparison.Ordinal)) clipStarted.TrySetResult();
                else if (a[^1].EndsWith(FFmpegVideoStitchService.BgmAudioTempSuffix, StringComparison.Ordinal))
                    audioSawClip = await Task.WhenAny(clipStarted.Task, Task.Delay(TimeSpan.FromSeconds(5))) == clipStarted.Task;
            },
        });
        Assert.True(audioSawClip, "아웃트로 클립 준비가 BGM 오디오 마스터와 겹치지 않았다");
        Assert.True(run.Result.OutroAppended, run.Result.Message);
        Assert.True(run.Result.BgmMixed);
        Assert.Contains("1:a:0", run.Calls[IndexOf(run.Calls, FFmpegVideoStitchService.OutroTempSuffix)]);   // 결합은 오디오를 기다린 뒤 한 번에 먹스
        Assert.Equal(-1, IndexOf(run.Calls, FFmpegVideoStitchService.BgmTempSuffix));
        Assert.Contains("🏁 브랜드 아웃트로 1.5초(BGM 연장·페이드아웃)", run.Result.Message, StringComparison.Ordinal);
        AssertNoTemps(run);
    }

    [Fact]
    public async Task OutroPrep_Fails_WhileAudioStillRunning_AudioAwaitedAndCleaned_SerialMixKeepsBgm()
    {
        // 클립 규격 불일치로 준비 단계가 먼저 실패 — 그때 오디오 마스터는 아직 도는 중. 끝까지 기다려 임시 파일을 지우고 종전 직렬 믹스로 BGM 을 살린다.
        var run = await StitchAsync("prepfail", new Options
        {
            ClipMismatch = true,
            Before = a => a[^1].EndsWith(FFmpegVideoStitchService.BgmAudioTempSuffix, StringComparison.Ordinal) ? Task.Delay(300) : Task.CompletedTask,
        });
        Assert.True(run.Result.Ok, run.Result.Message);
        Assert.False(run.Result.OutroAppended);
        Assert.Equal(-1, IndexOf(run.Calls, FFmpegVideoStitchService.OutroTempSuffix));   // 결합은 시도하지 않음
        Assert.True(run.Result.BgmMixed);
        Assert.True(IndexOf(run.Calls, FFmpegVideoStitchService.BgmTempSuffix) >= 0);
        Assert.StartsWith(X264, File.ReadAllText(run.Output), StringComparison.Ordinal);   // 본편 유지
        AssertNoTemps(run);
    }

    [Fact]
    public async Task OutroTimeout_DoesNotCountTheAudioWait()
    {
        // 아웃트로 제한 0.4초 · 오디오 마스터 1.2초 — 아웃트로 자체 단계는 즉시 끝난다. 종전처럼 오디오 대기는 제한 시간에 들어가지 않는다 → 정상 결합.
        var run = await StitchAsync("timeout", new Options
        {
            OutroTimeout = TimeSpan.FromMilliseconds(400),
            Before = a => a[^1].EndsWith(FFmpegVideoStitchService.BgmAudioTempSuffix, StringComparison.Ordinal) ? Task.Delay(1200) : Task.CompletedTask,
        });
        Assert.True(run.Result.OutroAppended, run.Result.Message);
        Assert.True(run.Result.BgmMixed);
        Assert.DoesNotContain("시간 초과", run.Result.Message, StringComparison.Ordinal);
        Assert.Contains("1:a:0", run.Calls[IndexOf(run.Calls, FFmpegVideoStitchService.OutroTempSuffix)]);
    }

    [Fact]
    public async Task OutroTimeout_StillFiresWhenPrepItselfHangs()
    {
        // 클립 렌더가 제한 시간을 넘기면 종전대로 시간 초과 — 본편 유지 · BGM 은 직렬 믹스
        var run = await StitchAsync("hang", new Options
        {
            OutroTimeout = TimeSpan.FromMilliseconds(300),
            Before = a => a[^1].EndsWith(FFmpegVideoStitchService.OutroClipTempSuffix, StringComparison.Ordinal) ? Task.Delay(1500) : Task.CompletedTask,
        });
        Assert.False(run.Result.OutroAppended);
        Assert.Contains("브랜드 아웃트로 생략(합성 시간 초과", run.Result.Message, StringComparison.Ordinal);
        Assert.True(run.Result.BgmMixed);
    }

    // ───────────── ③ 컴포저 결선 ─────────────

    [Fact]
    public async Task Composer_WiresBgmAudioCacheToCutCacheDir()
    {
        var cacheDir = Path.Combine(_dir, "wire");
        FFmpegVideoStitchService? seen = null;
        FfmpegRunner run = (_, a, _) => { File.WriteAllText(a[^1], "x"); return Task.FromResult(true); };
        var photo = Path.Combine(_dir, "p.jpg"); File.WriteAllText(photo, "jpg");
        var project = new PhotoStoryProject { Title = "wire" };
        project.Cards.Add(new PhotoStoryCard { ImagePath = photo, Caption = "하나" });
        project.Cards.Add(new PhotoStoryCard { ImagePath = photo, Caption = "둘" });

        var service = new PhotoStoryService(() => "ffmpeg", run, outro => seen = new FFmpegVideoStitchService(() => "ffmpeg", run) { BrandOutroProvider = () => outro }) { CutCacheDir = cacheDir };
        await service.RenderWithProfileAsync(project, Path.Combine(_dir, "wire.mp4"), null, null, PhotoStoryRenderProfile.Master);
        Assert.NotNull(seen);
        Assert.Equal(cacheDir, seen!.BgmAudioCacheDir);

        var noCache = new PhotoStoryService(() => "ffmpeg", run, outro => seen = new FFmpegVideoStitchService(() => "ffmpeg", run) { BrandOutroProvider = () => outro });
        await noCache.RenderWithProfileAsync(project, Path.Combine(_dir, "wire2.mp4"), null, null, PhotoStoryRenderProfile.Master);
        Assert.Null(seen!.BgmAudioCacheDir);
        Assert.Equal(0, seen.BgmAudioCacheHits);
    }
}
