using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using PromptFlowStudio.Services.Media;

namespace PromptFlowStudio.Services.Ui;

/// <summary>MP4 검증 결과(Ok=false 면 사유 한국어).</summary>
public readonly record struct LoginBackgroundValidation(bool Ok, string MessageKorean, long SizeBytes);

/// <summary>로그인 화면이 실제로 재생할 배경(사용자 지정 없음/파일 소실 → 기본 배경 + 경고).</summary>
public readonly record struct LoginBackgroundResolution(string Url, bool IsCustom, string? ConfiguredPath, string? WarningKorean);

/// <summary>설정 화면 추천 후보 1건(15초 앰비언트 우선).</summary>
public readonly record struct LoginBackgroundCandidate(string FullPath, string FileName, long SizeBytes, DateTime ModifiedUtc, bool IsAmbient15s);

/// <summary>저장/복원 결과.</summary>
public readonly record struct LoginBackgroundSaveResult(bool Ok, string MessageKorean, string? StoredPath);

/// <summary>
/// 🎬 PLUTO CORE 로그인 배경 영상 설정 — 순수 BCL · throw 없음(공개 API).
///   ▸ 저장 전 검증: 존재 · .mp4 · 최소 크기 · 읽기 가능 · ISO-BMFF <c>ftyp</c> 시그니처.
///   ▸ 미디어 루트 밖 파일은 <c>{MediaRoot}/_branding/login_bg_{시각}.mp4</c> 로 복사(가상 호스트로만 재생 가능 · 원본 이동/삭제에도 유지).
///     매 저장마다 고유 파일명 → 재생 중 핸들과 덮어쓰기 충돌 없음. 이전 관리 사본은 베스트 에포트 정리.
///   ▸ 설정 파일 <c>login_background.json</c>(원자 저장). 지정 파일이 사라지면 기본 배경으로 폴백 + 경고.
/// </summary>
public sealed class LoginBackgroundService
{
    public const string FileName = "login_background.json";
    /// <summary>번들 기본 배경(wwwroot) — 부재 시 로그인 화면 그라디언트(다크 네이비)가 그대로 노출.</summary>
    public const string DefaultUrl = "media/oled_flow_bg.mp4";
    public const string BrandingFolder = "_branding";
    public const string ManagedPrefix = "login_bg_";
    /// <summary>정상 MP4 최소 크기(바이트) — 0바이트/잘린 렌더 산출물 차단.</summary>
    public const long MinBytes = 16 * 1024;
    public const int DefaultCandidateLimit = 24;
    /// <summary>후보 스캔 상한(파일 수) — 거대한 미디어 폴더에서도 설정 화면이 멈추지 않게.</summary>
    public const int MaxScanFiles = 4000;

    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    /// <summary>로그인 폼 가독성 오버레이(배경 어두움) 범위 · 기본값(%).</summary>
    public const int MinOverlayPercent = 20;
    public const int MaxOverlayPercent = 85;
    public const int DefaultOverlayPercent = 55;

    private sealed class Dto { public string? Path { get; set; } public string? SourcePath { get; set; } public int? OverlayPercent { get; set; } public string? SavedUtc { get; set; } }

    private readonly object _gate = new();
    private readonly Func<string, string> _toUrl;
    private string? _path;
    private string? _sourcePath;
    private int _saving;
    private int _overlay = DefaultOverlayPercent;

    public string StorePath { get; }
    public string MediaRoot { get; }
    public string BrandingDir => System.IO.Path.Combine(MediaRoot, BrandingFolder);

    /// <summary>설정 변경(저장/복원) 알림 — 구독자 예외 격리.</summary>
    public event Action? Changed;

    public LoginBackgroundService(ILocalMediaService media)
        : this(System.IO.Path.Combine(Account.LicenseService.DataAreaRoot(), FileName), media.MediaRoot, media.ToPlaybackUrl) { }

    /// <param name="storePath">설정 JSON 경로(테스트 주입).</param>
    /// <param name="mediaRoot">가상 호스트 매핑 루트.</param>
    /// <param name="toPlaybackUrl">로컬 경로 → 재생 URL.</param>
    public LoginBackgroundService(string storePath, string mediaRoot, Func<string, string> toPlaybackUrl)
    {
        StorePath = storePath;
        MediaRoot = mediaRoot;
        _toUrl = toPlaybackUrl ?? throw new ArgumentNullException(nameof(toPlaybackUrl));
        Load();
    }

