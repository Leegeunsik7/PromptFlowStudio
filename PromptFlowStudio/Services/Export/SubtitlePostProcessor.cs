using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using PromptFlowStudio.Services.Platform;

namespace PromptFlowStudio.Services.Export;

/// <summary>
/// [PromptFlowStudio] 자막 후처리기 — 100% 로컬(네트워크·외부 프로세스 없음 · 순수 BCL).
///   ① 고유명사 사전: 사용자 편집 가능한 <c>%LOCALAPPDATA%\PromptFlowStudio\ProperNounDictionary.json</c>
///      (<c>{"replacements":{"틀린 표기":"바른 표기"}}</c> 또는 평면 객체). 파일 없음·손상·잠김이면 즉시 내장 기본값으로 폴백.
///      사용자 항목이 내장 항목보다 우선하며, 긴 키부터 치환(부분 일치 선점 방지).
///   ② 한국어 의미 단위 줄바꿈: 한글이 섞인 문구가 <see cref="MaxLineChars"/> 자를 넘으면 공백 경계에서 2줄로 분할.
///      각 줄 18~22자(황금 구간)를 우선하고, 조사·어미·문장부호 뒤에서 끊되 관형격 '의' 뒤나 의존명사·보조용언 앞은 피한다.
///   한글이 없는 문구(라틴 전용)는 기존 줄바꿈을 그대로 둔다.
/// </summary>
public sealed class SubtitlePostProcessor
{
    public const string DictionaryFileName = "ProperNounDictionary.json";
    /// <summary>줄당 황금 구간(자) · 최대 줄 수.</summary>
    public const int MinLineChars = 18, MaxLineChars = 22, MaxLines = 2;
    /// <summary>사전 파일 크기 · 항목 수 · 키/값 길이 상한(손상·오용 방어).</summary>
    public const int MaxDictionaryBytes = 1024 * 1024, MaxEntries = 2000, MaxTermLength = 100;

    /// <summary>기본 내장 사전(파일이 없어도 항상 적용).</summary>
    public static readonly IReadOnlyList<KeyValuePair<string, string>> BuiltIn = new[]
    {
        new KeyValuePair<string, string>("ANG 테크놀로지", "에이앤지테크놀로지"),
        new KeyValuePair<string, string>("에이엔지", "에이앤지"),
    };

    /// <summary>앱 공용 인스턴스 — 기본 경로 사전 사용.</summary>
    public static SubtitlePostProcessor Shared { get; } = new();

    public static string DefaultDictionaryPath => Path.Combine(AppDataPaths.LocalAppData, "PromptFlowStudio", DictionaryFileName);

    private readonly string? _path;
    private volatile Snapshot? _snapshot;

    private sealed record Snapshot(string Path, long Stamp, long Length, KeyValuePair<string, string>[] Entries);

    /// <param name="dictionaryPath">사전 파일 경로(null = <see cref="DefaultDictionaryPath"/> 를 호출 시점에 해석).</param>
    public SubtitlePostProcessor(string? dictionaryPath = null) => _path = dictionaryPath;

    public string DictionaryPath => _path ?? DefaultDictionaryPath;

    /// <summary>사전 치환 → 한국어 2줄 줄바꿈. null/공백은 빈 문자열.</summary>
    public string Process(string? text)
        => string.IsNullOrWhiteSpace(text) ? "" : WrapKorean(ApplyDictionary(text));

    /// <summary>자막 컷 배열 후처리(길이 불변 · 문구만 교체). 문구가 빈 컷은 그대로.</summary>
    public SubtitleCut[] Apply(SubtitleCut[] cuts)
    {
        ArgumentNullException.ThrowIfNull(cuts);
        var r = new SubtitleCut[cuts.Length];
        for (var i = 0; i < r.Length; i++)
            r[i] = string.IsNullOrWhiteSpace(cuts[i].Script) ? cuts[i] : cuts[i] with { Script = Process(cuts[i].Script) };
        return r;
    }

    /// <summary>고유명사 치환 — 긴 키 우선 · 대소문자 무시(라틴 표기 흔들림 흡수).</summary>
    public string ApplyDictionary(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var entries = LoadEntries();
        for (var i = 0; i < entries.Count; i++)
            if (text.Contains(entries[i].Key, StringComparison.OrdinalIgnoreCase))
                text = text.Replace(entries[i].Key, entries[i].Value, StringComparison.OrdinalIgnoreCase);
        return text;
    }

