using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using PromptFlowStudio.Services.AI;
using PromptFlowStudio.Services.Render;
using PromptFlowStudio.ViewModels;
using Xunit;
using Xunit.Abstractions;

namespace PromptFlowStudio.Tests;

/// <summary>
/// 📸 포토 스토리 50차 — ♻ 프리뷰 캐시 예측 정합. 렌더 버튼 → 프로파일 단일 선택기(<see cref="PhotoStoryRenderProfile.For"/>)를
/// 렌더와 예측이 함께 쓰고, ViewModel 버튼별 예측(<see cref="PhotoStoryViewModel.PredictCachePlanAsync"/>) = 곧이은 같은 버튼 렌더의 컷 생성 · 재사용 수.
/// 칩(본 렌더 기준 <see cref="PhotoStoryViewModel.CachePlan"/>)의 상태는 건드리지 않는다.
/// </summary>
public sealed class PhotoStoryFiftiethPassTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "pfs_photostory_50th_" + Guid.NewGuid().ToString("N"));
    private readonly ITestOutputHelper _output;

    public PhotoStoryFiftiethPassTests(ITestOutputHelper output)
    {
        _output = output;
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    // ───────────── 공용 ─────────────

    private string Media(string name)
    {
        var p = Path.Combine(_dir, name);
        File.WriteAllText(p, "media-" + name);
        return p;
    }

    private static bool IsClip(string[] a) => Path.GetFileName(a[^1]).StartsWith("photo_", StringComparison.Ordinal);

    /// <summary>가짜 실행기 — 출력 자리에 표식 파일만 쓰고, 컷 렌더(photo_*) 수를 센다(clips[0]).</summary>
    private static FfmpegRunner Counter(int[] clips) => (_, args, _) =>
    {
        var a = args.ToArray();
        if (IsClip(a)) Interlocked.Increment(ref clips[0]);
        File.WriteAllText(a[^1], "out-" + Guid.NewGuid().ToString("N"));
        return Task.FromResult(true);
    };

    private static readonly Regex Reused = new(@"♻ 컷 캐시 (\d+)컷 재사용", RegexOptions.CultureInvariant);

    /// <summary>렌더 결과 문구의 컷 캐시 재사용 수(문구 없음 = 0).</summary>
    private static int ReusedCuts(PhotoStoryResult r)
        => Reused.Match(r.Message) is { Success: true } m ? int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) : 0;

    private (PhotoStoryViewModel Vm, PhotoStoryService Svc, int[] Clips) NewVm(string tag, int cuts, bool fast)
    {
        var clips = new int[1];
        var runner = Counter(clips);
        var svc = new PhotoStoryService(() => "ffmpeg", runner, PhotoStoryTwentyNinthPassTests.Stitcher(runner)) { CutCacheDir = Path.Combine(_dir, tag + "_cache") };
        var vm = new PhotoStoryViewModel(svc, null, static _ => Task.FromResult<TransitionSfxClip?>(null));
        var paths = new string[cuts];
        for (var i = 0; i < cuts; i++) paths[i] = Media(tag + "_" + i.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".jpg");
        Assert.Equal(cuts, vm.AddPhotos(paths));
        vm.Project.AutoColorHarmonize = false;
        vm.Project.BrandOutro = false;
        vm.Project.FastCutRender = fast;
        vm.NotifyOptionsChanged();
        return (vm, svc, clips);
    }

    private static string Plan(PhotoStoryCachePlan? p)
        => p is not { } v ? "null" : v.Hits.ToString(System.Globalization.CultureInfo.InvariantCulture) + "/" + v.Misses.ToString(System.Globalization.CultureInfo.InvariantCulture)
                                     + " u" + v.Unknown.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static string Root
    {
        get
        {
            var d = new DirectoryInfo(AppContext.BaseDirectory);
            while (d is not null && !File.Exists(Path.Combine(d.FullName, "CLAUDE.md"))) d = d.Parent;
            Assert.True(d is not null, "레포 루트(CLAUDE.md)를 찾을 수 없습니다.");
            return d!.FullName;
        }
    }

    // ───────────── 1. 선택기(순수) ─────────────

    [Fact]
    public void RenderProfileFor_PreviewIsAlwaysPreview_MasterFollowsFastToggle()
    {
        var p = new PhotoStoryProject { FastCutRender = false };
        Assert.Same(PhotoStoryRenderProfile.Preview, PhotoStoryRenderProfile.For(p, preview: true));
        Assert.Same(PhotoStoryRenderProfile.Master, PhotoStoryRenderProfile.For(p, preview: false));
        p.FastCutRender = true;
        Assert.Same(PhotoStoryRenderProfile.Preview, PhotoStoryRenderProfile.For(p, preview: true));   // ⚡ 프리뷰는 고속 토글과 무관
        Assert.Same(PhotoStoryRenderProfile.Fast, PhotoStoryRenderProfile.For(p, preview: false));
        Assert.Same(PhotoStoryRenderProfile.MasterFor(p), PhotoStoryRenderProfile.For(p, preview: false));
        Assert.Throws<ArgumentNullException>(() => PhotoStoryRenderProfile.For(null!, preview: true));
    }

    // ───────────── 2. 버튼별 예측 = 같은 버튼 렌더 ─────────────

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ViewModel_PreviewPrediction_EqualsPreviewRender_WhereMasterChipWouldMispredict(bool fast)
    {
        var tag = fast ? "pf" : "pm";
        var (vm, svc, clips) = NewVm(tag, 3, fast);
        using (vm)
        {
            var master = await vm.RenderAsync(Path.Combine(_dir, tag + "1", "full.mp4"));
            Assert.True(master!.Ok, master.Message);
            var chip = await vm.RefreshCachePlanAsync();                         // 칩 = 🚀 본 렌더 기준
            var masterPlan = await vm.PredictCachePlanAsync(preview: false);
            var direct = await svc.PredictCutCacheAsync(vm.Project, fast ? PhotoStoryRenderProfile.Fast : PhotoStoryRenderProfile.Master);
            var cold = await vm.PredictCachePlanAsync(preview: true);
            _output.WriteLine("fast=" + fast + " master clips=" + Volatile.Read(ref clips[0]) + " reused=" + ReusedCuts(master) + " chip=" + Plan(chip) + " masterPlan=" + Plan(masterPlan) + " direct=" + Plan(direct) + " previewCold=" + Plan(cold));
            Assert.True(chip.HasValue && masterPlan.HasValue && cold.HasValue);
            Assert.Equal(chip, masterPlan);                                       // 버튼별 예측(본 렌더) = 칩
            Assert.Equal(direct, masterPlan!.Value);                              // 고속 토글을 따른 본 렌더 프로파일
            var c = chip!.Value;
            var k = cold!.Value;
            Assert.Equal(c.Total, c.Hits);                                        // 본 렌더 직후 = 본 렌더 컷 전부 적중
            Assert.Equal(0, k.Unknown);

            Volatile.Write(ref clips[0], 0);
            var pv = await vm.RenderPreviewAsync(Path.Combine(_dir, tag + "2", "a_preview.mp4"));
            Assert.True(pv!.Ok, pv.Message);
            var coldRuns = Volatile.Read(ref clips[0]);
            _output.WriteLine("preview#1 clips=" + coldRuns + " reused=" + ReusedCuts(pv) + " msg=" + pv.Message.Replace('\n', ' '));
            Assert.Equal(k.Misses, coldRuns);                                     // ⚡ 예측 재렌더 = 실제 컷 생성
            Assert.Equal(k.Hits, ReusedCuts(pv));
            Assert.Equal(3, coldRuns);                                            // 첫 측정 실행 값(fast 무관 3/3)
            Assert.NotEqual(c.Hits, ReusedCuts(pv));                              // 45차 r5 모양 — 칩(본 렌더) 수치는 프리뷰에 맞지 않는다

            var warm = await vm.PredictCachePlanAsync(preview: true);
            Volatile.Write(ref clips[0], 0);
            var pv2 = await vm.RenderPreviewAsync(Path.Combine(_dir, tag + "3", "a_preview.mp4"));
            Assert.True(pv2!.Ok, pv2.Message);
            var warmRuns = Volatile.Read(ref clips[0]);
            _output.WriteLine("previewWarm=" + Plan(warm) + " preview#2 clips=" + warmRuns + " reused=" + ReusedCuts(pv2));
            Assert.True(warm.HasValue);
            var w = warm!.Value;
            Assert.Equal(0, w.Unknown);
            Assert.Equal(w.Misses, warmRuns);
            Assert.Equal(w.Hits, ReusedCuts(pv2));
            Assert.Equal((0, 3), (warmRuns, ReusedCuts(pv2)));                    // 첫 측정 실행 값(같은 구성 프리뷰 = 전부 재사용)

            var masterAfter = await vm.PredictCachePlanAsync(preview: false);    // 프리뷰 캐시 항목은 본 렌더 예측을 흔들지 않는다
            _output.WriteLine("masterAfter=" + Plan(masterAfter));
            Assert.Equal(masterPlan, masterAfter);
        }
    }

    // ───────────── 3. 칩 상태 불변 · 예외 격리 ─────────────

    [Fact]
    public async Task ViewModel_PredictCachePlan_LeavesChipStateAlone_CancelAndDisposeReturnNull()
    {
        var (vm, _, _) = NewVm("st", 2, fast: true);
        var chip = await vm.RefreshCachePlanAsync();
        Assert.True(chip.HasValue);
        Assert.Equal(PhotoStoryCachePlanState.Ready, vm.CachePlanState);
        var summary = vm.CachePlanSummary;
        var changed = 0;
        vm.Changed += () => Interlocked.Increment(ref changed);

        var preview = await vm.PredictCachePlanAsync(preview: true);
        var master = await vm.PredictCachePlanAsync(preview: false);
        _output.WriteLine("chip=" + Plan(chip) + " preview=" + Plan(preview) + " master=" + Plan(master) + " summary=" + summary + " changed=" + Volatile.Read(ref changed));
        Assert.True(preview.HasValue && master.HasValue);
        Assert.Equal(chip, vm.CachePlan);                                         // 칩 값 · 상태 · 문구 그대로
        Assert.Equal(PhotoStoryCachePlanState.Ready, vm.CachePlanState);
        Assert.Equal(summary, vm.CachePlanSummary);
        Assert.Equal(0, Volatile.Read(ref changed));                             // 칩 다시 그림 없음

        using (var cts = new CancellationTokenSource())
        {
            cts.Cancel();
            Assert.Null(await vm.PredictCachePlanAsync(preview: true, cts.Token)); // 취소 = null(예외 없음)
        }
        vm.Dispose();
        Assert.Null(await vm.PredictCachePlanAsync(preview: true));               // 해제 = null
        Assert.Null(await vm.PredictCachePlanAsync(preview: false));
    }

    // ───────────── 4. 결선(소스 가드) ─────────────

    [Fact]
    public void Wiring_RenderButtonsAndPredictionsShareOneSelector_ChipLabelledMaster_HarnessUsesViewModel()
    {
        var vm = File.ReadAllText(Path.Combine(Root, "PromptFlowStudio", "ViewModels", "PhotoStoryViewModel.cs"));
        Assert.Contains("RenderCoreAsync(outputPath, PhotoStoryRenderProfile.For(Project, preview: false))", vm);
        Assert.Contains("RenderCoreAsync(outputPath, PhotoStoryRenderProfile.For(Project, preview: true))", vm);
        Assert.Contains("PredictCutCacheAsync(project, PhotoStoryRenderProfile.For(project, preview: false), cts.Token)", vm);
        Assert.Contains("PredictCutCacheAsync(project, PhotoStoryRenderProfile.For(project, preview), ct)", vm);
        Assert.DoesNotContain("PhotoStoryRenderProfile.MasterFor(", vm);         // 버튼 → 프로파일 선택은 For 하나
        Assert.DoesNotContain("RenderCoreAsync(outputPath, PhotoStoryRenderProfile.Preview)", vm);

        var page = File.ReadAllText(Path.Combine(Root, "PromptFlowStudio", "Blazor", "Pages", "PhotoStory.razor"));
        Assert.Contains("♻ 본 렌더 예측 · ", page);
        Assert.DoesNotContain("♻ 다음 렌더 예측 · ", page);

        var harness = File.ReadAllText(Path.Combine(Root, "PromptFlowStudio.Tests", "PhotoStoryPromptEvalRealFfmpegTests.cs"));
        Assert.Contains("await vm.PredictCachePlanAsync(preview: true)", harness);
        Assert.Contains("Assert.Equal(plan.Value.Misses, Volatile.Read(ref cutRuns));", harness);
        Assert.DoesNotContain("service.PredictCutCacheAsync(PhotoStoryComposer.RestoreSnapshot(", harness);
    }
}
