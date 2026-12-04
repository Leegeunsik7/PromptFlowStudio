using PromptFlowStudio.Services.Batch;
using PromptFlowStudio.Services.Export;
using PromptFlowStudio.Services.Render;

namespace PromptFlowStudio.Tests;

/// <summary>📝 멀티 컷 자동 자막 — SRT 누적 타임코드 · 캡션 우선순위 · 지시어 제거 · 한글/라틴 줄바꿈 · FFmpeg 경로 이스케이프 · BGM+번인 순서 · 임시본/낡은 SRT 정리.</summary>
public partial class MultiCutTransitionModeTests
{
    private static readonly double Fallback = MultiDurationPlanner.ShotSeconds;

    [Fact]
    public void AutoSrt_MixedDurations_CumulativeTimestamps_AndCaptionPriority()
    {
        var cuts = new[]
        {
            new StitchCut("a.mp4", 3, "하나"),
            new StitchCut("b.mp4", 5, null, Caption: "  캡션 둘  "),
            new StitchCut("c.mp4", 0, null, Prompt: "establishing wide shot, a cat on a sofa, 4k"),   // 0초 → 기본 컷 길이(영상 구간과 정렬)
            new StitchCut("d.mp4", 3, null),                                                         // 문구 없음 — 시간만 소비
            new StitchCut("e.mp4", 5, "대본", Caption: "캡션 우선"),
        };
        var srt = SubtitleGeneratorService.BuildSrt(FFmpegVideoStitchService.BuildSubtitleCuts(cuts, auto: true));
        var t1 = 3.0; var t2 = t1 + 5; var t3 = t2 + Fallback; var t4 = t3 + 3; var t5 = t4 + 5;
        Assert.Contains("1\r\n00:00:00,000 --> 00:00:03,000\r\n하나\r\n", srt);
        Assert.Contains("2\r\n00:00:03,000 --> 00:00:08,000\r\n캡션 둘\r\n", srt);
        Assert.Contains("3\r\n" + SubtitleGeneratorService.FormatTimestamp(t2) + " --> " + SubtitleGeneratorService.FormatTimestamp(t3) + "\r\na cat on a sofa\r\n", srt);
        Assert.Contains("4\r\n" + SubtitleGeneratorService.FormatTimestamp(t4) + " --> " + SubtitleGeneratorService.FormatTimestamp(t5) + "\r\n캡션 우선\r\n", srt);
        Assert.DoesNotContain("5\r\n", srt);
        Assert.DoesNotContain("4k", srt);

        // 토글 OFF(기존 동작) — 대본만, 캡션·프롬프트 무시
        var legacy = SubtitleGeneratorService.BuildSrt(FFmpegVideoStitchService.BuildSubtitleCuts(cuts, auto: false));
        Assert.Contains("하나", legacy);
        Assert.Contains("대본", legacy);
        Assert.DoesNotContain("캡션", legacy);
        Assert.DoesNotContain("cat", legacy);
    }

    [Theory]
    [InlineData("establishing wide shot, a baby laughing in a sunny park, cinematic lighting, 4k, same subject as cut 1: A tabby cat", "a baby laughing in a sunny park")]
    [InlineData("아기가 공원에서 웃는 모습, 시네마틱 조명, 4k, 클로즈업", "아기가 공원에서 웃는 모습")]
    [InlineData("Japan street at night, pan", "Japan street at night")]
    [InlineData("(masterpiece:1.2), panda eating bamboo --ar 9:16", "panda eating bamboo")]
    [InlineData("close-up of a baby's face, soft light", "a baby's face")]
    [InlineData("a red fox, running through snow, at dawn", "a red fox, running through snow")]
    [InlineData("카메라를 든 소녀, slow dolly in", "카메라를 든 소녀")]
    [InlineData("4k, cinematic, 8k, photorealistic", "")]
    [InlineData("   ", "")]
    public void PromptSummary_StripsTechnicalJargon(string prompt, string expected)
        => Assert.Equal(expected, MultiCutSubtitles.CleanPromptForCaption(prompt));

