using PromptFlowStudio.Services.Batch;
using PromptFlowStudio.Services.Render;
using PromptFlowStudio.Services.Storyboard;
using PromptFlowStudio.ViewModels;

namespace PromptFlowStudio.Tests;

/// <summary>
/// 🚀 원클릭 15초 제작 회귀 — 상단 입력이 비어 있고 컷에 사진 · 프롬프트 · 광고 문구가 있을 때
///   ① 렌더 후 PullFromProject(OnAfterRender) 가 Cut #1 사진을 지우지 않음(씬 미기록 → 소실 버그) ② 재구성 없이 3컷 전량 전송(Cut #1 참조 유지)
///   ③ 실제 비어 있지 않은 .mp4 합본 ④ 산출물 0개면 「완료」 대신 가드 문구 ⑤ 기준 이미지 → 빈 Cut #1 자동 결선.
/// </summary>
public partial class MultiCutTransitionModeTests
{
    [Fact]
    public async Task OneClick_PrepopulatedCuts_PreservesPhoto_EnqueuesAllCuts_StitchesRealMp4()
    {
        using var dir = new KeyframeDir();
        var photo = dir.Make("hq_photo.jpg");
        var project = new StoryboardProject { Title = "oneclick" };
        using var vm = new StoryboardViewModel(new StoryboardSequencerService());
        vm.AttachProject(project);
        string[] prompts = { "R&D headquarters exterior at blue hour, drone push-in", "engineers in clean lab, warm light", "logo reveal over skyline, calm finale" };
        string[] captions = { "혁신의 시작", "기술로 만드는 내일", "ANG — 함께 성장" };
        for (var i = 0; i < 3; i++) vm.Cuts.Add(new StoryboardCut { RawPrompt = prompts[i], Caption = captions[i], DurationSec = 5f });
        vm.SetCutReferenceImage(vm.Cuts[0], photo);
        var cut1 = vm.Cuts[0];

        vm.PullFromProject();   // OnAfterRender 재결선 — 이전: 씬 경로 null 로 Cut #1 사진 소실
        vm.PullFromProject();
        Assert.Same(cut1, vm.Cuts[0]);
        Assert.Equal(photo, vm.CutReferenceImage(vm.Cuts[0]));
        Assert.Equal(photo, project.Scenes[0].CutReferenceImagePath);

        var (photos, filled) = vm.AuthoredCutCounts();
        Assert.Equal((1, 3), (photos, filled));
        Assert.False(StoryboardQuickStart.NeedsCompose("", null, vm.Cuts.Count, 3, photos, filled));                 // 빈 상단 입력 — 그대로 전송
        Assert.False(StoryboardQuickStart.NeedsCompose("새 주제", "옛 주제", vm.Cuts.Count, 3, photos, filled));      // 사진 덱 보호
        Assert.False(StoryboardQuickStart.NeedsCompose("새 주제", null, vm.Cuts.Count, 3, 0, filled));                // 수동 덱 보호
        Assert.True(StoryboardQuickStart.NeedsCompose("새 주제", "옛 주제", vm.Cuts.Count, 3, 0, filled));            // 구성 덱 + 새 주제 → 재구성(기존 동작)
        Assert.True(StoryboardQuickStart.NeedsCompose("새 주제", null, 3, 3, 0, 0));                                   // 전 컷 공백 → 재구성
        Assert.Equal(captions, vm.Cuts.Select(c => c.Caption).ToArray());

        using var q = new RenderQueueService(TimeSpan.Zero, autoStart: false);
        Assert.Equal(3, vm.DispatchToRenderQueue(q, dropMissingReference: true));
        var g = vm.LastDispatchGroupId!;
        var snap = q.Snapshot();
        Assert.Equal(3, snap.Length);
        Assert.Equal(photo, snap[0].ReferenceImagePath);
        Assert.Equal(photo, vm.CutReferenceImage(vm.Cuts[0]));   // 전송 후에도 사진 유지

        Assert.Equal((3, 0, 0), StoryboardQuickStart.CountGroupOutputs(snap, g));
        Assert.Null(StoryboardQuickStart.StitchGuardMessage(3, 0, 0));   // 렌더 중 — 가드 대상 아님

        for (var i = 0; i < snap.Length; i++) snap[i].Status = BatchJobStatus.Completed;   // 엔진 출력 없음
        Assert.Equal((3, 3, 0), StoryboardQuickStart.CountGroupOutputs(snap, g));
        Assert.NotNull(StoryboardQuickStart.StitchGuardMessage(3, 3, 0));                  // 「3/3컷 병합 완료」 허위 보고 차단
        Assert.NotNull(StoryboardQuickStart.StitchGuardMessage(0, 0, 0));

        for (var i = 0; i < snap.Length; i++)
        {
            var clip = Path.Combine(dir.Root, "cut" + (i + 1).ToString(System.Globalization.CultureInfo.InvariantCulture) + ".mp4");
            File.WriteAllBytes(clip, new byte[2048]);
            snap[i].ResultPath = clip;   // 워커가 완료 시 기록하는 로컬 산출물 경로
        }
        Assert.Equal((3, 3, 3), StoryboardQuickStart.CountGroupOutputs(snap, g));
        Assert.Null(StoryboardQuickStart.StitchGuardMessage(3, 3, 3));
        Assert.True(StoryboardStitchService.TryCollectGroupCuts(snap, g, out var cuts));
        Assert.True(StoryboardQuickStart.ShouldAutoStitch(cuts, cuts.Length));

        var stitcher = new StoryboardStitchService(() => "ffmpeg.exe", (exe, args, ct) =>
        {
            File.WriteAllBytes(args[^1], new byte[4096]);
            return Task.FromResult(true);
        });
        var output = StoryboardStitchService.BuildOutputPath(dir.Root, DateTime.Now, StoryboardStitchService.TotalSeconds(cuts));
        var r = await stitcher.StitchAsync(cuts, output);
        Assert.True(r.Ok, r.Message);
        Assert.True(StoryboardQuickStart.IsRealOutput(r.OutputPath));
        Assert.EndsWith(".mp4", r.OutputPath, StringComparison.OrdinalIgnoreCase);
        Assert.False(StoryboardQuickStart.IsRealOutput(Path.Combine(dir.Root, "missing.mp4")));
    }

