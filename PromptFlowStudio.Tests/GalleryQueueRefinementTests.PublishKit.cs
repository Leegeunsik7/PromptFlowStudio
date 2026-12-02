using PromptFlowStudio.Services.Gallery;
using PromptFlowStudio.Services.Render;
using PromptFlowStudio.ViewModels;

namespace PromptFlowStudio.Tests;

/// <summary>
/// 📣 출판 키트 — 베스트 프레임 썸네일(thumbnail 필터 → 중앙 프레임 폴백 · .part 원자 교체/정리) · 세로/가로 해시태그 · 렌더 지시어 제거 ·
/// 사이드카(썸네일 · 출판 키트 · 🔗 체인 프레임 · 자막) 스캔 숨김/동반 삭제/고아 정리 회귀 잠금.
/// </summary>
public partial class GalleryQueueRefinementTests
{
    private const string JargonPrompt = "golden retriever running on a sunny beach, cinematic, 4k, seed 1234, --ar 9:16, (masterpiece:1.2), https://x.example/ref";

    private FFmpegVideoStitchService ThumbStitcher(Func<IReadOnlyList<string>, int, bool> onRun, List<IReadOnlyList<string>> calls)
        => new(() => "ffmpeg.exe", (exe, args, ct) =>
        {
            calls.Add(args);
            return Task.FromResult(onRun(args, calls.Count));
        });

    // ── 🖼️ 베스트 프레임 썸네일 ──

    [Fact]
    public void ThumbnailArgs_UseThumbnailFilter_ExplicitJpegMuxer_ForPartOutput()
    {
        var a = FFmpegVideoStitchService.BuildBestThumbnailArgs(@"C:\v\clip.mp4", @"C:\v\clip.thumb.jpg.part");
        Assert.Contains(a, x => x.StartsWith("thumbnail=" + FFmpegVideoStitchService.ThumbnailAnalysisFrames.ToString(System.Globalization.CultureInfo.InvariantCulture) + ",", StringComparison.Ordinal));
        Assert.Equal("image2", a[Array.IndexOf(a, "-f") + 1]);          // .part 확장자 → 먹서 자동 추론 불가
        Assert.Equal("mjpeg", a[Array.IndexOf(a, "-c:v") + 1]);
        Assert.Equal("1", a[Array.IndexOf(a, "-frames:v") + 1]);
        Assert.Equal(@"C:\v\clip.thumb.jpg.part", a[^1]);
        Assert.DoesNotContain("-ss", a);                                   // 고정 초 시크 없음(짧은 클립 안전)

        var mid = FFmpegVideoStitchService.BuildMidFrameThumbnailArgs(@"C:\v\clip.mp4", @"C:\v\o.part", 2.4);
        Assert.Equal("1.2", mid[Array.IndexOf(mid, "-ss") + 1]);
        Assert.True(Array.IndexOf(mid, "-ss") < Array.IndexOf(mid, "-i"));   // 입력 시크
        Assert.DoesNotContain("-ss", FFmpegVideoStitchService.BuildMidFrameThumbnailArgs("a.mp4", "o.part", null));
        Assert.DoesNotContain("-ss", FFmpegVideoStitchService.BuildMidFrameThumbnailArgs("a.mp4", "o.part", 0.1));
        Assert.Null(FFmpegVideoStitchService.MidSeekSeconds(double.NaN));
        Assert.Null(FFmpegVideoStitchService.MidSeekSeconds(-3));
        Assert.Equal(0.75, FFmpegVideoStitchService.MidSeekSeconds(1.5));
        Assert.Equal(Path.Combine(@"C:\v", "clip" + FFmpegVideoStitchService.ThumbSuffix), FFmpegVideoStitchService.ThumbPathFor(@"C:\v\clip.mp4"));
    }

