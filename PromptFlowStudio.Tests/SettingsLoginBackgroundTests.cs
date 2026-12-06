using PromptFlowStudio.Services.AI;
using PromptFlowStudio.Services.Render;
using PromptFlowStudio.Services.Ui;

namespace PromptFlowStudio.Tests;

/// <summary>
/// Step 5 — 🎬 PLUTO CORE 로그인 배경(검증 · 관리 사본 · 폴백 · 중복 저장 차단) + 🎞️ MultiCutContinuity 학습 앵커 우선 + 결선 회귀 잠금.
/// </summary>
[Trait("Category", "FastUnit")]
public class SettingsLoginBackgroundTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pfs_loginbg_" + Guid.NewGuid().ToString("N"));
    private string MediaRoot => Path.Combine(_dir, "media");
    private string Store => Path.Combine(_dir, "cfg", LoginBackgroundService.FileName);

    public SettingsLoginBackgroundTests() => Directory.CreateDirectory(MediaRoot);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private LoginBackgroundService NewService() => new(Store, MediaRoot, p => "https://media.test/" + Path.GetFileName(p));

    /// <summary>최소 ISO-BMFF(ftyp 박스) + 패딩 — 검증 통과용 가짜 MP4.</summary>
    private static string WriteMp4(string path, int size = 32 * 1024, bool validHeader = true)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var bytes = new byte[size];
        if (validHeader) { bytes[3] = 0x18; bytes[4] = (byte)'f'; bytes[5] = (byte)'t'; bytes[6] = (byte)'y'; bytes[7] = (byte)'p'; }
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static string RepoRoot()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "PromptFlowStudio", "PromptFlowStudio.csproj"))) return d.FullName;
        throw new DirectoryNotFoundException("레포 루트");
    }

    private static string Src(params string[] parts) => RepoSourceSnapshot.Read(Path.Combine(RepoRoot(), Path.Combine(parts)));

    // ── 해석 · 폴백 ──

    [Fact]
    public void Resolve_Unconfigured_UsesDefaultBackground()
    {
        var r = NewService().Resolve();
        Assert.False(r.IsCustom);
        Assert.Equal(LoginBackgroundService.DefaultUrl, r.Url);
        Assert.Null(r.WarningKorean);
    }

    [Fact]
    public async Task Set_InsideMediaRoot_PersistsAndResolvesCustomUrl_AcrossInstances()
    {
        var clip = WriteMp4(Path.Combine(MediaRoot, "job1", "dawn_15s.mp4"));
        var s = NewService();
        var changed = 0;
        s.Changed += () => changed++;
        var r = await s.SetAsync(clip);
        Assert.True(r.Ok, r.MessageKorean);
        Assert.Equal(Path.GetFullPath(clip), r.StoredPath);   // 미디어 루트 안 → 복사 없음
        Assert.Equal(1, changed);

        var reloaded = NewService().Resolve();
        Assert.True(reloaded.IsCustom);
        Assert.Equal("https://media.test/dawn_15s.mp4", reloaded.Url);
    }

    [Fact]
    public async Task Set_OutsideMediaRoot_CopiesIntoManagedBrandingFolder_SurvivesSourceRemoval()
    {
        var outside = WriteMp4(Path.Combine(_dir, "elsewhere", "promo.mp4"));
        var s = NewService();
        var r = await s.SetAsync(outside);
        Assert.True(r.Ok, r.MessageKorean);
        Assert.StartsWith(s.BrandingDir, r.StoredPath!, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(r.StoredPath));
        Assert.Equal(Path.GetFullPath(outside), s.SourcePath);
        File.Delete(outside);                       // 원본 이동/삭제
        Assert.True(NewService().Resolve().IsCustom);   // 관리 사본으로 계속 재생
    }

    [Fact]
    public async Task Resolve_ConfiguredFileMissing_FallsBackToDefault_WithWarning()
    {
        var clip = WriteMp4(Path.Combine(MediaRoot, "a_15s.mp4"));
        var s = NewService();
        Assert.True((await s.SetAsync(clip)).Ok);
        File.Delete(clip);
        var r = NewService().Resolve();
        Assert.False(r.IsCustom);
        Assert.Equal(LoginBackgroundService.DefaultUrl, r.Url);
        Assert.Contains("기본 배경", r.WarningKorean);
    }

    [Fact]
    public void Load_CorruptConfig_FallsBackToDefault_NoThrow()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Store)!);
        File.WriteAllText(Store, "{ not json");
        var r = NewService().Resolve();
        Assert.False(r.IsCustom);
        Assert.Equal(LoginBackgroundService.DefaultUrl, r.Url);
    }

    [Fact]
    public async Task Reset_RestoresDefault_AndCleansManagedCopies()
    {
        var outside = WriteMp4(Path.Combine(_dir, "elsewhere", "promo.mp4"));
        var s = NewService();
        var r = await s.SetAsync(outside);
        Assert.True(r.Ok);
        var reset = s.Reset();
        Assert.True(reset.Ok);
        Assert.False(File.Exists(r.StoredPath));
        Assert.False(NewService().Resolve().IsCustom);
        Assert.Contains("이미 기본", s.Reset().MessageKorean);   // 멱등
    }

    [Fact]
    public async Task Set_Again_RemovesPreviousManagedCopy()
    {
        var s = NewService();
        var r1 = await s.SetAsync(WriteMp4(Path.Combine(_dir, "x", "one.mp4")));
        await Task.Delay(5);
        var r2 = await s.SetAsync(WriteMp4(Path.Combine(_dir, "x", "two.mp4")));
        Assert.True(r1.Ok && r2.Ok);
        Assert.NotEqual(r1.StoredPath, r2.StoredPath);   // 매번 고유 파일명(재생 핸들 충돌 방지)
        Assert.False(File.Exists(r1.StoredPath));
        Assert.True(File.Exists(r2.StoredPath));
    }

    // ── 검증(자율 발견: 빈/깨진/비 MP4 저장 차단) ──

    [Fact]
    public void Validate_RejectsMissingEmptyNonMp4AndHeaderless()
    {
        Assert.False(LoginBackgroundService.Validate(null).Ok);
        Assert.False(LoginBackgroundService.Validate(Path.Combine(_dir, "nope.mp4")).Ok);
        Assert.False(LoginBackgroundService.Validate(WriteMp4(Path.Combine(_dir, "tiny.mp4"), size: 100)).Ok);
        Assert.False(LoginBackgroundService.Validate(WriteMp4(Path.Combine(_dir, "clip.mov"))).Ok);
        Assert.False(LoginBackgroundService.Validate(WriteMp4(Path.Combine(_dir, "fake.mp4"), validHeader: false)).Ok);
        Assert.True(LoginBackgroundService.Validate(WriteMp4(Path.Combine(_dir, "good.mp4"))).Ok);
        Assert.True(LoginBackgroundService.Validate("\"" + WriteMp4(Path.Combine(_dir, "quoted.mp4")) + "\"").Ok);   // 탐색기 "경로 복사" 따옴표 허용
    }

    [Fact]
    public async Task Set_InvalidFile_DoesNotPersist()
    {
        var s = NewService();
        var r = await s.SetAsync(WriteMp4(Path.Combine(MediaRoot, "broken.mp4"), validHeader: false));
        Assert.False(r.Ok);
        Assert.Null(s.ConfiguredPath);
        Assert.False(File.Exists(Store));
    }

    [Fact]
    public async Task Set_ConcurrentSecondCall_IsRejected_DuplicateClickGuard()
    {
        var big = WriteMp4(Path.Combine(_dir, "big", "big.mp4"), size: 24 * 1024 * 1024);
        var s = NewService();
        var first = s.SetAsync(big);
        var second = await s.SetAsync(big);
        var r1 = await first;
        Assert.True(r1.Ok, r1.MessageKorean);
        if (!second.Ok) Assert.Contains("이미 저장 중", second.MessageKorean);   // 복사 중이면 즉시 거절
        Assert.False(s.IsSaving);
    }

    // ── 후보 목록(15초 앰비언트 우선) ──

    [Fact]
    public async Task ListCandidates_PrefersAmbient15s_ExcludesBrandingAndTinyFiles()
    {
        var older15 = WriteMp4(Path.Combine(MediaRoot, "p1", "old_15s.mp4"));
        File.SetLastWriteTimeUtc(older15, DateTime.UtcNow.AddDays(-3));
        WriteMp4(Path.Combine(MediaRoot, "p2", "newest_cut.mp4"));
        WriteMp4(Path.Combine(MediaRoot, "p3", "tiny_15s.mp4"), size: 10);
        var s = NewService();
        Assert.True((await s.SetAsync(WriteMp4(Path.Combine(_dir, "o", "ext.mp4")))).Ok);   // 관리 사본 생성

        var list = s.ListCandidates();
        Assert.Equal(2, list.Count);
        Assert.Equal("old_15s.mp4", list[0].FileName);   // 15초 앰비언트가 최신 일반 컷보다 앞
        Assert.True(list[0].IsAmbient15s);
        Assert.DoesNotContain(list, c => c.FullPath.StartsWith(s.BrandingDir, StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData("baby_15s.mp4", true)]
    [InlineData("night_ambient_loop.mp4", true)]
    [InlineData("cut_10s.mp4", false)]
    [InlineData(null, false)]
    public void IsAmbient15s_Detects(string? name, bool expected) => Assert.Equal(expected, LoginBackgroundService.IsAmbient15s(name));

    // ── MultiCutContinuity: 학습 앵커 우선 ──

    [Fact]
    public void MultiCut_LearnedAnchors_TakePriorityOverGenericSeedAnchors()
    {
        var g = new PlutoLearnedGuidance(
            new[] { PromptPreflightDirector.SubjectAnchor, PromptPreflightDirector.CameraAnchor, "golden hour backlight glow", "soft pastel nursery palette" },
            Array.Empty<string>(), new[] { "r1", "r2" }, 2);
        var p = MultiCutContinuity.Apply("baby crawling", default, 1, g);
        Assert.Contains("golden hour backlight glow", p);
        Assert.Contains("soft pastel nursery palette", p);
        Assert.DoesNotContain(PromptPreflightDirector.SubjectAnchor, p);   // seed 가 상한(2)을 선점하지 않음
        Assert.Equal(p, MultiCutContinuity.Apply(p, default, 1, g));         // 멱등
    }

    [Fact]
    public void MultiCut_SeedAnchors_FillRemainingSlots_WhenFewLearned()
    {
        var g = new PlutoLearnedGuidance(
            new[] { PromptPreflightDirector.CameraAnchor, "warm window light" }, Array.Empty<string>(), new[] { "r1" }, 1);
        var p = MultiCutContinuity.Apply("toddler steps", default, 2, g);
        var learnedAt = p.IndexOf("warm window light", StringComparison.Ordinal);
        var seedAt = p.IndexOf(PromptPreflightDirector.CameraAnchor, StringComparison.Ordinal);
        Assert.True(learnedAt > 0 && seedAt > learnedAt, p);   // 학습 → seed 순서
    }

    [Fact]
    public void MultiCut_SubjectClause_StaysLast_WithGuidance()
    {
        var a = new MultiCutAnchor("a baby girl", "wearing a yellow raincoat", null);
        var g = new PlutoLearnedGuidance(new[] { "warm window light" }, Array.Empty<string>(), new[] { "r1" }, 1);
        var p = MultiCutContinuity.Apply("splashing in puddles", a, 2, g);
        Assert.EndsWith(MultiCutContinuity.SubjectPrefix + "a baby girl", p);
    }

    // ── 결선(소스 마커) ──

    [Fact]
    public void Wiring_LoginSettingsGalleryAndDiParity()
    {
        var login = Src("PromptFlowStudio", "Blazor", "Pages", "Login.razor");
        Assert.Contains("@inject PromptFlowStudio.Services.Ui.LoginBackgroundService LoginBg", login);
        Assert.Contains("LoginBg.Resolve()", login);
        Assert.Contains("@onerror=\"OnBgError\"", login);
        Assert.Contains("_bgReleased = true;   // 🔓", login);   // 로그인 직후 재생 핸들 해제

        var settings = Src("PromptFlowStudio", "Blazor", "Pages", "Settings.razor");
        Assert.Contains("data-login-bg-panel=\"1\"", settings);
        Assert.Contains("\"loginbg\" => Tab.LoginBg", settings);
        Assert.Contains("disabled=\"@(_lbBusy || _lbValidation is not { Ok: true })\"", settings);
        Assert.Contains("await ReleasePreviewAsync();", settings);
        Assert.Contains("기본 배경으로 복원", settings);

        var gallery = Src("PromptFlowStudio", "Blazor", "Pages", "MediaGallery.razor");
        Assert.Contains("data-gallery-login-bg=\"1\"", gallery);
        Assert.Contains("settings?tab=loginbg&bg=", gallery);

        Assert.Contains("PromptFlowStudio.Services.Ui.LoginBackgroundService(", Src("PromptFlowStudio", "MainForm.cs"));
        Assert.Contains("PromptFlowStudio.Services.Ui.LoginBackgroundService(", Src("PromptFlowStudio.Mobile", "MauiProgram.cs"));
    }
}
