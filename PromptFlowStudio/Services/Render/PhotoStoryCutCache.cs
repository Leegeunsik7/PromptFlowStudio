using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace PromptFlowStudio.Services.Render;

/// <summary>
/// ♻ 포토 스토리 컷 캐시 — 컷 1개 렌더 결과(표준 규격 무음 클립)를 <c>(소스 파일 지문 + 컷 렌더 인자)</c> 키로 보관한다.
///   ▸ 렌더 인자에는 길이 · 모션 프리셋 · 시네마틱 토글 · 해상도 · 색보정/색감 통일 · 피사체 좌표 · 프로파일이 모두 들어 있어, 그중 하나라도 바뀌면 키가 달라진다(자동 무효화).
///   ▸ 자막 · BGM · 아웃트로는 합본/마스터링 단계 입력이라 키에 없다 → 그것만 바꾼 재렌더링은 컷 생성을 건너뛰고 곧바로 마스터링으로 간다.
///   ▸ 소스 지문 = 전체 경로 + 크기 + 마지막 수정 시각(UTC ticks) — 같은 경로의 파일을 덮어쓰면 무효화.
///   ▸ 저장은 임시 파일 기록 후 원자적 교체 · 적중 시 수정 시각 갱신(LRU) · 렌더 후 용량/개수 상한으로 오래된 것부터 정리. 모든 IO 실패는 격리(캐시 없이 렌더).
/// </summary>
public static class PhotoStoryCutCache
{
    /// <summary>키 스키마 표지 — 클립 규격이 바뀌면 올려 이전 캐시를 일괄 무효화.</summary>
    public const string KeySchema = "pfs-cut-v1";
    public const string Extension = ".mp4";
    /// <summary>캐시 상한 — 총 용량(바이트) · 파일 수.</summary>
    public const long MaxBytes = 2L * 1024 * 1024 * 1024;
    public const int MaxFiles = 400;

    /// <summary>기본 캐시 폴더 — 로컬 앱 데이터\PromptFlowStudio\cache\photostory-cuts. 확인 불가면 null(캐시 끔).</summary>
    public static string? DefaultDir()
    {
        try
        {
            var root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return string.IsNullOrEmpty(root) ? null : Path.Combine(root, "PromptFlowStudio", "cache", "photostory-cuts");
        }
        catch (Exception ex) when (ex is PlatformNotSupportedException or ArgumentException) { return null; }
    }

    /// <summary>소스 파일 지문 — <c>전체경로(대문자)|크기|수정시각 ticks</c>. 파일이 없거나 읽을 수 없으면 null(캐시 안 함).</summary>
    public static string? SourceFingerprint(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            var fi = new FileInfo(Path.GetFullPath(path));
            if (!fi.Exists) return null;
            return fi.FullName.ToUpperInvariant() + "|" + fi.Length.ToString(CultureInfo.InvariantCulture) + "|" + fi.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException) { return null; }
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> s_contentMemo = new(StringComparer.Ordinal);
    /// <summary>내용 해시 대상 파일 상한(바이트) — 깊이 맵은 보통 수백 KB · 초과 = 해시 생략(null → 캐시 안 함).</summary>
    public const long MaxContentHashBytes = 64L * 1024 * 1024;

    /// <summary>
    /// 내용 지문 — <c>sha256:{앞 32자}|{크기}</c>(🧠 깊이 맵 등 작은 부속 입력용). 같은 지문(<see cref="SourceFingerprint"/>)이면 메모를 재사용해 다시 읽지 않는다.
    /// 같은 내용을 다시 내보내 수정 시각만 바뀐 깊이 맵은 같은 키(불필요한 재렌더 없음) · 내용이 바뀌면 다른 키. 없음 · 읽기 실패 · 상한 초과 = null.
    /// </summary>
    public static string? ContentFingerprint(string? path)
    {
        if (SourceFingerprint(path) is not { } fp) return null;
        if (s_contentMemo.TryGetValue(fp, out var hit)) return hit;
        try
        {
            using var fs = new FileStream(Path.GetFullPath(path!), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 81920, FileOptions.SequentialScan);
            if (fs.Length > MaxContentHashBytes) return null;
            var len = fs.Length;
            var hex = Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
            var value = "sha256:" + hex[..32] + "|" + len.ToString(CultureInfo.InvariantCulture);
            if (s_contentMemo.Count >= 1024) s_contentMemo.Clear();
            s_contentMemo[fp] = value;
            return value;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException) { return null; }
    }

