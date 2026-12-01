using System;
using System.Globalization;
using System.IO;
using System.Text.Json;
using PromptFlowStudio.Services.Render;
using PromptFlowStudio.Services.Ui;

namespace PromptFlowStudio.Services.Gallery;

/// <summary>작업실 역복원 스냅샷 — 프롬프트 · 카메라 모션 라벨 · 듀레이션 모드 · 화면비(<c>9:16</c>) · 사이즈 셀렉터 값(<c>720*1280</c>) · 시드.</summary>
public sealed record WorkspaceRehydrationSnapshot(
    string MediaPath, string Prompt, string CameraMotion, VideoDurationMode DurationMode,
    string AspectRatio, string WorkspaceSize, long Seed, bool HasMetadata);

/// <summary>
/// 🛡️ 5초 단일 생성 사이드카 확장 메타 — 원문/보정본 · 보정 여부 · 모델 계열 · 렌더 후 QC 결과.
///   멀티 듀레이션 큐 경로(<c>rawPrompt</c> · <c>metadata["prompt.raw"]</c> · <c>QcSelfHealed</c>/<c>QcDegraded</c>)와 같은 키로 기록해 갤러리 '보정/원문' · QC 배지가 일치한다.
/// </summary>
public sealed record SingleRenderMeta(string? RawPrompt, string? RefinedPrompt, bool WasRefined, string? ModelFamily)
{
    /// <summary>렌더 후 QC 가 실제로 판정했는지(생략/실패 = false).</summary>
    public bool QcChecked { get; init; }
    public bool QcSelfHealed { get; init; }
    public bool QcDegraded { get; init; }
    public string? QcDiagnosis { get; init; }
    /// <summary>시작 시점 요청 사이즈(<c>1280*720</c> 등) — 렌더 중 UI 화면비 변경과 무관하게 실제 클립 기준.</summary>
    public string? WorkspaceSize { get; init; }
    /// <summary>시작 시점 요청 시드(null = 서버 랜덤).</summary>
    public long? Seed { get; init; }

    /// <summary>degraded · selfHealed · passed · skipped.</summary>
    public string QcStatus => QcDegraded ? "degraded" : QcSelfHealed ? "selfHealed" : QcChecked ? "passed" : "skipped";
}

/// <summary>
/// [PromptFlowStudio] 최근 미디어 → 작업실 파라미터 역복원(Re-hydration).
///   ▸ 소스: 미디어 옆 <c>{이름}.meta.json</c>(<see cref="GalleryMediaService"/> 스키마) — <c>durationMode</c>/<c>cameraMotion</c>/<c>aspectRatio</c> 확장 필드 우선,
///     없으면 <c>durationSec</c> · 파일명(<c>_10s</c>/<c>_15s</c>/<c>ambient</c>) · 프롬프트 내 카메라 토큰 · 해상도로 추정.
///   ▸ 메타 없음/손상 → 파일명 기반 기본 스냅샷(<see cref="WorkspaceRehydrationSnapshot.HasMetadata"/>=false) · 예외 없음.
///   ▸ <see cref="WriteIfMissing"/>: 단일 생성 산출물에 사이드카를 1회 기록(기존 메타는 덮어쓰지 않음).
/// </summary>
public static class WorkspaceRehydration
{
    public const string SizeLandscape = "1280*720";
    public const string SizePortrait = "720*1280";
    public const string SizeSquare = "960*960";

    /// <summary>미디어 경로의 사이드카 메타를 읽어 스냅샷 생성. 실패는 기본 스냅샷.</summary>
    public static WorkspaceRehydrationSnapshot Load(string mediaPath)
    {
        string? json = null;
        try
        {
            var meta = GalleryMediaService.MetaPathFor(mediaPath ?? "");
            if (File.Exists(meta)) json = File.ReadAllText(meta);
        }
        catch (Exception ex) { Program.Log("WorkspaceRehydration.Load", ex); }
        return FromJson(mediaPath ?? "", json);
    }

