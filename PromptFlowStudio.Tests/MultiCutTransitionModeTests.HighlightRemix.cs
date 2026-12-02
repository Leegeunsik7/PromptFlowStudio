using PromptFlowStudio.Services.Engines;
using PromptFlowStudio.Services.Render;
using PromptFlowStudio.Services.Storyboard;
using PromptFlowStudio.ViewModels;

namespace PromptFlowStudio.Tests;

/// <summary>
/// 🎞️ 15초 하이라이트 리믹스 — 장면 전환/균등/첫 프레임 폴백 3장 보장 · 유튜브 URL 엄격 파서(SSRF/인자 주입) ·
/// yt-dlp 경로(임시 영상 즉시 삭제) vs 부재 폴백(oEmbed + 썸네일 · 텍스트 전용) · 800자 상한 · 컷별 I2V 참조 · ↩ 되돌리기.
/// </summary>
public partial class MultiCutTransitionModeTests
{
    private const string VideoId = "dQw4w9WgXcQ";

    private sealed class RemixFixture : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "pfs_remix_test_" + Guid.NewGuid().ToString("N"));
        public string Refs => Path.Combine(Root, VideoHighlightRemixService.RefsFolderName);
        public List<(string Exe, string[] Args)> Calls { get; } = new();
        public double? Duration = 30;
        public string SceneStderr = "";
        public Func<string[], bool>? FrameFails;
        public Func<string[], CancellationToken, bool>? YtDlp;
        public string? YtTempDir;

        public RemixFixture() => Directory.CreateDirectory(Root);

        public string Video(string name = "clip.mp4")
        {
            var p = Path.Combine(Root, name);
            File.WriteAllBytes(p, new byte[2048]);
            return p;
        }

        public Task<ProcessResult> Run(string exe, IReadOnlyList<string> args, CancellationToken ct)
        {
            var a = args.ToArray();
            Calls.Add((exe, a));
            if (exe.StartsWith("ffprobe", StringComparison.OrdinalIgnoreCase))
                return Task.FromResult(Duration is double d ? new ProcessResult(true, 0, d.ToString(System.Globalization.CultureInfo.InvariantCulture) + "\n", "") : new ProcessResult(true, 1, "", "err"));
            if (exe == "yt-dlp.exe")
            {
                YtTempDir = Path.GetDirectoryName(a[Array.IndexOf(a, "-o") + 1]);
                var ok = YtDlp?.Invoke(a, ct) ?? true;
                if (ok) File.WriteAllBytes(Path.Combine(YtTempDir!, "src.mp4"), new byte[4096]);
                File.WriteAllBytes(Path.Combine(YtTempDir!, "src.mp4.part"), new byte[8]);   // 부분 다운로드 잔여물
                return Task.FromResult(new ProcessResult(true, ok ? 0 : 1, "", ""));
            }
            if (a.Contains("null")) return Task.FromResult(new ProcessResult(true, 0, "", SceneStderr));
            if (FrameFails?.Invoke(a) == true) return Task.FromResult(new ProcessResult(true, 1, "", "seek past end"));
            File.WriteAllBytes(a[^1], new byte[] { 0xFF, 0xD8, 1, 2, 3 });
            return Task.FromResult(new ProcessResult(true, 0, "", ""));
        }

        public VideoHighlightRemixService Service(bool ffmpeg = true, bool ytdlp = false, RemixFetcher? fetch = null, Func<DateTime>? now = null)
            => new(Refs, () => ffmpeg ? @"C:\pfs_fake_tools\ffmpeg.exe" : null, () => ytdlp ? "yt-dlp.exe" : null, Run,
                   fetch ?? ((_, _, _) => Task.FromResult<byte[]?>(null)), now);

        public void Dispose() { try { Directory.Delete(Root, true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
    }

    private static byte[] Jpeg(int n = 4096) { var b = new byte[n]; b[0] = 0xFF; b[1] = 0xD8; return b; }

    // ── 🎞️ 로컬 키프레임 ──

    [Fact]
    public async Task LocalRemix_UsesSceneChanges_NearTargets_AndBuildsThreeFiveSecondCuts()
    {
        using var fx = new RemixFixture { Duration = 30, SceneStderr = "[Parsed_showinfo_2 @ 0] n:0 pts:1 pts_time:1.0\n n:1 pts_time:4.4 \n n:2 pts_time:14.8\n n:3 pts_time:25.0\n" };
        var plan = await fx.Service().FromLocalVideoAsync(fx.Video("night_drive.mp4"), null, "블루아워 드론 야경 & 라이트 트레일 업그레이드");

        Assert.True(plan.Ok, plan.Message);
        Assert.Equal(HighlightRemixMode.LocalKeyframes, plan.Mode);
        Assert.Equal(3, plan.SceneHits);
        Assert.Equal(3, plan.Cuts.Length);
        Assert.All(plan.Cuts, c => Assert.True(File.Exists(c.ReferenceImagePath), c.ReferenceImagePath));
        Assert.All(plan.Cuts, c => Assert.StartsWith(fx.Refs, c.ReferenceImagePath!, StringComparison.OrdinalIgnoreCase));
        Assert.All(plan.Cuts, c => Assert.Contains("블루아워 드론 야경", c.Prompt, StringComparison.Ordinal));
        Assert.Contains("night drive", plan.Title, StringComparison.Ordinal);
        Assert.Empty(Directory.EnumerateFiles(fx.Refs, "*.part", SearchOption.AllDirectories));

        var scene = fx.Calls.Single(c => c.Args.Contains("null")).Args;
        Assert.Contains(scene, x => x.Contains("select='gt(scene,0.28)'", StringComparison.Ordinal) && x.StartsWith("scale=320", StringComparison.Ordinal));
        Assert.Equal("30", scene[Array.IndexOf(scene, "-t") + 1]);
        var seeks = fx.Calls.Where(c => c.Args.Contains("-frames:v")).Select(c => c.Args[Array.IndexOf(c.Args, "-ss") + 1]).ToArray();
        Assert.Equal(new[] { "4.44", "14.84", "25.04" }, seeks);   // 전환 직후 프레임
    }

    [Fact]
    public async Task LocalRemix_ShortStaticClip_FallsBackToUniform_ThenFirstFrame_AlwaysThreeFrames()
    {
        using var fx = new RemixFixture { Duration = 2.0, SceneStderr = "" };
        var plan = await fx.Service().FromLocalVideoAsync(fx.Video(), null, null);
        Assert.True(plan.Ok, plan.Message);
        Assert.Equal(0, plan.SceneHits);
        var seeks = fx.Calls.Where(c => c.Args.Contains("-frames:v")).Select(c => c.Args[Array.IndexOf(c.Args, "-ss") + 1]).ToArray();
        Assert.Equal(new[] { "0.3", "1", "1.7" }, seeks);   // 15 · 50 · 85%

        using var fx2 = new RemixFixture { Duration = null, FrameFails = a => a.Contains("-ss") };   // 길이 미상 + 모든 시크 실패
        var plan2 = await fx2.Service().FromLocalVideoAsync(fx2.Video(), null, null);
        Assert.True(plan2.Ok, plan2.Message);
        Assert.All(plan2.Cuts, c => Assert.True(File.Exists(c.ReferenceImagePath)));
        Assert.Equal(3, fx2.Calls.Count(c => c.Args.Contains("-frames:v") && !c.Args.Contains("-ss")));   // 첫 프레임 최종 폴백
    }

    [Fact]
    public async Task LocalRemix_RejectsMissingFfmpeg_BadExtension_AndUndecodable_WithoutLeftovers()
    {
        using var fx = new RemixFixture();
        Assert.False((await fx.Service(ffmpeg: false).FromLocalVideoAsync(fx.Video(), null, null)).Ok);
        Assert.False((await fx.Service().FromLocalVideoAsync(fx.Video("doc.txt"), null, null)).Ok);
        Assert.False((await fx.Service().FromLocalVideoAsync(Path.Combine(fx.Root, "missing.mp4"), null, null)).Ok);

        fx.FrameFails = _ => true;
        var bad = await fx.Service().FromLocalVideoAsync(fx.Video(), null, null);
        Assert.False(bad.Ok);
        Assert.True(!Directory.Exists(fx.Refs) || !Directory.EnumerateFileSystemEntries(fx.Refs).Any());   // 실패 배치 폴더 정리
    }

    [Fact]
    public void RemixWindow_And_TimestampPicking_AreBounded()
    {
        Assert.Equal((0d, (double?)60), VideoHighlightRemixService.ResolveWindow(null, 300));
        Assert.Equal((100d, (double?)60), VideoHighlightRemixService.ResolveWindow(100, 300));
        Assert.Equal((285d, (double?)15), VideoHighlightRemixService.ResolveWindow(9999, 300));   // 끝을 넘는 ?t=
        Assert.Equal((5d, (double?)null), VideoHighlightRemixService.ResolveWindow(5, null));
        Assert.Equal((0d, (double?)2), VideoHighlightRemixService.ResolveWindow(-3, 2));

        var t = VideoHighlightRemixService.PickTimestamps(10, 20, new[] { 50.0, -1, double.NaN }, out var hits);
        Assert.Equal(0, hits);   // 창 밖 · 비정상 값 무시
        Assert.Equal(new[] { 13.0, 20.0, 27.0 }, t);
        Assert.Equal(new[] { 1.5, 4.4 }, VideoHighlightRemixService.ParseSceneTimes("pts_time:4.4 junk pts_time:1.5 pts_time:abc"));
    }

    // ── 🔗 유튜브 URL ──

    [Theory]
    [InlineData("https://www.youtube.com/watch?v=dQw4w9WgXcQ", null)]
    [InlineData("https://youtube.com/watch?v=dQw4w9WgXcQ&t=90", 90.0)]
    [InlineData("https://youtu.be/dQw4w9WgXcQ?t=1m30s", 90.0)]
    [InlineData("youtu.be/dQw4w9WgXcQ", null)]
    [InlineData("https://www.youtube.com/shorts/dQw4w9WgXcQ", null)]
    [InlineData("https://m.youtube.com/watch?feature=share&v=dQw4w9WgXcQ&t=1h2m3s", 3723.0)]
    [InlineData("http://www.youtube.com/embed/dQw4w9WgXcQ?start=42", 42.0)]
    [InlineData("https://www.youtube.com/watch?v=dQw4w9WgXcQ#t=15", 15.0)]
    public void YouTubeParser_AcceptsStandardForms_AndStartOffsets(string url, double? start)
    {
        Assert.True(VideoHighlightRemixService.TryParseYouTubeUrl(url, out var r));
        Assert.Equal(VideoId, r.VideoId);
        Assert.Equal(start, r.StartSec);
        Assert.Equal("https://www.youtube.com/watch?v=" + VideoId, r.CanonicalUrl);
    }

    [Theory]
    [InlineData("https://evil.com/watch?v=dQw4w9WgXcQ")]
    [InlineData("https://youtube.com.evil.com/watch?v=dQw4w9WgXcQ")]
    [InlineData("https://www.youtube.com@169.254.169.254/watch?v=dQw4w9WgXcQ")]
    [InlineData("https://user:pw@www.youtube.com/watch?v=dQw4w9WgXcQ")]
    [InlineData("https://www.youtube.com:8443/watch?v=dQw4w9WgXcQ")]
    [InlineData("file:///C:/Windows/win.ini")]
    [InlineData("ftp://youtube.com/watch?v=dQw4w9WgXcQ")]
    [InlineData("https://www.youtube.com/watch?v=short")]
    [InlineData("https://www.youtube.com/watch?v=dQw4w9WgXcQ--exec")]
    [InlineData("https://www.youtube.com/watch?v=--exec%20cal")]
    [InlineData("https://youtu.be/../dQw4w9WgXcQ/x")]
    [InlineData("https://www.youtube.com/redirect?q=http://169.254.169.254/")]
    [InlineData("https://www.youtube.com/playlist?list=PL123")]
    [InlineData("http://127.0.0.1/watch?v=dQw4w9WgXcQ")]
    [InlineData("")]
    [InlineData(null)]
    public void YouTubeParser_RejectsSsrfAndInjectionVectors(string? url)
    {
        Assert.False(VideoHighlightRemixService.TryParseYouTubeUrl(url, out _));
    }

    [Fact]
    public void YouTubeTimestamps_AndFetchHostAllowList()
    {
        Assert.Equal(90, VideoHighlightRemixService.ParseTimestamp("90s"));
        Assert.Equal(75, VideoHighlightRemixService.ParseTimestamp("1m15s"));
        Assert.Null(VideoHighlightRemixService.ParseTimestamp("1m15"));
        Assert.Null(VideoHighlightRemixService.ParseTimestamp("abc"));
        Assert.Null(VideoHighlightRemixService.ParseTimestamp("-5"));
        Assert.Null(VideoHighlightRemixService.ParseTimestamp("999999h"));
        Assert.True(VideoHighlightRemixService.IsAllowedFetch(new Uri("https://i.ytimg.com/vi/" + VideoId + "/hqdefault.jpg")));
        Assert.False(VideoHighlightRemixService.IsAllowedFetch(new Uri("http://i.ytimg.com/vi/x.jpg")));
        Assert.False(VideoHighlightRemixService.IsAllowedFetch(new Uri("https://169.254.169.254/latest/meta-data")));
        Assert.Equal("Hi there", VideoHighlightRemixService.ParseOEmbedTitle("{\"title\":\"Hi\\u0000 there\"}"u8.ToArray()));
        Assert.Null(VideoHighlightRemixService.ParseOEmbedTitle("[1,2]"u8.ToArray()));
        Assert.Null(VideoHighlightRemixService.ParseOEmbedTitle("{\"title\":5}"u8.ToArray()));
        Assert.Null(VideoHighlightRemixService.ParseOEmbedTitle("not json"u8.ToArray()));
    }

    // ── ▶️ yt-dlp 경로 vs 폴백 ──

    [Fact]
    public async Task YouTubeRemix_WithYtDlp_DownloadsWindowOnly_ExtractsKeyframes_AndDeletesTempVideo()
    {
        using var fx = new RemixFixture { Duration = 60 };
        var fetched = new List<Uri>();
        var plan = await fx.Service(ytdlp: true, fetch: (u, _, _) => { fetched.Add(u); return Task.FromResult<byte[]?>(u.Host == "www.youtube.com" ? "{\"title\":\"Seoul night timelapse\"}"u8.ToArray() : null); })
            .FromYouTubeAsync("https://youtu.be/" + VideoId + "?t=90", "neon upgrade");

        Assert.True(plan.Ok, plan.Message);
        Assert.Equal(HighlightRemixMode.YouTubeKeyframes, plan.Mode);
        Assert.All(plan.Cuts, c => Assert.True(File.Exists(c.ReferenceImagePath)));
        Assert.Contains("Seoul night timelapse", plan.Title, StringComparison.Ordinal);
        Assert.NotNull(fx.YtTempDir);
        Assert.False(Directory.Exists(fx.YtTempDir));   // 🧹 받은 영상 · .part 즉시 삭제

        var y = fx.Calls.Single(c => c.Exe == "yt-dlp.exe").Args;
        Assert.Equal("--ignore-config", y[0]);
        Assert.Equal("*90-150", y[Array.IndexOf(y, "--download-sections") + 1]);
        Assert.Equal("--", y[^2]);
        Assert.Equal("https://www.youtube.com/watch?v=" + VideoId, y[^1]);   // 원 입력 문자열은 전달하지 않음
        Assert.Contains("[height<=1080]", y[Array.IndexOf(y, "-f") + 1], StringComparison.Ordinal);
        Assert.All(fetched, u => Assert.True(VideoHighlightRemixService.IsAllowedFetch(u)));
    }

    [Fact]
    public async Task YouTubeRemix_YtDlpCancelled_DeletesTempAndBatch()
    {
        using var fx = new RemixFixture();
        using var cts = new CancellationTokenSource();
        fx.YtDlp = (_, _) => { cts.Cancel(); return false; };
        var plan = await fx.Service(ytdlp: true).FromYouTubeAsync("https://www.youtube.com/watch?v=" + VideoId, null, cts.Token);
        Assert.False(plan.Ok);
        Assert.False(Directory.Exists(fx.YtTempDir));
        Assert.True(!Directory.Exists(fx.Refs) || !Directory.EnumerateFileSystemEntries(fx.Refs).Any());
    }

    [Fact]
    public async Task YouTubeRemix_WithoutYtDlp_FallsBackToThumbnail_ThenTextOnly()
    {
        using var fx = new RemixFixture();
        var asked = new List<string>();
        RemixFetcher fetch = (u, _, _) =>
        {
            asked.Add(u.AbsolutePath);
            if (u.Host == "www.youtube.com") return Task.FromResult<byte[]?>("{\"title\":\"블루아워 서울 야경\"}"u8.ToArray());
            if (u.AbsolutePath.EndsWith("maxresdefault.jpg", StringComparison.Ordinal)) return Task.FromResult<byte[]?>(Jpeg(1000));   // 120×90 플레이스홀더 크기 → 거부
            return Task.FromResult<byte[]?>(Jpeg());
        };
        var plan = await fx.Service(ytdlp: false, fetch: fetch).FromYouTubeAsync("https://www.youtube.com/shorts/" + VideoId, null);
        Assert.True(plan.Ok, plan.Message);
        Assert.Equal(HighlightRemixMode.YouTubeThumbnail, plan.Mode);
        Assert.Contains(asked, p => p.EndsWith("hqdefault.jpg", StringComparison.Ordinal));
        Assert.Equal(3, plan.Cuts.Select(c => c.ReferenceImagePath).Distinct().Count());   // hq1~3 자동 프레임 — 컷별 서로 다른 앵커
        Assert.All(plan.Cuts, c => Assert.True(File.Exists(c.ReferenceImagePath)));
        Assert.Contains("블루아워 서울 야경", plan.Cuts[0].Prompt, StringComparison.Ordinal);
        Assert.Contains("썸네일", plan.ModeLabel, StringComparison.Ordinal);

        using var fx2 = new RemixFixture();
        var text = await fx2.Service(ytdlp: false).FromYouTubeAsync("https://youtu.be/" + VideoId, "warm film look");   // 네트워크 전부 실패
        Assert.True(text.Ok);
        Assert.Equal(HighlightRemixMode.TextOnly, text.Mode);
        Assert.Equal(3, text.Cuts.Length);
        Assert.All(text.Cuts, c => Assert.Null(c.ReferenceImagePath));
        Assert.Equal("YouTube " + VideoId, text.Title);
        Assert.True(!Directory.Exists(fx2.Refs) || !Directory.EnumerateFileSystemEntries(fx2.Refs).Any());

        Assert.False((await fx2.Service().FromYouTubeAsync("https://evil.com/watch?v=" + VideoId, null)).Ok);
    }

    // ── 🎬 덱 · 뷰모델 ──

    [Fact]
    public void RemixDeck_ClampsPrompts_WithinWanLimit_AfterContinuityApply()
    {
        var longDir = string.Join(" ", Enumerable.Repeat("ultra glowing neon light trails over a rainy metropolis", 12));
        var longTitle = string.Join(" ", Enumerable.Repeat("Epic drone flight over the city at night", 8));
        var plan = VideoHighlightRemixService.BuildDeck(HighlightRemixMode.LocalKeyframes, longTitle, longDir, new[] { "a.jpg", "b.jpg", "c.jpg" }, null, 0);
        Assert.All(plan.Cuts, c => Assert.True(c.Prompt.Length <= SeriesAutopilotPlanner.MaxCutPromptChars));

        using var vm = new StoryboardViewModel(new StoryboardSequencerService());
        Assert.True(vm.ApplyHighlightRemix(plan));
        Assert.All(vm.BuildRenderJobs(), j => Assert.True(j.Prompt.Length <= SeriesAutopilotPlanner.WanPromptLimit, j.Prompt.Length.ToString(System.Globalization.CultureInfo.InvariantCulture)));

        var empty = VideoHighlightRemixService.BuildDeck(HighlightRemixMode.TextOnly, null, null, Array.Empty<string?>(), null, 0);
        Assert.True(empty.Ok);
        Assert.All(empty.Cuts, c => Assert.False(string.IsNullOrWhiteSpace(c.Prompt)));
    }

    [Fact]
    public void ApplyHighlightRemix_SetsPerCutReferences_15Seconds_DisablesChain_AndUndoRestores()
    {
        using var vm = NewDeck(2);   // MasterSeed 11
        vm.ChainLastFrame = true;
        var before = vm.Cuts.ToArray();
        var plan = VideoHighlightRemixService.BuildDeck(HighlightRemixMode.LocalKeyframes, "harbor", "night upgrade", new[] { @"C:\r\k1.jpg", @"C:\r\k2.jpg", @"C:\r\k3.jpg" }, @"C:\r", 2);

        Assert.False(vm.ApplyHighlightRemix(HighlightRemixPlan.Fail("x")));
        Assert.Equal(before, vm.Cuts.ToArray());

        Assert.True(vm.ApplyHighlightRemix(plan));
        Assert.Equal(3, vm.Cuts.Count);
        Assert.Equal(15f, vm.TotalDurationSec);
        Assert.False(vm.ChainLastFrame);                                  // 컷별 키프레임이 시작 이미지 — 체이닝이 덮어쓰지 않게
        var jobs = vm.BuildRenderJobs();
        Assert.Equal(new[] { @"C:\r\k1.jpg", @"C:\r\k2.jpg", @"C:\r\k3.jpg" }, jobs.Select(j => j.ReferenceImagePath).ToArray());
        Assert.Equal(new long[] { 11, 12, 13 }, jobs.Select(j => j.Seed).ToArray());
        Assert.All(vm.Cuts, c => Assert.False(string.IsNullOrWhiteSpace(c.Caption)));
        Assert.Equal(@"C:\r\k2.jpg", vm.CutReferenceImage(vm.Cuts[1]));

        Assert.True(vm.UndoSeriesAutopilot());
        Assert.Equal(before, vm.Cuts.ToArray());
        Assert.True(vm.ChainLastFrame);
        Assert.All(vm.BuildRenderJobs(), j => Assert.Null(j.ReferenceImagePath));   // 이전 덱에는 키프레임 참조 없음

        // 시리즈 자동 구성은 리믹스 키프레임을 물려받지 않음
        Assert.True(vm.ApplyHighlightRemix(plan));
        Assert.True(vm.ApplySeriesAutopilot(null, "girl in red coat", "rainy day", 3).Ok);
        Assert.All(vm.BuildRenderJobs(), j => Assert.Null(j.ReferenceImagePath));
        Assert.True(vm.UndoSeriesAutopilot());
        Assert.Equal(@"C:\r\k1.jpg", vm.BuildRenderJobs()[0].ReferenceImagePath);   // 되돌리면 리믹스 참조 복원
    }

    [Fact]
    public void RemixBatches_SweptAfterRetention_AndProtectedFromCachePruneUntilOld()
    {
        using var fx = new RemixFixture();
        var now = new DateTime(2026, 12, 2, 0, 0, 0, DateTimeKind.Utc);
        var fresh = Directory.CreateDirectory(Path.Combine(fx.Refs, "fresh")).FullName;
        var stale = Directory.CreateDirectory(Path.Combine(fx.Refs, "stale")).FullName;
        Directory.SetLastWriteTimeUtc(fresh, now.AddDays(-1));
        Directory.SetLastWriteTimeUtc(stale, now.AddDays(-8));
        Assert.Equal(1, fx.Service(now: () => now).SweepStaleBatches());
        Assert.True(Directory.Exists(fresh));
        Assert.False(Directory.Exists(stale));

        var key = Path.Combine(fresh, "key_1.jpg");
        File.WriteAllBytes(key, new byte[64]);
        Assert.False(RenderCacheCleaner.IsPrunable(new FileInfo(key)));            // 활성 리믹스 참조 보호
        File.SetLastWriteTimeUtc(key, DateTime.UtcNow - VideoHighlightRemixService.RefsRetention - TimeSpan.FromHours(1));
        Assert.True(RenderCacheCleaner.IsPrunable(new FileInfo(key)));             // 보존 기간 경과 → LRU 허용
        Assert.False(RenderCacheCleaner.HasFolderSegment(Path.Combine(fx.Root, "remix_refs_old", "a.jpg"), VideoHighlightRemixService.RefsFolderName));
        Assert.True(RenderCacheCleaner.IsVaultReference(Path.Combine(fx.Root, "_vault_refs", "a.png")));   // 기존 볼트 보호 유지
    }
}
