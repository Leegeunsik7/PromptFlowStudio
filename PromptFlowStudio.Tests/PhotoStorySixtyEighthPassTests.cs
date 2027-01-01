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
/// 🎛 68차 — 스타일 프리셋 적용 내역 분리: <see cref="PhotoStoryStylePresets.ApplyDetailed"/> 는 <see cref="PhotoStoryStylePresets.Apply"/> 와 같은 값을 적고,
/// 바뀐 카드 수를 사진 컷 · 🎬 영상 카드 휩 팬 전환 추가 · 정리로 나눠 돌려준다. 67차까지 화면 문구는 영상 카드의 휩 팬 키 변경(65~67차 규칙)도
/// '사진 컷 모션 N장 조정' 으로 적었다. 이제 영상 카드 전환은 '영상 컷 휩 팬 전환 추가/정리 N곳' 으로 따로 적는다.
/// 카드 키 · 길이 · 토글 · 렌더 인자 · 캐시 키는 67차와 같다(대조 = 같은 세트에 Apply 를 돌린 결과).
/// </summary>
[Trait("Category", "FastUnit")]
public sealed class PhotoStorySixtyEighthPassTests
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private static readonly string Orbit = CinematicMotionPresets.Orbit.Key;
    private static readonly string Parallax = CinematicMotionPresets.Parallax.Key;
    private static readonly string Whip = CinematicMotionPresets.WhipPan.Key;
    private static readonly string[] KeyPool = [Orbit, Parallax, Whip, MotionFilterCompiler.ZoomInKey, MotionFilterCompiler.ZoomOutKey, CinematicMotionPresets.Overshoot.Key];
    private const string VideoNote = "영상 컷 휩 팬 전환";   // 68차 문구에만 있는 조각
    private const string PhotoNote = "사진 컷 모션 ";
    private readonly ITestOutputHelper _out;

    public PhotoStorySixtyEighthPassTests(ITestOutputHelper output) => _out = output;

    private static bool[] Mask(string pattern) => pattern.Select(static ch => ch == 'v').ToArray();

    private static string PathOf(bool video, int i) => "C:/p68/" + (video ? "v" : "p") + i.ToString(Inv) + (video ? ".mp4" : ".jpg");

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

    private static PhotoStoryProject CloneCards(PhotoStoryProject source)
    {
        var project = new PhotoStoryProject();
        foreach (var c in source.Cards) project.Cards.Add(new PhotoStoryCard { ImagePath = c.ImagePath, MotionKey = c.MotionKey, DurationSec = c.DurationSec });
        return project;
    }

    private static bool IsWhip(string? key) => string.Equals(key, Whip, StringComparison.OrdinalIgnoreCase);

    private static string[] Keys(PhotoStoryProject p) => p.Cards.Select(static c => c.MotionKey).ToArray();

    /// <summary>CF 리듬 계획 키를 깐 세트(사진 컷은 CF 프리셋이 더 바꿀 것이 없는 상태).</summary>
    private static PhotoStoryProject CfPlanned(bool[] video)
    {
        var project = Project(video);
        PhotoStoryComposer.ApplyRhythm(project.Cards, PhotoStoryComposer.ArrangeRhythm(video.Length));
        return project;
    }

    [Theory]
    [InlineData("pvppppp", PhotoStoryStylePreset.DynamicCf)]
    [InlineData("ppppvpp", PhotoStoryStylePreset.DynamicCf)]
    [InlineData("vpvpvpvpvpv", PhotoStoryStylePreset.DynamicCf)]
    [InlineData("pvppppp", PhotoStoryStylePreset.CorporateTrust)]
    [InlineData("vvpvvpp", PhotoStoryStylePreset.CorporateTrust)]
    [InlineData("pvppvpp", PhotoStoryStylePreset.MinimalOriginal)]
    [InlineData("pvppvpp", PhotoStoryStylePreset.Custom)]
    public void ApplyDetailed_WritesSameKeysDurationsAndTogglesAsApply(string pattern, PhotoStoryStylePreset preset)
    {
        var video = Mask(pattern);
        string Key(int i) => KeyPool[(i * 5 + 2) % KeyPool.Length];
        static double Sec(int i) => 1.5 + i % 4 * 0.75;
        var plain = Project(video, Key, Sec);
        var detailed = Project(video, Key, Sec);

        var moved = PhotoStoryStylePresets.Apply(plain, preset);
        var result = PhotoStoryStylePresets.ApplyDetailed(detailed, preset);

        Assert.Equal(moved, result.Moved);
        Assert.Equal(Keys(plain), Keys(detailed));
        Assert.Equal(plain.Cards.Select(static c => c.DurationSec).ToArray(), detailed.Cards.Select(static c => c.DurationSec).ToArray());
        Assert.Equal(PhotoStoryStylePresets.Detect(plain), PhotoStoryStylePresets.Detect(detailed));
        Assert.Equal(plain.TransitionSfx, detailed.TransitionSfx);
        Assert.Equal(PhotoStoryComposer.EstimateSeconds(plain.Cards, false), PhotoStoryComposer.EstimateSeconds(detailed.Cards, false), 9);
        Assert.InRange(result.PhotoMoved, 0, result.Moved);
    }

    [Fact]
    public void CfPreset_SevenCards_SecondVideoStaleWhip_CountsOneClearedTransition_NoPhotoCut()
    {
        var project = CfPlanned(Mask("pvppppp"));
        project.Cards[1].MotionKey = Whip;
        var whipBefore = PhotoStoryComposer.WhipCutIndices(project.Cards).Length;

        var result = PhotoStoryStylePresets.ApplyDetailed(project, PhotoStoryStylePreset.DynamicCf);

        _out.WriteLine("stale pvppppp@1 -> " + result);
        Assert.Equal(new PhotoStoryStyleApplyResult(1, 0, 0, 1), result);
        Assert.Equal(whipBefore - 1, PhotoStoryComposer.WhipCutIndices(project.Cards).Length);
    }

    [Fact]
    public void CfPreset_VideoOnWhipSlot_CountsOneAddedTransition_NoPhotoCut()
    {
        var project = CfPlanned(Mask("ppppvpp"));
        project.Cards[4].MotionKey = Orbit;   // 66차 이전 상태 — 휩 팬 자리의 영상 카드에 휩 팬 키가 없다
        var whipBefore = PhotoStoryComposer.WhipCutIndices(project.Cards).Length;

        var result = PhotoStoryStylePresets.ApplyDetailed(project, PhotoStoryStylePreset.DynamicCf);

        _out.WriteLine("slot ppppvpp@4 -> " + result);
        Assert.Equal(new PhotoStoryStyleApplyResult(1, 0, 1, 0), result);
        Assert.Equal(whipBefore + 1, PhotoStoryComposer.WhipCutIndices(project.Cards).Length);
    }

    [Fact]
    public void CfPreset_FirstCardVideoStaleWhip_IsNeitherPhotoCutNorTransition()
    {
        var project = CfPlanned(Mask("vpppppp"));
        project.Cards[0].MotionKey = Whip.ToUpperInvariant();
        var whipBefore = PhotoStoryComposer.WhipCutIndices(project.Cards).Length;

        var result = PhotoStoryStylePresets.ApplyDetailed(project, PhotoStoryStylePreset.DynamicCf);

        _out.WriteLine("first vpppppp@0 -> " + result);
        Assert.Equal(new PhotoStoryStyleApplyResult(1, 0, 0, 0), result);
        Assert.False(IsWhip(project.Cards[0].MotionKey));
        Assert.Equal(whipBefore, PhotoStoryComposer.WhipCutIndices(project.Cards).Length);   // 첫 카드의 휩 팬 키는 전환 자리가 아니었다
    }

    [Fact]
    public void CorporatePreset_TwoVideoStaleWhips_CountTwoClearedTransitions_NoPhotoCut()
    {
        var project = Project(Mask("pvpvp"));
        PhotoStoryStylePresets.Apply(project, PhotoStoryStylePreset.CorporateTrust);   // 사진 컷 = 🏢 궤적
        project.Cards[1].MotionKey = Whip;
        project.Cards[3].MotionKey = Whip;

        var result = PhotoStoryStylePresets.ApplyDetailed(project, PhotoStoryStylePreset.CorporateTrust);

        _out.WriteLine("corporate pvpvp@1,3 -> " + result);
        Assert.Equal(new PhotoStoryStyleApplyResult(2, 0, 0, 2), result);
        Assert.Empty(PhotoStoryComposer.WhipCutIndices(project.Cards));
    }

    [Theory]
    [InlineData(PhotoStoryStylePreset.MinimalOriginal)]
    [InlineData(PhotoStoryStylePreset.Custom)]
    public void MinimalAndCustomPresets_ReportNothing_KeysKept(PhotoStoryStylePreset preset)
    {
        var project = Project(Mask("pvpvpvp"), static i => i % 2 == 1 ? Whip : Orbit);
        var before = Keys(project);

        var result = PhotoStoryStylePresets.ApplyDetailed(project, preset);

        Assert.Equal(default, result);
        Assert.Equal(before, Keys(project));
    }

    [Theory]
    [InlineData("pvppppp", PhotoStoryStylePreset.DynamicCf)]
    [InlineData("ppppvpppvpp", PhotoStoryStylePreset.DynamicCf)]
    [InlineData("pvpvp", PhotoStoryStylePreset.CorporateTrust)]
    public void AppliedTwice_SecondReportsNothing(string pattern, PhotoStoryStylePreset preset)
    {
        var project = Project(Mask(pattern), static i => i % 3 == 1 ? Whip : Parallax);
        PhotoStoryStylePresets.ApplyDetailed(project, preset);
        Assert.Equal(default, PhotoStoryStylePresets.ApplyDetailed(project, preset));
    }

    [Fact]
    public void PhotoOnlySets_AllCounts_EveryChangeIsAPhotoCut()
    {
        foreach (var preset in new[] { PhotoStoryStylePreset.CorporateTrust, PhotoStoryStylePreset.DynamicCf, PhotoStoryStylePreset.MinimalOriginal })
            for (var n = 0; n <= PhotoStoryComposer.MaxPhotos; n++)
            {
                var video = new bool[n];
                var plain = Project(video, static i => KeyPool[i % KeyPool.Length]);
                var detailed = Project(video, static i => KeyPool[i % KeyPool.Length]);
                var moved = PhotoStoryStylePresets.Apply(plain, preset);
                var result = PhotoStoryStylePresets.ApplyDetailed(detailed, preset);
                Assert.Equal(new PhotoStoryStyleApplyResult(moved, moved, 0, 0), result);
            }
    }

    [Fact]
    public void RandomMixes_CountsEqualIndependentBeforeAfterOracle()
    {
        var rng = new Random(6868);
        int sets = 0, withVideoChange = 0, added = 0, cleared = 0, first = 0, photo = 0;
        for (var t = 0; t < 3000; t++)
        {
            var n = rng.Next(1, PhotoStoryComposer.MaxPhotos + 1);
            var video = new bool[n];
            var keys = new string[n];
            for (var i = 0; i < n; i++)
            {
                video[i] = rng.Next(3) == 0;
                keys[i] = KeyPool[rng.Next(KeyPool.Length)];
            }
            var preset = rng.Next(2) == 0 ? PhotoStoryStylePreset.DynamicCf : PhotoStoryStylePreset.CorporateTrust;
            var project = Project(video, i => keys[i]);
            var whipBefore = PhotoStoryComposer.WhipCutIndices(project.Cards);
            var estimateBefore = PhotoStoryComposer.EstimateSeconds(project.Cards, false);

            var result = PhotoStoryStylePresets.ApplyDetailed(project, preset);

            // 오라클 — 적용 전후 키만 보고 센다
            int oPhoto = 0, oAdded = 0, oCleared = 0, oFirst = 0;
            for (var i = 0; i < n; i++)
            {
                var after = project.Cards[i].MotionKey;
                if (!video[i]) { if (!string.Equals(keys[i], after, StringComparison.OrdinalIgnoreCase)) oPhoto++; continue; }
                if (IsWhip(keys[i]) == IsWhip(after)) { Assert.Equal(keys[i], after); continue; }   // 영상 카드 키는 휩 팬 여부가 바뀔 때만 바뀐다
                if (i == 0) oFirst++;
                else if (IsWhip(after)) oAdded++;
                else oCleared++;
            }
            Assert.Equal(new PhotoStoryStyleApplyResult(oPhoto + oAdded + oCleared + oFirst, oPhoto, oAdded, oCleared), result);

            // 영상 카드 전환 증감 = 전환 자리(영상 카드) 수의 증감 · 예상 길이는 전체 전환 자리 증감 × 0.3초
            var whipAfter = PhotoStoryComposer.WhipCutIndices(project.Cards);
            Assert.Equal(oAdded - oCleared, whipAfter.Count(i => video[i]) - whipBefore.Count(i => video[i]));
            Assert.Equal(estimateBefore - (whipAfter.Length - whipBefore.Length) * MotionFilterCompiler.WhipPanTransitionSec,
                         PhotoStoryComposer.EstimateSeconds(project.Cards, false), 9);

            sets++;
            if (oAdded + oCleared + oFirst > 0) withVideoChange++;
            added += oAdded; cleared += oCleared; first += oFirst; photo += oPhoto;
        }
        _out.WriteLine("sets=" + sets.ToString(Inv) + " withVideoChange=" + withVideoChange.ToString(Inv) + " added=" + added.ToString(Inv)
                       + " cleared=" + cleared.ToString(Inv) + " firstCard=" + first.ToString(Inv) + " photo=" + photo.ToString(Inv));
        Assert.Equal(3000, sets);
        Assert.True(withVideoChange > 0 && added > 0 && cleared > 0 && first > 0 && photo > 0);   // 모든 갈래를 실제로 지났다
    }

    private static PhotoStoryViewModel NewViewModel() => new(new PhotoStoryService(() => null, (_, _, _) => Task.FromResult(false), null));

    private static PhotoStoryViewModel Loaded(bool[] video)
    {
        var vm = NewViewModel();
        Assert.Equal(video.Length, vm.AddPhotos(Enumerable.Range(0, video.Length).Select(i => PathOf(video[i], i)).ToArray()));
        return vm;
    }

    [Theory]
    [InlineData("pvppppp", 1)]
    [InlineData("pppvpppppvp", 9)]
    public void ViewModel_CfPreset_StaleVideoWhip_StatusSaysVideoTransitionCleared_NotPhotoCut(string pattern, int staleAt)
    {
        using var vm = Loaded(Mask(pattern));
        Assert.True(vm.ApplyStylePreset(PhotoStoryStylePreset.DynamicCf));   // 사진 컷 = CF 계획 키
        vm.SetMotion(staleAt, Whip);

        Assert.True(vm.ApplyStylePreset(PhotoStoryStylePreset.DynamicCf));

        _out.WriteLine(vm.Status);
        Assert.StartsWith(PhotoStoryStylePresets.LabelOf(PhotoStoryStylePreset.DynamicCf) + " 스타일 적용 · " + VideoNote + " 정리 1곳 · 예상 ", vm.Status, StringComparison.Ordinal);
        Assert.DoesNotContain(PhotoNote, vm.Status, StringComparison.Ordinal);
        Assert.DoesNotContain(VideoNote + " 추가", vm.Status, StringComparison.Ordinal);
        Assert.EndsWith(" · 예상 " + vm.EstimatedSeconds.ToString("0.0", Inv) + "초", vm.Status, StringComparison.Ordinal);
        Assert.True(vm.Undo());
        Assert.True(IsWhip(vm.Project.Cards[staleAt].MotionKey));   // 실행 취소 1단계 = 종전
    }

    [Fact]
    public void ViewModel_CfPreset_VideoOnWhipSlot_StatusSaysVideoTransitionAdded_PhotoCountExcludesIt()
    {
        using var vm = Loaded(Mask("ppppvpp"));
        Assert.False(IsWhip(vm.Project.Cards[4].MotionKey));
        var expected = PhotoStoryStylePresets.ApplyDetailed(CloneCards(vm.Project), PhotoStoryStylePreset.DynamicCf);
        Assert.Equal(1, expected.VideoWhipAdded);
        Assert.Equal(expected.Moved - 1, expected.PhotoMoved);

        Assert.True(vm.ApplyStylePreset(PhotoStoryStylePreset.DynamicCf));

        _out.WriteLine(vm.Status);
        Assert.Contains(" · " + VideoNote + " 추가 1곳 · 예상 ", vm.Status, StringComparison.Ordinal);
        Assert.DoesNotContain(VideoNote + " 정리", vm.Status, StringComparison.Ordinal);
        if (expected.PhotoMoved > 0)
            Assert.Contains(" · " + PhotoNote + expected.PhotoMoved.ToString(Inv) + "장 조정 · " + VideoNote, vm.Status, StringComparison.Ordinal);
        else
            Assert.DoesNotContain(PhotoNote, vm.Status, StringComparison.Ordinal);
        Assert.True(IsWhip(vm.Project.Cards[4].MotionKey));
    }

    [Fact]
    public void ViewModel_CorporatePreset_VideoStaleWhip_StatusSaysVideoTransitionCleared()
    {
        using var vm = Loaded(Mask("pvpvp"));
        Assert.True(vm.ApplyStylePreset(PhotoStoryStylePreset.CorporateTrust));
        vm.SetMotion(1, Whip);
        vm.SetMotion(3, Whip);

        Assert.True(vm.ApplyStylePreset(PhotoStoryStylePreset.CorporateTrust));

        _out.WriteLine(vm.Status);
        Assert.StartsWith(PhotoStoryStylePresets.LabelOf(PhotoStoryStylePreset.CorporateTrust) + " 스타일 적용 · " + VideoNote + " 정리 2곳 · 예상 ", vm.Status, StringComparison.Ordinal);
        Assert.Equal(0, vm.WhipTransitionCount);
    }

    [Theory]
    [InlineData(PhotoStoryStylePreset.DynamicCf)]
    [InlineData(PhotoStoryStylePreset.CorporateTrust)]
    [InlineData(PhotoStoryStylePreset.MinimalOriginal)]
    public void ViewModel_PhotoOnlySet_StatusIsTheSixtySeventhText(PhotoStoryStylePreset preset)
    {
        using var vm = Loaded(new bool[7]);
        var moved = PhotoStoryStylePresets.Apply(CloneCards(vm.Project), preset);

        Assert.True(vm.ApplyStylePreset(preset));

        _out.WriteLine(vm.Status);
        var legacy = PhotoStoryStylePresets.LabelOf(preset) + " 스타일 적용"
                   + (moved > 0 ? " · 사진 컷 모션 " + moved.ToString(Inv) + "장 조정" : "")
                   + " · 예상 " + vm.EstimatedSeconds.ToString("0.0", Inv) + "초";
        Assert.Equal(legacy, vm.Status);
        Assert.DoesNotContain(VideoNote, vm.Status, StringComparison.Ordinal);
    }
}
