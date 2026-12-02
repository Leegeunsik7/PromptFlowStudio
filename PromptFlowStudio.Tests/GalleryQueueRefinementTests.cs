using System.Text.Json;
using PromptFlowStudio.Services.AI;
using PromptFlowStudio.Services.Batch;
using PromptFlowStudio.Services.Gallery;
using PromptFlowStudio.Services.Pluto;
using PromptFlowStudio.Services.Render;
using PromptFlowStudio.ViewModels;

namespace PromptFlowStudio.Tests;

/// <summary>
/// 🖼️ 미디어 앨범 메타 배지 · 👍 학습 등록 · 🗑️ 중복/실패 정리 · 🎞️ 렌더 큐 🎲 새 시드 재시도 · 🧹 완료/실패 정리 ·
/// 자율 발견 결함(재정렬 미렌더 · durationSec 뱃지 누락 · 고아 포스터 · 재생 중 삭제 잠금 · 정리 중복 실행) 회귀 잠금.
/// </summary>
[Trait("Category", "FastUnit")]
public partial class GalleryQueueRefinementTests : IDisposable
{
    private const string Prompt = "golden retriever running on a sunny beach, cinematic slow motion";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pfs_gq_" + Guid.NewGuid().ToString("N"));

    public GalleryQueueRefinementTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    // ── 🎞️ 렌더 큐 ──

    [Fact]
    public void RetryFresh_FailedJob_RequeuesWithNewSeed_StabilizedPrompt_AndRawRestoredOnNextRegen()
    {
        using var q = new RenderQueueService(TimeSpan.Zero, autoStart: false);
        var job = new BatchRenderJob { Prompt = Prompt, Seed = 42 };
        q.Enqueue(new[] { job });
        job.Status = BatchJobStatus.Failed;
        job.ErrorMessage = "boom";

        Assert.True(q.RetryFresh(job.JobId, 777, stabilize: true));
        Assert.Equal(BatchJobStatus.Queued, job.Status);
        Assert.Equal(777, job.Seed);
        Assert.Null(job.ErrorMessage);
        Assert.Contains(RenderQueueService.QcStabilizeAnchor, job.Prompt, StringComparison.Ordinal);
        Assert.Equal(Prompt, MultiDurationPlanner.MetaOf(job, RenderQueueService.MetaQcRawPrompt));

        job.Status = BatchJobStatus.Failed;
        Assert.True(q.RegenerateJob(job.JobId, 778));   // 다음 재생성 — 원문 복귀(앵커 누적 없음)
        Assert.Equal(Prompt, job.Prompt);
        Assert.Equal(778, job.Seed);
    }

    [Fact]
    public void RetryFresh_RejectsActiveJobs()
    {
        using var q = new RenderQueueService(TimeSpan.Zero, autoStart: false);
        var job = new BatchRenderJob { Prompt = Prompt, Seed = 1 };
        q.Enqueue(new[] { job });
        Assert.False(q.RetryFresh(job.JobId, 2, stabilize: true));
        Assert.Equal(1, job.Seed);
    }

    [Fact]
    public void ClearFinished_RemovesTerminalEntries_KeepsLiveGroups_AndNeverDeletesMedia()
    {
        var media = Path.Combine(_dir, "done.mp4");
        File.WriteAllBytes(media, new byte[4096]);
        using var q = new RenderQueueService(TimeSpan.Zero, autoStart: false);
        var done = new BatchRenderJob { Prompt = "a", OutputPath = media };
        var failed = new BatchRenderJob { Prompt = "b" };
        var cancelled = new BatchRenderJob { Prompt = "c" };
        var waiting = new BatchRenderJob { Prompt = "d" };
        var groupDone = new BatchRenderJob { Prompt = "e", StitchGroupId = "g1" };
        var groupLive = new BatchRenderJob { Prompt = "f", StitchGroupId = "g1" };
        q.Enqueue(new[] { done, failed, cancelled, waiting, groupDone, groupLive });
        done.Status = BatchJobStatus.Completed;
        failed.Status = BatchJobStatus.Failed;
        cancelled.Status = BatchJobStatus.Cancelled;
        groupDone.Status = BatchJobStatus.Completed;

        Assert.Equal(3, q.ClearFinished());
        Assert.Contains(waiting, q.Queue);
        Assert.Contains(groupDone, q.Queue);   // 같은 합본 그룹 컷이 대기 중 → 보존
        Assert.Contains(groupLive, q.Queue);
        Assert.True(File.Exists(media));       // 목록 정리만 — 내보낸 미디어 보존
    }

