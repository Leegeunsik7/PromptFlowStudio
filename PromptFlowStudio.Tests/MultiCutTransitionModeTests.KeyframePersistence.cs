using System.Text.Json;
using PromptFlowStudio.Services.Render;
using PromptFlowStudio.Services.Storyboard;
using PromptFlowStudio.ViewModels;

namespace PromptFlowStudio.Tests;

/// <summary>
/// 🎞️ 컷별 리믹스 키프레임 저장/재로드 보존 · 실종 파일 → 공유 앵커 폴백 · 가져온 JSON 경로 검증(트래버설 · UNC · 비이미지) ·
/// 삭제 컷 참조 정리 · 🩺 상태 스트립(잔여 유료 호출 · 디스크 · FFmpeg · yt-dlp) 순수 판정.
/// </summary>
public partial class MultiCutTransitionModeTests
{
    private sealed class KeyframeDir : IDisposable
    {
        public string Root { get; } = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "pfs_kf_test_" + Guid.NewGuid().ToString("N"))).FullName;
        public string Make(string name)
        {
            var p = Path.Combine(Root, name);
            File.WriteAllBytes(p, new byte[16]);
            return p;
        }
        public void Dispose() { try { Directory.Delete(Root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
    }

    [Fact]
    public void RemixKeyframes_PersistAcrossProjectReload_MissingFrameFallsBackToAnchor()
    {
        using var dir = new KeyframeDir();
        var k1 = dir.Make("key_1.jpg"); var k2 = dir.Make("key_2.jpg"); var k3 = dir.Make("key_3.jpg");
        var anchor = dir.Make("anchor.png");
        var project = new StoryboardProject { Title = "remix", AnchorImagePath = anchor };
        using var vm = new StoryboardViewModel(new StoryboardSequencerService());
        vm.AttachProject(project);
        var plan = VideoHighlightRemixService.BuildDeck(HighlightRemixMode.LocalKeyframes, "harbor", "night", new[] { k1, k2, k3 }, dir.Root, 3);
        Assert.True(vm.ApplyHighlightRemix(plan));
        Assert.Equal(new[] { k1, k2, k3 }, project.Scenes.Select(s => s.CutReferenceImagePath).ToArray());   // 덱 → 프로젝트 기록

        var json = JsonSerializer.Serialize(project);
        File.Delete(k2);                                                                                    // 보존 기간 경과 · 수동 삭제 등
        var loaded = JsonSerializer.Deserialize<StoryboardProject>(json)!;
        using var vm2 = new StoryboardViewModel(new StoryboardSequencerService());
        vm2.AttachProject(loaded);

        Assert.Equal(3, vm2.Cuts.Count);
        Assert.Equal(k1, vm2.CutReferenceImage(vm2.Cuts[0]));
        Assert.Null(vm2.CutReferenceImage(vm2.Cuts[1]));
        Assert.Equal(new[] { k1, anchor, k3 }, vm2.BuildRenderJobs().Select(j => j.ReferenceImagePath).ToArray());   // 실종 컷만 공유 앵커
        vm2.FlushToProject();
        Assert.Null(loaded.Scenes[1].CutReferenceImagePath);                                               // 다음 저장에 죽은 경로 미기록
        Assert.Equal(k3, loaded.Scenes[2].CutReferenceImagePath);
    }

    [Fact]
    public void ImportedProject_UnsafeCutReferencePaths_AreRejected()
    {
        using var dir = new KeyframeDir();
        var ok = dir.Make("ok.jpg");
        var exe = dir.Make("evil.exe");
        var project = new StoryboardProject();
        foreach (var p in new[] { ok, Path.Combine(dir.Root, "..", Path.GetFileName(dir.Root), "ok.jpg"), exe, "relative.jpg", @"\\attacker\share\a.jpg" })
            project.Scenes.Add(new StoryboardScene { Prompt = "cut", CutReferenceImagePath = p });
        using var vm = new StoryboardViewModel(new StoryboardSequencerService());
        vm.AttachProject(project);

        Assert.Equal(ok, vm.CutReferenceImage(vm.Cuts[0]));
        for (var i = 1; i < vm.Cuts.Count; i++) Assert.Null(vm.CutReferenceImage(vm.Cuts[i]));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("   ")]
    [InlineData("key.jpg")]
    [InlineData(@"C:\r\..\Windows\key.jpg")]
    [InlineData(@"C:\r\key.exe")]
    [InlineData(@"\\server\share\key.jpg")]
    [InlineData(@"\\?\C:\r\key.jpg")]
    [InlineData(@"\\.\C:\r\key.jpg")]
    [InlineData("C:\\r\\ke\0y.jpg")]
    public void ResolvePersistedCutReference_RejectsUnsafeOrMalformed(string? path)
        => Assert.Null(StoryboardSequencerService.ResolvePersistedCutReference(path, _ => true));

    [Fact]
    public void ResolvePersistedCutReference_AcceptsExistingLocalImage_Only()
    {
        Assert.Equal(@"C:\r\key_1.JPG", StoryboardSequencerService.ResolvePersistedCutReference(@"  C:\r\key_1.JPG ", _ => true));
        Assert.Null(StoryboardSequencerService.ResolvePersistedCutReference(@"C:\r\key_1.jpg", _ => false));
        Assert.Null(StoryboardSequencerService.ResolvePersistedCutReference(@"C:\r\key_1.jpg", _ => throw new IOException("locked")));
    }

    [Fact]
    public void RemovedCut_DropsItsKeyframeReference()
    {
        using var vm = NewDeck(1);
        var plan = VideoHighlightRemixService.BuildDeck(HighlightRemixMode.LocalKeyframes, "t", "d", new[] { @"C:\r\k1.jpg", @"C:\r\k2.jpg", @"C:\r\k3.jpg" }, @"C:\r", 0);
        Assert.True(vm.ApplyHighlightRemix(plan));
        var gone = vm.Cuts[1];
        Assert.True(vm.RemoveCut(gone));
        Assert.Null(vm.CutReferenceImage(gone));
        Assert.Equal(new[] { @"C:\r\k1.jpg", @"C:\r\k3.jpg" }, vm.BuildRenderJobs().Select(j => j.ReferenceImagePath).ToArray());
        Assert.True(vm.UndoSeriesAutopilot());   // 되돌리기 스냅숏은 정리 영향 없음
        Assert.Single(vm.Cuts);
    }

    [Fact]
    public void RemainingPaidLabel_FormatsCapUnlimitedAndEnforceOff()
    {
        Assert.Equal("오늘 잔여 88/100회", EngineFallbackRouter.FormatRemainingPaid(12, 100, true));
        Assert.Equal("오늘 잔여 0/100회", EngineFallbackRouter.FormatRemainingPaid(130, 100, true));
        Assert.Equal("오늘 5회 · 무제한", EngineFallbackRouter.FormatRemainingPaid(5, 0, true));
        Assert.Equal("오늘 5/100회 · 상한 강제 OFF", EngineFallbackRouter.FormatRemainingPaid(5, 100, false));

        using var dir = new KeyframeDir();
        var router = new EngineFallbackRouter(Path.Combine(dir.Root, EngineFallbackRouter.FileName));
        Assert.Equal("오늘 잔여 100/100회", router.RemainingPaidLabel);
        Assert.True(router.TryReservePaidCall("Wan", out _));
        Assert.True(router.TryReservePaidCall("ComfyLocal", out _));   // 로컬 엔진은 미차감
        Assert.Equal("오늘 잔여 99/100회", router.RemainingPaidLabel);
    }

    [Fact]
    public void SystemHealthProbe_ReportsDiskAndTools_AndIsolatesProbeFailures()
    {
        const long gb = 1024L * 1024 * 1024;
        var now = new DateTimeOffset(2026, 12, 2, 9, 0, 0, TimeSpan.Zero);
        var low = SystemHealthProbe.Probe(@"C:\out", () => @"C:\tools\ffmpeg.exe", () => null, _ => 4 * gb, now);
        Assert.Equal("C:", low.DriveName);
        Assert.True(low.LowDisk);
        Assert.True(low.FfmpegFound);
        Assert.False(low.YtDlpFound);
        Assert.Equal(now, low.CheckedAt);
        Assert.Equal("여유 4.0 GB", SystemHealthProbe.FormatFreeSpace(low.FreeBytes));

        var ok = SystemHealthProbe.Probe(@"D:\out", () => null, () => @"C:\yt-dlp.exe", _ => (long)(48.2 * gb), now);
        Assert.False(ok.LowDisk);
        Assert.Equal("여유 48.2 GB", SystemHealthProbe.FormatFreeSpace(ok.FreeBytes));
        Assert.Equal("미설치", SystemHealthProbe.FfmpegLabel(ok.FfmpegFound));
        Assert.Equal("감지됨", SystemHealthProbe.YtDlpLabel(ok.YtDlpFound));
        Assert.Equal("미설치 — 썸네일 폴백 활성", SystemHealthProbe.YtDlpLabel(false));

        var broken = SystemHealthProbe.Probe(@"C:\out", () => throw new InvalidOperationException("x"), () => throw new IOException("y"), _ => throw new IOException("not ready"), now);
        Assert.Null(broken.FreeBytes);
        Assert.False(broken.LowDisk);                                     // 측정 불가는 경고 아님
        Assert.False(broken.FfmpegFound);
        Assert.False(broken.YtDlpFound);
        Assert.Equal("여유 공간 확인 불가", SystemHealthProbe.FormatFreeSpace(broken.FreeBytes));
    }
}
