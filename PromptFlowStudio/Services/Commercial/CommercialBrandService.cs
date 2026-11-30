using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using PromptFlowStudio.Services.Batch;

namespace PromptFlowStudio.Services.Commercial;

public enum WatermarkPlacement { TopLeft, TopRight, BottomRight, CenterWatermark }

/// <summary>커머셜 광고 포맷 — 6초 범퍼 훅 · 15초 SNS 피드/릴스 · 30초 정식 커머셜.</summary>
public enum CommercialAdFormat { Bumper6s, Feed15s, Narrative30s }

public sealed record BrandKitProfile(
    string BrandName,
    string LogoImagePath,
    WatermarkPlacement WatermarkPlacement,
    string BrandPrimaryColorHex,
    string DisclaimerText,
    string? ProductColorMaterial = null,
    string? LightingTone = null);

public sealed record CommercialAdSpec(
    CommercialAdFormat Format,
    float TargetDurationSec,
    string AspectRatios,
    string CtaText);

/// <summary>💾 브랜드 아이덴티티 프리셋 — 반복 캠페인에서 앵커 재입력 없이 1클릭 복원.</summary>
public sealed record CommercialBrandPreset(
    string Name,
    string BrandName,
    string ProductConcept,
    string ProductColorMaterial,
    string LightingTone,
    string CtaText,
    string PrimaryColorHex,
    DateTime SavedUtc);

/// <summary>프리셋 저장/삭제 결과(Ok=false 면 사유 한국어).</summary>
public readonly record struct CommercialBrandPresetResult(bool Ok, string MessageKorean, string? Name);

/// <summary>렌더 후 합성 단계에 넘길 로고·디스클레이머·CTA 오버레이 메타데이터.</summary>
public sealed record CommercialOverlayMetadata(
    string BrandName,
    string LogoImagePath,
    WatermarkPlacement Placement,
    string ColorHex,
    string DisclaimerText,
    string CtaText,
    string AspectRatio,
    string Resolution);

/// <summary>합성 결과 — 최종 프롬프트 · 오버레이 메타데이터 · 렌더 큐 전달용 작업(Pending).</summary>
public sealed record CommercialPromptPackage(
    string Prompt,
    CommercialOverlayMetadata Overlay,
    BatchRenderJob Job);

/// <summary>
/// [PromptFlowStudio] 5번 워크플로우 【커머셜 브랜드 스튜디오】 — 브랜드 킷 + 광고 규격 → 커머셜 프롬프트 합성.
///   ▸ 브랜드 컬러 톤 · 포맷별 시네마틱 룩앤필을 프롬프트에 자동 인젝션.
///   ▸ 로고/디스클레이머/CTA 는 <see cref="CommercialOverlayMetadata"/> 로 패키징(디스클레이머 미입력 시 "유료 광고 포함" 기본 표기).
///   ▸ 결과는 <see cref="BatchRenderJob"/> 규격 — 길이는 포맷 프리셋, 해상도는 화면비에서 유도.
/// </summary>
public sealed class CommercialBrandService
{
    public const string DefaultDisclaimer = "유료 광고 포함";
    public const string DefaultColorHex = "#FF3366";
    public const string Vertical = "9:16 Vertical";
    public const string Landscape = "16:9 Landscape";
    public const string Square = "1:1 Square";

    // ── 렌더 큐 작업 메타 키(BatchRenderJob.Metadata) ──
    public const string MetaKind = "kind";
    public const string MetaFormat = "commercial.format";
    public const string MetaAspect = "commercial.aspect";
    public const string MetaBrand = "commercial.brand";
    public const string MetaLogoPath = "commercial.logoPath";
    public const string MetaLogoSafeZone = "commercial.logoSafeZone";
    public const string MetaColor = "commercial.color";
    public const string MetaCta = "commercial.cta";
    public const string MetaDisclaimer = "commercial.disclaimer";
    public const string MetaProductImage = "commercial.productImage";
    /// <summary>🔒 브랜드 아이덴티티 앵커 — 제품 컬러/소재 · 조명 톤(전 샷 고정).</summary>
    public const string MetaProductLook = "commercial.productLook";
    public const string MetaLightingTone = "commercial.lightingTone";
    /// <summary>후처리 결과 — "burned"(번인 완료) · "virtual"(ffmpeg 부재 · 원본 유지) · "failed".</summary>
    public const string MetaOverlayApplied = "commercial.overlayApplied";
    /// <summary>외부 연동 별칭 키(작업 지시서 규격) — 표준 키 부재 시 대체 조회.</summary>
    public const string MetaLogoPathAlias = "logoImagePath";
    public const string MetaDisclaimerAlias = "disclaimerText";

