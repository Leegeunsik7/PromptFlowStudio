using PromptFlowStudio.Services.Commercial;
using PromptFlowStudio.Services.Prompt;
using PromptFlowStudio.Services.Render;
using PromptFlowStudio.ViewModels;

namespace PromptFlowStudio.Tests;

/// <summary>🎭 Phase 6.2 — 캐릭터 & 시리즈 시드 뱅크: 저장/로드/삭제 · 20 슬롯 상한 · 원자 영속 + .corrupt 복구 · 참조 이미지 보존/부재 폴백 · 크로스 스튜디오 주입.</summary>
public partial class WorkspaceCompactAndSingleQcSelfHealTests
{
    private string VaultPath => Path.Combine(_dir, "vault", CharacterSeedVaultService.FileName);

    private string WriteImage(string name)
    {
        var p = Path.Combine(_dir, name);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        File.WriteAllBytes(p, new byte[] { 0x89, 0x50, 0x4E, 0x47, 1, 2, 3, 4 });
        return p;
    }

    [Fact]
    public void Vault_SaveLoadDelete_RoundTrips_AndOverwritesSameName()
    {
        var vault = new CharacterSeedVaultService(VaultPath);
        var changed = 0;
        vault.Changed += () => changed++;

        var r = vault.Save("하린", "toddler girl, yellow raincoat, red boots", "soft overcast light, 35mm", 4242, null);
        Assert.True(r.Ok);
        var slot = Assert.IsType<CharacterSeedSlot>(r.Slot);
        Assert.Equal(4242, slot.PinnedSeed);
        Assert.Equal("toddler girl, yellow raincoat, red boots, soft overcast light, 35mm", slot.ComposedAnchor);

        var again = vault.Save("하린", "toddler girl, blue raincoat", null, 0, null);   // 동일 이름 → 덮어쓰기(Id 유지) · 0 시드 → null
        Assert.True(again.Ok);
        Assert.Equal(slot.Id, again.Slot!.Id);
        Assert.Null(again.Slot.PinnedSeed);

        var reloaded = new CharacterSeedVaultService(VaultPath).GetAll();   // 새 인스턴스 = 디스크 재로드
        var only = Assert.Single(reloaded);
        Assert.Equal("toddler girl, blue raincoat", only.SubjectAppearanceAnchor);
        Assert.Equal("", only.StyleMoodCue);

        Assert.True(vault.Delete(slot.Id));
        Assert.False(vault.Delete(slot.Id));
        Assert.Empty(new CharacterSeedVaultService(VaultPath).GetAll());
        Assert.Equal(3, changed);
        Assert.False(File.Exists(VaultPath + ".tmp"));   // 원자 교체 후 임시 파일 잔존 없음

        Assert.False(vault.Save("  ", "x").Ok);       // 빈 이름 거부
        Assert.False(vault.Save("빈 앵커", "\t\r\n").Ok);   // 제어문자만 → 빈 앵커 거부
    }

    [Fact]
    public void Vault_CapsAt20Slots_RejectsNew_ButAllowsOverwrite()
    {
        var vault = new CharacterSeedVaultService(VaultPath);
        for (var i = 0; i < CharacterSeedVaultService.MaxSlots; i++)
            Assert.True(vault.Save("slot" + i.ToString(System.Globalization.CultureInfo.InvariantCulture), "anchor " + i.ToString(System.Globalization.CultureInfo.InvariantCulture)).Ok);

        var over = vault.Save("slot-21", "one too many");
        Assert.False(over.Ok);
        Assert.Contains("20", over.Message, StringComparison.Ordinal);
        Assert.Equal(20, vault.GetAll().Count);
        Assert.True(vault.Save("SLOT3", "renamed anchor").Ok);   // 대소문자 무시 덮어쓰기는 허용
        Assert.Equal(20, new CharacterSeedVaultService(VaultPath).GetAll().Count);
    }

