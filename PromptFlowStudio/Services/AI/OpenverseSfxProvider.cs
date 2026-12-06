using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace PromptFlowStudio.Services.AI;

/// <summary>Openverse 효과음 1건 — credits.md 기록에 필요한 출처 정보(제목·작성자·라이선스·원본 URL) 포함.</summary>
/// <param name="DurationMs">재생 길이(ms) — API 미제공이면 0(불명).</param>
/// <param name="FileSize">파일 크기(바이트) — API 미제공이면 0(불명).</param>
public sealed record OpenverseSfxTrack(string Id, string Title, string Creator, string License, string LicenseVersion, string FileUrl, string LandingUrl, string FileType,
                                       int DurationMs = 0, long FileSize = 0);

/// <summary>Openverse 취득 결과 — <see cref="LocalPath"/> 가 null 이면 실패(호출측은 로컬 효과음으로 폴백).</summary>
public sealed record OpenverseSfxResult(string? LocalPath, OpenverseSfxTrack? Track, string Message);

/// <summary>
/// [#52] 저작권 프리 효과음 — Openverse API(<c>api.openverse.org</c>) 검색·다운로드. 순수 BCL <see cref="HttpClient"/> + System.Text.Json.
///   ▸ 법적 안전장치 2중: ① 쿼리에 <c>license=cc0,pdm</c> 고정(호출자가 바꿀 수 없음) ② 응답 검증에서 <c>cc0</c>·<c>pdm</c> 외(BY·SA·NC·ND·sampling 등)는 전량 폐기.
///     → 4인 이상 법인 상업 사용에서도 저작자 표시·비영리·변경금지·동일조건 의무가 생기지 않는 음원만 통과.
///   ▸ 검색은 전체 1초 예산 안에서 시도별 타임아웃 + 지수 백오프 — 초과/실패 시 즉시 null 반환해 기존 로컬 SFX 로 폴백.
///   ▸ 다운로드는 별도 예산(<see cref="DownloadTimeout"/>) · 크기 상한 · 확장자 화이트리스트 · https 전용.
///   ▸ <c>PFS_OPENVERSE_DISABLE=1</c> 이면 네트워크 시도 없이 즉시 폴백.
/// </summary>
public sealed class OpenverseSfxProvider
{
    public const string Endpoint = "https://api.openverse.org/v1/audio/";
    /// <summary>고정 라이선스 필터 — 변경 금지(회귀 테스트로 고정).</summary>
    public const string LicenseFilter = "cc0,pdm";
    public const string DisableEnvVar = "PFS_OPENVERSE_DISABLE";
    public const long MaxDownloadBytes = 20L * 1024 * 1024;
    public const int MaxQueryLength = 100;

    private static readonly string[] AllowedLicenses = { "cc0", "pdm" };
    private static readonly string[] AllowedFileTypes = { "mp3", "wav", "ogg", "flac", "m4a", "aac", "opus" };

    private static readonly Lazy<OpenverseSfxProvider> SharedLazy = new(() => new OpenverseSfxProvider(CreateDefaultClient()));
    /// <summary>앱 전역 공유 인스턴스(HttpClient 1개 재사용 — 소켓 고갈 방지).</summary>
    public static OpenverseSfxProvider Shared => SharedLazy.Value;

    private readonly HttpClient _http;

    /// <summary>검색 전체 예산(기본 1초) — 이 안에서 재시도·백오프가 모두 끝난다.</summary>
    public TimeSpan SearchBudget { get; init; } = TimeSpan.FromSeconds(1);
    /// <summary>시도별 타임아웃(기본 450ms).</summary>
    public TimeSpan AttemptTimeout { get; init; } = TimeSpan.FromMilliseconds(450);
    /// <summary>지수 백오프 기준(기본 50ms → 100ms → …).</summary>
    public TimeSpan BackoffBase { get; init; } = TimeSpan.FromMilliseconds(50);
    public int MaxAttempts { get; init; } = 3;
    public TimeSpan DownloadTimeout { get; init; } = TimeSpan.FromSeconds(8);
    public int PageSize { get; init; } = 10;

