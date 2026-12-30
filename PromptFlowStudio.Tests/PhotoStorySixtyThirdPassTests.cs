using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using PromptFlowStudio.Services.Export;
using PromptFlowStudio.Services.Render;
using Xunit;
using Xunit.Abstractions;

namespace PromptFlowStudio.Tests;

/// <summary>
/// 💬 63차 — 자막 이웃 판정 일관성: '바로 앞 · 바로 다음 컷'을 시간을 쓰는 컷(길이 &gt; 0 · 유한)끼리 센다. <c>BuildSrt</c> · <c>BuildKineticAss</c> 는
/// 0초 · NaN · 음수 · 무한 길이 컷을 길이 0 으로 세어 화면에 찍지 않는데, 쉼(<see cref="FFmpegVideoStitchService.ApplyCaptionBreath"/>)과
/// 같은 문구 이어짐(58 · 59 · 61 · 62차)은 배열에서 바로 옆 칸만 봤다 — 같은 문구 사이에 그런 컷이 하나 끼면 화면에서는 붙어 있는 한 자막이
/// 퇴장 페이드로 꺼졌다 다시 떠올랐고, 다른 문구 사이에 끼면 두 자막이 쉼 없이 붙었다. 63차부터 시간 0 컷은 이웃 판정에서 건너뛴다
/// (시간 0 컷을 뺀 타임라인과 같은 SRT · ASS). 사진 스토리 컷은 1.5초 이상(<see cref="PhotoStoryComposer.MinCutSec"/>)이라 렌더 결과는 62차와 같다.
/// </summary>
[Trait("Category", "FastUnit")]
public sealed class PhotoStorySixtyThirdPassTests
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private static readonly string[] P2Captions = ["제어반 내부, 배선 한 줄까지 정리했습니다", "PLC 모듈은 확장을 고려해 배치했습니다", "차단기는 회로별로 나눠 점검이 쉽습니다", "접지 바는 동선을 따라 단단히 고정했습니다", "비상 정지 스위치는 손이 먼저 닿는 곳에"];
    private static readonly string[] P1Captions = ["현장을 바꾸는 제어 기술", "PLC 정밀 제어", "안전한 전력 분배", "원터치 비상 정지", "모듈형 제어반 설계", "스마트 팩토리의 시작"];
    private static readonly double[] P1Durations = [2.50, 2.08, 2.58, 2.10, 1.52, 2.71];
    private const string Short = "배선 정리";
    private const string Other = "PLC 정밀 제어";
    private const double HoldTailFloor = FFmpegVideoStitchService.KineticFadeOutMs / 1000.0;
    private const double MinShow = FFmpegVideoStitchService.CaptionBreathMinShowSec;
    private static readonly double Breath = PhotoStoryComposer.CfCaptionBreathSec;

    private readonly ITestOutputHelper _output;
    public PhotoStorySixtyThirdPassTests(ITestOutputHelper output) => _output = output;

    private static bool Timed(SubtitleCut c) => c.DurationSec > 0 && double.IsFinite(c.DurationSec);
    private static bool Shown(SubtitleCut c) => !string.IsNullOrWhiteSpace(c.Script) && Timed(c);
    private static SubtitleCut[] TimedOnly(IEnumerable<SubtitleCut> cuts) => cuts.Where(Timed).ToArray();

    private static (string S, string E, string Tag)[] Events(string ass)
        => Regex.Matches(ass, @"^Dialogue: 0,([0-9:.]+),([0-9:.]+),Default,,0,0,0,,(\{[^}]*\})", RegexOptions.Multiline)
                .Select(m => (m.Groups[1].Value, m.Groups[2].Value, m.Groups[3].Value)).ToArray();

    // 62차 규칙 그대로(대조용 · 배열에서 바로 옆 칸만 이웃) — 62차 테스트의 오라클과 같은 식
    private static bool Breathes62(IReadOnlyList<SubtitleCut> cuts, int i, double breath)
    {
        var c = cuts[i];
        if (i + 1 >= cuts.Count || !Shown(c) || !Shown(cuts[i + 1]) || FFmpegVideoStitchService.IsSameCaptionText(c.Script, cuts[i + 1].Script)) return false;
        var start = i;
        while (start > 0 && Shown(cuts[start - 1]) && FFmpegVideoStitchService.IsSameCaptionText(cuts[start - 1].Script, cuts[start].Script)) start--;
        var held = 0.0;
        for (var j = start; j < i; j++) held += cuts[j].DurationSec;
        var tail = c.DurationSec - breath;
        var shown = held + tail;
        return tail >= (start < i ? HoldTailFloor : MinShow) && shown >= MinShow && FFmpegVideoStitchService.FitsCaptionReadingSpeed(c.Script, shown);
    }

    private static IReadOnlyList<SubtitleCut> Expected62(IReadOnlyList<SubtitleCut> cuts, double breath)
    {
        var flags = new bool[cuts.Count];
        var any = false;
        for (var i = 0; i < cuts.Count; i++) any |= flags[i] = Breathes62(cuts, i, breath);
        if (!any) return cuts;
        var r = new List<SubtitleCut>();
        for (var i = 0; i < cuts.Count; i++)
        {
            if (flags[i]) { r.Add(cuts[i] with { DurationSec = cuts[i].DurationSec - breath }); r.Add(new SubtitleCut(breath, null)); }
            else r.Add(cuts[i]);
        }
        return r;
    }

    // 63차 오라클 — 시간 0 컷을 뺀 타임라인에 62차 규칙을 적용하고, 뺀 컷을 제자리(쉼 컷 뒤)에 되돌려 놓는다(제품의 한 번 훑기와 따로 구현)
    private static IReadOnlyList<SubtitleCut> Expected63(IReadOnlyList<SubtitleCut> cuts, double breath)
    {
        var timedIdx = Enumerable.Range(0, cuts.Count).Where(i => Timed(cuts[i])).ToArray();
        var timed = timedIdx.Select(i => cuts[i]).ToArray();
        var flags = new bool[cuts.Count];
        var any = false;
        for (var k = 0; k < timed.Length; k++) any |= flags[timedIdx[k]] = Breathes62(timed, k, breath);
        if (!any) return cuts;
        var r = new List<SubtitleCut>();
        for (var i = 0; i < cuts.Count; i++)
        {
            if (flags[i]) { r.Add(cuts[i] with { DurationSec = cuts[i].DurationSec - breath }); r.Add(new SubtitleCut(breath, null)); }
            else r.Add(cuts[i]);
        }
        return r;
    }

    private static string Srt(IReadOnlyList<SubtitleCut> cuts) => SubtitleGeneratorService.BuildSrt(cuts);
    private static string Ass(IReadOnlyList<SubtitleCut> cuts) => FFmpegVideoStitchService.BuildKineticAss(cuts, "x");

    public static IEnumerable<object[]> ZeroTimeDurations()
        => new[] { 0.0, -0.0, -1.0, double.NaN, double.PositiveInfinity, double.NegativeInfinity }.Select(d => new object[] { d });

    // ───────────── 1. 같은 문구 사이 시간 0 컷 — 이어짐 유지(한 자막) · 이어짐 뒤에만 쉼 ─────────────

    [Theory]
    [MemberData(nameof(ZeroTimeDurations))]
    public void SameCaptionAcrossZeroTimeCut_RunHolds_BreathAfterRunOnly(double zero)
    {
        var a = P2Captions[0];
        foreach (var zeroScript in new string?[] { null, "", "x", a, Other })
        {
            SubtitleCut[] cuts = [new(1.5, a), new(zero, zeroScript), new(1.5, a), new(1.5, Short)];
            var shown = FFmpegVideoStitchService.ApplyCaptionBreath(cuts, Breath);
            SubtitleCut[] expected = [cuts[0], cuts[1], cuts[2] with { DurationSec = 1.5 - Breath }, new(Breath, null), cuts[3]];
            Assert.Equal(expected, shown);
            Assert.Equal(Expected63(cuts, Breath), shown);
            // 62차 규칙(바로 옆 칸만): 이어짐이 끊겨 18자를 1.25초로 재므로 쉼 0곳
            Assert.Same(cuts, Expected62(cuts, Breath));

            // 시간 0 컷을 뺀 타임라인과 같은 SRT · ASS(바이트)
            var plain = FFmpegVideoStitchService.ApplyCaptionBreath(TimedOnly(cuts), Breath);
            Assert.Equal(Srt(plain), Srt(shown));
            Assert.Equal(Ass(plain), Ass(shown));

            var ev = Events(Ass(shown));
            Assert.Equal(3, ev.Length);
            Assert.Equal(FFmpegVideoStitchService.KineticOverrideTag(), ev[0].Tag);                    // 이어짐 첫 자막 = 등장만(퇴장 없음)
            Assert.Equal(FFmpegVideoStitchService.KineticHoldTag(fadeOut: true), ev[1].Tag);           // 둘째 = 등장 없이 이어 찍고 이어짐 끝 퇴장
            Assert.Equal(ev[0].E, ev[1].S);                                                            // 화면에서 붙어 있음
            Assert.Equal(FFmpegVideoStitchService.FormatAssTime(3.0 - Breath), ev[1].E);
            Assert.Equal(FFmpegVideoStitchService.FormatAssTime(3.0), ev[2].S);
        }
    }

    [Fact]
    public void SameCaptionAcrossZeroTimeCut_AssWithoutBreath_NoReentry()
    {
        var a = P2Captions[0];
        SubtitleCut[] cuts = [new(1.5, a), new(0, "x"), new(double.NaN, a), new(1.5, a), new(0, null), new(1.5, a), new(2.0, Short)];
        var ev = Events(Ass(cuts));
        _output.WriteLine(string.Join(" | ", ev.Select(e => e.S + "-" + e.E + " " + e.Tag)));
        Assert.Equal(4, ev.Length);
        Assert.Equal(FFmpegVideoStitchService.KineticOverrideTag(), ev[0].Tag);
        Assert.Equal(FFmpegVideoStitchService.KineticHoldTag(fadeOut: false), ev[1].Tag);
        Assert.Equal(FFmpegVideoStitchService.KineticHoldTag(fadeOut: true), ev[2].Tag);               // 이어진 4.5초 ≥ 1.0
        Assert.Equal(FFmpegVideoStitchService.KineticOverrideTag(2.0), ev[3].Tag);
        Assert.Equal(Ass(TimedOnly(cuts)), Ass(cuts));
    }

    // ───────────── 2. 다른 문구 사이 시간 0 컷 — 화면에서는 이웃이므로 쉼 ─────────────

    [Theory]
    [MemberData(nameof(ZeroTimeDurations))]
    public void DifferentCaptionsAcrossZeroTimeCut_Breathe(double zero)
    {
        foreach (var zeroScript in new string?[] { null, "", "x", Short })
        {
            SubtitleCut[] cuts = [new(2.0, Short), new(zero, zeroScript), new(2.0, Other)];
            var shown = FFmpegVideoStitchService.ApplyCaptionBreath(cuts, Breath);
            SubtitleCut[] expected = [cuts[0] with { DurationSec = 2.0 - Breath }, new(Breath, null), cuts[1], cuts[2]];
            Assert.Equal(expected, shown);
            Assert.Same(cuts, Expected62(cuts, Breath));                                               // 62차 = 쉼 0(두 자막이 붙음)
            var plain = FFmpegVideoStitchService.ApplyCaptionBreath(TimedOnly(cuts), Breath);
            Assert.Equal(Srt(plain), Srt(shown));
            Assert.Equal(Ass(plain), Ass(shown));
            var ev = Events(Ass(shown));
            Assert.Equal(2, ev.Length);
            Assert.Equal(FFmpegVideoStitchService.FormatAssTime(2.0 - Breath), ev[0].E);
            Assert.Equal(FFmpegVideoStitchService.FormatAssTime(2.0), ev[1].S);
            Assert.Equal(FFmpegVideoStitchService.KineticOverrideTag(2.0 - Breath), ev[0].Tag);        // 쉼 직전 퇴장 페이드
        }
    }

    // ───────────── 3. 시간을 쓰는 빈 컷은 실제 공백 — 이어짐을 끊고 쉼도 없다(종전 그대로) ─────────────

    [Fact]
    public void TimedEmptyCut_StillBreaksRunAndBlocksBreath()
    {
        var a = P2Captions[0];
        SubtitleCut[] cuts = [new(1.5, a), new(0.5, ""), new(1.5, a), new(0, "x"), new(0.5, null), new(2.0, Short)];
        Assert.Same(cuts, FFmpegVideoStitchService.ApplyCaptionBreath(cuts, Breath));
        var ev = Events(Ass(cuts));
        Assert.Equal(3, ev.Length);
        Assert.Equal(FFmpegVideoStitchService.KineticOverrideTag(1.5), ev[0].Tag);                     // 각자 등장 + 퇴장
        Assert.Equal(FFmpegVideoStitchService.KineticOverrideTag(1.5), ev[1].Tag);
    }

    // ───────────── 4. 가장자리 — 맨 앞 · 맨 끝 · 전부 시간 0 ─────────────

    [Fact]
    public void ZeroTimeCutsAtEdges_NoEffect()
    {
        SubtitleCut[] lead = [new(0, Short), new(2.0, Short), new(2.0, Other), new(double.NaN, Other)];
        var shown = FFmpegVideoStitchService.ApplyCaptionBreath(lead, Breath);
        SubtitleCut[] expected = [lead[0], lead[1] with { DurationSec = 2.0 - Breath }, new(Breath, null), lead[2], lead[3]];
        Assert.Equal(expected, shown);
        Assert.Equal(Expected62(lead, Breath), shown);                                                 // 가장자리의 시간 0 컷은 62차와 같은 결과

        SubtitleCut[] tailOnly = [new(2.0, Short), new(0, Other), new(double.NaN, "x")];              // 뒤에 시간을 쓰는 자막 없음 = 마지막 자막
        Assert.Same(tailOnly, FFmpegVideoStitchService.ApplyCaptionBreath(tailOnly, Breath));
        SubtitleCut[] allZero = [new(0, Short), new(double.NaN, Other), new(-1, Short)];
        Assert.Same(allZero, FFmpegVideoStitchService.ApplyCaptionBreath(allZero, Breath));
        Assert.Equal("", Ass(allZero));
        Assert.Same(lead, FFmpegVideoStitchService.ApplyCaptionBreath(lead, 0));                       // 호흡 0 = 입력 그대로
    }

    // ───────────── 5. 시간 0 컷이 없으면 62차와 같은 결과(무작위 + 사진 스토리 범위 + 원장 p1) ─────────────

    private static SubtitleCut[] RandomCuts(Random rng, bool photoRange, double zeroRate)
    {
        string[] pool = [P2Captions[0], P2Captions[1], P2Captions[4], Short, Other, "", FFmpegVideoStitchService.BalanceCaptionLines(P2Captions[0])];
        double[] zeros = [0, double.NaN, -0.5, double.PositiveInfinity];
        var n = rng.Next(2, 10);
        var cuts = new SubtitleCut[n];
        for (var i = 0; i < n; i++)
        {
            var script = i > 0 && rng.Next(3) == 0 ? cuts[i - 1].Script : pool[rng.Next(pool.Length)];
            var dur = rng.NextDouble() < zeroRate ? zeros[rng.Next(zeros.Length)]
                    : photoRange ? Math.Round(1.5 + rng.NextDouble() * 3.0, 2) : Math.Round(0.2 + rng.NextDouble() * 2.8, 2);
            cuts[i] = new SubtitleCut(dur, script);
        }
        return cuts;
    }

    [Fact]
    public void NoZeroTimeCuts_SameAsSixtySecondRule()
    {
        var rng = new Random(63);
        int sets = 0, breaths = 0;
        for (var t = 0; t < 4000; t++)
        {
            var cuts = RandomCuts(rng, photoRange: t % 2 == 0, zeroRate: 0);
            var shown = FFmpegVideoStitchService.ApplyCaptionBreath(cuts, Breath);
            var want = Expected62(cuts, Breath);
            Assert.Equal(want, shown);
            Assert.Equal(ReferenceEquals(want, cuts), ReferenceEquals(shown, cuts));
            sets++;
            breaths += shown.Count - cuts.Length;
        }
        _output.WriteLine("INFO sets " + sets.ToString(Inv) + " · breaths " + breaths.ToString(Inv));
        Assert.True(breaths > 0);                                                                      // 계측기 양성 대조: 쉼이 실제로 생기는 세트가 있다

        var p1 = P1Durations.Select((d, i) => new SubtitleCut(d, P1Captions[i])).ToArray();
        Assert.Equal(Expected62(p1, Breath), FFmpegVideoStitchService.ApplyCaptionBreath(p1, Breath));
    }

    // ───────────── 6. 시간 0 컷이 섞인 무작위 — 오라클 일치 · 시간 0 컷을 뺀 타임라인과 같은 SRT/ASS ─────────────

    [Fact]
    public void RandomWithZeroTimeCuts_MatchesOracle_AndTimedOnlyTimeline()
    {
        var rng = new Random(6363);
        int sets = 0, withZero = 0, differs62 = 0, more = 0, fewer = 0;
        for (var t = 0; t < 4000; t++)
        {
            var cuts = RandomCuts(rng, photoRange: t % 2 == 0, zeroRate: 0.25);
            var shown = FFmpegVideoStitchService.ApplyCaptionBreath(cuts, Breath);
            var want = Expected63(cuts, Breath);
            Assert.Equal(want, shown);
            Assert.Equal(ReferenceEquals(want, cuts), ReferenceEquals(shown, cuts));

            var timed = TimedOnly(cuts);
            var plain = FFmpegVideoStitchService.ApplyCaptionBreath(timed, Breath);
            Assert.Equal(plain, TimedOnly(shown));                                                     // 시간 0 컷은 제자리 통과만
            Assert.Equal(Srt(plain), Srt(shown));
            Assert.Equal(Ass(plain), Ass(shown));
            Assert.Equal(Ass(timed), Ass(cuts));                                                       // 쉼 없이도 ASS 이어짐 판정이 같다
            Assert.Equal(timed.Sum(c => c.DurationSec), TimedOnly(shown).Sum(c => c.DurationSec), 9);  // 길이 합 불변

            sets++;
            if (timed.Length != cuts.Length) withZero++;
            var old = Expected62(cuts, Breath);
            if (!old.SequenceEqual(shown)) differs62++;
            if (shown.Count > old.Count) more++;
            if (shown.Count < old.Count) fewer++;
        }
        _output.WriteLine("INFO sets " + sets.ToString(Inv) + " · withZero " + withZero.ToString(Inv) + " · differs62 " + differs62.ToString(Inv)
                          + " · moreBreaths " + more.ToString(Inv) + " · fewerBreaths " + fewer.ToString(Inv));
        Assert.True(withZero > 0);                                                                     // 양성 대조: 시간 0 컷이 실제로 섞였다
        Assert.True(differs62 > 0);                                                                    // 62차 규칙과 갈리는 세트가 있다(이 축이 실제로 판정을 바꾼다)
    }
}