    [Fact]
    public void Vault_CorruptFile_IsBackedUpAsCorrupt_AndRecoversEmpty()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(VaultPath)!);
        File.WriteAllText(VaultPath, "{ not json [[[");
        var vault = new CharacterSeedVaultService(VaultPath);

        Assert.Empty(vault.GetAll());
        Assert.True(File.Exists(VaultPath + ".corrupt"));
        Assert.Equal("{ not json [[[", File.ReadAllText(VaultPath + ".corrupt"));
        Assert.True(vault.Save("복구", "recovered anchor").Ok);
        Assert.Single(new CharacterSeedVaultService(VaultPath).GetAll());
        Assert.Equal("{ not json [[[", File.ReadAllText(VaultPath + ".corrupt"));   // 백업은 저장 후에도 보존
    }

    [Fact]
    public void Vault_SanitizesControlChars_AndCapsLengths()
    {
        var vault = new CharacterSeedVaultService(VaultPath);
        var r = vault.Save("Ha\u0000rin\r\n  Kim\u200B" + new string('x', 80), "red\tboots\u0007\n\nyellow  coat" + new string('a', 600), new string('c', 500));
        Assert.True(r.Ok);
        var s = r.Slot!;
        Assert.StartsWith("Ha rin Kim", s.Name, StringComparison.Ordinal);
        Assert.True(s.Name.Length <= CharacterSeedVaultService.MaxNameLength);
        Assert.StartsWith("red boots yellow coat", s.SubjectAppearanceAnchor, StringComparison.Ordinal);
        Assert.Equal(CharacterSeedVaultService.MaxAnchorLength, s.SubjectAppearanceAnchor.Length);
        Assert.Equal(CharacterSeedVaultService.MaxCueLength, s.StyleMoodCue.Length);
        for (var i = 0; i < s.Name.Length; i++) Assert.False(char.IsControl(s.Name[i]));

        Assert.Equal(123, CharacterSeedVaultService.ToPinnedSeed(123L));
        Assert.Null(CharacterSeedVaultService.ToPinnedSeed((long)int.MaxValue + 5));   // 접지 않고 제외(재현성)
        Assert.Null(CharacterSeedVaultService.ToPinnedSeed(null));
        Assert.Null(CharacterSeedVaultService.ToPinnedSeed(-1));
    }

    [Fact]
    public void Vault_CopiesVolatileFirstFrame_IntoVaultRefs_AndCacheCleanerProtectsIt()
    {
        var vault = new CharacterSeedVaultService(VaultPath);
        var temp = WriteImage(Path.Combine("_uploads", "firstframe_abc.png"));
        var r = vault.Save("포트레이트", "girl, red scarf", null, 7, temp);
        var refPath = Assert.IsType<string>(r.Slot!.ReferenceImagePath);
        Assert.True(vault.IsVaultOwned(refPath));
        Assert.Contains(CharacterSeedVaultService.RefsFolderName, refPath, StringComparison.Ordinal);

        File.Delete(temp);   // 임시 첫 프레임 정리(미리보기 교체/RenderCacheCleaner)
        Assert.True(File.Exists(refPath));
        Assert.False(RenderCacheCleaner.IsPrunable(new FileInfo(refPath)));   // 메타 없어도 LRU Prune 대상 아님
        Assert.True(RenderCacheCleaner.IsVaultReference(refPath));
        Assert.False(RenderCacheCleaner.IsVaultReference(Path.Combine(_dir, "my_vault_refs_backup", "a.png")));   // 세그먼트 정확 일치만

        // 작업 사본 — 작업실 ClearImage 가 사본을 지워도 볼트 원본 유지
        var work = CharacterSeedVaultService.StageWorkingCopy(refPath, Path.Combine(_dir, "_uploads"));
        Assert.NotNull(work);
        File.Delete(work!);
        Assert.True(File.Exists(refPath));

        // 이미지 교체 → 이전 볼트 사본 정리, 삭제 → 볼트 사본 정리 · 사용자 원본은 절대 삭제하지 않음
        var user = WriteImage("user_photo.jpg");
        var replaced = vault.Save("포트레이트", "girl, red scarf", null, 7, user).Slot!;
        Assert.False(File.Exists(refPath));
        Assert.True(File.Exists(replaced.ReferenceImagePath));
        Assert.True(vault.Delete(replaced.Id));
        Assert.False(File.Exists(replaced.ReferenceImagePath));
        Assert.True(File.Exists(user));

        var bad = vault.Save("gif", "anchor", null, null, WriteImage("anim.gif"));   // 형식 불가 → 이미지 없이 저장
        Assert.True(bad.Ok);
        Assert.Null(bad.Slot!.ReferenceImagePath);
        Assert.Contains("참조 이미지 제외", bad.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Vault_MissingReferenceImage_FallsBackGracefully()
    {
        var vault = new CharacterSeedVaultService(VaultPath);
        var slot = vault.Save("유실", "boy, green cap", "golden hour", 99, WriteImage("p.png")).Slot!;
        File.Delete(slot.ReferenceImagePath!);   // 사용자가 볼트 폴더를 정리/이동

        var app = CharacterSeedVaultService.Resolve(new CharacterSeedVaultService(VaultPath).Find(slot.Id)!);
        Assert.True(app.ReferenceMissing);
        Assert.Null(app.ReferenceImagePath);
        Assert.Equal(99, app.Seed);
        Assert.Equal("boy, green cap, golden hour", app.Anchor);
        Assert.Null(CharacterSeedVaultService.StageWorkingCopy(slot.ReferenceImagePath, Path.Combine(_dir, "_uploads")));
        Assert.Null(CharacterSeedVaultService.StageWorkingCopy(null, _dir));
    }

    [Fact]
    public void Vault_InjectAnchor_IsIdempotent_ReplacesPreviousSlot_AndRespectsLimit()
    {
        const string a1 = "girl, yellow raincoat";
        const string a2 = "boy, green cap";
        var p1 = CharacterSeedVaultService.InjectAnchor("jumping in puddles", a1);
        Assert.Equal("girl, yellow raincoat, jumping in puddles", p1);
        Assert.Equal(p1, CharacterSeedVaultService.InjectAnchor(p1, a1, a1));   // 재적용 누적 없음
        Assert.Equal("boy, green cap, jumping in puddles", CharacterSeedVaultService.InjectAnchor(p1, a2, a1));   // 슬롯 교체
        Assert.Equal(a2, CharacterSeedVaultService.InjectAnchor("", a2));
        var big = CharacterSeedVaultService.InjectAnchor(new string('z', 900), a1);
        Assert.True(big.Length <= PromptSynthesizerService.MaxCharacterLimit);
        Assert.StartsWith(a1, big, StringComparison.Ordinal);
    }

    [Fact]
    public void Vault_CrossStudio_InjectsIntoStoryboardAndCommercial()
    {
        var app = new CharacterSlotApplication("하린", "toddler girl, yellow raincoat, soft overcast", "soft overcast", 777, @"C:\v\ref.png", false);

        using var sb = new StoryboardViewModel(new PromptFlowStudio.Services.Storyboard.StoryboardSequencerService()) { SubjectIdentity = "old hero" };
        sb.ReceiveGeneratedScript("She wakes up.\nShe walks to the park.\nShe jumps.\nShe waves goodbye.");
        sb.Cuts[2].SubjectIdentity = "custom cut anchor";   // 사용자 개별 수정 컷
        Assert.True(sb.ApplyCharacterSlot(app));
        Assert.Equal(app.Anchor, sb.SubjectIdentity);
        Assert.Equal(777L, sb.MasterSeed);
        Assert.Equal("하린", sb.AppliedCharacterSlot);
        var jobs = sb.BuildRenderJobs();
        Assert.Equal(app.Anchor, jobs[0].SubjectAnchor);   // 1번 컷 낡은 앵커가 공유 앵커를 가리지 않음
        Assert.Equal(777L, jobs[0].Seed);
        Assert.Equal(778L, jobs[1].Seed);
        Assert.False(sb.ApplyCharacterSlot(app with { Anchor = " " }));

        // 공유 앵커 직접 편집 — 직전 공유 앵커를 들고 있던 컷도 동기화
        using var sb2 = new StoryboardViewModel(new PromptFlowStudio.Services.Storyboard.StoryboardSequencerService());
        sb2.ReceiveGeneratedScript("A.\nB.");
        sb2.Cuts[0].SubjectIdentity = "first";
        sb2.SubjectIdentity = "first";
        sb2.SubjectIdentity = "second";
        Assert.Equal("second", sb2.Cuts[0].SubjectIdentity);
        Assert.Equal("second", sb2.BuildRenderJobs()[0].SubjectAnchor);

        using var q = new RenderQueueService(TimeSpan.Zero, autoStart: false);
        var cm = new CommercialStudioViewModel(new CommercialBrandService(), q) { BrandName = "루미에르", ProductConcept = "선크림" };
        Assert.True(cm.ApplyCharacterSlot(app));
        Assert.Equal("toddler girl, yellow raincoat", cm.ProductColorMaterial);   // 무드 큐는 조명 톤으로(중복 부착 없음)
        Assert.Equal("soft overcast", cm.LightingTone);
        Assert.Equal(@"C:\v\ref.png", cm.ProductImagePath);
        Assert.Equal(777, cm.PinnedSeed);
        Assert.True(cm.ExportToRenderQueue());
        Assert.Equal(777L, Assert.Single(q.Queue).Seed);

        var cmMissing = new CommercialStudioViewModel(new CommercialBrandService(), q) { ProductImagePath = "keep.png" };
        Assert.True(cmMissing.ApplyCharacterSlot(app with { ReferenceImagePath = null, ReferenceMissing = true, Seed = null }));
        Assert.Equal("keep.png", cmMissing.ProductImagePath);   // 부재 이미지는 기존 제품 사진을 지우지 않음
        Assert.Null(cmMissing.PinnedSeed);
        Assert.Contains("참조 이미지 없음", cmMissing.StatusMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void Vault_UiWiring_Markers_AndDiParity()
    {
        var root = RepoRoot();
        var ws = WorkspaceSource();
        Assert.Contains("data-character-vault=\"1\"", ws, StringComparison.Ordinal);
        Assert.Contains("🎭 캐릭터 뱅크", ws, StringComparison.Ordinal);
        Assert.Contains("CharacterSeedVaultService.StageWorkingCopy(vaultRef, Path.Combine(Media.MediaRoot, \"_uploads\"))", ws, StringComparison.Ordinal);
        Assert.Contains("CharacterSeedVaultService.InjectAnchor(_prompt, app.Anchor, _vaultInjectedAnchor)", ws, StringComparison.Ordinal);

        var sb = File.ReadAllText(Path.Combine(root, "PromptFlowStudio", "Blazor", "Pages", "Storyboard.razor"));
        Assert.Contains("data-storyboard-character-vault=", sb, StringComparison.Ordinal);
        Assert.Contains("주인공·의상·장소 앵커", sb, StringComparison.Ordinal);
        Assert.Contains("Vm.ApplyCharacterSlot(app)", sb, StringComparison.Ordinal);

        var cb = File.ReadAllText(Path.Combine(root, "PromptFlowStudio", "Blazor", "Pages", "CommercialBrandStudio.razor"));
        Assert.Contains("data-commercial-character-vault=\"1\"", cb, StringComparison.Ordinal);
        Assert.Contains("Vm.ApplyCharacterSlot(app)", cb, StringComparison.Ordinal);

        const string reg = "AddSingleton<PromptFlowStudio.Services.Prompt.CharacterSeedVaultService>();";
        Assert.Contains(reg, File.ReadAllText(Path.Combine(root, "PromptFlowStudio", "MainForm.cs")), StringComparison.Ordinal);
        Assert.Contains(reg, File.ReadAllText(Path.Combine(root, "PromptFlowStudio.Mobile", "MauiProgram.cs")), StringComparison.Ordinal);
    }
}