    [Fact]
    public async Task ExtractBestThumbnail_Success_WritesViaPart_AndAtomicallyReplaces()
    {
        var clip = WriteClip("t.mp4", Bytes(4096, 1));
        var calls = new List<IReadOnlyList<string>>();
        var svc = ThumbStitcher((args, n) => { File.WriteAllBytes(args[^1], Bytes(64, 9)); return true; }, calls);

        var thumb = await svc.ExtractBestThumbnailAsync(clip, 5);
        Assert.Equal(FFmpegVideoStitchService.ThumbPathFor(Path.GetFullPath(clip)), thumb);
        Assert.Single(calls);
        Assert.EndsWith(FFmpegVideoStitchService.ThumbSuffix + FFmpegVideoStitchService.PartSuffix, calls[0][^1]);
        Assert.True(File.Exists(thumb));
        Assert.False(File.Exists(thumb + FFmpegVideoStitchService.PartSuffix));
    }

    [Fact]
    public async Task ExtractBestThumbnail_EmptyFirstPass_FallsBackToMidFrame_ForShortClip()
    {
        var clip = WriteClip("short.mp4", Bytes(4096, 1));
        var calls = new List<IReadOnlyList<string>>();
        // 1차(thumbnail 필터)는 1~3초 클립에서 빈 출력 → 2차 중앙 프레임만 성공
        var svc = ThumbStitcher((args, n) => { File.WriteAllBytes(args[^1], n == 1 ? Array.Empty<byte>() : Bytes(32, 3)); return true; }, calls);

        var thumb = await svc.ExtractBestThumbnailAsync(clip, 2.0);
        Assert.NotNull(thumb);
        Assert.Equal(2, calls.Count);
        var second = calls[1].ToArray();
        Assert.Equal("1", second[Array.IndexOf(second, "-ss") + 1]);
        Assert.Equal(32, new FileInfo(thumb!).Length);
    }

    [Fact]
    public async Task ExtractBestThumbnail_AllFail_DeletesPart_AndKeepsPreviousThumb()
    {
        var clip = WriteClip("f.mp4", Bytes(4096, 1));
        var existing = FFmpegVideoStitchService.ThumbPathFor(Path.GetFullPath(clip));
        File.WriteAllBytes(existing, Bytes(10, 7));
        var calls = new List<IReadOnlyList<string>>();
        var svc = ThumbStitcher((args, n) => { File.WriteAllBytes(args[^1], Bytes(5, 1)); return false; }, calls);   // 부분 기록 후 실패

        Assert.Null(await svc.ExtractBestThumbnailAsync(clip, null));
        Assert.Equal(2, calls.Count);
        Assert.False(File.Exists(existing + FFmpegVideoStitchService.PartSuffix));
        Assert.Equal(10, new FileInfo(existing).Length);   // 이전 썸네일 보존

        var none = new FFmpegVideoStitchService(() => null, (_, _, _) => throw new InvalidOperationException("must not run"));
        Assert.Null(await none.ExtractBestThumbnailAsync(clip));                       // ffmpeg 부재
        Assert.Null(await svc.ExtractBestThumbnailAsync(Path.Combine(_dir, "missing.mp4")));
    }

    [Fact]
    public async Task ExtractBestThumbnail_Cancelled_RemovesPartialPart()
    {
        var clip = WriteClip("c.mp4", Bytes(4096, 1));
        using var cts = new CancellationTokenSource();
        var calls = new List<IReadOnlyList<string>>();
        var svc = ThumbStitcher((args, n) => { File.WriteAllBytes(args[^1], Bytes(20, 1)); cts.Cancel(); return true; }, calls);

        Assert.Null(await svc.ExtractBestThumbnailAsync(clip, 5, cts.Token));
        var thumb = FFmpegVideoStitchService.ThumbPathFor(Path.GetFullPath(clip));
        Assert.False(File.Exists(thumb + FFmpegVideoStitchService.PartSuffix));
        Assert.False(File.Exists(thumb));
        Assert.Single(calls);   // 취소 후 폴백 시도 없음
    }

    // ── 📣 소셜 문구 ──

