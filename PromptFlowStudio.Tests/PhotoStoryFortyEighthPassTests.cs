using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using PromptFlowStudio.Services.Export;
using PromptFlowStudio.Services.Render;
using PromptFlowStudio.Services.Storyboard;
using Xunit;

namespace PromptFlowStudio.Tests;

/// <summary>
/// 💬 48차 — 숏폼 CF 자막 호흡(C축). 47차 원장 p1(15초 CF · 6컷 전부 자막)의 자막 사이 쉼이 5곳 전부 0.00초 — 자막이 컷마다 숨 없이 바뀌어 한 덩어리로 읽혔다.
/// 🎬 다이내믹 CF 토글 조합 + 본편 예상 ≤ 20초면, 다음 컷도 자막인 자막의 끝만 <see cref="PhotoStoryComposer.CfCaptionBreathSec"/> 당긴다
/// (시작 = 컷 경계 · 비트 스냅 그대로). SRT · ASS 만 바뀌고 BGM 덕킹 구간(컷 단위 자막 유무)은 그대로라 오디오는 바뀌지 않는다. p2(🏢) · p3(26초) · 다른 호출자 = 종전.
/// </summary>
[Trait("Category", "FastUnit")]
public sealed class PhotoStoryFortyEighthPassTests : IDisposable
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pfs_p48_" + Guid.NewGuid().ToString("N"));

    public PhotoStoryFortyEighthPassTests() => Directory.CreateDirectory(_dir);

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

    // 47차 원장 p1 실측 자막 길이(휩 팬 겹침 반영 · SRT 시작 차) — 6컷 전부 자막
    private static readonly double[] P1Durations = [2.50, 2.08, 2.58, 2.10, 1.52, 2.71];
    private static readonly string[] P1Captions = ["현장을 바꾸는 제어 기술", "PLC 정밀 제어", "안전한 전력 분배", "원터치 비상 정지", "모듈형 제어반 설계", "스마트 팩토리의 시작"];

    private static SubtitleCut[] P1Cuts() => P1Durations.Select((d, i) => new SubtitleCut(d, P1Captions[i])).ToArray();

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

    // ───────────── 1. 표시용 타임라인 규칙 ─────────────

    [Theory]
    [InlineData(0.0)]
    [InlineData(-0.25)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void ApplyCaptionBreath_ZeroOrInvalid_ReturnsSameReference(double breath)
    {
        var cuts = P1Cuts();
        Assert.Same(cuts, FFmpegVideoStitchService.ApplyCaptionBreath(cuts, breath));
        Assert.Equal(0.0, new FFmpegVideoStitchService().CaptionBreathSec);   // 다른 호출자(스토리보드 등) 기본 = 종전 타임라인
    }

    [Fact]
    public void ApplyCaptionBreath_P1_StartsKept_EachGapIsTheBreath_LastEndKept()
    {
        var plain = Spans(SubtitleGeneratorService.BuildSrt(P1Cuts()));
        var shown = FFmpegVideoStitchService.ApplyCaptionBreath(P1Cuts(), PhotoStoryComposer.CfCaptionBreathSec);
        var breathed = Spans(SubtitleGeneratorService.BuildSrt(shown));
        Assert.Equal(6, plain.Count);
        Assert.Equal(6, breathed.Count);
        for (var i = 0; i < 6; i++)
        {
            Assert.Equal(plain[i].Start, breathed[i].Start, 3);                       // 시작 = 컷 경계(비트 스냅) 그대로
            Assert.Equal(plain[i].Text, breathed[i].Text);
            if (i > 0) Assert.Equal(0.0, plain[i].Start - plain[i - 1].End, 3);       // 종전 = 쉼 0.00
        }
        for (var i = 1; i < 6; i++) Assert.Equal(PhotoStoryComposer.CfCaptionBreathSec, breathed[i].Start - breathed[i - 1].End, 3);
        Assert.Equal(plain[^1].End, breathed[^1].End, 3);                              // 마지막 자막(다음 자막 없음)은 그대로
        Assert.Equal(P1Durations.Sum(), shown.Sum(c => c.DurationSec), 9);           // 길이 합 불변
        Assert.Equal(11, shown.Count);                                                // 자막 6 + 쉼 5
    }

    [Fact]
    public void ApplyCaptionBreath_SkipsBeforeEmptyCut_TooShortCaption_AndLast()
    {
        SubtitleCut[] cuts =
        [
            new(2.5, "a"),     // 다음 컷 빈 자막 → 그대로
            new(2.5, ""),
            new(2.5, "b"),     // 다음 컷 자막 → 끝 당김
            new(1.2, "c"),     // 1.2 − 0.25 = 0.95 < 1.0 → 그대로(읽을 시간 · 퇴장 페이드 유지)
            new(2.0, "d"),     // 마지막 → 그대로
        ];
        var shown = FFmpegVideoStitchService.ApplyCaptionBreath(cuts, 0.25);
        Assert.Equal(6, shown.Count);
        Assert.Equal(new SubtitleCut(2.25, "b"), shown[2]);
        Assert.Equal(new SubtitleCut(0.25, null), shown[3]);
        Assert.Equal(cuts[3], shown[4]);
        Assert.Equal(cuts[4], shown[5]);
        Assert.Equal(cuts[0], shown[0]);
        // 줄일 자막이 하나도 없으면 같은 참조(SRT · ASS 바이트 동일)
        SubtitleCut[] none = [new(2.5, "a"), new(2.5, " "), new(1.1, "b"), new(2.0, "c")];
        Assert.Same(none, FFmpegVideoStitchService.ApplyCaptionBreath(none, 0.25));
        Assert.Equal(FFmpegVideoStitchService.KineticFadeOutMinSec, FFmpegVideoStitchService.CaptionBreathMinShowSec);
    }

    [Fact]
    public void KineticAss_WithBreath_SameStartsAndFadeOut_EndsBeforeNextStart()
    {
        var plain = FFmpegVideoStitchService.BuildKineticAss(P1Cuts(), "x");
        var breathed = FFmpegVideoStitchService.BuildKineticAss(FFmpegVideoStitchService.ApplyCaptionBreath(P1Cuts(), PhotoStoryComposer.CfCaptionBreathSec), "x");
        var re = new Regex(@"^Dialogue: 0,([0-9:.]+),([0-9:.]+),Default,,0,0,0,,(\{[^}]*\})", RegexOptions.Multiline);
        var a = re.Matches(plain).Select(m => (S: m.Groups[1].Value, E: m.Groups[2].Value, Tag: m.Groups[3].Value)).ToArray();
        var b = re.Matches(breathed).Select(m => (S: m.Groups[1].Value, E: m.Groups[2].Value, Tag: m.Groups[3].Value)).ToArray();
        Assert.Equal(6, a.Length);
        Assert.Equal(6, b.Length);
        Assert.Equal(a.Select(x => x.S), b.Select(x => x.S));                                         // 등장 시각 그대로
        Assert.All(b, x => Assert.Equal(FFmpegVideoStitchService.KineticOverrideTag(2.0), x.Tag));    // 줄인 자막도 ≥ 1초 → 퇴장 페이드 유지
        for (var i = 0; i < 5; i++) Assert.NotEqual(b[i].E, b[i + 1].S);                              // 다음 자막 등장 전에 퇴장
        Assert.Equal(a[^1].E, b[^1].E);
        Assert.Equal(plain[..plain.IndexOf("[Events]", StringComparison.Ordinal)], breathed[..breathed.IndexOf("[Events]", StringComparison.Ordinal)]);   // 머리말 · 스타일 동일
    }

    // ───────────── 2. 적용 범위(🎬 숏폼 CF 만) ─────────────

    private static PhotoStoryProject Project(PhotoStoryStylePreset preset, params double[] durations)
    {
        var p = new PhotoStoryProject();
        for (var i = 0; i < durations.Length; i++) p.Cards.Add(new PhotoStoryCard { ImagePath = "p48_" + i.ToString(Inv) + ".jpg", DurationSec = durations[i], Caption = "자막 " + i.ToString(Inv) });
        PhotoStoryStylePresets.Apply(p, preset);
        foreach (var c in p.Cards) c.MotionKey = "zoom_in";   // 휩 팬 겹침 없이 길이 합 = 본편 예상(경계 검사용 · 감지는 모션을 보지 않음)
        return p;
    }

    [Fact]
    public void CaptionBreathSecFor_ShortDynamicCfOnly_BoundaryAtTwentySeconds()
    {
        Assert.Equal(PhotoStoryComposer.CfCaptionBreathSec, PhotoStoryComposer.CaptionBreathSecFor(Project(PhotoStoryStylePreset.DynamicCf, 2.5, 2.08, 2.58, 2.25, 1.67, 2.71)));   // p1 형태
        Assert.Equal(PhotoStoryComposer.CfCaptionBreathSec, PhotoStoryComposer.CaptionBreathSecFor(Project(PhotoStoryStylePreset.DynamicCf, Enumerable.Repeat(2.5, 8).ToArray())));   // 20.00 = 포함
        var over = Enumerable.Repeat(2.5, 8).ToArray();
        over[0] = 2.51;                                                                                                                                                                 // 20.01 = 제외
        Assert.Equal(0.0, PhotoStoryComposer.CaptionBreathSecFor(Project(PhotoStoryStylePreset.DynamicCf, over)));
        Assert.Equal(0.0, PhotoStoryComposer.CaptionBreathSecFor(Project(PhotoStoryStylePreset.DynamicCf, 3.04, 2.54, 3.17, 2.17, 2.33, 2.63, 2.5, 2.88, 3.63)));                      // p3 형태(26초)
        Assert.Equal(0.0, PhotoStoryComposer.CaptionBreathSecFor(Project(PhotoStoryStylePreset.CorporateTrust, 3.0, 3.0, 3.0, 2.5, 2.5)));                                             // p2(🏢)
        Assert.Equal(0.0, PhotoStoryComposer.CaptionBreathSecFor(Project(PhotoStoryStylePreset.MinimalOriginal, 2.5, 2.5, 2.5)));
        Assert.Equal(0.0, PhotoStoryComposer.CaptionBreathSecFor(new PhotoStoryProject()));                                                                                             // 카드 없음
        var custom = Project(PhotoStoryStylePreset.DynamicCf, 2.5, 2.5, 2.5);
        custom.HighlightBloom = false;                                                                                                                                                  // 토글 하나만 바꿔도 사용자 지정 = 종전
        Assert.Equal(PhotoStoryStylePreset.Custom, PhotoStoryStylePresets.Detect(custom));
        Assert.Equal(0.0, PhotoStoryComposer.CaptionBreathSecFor(custom));
    }

    // ───────────── 3. 렌더 결선 — SRT 쉼 · BGM 덕킹 그래프 불변 ─────────────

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

    private PhotoStoryProject RenderProject(bool dynamicCf)
    {
        var p = new PhotoStoryProject { Title = "숨", BrandOutro = false, AutoColorHarmonize = false };
        string[] caps = ["현장을 바꾸는 제어", "정밀 제어", "", "안전한 분배"];
        for (var i = 0; i < caps.Length; i++) p.Cards.Add(new PhotoStoryCard { ImagePath = Media("r" + i.ToString(Inv) + ".jpg"), DurationSec = 2.5, Caption = caps[i] });
        PhotoStoryStylePresets.Apply(p, PhotoStoryStylePreset.DynamicCf);
        foreach (var c in p.Cards) c.MotionKey = "zoom_in";
        if (!dynamicCf) p.HighlightBloom = false;   // 오디오와 무관한 룩 토글 하나 → 사용자 지정(호흡 0)
        return p;
    }

    [Fact]
    public async Task Render_ShortDynamicCf_SrtBreathes_DuckGraphUnchanged()
    {
        var bgm = Media("bgm.wav");
        async Task<(string Srt, string Mix, PhotoStoryResult R)> RunAsync(bool dynamicCf, string sub)
        {
            var calls = new List<string[]>();
            var runner = Recorder(calls);
            var output = Path.Combine(_dir, sub, "b_full.mp4");
            var r = await new PhotoStoryService(() => "ffmpeg", runner, Stitcher(runner)).RenderAsync(RenderProject(dynamicCf), output, new StitchBgm(bgm, 40), null);
            Assert.True(r.Ok, r.Message);
            return (File.ReadAllText(Path.ChangeExtension(output, ".srt")), Graph(Assert.Single(calls, IsMix)), r);
        }

        var on = await RunAsync(true, "on");
        var off = await RunAsync(false, "off");
        Assert.Equal(PhotoStoryComposer.CfCaptionBreathSec, PhotoStoryComposer.CaptionBreathSecFor(RenderProject(true)));
        Assert.Equal(0.0, PhotoStoryComposer.CaptionBreathSecFor(RenderProject(false)));

        var a = Spans(on.Srt);
        var b = Spans(off.Srt);
        Assert.Equal(3, a.Count);
        Assert.Equal(3, b.Count);
        Assert.Equal(b.Select(x => x.Start), a.Select(x => x.Start));                                  // 시작 그대로
        Assert.Equal(0.0, b[1].Start - b[0].End, 3);                                                   // 종전 = 0.00
        Assert.Equal(PhotoStoryComposer.CfCaptionBreathSec, a[1].Start - a[0].End, 3);                 // 이웃 자막 사이 쉼
        Assert.Equal(b[1].End, a[1].End, 3);                                                           // 다음 컷이 빈 자막 → 그대로
        Assert.Equal(b[2].End, a[2].End, 3);                                                           // 마지막 → 그대로

        Assert.Contains("volume='1-", on.Mix);                                                         // 덕킹 그래프가 실제로 있고
        Assert.Equal(off.Mix, on.Mix);                                                                 // 호흡 유무와 무관하게 바이트 동일(덕킹 = 컷 단위 자막 유무)
    }
}
