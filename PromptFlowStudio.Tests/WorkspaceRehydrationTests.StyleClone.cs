using System;
using System.IO;
using System.Linq;
using PromptFlowStudio.Services.Gallery;
using PromptFlowStudio.Services.Render;
using PromptFlowStudio.Services.Wan;
using PromptFlowStudio.ViewModels;
using Xunit;

namespace PromptFlowStudio.Tests;

/// <summary>🧬 이 스타일로 새로 만들기 · 🎬 퀵스타트 칩 · 🕘 최근 성공 프롬프트 · 핸드오프 만료/상호 배제 회귀.</summary>
public partial class WorkspaceRehydrationTests
{
    private const string RefinedMeta = "{\"title\":\"neon_01\",\"prompt\":\"rainy alley, neon night city, wet reflective street, slow parallax drift\",\"seed\":5150,"
        + "\"resolution\":\"720x1280\",\"durationMode\":\"Sec10_Dual\",\"aspectRatio\":\"9:16\",\"rawPrompt\":\"rainy alley\",\"modelFamily\":\"Wan26\"}";

    [Fact]
    [Trait("Category", "FastUnit")]
    public void StyleClone_FromSidecar_ExtractsPromptAspectFamilyCue_AndSeedPolicy()
    {
        var random = WorkspaceRehydration.BuildStyleClone(@"C:\out\neon_01.mp4", RefinedMeta, null, keepSeed: false, nowMs: 10);
        Assert.NotNull(random);
        Assert.True(random!.HasMetadata);
        Assert.Equal("rainy alley, neon night city, wet reflective street, slow parallax drift", random.Prompt);
        Assert.Equal("rainy alley", random.Subject);
        Assert.Equal("neon night city, wet reflective street, slow parallax drift", random.StyleTail);
        Assert.Equal("9:16", random.AspectRatio);
        Assert.Equal(WorkspaceRehydration.SizePortrait, random.WorkspaceSize);
        Assert.Equal(VideoDurationMode.Sec10_Dual, random.DurationMode);
        Assert.Equal("Wan26", random.ModelFamily);
        Assert.False(string.IsNullOrEmpty(random.LearnedStyleCue));   // 원문 대비 보정본에서 추가된 스타일 절
        Assert.Equal(0, random.Seed);                                 // 기본 = 랜덤 시드

        var kept = WorkspaceRehydration.BuildStyleClone(@"C:\out\neon_01.mp4", RefinedMeta, null, keepSeed: true, nowMs: 10);
        Assert.Equal(5150, kept!.Seed);

        // metadata 하위 키(구 큐 경로) 폴백 — prompt.raw · wan.family
        var nested = WorkspaceRehydration.BuildStyleClone("q.mp4",
            "{\"prompt\":\"cat, soft light\",\"metadata\":{\"prompt.raw\":\"cat\",\"wan.family\":\"wan2.1-t2v-turbo\"}}", null, false, 0);
        Assert.Equal(WanModelFamily.Wan21, WorkspaceRehydration.ParseModelFamily(nested!.ModelFamily));
    }

