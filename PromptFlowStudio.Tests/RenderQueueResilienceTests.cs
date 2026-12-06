using System.Net;
using PromptFlowStudio.Services.Batch;
using PromptFlowStudio.Services.Commercial;
using PromptFlowStudio.Services.Media;
using PromptFlowStudio.Services.Render;
using PromptFlowStudio.Services.Wan;

namespace PromptFlowStudio.Tests;

/// <summary>
/// ♻️ 렌더 큐 크래시 복구 체크포인트 · ⏳ 일시 장애 유한 백오프 · 🧯 부분 산출물/구독자 예외 격리 회귀 잠금.
/// </summary>
[Trait("Category", "FastUnit")]
[Collection("SerialWallClock")]   // 벽시계 예산 단언(조건 도달 타임아웃 · 백오프 경과 시간) — CPU 포화 시 병렬 풀 경합으로 간헐 실패 → 단독 실행
public partial class RenderQueueResilienceTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pfs_rqres_" + Guid.NewGuid().ToString("N"));
    private static readonly IReadOnlyList<TimeSpan> NoDelay = new[] { TimeSpan.Zero, TimeSpan.Zero };

    public RenderQueueResilienceTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private string CheckpointPath => Path.Combine(_dir, "ck", RenderQueueService.CheckpointFileName);

    private static BatchRenderJob Job(string prompt) => new() { Prompt = prompt, Seed = 7 };

    private static async Task WaitUntil(Func<bool> cond, int timeoutMs = 5000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!cond())
        {
            if (sw.ElapsedMilliseconds > timeoutMs) throw new TimeoutException("condition not reached");
            await Task.Delay(10);
        }
    }

    // ── ♻️ 체크포인트 ──

    [Fact]
    public async Task MidRenderCrash_IsRestoredAsInterrupted_AndQueuedAsPending_WithoutAutoDispatch()
    {
        var engine = new ScriptedEngine(BlockUntilCancelled);
        using var q1 =new RenderQueueService(TimeSpan.Zero, autoStart: false, engine);
        Assert.Equal(0, q1.EnableCheckpoint(CheckpointPath));
        var a = Job("cut A");
        var b = Job("cut B");
        q1.Enqueue(new[] { a, b });
        Assert.True(File.Exists(CheckpointPath));

        using var cts = new CancellationTokenSource();
        var run = q1.ProcessQueueAsync(cts.Token);
        await WaitUntil(() => a.Status == BatchJobStatus.Processing);

        // 💥 비정상 종료 시뮬레이션 — q1 을 정리하지 않은 채 새 세션이 같은 체크포인트로 기동
        using var q2 = new RenderQueueService(TimeSpan.Zero, autoStart: false);
        Assert.Equal(2, q2.EnableCheckpoint(CheckpointPath));
        var snap = q2.Snapshot();
        Assert.Equal(2, snap.Length);
        var ra = snap.Single(j => j.JobId == a.JobId);
        var rb = snap.Single(j => j.JobId == b.JobId);
        Assert.Equal(BatchJobStatus.Failed, ra.Status);
        Assert.True(ra.WasInterrupted);
        Assert.Equal(RenderQueueService.InterruptedNotice, ra.ErrorMessage);
        Assert.Equal(BatchJobStatus.Pending, rb.Status);   // 자동 디스패치 없음(비용 API 재호출 차단)
        Assert.Equal("cut B", rb.Prompt);
        Assert.Equal(2, q2.RecoverableCount);
        Assert.Equal(1, q2.InterruptedCount);

        cts.Cancel();
        try { await run; } catch (OperationCanceledException) { }
    }

    [Fact]
    public void ResumeInterrupted_RequeuesAll_ClearsFlags_AndPersists()
    {
        SeedInterruptedCheckpoint(out var a, out var b);
        using var q = new RenderQueueService(TimeSpan.Zero, autoStart: false);
        Assert.Equal(2, q.EnableCheckpoint(CheckpointPath));

        Assert.Equal(2, q.ResumeInterrupted());
        Assert.All(q.Snapshot(), j => Assert.Equal(BatchJobStatus.Queued, j.Status));
        Assert.All(q.Snapshot(), j => Assert.False(j.WasInterrupted));
        Assert.All(q.Snapshot(), j => Assert.Null(j.ErrorMessage));
        Assert.Equal(0, q.RecoverableCount);
        Assert.Equal(0, q.ResumeInterrupted());   // 멱등

        using var again = new RenderQueueService(TimeSpan.Zero, autoStart: false);
        again.EnableCheckpoint(CheckpointPath);
        Assert.Equal(2, again.Snapshot().Length);
        Assert.Equal(0, again.InterruptedCount);   // 재개 이후 기록에는 중단 표시 없음
    }

    [Fact]
    public void DismissInterrupted_RemovesRecoveredJobs_AndDeletesEmptyCheckpoint()
    {
        SeedInterruptedCheckpoint(out _, out _);
        using var q = new RenderQueueService(TimeSpan.Zero, autoStart: false);
        q.EnableCheckpoint(CheckpointPath);

        Assert.Equal(2, q.DismissInterrupted());
        Assert.Empty(q.Snapshot());
        Assert.Equal(0, q.RecoverableCount);
        Assert.False(File.Exists(CheckpointPath));
    }

    [Fact]
    public void CorruptCheckpoint_IsQuarantined_AndQueueStartsEmpty()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(CheckpointPath)!);
        File.WriteAllText(CheckpointPath, "{ \"version\": 1, \"jobs\": [ { \"jobId\": ");
        using var q = new RenderQueueService(TimeSpan.Zero, autoStart: false);

        Assert.Equal(0, q.EnableCheckpoint(CheckpointPath));
        Assert.Empty(q.Snapshot());
        Assert.True(File.Exists(CheckpointPath + RenderQueueService.CorruptCheckpointSuffix));   // 증거 보존
        Assert.False(File.Exists(CheckpointPath));

        q.Enqueue(new[] { Job("fresh") });   // 정상 기록 재개
        Assert.True(File.Exists(CheckpointPath));
    }

    [Fact]
    public async Task FinishedJobs_AreDroppedFromCheckpoint_ButLiveGroupSiblingsAreKept()
    {
        var engine = new ScriptedEngine((_, _, _) => Task.FromResult(new RenderExecutionResult(true, "Cloud", null, "ok")));
        using var q = new RenderQueueService(TimeSpan.Zero, autoStart: false, engine);
        q.EnableCheckpoint(CheckpointPath);
        var solo = Job("solo");
        q.Enqueue(new[] { solo });
        await q.ProcessQueueAsync(CancellationToken.None);
        Assert.Equal(BatchJobStatus.Completed, solo.Status);
        Assert.False(File.Exists(CheckpointPath));   // 미완료 없음 → 파일 제거

        var c1 = new BatchRenderJob { Prompt = "g1", StitchGroupId = "grp" };
        var c2 = new BatchRenderJob { Prompt = "g2", StitchGroupId = "grp" };
        q.Enqueue(new[] { c1, c2 });
        c1.Status = BatchJobStatus.Completed;   // 컷 1 완료 상태 가정(워커 미기동)
        q.CancelJob(c2.JobId);
        Assert.True(q.RetryJob(c2.JobId));   // 구조 전이 → 기록(c2 다시 Queued — 그룹 생존)
        using var restored = new RenderQueueService(TimeSpan.Zero, autoStart: false);
        restored.EnableCheckpoint(CheckpointPath);
        var snap = restored.Snapshot();
        Assert.Contains(snap, j => j.JobId == c1.JobId && j.Status == BatchJobStatus.Completed);   // 합본용 완료 컷 보존
        Assert.Contains(snap, j => j.JobId == c2.JobId && j.Status == BatchJobStatus.Pending);
        Assert.DoesNotContain(snap, j => j.JobId == solo.JobId);
    }

    [Fact]
    public void DefaultCheckpointPath_UsesLocalAppDataProductFolder()
    {
        Assert.EndsWith(Path.Combine("PromptFlowStudio", "render_queue_checkpoint.json"), RenderQueueService.DefaultCheckpointPath, StringComparison.OrdinalIgnoreCase);
        using var q = new RenderQueueService(TimeSpan.Zero, autoStart: false);
        Assert.Null(q.CheckpointPath);   // 테스트 ctor 는 사용자 프로필에 쓰지 않음
    }

    private void SeedInterruptedCheckpoint(out BatchRenderJob a, out BatchRenderJob b)
    {
        var engine = new ScriptedEngine(BlockUntilCancelled);
        var q = new RenderQueueService(TimeSpan.Zero, autoStart: false, engine);
        q.EnableCheckpoint(CheckpointPath);
        a = Job("A"); b = Job("B");
        q.Enqueue(new[] { a, b });
        using var cts = new CancellationTokenSource();
        var run = q.ProcessQueueAsync(cts.Token);
        var aa = a;
        WaitUntil(() => aa.Status == BatchJobStatus.Processing).GetAwaiter().GetResult();
        // 크래시 시점 체크포인트를 복사본으로 고정한 뒤 원 세션 정리(정리 중 기록이 덮어쓰지 않도록)
        var frozen = File.ReadAllText(CheckpointPath);
        cts.Cancel();
        try { run.GetAwaiter().GetResult(); } catch (OperationCanceledException) { }
        q.Dispose();
        File.WriteAllText(CheckpointPath, frozen);
    }

    // ── ⏳ 일시 장애 유한 백오프 ──

    [Fact]
    public async Task Transient503_RetriesTwice_ThenCompletes()
    {
        var engine = new ScriptedEngine((n, _, _) => n <= 2
            ? throw new HttpRequestException("Service Unavailable", null, HttpStatusCode.ServiceUnavailable)
            : Task.FromResult(new RenderExecutionResult(true, "Cloud", null, "ok")));
        using var q = new RenderQueueService(TimeSpan.Zero, autoStart: false, engine) { TransientRetryDelays = NoDelay };
        var job = Job("retry me");
        q.Enqueue(new[] { job });
        await q.ProcessQueueAsync(CancellationToken.None);

        Assert.Equal(3, engine.Calls);
        Assert.Equal(BatchJobStatus.Completed, job.Status);
        Assert.Null(job.ErrorMessage);   // 재시도 안내 해제
    }

    [Fact]
    public async Task Transient429Result_ExhaustsBoundedRetries_ThenQuarantines()
    {
        var engine = new ScriptedEngine((_, _, _) => Task.FromResult(new RenderExecutionResult(false, "Cloud", null, "HTTP 429 Too Many Requests")));
        using var q = new RenderQueueService(TimeSpan.Zero, autoStart: false, engine) { TransientRetryDelays = NoDelay };
        var job = Job("rate limited");
        q.Enqueue(new[] { job });
        await q.ProcessQueueAsync(CancellationToken.None);

        Assert.Equal(1 + TransientRetryPolicy.MaxRetries, engine.Calls);
        Assert.Equal(BatchJobStatus.Failed, job.Status);
        Assert.Equal("API Rate Limit 429", job.QuarantineReason);
    }

    [Fact]
    public async Task PermanentFailure_IsNotRetried()
    {
        var engine = new ScriptedEngine((_, _, _) => Task.FromResult(new RenderExecutionResult(false, "Cloud", null, "invalid prompt: content policy")));
        using var q = new RenderQueueService(TimeSpan.Zero, autoStart: false, engine) { TransientRetryDelays = NoDelay };
        var job = Job("bad");
        q.Enqueue(new[] { job });
        await q.ProcessQueueAsync(CancellationToken.None);

        Assert.Equal(1, engine.Calls);
        Assert.Equal(BatchJobStatus.Failed, job.Status);
    }

    [Fact]
    public async Task CancelDuringBackoff_StopsImmediately_WithoutFurtherCalls()
    {
        var engine = new ScriptedEngine((_, _, _) => throw new HttpRequestException("gateway", null, HttpStatusCode.GatewayTimeout));
        using var q = new RenderQueueService(TimeSpan.Zero, autoStart: false, engine)
        { TransientRetryDelays = new[] { TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30) } };
        var job = Job("slow api");
        q.Enqueue(new[] { job });
        var run = q.ProcessQueueAsync(CancellationToken.None);
        await WaitUntil(() => job.ErrorMessage?.StartsWith(TransientRetryPolicy.NoticePrefix, StringComparison.Ordinal) == true);
        Assert.Equal(TransientRetryPolicy.Notice(1, 2), job.ErrorMessage);
        Assert.Equal("⏳ 일시적 API 지연 재시도 중 (1/2)…", job.ErrorMessage);

        // 취소 시점부터 측정 — 전체 회귀 부하에서 첫 호출·공지 대기 시간이 30초 백오프 판정에 섞이지 않도록
        var sw = System.Diagnostics.Stopwatch.StartNew();
        Assert.True(q.CancelJob(job.JobId));
        await run.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10));
        Assert.Equal(1, engine.Calls);
        Assert.Equal(BatchJobStatus.Cancelled, job.Status);
    }

    [Theory]
    [InlineData("HTTP 503 (Service Unavailable)", true)]
    [InlineData("status=502", true)]
    [InlineData("rate limit exceeded", true)]
    [InlineData("seed 15030 rejected", false)]
    [InlineData("render 4290 frames", false)]
    [InlineData("invalid prompt", false)]
    [InlineData(null, false)]
    public void TransientMessage_UsesDigitBoundaries(string? message, bool expected)
        => Assert.Equal(expected, TransientRetryPolicy.IsTransientMessage(message));

    [Fact]
    public void TransientException_NeverIncludesCallerCancellation()
    {
        using var cts = new CancellationTokenSource();
        Assert.True(TransientRetryPolicy.IsTransient(new TaskCanceledException("HttpClient.Timeout"), cts.Token));
        Assert.True(TransientRetryPolicy.IsTransient(new HttpRequestException("reset"), cts.Token));
        Assert.False(TransientRetryPolicy.IsTransient(new HttpRequestException("nope", null, HttpStatusCode.BadRequest), cts.Token));
        cts.Cancel();
        Assert.False(TransientRetryPolicy.IsTransient(new TaskCanceledException(), cts.Token));
        Assert.False(TransientRetryPolicy.IsTransient(new HttpRequestException("x", null, HttpStatusCode.ServiceUnavailable), cts.Token));
    }

    // ── ⏳ WanJobState 단일 생성 경로 ──

    [Fact]
    public async Task WanJob_Transient503BeforeSubmit_IsResubmitted_ThenCompletes()
    {
        var wan = new ScriptedWan(n => n == 1
            ? new WanGenerationResult(false, WanTaskStatus.Unknown, null, "HTTP 503 Service Unavailable", null, TimeSpan.Zero)
            : Ok(n));
        var s = new WanJobState(wan, new OkMedia(_dir), new WanEngineTests.FakeWanConfig()) { TransientRetryDelays = NoDelay };
        await s.StartAsync(new WanVideoRequest { Prompt = "a cat" });

        Assert.Equal(2, wan.Calls);
        Assert.Equal(WanJobPhase.Completed, s.Phase);
    }

    [Fact]
    public async Task WanJob_PollingGlitchAfterTaskIssued_IsNotResubmitted()
    {
        // 서버 태스크가 이미 발번돼 진행 중일 수 있음 — 재제출하면 중복 과금
        var wan = new ScriptedWan(_ => new WanGenerationResult(false, WanTaskStatus.Running, null, "poll timed out (504)", "task-1", TimeSpan.Zero));
        var s = new WanJobState(wan, new OkMedia(_dir), new WanEngineTests.FakeWanConfig()) { TransientRetryDelays = NoDelay };
        await s.StartAsync(new WanVideoRequest { Prompt = "a cat" });

        Assert.Equal(1, wan.Calls);
        Assert.Equal(WanJobPhase.Failed, s.Phase);
    }

    [Fact]
    public async Task WanJob_TransientDownloadFailure_IsRetried()
    {
        var media = new OkMedia(_dir) { FailFirst = 1, FailMessage = "로컬 다운로드 실패(원격 URL 유지): Response status code does not indicate success: 503 (Service Unavailable)." };
        var s = new WanJobState(new ScriptedWan(Ok), media, new WanEngineTests.FakeWanConfig()) { TransientRetryDelays = NoDelay };
        await s.StartAsync(new WanVideoRequest { Prompt = "a cat" });

        Assert.Equal(2, media.Calls);
        Assert.True(s.IsLocal);
        Assert.Equal(WanJobPhase.Completed, s.Phase);
    }

    [Fact]
    public async Task WanJob_ThrowingSubscriber_DoesNotBreakStateMachine()
    {
        var s = new WanJobState(new ScriptedWan(Ok), new OkMedia(_dir), new WanEngineTests.FakeWanConfig());
        s.OnChange += () => throw new InvalidOperationException("ui boom");
        await s.StartAsync(new WanVideoRequest { Prompt = "a cat" });
        Assert.Equal(WanJobPhase.Completed, s.Phase);
    }

    // ── 🧯 부분 산출물 정리 ──

    [Fact]
    public async Task OverlayFailure_DeletesPartialOutput_ButNeverTheInput()
    {
        var input = Path.Combine(_dir, "in.mp4");
        var output = Path.Combine(_dir, "out.mp4");
        File.WriteAllBytes(input, new byte[] { 1, 2, 3 });
        var svc = new FFmpegVideoStitchService(() => "ffmpeg.exe", (_, _, _) => { File.WriteAllBytes(output, new byte[] { 9 }); return Task.FromResult(false); });

        var r = await svc.BurnInOverlayAsync(input, null, "광고 고지", WatermarkPlacement.BottomRight, output);
        Assert.False(r.Ok);
        Assert.False(File.Exists(output));
        Assert.True(File.Exists(input));

        var same = await svc.BurnInOverlayAsync(input, null, "광고 고지", WatermarkPlacement.BottomRight, input);   // 동일 경로 — 원본 보호
        Assert.False(same.Ok);
        Assert.True(File.Exists(input));
    }

    [Fact]
    public async Task OverlayCancel_DeletesPartialOutput()
    {
        var input = Path.Combine(_dir, "in2.mp4");
        var output = Path.Combine(_dir, "out2.mp4");
        File.WriteAllBytes(input, new byte[] { 1, 2, 3 });
        using var cts = new CancellationTokenSource();
        var svc = new FFmpegVideoStitchService(() => "ffmpeg.exe", (_, _, _) => { File.WriteAllBytes(output, new byte[] { 9, 9 }); cts.Cancel(); return Task.FromResult(false); });

        var r = await svc.BurnInOverlayAsync(input, null, "고지", WatermarkPlacement.TopLeft, output, cts.Token);
        Assert.False(r.Ok);
        Assert.False(File.Exists(output));
    }

    [Fact]
    public async Task LastFrameZeroByte_IsDeleted_SoItIsNeverReusedAsAnchor()
    {
        var video = Path.Combine(_dir, "cut.mp4");
        var png = Path.Combine(_dir, "cut.last.png");
        File.WriteAllBytes(video, new byte[] { 1 });
        var svc = new FFmpegVideoStitchService(() => "ffmpeg.exe", (_, _, _) => { File.WriteAllBytes(png, Array.Empty<byte>()); return Task.FromResult(true); });

        Assert.False(await svc.ExtractLastFrameAsync(video, png));
        Assert.False(File.Exists(png));
        Assert.True(File.Exists(video));
    }

    [Fact]
    public void RenderQueuePage_HasRecoveryBanner_WithBothActions()
    {
        var razor = File.ReadAllText(Path.Combine(RepoRoot(), "PromptFlowStudio", "Blazor", "Pages", "RenderQueue.razor"));
        Assert.Contains("data-queue-recovery=\"1\"", razor, StringComparison.Ordinal);
        Assert.Contains("🔄 중단된 작업 재개", razor, StringComparison.Ordinal);
        Assert.Contains("🧹 중단 기록 정리", razor, StringComparison.Ordinal);
    }

    private static string RepoRoot()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !File.Exists(Path.Combine(d.FullName, "Launcher.csproj"))) d = d.Parent;
        return d?.FullName ?? throw new DirectoryNotFoundException("repo root");
    }

    // ── fakes ──

    private static async Task<RenderExecutionResult> BlockUntilCancelled(int n, BatchRenderJob job, CancellationToken ct)
    {
        await Task.Delay(Timeout.Infinite, ct);
        throw new OperationCanceledException(ct);
    }

    private static WanGenerationResult Ok(int n)
        => new(true, WanTaskStatus.Succeeded, "https://example.invalid/t" + n.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".mp4", "ok", "t" + n.ToString(System.Globalization.CultureInfo.InvariantCulture), TimeSpan.FromSeconds(1));

    private sealed class ScriptedEngine(Func<int, BatchRenderJob, CancellationToken, Task<RenderExecutionResult>> step) : IRenderExecutionEngine
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);
        public bool IsAvailable => true;
        public string EngineKind => "Cloud";
        public Task<RenderExecutionResult> ExecuteAsync(BatchRenderJob job, IProgress<int> progress, CancellationToken ct)
            => step(Interlocked.Increment(ref _calls), job, ct);
    }

    private sealed class ScriptedWan(Func<int, WanGenerationResult> step) : IWanApiService
    {
        public int Calls;
        public bool Enabled => true;
        public Task<WanSubmitResult> SubmitAsync(WanVideoRequest request, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<WanTaskResult> QueryAsync(string taskId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<(bool Ok, string Message)> ValidateKeyAsync(string apiKey, string baseUrl, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<WanUploadResult> UploadImageAsync(string localImagePath, string? model = null, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<WanGenerationResult> GenerateAsync(WanVideoRequest request, IProgress<WanProgress>? progress = null, CancellationToken ct = default)
            => Task.FromResult(step(++Calls));
    }

    private sealed class OkMedia(string root) : ILocalMediaService
    {
        public int Calls;
        public int FailFirst;
        public string FailMessage = "fail";
        public string MediaRoot => root;
        public string VirtualHost => "media.local";
        public Task<LocalMediaResult> DownloadAsync(string jobId, string remoteUrl, IProgress<double>? progress = null, CancellationToken ct = default)
        {
            if (++Calls <= FailFirst) return Task.FromResult(new LocalMediaResult(false, null, remoteUrl, remoteUrl, 0, FailMessage));
            var p = Path.Combine(root, jobId + ".mp4");
            File.WriteAllBytes(p, new byte[] { 1, 2, 3 });
            return Task.FromResult(new LocalMediaResult(true, p, "https://media.local/" + jobId + ".mp4", remoteUrl, 3, "ok"));
        }
        public string ToPlaybackUrl(string localPath) => "https://media.local/" + Path.GetFileName(localPath);
        public string ToFileUrl(string localPath) => "file:///" + localPath;
    }
}
