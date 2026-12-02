using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;

namespace PromptFlowStudio.Services.Prompt;

/// <summary>🎭 캐릭터/시리즈 슬롯 — 외모 앵커 · 무드 큐 · 고정 시드 · 첫 프레임 참조 이미지(볼트 소유 사본).</summary>
public sealed record CharacterSeedSlot(
    Guid Id, string Name, string SubjectAppearanceAnchor, string StyleMoodCue, int? PinnedSeed, string? ReferenceImagePath, DateTime UpdatedUtc)
{
    /// <summary>주입용 결합 앵커 — 외모 앵커 + (무드 큐).</summary>
    public string ComposedAnchor => StyleMoodCue.Length == 0 ? SubjectAppearanceAnchor : SubjectAppearanceAnchor + ", " + StyleMoodCue;
}

/// <summary>슬롯 적용 해석 결과 — 참조 이미지가 디스크에서 사라졌으면 <see cref="ReferenceMissing"/>(앵커·시드는 그대로 적용).</summary>
public readonly record struct CharacterSlotApplication(string Name, string Anchor, string StyleMoodCue, int? Seed, string? ReferenceImagePath, bool ReferenceMissing);

/// <summary>저장/삭제 결과(한국어 안내 포함).</summary>
public readonly record struct CharacterVaultResult(bool Ok, CharacterSeedSlot? Slot, string Message);

