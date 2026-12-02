using PromptFlowStudio.Services.Render;
using PromptFlowStudio.Services.Storyboard;
using PromptFlowStudio.ViewModels;

namespace PromptFlowStudio.Tests;

/// <summary>🎞️ 컷 ◀/▶ 재배치 경계 안전 · 컷별 3초/5초 길이 전파 · 전송 후 재배치 합본 순서 · 최종 합본 BGM 믹싱(페이드/루프 트림/무음 영상) · 임시 파일 정리.</summary>
public partial class MultiCutTransitionModeTests
{
    private static StoryboardViewModel NewDeck(int n)
    {
        var vm = new StoryboardViewModel(new StoryboardSequencerService()) { MasterSeed = 11L };
        for (var i = 0; i < n; i++) vm.AddCut("shot " + (i + 1).ToString(System.Globalization.CultureInfo.InvariantCulture));
        return vm;
    }

    [Fact]
    public void CutSwap_Boundaries_AreSafe_AndRenumber()
    {
        using var vm = NewDeck(3);
        var a = vm.Cuts[0]; var c = vm.Cuts[2];
        Assert.False(vm.MoveEarlier(a));                       // 첫 컷 ◀ 무동작
        Assert.False(vm.MoveLater(c));                         // 마지막 컷 ▶ 무동작
        Assert.False(vm.MoveEarlier(null));
        Assert.False(vm.MoveLater(new StoryboardCut { RawPrompt = "stranger" }));   // 덱 밖 컷
        Assert.False(vm.MoveUp(-1)); Assert.False(vm.MoveDown(3));

        // 연타 — 참조 기반이라 매번 실제 위치에서 이동, 맨 앞 도달 후 거부
        Assert.True(vm.MoveEarlier(c));
        Assert.True(vm.MoveEarlier(c));
        Assert.False(vm.MoveEarlier(c));
        Assert.Same(c, vm.Cuts[0]);
        Assert.Equal(1, c.CutIndex);
        Assert.Equal(new[] { 1, 2, 3 }, vm.Cuts.Select(x => x.CutIndex).ToArray());
        Assert.Equal("shot 3", vm.Cuts[0].RawPrompt);
    }

    [Fact]
    public void PerCutDuration_PropagatesToRenderJobs_AndRejectsInvalid()
    {
        using var vm = NewDeck(3);
        Assert.True(vm.SetCutDuration(vm.Cuts[0], 3f));
        Assert.False(vm.SetCutDuration(vm.Cuts[1], 4f));        // 선택지 외
        Assert.False(vm.SetCutDuration(new StoryboardCut(), 3f)); // 덱 밖
        Assert.False(vm.SetCutDuration(null, 3f));
        Assert.True(vm.SetCutDuration(vm.Cuts[2], 3f));
        Assert.Equal(11f, vm.TotalDurationSec);

        var jobs = vm.BuildRenderJobs();
        Assert.Equal(new[] { 3f, 5f, 3f }, jobs.Select(j => j.DurationSec).ToArray());
        Assert.Equal(new[] { 0f, 3f, 8f }, jobs.Select(j => j.StartSec ?? -1f).ToArray());
    }

    [Fact]
    public void StitchOrder_FollowsReorderAfterDispatch_AndResetsOnStructureChange()
    {
        using var vm = NewDeck(3);
        Assert.Null(vm.BuildStitchOrder());                     // 전송 전
        using var q = new RenderQueueService(TimeSpan.Zero, autoStart: false);
        Assert.Equal(3, vm.DispatchToRenderQueue(q));
        Assert.Equal(new[] { 0, 1, 2 }, vm.BuildStitchOrder());

        Assert.True(vm.MoveLater(vm.Cuts[0]));                  // [b, a, c]
        var order = vm.BuildStitchOrder();
        Assert.Equal(new[] { 1, 0, 2 }, order);
        var cuts = new[] { new StitchCut("a.mp4", 5, null), new StitchCut("b.mp4", 3, null), new StitchCut("c.mp4", 5, null) };
        Assert.Equal(new[] { "b.mp4", "a.mp4", "c.mp4" }, StoryboardViewModel.ApplyStitchOrder(cuts, order).Select(x => x.VideoPath).ToArray());

        Assert.Same(cuts, StoryboardViewModel.ApplyStitchOrder(cuts, new[] { 0, 1 }));      // 길이 불일치
        Assert.Same(cuts, StoryboardViewModel.ApplyStitchOrder(cuts, new[] { 0, 1, 7 }));   // 범위 밖
        vm.AddCut("extra");
        Assert.Null(vm.BuildStitchOrder());                     // 구성 변경 → 렌더 순서 유지
    }