    [Fact]
    [Trait("Category", "FastUnit")]
    public void StyleClone_LegacyClip_WithoutOrCorruptMeta_FallsBackToGalleryItem_AndNeverWritesSidecar()
    {
        var item = new GalleryItem { ItemId = Guid.NewGuid(), Title = "legacy", FilePath = @"C:\out\legacy.mp4", Prompt = "old dog, golden hour, slow pan",
            Seed = 42, Resolution = "1920x1080", ModelFamily = "Wan21" };

        foreach (var json in new string?[] { null, "{broken", "[1,2]", "{\"prompt\":\"\"}" })
        {
            var p = WorkspaceRehydration.BuildStyleClone(item.FilePath, json, item, keepSeed: true, nowMs: 0);
            Assert.NotNull(p);
            Assert.Equal("old dog, golden hour, slow pan", p!.Prompt);
            Assert.Equal(42, p.Seed);
            Assert.Equal("Wan21", p.ModelFamily);
            if (!p.HasMetadata) Assert.Equal(WorkspaceRehydration.SizeLandscape, p.WorkspaceSize);   // 1920x1080 → 가로 셀렉터 값
        }
        // 프롬프트가 어디에도 없으면 복제 불가(null) · 예외 없음
        Assert.Null(WorkspaceRehydration.BuildStyleClone("x.mp4", null, null, false, 0));
        Assert.Null(WorkspaceRehydration.BuildStyleClone("x.mp4", "{broken", new GalleryItem { Prompt = "  " }, false, 0));

        // 디스크 경로: 메타 없는 클립 복제가 사이드카를 만들거나 원본을 건드리지 않는다
        var dir = Path.Combine(Path.GetTempPath(), "pfs_clone_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var media = Path.Combine(dir, "legacy.mp4");
            File.WriteAllBytes(media, new byte[] { 0, 0, 0, 0x18 });
            var p = WorkspaceRehydration.LoadStyleClone(media, item, false, 0);
            Assert.NotNull(p);
            Assert.False(File.Exists(GalleryMediaService.MetaPathFor(media)));

            var withMeta = Path.Combine(dir, "neon_01.mp4");
            File.WriteAllBytes(withMeta, new byte[] { 0, 0, 0, 0x18 });
            File.WriteAllText(GalleryMediaService.MetaPathFor(withMeta), RefinedMeta);
            var before = File.ReadAllText(GalleryMediaService.MetaPathFor(withMeta));
            Assert.NotNull(WorkspaceRehydration.LoadStyleClone(withMeta, null, true, 0));
            Assert.Equal(before, File.ReadAllText(GalleryMediaService.MetaPathFor(withMeta)));   // 원본 메타 불변
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    [Fact]
    [Trait("Category", "FastUnit")]
    public void StyleClone_Handoff_IsConsumedOnce_ExpiresAfterTtl_AndSupersedesRestore()
    {
        long now = 1_000;
        var svc = new GalleryMediaService { ClockMs = () => now };
        var vm = new GalleryViewModel(svc);
        var nav = 0;
        vm.RestoreRequested += () => nav++;
        var item = new GalleryItem { ItemId = Guid.NewGuid(), Title = "clip", FilePath = @"C:\nope\clip.mp4", Prompt = "fox, misty forest, crane up", Seed = 9, Resolution = "720x1280" };

        Assert.True(vm.CloneStyleToWorkspace(item, keepSeed: false));
        Assert.Equal(1, nav);
        var taken = svc.TakePendingStyleClone();
        Assert.NotNull(taken);
        Assert.Equal(0, taken!.Seed);
        Assert.Null(svc.TakePendingStyleClone());   // 1회 소비 — 재방문 시 사용자 편집 덮어쓰기 없음

        // 만료: 작업실로 이동하지 못한 번들은 TTL 경과 후 폐기
        vm.CloneStyleToWorkspace(item, true);
        now += (long)GalleryMediaService.PendingHandoffTtl.TotalMilliseconds + 1;
        Assert.Null(svc.TakePendingStyleClone());
        svc.QueueRestore(svc.PackageRestoreContext(item));
        now += (long)GalleryMediaService.PendingHandoffTtl.TotalMilliseconds + 1;
        Assert.Null(svc.TakePendingRestore());

        // 상호 배제: 마지막 의도만 남는다
        svc.QueueRestore(svc.PackageRestoreContext(item));
        vm.CloneStyleToWorkspace(item);
        Assert.False(svc.HasPendingRestore);
        Assert.True(svc.HasPendingStyleClone);
        vm.RestoreToWorkspace(item);
        Assert.False(svc.HasPendingStyleClone);
        Assert.NotNull(svc.TakePendingRestore());

        // 샘플 · 프롬프트 없음 → 큐잉 없음 · 이동 없음
        var navBefore = nav;
        Assert.False(vm.CloneStyleToWorkspace(new GalleryItem { IsSample = true, Prompt = "x" }));
        Assert.False(vm.CloneStyleFromPath(@"C:\nope\no-meta.mp4"));
        Assert.Equal(navBefore, nav);
        Assert.False(svc.HasPendingStyleClone);
    }

    [Fact]
    [Trait("Category", "FastUnit")]
    public void PackageRestoreContext_NormalizesNonSelectorResolution_ToWorkspaceSize()
    {
        var svc = new GalleryMediaService();
        Assert.Equal(WorkspaceRehydration.SizeLandscape, svc.PackageRestoreContext(new GalleryItem { Prompt = "a", Resolution = "1920x1080" }).WorkspaceSize);
        Assert.Equal(WorkspaceRehydration.SizePortrait, svc.PackageRestoreContext(new GalleryItem { Prompt = "a", Resolution = "1080x1920" }).WorkspaceSize);
        Assert.Equal(WorkspaceRehydration.SizeSquare, svc.PackageRestoreContext(new GalleryItem { Prompt = "a", Resolution = "1024x1024" }).WorkspaceSize);
        Assert.Equal(WorkspaceRehydration.SizeLandscape, svc.PackageRestoreContext(new GalleryItem { Prompt = "a", Resolution = "garbage" }).WorkspaceSize);
    }

    [Fact]
    [Trait("Category", "FastUnit")]
    public void StarterChip_Insertion_PreservesSubject_IsIdempotent_AndSwapsTail()
    {
        var neon = WorkspaceStarterKit.Chips.Single(c => c.Id == "neon-night");
        var product = WorkspaceStarterKit.Chips.Single(c => c.Id == "product-ad");
        Assert.Equal(4, WorkspaceStarterKit.Chips.Length);

        var fromEmpty = WorkspaceStarterKit.ApplyChip("  ", neon);
        Assert.Equal(neon.DefaultSubject + ", " + neon.StyleTail, fromEmpty);
        Assert.True(WorkspaceStarterKit.IsActive(fromEmpty, neon));

        var mine = WorkspaceStarterKit.ApplyChip("바닷가를 달리는 강아지, old tail", neon);
        Assert.Equal("바닷가를 달리는 강아지, " + neon.StyleTail, mine);
        Assert.Equal(mine, WorkspaceStarterKit.ApplyChip(mine, neon));   // 멱등
        var swapped = WorkspaceStarterKit.ApplyChip(mine, product);
        Assert.Equal("바닷가를 달리는 강아지, " + product.StyleTail, swapped);   // 누적 없이 꼬리 교체
        Assert.False(WorkspaceStarterKit.IsActive(swapped, neon));

        // 1줄 주제 교체 — 꼬리 유지 · 빈 주제는 원문 유지
        Assert.Equal("new cat, " + neon.StyleTail, WorkspaceRehydration.ComposeWithSubject(" new cat, ", neon.StyleTail));
        Assert.Equal("keep me", WorkspaceRehydration.ComposeWithSubject("  ", "tail", "keep me"));
        Assert.Equal(("only", ""), WorkspaceRehydration.SplitSubject("only"));
        Assert.Null(WorkspaceRehydration.ParseModelFamily("sdxl"));
        Assert.Equal(WanModelFamily.Wan26, WorkspaceRehydration.ParseModelFamily("wan2.6-i2v"));
    }

    [Fact]
    [Trait("Category", "FastUnit")]
    public void RecentSuccessfulPrompts_LearnedFirst_SkipsDegradedMockSample_Dedupes()
    {
        var dir = Path.Combine(Path.GetTempPath(), "pfs_recent_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            void Clip(string name, string json)
            {
                var p = Path.Combine(dir, name + ".mp4");
                File.WriteAllBytes(p, new byte[] { 0, 0, 0, 0x18 });
                File.WriteAllText(GalleryMediaService.MetaPathFor(p), json);
            }
            Clip("a_old_learned", "{\"title\":\"a\",\"prompt\":\"learned prompt\",\"createdAt\":\"2026-01-01T00:00:00Z\",\"plutoLearned\":true}");
            Clip("b_new", "{\"title\":\"b\",\"prompt\":\"fresh prompt\",\"createdAt\":\"2026-06-01T00:00:00Z\"}");
            Clip("c_dup", "{\"title\":\"c\",\"prompt\":\"FRESH PROMPT\",\"createdAt\":\"2026-05-01T00:00:00Z\"}");
            Clip("d_bad", "{\"title\":\"d\",\"prompt\":\"degraded prompt\",\"createdAt\":\"2026-07-01T00:00:00Z\",\"metadata\":{\"QcDegraded\":\"blur\"}}");
            Clip("e_mock", "{\"title\":\"e\",\"prompt\":\"mock prompt\",\"createdAt\":\"2026-07-02T00:00:00Z\",\"isMock\":true}");
            Clip("f_empty", "{\"title\":\"f\",\"prompt\":\"\",\"createdAt\":\"2026-07-03T00:00:00Z\"}");

            var items = new GalleryMediaService().ScanGalleryItems(dir);
            var recent = WorkspaceStarterKit.RecentSuccessfulPrompts(items);
            Assert.Equal(new[] { "learned prompt", "fresh prompt" }, recent.Select(r => r.Prompt).ToArray());
            Assert.True(recent[0].IsLearned);
            Assert.Single(WorkspaceStarterKit.RecentSuccessfulPrompts(items, 1));
            Assert.Empty(WorkspaceStarterKit.RecentSuccessfulPrompts(null));
            Assert.True(WorkspaceStarterKit.Shorten(new string('x', 100)).Length <= WorkspaceStarterKit.DisplayMax);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    [Fact]
    [Trait("Category", "FastUnit")]
    public void Workspace_Source_WiresCloneAbsorb_AndKeepsStarterRowInsideHistoryRow()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "Launcher.csproj"))) root = root.Parent;
        Assert.NotNull(root);
        var ws = File.ReadAllText(Path.Combine(root!.FullName, "PromptFlowStudio", "Blazor", "Pages", "Workspace.razor"));
        Assert.Contains("AbsorbStyleClone();", ws, StringComparison.Ordinal);
        // 컴팩트: 칩 행은 기존 되돌리기(.ws-hist) 줄 안 — 프롬프트 박스 위에 새 세로 블록을 추가하지 않는다
        var hist = ws.IndexOf("<div class=\"ws-hist\">", StringComparison.Ordinal);
        var starter = ws.IndexOf("data-ws-starter=\"1\"", StringComparison.Ordinal);
        var histBtn = ws.IndexOf("@onclick=\"ToggleHistory\"", StringComparison.Ordinal);
        Assert.True(hist >= 0 && hist < starter && starter < histBtn);
        Assert.Contains("TakePendingStyleClone()", ws, StringComparison.Ordinal);

        var gallery = File.ReadAllText(Path.Combine(root.FullName, "PromptFlowStudio", "Blazor", "Pages", "MediaGallery.razor"));
        Assert.True(gallery.Split("data-gallery-clone-style=\"1\"").Length - 1 >= 4);   // 카드 · 인스펙터 · 그리드 · 라이트박스
    }
}