    /// <summary>사이드카 JSON(없으면 null) → 스냅샷. 순수 함수(테스트 대상).</summary>
    public static WorkspaceRehydrationSnapshot FromJson(string mediaPath, string? json)
    {
        string prompt = "", camera = "", aspect = "", resolution = "", mode = "";
        double durationSec = 0;
        long seed = 0;
        var has = false;
        if (!string.IsNullOrWhiteSpace(json))
        {
            try
            {
                using var doc = JsonDocument.Parse(json);
                var r = doc.RootElement;
                if (r.ValueKind == JsonValueKind.Object)
                {
                    has = true;
                    prompt = Str(r, "prompt");
                    camera = Str(r, "cameraMotion");
                    aspect = Str(r, "aspectRatio");
                    resolution = Str(r, "resolution");
                    mode = Str(r, "durationMode");
                    if (r.TryGetProperty("seed", out var s) && s.ValueKind == JsonValueKind.Number && s.TryGetInt64(out var sv)) seed = sv;
                    if (r.TryGetProperty("durationSec", out var d) && d.ValueKind == JsonValueKind.Number && d.TryGetDouble(out var dv)) durationSec = dv;
                    if (r.TryGetProperty("metadata", out var m) && m.ValueKind == JsonValueKind.Object && mode.Length == 0)
                        mode = Str(m, "durationMode");
                }
            }
            catch (JsonException) { has = false; }
        }

        var name = Path.GetFileNameWithoutExtension(mediaPath ?? "") ?? "";
        var duration = ResolveDuration(mode, durationSec, name);
        if (camera.Length == 0) camera = ResolveCameraMotion(prompt);
        var size = ResolveWorkspaceSize(resolution, aspect);
        if (aspect.Length == 0) aspect = AspectOfSize(size);
        return new WorkspaceRehydrationSnapshot(mediaPath ?? "", prompt, camera, duration, aspect, size, seed, has);
    }

    /// <summary>프롬프트 내 Wan 카메라 토큰 → 라벨(<c>Orbit</c> 등). 없으면 빈 문자열.</summary>
    public static string ResolveCameraMotion(string? prompt)
    {
        var i = WanCameraStyleStudio.ActiveIndex(prompt, WanCameraStyleStudio.Cameras);
        return i >= 0 ? WanCameraStyleStudio.Cameras[i].Label : "";
    }

    /// <summary>명시 모드(enum 이름 · <c>10s</c>/<c>15s</c>/<c>15s-ambient</c>) → 길이(초) → 파일명 토큰 순으로 결정. 기본 5s.</summary>
    public static VideoDurationMode ResolveDuration(string? explicitMode, double durationSec, string? fileName)
    {
        var m = (explicitMode ?? "").Trim();
        if (m.Length > 0)
        {
            if (Enum.TryParse<VideoDurationMode>(m, true, out var e) && Enum.IsDefined(e)) return e;
            if (m.Contains("ambient", StringComparison.OrdinalIgnoreCase)) return VideoDurationMode.Sec15_AmbientSlow;
            if (m.StartsWith("15", StringComparison.Ordinal)) return VideoDurationMode.Sec15_Triple;
            if (m.StartsWith("10", StringComparison.Ordinal)) return VideoDurationMode.Sec10_Dual;
            if (m.StartsWith("5", StringComparison.Ordinal)) return VideoDurationMode.Sec5_Single;
        }
        var n = fileName ?? "";
        if (n.Contains("ambient", StringComparison.OrdinalIgnoreCase)) return VideoDurationMode.Sec15_AmbientSlow;
        if (durationSec >= 12.5 || n.EndsWith("_15s", StringComparison.OrdinalIgnoreCase)) return VideoDurationMode.Sec15_Triple;
        if (durationSec >= 7.5 || n.EndsWith("_10s", StringComparison.OrdinalIgnoreCase)) return VideoDurationMode.Sec10_Dual;
        return VideoDurationMode.Sec5_Single;
    }