    /// <summary>현재 지정된 배경 파일 경로(미지정 → null).</summary>
    public string? ConfiguredPath { get { lock (_gate) return _path; } }

    /// <summary>원본 선택 경로(관리 사본으로 복사된 경우 원래 파일 · 표시용).</summary>
    public string? SourcePath { get { lock (_gate) return _sourcePath; } }

    /// <summary>배경 어두움 오버레이(%) — 항상 [<see cref="MinOverlayPercent"/>, <see cref="MaxOverlayPercent"/>].</summary>
    public int OverlayOpacityPercent { get { lock (_gate) return _overlay; } }

    /// <summary>CSS <c>opacity</c> 값(InvariantCulture · 예: "0.55").</summary>
    public string OverlayOpacityCss => OpacityCss(OverlayOpacityPercent);

    /// <summary>오버레이 % → CSS opacity 문자열(범위 클램프 포함).</summary>
    public static string OpacityCss(int percent) => (ClampOverlay(percent) / 100.0).ToString("0.00", CultureInfo.InvariantCulture);

    /// <summary>오버레이 % 클램프 — 너무 밝으면 폼 가독성 상실, 너무 어두우면 배경 영상 무의미.</summary>
    public static int ClampOverlay(int percent) => Math.Clamp(percent, MinOverlayPercent, MaxOverlayPercent);

    /// <summary>오버레이 % 저장(클램프 · 원자 저장 · 동일 값이면 쓰기 생략). 반환 = 저장(또는 변경 없음) 성공.</summary>
    public bool SetOverlayOpacity(int percent)
    {
        var v = ClampOverlay(percent);
        string? path, source;
        lock (_gate)
        {
            if (_overlay == v) return true;
            path = _path;
            source = _sourcePath;
        }
        if (!Persist(path, source, v)) return false;
        Raise();
        return true;
    }

    /// <summary>저장 진행 중(중복 클릭 차단 표시용).</summary>
    public bool IsSaving => Volatile.Read(ref _saving) != 0;

