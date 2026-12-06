using Microsoft.Extensions.DependencyInjection;
using PromptFlowStudio.Services.Commercial;
using PromptFlowStudio.Services.Live;
using PromptFlowStudio.Services.Render;
using PromptFlowStudio.Services.Ui;
using PromptFlowStudio.ViewModels;

namespace PromptFlowStudio.Tests;

/// <summary>
/// Phase 2 Step 2.5 — ⏹️ 24/7 페이지 이탈 자동 중지 토글 · 💾 커머셜 브랜드 프리셋 · 🌗 로그인 배경 오버레이 + 자율 감사 수정 회귀 잠금.
/// </summary>
[Trait("Category", "FastUnit")]
public class FinalPolishLiveCommercialLoginTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pfs_final_" + Guid.NewGuid().ToString("N"));
    private string PresetPath => Path.Combine(_dir, "cfg", CommercialBrandService.PresetFileName);
    private string LoginStore => Path.Combine(_dir, "cfg", LoginBackgroundService.FileName);
    private string MediaRoot => Path.Combine(_dir, "media");

    public FinalPolishLiveCommercialLoginTests() => Directory.CreateDirectory(MediaRoot);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private LoginBackgroundService NewLogin() => new(LoginStore, MediaRoot, p => "https://media.test/" + Path.GetFileName(p));

    private static string RepoRoot()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "PromptFlowStudio", "PromptFlowStudio.csproj"))) return d.FullName;
        throw new DirectoryNotFoundException("레포 루트");
    }

    private static string Src(params string[] parts) => RepoSourceSnapshot.Read(Path.Combine(RepoRoot(), Path.Combine(parts)));

    private static string WriteMp4(string path, int size = 32 * 1024)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var bytes = new byte[size];
        bytes[3] = 0x18; bytes[4] = (byte)'f'; bytes[5] = (byte)'t'; bytes[6] = (byte)'y'; bytes[7] = (byte)'p';
        File.WriteAllBytes(path, bytes);
        return path;
    }

    // ── A. ⏹️ 페이지 이탈 자동 중지 ──

    [Fact]
    public void Live_StopOnLeave_DefaultOn_StopsLoopAndDisposesTimer()
    {
        using var q = new RenderQueueService(TimeSpan.Zero, autoStart: false);
        using var vm = new LiveStudioViewModel(new LiveStudioHostService(), q) { ProductName = "P" };
        Assert.True(vm.StopOnLeave);
        Assert.True(vm.StartLiveStream());

        Assert.True(vm.OnPageLeave());
        Assert.False(vm.IsLiveStreaming);
        Assert.False(vm.IsRunningInBackground);
        Assert.Contains("자동 중지", vm.StatusMessage);

        var ticks = vm.TickCount;
        vm.OnTick(new object());   // 중지 후 어떤 틱도 진행 안 됨
        Assert.Equal(ticks, vm.TickCount);
        Assert.False(vm.OnPageLeave());   // 멱등
    }

    [Fact]
    public void Live_StopOnLeaveOff_KeepsRunningInBackground_AndReentryClearsBadge()
    {
        using var q = new RenderQueueService(TimeSpan.Zero, autoStart: false);
        using var vm = new LiveStudioViewModel(new LiveStudioHostService(), q) { ProductName = "P", StopOnLeave = false };
        Assert.True(vm.StartLiveStream());

        Assert.False(vm.OnPageLeave());
        Assert.True(vm.IsLiveStreaming);
        Assert.True(vm.IsRunningInBackground);

        vm.OnPageEnter();
        Assert.False(vm.IsRunningInBackground);
        Assert.True(vm.IsLiveStreaming);
        Assert.True(vm.StopLiveStream());
    }

    [Fact]
    public void Live_PageLeave_WhenNotLive_OrDisposed_IsNoOp()
    {
        using var q = new RenderQueueService(TimeSpan.Zero, autoStart: false);
        var vm = new LiveStudioViewModel(new LiveStudioHostService(), q) { ProductName = "P" };
        Assert.False(vm.OnPageLeave());
        vm.StartLiveStream();
        vm.Dispose();
        Assert.False(vm.OnPageLeave());
        Assert.False(vm.StartLiveStream());
    }

    [Fact]
    public void Live_ConcurrentLeaveAndToggle_NeverLeavesLoopRunningAfterLeave()
    {
        using var q = new RenderQueueService(TimeSpan.Zero, autoStart: false);
        using var vm = new LiveStudioViewModel(new LiveStudioHostService(), q) { ProductName = "P" };
        vm.BuildPitchSequence();
        for (var i = 0; i < 50; i++)
        {
            vm.StartLiveStream();
            Parallel.Invoke(() => vm.OnPageLeave(), () => vm.StopLiveStream(), () => vm.OnPageLeave());
            Assert.False(vm.IsLiveStreaming);
        }
    }

    // ── B. 💾 브랜드 프리셋 ──

    [Fact]
    public void Preset_SaveLoadDelete_RoundTripsAcrossInstances()
    {
        var svc = new CommercialBrandService(PresetPath);
        using var q = new RenderQueueService(TimeSpan.Zero, autoStart: false);
        var vm = new CommercialStudioViewModel(svc, q)
        {
            BrandName = "Lumiere",
            ProductConcept = "sunscreen bottle",
            ProductColorMaterial = "matte white ceramic",
            LightingTone = "soft warm daylight",
            CtaText = "Shop now",
            PrimaryColorHex = "#abc",
            PresetNameInput = "  Summer   Campaign ",
        };
        Assert.True(vm.SaveCurrentAsPreset());
        Assert.Equal("Summer Campaign", vm.ActivePresetName);
        Assert.True(File.Exists(PresetPath));

        var vm2 = new CommercialStudioViewModel(new CommercialBrandService(PresetPath), q);
        Assert.Single(vm2.Presets);
        Assert.True(vm2.LoadPreset("summer campaign"));
        Assert.Equal("Lumiere", vm2.BrandName);
        Assert.Equal("sunscreen bottle", vm2.ProductConcept);
        Assert.Equal("matte white ceramic", vm2.ProductColorMaterial);
        Assert.Equal("soft warm daylight", vm2.LightingTone);
        Assert.Equal("Shop now", vm2.CtaText);
        Assert.Equal("#AABBCC", vm2.PrimaryColorHex);

        Assert.True(vm2.DeletePreset("Summer Campaign"));
        Assert.Null(vm2.ActivePresetName);
        Assert.Empty(new CommercialBrandService(PresetPath).ListPresets());
        Assert.False(vm2.LoadPreset("Summer Campaign"));
    }

    [Fact]
    public void Preset_SameName_Overwrites_AndNameFallsBackToBrand()
    {
        var svc = new CommercialBrandService(PresetPath);
        using var q = new RenderQueueService(TimeSpan.Zero, autoStart: false);
        var vm = new CommercialStudioViewModel(svc, q) { BrandName = "Acme", ProductConcept = "v1" };
        Assert.True(vm.SaveCurrentAsPreset());
        vm.ProductConcept = "v2";
        Assert.True(vm.SaveCurrentAsPreset("ACME"));
        var list = svc.ListPresets();
        Assert.Single(list);
        Assert.Equal("v2", list[0].ProductConcept);
    }

    [Fact]
    public void Preset_RejectsEmptyProfile_EmptyName_AndEnforcesCap()
    {
        var svc = new CommercialBrandService(PresetPath);
        using var q = new RenderQueueService(TimeSpan.Zero, autoStart: false);
        Assert.False(new CommercialStudioViewModel(svc, q).SaveCurrentAsPreset("x"));   // 빈 프로필
        Assert.False(svc.SavePreset(new CommercialBrandPreset(" \t\n ", "B", "", "", "", "", "", DateTime.UtcNow)).Ok);

        for (var i = 0; i < CommercialBrandService.MaxPresets; i++)
            Assert.True(svc.SavePreset(new CommercialBrandPreset("p" + i.ToString(System.Globalization.CultureInfo.InvariantCulture), "B", "", "", "", "", "", DateTime.UtcNow)).Ok);
        Assert.False(svc.SavePreset(new CommercialBrandPreset("overflow", "B", "", "", "", "", "", DateTime.UtcNow)).Ok);
        Assert.True(svc.SavePreset(new CommercialBrandPreset("p0", "B2", "", "", "", "", "", DateTime.UtcNow)).Ok);   // 덮어쓰기는 상한 무관
    }

    [Fact]
    public void Preset_NameNormalization_StripsControlChars_AndClampsLength()
    {
        Assert.Null(CommercialBrandService.NormalizePresetName("   "));
        Assert.Equal("a b", CommercialBrandService.NormalizePresetName("a\u0001  \t b"));
        Assert.Equal(CommercialBrandService.MaxPresetNameLength, CommercialBrandService.NormalizePresetName(new string('x', 200))!.Length);
    }

    [Fact]
    public void Preset_CorruptFile_IsPreservedAsBackup_AndAtomicWriteLeavesNoTemp()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(PresetPath)!);
        File.WriteAllText(PresetPath, "{ not json");
        var svc = new CommercialBrandService(PresetPath);
        Assert.Empty(svc.ListPresets());
        Assert.True(File.Exists(PresetPath + ".corrupt"));
        Assert.Equal("{ not json", File.ReadAllText(PresetPath + ".corrupt"));

        Assert.True(svc.SavePreset(new CommercialBrandPreset("ok", "B", "", "", "", "", "", DateTime.UtcNow)).Ok);
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(PresetPath)!, "*.tmp"));
        Assert.Single(new CommercialBrandService(PresetPath).ListPresets());
    }

    [Fact]
    public void Preset_DefaultPath_IsLocalAppData()
    {
        var p = new CommercialBrandService().PresetStorePath;
        Assert.EndsWith(Path.Combine("PromptFlowStudio", CommercialBrandService.PresetFileName), p);
        Assert.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), p);
    }

    [Fact]
    public void Preset_ServiceStillResolvesFromDi_WithParameterlessRegistration()
    {
        using var sp = new ServiceCollection()
            .AddSingleton<CommercialBrandService>()
            .BuildServiceProvider();
        var svc = sp.GetRequiredService<CommercialBrandService>();
        Assert.EndsWith(CommercialBrandService.PresetFileName, svc.PresetStorePath);
    }

    // ── C. 🌗 로그인 오버레이 ──

    [Fact]
    public void Overlay_DefaultsTo55_ClampsAndPersistsAcrossInstances()
    {
        var s = NewLogin();
        Assert.Equal(LoginBackgroundService.DefaultOverlayPercent, s.OverlayOpacityPercent);
        Assert.Equal("0.55", s.OverlayOpacityCss);

        Assert.True(s.SetOverlayOpacity(5));
        Assert.Equal(20, s.OverlayOpacityPercent);
        Assert.True(s.SetOverlayOpacity(500));
        Assert.Equal(85, s.OverlayOpacityPercent);
        Assert.True(s.SetOverlayOpacity(70));

        Assert.Equal(70, NewLogin().OverlayOpacityPercent);
        Assert.Equal("0.70", NewLogin().OverlayOpacityCss);
    }

    [Fact]
    public void Overlay_HandEditedOutOfRange_IsClampedOnLoad()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(LoginStore)!);
        File.WriteAllText(LoginStore, "{\"Path\":null,\"OverlayPercent\":99}");
        Assert.Equal(85, NewLogin().OverlayOpacityPercent);
        File.WriteAllText(LoginStore, "{\"Path\":null}");
        Assert.Equal(55, NewLogin().OverlayOpacityPercent);   // 구버전 파일 → 기본값
    }

    [Fact]
    public async Task Overlay_SurvivesVideoSaveAndReset_AndVideoSurvivesOverlayChange()
    {
        var s = NewLogin();
        Assert.True(s.SetOverlayOpacity(40));
        var clip = WriteMp4(Path.Combine(MediaRoot, "a_15s.mp4"));
        Assert.True((await s.SetAsync(clip)).Ok);
        Assert.Equal(40, s.OverlayOpacityPercent);

        Assert.True(s.SetOverlayOpacity(65));
        var r = NewLogin();
        Assert.True(r.Resolve().IsCustom);
        Assert.Equal(65, r.OverlayOpacityPercent);

        Assert.True(r.Reset().Ok);
        Assert.Equal(65, NewLogin().OverlayOpacityPercent);
    }

    [Fact]
    public async Task LoginBg_CancelledCopy_LeavesNoPartFile()
    {
        var outside = WriteMp4(Path.Combine(_dir, "outside", "big.mp4"), 4 * 1024 * 1024);
        var s = NewLogin();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var r = await s.SetAsync(outside, cts.Token);
        Assert.False(r.Ok);
        Assert.Null(s.ConfiguredPath);
        if (Directory.Exists(s.BrandingDir)) Assert.Empty(Directory.GetFiles(s.BrandingDir, "*.part"));
    }

    // ── 결선(소스 마커) ──

    [Fact]
    public void Wiring_ToggleSliderPresetsAndDiParity()
    {
        var live = Src("PromptFlowStudio", "Blazor", "Pages", "LiveStreamingStudio.razor");
        Assert.Contains("⏹️ 페이지 이탈 시 가상 송출 자동 중지", live);
        Assert.Contains("@bind=\"Vm.StopOnLeave\"", live);
        Assert.Contains("Vm.OnPageLeave();", live);

        var settings = Src("PromptFlowStudio", "Blazor", "Pages", "Settings.razor");
        Assert.Contains("data-login-bg-overlay-slider=\"1\"", settings);
        Assert.Contains("@oninput=\"OnLoginBgOverlayInput\"", settings);
        Assert.Contains("LoginBg.SetOverlayOpacity(", settings);

        var login = Src("PromptFlowStudio", "Blazor", "Pages", "Login.razor");
        Assert.Contains("style=\"opacity:@(_bgOverlayCss)\"", login);
        Assert.Contains("LoginBg.OverlayOpacityCss", login);

        var studio = Src("PromptFlowStudio", "Blazor", "Pages", "CommercialBrandStudio.razor");
        Assert.Contains("data-brand-preset-save=\"1\"", studio);
        Assert.Contains("LoadPreset(bpName)", studio);

        Assert.Contains("AddSingleton<PromptFlowStudio.Services.Commercial.CommercialBrandService>()", Src("PromptFlowStudio", "MainForm.cs"));
        Assert.Contains("AddSingleton<PromptFlowStudio.Services.Commercial.CommercialBrandService>()", Src("PromptFlowStudio.Mobile", "MauiProgram.cs"));
    }
}
