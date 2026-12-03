using PromptFlowStudio.Services.Render;
using PromptFlowStudio.Services.Storyboard;
using PromptFlowStudio.ViewModels;

namespace PromptFlowStudio.Tests;

/// <summary>
/// 🎼 내장 로열티 프리 BGM 4종 — 44.1 kHz 스테레오 16-bit 20초 WAV 합성(FFmpeg · C# 폴백) · 캐시 · data URI 미리듣기 · 35% 결선 · UI/JS 결선.
/// </summary>
public partial class MultiCutTransitionModeTests
{
    private static readonly string[] BgmPresetIds = { "blue_hour_ambient", "future_tech_pulse", "calm_piano_pad", "bright_brand_opener" };

    private BuiltInBgmLibraryService NoFfmpegLib(string sub, Action? onRun = null) =>
        new(Path.Combine(_dir, sub), () => null, (e, a, c) => { onRun?.Invoke(); return Task.FromResult(true); });

    [Fact]
    public void BgmPresets_FourIds_LabelsAndShortNames()
    {
        Assert.Equal(BgmPresetIds, BuiltInBgmLibraryService.Presets.Select(p => p.Id).ToArray());
        Assert.All(BuiltInBgmLibraryService.Presets, p => Assert.Equal(p.Id + ".wav", p.FileName));
        Assert.Equal("블루아워 시네마틱 앰비언트", BuiltInBgmLibraryService.Find("blue_hour_ambient")!.ShortName);
        Assert.Equal("퓨처 테크 & R&D 펄스", BuiltInBgmLibraryService.Find("future_tech_pulse")!.ShortName);
        Assert.Equal("밝고 경쾌한 오프닝 코드", BuiltInBgmLibraryService.Find("bright_brand_opener")!.ShortName);
        Assert.Equal(StoryboardQuickStart.LocalBgmChoiceLabel, StoryboardQuickStart.BgmChoices[^1].Value);
        Assert.EndsWith(Path.Combine("PromptFlowStudio", "bgm_presets"), BuiltInBgmLibraryService.DefaultDir(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task BgmPresets_All4_SynthesizeValidStereoWav_AndCacheOnRepeat()
    {
        var runs = 0;
        var lib = NoFfmpegLib("bgm_all", () => runs++);
        foreach (var id in BgmPresetIds)
        {
            var p = await lib.EnsurePresetAsync(id);
            Assert.NotNull(p);
            Assert.True(BuiltInBgmLibraryService.TryReadWavFormat(p, out var ch, out var sr, out var bits, out var data));
            Assert.Equal((2, 44100, 16), (ch, sr, bits));
            Assert.Equal(BuiltInBgmLibraryService.ExpectedWavBytes - 44, data);
            Assert.Equal(BuiltInBgmLibraryService.ExpectedWavBytes, new FileInfo(p!).Length);
            var stamp = File.GetLastWriteTimeUtc(p!);
            Assert.Equal(p, await lib.EnsurePresetAsync(id));        // 캐시 적중 — 재합성 없음
            Assert.Equal(stamp, File.GetLastWriteTimeUtc(p!));
        }
        Assert.Equal(0, runs);                                         // ffmpeg 부재 → 실행 시도 없음
        Assert.Empty(Directory.GetFiles(lib.Directory, ".*"));         // 임시 파일 잔존 없음
        Assert.Null(await lib.EnsurePresetAsync("nope"));
        Assert.Null(await lib.EnsurePresetAsync(BuiltInBgmLibraryService.NoneId));
    }

    [Fact]
    public void BgmPresets_CSharpSynth_Deterministic_Audible_NoClip_WithFades_AndStereoShimmer()
    {
        foreach (var preset in BuiltInBgmLibraryService.Presets)
        {
            var a = BuiltInBgmLibraryService.SynthesizeWav(preset);
            Assert.Equal(a, BuiltInBgmLibraryService.SynthesizeWav(preset));
            var pcm = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, short>(a.AsSpan(44));
            int peak = 0, diffLR = 0;
            for (var i = 0; i < pcm.Length; i += 2)
            {
                peak = Math.Max(peak, Math.Max(Math.Abs((int)pcm[i]), Math.Abs((int)pcm[i + 1])));
                if (pcm[i] != pcm[i + 1]) diffLR++;
            }
            Assert.InRange(peak, 3000, 32766);                          // 들림 · 클리핑 없음
            Assert.True(diffLR > pcm.Length / 8, preset.Id + " 스테레오 쉬머 부재");
            Assert.Equal(0, pcm[0]);                                   // 페이드 인 시작 = 무음
            Assert.InRange(Math.Abs((int)pcm[^2]), 0, 2);              // 페이드 아웃 끝 ≈ 무음
        }
    }

    [Fact]
    public void BgmPresets_FfmpegArgs_StereoLavfi_LowpassAndSmoothFades()
    {
        foreach (var preset in BuiltInBgmLibraryService.Presets)
        {
            var a = BuiltInBgmLibraryService.BuildSynthArgs(preset, "o.wav");
            var src = a[Array.IndexOf(a, "-i") + 1];
            Assert.StartsWith("aevalsrc=exprs='", src, StringComparison.Ordinal);
            Assert.Contains("|", src, StringComparison.Ordinal);            // L|R 2채널
            Assert.EndsWith("':s=44100:d=20", src, StringComparison.Ordinal);
            Assert.DoesNotContain(",", src.Replace("mod(t,", "", StringComparison.Ordinal), StringComparison.Ordinal);
            Assert.Equal("2", a[Array.IndexOf(a, "-ac") + 1]);
            Assert.Equal("pcm_s16le", a[Array.IndexOf(a, "-c:a") + 1]);
            var af = a[Array.IndexOf(a, "-af") + 1];
            Assert.StartsWith("lowpass=f=", af, StringComparison.Ordinal);
            Assert.Contains("afade=t=in:st=0:d=1.5", af, StringComparison.Ordinal);
            Assert.Contains("afade=t=out:st=18.5:d=1.5", af, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task BgmPresets_FfmpegOutputUsedWhenValid_FallbackWhenInvalid()
    {
        var calls = 0;
        var good = new BuiltInBgmLibraryService(Path.Combine(_dir, "bgm_ff"), () => "ffmpeg.exe", (e, args, c) =>
        {
            calls++;
            var wav = BuiltInBgmLibraryService.SynthesizeWav(BuiltInBgmLibraryService.Presets[0]);
            wav[^1] = 0x11;                                           // ffmpeg 산출물 표식
            File.WriteAllBytes(args[^1], wav);
            return Task.FromResult(true);
        });
        var p = await good.EnsurePresetAsync("blue_hour_ambient");
        Assert.Equal(1, calls);
        Assert.Equal(0x11, File.ReadAllBytes(p!)[^1]);

        var bad = new BuiltInBgmLibraryService(Path.Combine(_dir, "bgm_bad"), () => "ffmpeg.exe", (e, args, c) =>
        {
            File.WriteAllBytes(args[^1], new byte[] { 0x52, 0x49, 0x46, 0x46, 1, 2, 3, 4 });   // 손상 WAV
            return Task.FromResult(true);
        });
        var q = await bad.EnsurePresetAsync("bright_brand_opener");
        Assert.True(BuiltInBgmLibraryService.IsValidPresetWav(q));
        Assert.Equal(BuiltInBgmLibraryService.SynthesizeWav(BuiltInBgmLibraryService.Find("bright_brand_opener")!), File.ReadAllBytes(q!));
    }

    [Fact]
    public async Task BgmPresets_DataUri_SucceedsForEveryPreset()
    {
        var lib = NoFfmpegLib("bgm_uri");
        foreach (var id in BgmPresetIds)
        {
            var uri = BuiltInBgmLibraryService.ToAudioDataUri(await lib.EnsurePresetAsync(id));
            Assert.NotNull(uri);
            Assert.StartsWith("data:audio/wav;base64,UklGR", uri, StringComparison.Ordinal);   // "RIFF"
            Assert.Equal(BuiltInBgmLibraryService.ExpectedWavBytes, Convert.FromBase64String(uri![22..]).Length);
        }
    }

    [Fact]
    public async Task BgmPresets_SelectingPreset_BindsActiveStoryboardBgm_At35Pct_WithStatusLabel()
    {
        var lib = NoFfmpegLib("bgm_bind");
        using var vm = new StoryboardViewModel(new StoryboardSequencerService());
        foreach (var id in BgmPresetIds)
        {
            vm.StitchBgmVolumePct = 90;
            var path = await lib.EnsurePresetAsync(id);
            Assert.Null(vm.ApplyBgmPreset(path));
            Assert.Equal(path, vm.StitchBgmPath);
            Assert.Equal(35, vm.StitchBgmVolumePct);
            Assert.Equal(path, vm.BuildStitchBgm()!.Path);
            Assert.Same(BuiltInBgmLibraryService.Find(id), lib.FindByPath(vm.StitchBgmPath));
        }
        Assert.Equal("적용됨: 블루아워 시네마틱 앰비언트 (35% 자동 믹싱)",
            StoryboardQuickStart.BgmAppliedLabel(BuiltInBgmLibraryService.Find("blue_hour_ambient"), lib.PathOf(BuiltInBgmLibraryService.Presets[0]), 35));
        Assert.Equal("적용됨: my.mp3 (50%)", StoryboardQuickStart.BgmAppliedLabel(null, @"C:\x\my.mp3", 50));
        Assert.Null(StoryboardQuickStart.BgmAppliedLabel(null, null, 35));
        Assert.Null(lib.FindByPath(@"C:\x\my.mp3"));
    }

    [Fact]
    public void BgmPresets_StoryboardPage_HiddenAudioJsInterop_StopsOnDisposeAndCollapse()
    {
        var sb = ReadStoryboardPage();
        Assert.Contains("<audio id=\"@BgmPreviewAudioId\" hidden", sb, StringComparison.Ordinal);
        Assert.Contains("@onended=\"OnBgmPreviewEnded\"", sb, StringComparison.Ordinal);
        Assert.Contains("JS.InvokeAsync<bool>(\"pfsBgmPreview.play\"", sb, StringComparison.Ordinal);
        Assert.Contains("JS.InvokeVoidAsync(\"pfsBgmPreview.stop\"", sb, StringComparison.Ordinal);
        Assert.Contains("_ = StopBgmPreviewAsync();", sb, StringComparison.Ordinal);                  // Dispose
        Assert.Contains("if (_showAdvancedPanels) await StopBgmPreviewAsync();", sb, StringComparison.Ordinal);
        Assert.Contains("BgmChoiceValue == PromptFlowStudio.Services.Render.BuiltInBgmLibraryService.NoneId", sb, StringComparison.Ordinal);
        Assert.Contains("StoryboardQuickStart.BgmAppliedLabel(", sb, StringComparison.Ordinal);
        Assert.DoesNotContain("_bgmPreviewUri", sb, StringComparison.Ordinal);

        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !File.Exists(Path.Combine(d.FullName, "Launcher.csproj"))) d = d.Parent;
        var js = File.ReadAllText(Path.Combine(d!.FullName, "PromptFlowStudio", "wwwroot", "promptflow.js"));
        Assert.Contains("window.pfsBgmPreview", js, StringComparison.Ordinal);
        Assert.Contains("await a.play()", js, StringComparison.Ordinal);
        Assert.Contains("a.removeAttribute('src')", js, StringComparison.Ordinal);
    }
}
