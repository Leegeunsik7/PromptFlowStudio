using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;
using Xunit;
using Xunit.Abstractions;

namespace PromptFlowStudio.Tests;

/// <summary>
/// 📸 포토 스토리 51차 — 📐 세로 띠 점유 계측 보정. 평가 하네스의 띠 폭 측정(<see cref="PhotoStoryPromptEvalRealFfmpegTests.BandSpanFraction"/>)이
/// 열 프로필을 5열 이동 평균한 뒤 문턱을 잡아, 1~2열 폭의 띠 경계 단차가 1/5 로 깎였다. 경계 안쪽이 매끈한 패널이면 범위 끝이 경계가 아닌 마지막 질감 열에 걸려
/// eval48 p3 IMG_1654 기준 띠가 0.438(실제 경계 0.517)로 과소 → 49차 확대 비율이 1.49배로 과대 계측됐다. 51차 = 원 열 값 문턱(제품 렌더 무변경).
/// </summary>
public sealed class PhotoStoryFiftyFirstPassTests : IDisposable
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pfs_photostory_51st_" + Guid.NewGuid().ToString("N"));
    private readonly ITestOutputHelper _output;

    public PhotoStoryFiftyFirstPassTests(ITestOutputHelper output)
    {
        _output = output;
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    // ───────────── 공용 ─────────────

    private static byte[] Profile(params (int Start, byte[] Values)[] segments)
    {
        var px = new byte[480];
        foreach (var (start, values) in segments) values.CopyTo(px, start);
        return px;
    }

    private static byte[] Fill(params (int From, int To, byte Value)[] runs)
    {
        var px = new byte[480];
        foreach (var (from, to, value) in runs) for (var x = from; x <= to; x++) px[x] = value;
        return px;
    }

    private static string F(double v) => v.ToString("0.0000", Inv);

    // eval48 p3_partial_outro f404(IMG_1654 parallax · 49차 이전 띠) 열 프로필 — eval49b 원장 실행이 남긴 p3_partial_outro_band_base_6.raw 그대로(0 아닌 구간만)
    private static byte[] Img1654Eval48() => Profile(
        (104, [99, 40, 39, 41, 43, 60, 67, 60, 51, 54, 51, 54, 55, 45, 34, 33, 40, 55, 56, 50, 47, 57, 61, 50, 52, 40, 44, 48, 60, 57, 51, 40, 39, 48, 41, 36, 33, 31, 28, 28,
               33, 51, 41, 35, 32, 33, 34, 29, 39, 57, 44, 33, 31, 34, 35, 29, 22, 42, 50, 53, 45, 41, 45, 47, 40, 36, 39, 49, 38, 35, 39, 38, 33, 30, 30, 42, 32, 9, 5, 8,
               6, 5, 11, 3, 4, 4, 3, 6, 5, 4, 3, 2, 0, 1, 1, 0, 0, 1]),
        (240, [8, 8]),
        (253, [3, 1, 8, 6, 2, 3, 4, 1, 1, 7, 7, 4, 11, 15, 15, 15, 16, 15, 42, 63, 58, 55, 30, 1, 1, 13, 56, 55, 52, 60, 54, 12, 0, 1, 11, 18, 21, 22, 22, 27, 21, 22,
               21, 20, 21, 22, 27, 29, 36, 29, 15, 36, 46, 39, 38, 41, 38, 26, 4, 1, 2, 1]),
        (350, [22, 34]));   // ← 오른쪽 띠 경계(회색 패널 | 흐린 배경) — 2열 단차

    // eval49b p3_partial_outro f404(같은 컷 · 49차 1.25배 띠) — p3_partial_outro_band_6.raw 그대로
    private static byte[] Img1654Eval49() => Profile(
        (73, [94, 35, 36, 30, 31, 33, 45, 50, 57, 45, 46, 45, 41, 38, 48, 44, 41, 25, 25, 27, 32, 51, 61, 51, 43, 43, 47, 51, 53, 46, 50, 36, 36, 32, 45, 50, 54, 48, 40, 32,
              31, 39, 39, 30, 27, 29, 29, 24, 22, 22, 28, 46, 44, 29, 34, 31, 31, 31, 29, 26, 34, 52, 48, 34, 29, 30, 31, 34, 29, 20, 18, 24, 38, 53, 55, 54, 54, 47, 39, 40,
              43, 44, 37, 14, 11, 30, 32, 36, 43, 43, 34, 32, 30, 29, 17, 20, 11, 6, 5, 8, 6, 1, 4, 12, 1, 1, 1, 2, 2, 2, 2]),
        (244, [17]),
        (262, [6, 2]),
        (271, [6, 3, 0, 4, 9, 13, 17, 14, 13, 17, 14, 11, 52, 65, 55, 54, 24, 2, 3, 6, 6, 29, 62, 64, 61, 62, 53, 10, 3, 1, 0, 11, 13, 24, 26, 26, 29, 33, 28, 27, 26, 26,
               26, 25, 25, 25, 26, 31, 39, 42, 19, 11, 11, 27, 48, 44, 45, 45, 45, 38, 22, 0, 0, 2, 1, 1]),
        (381, [63, 14]));   // ← 오른쪽 띠 경계

    // ───────────── 실데이터 프로필 ─────────────

    [Fact]
    public void BandSpan_Img1654RealProfiles_SmoothingStopsAtSmoothPanel_RawReachesBoundary_RatioMatchesRuleScale()
    {
        var base48 = Img1654Eval48();
        var new49 = Img1654Eval49();
        double legacyBase = PhotoStoryPromptEvalRealFfmpegTests.BandSpanFraction(base48, smoothRadius: 2), rawBase = PhotoStoryPromptEvalRealFfmpegTests.BandSpanFraction(base48);
        double legacyNew = PhotoStoryPromptEvalRealFfmpegTests.BandSpanFraction(new49, smoothRadius: 2), rawNew = PhotoStoryPromptEvalRealFfmpegTests.BandSpanFraction(new49);
        _output.WriteLine("eval48 legacy " + F(legacyBase) + " (" + F(legacyBase * 480) + " cols) raw " + F(rawBase) + " (" + F(rawBase * 480) + ")");
        _output.WriteLine("eval49 legacy " + F(legacyNew) + " (" + F(legacyNew * 480) + " cols) raw " + F(rawNew) + " (" + F(rawNew * 480) + ")");
        _output.WriteLine("ratio legacy " + F(legacyNew / legacyBase) + " raw " + F(rawNew / rawBase));

        // 첫 측정 실행 값 — 49~50차 평활: 기준 열 104..313(210 · 패널 앞 마지막 질감에서 끊김) → 비율 1.4905(원장 0.652 / 0.438 = 1.49)
        Assert.Equal(210 / 480.0, legacyBase, 9);
        Assert.Equal(313 / 480.0, legacyNew, 9);
        Assert.InRange(legacyNew / legacyBase, 1.4904, 1.4906);
        // 51차 원 열 값: 기준 104..351(248 · 경계 단차 22 · 34 포함) · 새 띠 73..382(310) → 비율 = 규칙 배율 1.25
        Assert.Equal(248 / 480.0, rawBase, 9);
        Assert.Equal(310 / 480.0, rawNew, 9);
        Assert.Equal(1.25, rawNew / rawBase, 9);
    }

    // ───────────── 합성 프로필 ─────────────

    [Fact]
    public void BandSpan_ThinBoundaryBehindSmoothPanel_RawReachesBoundary_SmoothedStopsAtTexture()
    {
        // 질감 100..199(60) · 매끈한 패널 200..297(0) · 경계 단차 298..299(30) · 띠 밖 400 의 약한 점(5)
        var px = Fill((100, 199, 60), (298, 299, 30), (400, 400, 5));
        double raw = PhotoStoryPromptEvalRealFfmpegTests.BandSpanFraction(px), legacy = PhotoStoryPromptEvalRealFfmpegTests.BandSpanFraction(px, smoothRadius: 2);
        _output.WriteLine("thin boundary raw " + F(raw * 480) + " legacy " + F(legacy * 480));

        // 첫 측정 실행 값 — 원 열 값 100..299(200 · 경계까지, 띠 밖 약한 점 제외) · 평활 99..200(102 · 경계 30 → 12 < 문턱 18)
        Assert.Equal(200 / 480.0, raw, 9);
        Assert.Equal(102 / 480.0, legacy, 9);
    }

    [Fact]
    public void BandSpan_TexturedToTheEdge_RawIsExactBand_SmoothedSpillsOutward()
    {
        var px = Fill((100, 299, 60));
        double raw = PhotoStoryPromptEvalRealFfmpegTests.BandSpanFraction(px), legacy = PhotoStoryPromptEvalRealFfmpegTests.BandSpanFraction(px, smoothRadius: 2);
        _output.WriteLine("textured raw " + F(raw * 480) + " legacy " + F(legacy * 480));

        // 첫 측정 실행 값 — 원 열 값 = 띠 200열 그대로 · 평활은 양끝 1열씩 번져 202
        Assert.Equal(200 / 480.0, raw, 9);
        Assert.Equal(202 / 480.0, legacy, 9);
    }

    [Fact]
    public void BandSpan_FlatEmptyOrTooShort_IsNaN()
    {
        Assert.True(double.IsNaN(PhotoStoryPromptEvalRealFfmpegTests.BandSpanFraction(new byte[480])));
        Assert.True(double.IsNaN(PhotoStoryPromptEvalRealFfmpegTests.BandSpanFraction(Fill((0, 479, 40)))));
        Assert.True(double.IsNaN(PhotoStoryPromptEvalRealFfmpegTests.BandSpanFraction(new byte[9])));
        Assert.True(double.IsNaN(PhotoStoryPromptEvalRealFfmpegTests.BandSpanFraction(ReadOnlySpan<byte>.Empty)));
    }

    // ───────────── 실 ffmpeg — 알려진 띠 기하 ─────────────

    private static async Task<int> RunAsync(string exe, IReadOnlyList<string> args)
    {
        var psi = new ProcessStartInfo(exe) { UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true, CreateNoWindow = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var o = p.StandardOutput.ReadToEndAsync();
        var e = p.StandardError.ReadToEndAsync();
        await p.WaitForExitAsync();
        await o;
        await e;
        return p.ExitCode;
    }

    [Fact]
    public async Task RealFfmpeg_BandOccupancy_KnownBandWithSmoothPanelAndSnowDots_MeasuresBandWidth()
    {
        var ff = Environment.GetEnvironmentVariable("PFS_FFMPEG");
        if (string.IsNullOrWhiteSpace(ff) || !File.Exists(ff)) return;   // opt-in
        // 1920x1080 회색조: 배경 112 · 띠 480..1499(1020 px) = 세로 줄무늬 질감 480..1079(144/96 · 4 px) + 매끈한 패널 1080..1499(160) · 띠 밖 눈송이 점 4개(255 · 5x5)
        const string Lum = "if(lt(abs(X-200),3)*lt(abs(Y-100),3)+lt(abs(X-300),3)*lt(abs(Y-420),3)+lt(abs(X-1700),3)*lt(abs(Y-250),3)+lt(abs(X-1800),3)*lt(abs(Y-560),3),255,"
                         + "if(between(X,480,1079),if(lt(mod(X,8),4),144,96),if(between(X,1080,1499),160,112)))";
        var frame = Path.Combine(_dir, "band.png");
        Assert.Equal(0, await RunAsync(ff, ["-y", "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "color=c=black:s=1920x1080:d=1", "-vf", "format=gray,geq=lum='" + Lum + "'", "-frames:v", "1", frame]));
        var rawPath = Path.Combine(_dir, "band.raw");
        var occ = await PhotoStoryPromptEvalRealFfmpegTests.BandOccupancyAsync(ff, frame, 0, rawPath);
        var px = await File.ReadAllBytesAsync(rawPath);
        var legacy = PhotoStoryPromptEvalRealFfmpegTests.BandSpanFraction(px, smoothRadius: 2);
        _output.WriteLine("ffmpeg band occ " + F(occ) + " (" + F(occ * 1920) + " px) legacy " + F(legacy) + " (" + F(legacy * 1920) + " px) truth " + F(1020 / 1920.0));
        _output.WriteLine("profile 115..125: " + string.Join(",", px[115..126]) + " · 368..380: " + string.Join(",", px[368..381]) + " · 260..275: " + string.Join(",", px[260..276]));

        // 첫 측정 실행 값 — 원 열 값 120..375 = 1024 px(실제 1020 · 경계 단차가 다음 4 px 열로 1열 번짐) · 눈송이 점은 프로필 0
        Assert.Equal(256 / 480.0, occ, 9);
        Assert.InRange(Math.Abs(occ * 1920 - 1020), 0, 4);
        // 49~50차 평활은 패널 경계(38 · 38 → 15.2 < 문턱)를 놓쳐 질감 끝에서 끊김 — 612 px
        Assert.Equal(153 / 480.0, legacy, 9);
        Assert.True(legacy < occ - 0.2, "legacy " + F(legacy) + " occ " + F(occ));
    }
}