    // ── 💾 브랜드 아이덴티티 프리셋 저장소 ──
    public const string PresetFileName = "commercial_brand_presets.json";
    public const int MaxPresets = 50;
    public const int MaxPresetNameLength = 40;
    /// <summary>프리셋 필드별 길이 상한 — 수기 편집/거대 붙여넣기로 JSON 이 비대해지지 않게.</summary>
    public const int MaxPresetFieldLength = 400;

    private static readonly JsonSerializerOptions PresetJsonOpts = new() { WriteIndented = true };
    private readonly object _presetGate = new();
    private List<CommercialBrandPreset>? _presets;   // 지연 로드(첫 조회 시 1회)

    /// <summary>프리셋 JSON 경로 — 기본 <c>%LocalAppData%\PromptFlowStudio\commercial_brand_presets.json</c>.</summary>
    public string PresetStorePath { get; }

    public CommercialBrandService() : this(null) { }

    /// <param name="presetStorePath">프리셋 JSON 경로(테스트 주입) — null/공백이면 기본 경로.</param>
    public CommercialBrandService(string? presetStorePath)
    {
        PresetStorePath = string.IsNullOrWhiteSpace(presetStorePath)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PromptFlowStudio", PresetFileName)
            : presetStorePath;
    }

    /// <summary>포맷 프리셋 — 6초 / 15초 / 30초.</summary>
    public static float DurationFor(CommercialAdFormat format) => format switch
    {
        CommercialAdFormat.Bumper6s => 6.0f,
        CommercialAdFormat.Feed15s => 15.0f,
        CommercialAdFormat.Narrative30s => 30.0f,
        _ => 15.0f,
    };

    public static string DefaultAspectFor(CommercialAdFormat format) => format == CommercialAdFormat.Narrative30s ? Landscape : Vertical;

    public static CommercialAdSpec Preset(CommercialAdFormat format, string? aspectRatio = null, string? ctaText = null) =>
        new(format, DurationFor(format), string.IsNullOrWhiteSpace(aspectRatio) ? DefaultAspectFor(format) : aspectRatio.Trim(),
            string.IsNullOrWhiteSpace(ctaText) ? "지금 구매하기" : ctaText.Trim());

    public static string ResolutionFor(string? aspectRatio)
    {
        if (string.IsNullOrEmpty(aspectRatio)) return "1080x1920";
        if (aspectRatio.StartsWith("16:9", StringComparison.Ordinal)) return "1920x1080";
        if (aspectRatio.StartsWith("1:1", StringComparison.Ordinal)) return "1080x1080";
        return "1080x1920";
    }

