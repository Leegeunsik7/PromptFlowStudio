using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using PromptFlowStudio.Services.AI;
using PromptFlowStudio.Services.Render;
using PromptFlowStudio.Services.Storyboard;
using PromptFlowStudio.ViewModels;
using Xunit;

namespace PromptFlowStudio.Tests;

/// <summary>
/// ♻🎯 46차 — (1) 2패스 라우드니스 측정 캐시: 45차 효과음 선형 유지가 재렌더마다 측정 4회(2.15–2.27 s)를 다시 돌던 것을
/// 정확 캐시(입력 내용 + 측정 인자)로만 줄인다 — 직전 감쇠량을 BGM 교체에 넘겨 쓰는 힌트는 없음(키가 다르면 45차 순서로 결정적 재측정).
/// (2) ✨ 리듬 배치가 톤(🏢 기업 신뢰형 · 🖼 미니멀 = 오버슈트 · 휩 팬 없음)과 🎯 목표 길이를 안다(45차: 15초 CF 요청 → 17.58초 · 🏢 궤적을 리듬이 덮어씀).
/// </summary>
[Trait("Category", "FastUnit")]
public sealed class PhotoStoryFortySixthPassTests : IDisposable
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pfs_p46_" + Guid.NewGuid().ToString("N"));
    private readonly string _ff, _cutA, _cutB, _sfx;

    public PhotoStoryFortySixthPassTests()
    {
        Directory.CreateDirectory(_dir);
        _ff = Write("ffmpeg.exe", "fake ffmpeg");   // 지문(경로 · 크기 · 수정 시각)이 렌더 사이에 그대로여야 측정 키가 같다
        _cutA = Write("a.mp4", "cut a");
        _cutB = Write("b.mp4", "cut b");
        _sfx = Write("whoosh.wav", "transition sfx");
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

    // 45차 원장(eval45c/e · ffmpeg 9.0.2) — 효과음 0.8 → 10.3 dB → 14.7 dB 감쇠 순서(45차 테스트와 같은 값)
    private static readonly FFmpegVideoStitchService.LoudnessMeasurement Cf15Sfx = M(-31.7, -8.52, 11, -42.46, 0.72);   // 선형 불가 · 감쇠 10.3
    private static readonly FFmpegVideoStitchService.LoudnessMeasurement Round2 = M(-35.2, -17.91, 4, -45.6, 0.3);      // 선형 불가 · 감쇠 +4.4
    private static readonly FFmpegVideoStitchService.LoudnessMeasurement Lin = M(-35.9, -23.4, 4.1, -46.3, 0.3);        // 선형
    private const string Gain0 = ",volume=0.8,afade", Gain103 = ",volume=0.2444,afade", Gain147 = ",volume=0.1473,afade";

    [Fact]
    public void MeasureKey_ReadsOnlyInputsTheGraphUses_AndNeedsEveryFingerprint()
    {
        var video = Write("v.mp4", "video 1");
        var bgm = Write("bgm.wav", "bgm 1");
        var plan = new FFmpegVideoStitchService.TransitionSfxPlan(_sfx, [3.0], 0.42, null);
        string[] Measure(bool videoAudio, FFmpegVideoStitchService.TransitionSfxPlan p)
            => FFmpegVideoStitchService.BuildLoudnessMeasureArgs(FFmpegVideoStitchService.BuildMasterMixArgs(video, bgm, p, 7, 35, videoAudio, Path.Combine(_dir, "o.mp4"), false, null))!;
        static string? Key(string[] args, string? fp = "ffmpeg|1|2") => LoudnessMeasureCache.ComputeMeasureKey(args, fp, PhotoStoryCutCache.FileSha256);

        var silent = Key(Measure(false, plan));
        Assert.NotNull(silent);
        Assert.StartsWith(LoudnessMeasureCache.MeasurePrefix, silent, StringComparison.Ordinal);
        File.WriteAllText(video, "video 2 · burned captions");                     // 무음 합본 — 그래프가 [0:a] 를 읽지 않음 → 같은 키
        Assert.Equal(silent, Key(Measure(false, plan)));
        var withAudio = Key(Measure(true, plan));
        Assert.NotNull(withAudio);
        Assert.NotEqual(silent, withAudio);
        File.WriteAllText(video, "video 3");                                        // 원본 오디오를 읽으면 영상 내용이 키
        Assert.NotEqual(withAudio, Key(Measure(true, plan)));
        Assert.NotEqual(silent, Key(Measure(false, plan with { TrimDb = 10.3 })));  // 효과음 감쇠 = 다른 인자
        File.WriteAllText(bgm, "bgm 2");                                            // BGM 내용
        Assert.NotEqual(silent, Key(Measure(false, plan)));
        Assert.Null(Key(Measure(false, plan), fp: null));                           // ffmpeg 지문 없음
        Assert.Null(LoudnessMeasureCache.ComputeMeasureKey(Measure(false, plan), "ffmpeg|1|2", _ => null));   // 읽는 입력 지문 없음
        Assert.Null(LoudnessMeasureCache.ComputeMeasureKey(["-i", bgm, "-f", "null", "-"], "ffmpeg|1|2", PhotoStoryCutCache.FileSha256));   // 그래프 없음
    }

    [Fact]
    public void Cache_EvictsOldestAtCapacity_ExactKeyOnly_NoHintPath()
    {
        var c = new LoudnessMeasureCache(capacity: 2);
        c.StoreMeasurement("a", Cf15Sfx);
        c.StoreMeasurement("b", Round2);
        c.StoreMeasurement("c", Lin);
        Assert.False(c.TryGetMeasurement("a", out _));
        Assert.True(c.TryGetMeasurement("c", out var m));
        Assert.Equal(Lin, m);
        Assert.Equal(2, c.Count);
        Assert.Equal(1, c.Hits);
        Assert.Equal(3, c.Stores);

        // 감쇠 힌트 경로 제거 — 캐시는 정확 키 측정값만, 스티처에는 힌트 채택 상태 · 힌트 키 인자가 없다
        const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
        Assert.DoesNotContain(typeof(LoudnessMeasureCache).GetMembers(All), x => x.Name.Contains("Hint", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(typeof(FFmpegVideoStitchService).GetMembers(All), x => x.Name.Contains("TrimFromHint", StringComparison.Ordinal));
        var sfxMaster = typeof(FFmpegVideoStitchService).GetMethod("WithMeasuredLoudnessSfxAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
        Assert.Equal(new[] { typeof(string), typeof(Func<double, string[]>), typeof(CancellationToken) }, sfxMaster.GetParameters().Select(p => p.ParameterType).ToArray());
    }

    private async Task<(VideoStitchResult R, FFmpegVideoStitchService Svc, string Graph, List<string> Probed)> MixAsync(string tag, string bgm, LoudnessMeasureCache? cache,
                                                                                                                         Func<string, FFmpegVideoStitchService.LoudnessMeasurement?> measure)
    {
        var calls = new List<string[]>();
        var probed = new List<string>();
        FfmpegRunner run = (_, args, _) =>
        {
            var arr = args.ToArray();
            lock (calls) calls.Add(arr);
            File.WriteAllText(arr[^1], "out");
            return Task.FromResult(true);
        };
        var svc = new FFmpegVideoStitchService(() => _ff, run, (_, _, _) => Task.FromResult<StitchProbe?>(new StitchProbe(1280, 720, HasAudio: false, Fps: 24)))
        {
            DurationProber = (_, p, _) => Task.FromResult<double?>(p == _cutA ? 3 : p == _cutB ? 4 : p == _sfx ? 0.4 : null),
            LoudnessProber = (_, measureArgs, _) =>
            {
                var g = measureArgs[Array.IndexOf(measureArgs.ToArray(), "-filter_complex") + 1];
                lock (probed) probed.Add(g);
                return Task.FromResult(measure(g));
            },
            LoudnessMeasureCache = cache,
        };
        var r = await svc.StitchCutsAsync(new[] { new StitchCut(_cutA, 3, null), new StitchCut(_cutB, 4, null) }, Path.Combine(_dir, tag + "_full.mp4"), null, null,
            new StitchBgm(bgm, 35), false, null, new TransitionSfxClip(_sfx, null, "로컬 효과음"));
        var mix = Assert.Single(calls, k => k.Contains("-stream_loop") && k.Contains("-filter_complex") && string.Join(" ", k).Contains("[sfx]", StringComparison.Ordinal));
        return (r, svc, mix[Array.IndexOf(mix, "-filter_complex") + 1], probed);
    }

    /// <summary>효과음 0.8 → 10.3 → 14.7 dB 순서로만 선형이 되는 믹스(45차 eval45c 3단계).</summary>
    private static FFmpegVideoStitchService.LoudnessMeasurement? ThreeStep(string g)
        => g.Contains(Gain0, StringComparison.Ordinal) ? Cf15Sfx : g.Contains(Gain103, StringComparison.Ordinal) ? Round2 : Lin;

    [Fact]
    public async Task SfxMaster_SameInputsRerender_ReusesEveryMeasurement_SameGraph()
    {
        var bgm = Write("bgm_pulse.wav", "pulse");
        var cache = new LoudnessMeasureCache();
        var (r1, s1, g1, p1) = await MixAsync("cold", bgm, cache, ThreeStep);
        Assert.True(r1.Ok && r1.BgmMixed, r1.Message);
        Assert.Equal(3, p1.Count);                                    // 콜드 = 45차와 같은 3단계
        Assert.Equal(14.7, s1.LastSfxLinearTrimDb, 6);
        Assert.Equal(3, s1.LoudnessMeasureRuns);
        Assert.Equal(0, s1.LoudnessMeasureCacheHits);

        var (r2, s2, g2, p2) = await MixAsync("same", bgm, cache, ThreeStep);   // 새 스티처 · 같은 서비스 캐시 = 재렌더
        Assert.True(r2.Ok && r2.BgmMixed, r2.Message);
        Assert.Empty(p2);                                             // 측정 0회
        Assert.Equal(0, s2.LoudnessMeasureRuns);
        Assert.Equal(3, s2.LoudnessMeasureCacheHits);                 // 감쇠 0 → 10.3 → 14.7 — 콜드와 같은 순서 전부 정확 캐시
        Assert.Equal(14.7, s2.LastSfxLinearTrimDb, 6);
        Assert.Equal(g1, g2);                                         // 같은 2패스 인자(측정은 결정적 → 캐시는 투명)
        Assert.Contains(Gain147, g2, StringComparison.Ordinal);
        Assert.Contains(FFmpegVideoStitchService.BuildLinearLoudnessFilter(Lin), g2, StringComparison.Ordinal);
    }

    /// <summary>캐시 없이 같은 BGM 으로 콜드 렌더 — 결정적 재측정의 기준(측정 순서 · 최종 그래프 · 감쇠량).</summary>
    private async Task<(List<string> Probed, string Graph, double TrimDb)> ColdReferenceAsync(string tag, string bgm, Func<string, FFmpegVideoStitchService.LoudnessMeasurement?> measure)
    {
        var (r, s, g, p) = await MixAsync(tag, bgm, null, measure);
        Assert.True(r.Ok && r.BgmMixed, r.Message);
        return (p, g, s.LastSfxLinearTrimDb);
    }

    [Fact]
    public async Task SfxMaster_BgmSwap_NoHint_ReMeasuresColdOrderDeterministically()
    {
        var cache = new LoudnessMeasureCache();
        var pulse = Write("bgm_pulse.wav", "pulse");
        var (_, s1, _, p1) = await MixAsync("pulse", pulse, cache, ThreeStep);
        Assert.Equal(3, p1.Count);
        Assert.Equal(14.7, s1.LastSfxLinearTrimDb, 6);
        var piano = Write("bgm_piano.wav", "piano pad");
        var (r2, s2, g2, p2) = await MixAsync("piano", piano, cache, ThreeStep);   // BGM 내용이 다름 → 정확 캐시 미적중 → 45차 순서 그대로
        var cold = await ColdReferenceAsync("piano_cold", piano, ThreeStep);
        Assert.True(r2.Ok && r2.BgmMixed, r2.Message);
        Assert.Equal(3, p2.Count);
        Assert.Equal(cold.Probed, p2);                                // 같은 측정 · 같은 순서(감쇠 0 → 10.3 → 14.7) — 직전 감쇠량으로 건너뛰지 않는다
        Assert.True(p2[0].Contains(Gain0, StringComparison.Ordinal) && p2[1].Contains(Gain103, StringComparison.Ordinal) && p2[2].Contains(Gain147, StringComparison.Ordinal));
        Assert.Equal(0, s2.LoudnessMeasureCacheHits);
        Assert.Equal(3, s2.LoudnessMeasureRuns);
        Assert.Equal(cold.TrimDb, s2.LastSfxLinearTrimDb);
        Assert.Equal(cold.Graph, g2);                                 // 캐시를 거쳐도 콜드와 같은 2패스 인자
        Assert.Contains("volume=0.35", g2, StringComparison.Ordinal);

        var (_, s3, g3, p3) = await MixAsync("pulse_back", pulse, cache, ThreeStep);   // 원래 BGM 으로 되돌림 = 정확 키 적중만
        Assert.Empty(p3);
        Assert.Equal(3, s3.LoudnessMeasureCacheHits);
        Assert.Equal(14.7, s3.LastSfxLinearTrimDb, 6);
        Assert.Contains(Gain147, g3, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SfxMaster_BgmSwap_ZeroTrimLinear_MeasuresLikeCold_NoTrimCarriedOver()
    {
        var cache = new LoudnessMeasureCache();
        await MixAsync("pulse", Write("bgm_pulse.wav", "pulse"), cache, ThreeStep);   // 직전 감쇠 14.7 dB
        var loud = Write("bgm_loud.wav", "loud bed");
        var (r2, s2, g2, p2) = await MixAsync("loud", loud, cache, _ => Lin);          // 감쇠 없이 선형인 새 베드
        var cold = await ColdReferenceAsync("loud_cold", loud, _ => Lin);
        Assert.True(r2.Ok && r2.BgmMixed, r2.Message);
        Assert.Single(p2);                                            // 감쇠 0 한 번에 선형 — 콜드와 같음
        Assert.Equal(cold.Probed, p2);
        Assert.All(p2, g => Assert.Contains(Gain0, g, StringComparison.Ordinal));     // 14.7 dB 감쇠 믹스는 재지도 쓰지도 않는다
        Assert.Equal(0, s2.LastSfxLinearTrimDb);
        Assert.Equal(cold.Graph, g2);
        Assert.Contains(FFmpegVideoStitchService.BuildLinearLoudnessFilter(Lin), g2, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SfxMaster_BgmSwap_NothingLinear_KeepsColdDynamicFallback()
    {
        var cache = new LoudnessMeasureCache();
        await MixAsync("pulse", Write("bgm_pulse.wav", "pulse"), cache, ThreeStep);
        var bed = Write("bgm_bed.wav", "bed itself");
        var (r2, s2, g2, p2) = await MixAsync("bed", bed, cache, _ => Cf15Sfx);       // 베드 자체가 원인 — 어떤 감쇠도 선형 불가
        var cold = await ColdReferenceAsync("bed_cold", bed, _ => Cf15Sfx);
        Assert.True(r2.Ok && r2.BgmMixed, r2.Message);
        Assert.Equal(2, p2.Count);                                    // 감쇠 0 + 10.3 dB 1회(다음 단계 누적 20.6 > 18 → 중단) — 콜드와 같음
        Assert.Equal(cold.Probed, p2);
        Assert.DoesNotContain(p2, g => g.Contains(Gain147, StringComparison.Ordinal));   // 직전 감쇠량 시도 없음
        Assert.Equal(0, s2.LastSfxLinearTrimDb);
        Assert.Equal(cold.Graph, g2);
        Assert.Contains(Gain0, g2, StringComparison.Ordinal);
        Assert.Contains(FFmpegVideoStitchService.BuildLinearLoudnessFilter(Cf15Sfx), g2, StringComparison.Ordinal);   // 45차와 같은 동적 폴백 문자열
    }

    [Fact]
    public async Task SfxMaster_NoCacheOrUnresolvableFfmpeg_MeasuresLike45th()
    {
        var bgm = Write("bgm_pulse.wav", "pulse");
        var (_, s1, _, p1) = await MixAsync("nocache1", bgm, null, ThreeStep);
        var (_, s2, _, p2) = await MixAsync("nocache2", bgm, null, ThreeStep);
        Assert.Equal(3, p1.Count);
        Assert.Equal(3, p2.Count);
        Assert.Equal(0, s2.LoudnessMeasureCacheHits);
        Assert.Equal(s1.LastSfxLinearTrimDb, s2.LastSfxLinearTrimDb);
    }

    // ───────────── ✨ 리듬 배치 — 톤 · 목표 길이 ─────────────

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(9)]
    [InlineData(20)]
    public void ArrangeRhythm_DefaultTones_MatchLegacyPlan(int n)
    {
        var legacy = PhotoStoryComposer.ArrangeRhythm(n);
        foreach (var tone in new[] { PhotoStoryStylePreset.Custom, PhotoStoryStylePreset.DynamicCf })
        {
            var p = PhotoStoryComposer.ArrangeRhythm(n, tone, 0);
            Assert.Equal(legacy.MotionKeys, p.MotionKeys);
            Assert.Equal(legacy.DurationsSec, p.DurationsSec);
            Assert.Equal(legacy.WhipCutIndices, p.WhipCutIndices);
            Assert.Equal(legacy.TransitionSfx, p.TransitionSfx);
            Assert.Equal(legacy.BrandOutro, p.BrandOutro);
        }
    }

    [Theory]
    [InlineData(5)]
    [InlineData(9)]
    [InlineData(20)]
    public void ArrangeRhythm_CalmTones_NoOvershootNoWhip_CorporateMatchesPresetTrajectories(int n)
    {
        var corp = PhotoStoryComposer.ArrangeRhythm(n, PhotoStoryStylePreset.CorporateTrust, 0);
        var minimal = PhotoStoryComposer.ArrangeRhythm(n, PhotoStoryStylePreset.MinimalOriginal, 0);
        foreach (var p in new[] { corp, minimal })
        {
            Assert.DoesNotContain(CinematicMotionPresets.Overshoot.Key, p.MotionKeys);
            Assert.DoesNotContain(CinematicMotionPresets.WhipPan.Key, p.MotionKeys);
            Assert.Empty(p.WhipCutIndices);
            Assert.False(p.TransitionSfx);
            Assert.True(p.BrandOutro);
        }
        // 🏢 프리셋 적용(ApplyStableMotions)과 같은 오빗 · 패럴랙스 교차
        var project = new PhotoStoryProject();
        for (var i = 0; i < n; i++) project.Cards.Add(new PhotoStoryCard { ImagePath = "p" + i.ToString(Inv) + ".jpg" });
        PhotoStoryStylePresets.Apply(project, PhotoStoryStylePreset.CorporateTrust);
        Assert.Equal(project.Cards.Select(c => c.MotionKey).ToArray(), corp.MotionKeys);
        Assert.Equal(MotionFilterCompiler.ZoomInKey, minimal.MotionKeys[0]);
        Assert.Equal(MotionFilterCompiler.ZoomOutKey, minimal.MotionKeys[^1]);
    }

    [Theory]
    [InlineData(6, 15.0)]
    [InlineData(5, 12.0)]
    [InlineData(9, 30.0)]
    [InlineData(20, 50.0)]
    public void ArrangeRhythm_Target_EstimateLandsOnTargetWithinOneFrame(int n, double target)
    {
        foreach (var tone in new[] { PhotoStoryStylePreset.DynamicCf, PhotoStoryStylePreset.CorporateTrust, PhotoStoryStylePreset.MinimalOriginal })
        {
            var p = PhotoStoryComposer.ArrangeRhythm(n, tone, target);
            var cards = Enumerable.Range(0, n).Select(i => new PhotoStoryCard { ImagePath = "p" + i.ToString(Inv) + ".jpg" }).ToList();
            PhotoStoryComposer.ApplyRhythm(cards, p);
            Assert.All(p.DurationsSec, d => Assert.InRange(d, PhotoStoryComposer.MinCutSec, PhotoStoryComposer.MaxCutSec));
            var tol = 0.5 / 24 + n * 0.005;   // 반 프레임 + 컷별 0.01초 표기 반올림
            Assert.InRange(PhotoStoryComposer.EstimateSeconds(cards, p.BrandOutro), target - tol, target + tol);
            var frames = cards.Sum(c => MotionFilterCompiler.StillFrameCount(c.DurationSec, MotionFilterCompiler.StandardFps));
            var whipFrames = p.WhipCutIndices.Length * MotionFilterCompiler.WhipPanTransitionSec * MotionFilterCompiler.StandardFps;
            Assert.Equal(Math.Round((target - BrandOutro.DurationSec) * MotionFilterCompiler.StandardFps + whipFrames), frames);   // 본편 프레임 = 목표 − 아웃트로
            Assert.Equal(PhotoStoryComposer.ArrangeRhythm(n, tone, 0).MotionKeys, p.MotionKeys);                                     // 목표는 길이만 바꾼다
        }
    }

    [Fact]
    public void ArrangeRhythm_Target_KeepsRhythmRatiosAndClampsWhenInfeasible()
    {
        var baseline = PhotoStoryComposer.ArrangeRhythm(6);
        var fit = PhotoStoryComposer.ArrangeRhythm(6, PhotoStoryStylePreset.DynamicCf, 15);
        for (var i = 1; i < 6; i++)   // 길이 순서(긴 컷/짧은 컷) 유지
            Assert.Equal(Math.Sign(baseline.DurationsSec[i] - baseline.DurationsSec[i - 1]), Math.Sign(Math.Round(fit.DurationsSec[i] - fit.DurationsSec[i - 1], 2)));
        Assert.All(PhotoStoryComposer.ArrangeRhythm(6, PhotoStoryStylePreset.DynamicCf, 3).DurationsSec, d => Assert.Equal(PhotoStoryComposer.MinCutSec, d));
        Assert.All(PhotoStoryComposer.ArrangeRhythm(6, PhotoStoryStylePreset.DynamicCf, 120).DurationsSec, d => Assert.Equal(PhotoStoryComposer.MaxCutSec, d));
        Assert.Equal(baseline.DurationsSec, PhotoStoryComposer.ArrangeRhythm(6, PhotoStoryStylePreset.DynamicCf, double.NaN).DurationsSec);
        Assert.Equal(baseline.DurationsSec, PhotoStoryComposer.ArrangeRhythm(6, PhotoStoryStylePreset.DynamicCf, -5).DurationsSec);
        Assert.Empty(PhotoStoryComposer.ArrangeRhythm(0, PhotoStoryStylePreset.DynamicCf, 15).DurationsSec);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(-3, 0)]
    [InlineData(double.NaN, 0)]
    [InlineData(1, 3)]
    [InlineData(15.04, 15)]
    [InlineData(500, 120)]
    public void ClampTargetSeconds_ZeroIsAuto_RangeAndTenthStep(double raw, double expected)
        => Assert.Equal(expected, PhotoStoryComposer.ClampTargetSeconds(raw));

    private static PhotoStoryViewModel Vm(int photos)
    {
        var vm = new PhotoStoryViewModel(new PhotoStoryService(() => null, (_, _, _) => Task.FromResult(false), null));
        Assert.Equal(photos, vm.AddPhotos(Enumerable.Range(0, photos).Select(i => "C:/p46/p" + i.ToString(Inv) + ".jpg").ToArray()));
        return vm;
    }

    [Fact]
    public void ViewModel_CorporateTrustThenArrange_KeepsPresetTrajectories_NoSfx_TargetLength()
    {
        using var vm = Vm(5);
        Assert.True(vm.ApplyStylePreset(PhotoStoryStylePreset.CorporateTrust));
        var preset = vm.Project.Cards.Select(c => c.MotionKey).ToArray();
        vm.Project.TargetSeconds = 14;
        vm.NotifyOptionsChanged();
        Assert.True(vm.AutoArrangeRhythm());
        Assert.Equal(preset, vm.Project.Cards.Select(c => c.MotionKey).ToArray());   // 45차: 오버슈트 · 줌인이 🏢 궤적을 덮어썼다
        Assert.False(vm.Project.TransitionSfx);
        Assert.Equal(PhotoStoryStylePreset.CorporateTrust, vm.ActiveStylePreset);
        Assert.InRange(vm.EstimatedSeconds, 14 - 1.0 / 24, 14 + 1.0 / 24);
        Assert.Contains("(🎯 목표 14.0초)", vm.Status, StringComparison.Ordinal);
    }

    [Fact]
    public void ViewModel_DynamicCfArrange_UnchangedWithoutTarget_AndSanitizeClampsTarget()
    {
        using var vm = Vm(6);
        Assert.True(vm.ApplyStylePreset(PhotoStoryStylePreset.DynamicCf));
        Assert.True(vm.AutoArrangeRhythm());
        var legacy = PhotoStoryComposer.ArrangeRhythm(6);
        Assert.Equal(legacy.MotionKeys, vm.Project.Cards.Select(c => c.MotionKey).ToArray());
        Assert.Equal(legacy.DurationsSec, vm.Project.Cards.Select(c => c.DurationSec).ToArray());
        Assert.True(vm.Project.TransitionSfx);
        Assert.DoesNotContain("🎯", vm.Status, StringComparison.Ordinal);

        var project = new PhotoStoryProject { TargetSeconds = 999 };
        PhotoStoryComposer.Sanitize(project);
        Assert.Equal(PhotoStoryComposer.MaxTargetSec, project.TargetSeconds);
        var restored = PhotoStoryComposer.RestoreSnapshot(PhotoStoryComposer.Snapshot(new PhotoStoryProject { TargetSeconds = 15 }));
        Assert.Equal(15, restored!.TargetSeconds);   // 실행 취소 스냅샷 · 저장 파일에 실린다
    }
}
