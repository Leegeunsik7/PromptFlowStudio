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
/// 💬 57차 — r4 스타일·톤 전환에서 자막 호흡 유지(프롬프트 해석 축). eval55 r4(p1 15초 CF → 🏢 기업 신뢰형)는 컷 6개 · 자막 6개가 그대로인데
/// 자막 호흡 규칙(48차)이 토글 조합(🎬 다이내믹 CF)만 봐서 r0–r3 의 쉼 0.25초가 r4_style_tone.srt 에서 5곳 전부 0.00초로 사라졌다.
/// 🎯 목표 길이를 지정한 숏폼(본편 예상 ≤ 20초)은 토글과 무관하게 같은 규칙 — 목표 미지정 p2(🏢) · p3(26초) · 48차 20초 경계는 종전,
/// SRT/ASS 만 바뀌고 BGM 덕킹 그래프(오디오 · 라우드니스 측정 입력)는 바이트 동일.
/// </summary>
[Trait("Category", "FastUnit")]
public sealed class PhotoStoryFiftySeventhPassTests : IDisposable
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    // eval55 원장 p1 카드(🎯 15초 · 휩 팬 1곳) — 길이 · 모션
    private static readonly double[] P1Durations = [2.50, 2.08, 2.58, 2.25, 1.67, 2.71];
    private static readonly string[] P1Motions = ["overshoot", "zoom_in", "orbit", "parallax", "whip_pan", "zoom_out"];
    private readonly ITestOutputHelper _output;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pfs_p57_" + Guid.NewGuid().ToString("N"));

    public PhotoStoryFiftySeventhPassTests(ITestOutputHelper output)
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

    private static PhotoStoryProject P1Project(double targetSeconds)
    {
        var p = new PhotoStoryProject { TargetSeconds = targetSeconds };
        for (var i = 0; i < P1Durations.Length; i++)
            p.Cards.Add(new PhotoStoryCard { ImagePath = "p57_" + i.ToString(Inv) + ".jpg", DurationSec = P1Durations[i], Caption = "자막 " + i.ToString(Inv) });
        PhotoStoryStylePresets.Apply(p, PhotoStoryStylePreset.DynamicCf);
        for (var i = 0; i < P1Motions.Length; i++) p.Cards[i].MotionKey = P1Motions[i];   // 리듬 배치 결과(원장 cards 줄) 그대로
        return p;
    }

    private static PhotoStoryProject Project(PhotoStoryStylePreset preset, double targetSeconds, params double[] durations)
    {
        var p = new PhotoStoryProject { TargetSeconds = targetSeconds };
        for (var i = 0; i < durations.Length; i++) p.Cards.Add(new PhotoStoryCard { ImagePath = "p57_" + i.ToString(Inv) + ".jpg", DurationSec = durations[i], Caption = "자막 " + i.ToString(Inv) });
        PhotoStoryStylePresets.Apply(p, preset);
        foreach (var c in p.Cards) c.MotionKey = "zoom_in";   // 휩 팬 겹침 없이 길이 합 = 본편 예상(48차 경계 검사와 같은 방식)
        return p;
    }

    // ───────────── 1. r4 재현 — 🎬 → 🏢 / 🖼 전환 뒤에도 쉼 유지 ─────────────

    [Fact]
    public void StyleSwitch_TargetedP1_KeepsCaptionBreath()
    {
        var p = P1Project(15);
        Assert.Equal(PhotoStoryStylePreset.DynamicCf, PhotoStoryStylePresets.Detect(p));
        Assert.Single(PhotoStoryComposer.WhipCutIndices(p.Cards));
        var before = PhotoStoryComposer.CaptionBreathSecFor(p);

        var moved = PhotoStoryStylePresets.Apply(p, PhotoStoryStylePreset.CorporateTrust);   // r4: ApplyStylePreset(CorporateTrust)
        var main = PhotoStoryComposer.EstimateSeconds(p.Cards, brandOutro: false);
        var after = PhotoStoryComposer.CaptionBreathSecFor(p);
        _output.WriteLine("r4 repro: breath " + before.ToString("0.00", Inv) + " -> " + after.ToString("0.00", Inv) + " · moved " + moved.ToString(Inv)
                          + " · whips " + PhotoStoryComposer.WhipCutIndices(p.Cards).Length.ToString(Inv) + " · main " + main.ToString("0.00", Inv) + " s");

        Assert.Equal(PhotoStoryComposer.CfCaptionBreathSec, before);
        Assert.Equal(PhotoStoryStylePreset.CorporateTrust, PhotoStoryStylePresets.Detect(p));
        Assert.True(moved > 0);
        Assert.Empty(PhotoStoryComposer.WhipCutIndices(p.Cards));                 // 휩 팬 겹침이 사라져 본편이 길어진다(원장 360 → 367프레임)
        Assert.True(main <= PhotoStoryComposer.CfCaptionBreathMaxMainSec);
        Assert.Equal(PhotoStoryComposer.CfCaptionBreathSec, after);               // 57차: 종전 0

        Assert.Equal(0, PhotoStoryStylePresets.Apply(p, PhotoStoryStylePreset.MinimalOriginal));
        Assert.Equal(PhotoStoryStylePreset.MinimalOriginal, PhotoStoryStylePresets.Detect(p));
        Assert.Equal(PhotoStoryComposer.CfCaptionBreathSec, PhotoStoryComposer.CaptionBreathSecFor(p));

        p.TargetSeconds = 0;                                                      // 같은 구성 · 목표 미지정 = 종전(토글 조합만 봄)
        Assert.Equal(0.0, PhotoStoryComposer.CaptionBreathSecFor(p));
    }

    // ───────────── 2. 적용 범위 — 목표 미지정 · 장편 · 20초 경계는 종전 ─────────────

    [Theory]
    [InlineData(0.0)]
    [InlineData(-5.0)]
    [InlineData(double.NaN)]
    public void Untargeted_NonCf_StaysZero(double target)
    {
        Assert.Equal(0.0, PhotoStoryComposer.CaptionBreathSecFor(Project(PhotoStoryStylePreset.CorporateTrust, target, 3.0, 3.0, 3.0, 2.5, 2.5)));   // p2(🏢) 형태
        Assert.Equal(0.0, PhotoStoryComposer.CaptionBreathSecFor(Project(PhotoStoryStylePreset.MinimalOriginal, target, 2.5, 2.5, 2.5)));
        Assert.Equal(PhotoStoryComposer.CfCaptionBreathSec, PhotoStoryComposer.CaptionBreathSecFor(Project(PhotoStoryStylePreset.DynamicCf, target, 2.5, 2.08, 2.58, 2.25, 1.67, 2.71)));   // 🎬 = 종전대로 쉼
    }

    [Fact]
    public void Targeted_LongFormAndBoundary_FollowTwentySecondRule()
    {
        Assert.Equal(PhotoStoryComposer.CfCaptionBreathSec, PhotoStoryComposer.CaptionBreathSecFor(Project(PhotoStoryStylePreset.CorporateTrust, 15, 3.0, 3.0, 3.0, 2.5, 2.5)));   // 🏢 + 🎯 숏폼
        Assert.Equal(PhotoStoryComposer.CfCaptionBreathSec, PhotoStoryComposer.CaptionBreathSecFor(Project(PhotoStoryStylePreset.CorporateTrust, 20, Enumerable.Repeat(2.5, 8).ToArray())));   // 20.00 = 포함(48차 경계)
        var over = Enumerable.Repeat(2.5, 8).ToArray();
        over[0] = 2.51;                                                                                                                                                                       // 20.01 = 제외
        Assert.Equal(0.0, PhotoStoryComposer.CaptionBreathSecFor(Project(PhotoStoryStylePreset.CorporateTrust, 20, over)));
        Assert.Equal(0.0, PhotoStoryComposer.CaptionBreathSecFor(Project(PhotoStoryStylePreset.MinimalOriginal, 26, 3.04, 2.54, 3.17, 2.17, 2.33, 2.63, 2.5, 2.88, 3.63)));   // p3 형태(26초) · 목표가 있어도 장편
        Assert.Equal(0.0, PhotoStoryComposer.CaptionBreathSecFor(new PhotoStoryProject { TargetSeconds = 15 }));                                                                      // 카드 없음
        var custom = Project(PhotoStoryStylePreset.CorporateTrust, 15, 2.5, 2.5, 2.5);
        custom.HighlightBloom = false;                                                                                                                                                         // 사용자 지정 토글도 🎯 숏폼이면 같은 규칙
        Assert.Equal(PhotoStoryStylePreset.Custom, PhotoStoryStylePresets.Detect(custom));
        Assert.Equal(PhotoStoryComposer.CfCaptionBreathSec, PhotoStoryComposer.CaptionBreathSecFor(custom));
    }

    // ───────────── 3. 렌더 결선 — 🏢 + 🎯 SRT 쉼 · BGM 덕킹 그래프 불변 ─────────────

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
        var p = new PhotoStoryProject { Title = "숨", BrandOutro = false, AutoColorHarmonize = false, TargetSeconds = targetSeconds };
        string[] caps = ["현장을 바꾸는 제어", "정밀 제어", "", "안전한 분배"];
        for (var i = 0; i < caps.Length; i++) p.Cards.Add(new PhotoStoryCard { ImagePath = Media("r" + i.ToString(Inv) + ".jpg"), DurationSec = 2.5, Caption = caps[i] });
        PhotoStoryStylePresets.Apply(p, PhotoStoryStylePreset.DynamicCf);
        PhotoStoryStylePresets.Apply(p, PhotoStoryStylePreset.CorporateTrust);   // r4 순서: 🎬 → 🏢
        foreach (var c in p.Cards) c.MotionKey = "zoom_in";
        return p;
    }

    [Fact]
    public async Task Render_StyleSwitchedTargeted_SrtBreathes_DuckGraphUnchanged()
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
        Assert.Equal(PhotoStoryStylePreset.CorporateTrust, PhotoStoryStylePresets.Detect(RenderProject(15)));
        Assert.Equal(PhotoStoryComposer.CfCaptionBreathSec, PhotoStoryComposer.CaptionBreathSecFor(RenderProject(15)));
        Assert.Equal(0.0, PhotoStoryComposer.CaptionBreathSecFor(RenderProject(0)));

        var a = Spans(on.Srt);
        var b = Spans(off.Srt);
        _output.WriteLine("target 15: " + string.Join(" | ", a.Select(x => x.Start.ToString("0.000", Inv) + "-" + x.End.ToString("0.000", Inv))));
        _output.WriteLine("target 0 : " + string.Join(" | ", b.Select(x => x.Start.ToString("0.000", Inv) + "-" + x.End.ToString("0.000", Inv))));
        Assert.Equal(3, a.Count);
        Assert.Equal(3, b.Count);
        Assert.Equal(b.Select(x => x.Start), a.Select(x => x.Start));                                  // 시작(컷 경계) 그대로
        Assert.Equal(0.0, b[1].Start - b[0].End, 3);                                                   // 목표 미지정 🏢 = 종전 0.00
        Assert.Equal(PhotoStoryComposer.CfCaptionBreathSec, a[1].Start - a[0].End, 3);                 // 🎯 숏폼 🏢 = 쉼
        Assert.Equal(b[1].End, a[1].End, 3);                                                           // 다음 컷이 빈 자막 → 그대로
        Assert.Equal(b[2].End, a[2].End, 3);                                                           // 마지막 → 그대로

        Assert.Contains("volume='1-", on.Mix);                                                         // 덕킹 그래프가 실제로 있고
        Assert.Equal(off.Mix, on.Mix);                                                                 // 목표 유무와 무관하게 바이트 동일 → 라우드니스 측정 입력 불변
    }
}
