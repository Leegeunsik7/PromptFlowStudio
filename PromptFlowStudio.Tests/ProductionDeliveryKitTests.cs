using Microsoft.Extensions.Configuration;
using PromptFlowStudio.Services.Engines;
using PromptFlowStudio.Services.Render;
using PromptFlowStudio.Services.Storyboard;

namespace PromptFlowStudio.Tests;

/// <summary>
/// 🎬 실전 프로덕션 보완 5종 — ☕ 렌더 절전 방지 · 🎬 기존 컷 재합성 · 📝 시네마틱 자막 백드롭 · 🏁 브랜드 아웃트로 · 💾 구성 저장/불러오기 · 📁 결과 폴더.
/// </summary>
[Trait("Category", "FastUnit")]
public sealed class ProductionDeliveryKitTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pfs_delivery_" + Guid.NewGuid().ToString("N"));

    public ProductionDeliveryKitTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    // ── 1. ☕ RenderWakeLockService ──

    [Fact]
    public void WakeLock_RefCounted_HoldsOnFirst_ReleasesOnLast_DoubleDisposeSafe()
    {
        var calls = new List<uint>();
        using var svc = new RenderWakeLockService(f => { calls.Add(f); return f; }, dedicatedThread: false);
        var held = new List<bool>();
        svc.HeldChanged += held.Add;

        var a = svc.Acquire();
        var b = svc.Acquire();                                   // 3컷 동시/연속 — 재설정 없음
        Assert.True(svc.IsHeld);
        Assert.Equal(2, svc.ActiveCount);
        Assert.Equal(new[] { RenderWakeLockService.HoldFlags }, calls);
        Assert.Equal(0x80000003u, RenderWakeLockService.HoldFlags);   // ES_CONTINUOUS | ES_SYSTEM_REQUIRED | ES_DISPLAY_REQUIRED

        a.Dispose();
        a.Dispose();                                             // 중복 Dispose — 카운트 1회만 감소
        Assert.True(svc.IsHeld);
        Assert.Equal(1, svc.ActiveCount);
        b.Dispose();
        Assert.False(svc.IsHeld);
        Assert.Equal(new[] { RenderWakeLockService.HoldFlags, RenderWakeLockService.ReleaseFlags }, calls);
        Assert.Equal(new[] { true, false }, held);
    }

    [Fact]
    public void WakeLock_SetterThrows_Isolated_AndDisposeRestores()
    {
        var n = 0;
        var svc = new RenderWakeLockService(_ => { n++; throw new InvalidOperationException("boom"); }, dedicatedThread: false);
        var lease = svc.Acquire();                               // 설정 실패 격리 — 렌더 계속
        Assert.True(svc.IsHeld);
        svc.Dispose();                                           // 임대 반납 전 폐기 → 복원 적용
        Assert.False(svc.IsHeld);
        Assert.Equal(RenderWakeLockService.ReleaseFlags, svc.LastFlags);
        lease.Dispose();
        Assert.Equal(2, n);
        using var after = svc.Acquire();                         // 폐기 후 획득 = 무동작
        Assert.Equal(0, svc.ActiveCount);
    }

    [Fact]
    public void WakeLock_DedicatedThread_AppliesAndRestoresOnOwnThread()
    {
        var threads = new System.Collections.Concurrent.ConcurrentQueue<(uint Flags, int Tid)>();
        using var applied = new SemaphoreSlim(0);
        var svc = new RenderWakeLockService(f => { threads.Enqueue((f, Environment.CurrentManagedThreadId)); applied.Release(); return f; }, dedicatedThread: true);
        var lease = svc.Acquire();
        Assert.True(applied.Wait(TimeSpan.FromSeconds(5)));
        lease.Dispose();
        Assert.True(applied.Wait(TimeSpan.FromSeconds(5)));
        svc.Dispose();
        var arr = threads.ToArray();
        Assert.Equal(RenderWakeLockService.HoldFlags, arr[0].Flags);
        Assert.Equal(RenderWakeLockService.ReleaseFlags, arr[1].Flags);
        Assert.Equal(arr[0].Tid, arr[1].Tid);                    // 실행 상태는 스레드 귀속 — 설정·복원 같은 스레드
        Assert.NotEqual(Environment.CurrentManagedThreadId, arr[0].Tid);
    }

    [Fact]
    public async Task RenderEngine_WakeLockHeldDuringExecute_ReleasedAfter()
    {
        var calls = new List<uint>();
        using var wake = new RenderWakeLockService(f => { calls.Add(f); return f; }, dedicatedThread: false);
        var engine = new VideoEngineRenderExecutionEngine(null, new FFmpegVideoStitchService(() => null, null), null) { WakeLock = wake };
        var r = await engine.ExecuteAsync(new PromptFlowStudio.Services.Batch.BatchRenderJob { Prompt = "x" }, new Progress<int>(), CancellationToken.None);
        Assert.False(r.Ok);                                      // 엔진 미구성 → 실패여도
        Assert.Equal(new[] { RenderWakeLockService.HoldFlags, RenderWakeLockService.ReleaseFlags }, calls);   // 획득 후 반드시 해제
        Assert.Equal(0, wake.ActiveCount);
    }

    // ── 2. 🎬 Re-Stitch Only ──

    [Fact]
    public void Restitch_Gate_And_MissingCutReport()
    {
        Assert.True(StoryboardRestitch.CanRestitch(true, 3, 3, busy: false));
        Assert.False(StoryboardRestitch.CanRestitch(true, 3, 2, busy: false));
        Assert.False(StoryboardRestitch.CanRestitch(true, 3, 3, busy: true));
        Assert.False(StoryboardRestitch.CanRestitch(false, 3, 3, busy: false));
        Assert.False(StoryboardRestitch.CanRestitch(true, 0, 0, busy: false));

        var a = Path.Combine(_dir, "c1.mp4"); File.WriteAllText(a, "v");
        var cuts = new[] { new StitchCut(a, 5, null), new StitchCut(Path.Combine(_dir, "gone.mp4"), 5, null), new StitchCut(a, 5, null) };
        Assert.Null(StoryboardRestitch.MissingCutsMessage(new[] { cuts[0], cuts[2] }, File.Exists));
        Assert.Contains("#2", StoryboardRestitch.MissingCutsMessage(cuts, File.Exists));
        Assert.NotNull(StoryboardRestitch.MissingCutsMessage(Array.Empty<StitchCut>(), File.Exists));
        Assert.Contains("#1", StoryboardRestitch.MissingCutsMessage(new[] { cuts[0] }, _ => throw new IOException("x")));
    }

    // ── 3. 📝 자막 백드롭 · 🏁 브랜드 아웃트로 ──

    [Fact]
    public void SubtitleStyle_CinematicBackdrop()
    {
        var s = FFmpegVideoStitchService.BuildSubtitleForceStyle("Malgun Gothic");
        Assert.Contains("BackColour=&H73000000", s);
        Assert.Contains("BorderStyle=3", s);
        Assert.Contains("Outline=6", s);
        Assert.Contains("MarginV=68", s);
    }

    [Fact]
    public void SubtitleBurn_DefaultsToMalgunGothic_WhenNoFontFile()
    {
        Assert.Equal("Malgun Gothic", FFmpegVideoStitchService.SubtitleFontFamilyFor(null));
        Assert.Equal("Malgun Gothic", FFmpegVideoStitchService.SubtitleFontFamilyFor(@"C:\fonts\unknown.ttf"));
        Assert.StartsWith("FontName=Malgun Gothic,", FFmpegVideoStitchService.BuildSubtitleForceStyle(" "), StringComparison.Ordinal);
        var vf = FFmpegVideoStitchService.BuildSubtitleBurnArgs("in.mp4", "sub.srt", null, "out.mp4");
        Assert.Contains(vf, a => a.Contains("force_style='FontName=Malgun Gothic,", StringComparison.Ordinal) && a.Contains("charenc=UTF-8", StringComparison.Ordinal));
    }

    [Fact]
    public void BrandOutro_Usability_AndTextCleaning()
    {
        Assert.False(new BrandOutro(null, " ", null).IsUsable(_ => true));
        Assert.False(new BrandOutro(@"C:\none.png", null, null).IsUsable(_ => false));
        Assert.True(new BrandOutro(@"C:\logo.png", null, null).IsUsable(_ => true));
        Assert.True(new BrandOutro(null, "ANG TECH", null).IsUsable(_ => false));
        Assert.Equal("AB", BrandOutro.CleanText("A\r\nB"));
        Assert.Null(BrandOutro.CleanText("\t \n"));
        Assert.Equal(BrandOutro.MaxTextLength, BrandOutro.CleanText(new string('가', 200))!.Length);
        Assert.Equal(1.5, BrandOutro.DurationSec);
    }

    [Fact]
    public void BrandOutroArgs_LogoTextAudio_ConcatAfterMain()
    {
        var args = FFmpegVideoStitchService.BuildBrandOutroArgs(@"C:\o\m.mp4", @"C:\o\logo.png", 1920, 1080, 30, hasAudio: true,
            @"C:\Windows\Fonts\malgunbd.ttf", @"C:\o\c.txt", @"C:\o\s.txt", @"C:\o\m.mp4.outro.mp4");
        var f = args[Array.IndexOf(args, "-filter_complex") + 1];
        Assert.Equal(@"C:\o\m.mp4", args[Array.IndexOf(args, "-i") + 1]);
        Assert.Contains("-loop", args);
        Assert.Contains("anullsrc=r=48000:cl=stereo", args);
        Assert.Contains("color=c=0x0B1A33:s=1920x1080:r=30:d=1.5", f);              // 다크 네이비 1.5초
        Assert.Contains("[1:v]scale=w=768:h=432:force_original_aspect_ratio=decrease", f);   // 로고 중앙(40%)
        Assert.Contains("overlay=x=(W-w)/2", f);
        Assert.Contains("textfile='C\\:/o/c.txt'", f);
        Assert.Contains("textfile='C\\:/o/s.txt'", f);
        Assert.Contains("fade=t=in:st=0:d=0.35,fade=t=out:st=1.15:d=0.35", f);
        Assert.EndsWith("[mv][ma][ov][oa]concat=n=2:v=1:a=1[v][a]", f);              // 본편 → 아웃트로 순
        Assert.Contains("[a]", args);
        Assert.Equal("aac", args[Array.IndexOf(args, "-c:a") + 1]);
        Assert.Equal(@"C:\o\m.mp4.outro.mp4", args[^1]);
    }

    [Fact]
    public void BrandOutroArgs_TextOnly_Silent_NoFont_FallbackGeometry()
    {
        var args = FFmpegVideoStitchService.BuildBrandOutroArgs("m.mp4", null, 0, 0, 0, hasAudio: false, null, "c.txt", null, "o.mp4");
        var f = args[Array.IndexOf(args, "-filter_complex") + 1];
        Assert.DoesNotContain("-loop", args);
        Assert.DoesNotContain("anullsrc=r=48000:cl=stereo", args);
        Assert.Contains("s=1920x1080:r=30:", f);                                       // 프로브 불명 → 1080p/30
        Assert.DoesNotContain("drawtext", f);                                          // 폰트 없음 → 문구 생략(카드만)
        Assert.EndsWith("[mv][ov]concat=n=2:v=1:a=0[v]", f);
        Assert.DoesNotContain("-c:a", args);
    }

    [Fact]
    public async Task StitchCuts_BrandOutroProvider_AppendsLast_FailureKeepsMaster()
    {
        var c1 = Path.Combine(_dir, "c1.mp4"); File.WriteAllText(c1, "v1");
        var c2 = Path.Combine(_dir, "c2.mp4"); File.WriteAllText(c2, "v2");
        var cuts = new[] { new StitchCut(c1, 5, null, "첫 장면"), new StitchCut(c2, 5, null) };
        var calls = new List<string[]>();
        var failOutro = false;
        FFmpegVideoStitchService Make(BrandOutro? o) => new(() => "ffmpeg", (_, a, _) =>
        {
            var arr = a.ToArray();
            calls.Add(arr);
            var isOutro = arr[^1].EndsWith(FFmpegVideoStitchService.OutroTempSuffix, StringComparison.Ordinal);
            if (!(isOutro && failOutro)) File.WriteAllText(arr[^1], isOutro ? "with-outro" : "out");
            return Task.FromResult(!(isOutro && failOutro));
        }, (_, _, _) => Task.FromResult<StitchProbe?>(new StitchProbe(1920, 1080, false, 30)))
        { SubtitleFontResolver = () => null, OutroFontResolver = () => @"C:\Windows\Fonts\malgunbd.ttf", BrandOutroProvider = () => o };

        var output = Path.Combine(_dir, "deck_full.mp4");
        var r = await Make(new BrandOutro(null, "ANG TECH", "혁신이 시작되는 곳")).StitchCutsAsync(cuts, output, null, null, null, burnSubtitles: true, videoFilter: null);
        Assert.True(r.Ok, r.Message);
        Assert.Contains("🏁 브랜드 아웃트로 1.5초", r.Message);
        var last = calls[^1];
        Assert.Contains("-filter_complex", last);                                     // 아웃트로는 자막 번인 '이후' 마지막 단계
        Assert.True(calls.FindIndex(a => a.Contains("-vf")) < calls.Count - 1);
        Assert.Equal("with-outro", File.ReadAllText(output));
        Assert.Empty(Directory.GetFiles(_dir, "*.outro*"));                           // 임시 문구/영상 정리

        calls.Clear();
        failOutro = true;
        var r2 = await Make(new BrandOutro(null, "ANG", null)).StitchCutsAsync(cuts, output, null, null, null, burnSubtitles: false, videoFilter: null);
        Assert.True(r2.Ok);                                                            // 아웃트로 실패 → 원본 합본 유지
        Assert.Contains("브랜드 아웃트로 생략", r2.Message);
        Assert.Equal("out", File.ReadAllText(output));
        Assert.Empty(Directory.GetFiles(_dir, "*.outro*"));

        calls.Clear();
        var r3 = await Make(null).StitchCutsAsync(cuts, output, null, null, null, burnSubtitles: false, videoFilter: null);
        Assert.DoesNotContain("아웃트로", r3.Message);                                 // 기본 OFF
        Assert.DoesNotContain(calls, a => a.Contains("-filter_complex") && string.Join(" ", a).Contains("0x0B1A33", StringComparison.Ordinal));
    }

    [Fact]
    public async Task StitchCuts_BrandOutroWithBgm_MixesBgmAfterOutro_OverExtendedDuration()
    {
        var c1 = Path.Combine(_dir, "b1.mp4"); File.WriteAllText(c1, "v1");
        var c2 = Path.Combine(_dir, "b2.mp4"); File.WriteAllText(c2, "v2");
        var c3 = Path.Combine(_dir, "b3.mp4"); File.WriteAllText(c3, "v3");
        var bgmFile = Path.Combine(_dir, "bgm.wav"); File.WriteAllBytes(bgmFile, new byte[2048]);
        var cuts = new[] { new StitchCut(c1, 5, null, "하나"), new StitchCut(c2, 5, null, "둘"), new StitchCut(c3, 5, null, "셋") };
        var calls = new List<string[]>();
        var failOutro = false;
        FFmpegVideoStitchService Make(BrandOutro? o, bool parallelOutroAudio = true) => new(() => "ffmpeg", (_, a, _) =>
        {
            var arr = a.ToArray();
            calls.Add(arr);
            var isOutro = arr[^1].EndsWith(FFmpegVideoStitchService.OutroTempSuffix, StringComparison.Ordinal);
            if (isOutro && failOutro) return Task.FromResult(false);
            File.WriteAllText(arr[^1], "out");
            return Task.FromResult(true);
        }, (_, _, _) => Task.FromResult<StitchProbe?>(new StitchProbe(1920, 1080, false, 30)))
        { SubtitleFontResolver = () => null, OutroFontResolver = () => null, BrandOutroProvider = () => o, ParallelOutroAudio = parallelOutroAudio };

        var output = Path.Combine(_dir, "bgm_full.mp4");
        int Idx(string suffix) => calls.FindIndex(a => a[^1].EndsWith(suffix, StringComparison.Ordinal));
        // ⚡ 19차(기본) — 무음 합본 + 번인: BGM 오디오(본편 + 1.5초 · 끝 1.5초 페이드아웃)를 번인 · 아웃트로와 동시에 마스터 → 아웃트로 '이후' 무손실 먹스
        var r = await Make(new BrandOutro(null, "ANG", null)).StitchCutsAsync(cuts, output, null, null, new StitchBgm(bgmFile, 35), burnSubtitles: true, videoFilter: null);
        Assert.True(r.Ok, r.Message);
        Assert.True(r.BgmMixed, r.Message);
        var outroIdx = Idx(FFmpegVideoStitchService.OutroTempSuffix);
        var audioArgs = calls[Idx(FFmpegVideoStitchService.BgmAudioTempSuffix)];
        Assert.Equal("16.5", audioArgs[Array.IndexOf(audioArgs, "-t") + 1]);          // 15초 본편 + 1.5초 아웃트로
        Assert.Contains("afade=t=out:st=15:d=1.5", audioArgs[Array.IndexOf(audioArgs, "-filter_complex") + 1], StringComparison.Ordinal);
        var muxIdx = Idx(FFmpegVideoStitchService.BgmMuxTempSuffix);
        Assert.True(outroIdx >= 0 && muxIdx > outroIdx, "BGM 먹스는 아웃트로 이후");
        Assert.Equal("16.5", calls[muxIdx][Array.IndexOf(calls[muxIdx], "-t") + 1]);
        Assert.Equal(-1, Idx(FFmpegVideoStitchService.BgmTempSuffix));
        Assert.Contains("BGM 연장", r.Message, StringComparison.Ordinal);

        calls.Clear();                                                                 // 18차 동작(병렬 끔) — 아웃트로 이후 직렬 믹스
        r = await Make(new BrandOutro(null, "ANG", null), parallelOutroAudio: false).StitchCutsAsync(cuts, output, null, null, new StitchBgm(bgmFile, 35), burnSubtitles: true, videoFilter: null);
        Assert.True(r.BgmMixed, r.Message);
        outroIdx = Idx(FFmpegVideoStitchService.OutroTempSuffix);
        var bgmIdx = Idx(FFmpegVideoStitchService.BgmTempSuffix);
        Assert.True(outroIdx >= 0 && bgmIdx > outroIdx, "BGM 은 아웃트로 이후");
        var bgmArgs = calls[bgmIdx];
        Assert.Equal("16.5", bgmArgs[Array.IndexOf(bgmArgs, "-t") + 1]);
        Assert.Contains("afade=t=out:st=15:d=1.5", bgmArgs[Array.IndexOf(bgmArgs, "-filter_complex") + 1], StringComparison.Ordinal);
        Assert.Contains("BGM 연장", r.Message, StringComparison.Ordinal);

        calls.Clear();
        failOutro = true;                                                              // 아웃트로 실패 → BGM 은 본편 길이로 정상 믹싱
        var r2 = await Make(new BrandOutro(null, "ANG", null)).StitchCutsAsync(cuts, output, null, null, new StitchBgm(bgmFile, 35), burnSubtitles: false, videoFilter: null);
        Assert.True(r2.BgmMixed, r2.Message);
        var b2 = calls.Find(a => a[^1].EndsWith(FFmpegVideoStitchService.BgmTempSuffix, StringComparison.Ordinal))!;
        Assert.Equal("15", b2[Array.IndexOf(b2, "-t") + 1]);
        Assert.Contains("브랜드 아웃트로 생략", r2.Message, StringComparison.Ordinal);

        calls.Clear();                                                                 // 아웃트로 OFF → 기존 순서(BGM 본편 길이)
        var r3 = await Make(null).StitchCutsAsync(cuts, output, null, null, new StitchBgm(bgmFile, 35), burnSubtitles: false, videoFilter: null);
        Assert.True(r3.BgmMixed, r3.Message);
        Assert.DoesNotContain(calls, a => a[^1].EndsWith(FFmpegVideoStitchService.OutroTempSuffix, StringComparison.Ordinal));
    }

    [Fact]
    public void BrandOutro_FindDefaultLogo_WalksUpParents()
    {
        var root = Path.Combine(_dir, "repo");
        var exe = Path.Combine(root, "PromptFlowStudio", "bin", "Release", "net8.0-windows");
        Directory.CreateDirectory(exe);
        Assert.Null(BrandOutro.FindDefaultLogo(exe));
        Assert.Null(BrandOutro.FindDefaultLogo(null));
        File.WriteAllText(Path.Combine(root, "logo_main.png"), "p");
        File.WriteAllText(Path.Combine(root, "logo.png"), "p");
        File.WriteAllText(Path.Combine(root, "logo.txt"), "x");
        Assert.Equal(Path.Combine(root, "logo.png"), BrandOutro.FindDefaultLogo(exe));     // 서수 정렬 첫 파일
        File.WriteAllText(Path.Combine(exe, "logo_exe.png"), "p");
        Assert.Equal(Path.Combine(exe, "logo_exe.png"), BrandOutro.FindDefaultLogo(exe)); // 실행 폴더 우선
        Assert.Null(BrandOutro.FindDefaultLogo(exe, _ => throw new UnauthorizedAccessException()));
    }

    [Fact]
    public void DefaultCorporateTemplate_ThreeCuts_Captions_CinematicBgm_RoundTrips()
    {
        var t = StoryboardPresetService.DefaultCorporateTemplate();
        Assert.Equal(3, t.Cuts.Count);
        Assert.All(t.Cuts, c => { Assert.False(string.IsNullOrWhiteSpace(c.Prompt)); Assert.False(string.IsNullOrWhiteSpace(c.Caption)); Assert.DoesNotContain('\n', c.Caption!); Assert.Equal(5, c.DurationSec); });
        Assert.True(t.AutoSubtitles);
        Assert.NotNull(BuiltInBgmLibraryService.Find(t.BgmChoice!));
        Assert.True(StoryboardPresetService.TryDeserialize(StoryboardPresetService.Serialize(t), out var back, out var err), err);
        Assert.Equal(3, back!.Cuts.Count);
        Assert.False(StoryboardPresetService.HasSavedPresets(_dir));
        Assert.False(StoryboardPresetService.HasSavedPresets(null));
        Assert.NotNull(StoryboardPresetService.Save(_dir, t, DateTime.Now));
        Assert.True(StoryboardPresetService.HasSavedPresets(_dir));
    }

    [Fact]
    public void EngineConfig_BrandOutro_DefaultOff_PersistsAndRestores()
    {
        var cfg = new EngineConfigService(new ConfigurationBuilder().Build());
        var before = (cfg.BrandOutroEnabled, cfg.BrandOutroLogoPath, cfg.BrandOutroCompany, cfg.BrandOutroSlogan);
        try
        {
            Assert.True(cfg.SetLocalRenderToggle(EngineConfigService.ToggleBrandOutro, true));
            cfg.SetBrandOutroContent("", "", "");
            Assert.Null(cfg.BrandOutro);                                              // ON 이어도 로고/문구 없으면 생략
            var logo = Path.Combine(_dir, "logo.png"); File.WriteAllText(logo, "png");
            cfg.SetBrandOutroContent("\"" + logo + "\"", "ANG\nTECH", "슬로건");
            var fresh = new EngineConfigService(new ConfigurationBuilder().Build());
            Assert.True(fresh.BrandOutroEnabled);
            Assert.Equal(logo, fresh.BrandOutroLogoPath);
            Assert.Equal("ANGTECH", fresh.BrandOutroCompany);
            Assert.Equal(new BrandOutro(logo, "ANGTECH", "슬로건"), fresh.BrandOutro);
            Assert.True(cfg.SetLocalRenderToggle(EngineConfigService.ToggleBrandOutro, false));
            Assert.Null(cfg.BrandOutro);
        }
        finally
        {
            cfg.SetLocalRenderToggle(EngineConfigService.ToggleBrandOutro, before.Item1);
            cfg.SetBrandOutroContent(before.Item2, before.Item3, before.Item4);
        }
    }

    // ── 4. 💾 구성 저장/불러오기 ──

    [Fact]
    public void Preset_RoundTrip_SaveLoad_Korean()
    {
        var p = new StoryboardPreset("ANG 홍보/영상", new[]
        {
            new StoryboardPresetCut(@"C:\img\a.png", "사옥 외관 드론 샷", "혁신이 시작되는 곳", 5),
            new StoryboardPresetCut(null, "연구실 클로즈업", null, 5),
            new StoryboardPresetCut(@"C:\img\c.png", "로고 리빌", "ANG Technology", 4),
        }, "corporate", @"C:\bgm\x.mp3", 40, true);
        var path = StoryboardPresetService.Save(_dir, p, new DateTime(2026, 12, 5, 9, 30, 0));
        Assert.NotNull(path);
        Assert.EndsWith("ANG_홍보_영상_20261205_093000.pfspreset.json", path);
        Assert.Contains("사옥 외관", File.ReadAllText(path!));                        // 한글 비이스케이프(사람이 읽는 JSON)
        Assert.True(StoryboardPresetService.TryLoad(path, out var back, out var err), err);
        Assert.Equal(p.Title, back!.Title);
        Assert.Equal(p.Cuts, back.Cuts);
        Assert.Equal(("corporate", @"C:\bgm\x.mp3", 40, true), (back.BgmChoice, back.BgmPath, back.BgmVolumePct, back.AutoSubtitles));
        Assert.Empty(Directory.GetFiles(_dir, "*.tmp"));
    }

    [Theory]
    [InlineData("", "빈")]
    [InlineData("not json", "JSON")]
    [InlineData("[1,2]", "객체")]
    [InlineData("{\"kind\":\"other\",\"version\":1,\"cuts\":[{\"prompt\":\"a\"}]}", "구성 파일")]
    [InlineData("{\"kind\":\"PromptFlowStudio.StoryboardPreset\",\"version\":9,\"cuts\":[{\"prompt\":\"a\"}]}", "버전")]
    [InlineData("{\"kind\":\"PromptFlowStudio.StoryboardPreset\",\"version\":1,\"cuts\":[]}", "컷 목록")]
    [InlineData("{\"kind\":\"PromptFlowStudio.StoryboardPreset\",\"version\":1,\"cuts\":[1]}", "형식")]
    public void Preset_SchemaValidation_RejectsWithReason(string json, string reasonPart)
    {
        Assert.False(StoryboardPresetService.TryDeserialize(json, out var p, out var err));
        Assert.Null(p);
        Assert.Contains(reasonPart, err);
    }

    [Fact]
    public void Preset_ClampsVolumeDurationAndCutCount()
    {
        const string ok = "{\"kind\":\"PromptFlowStudio.StoryboardPreset\",\"version\":1,\"cuts\":[{\"prompt\":\"a\",\"durationSec\":999}],\"bgm\":{\"volumePct\":500}}";
        Assert.True(StoryboardPresetService.TryDeserialize(ok, out var p, out _));
        Assert.Equal(0, p!.Cuts[0].DurationSec);
        Assert.Equal(StitchBgm.ClampVolume(500), p.BgmVolumePct);
        Assert.False(p.AutoSubtitles);
        var many = "{\"kind\":\"PromptFlowStudio.StoryboardPreset\",\"version\":1,\"cuts\":[" + string.Join(",", Enumerable.Repeat("{\"prompt\":\"a\"}", 9)) + "]}";
        Assert.False(StoryboardPresetService.TryDeserialize(many, out _, out _));
        Assert.False(StoryboardPresetService.TryLoad(Path.Combine(_dir, "none.json"), out _, out var err));
        Assert.Equal("파일 없음", err);
    }

    // ── 5. UI 결선(소스 마커) ──

    [Fact]
    public void StoryboardPage_WiresRestitchPresetAndReveal()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !File.Exists(Path.Combine(d.FullName, "Launcher.csproj"))) d = d.Parent;
        var root = d?.FullName ?? throw new InvalidOperationException("repo root not found");
        var sb = File.ReadAllText(Path.Combine(root, "PromptFlowStudio", "Blazor", "Pages", "Storyboard.razor"));
        Assert.Contains("🎬 기존 컷으로 즉시 재합성", sb, StringComparison.Ordinal);
        Assert.Contains("await TryStitchWithExtrasAsync(g, _autoStitchCts.Token)", sb, StringComparison.Ordinal);   // AI 재생성 없이 마스터링 합본만
        Assert.Contains("💾 구성 저장", sb, StringComparison.Ordinal);
        Assert.Contains("📂 구성 불러오기", sb, StringComparison.Ordinal);
        Assert.Contains("📁 결과 폴더 열기", sb, StringComparison.Ordinal);
        Assert.Contains("FolderLink.Reveal(path)", sb, StringComparison.Ordinal);
        Assert.Contains("EngineCfg.BrandOutro is not null", sb, StringComparison.Ordinal);
        // 🎬 재합성 = 일반 제작과 동일 단일 마스터링 경로(워터마크 크롭 · 시네마틱 색보정 · 자막 백드롭 번인 · BGM · 아웃트로)
        Assert.Contains("Vm.BuildStitchBgm(), burn,", sb, StringComparison.Ordinal);
        Assert.Contains("SbStitch.BuildExtrasVideoFilter(", sb, StringComparison.Ordinal);
        Assert.Contains("data-sb-preset-default=\"1\"", sb, StringComparison.Ordinal);
        Assert.Contains("StoryboardPresetService.HasSavedPresets(dir)", sb, StringComparison.Ordinal);
        Assert.Contains("TryAutoFillOutroLogo()", File.ReadAllText(Path.Combine(root, "PromptFlowStudio", "Blazor", "Components", "Common", "EngineSettingsPanel.razor")), StringComparison.Ordinal);
        var panel = File.ReadAllText(Path.Combine(root, "PromptFlowStudio", "Blazor", "Components", "Common", "EngineSettingsPanel.razor"));
        Assert.Contains("EngineConfigService.ToggleBrandOutro", panel, StringComparison.Ordinal);
        Assert.Contains("Engines.SetBrandOutroContent(", panel, StringComparison.Ordinal);
        Assert.Contains("🖼️ 로고 파일 선택", panel, StringComparison.Ordinal);
        Assert.Contains("data-brand-outro-preview=\"1\"", panel, StringComparison.Ordinal);
        Assert.Contains("OutroLogoPreview()", panel, StringComparison.Ordinal);
        var bat = File.ReadAllText(Path.Combine(root, "Start_PromptFlowStudio.bat"));
        Assert.StartsWith("@echo off", bat, StringComparison.Ordinal);
        Assert.Contains("chcp 65001 >nul", bat, StringComparison.Ordinal);
        Assert.Contains("start \"\" ", bat, StringComparison.Ordinal);   // 비동기 실행 → CMD 창 즉시 종료
        var main = File.ReadAllText(Path.Combine(root, "PromptFlowStudio", "MainForm.cs"));
        Assert.Contains("WakeLock = sp.GetRequiredService<PromptFlowStudio.Services.Render.RenderWakeLockService>()", main, StringComparison.Ordinal);
        Assert.Contains("BrandOutroProvider = ", main, StringComparison.Ordinal);
    }
}