    public OpenverseSfxProvider(HttpClient http)
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));
    }

    private static HttpClient CreateDefaultClient()
    {
        var c = new HttpClient { Timeout = System.Threading.Timeout.InfiniteTimeSpan };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("PromptFlowStudio-SfxClient/1.0");
        return c;
    }

    public static bool IsDisabledByEnvironment()
        => string.Equals(Environment.GetEnvironmentVariable(DisableEnvVar), "1", StringComparison.Ordinal);

    /// <summary>검색 URI — <c>license=cc0,pdm</c> 고정. 쿼리는 길이 상한 후 URL 인코딩.</summary>
    public static Uri BuildSearchUri(string query, int pageSize)
    {
        var q = (query ?? "").Trim();
        if (q.Length > MaxQueryLength) q = q[..MaxQueryLength];
        var size = Math.Clamp(pageSize, 1, 20);
        return new Uri(Endpoint + "?q=" + Uri.EscapeDataString(q) + "&license=" + LicenseFilter
                       + "&page_size=" + size.ToString(CultureInfo.InvariantCulture) + "&mature=false", UriKind.Absolute);
    }

    /// <summary>라이선스 화이트리스트 판정 — cc0/pdm 만 true(대소문자 무시). by·by-sa·by-nc·by-nd·sampling+ 등은 false.</summary>
    public static bool IsCommercialSafeLicense(string? license)
    {
        if (string.IsNullOrWhiteSpace(license)) return false;
        var l = license.Trim();
        for (var i = 0; i < AllowedLicenses.Length; i++)
            if (string.Equals(l, AllowedLicenses[i], StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    /// <summary>응답 JSON 스키마 검증 + 라이선스 2차 필터. 형식 오류는 빈 목록(예외 미전파).</summary>
    public static IReadOnlyList<OpenverseSfxTrack> ParseAndFilter(string? json)
    {
        var list = new List<OpenverseSfxTrack>();
        if (string.IsNullOrWhiteSpace(json)) return list;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("results", out var results)
                || results.ValueKind != JsonValueKind.Array) return list;
            foreach (var r in results.EnumerateArray())
            {
                if (r.ValueKind != JsonValueKind.Object) continue;
                var license = Str(r, "license");
                if (!IsCommercialSafeLicense(license)) continue; // NC·ND·SA·BY 등 100% 폐기
                var id = Str(r, "id");
                if (!Guid.TryParse(id, out _)) continue;          // 파일명 안전성
                var url = Str(r, "url");
                if (!IsHttps(url)) continue;
                var type = (Str(r, "filetype") ?? ExtensionOf(url) ?? "").Trim().TrimStart('.').ToLowerInvariant();
                if (Array.IndexOf(AllowedFileTypes, type) < 0) continue;
                var size = Num(r, "filesize");
                if (size > MaxDownloadBytes) continue;            // 받기 전에 상한 초과분 제외
                var landing = Str(r, "foreign_landing_url");
                list.Add(new OpenverseSfxTrack(id!, Clean(Str(r, "title"), "Untitled"), Clean(Str(r, "creator"), "Unknown"),
                    license!.Trim().ToLowerInvariant(), Clean(Str(r, "license_version"), ""), url!, IsHttps(landing) ? landing! : url!, type,
                    (int)Math.Min(Num(r, "duration"), int.MaxValue), size));
            }
        }
        catch (JsonException) { list.Clear(); }
        return list;
    }

    /// <summary>검색 — 1초 예산 내 재시도/지수 백오프. 실패·초과는 빈 목록(즉시 폴백).</summary>
    public async Task<IReadOnlyList<OpenverseSfxTrack>> SearchAsync(string query, CancellationToken ct = default)
        => (await SearchCoreAsync(query, ct).ConfigureAwait(false)).Tracks;

    private async Task<(IReadOnlyList<OpenverseSfxTrack> Tracks, string? Body)> SearchCoreAsync(string query, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(query) || IsDisabledByEnvironment()) return (Array.Empty<OpenverseSfxTrack>(), null);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(SearchBudget);
        var uri = BuildSearchUri(query, PageSize);
        for (var attempt = 0; attempt < Math.Max(1, MaxAttempts); attempt++)
        {
            if (attempt > 0)
            {
                try { await Task.Delay(TimeSpan.FromTicks(BackoffBase.Ticks << (attempt - 1)), budget.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
            using var per = CancellationTokenSource.CreateLinkedTokenSource(budget.Token);
            per.CancelAfter(AttemptTimeout);
            try
            {
                using var resp = await _http.GetAsync(uri, HttpCompletionOption.ResponseContentRead, per.Token).ConfigureAwait(false);
                var code = (int)resp.StatusCode;
                if (code >= 400 && code < 500 && code != 429) break; // 재시도 무의미
                if (!resp.IsSuccessStatusCode) continue;
                var body = await resp.Content.ReadAsStringAsync(per.Token).ConfigureAwait(false);
                return (ParseAndFilter(body), body);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { if (budget.IsCancellationRequested) break; }
            catch (HttpRequestException) { }
        }
        ct.ThrowIfCancellationRequested();
        return (Array.Empty<OpenverseSfxTrack>(), null);
    }

    // ───────────── 검색 결과 디스크 캐시 + 백그라운드 워밍 ─────────────
    // 실측(2026-12) api.openverse.org 응답은 연결 재사용 상태에서도 1.1~1.8초 — 1초 폴백 예산 안에서는 첫 검색이 거의 항상 타임아웃된다.
    // 그래서 예산 초과 시 즉시 로컬 SFX 로 폴백하되(헌장: 외부 실패 1초 내 폴백), 같은 검색을 백그라운드로 끝까지 받아
    // 캐시에 저장 → 다음 실행부터는 네트워크 대기 없이 CC0/PDM 음원을 사용한다. 캐시도 읽을 때마다 라이선스 필터를 다시 통과한다.

    /// <summary>검색 캐시 유효 기간 · 백그라운드 워밍 요청 타임아웃 · 캐시 파일 크기 상한.</summary>
    public static readonly TimeSpan SearchCacheTtl = TimeSpan.FromDays(7);
    public TimeSpan BackgroundSearchTimeout { get; init; } = TimeSpan.FromSeconds(10);
    public const int MaxSearchCacheBytes = 512 * 1024;
    /// <summary>효과음으로 쓰기 좋은 길이(ms) 범위 — 이 안의 첫 결과를 우선, 없으면 <see cref="MaxAcceptableDurationMs"/> 이하·불명 길이.</summary>
    public const int PreferredMinDurationMs = 2_000, PreferredMaxDurationMs = 60_000, MaxAcceptableDurationMs = 180_000;

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Task> _warming = new(StringComparer.Ordinal);

    /// <summary>검색어 → 캐시 파일 경로(<c>search_{sha256 앞 16자}.json</c>).</summary>
    public static string SearchCachePath(string cacheDir, string query)
    {
        var hash = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes((query ?? "").Trim().ToLowerInvariant()));
        return Path.Combine(cacheDir, "search_" + Convert.ToHexString(hash, 0, 8).ToLowerInvariant() + ".json");
    }

    /// <summary>유효(TTL·크기 이내) 캐시 → 라이선스 필터 재적용 목록. 없음/만료/손상은 빈 목록.</summary>
    public static IReadOnlyList<OpenverseSfxTrack> ReadSearchCache(string cacheDir, string query)
    {
        try
        {
            var fi = new FileInfo(SearchCachePath(cacheDir, query));
            if (!fi.Exists || fi.Length == 0 || fi.Length > MaxSearchCacheBytes || DateTime.UtcNow - fi.LastWriteTimeUtc > SearchCacheTtl) return Array.Empty<OpenverseSfxTrack>();
            return ParseAndFilter(File.ReadAllText(fi.FullName, Encoding.UTF8));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return Array.Empty<OpenverseSfxTrack>(); }
    }

    private static void WriteSearchCache(string cacheDir, string query, string body)
    {
        if (body.Length == 0 || Encoding.UTF8.GetByteCount(body) > MaxSearchCacheBytes) return;
        var path = SearchCachePath(cacheDir, query);
        var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(cacheDir);
            File.WriteAllText(tmp, body, new UTF8Encoding(false));
            File.Move(tmp, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { TryDelete(tmp); }
    }

    /// <summary>
    /// 예산을 넘긴 검색을 백그라운드로 1회 끝까지 수행해 캐시에 저장(같은 검색어 중복 요청 차단 · 예외 격리).
    /// 반환 Task 는 테스트 관찰용 — 호출측은 기다리지 않는다.
    /// </summary>
    public Task WarmSearchCacheAsync(string query, string cacheDir)
    {
        if (string.IsNullOrWhiteSpace(query) || string.IsNullOrWhiteSpace(cacheDir) || IsDisabledByEnvironment()) return Task.CompletedTask;
        var key = SearchCachePath(cacheDir, query);
        var task = _warming.GetOrAdd(key, k => Task.Run(async () =>
        {
            try
            {
                using var cts = new CancellationTokenSource(BackgroundSearchTimeout);
                using var resp = await _http.GetAsync(BuildSearchUri(query, PageSize), HttpCompletionOption.ResponseContentRead, cts.Token).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode) return;
                var body = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
                if (ParseAndFilter(body).Count > 0) WriteSearchCache(cacheDir, query, body);
            }
            catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException or IOException or ObjectDisposedException or InvalidOperationException)
            {
                System.Diagnostics.Debug.WriteLine("[Openverse.Warm] " + ex.GetType().Name);
            }
        }));
        // 등록이 끝난 뒤에 제거를 예약 — 작업이 GetOrAdd 저장보다 먼저 끝나도 완료된 항목이 사전에 남지 않는다.
        _ = task.ContinueWith(static (done, state) =>
        {
            var (map, k) = ((System.Collections.Concurrent.ConcurrentDictionary<string, Task>, string))state!;
            map.TryRemove(new KeyValuePair<string, Task>(k, done));
        }, (_warming, key), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return task;
    }

    /// <summary>
    /// 효과음용 트랙 선택 — API 관련도 순서를 유지하며 ① 2~60초 ② 180초 이하 또는 길이 불명 ③ 그 외 첫 결과.
    /// (필터 없이 첫 결과를 쓰면 12분·15MB 녹음이 선택되는 사례가 실측됨.)
    /// </summary>
    public static OpenverseSfxTrack? PickBest(IReadOnlyList<OpenverseSfxTrack>? tracks)
    {
        if (tracks is null || tracks.Count == 0) return null;
        for (var i = 0; i < tracks.Count; i++)
            if (tracks[i].DurationMs is >= PreferredMinDurationMs and <= PreferredMaxDurationMs) return tracks[i];
        for (var i = 0; i < tracks.Count; i++)
            if (tracks[i].DurationMs <= MaxAcceptableDurationMs) return tracks[i];
        return tracks[0];
    }

    /// <summary>병합에 실패한 캐시 음원 폐기 — 손상/비오디오 파일이 캐시에 남아 매번 재사용되는 것을 막는다. 캐시 폴더의 <c>openverse_*</c> 파일만 대상.</summary>
    public static void InvalidateCachedFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.GetFileName(path).StartsWith("openverse_", StringComparison.Ordinal)) return;
        TryDelete(path);
    }

    /// <summary>검색 → 첫 유효 트랙 다운로드(<paramref name="cacheDir"/>/{id}.{ext}). 캐시 적중 시 네트워크 다운로드 생략.</summary>
    public async Task<OpenverseSfxResult> TryAcquireAsync(string query, string cacheDir, CancellationToken ct = default)
    {
        if (IsDisabledByEnvironment()) return new(null, null, "Openverse 비활성(" + DisableEnvVar + "=1)");
        var tracks = ReadSearchCache(cacheDir, query);   // 캐시 적중 = 네트워크 대기 0
        if (tracks.Count == 0)
        {
            string? body;
            try { (tracks, body) = await SearchCoreAsync(query, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { Program.Log("Openverse.Search", ex); return new(null, null, "Openverse 검색 실패"); }
            if (tracks.Count > 0 && body is not null) WriteSearchCache(cacheDir, query, body);
            else if (body is null)
            {
                _ = WarmSearchCacheAsync(query, cacheDir);   // 예산 초과/실패 → 지금은 폴백, 다음 실행을 위해 백그라운드로 받아 둔다
                return new(null, null, "Openverse 응답 지연 — 로컬 효과음 사용(백그라운드로 받아 다음 실행부터 적용)");
            }
        }
        if (PickBest(tracks) is not { } t) return new(null, null, "Openverse CC0/PDM 결과 없음");

        var path = Path.Combine(cacheDir, "openverse_" + t.Id + "." + t.FileType);
        try
        {
            if (File.Exists(path) && new FileInfo(path).Length > 0) return new(path, t, "Openverse 캐시 사용");
            Directory.CreateDirectory(cacheDir);
            using var dl = CancellationTokenSource.CreateLinkedTokenSource(ct);
            dl.CancelAfter(DownloadTimeout);
            using var resp = await _http.GetAsync(t.FileUrl, HttpCompletionOption.ResponseHeadersRead, dl.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return new(null, t, "Openverse 다운로드 실패");
            if (resp.Content.Headers.ContentLength is long len && len > MaxDownloadBytes) return new(null, t, "Openverse 파일 크기 초과");
            var tmp = path + ".part";
            await using (var src = await resp.Content.ReadAsStreamAsync(dl.Token).ConfigureAwait(false))
            await using (var dst = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                var buf = new byte[81920];
                long total = 0;
                int n;
                while ((n = await src.ReadAsync(buf.AsMemory(0, buf.Length), dl.Token).ConfigureAwait(false)) > 0)
                {
                    total += n;
                    if (total > MaxDownloadBytes) { dst.Close(); TryDelete(tmp); return new(null, t, "Openverse 파일 크기 초과"); }
                    await dst.WriteAsync(buf.AsMemory(0, n), dl.Token).ConfigureAwait(false);
                }
            }
            File.Move(tmp, path, overwrite: true);
            return new(path, t, "Openverse 다운로드 완료");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { TryDelete(path + ".part"); throw; }   // 사용자 취소에도 부분 파일을 남기지 않음
        catch (OperationCanceledException) { TryDelete(path + ".part"); return new(null, t, "Openverse 다운로드 타임아웃"); }
        catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException)
        {
            Program.Log("Openverse.Download", ex);
            TryDelete(path + ".part");
            return new(null, t, "Openverse 다운로드 실패");
        }
    }

    private static void TryDelete(string p)
    {
        try { if (File.Exists(p)) File.Delete(p); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static bool IsHttps(string? url)
        => Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps;

    private static string? ExtensionOf(string? url)
        => Uri.TryCreate(url, UriKind.Absolute, out var u) ? Path.GetExtension(u.AbsolutePath) : null;

    private static long Num(JsonElement o, string name)
        => o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) && n > 0 ? n : 0;

    private static string? Str(JsonElement o, string name)
        => o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static string Clean(string? s, string fallback)
    {
        if (string.IsNullOrWhiteSpace(s)) return fallback;
        var sb = new StringBuilder(Math.Min(s.Length, 200));
        foreach (var ch in s)
        {
            if (sb.Length >= 200) break;
            sb.Append(char.IsControl(ch) ? ' ' : ch);
        }
        return sb.ToString().Trim();
    }
}

/// <summary>
/// [#52] <c>credits.md</c> 자동 기록 — 최종 영상 출력 폴더에 사용 음원의 제목·작성자·라이선스(CC0/PDM)·원본 URL 을 남긴다.
///   ▸ 같은 원본 URL 은 1회만 기록(중복 차단) · tmp → move 원자적 기록 · cc0/pdm 외 라이선스는 기록 거부.
/// </summary>
public static class SfxCreditsWriter
{
    public const string FileName = "credits.md";
    private const string Header = "# Credits — Sound Effects\n\n모든 효과음은 Openverse 에서 CC0 또는 Public Domain Mark(PDM) 로만 수집되었습니다. 상업적 이용·수정·재배포에 저작자 표시 의무가 없으나 출처를 기록합니다.\n\n| 제목 | 작성자 | 라이선스 | 원본 URL |\n|---|---|---|---|\n";

    private static readonly object AppendGate = new();

    public static string LicenseLabel(string license)
        => string.Equals(license, "pdm", StringComparison.OrdinalIgnoreCase) ? "PDM (Public Domain Mark)" : "CC0 1.0 (Public Domain Dedication)";

    /// <summary>기록 성공(또는 이미 기록됨) 시 credits.md 경로, 실패/거부 시 null.</summary>
    public static string? Append(string outputDirectory, OpenverseSfxTrack track)
    {
        ArgumentNullException.ThrowIfNull(track);
        if (string.IsNullOrWhiteSpace(outputDirectory) || !OpenverseSfxProvider.IsCommercialSafeLicense(track.License)) return null;
        var path = Path.Combine(outputDirectory, FileName);
        var tmp = path + ".tmp";
        lock (AppendGate)   // 읽기 → 덧붙이기 → 교체가 한 덩어리 — 동시 병합 시 행 유실 방지
        try
        {
            Directory.CreateDirectory(outputDirectory);
            var existing = File.Exists(path) ? File.ReadAllText(path, Encoding.UTF8) : Header;
            var url = Cell(track.LandingUrl);
            if (existing.Contains("<" + url + ">", StringComparison.Ordinal)) return path; // alreadyRegistered
            var row = "| " + Cell(track.Title) + " | " + Cell(track.Creator) + " | " + LicenseLabel(track.License) + " | <" + url + "> |\n";
            File.WriteAllText(tmp, existing + row, new UTF8Encoding(false));
            File.Move(tmp, path, overwrite: true);
            return path;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            Program.Log("SfxCredits.Append", ex);
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            return null;
        }
    }

    private static string Cell(string s) => (s ?? "").Replace("|", "\\|", StringComparison.Ordinal).Replace('\n', ' ').Replace('\r', ' ').Replace("<", "", StringComparison.Ordinal).Replace(">", "", StringComparison.Ordinal);
}