    [Fact]
    public void BgmMixArgs_SilentVideo_LoopsTrimsAndFades_WithoutAmix()
    {
        var a = FFmpegVideoStitchService.BuildBgmMixArgs("v.mp4", "m.mp3", 8, StitchBgm.DefaultVolumePct, videoHasAudio: false, "o.mp4");
        var loop = Array.IndexOf(a, "-stream_loop");
        Assert.True(loop > 0);
        Assert.Equal("-1", a[loop + 1]);
        Assert.Equal("m.mp3", a[loop + 3]);
        var g = a[Array.IndexOf(a, "-filter_complex") + 1];
        Assert.Contains("atrim=0:8,", g);
        Assert.Contains("volume=0.35", g);
        Assert.Contains("afade=t=in:st=0:d=1,", g);
        Assert.Contains("afade=t=out:st=6.5:d=1.5[aout]", g);
        Assert.DoesNotContain("[0:a]", g);
        Assert.DoesNotContain("amix", g);
        Assert.Equal("8", a[Array.IndexOf(a, "-t") + 1]);
        Assert.Contains("copy", a);
        Assert.Equal("o.mp4", a[^1]);
    }

    [Fact]
    public void BgmMixArgs_WithAudio_Amixes_ShortVideoShrinksFades_AndClampsVolume()
    {
        var g = FFmpegVideoStitchService.BuildBgmMixArgs("v.mp4", "m.wav", 10, 150, videoHasAudio: true, "o.mp4") is var a ? a[Array.IndexOf(a, "-filter_complex") + 1] : "";
        Assert.Contains("[0:a]", g);
        Assert.Contains("apad,atrim=0:10", g);
        Assert.Contains("[orig][bgm]amix=inputs=2:duration=first", g);
        Assert.Contains("volume=1,", g);                         // 150% → 100%

        var s = FFmpegVideoStitchService.BuildBgmMixArgs("v.mp4", "m.wav", 2, 1, videoHasAudio: false, "o.mp4");
        var sg = s[Array.IndexOf(s, "-filter_complex") + 1];
        Assert.Contains("volume=0.1,", sg);                      // 1% → 10%
        Assert.Contains("afade=t=in:st=0:d=0.8,", sg);           // 2초 × 40%
        Assert.Contains("afade=t=out:st=1.2:d=0.8", sg);
    }

    [Fact]
    public void StitchBgm_Validate_ChecksExtensionExistenceAndEmptiness()
    {
        var ok = Path.Combine(_dir, "song.M4A");
        File.WriteAllText(ok, "aac");
        var empty = Path.Combine(_dir, "empty.mp3");
        File.WriteAllBytes(empty, Array.Empty<byte>());
        var ogg = Path.Combine(_dir, "x.ogg");
        File.WriteAllText(ogg, "ogg");

        Assert.Null(StitchBgm.Validate(ok));
        Assert.NotNull(StitchBgm.Validate(empty));
        Assert.NotNull(StitchBgm.Validate(ogg));
        Assert.NotNull(StitchBgm.Validate(Path.Combine(_dir, "missing.wav")));
        Assert.NotNull(StitchBgm.Validate("  "));

        using var vm = NewDeck(1);
        Assert.Equal(StitchBgm.DefaultVolumePct, vm.StitchBgmVolumePct);
        Assert.NotNull(vm.SetStitchBgm(ogg));
        Assert.Null(vm.StitchBgmPath);
        Assert.Null(vm.BuildStitchBgm());
        Assert.Null(vm.SetStitchBgm(ok));
        vm.StitchBgmVolumePct = 3;
        Assert.Equal(StitchBgm.MinVolumePct, vm.StitchBgmVolumePct);
        Assert.Equal(new StitchBgm(ok, 10), vm.BuildStitchBgm());
        vm.ClearStitchBgm();
        Assert.Null(vm.BuildStitchBgm());
    }

