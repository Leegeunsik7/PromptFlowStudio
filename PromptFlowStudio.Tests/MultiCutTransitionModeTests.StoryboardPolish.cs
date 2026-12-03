using PromptFlowStudio.Services.Render;
using PromptFlowStudio.Services.Storyboard;
using PromptFlowStudio.ViewModels;

namespace PromptFlowStudio.Tests;

/// <summary>
/// 🖼️ 컷 참조 썸네일 data URI(깨진 이미지 아이콘 금지) · 🎼 내장 무료 BGM 프리셋 합성/캐시/결선 · ⏱️ 마스터 접미사(_15s / _full20s).
/// </summary>
public partial class MultiCutTransitionModeTests
{
    private static readonly byte[] TinyPng =
    {
        0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52,
        0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x01, 0x08, 0x06, 0x00, 0x00, 0x00, 0x1F, 0x15, 0xC4, 0x89,
    };

    [Fact]
    public void Polish_ThumbDataUri_NullForMissingOrUnsupported_ValidForExistingImage()
    {
        Assert.Null(StoryboardQuickStart.TryGetImageDataUri(null));
        Assert.Null(StoryboardQuickStart.TryGetImageDataUri("  "));
        Assert.Null(StoryboardQuickStart.TryGetImageDataUri(Path.Combine(_dir, "missing.png")));
        var txt = Path.Combine(_dir, "note.txt");
        File.WriteAllText(txt, "x");
        Assert.Null(StoryboardQuickStart.TryGetImageDataUri(txt));
        var empty = Path.Combine(_dir, "empty.png");
        File.WriteAllBytes(empty, Array.Empty<byte>());
        Assert.Null(StoryboardQuickStart.TryGetImageDataUri(empty));

        var png = Path.Combine(_dir, "cut ref 1.png");
        File.WriteAllBytes(png, TinyPng);
        var uri = StoryboardQuickStart.TryGetImageDataUri(png);
        Assert.NotNull(uri);
        Assert.StartsWith("data:image/png;base64,", uri, StringComparison.Ordinal);
        Assert.Equal(TinyPng, Convert.FromBase64String(uri!["data:image/png;base64,".Length..]));
        Assert.Same(uri, StoryboardQuickStart.TryGetImageDataUri(png));   // 캐시 적중(동일 인스턴스)

        File.WriteAllBytes(png, TinyPng.Concat(new byte[] { 0 }).ToArray());   // 길이 변화 → 캐시 무효
        File.SetLastWriteTimeUtc(png, DateTime.UtcNow.AddMinutes(1));
        Assert.NotEqual(uri, StoryboardQuickStart.TryGetImageDataUri(png));

        var jpg = Path.Combine(_dir, "k.JPEG");
        File.WriteAllBytes(jpg, new byte[] { 0xFF, 0xD8, 0xFF });
        Assert.StartsWith("data:image/jpeg;base64,", StoryboardQuickStart.TryGetImageDataUri(jpg), StringComparison.Ordinal);

        var big = Path.Combine(_dir, "big.png");
        using (var fs = new FileStream(big, FileMode.Create)) fs.SetLength(StoryboardQuickStart.MaxThumbBytes + 1);
        Assert.Null(StoryboardQuickStart.TryGetImageDataUri(big));
    }

    [Fact]
    public void Polish_StoryboardPage_NoRawPathImg_ShowsRefAddButton_AndBgmPresetPreview()
    {
        var sb = ReadStoryboardPage();
        Assert.Contains("StoryboardQuickStart.TryGetImageDataUri(path)", sb, StringComparison.Ordinal);
        Assert.DoesNotContain("try { return Media.ToPlaybackUrl(path); }", sb, StringComparison.Ordinal);
        Assert.Contains("onerror=\"this.style.display='none'\"", sb, StringComparison.Ordinal);
        Assert.Contains("🖼️ 사진 추가", sb, StringComparison.Ordinal);
        Assert.Contains("OnCutRefPicked(cut, e)", sb, StringComparison.Ordinal);
        Assert.DoesNotContain("else { <span>T2V</span> }", sb, StringComparison.Ordinal);

        Assert.Contains("data-bgm-preset=\"select\"", sb, StringComparison.Ordinal);
        Assert.Contains("StoryboardQuickStart.BgmChoices", sb, StringComparison.Ordinal);
        Assert.Contains("▶ 미리듣기", sb, StringComparison.Ordinal);
        Assert.Contains("⏹ 정지", sb, StringComparison.Ordinal);
        Assert.Contains("pfsBgmPreview.play", sb, StringComparison.Ordinal);
        Assert.Contains("Vm.ApplyBgmPreset(path)", sb, StringComparison.Ordinal);
        Assert.Contains("StoryboardStitchService.TotalSeconds(cuts)", sb, StringComparison.Ordinal);
        Assert.Contains("StoryboardStitchService.ExportSuffixOf(_masterPath)", sb, StringComparison.Ordinal);
    }

