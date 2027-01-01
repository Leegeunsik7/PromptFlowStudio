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
/// 🎬 67차 — CF 프리셋의 비-휩팬 자리 영상 카드 키 정리: 🎬 다이내믹 CF형 프리셋(<see cref="PhotoStoryStylePresets.Apply"/>)이 리듬 계획의 휩 팬 자리가 아닌
/// 🎬 영상 카드에 남은 휩 팬 키를 그 자리의 계획 키(CF 리듬 배치가 그 자리에 적는 값)로 바꾼다. 66차까지는 그 키가 남아 계획에 없는 전환
/// (합본 진입 경계 0.3초 전환 + 효과음 자리 · 예상 길이 차감 · 경계 디졸브 제외)이 걸렸다. 이제 CF 프리셋 뒤 전환 자리 = 리듬 계획의 휩 팬 자리.
/// 대조는 테스트 안 66차 규칙 오라클(사진 컷 = 계획 키 · 휩 팬 자리 영상 카드 = 휩 팬 · 그 밖 영상 카드 무변경).
/// 휩 팬이 아닌 영상 카드 키 · 길이 · 사진만 있는 세트 · 다른 프리셋은 66차와 같다.
/// </summary>
[Trait("Category", "FastUnit")]
public sealed class PhotoStorySixtySeventhPassTests
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private static readonly string Orbit = CinematicMotionPresets.Orbit.Key;
    private static readonly string Parallax = CinematicMotionPresets.Parallax.Key;
    private static readonly string Whip = CinematicMotionPresets.WhipPan.Key;
    private static readonly string[] KeyPool = [Orbit, Parallax, Whip, MotionFilterCompiler.ZoomInKey, MotionFilterCompiler.ZoomOutKey, CinematicMotionPresets.Overshoot.Key];
    private readonly ITestOutputHelper _out;

    public PhotoStorySixtySeventhPassTests(ITestOutputHelper output) => _out = output;

    private static bool[] Mask(string pattern) => pattern.Select(static ch => ch == 'v').ToArray();

    private static string PathOf(bool video, int i) => "C:/p67/" + (video ? "v" : "p") + i.ToString(Inv) + (video ? ".mp4" : ".jpg");

    private static PhotoStoryProject Project(bool[] video, Func<int, string>? key = null, Func<int, double>? sec = null)
    {
        var project = new PhotoStoryProject();
        for (var i = 0; i < video.Length; i++)
        {
            var card = new PhotoStoryCard { ImagePath = PathOf(video[i], i) };
            if (key is not null) card.MotionKey = key(i);
            if (sec is not null) card.DurationSec = sec(i);
            project.Cards.Add(card);
        }
        return project;
    }

    private static bool IsWhip(string? key) => string.Equals(key, Whip, StringComparison.OrdinalIgnoreCase);

    /// <summary>66차 규칙 오라클 — 사진 컷 = 리듬 계획 키 · 휩 팬 자리 영상 카드 = 휩 팬(이미 휩 팬이면 그대로) · 그 밖 영상 카드 무변경.</summary>
    private static string[] LegacyKeys(bool[] video, string[] before)
    {
        var plan = PhotoStoryComposer.ArrangeRhythm(video.Length);
        var keys = (string[])before.Clone();
        for (var i = 0; i < keys.Length; i++)
        {
            if (!video[i]) keys[i] = plan.MotionKeys[i];
            else if (IsWhip(plan.MotionKeys[i]) && !IsWhip(keys[i])) keys[i] = Whip;
        }
        return keys;
    }

    private static int[] WhipSlots(string[] keys) => Enumerable.Range(1, Math.Max(0, keys.Length - 1)).Where(i => IsWhip(keys[i])).ToArray();

    [Theory]
    [InlineData("pvppppp", 1)]
    [InlineData("ppvpvpp", 2)]
    [InlineData("pppvpppppvp", 3)]
    [InlineData("pppvpppppvp", 9)]
    [InlineData("vvvvvvvvvv", 3)]
    [InlineData("vvvvvvvvvv", 9)]
    [InlineData("pppppv", 5)]
    public void CfPreset_StaleWhipOnNonSlotVideo_Cleared_BoundariesEqualRhythmPlan(string pattern, int staleAt)
    {
        var video = Mask(pattern);
        var project = Project(video, i => i == staleAt ? Whip : Orbit, _ => 3.0);
        var cards = project.Cards;
        var plan = PhotoStoryComposer.ArrangeRhythm(video.Length);
        // 전제(변이 자체 확인) — 그 자리는 영상 카드이고 리듬 계획의 휩 팬 자리가 아니며, 적용 전에는 휩 팬이라 전환이 걸려 있다
        Assert.True(video[staleAt]);
        Assert.DoesNotContain(staleAt, plan.WhipCutIndices);
        Assert.False(IsWhip(plan.MotionKeys[staleAt]));
        Assert.True(IsWhip(cards[staleAt].MotionKey));
        Assert.Equal(new[] { staleAt }, PhotoStoryComposer.WhipCutIndices(cards));
        Assert.False(WanCutSlotGuard.EdgeDissolveSides(cards, staleAt).Head);
        var before = cards.Select(static c => c.MotionKey).ToArray();
        var secBefore = cards.Select(static c => c.DurationSec).ToArray();
        var estimateBefore = PhotoStoryComposer.EstimateSeconds(cards, true);
        // 66차 오라클이면 그 영상 카드 자리에 계획에 없는 전환이 남는다
        var legacy = LegacyKeys(video, before);
        Assert.True(IsWhip(legacy[staleAt]));
        Assert.Contains(staleAt, WhipSlots(legacy));
        Assert.NotEqual(plan.WhipCutIndices, WhipSlots(legacy));

        var moved = PhotoStoryStylePresets.Apply(project, PhotoStoryStylePreset.DynamicCf);

        Assert.Equal(plan.MotionKeys[staleAt], cards[staleAt].MotionKey);
        Assert.Equal(plan.WhipCutIndices, PhotoStoryComposer.WhipCutIndices(cards));
        var cuts = PhotoStoryComposer.BuildStitchCuts(cards, cards.Select(static c => c.ImagePath).ToArray());
        for (var i = 0; i < cuts.Length; i++) Assert.Equal(plan.WhipCutIndices.Contains(i) ? Whip : null, cuts[i].MotionKey);
        // 앞 컷이 사진이면 그 경계는 다시 디졸브 대상(31차 규칙 — 휩 팬 전환 경계만 제외)
        Assert.Equal(!video[staleAt - 1] && 3.0 >= WanCutSlotGuard.MinEdgeDissolveCutSec, WanCutSlotGuard.EdgeDissolveSides(cards, staleAt).Head);
        Assert.Equal(secBefore, cards.Select(static c => c.DurationSec).ToArray());   // 프리셋은 길이를 바꾸지 않는다
        Assert.Equal(estimateBefore + (1 - plan.WhipCutIndices.Length) * MotionFilterCompiler.WhipPanTransitionSec, PhotoStoryComposer.EstimateSeconds(cards, true), 9);
        var after = cards.Select(static c => c.MotionKey).ToArray();
        for (var i = 0; i < video.Length; i++)
            Assert.Equal(i == staleAt ? plan.MotionKeys[i] : legacy[i], after[i]);
        Assert.Equal(Enumerable.Range(0, video.Length).Count(i => !string.Equals(before[i], after[i], StringComparison.OrdinalIgnoreCase)), moved);

        // '스타일' 과 'CF 리듬 배치' — 휩 팬 전환 자리가 같고, 사진 컷 · 정리한 영상 카드 · 휩 팬 자리 영상 카드의 키가 같다
        var rhythm = PhotoStoryComposer.ArrangeRhythm(video.Length, PhotoStoryStylePreset.DynamicCf, 0, PhotoStoryComposer.VideoCardMask(cards));
        Assert.Equal(rhythm.WhipCutIndices, PhotoStoryComposer.WhipCutIndices(cards));
        for (var i = 0; i < video.Length; i++)
            if (!video[i] || i == staleAt || IsWhip(rhythm.MotionKeys[i])) Assert.Equal(rhythm.MotionKeys[i], after[i]);
    }

    [Fact]
    public void CfPreset_SevenCards_SecondIsVideoWithStaleWhip_LegacyRuleHadTwoTransitions_NowOne()
    {
        var video = Mask("pvppppp");
        var project = Project(video, i => i == 1 ? Whip : Orbit);
        var legacy = LegacyKeys(video, project.Cards.Select(static c => c.MotionKey).ToArray());
        Assert.Equal(new[] { 1, 4 }, WhipSlots(legacy));   // 66차 규칙 — 계획은 1곳인데 전환 2곳
        PhotoStoryStylePresets.Apply(project, PhotoStoryStylePreset.DynamicCf);
        Assert.Equal(new[] { 4 }, PhotoStoryComposer.WhipCutIndices(project.Cards));
        Assert.True(project.TransitionSfx);
        Assert.Equal(PhotoStoryStylePreset.DynamicCf, PhotoStoryStylePresets.Detect(project));
    }

    [Fact]
    public void CfPreset_RandomMixes_EqualSixtySixthRuleExceptStaleWhipOnNonSlotVideo()
    {
        var rng = new Random(6767);
        int sets = 0, photoOnly = 0, same = 0, differSets = 0, clearedCards = 0, slotVideoWhip = 0, nonWhipVideoKept = 0, legacyExtraSets = 0;
        for (var s = 0; s < 3000; s++)
        {
            var n = rng.Next(1, PhotoStoryComposer.MaxPhotos + 1);
            var video = Enumerable.Range(0, n).Select(_ => rng.NextDouble() < 0.3).ToArray();
            var keys = Enumerable.Range(0, n).Select(_ => KeyPool[rng.Next(KeyPool.Length)]).ToArray();
            var secs = Enumerable.Range(0, n).Select(_ => Math.Round(1.5 + rng.NextDouble() * 3.0, 2)).ToArray();
            var project = Project(video, i => keys[i], i => secs[i]);
            var legacy = LegacyKeys(video, keys);
            var plan = PhotoStoryComposer.ArrangeRhythm(n);

            var moved = PhotoStoryStylePresets.Apply(project, PhotoStoryStylePreset.DynamicCf);

            var after = project.Cards.Select(static c => c.MotionKey).ToArray();
            var cleared = 0;
            for (var i = 0; i < n; i++)
            {
                if (video[i] && !IsWhip(plan.MotionKeys[i]) && IsWhip(keys[i]))
                {
                    Assert.Equal(plan.MotionKeys[i], after[i]);
                    Assert.False(IsWhip(after[i]));
                    cleared++;
                }
                else
                {
                    Assert.Equal(legacy[i], after[i]);
                    if (video[i] && IsWhip(plan.MotionKeys[i])) slotVideoWhip++;
                    else if (video[i]) { Assert.Equal(keys[i], after[i]); nonWhipVideoKept++; }
                }
            }
            Assert.Equal(secs, project.Cards.Select(static c => c.DurationSec).ToArray());
            // 전환 자리 = 리듬 계획의 휩 팬 자리(사진 · 영상 무관 · 남는 것도 빠지는 것도 없다)
            Assert.Equal(plan.WhipCutIndices, PhotoStoryComposer.WhipCutIndices(project.Cards));
            Assert.Equal(Enumerable.Range(0, n).Count(i => !string.Equals(keys[i], after[i], StringComparison.OrdinalIgnoreCase)), moved);
            if (!plan.WhipCutIndices.SequenceEqual(WhipSlots(legacy))) legacyExtraSets++;
            sets++;
            if (!video.Contains(true)) { photoOnly++; Assert.Equal(0, cleared); }
            else if (cleared == 0) same++;
            else { differSets++; clearedCards += cleared; }
        }
        _out.WriteLine("sets=" + sets.ToString(Inv) + " photoOnly=" + photoOnly.ToString(Inv) + " videoSameAsLegacy=" + same.ToString(Inv)
                       + " differSets=" + differSets.ToString(Inv) + " clearedCards=" + clearedCards.ToString(Inv)
                       + " slotVideoWhip=" + slotVideoWhip.ToString(Inv) + " nonWhipVideoKept=" + nonWhipVideoKept.ToString(Inv)
                       + " legacyExtraTransitionSets=" + legacyExtraSets.ToString(Inv));
        Assert.Equal(sets, photoOnly + same + differSets);
        Assert.True(photoOnly > 0);
        Assert.True(same > 0);
        Assert.True(differSets > 0);
        Assert.True(slotVideoWhip > 0);
        Assert.True(nonWhipVideoKept > 0);
        Assert.True(legacyExtraSets > 0);
        Assert.True(legacyExtraSets <= differSets);   // 첫 자리(0)의 휩 팬은 전환이 아니라 키만 정리된다
    }

    [Fact]
    public void CfPreset_StaleWhipAnyCase_Cleared_FirstCardToo_NonWhipVideoKeysKept()
    {
        var video = Mask("vpvvvvp");
        var keys = new[] { "WHIP_PAN", MotionFilterCompiler.ZoomInKey, "Whip_Pan", Orbit, Whip, MotionFilterCompiler.ZoomOutKey, Parallax };
        var project = Project(video, i => keys[i]);
        var plan = PhotoStoryComposer.ArrangeRhythm(video.Length);
        Assert.Equal(new[] { 4 }, plan.WhipCutIndices);
        Assert.Equal(new[] { 2, 4 }, PhotoStoryComposer.WhipCutIndices(project.Cards));
        var moved = PhotoStoryStylePresets.Apply(project, PhotoStoryStylePreset.DynamicCf);
        var after = project.Cards.Select(static c => c.MotionKey).ToArray();
        Assert.Equal(plan.MotionKeys[0], after[0]);   // 첫 자리 — 전환은 아니지만 키는 정리
        Assert.Equal(plan.MotionKeys[2], after[2]);
        Assert.False(IsWhip(after[0]));
        Assert.False(IsWhip(after[2]));
        Assert.Equal(Orbit, after[3]);                               // 휩 팬이 아닌 영상 카드 키 = 그대로
        Assert.Equal(Whip, after[4]);                                // 휩 팬 자리 = 그대로
        Assert.Equal(MotionFilterCompiler.ZoomOutKey, after[5]);
        Assert.Equal(plan.MotionKeys[1], after[1]);
        Assert.Equal(plan.MotionKeys[6], after[6]);
        Assert.Equal(Enumerable.Range(0, video.Length).Count(i => !string.Equals(keys[i], after[i], StringComparison.OrdinalIgnoreCase)), moved);
        Assert.Equal(new[] { 4 }, PhotoStoryComposer.WhipCutIndices(project.Cards));
    }

    [Theory]
    [InlineData("pvppppp")]
    [InlineData("pppvpppppvp")]
    [InlineData("vvvvvvvvvv")]
    public void CfPreset_AppliedTwice_SecondChangesNothing(string pattern)
    {
        var video = Mask(pattern);
        var project = Project(video, i => video[i] ? Whip : Orbit);
        Assert.True(PhotoStoryStylePresets.Apply(project, PhotoStoryStylePreset.DynamicCf) > 0);
        var once = project.Cards.Select(static c => c.MotionKey).ToArray();
        Assert.Equal(0, PhotoStoryStylePresets.Apply(project, PhotoStoryStylePreset.DynamicCf));
        Assert.Equal(once, project.Cards.Select(static c => c.MotionKey).ToArray());
    }

    [Theory]
    [InlineData(PhotoStoryStylePreset.MinimalOriginal)]
    [InlineData(PhotoStoryStylePreset.Custom)]
    public void MinimalAndCustomPresets_KeepWhipOnVideoCards(PhotoStoryStylePreset preset)
    {
        foreach (var pattern in new[] { "pvppppp", "pppvpppppvp", "vvvvvvvvvv" })
        {
            var video = Mask(pattern);
            var project = Project(video, i => video[i] ? Whip : Orbit);
            var before = project.Cards.Select(static c => c.MotionKey).ToArray();
            Assert.Equal(0, PhotoStoryStylePresets.Apply(project, preset));
            Assert.Equal(before, project.Cards.Select(static c => c.MotionKey).ToArray());
        }
    }

    [Fact]
    public void CorporatePreset_StaleWhipOnVideo_StillSixtyFifthRule()
    {
        var video = Mask("pvppppp");
        var project = Project(video, i => i == 1 ? Whip : Orbit);
        PhotoStoryStylePresets.Apply(project, PhotoStoryStylePreset.CorporateTrust);
        Assert.Equal(Parallax, project.Cards[1].MotionKey);   // 65차 — 홀수 자리 영상 카드 = 패럴랙스
        Assert.Empty(PhotoStoryComposer.WhipCutIndices(project.Cards));
    }

    [Fact]
    public void CfPreset_PhotoOnlySets_SameAsSixtySixthRule_AllCounts()
    {
        var sets = 0;
        for (var n = 1; n <= PhotoStoryComposer.MaxPhotos; n++)
            foreach (var seedKey in KeyPool)
            {
                var video = new bool[n];
                var project = Project(video, _ => seedKey);
                var legacy = LegacyKeys(video, project.Cards.Select(static c => c.MotionKey).ToArray());
                PhotoStoryStylePresets.Apply(project, PhotoStoryStylePreset.DynamicCf);
                Assert.Equal(legacy, project.Cards.Select(static c => c.MotionKey).ToArray());
                sets++;
            }
        _out.WriteLine("photo-only sets=" + sets.ToString(Inv));
        Assert.Equal(PhotoStoryComposer.MaxPhotos * KeyPool.Length, sets);
    }

    [Theory]
    [InlineData("pvppppp", 1)]
    [InlineData("ppvpvpp", 2)]
    [InlineData("pppvpppppvp", 9)]
    public void StaleWhip_CfPreset_And_CfRhythm_GiveSameWhipBoundaries(string pattern, int staleAt)
    {
        var video = Mask(pattern);
        var viaPreset = Project(video, i => i == staleAt ? Whip : Orbit);
        var viaRhythm = Project(video, i => i == staleAt ? Whip : Orbit);
        PhotoStoryStylePresets.Apply(viaPreset, PhotoStoryStylePreset.DynamicCf);
        var rhythm = PhotoStoryComposer.ArrangeRhythm(video.Length, PhotoStoryStylePreset.DynamicCf, 0, PhotoStoryComposer.VideoCardMask(viaRhythm.Cards));
        PhotoStoryComposer.ApplyRhythm(viaRhythm.Cards, rhythm);
        Assert.Equal(PhotoStoryComposer.WhipCutIndices(viaRhythm.Cards), PhotoStoryComposer.WhipCutIndices(viaPreset.Cards));
        Assert.Equal(viaRhythm.Cards[staleAt].MotionKey, viaPreset.Cards[staleAt].MotionKey);
        // 이어서 리듬 배치를 해도 전환 자리가 그대로(두 순서의 경계가 같다)
        PhotoStoryComposer.ApplyRhythm(viaPreset.Cards, rhythm);
        Assert.Equal(viaRhythm.Cards.Select(static c => c.MotionKey).ToArray(), viaPreset.Cards.Select(static c => c.MotionKey).ToArray());
    }

    [Theory]
    [InlineData("pvppppp", 1)]
    [InlineData("pppvpppppvp", 9)]
    public void ViewModel_CfPreset_StaleVideoWhipCleared_EstimateFollows_UndoRestores(string pattern, int staleAt)
    {
        var video = Mask(pattern);
        var plan = PhotoStoryComposer.ArrangeRhythm(video.Length);
        using var vm = new PhotoStoryViewModel(new PhotoStoryService(() => null, (_, _, _) => Task.FromResult(false), null));
        Assert.Equal(video.Length, vm.AddPhotos(Enumerable.Range(0, video.Length).Select(i => PathOf(video[i], i)).ToArray()));
        var estimate = vm.EstimatedSeconds;
        vm.SetMotion(staleAt, Whip);
        Assert.True(IsWhip(vm.Project.Cards[staleAt].MotionKey));
        Assert.Equal(1, vm.WhipTransitionCount);
        Assert.Equal(estimate - MotionFilterCompiler.WhipPanTransitionSec, vm.EstimatedSeconds, 9);

        Assert.True(vm.ApplyStylePreset(PhotoStoryStylePreset.DynamicCf));
        Assert.Equal(PhotoStoryStylePreset.DynamicCf, vm.ActiveStylePreset);
        Assert.False(IsWhip(vm.Project.Cards[staleAt].MotionKey));
        Assert.Equal(plan.WhipCutIndices, PhotoStoryComposer.WhipCutIndices(vm.Project.Cards));
        Assert.Equal(plan.WhipCutIndices.Length, vm.WhipTransitionCount);
        Assert.Equal(estimate - plan.WhipCutIndices.Length * MotionFilterCompiler.WhipPanTransitionSec, vm.EstimatedSeconds, 9);

        // 이어서 리듬 배치를 해도 전환 자리 수가 같다
        Assert.True(vm.AutoArrangeRhythm());
        Assert.Equal(plan.WhipCutIndices.Length, vm.WhipTransitionCount);
        Assert.True(vm.Undo());
        Assert.Equal(plan.WhipCutIndices.Length, vm.WhipTransitionCount);
        Assert.True(vm.Undo());
        Assert.True(IsWhip(vm.Project.Cards[staleAt].MotionKey));   // 실행 취소 = 남아 있던 휩 팬 복원
        Assert.Equal(new[] { staleAt }, PhotoStoryComposer.WhipCutIndices(vm.Project.Cards));
    }
}