    [Fact]
    public void Wrap_KoreanAndLatinWidths_AndSummaryEllipsis()
    {
        Assert.Equal(new string('가', 24) + "\n" + new string('가', 6), MultiCutSubtitles.Wrap(new string('가', 30)));
        Assert.Equal("오늘은 아기가 처음으로 공원에서 걸음마를\n연습하는 아주 특별한 날입니다", MultiCutSubtitles.Wrap("오늘은 아기가 처음으로 공원에서 걸음마를 연습하는 아주 특별한 날입니다"));
        var latin = MultiCutSubtitles.Wrap("the quick brown fox jumps over the lazy dog again and again today");
        Assert.Equal("the quick brown fox jumps over the lazy\ndog again and again today", latin);
        foreach (var line in latin.Split('\n')) Assert.True(line.Length <= 42);
        Assert.Equal("첫 줄\n둘째 줄", MultiCutSubtitles.Wrap("  첫   줄 \r\n\r\n 둘째 줄 "));   // 원문 줄 유지 · 빈 줄/중복 공백 제거

        var capped = MultiCutSubtitles.Wrap(new string('가', 60), maxLines: 2).Split('\n');
        Assert.Equal(2, capped.Length);
        Assert.Equal(new string('가', 23) + "…", capped[1]);

        // 프롬프트 요약만 2줄 제한, 사용자 캡션/대본은 잘리지 않음
        Assert.Equal(3, MultiCutSubtitles.ResolveCaption(new string('나', 60), null, null).Split('\n').Length);
        Assert.Equal(200, MultiCutSubtitles.ClampCaption(new string('x', 500))!.Length);
        Assert.Null(MultiCutSubtitles.ClampCaption(" \t"));
    }

    [Fact]
    public void FilterPathEscape_DriveColon_Backslash_Quote_AndGraphChars()
    {
        Assert.Equal(@"'C\:/Users/me/it\'\''s [v1], a.srt'", FFmpegVideoStitchService.EscapeFilterPath(@"C:\Users\me\it's [v1], a.srt"));
        Assert.Equal(@"'//server/share/x.srt'", FFmpegVideoStitchService.EscapeFilterPath(@"\\server\share\x.srt"));
        Assert.Equal("NanumGothic", FFmpegVideoStitchService.SubtitleFontFamilyFor(@"C:\Windows\Fonts\NanumGothicBold.ttf"));
        Assert.Equal("Malgun Gothic", FFmpegVideoStitchService.SubtitleFontFamilyFor(null));
        Assert.Equal("Malgun Gothic", FFmpegVideoStitchService.SubtitleFontFamilyFor(@"C:\Windows\Fonts\malgun.ttf"));

        var args = FFmpegVideoStitchService.BuildSubtitleBurnArgs(@"C:\out\deck_full.mp4", @"C:\out\deck_full.srt", @"C:\Windows\Fonts\malgun.ttf", @"C:\out\deck_full.mp4.sub.mp4");
        var vf = args[Array.IndexOf(args, "-vf") + 1];
        Assert.StartsWith(@"subtitles=filename='C\:/out/deck_full.srt':charenc=UTF-8:fontsdir='C\:/Windows/Fonts':force_style='FontName=Malgun Gothic,", vf);
        Assert.Contains("BorderStyle=3", vf);                 // 박스
        Assert.Contains("BackColour=&H73000000", vf);         // 반투명 다크 백드롭(시네마틱 가독성 표준)
        Assert.Contains("Outline=6", vf);                     // 박스 여백
        Assert.Contains("MarginV=68", vf);                    // 하단 안전 여백
        Assert.Contains("PrimaryColour=&H00FFFFFF", vf);      // 흰 글씨
        Assert.Contains("Alignment=2", vf);                   // 하단 중앙
        Assert.EndsWith("'", vf);
        Assert.Equal("copy", args[Array.IndexOf(args, "-c:a") + 1]);   // BGM/나레이션 믹싱 결과 보존
        Assert.Contains("0:a?", args);                                 // 무음 합본 허용
        Assert.DoesNotContain("fontsdir", FFmpegVideoStitchService.BuildSubtitleBurnArgs("v.mp4", "s.srt", null, "o.mp4")[7]);
    }

