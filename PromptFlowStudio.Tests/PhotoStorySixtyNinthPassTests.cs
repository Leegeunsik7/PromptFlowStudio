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
/// 🖼 69차 — 🖼 미니멀 원본형 프리셋 상태 문구에 '남은 휩 팬 전환' 을 적는다. 미니멀은 컷 모션을 바꾸지 않아(<see cref="PhotoStoryStylePresets.Apply"/> 반환 0)
/// 앞서 CF · 리듬 배치가 적은 휩 팬 전환이 사진 컷 · 🎬 영상 컷에 그대로 남는데, 68차까지 문구는 '스타일 적용 · 예상 N초' 뿐이었다.
/// 이제 남은 자리가 있을 때만 ' · 컷 모션 유지 — 휩 팬 전환 N곳(영상 컷 V곳)' 을 붙인다. 카드 키 · 길이 · 토글 · 예상 길이 · 🏢/🎬 문구는 68차와 같다.
/// </summary>
[Trait("Category", "FastUnit")]
public sealed class PhotoStorySixtyNinthPassTests
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private static readonly string Orbit = CinematicMotionPresets.Orbit.Key;
    private static readonly string Parallax = CinematicMotionPresets.Parallax.Key;
    private static readonly string Whip = CinematicMotionPresets.WhipPan.Key;
    private static readonly string[] KeyPool = [Orbit, Parallax, Whip, MotionFilterCompiler.ZoomInKey, MotionFilterCompiler.ZoomOutKey, CinematicMotionPresets.Overshoot.Key];
    private const string KeptNote = "컷 모션 유지";          // 69차 문구에만 있는 조각
    private const string KeptVideo = "(영상 컷 ";             // 69차 문구의 영상 컷 내역
    private const string VideoNote = "영상 컷 휩 팬 전환";   // 68차 조각
    private const string PhotoNote = "사진 컷 모션 ";        // 67차 조각
    private readonly ITestOutputHelper _out;

    public PhotoStorySixtyNinthPassTests(ITestOutputHelper output) => _out = output;

    private static bool[] Mask(string pattern) => pattern.Select(static ch => ch == 'v').ToArray();

    private static string PathOf(bool video, int i) => "C:/p69/" + (video ? "v" : "p") + i.ToString(Inv) + (video ? ".mp4" : ".jpg");

    private static List<PhotoStoryCard> Cards(string pattern, params int[] whipAt)
    {
        var video = Mask(pattern);
        var cards = new List<PhotoStoryCard>(video.Length);
        for (var i = 0; i < video.Length; i++)
            cards.Add(new PhotoStoryCard { ImagePath = PathOf(video[i], i), MotionKey = Array.IndexOf(whipAt, i) >= 0 ? Whip : i % 2 == 0 ? Orbit : Parallax });
        return cards;
    }

    private static string[] Keys(IEnumerable<PhotoStoryCard> cards) => cards.Select(static c => c.MotionKey).ToArray();

    private static string Note(int total, int video)
        => " · " + KeptNote + " — 휩 팬 전환 " + total.ToString(Inv) + "곳" + (video > 0 ? KeptVideo + video.ToString(Inv) + "곳)" : "");

    // ───────────── 조각(순수 함수) ─────────────

    [Fact]
    public void Fixture_CardsHelper_PutsWhipAndVideoWhereAsked()
    {
        var cards = Cards("ppvpp", 2, 4);
        Assert.Equal(new[] { false, false, true, false, false }, cards.Select(static c => c.IsVideo).ToArray());
        Assert.Equal(new[] { Orbit, Parallax, Whip, Parallax, Whip }, Keys(cards));
    }

    [Theory]
    [InlineData(PhotoStoryStylePreset.Custom)]
    [InlineData(PhotoStoryStylePreset.CorporateTrust)]
    [InlineData(PhotoStoryStylePreset.DynamicCf)]
    public void KeptWhipNote_OtherPresets_AreEmpty_EvenWithWhips(PhotoStoryStylePreset preset)
    {
        var cards = Cards("ppvpp", 2, 4);
        Assert.Equal(Note(2, 1), PhotoStoryStylePresets.KeptWhipNote(PhotoStoryStylePreset.MinimalOriginal, cards));   // 양성 대조: 같은 세트 · 미니멀 = 조각 있음
        Assert.Equal("", PhotoStoryStylePresets.KeptWhipNote(preset, cards));
    }

    [Theory]
    [InlineData("")]
    [InlineData("p")]
    [InlineData("ppppppp")]
    [InlineData("pvpvpvp")]
    public void KeptWhipNote_Minimal_NoWhip_IsEmpty(string pattern)
    {
        var cards = Cards(pattern);
        Assert.Equal(0, PhotoStoryStylePresets.CountWhipTransitions(cards, out var video));
        Assert.Equal(0, video);
        Assert.Equal("", PhotoStoryStylePresets.KeptWhipNote(PhotoStoryStylePreset.MinimalOriginal, cards));
    }

    [Fact]
    public void KeptWhipNote_Minimal_PhotoWhipsOnly_HasNoVideoPart()
    {
        var cards = Cards("ppppppp", 2, 5);
        var note = PhotoStoryStylePresets.KeptWhipNote(PhotoStoryStylePreset.MinimalOriginal, cards);
        _out.WriteLine(note);
        Assert.Equal(" · 컷 모션 유지 — 휩 팬 전환 2곳", note);
        Assert.DoesNotContain(KeptVideo, note, StringComparison.Ordinal);
    }

    [Fact]
    public void KeptWhipNote_Minimal_MixedWhips_NamesVideoCuts()
    {
        var cards = Cards("ppvppvp", 2, 4, 5);
        var note = PhotoStoryStylePresets.KeptWhipNote(PhotoStoryStylePreset.MinimalOriginal, cards);
        _out.WriteLine(note);
        Assert.Equal(" · 컷 모션 유지 — 휩 팬 전환 3곳(영상 컷 2곳)", note);
    }

    [Theory]
    [InlineData("ppp")]
    [InlineData("vpp")]
    public void FirstCardWhip_IsNotATransition(string pattern)
    {
        var cards = Cards(pattern, 0);
        Assert.Equal(Whip, cards[0].MotionKey);
        Assert.Equal(0, PhotoStoryStylePresets.CountWhipTransitions(cards, out var video));
        Assert.Equal(0, video);
        Assert.Equal("", PhotoStoryStylePresets.KeptWhipNote(PhotoStoryStylePreset.MinimalOriginal, cards));
        cards[1].MotionKey = Whip;   // 양성 대조: 2번째 카드는 센다
        Assert.Equal(1, PhotoStoryStylePresets.CountWhipTransitions(cards, out _));
    }

    [Fact]
    public void WhipKey_IsMatchedIgnoringCase_LikeWhipCutIndices()
    {
        var cards = Cards("pvp");
        cards[1].MotionKey = Whip.ToUpperInvariant();
        Assert.NotEqual(Whip, cards[1].MotionKey);
        Assert.Equal(PhotoStoryComposer.WhipCutIndices(cards).Length, PhotoStoryStylePresets.CountWhipTransitions(cards, out var video));
        Assert.Equal(1, video);
        Assert.Equal(Note(1, 1), PhotoStoryStylePresets.KeptWhipNote(PhotoStoryStylePreset.MinimalOriginal, cards));
    }

    [Fact]
    public void NullCards_Throw()
    {
        Assert.Throws<ArgumentNullException>(() => PhotoStoryStylePresets.CountWhipTransitions(null!, out _));
        Assert.Throws<ArgumentNullException>(() => PhotoStoryStylePresets.KeptWhipNote(PhotoStoryStylePreset.MinimalOriginal, null!));
    }

    [Fact]
    public void RandomMixes_CountEqualsWhipCutIndices_NoteReadsOnly()
    {
        var rng = new Random(6969);
        int sets = 0, withWhip = 0, withVideoWhip = 0, noteCount = 0, totalSum = 0, videoSum = 0;
        for (var s = 0; s < 3000; s++)
        {
            var n = rng.Next(0, 21);
            var cards = new List<PhotoStoryCard>(n);
            for (var i = 0; i < n; i++)
                cards.Add(new PhotoStoryCard { ImagePath = PathOf(rng.Next(3) == 0, i), MotionKey = KeyPool[rng.Next(KeyPool.Length)], DurationSec = 1.5 + rng.Next(0, 7) * 0.5 });
            var keys = Keys(cards);
            var secs = cards.Select(static c => c.DurationSec).ToArray();
            var whips = PhotoStoryComposer.WhipCutIndices(cards);
            var videoOracle = whips.Count(i => cards[i].IsVideo);

            var total = PhotoStoryStylePresets.CountWhipTransitions(cards, out var video);
            var note = PhotoStoryStylePresets.KeptWhipNote(PhotoStoryStylePreset.MinimalOriginal, cards);

            Assert.Equal(whips.Length, total);
            Assert.Equal(videoOracle, video);
            Assert.Equal(total > 0 ? Note(total, video) : "", note);
            Assert.Equal(keys, Keys(cards));
            Assert.Equal(secs, cards.Select(static c => c.DurationSec).ToArray());
            sets++;
            totalSum += total;
            videoSum += video;
            if (total > 0) withWhip++;
            if (video > 0) withVideoWhip++;
            if (note.Length > 0) noteCount++;
        }
        _out.WriteLine(string.Create(Inv, $"sets={sets} withWhip={withWhip} withVideoWhip={withVideoWhip} notes={noteCount} totalSum={totalSum} videoSum={videoSum}"));
        Assert.Equal(3000, sets);
        Assert.Equal(withWhip, noteCount);
        Assert.True(withWhip > 0 && withVideoWhip > 0 && withVideoWhip < withWhip && withWhip < sets, "무작위 세트가 세 갈래(전환 없음 · 사진만 · 영상 포함)를 모두 지나야 한다");
    }

    // ───────────── ViewModel 문구 ─────────────

    private static PhotoStoryViewModel NewViewModel() => new(new PhotoStoryService(() => null, (_, _, _) => Task.FromResult(false), null));

    private static PhotoStoryViewModel Loaded(bool[] video)
    {
        var vm = NewViewModel();
        Assert.Equal(video.Length, vm.AddPhotos(Enumerable.Range(0, video.Length).Select(i => PathOf(video[i], i)).ToArray()));
        return vm;
    }

    private static string MinimalLabel => PhotoStoryStylePresets.LabelOf(PhotoStoryStylePreset.MinimalOriginal);

    [Theory]
    [InlineData("ppppppp")]
    [InlineData("ppppppppppp")]
    public void ViewModel_MinimalAfterCf_PhotoOnly_StatusNamesKeptTransitions(string pattern)
    {
        using var vm = Loaded(Mask(pattern));
        Assert.True(vm.ApplyStylePreset(PhotoStoryStylePreset.DynamicCf));
        var kept = vm.WhipTransitionCount;
        Assert.True(kept > 0, "CF 프리셋 뒤 휩 팬 전환이 있어야 한다(양성 대조)");
        var keys = Keys(vm.Project.Cards);
        var seconds = vm.EstimatedSeconds;

        Assert.True(vm.ApplyStylePreset(PhotoStoryStylePreset.MinimalOriginal));

        _out.WriteLine(vm.Status);
        Assert.Equal(MinimalLabel + " 스타일 적용" + Note(kept, 0) + " · 예상 " + seconds.ToString("0.0", Inv) + "초", vm.Status);
        Assert.Equal(keys, Keys(vm.Project.Cards));                 // 미니멀 = 컷 모션 그대로
        Assert.Equal(kept, vm.WhipTransitionCount);
        Assert.Equal(seconds, vm.EstimatedSeconds);
        Assert.Equal(PhotoStoryStylePreset.MinimalOriginal, vm.ActiveStylePreset);
        Assert.True(vm.Undo());
        Assert.Equal(PhotoStoryStylePreset.DynamicCf, vm.ActiveStylePreset);   // 실행 취소 1단계 = CF 토글
    }

    [Fact]
    public void ViewModel_MinimalAfterCf_VideoOnWhipSlot_StatusNamesVideoCut()
    {
        using var vm = Loaded(Mask("ppppvpp"));
        Assert.True(vm.ApplyStylePreset(PhotoStoryStylePreset.DynamicCf));
        Assert.Equal(Whip, vm.Project.Cards[4].MotionKey);   // 66차: 휩 팬 자리의 영상 카드
        var kept = PhotoStoryStylePresets.CountWhipTransitions(vm.Project.Cards, out var video);
        Assert.Equal(vm.WhipTransitionCount, kept);
        Assert.True(video >= 1);

        Assert.True(vm.ApplyStylePreset(PhotoStoryStylePreset.MinimalOriginal));

        _out.WriteLine(vm.Status);
        Assert.Equal(MinimalLabel + " 스타일 적용" + Note(kept, video) + " · 예상 " + vm.EstimatedSeconds.ToString("0.0", Inv) + "초", vm.Status);
        Assert.Contains(KeptVideo + video.ToString(Inv) + "곳)", vm.Status, StringComparison.Ordinal);
        Assert.DoesNotContain(VideoNote, vm.Status, StringComparison.Ordinal);   // 68차 '추가/정리' 문구가 아니다(미니멀은 키를 안 바꾼다)
        Assert.DoesNotContain(PhotoNote, vm.Status, StringComparison.Ordinal);
        Assert.Equal(Whip, vm.Project.Cards[4].MotionKey);
    }

    [Fact]
    public void ViewModel_MinimalWithStaleVideoWhip_OnCalmSet_StatusNamesIt()
    {
        using var vm = Loaded(Mask("pvpvp"));
        Assert.True(vm.ApplyStylePreset(PhotoStoryStylePreset.CorporateTrust));
        Assert.Equal(0, vm.WhipTransitionCount);
        vm.SetMotion(3, Whip);

        Assert.True(vm.ApplyStylePreset(PhotoStoryStylePreset.MinimalOriginal));

        _out.WriteLine(vm.Status);
        Assert.Equal(MinimalLabel + " 스타일 적용" + Note(1, 1) + " · 예상 " + vm.EstimatedSeconds.ToString("0.0", Inv) + "초", vm.Status);
    }

    [Theory]
    [InlineData("ppppppp")]
    [InlineData("pvpvp")]
    public void ViewModel_MinimalWithoutWhips_StatusIsTheSixtyEighthText(string pattern)
    {
        using var vm = Loaded(Mask(pattern));
        Assert.True(vm.ApplyStylePreset(PhotoStoryStylePreset.CorporateTrust));   // 🏢 = 휩 팬 0곳
        Assert.Equal(0, vm.WhipTransitionCount);

        Assert.True(vm.ApplyStylePreset(PhotoStoryStylePreset.MinimalOriginal));

        _out.WriteLine(vm.Status);
        Assert.Equal(MinimalLabel + " 스타일 적용 · 예상 " + vm.EstimatedSeconds.ToString("0.0", Inv) + "초", vm.Status);
        Assert.DoesNotContain(KeptNote, vm.Status, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(PhotoStoryStylePreset.DynamicCf, "ppppppp")]
    [InlineData(PhotoStoryStylePreset.DynamicCf, "ppppvpp")]
    [InlineData(PhotoStoryStylePreset.CorporateTrust, "ppppppp")]
    [InlineData(PhotoStoryStylePreset.CorporateTrust, "pvpvppp")]
    public void ViewModel_CfAndCorporate_StatusNeverCarriesTheKeptNote(PhotoStoryStylePreset preset, string pattern)
    {
        using var vm = Loaded(Mask(pattern));
        Assert.True(vm.ApplyStylePreset(PhotoStoryStylePreset.DynamicCf));   // 휩 팬 전환이 있는 상태에서 시작
        Assert.True(vm.WhipTransitionCount > 0);
        Assert.True(vm.ApplyStylePreset(PhotoStoryStylePreset.MinimalOriginal));
        Assert.Contains(KeptNote, vm.Status, StringComparison.Ordinal);      // 양성 대조: 같은 세트 · 미니멀 = 조각 있음

        Assert.True(vm.ApplyStylePreset(preset));

        _out.WriteLine(vm.Status);
        Assert.StartsWith(PhotoStoryStylePresets.LabelOf(preset) + " 스타일 적용", vm.Status, StringComparison.Ordinal);
        Assert.DoesNotContain(KeptNote, vm.Status, StringComparison.Ordinal);
        Assert.EndsWith(" · 예상 " + vm.EstimatedSeconds.ToString("0.0", Inv) + "초", vm.Status, StringComparison.Ordinal);
    }

    [Fact]
    public void ViewModel_MinimalTwice_SameStatus_SameCards()
    {
        using var vm = Loaded(Mask("ppppvpppp"));
        Assert.True(vm.ApplyStylePreset(PhotoStoryStylePreset.DynamicCf));
        Assert.True(vm.ApplyStylePreset(PhotoStoryStylePreset.MinimalOriginal));
        var first = vm.Status;
        var keys = Keys(vm.Project.Cards);
        Assert.Contains(KeptNote, first, StringComparison.Ordinal);

        Assert.True(vm.ApplyStylePreset(PhotoStoryStylePreset.MinimalOriginal));

        Assert.Equal(first, vm.Status);
        Assert.Equal(keys, Keys(vm.Project.Cards));
    }
}
