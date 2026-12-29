using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using PromptFlowStudio.Services.Render;
using Xunit;
using Xunit.Abstractions;

namespace PromptFlowStudio.Tests;

/// <summary>
/// 🧯 54차 — 커밋 여유 예비분(2,048MB) 근접 경계: 최소 동시성 · 대기 사유 일관성.
/// 53차는 시작 상한을 커밋 여유로 1컷까지 줄였지만, 렌더 도중 새 컷 진입 대기는 빈 물리 메모리와 같은 15초 탈출(75회)을 써서
/// 커밋 여유가 예비분 밑이어도 15초 뒤 2컷째가 떴고, 대기 문구는 사유 없이 '🧯 메모리 대기 N컷' 이었다(시작 상한은 '(커밋 여유 NMB)' · '(빈 메모리 부족)' 로 구분).
/// 54차: 커밋 여유 부족 대기는 시한 없음(도는 컷이 끝나면 0 → 1 선점으로 1컷씩 · 멈춤 없음) · 빈 메모리 부족은 종전 15초 탈출 유지 · 대기 문구에 사유 꼬리.
/// 대기 횟수 경계는 확인 간격 주입(<see cref="PhotoStoryService.LoadHoldPoll"/> 1ms)으로 짧게 재현한다(경계 판정은 횟수).
/// </summary>
[Trait("Category", "FastUnit")]
public sealed class PhotoStoryFiftyFourthPassTests : IDisposable
{
    private const long MB = 1L << 20, GB = 1L << 30;
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private static readonly TimeSpan FastPoll = TimeSpan.FromMilliseconds(1);
    private readonly ITestOutputHelper _output;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pfs_p54_" + Guid.NewGuid().ToString("N"));

    public PhotoStoryFiftyFourthPassTests(ITestOutputHelper output)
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

    /// <summary>첫 컷 붙잡기 — 조건이 서거나 20초 상한(무한 대기 차단). 29차 주의대로 ConfigureAwait(false).</summary>
    private static async Task HoldUntilAsync(Func<bool> done)
    {
        var sw = Stopwatch.StartNew();
        while (!done() && sw.Elapsed < TimeSpan.FromSeconds(20)) await Task.Delay(2).ConfigureAwait(false);
    }

    // ───────────── 1. 순수 계산 ─────────────

    [Fact]
    public void HoldContinues_PhysicalShortEscapesAtTheCap_CommitShortNeverDoes()
    {
        var cap = RenderLoadGovernor.MemoryHoldMaxPolls;
        Assert.Equal(75, cap);                                          // 29차 값(75 × 200ms = 15초)
        Assert.True(RenderLoadGovernor.HoldContinues(0, false));
        Assert.True(RenderLoadGovernor.HoldContinues(cap - 1, false));
        Assert.False(RenderLoadGovernor.HoldContinues(cap, false));     // 빈 메모리 부족 = 종전 15초 탈출
        Assert.True(RenderLoadGovernor.HoldContinues(cap, true));       // 커밋 여유 부족 = 탈출 없음
        Assert.True(RenderLoadGovernor.HoldContinues(100 * cap, true));
    }

    [Fact]
    public void HoldReasonSuffix_NamesTheShortResource_InTheStartReasonWords()
    {
        Assert.Equal("", RenderLoadGovernor.HoldReasonSuffix(0, 0));
        Assert.Equal("(빈 메모리 부족)", RenderLoadGovernor.HoldReasonSuffix(2, 0));
        Assert.Equal("(커밋 여유 부족)", RenderLoadGovernor.HoldReasonSuffix(2, 2));
        Assert.Equal("(빈 메모리 부족 2 + 커밋 여유 부족 1)", RenderLoadGovernor.HoldReasonSuffix(3, 1));
        Assert.DoesNotContain(" · ", RenderLoadGovernor.HoldReasonSuffix(3, 1));   // 메시지 조각 구분자와 겹치지 않음(PromptEval 원장 가드 열이 조각째 옮긴다)
    }