    private (string[] Parts, StitchCut[] Cuts) TwoSilentCuts()
    {
        var a = Path.Combine(_dir, "c1.mp4"); var b = Path.Combine(_dir, "c2.mp4");
        File.WriteAllText(a, "v1"); File.WriteAllText(b, "v2");
        return (new[] { a, b }, new[] { new StitchCut(a, 3, null), new StitchCut(b, 5, null) });
    }

    private static readonly FfmpegProber SilentProbe = (_, _, _) => Task.FromResult<StitchProbe?>(new StitchProbe(1280, 720, HasAudio: false, Fps: 30));

    [Fact]
    public async Task StitchCuts_WithBgm_MixesOntoSilentStitch()
    {
        var (_, cuts) = TwoSilentCuts();
        var bgm = Path.Combine(_dir, "bgm.mp3");
        File.WriteAllText(bgm, "mp3");
        var calls = new List<string[]>();
        var svc = new FFmpegVideoStitchService(() => "ffmpeg", (_, a, _) => { calls.Add(a.ToArray()); File.WriteAllText(a[^1], "out"); return Task.FromResult(true); }, SilentProbe);
        var output = Path.Combine(_dir, "deck_full.mp4");

        var r = await svc.StitchCutsAsync(cuts, output, null, null, new StitchBgm(bgm, 50));

        Assert.True(r.Ok);
        Assert.True(r.BgmMixed);
        Assert.Contains("BGM 믹싱(50%)", r.Message);
        var mix = Assert.Single(calls, a => a.Contains("-stream_loop"));
        var g = mix[Array.IndexOf(mix, "-filter_complex") + 1];
        Assert.DoesNotContain("amix", g);                       // 무음 합본 → BGM 단독 트랙
        Assert.Contains("atrim=0:8,", g);                       // 3 + 5 초
        Assert.Contains("volume=0.5", g);
        Assert.False(File.Exists(output + FFmpegVideoStitchService.BgmTempSuffix));
        Assert.True(File.Exists(output));
    }

    [Fact]
    public async Task StitchCuts_InvalidOrFailingBgm_FallsBackToVideoOnly_AndCleansTemp()
    {
        var (_, cuts) = TwoSilentCuts();
        var bgm = Path.Combine(_dir, "bgm.wav");
        File.WriteAllText(bgm, "wav");
        var svc = new FFmpegVideoStitchService(() => "ffmpeg", (_, a, _) =>
        {
            File.WriteAllText(a[^1], "partial");
            return Task.FromResult(!a.Contains("-stream_loop"));   // BGM 단계만 실패(부분 파일 남김)
        }, SilentProbe);
        var output = Path.Combine(_dir, "fail_full.mp4");

        var r = await svc.StitchCutsAsync(cuts, output, null, null, new StitchBgm(bgm));
        Assert.True(r.Ok);
        Assert.False(r.BgmMixed);
        Assert.Contains("BGM 생략", r.Message);
        Assert.False(File.Exists(output + FFmpegVideoStitchService.BgmTempSuffix));
        Assert.Equal("partial", File.ReadAllText(output));       // 합본 원본 유지(BGM 산출물로 교체되지 않음)

        var r2 = await svc.StitchCutsAsync(cuts, Path.Combine(_dir, "missing_full.mp4"), null, null, new StitchBgm(Path.Combine(_dir, "nope.mp3")));
        Assert.True(r2.Ok);
        Assert.False(r2.BgmMixed);
        Assert.Contains("BGM 생략", r2.Message);
    }

