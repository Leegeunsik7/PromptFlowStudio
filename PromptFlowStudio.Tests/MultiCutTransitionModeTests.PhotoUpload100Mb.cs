using PromptFlowStudio.Services.Batch;
using PromptFlowStudio.Services.Render;

namespace PromptFlowStudio.Tests;

/// <summary>📷 100MB 참조 사진 · 640px JPEG 썸네일 축소 · Wan 상한 초과 렌더 사본 · 📝 컷별 광고 자막 덮어쓰기 · ⚙️ 고급 설정 요약 필.</summary>
public partial class MultiCutTransitionModeTests
{
    /// <summary>디코드 가능한 노이즈 BMP(압축 불가 → 실제 파일 크기 ≈ w×h×3).</summary>
    private static string WriteNoiseBmp(string path, int w, int h)
    {
        using var bmp = new System.Drawing.Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
        var rect = new System.Drawing.Rectangle(0, 0, w, h);
        var data = bmp.LockBits(rect, System.Drawing.Imaging.ImageLockMode.WriteOnly, bmp.PixelFormat);
        var buf = new byte[data.Stride * h];
        new Random(7).NextBytes(buf);
        System.Runtime.InteropServices.Marshal.Copy(buf, 0, data.Scan0, buf.Length);
        bmp.UnlockBits(data);
        bmp.Save(path, System.Drawing.Imaging.ImageFormat.Bmp);
        return path;
    }

    [Fact]
    public void Photo100Mb_LimitConstants()
    {
        Assert.Equal(104_857_600L, StoryboardQuickStart.MaxReferenceImageBytes);
        Assert.Equal(StoryboardQuickStart.MaxReferenceImageBytes, StoryboardQuickStart.MaxThumbBytes);
        Assert.Equal(1L * 1024 * 1024, StoryboardQuickStart.ThumbDownscaleThresholdBytes);
        Assert.Equal(640, StoryboardQuickStart.ThumbMaxWidth);
        Assert.True(StoryboardQuickStart.MaxReferenceImageBytes > 6L * 1024 * 1024);
    }

    [Fact]
    public void Photo100Mb_TenMegabyteImage_BecomesLightweight640pxJpegThumb()
    {
        var big = WriteNoiseBmp(Path.Combine(_dir, "drone_10mb.bmp"), 2000, 1800);
        var len = new FileInfo(big).Length;
        Assert.True(len > 10L * 1000 * 1000 && len > 6L * 1024 * 1024, "synthetic image must exceed the legacy 6MB cap");

        var uri = StoryboardQuickStart.TryGetImageDataUri(big);
        Assert.NotNull(uri);
        Assert.StartsWith("data:image/jpeg;base64,", uri, StringComparison.Ordinal);
        var bytes = Convert.FromBase64String(uri!["data:image/jpeg;base64,".Length..]);
        Assert.True(bytes.Length < 512 * 1024, "thumbnail must be lightweight: " + bytes.Length.ToString(System.Globalization.CultureInfo.InvariantCulture));
        using (var ms = new MemoryStream(bytes))
        using (var img = System.Drawing.Image.FromStream(ms))
        {
            Assert.Equal(640, img.Width);
            Assert.Equal(576, img.Height);   // 2000×1800 비율 유지
        }
        Assert.Equal(len, new FileInfo(big).Length);   // 원본 파일 불변
        Assert.Same(uri, StoryboardQuickStart.TryGetImageDataUri(big));   // 캐시 적중
    }

    [Fact]
    public void Photo100Mb_UndecodableLargeFile_NoHugeDataUri()
    {
        var junk = Path.Combine(_dir, "corrupt.png");
        using (var fs = new FileStream(junk, FileMode.Create)) fs.SetLength(7L * 1024 * 1024);   // 디코드 불가 + 레거시 6MB 초과
        Assert.Null(StoryboardQuickStart.TryGetImageDataUri(junk));
    }

    [Fact]
    public void Photo100Mb_RenderReference_KeepsOriginal_UnderCap_ScaledCopyOverCap()
    {
        var src = WriteNoiseBmp(Path.Combine(_dir, "hi_res.bmp"), 2000, 1800);
        Assert.Equal(src, StoryboardQuickStart.PrepareRenderReference(src));   // ≤ 32MB → 원본 경로 그대로

        const long cap = 3L * 1024 * 1024;   // 노이즈(압축 불가)도 폴백 사다리로 상한 이하
        var copy = StoryboardQuickStart.PrepareRenderReference(src, uploadCap: cap);
        Assert.NotEqual(src, copy);
        Assert.EndsWith("_render.jpg", copy, StringComparison.Ordinal);
        Assert.True(File.Exists(copy));
        Assert.True(File.Exists(src));   // 원본 보존
        Assert.True(new FileInfo(copy).Length <= cap);
        Assert.Equal("", StoryboardQuickStart.PrepareRenderReference(""));
    }