    [Fact]
    public void NearTheReserve_StartCapAndEntryCheckAgree_ForEveryProfileBudget()
    {
        long reserve = RenderLoadGovernor.CommitReserveBytes;
        foreach (var (name, budget) in new[] { ("fast", RenderLoadGovernor.CutCommitBytes(false, true)), ("preview", RenderLoadGovernor.CutCommitBytes(true, false)), ("master", RenderLoadGovernor.CutCommitBytes(false, false)) })
            foreach (var avail in new[] { 0L, reserve - budget, reserve - 1, reserve, reserve + budget - 1, reserve + budget, reserve + 2 * budget - 1, reserve + 2 * budget })
            {
                var cap = RenderLoadGovernor.CommitCutCap(avail, budget);
                var another = RenderLoadGovernor.CommitAllowsAnotherCut(avail, budget);
                _output.WriteLine(name + " budget " + (budget / MB).ToString(Inv) + " MB · avail " + (avail / MB).ToString(Inv) + " MB -> cap " + cap.ToString(Inv) + " · another " + another);
                Assert.True(cap >= 1, name + ": 최소 동시성 1(멈춤 없음)");
                if (!another) Assert.Equal(1, cap);                     // 컷 1개를 더 못 받으면 시작 상한도 최소
                if (cap >= 2) Assert.True(another, name + ": 시작이 2컷 이상이면 빈 상태 진입도 허용");
            }
        // 경계 값은 53차 고정값 그대로(고속: 예비 + 컷 1개 = 3,200MB · 컷 2개 = 4,352MB)
        Assert.False(RenderLoadGovernor.CommitAllowsAnotherCut(3199 * MB, RenderLoadGovernor.FastCutCommitBytes));
        Assert.True(RenderLoadGovernor.CommitAllowsAnotherCut(3200 * MB, RenderLoadGovernor.FastCutCommitBytes));
        Assert.Equal(1, RenderLoadGovernor.CommitCutCap(4351 * MB, RenderLoadGovernor.FastCutCommitBytes));
        Assert.Equal(2, RenderLoadGovernor.CommitCutCap(4352 * MB, RenderLoadGovernor.FastCutCommitBytes));
    }

    // ───────────── 2. 렌더 결선(가짜 실행기 · 주입 표본기 · 확인 간격 1ms) ─────────────

    [Fact]
    public async Task JustBelowTheReservePlusOneCut_StartsAtOneCut_AndNeverCountsAWait()
    {
        var peak = new int[1];
        var runner = PhotoStoryTwentyNinthPassTests.Runner(peak, clipDelayMs: 20);
        var profile = PhotoStoryRenderProfile.Fast;
        var commit = RenderLoadGovernor.CommitReserveBytes + RenderLoadGovernor.CutCommitBytes(profile.FastPreview, profile.UpscaleMaster) - 1;   // 컷 1개도 예비분 위에 못 얹는다
        var svc = new PhotoStoryService(() => "ffmpeg", runner, PhotoStoryTwentyNinthPassTests.Stitcher(runner))
        {
            LoadHoldPoll = FastPoll,
            LoadSampler = () => new RenderLoadSample(-1, 64 * GB, commit),
        };
        var r = await svc.RenderWithProfileAsync(Project(3, "edge"), Path.Combine(_dir, "edge", "full.mp4"), null, null, profile);
        _output.WriteLine(r.Message + " · peak=" + peak[0].ToString(Inv));
        Assert.True(r.Ok, r.Message);
        Assert.Equal(1, peak[0]);
        var baseLimit = PhotoStoryService.CutRenderConcurrency(profile.FastPreview);
        Assert.Contains("🧯 부하 가드 동시 " + baseLimit.ToString(Inv) + "→1컷(커밋 여유 " + (commit >> 20).ToString("#,0", Inv) + "MB)", r.Message);
        Assert.DoesNotContain("🧯 메모리 대기", r.Message);   // 상한 1 = 늘 빈 상태 진입(0 → 1 선점) → 대기로 세지 않는다
    }

