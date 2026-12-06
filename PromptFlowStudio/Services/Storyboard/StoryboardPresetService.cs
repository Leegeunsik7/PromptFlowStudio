using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PromptFlowStudio.Services.Storyboard;

/// <summary>💾 프로젝트 프리셋 컷 1건 — 참조 이미지 경로 · 프롬프트 · 1줄 자막 · 길이(초).</summary>
/// <param name="Motion">🎥 카메라 모션 프리셋 키(<see cref="CinematicMotionPreset.Key"/>) — 없으면 null(파일에 기록하지 않음).</param>
public sealed record StoryboardPresetCut(string? ImagePath, string Prompt, string? Caption, double DurationSec, string? Motion = null);

/// <summary>💾 3컷 프로젝트 프리셋 — 컷 구성 + BGM 선택(프리셋 ID · 파일 경로 · 음량) + 자동 자막.</summary>
public sealed record StoryboardPreset(string? Title, IReadOnlyList<StoryboardPresetCut> Cuts, string? BgmChoice, string? BgmPath, int BgmVolumePct, bool AutoSubtitles);

/// <summary>
/// [PromptFlowStudio] 💾 스토리보드 구성 저장/불러오기 — <c>System.Text.Json</c> DOM(JsonNode · 리플렉션/트리밍 영향 0).
///   ▸ 저장: <c>{dir}/{title}_{yyyyMMdd_HHmmss}.pfspreset.json</c> 원자적 기록(tmp → move).
///   ▸ 불러오기: 크기 상한 · 스키마 즉시 검증(버전 · 컷 1~8 · 프롬프트 필수) — 실패는 사유 문자열로 보고(예외 미전파).
/// </summary>
public static class StoryboardPresetService
{
    public const int SchemaVersion = 1;
    public const int MaxCuts = 8;
    public const int MaxPromptLength = 4000, MaxCaptionLength = 200;
    public const long MaxFileBytes = 1024 * 1024;
    public const string FileExtension = ".pfspreset.json";
    public const string PresetFolderName = "presets";
    public const string Kind = "PromptFlowStudio.StoryboardPreset";

    /// <summary>🏢 기본 기업 CF 템플릿 BGM — 내장 시네마틱 앰비언트.</summary>
    public const string DefaultTemplateBgmId = "blue_hour_ambient";
    public const int DefaultTemplateBgmVolumePct = 35;

    /// <summary>
    /// 🏢 기본 기업 CF 템플릿 — 저장 파일이 없어도 즉시 채우는 3컷 구도(와이드 전경 → 디테일 → 히어로 클로징) · 컷당 1줄 자막 · 시네마틱 BGM · 자동 자막 ON.
    /// </summary>
    public static StoryboardPreset DefaultCorporateTemplate(string? title = null)
        => new(string.IsNullOrWhiteSpace(title) ? "기업 홍보 CF" : title,
            new StoryboardPresetCut[]
            {
                new(null, "Cinematic aerial wide shot of a modern corporate headquarters at blue hour, glass facade reflecting city lights, slow dolly-in, premium commercial look", "기술로 내일을 설계합니다", 5),
                new(null, "Close-up of engineers collaborating over a glowing product prototype in a clean high-tech lab, shallow depth of field, soft key light, smooth orbit", "현장에서 검증된 혁신", 5),
                new(null, "Hero shot of the flagship product on a reflective pedestal, volumetric light sweep, confident slow push-in, brand commercial finale", "함께 만드는 더 나은 미래", 5),
            },
            DefaultTemplateBgmId, null, DefaultTemplateBgmVolumePct, AutoSubtitles: true);

    /// <summary>🎬 [#13] 기본 시네마틱 모션 프리셋 5종(오버슈트·스태거·오빗·패럴랙스·휩 팬).</summary>
    public static IReadOnlyList<CinematicMotionPreset> DefaultMotionPresets => CinematicMotionPresets.All;