    [Fact]
    public void AdCaption_PerCutOverride_ElseAutomaticFallback()
    {
        using var vm = NewDeck(3);
        using var q = new RenderQueueService(TimeSpan.Zero, autoStart: false);
        Assert.Equal(3, vm.DispatchToRenderQueue(q));
        var jobs = q.Snapshot();
        for (var i = 0; i < jobs.Length; i++)
        {
            var f = Path.Combine(_dir, "ad" + i.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".mp4");
            File.WriteAllText(f, "v");
            jobs[i].ResultPath = f;
            jobs[i].Status = BatchJobStatus.Completed;
        }
        Assert.True(FFmpegVideoStitchService.TryCollectCompletedCuts(q.Snapshot(), vm.LastDispatchGroupId, out var cuts));

        vm.Cuts[0].Caption = "  혁신이 시작되는 곳, ANG Technology  ";
        vm.Cuts[1].Caption = "   ";   // 공백 → 자동 생성
        var r = vm.ApplyStitchCaptions(PromptFlowStudio.ViewModels.StoryboardViewModel.ApplyStitchOrder(cuts, vm.BuildStitchOrder()));

        Assert.Equal("혁신이 시작되는 곳, ANG Technology", r[0].Caption);
        Assert.Null(r[1].Caption);
        Assert.Null(r[2].Caption);
        Assert.Equal(MultiCutSubtitles.ResolveCaption("혁신이 시작되는 곳, ANG Technology", null, null),
                     MultiCutSubtitles.ResolveCaption(r[0].Caption, "대본 문장", "a cat on a sofa"));   // 사용자 자막이 대본/프롬프트보다 우선
        Assert.Equal(MultiCutSubtitles.ResolveCaption(null, r[1].Script, r[1].Prompt), MultiCutSubtitles.ResolveCaption(r[1].Caption, r[1].Script, r[1].Prompt));
        Assert.NotEqual("", MultiCutSubtitles.ResolveCaption(r[1].Caption, r[1].Script, "a cat on a sofa"));   // 자동: 프롬프트 요약
    }

    [Fact]
    public void AdvancedSummaryPill_Formatting()
    {
        Assert.Equal("16:9 가로 · 자막 ON · BGM 없음", StoryboardQuickStart.AdvancedSettingsSummary(false, true, null, null));
        Assert.Equal("9:16 세로 · 자막 OFF · BGM 없음", StoryboardQuickStart.AdvancedSettingsSummary(true, false, null, ""));
        var blue = BuiltInBgmLibraryService.Find("blue_hour_ambient");
        Assert.Equal("16:9 가로 · 자막 OFF · 🎵 블루아워 시네마틱 앰비언트", StoryboardQuickStart.AdvancedSettingsSummary(false, false, blue, @"C:\bgm\blue.wav"));
        Assert.Equal("16:9 가로 · 자막 ON · 🎵 my_song.mp3", StoryboardQuickStart.AdvancedSettingsSummary(false, true, null, @"C:\bgm\my_song.mp3"));
    }

    [Fact]
    public void Photo100Mb_Pages_WiredToNewCapsCaptionAndPill()
    {
        var sb = ReadStoryboardPage();
        Assert.Contains("StoryboardQuickStart.MaxReferenceImageBytes;", sb, StringComparison.Ordinal);
        Assert.Contains("참조 사진은 100MB 이하여야 합니다", sb, StringComparison.Ordinal);
        Assert.DoesNotContain("참조 사진은 6MB 이하여야 합니다", sb, StringComparison.Ordinal);
        Assert.Contains("StoryboardQuickStart.PrepareRenderReference(original)", sb, StringComparison.Ordinal);
        Assert.Contains("@bind=\"cut.Caption\"", sb, StringComparison.Ordinal);
        Assert.Contains("placeholder=\"광고 자막 (비워두면 자동 생성) · 예: 혁신이 시작되는 곳, ANG Technology\"", sb, StringComparison.Ordinal);
        Assert.Contains("data-adv-summary=\"1\"", sb, StringComparison.Ordinal);
        Assert.Contains("StoryboardQuickStart.AdvancedSettingsSummary(IsPortrait, Vm.AutoSubtitles", sb, StringComparison.Ordinal);

        var ws = File.ReadAllText(FindPage("Workspace.razor"));
        Assert.Contains("StoryboardQuickStart.MaxReferenceImageBytes;", ws, StringComparison.Ordinal);
        Assert.Contains("이미지가 너무 큽니다(최대 100MB)", ws, StringComparison.Ordinal);
    }

    private static string FindPage(string name)
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !File.Exists(Path.Combine(d.FullName, "Launcher.csproj"))) d = d.Parent;
        var root = d?.FullName ?? throw new InvalidOperationException("repo root not found");
        return Path.Combine(root, "PromptFlowStudio", "Blazor", "Pages", name);
    }
}