/// <summary>
/// [PromptFlowStudio] 🎭 캐릭터 & 시리즈 시드 뱅크 — %LocalAppData%\PromptFlowStudio\character_seed_vault.json 영속(최대 20 슬롯).
///   ▸ 지연 로드 · lock 직렬화 · 임시파일 → 원자 교체 · 손상 시 <c>.corrupt</c> 백업 [부분 구제] 후 빈 뱅크로 복구.
///   ▸ 참조 이미지는 볼트 옆 <c>_vault_refs/</c> 로 복사(임시 _uploads 정리 · 캐시 Prune · ClearImage 삭제로부터 보호).
///   ▸ 이름/앵커 제어문자 제거 · 공백 정규화 · 길이 상한 · 동일 이름 재저장은 덮어쓰기(Id 유지) · 슬롯 가득 시 신규 거부(무음 축출 없음).
/// </summary>
public sealed class CharacterSeedVaultService
{
    public const string FileName = "character_seed_vault.json";
    public const string RefsFolderName = "_vault_refs";
    public const int MaxSlots = 20, MaxNameLength = 40, MaxAnchorLength = 400, MaxCueLength = 240;
    /// <summary>참조 이미지 상한(32MB) — 초과 시 이미지만 제외하고 슬롯은 저장.</summary>
    public const long MaxReferenceBytes = 32L * 1024 * 1024;

    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };
    private readonly object _gate = new();
    private List<CharacterSeedSlot>? _items;

    public string StoragePath { get; }
    /// <summary>볼트 소유 참조 이미지 폴더(<c>&lt;볼트 폴더&gt;/_vault_refs</c>).</summary>
    public string RefsDirectory { get; }

    /// <summary>슬롯 변경 통지(저장·삭제). 구독자 예외는 격리.</summary>
    public event Action? Changed;

    public CharacterSeedVaultService() : this(null) { }

    public CharacterSeedVaultService(string? storagePath)
    {
        StoragePath = string.IsNullOrWhiteSpace(storagePath)
            ? Path.Combine(global::PromptFlowStudio.Services.Platform.AppDataPaths.LocalAppData, "PromptFlowStudio", FileName)
            : storagePath;
        RefsDirectory = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(StoragePath)) ?? ".", RefsFolderName);
    }

    /// <summary>최신 갱신 순 스냅숏. 파일 없음/손상이면 빈 목록.</summary>
    public IReadOnlyList<CharacterSeedSlot> GetAll()
    {
        lock (_gate) return EnsureLocked().ToArray();
    }

    public CharacterSeedSlot? Find(Guid id)
    {
        lock (_gate)
        {
            var list = EnsureLocked();
            for (var i = 0; i < list.Count; i++) if (list[i].Id == id) return list[i];
            return null;
        }
    }

    /// <summary>
    /// 슬롯 저장 — 동일 이름(대소문자 무시)은 덮어쓰기. 빈 이름/앵커 · 신규 21번째 슬롯은 거부(파일 불변).
    /// 참조 이미지는 PNG/JPG 이고 존재할 때만 볼트로 복사, 없거나 형식 불가면 이미지 없이 저장.
    /// </summary>
    public CharacterVaultResult Save(string? name, string? subjectAppearanceAnchor, string? styleMoodCue = null, int? pinnedSeed = null, string? referenceImagePath = null)
    {
        var n = Sanitize(name, MaxNameLength);
        var a = Sanitize(subjectAppearanceAnchor, MaxAnchorLength);
        var c = Sanitize(styleMoodCue, MaxCueLength);
        if (n.Length == 0) return new(false, null, "슬롯 이름이 비어 있습니다.");
        if (a.Length == 0) return new(false, null, "외모 앵커(주인공·의상·특징)가 비어 있습니다.");
        var seed = pinnedSeed is > 0 ? pinnedSeed : null;

        CharacterSeedSlot saved;
        string note = "";
        lock (_gate)
        {
            var list = EnsureLocked();
            var idx = list.FindIndex(x => string.Equals(x.Name, n, StringComparison.OrdinalIgnoreCase));
            if (idx < 0 && list.Count >= MaxSlots)
                return new(false, null, "슬롯이 가득 찼습니다(최대 " + MaxSlots.ToString(System.Globalization.CultureInfo.InvariantCulture) + "개) — 기존 슬롯을 삭제하거나 같은 이름으로 덮어쓰세요.");
            var prev = idx >= 0 ? list[idx] : null;
            var id = prev?.Id ?? Guid.NewGuid();

            string? refPath = prev?.ReferenceImagePath;
            if (!string.IsNullOrWhiteSpace(referenceImagePath))
            {
                var copied = ImportReference(referenceImagePath, id);
                if (copied is not null)
                {
                    if (prev?.ReferenceImagePath is { } old && !string.Equals(old, copied, StringComparison.OrdinalIgnoreCase)) TryDeleteOwned(old);
                    refPath = copied;
                }
                else note = " · ⚠ 참조 이미지 제외(파일 없음/형식 불가)";
            }

            saved = new CharacterSeedSlot(id, n, a, c, seed, refPath, DateTime.UtcNow);
            if (idx >= 0) list.RemoveAt(idx);
            list.Insert(0, saved);
            PersistLocked(list);
        }
        RaiseChanged();
        return new(true, saved, "🎭 캐릭터 슬롯 저장됨 · " + saved.Name + note);
    }

    /// <summary>Id 삭제 — 볼트 소유 참조 이미지도 정리. 없으면 false(파일 불변).</summary>
    public bool Delete(Guid id)
    {
        lock (_gate)
        {
            var list = EnsureLocked();
            var idx = list.FindIndex(x => x.Id == id);
            if (idx < 0) return false;
            var refPath = list[idx].ReferenceImagePath;
            list.RemoveAt(idx);
            PersistLocked(list);
            if (refPath is not null) TryDeleteOwned(refPath);
        }
        RaiseChanged();
        return true;
    }

    /// <summary>슬롯 → 적용 값 해석. 참조 이미지가 삭제/이동됐으면 이미지 없이(앵커·시드 유지) <c>ReferenceMissing=true</c>.</summary>
    public static CharacterSlotApplication Resolve(CharacterSeedSlot slot)
    {
        ArgumentNullException.ThrowIfNull(slot);
        var r = slot.ReferenceImagePath;
        var exists = false;
        if (!string.IsNullOrWhiteSpace(r))
        {
            try { exists = File.Exists(r); }
            catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException) { }
        }
        return new CharacterSlotApplication(slot.Name, slot.ComposedAnchor, slot.StyleMoodCue, slot.PinnedSeed is > 0 ? slot.PinnedSeed : null,
            exists ? r : null, !string.IsNullOrWhiteSpace(r) && !exists);
    }

    /// <summary>
    /// 볼트 참조 이미지를 작업용 사본으로 복제(<paramref name="destDir"/>) — 작업실 ClearImage · 미리보기 교체가 볼트 원본을 지우지 않게.
    /// 원본 부재/복사 실패 시 null(T2V 폴백).
    /// </summary>
    public static string? StageWorkingCopy(string? vaultReferencePath, string destDir)
    {
        if (string.IsNullOrWhiteSpace(vaultReferencePath) || string.IsNullOrWhiteSpace(destDir)) return null;
        try
        {
            if (!File.Exists(vaultReferencePath)) return null;
            Directory.CreateDirectory(destDir);
            var copy = Path.Combine(destDir, "vault_" + Guid.NewGuid().ToString("N") + Path.GetExtension(vaultReferencePath).ToLowerInvariant());
            File.Copy(vaultReferencePath, copy, overwrite: false);
            return copy;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            Program.Log("CharacterVault.StageCopy", ex);
            return null;
        }
    }

    /// <summary>
    /// 프롬프트 선두에 캐릭터 앵커 주입(멱등) — 직전에 주입한 앵커(<paramref name="previousAnchor"/>)는 먼저 걷어내 슬롯 교체 시 누적 없음.
    /// 결과는 <see cref="PromptSynthesizerService.MaxCharacterLimit"/> 이내(앵커 우선 · 본문 절삭).
    /// </summary>
    public static string InjectAnchor(string? prompt, string? anchor, string? previousAnchor = null)
    {
        var body = (prompt ?? "").Trim();
        if (!string.IsNullOrEmpty(previousAnchor) && body.StartsWith(previousAnchor, StringComparison.Ordinal))
            body = body[previousAnchor.Length..].TrimStart(',', ' ');
        var a = (anchor ?? "").Trim();
        if (a.Length == 0) return body;
        if (body.StartsWith(a, StringComparison.Ordinal)) return body;
        var max = PromptSynthesizerService.MaxCharacterLimit;
        if (a.Length >= max) return a[..max];
        var joined = body.Length == 0 ? a : a + ", " + body;
        return joined.Length <= max ? joined : TrimEnd(joined, max);
    }

    /// <summary>Workspace long 시드 → 슬롯 int 시드. 0 이하 · int 범위 초과는 null(값을 접어 재현성을 깨지 않음).</summary>
    public static int? ToPinnedSeed(long? seed) => seed is > 0 and <= int.MaxValue ? (int)seed.Value : null;

    /// <summary>제어문자(개행·탭 포함) → 공백, 연속 공백 1칸, 앞뒤 트림, 상한 절삭(서로게이트 쌍 보존).</summary>
    public static string Sanitize(string? value, int maxLength)
    {
        if (string.IsNullOrEmpty(value)) return "";
        var sb = new StringBuilder(Math.Min(value.Length, maxLength + 8));
        var pendingSpace = false;
        foreach (var ch in value)
        {
            var isSpace = char.IsWhiteSpace(ch) || char.IsControl(ch) || ch == (char)0x200B || ch == (char)0xFEFF;   // zero-width space, BOM
            if (isSpace) { pendingSpace = sb.Length > 0; continue; }
            if (pendingSpace) { sb.Append(' '); pendingSpace = false; }
            sb.Append(ch);
        }
        var s = sb.ToString();
        return s.Length <= maxLength ? s : TrimEnd(s, maxLength);
    }

    /// <summary>참조 경로가 볼트 소유(<c>_vault_refs</c>) 폴더 안인지.</summary>
    public bool IsVaultOwned(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        try
        {
            var full = Path.GetFullPath(path);
            var root = RefsDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            return full.StartsWith(root, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
    }

    private static string TrimEnd(string s, int max)
    {
        var cut = max;
        if (cut > 0 && char.IsHighSurrogate(s[cut - 1])) cut--;
        return s[..cut].TrimEnd();
    }

    private static bool IsSupportedImage(string path)
    {
        var ext = Path.GetExtension(path);
        return ext.Equals(".png", StringComparison.OrdinalIgnoreCase) || ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase) || ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>임시 첫 프레임/업로드 이미지를 <c>_vault_refs</c> 로 복사 — 이미 볼트 소유면 그대로. 실패/부재/형식 불가 null.</summary>
    private string? ImportReference(string source, Guid id)
    {
        try
        {
            if (!IsSupportedImage(source) || !File.Exists(source)) return null;
            if (IsVaultOwned(source)) return Path.GetFullPath(source);
            if (new FileInfo(source).Length is <= 0 or > MaxReferenceBytes) return null;
            Directory.CreateDirectory(RefsDirectory);
            var dest = Path.Combine(RefsDirectory, id.ToString("N") + "_" + DateTime.UtcNow.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture) + Path.GetExtension(source).ToLowerInvariant());
            File.Copy(source, dest, overwrite: true);
            return dest;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            Program.Log("CharacterVault.ImportRef", ex);
            return null;
        }
    }

    private void TryDeleteOwned(string path)
    {
        if (!IsVaultOwned(path)) return;   // 볼트 밖(사용자 원본) 파일은 절대 삭제하지 않음
        try { if (File.Exists(path)) File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private void RaiseChanged()
    {
        try { Changed?.Invoke(); }
        catch (Exception ex) { Program.Log("CharacterVault.Changed", ex); }
    }

    private List<CharacterSeedSlot> EnsureLocked()
    {
        if (_items is not null) return _items;
        _items = new List<CharacterSeedSlot>();
        try
        {
            if (!File.Exists(StoragePath)) return _items;
            var arr = JsonSerializer.Deserialize<CharacterSeedSlot[]>(File.ReadAllText(StoragePath, Encoding.UTF8), JsonOpts);
            if (arr is null) return _items;
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var x in arr)
            {
                if (x is null || x.Id == Guid.Empty) continue;
                var n = Sanitize(x.Name, MaxNameLength);
                var a = Sanitize(x.SubjectAppearanceAnchor, MaxAnchorLength);
                if (n.Length == 0 || a.Length == 0 || !names.Add(n)) continue;   // 외부 편집 손상/중복 이름 제거
                _items.Add(x with
                {
                    Name = n,
                    SubjectAppearanceAnchor = a,
                    StyleMoodCue = Sanitize(x.StyleMoodCue, MaxCueLength),
                    PinnedSeed = x.PinnedSeed is > 0 ? x.PinnedSeed : null,
                    ReferenceImagePath = string.IsNullOrWhiteSpace(x.ReferenceImagePath) ? null : x.ReferenceImagePath,
                });
                if (_items.Count >= MaxSlots) break;
            }
        }
        catch (JsonException)
        {
            // [부분 구제] 손상 파일은 .corrupt 로 보존 후 빈 뱅크로 복구(다음 저장이 덮어써도 원본 유지).
            try { File.Copy(StoragePath, StoragePath + ".corrupt", overwrite: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Program.Log("CharacterVault.Load", ex); }
        return _items;
    }

    private void PersistLocked(List<CharacterSeedSlot> list)
    {
        var dir = Path.GetDirectoryName(StoragePath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var tmp = StoragePath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(list, JsonOpts), new UTF8Encoding(false));
        File.Move(tmp, StoragePath, overwrite: true);
    }
}
