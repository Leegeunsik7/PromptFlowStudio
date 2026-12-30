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
/// 💬 58차 — 자막 쉼 경계 방어(같은 문구 이어짐). 48차 자막 호흡은 '다음 컷도 자막'이면 끝을 0.25초 당기는데, 같은 문구를 두 컷에 걸쳐 둔 경우
/// (한 문장을 컷 경계 너머까지 유지)에도 당겨 같은 글자가 0.25초 꺼졌다 다시 뜬다. 같은 문구(공백 · 줄바꿈 차이만)면 쉼을 두지 않는다.
/// 점검: 20초 이하 숏폼 경계 · 빈 자막 컷 앞 · 마지막 자막(아웃트로 직전)은 종전 규칙 그대로 유지 · SRT/ASS 만 바뀌고 BGM 덕킹 그래프는 바이트 동일.
/// </summary>
[Trait("Category", "FastUnit")]
public sealed class PhotoStoryFiftyEighthPassTests : IDisposable
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private readonly ITestOutputHelper _output;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pfs_p58_" + Guid.NewGuid().ToString("N"));

    public PhotoStoryFiftyEighthPassTests(ITestOutputHelper output)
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

    private static string Show(List<(double Start, double End, string Text)> spans)
        => string.Join(" | ", spans.Select(x => x.Start.ToString("0.000", Inv) + "-" + x.End.ToString("0.000", Inv) + " " + x.Text));

    // ───────────── 1. 같은 문구 판정 ─────────────

    [Theory]
    [InlineData("정밀 제어", "정밀 제어")]
    [InlineData("정밀 제어", "  정밀 제어 ")]
    [InlineData("현장을 바꾸는\n제어 기술", "현장을 바꾸는 제어 기술")]      // 균형 줄바꿈만 다름
    [InlineData("현장을  바꾸는\r\n제어", "현장을 바꾸는 제어")]
    public void IsSameCaptionText_WhitespaceOnlyDifference_IsSame(string a, string b)
    {
        Assert.True(FFmpegVideoStitchService.IsSameCaptionText(a, b));
        Assert.True(FFmpegVideoStitchService.IsSameCaptionText(b, a));
    }

    [Theory]
    [InlineData("정밀 제어", "정밀제어")]        // 띄어쓰기 유무 = 다른 문구
    [InlineData("정밀 제어", "정밀 제어반")]
    [InlineData("PLC 제어", "plc 제어")]         // 서수 비교
    [InlineData("정밀 제어", "")]
    [InlineData("정밀 제어", null)]
    [InlineData(null, null)]
    public void IsSameCaptionText_Different_IsNotSame(string? a, string? b)
    {
        Assert.False(FFmpegVideoStitchService.IsSameCaptionText(a, b));
        Assert.False(FFmpegVideoStitchService.IsSameCaptionText(b, a));
    }

    // ───────────── 2. 표시용 타임라인 — 같은 문구 이어짐은 쉼 없음 ─────────────

    [Fact]
    public void ApplyCaptionBreath_SameCaptionAcrossCut_NoBlink_OtherBoundariesKept()
    {
        SubtitleCut[] cuts =
        [
            new(2.5, "현장을 바꾸는 제어"),
            new(2.0, "현장을 바꾸는\n제어"),   // 같은 문구(줄 나눔만 다름) → 앞 자막 그대로(깜빡임 없음)
            new(2.5, "정밀 제어"),             // 앞(같은 문구 끝) → 이 자막 앞에는 쉼
            new(2.5, ""),                      // 빈 자막 컷 → 앞 자막 그대로
            new(2.0, "안전한 분배"),
            new(2.0, "안전한 분배"),           // 마지막 두 컷 같은 문구 → 둘 다 그대로
        ];
        var shown = FFmpegVideoStitchService.ApplyCaptionBreath(cuts, PhotoStoryComposer.CfCaptionBreathSec);
        _output.WriteLine("shown: " + string.Join(" | ", shown.Select(c => c.DurationSec.ToString("0.00", Inv) + " " + (c.Script ?? "·").Replace("\n", "/", StringComparison.Ordinal))));

        Assert.Equal(7, shown.Count);                                                   // 쉼 1개만 추가(1 → 2 경계)
        Assert.Equal(cuts[0], shown[0]);
        Assert.Equal(new SubtitleCut(2.0 - PhotoStoryComposer.CfCaptionBreathSec, cuts[1].Script), shown[1]);
        Assert.Equal(new SubtitleCut(PhotoStoryComposer.CfCaptionBreathSec, null), shown[2]);
        Assert.Equal(cuts[2], shown[3]);
        Assert.Equal(cuts[3], shown[4]);
        Assert.Equal(cuts[4], shown[5]);
        Assert.Equal(cuts[5], shown[6]);
        Assert.Equal(cuts.Sum(c => c.DurationSec), shown.Sum(c => c.DurationSec), 9);   // 길이 합 불변

        var srt = Spans(SubtitleGeneratorService.BuildSrt(shown));
        _output.WriteLine("srt: " + Show(srt));
        Assert.Equal(5, srt.Count);
        Assert.Equal(srt[1].Start, srt[0].End, 3);                                      // 같은 문구 이어짐 = 쉼 0.00(꺼짐 없음)
        Assert.Equal(PhotoStoryComposer.CfCaptionBreathSec, srt[2].Start - srt[1].End, 3);
        Assert.Equal(srt[4].Start, srt[3].End, 3);
    }

    [Fact]
    public void ApplyCaptionBreath_AllNeighboursSame_ReturnsSameReference_DistinctP1Unchanged()
    {
        SubtitleCut[] same = [new(2.5, "스마트 팩토리"), new(2.5, "스마트 팩토리 "), new(2.5, " 스마트\n팩토리")];
        Assert.Same(same, FFmpegVideoStitchService.ApplyCaptionBreath(same, PhotoStoryComposer.CfCaptionBreathSec));   // SRT · ASS 바이트 동일

        // eval57 p1 형태(6컷 · 자막 전부 다름) — 종전대로 쉼 5곳
        double[] d = [2.50, 2.08, 2.58, 2.10, 1.52, 2.71];
        string[] caps = ["현장을 바꾸는 제어 기술", "PLC 정밀 제어", "안전한 전력 분배", "원터치 비상 정지", "모듈형 제어반 설계", "스마트 팩토리의 시작"];
        var p1 = d.Select((x, i) => new SubtitleCut(x, caps[i])).ToArray();
        var shown = FFmpegVideoStitchService.ApplyCaptionBreath(p1, PhotoStoryComposer.CfCaptionBreathSec);
        Assert.Equal(11, shown.Count);
        var srt = Spans(SubtitleGeneratorService.BuildSrt(shown));
        Assert.Equal(6, srt.Count);
        for (var i = 1; i < 6; i++) Assert.Equal(PhotoStoryComposer.CfCaptionBreathSec, srt[i].Start - srt[i - 1].End, 3);
    }

    [Fact]
    public void KineticAss_SameCaptionAcrossCut_EndsWhereNextStarts()
    {
        SubtitleCut[] cuts = [new(2.5, "정밀 제어"), new(2.5, "정밀 제어"), new(2.5, "안전한 분배")];
        var ass = FFmpegVideoStitchService.BuildKineticAss(FFmpegVideoStitchService.ApplyCaptionBreath(cuts, PhotoStoryComposer.CfCaptionBreathSec), "x");
        var re = new Regex(@"^Dialogue: 0,([0-9:.]+),([0-9:.]+),Default,", RegexOptions.Multiline);
        var ev = re.Matches(ass).Select(m => (S: m.Groups[1].Value, E: m.Groups[2].Value)).ToArray();
        _output.WriteLine("ass: " + string.Join(" | ", ev.Select(x => x.S + "-" + x.E)));
        Assert.Equal(3, ev.Length);
        Assert.Equal(ev[1].S, ev[0].E);      // 같은 문구 → 쉼 없음
        Assert.NotEqual(ev[2].S, ev[1].E);   // 다른 문구 → 쉼
    }

    // ───────────── 3. 렌더 결선 — 🎯 숏폼 + 🏁 아웃트로 · 빈 자막 · 같은 문구 ─────────────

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
        var p = new PhotoStoryProject { Title = "숨", BrandOutro = true, AutoColorHarmonize = false, TargetSeconds = targetSeconds };
        string[] caps = ["현장을 바꾸는 제어", "현장을 바꾸는 제어", "정밀 제어", "", "안전한 분배"];
        for (var i = 0; i < caps.Length; i++) p.Cards.Add(new PhotoStoryCard { ImagePath = Media("r" + i.ToString(Inv) + ".jpg"), DurationSec = 2.5, Caption = caps[i] });
        PhotoStoryStylePresets.Apply(p, PhotoStoryStylePreset.CorporateTrust);
        foreach (var c in p.Cards) c.MotionKey = "zoom_in";
        return p;
    }

    [Fact]
    public async Task Render_TargetedShortFormWithOutro_SameCaptionNoBlink_LastAndEmptyKept_DuckGraphUnchanged()
    {
        var bgm = Media("bgm.wav");
        async Task<(string Srt, string Mix)> RunAsync(double target, string sub)
        {
            var calls = new List<string[]>();
            var runner = Recorder(calls);
            var output = Path.Combine(_dir, sub, "b_full.mp4");
            var r = await new PhotoStoryService(() => "ffmpeg", runner, Stitcher(runner)).RenderAsync(RenderProject(target), output, new StitchBgm(bgm, 40), null);
            _output.WriteLine("target " + target.ToString("0", Inv) + ": ok=" + r.Ok.ToString() + " · " + r.Message);
            Assert.True(r.Ok, r.Message);
            return (File.ReadAllText(Path.ChangeExtension(output, ".srt")), Graph(Assert.Single(calls, IsMix)));
        }

        var on = await RunAsync(15, "on");
        var off = await RunAsync(0, "off");
        var main = PhotoStoryComposer.EstimateSeconds(RenderProject(15).Cards, brandOutro: false);
        _output.WriteLine("main " + main.ToString("0.00", Inv) + " s · with outro " + PhotoStoryComposer.EstimateSeconds(RenderProject(15).Cards, brandOutro: true).ToString("0.00", Inv) + " s");
        Assert.True(main <= PhotoStoryComposer.CfCaptionBreathMaxMainSec);                           // 20초 이하 숏폼(아웃트로 제외)
        Assert.Equal(PhotoStoryComposer.CfCaptionBreathSec, PhotoStoryComposer.CaptionBreathSecFor(RenderProject(15)));
        Assert.Equal(0.0, PhotoStoryComposer.CaptionBreathSecFor(RenderProject(0)));

        var a = Spans(on.Srt);
        var b = Spans(off.Srt);
        _output.WriteLine("target 15: " + Show(a));
        _output.WriteLine("target 0 : " + Show(b));
        Assert.Equal(4, a.Count);
        Assert.Equal(4, b.Count);
        Assert.Equal(b.Select(x => x.Start), a.Select(x => x.Start));                                // 시작(컷 경계) 그대로
        Assert.Equal(b[0].End, a[0].End, 3);                                                         // 58차: 같은 문구 이어짐 = 당기지 않음
        Assert.Equal(a[1].Start, a[0].End, 3);
        Assert.Equal(PhotoStoryComposer.CfCaptionBreathSec, a[2].Start - a[1].End, 3);               // 다른 문구 앞 = 쉼
        Assert.Equal(b[2].End, a[2].End, 3);                                                         // 다음 컷이 빈 자막 → 그대로
        Assert.Equal(b[3].End, a[3].End, 3);                                                         // 마지막(아웃트로 직전) → 그대로
        Assert.Equal(main, a[3].End, 3);                                                             // 자막 타임라인 = 본편(아웃트로 미포함)

        Assert.Contains("volume='1-", on.Mix);
        Assert.Equal(off.Mix, on.Mix);                                                               // 덕킹 그래프 바이트 동일 → 라우드니스 측정 입력 불변
    }
}
