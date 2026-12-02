using System;
using System.Collections.Generic;
using PromptFlowStudio.Services.AI;
using PromptFlowStudio.Services.Commercial;
using PromptFlowStudio.Services.Render;

namespace PromptFlowStudio.ViewModels;

/// <summary>
/// [PromptFlowStudio] 커머셜 브랜드 스튜디오 뷰모델 — 브랜드 킷 + 포맷 프리셋 → 커머셜 프롬프트 합성 · 렌더 큐 전송.
///   ▸ 포맷 변경 시 길이(6/15/30초)·기본 화면비가 프리셋으로 동기화 — 화면비는 이후 수동 토글 가능.
///   ▸ 🧠 플루토 학습 메모리(선택 주입) — 👍 레시피 앵커 부착 · 👎 회피 네거티브 병합. 브랜드명/제품 룩과 충돌하는 학습 네거티브는 제외(브랜드 앵커 우선).
///   ▸ 합성 후 입력이 바뀌었으면 전송 시 자동 재합성 — 낡은 프롬프트가 큐에 들어가지 않음.
/// </summary>
public sealed class CommercialStudioViewModel
{
    private readonly CommercialBrandService _brand;
    private readonly IRenderQueueService _queue;
    private readonly PlutoVideoLearningMemoryService? _memory;
    private CommercialAdFormat _format = CommercialAdFormat.Feed15s;
    private Guid _exportedJobId;
    private string? _packageFingerprint;

    public CommercialStudioViewModel(CommercialBrandService brand, IRenderQueueService queue, PlutoVideoLearningMemoryService? memory = null)
    {
        _brand = brand ?? throw new ArgumentNullException(nameof(brand));
        _queue = queue ?? throw new ArgumentNullException(nameof(queue));
        _memory = memory;
    }

    public event Action? Changed;

    public string BrandName { get; set; } = "";
    public string LogoImagePath { get; set; } = "";
    /// <summary>제품(누끼) 사진 경로 — 렌더 작업 ReferenceImagePath(I2V 첫 프레임)로 전달.</summary>
    public string ProductImagePath { get; set; } = "";
    public string PrimaryColorHex { get; set; } = CommercialBrandService.DefaultColorHex;
    public WatermarkPlacement SelectedPlacement { get; set; } = WatermarkPlacement.BottomRight;
    public string DisclaimerText { get; set; } = CommercialBrandService.DefaultDisclaimer;
    public string ProductConcept { get; set; } = "";
    public string CtaText { get; set; } = "지금 구매하기";
    public string AspectRatio { get; set; } = CommercialBrandService.DefaultAspectFor(CommercialAdFormat.Feed15s);
    /// <summary>🔒 제품 컬러/소재 앵커(예: matte white ceramic) — 전 샷 고정.</summary>
    public string ProductColorMaterial { get; set; } = "";
    /// <summary>🔒 조명 톤 앵커(예: soft warm daylight) — 전 샷 고정.</summary>
    public string LightingTone { get; set; } = "";
    /// <summary>🎭 캐릭터 뱅크 고정 시드(null = 큐 기본 시드) — 시리즈 광고 컷 간 룩 재현성.</summary>
    public int? PinnedSeed { get; set; }
    /// <summary>🎭 직전에 적용한 캐릭터 뱅크 슬롯 이름(UI 칩).</summary>
    public string? AppliedCharacterSlot { get; private set; }

    /// <summary>
    /// 🎭 캐릭터/시리즈 슬롯 1클릭 적용 — 외모 앵커 → 제품 컬러/소재(피사체) 앵커, 무드 큐 → 조명 톤(비어 있지 않을 때),
    /// 고정 시드 → <see cref="PinnedSeed"/>, 참조 이미지(존재 시) → 제품 I2V 첫 프레임. 빈 앵커면 false(상태 불변).
    /// </summary>
    public bool ApplyCharacterSlot(PromptFlowStudio.Services.Prompt.CharacterSlotApplication slot)
    {
        var anchor = (slot.Anchor ?? "").Trim();
        if (anchor.Length == 0) return false;
        // 결합 앵커에 무드 큐가 이미 들어 있으면 조명 톤과 중복 부착되지 않게 외모 앵커만 사용.
        var cue = (slot.StyleMoodCue ?? "").Trim();
        if (cue.Length > 0 && anchor.EndsWith(", " + cue, StringComparison.Ordinal)) anchor = anchor[..^(cue.Length + 2)];
        ProductColorMaterial = anchor;
        if (cue.Length > 0) LightingTone = cue;
        PinnedSeed = slot.Seed is int s && s > 0 ? s : null;
        if (!string.IsNullOrWhiteSpace(slot.ReferenceImagePath)) ProductImagePath = slot.ReferenceImagePath;
        AppliedCharacterSlot = slot.Name;
        StatusMessage = "🎭 캐릭터 슬롯 적용: " + slot.Name + (slot.ReferenceMissing ? " · ⚠ 참조 이미지 없음(텍스트 앵커만)" : "");
        Raise();
        return true;
    }