    [Fact]
    public void QueueVm_RetryFresh_TargetsFailedAndQcWarnedJobsOnly()
    {
        using var q = new RenderQueueService(TimeSpan.Zero, autoStart: false);
        var warned = new BatchRenderJob { Prompt = Prompt, Seed = 10 };
        var clean = new BatchRenderJob { Prompt = Prompt, Seed = 20 };
        q.Enqueue(new[] { warned, clean });
        warned.Status = BatchJobStatus.Completed;
        warned.Metadata = MultiDurationPlanner.WithMeta(null, RenderQueueService.MetaQcDegraded, "flicker");
        clean.Status = BatchJobStatus.Completed;
        using var vm = new RenderQueueViewModel(q, TimeSpan.Zero);

        Assert.True(RenderQueueViewModel.IsQcWarned(warned));
        Assert.False(RenderQueueViewModel.CanRetryFresh(clean));
        Assert.False(vm.RetryFresh(clean.JobId));
        Assert.True(vm.RetryFresh(warned.JobId));
        Assert.Equal(BatchJobStatus.Queued, warned.Status);
        Assert.Equal(RenderQueueViewModel.FreshSeed(10), warned.Seed);
        Assert.NotEqual(10, warned.Seed);
        Assert.Null(MultiDurationPlanner.MetaOf(warned, RenderQueueService.MetaQcDegraded));
        Assert.Equal(1, vm.FinishedCount);
    }

    /// <summary>자율 발견 — 0% 대기 작업만 재정렬하면 진행률 해시가 같아 Version 불변 → ShouldRender 가 재정렬을 그리지 않던 결함.</summary>
    [Fact]
    public void QueueVm_Version_Bumps_OnReorderOfZeroPercentQueuedJobs()
    {
        using var q = new RenderQueueService(TimeSpan.Zero, autoStart: false);
        var a = new BatchRenderJob { Prompt = "a" };
        var b = new BatchRenderJob { Prompt = "b" };
        q.Enqueue(new[] { a, b });
        using var vm = new RenderQueueViewModel(q, TimeSpan.Zero);
        var before = vm.Version;

        Assert.True(q.MoveJobToTop(b.JobId));

        Assert.Equal(b.JobId, vm.Jobs[0].JobId);
        Assert.True(vm.Version > before);
    }

    // ── 🖼️ 미디어 앨범 ──

