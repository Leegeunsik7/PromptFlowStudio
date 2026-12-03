using PromptFlowStudio.Services.Engines;

namespace PromptFlowStudio.Services.Render;

/// <summary>yt-dlp 설치 결과.</summary>
public sealed record YtDlpInstallResult(bool Ok, string? Path, string Message);

/// <summary>yt-dlp 실행 파일 다운로드(테스트 주입) — 최종 URL 과 바이트(상한 초과 · 실패 = null).</summary>
public delegate Task<(Uri? FinalUri, byte[]? Bytes)> YtDlpDownloader(Uri uri, long maxBytes, CancellationToken ct);

/// <summary>
/// [PromptFlowStudio] ⬇️ yt-dlp 고화질 추출기 탐색 · 1클릭 설치(순수 BCL) —
///   ▸ 탐색 우선순위: 앱 관리 경로 <c>%LocalAppData%\PromptFlowStudio\Tools\yt-dlp\yt-dlp.exe</c>(PE 헤더 검증) → 시스템 PATH.
///   ▸ 설치: 고정 공식 릴리스 URL(HTTPS)만 · 리다이렉트는 GitHub 호스트로 한정 · 크기(1~200 MB) · <c>MZ</c> PE 헤더 검증 →
///     임시 파일 → 원자적 이동. 60초 타임아웃 · 지수 백오프 재시도 2회. Windows 전용(그 외 OS 는 PATH 탐색만).
///   ▸ 사용자 클릭으로만 설치 — 실행 파일을 동의 없이 내려받지 않는다.
/// </summary>
public static class YtDlpProvisioner
{
    public const string DownloadUrl = "https://github.com/yt-dlp/yt-dlp/releases/latest/download/yt-dlp.exe";
    public const long MinExeBytes = 1L * 1024 * 1024, MaxExeBytes = 200L * 1024 * 1024;
    private static readonly string[] AllowedHosts = { "github.com", "objects.githubusercontent.com", "release-assets.githubusercontent.com" };
    private static readonly TimeSpan[] Backoff = { TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3) };

    /// <summary>앱 관리 설치 경로.</summary>
    public static string ManagedPath(string? localAppData = null)
        => Path.Combine(localAppData ?? PromptFlowStudio.Services.Platform.AppDataPaths.LocalAppData, "PromptFlowStudio", "Tools", "yt-dlp", "yt-dlp.exe");

    /// <summary>탐색 — 관리 경로(유효 실행 파일) 우선, 없으면 PATH. 둘 다 없으면 null.</summary>
    public static string? Resolve(string? localAppData = null, Func<string?>? pathFallback = null)
    {
        try
        {
            var managed = ManagedPath(localAppData);
            if (OperatingSystem.IsWindows() && IsValidExecutableFile(managed)) return managed;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
        try
        {
            return pathFallback is not null ? pathFallback()
                : CliPathResolver.GetExecutablePath("yt-dlp", OperatingSystem.IsWindows() ? "yt-dlp.exe" : "yt-dlp");
        }
        catch (Exception ex) { Program.Log("YtDlp.Resolve", ex); return null; }
    }

    /// <summary>PE(Windows 실행 파일) 바이트 검증 — 크기 범위 + <c>MZ</c> 매직.</summary>
    public static bool IsValidExecutable(ReadOnlySpan<byte> bytes)
        => bytes.Length >= MinExeBytes && bytes.Length <= MaxExeBytes && bytes[0] == (byte)'M' && bytes[1] == (byte)'Z';

    public static bool IsValidExecutableFile(string path)
    {
        var fi = new FileInfo(path);
        if (!fi.Exists || fi.Length < MinExeBytes || fi.Length > MaxExeBytes) return false;
        Span<byte> head = stackalloc byte[2];
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return fs.Read(head) == 2 && head[0] == (byte)'M' && head[1] == (byte)'Z';
    }

    /// <summary>다운로드 허용(최종 URL 포함) — https · 기본 포트 · 사용자 정보 없음 · GitHub 릴리스 호스트.</summary>
    public static bool IsAllowedDownload(Uri? uri)
        => uri is { IsAbsoluteUri: true } && uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort && uri.UserInfo.Length == 0
           && Array.IndexOf(AllowedHosts, uri.IdnHost.ToLowerInvariant()) >= 0;

    /// <summary>
    /// yt-dlp 확보 — 이미 있으면 즉시 성공, 없으면(Windows) 공식 릴리스를 관리 경로에 설치. 실패 사유는 메시지로(예외 없음).
    /// </summary>
    public static async Task<YtDlpInstallResult> EnsureAvailableAsync(string? localAppData = null, YtDlpDownloader? downloader = null,
        Func<string?>? pathFallback = null, CancellationToken ct = default)
    {
        if (Resolve(localAppData, pathFallback) is { } found) return new(true, found, "yt-dlp 감지됨");
        if (!OperatingSystem.IsWindows()) return new(false, null, "이 OS 에서는 yt-dlp 를 직접 설치해 PATH 에 추가하세요.");
        var target = ManagedPath(localAppData);
        var dl = downloader ?? DefaultDownloadAsync;
        byte[]? bytes = null;
        string failure = "다운로드 실패";
        for (var attempt = 0; attempt <= Backoff.Length; attempt++)
        {
            try
            {
                var (final, b) = await dl(new Uri(DownloadUrl), MaxExeBytes, ct).ConfigureAwait(false);
                if (b is null) failure = "다운로드 실패(네트워크 · 용량 상한)";
                else if (!IsAllowedDownload(final)) { failure = "허용되지 않은 다운로드 호스트"; break; }
                else if (!IsValidExecutable(b)) { failure = "실행 파일 검증 실패(크기 · PE 헤더)"; break; }
                else { bytes = b; break; }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return new(false, null, "취소됨"); }
            catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException)
            {
                failure = "다운로드 실패: " + ex.Message;
            }
            if (attempt < Backoff.Length) await Task.Delay(Backoff[attempt], ct).ConfigureAwait(false);
        }
        if (bytes is null) return new(false, null, failure);
        var dir = Path.GetDirectoryName(target)!;
        var tmp = Path.Combine(dir, ".yt-dlp_" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            Directory.CreateDirectory(dir);
            await File.WriteAllBytesAsync(tmp, bytes, ct).ConfigureAwait(false);
            File.Move(tmp, target, overwrite: true);
            return new(true, target, "yt-dlp 설치 완료 — 유튜브 1080p 키프레임 추출 활성");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Program.Log("YtDlp.Install", ex);
            return new(false, null, "설치 실패: " + ex.Message);
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect = true, MaxAutomaticRedirections = 5 }) { Timeout = TimeSpan.FromSeconds(60) };

    private static async Task<(Uri? FinalUri, byte[]? Bytes)> DefaultDownloadAsync(Uri uri, long maxBytes, CancellationToken ct)
    {
        if (!IsAllowedDownload(uri)) return (null, null);
        using var resp = await Http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        var final = resp.RequestMessage?.RequestUri;
        if (!resp.IsSuccessStatusCode || !IsAllowedDownload(final)) return (final, null);
        if (resp.Content.Headers.ContentLength is long len && len > maxBytes) return (final, null);
        await using var s = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var ms = new MemoryStream();
        var buf = new byte[81920];
        int n;
        while ((n = await s.ReadAsync(buf, ct).ConfigureAwait(false)) > 0)
        {
            if (ms.Length + n > maxBytes) return (final, null);
            ms.Write(buf, 0, n);
        }
        return (final, ms.ToArray());
    }
}
