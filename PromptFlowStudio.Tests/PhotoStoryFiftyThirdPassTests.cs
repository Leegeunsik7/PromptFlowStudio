using System;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using PromptFlowStudio.Services.Render;
using Xunit;
using Xunit.Abstractions;

namespace PromptFlowStudio.Tests;

/// <summary>
/// 🧯 53차 — 컷 렌더 부하 가드에 시스템 커밋 여유 반영. eval52(앱 기본 가드)는 시작 6초 만에 커밋 여유 4,989 → 656MB,
/// eval53a(같은 경로 재현)는 p1 컷 6개 동시 4,951 → 2,641MB · p2 컷 5개 동시 3,930 → 1,110MB 로 감시기 중단 — 빈 물리 메모리(8.6GB)는 넉넉해 종전 가드가 손대지 않았다.
/// 고속 컷 ffmpeg 개인 커밋 실측(eval53a · eval53b 42개) 대부분 615~785MB · 휩 팬 1개 1,125MB → 컷 커밋 예산 1,152MB · 예비 2GB. 가짜 실행기 + 주입 표본기로 상한 · 대기 결선만 고정한다
/// (실제 커밋 추이는 실 ffmpeg 평가 원장 + 외부 감시기 범위).
/// </summary>
[Trait("Category", "FastUnit")]
public sealed class PhotoStoryFiftyThirdPassTests : IDisposable
{
    private const long MB = 1L << 20, GB = 1L << 30;
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private readonly ITestOutputHelper _output;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pfs_p53_" + Guid.NewGuid().ToString("N"));

