using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using PromptFlowStudio.Services.Render;
using PromptFlowStudio.Services.Storyboard;
using PromptFlowStudio.ViewModels;
using Xunit;
using Xunit.Abstractions;

namespace PromptFlowStudio.Tests;

/// <summary>
/// 🏢 64차 — 톤 → 모션 일관성: 🏢 기업 신뢰형 리듬 배치(<see cref="PhotoStoryComposer.ArrangeRhythm(int, PhotoStoryStylePreset, double, IReadOnlyList{bool})"/>)가
/// 오빗 · 패럴랙스 교차를 프리셋(<see cref="PhotoStoryStylePresets.Apply"/> — 사진 컷끼리만 센다)과 같이 사진 컷끼리만 센다. 63차까지는 카드 번호로 교차해
/// 🎬 영상 카드가 섞이면 그 뒤 사진부터 프리셋과 반대 궤적 · 길이(오빗 3.0 ↔ 패럴랙스 2.5초)가 되어, 같은 🏢 요청이 '스타일 → 리듬 배치' ·
/// '리듬 배치 → 스타일' 순서에 따라 다른 컷이 됐다. 사진만 있는 세트(eval p1/p2/p3)는 63차와 같은 계획 · 렌더. 대조는 표지 없는 호출(= 63차 규칙 오라클).
/// </summary>
[Trait("Category", "FastUnit")]
public sealed class PhotoStorySixtyFourthPassTests
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private static readonly PhotoStoryStylePreset[] Tones = [PhotoStoryStylePreset.Custom, PhotoStoryStylePreset.CorporateTrust, PhotoStoryStylePreset.DynamicCf, PhotoStoryStylePreset.MinimalOriginal];
    private static readonly string Orbit = CinematicMotionPresets.Orbit.Key;
    private static readonly string Parallax = CinematicMotionPresets.Parallax.Key;
    private readonly ITestOutputHelper _out;

    public PhotoStorySixtyFourthPassTests(ITestOutputHelper output) => _out = output;

    private static bool[] Mask(string pattern) => pattern.Select(static ch => ch == 'v').ToArray();

    private static List<PhotoStoryCard> Cards(bool[] video)
        => video.Select((v, i) => new PhotoStoryCard { ImagePath = "C:/p64/" + (v ? "v" : "p") + i.ToString(Inv) + (v ? ".mp4" : ".jpg") }).ToList();

    private static string[] PresetKeys(bool[] video)
    {
        var project = new PhotoStoryProject();
        project.Cards.AddRange(Cards(video));
        PhotoStoryStylePresets.Apply(project, PhotoStoryStylePreset.CorporateTrust);
        return project.Cards.Select(static c => c.MotionKey).ToArray();
    }

    private static void AssertSamePlan(PhotoStoryRhythmPlan expected, PhotoStoryRhythmPlan actual)
    {
        Assert.Equal(expected.MotionKeys, actual.MotionKeys);
        Assert.Equal(expected.DurationsSec, actual.DurationsSec);
        Assert.Equal(expected.WhipCutIndices, actual.WhipCutIndices);
        Assert.Equal(expected.TransitionSfx, actual.TransitionSfx);
        Assert.Equal(expected.BrandOutro, actual.BrandOutro);
    }

    /// <summary>🏢 계획의 사진 컷 = 프리셋 궤적 · 길이는 그 궤적을 따름, 영상 카드 자리 = 63차 자리별 키 · 길이. 반환 = 63차와 달라진 사진 컷 수.</summary>
    private static int AssertCorporatePlan(bool[] video, PhotoStoryRhythmPlan plan)
    {
        var n = video.Length;
        var preset = PresetKeys(video);
        var legacy = PhotoStoryComposer.ArrangeRhythm(n, PhotoStoryStylePreset.CorporateTrust, 0);
        Assert.Empty(plan.WhipCutIndices);
        Assert.False(plan.TransitionSfx);
        var changed = 0;
        var videosBefore = 0;
        for (var i = 0; i < n; i++)
        {
            if (video[i])
            {
                Assert.Equal(legacy.MotionKeys[i], plan.MotionKeys[i]);
                Assert.Equal(legacy.DurationsSec[i], plan.DurationsSec[i]);
                videosBefore++;
                continue;
            }
            Assert.Equal(preset[i], plan.MotionKeys[i]);
            var expectedSec = i == 0 ? PhotoStoryComposer.OpeningSec : i == n - 1 ? PhotoStoryComposer.EndingSec
                            : plan.MotionKeys[i] == Orbit ? PhotoStoryComposer.OrbitSec : PhotoStoryComposer.ParallaxSec;
            Assert.Equal(expectedSec, plan.DurationsSec[i]);
            // 63차(카드 번호 교차)와 갈리는 자리 = 앞선 영상 카드 수가 홀수인 사진 컷
            var differs = plan.MotionKeys[i] != legacy.MotionKeys[i];
            Assert.Equal(videosBefore % 2 == 1, differs);
            if (differs) changed++;
        }
        return changed;
    }

    [Fact]
    public void PhotoOnly_VideoMaskAbsentOrAllFalse_SamePlanAsSixtyThird()
    {
        var sets = 0;
        foreach (var tone in Tones)
            foreach (var target in new[] { 0, 12.0, 30.0, double.NaN })
                for (var n = 0; n <= PhotoStoryComposer.MaxPhotos; n++)
                {
                    var legacy = PhotoStoryComposer.ArrangeRhythm(n, tone, target);
                    AssertSamePlan(legacy, PhotoStoryComposer.ArrangeRhythm(n, tone, target, null));
                    AssertSamePlan(legacy, PhotoStoryComposer.ArrangeRhythm(n, tone, target, new bool[n]));
                    AssertSamePlan(legacy, PhotoStoryComposer.ArrangeRhythm(n, tone, target, new bool[n / 2]));   // 짧은 표지 = 나머지는 사진
                    sets++;
                }
        _out.WriteLine("photo-only sets=" + sets.ToString(Inv));
    }

    [Theory]
    [InlineData("vpppp")]
    [InlineData("pvppp")]
    [InlineData("ppvpp")]
    [InlineData("ppppv")]
    [InlineData("pvpvpp")]
    [InlineData("vvppvp")]
    [InlineData("pvvvp")]
    [InlineData("vvvvv")]
    [InlineData("ppppppppvppppppppppp")]
    public void CorporateTrust_WithVideoCards_PhotoTrajectoriesMatchPreset_DurationsFollowTrajectory(string pattern)
    {
        var video = Mask(pattern);
        var plan = PhotoStoryComposer.ArrangeRhythm(video.Length, PhotoStoryStylePreset.CorporateTrust, 0, video);
        var changed = AssertCorporatePlan(video, plan);
        _out.WriteLine(pattern + " changedPhotoCuts=" + changed.ToString(Inv) + " keys=" + string.Join(",", plan.MotionKeys) + " durs=" + string.Join(",", plan.DurationsSec.Select(d => d.ToString("0.00", Inv))));
    }

    [Fact]
    public void CorporateTrust_PhotoAfterOneVideo_WasOppositeTrajectoryInSixtyThird()
    {
        // 사진 · 영상 · 사진 · 사진 · 사진: 63차 = 카드 번호 교차(2번 사진 = 오빗) · 프리셋 = 사진 순번 교차(2번 사진 = 둘째 사진 = 패럴랙스)
        var video = Mask("pvppp");
        var legacy = PhotoStoryComposer.ArrangeRhythm(5, PhotoStoryStylePreset.CorporateTrust, 0);
        var plan = PhotoStoryComposer.ArrangeRhythm(5, PhotoStoryStylePreset.CorporateTrust, 0, video);
        var preset = PresetKeys(video);
        Assert.Equal(new[] { Orbit, Parallax, Orbit, Parallax, Orbit }, legacy.MotionKeys);
        Assert.Equal(new[] { 3.0, 2.5, 3.0, 2.5, 3.5 }, legacy.DurationsSec);
        Assert.Equal(Parallax, preset[2]);
        Assert.NotEqual(preset[2], legacy.MotionKeys[2]);   // 대조: 63차는 프리셋과 반대 궤적
        Assert.Equal(new[] { Orbit, Parallax, Parallax, Orbit, Parallax }, plan.MotionKeys);
        Assert.Equal(new[] { 3.0, 2.5, 2.5, 3.0, 3.5 }, plan.DurationsSec);
    }

    [Fact]
    public void OtherTones_IgnoreVideoMask()
    {
        var rng = new Random(64);
        var checkedSets = 0;
        for (var s = 0; s < 600; s++)
        {
            var n = rng.Next(0, PhotoStoryComposer.MaxPhotos + 1);
            var video = Enumerable.Range(0, n).Select(_ => rng.NextDouble() < 0.35).ToArray();
            var target = s % 3 == 0 ? 0 : 8 + rng.Next(0, 50);
            foreach (var tone in new[] { PhotoStoryStylePreset.Custom, PhotoStoryStylePreset.DynamicCf, PhotoStoryStylePreset.MinimalOriginal })
            {
                AssertSamePlan(PhotoStoryComposer.ArrangeRhythm(n, tone, target), PhotoStoryComposer.ArrangeRhythm(n, tone, target, video));
                checkedSets++;
            }
        }
        _out.WriteLine("other-tone sets=" + checkedSets.ToString(Inv));
    }

    [Theory]
    [InlineData("pvppp", 12.0)]
    [InlineData("vvppvp", 15.0)]
    [InlineData("ppppppppvppppppppppp", 50.0)]
    [InlineData("pvvvp", 9.0)]
    public void CorporateTrust_WithVideoCards_TargetLandsOnTarget_TrajectoriesUnchangedByTarget(string pattern, double target)
    {
        var video = Mask(pattern);
        var n = video.Length;
        var fit = PhotoStoryComposer.ArrangeRhythm(n, PhotoStoryStylePreset.CorporateTrust, target, video);
        var free = PhotoStoryComposer.ArrangeRhythm(n, PhotoStoryStylePreset.CorporateTrust, 0, video);
        Assert.Equal(free.MotionKeys, fit.MotionKeys);   // 목표는 길이만 바꾼다
        var cards = Cards(video);
        PhotoStoryComposer.ApplyRhythm(cards, fit);
        Assert.All(fit.DurationsSec, d => Assert.InRange(d, PhotoStoryComposer.MinCutSec, PhotoStoryComposer.MaxCutSec));
        var tol = 0.5 / 24 + n * 0.005;
        Assert.InRange(PhotoStoryComposer.EstimateSeconds(cards, fit.BrandOutro), target - tol, target + tol);
        var frames = cards.Sum(c => MotionFilterCompiler.StillFrameCount(c.DurationSec, MotionFilterCompiler.StandardFps));
        Assert.Equal(Math.Round((target - BrandOutro.DurationSec) * MotionFilterCompiler.StandardFps), frames);
    }

    [Fact]
    public void CorporateTrust_RandomVideoMixes_MatchPresetAndKeepVideoSlots()
    {
        var rng = new Random(6464);
        int sets = 0, mixed = 0, changedSets = 0, changedCuts = 0, photoOnlySame = 0;
        for (var s = 0; s < 3000; s++)
        {
            var n = rng.Next(1, PhotoStoryComposer.MaxPhotos + 1);
            var video = Enumerable.Range(0, n).Select(_ => rng.NextDouble() < 0.3).ToArray();
            var plan = PhotoStoryComposer.ArrangeRhythm(n, PhotoStoryStylePreset.CorporateTrust, 0, video);
            var changed = AssertCorporatePlan(video, plan);
            sets++;
            if (video.Contains(true)) mixed++;
            else
            {
                AssertSamePlan(PhotoStoryComposer.ArrangeRhythm(n, PhotoStoryStylePreset.CorporateTrust, 0), plan);
                photoOnlySame++;
            }
            if (changed > 0) { changedSets++; changedCuts += changed; }
        }
        _out.WriteLine("sets=" + sets.ToString(Inv) + " mixed=" + mixed.ToString(Inv) + " photoOnlySame=" + photoOnlySame.ToString(Inv)
                       + " changedSets=" + changedSets.ToString(Inv) + " changedPhotoCuts=" + changedCuts.ToString(Inv));
        Assert.True(changedSets > 0);
        Assert.True(photoOnlySame > 0);
        Assert.Equal(sets, mixed + photoOnlySame);
    }

    [Theory]
    [InlineData("pvpppp")]
    [InlineData("vppvpp")]
    [InlineData("ppppp")]
    public void ViewModel_StyleThenArrange_KeepsPresetPhotoTrajectories_SameAsArrangeThenStyle(string pattern)
    {
        var video = Mask(pattern);
        using var styleFirst = Vm(video);
        Assert.True(styleFirst.ApplyStylePreset(PhotoStoryStylePreset.CorporateTrust));
        var preset = styleFirst.Project.Cards.Select(static c => c.MotionKey).ToArray();
        Assert.True(styleFirst.AutoArrangeRhythm());
        Assert.Equal(PhotoStoryStylePreset.CorporateTrust, styleFirst.ActiveStylePreset);
        Assert.False(styleFirst.Project.TransitionSfx);
        var arranged = styleFirst.Project.Cards;
        for (var i = 0; i < video.Length; i++)
            if (!video[i]) Assert.Equal(preset[i], arranged[i].MotionKey);   // 45 · 46차: 리듬이 🏢 궤적을 덮어쓰지 않는다(영상 카드가 섞여도)
        AssertCorporatePlan(video, new PhotoStoryRhythmPlan(arranged.Select(static c => c.MotionKey).ToArray(), arranged.Select(static c => c.DurationSec).ToArray(), [], false, true));

        using var arrangeFirst = Vm(video);
        Assert.True(arrangeFirst.AutoArrangeRhythm());
        Assert.True(arrangeFirst.ApplyStylePreset(PhotoStoryStylePreset.CorporateTrust));
        for (var i = 0; i < video.Length; i++)
            if (!video[i]) Assert.Equal(arranged[i].MotionKey, arrangeFirst.Project.Cards[i].MotionKey);   // 두 순서의 사진 궤적이 같다
    }

    [Fact]
    public void VideoCardMask_ByExtension_NullThrows()
    {
        var cards = new List<PhotoStoryCard>
        {
            new() { ImagePath = "C:/p64/a.jpg" }, new() { ImagePath = "C:/p64/b.mp4" }, new() { ImagePath = "C:/p64/c.MP4" },
            new() { ImagePath = "C:/p64/d.png" }, new() { ImagePath = "" },
        };
        Assert.Equal(new[] { false, true, true, false, false }, PhotoStoryComposer.VideoCardMask(cards));
        Assert.Empty(PhotoStoryComposer.VideoCardMask(new List<PhotoStoryCard>()));
        Assert.Throws<ArgumentNullException>(() => PhotoStoryComposer.VideoCardMask(null!));
    }

    private static PhotoStoryViewModel Vm(bool[] video)
    {
        var vm = new PhotoStoryViewModel(new PhotoStoryService(() => null, (_, _, _) => Task.FromResult(false), null));
        Assert.Equal(video.Length, vm.AddPhotos(Cards(video).Select(static c => c.ImagePath).ToArray()));
        return vm;
    }
}
