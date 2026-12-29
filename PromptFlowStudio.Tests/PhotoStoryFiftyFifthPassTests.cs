using System;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;
using PromptFlowStudio.Services.Render;
using Xunit;
using Xunit.Abstractions;

namespace PromptFlowStudio.Tests;

/// <summary>
/// 🧯 55차 — 1080p 직접 렌더(⚡ 고속 렌더 OFF · Master 프로파일) 컷 커밋 예산 분리.
/// 53~54차는 커밋 실측 전이라 1080p 직접 컷의 커밋 예산을 물리 예산(1,024MB)과 같게 뒀다. 55차 실측(1080p 직접 컷 ffmpeg 개인 커밋 최고 1,092MB · n=80 ·
/// 동시 컷 1개당 시스템 커밋 여유 하락 최대 1,141MB)이 둘 다 1,024MB 를 넘어 커밋 예산만 1,152MB 로 분리한다(물리 1,024MB · 고속 커밋 1,152MB / 물리 640MB · 프리뷰 256MB 는 그대로).
/// 예비분 2,048MB 기준 동시성 상한 표와 결선(가짜 실행기 · 주입 표본기)만 고정한다 — 실제 커밋 추이는 실 ffmpeg 평가 원장 + 외부 감시기 범위.
/// </summary>
[Trait("Category", "FastUnit")]
public sealed class PhotoStoryFiftyFifthPassTests : IDisposable
{
    private const long MB = 1L << 20, GB = 1L << 30;
    private const long MeasuredDirectCutPeakMb = 1092, MeasuredSystemDropMb = 1141;   // 55차 실측(사용자 보고 · 실 ffmpeg 평가)
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private readonly ITestOutputHelper _output;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pfs_p55_" + Guid.NewGuid().ToString("N"));