    /// <summary>#RGB / #RRGGBB 정규화(대문자) — 형식 불일치 시 <see cref="DefaultColorHex"/>.</summary>
    public static string NormalizeHex(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex)) return DefaultColorHex;
        var s = hex.Trim();
        if (s[0] == '#') s = s.Substring(1);
        if (s.Length == 3) s = new string(new[] { s[0], s[0], s[1], s[1], s[2], s[2] });
        if (s.Length != 6) return DefaultColorHex;
        for (var i = 0; i < 6; i++) if (!Uri.IsHexDigit(s[i])) return DefaultColorHex;
        return "#" + s.ToUpperInvariant();
    }

    /// <param name="productImagePath">제품(누끼) 사진 — 지정 시 작업 <see cref="BatchRenderJob.ReferenceImagePath"/> 로 I2V 첫 프레임 참조.</param>
    public CommercialPromptPackage SynthesizeCommercialPrompt(string productConcept, BrandKitProfile brand, CommercialAdSpec spec, string? productImagePath = null)
    {
        ArgumentNullException.ThrowIfNull(brand);
        ArgumentNullException.ThrowIfNull(spec);

        var concept = string.IsNullOrWhiteSpace(productConcept) ? "신제품" : productConcept.Trim();
        var brandName = string.IsNullOrWhiteSpace(brand.BrandName) ? "브랜드" : brand.BrandName.Trim();
        var color = NormalizeHex(brand.BrandPrimaryColorHex);
        var disclaimer = string.IsNullOrWhiteSpace(brand.DisclaimerText) ? DefaultDisclaimer : brand.DisclaimerText.Trim();
        var cta = string.IsNullOrWhiteSpace(spec.CtaText) ? "지금 구매하기" : spec.CtaText.Trim();
        var aspect = string.IsNullOrWhiteSpace(spec.AspectRatios) ? DefaultAspectFor(spec.Format) : spec.AspectRatios.Trim();
        var duration = float.IsFinite(spec.TargetDurationSec) && spec.TargetDurationSec > 0f ? spec.TargetDurationSec : DurationFor(spec.Format);
        var resolution = ResolutionFor(aspect);

        var sb = new StringBuilder(512);
        sb.Append("Wan2.1, ").Append(LookFor(spec.Format))
          .Append(", premium commercial for \"").Append(brandName).Append("\" — ").Append(concept)
          .Append(", brand color grading ").Append(color).Append(" key accents and rim light")
          .Append(", ").Append(aspect).Append(" composition, ").Append(duration.ToString("0.#", CultureInfo.InvariantCulture)).Append("s")
          .Append(", keep ").Append(SafeZoneFor(brand.WatermarkPlacement)).Append(" clear for logo watermark")
          .Append(", end card CTA \"").Append(cta).Append('"')
          .Append(", disclaimer \"").Append(disclaimer).Append('"');
        var look = CleanAnchor(brand.ProductColorMaterial);
        var lighting = CleanAnchor(brand.LightingTone);
        AppendIdentityAnchors(sb, brandName, look, lighting, cta);
        var prompt = sb.ToString();

        var overlay = new CommercialOverlayMetadata(brandName, brand.LogoImagePath ?? "", brand.WatermarkPlacement, color, disclaimer, cta, aspect, resolution);
        var productImage = string.IsNullOrWhiteSpace(productImagePath) ? null : productImagePath.Trim();
        var job = new BatchRenderJob
        {
            Prompt = prompt,
            Seed = StableSeed(brandName, concept),
            Resolution = resolution,
            DurationSec = duration,
            ReferenceImagePath = productImage,
            Metadata = BuildJobMetadata(spec.Format, overlay, productImage),
        };
        if (look is not null || lighting is not null)
        {
            var meta = new Dictionary<string, string>(job.Metadata!, StringComparer.Ordinal);
            if (look is not null) meta[MetaProductLook] = look;
            if (lighting is not null) meta[MetaLightingTone] = lighting;
            job.Metadata = meta;
        }
        return new CommercialPromptPackage(prompt, overlay, job);
    }

    /// <summary>렌더 후 합성 단계용 작업 메타 — 포맷·화면비·로고 세이프존·CTA·디스클레이머·제품 사진.</summary>
    public static Dictionary<string, string> BuildJobMetadata(CommercialAdFormat format, CommercialOverlayMetadata overlay, string? productImagePath)
    {
        ArgumentNullException.ThrowIfNull(overlay);
        var meta = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [MetaKind] = "commercial",
            [MetaFormat] = format.ToString(),
            [MetaAspect] = overlay.AspectRatio,
            [MetaBrand] = overlay.BrandName,
            [MetaLogoPath] = overlay.LogoImagePath,
            [MetaLogoSafeZone] = overlay.Placement.ToString(),
            [MetaColor] = overlay.ColorHex,
            [MetaCta] = overlay.CtaText,
            [MetaDisclaimer] = overlay.DisclaimerText,
        };
        if (!string.IsNullOrEmpty(productImagePath)) meta[MetaProductImage] = productImagePath;
        return meta;
    }

    /// <summary>
    /// 번인 대상 판정 — 커머셜 작업(<see cref="MetaKind"/>="commercial")에 실존 로고 파일 또는 디스클레이머가 있으면 true.
    /// 로고 위치는 <see cref="MetaLogoSafeZone"/>(파싱 실패 시 우하단).
    /// </summary>
    public static bool TryGetOverlayRequest(IReadOnlyDictionary<string, string>? meta, out string? logoPath, out string? disclaimer, out WatermarkPlacement placement)
    {
        logoPath = null; disclaimer = null; placement = WatermarkPlacement.BottomRight;
        if (meta is null || !meta.TryGetValue(MetaKind, out var kind) || !string.Equals(kind, "commercial", StringComparison.Ordinal)) return false;
        var logo = Lookup(meta, MetaLogoPath, MetaLogoPathAlias);
        if (logo is not null && Path.IsPathRooted(logo) && File.Exists(logo)) logoPath = logo;
        disclaimer = Lookup(meta, MetaDisclaimer, MetaDisclaimerAlias);
        if (meta.TryGetValue(MetaLogoSafeZone, out var zone) && Enum.TryParse<WatermarkPlacement>(zone, ignoreCase: false, out var z)) placement = z;
        return logoPath is not null || disclaimer is not null;
    }

    private static string? Lookup(IReadOnlyDictionary<string, string> meta, string key, string alias)
    {
        if (meta.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v)) return v.Trim();
        return meta.TryGetValue(alias, out var a) && !string.IsNullOrWhiteSpace(a) ? a.Trim() : null;
    }

    /// <summary>로고 overlay 좌표(10px 세이프존 여백) — 기본 우하단 <c>W-w-10:H-h-10</c>.</summary>
    public static string OverlayPosition(WatermarkPlacement placement) => placement switch
    {
        WatermarkPlacement.TopLeft => "10:10",
        WatermarkPlacement.TopRight => "W-w-10:10",
        WatermarkPlacement.CenterWatermark => "(W-w)/2:(H-h)/2",
        _ => "W-w-10:H-h-10",
    };

    /// <summary>
    /// ffmpeg 번인 인자 — 로고(폭 240px 스케일 → 세이프존 overlay) · 디스클레이머(textfile drawtext 하단 중앙 반투명 박스).
    /// 영상은 libx264 재인코딩, 오디오는 있으면 무손실 복사.
    /// </summary>
    public static string[] BuildOverlayArgs(string input, string? logoPath, string? disclaimerTextFile, string? fontFile, WatermarkPlacement placement, string output)
    {
        var args = new List<string>(24) { "-y", "-hide_banner", "-loglevel", "error", "-i", input };
        if (logoPath is not null) { args.Add("-i"); args.Add(logoPath); }

        var fc = new StringBuilder(256);
        var cur = "[0:v]";
        if (logoPath is not null)
        {
            fc.Append("[1:v]scale=240:-1[lg];").Append(cur).Append("[lg]overlay=").Append(OverlayPosition(placement)).Append("[v1]");
            cur = "[v1]";
        }
        if (disclaimerTextFile is not null)
        {
            if (fc.Length > 0) fc.Append(';');
            fc.Append(cur).Append("drawtext=textfile=").Append(PromptFlowStudio.Services.Media.FontResolver.EscapeDrawPath(disclaimerTextFile)).Append(':');
            if (fontFile is not null) fc.Append("fontfile=").Append(PromptFlowStudio.Services.Media.FontResolver.EscapeDrawPath(fontFile)).Append(':');
            fc.Append("fontcolor=white:fontsize=h/40:box=1:boxcolor=black@0.45:boxborderw=8:x=(w-text_w)/2:y=h-text_h-24[vout]");
        }
        else fc.Append(fc.Length > 0 ? ";[v1]null[vout]" : "[0:v]null[vout]");   // 로고·디스클레이머 모두 없으면 원본 패스스루(선행 ';' 필터 그래프 파손 방지)

        args.Add("-filter_complex"); args.Add(fc.ToString());
        args.Add("-map"); args.Add("[vout]");
        args.Add("-map"); args.Add("0:a?");
        args.Add("-c:v"); args.Add("libx264"); args.Add("-preset"); args.Add("veryfast"); args.Add("-crf"); args.Add("18");
        args.Add("-c:a"); args.Add("copy");
        args.Add("-movflags"); args.Add("+faststart");
        args.Add(output);
        return args.ToArray();
    }

    /// <summary>
    /// 🔒 브랜드 아이덴티티 앵커 — 브랜드명 · 제품 컬러/소재 · 조명 톤 · CTA 프레이밍을 "모든 샷 동일" 지시로 고정.
    ///   제품 룩/조명 모두 미입력 시 생략(기존 프롬프트 계약 유지).
    /// </summary>
    public static void AppendIdentityAnchors(StringBuilder sb, string brandName, string? productLook, string? lightingTone, string cta)
    {
        ArgumentNullException.ThrowIfNull(sb);
        if (productLook is null && lightingTone is null) return;
        sb.Append(", identity lock across every shot: \"").Append(brandName).Append("\" product");
        if (productLook is not null) sb.Append(" in exact ").Append(productLook).Append(" color and material");
        if (lightingTone is not null) sb.Append(", ").Append(lightingTone).Append(" lighting tone held constant");
        sb.Append(", final frame frames the product beside CTA \"").Append(cta).Append('"');
    }

    /// <summary>앵커 입력 정리 — 제어문자/따옴표 제거 · 80자 상한 · 빈 값 null.</summary>
    public static string? CleanAnchor(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var sb = new StringBuilder(raw.Length);
        foreach (var c in raw.Trim())
        {
            if (char.IsControl(c) || c == '"') continue;
            sb.Append(c);
            if (sb.Length >= 80) break;
        }
        var s = sb.ToString().Trim().TrimEnd(',', '.', ' ');
        return s.Length == 0 ? null : s;
    }

    private static string LookFor(CommercialAdFormat format) => format switch
    {
        CommercialAdFormat.Bumper6s => "punchy 6-second bumper hook, bold hero product reveal in first second, fast whip-pan",
        CommercialAdFormat.Feed15s => "15-second social feed reel, handheld lifestyle energy, snappy beat-synced cuts",
        CommercialAdFormat.Narrative30s => "30-second cinematic narrative commercial, anamorphic lens, slow dolly, story arc to product payoff",
        _ => "cinematic commercial",
    };

    private static string SafeZoneFor(WatermarkPlacement placement) => placement switch
    {
        WatermarkPlacement.TopLeft => "top-left corner",
        WatermarkPlacement.TopRight => "top-right corner",
        WatermarkPlacement.BottomRight => "bottom-right corner",
        _ => "center area",
    };

    /// <summary>프리셋 이름 정리 — 제어문자 제거 · 연속 공백 1칸 · <see cref="MaxPresetNameLength"/>자 상한 · 빈 값 null.</summary>
    public static string? NormalizePresetName(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var sb = new StringBuilder(Math.Min(raw.Length, MaxPresetNameLength));
        var space = false;
        foreach (var c in raw.Trim())
        {
            if (char.IsControl(c)) continue;
            if (char.IsWhiteSpace(c)) { if (!space && sb.Length > 0) sb.Append(' '); space = true; continue; }
            space = false;
            sb.Append(c);
            if (sb.Length >= MaxPresetNameLength) break;
        }
        var s = sb.ToString().Trim();
        return s.Length == 0 ? null : s;
    }

    /// <summary>저장된 프리셋(최신 저장순) 복사본 — 파일 손상/부재 시 빈 목록(throw 없음).</summary>
    public IReadOnlyList<CommercialBrandPreset> ListPresets()
    {
        lock (_presetGate)
        {
            var list = new List<CommercialBrandPreset>(EnsurePresetsLoaded());
            list.Sort(static (a, b) => b.SavedUtc.CompareTo(a.SavedUtc));
            return list;
        }
    }

    /// <summary>이름으로 프리셋 조회(대소문자 무시 · 이름 정규화 후 비교).</summary>
    public CommercialBrandPreset? FindPreset(string? name)
    {
        var n = NormalizePresetName(name);
        if (n is null) return null;
        lock (_presetGate)
        {
            var list = EnsurePresetsLoaded();
            var i = IndexOfPreset(list, n);
            return i < 0 ? null : list[i];
        }
    }

    /// <summary>
    /// 프리셋 저장(같은 이름은 덮어쓰기) — 이름 정규화 · 필드 정리 · 컬러 정규화 · 상한 <see cref="MaxPresets"/> · 원자 저장.
    ///   디스크 쓰기 실패 시 메모리 목록도 이전 상태로 롤백.
    /// </summary>
    public CommercialBrandPresetResult SavePreset(CommercialBrandPreset preset)
    {
        ArgumentNullException.ThrowIfNull(preset);
        var name = NormalizePresetName(preset.Name);
        if (name is null) return new(false, "프리셋 이름을 입력하세요.", null);
        var clean = new CommercialBrandPreset(name,
            ClipField(preset.BrandName), ClipField(preset.ProductConcept), ClipField(preset.ProductColorMaterial),
            ClipField(preset.LightingTone), ClipField(preset.CtaText), NormalizeHex(preset.PrimaryColorHex), DateTime.UtcNow);
        lock (_presetGate)
        {
            var list = EnsurePresetsLoaded();
            var next = new List<CommercialBrandPreset>(list);
            var i = IndexOfPreset(next, name);
            var overwrite = i >= 0;
            if (overwrite) next[i] = clean;
            else if (next.Count >= MaxPresets) return new(false, "프리셋은 최대 " + MaxPresets.ToString(CultureInfo.InvariantCulture) + "개까지 저장할 수 있습니다 — 사용하지 않는 프리셋을 삭제하세요.", null);
            else next.Add(clean);
            if (!PersistPresets(next)) return new(false, "프리셋을 저장하지 못했습니다(디스크 권한 확인).", null);
            _presets = next;
            return new(true, (overwrite ? "💾 프리셋 덮어쓰기: " : "💾 프리셋 저장: ") + name, name);
        }
    }

    /// <summary>프리셋 삭제 — 없으면 Ok=false. 디스크 쓰기 실패 시 메모리 목록 유지.</summary>
    public CommercialBrandPresetResult DeletePreset(string? name)
    {
        var n = NormalizePresetName(name);
        if (n is null) return new(false, "삭제할 프리셋을 선택하세요.", null);
        lock (_presetGate)
        {
            var list = EnsurePresetsLoaded();
            var i = IndexOfPreset(list, n);
            if (i < 0) return new(false, "프리셋을 찾을 수 없습니다: " + n, null);
            var removed = list[i].Name;
            var next = new List<CommercialBrandPreset>(list);
            next.RemoveAt(i);
            if (!PersistPresets(next)) return new(false, "프리셋을 삭제하지 못했습니다(디스크 권한 확인).", null);
            _presets = next;
            return new(true, "🗑️ 프리셋 삭제: " + removed, removed);
        }
    }

    private static string ClipField(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return "";
        var t = s.Trim();
        return t.Length > MaxPresetFieldLength ? t.Substring(0, MaxPresetFieldLength) : t;
    }

    private static int IndexOfPreset(List<CommercialBrandPreset> list, string normalizedName)
    {
        for (var i = 0; i < list.Count; i++)
            if (string.Equals(list[i].Name, normalizedName, StringComparison.OrdinalIgnoreCase)) return i;
        return -1;
    }

    /// <summary>_presetGate 보유 중 호출 — 손상 파일은 <c>.corrupt</c> 로 보존(다음 저장이 사용자 데이터를 덮어쓰지 않게) 후 빈 목록.</summary>
    private List<CommercialBrandPreset> EnsurePresetsLoaded()
    {
        if (_presets is not null) return _presets;
        var list = new List<CommercialBrandPreset>();
        try
        {
            if (File.Exists(PresetStorePath))
            {
                var raw = JsonSerializer.Deserialize<List<CommercialBrandPreset?>>(File.ReadAllText(PresetStorePath), PresetJsonOpts);
                if (raw is not null)
                {
                    foreach (var p in raw)
                    {
                        var n = NormalizePresetName(p?.Name);
                        if (p is null || n is null || IndexOfPreset(list, n) >= 0 || list.Count >= MaxPresets) continue;   // 빈 이름 · 중복 · 상한 초과 항목 무시
                        list.Add(new CommercialBrandPreset(n, ClipField(p.BrandName), ClipField(p.ProductConcept), ClipField(p.ProductColorMaterial),
                            ClipField(p.LightingTone), ClipField(p.CtaText), NormalizeHex(p.PrimaryColorHex), p.SavedUtc));
                    }
                }
            }
        }
        catch (JsonException ex)
        {
            Program.Log("CommercialBrand.PresetLoad", ex);
            try { File.Copy(PresetStorePath, PresetStorePath + ".corrupt", overwrite: true); } catch (Exception cex) when (cex is IOException or UnauthorizedAccessException) { }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            Program.Log("CommercialBrand.PresetLoad", ex);
        }
        _presets = list;
        return list;
    }

    /// <summary>고유 임시 파일에 쓰고 원자 교체 — 쓰기 중 크래시에도 기존 파일 보존 · 실패 시 임시 조각 정리.</summary>
    private bool PersistPresets(List<CommercialBrandPreset> list)
    {
        var tmp = PresetStorePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var dir = Path.GetDirectoryName(PresetStorePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(tmp, JsonSerializer.Serialize(list, PresetJsonOpts));
            File.Move(tmp, PresetStorePath, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch (Exception dex) when (dex is IOException or UnauthorizedAccessException) { }
            Program.Log("CommercialBrand.PresetPersist", ex);
            return false;
        }
    }

    /// <summary>프로세스 간 결정적 시드(FNV-1a) — string.GetHashCode 는 실행마다 달라짐.</summary>
    private static long StableSeed(string a, string b)
    {
        var h = 2166136261u;
        foreach (var c in a) h = unchecked((h ^ c) * 16777619u);
        h = unchecked((h ^ '|') * 16777619u);
        foreach (var c in b) h = unchecked((h ^ c) * 16777619u);
        return h & int.MaxValue;
    }
}