    public PhotoStoryFiftyThirdPassTests(ITestOutputHelper output)
    {
        _output = output;
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private PhotoStoryProject Project(int cuts, string tag)
    {
        var project = new PhotoStoryProject { AutoColorHarmonize = false, BrandOutro = false };
        var paths = new string[cuts];
        for (var i = 0; i < cuts; i++) { paths[i] = Path.Combine(_dir, tag + "_" + i + ".jpg"); File.WriteAllText(paths[i], "media"); }
        Assert.Equal(cuts, PhotoStoryComposer.AddPhotos(project.Cards, paths).Added);
        return project;
    }

    // ───────────── 1. 순수 계산 ─────────────

    [Fact]
    public void CommitHeadroom_CapsCutsAboveTheReserve_NeverBelowOne_AndUnknownKeepsTheOldLimit()
    {
        long fastFree = RenderLoadGovernor.FastCutFreeBytes, fastCommit = RenderLoadGovernor.FastCutCommitBytes, reserve = RenderLoadGovernor.CommitReserveBytes;
        int Cap(long commitMb) => RenderLoadGovernor.ThrottleCutLimit(8, new RenderLoadSample(-1, 64 * GB, commitMb * MB), fastFree, fastCommit);
        foreach (var mb in new long[] { 500, 2048, 3199, 3200, 4351, 4352, 4989, 5219, 5639, 8602, 64 * 1024 })
            _output.WriteLine("commit " + mb.ToString(Inv) + " MB -> limit " + Cap(mb).ToString(Inv) + " · cap " + RenderLoadGovernor.CommitCutCap(mb * MB, fastCommit).ToString(Inv));

        Assert.Equal(1152 * MB, fastCommit);
        Assert.Equal(2 * GB, reserve);
        Assert.True(fastCommit > fastFree, "커밋 예산이 물리 예산보다 커야 한다(실측 최고 1,125MB > 640MB)");
        Assert.Equal(1, Cap(500));                     // 예비분보다 적어도 1컷은 진행(멈춤 없음)
        Assert.Equal(1, Cap(2048));                    // 예비분 = 여유 → 1
        Assert.Equal(1, Cap(3199));                    // 예비 + 컷 1개(3,200) 미만
        Assert.Equal(1, Cap(3200));                    // 예비 + 컷 1개
        Assert.Equal(1, Cap(4351));                    // 예비 + 컷 2개(4,352) 미만
        Assert.Equal(2, Cap(4352));                    // 예비 + 컷 2개
        Assert.Equal(2, Cap(4989));                    // eval52 시작 = 2컷
        Assert.Equal(3, Cap(5639));                    // eval53b p1 시작(800MB 예산일 때는 4컷)
        Assert.Equal(5, Cap(8602));
        Assert.Equal(8, Cap(64 * 1024));               // 넉넉하면 상한 그대로

        // 커밋 여유를 모르면(-1 · 2인자 표본 · 비 Windows) 종전 계산과 같다
        var physOnly = new RenderLoadSample(10, 3 * GB);
        Assert.Equal(-1, physOnly.AvailableCommitBytes);
        Assert.Equal(-1, RenderLoadSample.Unknown.AvailableCommitBytes);
        Assert.Equal(RenderLoadGovernor.ThrottleCutLimit(8, physOnly, fastFree), RenderLoadGovernor.ThrottleCutLimit(8, physOnly, fastFree, fastCommit));
        Assert.Equal(int.MaxValue, RenderLoadGovernor.CommitCutCap(-1, fastCommit));

        // CPU · 빈 물리 메모리 · 커밋 중 가장 낮은 쪽
        Assert.Equal(1, RenderLoadGovernor.ThrottleCutLimit(8, new RenderLoadSample(97, 64 * GB, 3200 * MB), fastFree, fastCommit));    // 커밋 1 < CPU 5
        Assert.Equal(5, RenderLoadGovernor.ThrottleCutLimit(8, new RenderLoadSample(97, 64 * GB, 64 * GB), fastFree, fastCommit));      // CPU 5/8
        Assert.Equal(3, RenderLoadGovernor.ThrottleCutLimit(8, new RenderLoadSample(-1, 3 * fastFree, 64 * GB), fastFree, fastCommit)); // 물리 3

        // 프로파일별 커밋 예산: 고속 = 실측 · 프리뷰 = 물리 예산 · 1080p 직접 = 55차 실측 분리(종전 물리 예산과 같게 → PhotoStoryFiftyFifthPassTests)
        Assert.Equal(fastCommit, RenderLoadGovernor.CutCommitBytes(fastPreview: false, upscaleMaster: true));
        Assert.Equal(RenderLoadGovernor.PreviewCutFreeBytes, RenderLoadGovernor.CutCommitBytes(true, false));
        Assert.Equal(RenderLoadGovernor.MasterCutCommitBytes, RenderLoadGovernor.CutCommitBytes(false, false));
    }

    [Fact]
    public void AnotherCut_NeedsTheReservePlusOneCutOfCommit_AndFreePhysicalMemory()
    {
        long fastFree = RenderLoadGovernor.FastCutFreeBytes, fastCommit = RenderLoadGovernor.FastCutCommitBytes, reserve = RenderLoadGovernor.CommitReserveBytes;
        Assert.True(RenderLoadGovernor.CommitAllowsAnotherCut(reserve + fastCommit, fastCommit));
        Assert.False(RenderLoadGovernor.CommitAllowsAnotherCut(reserve + fastCommit - 1, fastCommit));
        Assert.True(RenderLoadGovernor.CommitAllowsAnotherCut(-1, fastCommit));   // 모름 = 허용(종전)

        Assert.True(RenderLoadGovernor.LoadAllowsAnotherCut(new RenderLoadSample(-1, fastFree, reserve + fastCommit), fastFree, fastCommit));
        Assert.False(RenderLoadGovernor.LoadAllowsAnotherCut(new RenderLoadSample(-1, 64 * GB, reserve), fastFree, fastCommit));        // 커밋만 부족
        Assert.False(RenderLoadGovernor.LoadAllowsAnotherCut(new RenderLoadSample(-1, fastFree - 1, 64 * GB), fastFree, fastCommit));   // 물리만 부족
        Assert.True(RenderLoadGovernor.LoadAllowsAnotherCut(RenderLoadSample.Unknown, fastFree, fastCommit));
    }

    /// <summary>
    /// eval52 · eval53a · eval53b 실측 재생 — 16코어 · 48,625MB PC 의 고속 렌더 기본 상한, 렌더 직전 표본(빈 물리 · 커밋 여유), 고속 컷 커밋 실측 최고 1,125MB.
    /// 종전 가드(물리만)는 상한을 그대로 둬 컷 6개 · 5개가 한꺼번에 떴고, 커밋 가드는 상한을 줄여 모든 컷이 최고치여도 예비분 위에 남긴다.
    /// </summary>
    [Fact]
    public void Eval52Replay_CommitGuardKeepsTheWorstCaseAboveTheReserve_WhereThePhysicalGuardDidNot()
    {
        const long MeasuredCutCommitMb = 1125;
        var baseLimit = PhotoStoryService.CutRenderConcurrency(false, 16, 48625 * MB);
        long fastFree = RenderLoadGovernor.FastCutFreeBytes, fastCommit = RenderLoadGovernor.FastCutCommitBytes, reserveMb = RenderLoadGovernor.CommitReserveBytes / MB;
        // 기대 상한(expect) = 측정 실행 출력(종전은 모두 8) · eval52 는 빈 물리 기록이 없어 eval53a 시작값(8,629MB · 어느 행도 물리 상한 5,120MB 이하가 아니라 결과와 무관)
        foreach (var (tag, physMb, commitMb, cuts, expect) in new[] { ("eval52 start", 8629L, 4989L, 6, 2), ("eval53a start", 8629L, 5219L, 6, 2), ("eval53a p1", 8341L, 4951L, 6, 2), ("eval53a p2", 7815L, 3930L, 5, 1), ("eval53b p1", 7751L, 5639L, 6, 3), ("eval53b p2", 7178L, 4631L, 5, 2) })   // 물리 = 감시기 직전 표본 · 커밋 = 원장 렌더 직전 표본
        {
            var oldLimit = RenderLoadGovernor.ThrottleCutLimit(baseLimit, new RenderLoadSample(-1, physMb * MB), fastFree);
            var newLimit = RenderLoadGovernor.ThrottleCutLimit(baseLimit, new RenderLoadSample(-1, physMb * MB, commitMb * MB), fastFree, fastCommit);
            var oldWorst = commitMb - Math.Min(oldLimit, cuts) * MeasuredCutCommitMb;
            var newWorst = commitMb - Math.Min(newLimit, cuts) * MeasuredCutCommitMb;
            _output.WriteLine(tag + ": base " + baseLimit.ToString(Inv) + " · old " + oldLimit.ToString(Inv) + " (worst " + oldWorst.ToString(Inv) + " MB) · new " + newLimit.ToString(Inv) + " (worst " + newWorst.ToString(Inv) + " MB)");
            Assert.Equal(8, oldLimit);
            Assert.Equal(expect, newLimit);
            Assert.True(oldLimit >= cuts, tag + ": 종전 가드는 컷을 줄이지 않았다");
            Assert.True(newWorst >= reserveMb, tag + ": 커밋 가드 최악 " + newWorst.ToString(Inv) + " MB < 예비 " + reserveMb.ToString(Inv));
        }
    }

    // ───────────── 2. 렌더 결선(가짜 실행기 · 주입 표본기) ─────────────

    [Fact]
    public async Task Render_WithTwoCutsOfCommitAboveTheReserve_RunsAtMostTwo_AndNamesCommitAsTheReason()
    {
        var peak = new int[1];
        var runner = PhotoStoryTwentyNinthPassTests.Runner(peak, clipDelayMs: 30);
        var profile = PhotoStoryRenderProfile.Fast;
        var commit = RenderLoadGovernor.CommitReserveBytes + 2 * RenderLoadGovernor.CutCommitBytes(profile.FastPreview, profile.UpscaleMaster);
        var svc = new PhotoStoryService(() => "ffmpeg", runner, PhotoStoryTwentyNinthPassTests.Stitcher(runner))
        {
            LoadSampler = () => new RenderLoadSample(-1, 64 * GB, commit),   // 물리는 넉넉 · 커밋은 예비 + 컷 2개
        };
        var r = await svc.RenderWithProfileAsync(Project(5, "two"), Path.Combine(_dir, "two", "full.mp4"), null, null, profile);
        _output.WriteLine(r.Message);
        Assert.True(r.Ok, r.Message);
        Assert.InRange(peak[0], 1, 2);
        var baseLimit = PhotoStoryService.CutRenderConcurrency(profile.FastPreview);
        Assert.Contains("🧯 부하 가드 동시 " + baseLimit.ToString(Inv) + "→2컷(커밋 여유 " + (commit / MB).ToString("#,0", Inv) + "MB)", r.Message);
        Assert.DoesNotContain("빈 메모리 부족", r.Message);
        Assert.DoesNotContain("🧯 메모리 대기", r.Message);   // 2컷까지는 진입 판정도 통과
    }

    [Fact]
    public async Task Render_WhenCommitRunsOutMidRender_HoldsNewCutsUntilARunningOneEnds_ButNeverStalls()
    {
        var peak = new int[1];
        var calls = 0;
        // 29차 1-B 와 같은 표본 순서(1 = 렌더 시작 · 2 = 첫 컷 진입 · 3 = 둘째 컷 첫 확인 · 4 = 그다음) — 물리 메모리는 늘 넉넉, 커밋만 시작 뒤 예비분으로 떨어진다
        var secondCutPolled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runner = PhotoStoryTwentyNinthPassTests.Runner(peak, firstClipGate: () => secondCutPolled.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        var svc = new PhotoStoryService(() => "ffmpeg", runner, PhotoStoryTwentyNinthPassTests.Stitcher(runner))
        {
            LoadSampler = () =>
            {
                var c = Interlocked.Increment(ref calls);
                if (c >= 4) secondCutPolled.TrySetResult();
                return new RenderLoadSample(-1, 64 * GB, c == 1 ? 64 * GB : RenderLoadGovernor.CommitReserveBytes);
            },
        };
        var r = await svc.RenderWithProfileAsync(Project(3, "hold"), Path.Combine(_dir, "hold", "full.mp4"), null, null, PhotoStoryRenderProfile.Fast);
        _output.WriteLine(r.Message + " · samples=" + Volatile.Read(ref calls).ToString(Inv));
        Assert.True(r.Ok, r.Message);                            // 부족해도 1컷씩은 진행 — 렌더는 끝난다
        Assert.Equal(1, peak[0]);
        Assert.Contains("🧯 메모리 대기", r.Message);
        Assert.DoesNotContain("🧯 부하 가드 동시", r.Message);    // 시작 상한은 줄지 않았다(시작 표본은 넉넉)
    }

    // ───────────── 3. 실제 조회(Windows) ─────────────

    [Fact]
    public void Sample_ReadsCommitHeadroom_OnWindows()
    {
        var s = RenderLoadGovernor.Sample();
        var direct = RenderLoadGovernor.AvailableCommitBytes();
        _output.WriteLine("commit MB sample=" + (s.AvailableCommitBytes / MB).ToString(Inv) + " direct=" + (direct / MB).ToString(Inv) + " · phys MB=" + (s.AvailablePhysicalBytes / MB).ToString(Inv));
        if (!OperatingSystem.IsWindows()) { Assert.Equal(-1, s.AvailableCommitBytes); return; }
        Assert.True(s.AvailableCommitBytes > 0, "커밋 여유 조회 실패");
        Assert.True(direct > 0, "커밋 여유 직접 조회 실패");
        Assert.True(s.AvailablePhysicalBytes > 0, "물리 메모리 조회 실패(53차 공용 조회 경로)");
    }
}