    /// <summary>해상도(<c>720x1280</c>) 또는 화면비(<c>9:16</c>) → 작업실 사이즈 셀렉터 값 3종 중 하나. 기본 가로.</summary>
    public static string ResolveWorkspaceSize(string? resolution, string? aspectRatio)
    {
        if (GalleryMediaService.ParseResolution(resolution) is { } d)
        {
            var exact = d.W.ToString(CultureInfo.InvariantCulture) + "*" + d.H.ToString(CultureInfo.InvariantCulture);
            if (exact is SizeLandscape or SizePortrait or SizeSquare) return exact;
            return GalleryMediaService.Classify(d.W, d.H) switch
            {
                AspectCategory.Vertical9x16 => SizePortrait,
                AspectCategory.Square1x1 => SizeSquare,
                _ => SizeLandscape,
            };
        }
        return (aspectRatio ?? "").Trim() switch
        {
            "9:16" => SizePortrait,
            "1:1" => SizeSquare,
            _ => SizeLandscape,
        };
    }

    public static string AspectOfSize(string size) => size switch
    {
        SizePortrait => "9:16",
        SizeSquare => "1:1",
        _ => "16:9",
    };

    public static string ModeToken(VideoDurationMode mode) => mode switch
    {
        VideoDurationMode.Sec10_Dual => "10s",
        VideoDurationMode.Sec15_Triple => "15s",
        VideoDurationMode.Sec15_AmbientSlow => "15s-ambient",
        _ => "5s",
    };

    public static int SecondsOf(VideoDurationMode mode) => mode switch
    {
        VideoDurationMode.Sec10_Dual => 10,
        VideoDurationMode.Sec15_Triple or VideoDurationMode.Sec15_AmbientSlow => 15,
        _ => 5,
    };

    /// <summary>단일 생성 산출물 사이드카 1회 기록(갤러리 스키마 + 역복원 확장 필드). 이미 있으면 false · 실패 격리.</summary>
    public static bool WriteIfMissing(string mediaPath, string? prompt, VideoDurationMode mode, string? workspaceSize, long seed)
        => WriteIfMissing(mediaPath, prompt, mode, workspaceSize, seed, null);

    /// <summary>
    /// 확장판 — <paramref name="extra"/> 지정 시 <c>rawPrompt</c> · <c>refinedPrompt</c> · <c>wasRefined</c> · <c>modelFamily</c> · <c>qcStatus</c> 와
    /// 갤러리 호환 <c>metadata</c>(<c>prompt.raw</c>(보정 시) · <c>wan.family</c> · QC 키)를 함께 기록. 이미 있으면 false · 실패 격리.
    /// </summary>
    public static bool WriteIfMissing(string mediaPath, string? prompt, VideoDurationMode mode, string? workspaceSize, long seed, SingleRenderMeta? extra)
    {
        if (string.IsNullOrWhiteSpace(mediaPath)) return false;
        try
        {
            var metaPath = GalleryMediaService.MetaPathFor(mediaPath);
            if (File.Exists(metaPath) || !File.Exists(mediaPath)) return false;
            var size = ResolveWorkspaceSize(workspaceSize, null);
            var root = new System.Text.Json.Nodes.JsonObject
            {
                ["title"] = Path.GetFileNameWithoutExtension(mediaPath),
                ["prompt"] = prompt ?? "",
                ["seed"] = seed,
                ["resolution"] = size.Replace('*', 'x'),
                ["createdAt"] = DateTimeOffset.Now,
                ["durationSec"] = SecondsOf(mode),
                ["durationMode"] = mode.ToString(),
                ["cameraMotion"] = ResolveCameraMotion(prompt),
                ["aspectRatio"] = AspectOfSize(size),
            };
            if (extra is not null) AppendRenderMeta(root, prompt, extra);
            File.WriteAllText(metaPath, root.ToJsonString());
            return true;
        }
        catch (Exception ex) { Program.Log("WorkspaceRehydration.Write", ex); return false; }
    }