    /// <summary>현재 유효 사전(사용자 파일 ∪ 내장 · 키 길이 내림차순). 파일 변경(수정 시각/크기)을 감지해 다시 읽는다.</summary>
    public IReadOnlyList<KeyValuePair<string, string>> LoadEntries()
    {
        var path = DictionaryPath;
        long stamp = 0, length = -1;
        try
        {
            var fi = new FileInfo(path);
            if (fi.Exists) { stamp = fi.LastWriteTimeUtc.Ticks; length = fi.Length; }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { length = -1; }

        var snap = _snapshot;
        if (snap is not null && snap.Stamp == stamp && snap.Length == length && string.Equals(snap.Path, path, StringComparison.Ordinal)) return snap.Entries;

        var merged = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < BuiltIn.Count; i++) merged[BuiltIn[i].Key] = BuiltIn[i].Value;
        if (length is > 0 and <= MaxDictionaryBytes)
        {
            try { MergeJson(File.ReadAllText(path, Encoding.UTF8), merged); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException or NotSupportedException)
            {
                System.Diagnostics.Debug.WriteLine("[SubtitlePostProcessor] dictionary fallback to built-in: " + ex.Message);   // 내장 기본값 유지
            }
        }
        var arr = new KeyValuePair<string, string>[merged.Count];
        var n = 0;
        foreach (var kv in merged) arr[n++] = kv;
        Array.Sort(arr, static (a, b) => b.Key.Length != a.Key.Length ? b.Key.Length.CompareTo(a.Key.Length) : string.CompareOrdinal(a.Key, b.Key));
        _snapshot = new Snapshot(path, stamp, length, arr);
        return arr;
    }

