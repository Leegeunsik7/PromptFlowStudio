using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using PromptFlowStudio.Services.AI;
using PromptFlowStudio.Services.Render;
using PromptFlowStudio.ViewModels;
using Xunit;

namespace PromptFlowStudio.Tests;

/// <summary>
/// 📸 포토 스토리 29차 — ① 🧯 부하 가드(CPU · 빈 메모리 → 컷 동시 실행 조절 · 메모리 대기) ② 🥁 비트 스냅 누적 오차 제거 · 🎨 이웃 컷 휘도 단차 진단 ·
/// 🧠 깊이 맵 상태 칩 · 🏁 아웃트로 로고 정합 ③ 🛡 편집 후 검수 무효화(체크리스트 '재검수 필요') ④ 화면 결선 · 반응형 기준.
/// 가짜 실행기로 흐름만 고정한다 — 부하 조건의 실제 렌더 시간(ABBA) · 실 ffmpeg 납품 실측 · 실화면 확인은 이 파일의 범위가 아니다.
/// </summary>
[Trait("Category", "FastUnit")]
public sealed class PhotoStoryTwentyNinthPassTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pfs_photostory_29th_" + Guid.NewGuid().ToString("N"));

    public PhotoStoryTwentyNinthPassTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private string Media(string name)
    {
        var p = Path.Combine(_dir, name);
        File.WriteAllText(p, "media");
        return p;
    }

    private static bool IsClip(string[] a) => Path.GetFileName(a[^1]).StartsWith("photo_", StringComparison.Ordinal);

    /// <summary>
    /// 가짜 실행기 — 출력 자리에 표식 파일만 쓴다. 컷 렌더(photo_*)는 동시 실행 수를 잰다(peak[0] = 최댓값).
    /// <paramref name="clipDelayMs"/> = '다른 컷이 끼어들지 않아야 함' 확인용 짧은 고정 지연 · <paramref name="firstClipGate"/> = 첫 컷을 신호가 올 때까지 붙잡는다(결정적).
    /// 두 await 모두 ConfigureAwait(false) — 첫 컷은 테스트 메서드에서 동기로 들어오므로 그대로 두면 테스트 프레임워크의(동시 실행 상한이 있는) 동기화 컨텍스트를 붙잡는다.
    /// 부하 중 그 연속이 빈 워커를 기다리는 동안 둘째 컷의 메모리 대기(폴 75회 = 15초)가 소진돼 함께 들어가 동시 2 · 29–48초로 깨졌다(단독 실행은 늘 통과).
    /// </summary>
    internal static FfmpegRunner Runner(int[] peak, int clipDelayMs = 0, Func<Task>? firstClipGate = null)
    {
        var running = 0;
        var clips = 0;
        return async (_, args, _) =>
        {
            var a = args.ToArray();
            if (IsClip(a))
            {
                var now = Interlocked.Increment(ref running);
                int seen;
                while (now > (seen = Volatile.Read(ref peak[0])) && Interlocked.CompareExchange(ref peak[0], now, seen) != seen) { }
                if (firstClipGate is not null && Interlocked.Increment(ref clips) == 1) await firstClipGate().ConfigureAwait(false);
                if (clipDelayMs > 0) await Task.Delay(clipDelayMs).ConfigureAwait(false);
                Interlocked.Decrement(ref running);
            }
            File.WriteAllText(a[^1], "out");
            return true;
        };
    }

    private static readonly FfmpegProber Probe1080 = (_, _, _) => Task.FromResult<StitchProbe?>(new StitchProbe(1920, 1080, HasAudio: false, Fps: 24));

    internal static Func<BrandOutro?, FFmpegVideoStitchService> Stitcher(FfmpegRunner runner)
        => outro => new FFmpegVideoStitchService(() => "ffmpeg", runner, Probe1080)
        {
            StreamSpecProber = static (_, _, _) => Task.FromResult<StitchStreamSpec?>(new StitchStreamSpec("h264", "yuv420p", null, 0, 0)),
            BrandOutroProvider = () => outro, OutroFontResolver = static () => null,
            SubtitlePostProcessorOverride = new PromptFlowStudio.Services.Export.SubtitlePostProcessor(Path.Combine(Path.GetTempPath(), "pfs_no_dict_" + Guid.NewGuid().ToString("N") + ".json")),
        };

    private PhotoStoryProject Project(int cuts, string tag)
    {
        var project = new PhotoStoryProject { AutoColorHarmonize = false, BrandOutro = false };
        var paths = new string[cuts];
        for (var i = 0; i < cuts; i++) paths[i] = Media(tag + "_" + i + ".jpg");
        Assert.Equal(cuts, PhotoStoryComposer.AddPhotos(project.Cards, paths).Added);
        return project;
    }

    // ───────────── 1. 🧯 부하 가드 — 순수 계산 ─────────────

    [Fact]
    public void ThrottleCutLimit_OnlyEverLowersTheLimit_ByCpuAndFreeMemory()
    {
        const long GB = 1L << 30;
        Assert.Equal(8, RenderLoadGovernor.ThrottleCutLimit(8, RenderLoadSample.Unknown, false));           // 모름 = 그대로
        Assert.Equal(8, RenderLoadGovernor.ThrottleCutLimit(8, new RenderLoadSample(84.9, -1), false));     // 바쁨 미만
        Assert.Equal(6, RenderLoadGovernor.ThrottleCutLimit(8, new RenderLoadSample(85, -1), false));       // 바쁨 = 3/4
        Assert.Equal(5, RenderLoadGovernor.ThrottleCutLimit(8, new RenderLoadSample(97, -1), false));       // 포화 = 5/8
        Assert.Equal(3, RenderLoadGovernor.ThrottleCutLimit(4, new RenderLoadSample(97, -1), false));
        Assert.Equal(2, RenderLoadGovernor.ThrottleCutLimit(2, new RenderLoadSample(100, -1), false));      // CPU 만으로는 2 아래로 내리지 않는다
        Assert.Equal(3, RenderLoadGovernor.ThrottleCutLimit(8, new RenderLoadSample(10, 3 * GB), false));   // 빈 메모리 ÷ 1GB
        Assert.Equal(1, RenderLoadGovernor.ThrottleCutLimit(8, new RenderLoadSample(10, 300L << 20), false));   // 심한 부족 = 1(멈추지는 않음)
        Assert.Equal(2, RenderLoadGovernor.ThrottleCutLimit(8, new RenderLoadSample(97, 2 * GB), false));   // 둘 중 더 낮은 쪽
        Assert.Equal(8, RenderLoadGovernor.ThrottleCutLimit(8, new RenderLoadSample(-1, 3 * GB), true));    // ⚡ 프리뷰 예산 256MB → 12 → 상한 8
        Assert.Equal(1, RenderLoadGovernor.ThrottleCutLimit(1, new RenderLoadSample(100, 0), false));
        for (var cpu = 0; cpu <= 100; cpu += 5)
            for (var gb = 0; gb <= 16; gb += 2)
                Assert.InRange(RenderLoadGovernor.ThrottleCutLimit(8, new RenderLoadSample(cpu, gb * GB), false), 1, 8);
    }

    [Fact]
    public void MemoryGate_AndCpuBusyMath_ArePure_AndTheSystemSamplerNeverThrows()
    {
        Assert.True(RenderLoadGovernor.MemoryAllowsAnotherCut(-1, false));                                   // 모름 = 허용
        Assert.False(RenderLoadGovernor.MemoryAllowsAnotherCut(RenderLoadGovernor.MasterCutFreeBytes - 1, false));
        Assert.True(RenderLoadGovernor.MemoryAllowsAnotherCut(RenderLoadGovernor.MasterCutFreeBytes, false));
        Assert.True(RenderLoadGovernor.MemoryAllowsAnotherCut(300L << 20, true));                            // ⚡ 프리뷰 예산은 더 작다
        Assert.Equal(75, RenderLoadGovernor.BusyPct(0, 0, 0, 50, 100, 100), 6);                              // 총 200 중 유휴 50
        Assert.Equal(0, RenderLoadGovernor.BusyPct(10, 10, 0, 110, 110, 0), 6);                              // 전부 유휴
        Assert.True(RenderLoadGovernor.BusyPct(0, 0, 0, 0, 0, 0) < 0);                                       // 빈 구간 = 모름

        var s = RenderLoadGovernor.Sample();                                                                 // 실제 OS 호출 — 값 범위만(부하는 환경마다 다르다)
        Assert.InRange(s.CpuBusyPct, -1, 100);
        Assert.True(s.AvailablePhysicalBytes > 0, "Windows 에서는 빈 물리 메모리를 읽을 수 있어야 한다: " + s.AvailablePhysicalBytes);
        RenderLoadGovernor.ResetCpuWindow();
    }

    // ───────────── 1-B. 🧯 부하 가드 — 렌더 결선 ─────────────

    [Fact]
    public async Task Render_WithOneCutOfFreeMemory_RunsCutsOneAtATime_AndSaysSo()
    {
        var peak = new int[1];
        var runner = Runner(peak, clipDelayMs: 30);
        var svc = new PhotoStoryService(() => "ffmpeg", runner, Stitcher(runner))
        {
            LoadSampler = static () => new RenderLoadSample(-1, RenderLoadGovernor.MasterCutFreeBytes),   // 컷 1개 예산만 비어 있음
        };
        var r = await svc.RenderAsync(Project(4, "one"), Path.Combine(_dir, "one", "full.mp4"), null, null);
        Assert.True(r.Ok, r.Message);
        Assert.Equal(1, peak[0]);
        Assert.Contains("🧯 부하 가드 동시 " + PhotoStoryService.CutRenderConcurrency(false) + "→1컷(빈 메모리 부족)", r.Message);
        Assert.DoesNotContain("🧯 메모리 대기", r.Message);   // 예산만큼은 비어 있다 → 컷을 붙잡지 않는다
    }

    [Fact]
    public async Task Render_WhenMemoryRunsOutMidRender_HoldsNewCutsUntilARunningOneEnds_ButNeverStalls()
    {
        var peak = new int[1];
        var calls = 0;
        // 표본 1 = 렌더 시작 · 2 = 첫 컷 진입 · 3 = 둘째 컷의 첫 확인 · 4 = 그다음 확인(둘째 컷은 이미 대기로 집계된 뒤) → 그때까지 첫 컷을 붙잡아
        // '도는 컷이 있는 동안의 대기' 를 결정적으로 만든다
        var secondCutPolled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runner = Runner(peak, firstClipGate: () => secondCutPolled.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        var svc = new PhotoStoryService(() => "ffmpeg", runner, Stitcher(runner))
        {
            // 시작 표본 = 넉넉(동시 실행 상한 그대로) → 그 뒤로는 계속 0 바이트(렌더 도중 메모리 고갈)
            LoadSampler = () =>
            {
                var c = Interlocked.Increment(ref calls);
                if (c >= 4) secondCutPolled.TrySetResult();
                return new RenderLoadSample(-1, c == 1 ? 64L << 30 : 0);
            },
        };
        var r = await svc.RenderAsync(Project(3, "hold"), Path.Combine(_dir, "hold", "full.mp4"), null, null);
        Assert.True(r.Ok, r.Message);                           // 부족해도 1컷씩은 진행 — 렌더는 끝난다
        Assert.Equal(1, peak[0]);
        Assert.Contains("🧯 메모리 대기", r.Message);
        Assert.DoesNotContain("🧯 부하 가드 동시", r.Message);   // 시작 상한은 줄지 않았다
    }

    [Fact]
    public async Task Render_WithInjectedRunnerAndNoSampler_OrAFixedLimit_SkipsTheGuardEntirely()
    {
        var peak = new int[1];
        var runner = Runner(peak);
        var plain = await new PhotoStoryService(() => "ffmpeg", runner, Stitcher(runner)).RenderAsync(Project(2, "plain"), Path.Combine(_dir, "plain", "full.mp4"), null, null);
        Assert.True(plain.Ok, plain.Message);
        Assert.DoesNotContain("🧯", plain.Message);

        var sampled = 0;
        var fixedSvc = new PhotoStoryService(() => "ffmpeg", runner, Stitcher(runner))
        {
            CutRenderLimit = 2,
            LoadSampler = () => { Interlocked.Increment(ref sampled); return new RenderLoadSample(100, 0); },
        };
        var fixedRun = await fixedSvc.RenderAsync(Project(2, "fixed"), Path.Combine(_dir, "fixed", "full.mp4"), null, null);
        Assert.True(fixedRun.Ok, fixedRun.Message);
        Assert.Equal(0, sampled);                                // 벤치 A/B — 상한 고정이면 표본기를 부르지도 않는다
        Assert.DoesNotContain("🧯", fixedRun.Message);

        var throwing = new PhotoStoryService(() => "ffmpeg", runner, Stitcher(runner)) { LoadSampler = static () => throw new InvalidOperationException("표본기 고장") };
        var guarded = await throwing.RenderAsync(Project(2, "throw"), Path.Combine(_dir, "throw", "full.mp4"), null, null);
        Assert.True(guarded.Ok, guarded.Message);                // 표본기 예외 = 모름(렌더는 그대로)
        Assert.DoesNotContain("🧯", guarded.Message);
    }

    // ───────────── 2. 🥁 비트 스냅 · 🎨 휘도 단차 · 🧠 깊이 상태 · 🏁 로고 ─────────────

    [Fact]
    public void BeatSnap_AnchorsEachBoundaryToThePlannedTimeline_SoErrorsDoNotPileUp()
    {
        // 2초 간격 비트 · 계획 3초 × 3컷(경계 3 · 6 · 9초). 종전(앞 컷 실제 길이 + 계획 길이 목표)은 매 컷이 2초로 당겨져 전체 6초(−3초)였다.
        var beats = new double[11];
        for (var i = 0; i < beats.Length; i++) beats[i] = i * 2.0;
        var snap = PhotoStoryComposer.SnapDurationsToBeats(new[] { 3.0, 3.0, 3.0 }, null, beats);
        Assert.Equal(3, snap.Snapped);
        Assert.Equal(new[] { 2.0, 4.0, 2.0 }, snap.DurationsSec);      // 둘째 경계는 계획 시각 6초의 비트에 정확히
        Assert.Equal(new[] { 2.0, 6.0, 8.0 }, snap.BoundariesSec);
        Assert.Equal(-1.0, snap.TotalDriftSec, 3);                     // 반 박자(1초) 안쪽
        Assert.Equal(0, snap.MaxBeatErrorSec, 4);

        var none = PhotoStoryComposer.SnapDurationsToBeats(new[] { 3.0, 3.0 }, null, null);
        Assert.Equal(0, none.Snapped);
        Assert.Equal(0, none.TotalDriftSec, 3);
        Assert.Equal(new[] { 3.0, 3.0 }, none.DurationsSec);
    }

    [Fact]
    public void AdjacentLumaStep_ReportsTheLargestJumpLeftAfterHarmonizing()
    {
        static SceneToneStats Gray(double y) => new(y, 0.2, y, y, y, 0);
        var (step, index) = SceneColorHarmonizer.MaxAdjacentLumaStep(new SceneToneStats?[] { Gray(0.2), Gray(0.2), Gray(0.8), Gray(0.8) });
        Assert.Equal(2, index);                                         // 2번 → 3번 컷
        Assert.InRange(step, 0.45, 0.51);                               // 감마 상한(0.80~1.25)에 걸려 0.276 ↔ 0.757 로 남는다
        Assert.True(step >= SceneColorHarmonizer.LumaStepNotice);
        Assert.True(step < 0.6, "보정 전 단차(0.6)보다는 줄어야 한다: " + step);

        Assert.Equal((0d, 0), SceneColorHarmonizer.MaxAdjacentLumaStep(new SceneToneStats?[] { Gray(0.5), Gray(0.5), Gray(0.5) }));
        Assert.Equal((0d, 0), SceneColorHarmonizer.MaxAdjacentLumaStep(new SceneToneStats?[] { Gray(0.2), null, Gray(0.8) }));   // 측정 실패 컷을 사이에 둔 쌍은 비교하지 않는다
        Assert.Equal((0d, 0), SceneColorHarmonizer.MaxAdjacentLumaStep(Array.Empty<SceneToneStats?>()));
    }

    private sealed class FakeDepthModel : IDepthMaskProvider
    {
        public string Name => "가짜 깊이 모델";
        public Task<string?> TryGetDepthMapAsync(string ffmpegPath, string imagePath, string workDir, CancellationToken ct) => Task.FromResult<string?>(null);
    }

    [Fact]
    public void DepthState_NamesTheMaskSource_WithoutTouchingTheSummaryOrTheVerdict()
    {
        Assert.Equal(PhotoStoryDepthSource.Ellipse, PhotoStoryDeliveryGate.DepthSourceOf(null));
        Assert.Equal(PhotoStoryDepthSource.Ellipse, PhotoStoryDeliveryGate.DepthSourceOf(EllipseDepthMaskProvider.Instance));
        Assert.Equal(PhotoStoryDepthSource.Sidecar, PhotoStoryDeliveryGate.DepthSourceOf(SidecarDepthMapProvider.Instance));
        Assert.Equal(PhotoStoryDepthSource.Measured, PhotoStoryDeliveryGate.DepthSourceOf(new FakeDepthModel()));

        var report = new PhotoStoryDeliveryReport(true, PhotoStoryDeliveryIssue.None, "요약");
        (string Text, string Level) State(PhotoStoryDepthSource source, bool dual, int maps, int fallbacks)
        {
            var r = PhotoStoryDeliveryGate.WithDepthState(report, source, dual, maps, fallbacks);
            Assert.Equal("요약", r.SummaryKo);
            Assert.True(r.IsDeliverable);
            return (r.DepthStateKo, r.DepthStateLevel);
        }
        Assert.Equal(("2.5D 꺼짐", "off"), State(PhotoStoryDepthSource.Sidecar, false, 3, 1));
        Assert.Equal(("사이드카 3컷", "ok"), State(PhotoStoryDepthSource.Sidecar, true, 3, 0));
        Assert.Equal(("실측 9컷", "ok"), State(PhotoStoryDepthSource.Measured, true, 9, 0));
        Assert.Equal(("사이드카 2컷 · 타원 대체 1컷", "info"), State(PhotoStoryDepthSource.Sidecar, true, 2, 1));
        Assert.Equal(("타원 대체 2컷(깊이 맵 불량)", "info"), State(PhotoStoryDepthSource.Sidecar, true, 0, 2));
        Assert.Equal(("타원 마스크(사이드카 없음)", "info"), State(PhotoStoryDepthSource.Sidecar, true, 0, 0));
        Assert.Equal(("타원 마스크(실측 결과 없음)", "info"), State(PhotoStoryDepthSource.Measured, true, 0, 0));
        Assert.Equal(("타원 마스크(공급자 없음)", "info"), State(PhotoStoryDepthSource.Ellipse, true, 0, 0));
        Assert.Equal("", report.DepthStateKo);                           // 미판정 보고서(프리뷰 · 종전 경로)는 빈 값 → 화면이 종전 문구로 폴백
    }

    [Fact]
    public void DeliveryGate_FlagsARequestedOutroLogoThatIsNotThere_EvenWhenTheTextOutroWasAppended()
    {
        var project = Project(2, "logo");
        project.BrandOutro = true;
        project.OutroCompany = "ACME";
        project.OutroLogoPath = Path.Combine(_dir, "없는_로고.png");
        var appended = new VideoStitchResult(true, false, "x.mp4", 2, "ok", OutroAppended: true);

        var missing = PhotoStoryDeliveryGate.Expect(project, 1920, 1080, 0);
        Assert.True(missing.Outro);                                      // 문구가 있어 아웃트로 자체는 붙는다
        Assert.True(missing.OutroLogoRequested);
        Assert.False(missing.OutroLogoUsable);
        var report = PhotoStoryDeliveryGate.Evaluate(missing, appended, null, probeAttempted: false);
        Assert.Equal(PhotoStoryDeliveryIssue.OutroLogoMissing, report.Issues);
        Assert.False(report.IsDeliverable);
        Assert.Contains("아웃트로 로고 누락", report.SummaryKo);

        var present = PhotoStoryDeliveryGate.Expect(project, 1920, 1080, 0, static _ => true);   // 주입 판정기 = 존재 여부만
        Assert.True(present.OutroLogoRequested && present.OutroLogoUsable);
        Assert.True(PhotoStoryDeliveryGate.Evaluate(present, appended, null, false).IsDeliverable);

        project.OutroLogoPath = null;
        var textOnly = PhotoStoryDeliveryGate.Expect(project, 1920, 1080, 0);
        Assert.False(textOnly.OutroLogoRequested);
        Assert.True(PhotoStoryDeliveryGate.Evaluate(textOnly, appended, null, false).IsDeliverable);

        project.OutroLogoPath = Path.Combine(_dir, "없는_로고.png");
        project.BrandOutro = false;                                      // 아웃트로를 끄면 로고 요청도 없다
        Assert.False(PhotoStoryDeliveryGate.Expect(project, 1920, 1080, 0).OutroLogoRequested);
    }

    // ───────────── 3. 🛡 편집 후 검수 무효화 ─────────────

    [Fact]
    public async Task ViewModel_MarksPreviewAndDeliveryChecksStale_AfterAnyEdit_AndClearsOnUndoOrRerender()
    {
        var runner = Runner(new int[1]);
        using var vm = new PhotoStoryViewModel(new PhotoStoryService(() => "ffmpeg", runner, Stitcher(runner)), null, static _ => Task.FromResult<TransitionSfxClip?>(null));
        Assert.Equal(2, vm.AddPhotos([Media("s0.jpg"), Media("s1.jpg")]));
        vm.Project.AutoColorHarmonize = false;
        vm.Project.BrandOutro = false;
        vm.NotifyOptionsChanged();
        Assert.False(vm.DeliveryStale);                                  // 렌더 전 = 무효화할 검수가 없다
        Assert.False(vm.PreviewStale);

        var master = await vm.RenderAsync(Path.Combine(_dir, "st1", "full.mp4"));
        Assert.True(master!.Ok, master.Message);
        var preview = await vm.RenderPreviewAsync(Path.Combine(_dir, "st1", "full_preview.mp4"));
        Assert.True(preview!.Ok, preview.Message);
        Assert.NotNull(vm.LastDelivery);
        Assert.False(vm.DeliveryStale);
        Assert.False(vm.PreviewStale);

        vm.SetCaption(0, "새 자막");                                      // 💬 자막 편집
        Assert.True(vm.DeliveryStale);
        Assert.True(vm.PreviewStale);
        Assert.NotNull(vm.LastDelivery);                                 // 직전 실측 값은 지우지 않는다(4칩 유지) — '재검수 필요' 표시만

        Assert.True(vm.Undo());                                          // 편집을 되돌리면 렌더한 구성과 같아진다
        Assert.False(vm.DeliveryStale);
        Assert.False(vm.PreviewStale);

        vm.SetDuration(1, 2.0);                                          // ✂ 컷 편집
        Assert.True(vm.DeliveryStale);
        Assert.True(vm.Move(0, 1));
        Assert.True(vm.PreviewStale);

        master = await vm.RenderAsync(Path.Combine(_dir, "st2", "full.mp4"));
        Assert.True(master!.Ok, master.Message);
        Assert.False(vm.DeliveryStale);                                  // 다시 본 렌더 = 본 렌더 검수만 풀린다
        Assert.True(vm.PreviewStale);                                    // 프리뷰는 여전히 편집 전 구성

        vm.Project.OutroSlogan = "새 문구";                               // 화면이 옵션을 직접 바꾸고 알리는 경로
        vm.NotifyOptionsChanged();
        Assert.True(vm.DeliveryStale);

        vm.Clear();
        Assert.False(vm.DeliveryStale);                                  // 결과가 없으면 무효화도 없다
    }

    // ───────────── 4. 화면 결선(소스 가드) · 반응형 기준 ─────────────

    private static string Root
    {
        get
        {
            var d = new DirectoryInfo(AppContext.BaseDirectory);
            while (d is not null && !File.Exists(Path.Combine(d.FullName, "CLAUDE.md"))) d = d.Parent;
            Assert.True(d is not null, "레포 루트(CLAUDE.md)를 찾을 수 없습니다.");
            return d!.FullName;
        }
    }

    private static int Count(string text, string needle) => Regex.Matches(text, Regex.Escape(needle)).Count;

    [Fact]
    public void Page_ShowsRecheckNeeded_KeepsTheFourResultChips_AndNamesTheDepthState()
    {
        var page = File.ReadAllText(Path.Combine(Root, "PromptFlowStudio", "Blazor", "Pages", "PhotoStory.razor"));
        Assert.Contains("Vm.PreviewStale", page);
        Assert.Contains("Vm.DeliveryStale", page);
        Assert.Contains("data-pst-recheck-preview=", page);
        Assert.Contains("data-pst-recheck-delivery=", page);
        Assert.Contains("data-pst-result-stale=", page);
        Assert.Contains("재검수 필요", page);
        Assert.Contains(".pst-ck li.stale::before", page);
        // 요약 4칩(판정 → ♻ → 🎞 → 🧠)은 그대로 — 무효화는 머리말 문구로만 알린다(칩을 늘리거나 줄이지 않는다)
        foreach (var chip in new[] { "verdict", "cache", "frames", "depth" })
            Assert.Equal(1, Count(page, "data-pst-chip=\"" + chip + "\""));
        Assert.Equal(4, Count(page, "data-pst-chip=\""));
        Assert.True(page.IndexOf("data-pst-chip=\"verdict\"", StringComparison.Ordinal) < page.IndexOf("data-pst-chip=\"cache\"", StringComparison.Ordinal));
        Assert.True(page.IndexOf("data-pst-chip=\"cache\"", StringComparison.Ordinal) < page.IndexOf("data-pst-chip=\"frames\"", StringComparison.Ordinal));
        Assert.True(page.IndexOf("data-pst-chip=\"frames\"", StringComparison.Ordinal) < page.IndexOf("data-pst-chip=\"depth\"", StringComparison.Ordinal));
        Assert.Contains("delivery.DepthStateKo", page);
        Assert.Contains("data-pst-depth-state=", page);
        Assert.Contains("data-pst-outro-logo=", page);
    }

    [Fact]
    public void Page_ResponsiveBaseline_IsTheDesktopMinimumWindowWidth_1040px()
    {
        // 반응형 · 줄바꿈 검증 기준 = 데스크톱 최소 창 폭 1040px(MainForm.MinimumSize). 720px 분기는 고배율 DPI · 모바일 뷰포트용이며
        // 데스크톱 100% 배율에서는 창을 그 폭까지 줄일 수 없다 — '720px 이하 미확인' 은 데스크톱 검증 항목이 아니다.
        // 이 테스트는 기준 수치와 CSS 분기가 서로 어긋나지 않는지만 고정한다(실화면 줄바꿈 확인은 별도 — 앱 실행 필요).
        var form = File.ReadAllText(Path.Combine(Root, "PromptFlowStudio", "MainForm.cs"));
        var min = Regex.Match(form, @"MinimumSize\s*=\s*new Size\((\d+),\s*(\d+)\)");
        Assert.True(min.Success, "MainForm.MinimumSize 를 찾을 수 없습니다.");
        var minWidth = int.Parse(min.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(1040, minWidth);

        var page = File.ReadAllText(Path.Combine(Root, "PromptFlowStudio", "Blazor", "Pages", "PhotoStory.razor"));
        var wide = Regex.Match(page, @"@@media \(max-width:(\d+)px\)\{ \.pst-cf-grid\{grid-template-columns:minmax\(0,1fr\)\} \}");
        Assert.True(wide.Success, "CF 작업대 1열 분기를 찾을 수 없습니다.");
        var breakpoint = int.Parse(wide.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
        Assert.True(breakpoint >= minWidth, "CF 작업대 1열 분기(" + breakpoint + "px)는 최소 창 폭(" + minWidth + "px)에서 걸려야 한다.");
        Assert.Contains("최소 창 폭 1040px", page);
        Assert.Contains("@@media (max-width:720px)", page);             // 고배율 DPI · 모바일용 분기는 유지
        Assert.Contains("overflow-wrap:anywhere", page);                 // 긴 체크리스트 값(파일명 · 아웃트로 카피)이 칸을 넘지 않게
    }
}

/// <summary>
/// 📸 29차 격리 — 메모리 대기(1-B) 흐름이 호출자의 동기화 컨텍스트를 한 번도 필요로 하지 않음을 결정적으로 고정한다(부하 전용 플레이크 회귀 방지).
/// 게시(Post)를 받아 두기만 하고 실행하지 않는 컨텍스트 = '워커가 끝내 비지 않는' 최악의 부하. 가짜 실행기의 await 가 그 컨텍스트를 붙잡으면
/// 첫 컷이 끝나지 않아 둘째 컷이 폴 75회(15초)를 다 쓰고 함께 들어간다(동시 2) — 이 테스트는 그때 대기 상한 초과로 실패한다.
/// 초 단위 벽시계 상한 단언 → SerialWallClock(docs/rules_testing.md).
/// </summary>
[Trait("Category", "FastUnit")]
[Collection("SerialWallClock")]
public sealed class PhotoStoryTwentyNinthPassIsolatedTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pfs_photostory_29th_iso_" + Guid.NewGuid().ToString("N"));

    public PhotoStoryTwentyNinthPassIsolatedTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    /// <summary>게시를 쌓아 두기만 하는 컨텍스트 — 끝나면 <see cref="ReleaseToThreadPool"/> 로 풀어 남은 연속이 새지 않게 한다.</summary>
    private sealed class HeldPostContext : SynchronizationContext
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<KeyValuePair<SendOrPostCallback, object?>> _held = new();
        private int _posts;
        public int Posts => Volatile.Read(ref _posts);
        public override void Post(SendOrPostCallback d, object? state) { Interlocked.Increment(ref _posts); _held.Enqueue(new(d, state)); }
        public override void Send(SendOrPostCallback d, object? state) => d(state);
        public override SynchronizationContext CreateCopy() => this;
        public void ReleaseToThreadPool()
        {
            while (_held.TryDequeue(out var w)) { var cb = w; ThreadPool.QueueUserWorkItem(_ => cb.Key(cb.Value)); }
        }
    }

    private static Task<T> StartUnder<T>(SynchronizationContext ctx, Func<Task<T>> start)
    {
        var prev = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(ctx);
        try { return start(); }   // 동기 앞부분(첫 컷의 가짜 실행기 진입까지)이 ctx 위에서 돈다
        finally { SynchronizationContext.SetSynchronizationContext(prev); }
    }

    private PhotoStoryProject Project(int cuts, string tag)
    {
        var project = new PhotoStoryProject { AutoColorHarmonize = false, BrandOutro = false };
        var paths = new string[cuts];
        for (var i = 0; i < cuts; i++) { paths[i] = Path.Combine(_dir, tag + "_" + i + ".jpg"); File.WriteAllText(paths[i], "media"); }
        Assert.Equal(cuts, PhotoStoryComposer.AddPhotos(project.Cards, paths).Added);
        return project;
    }

    [Fact]
    public async Task Render_MemoryHold_UnderAContextThatNeverRunsPosts_StaysOneCutAtATime_AndEndsInAboutHalfASecond()
    {
        var peak = new int[1];
        var calls = 0;
        var secondCutPolled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runner = PhotoStoryTwentyNinthPassTests.Runner(peak, firstClipGate: () => secondCutPolled.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        var svc = new PhotoStoryService(() => "ffmpeg", runner, PhotoStoryTwentyNinthPassTests.Stitcher(runner))
        {
            // 1-B 와 같은 표본 순서: 1 = 시작(넉넉) · 이후 0 바이트 · 4번째 확인에서 첫 컷을 놓아 준다
            LoadSampler = () =>
            {
                var c = Interlocked.Increment(ref calls);
                if (c >= 4) secondCutPolled.TrySetResult();
                return new RenderLoadSample(-1, c == 1 ? 64L << 30 : 0);
            },
        };
        var project = Project(3, "held");
        var held = new HeldPostContext();
        var sw = Stopwatch.StartNew();
        var render = StartUnder(held, () => svc.RenderAsync(project, Path.Combine(_dir, "held", "full.mp4"), null, null));
        try
        {
            var done = await Task.WhenAny(render, Task.Delay(TimeSpan.FromSeconds(10)));
            sw.Stop();
            var state = "elapsedMs=" + sw.ElapsedMilliseconds + " peak=" + Volatile.Read(ref peak[0]) + " samples=" + Volatile.Read(ref calls) + " posts=" + held.Posts;
            Assert.True(ReferenceEquals(done, render), "렌더가 10초 안에 끝나지 않았다(연속이 호출자 컨텍스트에 묶임): " + state);
            var r = await render;
            Assert.True(r.Ok, r.Message);
            Assert.Contains("🧯 메모리 대기", r.Message);
            Assert.True(Volatile.Read(ref peak[0]) == 1, "동시 실행은 1이어야 한다: " + state);
            Assert.True(held.Posts == 0, "어떤 연속도 호출자 컨텍스트에 게시되면 안 된다: " + state);
            // 실측 6회: 0.42–0.50 s · 표본 7 · 게시 0. 결함 경로는 둘째 컷이 폴 75회(15 s)를 다 쓴다 → 표본 수와 벽시계 둘 다 그 한참 아래여야 한다.
            Assert.True(Volatile.Read(ref calls) < RenderLoadGovernor.MemoryHoldMaxPolls, "메모리 대기 폴이 상한까지 돌았다: " + state);
            Assert.True(sw.ElapsedMilliseconds < 2000, "약 0.5 s 경로가 2 s 를 넘었다: " + state);
        }
        finally { held.ReleaseToThreadPool(); }
    }
}