    public CommercialAdFormat SelectedFormat
    {
        get => _format;
        set
        {
            if (_format == value) return;
            _format = value;
            AspectRatio = CommercialBrandService.DefaultAspectFor(value);
        }
    }

    public float TargetDurationSec => CommercialBrandService.DurationFor(_format);
    public bool IsVertical => !AspectRatio.StartsWith("16:9", StringComparison.Ordinal);
    public CommercialPromptPackage? LastPackage { get; private set; }
    public int DispatchedCount { get; private set; }
    public string? StatusMessage { get; private set; }
    /// <summary>직전 전송 성공 작업 — UI 토스트 · 렌더 큐 이동 안내.</summary>
    public Guid? LastExportedJobId => _exportedJobId == Guid.Empty ? null : _exportedJobId;
    /// <summary>직전 합성에 적용된 🧠 플루토 가이던스(충돌 네거티브 제외 후).</summary>
    public PlutoLearnedGuidance LastGuidance { get; private set; } = PlutoLearnedGuidance.Empty;
    public bool PlutoConnected => _memory is not null;
    public string PlutoBadge => _memory is null ? "🧠 Pluto 메모리 미연결" : PlutoStudioGuidance.BadgeText(LastGuidance);
    /// <summary>💾 프리셋 이름 입력란.</summary>
    public string PresetNameInput { get; set; } = "";
    /// <summary>직전 저장/불러온 프리셋 이름(UI 강조용).</summary>
    public string? ActivePresetName { get; private set; }
    /// <summary>저장된 브랜드 아이덴티티 프리셋(최신순).</summary>
    public IReadOnlyList<CommercialBrandPreset> Presets => _brand.ListPresets();

    /// <summary>합성 이후 입력이 바뀌어 다음 전송 시 재합성될 예정인지.</summary>
    public bool IsPackageStale => LastPackage is not null && !string.Equals(_packageFingerprint, Fingerprint(), StringComparison.Ordinal);

    public void ToggleAspect()
    {
        AspectRatio = IsVertical ? CommercialBrandService.Landscape : CommercialBrandService.Vertical;
        Raise();
    }

    public CommercialPromptPackage GenerateAdPrompt()
    {
        var kit = new BrandKitProfile(BrandName, LogoImagePath, SelectedPlacement, PrimaryColorHex, DisclaimerText, ProductColorMaterial, LightingTone);
        var spec = CommercialBrandService.Preset(_format, AspectRatio, CtaText);
        var pkg = _brand.SynthesizeCommercialPrompt(ProductConcept, kit, spec, ProductImagePath);

        var guidance = PlutoStudioGuidance.Resolve(_memory, GuidanceKey());
        guidance = PlutoStudioGuidance.WithoutConflicts(guidance, ProtectedTerms());
        if (!guidance.IsEmpty)
        {
            var prompt = PlutoStudioGuidance.ApplyAnchors(pkg.Prompt, guidance);
            pkg.Job.Prompt = prompt;
            pkg.Job.Metadata = PlutoStudioGuidance.WithGuidanceMeta(pkg.Job.Metadata, guidance);
            pkg = pkg with { Prompt = prompt };
        }
        if (PinnedSeed is int pinned && pinned > 0) pkg.Job.Seed = pinned;   // 🎭 시리즈 시드 고정
        LastGuidance = guidance;
        LastPackage = pkg;
        _packageFingerprint = Fingerprint();
        StatusMessage = "커머셜 프롬프트 합성 완료 · " + pkg.Overlay.Resolution + (guidance.LearnedCount > 0 ? " · " + PromptPreflightDirector.LearnedLabel(guidance.LearnedCount) : "");
        Raise();
        return pkg;
    }

    /// <summary>합성 결과를 렌더 큐에 Queued 로 적재 — 미합성 · 기전송 · 입력 변경 시 먼저 (재)합성. 적재 성공 여부 반환.</summary>
    public bool ExportToRenderQueue()
    {
        // 이미 전송한 작업이면 새 JobId 로 재합성 — 큐의 중복 차단에 걸리지 않게. 합성 후 입력이 바뀌었으면 낡은 프롬프트 대신 재합성.
        var pkg = LastPackage is null || LastPackage.Job.JobId == _exportedJobId || IsPackageStale ? GenerateAdPrompt() : LastPackage;
        var added = _queue.Enqueue(new[] { pkg.Job });
        if (added > 0)
        {
            DispatchedCount += added;
            _exportedJobId = pkg.Job.JobId;
        }
        StatusMessage = added > 0
            ? "커머셜 렌더 큐 적재 (" + pkg.Overlay.AspectRatio + " · " + TargetDurationSec.ToString("0", System.Globalization.CultureInfo.InvariantCulture) + "s"
              + (pkg.Job.ReferenceImagePath is null ? ")" : " · 제품 I2V)")
            : "렌더 큐 적재 실패(중복 작업)";
        Raise();
        return added > 0;
    }

