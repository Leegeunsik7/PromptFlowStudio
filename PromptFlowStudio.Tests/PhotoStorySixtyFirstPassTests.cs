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
/// 💬 61차 — 60차 읽기 속도 기준(<see cref="FFmpegVideoStitchService.FitsCaptionReadingSpeed"/>)이 🏢 기업 신뢰형 · 🎯 15초 · 9장(전 컷 1.5초)의
/// 문장형 자막(공백 제외 16~18자)에서 실제 쉼 0.25초를 빼는지 검증. 9장 전부 문장형이면 8곳 모두 쉼 생략(SRT · ASS = 쉼 0 과 바이트 동일),
/// 1.5초 컷 경계는 15자 유지 · 16자부터 생략. 경계 보완: 같은 문구가 컷을 넘어 이어지면(58 · 59차) 읽기 속도는 마지막 컷 길이가 아니라
/// 이어진 표시 길이 합으로 판정(종전: 2.75초 보이는 18자 자막도 마지막 컷 1.25초로 재서 쉼을 뺐다). 같은 문구 이웃이 없으면 60차와 같은 결과.
/// </summary>
[Trait("Category", "FastUnit")]
public sealed class PhotoStorySixtyFirstPassTests : IDisposable
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    // eval p2(🏢 클로즈업) 자막 5개 + 같은 톤 문장형 4개 — 9장 전부 문장형
    private static readonly string[] P2Captions = ["제어반 내부, 배선 한 줄까지 정리했습니다", "PLC 모듈은 확장을 고려해 배치했습니다", "차단기는 회로별로 나눠 점검이 쉽습니다", "접지 바는 동선을 따라 단단히 고정했습니다", "비상 정지 스위치는 손이 먼저 닿는 곳에"];
    private static readonly string[] MoreSentences = ["배선 덕트는 여유 공간까지 계산했습니다", "단자대 번호는 도면과 하나하나 맞췄습니다", "냉각 팬은 열이 모이는 쪽에 달았습니다", "출하 전에는 모든 회로를 직접 시험합니다"];
    private const string Short = "배선 정리";
    // 60차 테스트와 같은 eval p1 자막 길이 · p1 · r2 자막
    private static readonly double[] P1Durations = [2.50, 2.08, 2.58, 2.10, 1.52, 2.71];
    private static readonly string[] P1Captions = ["현장을 바꾸는 제어 기술", "PLC 정밀 제어", "안전한 전력 분배", "원터치 비상 정지", "모듈형 제어반 설계", "스마트 팩토리의 시작"];
    private static readonly string[] R2Captions = ["제어 기술이 현장을 바꿔요", "PLC로 정밀하게", "전력은 안전하게 나눠요", "비상 정지는 한 번에", "제어반은 모듈형으로", "스마트 팩토리, 여기서 시작"];

    private readonly ITestOutputHelper _output;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pfs_p61_" + Guid.NewGuid().ToString("N"));

    public PhotoStorySixtyFirstPassTests(ITestOutputHelper output)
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

    private static string[] AllSentenceCaptions()
    {
        var caps = new string[9];
        for (var i = 0; i < caps.Length; i++) caps[i] = i % 2 == 0 ? P2Captions[i / 2] : MoreSentences[i / 2];
        return caps;
    }

    // 🏢 + 🎯 15초 · 9장 — 60차 재현과 같은 조립(스타일 → 리듬 배치)
    private static (PhotoStoryProject Project, SubtitleCut[] Cuts, double Breath) TrustStory(string[] caps, Func<int, string>? image = null)
    {
        var plan = PhotoStoryComposer.ArrangeRhythm(caps.Length, PhotoStoryStylePreset.CorporateTrust, 15);
        var p = new PhotoStoryProject { Title = "신뢰", BrandOutro = false, AutoColorHarmonize = false, TargetSeconds = 15 };
        for (var i = 0; i < caps.Length; i++) p.Cards.Add(new PhotoStoryCard { ImagePath = image?.Invoke(i) ?? "p61_" + i.ToString(Inv) + ".jpg", Caption = caps[i] });
        PhotoStoryStylePresets.Apply(p, PhotoStoryStylePreset.CorporateTrust);
        PhotoStoryComposer.ApplyRhythm(p.Cards, plan);
        return (p, plan.DurationsSec.Select((d, i) => new SubtitleCut(d, caps[i])).ToArray(), PhotoStoryComposer.CaptionBreathSecFor(p));
    }

    // 60차 규칙 그대로(대조용) — 마지막 컷 길이에서 쉼을 뺀 읽기 속도로만 판정
    private static bool Shown(SubtitleCut c) => !string.IsNullOrWhiteSpace(c.Script) && c.DurationSec > 0 && double.IsFinite(c.DurationSec);

    private static IReadOnlyList<SubtitleCut> Sixtieth(IReadOnlyList<SubtitleCut> cuts, double breath)
    {
        var r = new List<SubtitleCut>();
        var any = false;
        for (var i = 0; i < cuts.Count; i++)
        {
            var c = cuts[i];
            var b = i + 1 < cuts.Count && Shown(c) && Shown(cuts[i + 1]) && !FFmpegVideoStitchService.IsSameCaptionText(c.Script, cuts[i + 1].Script)
                    && c.DurationSec - breath >= FFmpegVideoStitchService.CaptionBreathMinShowSec
                    && FFmpegVideoStitchService.FitsCaptionReadingSpeed(c.Script, c.DurationSec - breath);
            if (b) { r.Add(c with { DurationSec = c.DurationSec - breath }); r.Add(new SubtitleCut(breath, null)); any = true; }
            else r.Add(c);
        }
        return any ? r : cuts;
    }

    // ───────────── 1. 🏢 15초 · 9장 전부 문장형(16~18자) → 8곳 모두 쉼 생략 ─────────────

    [Fact]
    public void TrustStory9_AllSentenceCaptions_EveryBreathSkipped_SameAsNoBreath()
    {
        var caps = AllSentenceCaptions();
        var (p, cuts, breath) = TrustStory(caps);
        _output.WriteLine("plan durs " + Join(cuts.Select(c => c.DurationSec)) + " · detect " + PhotoStoryStylePresets.Detect(p) + " · breath " + breath.ToString("0.00", Inv));
        Assert.All(cuts, c => Assert.Equal(1.5, c.DurationSec));
        Assert.Equal(PhotoStoryStylePreset.CorporateTrust, PhotoStoryStylePresets.Detect(p));
        Assert.Equal(PhotoStoryComposer.CfCaptionBreathSec, breath);

        for (var i = 0; i < cuts.Length; i++)
        {
            var n = Chars(caps[i]);
            _output.WriteLine("cut " + i.ToString(Inv) + " chars " + n.ToString(Inv) + " cps full " + (n / 1.5).ToString("0.00", Inv) + " breathed " + (n / (1.5 - breath)).ToString("0.00", Inv));
            Assert.InRange(n, 16, 18);                                                                        // 문장형
            Assert.True(FFmpegVideoStitchService.FitsCaptionReadingSpeed(caps[i], 1.5));                      // 쉼 없이 상한 이내(18 ÷ 1.5 = 12.0)
            Assert.True(1.5 - breath >= FFmpegVideoStitchService.CaptionBreathMinShowSec);                    // 최소 표시 길이는 통과 — 생략 이유는 읽기 속도뿐
            Assert.False(FFmpegVideoStitchService.FitsCaptionReadingSpeed(caps[i], 1.5 - breath));            // 쉼 뒤 상한 초과
        }

        var shown = FFmpegVideoStitchService.ApplyCaptionBreath(cuts, breath);
        Assert.Same(cuts, shown);                                                                             // 8곳 모두 쉼 0 → 입력 그대로
        var srt = SubtitleGeneratorService.BuildSrt(shown);
        Assert.Equal(SubtitleGeneratorService.BuildSrt(cuts), srt);
        var a = Spans(srt);
        _output.WriteLine("spans " + a.Count.ToString(Inv) + " · gaps " + Join(Gaps(a)));
        Assert.Equal(9, a.Count);
        Assert.Equal(new double[8], Gaps(a));
        Assert.Equal(FFmpegVideoStitchService.BuildKineticAss(cuts, "x"), FFmpegVideoStitchService.BuildKineticAss(shown, "x"));
    }

    // ───────────── 2. 1.5초 컷 경계 — 15자 쉼 유지 · 16~18자 쉼 생략 ─────────────

    [Theory]
    [InlineData("출하 전 모든 회로를 직접 시험합니다", 15, true)]           // 15 ÷ 1.25 = 12.0 = 상한(포함)
    [InlineData("비상 정지 스위치는 손이 먼저 닿는 곳에", 16, false)]       // 12.8
    [InlineData("차단기는 회로별로 나눠 점검이 쉽습니다", 17, false)]       // 13.6
    [InlineData("제어반 내부, 배선 한 줄까지 정리했습니다", 18, false)]     // 14.4
    public void TrustCut1_5s_BreathKeptAt15Chars_SkippedFrom16(string caption, int chars, bool kept)
    {
        Assert.Equal(chars, Chars(caption));
        var breath = PhotoStoryComposer.CfCaptionBreathSec;
        SubtitleCut[] cuts = [new(1.5, caption), new(1.5, Short)];
        var shown = FFmpegVideoStitchService.ApplyCaptionBreath(cuts, breath);
        _output.WriteLine(chars.ToString(Inv) + " chars · breathed cps " + (chars / (1.5 - breath)).ToString("0.00", Inv) + " · shown " + shown.Count.ToString(Inv));
        Assert.True(FFmpegVideoStitchService.FitsCaptionReadingSpeed(caption, 1.5));
        SubtitleCut[] expected = kept ? [new(1.5 - breath, caption), new(breath, null), cuts[1]] : cuts;
        Assert.Equal(expected, shown);
        Assert.Equal(cuts.Sum(c => c.DurationSec), shown.Sum(c => c.DurationSec), 9);
    }

    // ───────────── 3. 경계 보완 — 같은 문구 이어짐은 이어진 표시 길이로 판정 ─────────────

    [Fact]
    public void SameCaptionRunAcrossCut_ReadingSpeedJudgedOnRun_BreathAfterRun()
    {
        var breath = PhotoStoryComposer.CfCaptionBreathSec;
        string a = P2Captions[0], b = P2Captions[4];
        SubtitleCut[] cuts = [new(1.5, a), new(1.5, a), new(1.5, b), new(1.5, Short)];
        Assert.False(FFmpegVideoStitchService.FitsCaptionReadingSpeed(a, 1.5 - breath));                     // 60차 판정(마지막 컷만) = 초과
        Assert.True(FFmpegVideoStitchService.FitsCaptionReadingSpeed(a, 3.0 - breath));                      // 이어진 표시 길이 2.75초 = 6.5자/초
        Assert.Same(cuts, Sixtieth(cuts, breath));                                                           // 60차 = 쉼 0곳

        var shown = FFmpegVideoStitchService.ApplyCaptionBreath(cuts, breath);
        var s = Spans(SubtitleGeneratorService.BuildSrt(shown));
        _output.WriteLine("shown " + shown.Count.ToString(Inv) + " · " + string.Join(" | ", s.Select(x => x.Start.ToString("0.000", Inv) + "-" + x.End.ToString("0.000", Inv))) + " · gaps " + Join(Gaps(s)));
        Assert.Equal([new(1.5, a), new(1.5 - breath, a), new(breath, null), new(1.5, b), new(1.5, Short)], shown);
        Assert.Equal(new[] { 0.0, breath, 0.0 }, Gaps(s));                                                    // 이어짐 뒤 쉼 · 16자 단독 문장 뒤 쉼 생략
        Assert.Equal(cuts.Sum(c => c.DurationSec), shown.Sum(c => c.DurationSec), 9);

        // 모션 자막: 이어짐 끝(2.75초)에서 퇴장 페이드 후 쉼 · 다음 자막은 3.0초(컷 경계)에 등장
        var ev = Regex.Matches(FFmpegVideoStitchService.BuildKineticAss(shown, "x"), @"^Dialogue: 0,([0-9:.]+),([0-9:.]+),Default,,0,0,0,,(\{[^}]*\})", RegexOptions.Multiline)
                      .Select(m => (S: m.Groups[1].Value, E: m.Groups[2].Value, Tag: m.Groups[3].Value)).ToArray();
        _output.WriteLine(string.Join(" | ", ev.Select(e => e.S + "-" + e.E + " " + e.Tag)));
        Assert.Equal(4, ev.Length);
        Assert.Equal(FFmpegVideoStitchService.FormatAssTime(3.0 - breath), ev[1].E);
        Assert.Equal(FFmpegVideoStitchService.KineticHoldTag(fadeOut: true), ev[1].Tag);
        Assert.Equal(FFmpegVideoStitchService.FormatAssTime(3.0), ev[2].S);
    }

    [Fact]
    public void SameCaptionRun_TooFastOrBroken_StillSkipsBreath()
    {
        var breath = PhotoStoryComposer.CfCaptionBreathSec;
        string a = P2Captions[0], b = P2Captions[4];
        // 이어져도 빠름: 0.4 + 1.3 − 0.25 = 1.45초 → 18 ÷ 1.45 = 12.41 > 12
        SubtitleCut[] fast = [new(0.4, a), new(1.3, a), new(1.5, b), new(1.5, Short)];
        Assert.True(1.3 - breath >= FFmpegVideoStitchService.CaptionBreathMinShowSec);
        Assert.False(FFmpegVideoStitchService.FitsCaptionReadingSpeed(a, 1.7 - breath));
        Assert.Same(fast, FFmpegVideoStitchService.ApplyCaptionBreath(fast, breath));
        // 빈 컷이 끼면 이어짐이 아님 → 뒤 자막 단독 1.5초로 판정
        SubtitleCut[] broken = [new(1.5, a), new(1.5, ""), new(1.5, a), new(1.5, b)];
        Assert.Same(broken, FFmpegVideoStitchService.ApplyCaptionBreath(broken, breath));
        // 이어짐 마지막 컷이 너무 짧으면 그대로 — 62차부터 꼬리 하한은 퇴장 페이드 길이(0.35 − 0.25 < 0.15 · 종전 사례 2.0 + 0.9초는 62차 테스트로 옮김)
        SubtitleCut[] tail = [new(2.0, a), new(0.35, a), new(1.5, Short)];
        Assert.Same(tail, FFmpegVideoStitchService.ApplyCaptionBreath(tail, breath));
    }

    [Fact]
    public void NoSameCaptionNeighbours_OrRunAlreadyFits_ResultEqualsSixtiethRule()
    {
        var breath = PhotoStoryComposer.CfCaptionBreathSec;
        var trust = TrustStory(AllSentenceCaptions()).Cuts;
        var alternating = Enumerable.Range(0, 9).Select(i => new SubtitleCut(1.5, i % 2 == 0 ? P2Captions[i / 2] : Short)).ToArray();
        var sets = new (string Tag, SubtitleCut[] Cuts)[]
        {
            ("p1", P1Durations.Select((d, i) => new SubtitleCut(d, P1Captions[i])).ToArray()),
            ("r2", P1Durations.Select((d, i) => new SubtitleCut(d, R2Captions[i])).ToArray()),
            ("trust9-sentence", trust),
            ("trust9-alternating", alternating),
            ("mixed", [new(1.5, P2Captions[0]), new(0, "x"), new(double.NaN, P2Captions[1]), new(1.5, ""), new(1.5, P2Captions[2]), new(2.0, Short), new(1.5, P2Captions[0])]),
            ("short-run", [new(1.5, Short), new(1.5, Short), new(1.5, "PLC 모듈"), new(1.5, "회로 분리")]),
        };
        foreach (var (tag, cuts) in sets)
        {
            var old = Sixtieth(cuts, breath);
            var now = FFmpegVideoStitchService.ApplyCaptionBreath(cuts, breath);
            _output.WriteLine(tag + " · 60th " + old.Count.ToString(Inv) + " · 61st " + now.Count.ToString(Inv));
            Assert.Equal(old, now);
            Assert.Equal(SubtitleGeneratorService.BuildSrt(old), SubtitleGeneratorService.BuildSrt(now));
            if (ReferenceEquals(old, cuts)) Assert.Same(cuts, now);
        }
    }

    // ───────────── 4. 렌더 결선 — 🏢 + 🎯 15초 SRT · 덕킹 그래프 ─────────────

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
    public async Task Render_Trust15_NineSentenceCards_SrtAndDuckGraphEqualNoBreath()
    {
        var caps = AllSentenceCaptions();
        var on = TrustStory(caps, i => Media("s" + i.ToString(Inv) + ".jpg")).Project;
        var off = TrustStory(caps, i => Media("t" + i.ToString(Inv) + ".jpg")).Project;
        off.TargetSeconds = 0;
        Assert.Equal(PhotoStoryComposer.CfCaptionBreathSec, PhotoStoryComposer.CaptionBreathSecFor(on));
        Assert.Equal(0.0, PhotoStoryComposer.CaptionBreathSecFor(off));
        Assert.All(on.Cards, c => Assert.Equal(1.5, c.DurationSec));

        var a = await RenderAsync(on, "on");
        var b = await RenderAsync(off, "off");
        var s = Spans(a.Srt);
        _output.WriteLine("target 15: " + string.Join(" | ", s.Select(x => x.Start.ToString("0.000", Inv) + "-" + x.End.ToString("0.000", Inv))) + " · gaps " + Join(Gaps(s)));
        Assert.Equal(9, s.Count);
        Assert.Equal(new double[8], Gaps(s));                                                                 // 8곳 모두 쉼 생략
        Assert.Equal(b.Srt, a.Srt);                                                                           // SRT = 쉼 0(목표 미지정) 바이트 동일
        Assert.Contains("volume='1-", a.Mix);
        Assert.Equal(b.Mix, a.Mix);                                                                           // 덕킹 그래프 바이트 동일
    }

    [Fact]
    public async Task Render_Trust15_SameCaptionRun_BreathAfterRunOnly()
    {
        PhotoStoryProject Project(double target, string prefix)
        {
            var p = new PhotoStoryProject { Title = "이어짐", BrandOutro = false, AutoColorHarmonize = false, TargetSeconds = target };
            string[] caps = [P2Captions[0], P2Captions[0], P2Captions[4], Short];
            for (var i = 0; i < caps.Length; i++) p.Cards.Add(new PhotoStoryCard { ImagePath = Media(prefix + i.ToString(Inv) + ".jpg"), DurationSec = 1.5, Caption = caps[i] });
            PhotoStoryStylePresets.Apply(p, PhotoStoryStylePreset.CorporateTrust);
            foreach (var c in p.Cards) c.MotionKey = "zoom_in";
            return p;
        }

        var on = await RenderAsync(Project(15, "u"), "run_on");
        var off = await RenderAsync(Project(0, "v"), "run_off");
        var a = Spans(on.Srt);
        var b = Spans(off.Srt);
        _output.WriteLine("target 15: " + string.Join(" | ", a.Select(x => x.Start.ToString("0.000", Inv) + "-" + x.End.ToString("0.000", Inv))) + " · gaps " + Join(Gaps(a)));
        Assert.Equal(4, a.Count);
        Assert.Equal(b.Select(x => x.Start), a.Select(x => x.Start));                                         // 시작(컷 경계) 그대로
        Assert.Equal(new[] { 0.0, 0.0, 0.0 }, Gaps(b));
        Assert.Equal(new[] { 0.0, PhotoStoryComposer.CfCaptionBreathSec, 0.0 }, Gaps(a));                     // 이어짐 뒤만 쉼
        Assert.Equal(off.Mix, on.Mix);                                                                        // 덕킹 그래프 바이트 동일
    }
}