    [Theory]
    [InlineData("ffmpeg version 4.2.7-0ubuntu0.1 Copyright (c) 2000-2022", 4, 2)]
    [InlineData("ffmpeg version n4.3.1 Copyright", 4, 3)]
    [InlineData("ffmpeg version 4.4 Copyright", 4, 4)]
    [InlineData("ffmpeg version 7.1-full_build-www.gyan.dev Copyright", 7, 1)]
    [InlineData("ffmpeg version 3.4.11 Copyright", 3, 4)]
    public void ParseFfmpegVersion_ReadsReleaseBuilds(string line, int major, int minor)
        => Assert.Equal(new Version(major, minor), FFmpegVideoStitchService.ParseFfmpegVersion(line));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("ffmpeg version N-109000-g1234abcd Copyright")]
    [InlineData("ffmpeg version 2023-03-05-git-912ac82a3c-full_build")]
    [InlineData("garbage")]
    public void ParseFfmpegVersion_UnknownFormats_AreNull_AndTreatedAsModern(string? line)
    {
        Assert.Null(FFmpegVideoStitchService.ParseFfmpegVersion(line));
        Assert.True(FFmpegVideoStitchService.SupportsAmixNormalize(FFmpegVideoStitchService.ParseFfmpegVersion(line)));
    }

    [Fact]
    public void SupportsAmixNormalize_GatesAt44()
    {
        Assert.False(FFmpegVideoStitchService.SupportsAmixNormalize(new Version(4, 3)));
        Assert.False(FFmpegVideoStitchService.SupportsAmixNormalize(new Version(3, 4)));
        Assert.True(FFmpegVideoStitchService.SupportsAmixNormalize(new Version(4, 4)));
        Assert.True(FFmpegVideoStitchService.SupportsAmixNormalize(new Version(6, 0)));
    }

    [Fact]
    public void BgmMixArgs_LegacyAmix_OmitsNormalize_AndCompensatesGain()
    {
        var a = FFmpegVideoStitchService.BuildBgmMixArgs("v.mp4", "m.wav", 10, 50, videoHasAudio: true, "o.mp4", legacyAmix: true);
        var g = a[Array.IndexOf(a, "-filter_complex") + 1];
        Assert.DoesNotContain("normalize", g);
        Assert.Contains("amix=inputs=2:duration=first:dropout_transition=0,volume=2[aout]", g);
        var m = FFmpegVideoStitchService.BuildBgmMixArgs("v.mp4", "m.wav", 10, 50, videoHasAudio: true, "o.mp4");
        Assert.Contains(":normalize=0[aout]", m[Array.IndexOf(m, "-filter_complex") + 1]);
    }

    [Fact]
    public async Task StitchCuts_BgmAmixRejectedByOldFfmpeg_RetriesWithLegacyArgs()
    {
        var (_, cuts) = TwoSilentCuts();
        var bgm = Path.Combine(_dir, "bgm_old.mp3");
        File.WriteAllText(bgm, "mp3");
        var mixCalls = new List<string>();
        FfmpegProber audioProbe = (_, _, _) => Task.FromResult<StitchProbe?>(new StitchProbe(1280, 720, HasAudio: true, Fps: 30));
        var svc = new FFmpegVideoStitchService(() => "ffmpeg", (_, a, _) =>
        {
            var isMix = a.Contains("-stream_loop");
            var g = isMix ? a[a.ToList().IndexOf("-filter_complex") + 1] : "";
            if (isMix) mixCalls.Add(g);
            if (g.Contains("normalize")) return Task.FromResult(false);   // FFmpeg < 4.4: 옵션 미지원
            File.WriteAllText(a[^1], isMix ? "mixed" : "stitched");
            return Task.FromResult(true);
        }, audioProbe);
        var output = Path.Combine(_dir, "old_full.mp4");

        var r = await svc.StitchCutsAsync(cuts, output, null, null, new StitchBgm(bgm, 50));

        Assert.True(r.Ok);
        Assert.True(r.BgmMixed);
        Assert.Equal(2, mixCalls.Count);
        Assert.Contains("normalize=0", mixCalls[0]);
        Assert.Contains(",volume=2[aout]", mixCalls[1]);
        Assert.Equal("mixed", File.ReadAllText(output));
        Assert.False(File.Exists(output + FFmpegVideoStitchService.BgmTempSuffix));
    }

    [Fact]
    public async Task StitchCuts_CancelDuringBgm_RemovesTemp_AndReportsCancelled()
    {
        var (_, cuts) = TwoSilentCuts();
        var bgm = Path.Combine(_dir, "bgm.mp3");
        File.WriteAllText(bgm, "mp3");
        using var cts = new CancellationTokenSource();
        var svc = new FFmpegVideoStitchService(() => "ffmpeg", (_, a, _) =>
        {
            File.WriteAllText(a[^1], "x");
            if (a.Contains("-stream_loop")) cts.Cancel();
            return Task.FromResult(true);
        }, SilentProbe);
        var output = Path.Combine(_dir, "cancel_full.mp4");

        var r = await svc.StitchCutsAsync(cuts, output, null, null, new StitchBgm(bgm), cts.Token);
        Assert.False(r.Ok);
        Assert.False(r.BgmMixed);
        Assert.False(File.Exists(output + FFmpegVideoStitchService.BgmTempSuffix));
    }
}