    [Fact]
    public void AnchorUpload_SyncsToEmptyCut1_KeepsExistingCut1Photo()
    {
        using var dir = new KeyframeDir();
        var anchor = dir.Make("hq_logo.png");
        var own = dir.Make("own.jpg");
        var project = new StoryboardProject();
        using var vm = new StoryboardViewModel(new StoryboardSequencerService());
        vm.AttachProject(project);
        Assert.False(vm.SyncAnchorToFirstCut(anchor));   // 컷 없음
        for (var i = 0; i < 3; i++) vm.Cuts.Add(new StoryboardCut { RawPrompt = "cut " + i, DurationSec = 5f });

        Assert.True(vm.SyncAnchorToFirstCut(anchor));
        Assert.Equal(anchor, vm.CutReferenceImage(vm.Cuts[0]));
        vm.PullFromProject();
        Assert.Equal(anchor, vm.CutReferenceImage(vm.Cuts[0]));   // 재결선 후에도 유지
        Assert.Null(vm.CutReferenceImage(vm.Cuts[1]));

        vm.SetCutReferenceImage(vm.Cuts[0], own);
        Assert.False(vm.SyncAnchorToFirstCut(anchor));            // 기존 Cut #1 사진 보존
        Assert.Equal(own, vm.CutReferenceImage(vm.Cuts[0]));
        vm.SetCutReferenceImage(vm.Cuts[0], null);
        vm.PullFromProject();
        Assert.Null(vm.CutReferenceImage(vm.Cuts[0]));            // 해제도 씬에 반영
        Assert.Null(project.Scenes[0].CutReferenceImagePath);
    }
}
