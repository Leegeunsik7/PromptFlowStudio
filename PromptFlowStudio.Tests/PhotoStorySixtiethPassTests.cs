using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using PromptFlowStudio.Services.Export;
using PromptFlowStudio.Services.Localization.Dubbing;
using PromptFlowStudio.Services.Render;
using Xunit;
using Xunit.Abstractions;

namespace PromptFlowStudio.Tests;

/// <summary>
/// 💬 60차 — 자막 호흡 vs 읽기 속도(프롬프트 톤 축). 57차부터 🎯 목표 길이 숏폼은 톤과 무관하게 연속 자막 사이 쉼 0.25초를 두는데,
/// 🏢 신뢰 톤 요청("차분하게 디테일을 따라가는")의 문장형 자막(eval p2 16~18자)이 15초 목표 · 9장(전 컷 1.5초)에 오면 쉼이 표시 시간을 1.25초로 깎아
/// 읽기 속도가 한국어 상한 12자/초를 넘는다(실측: 쉼 없이 12.00 → 쉼 뒤 14.40). 줄인 길이에서 상한을 넘는 자막만 쉼 생략 —
/// 짧은 임팩트 자막(eval p1 · r2 — 쉼 뒤 최대 6.30 · 7.09)은 종전 그대로, SRT/ASS 만 바뀌고 BGM 덕킹 그래프는 바이트 동일.
/// </summary>
[Trait("Category", "FastUnit")]
public sealed class PhotoStorySixtiethPassTests : IDisposable
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    // eval p2(🏢 클로즈업) 자막 5개 — 문장형(공백 제외 18 · 18 · 17 · 18 · 16자)
    private static readonly string[] P2Captions = ["제어반 내부, 배선 한 줄까지 정리했습니다", "PLC 모듈은 확장을 고려해 배치했습니다", "차단기는 회로별로 나눠 점검이 쉽습니다", "접지 바는 동선을 따라 단단히 고정했습니다", "비상 정지 스위치는 손이 먼저 닿는 곳에"];
    private static readonly string[] ShortCaptions = ["배선 정리", "PLC 모듈", "회로 분리", "접지 고정"];
    // eval p1 실측 자막 길이(48차 테스트와 같은 값) · p1 자막 · r2 반말 자막(eval 재렌더와 같은 문구)
    private static readonly double[] P1Durations = [2.50, 2.08, 2.58, 2.10, 1.52, 2.71];
    private static readonly string[] P1Captions = ["현장을 바꾸는 제어 기술", "PLC 정밀 제어", "안전한 전력 분배", "원터치 비상 정지", "모듈형 제어반 설계", "스마트 팩토리의 시작"];
    private static readonly string[] R2Captions = ["제어 기술이 현장을 바꿔요", "PLC로 정밀하게", "전력은 안전하게 나눠요", "비상 정지는 한 번에", "제어반은 모듈형으로", "스마트 팩토리, 여기서 시작"];

    private readonly ITestOutputHelper _output;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pfs_p60_" + Guid.NewGuid().ToString("N"));

    public PhotoStorySixtiethPassTests(ITestOutputHelper output)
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

    // 9장 · 🏢 · 🎯 15초 — 문장형(짝수 자리) · 짧은 자막(홀수 자리) 교차
    private static string[] TrustCaptions()
    {
        var caps = new string[9];
        for (var i = 0; i < caps.Length; i++) caps[i] = i % 2 == 0 ? P2Captions[i / 2] : ShortCaptions[i / 2];
        return caps;
    }

    private static (PhotoStoryProject Project, SubtitleCut[] Cuts, double Breath) TrustStory()
    {
        var plan = PhotoStoryComposer.ArrangeRhythm(9, PhotoStoryStylePreset.CorporateTrust, 15);
        var caps = TrustCaptions();
        var p = new PhotoStoryProject { TargetSeconds = 15 };
        for (var i = 0; i < caps.Length; i++) p.Cards.Add(new PhotoStoryCard { ImagePath = "p60_" + i.ToString(Inv) + ".jpg", Caption = caps[i] });
        PhotoStoryStylePresets.Apply(p, PhotoStoryStylePreset.CorporateTrust);
        PhotoStoryComposer.ApplyRhythm(p.Cards, plan);
        return (p, plan.DurationsSec.Select((d, i) => new SubtitleCut(d, caps[i])).ToArray(), PhotoStoryComposer.CaptionBreathSecFor(p));
    }

    // ───────────── 1. 상한 = 언어 카탈로그 값 ─────────────

    [Fact]
    public void ReadingSpeedLimits_MatchLanguageCatalog()
    {
        var ko = GlobalLanguageCatalog.Profile(DubLanguage.Ko);
        var en = GlobalLanguageCatalog.Profile(DubLanguage.En);
        _output.WriteLine("catalog ko MaxCps " + ko.MaxCps.ToString(Inv) + " · en MaxCps " + en.MaxCps.ToString(Inv) + " · en MaxLineChars " + en.MaxLineChars.ToString(Inv));
        Assert.Equal((float)FFmpegVideoStitchService.CaptionBreathMaxCpsHangul, ko.MaxCps);
        Assert.Equal((float)FFmpegVideoStitchService.CaptionBreathMaxCpsLatin, en.MaxCps);
        Assert.Equal(FFmpegVideoStitchService.KineticLatinLineChars, en.MaxLineChars);   // 라틴 1줄 상한도 같은 표
    }

    // ───────────── 2. 읽기 속도 판정(공백 · 줄바꿈 제외 · 한글 유무로 상한) ─────────────

    [Theory]
    [InlineData("가나다라마바사아자차카타파하가", 1.25, true)]       // 15자 ÷ 1.25 = 12.0 = 상한(포함)
    [InlineData("가나다라마바사아자차카타파하가나", 1.25, false)]   // 16자 = 12.8
    [InlineData("abcdefghijklmnopq", 1.0, true)]                     // 라틴 17
    [InlineData("abcdefghijklmnopqr", 1.0, false)]                   // 18
    [InlineData("PLC 정밀 제어", 0.5, false)]                        // 한글 섞임 → 12 · 7자 ÷ 0.5 = 14
    [InlineData("PLC 정밀 제어", 0.6, true)]                         // 11.7
    [InlineData("가나다\n라마 바", 0.5, true)]                       // 줄바꿈 · 공백 제외 6자 = 12.0
    [InlineData("", 1.0, true)]
    [InlineData(" \n ", 1.0, true)]
    [InlineData(null, 1.0, true)]
    [InlineData("가", 0.0, false)]
    [InlineData("가", -1.0, false)]
    [InlineData("가", double.NaN, false)]
    [InlineData("가", double.PositiveInfinity, false)]
    public void FitsCaptionReadingSpeed_Boundaries(string? script, double showSec, bool expected)
        => Assert.Equal(expected, FFmpegVideoStitchService.FitsCaptionReadingSpeed(script, showSec));

    // ───────────── 3. 재현 — 🏢 + 🎯 15초 · 9장 문장형 자막 ─────────────

    [Fact]
    public void TargetedTrustStory_SentenceCaptions_SkipBreath_ShortCaptionsKeepIt()
    {
        var (p, cuts, breath) = TrustStory();
        _output.WriteLine("plan durs " + Join(cuts.Select(c => c.DurationSec)) + " · detect " + PhotoStoryStylePresets.Detect(p) + " · main "
                          + PhotoStoryComposer.EstimateSeconds(p.Cards, brandOutro: false).ToString("0.00", Inv) + " · breath " + breath.ToString("0.00", Inv));
        Assert.All(cuts, c => Assert.Equal(1.5, c.DurationSec));                           // 15초 − 아웃트로 1.5 = 13.5 ÷ 9 = 최소 컷 1.5초
        Assert.Equal(PhotoStoryStylePreset.CorporateTrust, PhotoStoryStylePresets.Detect(p));
        Assert.Empty(PhotoStoryComposer.WhipCutIndices(p.Cards));
        Assert.Equal(13.5, PhotoStoryComposer.EstimateSeconds(p.Cards, brandOutro: false), 9);
        Assert.Equal(PhotoStoryComposer.CfCaptionBreathSec, breath);                        // 57차: 🎯 숏폼 = 톤 무관 쉼

        for (var i = 0; i < cuts.Length; i++)
        {
            var c = cuts[i];
            _output.WriteLine("cut " + i.ToString(Inv) + " chars " + Chars(c.Script!).ToString(Inv) + " cps full " + (Chars(c.Script!) / c.DurationSec).ToString("0.00", Inv)
                              + " breathed " + (Chars(c.Script!) / (c.DurationSec - breath)).ToString("0.00", Inv));
            Assert.True(FFmpegVideoStitchService.FitsCaptionReadingSpeed(c.Script, c.DurationSec));                  // 쉼 없이는 전부 상한 이내
            Assert.True(c.DurationSec - breath >= FFmpegVideoStitchService.CaptionBreathMinShowSec);                 // 59차까지의 조건은 전부 통과(종전 = 8곳 모두 쉼)
            Assert.Equal(i % 2 != 0, FFmpegVideoStitchService.FitsCaptionReadingSpeed(c.Script, c.DurationSec - breath));   // 문장형만 쉼 뒤 상한 초과
        }

        var plain = Spans(SubtitleGeneratorService.BuildSrt(cuts));
        var shown = FFmpegVideoStitchService.ApplyCaptionBreath(cuts, breath);
        var a = Spans(SubtitleGeneratorService.BuildSrt(shown));
        _output.WriteLine("shown " + shown.Count.ToString(Inv) + " · gaps " + Join(Gaps(a)));
        Assert.Equal(13, shown.Count);                                                      // 자막 9 + 쉼 4(짧은 자막 뒤만)
        Assert.Equal(9, a.Count);
        Assert.Equal(new[] { 0.0, 0.25, 0.0, 0.25, 0.0, 0.25, 0.0, 0.25 }, Gaps(a));
        Assert.Equal(plain.Select(x => x.Start), a.Select(x => x.Start));                   // 시작(컷 경계) 그대로
        Assert.Equal(cuts.Sum(c => c.DurationSec), shown.Sum(c => c.DurationSec), 9);       // 길이 합 불변
        for (var i = 0; i < 9; i += 2) Assert.Equal(plain[i].End, a[i].End, 3);              // 문장형 = 컷 끝까지 표시
    }

    [Fact]
    public void EveryBreathOverReadingSpeed_ReturnsSameReference()
    {
        SubtitleCut[] cuts = [new(1.5, P2Captions[0]), new(1.5, P2Captions[1]), new(1.5, P2Captions[2])];
        Assert.Same(cuts, FFmpegVideoStitchService.ApplyCaptionBreath(cuts, PhotoStoryComposer.CfCaptionBreathSec));   // SRT · ASS 바이트 = 쉼 0 과 동일
        SubtitleCut[] latin = [new(1.5, "Smart factory starts with one panel"), new(1.5, "next")];                     // 라틴 30자 ÷ 1.25 = 24 > 17
        Assert.Same(latin, FFmpegVideoStitchService.ApplyCaptionBreath(latin, PhotoStoryComposer.CfCaptionBreathSec));
    }

    // ───────────── 4. 짧은 임팩트 자막(eval p1 · r2) = 종전 ─────────────

    [Fact]
    public void EvalP1AndR2_ShortImpactCaptions_BreathUnchanged()
    {
        foreach (var (tag, caps) in new[] { ("p1", P1Captions), ("r2", R2Captions) })
        {
            var cuts = P1Durations.Select((d, i) => new SubtitleCut(d, caps[i])).ToArray();
            var shown = FFmpegVideoStitchService.ApplyCaptionBreath(cuts, PhotoStoryComposer.CfCaptionBreathSec);
            var a = Spans(SubtitleGeneratorService.BuildSrt(shown));
            var maxCps = cuts.Take(cuts.Length - 1).Max(c => Chars(c.Script!) / (c.DurationSec - PhotoStoryComposer.CfCaptionBreathSec));
            _output.WriteLine(tag + " shown " + shown.Count.ToString(Inv) + " gaps " + Join(Gaps(a)) + " · max breathed cps " + maxCps.ToString("0.00", Inv));
            Assert.Equal(11, shown.Count);                                                  // 자막 6 + 쉼 5(종전과 같음)
            for (var i = 0; i < 5; i++)
            {
                Assert.Equal(new SubtitleCut(cuts[i].DurationSec - PhotoStoryComposer.CfCaptionBreathSec, caps[i]), shown[2 * i]);
                Assert.Equal(new SubtitleCut(PhotoStoryComposer.CfCaptionBreathSec, null), shown[2 * i + 1]);
            }
            Assert.Equal(cuts[5], shown[10]);
        }
    }

    // ───────────── 5. 모션 자막 ASS — 쉼 생략 자막은 다음 자막까지 · 짧은 자막은 쉼 ─────────────

    [Fact]
    public void KineticAss_SentenceRunsToNextStart_ShortCaptionEndsBeforeIt()
    {
        var (_, cuts, breath) = TrustStory();
        var ass = FFmpegVideoStitchService.BuildKineticAss(FFmpegVideoStitchService.ApplyCaptionBreath(cuts, breath), "x");
        var ev = Regex.Matches(ass, @"^Dialogue: 0,([0-9:.]+),([0-9:.]+),Default,,0,0,0,,(\{[^}]*\})", RegexOptions.Multiline)
                      .Select(m => (S: m.Groups[1].Value, E: m.Groups[2].Value, Tag: m.Groups[3].Value)).ToArray();
        _output.WriteLine(string.Join(" | ", ev.Select(e => e.S + "-" + e.E)));
        Assert.Equal(9, ev.Length);
        for (var i = 0; i < 8; i++)
        {
            var nextStart = FFmpegVideoStitchService.FormatAssTime((i + 1) * 1.5);
            Assert.Equal(FFmpegVideoStitchService.FormatAssTime(i * 1.5), ev[i].S);
            Assert.Equal(i % 2 == 0 ? nextStart : FFmpegVideoStitchService.FormatAssTime((i + 1) * 1.5 - breath), ev[i].E);
            Assert.Equal(FFmpegVideoStitchService.KineticOverrideTag(1.25), ev[i].Tag);   // 1.5초 · 1.25초 모두 퇴장 페이드(≥ 1초)
        }
    }

    // ───────────── 6. 렌더 결선 — 🏢 + 🎯 SRT · 덕킹 그래프 불변 ─────────────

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

    private PhotoStoryProject RenderProject(double targetSeconds)
    {
        var p = new PhotoStoryProject { Title = "읽기", BrandOutro = false, AutoColorHarmonize = false, TargetSeconds = targetSeconds };
        string[] caps = [P2Captions[0], ShortCaptions[0], P2Captions[1], ShortCaptions[1]];
        for (var i = 0; i < caps.Length; i++) p.Cards.Add(new PhotoStoryCard { ImagePath = Media("r" + i.ToString(Inv) + ".jpg"), DurationSec = 1.5, Caption = caps[i] });
        PhotoStoryStylePresets.Apply(p, PhotoStoryStylePreset.CorporateTrust);
        foreach (var c in p.Cards) c.MotionKey = "zoom_in";
        return p;
    }

    [Fact]
    public async Task Render_TargetedTrust_SentenceSkipsBreath_DuckGraphUnchanged()
    {
        var bgm = Media("bgm.wav");
        async Task<(string Srt, string Mix)> RunAsync(double target, string sub)
        {
            var calls = new List<string[]>();
            var runner = Recorder(calls);
            var output = Path.Combine(_dir, sub, "b_full.mp4");
            var r = await new PhotoStoryService(() => "ffmpeg", runner, Stitcher(runner)).RenderAsync(RenderProject(target), output, new StitchBgm(bgm, 40), null);
            Assert.True(r.Ok, r.Message);
            return (File.ReadAllText(Path.ChangeExtension(output, ".srt")), Graph(Assert.Single(calls, IsMix)));
        }

        var on = await RunAsync(15, "on");
        var off = await RunAsync(0, "off");
        Assert.Equal(PhotoStoryComposer.CfCaptionBreathSec, PhotoStoryComposer.CaptionBreathSecFor(RenderProject(15)));
        Assert.Equal(0.0, PhotoStoryComposer.CaptionBreathSecFor(RenderProject(0)));

        var a = Spans(on.Srt);
        var b = Spans(off.Srt);
        _output.WriteLine("target 15: " + string.Join(" | ", a.Select(x => x.Start.ToString("0.000", Inv) + "-" + x.End.ToString("0.000", Inv))) + " · gaps " + Join(Gaps(a)));
        _output.WriteLine("target 0 : " + string.Join(" | ", b.Select(x => x.Start.ToString("0.000", Inv) + "-" + x.End.ToString("0.000", Inv))) + " · gaps " + Join(Gaps(b)));
        Assert.Equal(4, a.Count);
        Assert.Equal(4, b.Count);
        Assert.Equal(b.Select(x => x.Start), a.Select(x => x.Start));                     // 시작(컷 경계) 그대로
        Assert.Equal(new[] { 0.0, 0.0, 0.0 }, Gaps(b));                                    // 목표 미지정 🏢 = 종전 쉼 없음
        Assert.Equal(new[] { 0.0, PhotoStoryComposer.CfCaptionBreathSec, 0.0 }, Gaps(a));  // 문장형 뒤 = 쉼 생략 · 짧은 자막 뒤 = 쉼

        Assert.Contains("volume='1-", on.Mix);                                             // 덕킹 그래프가 실제로 있고
        Assert.Equal(off.Mix, on.Mix);                                                     // 바이트 동일 → 라우드니스 측정 입력 불변
    }
}