    private FFmpegVideoStitchService RecordingStitcher(List<string[]> calls, Func<string[], bool>? fail = null, Action<string[]>? onCall = null)
        => new(() => "ffmpeg", (_, a, _) =>
        {
            var arr = a.ToArray();
            calls.Add(arr);
            onCall?.Invoke(arr);
            File.WriteAllText(arr[^1], "out");                  // 부분 산출물까지 기록(실패 경로 정리 검증)
            return Task.FromResult(fail?.Invoke(arr) != true);
        }, SilentProbe) { SubtitleFontResolver = () => @"C:\Windows\Fonts\malgun.ttf" };

    [Fact]
    public async Task StitchCuts_BgmPlusSubtitleBurn_RunsAfterMix_KeepsSrtSidecar()
    {
        var (_, cuts) = TwoSilentCuts();
        cuts = new[] { cuts[0] with { Caption = "첫 장면" }, cuts[1] with { Prompt = "wide shot, 강아지가 눈밭을 달린다, 8k" } };
        var bgm = Path.Combine(_dir, "bgm.mp3");
        File.WriteAllText(bgm, "mp3");
        var calls = new List<string[]>();
        var output = Path.Combine(_dir, "deck_full.mp4");

        var r = await RecordingStitcher(calls).StitchCutsAsync(cuts, output, null, null, new StitchBgm(bgm, 40), burnSubtitles: true);

        Assert.True(r.Ok);
        Assert.True(r.BgmMixed);
        Assert.True(r.SubtitlesBurned);
        Assert.Contains("📝 자막 번인", r.Message);
        var mixAt = calls.FindIndex(a => a.Contains("-stream_loop"));
        var burnAt = calls.FindIndex(a => a.Contains("-vf"));
        Assert.True(mixAt >= 0 && burnAt > mixAt);                                       // BGM 믹싱 후 번인 → 믹싱 오디오 copy
        var burn = calls[burnAt];
        Assert.Equal(Path.GetFullPath(output), burn[Array.IndexOf(burn, "-i") + 1]);
        Assert.Contains("subtitles=filename=" + FFmpegVideoStitchService.EscapeFilterPath(Path.GetFullPath(r.SubtitlePath!)), burn[Array.IndexOf(burn, "-vf") + 1]);
        Assert.Equal(Path.ChangeExtension(Path.GetFullPath(output), ".srt"), r.SubtitlePath);
        var srt = File.ReadAllText(r.SubtitlePath!);                                     // .srt 보존(외부 업로드용)
        Assert.Contains("00:00:00,000 --> 00:00:03,000\r\n첫 장면", srt);
        Assert.Contains("00:00:03,000 --> 00:00:08,000\r\n강아지가 눈밭을 달린다", srt);
        Assert.DoesNotContain("8k", srt);
        Assert.False(File.Exists(output + FFmpegVideoStitchService.SubtitleTempSuffix));
        Assert.False(File.Exists(output + FFmpegVideoStitchService.BgmTempSuffix));
    }

