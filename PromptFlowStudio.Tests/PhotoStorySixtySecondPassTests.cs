using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using PromptFlowStudio.Services.Export;
using PromptFlowStudio.Services.Render;
using Xunit;
using Xunit.Abstractions;

namespace PromptFlowStudio.Tests;

/// <summary>
/// 💬 62차 — 같은 문구 이어짐(58 · 59차) 3컷 이상 합산과 호흡 판정 일관성. 61차는 읽기 속도만 이어진 표시 길이 합으로 쟀고,
/// 최소 표시 길이(<see cref="FFmpegVideoStitchService.CaptionBreathMinShowSec"/>)는 이어짐 마지막 컷 길이로만 쟀다 — 2.9초 보이는 자막도 꼬리 컷이
/// 0.9초면 쉼을 뺐다. 62차부터 이어짐 끝 자막은 최소 표시 길이 · 읽기 속도 둘 다 이어진 길이 합(쉼 뺀 뒤 · <c>BuildKineticAss</c> 퇴장 페이드와 같은
/// 누적 순서)으로 판정하고, 꼬리 컷에는 퇴장 페이드 길이(<see cref="FFmpegVideoStitchService.KineticFadeOutMs"/>)만 남으면 된다.
/// 사진 스토리 컷은 1.5초 이상(<see cref="PhotoStoryComposer.MinCutSec"/>)이라 쉼 뒤 꼬리가 늘 1.25초 이상 — 렌더 결과는 61차와 같다.
/// </summary>
[Trait("Category", "FastUnit")]
public sealed class PhotoStorySixtySecondPassTests : IDisposable
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private static readonly string[] P2Captions = ["제어반 내부, 배선 한 줄까지 정리했습니다", "PLC 모듈은 확장을 고려해 배치했습니다", "차단기는 회로별로 나눠 점검이 쉽습니다", "접지 바는 동선을 따라 단단히 고정했습니다", "비상 정지 스위치는 손이 먼저 닿는 곳에"];
    private static readonly string[] MoreSentences = ["배선 덕트는 여유 공간까지 계산했습니다", "단자대 번호는 도면과 하나하나 맞췄습니다", "냉각 팬은 열이 모이는 쪽에 달았습니다", "출하 전에는 모든 회로를 직접 시험합니다"];
    private const string Short = "배선 정리";
    private const string Latin = "Smart factory starts with one panel";
    private static readonly double[] P1Durations = [2.50, 2.08, 2.58, 2.10, 1.52, 2.71];
    private static readonly string[] P1Captions = ["현장을 바꾸는 제어 기술", "PLC 정밀 제어", "안전한 전력 분배", "원터치 비상 정지", "모듈형 제어반 설계", "스마트 팩토리의 시작"];
    private static readonly string[] R2Captions = ["제어 기술이 현장을 바꿔요", "PLC로 정밀하게", "전력은 안전하게 나눠요", "비상 정지는 한 번에", "제어반은 모듈형으로", "스마트 팩토리, 여기서 시작"];

    // 꼬리 컷 하한 = 퇴장 페이드 길이(초) — 제품 상수와의 일치는 HoldTailFloor_PinnedToExitFadeLength 가 고정
    private const double HoldTailFloor = FFmpegVideoStitchService.KineticFadeOutMs / 1000.0;
    private const double MinShow = FFmpegVideoStitchService.CaptionBreathMinShowSec;

    private readonly ITestOutputHelper _output;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pfs_p62_" + Guid.NewGuid().ToString("N"));

    public PhotoStorySixtySecondPassTests(ITestOutputHelper output)
    {
        _output = output;
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private string Media(string name, string content = "x")
    {
        var p = Path.Combine(_dir, name);
        File.WriteAllText(p, content);
        return p;
    }

    private static int Chars(string s)
    {
        var n = 0;
        foreach (var ch in s) if (!char.IsWhiteSpace(ch)) n++;
        return n;
    }

    private static List<(double Start, double End, string Text)> Spans(string srt)
    {
        var r = new List<(double, double, string)>();
        foreach (Match m in Regex.Matches(srt, @"(\d\d):(\d\d):(\d\d),(\d\d\d) --> (\d\d):(\d\d):(\d\d),(\d\d\d)\r\n([^\r\n]+)"))
        {
            double T(int g) => int.Parse(m.Groups[g].Value, Inv) * 3600 + int.Parse(m.Groups[g + 1].Value, Inv) * 60 + int.Parse(m.Groups[g + 2].Value, Inv) + int.Parse(m.Groups[g + 3].Value, Inv) / 1000.0;
            r.Add((T(1), T(5), m.Groups[9].Value));
        }
        return r;
    }

    private static double[] Gaps(List<(double Start, double End, string Text)> s)
    {
        var g = new double[Math.Max(0, s.Count - 1)];
        for (var i = 1; i < s.Count; i++) g[i - 1] = Math.Round(s[i].Start - s[i - 1].End, 3);
        return g;
    }

    private static string Join(IEnumerable<double> v) => string.Join(" ", v.Select(x => x.ToString("0.000", Inv)));

    private static (string S, string E, string Tag)[] Events(string ass)
        => Regex.Matches(ass, @"^Dialogue: 0,([0-9:.]+),([0-9:.]+),Default,,0,0,0,,(\{[^}]*\})", RegexOptions.Multiline)
                .Select(m => (m.Groups[1].Value, m.Groups[2].Value, m.Groups[3].Value)).ToArray();

    // 태그의 퇴장 페이드(ms) — \fad(in,out) 의 out
    private static int FadeOutMs(string tag)
    {
        var m = Regex.Match(tag, @"\\fad\((\d+),(\d+)\)");
        Assert.True(m.Success, tag);
        return int.Parse(m.Groups[2].Value, Inv);
    }

    private static bool Shown(SubtitleCut c) => !string.IsNullOrWhiteSpace(c.Script) && c.DurationSec > 0 && double.IsFinite(c.DurationSec);

    // 61차 규칙 그대로(대조용) — 최소 표시 길이는 마지막 컷 길이, 읽기 속도만 이어진 길이 합
    private static IReadOnlyList<SubtitleCut> SixtyFirst(IReadOnlyList<SubtitleCut> cuts, double breath)
    {
        List<SubtitleCut>? r = null;
        var runSec = 0.0;
        for (var i = 0; i < cuts.Count; i++)
        {
            var c = cuts[i];
            runSec = i > 0 && Shown(c) && Shown(cuts[i - 1]) && FFmpegVideoStitchService.IsSameCaptionText(cuts[i - 1].Script, c.Script) ? runSec + c.DurationSec : c.DurationSec;
            var b = i + 1 < cuts.Count && Shown(c) && Shown(cuts[i + 1]) && !FFmpegVideoStitchService.IsSameCaptionText(c.Script, cuts[i + 1].Script)
                    && c.DurationSec - breath >= MinShow
                    && FFmpegVideoStitchService.FitsCaptionReadingSpeed(c.Script, runSec - breath);
            if (b && r is null) { r = new List<SubtitleCut>(); for (var j = 0; j < i; j++) r.Add(cuts[j]); }
            if (r is null) continue;
            if (b) { r.Add(c with { DurationSec = c.DurationSec - breath }); r.Add(new SubtitleCut(breath, null)); }
            else r.Add(c);
        }
        return r is null ? cuts : r;
    }

    // 62차 판정 오라클 — 이어짐 시작까지 거슬러 올라가 앞에서부터 합산(제품의 누적 변수와 따로 구현 · 같은 덧셈 순서)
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

    private static IReadOnlyList<SubtitleCut> Expected62(IReadOnlyList<SubtitleCut> cuts, double breath, out bool[] flags)
    {
        flags = new bool[cuts.Count];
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

    // 결과 타임라인에서 쉼이 들어간 원본 컷 위치(쉼 컷 = 문구 null · 원본의 빈 컷은 "")
    private static bool[] BreathedAt(IReadOnlyList<SubtitleCut> cuts, IReadOnlyList<SubtitleCut> shown)
    {
        var f = new bool[cuts.Count];
        var j = 0;
        for (var i = 0; i < cuts.Count; i++)
        {
            Assert.Equal(cuts[i].Script, shown[j].Script);
            if (j + 1 < shown.Count && shown[j + 1].Script is null) { f[i] = true; j += 2; }
            else j++;
        }
        Assert.Equal(shown.Count, j);
        return f;
    }

    // 이어짐 길이(이 컷 포함 · 같은 문구로 이어진 컷 수)
    private static int RunLength(IReadOnlyList<SubtitleCut> cuts, int i)
    {
        var n = 1;
        for (var k = i; k > 0 && Shown(cuts[k - 1]) && Shown(cuts[k]) && FFmpegVideoStitchService.IsSameCaptionText(cuts[k - 1].Script, cuts[k].Script); k--) n++;
        return n;
    }

    // ───────────── 1. 사진 스토리 컷(1.5초) 3 · 4컷 이어짐 — 이어진 길이로 판정 · 이어짐 뒤에만 쉼 ─────────────

    [Theory]
    [InlineData(3)]
    [InlineData(4)]
    public void PhotoCutRun_ThreeOrFourCuts_SummedRun_BreathAfterRunOnly(int n)
    {
        var breath = PhotoStoryComposer.CfCaptionBreathSec;
        var a = P2Captions[0];
        var balanced = FFmpegVideoStitchService.BalanceCaptionLines(a);
        Assert.NotEqual(a, balanced);                                                                         // 줄 나눔만 다른 같은 문구
        Assert.True(FFmpegVideoStitchService.IsSameCaptionText(a, balanced));
        var list = new List<SubtitleCut>();
        for (var k = 0; k < n; k++) list.Add(new SubtitleCut(1.5, k % 2 == 0 ? a : balanced));
        list.Add(new SubtitleCut(1.5, P2Captions[4]));                                                        // 16자 단독 1.5초 = 쉼 생략(60차)
        list.Add(new SubtitleCut(1.5, Short));
        var cuts = list.ToArray();

        var shown = FFmpegVideoStitchService.ApplyCaptionBreath(cuts, breath);
        var s = Spans(SubtitleGeneratorService.BuildSrt(shown));
        _output.WriteLine("run " + n.ToString(Inv) + " · chars " + Chars(a).ToString(Inv) + " · run cps " + (Chars(a) / (n * 1.5 - breath)).ToString("0.00", Inv) + " · gaps " + Join(Gaps(s)));
        var expected = new List<SubtitleCut>(cuts.Take(n - 1)) { cuts[n - 1] with { DurationSec = 1.5 - breath }, new(breath, null), cuts[n], cuts[n + 1] };
        Assert.Equal(expected, shown);
        Assert.Equal(SixtyFirst(cuts, breath), shown);                                                        // 사진 컷 범위 = 61차와 같은 결과
        Assert.Equal(cuts.Sum(c => c.DurationSec), shown.Sum(c => c.DurationSec), 9);
        Assert.Equal(Enumerable.Repeat(0.0, n - 1).Append(breath).Append(0.0), Gaps(s));

        var ev = Events(FFmpegVideoStitchService.BuildKineticAss(shown, "x"));
        _output.WriteLine(string.Join(" | ", ev.Select(e => e.S + "-" + e.E + " " + e.Tag)));
        Assert.Equal(n + 2, ev.Length);
        Assert.Equal(FFmpegVideoStitchService.KineticOverrideTag(), ev[0].Tag);                               // 이어짐 첫 자막 = 등장만(퇴장 없음)
        for (var k = 1; k < n - 1; k++) Assert.Equal(FFmpegVideoStitchService.KineticHoldTag(fadeOut: false), ev[k].Tag);
        Assert.Equal(FFmpegVideoStitchService.KineticHoldTag(fadeOut: true), ev[n - 1].Tag);                  // 이어짐 끝 = 퇴장 페이드
        Assert.Equal(FFmpegVideoStitchService.FormatAssTime(n * 1.5 - breath), ev[n - 1].E);
        Assert.Equal(FFmpegVideoStitchService.FormatAssTime(n * 1.5), ev[n].S);
    }

    // ───────────── 2. 꼬리 컷이 최소 표시 길이보다 짧아도 이어진 길이가 충분하면 쉼 ─────────────

    [Fact]
    public void RunTailShorterThanMinShow_RunLongEnough_BreathAfterRun()
    {
        var breath = PhotoStoryComposer.CfCaptionBreathSec;
        var a = P2Captions[0];
        // 61차 테스트의 꼬리 사례(2.0 + 0.9초) — 61차 = 쉼 생략(0.65 < 1.0), 62차 = 이어진 2.65초로 판정
        SubtitleCut[] two = [new(2.0, a), new(0.9, a), new(1.5, Short)];
        // 3컷 이어짐(0.6 × 3) — 꼬리 0.35초 · 이어진 1.55초 = 18 ÷ 1.55 = 11.61자/초
        SubtitleCut[] three = [new(0.6, a), new(0.6, a), new(0.6, a), new(1.5, Short)];
        foreach (var (tag, cuts, runEnd) in new[] { ("two", two, 2.9), ("three", three, 1.8) })
        {
            Assert.Same(cuts, SixtyFirst(cuts, breath));                                                      // 61차 = 쉼 0곳
            var shown = FFmpegVideoStitchService.ApplyCaptionBreath(cuts, breath);
            var s = Spans(SubtitleGeneratorService.BuildSrt(shown));
            var ev = Events(FFmpegVideoStitchService.BuildKineticAss(shown, "x"));
            _output.WriteLine(tag + " · shown " + shown.Count.ToString(Inv) + " · gaps " + Join(Gaps(s)) + " · " + string.Join(" | ", ev.Select(e => e.S + "-" + e.E + " " + e.Tag)));
            var last = cuts.Length - 2;
            var expected = new List<SubtitleCut>(cuts.Take(last)) { cuts[last] with { DurationSec = cuts[last].DurationSec - breath }, new(breath, null), cuts[^1] };
            Assert.Equal(expected, shown);
            Assert.Equal(cuts.Sum(c => c.DurationSec), shown.Sum(c => c.DurationSec), 9);
            Assert.Equal(breath, Gaps(s)[^1]);
            Assert.Equal(FFmpegVideoStitchService.KineticHoldTag(fadeOut: true), ev[last].Tag);              // 쉼 직전 = 퇴장 페이드(이어진 길이 ≥ 1.0)
            Assert.Equal(FFmpegVideoStitchService.FormatAssTime(runEnd - breath), ev[last].E);
            Assert.Equal(FFmpegVideoStitchService.FormatAssTime(runEnd), ev[last + 1].S);                     // 다음 자막 = 컷 경계
        }
    }

    // ───────────── 3. 꼬리 컷 하한 = 퇴장 페이드 길이(0.15초) ─────────────

    [Fact]
    public void HoldTailFloor_PinnedToExitFadeLength()
    {
        Assert.Equal(HoldTailFloor, FFmpegVideoStitchService.CaptionBreathHoldTailMinSec);
        Assert.Equal(0.15, FFmpegVideoStitchService.CaptionBreathHoldTailMinSec, 12);
        Assert.True(FFmpegVideoStitchService.CaptionBreathHoldTailMinSec < FFmpegVideoStitchService.CaptionBreathMinShowSec);
        Assert.Equal(FFmpegVideoStitchService.KineticFadeOutMinSec, FFmpegVideoStitchService.CaptionBreathMinShowSec);   // 이어진 길이 하한 = 퇴장 페이드를 거는 길이
    }

    [Theory]
    [InlineData(0.2, false)]    // 쉼 뒤 음수
    [InlineData(0.25, false)]   // 쉼 뒤 0
    [InlineData(0.39, false)]   // 0.14 < 0.15
    [InlineData(0.4, true)]     // 0.15 = 하한(포함)
    public void RunTailFloor_IsExitFadeLength(double tail, bool breathes)
    {
        var breath = PhotoStoryComposer.CfCaptionBreathSec;
        SubtitleCut[] cuts = [new(2.0, Short), new(tail, Short), new(1.5, P2Captions[1])];
        var shown = FFmpegVideoStitchService.ApplyCaptionBreath(cuts, breath);
        _output.WriteLine("tail " + tail.ToString("0.00", Inv) + " · after breath " + (tail - breath).ToString("R", Inv) + " · shown " + shown.Count.ToString(Inv));
        Assert.Equal(breathes, tail - breath >= HoldTailFloor);
        if (!breathes) { Assert.Same(cuts, shown); return; }
        Assert.Equal([cuts[0], cuts[1] with { DurationSec = tail - breath }, new(breath, null), cuts[2]], shown);
        var ev = Events(FFmpegVideoStitchService.BuildKineticAss(shown, "x"));
        Assert.Equal(FFmpegVideoStitchService.KineticFadeOutMs, FadeOutMs(ev[1].Tag));                       // 꼬리 이벤트가 퇴장 페이드 길이를 다 담는다
    }

    // ───────────── 4. 이어진 길이가 짧거나 · 빠르거나 · 빈 컷으로 끊기면 쉼 생략 유지 ─────────────

    [Fact]
    public void RunTooShortTooFastOrBroken_StillSkipsBreath()
    {
        var breath = PhotoStoryComposer.CfCaptionBreathSec;
        var a = P2Captions[0];
        // 이어진 0.5 + 0.6 − 0.25 = 0.85초 < 최소 표시 1.0초
        SubtitleCut[] shortRun = [new(0.5, Short), new(0.6, Short), new(1.5, P2Captions[1])];
        // 18자 · 0.5 + 0.5 + 0.6 − 0.25 = 1.35초 → 13.33자/초 > 12
        SubtitleCut[] fastRun = [new(0.5, a), new(0.5, a), new(0.6, a), new(1.5, Short)];
        // 빈 컷이 끼면 이어짐이 아님 → 뒤 2컷만 0.6 + 0.6 − 0.25 = 0.95초 < 1.0(끊김이 없다면 1.55초로 쉼)
        SubtitleCut[] broken = [new(0.6, a), new(0.6, ""), new(0.6, a), new(0.6, a), new(1.5, Short)];
        Assert.False(FFmpegVideoStitchService.FitsCaptionReadingSpeed(a, 1.6 - breath));
        Assert.True(FFmpegVideoStitchService.FitsCaptionReadingSpeed(a, 1.8 - breath));
        foreach (var (tag, cuts) in new[] { ("short", shortRun), ("fast", fastRun), ("broken", broken) })
        {
            var shown = FFmpegVideoStitchService.ApplyCaptionBreath(cuts, breath);
            _output.WriteLine(tag + " · shown " + shown.Count.ToString(Inv));
            Assert.Same(cuts, shown);
        }
    }

    // ───────────── 5. 무작위 묶음 — 판정 = 오라클 · 61차와 다른 곳은 이어짐 짧은 꼬리뿐 · 쉼 직전 자막은 늘 퇴장 페이드 ─────────────

    private static SubtitleCut[] RandomCuts(Random rng, double[] grid)
    {
        string[] pool = [Short, P2Captions[0], P2Captions[2], P2Captions[4], Latin, "PLC 정밀 제어", ""];
        var balanced = FFmpegVideoStitchService.BalanceCaptionLines(P2Captions[0]);
        var list = new List<SubtitleCut>();
        var groups = rng.Next(2, 8);
        for (var g = 0; g < groups; g++)
        {
            var cap = pool[rng.Next(pool.Length)];
            var len = cap.Length == 0 ? 1 : rng.Next(1, 5);
            for (var k = 0; k < len; k++)
                list.Add(new SubtitleCut(grid[rng.Next(grid.Length)], ReferenceEquals(cap, P2Captions[0]) && k % 2 == 1 ? balanced : cap));
        }
        return list.ToArray();
    }

    private static (int Sets, int Breaths, int RunTailBreaths, int Added, int AddedRun3) SweepOnce(Random rng, double[] grid, int sets, double breath)
    {
        int breaths = 0, runTail = 0, added = 0, added3 = 0;
        for (var t = 0; t < sets; t++)
        {
            var cuts = RandomCuts(rng, grid);
            var shown = FFmpegVideoStitchService.ApplyCaptionBreath(cuts, breath);
            var expected = Expected62(cuts, breath, out var flags);
            if (ReferenceEquals(expected, cuts)) Assert.Same(cuts, shown);
            else Assert.Equal(expected, shown);
            Assert.Equal(flags, BreathedAt(cuts, shown));
            Assert.Equal(cuts.Sum(c => c.DurationSec), shown.Sum(c => c.DurationSec), 9);
            Assert.Equal(Spans(SubtitleGeneratorService.BuildSrt(cuts)).Select(x => x.Start), Spans(SubtitleGeneratorService.BuildSrt(shown)).Select(x => x.Start));   // 자막 시작 불변

            // 61차와 다른 곳: 62차가 쉼을 더한 곳만 · 모두 이어짐(2컷 이상) 꼬리 컷이 최소 표시 길이 미만
            var old = BreathedAt(cuts, SixtyFirst(cuts, breath));
            for (var i = 0; i < cuts.Length; i++)
            {
                if (flags[i]) { breaths++; if (RunLength(cuts, i) >= 2) runTail++; }
                if (old[i] == flags[i]) continue;
                Assert.True(flags[i] && !old[i], "62차가 쉼을 뺀 곳 " + i.ToString(Inv));
                Assert.True(RunLength(cuts, i) >= 2 && cuts[i].DurationSec - breath < MinShow, "다른 이유로 바뀐 곳 " + i.ToString(Inv));
                added++;
                if (RunLength(cuts, i) >= 3) added3++;
            }

            // 모션 자막: 쉼 직전 이벤트는 늘 퇴장 페이드
            var ev = Events(FFmpegVideoStitchService.BuildKineticAss(shown, "x"));
            var e = 0;
            for (var k = 0; k < shown.Count; k++)
            {
                if (!Shown(shown[k])) continue;
                if (k + 1 < shown.Count && shown[k + 1].Script is null) Assert.Equal(FFmpegVideoStitchService.KineticFadeOutMs, FadeOutMs(ev[e].Tag));
                e++;
            }
            Assert.Equal(ev.Length, e);
        }
        return (sets, breaths, runTail, added, added3);
    }

    [Fact]
    public void Sweep_DecisionEqualsOracle_OnlyShortRunTailsChange_BreathAlwaysAfterExitFade()
    {
        var breath = PhotoStoryComposer.CfCaptionBreathSec;
        double[] anyGrid = [0.2, 0.35, 0.4, 0.6, 0.9, 1.2, 1.25, 1.5, 2.0, 2.5];
        var r = SweepOnce(new Random(62), anyGrid, 3000, breath);
        _output.WriteLine("any-length sets " + r.Sets.ToString(Inv) + " · breaths " + r.Breaths.ToString(Inv) + " · after runs " + r.RunTailBreaths.ToString(Inv) + " · added vs 61st " + r.Added.ToString(Inv) + " (3+ cut runs " + r.AddedRun3.ToString(Inv) + ")");
        Assert.True(r.Added > 0);                                                                             // 양성 대조: 62차가 바꾼 곳이 실제로 있다
        Assert.True(r.AddedRun3 > 0);                                                                         // 3컷 이상 이어짐에서도
    }

    // ───────────── 6. 사진 스토리 범위(1.5~4.5초) — 61차와 같은 결과 ─────────────

    private static string[] AllSentenceCaptions()
    {
        var caps = new string[9];
        for (var i = 0; i < caps.Length; i++) caps[i] = i % 2 == 0 ? P2Captions[i / 2] : MoreSentences[i / 2];
        return caps;
    }

    private static readonly string[] RunCaptions = [P2Captions[0], P2Captions[0], P2Captions[0], P2Captions[1], P2Captions[1], P2Captions[1], P2Captions[4], P2Captions[4], P2Captions[4]];

    private static (PhotoStoryProject Project, SubtitleCut[] Cuts) TrustStory(string[] caps, Func<int, string>? image = null)
    {
        var plan = PhotoStoryComposer.ArrangeRhythm(caps.Length, PhotoStoryStylePreset.CorporateTrust, 15);
        var p = new PhotoStoryProject { Title = "신뢰", BrandOutro = false, AutoColorHarmonize = false, TargetSeconds = 15 };
        for (var i = 0; i < caps.Length; i++) p.Cards.Add(new PhotoStoryCard { ImagePath = image?.Invoke(i) ?? "p62_" + i.ToString(Inv) + ".jpg", Caption = caps[i] });
        PhotoStoryStylePresets.Apply(p, PhotoStoryStylePreset.CorporateTrust);
        PhotoStoryComposer.ApplyRhythm(p.Cards, plan);
        return (p, plan.DurationsSec.Select((d, i) => new SubtitleCut(d, caps[i])).ToArray());
    }

    [Fact]
    public void PhotoStoryRange_SweepAndShapes_EqualSixtyFirstRule()
    {
        var breath = PhotoStoryComposer.CfCaptionBreathSec;
        double[] photoGrid = [PhotoStoryComposer.MinCutSec, 1.7, 2.0, 2.5, 3.0, PhotoStoryComposer.MaxCutSec];
        var r = SweepOnce(new Random(6200), photoGrid, 2000, breath);
        _output.WriteLine("photo-range sets " + r.Sets.ToString(Inv) + " · breaths " + r.Breaths.ToString(Inv) + " · after runs " + r.RunTailBreaths.ToString(Inv) + " · added vs 61st " + r.Added.ToString(Inv));
        Assert.Equal(0, r.Added);                                                                             // 사진 컷 범위 = 61차와 같다
        Assert.True(r.RunTailBreaths > 0);                                                                    // 양성 대조: 이어짐 뒤 쉼이 실제로 판정됐다

        var trustRuns = TrustStory(RunCaptions).Cuts;
        Assert.All(trustRuns, c => Assert.Equal(1.5, c.DurationSec));
        var sets = new (string Tag, SubtitleCut[] Cuts)[]
        {
            ("p1", P1Durations.Select((d, i) => new SubtitleCut(d, P1Captions[i])).ToArray()),
            ("r2", P1Durations.Select((d, i) => new SubtitleCut(d, R2Captions[i])).ToArray()),
            ("trust9-sentence", TrustStory(AllSentenceCaptions()).Cuts),
            ("trust9-runs-of-3", trustRuns),
        };
        foreach (var (tag, cuts) in sets)
        {
            var old = SixtyFirst(cuts, breath);
            var now = FFmpegVideoStitchService.ApplyCaptionBreath(cuts, breath);
            _output.WriteLine(tag + " · 61st " + old.Count.ToString(Inv) + " · 62nd " + now.Count.ToString(Inv));
            Assert.Equal(old, now);
            if (ReferenceEquals(old, cuts)) Assert.Same(cuts, now);
        }
        Assert.Equal(11, FFmpegVideoStitchService.ApplyCaptionBreath(trustRuns, breath).Count);              // 이어짐 3개 중 앞 2개 뒤에만 쉼
    }

    // ───────────── 7. 렌더 결선 — 🏢 + 🎯 15초 · 3컷 이어짐 × 3 ─────────────

    private static FfmpegRunner Recorder(List<string[]> calls) => (_, args, _) =>
    {
        var a = args.ToArray();
        lock (calls) calls.Add(a);
        File.WriteAllText(a[^1], "out");
        return Task.FromResult(true);
    };

    private static Func<BrandOutro?, FFmpegVideoStitchService> Stitcher(FfmpegRunner runner)
        => outro => new FFmpegVideoStitchService(() => "ffmpeg", runner, (_, _, _) => Task.FromResult<StitchProbe?>(new StitchProbe(1920, 1080, HasAudio: false, Fps: 24)))
        {
            StreamSpecProber = static (_, _, _) => Task.FromResult<StitchStreamSpec?>(new StitchStreamSpec("h264", "yuv420p", null, 0, 0)),
            DurationProber = static (_, _, _) => Task.FromResult<double?>(null),
            BrandOutroProvider = () => outro, OutroFontResolver = static () => null, SubtitleFontResolver = static () => null,
            SubtitlePostProcessorOverride = new SubtitlePostProcessor(Path.Combine(Path.GetTempPath(), "pfs_no_dict_" + Guid.NewGuid().ToString("N") + ".json")),
        };

    private static bool IsMix(string[] a) => a[^1].EndsWith(FFmpegVideoStitchService.BgmTempSuffix, StringComparison.Ordinal) || a[^1].EndsWith(FFmpegVideoStitchService.BgmAudioTempSuffix, StringComparison.Ordinal);
    private static string Graph(string[] a) => a[Array.IndexOf(a, "-filter_complex") + 1];

    private async Task<(string Srt, string Mix)> RenderAsync(PhotoStoryProject project, string sub)
    {
        var calls = new List<string[]>();
        var runner = Recorder(calls);
        var output = Path.Combine(_dir, sub, "b_full.mp4");
        var r = await new PhotoStoryService(() => "ffmpeg", runner, Stitcher(runner)).RenderAsync(project, output, new StitchBgm(Media("bgm_" + sub + ".wav"), 40), null);
        Assert.True(r.Ok, r.Message);
        return (File.ReadAllText(Path.ChangeExtension(output, ".srt")), Graph(Assert.Single(calls, IsMix)));
    }

    [Fact]
    public async Task Render_Trust15_ThreeCardRuns_BreathAfterEachRun_DuckGraphUnchanged()
    {
        var on = TrustStory(RunCaptions, i => Media("u" + i.ToString(Inv) + ".jpg")).Project;
        var off = TrustStory(RunCaptions, i => Media("v" + i.ToString(Inv) + ".jpg")).Project;
        off.TargetSeconds = 0;
        Assert.Equal(PhotoStoryComposer.CfCaptionBreathSec, PhotoStoryComposer.CaptionBreathSecFor(on));
        Assert.Equal(0.0, PhotoStoryComposer.CaptionBreathSecFor(off));

        var a = await RenderAsync(on, "on");
        var b = await RenderAsync(off, "off");
        var s = Spans(a.Srt);
        var t = Spans(b.Srt);
        _output.WriteLine("target 15: " + string.Join(" | ", s.Select(x => x.Start.ToString("0.000", Inv) + "-" + x.End.ToString("0.000", Inv))) + " · gaps " + Join(Gaps(s)));
        Assert.Equal(9, s.Count);
        Assert.Equal(t.Select(x => x.Start), s.Select(x => x.Start));                                         // 시작(컷 경계) 그대로
        var bb = PhotoStoryComposer.CfCaptionBreathSec;
        Assert.Equal(new[] { 0.0, 0.0, bb, 0.0, 0.0, bb, 0.0, 0.0 }, Gaps(s));                                // 이어짐 3개 — 앞 2개 뒤에만 쉼
        Assert.Equal(new double[8], Gaps(t));
        Assert.Contains("volume='1-", a.Mix);
        Assert.Equal(b.Mix, a.Mix);                                                                           // 덕킹 그래프 바이트 동일
    }
}