    /// <summary>확장 메타 기록 — 원문은 항상 보존(<c>wasRefined</c> 로 보정 여부 명시) · 갤러리 메타 키 <c>prompt.raw</c> 는 보정 시에만.</summary>
    private static void AppendRenderMeta(System.Text.Json.Nodes.JsonObject root, string? prompt, SingleRenderMeta extra)
    {
        var raw = (extra.RawPrompt ?? "").Trim();
        if (raw.Length == 0) raw = (prompt ?? "").Trim();
        var refined = (extra.RefinedPrompt ?? "").Trim();
        root["rawPrompt"] = raw;
        root["refinedPrompt"] = refined.Length > 0 ? refined : (prompt ?? "").Trim();
        root["wasRefined"] = extra.WasRefined;
        if (extra.ModelFamily is { Length: > 0 } fam) root["modelFamily"] = fam;
        root["qcStatus"] = extra.QcStatus;
        var md = new System.Text.Json.Nodes.JsonObject();
        if (extra.WasRefined && raw.Length > 0) md[GalleryMediaService.MetaKeyRawPrompt] = raw;
        if (extra.ModelFamily is { Length: > 0 } f2) md[GalleryMediaService.MetaKeyWanFamily] = f2;
        if (extra.QcSelfHealed) md[GalleryMediaService.MetaKeyQcSelfHealed] = "true";
        var diag = extra.QcDiagnosis is { Length: > 0 } dq ? dq : null;
        if (diag is not null) md[GalleryMediaService.MetaKeyQcDiagnosis] = diag;
        if (extra.QcDegraded) md[GalleryMediaService.MetaKeyQcDegraded] = diag ?? "QC 경고";
        if (md.Count > 0) root["metadata"] = md;
    }

    private static string Str(JsonElement r, string name)
        => r.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? (v.GetString() ?? "").Trim() : "";

    // ── 🧬 이 스타일로 새로 만들기(Clone Style) ──

    /// <summary>
    /// 🧬 스타일 복제 페이로드 1건 — 원본 클립 메타에서 읽기만 한다(원본 · 사이드카 불변).
    ///   <see cref="Seed"/> = 0 이면 랜덤(작업실 시드 핀 해제) · <see cref="Subject"/>/<see cref="StyleTail"/> 은 1줄 주제 교체용 분할.
    /// </summary>
    public sealed record StyleClonePayload(
        string SourcePath, string SourceTitle, string Prompt, string Subject, string StyleTail,
        string AspectRatio, string WorkspaceSize, VideoDurationMode DurationMode, string CameraMotion,
        string? ModelFamily, string? LearnedStyleCue, long Seed, bool HasMetadata, long QueuedAtMs);

    /// <summary>미디어 경로(+ 갤러리 스캔 항목)로 스타일 복제 페이로드 생성 — 사이드카 읽기 실패/부재는 항목·파일명 폴백 · 프롬프트가 전혀 없으면 null.</summary>
    public static StyleClonePayload? LoadStyleClone(string? mediaPath, GalleryItem? item, bool keepSeed, long nowMs)
    {
        var path = mediaPath is { Length: > 0 } p ? p : item?.FilePath ?? "";
        string? json = null;
        if (path.Length > 0)
        {
            try
            {
                var meta = GalleryMediaService.MetaPathFor(path);
                if (File.Exists(meta)) json = File.ReadAllText(meta);
            }
            catch (Exception ex) { Program.Log("WorkspaceRehydration.StyleClone", ex); }
        }
        return BuildStyleClone(path, json, item, keepSeed, nowMs);
    }