    /// <summary>
    /// 캐시 키(SHA-256 16진 64자) — 스키마 + 소스 지문 + 렌더 인자. 인자 중 입력/출력 경로 자리는 고정 표지로 바꿔(작업 폴더 이름은 매번 다르다) 같은 렌더면 같은 키가 된다.
    /// </summary>
    public static string ComputeKey(string sourceFingerprint, IReadOnlyList<string> args, string inputPath, string outputPath)
    {
        ArgumentNullException.ThrowIfNull(sourceFingerprint);
        ArgumentNullException.ThrowIfNull(args);
        var sb = new StringBuilder(1024);
        sb.Append(KeySchema).Append('\u001e').Append(sourceFingerprint);
        for (var i = 0; i < args.Count; i++)
        {
            var a = args[i];
            sb.Append('\u001f').Append(string.Equals(a, inputPath, StringComparison.Ordinal) ? "<in>" : string.Equals(a, outputPath, StringComparison.Ordinal) ? "<out>" : a);
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()))).ToLowerInvariant();
    }

    public static string EntryPath(string dir, string key) => Path.Combine(dir, key + Extension);

    /// <summary>♻ 합본 렌더 세그먼트(휩 팬 묶음 · 모션 세그먼트) 캐시 접미사 — 같은 폴더 · 같은 상한(<see cref="Trim"/>)을 쓴다.</summary>
    public const string SegmentExtension = ".ts";
    /// <summary>
    /// 세그먼트 키 스키마 표지 — 세그먼트 규격이 바뀌면 올려 일괄 무효화.
    /// v2 = 키 인자가 실행 계획 인자(<see cref="GpuEncodeRunner.PlanAsync"/> — NVENC 치환 · 그 설정 포함)라 인코더별로 갈린다(v1 = 인코더 구분 없음 → 폐기).
    /// </summary>
    public const string SegmentKeySchema = "pfs-seg-v2";

    /// <summary>인자의 비디오 인코더가 <c>h264_nvenc</c> 인지(<c>-c:v</c> · <c>-codec:v</c> · <c>-vcodec</c> · <c>-c:v:0</c>).</summary>
    public static bool UsesNvenc(IReadOnlyList<string> args)
    {
        ArgumentNullException.ThrowIfNull(args);
        for (var i = 0; i + 1 < args.Count; i++)
            if (args[i] is "-c:v" or "-codec:v" or "-vcodec" or "-c:v:0" && string.Equals(args[i + 1], GpuEncodeRunner.NvencEncoder, StringComparison.Ordinal)) return true;
        return false;
    }

    /// <summary>판별 창 — libx264 는 첫 IDR 앞 SEI(user data unregistered)에 <c>x264 - core</c> 표식을 남긴다.</summary>
    public const int EncoderSniffBytes = 256 * 1024;

    // MPEG-TS 는 188바이트마다 4바이트 헤더가 끼어 한 표식이 잘릴 수 있다 → SEI 문자열의 서로 떨어진 표식 여러 개 중 하나라도 있으면 libx264
    private static ReadOnlySpan<byte> X264Marker => "x264 - core"u8;
    private static ReadOnlySpan<byte> X264Marker2 => "Copyleft"u8;
    private static ReadOnlySpan<byte> X264Marker3 => "videolan.org"u8;
    private static ReadOnlySpan<byte> X264Marker4 => "options: cabac"u8;
    private static ReadOnlySpan<byte> X264Marker5 => "rc_lookahead"u8;

    /// <summary>
    /// 세그먼트 파일이 libx264 비트스트림인지 — 앞 <see cref="EncoderSniffBytes"/> 안의 x264 SEI 표식 유무(true = libx264 · false = 표식 없음 = 다른 인코더).
    /// 읽기 실패 · 빈 파일 = null(판별 불가 → 호출자는 보관하지 않는다).
    /// </summary>
    public static bool? IsX264Bitstream(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.SequentialScan);
            var buf = new byte[(int)Math.Min(EncoderSniffBytes, fs.Length)];
            if (buf.Length == 0) return null;
            var n = 0;
            while (n < buf.Length)
            {
                var r = fs.Read(buf, n, buf.Length - n);
                if (r <= 0) break;
                n += r;
            }
            var s = buf.AsSpan(0, n);
            return s.IndexOf(X264Marker) >= 0 || s.IndexOf(X264Marker2) >= 0 || s.IndexOf(X264Marker3) >= 0 || s.IndexOf(X264Marker4) >= 0 || s.IndexOf(X264Marker5) >= 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            Program.Log("PhotoStory.CutCache.Sniff", ex);
            return null;
        }
    }
    /// <summary>🌫 대기 레이어 캐시 파일 패턴(<see cref="PhotoStoryAtmosphereLayers.LayerFileName"/>) — <see cref="Trim"/> 상한에 함께 든다.</summary>
    public const string LayerPattern = "atmo_*.nut";

    /// <summary>
    /// 세그먼트 캐시 키(SHA-256 16진 64자) — 스키마 + 세그먼트 렌더 인자. 입력 경로 자리는 그 입력 클립의 컷 캐시 키(<paramref name="inputKeys"/> — 내용이 같으면 같은 키)로,
    /// 출력 경로는 고정 표지로 바꾼다 → 작업 폴더 이름이 달라도 같은 컷 · 같은 인자면 같은 키. 입력 키가 하나라도 없으면 null(캐시 안 함).
    /// </summary>
    public static string? ComputeSegmentKey(IReadOnlyList<string> args, IReadOnlyList<string> inputs, IReadOnlyList<string?> inputKeys, string outputPath)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(inputs);
        ArgumentNullException.ThrowIfNull(inputKeys);
        if (inputs.Count == 0 || inputs.Count != inputKeys.Count) return null;
        for (var k = 0; k < inputKeys.Count; k++) if (string.IsNullOrEmpty(inputKeys[k])) return null;
        var sb = new StringBuilder(2048);
        sb.Append(SegmentKeySchema);
        for (var i = 0; i < args.Count; i++)
        {
            var a = args[i];
            var at = -1;
            for (var k = 0; k < inputs.Count && at < 0; k++) if (string.Equals(a, inputs[k], StringComparison.Ordinal)) at = k;
            sb.Append('\u001f').Append(at >= 0 ? "<in:" + inputKeys[at] + ">" : string.Equals(a, outputPath, StringComparison.Ordinal) ? "<out>" : a);
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()))).ToLowerInvariant();
    }

    /// <summary>🔎 사전 분석(피사체 · 색조) 영구 메모 스키마 — 분석 알고리즘이 바뀌면 올려 일괄 무효화.</summary>
    public const string AnalysisSchema = "pfs-ana-v1";
    /// <summary>사전 분석 메모 파일 패턴 — <see cref="Trim"/> 상한에 함께 든다.</summary>
    public const string AnalysisPattern = "ana_*.json";

    private static readonly System.Text.Json.JsonSerializerOptions AnalysisJson = new() { NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals };

    /// <summary>사전 분석 메모 경로 — <c>ana_&lt;종류&gt;_&lt;SHA-256(스키마 + 종류 + 소스 지문) 앞 32자&gt;.json</c>.</summary>
    public static string AnalysisPath(string dir, string kind, string sourceFingerprint)
    {
        var h = SHA256.HashData(Encoding.UTF8.GetBytes(AnalysisSchema + "\u001e" + kind + "\u001e" + sourceFingerprint));
        return Path.Combine(dir, "ana_" + kind + "_" + Convert.ToHexString(h, 0, 16).ToLowerInvariant() + ".json");
    }

    /// <summary>
    /// 사전 분석 메모 읽기(소스 지문 = 경로 + 크기 + 수정 시각 → 파일이 바뀌면 다른 경로 = 자동 무효화). 없음 · 손상 = false(분석을 다시 돌린다). 적중 시 수정 시각 갱신(LRU).
    /// </summary>
    public static bool TryReadAnalysis<T>(string dir, string kind, string sourceFingerprint, out T value) where T : struct
    {
        value = default;
        try
        {
            var path = AnalysisPath(dir, kind, sourceFingerprint);
            if (!File.Exists(path)) return false;
            value = System.Text.Json.JsonSerializer.Deserialize<T>(File.ReadAllBytes(path), AnalysisJson);
            try { File.SetLastWriteTimeUtc(path, DateTime.UtcNow); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Text.Json.JsonException)
        {
            Program.Log("PhotoStory.CutCache.ReadAnalysis", ex);
            value = default;
            return false;
        }
    }

    /// <summary>사전 분석 메모 보관(임시 파일 → 원자적 교체). 실패는 false(분석 결과 · 렌더 영향 없음).</summary>
    public static bool StoreAnalysis<T>(string dir, string kind, string sourceFingerprint, T value) where T : struct
    {
        string? tmp = null;
        try
        {
            Directory.CreateDirectory(dir);
            var path = AnalysisPath(dir, kind, sourceFingerprint);
            tmp = path + ".tmp-" + Guid.NewGuid().ToString("N")[..8];
            File.WriteAllBytes(tmp, System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(value, AnalysisJson));
            File.Move(tmp, path, overwrite: true);
            tmp = null;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            Program.Log("PhotoStory.CutCache.StoreAnalysis", ex);
            return false;
        }
        finally
        {
            if (tmp is not null) { try { File.Delete(tmp); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } }
        }
    }

    /// <summary>🗂 프로브 메타 사이드카 접미사 — 캐시 클립의 통합 ffprobe JSON(해상도 · 길이 · 스트림 규격). 적중 시 ffprobe 생략용.</summary>
    public const string ProbeExtension = ".probe.json";

    public static string ProbePath(string dir, string key) => Path.Combine(dir, key + ProbeExtension);

    /// <summary>
    /// 캐시 클립의 프로브 JSON 보관(임시 파일 → 원자적 교체). 클립이 없으면 저장하지 않는다. 실패는 false(캐시 · 렌더 결과 영향 없음).
    /// </summary>
    public static bool StoreProbe(string dir, string key, string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return false;
        string? tmp = null;
        try
        {
            if (!File.Exists(EntryPath(dir, key))) return false;
            tmp = Path.Combine(dir, key + ".ptmp-" + Guid.NewGuid().ToString("N")[..8]);
            File.WriteAllText(tmp, json, Encoding.UTF8);
            File.Move(tmp, ProbePath(dir, key), overwrite: true);
            tmp = null;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            Program.Log("PhotoStory.CutCache.StoreProbe", ex);
            return false;
        }
        finally
        {
            if (tmp is not null) { try { File.Delete(tmp); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } }
        }
    }

    /// <summary>적중한 캐시 클립의 프로브 JSON(없음 · 읽기 실패 = null → 종전대로 ffprobe 실측).</summary>
    public static string? TryReadProbe(string dir, string key)
    {
        try
        {
            var p = ProbePath(dir, key);
            return File.Exists(p) ? File.ReadAllText(p, Encoding.UTF8) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            Program.Log("PhotoStory.CutCache.ReadProbe", ex);
            return null;
        }
    }

    /// <summary>적중 시 캐시 클립을 <paramref name="destination"/> 으로 복사하고 수정 시각을 갱신(LRU). 없음/빈 파일/IO 실패는 false.</summary>
    public static bool TryRestore(string dir, string key, string destination) => TryRestore(dir, key, destination, Extension);

    /// <summary><see cref="TryRestore(string, string, string)"/> + 항목 접미사(<see cref="Extension"/> 컷 · <see cref="SegmentExtension"/> 세그먼트).</summary>
    public static bool TryRestore(string dir, string key, string destination, string extension)
    {
        try
        {
            var src = new FileInfo(Path.Combine(dir, key + extension));
            if (!src.Exists || src.Length <= 0) return false;
            File.Copy(src.FullName, destination, overwrite: true);
            try { src.LastWriteTimeUtc = DateTime.UtcNow; } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            return new FileInfo(destination).Length == src.Length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            Program.Log("PhotoStory.CutCache.Restore", ex);
            return false;
        }
    }

    /// <summary>방금 렌더한 클립을 캐시에 저장(임시 파일 → 원자적 교체). 실패는 false(렌더 결과에는 영향 없음).</summary>
    public static bool Store(string dir, string key, string renderedClip) => Store(dir, key, renderedClip, Extension);

    /// <summary><see cref="Store(string, string, string)"/> + 항목 접미사(<see cref="Extension"/> 컷 · <see cref="SegmentExtension"/> 세그먼트).</summary>
    public static bool Store(string dir, string key, string renderedClip, string extension)
    {
        string? tmp = null;
        try
        {
            Directory.CreateDirectory(dir);
            tmp = Path.Combine(dir, key + ".tmp-" + Guid.NewGuid().ToString("N")[..8]);
            File.Copy(renderedClip, tmp, overwrite: true);
            if (File.Exists(ProbePath(dir, key))) File.Delete(ProbePath(dir, key));   // 🗂 덮어쓰는 클립의 낡은 프로브 메타는 버린다(새 메타는 StoreProbe)
            File.Move(tmp, Path.Combine(dir, key + extension), overwrite: true);
            tmp = null;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            Program.Log("PhotoStory.CutCache.Store", ex);
            return false;
        }
        finally
        {
            if (tmp is not null) { try { File.Delete(tmp); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } }
        }
    }

    /// <summary>🎬 31차 — 사진 ↔ 영상 경계 디졸브를 입힌 영상 컷 클립 캐시 키 접두 · 스키마(자기 컷 키 + 이웃 컷 키 + 프레임 수 + 인코딩 인자). 컷 · burn_ · bgma_ · outro_ 키와 접두가 달라 겹치지 않는다.</summary>
    public const string EdgePrefix = "edge_", EdgeKeySchema = "pfs-edge-v1";
    /// <summary>🏁 24차 — 브랜드 아웃트로 단독 클립 캐시 키 접두 · 스키마(카드 규격 · 인코딩 인자 구성이 바뀌면 올려 일괄 무효화).</summary>
    public const string OutroPrefix = "outro_", OutroKeySchema = "pfs-outro-v1";
    /// <summary>📝 24차 — 번인 결과(마스터 필터 · 그레인 · 자막이 입혀진 본편) 캐시 키 접두 · 스키마.</summary>
    public const string BurnPrefix = "burn_", BurnKeySchema = "pfs-burn-v1";
    /// <summary>🎚 26차 — BGM 마스터 오디오(덕킹 · 리미터 · −14 LUFS · AAC) 캐시 키 접두 · 스키마. 항목 파일 접미사는 다른 블롭과 같다(내용은 M4A — ffmpeg 는 내용으로 판별).</summary>
    public const string BgmAudioPrefix = "bgma_", BgmAudioKeySchema = "pfs-bgma-v1";
    /// <summary>무결성 사이드카 접미사 —<c>sha256:{64자}|{크기}</c>. 검증 복원(<see cref="TryRestoreVerified"/>)이 항목 손상을 가려낸다.</summary>
    public const string IntegrityExtension = ".sum";

    /// <summary>접두 + SHA-256(스키마 + 조각들) 키 — 조각은 구분자(US)로 이어 붙인다. 접두가 달라 컷 · 세그먼트 키와 겹치지 않는다.</summary>
    public static string ComputeBlobKey(string prefix, string schema, IReadOnlyList<string> parts)
    {
        ArgumentNullException.ThrowIfNull(prefix);
        ArgumentNullException.ThrowIfNull(schema);
        ArgumentNullException.ThrowIfNull(parts);
        var sb = new StringBuilder(2048);
        sb.Append(schema);
        for (var i = 0; i < parts.Count; i++) sb.Append('\u001f').Append(parts[i]);
        return prefix + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()))).ToLowerInvariant();
    }

    /// <summary>파일 전체 내용 지문 — <c>sha256:{64자}|{크기}</c>(크기 상한 없음 · 순차 읽기). 없음 · 빈 파일 · 읽기 실패 = null.</summary>
    public static string? FileSha256(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            using var fs = new FileStream(Path.GetFullPath(path), FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.SequentialScan);
            var len = fs.Length;
            if (len <= 0) return null;
            return "sha256:" + Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant() + "|" + len.ToString(CultureInfo.InvariantCulture);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException) { return null; }
    }

    public static string IntegrityPath(string dir, string key) => Path.Combine(dir, key + IntegrityExtension);

    /// <summary>항목 + 사이드카(무결성 · 프로브) 삭제 — 손상 · 불일치 항목 무효화. 실패는 격리.</summary>
    public static void Invalidate(string dir, string key)
    {
        try
        {
            File.Delete(EntryPath(dir, key));
            File.Delete(IntegrityPath(dir, key));
            File.Delete(ProbePath(dir, key));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { Program.Log("PhotoStory.CutCache.Invalidate", ex); }
    }

    /// <summary>
    /// 무결성 보관 — <see cref="Store(string, string, string)"/> 뒤 내용 지문 사이드카 기록. 사이드카를 못 쓰면 항목도 지운다(검증 없는 항목을 남기지 않는다). 실패는 false.
    /// </summary>
    public static bool StoreVerified(string dir, string key, string file)
    {
        if (FileSha256(file) is not { } sum || !Store(dir, key, file)) return false;
        string? tmp = null;
        try
        {
            tmp = Path.Combine(dir, key + ".stmp-" + Guid.NewGuid().ToString("N")[..8]);
            File.WriteAllText(tmp, sum, new UTF8Encoding(false));
            File.Move(tmp, IntegrityPath(dir, key), overwrite: true);
            tmp = null;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            Program.Log("PhotoStory.CutCache.StoreVerified", ex);
            Invalidate(dir, key);
            return false;
        }
        finally
        {
            if (tmp is not null) { try { File.Delete(tmp); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } }
        }
    }

    /// <summary>
    /// 무결성 복원 — 항목을 <paramref name="destination"/> 으로 복사한 뒤 복사본의 내용 지문이 사이드카와 같을 때만 true(적중 시 수정 시각 갱신).
    /// 사이드카 없음 · 지문 불일치(잘림 · 덮어쓰기 · 비트 손상) = 복사본 삭제 + 항목 무효화 후 false → 호출자가 정상 렌더로 다시 만든다.
    /// </summary>
    public static bool TryRestoreVerified(string dir, string key, string destination)
    {
        try
        {
            if (!File.Exists(EntryPath(dir, key))) return false;
            var sumPath = IntegrityPath(dir, key);
            var expected = File.Exists(sumPath) ? File.ReadAllText(sumPath, Encoding.UTF8).Trim() : null;
            if (!string.IsNullOrEmpty(expected) && TryRestore(dir, key, destination) && string.Equals(FileSha256(destination), expected, StringComparison.Ordinal)) return true;
            try { File.Delete(destination); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            Program.Log("PhotoStory.CutCache.Integrity", new InvalidDataException("캐시 항목 무결성 검증 실패 — 무효화: " + key));
            Invalidate(dir, key);
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            Program.Log("PhotoStory.CutCache.RestoreVerified", ex);
            return false;
        }
    }

    /// <summary>용량·개수 상한을 넘으면 수정 시각이 오래된 캐시부터 지운다. 반환 = 지운 수.</summary>
    public static int Trim(string dir, long maxBytes = MaxBytes, int maxFiles = MaxFiles)
    {
        try
        {
            var di = new DirectoryInfo(dir);
            if (!di.Exists) return 0;
            // 컷 클립 + 🗂 세그먼트 + 🌫 대기 레이어 + 🔎 사전 분석 메모 — 한 상한 안에서 오래된 것부터(프로브 사이드카 · 임시 파일은 대상 아님)
            FileInfo[] files = [.. di.GetFiles("*" + Extension), .. di.GetFiles("*" + SegmentExtension), .. di.GetFiles(LayerPattern), .. di.GetFiles(AnalysisPattern)];
            long total = 0;
            for (var i = 0; i < files.Length; i++) total += files[i].Length;
            if (total <= maxBytes && files.Length <= maxFiles) return 0;
            Array.Sort(files, static (a, b) => a.LastWriteTimeUtc.CompareTo(b.LastWriteTimeUtc));   // 오래된 것 먼저
            var removed = 0;
            var count = files.Length;
            for (var i = 0; i < files.Length && (total > maxBytes || count > maxFiles); i++)
            {
                try
                {
                    var len = files[i].Length;
                    files[i].Delete();
                    try { File.Delete(Path.ChangeExtension(files[i].FullName, null) + ProbeExtension); }   // 🗂 프로브 사이드카도 함께(없으면 무시)
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                    try { File.Delete(Path.ChangeExtension(files[i].FullName, null) + IntegrityExtension); }   // 🏁📝 무결성 사이드카도 함께(없으면 무시)
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                    total -= len;
                    count--;
                    removed++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            return removed;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or System.Security.SecurityException)
        {
            Program.Log("PhotoStory.CutCache.Trim", ex);
            return 0;
        }
    }
}
