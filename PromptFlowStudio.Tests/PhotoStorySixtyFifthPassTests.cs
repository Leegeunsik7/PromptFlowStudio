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
/// 🏢 65차 — 혼합 미디어(🎬 + 사진) 컷 경계 일관성: 🏢 기업 신뢰형 프리셋(<see cref="PhotoStoryStylePresets.Apply"/>)이 🎬 영상 카드에 남은 휩 팬 키를
/// 자리별 키(짝수 자리 오빗 · 홀수 자리 패럴랙스 = 🏢 리듬 배치가 영상 카드 자리에 적는 값)로 바꾼다. 64차까지는 CF 리듬 배치가 영상 카드에 적은 휩 팬이
/// 🏢 전환 뒤에도 남아, 휩 팬 없는 톤인데 그 영상 컷 진입 경계에만 0.3초 전환(+ 효과음 자리 · 예상 길이 차감 · 경계 디졸브 제외)이 걸렸다.
/// 대조는 테스트 안 64차 규칙 오라클(사진 컷끼리 교차 · 영상 카드 무변경). 사진만 있는 세트 · 휩 팬이 아닌 영상 카드 · 다른 프리셋은 64차와 같다.
/// </summary>
[Trait("Category", "FastUnit")]
public sealed class PhotoStorySixtyFifthPassTests
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private static readonly string Orbit = CinematicMotionPresets.Orbit.Key;
    private static readonly string Parallax = CinematicMotionPresets.Parallax.Key;
    private static readonly string Whip = CinematicMotionPresets.WhipPan.Key;
    private static readonly string[] KeyPool = [Orbit, Parallax, Whip, MotionFilterCompiler.ZoomInKey, MotionFilterCompiler.ZoomOutKey, CinematicMotionPresets.Overshoot.Key];
    private readonly ITestOutputHelper _out;

    public PhotoStorySixtyFifthPassTests(ITestOutputHelper output) => _out = output;

    private static bool[] Mask(string pattern) => pattern.Select(static ch => ch == 'v').ToArray();

    private static string PathOf(bool video, int i) => "C:/p65/" + (video ? "v" : "p") + i.ToString(Inv) + (video ? ".mp4" : ".jpg");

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

    /// <summary>64차 규칙 오라클 — 사진 컷끼리 오빗 · 패럴랙스 교차, 영상 카드는 무변경.</summary>
    private static string[] LegacyKeys(bool[] video, string[] before)
    {
        var keys = (string[])before.Clone();
        var k = 0;
        for (var i = 0; i < keys.Length; i++)
            if (!video[i]) keys[i] = k++ % 2 == 0 ? Orbit : Parallax;
        return keys;
    }

    private static bool IsWhip(string? key) => string.Equals(key, Whip, StringComparison.OrdinalIgnoreCase);

    /// <summary>CF(사용자 지정 톤) 리듬 배치를 카드에 적는다 — 4번째 자리마다 휩 팬(영상 카드 자리 포함).</summary>
    private static PhotoStoryProject CfArranged(bool[] video)
    {
        var project = Project(video);
        var plan = PhotoStoryComposer.ArrangeRhythm(video.Length, PhotoStoryStylePreset.DynamicCf, 0, PhotoStoryComposer.VideoCardMask(project.Cards));
        PhotoStoryComposer.ApplyRhythm(project.Cards, plan);
        return project;
    }

    [Theory]
    [InlineData("ppppvpp", 4)]
    [InlineData("ppppvpppvpp", 4)]
    [InlineData("ppppvpppvpp", 8)]
    [InlineData("pvppvvppp", 4)]
    [InlineData("vvvvvvvvvv", 4)]
    public void CfRhythmThenCorporate_VideoCardWhipCleared_BoundaryMatchesCorporateRhythm(string pattern, int videoWhipAt)
    {
        var video = Mask(pattern);
        var project = CfArranged(video);
        var cards = project.Cards;
        // 전제(변이 자체 확인) — CF 리듬이 그 영상 카드에 휩 팬을 적었고, 그 경계가 합본 전환 · 예상 길이 차감 · 디졸브 제외로 잡힌다
        Assert.True(video[videoWhipAt]);
        Assert.True(IsWhip(cards[videoWhipAt].MotionKey));
        var whipsBefore = PhotoStoryComposer.WhipCutIndices(cards);
        Assert.Contains(videoWhipAt, whipsBefore);
        Assert.Equal(Whip, PhotoStoryComposer.BuildStitchCuts(cards, cards.Select(static c => c.ImagePath).ToArray())[videoWhipAt].MotionKey);
        Assert.False(WanCutSlotGuard.EdgeDissolveSides(cards, videoWhipAt).Head);
        var before = cards.Select(static c => c.MotionKey).ToArray();
        var secBefore = cards.Select(static c => c.DurationSec).ToArray();
        var estimateBefore = PhotoStoryComposer.EstimateSeconds(cards, true);
        // 64차 오라클이면 그 영상 카드의 휩 팬이 남는다
        Assert.True(IsWhip(LegacyKeys(video, before)[videoWhipAt]));

        var moved = PhotoStoryStylePresets.Apply(project, PhotoStoryStylePreset.CorporateTrust);

        Assert.Empty(PhotoStoryComposer.WhipCutIndices(cards));
        Assert.All(PhotoStoryComposer.BuildStitchCuts(cards, cards.Select(static c => c.ImagePath).ToArray()), static c => Assert.Null(c.MotionKey));
        Assert.Equal(videoWhipAt % 2 == 0 ? Orbit : Parallax, cards[videoWhipAt].MotionKey);
        Assert.Equal(secBefore, cards.Select(static c => c.DurationSec).ToArray());   // 프리셋은 길이를 바꾸지 않는다
        Assert.Equal(estimateBefore + whipsBefore.Length * MotionFilterCompiler.WhipPanTransitionSec, PhotoStoryComposer.EstimateSeconds(cards, true), 9);
        // 사진 ↔ 영상 경계 디졸브 머리 = 앞 컷이 사진일 때(31차 규칙) — 휩 팬 전환이 없어졌으므로 디졸브 대상으로 돌아온다
        Assert.Equal(!video[videoWhipAt - 1], WanCutSlotGuard.EdgeDissolveSides(cards, videoWhipAt).Head);
        var after = cards.Select(static c => c.MotionKey).ToArray();
        Assert.Equal(Enumerable.Range(0, video.Length).Count(i => !string.Equals(before[i], after[i], StringComparison.OrdinalIgnoreCase)), moved);

        // '스타일' 과 '스타일 → 리듬 배치' — 둘 다 휩 팬 전환 0곳 · 사진 궤적 동일 · 휩 팬이던 영상 카드 자리의 키 동일
        var rhythm = PhotoStoryComposer.ArrangeRhythm(video.Length, PhotoStoryStylePreset.CorporateTrust, 0, PhotoStoryComposer.VideoCardMask(cards));
        Assert.Empty(rhythm.WhipCutIndices);
        for (var i = 0; i < video.Length; i++)
            if (!video[i] || IsWhip(before[i])) Assert.Equal(rhythm.MotionKeys[i], after[i]);
    }

    [Fact]
    public void Corporate_RandomMixes_EqualSixtyFourthRuleExceptVideoWhip()
    {
        var rng = new Random(6565);
        int sets = 0, photoOnly = 0, videoNoWhip = 0, videoWhipSets = 0, videoWhipCards = 0, firstSlotWhip = 0;
        for (var s = 0; s < 3000; s++)
        {
            var n = rng.Next(1, PhotoStoryComposer.MaxPhotos + 1);
            var video = Enumerable.Range(0, n).Select(_ => rng.NextDouble() < 0.3).ToArray();
            var keys = Enumerable.Range(0, n).Select(_ => KeyPool[rng.Next(KeyPool.Length)]).ToArray();
            var secs = Enumerable.Range(0, n).Select(_ => Math.Round(1.5 + rng.NextDouble() * 3.0, 2)).ToArray();
            var project = Project(video, i => keys[i], i => secs[i]);
            var legacy = LegacyKeys(video, keys);

            var moved = PhotoStoryStylePresets.Apply(project, PhotoStoryStylePreset.CorporateTrust);

            var after = project.Cards.Select(static c => c.MotionKey).ToArray();
            var whipVideos = 0;
            for (var i = 0; i < n; i++)
            {
                if (video[i] && IsWhip(keys[i]))
                {
                    Assert.Equal(i % 2 == 0 ? Orbit : Parallax, after[i]);
                    whipVideos++;
                    if (i == 0) firstSlotWhip++;
                }
                else Assert.Equal(legacy[i], after[i]);
            }
            Assert.Equal(secs, project.Cards.Select(static c => c.DurationSec).ToArray());
            Assert.Empty(PhotoStoryComposer.WhipCutIndices(project.Cards));
            Assert.Equal(Enumerable.Range(0, n).Count(i => !string.Equals(keys[i], after[i], StringComparison.OrdinalIgnoreCase)), moved);
            sets++;
            if (!video.Contains(true)) photoOnly++;
            else if (whipVideos == 0) videoNoWhip++;
            else { videoWhipSets++; videoWhipCards += whipVideos; }
        }
        _out.WriteLine("sets=" + sets.ToString(Inv) + " photoOnly=" + photoOnly.ToString(Inv) + " videoNoWhip=" + videoNoWhip.ToString(Inv)
                       + " videoWhipSets=" + videoWhipSets.ToString(Inv) + " videoWhipCards=" + videoWhipCards.ToString(Inv) + " firstSlotWhip=" + firstSlotWhip.ToString(Inv));
        Assert.Equal(sets, photoOnly + videoNoWhip + videoWhipSets);
        Assert.True(photoOnly > 0);
        Assert.True(videoNoWhip > 0);
        Assert.True(videoWhipSets > 0);
        Assert.True(firstSlotWhip > 0);
    }

    [Fact]
    public void Corporate_VideoWhipKey_CaseInsensitive_FirstSlotToo_OtherVideoKeysKept()
    {
        var video = Mask("vpvvpv");
        var keys = new[] { "WHIP_PAN", Whip, "Whip_Pan", MotionFilterCompiler.ZoomInKey, MotionFilterCompiler.ZoomOutKey, CinematicMotionPresets.Overshoot.Key };
        var project = Project(video, i => keys[i]);
        var moved = PhotoStoryStylePresets.Apply(project, PhotoStoryStylePreset.CorporateTrust);
        Assert.Equal(new[] { Orbit, Orbit, Orbit, MotionFilterCompiler.ZoomInKey, Parallax, CinematicMotionPresets.Overshoot.Key }, project.Cards.Select(static c => c.MotionKey).ToArray());
        Assert.Equal(4, moved);   // 영상 휩 팬 2 + 사진 2
    }

    [Theory]
    [InlineData(PhotoStoryStylePreset.DynamicCf)]
    [InlineData(PhotoStoryStylePreset.MinimalOriginal)]
    [InlineData(PhotoStoryStylePreset.Custom)]
    public void OtherPresets_LeaveVideoCardKeysAsBefore(PhotoStoryStylePreset preset)
    {
        foreach (var pattern in new[] { "ppppvpp", "vpvvpv", "pvppvvppp" })
        {
            var video = Mask(pattern);
            var project = Project(video, i => video[i] ? Whip : MotionFilterCompiler.ZoomInKey);
            PhotoStoryStylePresets.Apply(project, preset);
            // 🎬 67차 — CF 프리셋만은 휩 팬 자리 밖 영상 카드의 휩 팬을 자리별 리듬 계획 키로 정리한다(휩 팬 자리 = 그대로) · 미니멀 · 사용자 지정 = 그대로
            var plan = PhotoStoryComposer.ArrangeRhythm(video.Length);
            for (var i = 0; i < video.Length; i++)
                if (video[i]) Assert.Equal(preset == PhotoStoryStylePreset.DynamicCf ? plan.MotionKeys[i] : Whip, project.Cards[i].MotionKey);
        }
    }

    [Fact]
    public void Corporate_PhotoOnlySets_SameAsSixtyFourthRule_AllCounts()
    {
        var sets = 0;
        for (var n = 0; n <= PhotoStoryComposer.MaxPhotos; n++)
            foreach (var seedKey in KeyPool)
            {
                var video = new bool[n];
                var project = Project(video, _ => seedKey);
                var legacy = LegacyKeys(video, Enumerable.Repeat(seedKey, n).ToArray());
                var moved = PhotoStoryStylePresets.Apply(project, PhotoStoryStylePreset.CorporateTrust);
                Assert.Equal(legacy, project.Cards.Select(static c => c.MotionKey).ToArray());
                Assert.Equal(legacy.Count(k => k != seedKey), moved);
                sets++;
            }
        _out.WriteLine("photo-only sets=" + sets.ToString(Inv));
    }

    [Theory]
    [InlineData("ppppvpp")]
    [InlineData("ppppvpppvpp")]
    public void ViewModel_ArrangeThenCorporate_NoWhipTransitionLeft_UndoRestores(string pattern)
    {
        var video = Mask(pattern);
        using var vm = new PhotoStoryViewModel(new PhotoStoryService(() => null, (_, _, _) => Task.FromResult(false), null));
        Assert.Equal(video.Length, vm.AddPhotos(Enumerable.Range(0, video.Length).Select(i => PathOf(video[i], i)).ToArray()));
        Assert.True(vm.AutoArrangeRhythm());
        var whips = vm.WhipTransitionCount;
        Assert.True(whips > 0);
        Assert.True(IsWhip(vm.Project.Cards[4].MotionKey));   // 5번째 = 영상 카드 자리의 휩 팬
        var estimate = vm.EstimatedSeconds;

        Assert.True(vm.ApplyStylePreset(PhotoStoryStylePreset.CorporateTrust));
        Assert.Equal(PhotoStoryStylePreset.CorporateTrust, vm.ActiveStylePreset);
        Assert.Equal(0, vm.WhipTransitionCount);
        Assert.Equal(estimate + whips * MotionFilterCompiler.WhipPanTransitionSec, vm.EstimatedSeconds, 9);

        // 이어서 리듬 배치를 다시 해도 전환 0곳 그대로(두 순서의 경계가 같다)
        Assert.True(vm.AutoArrangeRhythm());
        Assert.Equal(0, vm.WhipTransitionCount);
        Assert.True(vm.Undo());
        Assert.Equal(0, vm.WhipTransitionCount);
        Assert.True(vm.Undo());
        Assert.Equal(whips, vm.WhipTransitionCount);
        Assert.True(IsWhip(vm.Project.Cards[4].MotionKey));
    }
}