    /// <summary>
    /// 순수 함수 — 사이드카 JSON(손상/배열/빈 프롬프트 허용) 우선, 부족한 필드는 갤러리 항목(<paramref name="item"/>)으로 보충.
    ///   프롬프트 = 실제 렌더에 쓰인 사용 프롬프트(보정본) · 학습 스타일 단서 = 원문 대비 보정본에서 추가된 절.
    /// </summary>
    public static StyleClonePayload? BuildStyleClone(string mediaPath, string? json, GalleryItem? item, bool keepSeed, long nowMs)
    {
        var snap = FromJson(mediaPath ?? "", json);
        var prompt = snap.Prompt.Length > 0 ? snap.Prompt : (item?.Prompt ?? "").Trim();
        if (prompt.Length == 0) return null;

        string raw = "", family = "";
        if (snap.HasMetadata)
        {
            try
            {
                using var doc = JsonDocument.Parse(json!);
                var r = doc.RootElement;
                raw = Str(r, "rawPrompt");
                family = Str(r, "modelFamily");
                if (family.Length == 0) family = Str(r, "model");
                if (r.TryGetProperty("metadata", out var m) && m.ValueKind == JsonValueKind.Object)
                {
                    if (raw.Length == 0) raw = Str(m, GalleryMediaService.MetaKeyRawPrompt);
                    if (family.Length == 0) family = Str(m, GalleryMediaService.MetaKeyWanFamily);
                }
            }
            catch (JsonException) { }
        }
        if (raw.Length == 0) raw = (item?.RawPrompt ?? "").Trim();
        if (family.Length == 0) family = (item?.ModelFamily ?? "").Trim();

        // 메타 없는 레거시 클립 — 갤러리 스캔 해상도(PNG 헤더/파일명 추정)가 파일명 기본값보다 정확
        var size = snap.WorkspaceSize;
        var aspect = snap.AspectRatio;
        if (!snap.HasMetadata && item is not null)
        {
            size = ResolveWorkspaceSize(item.Resolution, null);
            aspect = AspectOfSize(size);
        }

        long seed = 0;
        if (keepSeed) seed = snap.Seed > 0 ? snap.Seed : item?.Seed ?? 0;
        if (seed < 0) seed = 0;

        string? cue = null;
        if (raw.Length > 0 && !string.Equals(raw, prompt, StringComparison.Ordinal))
        {
            try { cue = PromptFlowStudio.Services.AI.PlutoVideoLearningMemoryService.ExtractRecipeHint(raw, prompt); }
            catch (Exception ex) { Program.Log("WorkspaceRehydration.StyleCue", ex); }
        }

        var (subject, tail) = SplitSubject(prompt);
        var title = item?.Title is { Length: > 0 } t ? t : Path.GetFileNameWithoutExtension(mediaPath ?? "") ?? "";
        return new StyleClonePayload(mediaPath ?? "", title, prompt, subject, tail, aspect, size, snap.DurationMode, snap.CameraMotion,
            family.Length > 0 ? family : null, cue is { Length: > 0 } ? cue : null, seed, snap.HasMetadata, nowMs);
    }

    /// <summary>첫 절(쉼표 전) = 주제 · 나머지 = 스타일 꼬리. 쉼표가 없으면 전체가 주제.</summary>
    public static (string Subject, string Tail) SplitSubject(string? prompt)
    {
        var p = (prompt ?? "").Trim();
        var i = p.IndexOfAny(SubjectSeparators);
        if (i < 0) return (p, "");
        return (p[..i].Trim(), p[(i + 1)..].Trim());
    }

    private static readonly char[] SubjectSeparators = { ',', '，' };

    /// <summary>1줄 주제 교체 — 새 주제 + 기존 스타일 꼬리. 새 주제가 비면 꼬리만 유지되지 않도록 원 프롬프트 그대로.</summary>
    public static string ComposeWithSubject(string? newSubject, string? styleTail, string? fallbackPrompt = null)
    {
        var s = (newSubject ?? "").Trim().TrimEnd(',', '，').Trim();
        var t = (styleTail ?? "").Trim();
        if (s.Length == 0) return (fallbackPrompt ?? "").Trim();
        return t.Length == 0 ? s : s + ", " + t;
    }

    /// <summary>메타 모델 계열 문자열(<c>Wan26</c> · <c>wan2.1-t2v-turbo</c> 등) → 열거형. 미상 null.</summary>
    public static PromptFlowStudio.Services.Wan.WanModelFamily? ParseModelFamily(string? family)
    {
        var f = (family ?? "").Trim();
        if (f.Length == 0) return null;
        if (Enum.TryParse<PromptFlowStudio.Services.Wan.WanModelFamily>(f, true, out var e) && Enum.IsDefined(e)) return e;
        if (f.Contains("2.6", StringComparison.Ordinal) || f.Contains("26", StringComparison.Ordinal)) return PromptFlowStudio.Services.Wan.WanModelFamily.Wan26;
        if (f.Contains("2.1", StringComparison.Ordinal) || f.Contains("21", StringComparison.Ordinal)) return PromptFlowStudio.Services.Wan.WanModelFamily.Wan21;
        return null;
    }
}