    /// <summary>사전 JSON 파싱(스키마 즉시 검증) — <c>replacements</c> 객체 또는 평면 객체의 문자열 쌍만 수용. <c>_</c> 로 시작하는 키는 주석 취급.</summary>
    public static void MergeJson(string json, Dictionary<string, string> into)
    {
        ArgumentNullException.ThrowIfNull(json);
        ArgumentNullException.ThrowIfNull(into);
        using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) throw new JsonException("사전 루트는 JSON 객체여야 합니다.");
        if (root.TryGetProperty("replacements", out var rep) && rep.ValueKind == JsonValueKind.Object) root = rep;
        foreach (var p in root.EnumerateObject())
        {
            if (into.Count >= MaxEntries) break;
            if (p.Value.ValueKind != JsonValueKind.String || p.Name.StartsWith('_')) continue;
            var key = p.Name.Trim();
            var value = (p.Value.GetString() ?? "").Trim();
            if (key.Length == 0 || key.Length > MaxTermLength || value.Length > MaxTermLength) continue;
            if (key.Contains('\n') || value.Contains('\n') || string.Equals(key, value, StringComparison.Ordinal)) continue;
            into[key] = value;
        }
    }

    /// <summary>
    /// 📖 사전 편집 모달용 — 사용자 파일의 쌍만 파일 순서대로(내장 병합·정렬 없음). 파일이 없거나 읽을 수 없으면 내장 기본값.
    /// </summary>
    public IReadOnlyList<KeyValuePair<string, string>> LoadUserEntries()
    {
        var path = DictionaryPath;
        try
        {
            var fi = new FileInfo(path);
            if (!fi.Exists || fi.Length <= 0 || fi.Length > MaxDictionaryBytes) return BuiltIn;
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);   // Dictionary 는 삭제가 없으면 삽입 순서로 열거
            MergeJson(File.ReadAllText(path, Encoding.UTF8), map);
            var arr = new KeyValuePair<string, string>[map.Count];
            var n = 0;
            foreach (var kv in map) arr[n++] = kv;
            return arr;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException or NotSupportedException) { return BuiltIn; }
    }

    /// <summary>
    /// 📖 사전 편집 모달 저장 — <see cref="MergeJson"/> 와 같은 규칙으로 걸러(빈 키 · 길이 초과 · 줄바꿈 · 키=값 · 중복 키는 마지막 값) 원자적으로 기록하고
    /// 캐시를 무효화한다(다음 합본부터 즉시 적용). 반환 = 실제 기록된 쌍 수, 실패 시 −1(기존 파일 유지).
    /// </summary>
    public int SaveUserEntries(IReadOnlyList<KeyValuePair<string, string>> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var order = new List<string>(entries.Count);
        for (var i = 0; i < entries.Count && map.Count < MaxEntries; i++)
        {
            var key = (entries[i].Key ?? "").Trim();
            var value = (entries[i].Value ?? "").Trim();
            if (key.Length == 0 || key.Length > MaxTermLength || value.Length > MaxTermLength || key.StartsWith('_')) continue;
            if (key.Contains('\n') || value.Contains('\n') || string.Equals(key, value, StringComparison.Ordinal)) continue;
            if (!map.ContainsKey(key)) order.Add(key);
            map[key] = value;
        }
        var path = DictionaryPath;
        var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var w = new Utf8JsonWriter(fs, new JsonWriterOptions { Indented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
            {
                w.WriteStartObject();
                w.WriteString("_comment", "자막 고유명사 사전 — \"틀린 표기\": \"바른 표기\" 쌍. 저장하면 다음 합본부터 적용됩니다(100% 로컬).");
                w.WriteStartObject("replacements");
                for (var i = 0; i < order.Count; i++) w.WriteString(order[i], map[order[i]]);
                w.WriteEndObject();
                w.WriteEndObject();
            }
            File.Move(tmp, path, overwrite: true);
            _snapshot = null;   // 같은 틱·같은 크기로 저장돼도 다음 조회가 반드시 다시 읽는다
            return order.Count;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return -1;
        }
        finally { try { if (File.Exists(tmp)) File.Delete(tmp); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
    }

    /// <summary>사전 파일이 없으면 내장 기본값으로 생성(임시 파일 → 원자적 이동). 이미 있으면 건드리지 않는다. 반환 = 파일 존재 여부.</summary>
    public bool EnsureDictionaryFile()
    {
        var path = DictionaryPath;
        try
        {
            if (File.Exists(path)) return true;
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(tmp, BuildDefaultJson(), new UTF8Encoding(false));
                File.Move(tmp, path, overwrite: false);
            }
            finally { try { if (File.Exists(tmp)) File.Delete(tmp); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return File.Exists(path);   // 다른 인스턴스가 먼저 만든 경우 포함
        }
    }

    /// <summary>기본 사전 JSON(사람이 편집하기 쉬운 들여쓰기 · 한글 비이스케이프).</summary>
    public static string BuildDefaultJson()
    {
        var sb = new StringBuilder(256);
        sb.Append("{\n  \"_comment\": \"자막 고유명사 사전 — \\\"틀린 표기\\\": \\\"바른 표기\\\" 쌍을 추가하세요. 저장하면 다음 합본부터 적용됩니다(100% 로컬).\",\n  \"replacements\": {\n");
        for (var i = 0; i < BuiltIn.Count; i++)
            sb.Append("    \"").Append(BuiltIn[i].Key).Append("\": \"").Append(BuiltIn[i].Value).Append(i < BuiltIn.Count - 1 ? "\",\n" : "\"\n");
        return sb.Append("  }\n}\n").ToString();
    }

    // ───────────── 한국어 의미 단위 줄바꿈 ─────────────

    // 끊기 좋은 어절 끝(조사·연결/종결 어미) — 긴 것 먼저.
    private static readonly string[] BreakAfter =
    {
        "습니다", "입니다", "에서는", "으로써", "으로서", "에서", "에게", "으로", "까지", "부터", "처럼", "보다", "이며", "이고", "하고", "하며", "해서", "지만", "는데",
        "니다", "어요", "아요", "세요", "은", "는", "이", "가", "을", "를", "에", "로", "와", "과", "도", "만", "고", "며", "면", "서",
    };
    // 앞 어절에 붙어야 하는 어절(의존명사·보조용언) — 이 앞에서는 끊지 않는다.
    private static readonly string[] StickToPrevious = { "수", "것", "때", "등", "중", "뿐", "있", "없", "않", "못", "같", "위해", "위한", "대한", "대해", "통해" };

    /// <summary>
    /// 한국어 2줄 줄바꿈. 한글이 없거나 <see cref="MaxLineChars"/> 자 이하면 한 줄(원문 줄바꿈은 공백으로 합침 — 한글 문구에 한함).
    /// 줄 구분은 <c>\n</c>.
    /// </summary>
    public static string WrapKorean(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        if (!ContainsHangul(text)) return text;
        var flat = Flatten(text);
        if (flat.Length <= MaxLineChars) return flat;

        var best = -1;
        var bestScore = double.MaxValue;
        for (var i = 1; i < flat.Length - 1; i++)
        {
            if (flat[i] != ' ') continue;
            var score = ScoreBreak(flat, i);
            if (score < bestScore) { bestScore = score; best = i; }
        }
        if (best < 0)   // 공백 없는 긴 문구 → 가운데 글자 경계
        {
            var mid = (flat.Length + 1) / 2;
            if (char.IsLowSurrogate(flat[mid])) mid++;
            return string.Concat(flat.AsSpan(0, mid), "\n", flat.AsSpan(mid));
        }
        return string.Concat(flat.AsSpan(0, best), "\n", flat.AsSpan(best + 1));
    }

    // 낮을수록 좋은 분할. i = 줄바꿈으로 바뀔 공백 위치.
    private static double ScoreBreak(string s, int i)
    {
        var len1 = i;
        var len2 = s.Length - i - 1;
        double score = 10.0 * (Math.Max(0, len1 - MaxLineChars) + Math.Max(0, len2 - MaxLineChars));   // 22자 초과 = 가장 큰 벌점
        if (s.Length - 1 >= MinLineChars * 2)                                                           // 두 줄 모두 18자를 채울 수 있을 때만 하한 벌점
            score += 3.0 * (Math.Max(0, MinLineChars - len1) + Math.Max(0, MinLineChars - len2));
        score += 0.5 * Math.Abs(len1 - len2);                                                           // 균형
        if (len1 > len2) score += 0.25;                                                                 // 동률이면 아랫줄이 긴 쪽(피라미드형)

        var prevStart = s.LastIndexOf(' ', i - 1) + 1;
        var prev = s.AsSpan(prevStart, i - prevStart);
        var nextEnd = s.IndexOf(' ', i + 1);
        var next = s.AsSpan(i + 1, (nextEnd < 0 ? s.Length : nextEnd) - i - 1);

        var last = prev[^1];
        if (last is ',' or '.' or '!' or '?' or '…' or '，' or '。' or ':' or ';') score -= 6;            // 문장부호 뒤 = 가장 자연스러운 경계
        else if (prev.Length >= 2 && last == '의') score += 3;                                           // 관형격 '의' 는 뒤 명사와 한 덩어리
        else if (EndsWithAny(prev, BreakAfter)) score -= 3;                                              // 조사·어미 뒤
        if (StartsWithAny(next, StickToPrevious)) score += 4;                                            // 의존명사·보조용언 앞
        return score;
    }

    private static bool EndsWithAny(ReadOnlySpan<char> word, string[] suffixes)
    {
        for (var i = 0; i < suffixes.Length; i++)
            if (word.Length > suffixes[i].Length && word.EndsWith(suffixes[i], StringComparison.Ordinal)) return true;
        return false;
    }

    private static bool StartsWithAny(ReadOnlySpan<char> word, string[] prefixes)
    {
        for (var i = 0; i < prefixes.Length; i++)
            if (word.StartsWith(prefixes[i], StringComparison.Ordinal)) return true;
        return false;
    }

    private static bool ContainsHangul(string s)
    {
        foreach (var ch in s) if (ch is >= '가' and <= '힣') return true;
        return false;
    }

    // 줄바꿈·연속 공백 → 단일 공백, 앞뒤 공백 제거.
    private static string Flatten(string s)
    {
        var sb = new StringBuilder(s.Length);
        var space = false;
        foreach (var ch in s)
        {
            if (char.IsWhiteSpace(ch)) { space = sb.Length > 0; continue; }
            if (space) { sb.Append(' '); space = false; }
            sb.Append(ch);
        }
        return sb.ToString();
    }
}
