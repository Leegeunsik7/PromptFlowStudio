using System.Diagnostics;
using Microsoft.Extensions.Configuration;
using PromptFlowStudio.Services.Batch;
using PromptFlowStudio.Services.Engines;
using PromptFlowStudio.Services.Gallery;
using PromptFlowStudio.Services.Render;
using PromptFlowStudio.Services.Storyboard;
using PromptFlowStudio.Services.Wan;
using PromptFlowStudio.ViewModels;

namespace PromptFlowStudio.Tests;

/// <summary>
/// 🧪 모의 Wan 2.1(URL 응답) + 실제 FFmpeg — 스토리보드 렌더 파이프라인 회귀.
///   ① 1컷: 컷 작업에 OutputPath 가 없어 Wan URL 이 로컬로 저장되지 않고 URL 만으로 Completed → 「1/1컷 렌더 완료」 허위 · MP4 없음.
///      또 1컷 그룹은 합본 조건(2~8컷) 밖이라 최종 파일 저장 · 갤러리 등록이 아예 실행되지 않았다.
///   ② 「+ 새 컷 추가」로 늘린 4번째 컷이 원클릭 제작 시 3컷 재구성(NeedsCompose)으로 사라졌다.
///   ③ 실패(URL 저장 불가 · 다운로드 실패 · FFmpeg 합성 실패)는 「렌더 완료」 없이 단계별 원인으로 기록돼야 한다.
/// </summary>
public sealed class StoryboardRenderPipelineE2eTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pfs_sbpipe_" + Guid.NewGuid().ToString("N"));
    private static readonly EngineConfigService EmptyCfg = new(new ConfigurationBuilder().Build());

    public StoryboardRenderPipelineE2eTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    /// <summary>실제 FFmpeg — PATH/번들 → PFS_FFMPEG → 실사용자 LocalAppData 자동 설치본(테스트는 AppData 격리라 별도 탐색).</summary>
    private static string? Ffmpeg()
    {
        var p = CliPathResolver.GetExecutablePath("ffmpeg", "ffmpeg.exe");
        if (p is not null) return p;
        if (Environment.GetEnvironmentVariable("PFS_FFMPEG") is { Length: > 0 } env && File.Exists(env)) return env;
        var local = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PromptFlowStudio", "Tools", "ffmpeg", "bin", OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg");
        return File.Exists(local) ? local : null;
    }

    /// <summary>실제 FFmpeg 로 3초 H.264+AAC 원본 클립 생성(모의 Wan 다운로드 원본).</summary>
    private static async Task<string> MakeSourceClipAsync(string ffmpeg, string path)
    {
        var psi = new ProcessStartInfo(ffmpeg) { UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true, CreateNoWindow = true };
        foreach (var a in new[] { "-y", "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "testsrc2=size=640x360:rate=24", "-f", "lavfi", "-i", "sine=frequency=440:sample_rate=44100",
                     "-t", "3", "-c:v", "libx264", "-pix_fmt", "yuv420p", "-c:a", "aac", "-shortest", path })
            psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var err = p.StandardError.ReadToEndAsync();
        await p.WaitForExitAsync();
        Assert.True(p.ExitCode == 0, "원본 클립 생성 실패: " + await err);
        return path;
    }

    /// <summary>ComfyUI 오프라인 → Cloud(모의 Wan) 자동 전환 · 다운로더 주입.</summary>
    private static VideoEngineRenderExecutionEngine CloudEngine(Func<string, string, CancellationToken, Task> downloader)
    {
        var cloud = new EngineRoutingAndProjectExportTests.CloudFake(enabled: true);
        return new VideoEngineRenderExecutionEngine(new VideoEngineSelector(new IVideoGenerationEngine[] { new ComfyUiVideoEngine(EmptyCfg), cloud }, EmptyCfg), null, null)
        {
            RenderMode = () => RenderEngineKind.ComfyUi,
            ForceSimulation = () => false,
            BlockSilentMock = true,
            ComfyOnline = () => false,
            Downloader = downloader,
            MockFfmpeg = () => throw new InvalidOperationException("Mock 생성 금지"),
        };
    }

    private static Func<string, string, CancellationToken, Task> CopyFrom(string src)
        => (url, dest, _) => { Assert.StartsWith("https://", url, StringComparison.Ordinal); File.Copy(src, dest, overwrite: true); return Task.CompletedTask; };

    [Fact]
    public async Task SingleCut_MockWanUrl_DownloadsLocalMp4_FinalizesOver10KB_AndAppearsInGallery()
    {
        // 결정적 계약(ffmpeg 무관): 1컷 완료 = 최종 마무리 대상 · 합본(2~8)과 분리
        Assert.True(StoryboardQuickStart.IsFinalizeReady(1, 1));
        Assert.True(StoryboardQuickStart.IsSingleCutComplete(1, 1));
        Assert.False(StoryboardQuickStart.IsGroupComplete(1, 1));
        Assert.False(StoryboardQuickStart.IsFinalizeReady(1, 0));
        Assert.Equal("✅ 1컷 영상 완성! (미디어 갤러리 등록)", StoryboardQuickStart.ProgressLabel(1, 1, false, true));

        var ff = Ffmpeg();
        if (ff is null) return;   // FFmpeg 미설치 환경 — 실물 검증 생략(결정적 계약은 위에서 검증)
        var src = await MakeSourceClipAsync(ff, Path.Combine(_dir, "wan_src.mp4"));
        var media = Path.Combine(_dir, "media");

        using var vm = new StoryboardViewModel(new StoryboardSequencerService());
        vm.AddCut("sleeping baby in warm morning light, slow dolly in");
        using var q = new RenderQueueService(TimeSpan.Zero, autoStart: false, CloudEngine(CopyFrom(src)));
        Assert.Equal(1, vm.DispatchToRenderQueue(q, "1280x720", outputDirectory: media));
        var job = q.Snapshot()[0];
        Assert.Equal(StoryboardViewModel.CutOutputPath(media, vm.LastDispatchGroupId!, 1), job.OutputPath);   // 이전: null → Wan URL 미다운로드

        await q.ProcessQueueAsync(CancellationToken.None);

        Assert.Equal(BatchJobStatus.Completed, job.Status);
        Assert.Equal(RenderEngineKind.Cloud, job.EngineKind);
        Assert.True(StoryboardQuickStart.IsPlayableOutput(job.ResultPath), "컷 클립 로컬 MP4 ≥10KB: " + job.ResultPath);
        var live = StoryboardQuickStart.BuildLiveStatus(q.Snapshot(), vm.LastDispatchGroupId, DateTimeOffset.UtcNow);
        Assert.True(StoryboardQuickStart.IsFinalizeReady(live.Total, live.Done));

        // 최종 마무리 — 스토리보드 합본과 동일한 검증 서비스(StoryboardStitchService)로 1컷 최종본 저장
        Assert.True(StoryboardStitchService.TryCollectGroupCuts(q.Snapshot(), vm.LastDispatchGroupId, out var cuts));
        Assert.True(StoryboardQuickStart.ShouldFinalizeSingle(cuts));
        var output = StoryboardStitchService.BuildSingleCutOutputPath(media, DateTime.Now);
        var r = await new StoryboardStitchService(() => ff, null).StitchAsync(cuts, output);
        Assert.True(r.Ok, r.Message);
        Assert.Null(StoryboardQuickStart.FinalOutputProblem(r.OutputPath));
        Assert.True(new FileInfo(r.OutputPath!).Length > StoryboardQuickStart.MinPlayableBytes);
        Assert.EndsWith(StoryboardStitchService.SuffixSingle, r.OutputPath, StringComparison.Ordinal);

        // 미디어 갤러리(MediaRoot 재귀 스캔)에 컷 클립 + 1컷 최종본 등록
        var items = new GalleryMediaService().ScanGalleryItems(media);
        Assert.Contains(items, i => string.Equals(Path.GetFullPath(i.FilePath), Path.GetFullPath(job.ResultPath!), StringComparison.OrdinalIgnoreCase));
        Assert.Contains(items, i => string.Equals(Path.GetFullPath(i.FilePath), Path.GetFullPath(r.OutputPath!), StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task GrowthDiary_AddCutToFour_KeepsManualCut_RendersAllFourSequentially_AndStitchesMaster()
    {
        const string theme = "baby's first 100 days growth diary";
        var plan = StoryboardQuickStart.BuildTextPlan(theme, 3);
        Assert.True(plan.Ok, plan.Message);
        using var vm = new StoryboardViewModel(new StoryboardSequencerService());
        var project = new StoryboardProject();
        vm.AttachProject(project);
        Assert.True(vm.ApplyHighlightRemix(plan));
        Assert.Equal(3, vm.Cuts.Count);
        var before = vm.TotalDurationSec;

        // ➕ 새 컷 추가 → 컬렉션 · 총 N컷 · 초 즉시 갱신 + 프로젝트 씬 동기화(렌더 후 PullFromProject 가 되돌리지 않음)
        var changed = 0;
        vm.Cuts.CollectionChanged += (_, _) => changed++;
        var added = vm.AddCut(vm.Cuts[2].RawPrompt);
        Assert.Equal(4, vm.Cuts.Count);
        Assert.Equal(1, changed);
        Assert.Equal(4, added.CutIndex);
        Assert.True(vm.TotalDurationSec > before);
        Assert.Equal(4, project.Scenes.Count);
        vm.PullFromProject();
        Assert.Equal(4, vm.Cuts.Count);

        // 원클릭 제작 재구성 판정 — 이전: 같은 주제 + 4컷 ≠ 3컷 → 재구성(추가 컷 소실). 수동 편집이면 보호.
        var (photos, prompts) = vm.AuthoredCutCounts();
        Assert.True(StoryboardQuickStart.NeedsCompose(theme, theme, 4, 3, photos, prompts));                       // 결함 재현(플래그 없음)
        Assert.False(StoryboardQuickStart.NeedsCompose(theme, theme, 4, 3, photos, prompts, manualCutEdit: true)); // 수정: 그대로 전송
        Assert.True(StoryboardQuickStart.NeedsCompose("new theme", theme, 4, 3, photos, prompts, manualCutEdit: true)); // 새 주제는 재구성 유지
        Assert.True(StoryboardQuickStart.NeedsCompose(theme, theme, 0, 3, 0, 0, manualCutEdit: true));             // 빈 덱은 구성

        var ff = Ffmpeg();
        if (ff is null) return;
        var src = await MakeSourceClipAsync(ff, Path.Combine(_dir, "wan_src.mp4"));
        var media = Path.Combine(_dir, "media");
        var order = new List<int>();
        Func<string, string, CancellationToken, Task> dl = (url, dest, ct) =>
        {
            lock (order) order.Add(int.Parse(Path.GetFileNameWithoutExtension(dest)[^2..], System.Globalization.CultureInfo.InvariantCulture));
            return CopyFrom(src)(url, dest, ct);
        };
        using var q = new RenderQueueService(TimeSpan.Zero, autoStart: false, CloudEngine(dl));
        Assert.Equal(4, vm.DispatchToRenderQueue(q, "1280x720", outputDirectory: media));
        await q.ProcessQueueAsync(CancellationToken.None);

        var snap = q.Snapshot();
        Assert.Equal(4, snap.Length);
        Assert.All(snap, j => Assert.Equal(BatchJobStatus.Completed, j.Status));
        Assert.All(snap, j => Assert.True(StoryboardQuickStart.IsPlayableOutput(j.ResultPath), j.ResultPath));
        Assert.Equal(4, snap.Select(j => j.ResultPath).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        order.Sort();
        Assert.Equal(new[] { 1, 2, 3, 4 }, order);   // 1~4번 컷 빠짐없이 처리

        var live = StoryboardQuickStart.BuildLiveStatus(snap, vm.LastDispatchGroupId, DateTimeOffset.UtcNow);
        Assert.Equal(4, live.Done);
        Assert.True(StoryboardQuickStart.IsFinalizeReady(live.Total, live.Done));
        Assert.True(StoryboardStitchService.TryCollectGroupCuts(snap, vm.LastDispatchGroupId, out var cuts));
        Assert.True(StoryboardQuickStart.ShouldAutoStitch(cuts, 4));
        var output = StoryboardStitchService.BuildOutputPath(media, DateTime.Now, StoryboardStitchService.TotalSeconds(cuts));
        var r = await new StoryboardStitchService(() => ff, null).StitchAsync(cuts, output);
        Assert.True(r.Ok, r.Message);
        Assert.Null(StoryboardQuickStart.FinalOutputProblem(r.OutputPath));

        var items = new GalleryMediaService().ScanGalleryItems(media);
        foreach (var j in snap)
            Assert.Contains(items, i => string.Equals(Path.GetFullPath(i.FilePath), Path.GetFullPath(j.ResultPath!), StringComparison.OrdinalIgnoreCase));
        Assert.Contains(items, i => string.Equals(Path.GetFullPath(i.FilePath), Path.GetFullPath(r.OutputPath!), StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Failures_UrlNotSaved_DownloadError_FfmpegError_NeverReportDone_AndRecordCause()
    {
        // ① 출력 경로 없이 전송(이전 동작) → Wan URL 만 남음 → 이전: Completed 「1/1컷 렌더 완료」 · 수정: Failed + 원인
        using (var vm = new StoryboardViewModel(new StoryboardSequencerService()))
        {
            vm.AddCut("toddler first steps in the park");
            using var q = new RenderQueueService(TimeSpan.Zero, autoStart: false, CloudEngine((_, _, _) => throw new InvalidOperationException("호출되면 안 됨")));
            Assert.Equal(1, vm.DispatchToRenderQueue(q));
            await q.ProcessQueueAsync(CancellationToken.None);
            var j = q.Snapshot()[0];
            Assert.Equal(BatchJobStatus.Failed, j.Status);
            Assert.Equal(RenderQueueService.RemoteOnlyOutputMessage, j.ErrorMessage);
            var s = StoryboardQuickStart.BuildLiveStatus(q.Snapshot(), vm.LastDispatchGroupId, DateTimeOffset.UtcNow);
            Assert.Equal(0, s.Done);
            Assert.Equal(1, s.Failed);
            Assert.Equal(RenderQueueService.RemoteOnlyOutputMessage, s.Error);   // 렌더링 대기열 · 배너(data-qs-error) 노출 원인
            Assert.DoesNotContain("완료", StoryboardQuickStart.LiveLine(s), StringComparison.Ordinal);
            Assert.False(StoryboardQuickStart.IsFinalizeReady(s.Total, s.Done));
        }

        // ② 잘못된 URL(다운로드 404) → Failed + 「다운로드 실패」 원인
        using (var vm = new StoryboardViewModel(new StoryboardSequencerService()))
        {
            vm.AddCut("toddler first steps in the park");
            using var q = new RenderQueueService(TimeSpan.Zero, autoStart: false,
                CloudEngine((_, _, _) => throw new HttpRequestException("404 Not Found")));
            q.TransientRetryDelays = Array.Empty<TimeSpan>();
            Assert.Equal(1, vm.DispatchToRenderQueue(q, "1280x720", outputDirectory: Path.Combine(_dir, "m2")));
            await q.ProcessQueueAsync(CancellationToken.None);
            var j = q.Snapshot()[0];
            Assert.Equal(BatchJobStatus.Failed, j.Status);
            Assert.Contains("다운로드 실패", j.ErrorMessage, StringComparison.Ordinal);
            Assert.False(File.Exists(j.OutputPath));
            Assert.DoesNotContain("완료", StoryboardQuickStart.LiveLine(StoryboardQuickStart.BuildLiveStatus(q.Snapshot(), vm.LastDispatchGroupId, DateTimeOffset.UtcNow)), StringComparison.Ordinal);
        }

        // ③ 최종 산출물 검증 — 경로 누락 · URL · 부재 · 10KB 미만은 완료 불가(단계별 원인)
        Assert.Equal("출력 경로 누락", StoryboardQuickStart.FinalOutputProblem(null));
        Assert.Equal("Wan URL 로컬 저장 안 됨", StoryboardQuickStart.FinalOutputProblem("https://dashscope.example/v.mp4"));
        Assert.StartsWith("출력 파일 없음", StoryboardQuickStart.FinalOutputProblem(Path.Combine(_dir, "none.mp4")), StringComparison.Ordinal);
        var tiny = Path.Combine(_dir, "tiny.mp4");
        File.WriteAllBytes(tiny, new byte[4096]);
        Assert.StartsWith("출력 파일 손상", StoryboardQuickStart.FinalOutputProblem(tiny), StringComparison.Ordinal);
        Assert.False(StoryboardQuickStart.IsPlayableOutput(tiny));

        // ④ 실제 FFmpeg 오류(손상 컷 파일) → 합성 실패 Ok=false · 출력 미생성
        var ff = Ffmpeg();
        if (ff is null) return;
        var bad = Path.Combine(_dir, "corrupt_cut.mp4");
        var noise = new byte[64 * 1024];
        new Random(7).NextBytes(noise);
        File.WriteAllBytes(bad, noise);
        var outPath = StoryboardStitchService.BuildSingleCutOutputPath(Path.Combine(_dir, "m4"), DateTime.Now);
        var r = await new StoryboardStitchService(() => ff, null).StitchAsync(new[] { new StoryboardStitchCut(bad, "x", 5) }, outPath);
        Assert.False(r.Ok);
        Assert.Contains("ffmpeg 합성 실패", r.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(outPath));
        Assert.NotNull(StoryboardQuickStart.FinalOutputProblem(outPath));
    }

    // ── ⛔ Fail-Fast · 정체 가드 — 컷 #1 성공 · 컷 #2 쿼터 403 실패 시 「완료 1/3」 무한 대기(1800초+) 회귀 ──
    private const string QuotaError = "Wan 제출 실패(HTTP 403): AllocationQuota.FreeTierOnly — The free tier of the model has been exhausted.";

    private static BatchRenderJob Cut(string g, int idx, BatchJobStatus st, string? err = null, int pct = 0)
        => new() { StitchGroupId = g, CutIndex = idx, Status = st, ErrorMessage = err, ProgressPercent = pct, Prompt = "cut " + idx };

    [Fact]
    public async Task WaitForCuts_Cut2QuotaFailure_AbortsImmediatelyWithCut2Reason()
    {
        const string g = "grp-quota";
        var cuts = new[]
        {
            Cut(g, 1, BatchJobStatus.Completed, pct: 100),
            Cut(g, 2, BatchJobStatus.Processing, pct: 5),
            Cut(g, 3, BatchJobStatus.Processing, pct: 5),
        };
        // 300ms 후 컷 #2 가 쿼터 403 으로 Failed — 컷 #3 은 계속 Processing(형제 대기 유지)
        _ = Task.Delay(300).ContinueWith(_ => { cuts[1].ErrorMessage = QuotaError; cuts[1].Status = BatchJobStatus.Failed; }, TaskScheduler.Default);
        var sw = Stopwatch.StartNew();
        var v = await StoryboardQuickStart.WaitForCutsAsync(() => cuts, g, TimeSpan.FromMilliseconds(50), maxCutWaitSeconds: 60);
        sw.Stop();

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), "대기 루프가 즉시 중단되지 않음: " + sw.Elapsed);
        Assert.Equal(CutWaitOutcome.CutFailed, v.Outcome);
        Assert.True(v.ShouldAbort);
        Assert.Equal(2, v.CutNumber);
        Assert.StartsWith("컷 #2 렌더 실패: ", v.Reason, StringComparison.Ordinal);
        Assert.Contains("무료 할당량 소진(AllocationQuota)", v.Reason, StringComparison.Ordinal);
        Assert.Contains("로컬 GPU", v.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void EvaluateCutGroup_QuotaNoticeOnProcessingCut_FailsFastWithoutWaitingForTerminalStatus()
    {
        const string g = "grp-notice";
        var cuts = new[] { Cut(g, 1, BatchJobStatus.Completed, pct: 100), Cut(g, 2, BatchJobStatus.Processing, QuotaError), Cut(g, 3, BatchJobStatus.Queued) };
        var v = StoryboardQuickStart.EvaluateCutGroup(cuts, g, out _);
        Assert.Equal(CutWaitOutcome.CutFailed, v.Outcome);
        Assert.Equal(2, v.CutNumber);
        Assert.True(StoryboardQuickStart.IsQuotaExhausted(v.Reason));
    }

    [Fact]
    public async Task WaitForCuts_NoStateChangeBeyondStallTimeout_AbortsWithTimeoutReason()
    {
        const string g = "grp-stall";
        var cuts = new[]
        {
            Cut(g, 1, BatchJobStatus.Completed, pct: 100),
            Cut(g, 2, BatchJobStatus.Processing, pct: 40),
            Cut(g, 3, BatchJobStatus.Processing, pct: 40),
        };
        var sw = Stopwatch.StartNew();
        var v = await StoryboardQuickStart.WaitForCutsAsync(() => cuts, g, TimeSpan.FromMilliseconds(50), maxCutWaitSeconds: 1);
        sw.Stop();

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), "정체 가드 미작동: " + sw.Elapsed);
        Assert.Equal(CutWaitOutcome.Stalled, v.Outcome);
        Assert.Equal(2, v.CutNumber);
        Assert.StartsWith("컷 #2 응답 없음: 1초 동안 진행 변화 없음", v.Reason, StringComparison.Ordinal);
        Assert.Contains("storyboard_cuts", v.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void CutWaitGuard_ProgressChangeOrPausedQueue_ResetsStallClock()
    {
        const string g = "grp-progress";
        var cuts = new[] { Cut(g, 1, BatchJobStatus.Processing, pct: 10) };
        var guard = new CutWaitGuard(240);
        var t0 = DateTimeOffset.UtcNow;
        Assert.Equal(CutWaitOutcome.Waiting, guard.Evaluate(cuts, g, t0, queuePaused: false).Outcome);
        cuts[0].ProgressPercent = 50;   // 진행 변화 → 시계 리셋
        Assert.Equal(CutWaitOutcome.Waiting, guard.Evaluate(cuts, g, t0.AddSeconds(200), queuePaused: false).Outcome);
        Assert.Equal(CutWaitOutcome.Waiting, guard.Evaluate(cuts, g, t0.AddSeconds(430), queuePaused: true).Outcome);   // 일시정지 → 리셋
        Assert.Equal(CutWaitOutcome.Waiting, guard.Evaluate(cuts, g, t0.AddSeconds(660), queuePaused: false).Outcome);
        Assert.Equal(CutWaitOutcome.Stalled, guard.Evaluate(cuts, g, t0.AddSeconds(671), queuePaused: false).Outcome);
        cuts[0].Status = BatchJobStatus.Completed;
        Assert.Equal(CutWaitOutcome.AllDone, guard.Evaluate(cuts, g, t0.AddSeconds(700), queuePaused: false).Outcome);
    }

    [Theory]
    [InlineData("Wan", false, 240)]
    [InlineData("Wan", true, 240)]
    [InlineData("ComfyUI", false, 1200)]
    [InlineData("comfyui", true, 1200)]
    [InlineData("Router", false, 240)]
    [InlineData("Router", true, 1200)]
    [InlineData(null, true, 240)]
    public void CutWaitSecondsFor_LocalGpuEngine_AllowsTwelveHundredSecondsPerCut(string? key, bool localCli, int expected)
    {
        Assert.Equal(expected, StoryboardQuickStart.CutWaitSecondsFor(key, localCli));
        var guard = new CutWaitGuard(StoryboardQuickStart.CutWaitSecondsFor(key, localCli));
        Assert.Equal(expected, guard.MaxWaitSeconds);
    }

    [Fact]
    public void CutWaitGuard_LocalGpuBudget_DoesNotStallAt240Seconds()
    {
        const string g = "grp-local-gpu";
        var cuts = new[] { Cut(g, 1, BatchJobStatus.Processing, pct: 20) };   // 로컬 CLI 는 생성 중 진행률이 20%에 머문다
        var guard = new CutWaitGuard(StoryboardQuickStart.MaxLocalCutWaitSeconds);
        var t0 = DateTimeOffset.UtcNow;
        Assert.Equal(CutWaitOutcome.Waiting, guard.Evaluate(cuts, g, t0, queuePaused: false).Outcome);
        Assert.Equal(CutWaitOutcome.Waiting, guard.Evaluate(cuts, g, t0.AddSeconds(241), queuePaused: false).Outcome);
        Assert.Equal(CutWaitOutcome.Waiting, guard.Evaluate(cuts, g, t0.AddSeconds(1199), queuePaused: false).Outcome);
        var v = guard.Evaluate(cuts, g, t0.AddSeconds(1201), queuePaused: false);
        Assert.Equal(CutWaitOutcome.Stalled, v.Outcome);
        Assert.StartsWith("컷 #1 응답 없음: 1200초", v.Reason, StringComparison.Ordinal);
    }

    /// <summary>로컬 CLI(단일 GPU) 모사 — 컷당 하트비트 N회(진행률 20% 고정) · 매 하트비트마다 가상 시계 +60초 후 관찰자 호출 · 동시 실행 수 기록.</summary>
    private sealed class LocalCliGpuEngine(int heartbeatsPerCut, Action onHeartbeat) : IRenderExecutionEngine
    {
        private int _inFlight;
        public int MaxInFlight;
        public readonly List<int> StartOrder = new();
        public bool IsAvailable => true;
        public string EngineKind => RenderEngineKind.ComfyUi;

        public async Task<RenderExecutionResult> ExecuteAsync(BatchRenderJob job, IProgress<int> progress, CancellationToken ct)
        {
            var n = Interlocked.Increment(ref _inFlight);
            lock (StartOrder) { StartOrder.Add(job.CutIndex ?? 0); if (n > MaxInFlight) MaxInFlight = n; }
            try
            {
                for (var i = 0; i < heartbeatsPerCut; i++)
                {
                    await Task.Yield();
                    ct.ThrowIfCancellationRequested();
                    progress.Report(ComfyUiVideoEngine.HeartbeatPercent(TimeSpan.Zero));   // CLI 는 진행률을 내보내지 않음 — 10% 고정 생존 신호
                    onHeartbeat();
                }
                return new RenderExecutionResult(true, RenderEngineKind.ComfyUi, null, "ok");
            }
            finally { Interlocked.Decrement(ref _inFlight); }
        }
    }

    [Fact]
    public async Task LocalCli_ThreeCuts_RunSequentially_AndHeartbeatsKeepStallGuardFromTrippingQueuedCuts()
    {
        const string g = "grp-local-cli-serial";
        Assert.True(StoryboardQuickStart.IsLocalVideoEngine("LocalCli", localCliConfigured: false));
        Assert.True(StoryboardQuickStart.IsLocalVideoEngine("Router", localCliConfigured: true));
        Assert.Equal(1, RenderQueueService.ConcurrencyFor(RenderEngineKind.Cloud, localVideoEngine: true));   // 렌더 모드가 Cloud 여도 로컬 CLI 면 직렬
        Assert.Equal(RenderQueueService.MaxConcurrentCloudJobs, RenderQueueService.ConcurrencyFor(RenderEngineKind.Cloud, localVideoEngine: false));

        // 컷당 25 하트비트 × 60초 = 1500초 > 1200초 상한 — 하트비트가 서명에 없으면 컷 #1 도중 정체 판정, 병렬이면 대기 컷들이 같이 시계를 탄다
        var guard = new CutWaitGuard(StoryboardQuickStart.MaxLocalCutWaitSeconds);
        var clock = DateTimeOffset.UtcNow;
        var verdicts = new List<CutWaitVerdict>();
        RenderQueueService? q = null;
        void Observe()
        {
            lock (verdicts)
            {
                clock = clock.AddSeconds(60);
                verdicts.Add(guard.Evaluate(q!.Snapshot(), g, clock, queuePaused: false));
            }
        }
        var engine = new LocalCliGpuEngine(25, Observe);
        q = new RenderQueueService(TimeSpan.Zero, autoStart: true, engine)
        {
            ConcurrencyProvider = () => RenderQueueService.ConcurrencyFor(RenderEngineKind.Cloud, StoryboardQuickStart.IsLocalVideoEngine("LocalCli", false)),
        };
        using (q)
        {
            var cuts = new[] { Cut(g, 1, BatchJobStatus.Pending), Cut(g, 2, BatchJobStatus.Pending), Cut(g, 3, BatchJobStatus.Pending) };
            Assert.Equal(3, q.Enqueue(cuts));
            lock (verdicts) Assert.Equal(CutWaitOutcome.Waiting, guard.Evaluate(q.Snapshot(), g, clock, queuePaused: false).Outcome);
            await WaitUntilAsync(() => Array.TrueForAll(cuts, c => c.Status == BatchJobStatus.Completed), 20000);

            Assert.Equal(1, engine.MaxInFlight);                       // GPU 1개 — 한 번에 한 컷
            Assert.Equal(new[] { 1, 2, 3 }, engine.StartOrder);       // 컷 순서대로 직렬
            lock (verdicts)
            {
                Assert.Equal(75, verdicts.Count);                      // 3컷 × 25 하트비트 = 가상 4500초
                Assert.DoesNotContain(verdicts, v => v.ShouldAbort);  // 컷 #2/#3 대기 중에도 정체 오탐 없음
                Assert.Equal(CutWaitOutcome.AllDone, guard.Evaluate(q.Snapshot(), g, clock.AddSeconds(1), queuePaused: false).Outcome);
            }
        }

        // 대조군: 처리 중 컷의 하트비트가 끊기면(프로세스 사망 · 행) 같은 컷에서 1200초 후 정체 판정은 그대로 유지
        var dead = new[] { Cut(g, 1, BatchJobStatus.Completed, pct: 100), Cut(g, 2, BatchJobStatus.Processing, pct: 20), Cut(g, 3, BatchJobStatus.Queued) };
        dead[1].Heartbeat = 7;
        var g2 = new CutWaitGuard(StoryboardQuickStart.MaxLocalCutWaitSeconds);
        var t0 = DateTimeOffset.UtcNow;
        Assert.Equal(CutWaitOutcome.Waiting, g2.Evaluate(dead, g, t0, queuePaused: false).Outcome);
        dead[1].Heartbeat = 8;   // 생존 틱 → 시계 리셋
        Assert.Equal(CutWaitOutcome.Waiting, g2.Evaluate(dead, g, t0.AddSeconds(590), queuePaused: false).Outcome);
        Assert.Equal(CutWaitOutcome.Waiting, g2.Evaluate(dead, g, t0.AddSeconds(1780), queuePaused: false).Outcome);
        var stalled = g2.Evaluate(dead, g, t0.AddSeconds(1791), queuePaused: false);
        Assert.Equal(CutWaitOutcome.Stalled, stalled.Outcome);
        Assert.Equal(2, stalled.CutNumber);
    }

    [Fact]
    public async Task LocalCli_HeartbeatWhileRunning_ReportsUntilProcessExits_ThenStops()
    {
        var reports = 0;
        var progress = new SyncProgress<WanProgress>(p => { Assert.Equal(WanTaskStatus.Running, p.Status); Assert.InRange(p.Percent, 10, 90); Interlocked.Increment(ref reports); });
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hb = ComfyUiVideoEngine.HeartbeatWhileRunningAsync(tcs.Task, progress, Stopwatch.StartNew(), TimeSpan.FromMilliseconds(15), CancellationToken.None);
        await WaitUntilAsync(() => Volatile.Read(ref reports) >= 3, 10000);
        tcs.SetResult();
        await hb.WaitAsync(TimeSpan.FromSeconds(10));
        var after = Volatile.Read(ref reports);
        await Task.Delay(80);
        Assert.Equal(after, Volatile.Read(ref reports));   // 프로세스 종료 후 하트비트 0
        Assert.Equal(90, ComfyUiVideoEngine.HeartbeatPercent(TimeSpan.FromHours(1)));
        Assert.Equal(10, ComfyUiVideoEngine.HeartbeatPercent(TimeSpan.Zero));
    }

    [Fact]
    public void LocalCli_StallBudget_Is1200Seconds_CloudStays240()
    {
        Assert.Equal(1200, StoryboardQuickStart.LocalCliCutWaitSeconds);
        Assert.Equal(StoryboardQuickStart.LocalCliCutWaitSeconds, StoryboardQuickStart.CutWaitSecondsFor("LocalCli", localCliConfigured: false));
        Assert.Equal(240, StoryboardQuickStart.CutWaitSecondsFor("Wan", localCliConfigured: true));
        // 하트비트 10초 주기 ≪ 1200초 — 살아 있는 프로세스는 정체 판정까지 120틱 여유
        Assert.True(ComfyUiVideoEngine.HeartbeatInterval.TotalSeconds * 10 < StoryboardQuickStart.LocalCliCutWaitSeconds);
    }

    [Theory]
    [InlineData("PROGRESS: 15%", true, 15)]
    [InlineData("[comfy_wan_cli] PROGRESS: 42%", true, 42)]
    [InlineData("progress:7%", true, 7)]
    [InlineData("PROGRESS: 100%", true, 99)]
    [InlineData("[comfy_wan_cli] rendering... 30s", false, 0)]
    [InlineData("PROGRESS: n/a", false, 0)]
    [InlineData(null, false, 0)]
    public void LocalCli_TryParseProgressLine_ReadsCliPercent(string? line, bool ok, int expected)
    {
        Assert.Equal(ok, ComfyUiVideoEngine.TryParseProgressLine(line, out var p));
        Assert.Equal(expected, p);
    }

    private static readonly string[] WanTemplate =
    {
        "-s", @"D:\Project\PromptFlowStudioTools\comfy_wan_cli.py", "--prompt", "{prompt}", "--size", "{size}",
        "--output", "{out}", "--seed", "{seed}", "--negative", "{negative}",
    };

    [Theory]
    [InlineData("high", "high")]
    [InlineData("fast", "fast")]
    [InlineData("FAST", "fast")]
    [InlineData("draft", "fast")]
    [InlineData("", "high")]
    [InlineData(null, "high")]
    [InlineData("bogus", "high")]
    public void LocalCli_QualityFlag_IsAppendedAndSubstitutedForWanWrapper(string? mode, string expected)
    {
        var tpl = ComfyUiVideoEngine.BuildQualityTemplate(WanTemplate, @"D:\AI\ComfyUI_windows_portable\python_embeded\python.exe");
        Assert.Equal(WanTemplate.Length + 2, tpl.Count);
        Assert.Equal("--quality", tpl[^2]);
        var args = ProcessRunner.Substitute(tpl, new Dictionary<string, string>
        {
            ["prompt"] = "office", ["size"] = "1280*720", ["out"] = "o.mp4", ["quality"] = LocalVideoQuality.Normalize(mode),
        });
        Assert.Equal("--quality", args[^2]);
        Assert.Equal(expected, args[^1]);
        Assert.Single(args, a => a == "--quality");
    }

    [Fact]
    public void LocalCli_QualityFlag_RespectsExplicitTemplate_AndSkipsForeignCli()
    {
        var explicitTpl = new List<string>(WanTemplate) { "--quality", "fast" };
        Assert.Same(explicitTpl, ComfyUiVideoEngine.BuildQualityTemplate(explicitTpl, "python.exe"));   // 사용자가 고정한 값 유지
        var placeholder = new List<string>(WanTemplate) { "--quality={quality}" };
        Assert.Same(placeholder, ComfyUiVideoEngine.BuildQualityTemplate(placeholder, "python.exe"));
        var foreign = new[] { "wan_cli.py", "--prompt", "{prompt}", "--output", "{out}" };
        Assert.Same(foreign, ComfyUiVideoEngine.BuildQualityTemplate(foreign, "python.exe"));          // 모르는 CLI 에 플래그 주입 금지
        var batWrapper = new[] { "--prompt", "{prompt}", "--output", "{out}" };
        var viaBat = ComfyUiVideoEngine.BuildQualityTemplate(batWrapper, @"D:\Tools\run_comfy_wan_cli.bat");
        Assert.Equal("{quality}", viaBat[^1]);                                                             // Exe 가 래퍼 .bat 이어도 인식
        // I2V 결선과 합성해도 --image/--quality 가 각각 한 번씩
        var both = ComfyUiVideoEngine.BuildQualityTemplate(ComfyUiVideoEngine.BuildI2vTemplate(WanTemplate, "ref.png"), "python.exe");
        Assert.Single(both, a => a == "--image");
        Assert.Single(both, a => a == "--quality");
    }

    [Fact]
    public void LocalCli_QualityMode_DefaultsHigh_AndPersists()
    {
        var cfg = new EngineConfigService(new ConfigurationBuilder().Build());
        var before = cfg.LocalVideoQualityMode;
        try
        {
            cfg.SetLocalVideoQuality("fast");
            Assert.Equal(LocalVideoQuality.Fast, cfg.LocalVideoQualityMode);
            Assert.Equal(LocalVideoQuality.Fast, new EngineConfigService(new ConfigurationBuilder().Build()).LocalVideoQualityMode);
            cfg.SetLocalVideoQuality(null);
            Assert.Equal(LocalVideoQuality.High, new EngineConfigService(new ConfigurationBuilder().Build()).LocalVideoQualityMode);
        }
        finally { cfg.SetLocalVideoQuality(before); }
        Assert.Equal(LocalVideoQuality.High, LocalVideoQuality.Normalize(new ConfigurationBuilder().Build()["Engines:LocalVideoQuality"]));
    }

    private sealed class RecordingHandler(bool failFirst) : HttpMessageHandler
    {
        public readonly List<(string Url, string Body)> Calls = new();
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
            lock (Calls) Calls.Add((request.RequestUri!.ToString(), body));
            if (failFirst && Calls.Count == 1) throw new HttpRequestException("connection refused");
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]   // /interrupt 실패(서버 단절)해도 /queue clear 는 시도
    public async Task LocalCli_CancelCleanup_InterruptsThenClearsComfyQueue(bool interruptFails)
    {
        var h = new RecordingHandler(interruptFails);
        using var http = new HttpClient(h);
        await VideoEngineRenderExecutionEngine.InterruptAndClearComfyQueueAsync(http, "http://127.0.0.1:8188/", CancellationToken.None);
        Assert.Equal(2, h.Calls.Count);
        Assert.Equal("http://127.0.0.1:8188/interrupt", h.Calls[0].Url);
        Assert.Equal("http://127.0.0.1:8188/queue", h.Calls[1].Url);
        Assert.Equal("{\"clear\":true}", h.Calls[1].Body);
    }

    private sealed class SyncProgress<T>(Action<T> onReport) : IProgress<T>
    {
        public void Report(T value) => onReport(value);
    }

    private static async Task WaitUntilAsync(Func<bool> cond, int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        while (!cond())
        {
            if (sw.ElapsedMilliseconds > timeoutMs) throw new TimeoutException("condition not reached");
            await Task.Delay(10);
        }
    }

    [Fact]
    public async Task CancelJobGroup_AfterCutFailure_CancelsSiblingsAndKeepsCompletedCutMp4()
    {
        const string g = "grp-preserve";
        var mp4 = Path.Combine(_dir, "storyboard_cuts", "cut1.mp4");
        Directory.CreateDirectory(Path.GetDirectoryName(mp4)!);
        await File.WriteAllBytesAsync(mp4, new byte[StoryboardQuickStart.MinPlayableBytes + 16]);
        var cuts = new[] { Cut(g, 1, BatchJobStatus.Queued), Cut(g, 2, BatchJobStatus.Queued), Cut(g, 3, BatchJobStatus.Queued) };
        using var q = new RenderQueueService(TimeSpan.Zero, autoStart: false);
        Assert.Equal(3, q.Enqueue(cuts));
        cuts[0].Status = BatchJobStatus.Completed; cuts[0].ProgressPercent = 100; cuts[0].ResultPath = mp4;
        cuts[1].Status = BatchJobStatus.Failed; cuts[1].ErrorMessage = QuotaError;

        var v = StoryboardQuickStart.EvaluateCutGroup(q.Snapshot(), g, out _);
        Assert.True(v.ShouldAbort);
        Assert.Equal(2, v.CutNumber);
        Assert.Equal(1, q.CancelJobGroup(g));   // 남은 형제(컷 #3)만 취소 — 완료 컷 #1 · 실패 컷 #2 는 그대로
        Assert.Equal(BatchJobStatus.Cancelled, cuts[2].Status);
        Assert.Equal(BatchJobStatus.Completed, cuts[0].Status);
        Assert.Equal(mp4, cuts[0].ResultPath);
        Assert.True(StoryboardQuickStart.IsPlayableOutput(mp4));
    }
}