    [Fact]
    public async Task StitchCuts_BurnFailure_KeepsVideoAndSrt_CleansTemp()
    {
        var (_, cuts) = TwoSilentCuts();
        cuts = new[] { cuts[0] with { Caption = "하나" }, cuts[1] };
        var calls = new List<string[]>();
        var output = Path.Combine(_dir, "fail_full.mp4");

        var r = await RecordingStitcher(calls, fail: a => a.Contains("-vf")).StitchCutsAsync(cuts, output, null, null, null, burnSubtitles: true);

        Assert.True(r.Ok);
        Assert.False(r.SubtitlesBurned);
        Assert.Contains("자막 번인 생략(ffmpeg 자막 번인 실패)", r.Message);
        Assert.True(File.Exists(output));
        Assert.True(File.Exists(r.SubtitlePath));
        Assert.False(File.Exists(output + FFmpegVideoStitchService.SubtitleTempSuffix));
    }

    [Fact]
    public async Task StitchCuts_BurnCancelled_RemovesPartialSubMp4()
    {
        var (_, cuts) = TwoSilentCuts();
        cuts = new[] { cuts[0] with { Caption = "하나" }, cuts[1] };
        using var cts = new CancellationTokenSource();
        var calls = new List<string[]>();
        var output = Path.Combine(_dir, "cancel_full.mp4");

        var r = await RecordingStitcher(calls, onCall: a => { if (a.Contains("-vf")) cts.Cancel(); }).StitchCutsAsync(cuts, output, null, null, null, burnSubtitles: true, cts.Token);

        Assert.False(r.Ok);
        Assert.Equal("취소됨", r.Message);
        Assert.False(File.Exists(output + FFmpegVideoStitchService.SubtitleTempSuffix));
    }

    [Fact]
    public async Task StitchCuts_DefaultOff_NoBurn_SweepsStaleTemps_AndDropsStaleSrt()
    {
        var (_, cuts) = TwoSilentCuts();
        var output = Path.Combine(_dir, "off_full.mp4");
        foreach (var suf in new[] { FFmpegVideoStitchService.MuxTempSuffix, FFmpegVideoStitchService.BgmTempSuffix, FFmpegVideoStitchService.SubtitleTempSuffix })
            File.WriteAllText(output + suf, "stale");                                   // 강제 종료 잔존물
        var staleSrt = Path.ChangeExtension(output, ".srt");
        File.WriteAllText(staleSrt, "1\r\n00:00:00,000 --> 00:00:01,000\r\n이전 자막\r\n");
        var calls = new List<string[]>();

        var r = await RecordingStitcher(calls).StitchCutsAsync(cuts, output, null, new SubtitleGeneratorService());

        Assert.True(r.Ok);
        Assert.False(r.SubtitlesBurned);
        Assert.DoesNotContain(calls, a => a.Contains("-vf"));
        Assert.Null(r.SubtitlePath);
        Assert.False(File.Exists(staleSrt));                                             // 새 영상과 어긋난 자막 발행 방지
        Assert.False(File.Exists(output + FFmpegVideoStitchService.MuxTempSuffix));
        Assert.False(File.Exists(output + FFmpegVideoStitchService.BgmTempSuffix));
        Assert.False(File.Exists(output + FFmpegVideoStitchService.SubtitleTempSuffix));
    }

    [Fact]
    public void RenderCacheClean_SweepsBgmAndSubtitleIntermediates_KeepsFinal()
    {
        var media = Path.Combine(_dir, "media");
        Directory.CreateDirectory(media);
        var final = Path.Combine(media, "p_full.mp4");
        File.WriteAllText(final, "FINAL");
        File.WriteAllText(final + FFmpegVideoStitchService.BgmTempSuffix, "bgm");
        File.WriteAllText(final + FFmpegVideoStitchService.SubtitleTempSuffix, "sub");
        var (files, _) = RenderQueueService.CleanRenderCache(media, Path.Combine(_dir, "no-temp"));
        Assert.Equal(2, files);
        Assert.True(File.Exists(final));
        Assert.False(File.Exists(final + FFmpegVideoStitchService.BgmTempSuffix));
        Assert.False(File.Exists(final + FFmpegVideoStitchService.SubtitleTempSuffix));
    }

