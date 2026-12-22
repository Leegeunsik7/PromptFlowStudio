using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PromptFlowStudio.Services.Render;
using Xunit;

namespace PromptFlowStudio.Tests;

/// <summary>
/// 📸 포토 스토리 24차 — ① 아웃트로 단독 클립 캐시 + 무손실(stream copy) 덧붙임 ② 번인 결과 캐시.
/// 가짜 실행기 · 가짜 결합 프로브로 흐름(인자 · 호출 순서 · 폴백 · 캐시 적중/무효화)을 고정한다. 실 ffmpeg 실측은 <see cref="PhotoStoryQualityGuardRealFfmpegTests"/>.
/// </summary>
public sealed class PhotoStoryTwentyFourthPassTests : IDisposable
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pfs_photostory_24th_" + Guid.NewGuid().ToString("N"));

    public PhotoStoryTwentyFourthPassTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private const string X264 = "x264 - core|";   // 가짜 산출물에 넣는 libx264 표식(인코더 판별용)

    private static FFmpegVideoStitchService.OutroJoinSpec MainSpec(int frames = 240, bool audio = false)
        => new("h264", "High", "yuv420p", 1920, 1080, "24/1", "1/12288", null, null, null, null, "MD5:aa", frames, true,
               audio ? "aac" : null, audio ? 44100 : 0, audio ? 2 : 0, audio ? "va" : "v");

    private static FFmpegVideoStitchService.OutroJoinSpec ClipSpec() => MainSpec(FFmpegVideoStitchService.OutroFrames);

    private sealed record StitchRun(VideoStitchResult Result, List<string[]> Calls, string Output, FFmpegVideoStitchService Service);

    /// <summary>자막 2컷 + BGM(선택) + 아웃트로 합본 — 가짜 실행기는 출력 자리에 표식 파일만 쓴다. 본편 = 5초 × 2 = 240프레임.</summary>
    private async Task<StitchRun> StitchAsync(string tag, Func<FFmpegVideoStitchService.OutroJoinSpec>? clipSpec = null, int joinedFrames = 276, bool bgmOn = true,
                                              string? cacheDir = null, string caption = "첫 컷 자막", string? grain = null, bool lossless = true, bool joinProber = true,
                                              string? logo = null, string slogan = "24차", bool outroOn = true, Func<string[], bool>? fail = null)
    {
        var dir = Path.Combine(_dir, tag);
        Directory.CreateDirectory(dir);
        var c1 = Path.Combine(dir, "c1.mp4"); File.WriteAllText(c1, "v1");
        var c2 = Path.Combine(dir, "c2.mp4"); File.WriteAllText(c2, "v2");
        var bgm = Path.Combine(dir, "bgm.wav"); File.WriteAllText(bgm, "riff");
        var ffmpeg = Path.Combine(_dir, "ffmpeg.exe");   // 캐시 키의 ffmpeg 지문용 실재 파일
        if (!File.Exists(ffmpeg)) File.WriteAllText(ffmpeg, "fake ffmpeg");
        var font = Path.Combine(_dir, "fake.ttf");       // 폰트가 있어야 문구가 카드에 그려진다(없으면 문구 무관 = 같은 클립)
        if (!File.Exists(font)) File.WriteAllText(font, "fake font");
        var output = Path.Combine(dir, "full.mp4");
        var calls = new List<string[]>();
        var svc = new FFmpegVideoStitchService(() => ffmpeg, (_, a, _) =>
        {
            var arr = a.ToArray();
            lock (calls) calls.Add(arr);
            if (fail is not null && fail(arr)) return Task.FromResult(false);
            if (arr[^1] != "-") File.WriteAllText(arr[^1], X264 + Path.GetFileName(arr[^1])[^8..] + (Array.IndexOf(arr, "1:a:0") >= 0 ? "|audio" : ""));
            return Task.FromResult(true);
        }, (_, _, _) => Task.FromResult<StitchProbe?>(new StitchProbe(1920, 1080, HasAudio: false, Fps: 24)))
        {
            DurationProber = (_, v, _) => Task.FromResult<double?>(string.Equals(Path.GetFullPath(v), Path.GetFullPath(output), StringComparison.OrdinalIgnoreCase) ? 11.5 : 5),
            BrandOutroProvider = () => outroOn ? new BrandOutro(logo, "ANG", slogan) : null,
            OutroFontResolver = () => font,
            SubtitleFontResolver = static () => null,
            SubtitlePostProcessorOverride = new PromptFlowStudio.Services.Export.SubtitlePostProcessor(Path.Combine(dir, "no_dict.json")),
            JoinProber = !joinProber ? null : (_, path, _) =>
            {
                var name = Path.GetFileName(path);
                if (name.EndsWith(FFmpegVideoStitchService.OutroClipTempSuffix, StringComparison.Ordinal)) return Task.FromResult<FFmpegVideoStitchService.OutroJoinSpec?>((clipSpec ?? ClipSpec)());
                if (name.EndsWith(FFmpegVideoStitchService.OutroTempSuffix, StringComparison.Ordinal))
                    return Task.FromResult<FFmpegVideoStitchService.OutroJoinSpec?>(MainSpec(joinedFrames, File.ReadAllText(path).Contains("|audio", StringComparison.Ordinal)));
                return Task.FromResult<FFmpegVideoStitchService.OutroJoinSpec?>(MainSpec());
            },
        };
        svc.LosslessOutro = lossless;
        svc.OutroCacheDir = cacheDir;
        svc.BurnCacheDir = cacheDir;
        svc.BurnPreFilter = grain;
        var r = await svc.StitchCutsAsync([new StitchCut(c1, 5, caption), new StitchCut(c2, 5, "둘째 컷 자막")], output, null, null, bgmOn ? new StitchBgm(bgm) : null,
                                          burnSubtitles: true, videoFilter: null);
        return new StitchRun(r, calls, output, svc);
    }

    private static int IndexOf(List<string[]> calls, string suffix) => calls.FindIndex(a => a[^1].EndsWith(suffix, StringComparison.OrdinalIgnoreCase));
    private static int CountOf(List<string[]> calls, string suffix) => calls.Count(a => a[^1].EndsWith(suffix, StringComparison.OrdinalIgnoreCase));

    private static string? ValueAfter(string[] a, string flag)
    {
        var i = Array.IndexOf(a, flag);
        return i >= 0 && i + 1 < a.Length ? a[i + 1] : null;
    }

    private static void AssertNoOutroTemps(StitchRun run)
    {
        var dir = Path.GetDirectoryName(run.Output)!;
        foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
        {
            Assert.False(f.EndsWith(FFmpegVideoStitchService.OutroTempSuffix, StringComparison.Ordinal), f);
            Assert.False(f.EndsWith(FFmpegVideoStitchService.OutroClipTempSuffix, StringComparison.Ordinal), f);
            Assert.False(f.EndsWith(FFmpegVideoStitchService.OutroListTempSuffix, StringComparison.Ordinal), f);
            Assert.False(f.EndsWith(FFmpegVideoStitchService.BgmAudioTempSuffix, StringComparison.Ordinal), f);
            Assert.False(f.EndsWith(".outro1.txt", StringComparison.Ordinal) || f.EndsWith(".outro2.txt", StringComparison.Ordinal), f);
        }
        Assert.Empty(Directory.EnumerateDirectories(dir));   // 세션 폴더 정리
    }

    // ───────────── ① 무손실 덧붙임 흐름 ─────────────

    [Fact]
    public async Task Lossless_ClipJoinedByStreamCopy_BgmMuxedInSameRun_NoMainReencode()
    {
        var run = await StitchAsync("join");
        Assert.True(run.Result.Ok, run.Result.Message);
        Assert.True(run.Result.OutroAppended);
        Assert.True(run.Result.BgmMixed);
        Assert.Equal(1, run.Service.OutroLosslessJoins);

        var burn = IndexOf(run.Calls, FFmpegVideoStitchService.SubtitleTempSuffix);
        var clip = IndexOf(run.Calls, FFmpegVideoStitchService.OutroClipTempSuffix);
        var join = IndexOf(run.Calls, FFmpegVideoStitchService.OutroTempSuffix);
        Assert.True(burn >= 0 && clip > burn && join > clip, string.Join(" | ", run.Calls.Select(a => Path.GetFileName(a[^1]))));
        Assert.DoesNotContain(run.Calls, a => a.Any(s => s.Contains("concat=n=2", StringComparison.Ordinal)));   // 본편 재인코딩(concat 필터) 없음

        // 클립 = 번인과 같은 프리셋/CRF · 36프레임 · 본편 타임베이스 · 출력 길이 명시
        var c = run.Calls[clip];
        Assert.Equal(ValueAfter(run.Calls[burn], "-preset"), ValueAfter(c, "-preset"));
        Assert.Equal(ValueAfter(run.Calls[burn], "-crf"), ValueAfter(c, "-crf"));
        Assert.Equal("36", ValueAfter(c, "-frames:v"));
        Assert.Equal("12288", ValueAfter(c, "-video_track_timescale"));
        Assert.Equal("1.5", ValueAfter(c, "-t"));
        Assert.Contains("-an", c);
        Assert.Equal(1.5, GpuEncodeRunner.ExplicitOutputSeconds(c));   // 실행기가 단편(x264 유지)으로 본다

        // 결합 = concat demuxer stream copy + BGM 오디오 먹스가 한 번의 실행
        var j = run.Calls[join];
        Assert.Equal("concat", ValueAfter(j, "-f"));
        Assert.Equal("copy", ValueAfter(j, "-c"));
        Assert.Contains("1:a:0", j);
        Assert.Equal("11.5", ValueAfter(j, "-t"));
        Assert.DoesNotContain("libx264", j);
        Assert.Equal(-1, IndexOf(run.Calls, FFmpegVideoStitchService.BgmMuxTempSuffix));   // 별도 먹스 없음
        Assert.Equal(-1, IndexOf(run.Calls, FFmpegVideoStitchService.BgmTempSuffix));      // 직렬 믹스 없음
        Assert.True(IndexOf(run.Calls, FFmpegVideoStitchService.BgmAudioTempSuffix) is >= 0 and var audio && audio < join);

        Assert.Contains("🏁 브랜드 아웃트로 1.5초(BGM 연장·페이드아웃)", run.Result.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("BGM 생략", run.Result.Message, StringComparison.Ordinal);
        Assert.Contains("|audio", File.ReadAllText(run.Output), StringComparison.Ordinal);   // 합본 자리 = 결합 결과
        AssertNoOutroTemps(run);
    }

    [Fact]
    public async Task Lossless_ConcatList_PinsMainDurationToFrameCount()
    {
        string? list = null;
        var run = await StitchAsync("list", bgmOn: false, fail: a =>
        {
            if (!a[^1].EndsWith(FFmpegVideoStitchService.OutroTempSuffix, StringComparison.Ordinal)) return false;
            list = File.ReadAllText(ValueAfter(a, "-i")!);   // 결합 실행 시점의 목록(세션 폴더 — 끝나면 지워진다)
            return true;                                      // 결합만 실패시킨다
        });
        Assert.NotNull(list);
        var lines = list!.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(3, lines.Length);                                   // file 본편 · duration · file 클립
        Assert.EndsWith("full.mp4'", lines[0], StringComparison.Ordinal);
        Assert.Equal("duration 10", lines[1]);                            // 240프레임 ÷ 24 — 오디오 꼬리와 무관하게 아웃트로 시작 PTS 고정
        Assert.EndsWith(FFmpegVideoStitchService.OutroClipTempSuffix + "'", lines[2], StringComparison.Ordinal);
        Assert.False(run.Result.OutroAppended);
    }

    [Fact]
    public async Task Lossless_BgmPlanDriftBeyondTolerance_JoinsVideoOnly_ThenSerialMix()
    {
        // 본편 실측 250프레임(계획 240) → (250+36)/24 = 11.917초 vs 계획 11.5초 → 오디오는 먹스하지 않고 종전 직렬 믹스
        var dir = "drift";
        var run = await StitchAsyncWithMainFrames(dir, 250);
        Assert.True(run.Result.OutroAppended);
        var join = IndexOf(run.Calls, FFmpegVideoStitchService.OutroTempSuffix);
        Assert.DoesNotContain("1:a:0", run.Calls[join]);
        Assert.True(IndexOf(run.Calls, FFmpegVideoStitchService.BgmTempSuffix) > join);
        Assert.True(run.Result.BgmMixed);
        AssertNoOutroTemps(run);
    }

    private async Task<StitchRun> StitchAsyncWithMainFrames(string tag, int mainFrames)
    {
        var dir = Path.Combine(_dir, tag);
        Directory.CreateDirectory(dir);
        var c1 = Path.Combine(dir, "c1.mp4"); File.WriteAllText(c1, "v1");
        var bgm = Path.Combine(dir, "bgm.wav"); File.WriteAllText(bgm, "riff");
        var output = Path.Combine(dir, "full.mp4");
        var calls = new List<string[]>();
        var svc = new FFmpegVideoStitchService(() => "ffmpeg", (_, a, _) =>
        {
            var arr = a.ToArray();
            lock (calls) calls.Add(arr);
            if (arr[^1] != "-") File.WriteAllText(arr[^1], X264 + (Array.IndexOf(arr, "1:a:0") >= 0 ? "|audio" : ""));
            return Task.FromResult(true);
        }, (_, _, _) => Task.FromResult<StitchProbe?>(new StitchProbe(1920, 1080, HasAudio: false, Fps: 24)))
        {
            BrandOutroProvider = () => new BrandOutro(null, "ANG", null),
            OutroFontResolver = static () => null,
            SubtitleFontResolver = static () => null,
            SubtitlePostProcessorOverride = new PromptFlowStudio.Services.Export.SubtitlePostProcessor(Path.Combine(dir, "no_dict.json")),
            JoinProber = (_, path, _) =>
            {
                var name = Path.GetFileName(path);
                if (name.EndsWith(FFmpegVideoStitchService.OutroClipTempSuffix, StringComparison.Ordinal)) return Task.FromResult<FFmpegVideoStitchService.OutroJoinSpec?>(ClipSpec());
                if (name.EndsWith(FFmpegVideoStitchService.OutroTempSuffix, StringComparison.Ordinal)) return Task.FromResult<FFmpegVideoStitchService.OutroJoinSpec?>(MainSpec(mainFrames + 36));
                return Task.FromResult<FFmpegVideoStitchService.OutroJoinSpec?>(MainSpec(mainFrames));
            },
        };
        svc.LosslessOutro = true;
        var r = await svc.StitchCutsAsync([new StitchCut(c1, 10, "자막")], output, null, null, new StitchBgm(bgm), burnSubtitles: true, videoFilter: null);
        return new StitchRun(r, calls, output, svc);
    }

    public static IEnumerable<object[]> Mismatches()
    {
        yield return ["해상도", new Func<FFmpegVideoStitchService.OutroJoinSpec>(() => ClipSpec() with { Width = 1280, Height = 720 })];
        yield return ["픽셀 포맷", new Func<FFmpegVideoStitchService.OutroJoinSpec>(() => ClipSpec() with { PixFmt = "yuv444p" })];
        yield return ["타임베이스", new Func<FFmpegVideoStitchService.OutroJoinSpec>(() => ClipSpec() with { FrameRate = "30/1" })];
        yield return ["타임베이스", new Func<FFmpegVideoStitchService.OutroJoinSpec>(() => ClipSpec() with { TimeBase = "1/24000" })];
        yield return ["PTS", new Func<FFmpegVideoStitchService.OutroJoinSpec>(() => ClipSpec() with { Frames = 35 })];
        yield return ["PTS", new Func<FFmpegVideoStitchService.OutroJoinSpec>(() => ClipSpec() with { PtsUniform = false })];
        yield return ["코덱 설정", new Func<FFmpegVideoStitchService.OutroJoinSpec>(() => ClipSpec() with { ExtradataHash = "MD5:bb" })];
        yield return ["오디오 스트림", new Func<FFmpegVideoStitchService.OutroJoinSpec>(() => ClipSpec() with { AudioCodec = "aac", AudioSampleRate = 44100, AudioChannels = 2, Layout = "va" })];
    }

    [Theory]
    [MemberData(nameof(Mismatches))]
    public async Task Lossless_SpecMismatch_KeepsMain_CleansTemps_OutroMissing_BgmStillMixed(string reason, Func<FFmpegVideoStitchService.OutroJoinSpec> clip)
    {
        Assert.Equal(reason, FFmpegVideoStitchService.OutroJoinMismatch(MainSpec(), clip(), compareAudio: false));
        var run = await StitchAsync("mm" + Guid.NewGuid().ToString("N")[..6], clipSpec: clip);
        Assert.True(run.Result.Ok, run.Result.Message);                                   // 부분 구제 — 본편 유지
        Assert.False(run.Result.OutroAppended);
        Assert.Equal(0, run.Service.OutroLosslessJoins);
        Assert.Equal(-1, IndexOf(run.Calls, FFmpegVideoStitchService.OutroTempSuffix));   // 결합 시도 없음
        Assert.DoesNotContain(run.Calls, a => a.Any(s => s.Contains("concat=n=2", StringComparison.Ordinal)));   // 재인코딩 폴백으로도 가지 않는다
        Assert.Contains("브랜드 아웃트로 생략(ffmpeg 합성 실패)", run.Result.Message, StringComparison.Ordinal);
        Assert.Equal(0, CountOf(run.Calls, FFmpegVideoStitchService.BgmMuxTempSuffix));
        Assert.True(IndexOf(run.Calls, FFmpegVideoStitchService.BgmTempSuffix) > IndexOf(run.Calls, FFmpegVideoStitchService.OutroClipTempSuffix));   // 본편 길이로 종전 직렬 믹스
        Assert.True(run.Result.BgmMixed);
        Assert.True(File.Exists(run.Output));
        AssertNoOutroTemps(run);
    }

    [Theory]
    [InlineData(275, false)]   // 프레임 1장 유실
    [InlineData(276, true)]
    public async Task Lossless_JoinedResultVerified_FrameCountMustBeMainPlus36(int joinedFrames, bool appended)
    {
        var run = await StitchAsync("ver" + joinedFrames.ToString(Inv), joinedFrames: joinedFrames, bgmOn: false);
        Assert.Equal(appended, run.Result.OutroAppended);
        Assert.Contains(X264, File.ReadAllText(run.Output), StringComparison.Ordinal);
        Assert.Equal(appended, File.ReadAllText(run.Output).Contains(FFmpegVideoStitchService.OutroTempSuffix[^8..], StringComparison.Ordinal));   // 실패 = 번인본 그대로
        AssertNoOutroTemps(run);
    }

    [Fact]
    public async Task Lossless_JoinFfmpegFails_KeepsBurnedMain_NoTemps()
    {
        var run = await StitchAsync("jf", bgmOn: false, fail: a => a[^1].EndsWith(FFmpegVideoStitchService.OutroTempSuffix, StringComparison.Ordinal));
        Assert.True(run.Result.Ok);
        Assert.False(run.Result.OutroAppended);
        Assert.True(run.Result.SubtitlesBurned);
        Assert.EndsWith(FFmpegVideoStitchService.SubtitleTempSuffix[^8..], File.ReadAllText(run.Output), StringComparison.Ordinal);   // 번인된 본편 유지
        AssertNoOutroTemps(run);
    }

    [Fact]
    public async Task Lossless_NotEligible_FallsToLegacyReencode()
    {
        // 결합 프로브 없음(주입 실행기 기본) → 종전 concat 필터 재인코딩
        var noProbe = await StitchAsync("np", joinProber: false, bgmOn: false);
        Assert.True(noProbe.Result.OutroAppended);
        Assert.Contains(noProbe.Calls, a => a.Any(s => s.Contains("concat=n=2", StringComparison.Ordinal)));
        Assert.Equal(-1, IndexOf(noProbe.Calls, FFmpegVideoStitchService.OutroClipTempSuffix));
        // 기본값 OFF
        Assert.False(new FFmpegVideoStitchService().LosslessOutro);
        var off = await StitchAsync("off", lossless: false, bgmOn: false);
        Assert.Contains(off.Calls, a => a.Any(s => s.Contains("concat=n=2", StringComparison.Ordinal)));
        Assert.Equal(0, off.Service.OutroLosslessJoins);
    }

    [Fact]
    public async Task Lossless_CorruptLogo_PreBlocked_NoFfmpegForOutro()
    {
        var logo = Path.Combine(_dir, "bad.png");
        File.WriteAllText(logo, "not a png");
        var run = await StitchAsync("logo", logo: logo, bgmOn: false);
        Assert.False(run.Result.OutroAppended);
        Assert.Equal(-1, IndexOf(run.Calls, FFmpegVideoStitchService.OutroClipTempSuffix));
        Assert.Contains("브랜드 아웃트로 생략(로고 이미지 손상 — 합성 사전 차단)", run.Result.Message, StringComparison.Ordinal);
    }

    // ───────────── ① 아웃트로 클립 캐시 ─────────────

    [Fact]
    public async Task OutroClipCache_SecondRunSkipsRender_TextChangeRerenders_CorruptEntryRerenders()
    {
        var cache = Path.Combine(_dir, "ocache");
        var a = await StitchAsync("oc1", cacheDir: cache, bgmOn: false);
        Assert.True(a.Result.OutroAppended);
        Assert.Equal(1, CountOf(a.Calls, FFmpegVideoStitchService.OutroClipTempSuffix));
        Assert.Equal(0, a.Service.OutroCacheHits);
        var entries = Directory.GetFiles(cache, PhotoStoryCutCache.OutroPrefix + "*" + PhotoStoryCutCache.Extension);
        Assert.Single(entries);
        Assert.True(File.Exists(Path.ChangeExtension(entries[0], null) + PhotoStoryCutCache.IntegrityExtension));

        var b = await StitchAsync("oc2", cacheDir: cache, bgmOn: false);   // 다른 합본 파일 · 같은 카드
        Assert.True(b.Result.OutroAppended);
        Assert.Equal(0, CountOf(b.Calls, FFmpegVideoStitchService.OutroClipTempSuffix));
        Assert.Equal(1, b.Service.OutroCacheHits);

        var c = await StitchAsync("oc3", cacheDir: cache, bgmOn: false, slogan: "문구 변경");   // 문구가 바뀌면 다른 키
        Assert.Equal(1, CountOf(c.Calls, FFmpegVideoStitchService.OutroClipTempSuffix));
        Assert.Equal(0, c.Service.OutroCacheHits);

        File.WriteAllText(entries[0], "corrupted");   // 손상 → 무결성 검증 실패 → 무효화 후 정상 렌더
        var d = await StitchAsync("oc4", cacheDir: cache, bgmOn: false);
        Assert.True(d.Result.OutroAppended);
        Assert.Equal(1, CountOf(d.Calls, FFmpegVideoStitchService.OutroClipTempSuffix));
        Assert.Equal(0, d.Service.OutroCacheHits);
        var e = await StitchAsync("oc5", cacheDir: cache, bgmOn: false);   // 다시 보관됨
        Assert.Equal(1, e.Service.OutroCacheHits);
    }

    [Fact]
    public async Task OutroClipCache_StaleClipFailingSpec_InvalidatedAndRerenderedOnce()
    {
        var cache = Path.Combine(_dir, "ostale");
        Assert.True((await StitchAsync("os1", cacheDir: cache, bgmOn: false)).Result.OutroAppended);
        var probes = 0;
        // 캐시에서 꺼낸 클립(첫 프로브)만 규격 불일치 → 무효화 → 새로 렌더한 클립(둘째 프로브)은 일치
        var run = await StitchAsync("os2", cacheDir: cache, bgmOn: false, clipSpec: () => Interlocked.Increment(ref probes) == 1 ? ClipSpec() with { ExtradataHash = "MD5:old" } : ClipSpec());
        Assert.True(run.Result.OutroAppended);
        Assert.Equal(1, CountOf(run.Calls, FFmpegVideoStitchService.OutroClipTempSuffix));
        Assert.Equal(0, run.Service.OutroCacheHits);
        Assert.Equal(2, probes);
    }

    [Fact]
    public void OutroClipKey_NormalizesPaths_AndTracksContent()
    {
        static string[] Args(string logo, string font, string co, string output, string preset = "veryfast")
            => ["-loop", "1", "-t", "1.5", "-i", logo, "-filter_complex", "drawtext=fontfile=" + FFmpegVideoStitchService.EscapeFilterPath(font) + ":textfile=" + FFmpegVideoStitchService.EscapeFilterPath(co),
                "-c:v", "libx264", "-preset", preset, output];
        string? Key(string logo, string? logoFp, string font, string co, string text, string output, string ff = "ff|1|2", string preset = "veryfast")
            => FFmpegVideoStitchService.ComputeOutroClipKey(Args(logo, font, co, output, preset), ff, logo, logoFp, font, "font|1|2", co, text, null, null, output);

        var k = Key(@"C:\a\logo.png", "sha256:1|10", @"C:\f\malgunbd.ttf", @"C:\s1\x.outro1.txt", "ANG", @"C:\s1\x.outroclip.mp4");
        Assert.NotNull(k);
        Assert.StartsWith(PhotoStoryCutCache.OutroPrefix, k, StringComparison.Ordinal);
        Assert.Equal(k, Key(@"D:\other\logo2.png", "sha256:1|10", @"C:\f\malgunbd.ttf", @"D:\s9\y.outro1.txt", "ANG", @"D:\s9\y.outroclip.mp4"));   // 경로만 다름 = 같은 키
        Assert.NotEqual(k, Key(@"C:\a\logo.png", "sha256:2|10", @"C:\f\malgunbd.ttf", @"C:\s1\x.outro1.txt", "ANG", @"C:\s1\x.outroclip.mp4"));        // 로고 내용
        Assert.NotEqual(k, Key(@"C:\a\logo.png", "sha256:1|10", @"C:\f\malgunbd.ttf", @"C:\s1\x.outro1.txt", "ANG2", @"C:\s1\x.outroclip.mp4"));       // 문구
        Assert.NotEqual(k, Key(@"C:\a\logo.png", "sha256:1|10", @"C:\f\malgunbd.ttf", @"C:\s1\x.outro1.txt", "ANG", @"C:\s1\x.outroclip.mp4", ff: "ff|9|9"));        // ffmpeg 교체
        Assert.NotEqual(k, Key(@"C:\a\logo.png", "sha256:1|10", @"C:\f\malgunbd.ttf", @"C:\s1\x.outro1.txt", "ANG", @"C:\s1\x.outroclip.mp4", preset: "ultrafast")); // 프리뷰 분리
        Assert.Null(Key(@"C:\a\logo.png", null, @"C:\f\malgunbd.ttf", @"C:\s1\x.outro1.txt", "ANG", @"C:\s1\x.outroclip.mp4"));                         // 로고 지문 없음 = 캐시 안 함
        Assert.Null(FFmpegVideoStitchService.ComputeOutroClipKey(["a"], null, null, null, null, null, null, null, null, null, "o"));                    // ffmpeg 지문 없음
    }

    // ───────────── ① 순수 함수 ─────────────

    [Fact]
    public void ClipArgs_MatchMainSpec_AudioColorNvencVariants()
    {
        var enc = new FFmpegVideoStitchService.OutroEncode("veryfast", "18");
        var plain = FFmpegVideoStitchService.BuildOutroClipArgs(null, false, MainSpec(), false, enc, false, null, null, null, "o.mp4");
        var graph = ValueAfter(plain, "-filter_complex")!;
        Assert.StartsWith("color=c=0x0B1A33:s=1920x1080:r=24:d=1.5,format=yuv420p[ob];", graph, StringComparison.Ordinal);
        Assert.EndsWith("setsar=1[ov]", graph, StringComparison.Ordinal);
        Assert.Equal("[ov]", ValueAfter(plain, "-map"));
        Assert.Equal("libx264", ValueAfter(plain, "-c:v"));
        Assert.DoesNotContain("-i", plain);   // 본편 입력 없음 — 단독 클립

        // 재인코딩 덧붙임 인자와 같은 카드 그래프(카드 모양 동일)
        var legacy = ValueAfter(FFmpegVideoStitchService.BuildBrandOutroArgs("m.mp4", null, 1920, 1080, 24, false, null, null, null, "o.mp4"), "-filter_complex")!;
        Assert.StartsWith(graph + ";", legacy, StringComparison.Ordinal);

        var tagged = FFmpegVideoStitchService.BuildOutroClipArgs("logo.gif", true, MainSpec(audio: true) with { ColorRange = "tv", ColorSpace = "bt709" }, true, enc, false, null, null, null, "o.mp4");
        Assert.Equal("-1", ValueAfter(tagged, "-stream_loop"));                                   // GIF 로고
        Assert.Contains("anullsrc=r=44100:cl=stereo", tagged);
        Assert.EndsWith("[ov]setparams=range=tv:colorspace=bt709[oc]", ValueAfter(tagged, "-filter_complex")!, StringComparison.Ordinal);
        Assert.Contains("[0:v]scale=", ValueAfter(tagged, "-filter_complex")!, StringComparison.Ordinal);   // 로고 = 입력 0
        Assert.Equal("aac", ValueAfter(tagged, "-c:a"));
        Assert.Equal("44100", ValueAfter(tagged, "-ar"));
        Assert.Equal("2", ValueAfter(tagged, "-ac"));
        Assert.DoesNotContain("-an", tagged);

        var nvenc = FFmpegVideoStitchService.BuildOutroClipArgs(null, false, MainSpec(), false, enc, true, null, null, null, "o.mp4");
        Assert.Equal(GpuEncodeRunner.NvencEncoder, ValueAfter(nvenc, "-c:v"));
        Assert.Equal(GpuEncodeRunner.MapPreset("veryfast"), ValueAfter(nvenc, "-preset"));
        Assert.Equal(GpuEncodeRunner.MasterCq.ToString(Inv), ValueAfter(nvenc, "-cq"));
        Assert.Null(GpuEncodeRunner.RewriteForNvenc(nvenc));                                       // 실행기가 다시 건드리지 않는다

        Assert.Equal(new FFmpegVideoStitchService.OutroEncode("veryfast", "18"),
            FFmpegVideoStitchService.OutroEncodeOf(FFmpegVideoStitchService.BuildSubtitleBurnArgs("v.mp4", "s.srt", null, "o.mp4")));
        Assert.Equal(new FFmpegVideoStitchService.OutroEncode(MotionFilterCompiler.PreviewPreset, MotionFilterCompiler.PreviewCrf.ToString(Inv)),
            FFmpegVideoStitchService.OutroEncodeOf(FFmpegVideoStitchService.BuildSubtitleBurnArgs("v.mp4", "s.srt", null, "o.mp4", fastPreview: true)));   // 프리뷰 분리
        Assert.Null(FFmpegVideoStitchService.OutroEncodeOf(["-c", "copy"]));
    }

    [Fact]
    public void JoinArgs_ThreeShapes()
    {
        var withAudio = FFmpegVideoStitchService.BuildOutroJoinArgs("l.txt", "a.m4a", false, 25.208333, "o.mp4");
        Assert.Equal(new[] { "-y", "-hide_banner", "-loglevel", "error", "-f", "concat", "-safe", "0", "-i", "l.txt", "-i", "a.m4a", "-map", "0:v:0", "-map", "1:a:0", "-c", "copy",
                             "-t", "25.208333", "-movflags", "+faststart", "o.mp4" }, withAudio);
        var own = FFmpegVideoStitchService.BuildOutroJoinArgs("l.txt", null, true, 25, "o.mp4");
        Assert.Contains("0:a:0", own);
        Assert.DoesNotContain("-t", own);
        var silent = FFmpegVideoStitchService.BuildOutroJoinArgs("l.txt", null, false, 25, "o.mp4");
        Assert.DoesNotContain("0:a:0", silent);
        Assert.Equal("copy", ValueAfter(silent, "-c"));
    }

    [Fact]
    public void JoinSpec_Parse_FramesUniformColorsAudio()
    {
        const string json = """
            {"packets":[{"stream_index":0,"pts":1024},{"stream_index":1,"pts":0},{"stream_index":0,"pts":0},{"stream_index":0,"pts":512},{"stream_index":1,"pts":1024}],
             "streams":[{"index":0,"codec_name":"h264","profile":"High","codec_type":"video","width":1920,"height":1080,"pix_fmt":"yuv420p","color_range":"tv","color_space":"unknown",
                         "r_frame_rate":"24/1","time_base":"1/12288","extradata_hash":"MD5:abc"},
                        {"index":1,"codec_name":"aac","codec_type":"audio","sample_rate":"44100","channels":2,"r_frame_rate":"0/0","time_base":"1/44100"}]}
            """;
        var s = FFmpegVideoStitchService.ParseOutroJoinSpec(json);
        Assert.NotNull(s);
        Assert.Equal(("h264", "High", "yuv420p", 1920, 1080, "24/1", "1/12288"), (s!.VideoCodec, s.Profile, s.PixFmt, s.Width, s.Height, s.FrameRate, s.TimeBase));
        Assert.Equal("tv", s.ColorRange);
        Assert.Null(s.ColorSpace);                    // unknown = 표지 없음
        Assert.Equal("MD5:abc", s.ExtradataHash);
        Assert.Equal(3, s.Frames);                    // 영상 스트림 패킷만(디코드 순서 → 정렬)
        Assert.True(s.PtsUniform);
        Assert.Equal(("aac", 44100, 2, "va"), (s.AudioCodec, s.AudioSampleRate, s.AudioChannels, s.Layout));
        Assert.Equal(12288, FFmpegVideoStitchService.TimeBaseDenominator(s.TimeBase));

        var gap = FFmpegVideoStitchService.ParseOutroJoinSpec(json.Replace("\"pts\":512}", "\"pts\":600}", StringComparison.Ordinal));
        Assert.False(gap!.PtsUniform);
        var dup = FFmpegVideoStitchService.ParseOutroJoinSpec(json.Replace("\"pts\":512}", "\"pts\":1024}", StringComparison.Ordinal));
        Assert.False(dup!.PtsUniform);                // 겹친 PTS
        Assert.Equal(2, dup.Frames);
        Assert.Null(FFmpegVideoStitchService.ParseOutroJoinSpec("{\"streams\":[{\"codec_type\":\"audio\",\"codec_name\":\"aac\"}]}"));
        Assert.Null(FFmpegVideoStitchService.ParseOutroJoinSpec("not json"));
        Assert.Null(FFmpegVideoStitchService.ParseOutroJoinSpec(null));
        Assert.Equal(0, FFmpegVideoStitchService.TimeBaseDenominator("1001/24000"));
        Assert.Contains("-show_data_hash", FFmpegVideoStitchService.BuildOutroJoinProbeArgs("v.mp4"));
    }

    [Fact]
    public void JoinBlocker_AndMismatch_Reasons()
    {
        Assert.Null(FFmpegVideoStitchService.OutroJoinBlocker(MainSpec()));
        Assert.Null(FFmpegVideoStitchService.OutroJoinBlocker(MainSpec(audio: true)));
        Assert.NotNull(FFmpegVideoStitchService.OutroJoinBlocker(MainSpec() with { VideoCodec = "hevc" }));
        Assert.NotNull(FFmpegVideoStitchService.OutroJoinBlocker(MainSpec() with { PixFmt = "yuv420p10le" }));
        Assert.NotNull(FFmpegVideoStitchService.OutroJoinBlocker(MainSpec() with { Width = 1919 }));
        Assert.NotNull(FFmpegVideoStitchService.OutroJoinBlocker(MainSpec() with { FrameRate = "30000/1001" }));   // 24/1 아님
        Assert.NotNull(FFmpegVideoStitchService.OutroJoinBlocker(MainSpec() with { TimeBase = null }));
        Assert.NotNull(FFmpegVideoStitchService.OutroJoinBlocker(MainSpec() with { PtsUniform = false }));
        Assert.NotNull(FFmpegVideoStitchService.OutroJoinBlocker(MainSpec() with { ExtradataHash = null }));
        Assert.NotNull(FFmpegVideoStitchService.OutroJoinBlocker(MainSpec(audio: true) with { AudioCodec = "mp3" }));
        Assert.NotNull(FFmpegVideoStitchService.OutroJoinBlocker(MainSpec(audio: true) with { Layout = "av" }));     // 오디오가 앞 = concat 스트림 배치 불일치
        Assert.NotNull(FFmpegVideoStitchService.OutroJoinBlocker(MainSpec(audio: true) with { AudioChannels = 6 }));

        Assert.Null(FFmpegVideoStitchService.OutroJoinMismatch(MainSpec(), ClipSpec(), compareAudio: false));
        var audioMain = MainSpec(audio: true);
        var audioClip = MainSpec(FFmpegVideoStitchService.OutroFrames, audio: true);
        Assert.Null(FFmpegVideoStitchService.OutroJoinMismatch(audioMain, audioClip, compareAudio: true));
        Assert.Equal("오디오 스트림", FFmpegVideoStitchService.OutroJoinMismatch(audioMain, audioClip with { AudioSampleRate = 48000 }, compareAudio: true));
        Assert.Equal("오디오 스트림", FFmpegVideoStitchService.OutroJoinMismatch(audioMain, ClipSpec(), compareAudio: true));
        Assert.Equal("코덱 설정", FFmpegVideoStitchService.OutroJoinMismatch(MainSpec(), ClipSpec() with { Profile = "Main" }, compareAudio: false));
    }

    // ───────────── ② 번인 결과 캐시 ─────────────

    [Fact]
    public async Task BurnCache_SameInputs_SkipsBurn_BgmAndLogoChangesStillHit()
    {
        var cache = Path.Combine(_dir, "bcache");
        var a = await StitchAsync("b1", cacheDir: cache);
        Assert.True(a.Result.SubtitlesBurned);
        Assert.Equal(1, CountOf(a.Calls, FFmpegVideoStitchService.SubtitleTempSuffix));
        Assert.Equal(0, a.Service.BurnCacheHits);
        Assert.Single(Directory.GetFiles(cache, PhotoStoryCutCache.BurnPrefix + "*" + PhotoStoryCutCache.Extension));

        // BGM 끔 · 아웃트로 문구 변경 · 다른 합본 파일 — 번인 입력(본편 · 자막 · 필터 · 인코더)은 그대로 → 번인 생략, 오디오 · 아웃트로 결합만
        var b = await StitchAsync("b2", cacheDir: cache, bgmOn: false, slogan: "로고만 변경");
        Assert.True(b.Result.Ok, b.Result.Message);
        Assert.True(b.Result.SubtitlesBurned);
        Assert.Equal(0, CountOf(b.Calls, FFmpegVideoStitchService.SubtitleTempSuffix));
        Assert.Equal(1, b.Service.BurnCacheHits);
        Assert.Contains("📝 자막 번인", b.Result.Message, StringComparison.Ordinal);
        Assert.True(b.Result.OutroAppended);
        Assert.Equal(1, CountOf(b.Calls, FFmpegVideoStitchService.OutroClipTempSuffix));   // 문구가 바뀐 아웃트로 클립은 새로
        Assert.Equal(1, CountOf(b.Calls, FFmpegVideoStitchService.OutroTempSuffix));
        // 복원본 = 처음 번인 산출물과 같은 바이트
        var c = await StitchAsync("b3", cacheDir: cache, outroOn: false, bgmOn: false);
        Assert.Equal(1, c.Service.BurnCacheHits);
        Assert.EndsWith(FFmpegVideoStitchService.SubtitleTempSuffix[^8..], File.ReadAllText(c.Output), StringComparison.Ordinal);
    }

    [Fact]
    public async Task BurnCache_CaptionOrGrainChange_Reburns()
    {
        var cache = Path.Combine(_dir, "bkey");
        Assert.Equal(0, (await StitchAsync("k1", cacheDir: cache, bgmOn: false, outroOn: false)).Service.BurnCacheHits);
        var caption = await StitchAsync("k2", cacheDir: cache, bgmOn: false, outroOn: false, caption: "자막 수정");
        Assert.Equal(1, CountOf(caption.Calls, FFmpegVideoStitchService.SubtitleTempSuffix));
        Assert.Equal(0, caption.Service.BurnCacheHits);
        var grain = await StitchAsync("k3", cacheDir: cache, bgmOn: false, outroOn: false, grain: "noise=alls=4:allf=t");
        Assert.Equal(1, CountOf(grain.Calls, FFmpegVideoStitchService.SubtitleTempSuffix));
        Assert.Equal(0, grain.Service.BurnCacheHits);
        // 각각 다시 돌리면 적중
        Assert.Equal(1, (await StitchAsync("k4", cacheDir: cache, bgmOn: false, outroOn: false, caption: "자막 수정")).Service.BurnCacheHits);
        Assert.Equal(1, (await StitchAsync("k5", cacheDir: cache, bgmOn: false, outroOn: false, grain: "noise=alls=4:allf=t")).Service.BurnCacheHits);
        Assert.Equal(3, Directory.GetFiles(cache, PhotoStoryCutCache.BurnPrefix + "*" + PhotoStoryCutCache.Extension).Length);
    }

    [Theory]
    [InlineData("truncate")]
    [InlineData("flip")]
    [InlineData("nosum")]
    public async Task BurnCache_CorruptEntry_Invalidated_ReburnsNormally_ThenHitsAgain(string kind)
    {
        var cache = Path.Combine(_dir, "bcorrupt_" + kind);
        await StitchAsync("c1", cacheDir: cache, bgmOn: false, outroOn: false);
        var entry = Assert.Single(Directory.GetFiles(cache, PhotoStoryCutCache.BurnPrefix + "*" + PhotoStoryCutCache.Extension));
        var sum = Path.ChangeExtension(entry, null) + PhotoStoryCutCache.IntegrityExtension;
        var bytes = File.ReadAllBytes(entry);
        if (kind == "truncate") File.WriteAllBytes(entry, bytes[..(bytes.Length / 2)]);
        else if (kind == "flip") { bytes[^1] ^= 0xFF; File.WriteAllBytes(entry, bytes); }   // 길이는 같고 내용만 다름
        else File.Delete(sum);

        var again = await StitchAsync("c2", cacheDir: cache, bgmOn: false, outroOn: false);
        Assert.True(again.Result.SubtitlesBurned);
        Assert.Equal(1, CountOf(again.Calls, FFmpegVideoStitchService.SubtitleTempSuffix));   // 정상 재번인
        Assert.Equal(0, again.Service.BurnCacheHits);
        Assert.EndsWith(FFmpegVideoStitchService.SubtitleTempSuffix[^8..], File.ReadAllText(again.Output), StringComparison.Ordinal);   // 손상본이 합본 자리에 오지 않음
        Assert.True(File.Exists(sum));                                                        // 새 항목 + 사이드카
        Assert.Equal(1, (await StitchAsync("c3", cacheDir: cache, bgmOn: false, outroOn: false)).Service.BurnCacheHits);
    }

    [Fact]
    public async Task BurnCache_Off_ByDefault_AndFailedBurnNotStored()
    {
        Assert.Null(new FFmpegVideoStitchService().BurnCacheDir);
        var cache = Path.Combine(_dir, "bfail");
        var run = await StitchAsync("f1", cacheDir: cache, bgmOn: false, outroOn: false, fail: a => a[^1].EndsWith(FFmpegVideoStitchService.SubtitleTempSuffix, StringComparison.Ordinal));
        Assert.False(run.Result.SubtitlesBurned);
        Assert.False(Directory.Exists(cache) && Directory.GetFiles(cache, PhotoStoryCutCache.BurnPrefix + "*").Length > 0);
    }

    [Fact]
    public void BurnKey_Normalization_AndSensitivity()
    {
        static string[] Args(string video, string sub, string output, string filterHead = "", string encoder = "libx264")
            => ["-i", video, "-vf", filterHead + "subtitles=filename=" + FFmpegVideoStitchService.EscapeFilterPath(sub) + ":charenc=UTF-8", "-c:v", encoder, "-preset", "veryfast", "-crf", "18", output];
        string? Key(string video, string sub, string output, string main = "sha256:m|1", string ff = "ff|1|1", string? subHash = "sha256:s|1", string? font = "font|1|1", string head = "", string encoder = "libx264")
            => FFmpegVideoStitchService.ComputeBurnKey(Args(video, sub, output, head, encoder), video, output, main, ff, sub, subHash, font);

        var k = Key(@"C:\o\a.mp4", @"C:\o\a.srt", @"C:\o\a.mp4.sub.mp4");
        Assert.NotNull(k);
        Assert.StartsWith(PhotoStoryCutCache.BurnPrefix, k, StringComparison.Ordinal);
        Assert.Equal(k, Key(@"D:\x\b.mp4", @"D:\x\b.srt", @"D:\x\b.mp4.sub.mp4"));               // 합본 파일명만 다름 = 같은 키
        Assert.NotEqual(k, Key(@"C:\o\a.mp4", @"C:\o\a.srt", @"C:\o\a.mp4.sub.mp4", main: "sha256:n|1"));        // 본편 입력
        Assert.NotEqual(k, Key(@"C:\o\a.mp4", @"C:\o\a.srt", @"C:\o\a.mp4.sub.mp4", subHash: "sha256:t|1"));     // 자막 내용
        Assert.NotEqual(k, Key(@"C:\o\a.mp4", @"C:\o\a.srt", @"C:\o\a.mp4.sub.mp4", font: "font|2|2"));          // 폰트
        Assert.NotEqual(k, Key(@"C:\o\a.mp4", @"C:\o\a.srt", @"C:\o\a.mp4.sub.mp4", head: "noise=alls=4,"));     // 그레인/필터
        Assert.NotEqual(k, Key(@"C:\o\a.mp4", @"C:\o\a.srt", @"C:\o\a.mp4.sub.mp4", encoder: "h264_nvenc"));     // 인코더(NVENC 정합성)
        Assert.NotEqual(k, Key(@"C:\o\a.mp4", @"C:\o\a.srt", @"C:\o\a.mp4.sub.mp4", ff: "ff|2|2"));              // ffmpeg 교체
        Assert.Null(Key(@"C:\o\a.mp4", @"C:\o\a.srt", @"C:\o\a.mp4.sub.mp4", main: ""));                         // 본편 해시 없음
        Assert.Null(Key(@"C:\o\a.mp4", @"C:\o\a.srt", @"C:\o\a.mp4.sub.mp4", subHash: null));                    // 자막 해시 없음
        Assert.NotEqual(k, PhotoStoryCutCache.ComputeBlobKey(PhotoStoryCutCache.OutroPrefix, PhotoStoryCutCache.BurnKeySchema, ["x"]));
    }

    // ───────────── 캐시 무결성 헬퍼 ─────────────

    [Fact]
    public void VerifiedStore_RoundTrip_Corruption_Trim()
    {
        var cache = Path.Combine(_dir, "vcache");
        var src = Path.Combine(_dir, "src.bin");
        File.WriteAllBytes(src, Enumerable.Range(0, 5000).Select(i => (byte)i).ToArray());
        const string key = PhotoStoryCutCache.BurnPrefix + "k1";
        Assert.StartsWith("sha256:", PhotoStoryCutCache.FileSha256(src), StringComparison.Ordinal);
        Assert.EndsWith("|5000", PhotoStoryCutCache.FileSha256(src), StringComparison.Ordinal);
        Assert.Null(PhotoStoryCutCache.FileSha256(Path.Combine(_dir, "missing.bin")));

        Assert.True(PhotoStoryCutCache.StoreVerified(cache, key, src));
        var dst = Path.Combine(_dir, "dst.bin");
        Assert.True(PhotoStoryCutCache.TryRestoreVerified(cache, key, dst));
        Assert.Equal(File.ReadAllBytes(src), File.ReadAllBytes(dst));

        // 손상 → false · 복사본 삭제 · 항목 + 사이드카 무효화
        File.WriteAllBytes(PhotoStoryCutCache.EntryPath(cache, key), new byte[5000]);
        File.Delete(dst);
        Assert.False(PhotoStoryCutCache.TryRestoreVerified(cache, key, dst));
        Assert.False(File.Exists(dst));
        Assert.False(File.Exists(PhotoStoryCutCache.EntryPath(cache, key)));
        Assert.False(File.Exists(PhotoStoryCutCache.IntegrityPath(cache, key)));
        Assert.False(PhotoStoryCutCache.TryRestoreVerified(cache, key, dst));   // 없는 항목

        // 상한 정리가 무결성 사이드카도 함께 지운다
        Assert.True(PhotoStoryCutCache.StoreVerified(cache, key, src));
        Assert.Equal(1, PhotoStoryCutCache.Trim(cache, maxBytes: 1, maxFiles: 400));
        Assert.Empty(Directory.GetFiles(cache));
    }

    // ───────────── 결선 ─────────────

    [Fact]
    public async Task Composer_WiresLosslessOutro_AndBothCachesToCutCacheDir()
    {
        var photo = Path.Combine(_dir, "p.jpg");
        File.WriteAllText(photo, "jpg");
        var cacheDir = Path.Combine(_dir, "wire");
        FFmpegVideoStitchService? seen = null;
        FfmpegRunner run = (_, a, _) => { if (a[^1] != "-") File.WriteAllText(a[^1], "out"); return Task.FromResult(true); };
        var service = new PhotoStoryService(() => "ffmpeg", run, outro => seen = new FFmpegVideoStitchService(() => "ffmpeg", run) { BrandOutroProvider = () => outro }) { CutCacheDir = cacheDir };
        var project = new PhotoStoryProject { Title = "wire" };
        project.Cards.Add(new PhotoStoryCard { ImagePath = photo, Caption = "자막" });
        await service.RenderAsync(project, Path.Combine(_dir, "wire.mp4"), null, null);
        Assert.NotNull(seen);
        Assert.True(seen!.LosslessOutro);
        Assert.Equal(cacheDir, seen.OutroCacheDir);
        Assert.Equal(cacheDir, seen.BurnCacheDir);

        seen = null;
        var noCache = new PhotoStoryService(() => "ffmpeg", run, outro => seen = new FFmpegVideoStitchService(() => "ffmpeg", run) { BrandOutroProvider = () => outro });
        await noCache.RenderAsync(project, Path.Combine(_dir, "wire2.mp4"), null, null);
        Assert.NotNull(seen);
        Assert.True(seen!.LosslessOutro);
        Assert.Null(seen.OutroCacheDir);
        Assert.Null(seen.BurnCacheDir);
    }
}