    [Fact]
    public void PublishKit_Vertical_HasShortsReels_Landscape_DoesNot_AndTagCountBounded()
    {
        var v = SocialPublishKitBuilder.Build(Prompt, null, null, AspectCategory.Vertical9x16);
        Assert.Contains("#Shorts", v.Hashtags);
        Assert.Contains("#Reels", v.Hashtags);
        Assert.InRange(v.Hashtags.Count, SocialPublishKitBuilder.MinHashtags, SocialPublishKitBuilder.MaxHashtags);
        Assert.Contains("#golden", v.Hashtags);
        Assert.Contains("Shorts", v.Description);

        var h = SocialPublishKitBuilder.Build(Prompt, null, null, AspectCategory.Landscape16x9);
        Assert.DoesNotContain("#Shorts", h.Hashtags);
        Assert.DoesNotContain("#Reels", h.Hashtags);
        Assert.Contains("#YouTube", h.Hashtags);
        Assert.InRange(h.Hashtags.Count, SocialPublishKitBuilder.MinHashtags, SocialPublishKitBuilder.MaxHashtags);
        Assert.Equal(h.Hashtags.Count, h.Hashtags.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.All(h.Hashtags, t => Assert.StartsWith("#", t));

        var empty = SocialPublishKitBuilder.Build(null, null, null, AspectCategory.Square1x1);
        Assert.False(string.IsNullOrWhiteSpace(empty.TitleKo));
        Assert.False(string.IsNullOrWhiteSpace(empty.TitleEn));
        Assert.InRange(empty.Hashtags.Count, SocialPublishKitBuilder.MinHashtags, SocialPublishKitBuilder.MaxHashtags);
    }

    [Fact]
    public void PublishKit_StripsRenderJargon_FromPublicText()
    {
        var kit = SocialPublishKitBuilder.Build(JargonPrompt, "4k, cinematic lighting, warm film look", null, AspectCategory.Vertical9x16);
        var publicText = kit.TitleKo + "\n" + kit.TitleEn + "\n" + kit.Description + "\n" + kit.HashtagLine;
        foreach (var bad in new[] { "4k", "cinematic", "seed", "1234", "--ar", "9:16", "masterpiece", "1.2", "http", "example" })
            Assert.DoesNotContain(bad, publicText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("golden retriever", kit.TitleEn, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("warm film look", kit.Description, StringComparison.Ordinal);

        Assert.Equal("", SocialPublishKitBuilder.CleanPublicText("cinematic, 4k, seed:42, --ar 16:9"));
        Assert.Equal("dog on beach, red car", SocialPublishKitBuilder.CleanPublicText("dog on beach seed 5, red car"));   // 건너뛴 토큰의 절 경계 보존
        Assert.Equal("seedling garden", SocialPublishKitBuilder.CleanPublicText("seedling garden"));                    // 'seed' 접두 단어 보존
    }

    [Fact]
    public void PublishKit_KoreanPrompt_AndSrtHook_AreBilingualAndDeterministic()
    {
        const string srt = "1\n00:00:00,000 --> 00:00:02,000\n아기가 처음 걸었어요\n\n2\n00:00:02,000 --> 00:00:04,000\nFirst steps!\n";
        var kit = SocialPublishKitBuilder.Build("공원에서 걷는 아기, 시네마틱, 4k", null, srt, AspectCategory.Vertical9x16);
        Assert.StartsWith("아기가 처음 걸었어요", kit.TitleKo, StringComparison.Ordinal);
        Assert.False(SeriesAutopilotPlanner.ContainsHangul(kit.TitleEn));
        Assert.DoesNotContain("-->", kit.Description, StringComparison.Ordinal);
        Assert.DoesNotContain("00:00", kit.Description, StringComparison.Ordinal);
        Assert.Contains("First steps!", kit.Description, StringComparison.Ordinal);
        Assert.Equal("아기가 처음 걸었어요 First steps!", SocialPublishKitBuilder.SubtitleTextOf(srt));
        Assert.True(kit.TitleKo.Length <= SocialPublishKitBuilder.MaxTitleLength);

        var again = SocialPublishKitBuilder.Build("공원에서 걷는 아기, 시네마틱, 4k", null, srt, AspectCategory.Vertical9x16);
        Assert.Equal(kit.ToText(), again.ToText());
    }

    [Fact]
    public void PublishKit_ForItem_ToleratesMissingSidecars_AndUsesSrtWhenPresent()
    {
        var clip = WriteClip("kit.mp4", Bytes(4096, 2));   // .meta.json · .srt 없음
        var g = new GalleryMediaService();
        g.ScanGalleryItems(_dir);
        var item = g.Items.Single(i => i.Title == "kit");
        var bare = SocialPublishKitBuilder.ForItem(item);
        Assert.False(string.IsNullOrWhiteSpace(bare.TitleKo));
        Assert.Null(bare.ThumbnailPath);

        File.WriteAllText(PromptFlowStudio.Services.Export.SubtitleGeneratorService.SrtPathFor(clip), "1\n00:00:00,000 --> 00:00:01,000\nHello sunshine\n");
        File.WriteAllBytes(FFmpegVideoStitchService.ThumbPathFor(clip), Bytes(8, 1));
        var withSrt = SocialPublishKitBuilder.ForItem(item);
        Assert.StartsWith("Hello sunshine", withSrt.TitleEn, StringComparison.Ordinal);
        Assert.NotNull(withSrt.ThumbnailPath);

        var saved = SocialPublishKitBuilder.SaveText(clip, withSrt);
        Assert.Equal(GalleryMediaService.PublishPathFor(Path.GetFullPath(clip)), saved);
        Assert.Contains("#YouTube", File.ReadAllText(saved!), StringComparison.Ordinal);
        Assert.False(File.Exists(saved + ".tmp"));
    }

    [Fact]
    public async Task PublishKit_ViewModel_BuildsAndSaves_RejectsSamplesAndConcurrentClicks()
    {
        var clip = WriteClip("vmkit.mp4", Bytes(4096, 4), new { prompt = Prompt });
        var g = new GalleryMediaService();
        var vm = new GalleryViewModel(g);
        vm.Refresh(_dir);
        var item = g.Items.Single(i => i.Title == "vmkit");

        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var svc = new FFmpegVideoStitchService(() => "ffmpeg.exe", async (exe, args, ct) => { await gate.Task; File.WriteAllBytes(args[^1], Bytes(16, 1)); return true; });
        var first = vm.BuildPublishKitAsync(item, svc);
        Assert.True(vm.IsPublishKitBusy);
        Assert.Null(await vm.BuildPublishKitAsync(item, svc));   // 중복 클릭 — 같은 .part 경합 차단
        gate.SetResult(true);
        var kit = await first;
        Assert.NotNull(kit);
        Assert.False(vm.IsPublishKitBusy);
        Assert.Equal(item.ItemId, vm.PublishKitItemId);
        Assert.NotNull(kit!.ThumbnailPath);
        Assert.True(File.Exists(GalleryMediaService.PublishPathFor(clip)));

        Assert.Null(await vm.BuildPublishKitAsync(new GalleryItem { FilePath = "s.mp4", IsSample = true }, svc));
        Assert.Null(await vm.BuildPublishKitAsync(null, svc));

        var noFfmpeg = await vm.BuildPublishKitAsync(item, new FFmpegVideoStitchService(() => null, null));
        Assert.NotNull(noFfmpeg);   // 썸네일 실패는 비치명 — 텍스트 키트는 생성(기존 썸네일 재사용)
    }

    // ── 🧹 사이드카 ──

    [Fact]
    public void Scan_HidesThumbAndChainFrameSidecars_FromGalleryCards()
    {
        var clip = WriteClip("s1.mp4", Bytes(4096, 1), new { prompt = "x" });
        File.WriteAllBytes(FFmpegVideoStitchService.ThumbPathFor(clip), Bytes(64, 2));
        File.WriteAllBytes(MultiDurationPlanner.LastFramePathFor(clip), Bytes(64, 3));
        File.WriteAllText(GalleryMediaService.PublishPathFor(clip), "kit");
        WriteClip("photo.png", Bytes(64, 4));   // 실제 이미지는 계속 표시

        var g = new GalleryMediaService();
        g.ScanGalleryItems(_dir);
        Assert.Equal(new[] { "photo", "s1" }, g.Items.Select(i => i.Title).OrderBy(t => t, StringComparer.Ordinal).ToArray());
        Assert.Null(GalleryMediaService.SidecarBaseOf(clip));
        Assert.NotNull(GalleryMediaService.SidecarBaseOf(FFmpegVideoStitchService.ThumbPathFor(clip) + FFmpegVideoStitchService.PartSuffix));
    }

    [Fact]
    public void Delete_RemovesThumbPublishChainFrameAndSrtSidecars()
    {
        var clip = WriteClip("d1.mp4", Bytes(4096, 5), new { prompt = "x" });
        var sidecars = GalleryMediaService.SidecarPathsFor(clip);
        foreach (var s in sidecars) if (!File.Exists(s)) File.WriteAllBytes(s, new byte[4]);
        var g = new GalleryMediaService();
        var vm = new GalleryViewModel(g);
        vm.Refresh(_dir);

        Assert.True(vm.Delete(g.Items.Single(i => i.Title == "d1")));
        Assert.False(File.Exists(clip));
        Assert.All(sidecars, s => Assert.False(File.Exists(s), s));
        Assert.Contains(sidecars, s => s.EndsWith(".srt", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(sidecars, s => s.EndsWith(FFmpegVideoStitchService.ThumbSuffix, StringComparison.OrdinalIgnoreCase));
        Assert.Contains(sidecars, s => s.EndsWith(GalleryMediaService.PublishSuffix, StringComparison.OrdinalIgnoreCase));
        Assert.Contains(sidecars, s => s.EndsWith(MultiDurationPlanner.LastFrameSuffix, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Cleanup_TreatsNewSidecarsAsOrphans_NeverAsDuplicateMedia()
    {
        var a = WriteClip("ca.mp4", Bytes(4096, 1));
        var b = WriteClip("cb.mp4", Bytes(4096, 2));
        // 같은 내용의 체인 프레임 2장(서로 다른 클립 소유) — 예전엔 중복 이미지로 삭제 후보가 됐다
        File.WriteAllBytes(MultiDurationPlanner.LastFramePathFor(a), Bytes(2048, 7));
        File.WriteAllBytes(MultiDurationPlanner.LastFramePathFor(b), Bytes(2048, 7));
        var orphanThumb = Path.Combine(_dir, "gone" + FFmpegVideoStitchService.ThumbSuffix);
        File.WriteAllBytes(orphanThumb, Bytes(30, 1));
        var orphanKit = Path.Combine(_dir, "gone" + GalleryMediaService.PublishSuffix);
        File.WriteAllText(orphanKit, "kit");
        var orphanPart = Path.Combine(_dir, "gone3" + FFmpegVideoStitchService.ThumbSuffix + FFmpegVideoStitchService.PartSuffix);
        File.WriteAllBytes(orphanPart, Bytes(3, 1));

        var g = new GalleryMediaService();
        var vm = new GalleryViewModel(g);
        vm.Refresh(_dir);
        var plan = await vm.PlanCleanupAsync(_dir);
        Assert.NotNull(plan);
        Assert.DoesNotContain(plan!, c => c.Reason == GalleryCleanupReason.Duplicate);
        Assert.Equal(new[] { orphanThumb, orphanKit, orphanPart }.OrderBy(p => p, StringComparer.OrdinalIgnoreCase),
            plan.Where(c => c.Reason == GalleryCleanupReason.OrphanSidecar).Select(c => c.Path).OrderBy(p => p, StringComparer.OrdinalIgnoreCase));
        Assert.NotNull(await vm.ExecutePendingCleanupAsync());
        Assert.True(File.Exists(MultiDurationPlanner.LastFramePathFor(a)));
        Assert.True(File.Exists(MultiDurationPlanner.LastFramePathFor(b)));
        Assert.False(File.Exists(orphanThumb));
        Assert.False(File.Exists(orphanKit));
        Assert.False(File.Exists(orphanPart));
    }
}
