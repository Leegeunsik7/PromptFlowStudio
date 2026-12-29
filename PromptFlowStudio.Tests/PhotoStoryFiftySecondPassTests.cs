using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using PromptFlowStudio.Services.AI;
using PromptFlowStudio.Services.Export;
using PromptFlowStudio.Services.Render;
using PromptFlowStudio.Services.Storyboard;
using Xunit;
using Xunit.Abstractions;

namespace PromptFlowStudio.Tests;

/// <summary>
/// ♻ 52차 — r0–r6 캐시 플랜 · 효과음 측정 키 정합. eval51b 원장 점검: 컷 예측(칩 · 프리뷰) 11/11행 = 실제 컷 렌더 수,
/// r0–r2 측정 4/4 재사용 · 감쇠 16.3 dB 동일, r3(BGM 교체) · r4(스타일 → BGM 경로) 미적중은 입력 변경, r5/r6 프리뷰는 측정 없음 — 어긋남 0.
/// 46차 단위 테스트는 아웃트로 없는 효과음 믹스만 다뤘다. r0–r6 가 실제로 타는 경로(자막 번인 → 아웃트로 덧붙임 → 최종 길이 실측 → 효과음 마스터)에서
/// 측정 키 = 렌더 인자 · 재렌더 재사용 · 프리뷰 무측정을 고정한다(제품 코드 무변경).
/// </summary>
[Trait("Category", "FastUnit")]
public sealed class PhotoStoryFiftySecondPassTests : IDisposable
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private readonly ITestOutputHelper _output;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pfs_p52_" + Guid.NewGuid().ToString("N"));
    private readonly string _ff, _cutA, _cutB, _sfx, _bgm;

    public PhotoStoryFiftySecondPassTests(ITestOutputHelper output)
    {
        _output = output;
        Directory.CreateDirectory(_dir);
        _ff = Write("ffmpeg.exe", "fake ffmpeg");   // 지문(경로 · 크기 · 수정 시각)이 렌더 사이에 그대로여야 측정 키가 같다
        _cutA = Write("a.mp4", "cut a");
        _cutB = Write("b.mp4", "cut b");
        _sfx = Write("whoosh.wav", "transition sfx");
        _bgm = Write("bgm_pulse.wav", "pulse");
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private string Write(string name, string content)
    {
        var p = Path.Combine(_dir, name);
        File.WriteAllText(p, content);
        return p;
    }

    private static FFmpegVideoStitchService.LoudnessMeasurement M(double i, double tp, double lra, double thresh, double offset) => new(i, tp, lra, thresh, offset);

    // 46차 테스트와 같은 값(45차 원장 eval45c/e · ffmpeg 9.0.2) — 효과음 0.8 → 10.3 dB → 14.7 dB 감쇠 순서
    private static readonly FFmpegVideoStitchService.LoudnessMeasurement Cf15Sfx = M(-31.7, -8.52, 11, -42.46, 0.72);   // 선형 불가 · 감쇠 10.3
    private static readonly FFmpegVideoStitchService.LoudnessMeasurement Round2 = M(-35.2, -17.91, 4, -45.6, 0.3);      // 선형 불가 · 감쇠 +4.4
    private static readonly FFmpegVideoStitchService.LoudnessMeasurement Lin = M(-35.9, -23.4, 4.1, -46.3, 0.3);        // 선형
    private const string Gain0 = ",volume=0.8,afade", Gain103 = ",volume=0.2444,afade", Gain147 = ",volume=0.1473,afade";

    private static FFmpegVideoStitchService.LoudnessMeasurement? ThreeStep(string g)
        => g.Contains(Gain0, StringComparison.Ordinal) ? Cf15Sfx : g.Contains(Gain103, StringComparison.Ordinal) ? Round2 : Lin;

    private sealed record Run(VideoStitchResult R, FFmpegVideoStitchService Svc, string[] Mix, string Graph, List<string> Probed, List<string> FinalProbes);

    /// <summary>
    /// r0–r6 경로 — 컷 2개(3 + 4초 · 자막) + BGM + 전환 효과음 + 브랜드 아웃트로 + 자막 번인. 실행기는 매 출력에 새 내용을 써서(번인 · 아웃트로 결과가 렌더마다 다름)
    /// 무음 합본 영상이 측정 키에 들어가지 않음을 함께 본다. <paramref name="finalSec"/> = 아웃트로 덧붙임 뒤 최종 파일 길이 실측값.
    /// </summary>
    private async Task<Run> MixAsync(string tag, string[] captions, LoudnessMeasureCache? cache, Func<string, FFmpegVideoStitchService.LoudnessMeasurement?> measure,
                                     double finalSec = 8.5, bool preview = false)
    {
        var calls = new List<string[]>();
        var probed = new List<string>();
        var finals = new List<string>();
        var output = Path.Combine(_dir, tag + "_full.mp4");
        FfmpegRunner run = (_, args, _) =>
        {
            var arr = args.ToArray();
            lock (calls) calls.Add(arr);
            File.WriteAllText(arr[^1], "out " + Guid.NewGuid().ToString("N"));
            return Task.FromResult(true);
        };
        var svc = new FFmpegVideoStitchService(() => _ff, run, (_, _, _) => Task.FromResult<StitchProbe?>(new StitchProbe(1280, 720, HasAudio: false, Fps: 24)))
        {
            DurationProber = (_, p, _) =>
            {
                if (p == _cutA) return Task.FromResult<double?>(3);
                if (p == _cutB) return Task.FromResult<double?>(4);
                if (p == _sfx) return Task.FromResult<double?>(0.4);
                if (string.Equals(Path.GetFullPath(p), output, StringComparison.OrdinalIgnoreCase)) { lock (finals) finals.Add(p); return Task.FromResult<double?>(finalSec); }
                return Task.FromResult<double?>(null);
            },
            LoudnessProber = (_, measureArgs, _) =>
            {
                var g = measureArgs[Array.IndexOf(measureArgs.ToArray(), "-filter_complex") + 1];
                lock (probed) probed.Add(g);
                return Task.FromResult(measure(g));
            },
            LoudnessMeasureCache = cache,
            BrandOutroProvider = static () => new BrandOutro(null, "PromptFlow", "현장을 움직이는 제어"),
            OutroFontResolver = static () => null,
            SubtitleFontResolver = static () => null,
            FastPreview = preview,
        };
        var r = await svc.StitchCutsAsync(new[] { new StitchCut(_cutA, 3, null, captions[0]), new StitchCut(_cutB, 4, null, captions[1]) }, output, null,
            new SubtitleGeneratorService(), new StitchBgm(_bgm, 35), true, null, new TransitionSfxClip(_sfx, null, "로컬 효과음"));
        var mix = Assert.Single(calls, k => k.Contains("-stream_loop") && k.Contains("-filter_complex") && string.Join(" ", k).Contains("[sfx]", StringComparison.Ordinal));
        var graph = mix[Array.IndexOf(mix, "-filter_complex") + 1];
        var t = mix[Array.IndexOf(mix, "-t") + 1];
        _output.WriteLine(tag + ": ok=" + r.Ok + " bgm=" + r.BgmMixed + " probes=" + probed.Count.ToString(Inv) + " runs=" + svc.LoudnessMeasureRuns.ToString(Inv)
            + " hits=" + svc.LoudnessMeasureCacheHits.ToString(Inv) + " trim=" + svc.LastSfxLinearTrimDb.ToString("0.0", Inv) + " -t " + t + " finalProbes=" + finals.Count.ToString(Inv)
            + " linear=" + graph.Contains(":linear=true", StringComparison.Ordinal) + " msg=" + r.Message);
        return new Run(r, svc, mix, graph, probed, finals);
    }

    /// <summary>측정 그래프에서 출력단(계측 · 리미터 · json loudnorm) 앞부분 = 렌더 그래프가 같은 자리에 가져야 할 믹스 본체.</summary>
    private static string MixBody(string measuredGraph)
    {
        var at = measuredGraph.IndexOf(FFmpegVideoStitchService.LoudnessMeterFilter, StringComparison.Ordinal);
        Assert.True(at > 0, "측정 그래프에 계측기 없음");
        return measuredGraph[..at];
    }

    [Fact]
    public async Task OutroSfxMaster_Rerender_ReusesEveryMeasurement_RenderedGraphIsTheMeasuredGraph()
    {
        var cache = new LoudnessMeasureCache();
        var cold = await MixAsync("cold", ["제어 기술", "정밀 제어"], cache, ThreeStep);
        Assert.True(cold.R.Ok && cold.R.BgmMixed, cold.R.Message);
        Assert.Equal(3, cold.Probed.Count);                                    // 46차와 같은 3단계(감쇠 0 → 10.3 → 14.7)
        Assert.Equal(3, cold.Svc.LoudnessMeasureRuns);
        Assert.Equal(0, cold.Svc.LoudnessMeasureCacheHits);
        Assert.Equal(14.7, cold.Svc.LastSfxLinearTrimDb, 6);
        Assert.NotEmpty(cold.FinalProbes);                                     // 아웃트로 덧붙임 뒤 최종 길이 실측 경로(r0–r6 와 같은 자리)
        // 측정 키 = 렌더 인자: 선형이 된 마지막 측정의 믹스 본체 + 리미터 + 그 측정값의 2패스 필터가 곧 렌더 그래프
        Assert.StartsWith(MixBody(cold.Probed[^1]) + FFmpegVideoStitchService.MasterLimiterFilter + "," + FFmpegVideoStitchService.BuildLinearLoudnessFilter(Lin),
            cold.Graph, StringComparison.Ordinal);
        Assert.Contains(Gain147, cold.Graph, StringComparison.Ordinal);

        var same = await MixAsync("same", ["제어 기술", "정밀 제어"], cache, ThreeStep);   // r0 — 번인 · 아웃트로 결과 내용은 새로 쓰였다
        Assert.True(same.R.Ok && same.R.BgmMixed, same.R.Message);
        Assert.Empty(same.Probed);
        Assert.Equal(0, same.Svc.LoudnessMeasureRuns);
        Assert.Equal(3, same.Svc.LoudnessMeasureCacheHits);
        Assert.Equal(14.7, same.Svc.LastSfxLinearTrimDb, 6);
        Assert.Equal(cold.Graph, same.Graph);
        Assert.Equal(cold.Mix[Array.IndexOf(cold.Mix, "-t") + 1], same.Mix[Array.IndexOf(same.Mix, "-t") + 1]);
    }

    [Fact]
    public async Task OutroSfxMaster_CaptionTextOnly_KeepsMeasureKeys_CaptionPresenceChangesThem()
    {
        var cache = new LoudnessMeasureCache();
        var cold = await MixAsync("cold", ["제어 기술", "정밀 제어"], cache, ThreeStep);
        Assert.Equal(3, cold.Probed.Count);

        var text = await MixAsync("text", ["제어 기술이 현장을 바꿔요", "PLC로 정밀하게"], cache, ThreeStep);   // r1/r2 — 문구만(덕킹 구간 같음)
        Assert.True(text.R.Ok && text.R.BgmMixed, text.R.Message);
        Assert.Empty(text.Probed);
        Assert.Equal(3, text.Svc.LoudnessMeasureCacheHits);
        Assert.Equal(cold.Graph, text.Graph);

        var gap = await MixAsync("gap", ["제어 기술", ""], cache, ThreeStep);   // 대조 — 자막 유무가 바뀌면 덕킹 구간이 달라 정확 키 미적중(재측정)
        Assert.True(gap.R.Ok && gap.R.BgmMixed, gap.R.Message);
        Assert.Equal(3, gap.Probed.Count);
        Assert.Equal(0, gap.Svc.LoudnessMeasureCacheHits);
        Assert.NotEqual(cold.Graph, gap.Graph);
        Assert.StartsWith(MixBody(gap.Probed[^1]) + FFmpegVideoStitchService.MasterLimiterFilter, gap.Graph, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OutroSfxMaster_FinalLengthProbe_IsTheMeasuredAndRenderedLength()
    {
        var cache = new LoudnessMeasureCache();
        var cold = await MixAsync("cold", ["제어 기술", "정밀 제어"], cache, ThreeStep);
        var longer = await MixAsync("longer", ["제어 기술", "정밀 제어"], cache, ThreeStep, finalSec: 8.542);   // 최종 파일이 1프레임 길게 실측된 렌더
        Assert.True(longer.R.Ok && longer.R.BgmMixed, longer.R.Message);
        var tCold = cold.Mix[Array.IndexOf(cold.Mix, "-t") + 1];
        var tLonger = longer.Mix[Array.IndexOf(longer.Mix, "-t") + 1];
        _output.WriteLine("-t cold " + tCold + " · longer " + tLonger);
        Assert.NotEqual(tCold, tLonger);
        Assert.Equal(3, longer.Probed.Count);                                  // 길이가 다른 오디오 = 다른 측정 키(이전 길이 측정값을 쓰지 않음)
        Assert.Equal(0, longer.Svc.LoudnessMeasureCacheHits);
        Assert.All(longer.Probed, g => Assert.Contains("atrim=0:" + tLonger, g, StringComparison.Ordinal));   // 측정 = 렌더와 같은 실측 길이
        Assert.Contains("atrim=0:" + tLonger, longer.Graph, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Preview_OutroSfxMaster_NeverMeasures_NorTouchesTheCache()
    {
        var cache = new LoudnessMeasureCache();
        await MixAsync("master", ["제어 기술", "정밀 제어"], cache, ThreeStep);
        var stores = cache.Stores;
        var hits = cache.Hits;
        var count = cache.Count;

        var pv = await MixAsync("preview", ["제어 기술", "정밀 제어"], cache, ThreeStep, preview: true);   // r5/r6 — ⚡ 1패스 오디오
        Assert.True(pv.R.Ok && pv.R.BgmMixed, pv.R.Message);
        Assert.Empty(pv.Probed);
        Assert.Equal(0, pv.Svc.LoudnessMeasureRuns);
        Assert.Equal(0, pv.Svc.LoudnessMeasureCacheHits);
        Assert.Equal(0, pv.Svc.LastSfxLinearTrimDb);
        Assert.Equal((stores, hits, count), (cache.Stores, cache.Hits, cache.Count));   // 조회도 보관도 없음
        Assert.Contains(Gain0, pv.Graph, StringComparison.Ordinal);            // 감쇠 없는 효과음
        Assert.Contains(FFmpegVideoStitchService.MasterOutputChain + "[aout]", pv.Graph, StringComparison.Ordinal);   // 단일 패스 출력단 그대로
        Assert.DoesNotContain("measured_I=", pv.Graph, StringComparison.Ordinal);
    }
}
