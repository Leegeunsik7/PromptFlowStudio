using PromptFlowStudio.Services.Render;

namespace PromptFlowStudio.Tests;

/// <summary>
/// ⬇️ yt-dlp 앱 관리 경로 탐색 · 1클릭 설치 검증 · 🎥 다이내믹 I2V 프롬프트(구도 고정 문구 제거) · 🖼️ 1080p 키프레임 · ✅ 완성 배너 지속.
/// </summary>
public partial class MultiCutTransitionModeTests
{
    private static byte[] FakeExe(int len = 1024 * 1024 + 16)
    {
        var b = new byte[len];
        b[0] = (byte)'M'; b[1] = (byte)'Z';
        return b;
    }

    [Fact]
    public void AiRemix_YtDlpManagedPath_IsToolsFolder_AndPreferredOverPath()
    {
        var root = Path.Combine(_dir, "lad");
        var managed = YtDlpProvisioner.ManagedPath(root);
        Assert.Equal(Path.Combine(root, "PromptFlowStudio", "Tools", "yt-dlp", "yt-dlp.exe"), managed);
        Assert.EndsWith(Path.Combine("Tools", "yt-dlp", "yt-dlp.exe"), YtDlpProvisioner.ManagedPath(), StringComparison.OrdinalIgnoreCase);

        Assert.Null(YtDlpProvisioner.Resolve(root, () => null));
        Assert.Equal(@"C:\bin\yt-dlp.exe", YtDlpProvisioner.Resolve(root, () => @"C:\bin\yt-dlp.exe"));   // PATH 폴백

        Directory.CreateDirectory(Path.GetDirectoryName(managed)!);
        File.WriteAllBytes(managed, new byte[] { 1, 2, 3 });                                               // 손상(크기 · 헤더) — 무시
        Assert.Null(YtDlpProvisioner.Resolve(root, () => null));
        File.WriteAllBytes(managed, FakeExe());
        Assert.Equal(managed, YtDlpProvisioner.Resolve(root, () => @"C:\bin\yt-dlp.exe"));               // 관리 경로 우선
    }

    [Fact]
    public void AiRemix_YtDlpDownload_OnlyHttpsGithubHosts_AndPeHeader()
    {
        Assert.Equal("https://github.com/yt-dlp/yt-dlp/releases/latest/download/yt-dlp.exe", YtDlpProvisioner.DownloadUrl);
        Assert.True(YtDlpProvisioner.IsAllowedDownload(new Uri(YtDlpProvisioner.DownloadUrl)));
        Assert.True(YtDlpProvisioner.IsAllowedDownload(new Uri("https://objects.githubusercontent.com/x/yt-dlp.exe")));
        Assert.False(YtDlpProvisioner.IsAllowedDownload(new Uri("http://github.com/yt-dlp.exe")));
        Assert.False(YtDlpProvisioner.IsAllowedDownload(new Uri("https://evil.example.com/yt-dlp.exe")));
        Assert.False(YtDlpProvisioner.IsAllowedDownload(new Uri("https://github.com:8443/yt-dlp.exe")));
        Assert.False(YtDlpProvisioner.IsAllowedDownload(null));
        Assert.True(YtDlpProvisioner.IsValidExecutable(FakeExe()));
        Assert.False(YtDlpProvisioner.IsValidExecutable(new byte[] { (byte)'M', (byte)'Z' }));        // 너무 작음
        var notPe = FakeExe(); notPe[0] = (byte)'<';
        Assert.False(YtDlpProvisioner.IsValidExecutable(notPe));                                      // HTML 오류 페이지 등
    }