    private string WriteClip(string name, byte[] bytes, object? meta = null)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllBytes(path, bytes);
        if (meta is not null) File.WriteAllText(GalleryMediaService.MetaPathFor(path), JsonSerializer.Serialize(meta));
        return path;
    }

    private static byte[] Bytes(int n, byte fill)
    {
        var b = new byte[n];
        Array.Fill(b, fill);
        return b;
    }

    [Fact]
    public void MetaKeys_MatchRenderPipelineConstants()
    {
        Assert.Equal(MultiDurationPlanner.MetaWanFamily, GalleryMediaService.MetaKeyWanFamily);
        Assert.Equal(RenderQueueService.MetaQcRawPrompt, GalleryMediaService.MetaKeyQcRawPrompt);
        Assert.Equal(RenderQueueService.MetaQcSelfHealed, GalleryMediaService.MetaKeyQcSelfHealed);
        Assert.Equal(RenderQueueService.MetaQcDegraded, GalleryMediaService.MetaKeyQcDegraded);
        Assert.Equal(RenderQueueService.MetaQcDiagnosis, GalleryMediaService.MetaKeyQcDiagnosis);
    }

    [Fact]
    public void Scan_SurfacesRefinedPrompt_Model_Qc_Learned_AndQueueDurationSec()
    {
        WriteClip("refined.mp4", Bytes(4096, 1), new
        {
            prompt = Prompt + ", steady camera",
            engine = "ComfyUI",
            durationSec = 5.0,
            plutoLearned = true,
            metadata = new Dictionary<string, string>
            {
                [GalleryMediaService.MetaKeyRawPrompt] = Prompt,
                [GalleryMediaService.MetaKeyWanFamily] = "Wan26",
                [GalleryMediaService.MetaKeyQcDegraded] = "flicker",
            },
        });
        WriteClip("healed.mp4", Bytes(4096, 2), new
        {
            prompt = Prompt,
            engine = "Cloud",
            metadata = new Dictionary<string, string> { [GalleryMediaService.MetaKeyQcSelfHealed] = "true", [GalleryMediaService.MetaKeyQcDiagnosis] = "dark" },
        });
        var g = new GalleryMediaService();
        var items = g.ScanGalleryItems(_dir);
        var r = items.Single(i => i.Title == "refined");
        var h = items.Single(i => i.Title == "healed");

        Assert.True(r.IsRefinedPrompt);
        Assert.Equal("Wan26", GalleryMediaService.ModelBadge(r));
        Assert.Equal(GalleryQcStatus.Degraded, r.QcStatus);
        Assert.Equal("⚠ QC 경고", GalleryMediaService.QcBadge(r.QcStatus));
        Assert.True(r.IsLearned);
        Assert.Equal(5.0, r.DurationSeconds);   // 자율 발견 — 렌더 큐 사이드카 durationSec 폴백

        Assert.False(h.IsRefinedPrompt);
        Assert.Equal("Cloud", GalleryMediaService.ModelBadge(h));
        Assert.Equal(GalleryQcStatus.SelfHealed, h.QcStatus);
        Assert.Equal("dark", h.QcDiagnosis);
    }

    [Fact]
    public void LearnFromItem_RecordsRecipe_MarksMeta_AndBlocksDuplicateLearning()
    {
        WriteClip("good.mp4", Bytes(4096, 3), new { prompt = Prompt, engine = "ComfyUI" });
        WriteClip("mock.mp4", Bytes(4096, 4), new { prompt = Prompt, engine = "Mock" });
        var mem = new PlutoVideoLearningMemoryService(Path.Combine(_dir, "_mem", PlutoVideoLearningMemoryService.FileName));
        var g = new GalleryMediaService();
        var vm = new GalleryViewModel(g);
        vm.Refresh(_dir);
        var good = g.Items.Single(i => i.Title == "good");
        var mock = g.Items.Single(i => i.Title == "mock");
        var before = mem.LearnedRuleCount;

        Assert.False(vm.LearnFromItem(mock, mem));
        Assert.True(vm.LearnFromItem(good, mem));
        Assert.True(good.IsLearned);
        Assert.True(mem.LearnedRuleCount > before);
        Assert.False(vm.LearnFromItem(good, mem));   // 재클릭 중복 학습 차단

        using var doc = JsonDocument.Parse(File.ReadAllText(GalleryMediaService.MetaPathFor(good.FilePath)));
        Assert.True(doc.RootElement.GetProperty("plutoLearned").GetBoolean());
        Assert.Equal(Prompt, doc.RootElement.GetProperty("prompt").GetString());   // 기존 필드 보존
        Assert.True(new GalleryMediaService().ScanGalleryItems(_dir).Single(i => i.Title == "good").IsLearned);
    }

    [Fact]
    public async Task Cleanup_DeletesDuplicatesBrokenAndOrphans_KeepsProtectedAndUnique()
    {
        var content = Bytes(8192, 7);
        var older = WriteClip("dup_old.mp4", content);
        File.SetLastWriteTimeUtc(older, DateTime.UtcNow.AddDays(-2));
        var newer = WriteClip("dup_new.mp4", content, new { prompt = "x" });
        var fav = WriteClip("dup_fav.mp4", content, new { prompt = "x", isFavorite = true });
        var unique = WriteClip("unique.mp4", Bytes(8192, 9));
        var broken = WriteClip("broken.mp4", Array.Empty<byte>());
        var orphanMeta = Path.Combine(_dir, "gone.meta.json");
        File.WriteAllText(orphanMeta, "{}");
        var orphanPoster = Path.Combine(_dir, "gone2" + GalleryMediaService.PosterSuffix);
        File.WriteAllBytes(orphanPoster, new byte[10]);

        var g = new GalleryMediaService();
        var vm = new GalleryViewModel(g);
        vm.Refresh(_dir);
        var plan = await vm.PlanCleanupAsync(_dir);

        Assert.NotNull(plan);
        var (dups, brk, orph, _) = GalleryViewModel.Summarize(plan);
        Assert.Equal(2, dups);
        Assert.Equal(1, brk);
        Assert.Equal(2, orph);
        Assert.All(plan!.Where(c => c.Reason == GalleryCleanupReason.Duplicate), c => Assert.Equal(fav, c.KeptPath));
        Assert.True(File.Exists(older));   // 계획만으로는 아무것도 지우지 않음

        var r = await vm.ExecutePendingCleanupAsync();

        Assert.NotNull(r);
        Assert.Equal(5, r!.Deleted);
        Assert.Equal(0, r.Failed);
        Assert.True(File.Exists(fav));
        Assert.True(File.Exists(unique));
        Assert.False(File.Exists(older));
        Assert.False(File.Exists(newer));
        Assert.False(File.Exists(GalleryMediaService.MetaPathFor(newer)));
        Assert.False(File.Exists(broken));
        Assert.False(File.Exists(orphanMeta));
        Assert.False(File.Exists(orphanPoster));
        Assert.DoesNotContain(g.Items, i => i.FilePath == older || i.FilePath == newer);
        Assert.Null(vm.PendingCleanup);
    }

    /// <summary>자율 발견 — 정리 중복 클릭/동시 실행 차단(가드는 첫 await 이전에 동기 획득).</summary>
    [Fact]
    public async Task Cleanup_ConcurrentPlanRequest_IsRejected()
    {
        WriteClip("a.mp4", Bytes(4096, 1));
        var vm = new GalleryViewModel(new GalleryMediaService());
        vm.Refresh(_dir);

        var first = vm.PlanCleanupAsync(_dir);
        var second = await vm.PlanCleanupAsync(_dir);

        Assert.Null(second);
        Assert.NotNull(await first);
        Assert.False(vm.IsCleanupBusy);
        Assert.Null(await vm.ExecutePendingCleanupAsync());   // 후보 0개 → 실행 없음
    }

    /// <summary>자율 발견 — 삭제 시 숨김 포스터(.poster.jpg)가 고아로 남던 결함.</summary>
    [Fact]
    public void Delete_RemovesPosterSidecar()
    {
        var clip = WriteClip("p.mp4", Bytes(4096, 5), new { prompt = "x" });
        var poster = GalleryMediaService.PosterPathFor(clip);
        File.WriteAllBytes(poster, new byte[16]);
        var g = new GalleryMediaService();
        var vm = new GalleryViewModel(g);
        vm.Refresh(_dir);

        Assert.True(vm.Delete(g.Items.Single(i => i.Title == "p")));
        Assert.False(File.Exists(clip));
        Assert.False(File.Exists(GalleryMediaService.MetaPathFor(clip)));
        Assert.False(File.Exists(poster));
    }

    // ── Step 2.4 — 👍 학습됨 필터 · 원본/보정 나란히 비교 · 큐 경과/ETA · 재시도 배지 ──

    [Fact]
    public void LearnedFilter_ShowsOnlyLearned_AndCountTracksLearnAndDelete()
    {
        WriteClip("l1.mp4", Bytes(4096, 11), new { prompt = Prompt, plutoLearned = true });
        WriteClip("l2.mp4", Bytes(4096, 12), new { prompt = Prompt + " at dusk", engine = "ComfyUI" });
        WriteClip("l3.mp4", Bytes(4096, 13), new { prompt = "plain" });
        var mem = new PlutoVideoLearningMemoryService(Path.Combine(_dir, "_mem", PlutoVideoLearningMemoryService.FileName));
        var g = new GalleryMediaService();
        var vm = new GalleryViewModel(g);
        vm.Refresh(_dir);
        Assert.Equal(1, vm.LearnedCount);

        vm.SetFilter(GalleryFilter.Learned);
        Assert.Equal(new[] { "l1" }, vm.MediaItems.Select(i => i.Title).ToArray());

        // 학습 등록 직후 필터 목록 · 칩 개수 즉시 동기화(자율 발견: 재적용 누락)
        Assert.True(vm.LearnFromItem(g.Items.Single(i => i.Title == "l2"), mem));
        Assert.Equal(2, vm.LearnedCount);
        Assert.Equal(2, vm.MediaItems.Count);

        Assert.True(vm.Delete(g.Items.Single(i => i.Title == "l1")));
        Assert.Equal(1, vm.LearnedCount);
        Assert.Equal(new[] { "l2" }, vm.MediaItems.Select(i => i.Title).ToArray());
    }

    [Fact]
    public void PromptComparison_ExposesRawRefinedRuleCountAndQc()
    {
        WriteClip("cmp.mp4", Bytes(4096, 21), new
        {
            prompt = Prompt + ", warm golden hour",
            rawPrompt = "dog on beach",
            plutoLearned = true,
            metadata = new Dictionary<string, string> { [GalleryMediaService.MetaKeyPlutoLearnedRules] = "3", [GalleryMediaService.MetaKeyQcSelfHealed] = "true" },
        });
        var g = new GalleryMediaService();
        g.ScanGalleryItems(_dir);
        var it = g.Items.Single(i => i.Title == "cmp");

        var c = GalleryViewModel.BuildPromptComparison(it);
        Assert.NotNull(c);
        Assert.True(c!.IsRefined);
        Assert.Equal("dog on beach", c.RawPrompt);
        Assert.Equal(Prompt + ", warm golden hour", c.RefinedPrompt);
        Assert.Equal(3, c.AppliedRuleCount);
        Assert.Equal("학습 규칙 3개 적용", c.RuleLabel);
        Assert.Equal(GalleryMediaService.QcBadge(GalleryQcStatus.SelfHealed), c.QcLabel);
        Assert.True(c.IsLearned);
        Assert.Equal(GalleryMediaService.MetaKeyPlutoLearnedRules, PlutoStudioGuidance.MetaLearnedRules);   // 키 동기화 잠금
    }

    [Fact]
    public void PromptComparison_UnrefinedFallsBack_AndNullForSamplesOrEmpty()
    {
        WriteClip("raw.mp4", Bytes(4096, 22), new { prompt = "as typed" });
        var g = new GalleryMediaService();
        g.ScanGalleryItems(_dir);
        var c = GalleryViewModel.BuildPromptComparison(g.Items.Single(i => i.Title == "raw"));
        Assert.NotNull(c);
        Assert.False(c!.IsRefined);
        Assert.Equal(c.RawPrompt, c.RefinedPrompt);
        Assert.Null(c.AppliedRuleCount);
        Assert.Equal("규칙 기록 없음", c.RuleLabel);
        Assert.Equal("QC 기록 없음", c.QcLabel);
        Assert.Null(GalleryViewModel.BuildPromptComparison(null));
        Assert.Null(GalleryViewModel.BuildPromptComparison(new GalleryItem { Title = "s", FilePath = "s.mp4", Prompt = "x", IsSample = true }));
        Assert.Null(GalleryViewModel.BuildPromptComparison(new GalleryItem { Title = "e", FilePath = "e.mp4", Prompt = "  " }));
    }

    private sealed class FakeClipboard(Func<string?, bool> impl) : PromptFlowStudio.Services.Platform.IClipboardService
    {
        public string? Last;
        public bool SetText(string? text) { Last = text; return impl(text); }
    }

    [Fact]
    public void CopyPromptText_ReportsOutcome_AndIsolatesClipboardExceptions()
    {
        var vm = new GalleryViewModel(new GalleryMediaService());
        var ok = new FakeClipboard(_ => true);
        Assert.True(vm.CopyPromptText(ok, "raw text", "원본 프롬프트"));
        Assert.Equal("raw text", ok.Last);
        Assert.Equal("📋 원본 프롬프트 복사됨", vm.StatusMessage);

        var throws = new FakeClipboard(_ => throw new System.Runtime.InteropServices.ExternalException("clipboard busy"));
        Assert.False(vm.CopyPromptText(throws, "x", "보정 프롬프트"));   // 예외가 UI 로 전파되지 않음
        Assert.StartsWith("⚠ 보정 프롬프트 복사 실패", vm.StatusMessage, StringComparison.Ordinal);

        Assert.False(vm.CopyPromptText(null, "x", "프롬프트"));
        Assert.False(vm.CopyPromptText(ok, "  ", "프롬프트"));
    }

    [Fact]
    public void FocusByPath_ClearsChipFilters_SoDeepLinkedItemStaysSelected()
    {
        var clip = WriteClip("focus.mp4", Bytes(4096, 31), new { prompt = "x", resolution = "1280x720" });
        var g = new GalleryMediaService();
        var vm = new GalleryViewModel(g);
        vm.Refresh(_dir);
        vm.SetAspectChip(GalleryAspectChip.V9x16);   // 가로 클립을 걸러내는 칩
        Assert.DoesNotContain(vm.MediaItems, i => i.Title == "focus");

        Assert.True(vm.FocusByPath(clip));
        Assert.Equal(GalleryAspectChip.Any, vm.AspectChip);
        Assert.Contains(vm.MediaItems, i => i.Title == "focus");
        vm.ApplyFilter();
        Assert.Equal("focus", vm.SelectedItem?.Title);   // 재적용 후에도 선택 유지
    }

    [Fact]
    public void QueueJobEta_ElapsedAndRemaining_FromProgressOrBaseline()
    {
        var start = new DateTimeOffset(2026, 11, 30, 0, 0, 0, TimeSpan.Zero);
        var job = new BatchRenderJob { Prompt = "a", Resolution = "1920x1080", Status = BatchJobStatus.Processing, StartedAtUtc = start, ProgressPercent = 25 };
        var now = start.AddSeconds(30);

        Assert.Equal(TimeSpan.FromSeconds(30), RenderQueueService.JobElapsed(job, now));
        Assert.Equal(TimeSpan.FromSeconds(90), RenderQueueService.EstimateJobRemaining(job, now, null));   // 30s × 75/25
        job.ProgressPercent = 0;
        Assert.Equal(TimeSpan.FromSeconds(70), RenderQueueService.EstimateJobRemaining(job, now, 100));    // 기준 100s × 1080p 가중 1.0 − 30s
        Assert.Null(RenderQueueService.EstimateJobRemaining(job, now, null));
        Assert.Equal(TimeSpan.Zero, RenderQueueService.EstimateJobRemaining(job, start.AddSeconds(500), 100));
        Assert.Equal(TimeSpan.Zero, RenderQueueService.JobElapsed(job, start.AddSeconds(-5)));            // 시계 역행

        job.Status = BatchJobStatus.Completed;
        Assert.Null(RenderQueueService.JobElapsed(job, now));
        Assert.Null(RenderQueueService.JobElapsed(new BatchRenderJob { Status = BatchJobStatus.Processing }, now));
    }

    [Fact]
    public void QueueBadgeFormatting_ElapsedRemainingRetry()
    {
        Assert.Equal("경과 0:42", RenderQueueService.FormatJobElapsed(TimeSpan.FromSeconds(42.9)));
        Assert.Equal("경과 2:05", RenderQueueService.FormatJobElapsed(TimeSpan.FromSeconds(125)));
        Assert.Equal("경과 1:02:03", RenderQueueService.FormatJobElapsed(TimeSpan.FromSeconds(3723)));
        Assert.Equal("남은 시간 약 42초", RenderQueueService.FormatJobRemaining(TimeSpan.FromSeconds(41.2)));
        Assert.Equal("남은 시간 약 3분 5초", RenderQueueService.FormatJobRemaining(TimeSpan.FromSeconds(185)));
        Assert.Equal("남은 시간 약 2분", RenderQueueService.FormatJobRemaining(TimeSpan.FromSeconds(120)));
        Assert.Equal("곧 완료", RenderQueueService.FormatJobRemaining(TimeSpan.Zero));
        Assert.Null(RenderQueueService.FormatJobRemaining(null));
        Assert.Null(RenderQueueService.FormatRetryBadge(0));
        Assert.Equal("재시도 2회", RenderQueueService.FormatRetryBadge(2));
    }

    [Fact]
    public async Task Queue_StampsStartedAt_CountsUserRetries_AndVmExposesLabels()
    {
        var clock = new DateTimeOffset(2026, 11, 30, 9, 0, 0, TimeSpan.FromHours(9));
        using var q = new RenderQueueService(TimeSpan.Zero, autoStart: false) { EtaClock = () => clock };
        var job = new BatchRenderJob { Prompt = Prompt, Seed = 5 };
        q.Enqueue(new[] { job });
        Assert.Null(job.StartedAtUtc);

        await q.ProcessQueueAsync(CancellationToken.None);
        Assert.Equal(BatchJobStatus.Completed, job.Status);
        Assert.Equal(clock.ToUniversalTime(), job.StartedAtUtc);
        Assert.Equal(0, job.UserRetryCount);

        Assert.True(q.RetryFresh(job.JobId, 6, stabilize: true));     // 🎲
        Assert.Null(job.StartedAtUtc);                                  // 재적재 → 시작 시각 초기화
        job.Status = BatchJobStatus.Failed;
        Assert.True(q.RetryJob(job.JobId));                             // ↺
        Assert.Equal(2, job.UserRetryCount);
        Assert.Equal("재시도 2회", RenderQueueViewModel.RetryBadge(job));

        using var vm = new RenderQueueViewModel(q, TimeSpan.Zero) { NowUtc = () => clock.ToUniversalTime().AddSeconds(20) };
        var live = new BatchRenderJob { Prompt = "b", Status = BatchJobStatus.Processing, StartedAtUtc = clock.ToUniversalTime(), ProgressPercent = 50 };
        Assert.Equal("경과 0:20", vm.ElapsedLabel(live));
        Assert.Equal("남은 시간 약 20초", vm.RemainingLabel(live));
        Assert.Null(vm.ElapsedLabel(job));                              // 대기 작업은 타이머 없음
        Assert.Null(vm.RemainingLabel(job));
    }

    [Fact]
    public void Pages_WireLearnedChip_PromptDiff_QueueEta_AndLiveTickDisposal()
    {
        var root = RepoRoot();
        var gal = File.ReadAllText(Path.Combine(root, "PromptFlowStudio", "Blazor", "Pages", "MediaGallery.razor"));
        Assert.Contains("data-gallery-filter-learned=\"1\"", gal, StringComparison.Ordinal);
        Assert.Contains("Vm.SetFilter(GalleryFilter.Learned)", gal, StringComparison.Ordinal);
        Assert.Contains("data-gallery-prompt-diff=\"1\"", gal, StringComparison.Ordinal);
        Assert.Contains("data-gallery-copy=\"raw\"", gal, StringComparison.Ordinal);
        Assert.Contains("data-gallery-copy=\"refined\"", gal, StringComparison.Ordinal);
        Assert.Contains("Vm.CopyPromptText(Clipboard,", gal, StringComparison.Ordinal);
        Assert.DoesNotContain("=> Clipboard.SetText(", gal, StringComparison.Ordinal);   // 결과 무시 복사 금지

        var queue = File.ReadAllText(Path.Combine(root, "PromptFlowStudio", "Blazor", "Pages", "RenderQueue.razor"));
        Assert.Contains("data-queue-job-eta=\"1\"", queue, StringComparison.Ordinal);
        Assert.Contains("data-queue-retry-count=", queue, StringComparison.Ordinal);
        var dispose = queue.IndexOf("public void Dispose()", StringComparison.Ordinal);
        Assert.True(dispose > 0);
        Assert.True(queue.IndexOf("_liveTick?.Dispose();", dispose, StringComparison.Ordinal) > dispose);
        Assert.Contains("if (_disposed || !Vm.NeedsLiveTick) return;", queue, StringComparison.Ordinal);
    }

    // ── UI 결선 · 불변식 ──

    [Fact]
    public void Pages_WireRetryCleanupLearn_AndReleaseVideoBeforeDelete()
    {
        var root = RepoRoot();
        var queue = File.ReadAllText(Path.Combine(root, "PromptFlowStudio", "Blazor", "Pages", "RenderQueue.razor"));
        Assert.Contains("data-queue-retry-fresh=\"1\"", queue, StringComparison.Ordinal);
        Assert.Contains("data-queue-clear-finished=\"1\"", queue, StringComparison.Ordinal);
        Assert.Contains("Vm.RetryFresh(job.JobId)", queue, StringComparison.Ordinal);
        Assert.Contains("완료/실패 항목 정리", queue, StringComparison.Ordinal);

        var gal = File.ReadAllText(Path.Combine(root, "PromptFlowStudio", "Blazor", "Pages", "MediaGallery.razor"));
        Assert.Contains("data-gallery-learn=\"1\"", gal, StringComparison.Ordinal);
        Assert.Contains("data-gallery-cleanup=\"1\"", gal, StringComparison.Ordinal);
        Assert.Contains("data-gallery-prompt=\"refined\"", gal, StringComparison.Ordinal);
        Assert.Contains("_releaseId != si.ItemId", gal, StringComparison.Ordinal);
        var confirm = gal.IndexOf("private async Task Confirm(MediaItem m)", StringComparison.Ordinal);
        Assert.True(confirm > 0);
        var unmount = gal.IndexOf("_modal = null;", confirm, StringComparison.Ordinal);
        var delete = gal.IndexOf("Library.Delete(m.Path);", confirm, StringComparison.Ordinal);
        Assert.True(unmount > 0 && unmount < delete);   // 재생 핸들 해제 → 삭제 순서

        var ws = File.ReadAllText(Path.Combine(root, "PromptFlowStudio", "Blazor", "Pages", "Workspace.razor"));
        Assert.Contains("GalleryMediaService.MetaKeyRawPrompt, rawForGallery", ws, StringComparison.Ordinal);
    }

    // ── ☑️ 일괄 선택 액션(학습 · ZIP · 삭제) · 💽 디스크 요약 ──

    private (GalleryMediaService G, GalleryViewModel Vm) Album()
    {
        var g = new GalleryMediaService();
        var vm = new GalleryViewModel(g);
        vm.Refresh(_dir);
        vm.ToggleSelectMode();
        return (g, vm);
    }

    [Fact]
    public void BatchLearn_RecordsEligibleOnly_SkipsMockAndLearned_AndIsIdempotent()
    {
        WriteClip("ok1.mp4", Bytes(4096, 11), new { prompt = Prompt, engine = "ComfyUI" });
        WriteClip("ok2.mp4", Bytes(4096, 12), new { prompt = "red sports car drifting on wet neon street at night", engine = "ComfyUI" });
        WriteClip("mk.mp4", Bytes(4096, 13), new { prompt = Prompt, engine = "Mock" });
        WriteClip("old.mp4", Bytes(4096, 14), new { prompt = "snowy mountain sunrise timelapse", engine = "ComfyUI", plutoLearned = true });
        var mem = new PlutoVideoLearningMemoryService(Path.Combine(_dir, "_mem", PlutoVideoLearningMemoryService.FileName));
        var (g, vm) = Album();
        vm.SelectAll();
        Assert.Equal(4, vm.CheckedCount);
        var before = mem.LearnedRuleCount;

        var r = vm.LearnChecked(mem);
        Assert.Equal(2, r.Added);
        Assert.Equal(2, r.Skipped);
        Assert.Equal(0, r.Failed);
        Assert.True(mem.LearnedRuleCount > before);
        Assert.True(g.Items.Single(i => i.Title == "ok1").IsLearned);
        Assert.False(g.Items.Single(i => i.Title == "mk").IsLearned);
        Assert.Contains("2개 학습 등록", vm.StatusMessage, StringComparison.Ordinal);

        var after = mem.LearnedRuleCount;
        var again = vm.LearnChecked(mem);   // 재실행 — 추가 기록 없음
        Assert.Equal(0, again.Added);
        Assert.Equal(after, mem.LearnedRuleCount);
    }

    [Fact]
    public void BatchLearn_SameRecipeTwice_RecordsOnce_ButMarksBoth()
    {
        WriteClip("dup1.mp4", Bytes(4096, 21), new { prompt = Prompt, engine = "ComfyUI" });
        WriteClip("dup2.mp4", Bytes(4096, 22), new { prompt = Prompt, engine = "ComfyUI" });
        var mem = new PlutoVideoLearningMemoryService(Path.Combine(_dir, "_mem", PlutoVideoLearningMemoryService.FileName));
        var (g, vm) = Album();
        vm.SelectAll();
        var r = vm.LearnChecked(mem);
        Assert.Equal(1, r.Added);
        Assert.Equal(1, r.Skipped);
        Assert.All(g.Items, i => Assert.True(i.IsLearned));
    }

    [Fact]
    public void BatchZip_DisambiguatesDuplicateNames_BundlesMeta_AndWritesAtomically()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "s1"));
        Directory.CreateDirectory(Path.Combine(_dir, "s2"));
        WriteClip(Path.Combine("s1", "clip.mp4"), Bytes(4096, 31), new { prompt = "a" });
        WriteClip(Path.Combine("s2", "clip.mp4"), Bytes(4096, 32), new { prompt = "b" });
        var (g, _) = Album();
        var zipPath = GalleryMediaService.DefaultBatchZipPath(_dir, new DateTime(2026, 12, 1, 9, 30, 0));
        Assert.EndsWith(Path.Combine("exports", "album_batch_20261201_093000.zip"), zipPath, StringComparison.Ordinal);

        var r = GalleryMediaService.ExportItemsToZip(g.Items, zipPath);
        Assert.True(r.Ok);
        Assert.Equal(2, r.Added);
        Assert.False(File.Exists(zipPath + GalleryMediaService.PartSuffix));
        using (var zip = System.IO.Compression.ZipFile.OpenRead(r.ZipPath!))
        {
            var names = zip.Entries.Select(e => e.FullName).OrderBy(n => n, StringComparer.Ordinal).ToArray();
            Assert.Equal(new[] { "clip (2).meta.json", "clip (2).mp4", "clip.meta.json", "clip.mp4" }, names);
            Assert.Equal(4096, zip.GetEntry("clip (2).mp4")!.Length);
        }

        var second = GalleryMediaService.ExportItemsToZip(g.Items, zipPath);   // 같은 시각 재실행 — 기존 ZIP 보존
        Assert.NotEqual(r.ZipPath, second.ZipPath);
        Assert.True(File.Exists(r.ZipPath));
    }

    [Fact]
    public async Task BatchZip_NothingEligibleOrCanceled_LeavesNoZipAndNoPart()
    {
        var p = WriteClip("gone.mp4", Bytes(4096, 41), new { prompt = "x" });
        var (g, vm) = Album();
        vm.SelectAll();
        File.Delete(p);   // 선택 후 외부 삭제
        var zipPath = Path.Combine(_dir, "exports", "t.zip");
        var r = GalleryMediaService.ExportItemsToZip(g.Items, zipPath);
        Assert.False(r.Ok);
        Assert.False(File.Exists(zipPath));
        Assert.False(File.Exists(zipPath + GalleryMediaService.PartSuffix));

        WriteClip("live.mp4", Bytes(4096, 42), new { prompt = "y" });
        var (g2, _) = Album();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => GalleryMediaService.ExportItemsToZipAsync(g2.Items, zipPath, cts.Token));
        Assert.False(File.Exists(zipPath));
        Assert.False(File.Exists(zipPath + GalleryMediaService.PartSuffix));

        var none = await new GalleryViewModel(new GalleryMediaService()).ExportCheckedZipAsync(_dir);   // 선택 없음
        Assert.False(none.Ok);
    }

    [Fact]
    public async Task BatchDelete_RemovesSidecars_AndFilterChangeDropsHiddenSelections()
    {
        var a = WriteClip("alpha.mp4", Bytes(4096, 51), new { prompt = "alpha shot" });
        var b = WriteClip("beta.mp4", Bytes(4096, 52), new { prompt = "beta shot" });
        File.WriteAllBytes(GalleryMediaService.PosterPathFor(a), Bytes(64, 1));
        var (g, vm) = Album();
        vm.SelectAll();
        Assert.Equal(2, vm.CheckedCount);

        vm.SearchQuery = "alpha";
        vm.ApplyFilter();   // beta 가 화면에서 사라짐 → 선택에서도 제외
        Assert.Equal(1, vm.CheckedCount);
        Assert.Single(vm.CheckedItems());

        var r = await vm.DeleteCheckedAsync();
        Assert.Equal(1, r.Deleted);
        Assert.False(File.Exists(a));
        Assert.False(File.Exists(GalleryMediaService.MetaPathFor(a)));
        Assert.False(File.Exists(GalleryMediaService.PosterPathFor(a)));
        Assert.True(File.Exists(b));   // 보이지 않던 항목은 보존
        Assert.True(File.Exists(GalleryMediaService.MetaPathFor(b)));
        Assert.Single(g.Items);
    }

    [Fact]
    public void Delete_LockedSidecar_StillRemovesItem_NoGhostCard()
    {
        var a = WriteClip("locked.mp4", Bytes(4096, 61), new { prompt = "locked meta" });
        var (g, vm) = Album();
        var item = g.Items.Single();
        using (new FileStream(GalleryMediaService.MetaPathFor(a), FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.True(vm.Delete(item));
        Assert.False(File.Exists(a));
        Assert.Empty(g.Items);
    }

    [Fact]
    public async Task DiskFootprint_CountsMediaPlusSidecars_AndFormatsInvariant()
    {
        var a = WriteClip("d1.mp4", Bytes(4096, 71), new { prompt = "d" });
        File.WriteAllBytes(GalleryMediaService.PosterPathFor(a), Bytes(100, 1));
        WriteClip("d2.mp4", Bytes(2048, 72));
        var (_, vm) = Album();
        var fp = await vm.ComputeDiskFootprintAsync();
        Assert.Equal(2, fp.Count);
        Assert.Equal(4096 + 2048 + 100 + new FileInfo(GalleryMediaService.MetaPathFor(a)).Length, fp.Bytes);
        Assert.StartsWith("총 2개 · ", fp.Label, StringComparison.Ordinal);
        Assert.Equal("1.42 GB", GalleryDiskFootprint.FormatSize((long)(1.42 * 1024 * 1024 * 1024)));
        Assert.Equal("0 B", GalleryDiskFootprint.FormatSize(0));
        var v = vm.ItemsVersion;
        vm.SetFilter(GalleryFilter.Favorites);   // 필터만 변경 — 재실측 세대 유지
        Assert.Equal(v, vm.ItemsVersion);
    }

    [Fact]
    public void Page_WiresBatchBar_DiskSummary_AndReleasesPlayersBeforeBatchDelete()
    {
        var gal = File.ReadAllText(Path.Combine(RepoRoot(), "PromptFlowStudio", "Blazor", "Pages", "MediaGallery.razor"));
        Assert.Contains("☑️ 일괄 선택", gal, StringComparison.Ordinal);
        Assert.Contains("data-gallery-batch-bar=\"1\"", gal, StringComparison.Ordinal);
        Assert.Contains("👍 선택 항목 일괄 학습", gal, StringComparison.Ordinal);
        Assert.Contains("📦 선택 항목 ZIP 내보내기", gal, StringComparison.Ordinal);
        Assert.Contains("🗑️ 선택 항목 일괄 삭제", gal, StringComparison.Ordinal);
        Assert.Contains("data-gallery-disk-summary=\"1\"", gal, StringComparison.Ordinal);
        Assert.Contains("_releaseAll", gal, StringComparison.Ordinal);
        var confirm = gal.IndexOf("private async Task ConfirmBulk()", StringComparison.Ordinal);
        var release = gal.IndexOf("await ReleaseAllPlayersAsync();", confirm, StringComparison.Ordinal);
        var delete = gal.IndexOf("Vm.DeleteCheckedAsync(", confirm, StringComparison.Ordinal);
        Assert.True(confirm > 0 && release > confirm && release < delete);   // 재생 핸들 해제 → 삭제 순서
    }

    [Fact]
    public void PlutoInvariants_Unchanged()
    {
        Assert.Equal(9, PlutoDriveHealthService.CorePlutoFileCount);
        Assert.Equal(6, PlutoConflictMergeService.MergeableHubs.Count);
        Assert.Equal(2, PlutoConflictMergeService.MergeableCompanions.Count);
    }

    private static string RepoRoot()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !File.Exists(Path.Combine(d.FullName, "Launcher.csproj"))) d = d.Parent;
        return d?.FullName ?? throw new InvalidOperationException("repo root not found");
    }
}