    /// <summary>💾 현재 브랜드 프로필(브랜드명 · 제품 컨셉 · 컬러/소재 · 조명 톤 · CTA · 컬러)을 프리셋으로 저장 — 이름 미지정 시 입력란 → 브랜드명 순.</summary>
    public bool SaveCurrentAsPreset(string? name = null)
    {
        var n = !string.IsNullOrWhiteSpace(name) ? name : !string.IsNullOrWhiteSpace(PresetNameInput) ? PresetNameInput : BrandName;
        if (string.IsNullOrWhiteSpace(BrandName) && string.IsNullOrWhiteSpace(ProductConcept) && string.IsNullOrWhiteSpace(ProductColorMaterial) && string.IsNullOrWhiteSpace(LightingTone))
        {
            StatusMessage = "저장할 브랜드 정보가 없습니다 — 브랜드명/제품 컨셉/앵커를 먼저 입력하세요.";
            Raise();
            return false;
        }
        var r = _brand.SavePreset(new CommercialBrandPreset(n ?? "", BrandName, ProductConcept, ProductColorMaterial, LightingTone, CtaText, PrimaryColorHex, DateTime.UtcNow));
        if (r.Ok) { ActivePresetName = r.Name; PresetNameInput = ""; }
        StatusMessage = r.MessageKorean;
        Raise();
        return r.Ok;
    }

    /// <summary>💾 프리셋 1클릭 불러오기 — 브랜드 아이덴티티 필드 일괄 복원(합성본은 입력 변경 감지로 전송 시 자동 재합성).</summary>
    public bool LoadPreset(string? name)
    {
        var p = _brand.FindPreset(name);
        if (p is null)
        {
            StatusMessage = "프리셋을 찾을 수 없습니다.";
            Raise();
            return false;
        }
        BrandName = p.BrandName;
        ProductConcept = p.ProductConcept;
        ProductColorMaterial = p.ProductColorMaterial;
        LightingTone = p.LightingTone;
        CtaText = string.IsNullOrWhiteSpace(p.CtaText) ? CtaText : p.CtaText;
        PrimaryColorHex = CommercialBrandService.NormalizeHex(p.PrimaryColorHex);
        ActivePresetName = p.Name;
        StatusMessage = "📂 프리셋 불러오기: " + p.Name;
        Raise();
        return true;
    }

    /// <summary>💾 프리셋 삭제.</summary>
    public bool DeletePreset(string? name)
    {
        var r = _brand.DeletePreset(name);
        if (r.Ok && string.Equals(ActivePresetName, r.Name, StringComparison.OrdinalIgnoreCase)) ActivePresetName = null;
        StatusMessage = r.MessageKorean;
        Raise();
        return r.Ok;
    }

    /// <summary>로고 제거 — 지정 경로(또는 전체)가 현재 브랜드 킷 로고면 비움. 반환 = 비웠는지.</summary>
    public bool ClearLogo(string? path = null)
    {
        if (string.IsNullOrEmpty(LogoImagePath)) return false;
        if (path is not null && !string.Equals(LogoImagePath, path, StringComparison.OrdinalIgnoreCase)) return false;
        LogoImagePath = "";
        Raise();
        return true;
    }

    /// <summary>🧠 가이던스 조회 키 — 브랜드 · 제품 컨셉 · 룩 · 조명(커머셜 스팟 문맥).</summary>
    public string GuidanceKey() =>
        "commercial product spot " + (BrandName ?? "").Trim() + " " + (ProductConcept ?? "").Trim() + " " + (ProductColorMaterial ?? "").Trim() + " " + (LightingTone ?? "").Trim();

    private List<string?> ProtectedTerms() => new(4) { BrandName, ProductConcept, ProductColorMaterial, LightingTone };

    private string Fingerprint() => string.Join("\u001f", BrandName, LogoImagePath, ProductImagePath, PrimaryColorHex, SelectedPlacement.ToString(),
        DisclaimerText, ProductConcept, CtaText, AspectRatio, _format.ToString(), ProductColorMaterial, LightingTone,
        PinnedSeed is int ps ? ps.ToString(System.Globalization.CultureInfo.InvariantCulture) : "");

    private void Raise()
    {
        try { Changed?.Invoke(); } catch (Exception) { }
    }
}