    [Fact]
    public async Task AiRemix_EnsureYtDlp_InstallsValidatedExe_AndRejectsBadDownloads()
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = Path.Combine(_dir, "lad2");
        var calls = 0;
        var ok = await YtDlpProvisioner.EnsureAvailableAsync(root, (u, max, ct) =>
        {
            calls++;
            Assert.Equal(YtDlpProvisioner.DownloadUrl, u.ToString());
            return Task.FromResult<(Uri?, byte[]?)>((new Uri("https://objects.githubusercontent.com/a/yt-dlp.exe"), FakeExe()));
        }, () => null);
        Assert.True(ok.Ok, ok.Message);
        Assert.Equal(YtDlpProvisioner.ManagedPath(root), ok.Path);
        Assert.True(File.Exists(ok.Path));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(ok.Path)!, "*.tmp"));
        var again = await YtDlpProvisioner.EnsureAvailableAsync(root, (u, m, c) => throw new InvalidOperationException("no download"), () => null);
        Assert.True(again.Ok);                                                                          // 이미 설치 — 재다운로드 없음
        Assert.Equal(1, calls);

        var root3 = Path.Combine(_dir, "lad3");
        var html = await YtDlpProvisioner.EnsureAvailableAsync(root3, (u, m, c) => Task.FromResult<(Uri?, byte[]?)>((new Uri(YtDlpProvisioner.DownloadUrl), new byte[2 * 1024 * 1024])), () => null);
        Assert.False(html.Ok);
        Assert.False(File.Exists(YtDlpProvisioner.ManagedPath(root3)));
        var redirected = await YtDlpProvisioner.EnsureAvailableAsync(root3, (u, m, c) => Task.FromResult<(Uri?, byte[]?)>((new Uri("https://evil.example.com/yt-dlp.exe"), FakeExe())), () => null);
        Assert.False(redirected.Ok);
        Assert.False(File.Exists(YtDlpProvisioner.ManagedPath(root3)));
    }

    [Fact]
    public void AiRemix_Prompts_AreDynamic_WithoutStaticCompositionLock()
    {
        var plan = VideoHighlightRemixService.BuildDeck(HighlightRemixMode.YouTubeKeyframes, "ANG 신사옥", "blue hour", new[] { "k1.jpg", "k2.jpg", "k3.jpg" }, null, 0);
        Assert.Equal(3, plan.Cuts.Length);
        Assert.All(plan.Cuts, c =>
        {
            Assert.DoesNotContain("keep the composition", c.Prompt, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("preserve subject identity", c.Prompt, StringComparison.Ordinal);
            Assert.True(c.Prompt.Length <= SeriesAutopilotPlanner.MaxCutPromptChars);
        });
        Assert.Contains("sweeping wide aerial approach", plan.Cuts[0].Prompt, StringComparison.Ordinal);
        Assert.Contains("twilight light trails", plan.Cuts[0].Prompt, StringComparison.Ordinal);
        Assert.Contains("lateral architectural glide", plan.Cuts[1].Prompt, StringComparison.Ordinal);
        Assert.Contains("volumetric light reflections", plan.Cuts[1].Prompt, StringComparison.Ordinal);
        Assert.Contains("low-angle upward tilt", plan.Cuts[2].Prompt, StringComparison.Ordinal);
        Assert.Contains("golden bokeh", plan.Cuts[2].Prompt, StringComparison.Ordinal);

        // 최장 제목 · 방향에서도 정체성 보존 문구가 잘리지 않음(절단은 상한 내 · 사용자 방향 우선 보존 검증)
        var longDir = string.Join(" ", Enumerable.Repeat("glowing neon", 40));
        var longTitle = string.Join(" ", Enumerable.Repeat("Epic drone flight", 20));
        var big = VideoHighlightRemixService.BuildDeck(HighlightRemixMode.LocalKeyframes, longTitle, longDir, new[] { "a.jpg", "b.jpg", "c.jpg" }, null, 0);
        Assert.All(big.Cuts, c => Assert.EndsWith(VideoHighlightRemixService.DynamicIdentitySuffix, c.Prompt, StringComparison.Ordinal));
    }

    [Fact]
    public void AiRemix_KeyframeFrames_AreFullHd()
    {
        var a = VideoHighlightRemixService.BuildFrameArgs("v.mp4", 3, "k.jpg");
        Assert.Contains("scale='min(1920,iw)':-2", a);
        Assert.DoesNotContain("scale='min(1280,iw)':-2", a);
    }

    [Fact]
    public void AiRemix_FinishedBanner_PersistsUntilDismissed_AndReappearsForNewMaster()
    {
        var m1 = Path.Combine(_dir, "storyboard_1_15s.mp4");
        var m2 = Path.Combine(_dir, "storyboard_2_15s.mp4");
        File.WriteAllBytes(m1, new byte[] { 1 });
        File.WriteAllBytes(m2, new byte[] { 1 });

        StoryboardQuickStart.RememberFinished(m1);
        Assert.Equal(m1, StoryboardQuickStart.PendingFinished());   // 페이지 재진입(새 컴포넌트)에서도 동일 상태
        Assert.Equal(m1, StoryboardQuickStart.PendingFinished());
        StoryboardQuickStart.DismissFinished();
        Assert.Null(StoryboardQuickStart.PendingFinished());
        StoryboardQuickStart.RememberFinished(m1);                    // 같은 마스터 재기록 — 닫힘 유지
        Assert.Null(StoryboardQuickStart.PendingFinished());
        StoryboardQuickStart.RememberFinished(m2);                    // 새 완성본 — 다시 표시
        Assert.Equal(m2, StoryboardQuickStart.PendingFinished());
        Assert.Null(StoryboardQuickStart.PendingFinished(_ => false)); // 파일 삭제 — 숨김
        StoryboardQuickStart.DismissFinished();
    }

    [Fact]
    public void AiRemix_StoryboardPage_WiresYtDlpInstall_PhotoSwap_AndPersistentBanner()
    {
        var sb = ReadStoryboardPage();
        Assert.Contains("⬇️ yt-dlp 고화질 추출기 설치", sb, StringComparison.Ordinal);
        Assert.Contains("YtDlpProvisioner.EnsureAvailableAsync()", sb, StringComparison.Ordinal);
        Assert.Contains("data-cut-ref=\"swap\"", sb, StringComparison.Ordinal);
        Assert.Contains("🔄 사진 교체", sb, StringComparison.Ordinal);
        Assert.Contains("@if (BannerMaster is { } qsMaster)", sb, StringComparison.Ordinal);
        Assert.Contains("StoryboardQuickStart.RememberFinished(m)", sb, StringComparison.Ordinal);
        Assert.Contains("data-qs-done-dismiss=\"1\"", sb, StringComparison.Ordinal);
        Assert.Contains("🗂️ 미디어 갤러리", sb, StringComparison.Ordinal);
        Assert.Contains("✅ 15초 영상 완성!", sb, StringComparison.Ordinal);
    }
}