    [Fact]
    public async Task StitchCuts_NoFfmpeg_WritesSrtOnly()
    {
        var (_, cuts) = TwoSilentCuts();
        cuts = new[] { cuts[0] with { Caption = "하나" }, cuts[1] };
        var svc = new FFmpegVideoStitchService(() => null, (_, _, _) => Task.FromResult(true));
        var r = await svc.StitchCutsAsync(cuts, Path.Combine(_dir, "v_full.mp4"), null, null, null, burnSubtitles: true);
        Assert.True(r.IsVirtual);
        Assert.False(r.SubtitlesBurned);
        Assert.True(File.Exists(r.SubtitlePath));
        Assert.Contains("ffmpeg 부재", r.Message);
    }

    [Fact]
    public void StoryboardCaptions_FollowDeckReorder_AndCollectCarriesPromptAndIndex()
    {
        using var vm = NewDeck(3);
        Assert.False(vm.AutoSubtitles);                                                  // 기본 OFF
        var loose = new[] { new StitchCut("x.mp4", 3, null) };
        Assert.Same(loose, vm.ApplyStitchCaptions(loose));                               // 전송 이력 없음 → 원본

        using var q = new RenderQueueService(TimeSpan.Zero, autoStart: false);
        Assert.Equal(3, vm.DispatchToRenderQueue(q));
        var jobs = q.Snapshot();
        for (var i = 0; i < jobs.Length; i++)
        {
            var f = Path.Combine(_dir, "sb" + i.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".mp4");
            File.WriteAllText(f, "v");
            jobs[i].ResultPath = f;
            jobs[i].Status = BatchJobStatus.Completed;
        }
        Assert.True(FFmpegVideoStitchService.TryCollectCompletedCuts(q.Snapshot(), vm.LastDispatchGroupId, out var cuts));
        Assert.Equal(new int?[] { 1, 2, 3 }, cuts.Select(c => c.CutIndex).ToArray());
        Assert.Equal("shot 2", cuts[1].Prompt);                                         // 앵커 없는 원문 프롬프트

        vm.Cuts[2].Caption = "세 번째 자막";
        Assert.True(vm.MoveEarlier(vm.Cuts[2]));                                         // 덱: 1, 3, 2
        var ordered = PromptFlowStudio.ViewModels.StoryboardViewModel.ApplyStitchOrder(cuts, vm.BuildStitchOrder());
        var cap = vm.ApplyStitchCaptions(ordered);
        Assert.Equal(3, cap[1].CutIndex);
        Assert.Equal("세 번째 자막", cap[1].Caption);
        Assert.Null(cap[0].Caption);
        Assert.Null(cap[2].Caption);
    }

    [Fact]
    public void ShortsCaptions_MapByCutIndex_ClearOnNewSequence()
    {
        using var q = new RenderQueueService(TimeSpan.Zero, autoStart: false);
        var vm = new PromptFlowStudio.ViewModels.AiShortsViewModel(new PromptFlowStudio.Services.Shorts.AiShortsService(), q) { TopicInput = "강아지 산책" };
        Assert.False(vm.AutoSubtitles);
        vm.GenerateSequence();
        vm.SetCutCaption(2, "  둘째 컷  ");
        vm.SetCutCaption(3, "x");
        vm.SetCutCaption(3, "   ");                                                     // 공백 → 해제
        Assert.Equal("둘째 컷", vm.CutCaption(2));
        Assert.Equal("", vm.CutCaption(3));
        var cuts = new[] { new StitchCut("a", 5, null, CutIndex: 1), new StitchCut("b", 5, null, CutIndex: 2), new StitchCut("c", 5, null) };
        var r = vm.ApplyStitchCaptions(cuts);
        Assert.Null(r[0].Caption);
        Assert.Equal("둘째 컷", r[1].Caption);
        Assert.Null(r[2].Caption);
        vm.GenerateSequence();
        Assert.Equal("", vm.CutCaption(2));
    }
}