    public PhotoStoryFiftyFifthPassTests(ITestOutputHelper output)
    {
        _output = output;
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private PhotoStoryProject DirectProject(int cuts, string tag)
    {
        var project = new PhotoStoryProject { AutoColorHarmonize = false, BrandOutro = false, FastCutRender = false };
        var paths = new string[cuts];
        for (var i = 0; i < cuts; i++) { paths[i] = Path.Combine(_dir, tag + "_" + i + ".jpg"); File.WriteAllText(paths[i], "media"); }
        Assert.Equal(cuts, PhotoStoryComposer.AddPhotos(project.Cards, paths).Added);
        return project;
    }

    private static string Mb(long bytes) => (bytes / MB).ToString(Inv);

    // ───────────── 1. 예산 분리(순수 계산) ─────────────

    [Fact]
    public void DirectRenderCommitBudget_IsSplitTo1152MB_WhileThePhysicalAndOtherBudgetsStay()
    {
        var master = RenderLoadGovernor.CutCommitBytes(fastPreview: false, upscaleMaster: false);
        _output.WriteLine("direct commit " + Mb(master) + " MB · free " + Mb(RenderLoadGovernor.CutFreeBytes(false, false))
                          + " MB | fast commit " + Mb(RenderLoadGovernor.CutCommitBytes(false, true)) + " · free " + Mb(RenderLoadGovernor.CutFreeBytes(false, true))
                          + " | preview commit " + Mb(RenderLoadGovernor.CutCommitBytes(true, false)) + " · free " + Mb(RenderLoadGovernor.CutFreeBytes(true, false))
                          + " | reserve " + Mb(RenderLoadGovernor.CommitReserveBytes));

        Assert.Equal(1152 * MB, RenderLoadGovernor.MasterCutCommitBytes);
        Assert.Equal(RenderLoadGovernor.MasterCutCommitBytes, master);
        Assert.NotEqual(RenderLoadGovernor.MasterCutFreeBytes, master);            // 53~54차 = 물리 예산과 같았다

        // 물리 예산 · 고속 · 프리뷰 · 예비분은 그대로(53차 고정값)
        Assert.Equal(1024 * MB, RenderLoadGovernor.MasterCutFreeBytes);
        Assert.Equal(RenderLoadGovernor.MasterCutFreeBytes, RenderLoadGovernor.CutFreeBytes(false, false));
        Assert.Equal(1152 * MB, RenderLoadGovernor.CutCommitBytes(false, true));
        Assert.Equal(640 * MB, RenderLoadGovernor.CutFreeBytes(false, true));
        Assert.Equal(256 * MB, RenderLoadGovernor.CutCommitBytes(true, false));
        Assert.Equal(256 * MB, RenderLoadGovernor.CutFreeBytes(true, false));
        Assert.Equal(2 * GB, RenderLoadGovernor.CommitReserveBytes);

        // 55차 실측 — 종전 예산(1,024MB)을 넘었고 새 예산 안쪽
        Assert.True(MeasuredDirectCutPeakMb * MB > RenderLoadGovernor.MasterCutFreeBytes, "컷 개인 커밋 최고가 종전 예산을 넘었다(분리 근거)");
        Assert.True(MeasuredSystemDropMb * MB > RenderLoadGovernor.MasterCutFreeBytes, "시스템 하락 최대가 종전 예산을 넘었다(분리 근거)");
        Assert.True(MeasuredSystemDropMb * MB <= master, "시스템 하락 최대가 새 예산 안쪽");
        Assert.True(MeasuredDirectCutPeakMb * MB <= master, "컷 개인 커밋 최고가 새 예산 안쪽");

        // ⚡ 고속 렌더 토글 OFF = Master(업스케일 없음) → 1080p 직접 분기 · ON = 고속 분기
        var direct = PhotoStoryRenderProfile.MasterFor(new PhotoStoryProject { FastCutRender = false });
        Assert.Same(PhotoStoryRenderProfile.Master, direct);
        Assert.False(direct.FastPreview);
        Assert.False(direct.UpscaleMaster);
        Assert.Equal(RenderLoadGovernor.MasterCutCommitBytes, RenderLoadGovernor.CutCommitBytes(direct.FastPreview, direct.UpscaleMaster));
        Assert.Equal(RenderLoadGovernor.MasterCutFreeBytes, RenderLoadGovernor.CutFreeBytes(direct.FastPreview, direct.UpscaleMaster));
        var fast = PhotoStoryRenderProfile.MasterFor(new PhotoStoryProject { FastCutRender = true });
        Assert.Same(PhotoStoryRenderProfile.Fast, fast);
        Assert.True(fast.UpscaleMaster);
        Assert.Equal(RenderLoadGovernor.FastCutCommitBytes, RenderLoadGovernor.CutCommitBytes(fast.FastPreview, fast.UpscaleMaster));
    }

    [Fact]
    public void DirectRenderCap_AboveThe2048MBReserve_Is_1_3_5_7_8_From4096To12288PlusMB()
    {
        long free = RenderLoadGovernor.CutFreeBytes(false, false), commit = RenderLoadGovernor.CutCommitBytes(false, false), old = RenderLoadGovernor.MasterCutFreeBytes;
        int Cap(long commitMb, long budget) => RenderLoadGovernor.ThrottleCutLimit(8, new RenderLoadSample(-1, 64 * GB, commitMb * MB), free, budget);
        var rows = new (long CommitMb, int Expect)[] { (4096, 1), (6144, 3), (8192, 5), (10240, 7), (12288, 8), (16384, 8), (64 * 1024, 8) };
        foreach (var (mb, _) in rows)
            _output.WriteLine("commit " + mb.ToString(Inv) + " MB -> direct limit " + Cap(mb, commit).ToString(Inv) + " (cap " + RenderLoadGovernor.CommitCutCap(mb * MB, commit).ToString(Inv)
                              + ") · 53~54 budget " + Mb(old) + " MB -> " + Cap(mb, old).ToString(Inv));

        foreach (var (mb, expect) in rows)
        {
            Assert.Equal(expect, Cap(mb, commit));
            Assert.True(Cap(mb, old) >= expect, mb.ToString(Inv) + " MB: 새 예산은 종전보다 늘리지 않는다");
        }
        // 분리가 실제로 상한을 바꾸는 구간(4,096~10,240MB) — 종전 1,024MB 예산은 한 컷씩 더 띄웠다
        foreach (var (mb, expect) in rows)
            if (mb <= 10240) Assert.True(Cap(mb, old) > expect, mb.ToString(Inv) + " MB: 종전 예산과 같으면 분리가 무의미");

        // 진입 판정 경계 — 54차 고속 고정값과 같은 값(예비 + 컷 1개 = 3,200MB · 컷 2개 = 4,352MB) · 종전 1080p 직접 경계 3,072MB 는 이제 진입 불가
        Assert.False(RenderLoadGovernor.CommitAllowsAnotherCut(3199 * MB, commit));
        Assert.True(RenderLoadGovernor.CommitAllowsAnotherCut(3200 * MB, commit));
        Assert.Equal(1, RenderLoadGovernor.CommitCutCap(4351 * MB, commit));
        Assert.Equal(2, RenderLoadGovernor.CommitCutCap(4352 * MB, commit));
        Assert.True(RenderLoadGovernor.CommitAllowsAnotherCut(3072 * MB, old));
        Assert.False(RenderLoadGovernor.CommitAllowsAnotherCut(3072 * MB, commit));

        // 물리 예산은 1GB 그대로 — 커밋이 넉넉하면 빈 물리 3GB = 3컷(1,152MB 로 나눴다면 2컷)
        Assert.Equal(3, RenderLoadGovernor.ThrottleCutLimit(8, new RenderLoadSample(-1, 3 * GB, 64 * GB), free, commit));
    }

    // ───────────── 2. 렌더 결선(가짜 실행기 · 주입 표본기 · FastCutRender=false) ─────────────

    [Fact]
    public async Task DirectRender_At4096MBCommit_StartsAtOneCut_AndNamesCommitAsTheReason()
    {
        var project = DirectProject(3, "one");
        var profile = PhotoStoryRenderProfile.MasterFor(project);
        Assert.Same(PhotoStoryRenderProfile.Master, profile);
        const long commit = 4096 * MB;                                   // 예비 + 1,024MB 컷 2개 — 종전 예산이면 2컷
        Assert.Equal(2, RenderLoadGovernor.CommitCutCap(commit, RenderLoadGovernor.MasterCutFreeBytes));
        var peak = new int[1];
        var runner = PhotoStoryTwentyNinthPassTests.Runner(peak, clipDelayMs: 20);
        var svc = new PhotoStoryService(() => "ffmpeg", runner, PhotoStoryTwentyNinthPassTests.Stitcher(runner))
        {
            LoadSampler = () => new RenderLoadSample(-1, 64 * GB, commit),   // 물리는 넉넉 · 커밋만 4,096MB
        };
        var r = await svc.RenderWithProfileAsync(project, Path.Combine(_dir, "one", "full.mp4"), null, null, profile);
        _output.WriteLine(r.Message + " · peak=" + peak[0].ToString(Inv));
        Assert.True(r.Ok, r.Message);
        Assert.Equal(1, peak[0]);
        var baseLimit = PhotoStoryService.CutRenderConcurrency(profile.FastPreview);
        Assert.Contains("🧯 부하 가드 동시 " + baseLimit.ToString(Inv) + "→1컷(커밋 여유 4,096MB)", r.Message);
        Assert.DoesNotContain("빈 메모리 부족", r.Message);
        Assert.DoesNotContain("🧯 메모리 대기", r.Message);             // 상한 1 · 진입 판정(4,096 − 2,048 ≥ 1,152)도 통과
    }

    [Fact]
    public async Task DirectRender_WithTwoCutsOfCommitAboveTheReserve_RunsAtMostTwo()
    {
        var project = DirectProject(5, "two");
        var profile = PhotoStoryRenderProfile.MasterFor(project);
        var commit = RenderLoadGovernor.CommitReserveBytes + 2 * RenderLoadGovernor.CutCommitBytes(profile.FastPreview, profile.UpscaleMaster);
        Assert.Equal(4352 * MB, commit);                                 // 54차 고정 경계(예비 + 컷 2개)
        var peak = new int[1];
        var runner = PhotoStoryTwentyNinthPassTests.Runner(peak, clipDelayMs: 30);
        var svc = new PhotoStoryService(() => "ffmpeg", runner, PhotoStoryTwentyNinthPassTests.Stitcher(runner))
        {
            LoadSampler = () => new RenderLoadSample(-1, 64 * GB, commit),
        };
        var r = await svc.RenderWithProfileAsync(project, Path.Combine(_dir, "two", "full.mp4"), null, null, profile);
        _output.WriteLine(r.Message + " · peak=" + peak[0].ToString(Inv));
        Assert.True(r.Ok, r.Message);
        Assert.InRange(peak[0], 1, 2);
        var baseLimit = PhotoStoryService.CutRenderConcurrency(profile.FastPreview);
        Assert.Contains("🧯 부하 가드 동시 " + baseLimit.ToString(Inv) + "→2컷(커밋 여유 4,352MB)", r.Message);
        Assert.DoesNotContain("🧯 메모리 대기", r.Message);
    }
}
