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
/// 🎬 66차 — 혼합 미디어(🎬 + 사진) 컷 경계 일관성: 🎬 다이내믹 CF형 프리셋(<see cref="PhotoStoryStylePresets.Apply"/>)이 리듬 계획의 휩 팬 자리에 놓인
/// 🎬 영상 카드에 휩 팬 키를 적는다(CF 리듬 배치가 그 자리에 적는 값). 65차까지는 프리셋이 영상 카드를 건너뛰어, 휩 팬 자리에 영상 카드가 오면
/// 그 전환 포인트(합본 진입 경계 0.3초 전환 + 효과음 자리 · 예상 길이 차감 · 경계 디졸브 제외)가 빠졌다.
/// 대조는 테스트 안 65차 규칙 오라클(사진 컷 = 리듬 계획 키 · 영상 카드 무변경). 휩 팬 자리가 아닌 영상 카드 · 사진만 있는 세트 · 다른 프리셋은 65차와 같다.
/// </summary>
[Trait("Category", "FastUnit")]
public sealed class PhotoStorySixtySixthPassTests
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private static readonly string Orbit = CinematicMotionPresets.Orbit.Key;
    private static readonly string Parallax = CinematicMotionPresets.Parallax.Key;
    private static readonly string Whip = CinematicMotionPresets.WhipPan.Key;
    private static readonly string[] KeyPool = [Orbit, Parallax, Whip, MotionFilterCompiler.ZoomInKey, MotionFilterCompiler.ZoomOutKey, CinematicMotionPresets.Overshoot.Key];
    private readonly ITestOutputHelper _out;

    public PhotoStorySixtySixthPassTests(ITestOutputHelper output) => _out = output;

    private static bool[] Mask(string pattern) => pattern.Select(static ch => ch == 'v').ToArray();

    private static string PathOf(bool video, int i) => "C:/p66/" + (video ? "v" : "p") + i.ToString(Inv) + (video ? ".mp4" : ".jpg");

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

    /// <summary>65차 규칙 오라클 — 사진 컷 = 리듬 계획(카드 수만으로 정해짐) 키, 영상 카드는 무변경.</summary>
    private static string[] LegacyKeys(bool[] video, string[] before)
    {
        var plan = PhotoStoryComposer.ArrangeRhythm(video.Length);
        var keys = (string[])before.Clone();
        for (var i = 0; i < keys.Length; i++)
            if (!video[i]) keys[i] = plan.MotionKeys[i];
        return keys;
    }

    private static bool IsWhip(string? key) => string.Equals(key, Whip, StringComparison.OrdinalIgnoreCase);

    private static int[] WhipSlots(string[] keys) => Enumerable.Range(1, Math.Max(0, keys.Length - 1)).Where(i => IsWhip(keys[i])).ToArray();

    [Theory]
    [InlineData("ppppvpp", 4)]
    [InlineData("ppppvpppvpp", 4)]
    [InlineData("ppppvpppvpp", 8)]
    [InlineData("pvppvvppp", 4)]
    [InlineData("vvvvvvvvvv", 4)]
    [InlineData("vvvvvvvvvv", 8)]
    public void CfPreset_VideoCardAtWhipSlot_GetsWhipTransition_BoundaryMatchesCfRhythm(string pattern, int videoWhipAt)
    {
        var video = Mask(pattern);
        var project = Project(video);
        var cards = project.Cards;
        var plan = PhotoStoryComposer.ArrangeRhythm(video.Length);
        // 전제(변이 자체 확인) — 그 자리는 영상 카드이고 리듬 계획의 휩 팬 자리이며, 적용 전에는 휩 팬이 아니다
        Assert.True(video[videoWhipAt]);
        Assert.Contains(videoWhipAt, plan.WhipCutIndices);
        Assert.True(IsWhip(plan.MotionKeys[videoWhipAt]));
        Assert.False(IsWhip(cards[videoWhipAt].MotionKey));
        Assert.Empty(PhotoStoryComposer.WhipCutIndices(cards));
        var before = cards.Select(static c => c.MotionKey).ToArray();
        var secBefore = cards.Select(static c => c.DurationSec).ToArray();
        var estimateBefore = PhotoStoryComposer.EstimateSeconds(cards, true);
        // 65차 오라클이면 그 영상 카드 자리의 전환이 빠진다
        var legacy = LegacyKeys(video, before);
        Assert.False(IsWhip(legacy[videoWhipAt]));
        Assert.DoesNotContain(videoWhipAt, WhipSlots(legacy));

        var moved = PhotoStoryStylePresets.Apply(project, PhotoStoryStylePreset.DynamicCf);

        Assert.Equal(Whip, cards[videoWhipAt].MotionKey);
        Assert.Equal(plan.WhipCutIndices, PhotoStoryComposer.WhipCutIndices(cards));
        var cuts = PhotoStoryComposer.BuildStitchCuts(cards, cards.Select(static c => c.ImagePath).ToArray());
        for (var i = 0; i < cuts.Length; i++) Assert.Equal(plan.WhipCutIndices.Contains(i) ? Whip : null, cuts[i].MotionKey);
        Assert.False(WanCutSlotGuard.EdgeDissolveSides(cards, videoWhipAt).Head);   // 휩 팬 전환 경계 = 디졸브 제외(31차 규칙)
        Assert.Equal(secBefore, cards.Select(static c => c.DurationSec).ToArray());   // 프리셋은 길이를 바꾸지 않는다
        Assert.Equal(estimateBefore - plan.WhipCutIndices.Length * MotionFilterCompiler.WhipPanTransitionSec, PhotoStoryComposer.EstimateSeconds(cards, true), 9);
        var after = cards.Select(static c => c.MotionKey).ToArray();
        for (var i = 0; i < video.Length; i++)
            Assert.Equal(video[i] && plan.WhipCutIndices.Contains(i) ? Whip : legacy[i], after[i]);
        Assert.Equal(Enumerable.Range(0, video.Length).Count(i => !string.Equals(before[i], after[i], StringComparison.OrdinalIgnoreCase)), moved);

        // '스타일' 과 'CF 리듬 배치' — 휩 팬 전환 자리가 같고 사진 컷 키가 같다
        var rhythm = PhotoStoryComposer.ArrangeRhythm(video.Length, PhotoStoryStylePreset.DynamicCf, 0, PhotoStoryComposer.VideoCardMask(cards));
        Assert.Equal(rhythm.WhipCutIndices, PhotoStoryComposer.WhipCutIndices(cards));
        for (var i = 0; i < video.Length; i++)
            if (!video[i] || IsWhip(rhythm.MotionKeys[i])) Assert.Equal(rhythm.MotionKeys[i], after[i]);
    }

    [Fact]
    public void CfPreset_SevenCards_FifthIsVideo_LegacyRuleHadNoTransition_NowOne()
    {
        var video = Mask("ppppvpp");
        var project = Project(video);
        var legacy = LegacyKeys(video, project.Cards.Select(static c => c.MotionKey).ToArray());
        Assert.Empty(WhipSlots(legacy));   // 65차 규칙 — CF 프리셋인데 전환 0곳
        PhotoStoryStylePresets.Apply(project, PhotoStoryStylePreset.DynamicCf);
        Assert.Equal(new[] { 4 }, PhotoStoryComposer.WhipCutIndices(project.Cards));
        Assert.True(project.TransitionSfx);
        Assert.Equal(PhotoStoryStylePreset.DynamicCf, PhotoStoryStylePresets.Detect(project));
    }

    [Fact]
    public void CfPreset_RandomMixes_EqualSixtyFifthRuleExceptVideoAtWhipSlot()
    {
        var rng = new Random(6666);
        int sets = 0, photoOnly = 0, same = 0, differSets = 0, addedWhipCards = 0, alreadyWhip = 0, staleWhipKept = 0;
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
            var added = 0;
            for (var i = 0; i < n; i++)
            {
                if (video[i] && IsWhip(plan.MotionKeys[i]))
                {
                    Assert.Equal(Whip, after[i]);
                    if (IsWhip(keys[i])) alreadyWhip++; else added++;
                }
                else if (video[i] && IsWhip(keys[i]))
                {
                    // 🎬 67차 — 휩 팬 자리 밖 영상 카드에 남은 휩 팬은 자리별 계획 키로 정리된다(66차까지는 유지)
                    Assert.Equal(plan.MotionKeys[i], after[i]);
                    staleWhipKept++;
                }
                else
                {
                    Assert.Equal(legacy[i], after[i]);
                }
            }
            Assert.Equal(secs, project.Cards.Select(static c => c.DurationSec).ToArray());
            // 계획의 휩 팬 자리는 모두 전환이 된다(사진 · 영상 무관) — 그 밖의 전환은 휩 팬 자리가 아닌 영상 카드에 남아 있던 키뿐
            Assert.All(plan.WhipCutIndices, i => Assert.Contains(i, PhotoStoryComposer.WhipCutIndices(project.Cards)));
            Assert.All(PhotoStoryComposer.WhipCutIndices(project.Cards), i => Assert.True(plan.WhipCutIndices.Contains(i) || (video[i] && IsWhip(keys[i]))));
            Assert.Equal(Enumerable.Range(0, n).Count(i => !string.Equals(keys[i], after[i], StringComparison.OrdinalIgnoreCase)), moved);
            sets++;
            if (!video.Contains(true)) { photoOnly++; Assert.Equal(0, added); }
            else if (added == 0) same++;
            else { differSets++; addedWhipCards += added; }
        }
        _out.WriteLine("sets=" + sets.ToString(Inv) + " photoOnly=" + photoOnly.ToString(Inv) + " videoSameAsLegacy=" + same.ToString(Inv)
                       + " differSets=" + differSets.ToString(Inv) + " addedWhipCards=" + addedWhipCards.ToString(Inv)
                       + " alreadyWhip=" + alreadyWhip.ToString(Inv) + " staleWhipKept=" + staleWhipKept.ToString(Inv));
        Assert.Equal(sets, photoOnly + same + differSets);
        Assert.True(photoOnly > 0);
        Assert.True(same > 0);
        Assert.True(differSets > 0);
        Assert.True(alreadyWhip > 0);
        Assert.True(staleWhipKept > 0);
    }

    [Fact]
    public void CfPreset_WhipSlotVideoAlreadyWhipAnyCase_NotRewritten_NonSlotVideoKeysKept()
    {
        var video = Mask("vpvvvvp");
        var keys = new[] { "WHIP_PAN", MotionFilterCompiler.ZoomInKey, Whip, Orbit, "Whip_Pan", MotionFilterCompiler.ZoomOutKey, Parallax };
        var project = Project(video, i => keys[i]);
        var plan = PhotoStoryComposer.ArrangeRhythm(video.Length);
        Assert.Equal(new[] { 4 }, plan.WhipCutIndices);
        var moved = PhotoStoryStylePresets.Apply(project, PhotoStoryStylePreset.DynamicCf);
        var after = project.Cards.Select(static c => c.MotionKey).ToArray();
        // 영상 카드 5장 — 휩 팬 자리(4)는 이미 휩 팬(대소문자 무시)이라 그대로 · 휩 팬이 아닌 키도 그대로
        // 🎬 67차 — 휩 팬 자리 밖(0 · 2)에 남아 있던 휩 팬은 자리별 계획 키로 정리(66차까지는 유지 · 전환 자리 { 2, 4 })
        Assert.Equal(plan.MotionKeys[0], after[0]);
        Assert.Equal(plan.MotionKeys[2], after[2]);
        Assert.Equal(Orbit, after[3]);
        Assert.Equal("Whip_Pan", after[4]);
        Assert.Equal(MotionFilterCompiler.ZoomOutKey, after[5]);
        Assert.Equal(plan.MotionKeys[1], after[1]);
        Assert.Equal(plan.MotionKeys[6], after[6]);
        Assert.Equal(Enumerable.Range(0, video.Length).Count(i => !string.Equals(keys[i], after[i], StringComparison.OrdinalIgnoreCase)), moved);
        Assert.Equal(new[] { 4 }, PhotoStoryComposer.WhipCutIndices(project.Cards));
    }

    [Theory]
    [InlineData(PhotoStoryStylePreset.CorporateTrust)]
    [InlineData(PhotoStoryStylePreset.MinimalOriginal)]
    [InlineData(PhotoStoryStylePreset.Custom)]
    public void OtherPresets_DoNotWriteWhipOntoVideoCards(PhotoStoryStylePreset preset)
    {
        foreach (var pattern in new[] { "ppppvpp", "ppppvpppvpp", "vvvvvvvvvv" })
        {
            var video = Mask(pattern);
            var project = Project(video, i => video[i] ? MotionFilterCompiler.ZoomInKey : Orbit);
            PhotoStoryStylePresets.Apply(project, preset);
            for (var i = 0; i < video.Length; i++)
                if (video[i]) Assert.Equal(MotionFilterCompiler.ZoomInKey, project.Cards[i].MotionKey);
        }
    }

    [Fact]
    public void CfPreset_PhotoOnlySets_SameAsSixtyFifthRule_AllCounts()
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
    }

    [Theory]
    [InlineData("ppppvpp")]
    [InlineData("ppppvpppvpp")]
    [InlineData("pvppvvppp")]
    public void CfRhythm_ThenCorporate_ThenCfPreset_RestoresSameWhipBoundaries(string pattern)
    {
        var video = Mask(pattern);
        var project = Project(video);
        var rhythm = PhotoStoryComposer.ArrangeRhythm(video.Length, PhotoStoryStylePreset.DynamicCf, 0, PhotoStoryComposer.VideoCardMask(project.Cards));
        PhotoStoryComposer.ApplyRhythm(project.Cards, rhythm);
        var arranged = PhotoStoryComposer.WhipCutIndices(project.Cards);
        Assert.NotEmpty(arranged);
        Assert.Contains(arranged, i => video[i]);
        var estimate = PhotoStoryComposer.EstimateSeconds(project.Cards, true);

        PhotoStoryStylePresets.Apply(project, PhotoStoryStylePreset.CorporateTrust);
        Assert.Empty(PhotoStoryComposer.WhipCutIndices(project.Cards));   // 65차
        PhotoStoryStylePresets.Apply(project, PhotoStoryStylePreset.DynamicCf);

        Assert.Equal(arranged, PhotoStoryComposer.WhipCutIndices(project.Cards));
        Assert.Equal(estimate, PhotoStoryComposer.EstimateSeconds(project.Cards, true), 9);
    }

    [Theory]
    [InlineData("ppppvpp")]
    [InlineData("ppppvpppvpp")]
    public void ViewModel_CfPreset_VideoWhipSlotCounted_ThenRhythmKeepsBoundaries_UndoRestores(string pattern)
    {
        var video = Mask(pattern);
        var plan = PhotoStoryComposer.ArrangeRhythm(video.Length);
        using var vm = new PhotoStoryViewModel(new PhotoStoryService(() => null, (_, _, _) => Task.FromResult(false), null));
        Assert.Equal(video.Length, vm.AddPhotos(Enumerable.Range(0, video.Length).Select(i => PathOf(video[i], i)).ToArray()));
        Assert.Equal(0, vm.WhipTransitionCount);
        var estimate = vm.EstimatedSeconds;

        Assert.True(vm.ApplyStylePreset(PhotoStoryStylePreset.DynamicCf));
        Assert.Equal(PhotoStoryStylePreset.DynamicCf, vm.ActiveStylePreset);
        Assert.Equal(plan.WhipCutIndices.Length, vm.WhipTransitionCount);
        Assert.True(IsWhip(vm.Project.Cards[4].MotionKey));   // 5번째 = 영상 카드 자리의 휩 팬
        Assert.Equal(estimate - plan.WhipCutIndices.Length * MotionFilterCompiler.WhipPanTransitionSec, vm.EstimatedSeconds, 9);

        // 이어서 리듬 배치를 해도 전환 자리 수가 같다(두 순서의 경계가 같다)
        Assert.True(vm.AutoArrangeRhythm());
        Assert.Equal(plan.WhipCutIndices.Length, vm.WhipTransitionCount);
        Assert.True(vm.Undo());
        Assert.Equal(plan.WhipCutIndices.Length, vm.WhipTransitionCount);
        Assert.True(vm.Undo());
        Assert.Equal(0, vm.WhipTransitionCount);
        Assert.False(IsWhip(vm.Project.Cards[4].MotionKey));
    }
}