    [Fact]
    public void Polish_BgmChoices_NonePlus4PresetsPlusLocal()
    {
        var c = StoryboardQuickStart.BgmChoices;
        Assert.Equal(6, c.Count);
        Assert.Equal(BuiltInBgmLibraryService.NoneId, c[0].Key);
        Assert.Equal("없음 (무음)", c[0].Value);
        Assert.Equal(BuiltInBgmLibraryService.LocalFileId, c[5].Key);
        Assert.StartsWith("🌌 블루아워 시네마틱 앰비언트", c[1].Value, StringComparison.Ordinal);
        Assert.StartsWith("⚡ 퓨처 테크 & R&D 펄스", c[2].Value, StringComparison.Ordinal);
        Assert.StartsWith("🎹 차분한 감성 피아노 패드", c[3].Value, StringComparison.Ordinal);
        Assert.StartsWith("✨ 밝고 경쾌한 오프닝 코드", c[4].Value, StringComparison.Ordinal);
        Assert.Equal(4, BuiltInBgmLibraryService.Presets.Select(p => p.FileName).Distinct().Count());
        Assert.All(BuiltInBgmLibraryService.Presets, p => Assert.True(StitchBgm.IsSupportedExtension(p.FileName)));
    }

    [Fact]
    public void Polish_BgmSynthArgs_LavfiOfflineWav_WithFades()
    {
        var a = BuiltInBgmLibraryService.BuildSynthArgs(BuiltInBgmLibraryService.Presets[0], "o.wav");
        var i = Array.IndexOf(a, "-i");
        Assert.Equal("lavfi", a[i - 1]);
        Assert.StartsWith("aevalsrc=exprs='", a[i + 1], StringComparison.Ordinal);
        Assert.Contains("':s=44100:d=20", a[i + 1], StringComparison.Ordinal);
        var af = a[Array.IndexOf(a, "-af") + 1];
        Assert.Contains("lowpass=", af, StringComparison.Ordinal);
        Assert.Contains("afade=t=in", af, StringComparison.Ordinal);
        Assert.Contains("afade=t=out", af, StringComparison.Ordinal);
        Assert.Equal("pcm_s16le", a[Array.IndexOf(a, "-c:a") + 1]);
        Assert.Equal("o.wav", a[^1]);
        Assert.DoesNotContain(a, s => s.Contains("http", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Polish_BgmPreset_SynthesizesOnce_ThenCaches_AndBindsAt35Pct()
    {
        var dir = Path.Combine(_dir, "bgm_presets");
        var calls = 0;
        var lib = new BuiltInBgmLibraryService(dir, () => "ffmpeg.exe", (exe, args, ct) =>
        {
            calls++;
            File.WriteAllBytes(args[^1], new byte[] { 0x52, 0x49, 0x46, 0x46, 1, 2, 3, 4 });
            return Task.FromResult(true);
        });

        Assert.Null(await lib.EnsurePresetAsync("nope"));
        Assert.Null(await lib.EnsurePresetAsync(BuiltInBgmLibraryService.NoneId));
        var p1 = await lib.EnsurePresetAsync("calm_piano_pad");
        Assert.NotNull(p1);
        Assert.Equal(Path.Combine(dir, "calm_piano_pad.wav"), p1);
        Assert.True(File.Exists(p1));
        Assert.Equal(p1, await lib.EnsurePresetAsync("calm_piano_pad"));
        Assert.Equal(1, calls);                                   // 캐시 적중 — 재합성 없음
        Assert.Empty(Directory.GetFiles(dir, ".*"));               // 임시 파일 잔존 없음

        Assert.StartsWith("data:audio/wav;base64,", BuiltInBgmLibraryService.ToAudioDataUri(p1), StringComparison.Ordinal);
        Assert.Null(BuiltInBgmLibraryService.ToAudioDataUri(Path.Combine(dir, "missing.wav")));

        using var vm = new StoryboardViewModel(new StoryboardSequencerService());
        vm.StitchBgmVolumePct = 80;
        Assert.Null(vm.ApplyBgmPreset(p1));
        Assert.Equal(p1, vm.StitchBgmPath);
        Assert.Equal(StitchBgm.DefaultVolumePct, vm.StitchBgmVolumePct);
        Assert.Equal(35, vm.BuildStitchBgm()!.VolumePct);
        Assert.NotNull(vm.ApplyBgmPreset(null));                   // 합성 실패 → 사유 · 기존 선택 유지
        Assert.Equal(p1, vm.StitchBgmPath);
    }

    [Fact]
    public async Task Polish_BgmPreset_NoFfmpegOrFailedRun_FallsBackToCSharpPcm()
    {
        var none = new BuiltInBgmLibraryService(Path.Combine(_dir, "b1"), () => null, (e, a, c) => Task.FromResult(true));
        var p1 = await none.EnsurePresetAsync("blue_hour_ambient");
        Assert.True(BuiltInBgmLibraryService.IsValidPresetWav(p1));
        var fail = new BuiltInBgmLibraryService(Path.Combine(_dir, "b2"), () => "ffmpeg.exe", (e, a, c) => Task.FromResult(false));
        var p2 = await fail.EnsurePresetAsync("future_tech_pulse");
        Assert.True(BuiltInBgmLibraryService.IsValidPresetWav(p2));
        Assert.Equal(p2, fail.CachedPath("future_tech_pulse"));
    }

    [Fact]
    public void Polish_CutReferenceImage_SetAndClear()
    {
        using var vm = new StoryboardViewModel(new StoryboardSequencerService());
        var cut = new StoryboardCut();
        Assert.Null(vm.CutReferenceImage(cut));
        vm.SetCutReferenceImage(cut, @"C:\x\ref.png");
        Assert.Equal(@"C:\x\ref.png", vm.CutReferenceImage(cut));
        vm.SetCutReferenceImage(cut, null);
        Assert.Null(vm.CutReferenceImage(cut));
    }

    [Theory]
    [InlineData(15.0, "_15s.mp4")]
    [InlineData(14.8, "_15s.mp4")]
    [InlineData(20.0, "_full20s.mp4")]
    [InlineData(10.0, "_full20s.mp4")]
    public void Polish_MasterSuffix_ReflectsActualDuration(double total, string suffix)
    {
        Assert.Equal(suffix, StoryboardStitchService.DurationSuffix(total));
        var path = StoryboardStitchService.BuildOutputPath(_dir, new DateTime(2026, 12, 3, 9, 8, 7), total);
        Assert.Equal("storyboard_20261203_090807" + suffix, Path.GetFileName(path));
    }

    [Fact]
    public void Polish_MasterSuffix_TotalSecondsAndExportSuffix()
    {
        var cuts = new[] { new StoryboardStitchCut("a.mp4", null, 5), new StoryboardStitchCut("b.mp4", null, 5), new StoryboardStitchCut("c.mp4", null, 5) };
        Assert.Equal(15, StoryboardStitchService.TotalSeconds(cuts));
        Assert.Equal(0, StoryboardStitchService.TotalSeconds(null));
        Assert.Equal("_15s", StoryboardStitchService.ExportSuffixOf(@"d:\m\storyboard_20261203_090807_15s.mp4"));
        Assert.Equal("_full20s", StoryboardStitchService.ExportSuffixOf(@"d:\m\storyboard_20261203_090807_full20s.mp4"));
        Assert.Equal("_full20s", StoryboardStitchService.ExportSuffixOf(null));
    }
}
