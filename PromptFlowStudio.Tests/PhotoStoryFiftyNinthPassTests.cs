using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using PromptFlowStudio.Services.Engines;
using PromptFlowStudio.Services.Export;
using PromptFlowStudio.Services.Render;
using Xunit;
using Xunit.Abstractions;

namespace PromptFlowStudio.Tests;

/// <summary>
/// 💬 59차 — 모션 자막 컷 경계 페이드 엣지(58차 잔여). 58차로 같은 문구가 컷을 넘으면 SRT · ASS 의 쉼은 없어졌지만, 모션 자막(ASS)은 컷마다 이벤트가 따로라
/// 앞 자막이 끝 0.15초 퇴장 페이드로 꺼지고 뒤 자막이 0.25초 페이드인 + 슬라이드업으로 다시 떠 같은 글자가 컷 경계에서 한 번 깜빡였다.
/// 같은 문구 이웃이면 앞 자막은 퇴장 페이드 없이, 뒤 자막은 안착 위치(\pos)에 그대로 찍는다. 이벤트 수 · 시각 · 문구 불변 · 같은 문구 이웃이 없으면 바이트 동일.
/// </summary>
[Trait("Category", "FastUnit")]
public sealed class PhotoStoryFiftyNinthPassTests : IDisposable
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private static readonly Regex EventRe = new(@"^Dialogue: 0,([0-9:.]+),([0-9:.]+),Default,,0,0,0,,(\{[^}]*\})(.*)$", RegexOptions.Multiline);
    private readonly ITestOutputHelper _output;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pfs_p59_" + Guid.NewGuid().ToString("N"));

    public PhotoStoryFiftyNinthPassTests(ITestOutputHelper output)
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

    private static (string S, string E, string Tag, string Text)[] Events(string ass)
        => EventRe.Matches(ass).Select(m => (m.Groups[1].Value, m.Groups[2].Value, m.Groups[3].Value, m.Groups[4].Value)).ToArray();

    private static double AssSec(string t)
    {
        var p = t.Split(':');
        return int.Parse(p[0], Inv) * 3600 + int.Parse(p[1], Inv) * 60 + double.Parse(p[2], Inv);
    }

    private void Print(string label, string ass)
        => _output.WriteLine(label + ": " + string.Join(" | ", Events(ass).Select(e => e.S + "-" + e.E + " " + e.Tag + e.Text)));

    // 59차 이전 규칙(컷마다 등장 태그 · 길이 ≥ 1초면 퇴장 페이드) 그대로 조립한 이벤트 줄 — 한 줄 · 이스케이프 없는 문구 전용
    private static string EntranceRuleEvents(IReadOnlyList<SubtitleCut> cuts)
    {
        var sb = new StringBuilder();
        var start = 0.0;
        foreach (var c in cuts)
        {
            var d = c.DurationSec > 0 && double.IsFinite(c.DurationSec) ? c.DurationSec : 0;
            if (!string.IsNullOrWhiteSpace(c.Script) && d > 0)
                sb.Append("Dialogue: 0,").Append(FFmpegVideoStitchService.FormatAssTime(start)).Append(',').Append(FFmpegVideoStitchService.FormatAssTime(start + d))
                  .Append(",Default,,0,0,0,,").Append(FFmpegVideoStitchService.KineticOverrideTag(d)).Append(c.Script).Append('\n');
            start += d;
        }
        return sb.ToString();
    }

    // ───────────── 1. 이어짐 태그 ─────────────

    [Fact]
    public void KineticHoldTag_NoFadeIn_SitsOnEntranceEndPoint()
    {
        var hold = FFmpegVideoStitchService.KineticHoldTag(fadeOut: false);
        var holdOut = FFmpegVideoStitchService.KineticHoldTag(fadeOut: true);
        _output.WriteLine("hold: " + hold + " · holdOut: " + holdOut + " · entrance: " + FFmpegVideoStitchService.KineticOverrideTag());
        Assert.Equal("{\\fad(0,0)\\pos(192,220)}", hold);
        Assert.Equal("{\\fad(0,150)\\pos(192,220)}", holdOut);

        // \pos = 등장 태그 \move 의 끝점(고정 자막과 같은 자리)
        var mv = Regex.Match(FFmpegVideoStitchService.KineticOverrideTag(), @"\\move\((\d+),(\d+),(\d+),(\d+),");
        var pos = Regex.Match(hold, @"\\pos\((\d+),(\d+)\)");
        Assert.True(mv.Success && pos.Success);
        Assert.Equal(mv.Groups[3].Value, pos.Groups[1].Value);
        Assert.Equal(mv.Groups[4].Value, pos.Groups[2].Value);
        Assert.DoesNotContain("\\move", hold, StringComparison.Ordinal);
    }

    // ───────────── 2. ASS 본문 — 같은 문구 이웃 ─────────────

    [Fact]
    public void KineticAss_SameCaptionAcrossCut_NoExitFadeThenHold_TimesAndTextUnchanged()
    {
        SubtitleCut[] cuts = [new(2.5, "정밀 제어"), new(2.5, "정밀 제어"), new(2.5, "안전한 분배")];
        var shown = FFmpegVideoStitchService.ApplyCaptionBreath(cuts, PhotoStoryComposer.CfCaptionBreathSec);
        var ass = FFmpegVideoStitchService.BuildKineticAss(shown, "x");
        Print("same", ass);
        var ev = Events(ass);
        Assert.Equal(3, ev.Length);
        Assert.Equal(FFmpegVideoStitchService.KineticOverrideTag(), ev[0].Tag);                // 이어지는 앞 자막 = 등장만(퇴장 페이드 없음)
        Assert.Equal(FFmpegVideoStitchService.KineticHoldTag(fadeOut: true), ev[1].Tag);       // 뒤 자막 = 페이드인 · 슬라이드 없이 그대로 + 이어짐 끝 퇴장
        Assert.Equal(FFmpegVideoStitchService.KineticOverrideTag(2.5), ev[2].Tag);             // 다른 문구 = 종전 그대로
        Assert.Equal(ev[1].S, ev[0].E);
        Assert.Equal("정밀 제어", ev[0].Text);
        Assert.Equal("정밀 제어", ev[1].Text);

        // 시각은 문구와 무관 — 가운데 문구만 다른 쌍둥이(같은 표시 길이)와 시작 · 끝이 같다
        var twin = shown.Select((c, i) => i == 1 ? new SubtitleCut(c.DurationSec, "다른 문구") : c).ToArray();
        var tw = Events(FFmpegVideoStitchService.BuildKineticAss(twin, "x"));
        Assert.Equal(tw.Select(x => x.S + "-" + x.E), ev.Select(x => x.S + "-" + x.E));
        Assert.Equal(FFmpegVideoStitchService.KineticOverrideTag(2.5), tw[0].Tag);              // 쌍둥이(다른 문구) = 종전 등장 + 퇴장
    }

    [Fact]
    public void KineticAss_NoSameNeighbours_ByteIdenticalToEntranceRule()
    {
        // eval57 p1 형태(6컷 · 자막 전부 다름 · 쉼 5곳)
        double[] d = [2.50, 2.08, 2.58, 2.10, 1.52, 2.71];
        string[] caps = ["현장을 바꾸는 제어 기술", "PLC 정밀 제어", "안전한 전력 분배", "원터치 비상 정지", "모듈형 제어반 설계", "스마트 팩토리의 시작"];
        var p1 = FFmpegVideoStitchService.ApplyCaptionBreath(d.Select((x, i) => new SubtitleCut(x, caps[i])).ToArray(), PhotoStoryComposer.CfCaptionBreathSec);
        // 짧은 자막(< 1초) · 빈 컷 · 비정상 길이 섞임
        SubtitleCut[] mixed = [new(0.8, "짧음"), new(1.0, ""), new(2.5, "길다"), new(double.NaN, "무시"), new(0.99, "경계 아래"), new(1.0, "경계")];
        foreach (var cuts in new[] { p1, mixed })
        {
            var ass = FFmpegVideoStitchService.BuildKineticAss(cuts, "x");
            var expected = EntranceRuleEvents(cuts);
            Print("distinct", ass);
            Assert.EndsWith(expected, ass, StringComparison.Ordinal);                                  // 이벤트 줄 바이트 동일
            Assert.Equal(expected.Split('\n').Length - 1, Events(ass).Length);
            Assert.DoesNotContain("\\pos(", ass, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void KineticAss_SameCaptionRun_ExitFadeFollowsRunLength()
    {
        string In = FFmpegVideoStitchService.KineticOverrideTag(), Hold = FFmpegVideoStitchService.KineticHoldTag(false), HoldOut = FFmpegVideoStitchService.KineticHoldTag(true);
        string[] Tags(SubtitleCut[] cuts)
        {
            var ass = FFmpegVideoStitchService.BuildKineticAss(cuts, "x");
            Print("run", ass);
            return Events(ass).Select(e => e.Tag).ToArray();
        }

        // 0.4 × 3 = 1.2초 이어짐 → 끝에서만 퇴장 페이드 · 뒤 다른 문구 0.6초 = 종전(등장만)
        Assert.Equal(new[] { In, Hold, HoldOut, In }, Tags([new(0.4, "가"), new(0.4, "가"), new(0.4, " 가 "), new(0.6, "나")]));
        // 0.4 × 2 = 0.8초 < 1초 → 퇴장 페이드 없음
        Assert.Equal(new[] { In, Hold }, Tags([new(0.4, "가"), new(0.4, "가")]));
        // 긴 앞 + 짧은 뒤 = 3.5초 → 이어짐 끝 퇴장 페이드
        Assert.Equal(new[] { In, HoldOut }, Tags([new(3.0, "가"), new(0.5, "가")]));
    }

    [Fact]
    public void KineticAss_EmptyCutBetweenSameCaptions_ReentersWithEntrance()
    {
        var tag = FFmpegVideoStitchService.KineticOverrideTag(2.5);
        foreach (var gap in new string?[] { "", "  ", null })
        {
            var ev = Events(FFmpegVideoStitchService.BuildKineticAss(new SubtitleCut[] { new(2.5, "정밀 제어"), new(1.0, gap), new(2.5, "정밀 제어") }, "x"));
            Assert.Equal(2, ev.Length);
            Assert.Equal(tag, ev[0].Tag);   // 빈 컷 동안 이미 꺼짐 → 종전 그대로 퇴장 · 재등장
            Assert.Equal(tag, ev[1].Tag);
        }
    }

    [Fact]
    public void KineticAss_SameTextDifferentLineBreaks_HoldKeepsEachCutsOwnText()
    {
        var ass = FFmpegVideoStitchService.BuildKineticAss(new SubtitleCut[] { new(2.0, "현장을 바꾸는\n제어"), new(2.0, "현장을 바꾸는 제어") }, "x");
        Print("lines", ass);
        var ev = Events(ass);
        Assert.Equal(2, ev.Length);
        Assert.Equal(FFmpegVideoStitchService.KineticOverrideTag(), ev[0].Tag);
        Assert.Equal(FFmpegVideoStitchService.KineticHoldTag(true), ev[1].Tag);
        Assert.Equal("현장을 바꾸는\\N제어", ev[0].Text);   // 문구는 컷마다 그대로(합본 옆 SRT 와 같음)
        Assert.Equal("현장을 바꾸는 제어", ev[1].Text);
    }

    // ───────────── 3. 렌더 결선 — 🎯 숏폼 + 🏁 아웃트로 · 모션 자막 ASS ─────────────

    private static Func<BrandOutro?, FFmpegVideoStitchService> Stitcher(FfmpegRunner runner)
        => outro => new FFmpegVideoStitchService(() => "ffmpeg", runner, (_, _, _) => Task.FromResult<StitchProbe?>(new StitchProbe(1920, 1080, HasAudio: false, Fps: 24)))
        {
            StreamSpecProber = static (_, _, _) => Task.FromResult<StitchStreamSpec?>(new StitchStreamSpec("h264", "yuv420p", null, 0, 0)),
            DurationProber = static (_, _, _) => Task.FromResult<double?>(null),
            BrandOutroProvider = () => outro, OutroFontResolver = static () => null, SubtitleFontResolver = static () => null,
            SubtitlePostProcessorOverride = new SubtitlePostProcessor(Path.Combine(Path.GetTempPath(), "pfs_no_dict_" + Guid.NewGuid().ToString("N") + ".json")),
        };

    private PhotoStoryProject RenderProject(bool kinetic)
    {
        var p = new PhotoStoryProject { Title = "이어짐", BrandOutro = true, AutoColorHarmonize = false, TargetSeconds = 15 };
        string[] caps = ["현장을 바꾸는 제어", "현장을 바꾸는 제어", "정밀 제어", "", "안전한 분배"];
        for (var i = 0; i < caps.Length; i++) p.Cards.Add(new PhotoStoryCard { ImagePath = Media("r" + i.ToString(Inv) + ".jpg"), DurationSec = 2.5, Caption = caps[i] });
        PhotoStoryStylePresets.Apply(p, PhotoStoryStylePreset.CorporateTrust);
        foreach (var c in p.Cards) c.MotionKey = "zoom_in";
        p.KineticCaptions = kinetic;
        return p;
    }

    [Fact]
    public async Task Render_TargetedShortForm_SameCaptionHeldInKineticAss_OthersKeepEntrance()
    {
        async Task<List<string>> RunAsync(bool kinetic, string sub)
        {
            var asses = new List<string>();
            FfmpegRunner runner = (_, args, _) =>
            {
                var a = args.ToArray();
                if (a.Any(x => x.Contains(FFmpegVideoStitchService.KineticAssSuffix, StringComparison.Ordinal)))
                    lock (asses) foreach (var f in Directory.GetFiles(_dir, "*" + FFmpegVideoStitchService.KineticAssSuffix, SearchOption.AllDirectories)) asses.Add(File.ReadAllText(f));
                File.WriteAllText(a[^1], "out");
                return Task.FromResult(true);
            };
            var output = Path.Combine(_dir, sub, "b_full.mp4");
            var r = await new PhotoStoryService(() => "ffmpeg", runner, Stitcher(runner)).RenderAsync(RenderProject(kinetic), output, null, null);
            _output.WriteLine(sub + ": ok=" + r.Ok.ToString() + " · " + r.Message + " · ass=" + asses.Count.ToString(Inv));
            Assert.True(r.Ok, r.Message);
            return asses;
        }

        Assert.Empty(await RunAsync(kinetic: false, "off"));                                        // 고정 자막 = ASS 없음(대조)
        var ass = Assert.Single(await RunAsync(kinetic: true, "on"));
        Print("render", ass);
        var ev = Events(ass);
        Assert.Equal(4, ev.Length);
        Assert.Equal(FFmpegVideoStitchService.KineticOverrideTag(), ev[0].Tag);                    // 같은 문구 이어짐 앞 = 퇴장 없음
        Assert.Equal(FFmpegVideoStitchService.KineticHoldTag(true), ev[1].Tag);                    // 뒤 = 그대로 이어 찍기
        Assert.Equal(ev[1].S, ev[0].E);
        for (var i = 2; i < 4; i++)
        {
            var dur = AssSec(ev[i].E) - AssSec(ev[i].S);
            Assert.True(dur >= FFmpegVideoStitchService.KineticFadeOutMinSec, ev[i].S + "-" + ev[i].E);
            Assert.Equal(FFmpegVideoStitchService.KineticOverrideTag(dur), ev[i].Tag);             // 다른 문구 · 빈 컷 앞 · 마지막 = 종전 그대로
        }
    }

    // ───────────── 4. 실측(실제 ffmpeg) — 컷 경계 프레임에서 자막이 꺼지지 않음 ─────────────

    private static string? Ffmpeg()
    {
        if (Environment.GetEnvironmentVariable("PFS_FFMPEG") is { Length: > 0 } env && File.Exists(env)) return env;
        return CliPathResolver.GetExecutablePath("ffmpeg", "ffmpeg.exe");
    }

    private static async Task<(int Code, string Err)> RunProcAsync(string exe, params string[] args)
    {
        var psi = new ProcessStartInfo(exe) { UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true, CreateNoWindow = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var o = p.StandardOutput.ReadToEndAsync();
        var e = p.StandardError.ReadToEndAsync();
        await p.WaitForExitAsync();
        await o;
        return (p.ExitCode, await e);
    }

    // 모든 프레임의 휘도 64×36 축소 바이트
    private async Task<byte[][]> FramesAsync(string ff, string video)
    {
        var path = Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".gray");
        var r = await RunProcAsync(ff, "-y", "-hide_banner", "-loglevel", "error", "-i", video, "-vf", "scale=64:36,format=gray", "-f", "rawvideo", "-pix_fmt", "gray", path);
        Assert.True(r.Code == 0, r.Err);
        var b = await File.ReadAllBytesAsync(path);
        const int n = 64 * 36;
        Assert.Equal(0, b.Length % n);
        return Enumerable.Range(0, b.Length / n).Select(k => b.AsSpan(k * n, n).ToArray()).ToArray();
    }

    private static double Diff(byte[] a, byte[] b) => a.Zip(b, (x, y) => (double)Math.Abs(x - y)).Average();

    [Fact]
    public async Task RealFfmpeg_KineticAss_SameCaptionAcrossCut_NoDipAtBoundaryFrame()
    {
        var ff = Ffmpeg();
        if (ff is null) { _output.WriteLine("ffmpeg 없음 — 건너뜀"); return; }
        var video = Path.Combine(_dir, "bg.mp4");
        var mk = await RunProcAsync(ff, "-y", "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "color=c=0x2A7A8C:s=854x480:r=24:d=4", "-pix_fmt", "yuv420p", video);
        Assert.True(mk.Code == 0, mk.Err);

        SubtitleCut[] cuts = [new(2.0, "정밀 제어 기술"), new(2.0, "정밀 제어 기술")];
        var now = FFmpegVideoStitchService.BuildKineticAss(cuts, FFmpegVideoStitchService.DefaultSubtitleFont);
        // 대조 = 59차 이전 출력(두 이벤트 모두 등장 + 퇴장 태그) — 변이가 실제로 들어갔는지 먼저 확인
        var entrance = FFmpegVideoStitchService.KineticOverrideTag(2.0);
        var first = now.IndexOf(FFmpegVideoStitchService.KineticOverrideTag(), StringComparison.Ordinal);
        Assert.True(first > 0);
        var old = (now[..first] + entrance + now[(first + FFmpegVideoStitchService.KineticOverrideTag().Length)..])
                  .Replace(FFmpegVideoStitchService.KineticHoldTag(true), entrance, StringComparison.Ordinal);
        Assert.Equal(2, Events(old).Count(e => e.Tag == entrance));
        Assert.DoesNotContain(Events(now), e => e.Tag == entrance);

        async Task<byte[][]> BurnAsync(string ass, string name)
        {
            var assPath = Path.Combine(_dir, name + FFmpegVideoStitchService.KineticAssSuffix);
            File.WriteAllText(assPath, ass);
            var outPath = Path.Combine(_dir, name + ".mp4");
            var r = await RunProcAsync(ff, FFmpegVideoStitchService.BuildSubtitleBurnArgs(video, assPath, null, outPath, fastPreview: true));
            Assert.True(r.Code == 0, r.Err);
            return await FramesAsync(ff, outPath);
        }

        var plain = await FramesAsync(ff, video);
        var a = await BurnAsync(now, "now");
        var b = await BurnAsync(old, "old");
        Assert.Equal(96, a.Length);
        Assert.Equal(96, b.Length);
        double signal = Diff(a[30], plain[30]), signalOld = Diff(b[30], plain[30]);
        var sb = new StringBuilder();
        sb.Append("signal now/old=").Append(signal.ToString("0.000", Inv)).Append('/').Append(signalOld.ToString("0.000", Inv)).Append('\n');
        double dipNow = 0, dipOld = 0;
        for (var k = 40; k <= 60; k++)
        {
            double dn = Diff(a[k], a[30]), dold = Diff(b[k], b[30]);
            dipNow = Math.Max(dipNow, dn);
            dipOld = Math.Max(dipOld, dold);
            sb.Append("f").Append(k.ToString(Inv)).Append(" now=").Append(dn.ToString("0.000", Inv)).Append(" old=").Append(dold.ToString("0.000", Inv)).Append('\n');
        }
        var settled = Diff(a[80], a[30]);
        sb.Append("dip max now/old=").Append(dipNow.ToString("0.000", Inv)).Append('/').Append(dipOld.ToString("0.000", Inv)).Append(" · settled f80 vs f30 now=").Append(settled.ToString("0.000", Inv));
        _output.WriteLine(sb.ToString());
        var report = Environment.GetEnvironmentVariable("PFS_P59_REPORT");
        if (!string.IsNullOrEmpty(report)) File.WriteAllText(report, sb.ToString());

        // 첫 실측(13:50 · 64×36 휘도): 자막 신호 0.827 · 대조 f45–f53 하강, f48 = 0.827(경계 프레임에서 자막 완전히 꺼짐) · 59차 f40–f60 0.000 · f80 0.000
        Assert.True(signal > 0.4, "전제 오류 — 자막이 그려지지 않음: " + signal.ToString(Inv));
        Assert.True(Diff(b[48], b[30]) > signalOld * 0.9, "대조 오류 — 종전 태그에서 경계 프레임 꺼짐이 보이지 않음: " + Diff(b[48], b[30]).ToString(Inv));   // 계기 양성 대조
        Assert.True(dipNow <= signal * 0.05, "컷 경계에서 같은 문구가 꺼졌다 다시 뜸: " + dipNow.ToString(Inv));
        Assert.True(settled <= signal * 0.05, "이어 찍은 자리(\\pos)가 등장 안착 자리와 다름: " + settled.ToString(Inv));
    }
}