    /// <summary>디렉터리에 저장된 구성 파일(.pfspreset.json)이 하나라도 있으면 true(접근 불가 = false).</summary>
    public static bool HasSavedPresets(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory)) return false;
        try
        {
            if (!Directory.Exists(directory)) return false;
            using var e = Directory.EnumerateFiles(directory, "*" + FileExtension, SearchOption.TopDirectoryOnly).GetEnumerator();
            return e.MoveNext();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
    }

    private static readonly JsonSerializerOptions WriteOpts = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static string Serialize(StoryboardPreset preset)
    {
        ArgumentNullException.ThrowIfNull(preset);
        var cuts = new JsonArray();
        foreach (var c in preset.Cuts)
        {
            var o = new JsonObject
            {
                ["imagePath"] = c.ImagePath,
                ["prompt"] = c.Prompt,
                ["caption"] = c.Caption,
                ["durationSec"] = c.DurationSec,
            };
            if (CinematicMotionPresets.FindByKey(c.Motion) is { } motion) o["motion"] = motion.Key;   // 지정된 컷만 기록(기존 파일과 바이트 호환)
            cuts.Add(o);
        }
        var root = new JsonObject
        {
            ["kind"] = Kind,
            ["version"] = SchemaVersion,
            ["title"] = preset.Title,
            ["cuts"] = cuts,
            ["bgm"] = new JsonObject
            {
                ["choice"] = preset.BgmChoice,
                ["path"] = preset.BgmPath,
                ["volumePct"] = preset.BgmVolumePct,
            },
            ["autoSubtitles"] = preset.AutoSubtitles,
        };
        return root.ToJsonString(WriteOpts);
    }

    /// <summary>스키마 검증 후 역직렬화 — 실패 시 false + 사유.</summary>
    public static bool TryDeserialize(string? json, out StoryboardPreset? preset, out string? error)
    {
        preset = null;
        if (string.IsNullOrWhiteSpace(json)) { error = "빈 프리셋 파일"; return false; }
        JsonObject? root;
        try { root = JsonNode.Parse(json) as JsonObject; }
        catch (JsonException) { error = "JSON 형식 오류"; return false; }
        if (root is null) { error = "JSON 객체가 아님"; return false; }
        if (!string.Equals(Str(root["kind"]), Kind, StringComparison.Ordinal)) { error = "PromptFlow Studio 구성 파일이 아님"; return false; }
        var ver = Int(root["version"]);
        if (ver is null || ver.Value < 1 || ver.Value > SchemaVersion) { error = "지원하지 않는 버전"; return false; }
        if (root["cuts"] is not JsonArray arr || arr.Count == 0) { error = "컷 목록 없음"; return false; }
        if (arr.Count > MaxCuts) { error = "컷이 너무 많음(최대 " + MaxCuts.ToString(CultureInfo.InvariantCulture) + "컷)"; return false; }
        var cuts = new List<StoryboardPresetCut>(arr.Count);
        for (var i = 0; i < arr.Count; i++)
        {
            if (arr[i] is not JsonObject c) { error = "컷 " + (i + 1).ToString(CultureInfo.InvariantCulture) + " 형식 오류"; return false; }
            var prompt = Str(c["prompt"]) ?? "";
            if (prompt.Length > MaxPromptLength) prompt = prompt[..MaxPromptLength];
            var caption = Str(c["caption"]);
            if (caption is { Length: > MaxCaptionLength }) caption = caption[..MaxCaptionLength];
            var dur = Dbl(c["durationSec"]) ?? 0;
            if (!double.IsFinite(dur) || dur < 0 || dur > 60) dur = 0;
            cuts.Add(new StoryboardPresetCut(NullIfBlank(Str(c["imagePath"])), prompt, NullIfBlank(caption), dur,
                                             CinematicMotionPresets.FindByKey(Str(c["motion"]))?.Key));   // 모르는 키는 조용히 '없음'
        }
        var bgm = root["bgm"] as JsonObject;
        var vol = Int(bgm?["volumePct"]) ?? PromptFlowStudio.Services.Render.StitchBgm.DefaultVolumePct;
        preset = new StoryboardPreset(NullIfBlank(Str(root["title"])), cuts, NullIfBlank(Str(bgm?["choice"])), NullIfBlank(Str(bgm?["path"])),
                                      PromptFlowStudio.Services.Render.StitchBgm.ClampVolume(vol), Bool(root["autoSubtitles"]) ?? false);
        error = null;
        return true;
    }

    /// <summary>파일명 — 제목(파일명 금지 문자 제거 · 최대 40자, 없으면 storyboard) + 시각.</summary>
    public static string BuildFileName(string? title, DateTime now)
    {
        var sb = new StringBuilder(48);
        var invalid = Path.GetInvalidFileNameChars();
        foreach (var ch in (title ?? "").Trim())
        {
            if (sb.Length >= 40) break;
            sb.Append(Array.IndexOf(invalid, ch) >= 0 || char.IsWhiteSpace(ch) ? '_' : ch);
        }
        var stem = sb.Length == 0 ? "storyboard" : sb.ToString();
        return stem + "_" + now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture) + FileExtension;
    }

    /// <summary>원자적 저장 — 성공 시 경로, 실패 시 null(로그).</summary>
    public static string? Save(string directory, StoryboardPreset preset, DateTime now)
    {
        ArgumentNullException.ThrowIfNull(directory);
        ArgumentNullException.ThrowIfNull(preset);
        var path = Path.Combine(directory, BuildFileName(preset.Title, now));
        var tmp = path + ".tmp";
        try
        {
            Directory.CreateDirectory(directory);
            File.WriteAllText(tmp, Serialize(preset), new UTF8Encoding(false));
            File.Move(tmp, path, overwrite: true);
            return path;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            Program.Log("StoryboardPreset.Save", ex);
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            return null;
        }
    }

    /// <summary>파일 불러오기 — 존재 · 크기 상한 · 스키마 검증.</summary>
    public static bool TryLoad(string? path, out StoryboardPreset? preset, out string? error)
    {
        preset = null;
        try
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) { error = "파일 없음"; return false; }
            if (new FileInfo(path).Length > MaxFileBytes) { error = "파일이 너무 큼(최대 1MB)"; return false; }
            return TryDeserialize(File.ReadAllText(path, Encoding.UTF8), out preset, out error);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            Program.Log("StoryboardPreset.Load", ex);
            error = "파일 읽기 실패";
            return false;
        }
    }

    private static string? NullIfBlank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    private static string? Str(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static int? Int(JsonNode? n)
    {
        if (n is not JsonValue v) return null;
        if (v.TryGetValue<int>(out var i)) return i;
        return v.TryGetValue<double>(out var d) && double.IsFinite(d) && d >= int.MinValue && d <= int.MaxValue ? (int)d : null;
    }

    private static double? Dbl(JsonNode? n) => n is JsonValue v && v.TryGetValue<double>(out var d) ? d : null;

    private static bool? Bool(JsonNode? n) => n is JsonValue v && v.TryGetValue<bool>(out var b) ? b : null;
}