    [Fact]
    public async Task CommitShortMidRender_KeepsOneCutAtATime_PastTheFifteenSecondEscape()
    {
        var peak = new int[1];
        var calls = 0;
        var threshold = 2 + RenderLoadGovernor.MemoryHoldMaxPolls + 10;   // 시작 1 + 첫 컷 1 + 둘째 컷이 탈출 경계(75회)를 넘겨 10회 더
        var runner = PhotoStoryTwentyNinthPassTests.Runner(peak, firstClipGate: () => HoldUntilAsync(() => Volatile.Read(ref calls) >= threshold || Volatile.Read(ref peak[0]) >= 2));
        var svc = new PhotoStoryService(() => "ffmpeg", runner, PhotoStoryTwentyNinthPassTests.Stitcher(runner))
        {
            LoadHoldPoll = FastPoll,
            LoadSampler = () => Interlocked.Increment(ref calls) == 1
                ? new RenderLoadSample(-1, 64 * GB, 64 * GB)                                 // 시작: 넉넉(상한 그대로)
                : new RenderLoadSample(-1, 64 * GB, RenderLoadGovernor.CommitReserveBytes),   // 뒤: 물리는 넉넉 · 커밋은 예비분(컷 1개도 못 받음)
        };
        var r = await svc.RenderWithProfileAsync(Project(2, "commit"), Path.Combine(_dir, "commit", "full.mp4"), null, null, PhotoStoryRenderProfile.Fast);
        _output.WriteLine(r.Message + " · samples=" + Volatile.Read(ref calls).ToString(Inv) + " · peak=" + peak[0].ToString(Inv));
        Assert.True(r.Ok, r.Message);                                    // 멈춤 없음 — 첫 컷이 끝나면 둘째 컷이 0 → 1 선점으로 들어간다
        Assert.Equal(1, peak[0]);                                        // 탈출 경계를 넘겨도 2컷째가 뜨지 않았다
        Assert.True(Volatile.Read(ref calls) >= threshold, "둘째 컷이 탈출 경계를 넘겨 기다리지 않았다: " + Volatile.Read(ref calls).ToString(Inv));
        Assert.Contains("🧯 메모리 대기 1컷(커밋 여유 부족)", r.Message);
        Assert.DoesNotContain("🧯 부하 가드 동시", r.Message);             // 시작 상한은 줄지 않았다(시작 표본은 넉넉)
    }

    [Fact]
    public async Task PhysicalShortMidRender_StillEscapesAtTheCap_AndSaysSo()
    {
        var peak = new int[1];
        var calls = 0;
        var runner = PhotoStoryTwentyNinthPassTests.Runner(peak, firstClipGate: () => HoldUntilAsync(() => Volatile.Read(ref peak[0]) >= 2));
        var svc = new PhotoStoryService(() => "ffmpeg", runner, PhotoStoryTwentyNinthPassTests.Stitcher(runner))
        {
            LoadHoldPoll = FastPoll,
            LoadSampler = () => Interlocked.Increment(ref calls) == 1
                ? new RenderLoadSample(-1, 64 * GB, 64 * GB)                                 // 시작: 넉넉
                : new RenderLoadSample(-1, 1 * MB, 64 * GB),                                 // 뒤: 커밋은 넉넉 · 빈 물리만 부족
        };
        var r = await svc.RenderWithProfileAsync(Project(2, "phys"), Path.Combine(_dir, "phys", "full.mp4"), null, null, PhotoStoryRenderProfile.Fast);
        _output.WriteLine(r.Message + " · samples=" + Volatile.Read(ref calls).ToString(Inv) + " · peak=" + peak[0].ToString(Inv));
        Assert.True(r.Ok, r.Message);
        Assert.Equal(2, peak[0]);                                        // 종전대로 경계(75회) 뒤 그대로 진행(빈 메모리는 OS 페이징)
        Assert.True(Volatile.Read(ref calls) >= 2 + RenderLoadGovernor.MemoryHoldMaxPolls, "둘째 컷이 경계 전에 들어갔다: " + Volatile.Read(ref calls).ToString(Inv));
        Assert.Contains("🧯 메모리 대기 1컷(빈 메모리 부족)", r.Message);
    }
}