    /// <summary>재생할 배경 해석 — 지정 파일이 없으면 기본 배경 + 경고(절대 throw 하지 않음).</summary>
    public LoginBackgroundResolution Resolve()
    {
        var p = ConfiguredPath;
        if (string.IsNullOrWhiteSpace(p)) return new(DefaultUrl, false, null, null);
        try
        {
            var fi = new FileInfo(p);
            if (!fi.Exists) return new(DefaultUrl, false, p, "지정한 로그인 배경 영상을 찾을 수 없어 기본 배경을 사용합니다(" + fi.Name + ").");
            if (fi.Length < MinBytes) return new(DefaultUrl, false, p, "지정한 로그인 배경 영상이 손상되어 기본 배경을 사용합니다(" + fi.Name + ").");
            return new(_toUrl(fi.FullName), true, p, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return new(DefaultUrl, false, p, "로그인 배경 경로를 읽을 수 없어 기본 배경을 사용합니다.");
        }
    }

    /// <summary>MP4 검증 — 존재 · 확장자 · 최소 크기 · 읽기 가능 · <c>ftyp</c> 박스.</summary>
    public static LoginBackgroundValidation Validate(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return new(false, "영상 파일을 선택하세요.", 0);
        try
        {
            var full = System.IO.Path.GetFullPath(path.Trim().Trim('"'));
            if (!string.Equals(System.IO.Path.GetExtension(full), ".mp4", StringComparison.OrdinalIgnoreCase))
                return new(false, "MP4(.mp4) 파일만 로그인 배경으로 사용할 수 있습니다.", 0);
            var fi = new FileInfo(full);
            if (!fi.Exists) return new(false, "파일을 찾을 수 없습니다: " + fi.Name, 0);
            if (fi.Length < MinBytes) return new(false, "파일이 비어 있거나 너무 작습니다(" + FormatSize(fi.Length) + ") — 렌더가 완료된 영상을 선택하세요.", fi.Length);
            Span<byte> head = stackalloc byte[12];
            using (var fs = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                var read = 0;
                while (read < head.Length) { var n = fs.Read(head[read..]); if (n <= 0) break; read += n; }
                if (read < head.Length) return new(false, "파일을 끝까지 읽을 수 없습니다.", fi.Length);
            }
            if (head[4] != (byte)'f' || head[5] != (byte)'t' || head[6] != (byte)'y' || head[7] != (byte)'p')
                return new(false, "유효한 MP4 영상이 아닙니다(ftyp 헤더 없음).", fi.Length);
            return new(true, "✅ 재생 가능한 MP4 · " + FormatSize(fi.Length), fi.Length);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            return new(false, "파일을 읽을 수 없습니다(다른 프로그램이 사용 중이거나 권한 없음).", 0);
        }
    }

    /// <summary>
    /// 검증 → (미디어 루트 밖이면 관리 사본 복사) → 원자 저장 → <see cref="Changed"/>. 저장 중 재호출은 즉시 거절(중복 클릭 차단).
    /// </summary>
    public async Task<LoginBackgroundSaveResult> SetAsync(string? sourcePath, CancellationToken ct = default)
    {
        if (Interlocked.CompareExchange(ref _saving, 1, 0) != 0) return new(false, "이미 저장 중입니다 — 잠시만 기다려 주세요.", null);
        string? tmp = null;   // 복사 중 실패/취소 시 남는 .part 조각 — finally 에서 정리(디스크 누수 방지)
        try
        {
            var v = Validate(sourcePath);
            if (!v.Ok) return new(false, v.MessageKorean, null);
            var full = System.IO.Path.GetFullPath(sourcePath!.Trim().Trim('"'));
            var stored = full;
            var copied = false;
            if (!IsUnderMediaRoot(full))
            {
                Directory.CreateDirectory(BrandingDir);
                stored = System.IO.Path.Combine(BrandingDir, ManagedPrefix + DateTime.UtcNow.ToString("yyyyMMdd_HHmmss_fff", CultureInfo.InvariantCulture) + ".mp4");
                tmp = stored + ".part";
                await using (var src = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 81920, useAsync: true))
                await using (var dst = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                    await src.CopyToAsync(dst, 81920, ct).ConfigureAwait(false);
                File.Move(tmp, stored);
                tmp = null;
                copied = true;
            }
            if (!Persist(stored, full, OverlayOpacityPercent))
            {
                if (copied) TryDelete(stored);   // 설정 미반영 관리 사본은 고아 — 즉시 정리
                return new(false, "설정을 저장하지 못했습니다(디스크 권한 확인).", null);
            }
            CleanupManaged(stored);
            Raise();
            return new(true, "🎬 PLUTO CORE 로그인 배경으로 저장했습니다 · " + System.IO.Path.GetFileName(full), stored);
        }
        catch (OperationCanceledException) { return new(false, "저장을 취소했습니다.", null); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            Program.Log("LoginBackground.Set", ex);
            return new(false, "영상 복사/저장에 실패했습니다: " + ex.GetType().Name, null);
        }
        finally
        {
            if (tmp is not null) TryDelete(tmp);
            Volatile.Write(ref _saving, 0);
        }
    }

    /// <summary>기본 배경으로 복원 — 설정 해제 + 관리 사본 정리(재생 중 잠금은 다음 저장 때 재시도).</summary>
    public LoginBackgroundSaveResult Reset()
    {
        if (Volatile.Read(ref _saving) != 0) return new(false, "저장 중에는 복원할 수 없습니다.", null);
        if (ConfiguredPath is null) return new(true, "이미 기본 배경을 사용 중입니다.", null);
        if (!Persist(null, null, OverlayOpacityPercent)) return new(false, "설정을 저장하지 못했습니다(디스크 권한 확인).", null);
        CleanupManaged(null);
        Raise();
        return new(true, "↩️ 기본 배경으로 복원했습니다.", null);
    }

    /// <summary>
    /// 미디어 루트의 MP4 후보(관리 폴더 제외) — 15초 앰비언트(<c>*_15s.mp4</c> · <c>ambient</c>) 우선, 그다음 최신순. 상한 <paramref name="max"/>.
    /// </summary>
    public List<LoginBackgroundCandidate> ListCandidates(int max = DefaultCandidateLimit)
    {
        var list = new List<LoginBackgroundCandidate>(Math.Clamp(max, 0, 256));
        if (max <= 0) return list;
        try
        {
            if (!Directory.Exists(MediaRoot)) return list;
            var opts = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, MatchCasing = MatchCasing.CaseInsensitive };
            var branding = System.IO.Path.GetFullPath(BrandingDir) + System.IO.Path.DirectorySeparatorChar;
            var all = new List<LoginBackgroundCandidate>(64);
            var scanned = 0;
            foreach (var f in Directory.EnumerateFiles(MediaRoot, "*.mp4", opts))
            {
                if (++scanned > MaxScanFiles) break;
                if (f.StartsWith(branding, StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    var fi = new FileInfo(f);
                    if (fi.Length < MinBytes) continue;
                    all.Add(new LoginBackgroundCandidate(fi.FullName, fi.Name, fi.Length, fi.LastWriteTimeUtc, IsAmbient15s(fi.Name)));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            all.Sort(static (a, b) => a.IsAmbient15s != b.IsAmbient15s ? (a.IsAmbient15s ? -1 : 1) : b.ModifiedUtc.CompareTo(a.ModifiedUtc));
            for (var i = 0; i < all.Count && list.Count < max; i++) list.Add(all[i]);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { Program.Log("LoginBackground.List", ex); }
        return list;
    }

    /// <summary>15초 앰비언트 클립 판정 — 파일명 <c>_15s</c> 접미 또는 <c>ambient</c> 포함.</summary>
    public static bool IsAmbient15s(string? fileName)
    {
        if (string.IsNullOrEmpty(fileName)) return false;
        var n = System.IO.Path.GetFileNameWithoutExtension(fileName);
        return n.EndsWith("_15s", StringComparison.OrdinalIgnoreCase) || n.Contains("ambient", StringComparison.OrdinalIgnoreCase);
    }

    public static string FormatSize(long bytes)
        => bytes >= 1024L * 1024 ? (bytes / (1024.0 * 1024)).ToString("0.0", CultureInfo.InvariantCulture) + " MB"
         : (bytes / 1024.0).ToString("0", CultureInfo.InvariantCulture) + " KB";

    /// <summary>미디어 루트(가상 호스트 매핑) 하위 파일인지 — 밖이면 저장 시 관리 사본 복사.</summary>
    public bool IsUnderMediaRoot(string full)
    {
        try
        {
            var rel = System.IO.Path.GetRelativePath(System.IO.Path.GetFullPath(MediaRoot), full);
            return !(rel.StartsWith("..", StringComparison.Ordinal) || System.IO.Path.IsPathRooted(rel));
        }
        catch (ArgumentException) { return false; }
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(StorePath)) return;
            var d = JsonSerializer.Deserialize<Dto>(File.ReadAllText(StorePath));
            lock (_gate)
            {
                _path = string.IsNullOrWhiteSpace(d?.Path) ? null : d!.Path;
                _sourcePath = string.IsNullOrWhiteSpace(d?.SourcePath) ? _path : d!.SourcePath;
                _overlay = d?.OverlayPercent is int op ? ClampOverlay(op) : DefaultOverlayPercent;   // 수기 편집 · 구버전 파일 → 클램프/기본값
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            Program.Log("LoginBackground.Load", ex);   // 손상 → 기본 배경(Graceful)
        }
    }

    private bool Persist(string? path, string? source, int overlay)
    {
        lock (_gate)
        {
            var tmp = StorePath + ".tmp";
            try
            {
                var dir = System.IO.Path.GetDirectoryName(StorePath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.WriteAllText(tmp, JsonSerializer.Serialize(new Dto { Path = path, SourcePath = source, OverlayPercent = overlay, SavedUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture) }, JsonOpts));
                File.Move(tmp, StorePath, overwrite: true);
                _path = path;
                _sourcePath = source;
                _overlay = overlay;
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                TryDelete(tmp);
                Program.Log("LoginBackground.Persist", ex);
                return false;
            }
        }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>현재 사본 외 관리 사본 삭제(잠김 · 권한 오류 무시 — 다음 저장 때 재시도).</summary>
    private void CleanupManaged(string? keep)
    {
        try
        {
            if (!Directory.Exists(BrandingDir)) return;
            foreach (var f in Directory.EnumerateFiles(BrandingDir, ManagedPrefix + "*"))
            {
                if (keep is not null && string.Equals(System.IO.Path.GetFullPath(f), System.IO.Path.GetFullPath(keep), StringComparison.OrdinalIgnoreCase)) continue;
                try { File.Delete(f); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private void Raise()
    {
        var h = Changed;
        if (h is null) return;
        foreach (var d in h.GetInvocationList())
        {
            try { ((Action)d)(); } catch (Exception ex) { Program.Log("LoginBackground.Changed", ex); }
        }
    }
}
