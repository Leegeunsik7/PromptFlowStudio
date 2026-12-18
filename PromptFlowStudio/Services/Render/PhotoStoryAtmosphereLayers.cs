using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace PromptFlowStudio.Services.Render;

/// <summary>
/// 🌫 대기 레이어 1회 선렌더 — 컷 그래프의 대기 오버레이 소스(<c>color → geq</c> 라이트 스윕 + 부유 먼지)는 사진과 무관하게 (레이어 크기 · 프레임률 · 길이)만으로 정해진다.
/// 종전에는 컷마다 같은 geq 식을 픽셀·프레임마다 다시 평가했다(실측 1080p 출력 · 3초 컷 1개 CPU 8.5초 중 ≈3.5초).
/// 렌더당 1번만 무손실(<c>rawvideo · nut</c>)로 만들어 두고 컷 그래프의 그 소스 체인을 <c>movie=</c> 로 바꾼다 → 컷 출력은 프레임 MD5 까지 동일(실측 72/72),
/// 컷 CPU −35~40%. 선렌더 실패 · 취소 = 그 컷만 종전 인라인 geq(무중단 폴백). 컷 캐시 키는 바꾸기 전 인자로 계산한다(임시 경로가 키에 들어가지 않게).
/// </summary>
public sealed class PhotoStoryAtmosphereLayers
{
    /// <summary>대기 레이어 소스 체인 — <see cref="MotionFilterCompiler.CompileCinematicOverlay(bool, bool, bool, double, int, int, bool, bool, bool, bool, int, int)"/> 가 만드는 형태 그대로.</summary>
    private static readonly Regex s_source = new(@"color=c=black:s=\d+x\d+:r=\d+:d=[0-9.]+,format=yuv420p,geq=lum='[^']*':cb=128:cr=128",
                                                 RegexOptions.CultureInvariant | RegexOptions.Compiled, TimeSpan.FromSeconds(1));

    /// <summary>레이어 파일 키 스키마 표지 — 레이어 규격(코덱 · 컨테이너)이 바뀌면 올려 영구 캐시를 일괄 무효화.</summary>
    public const string LayerSchema = "pfs-atmo-v1";

    private readonly ConcurrentDictionary<string, Lazy<Task<string?>>> _layers = new(StringComparer.Ordinal);
    private readonly ConcurrentBag<string> _orphans = new();
    private readonly string _ffmpeg;
    private readonly string _dir;
    private readonly string? _cacheDir;
    private readonly FfmpegRunner _run;
    private readonly CancellationToken _ct;
    private int _rendered, _rewritten, _reused;

    /// <param name="ffmpeg">ffmpeg 경로.</param>
    /// <param name="workDir">레이어 파일 폴더(렌더 작업 폴더 — 렌더가 끝나면 함께 지워진다).</param>
    /// <param name="run">ffmpeg 실행기(컷과 같은 실행기).</param>
    /// <param name="ct">렌더 취소 토큰.</param>
    public PhotoStoryAtmosphereLayers(string ffmpeg, string workDir, FfmpegRunner run, CancellationToken ct)
        : this(ffmpeg, workDir, run, ct, cacheDir: null)
    {
    }

    /// <summary>
    /// ♻ 영구 캐시 — <paramref name="cacheDir"/>(컷 캐시 폴더 <c>photostory-cuts</c>)가 있으면 레이어를 거기에 (스키마 + 소스 체인 = 해상도 · fps · 길이 · 대기 식) 키 이름으로
    /// 원자적으로(임시 파일 → 교체) 남기고, 같은 키가 이미 있으면 ffmpeg 없이 그대로 쓴다(수정 시각 갱신 = LRU · 상한은 <see cref="PhotoStoryCutCache.Trim"/>).
    /// 캐시 폴더 쓰기 실패 = 종전대로 작업 폴더에 렌더.
    /// </summary>
    public PhotoStoryAtmosphereLayers(string ffmpeg, string workDir, FfmpegRunner run, CancellationToken ct, string? cacheDir)
    {
        ArgumentNullException.ThrowIfNull(ffmpeg);
        ArgumentNullException.ThrowIfNull(workDir);
        ArgumentNullException.ThrowIfNull(run);
        _ffmpeg = ffmpeg;
        _dir = workDir;
        _cacheDir = string.IsNullOrWhiteSpace(cacheDir) ? null : cacheDir;
        _run = run;
        _ct = ct;
    }

    /// <summary>선렌더에 성공한 레이어 수.</summary>
    public int Rendered => Volatile.Read(ref _rendered);

    /// <summary>♻ 영구 캐시에서 ffmpeg 없이 재사용한 레이어 수.</summary>
    public int Reused => Volatile.Read(ref _reused);

    /// <summary>레이어 파일로 바꾼 컷 인자 수.</summary>
    public int Rewritten => Volatile.Read(ref _rewritten);

    /// <summary>그래프 문자열 안의 대기 레이어 소스 체인(중복 제거 · 등장 순).</summary>
    public static List<string> FindSources(string? graph)
    {
        var list = new List<string>();
        if (string.IsNullOrEmpty(graph)) return list;
        foreach (Match m in s_source.Matches(graph))
            if (!list.Contains(m.Value)) list.Add(m.Value);
        return list;
    }

    /// <summary>레이어 1개 선렌더 인자 — 소스 체인을 lavfi 입력으로 그대로 돌려 무손실 rawvideo(nut)로 저장(같은 프레임 · 같은 타임스탬프).</summary>
    public static string[] BuildLayerArgs(string source, string outputPath)
        => ["-y", "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", source, "-c:v", "rawvideo", "-f", "nut", outputPath];

    /// <summary>레이어 파일 이름 — (<see cref="LayerSchema"/> + 소스 체인)의 SHA-256 앞 16자(같은 체인 = 같은 파일 · 영구 캐시 키).</summary>
    public static string LayerFileName(string source)
    {
        ArgumentNullException.ThrowIfNull(source);
        return "atmo_" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(LayerSchema + "\u001e" + source)))[..16].ToLowerInvariant() + ".nut";
    }

    /// <summary>그래프 조각 안의 소스 체인 선렌더를 지금 시작한다(컷 렌더 전 분석 단계와 겹치게). 기다리지 않는다.</summary>
    public void Prime(string? graph)
    {
        foreach (var s in FindSources(graph)) _ = GetOrStart(s);
    }

    private Task<string?> GetOrStart(string source) => _layers.GetOrAdd(source, s => new Lazy<Task<string?>>(() => RenderAsync(s))).Value;

    private async Task<string?> RenderAsync(string source)
    {
        var name = LayerFileName(source);
        if (_cacheDir is not null && TryReuse(Path.Combine(_cacheDir, name)) is { } hit)
        {
            Interlocked.Increment(ref _reused);
            return hit;
        }
        var cached = _cacheDir is not null && TryCreateDir(_cacheDir);
        // 영구 캐시 = 캐시 폴더 안 임시 이름으로 렌더 → 완성본만 원자적 교체(동시 렌더 · 중단된 렌더가 반쪽 레이어를 남기지 않게)
        var path = cached ? Path.Combine(_cacheDir!, name + ".tmp-" + Guid.NewGuid().ToString("N")[..8]) : Path.Combine(_dir, name);
        try
        {
            var ok = await _run(_ffmpeg, BuildLayerArgs(source, path), _ct).ConfigureAwait(false) && File.Exists(path) && new FileInfo(path).Length > 0;
            if (!ok)
            {
                if (cached) TryDelete(path);
                return null;
            }
            Interlocked.Increment(ref _rendered);
            return cached ? Publish(path, Path.Combine(_cacheDir!, name)) : path;
        }
        catch (OperationCanceledException) { if (cached) TryDelete(path); return null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            Program.Log("PhotoStory.AtmosphereLayer", ex);
            if (cached) TryDelete(path);
            return null;
        }
    }

    /// <summary>캐시 레이어가 있으면(빈 파일 아님) 수정 시각을 갱신(LRU)하고 경로를, 없으면 null.</summary>
    private static string? TryReuse(string path)
    {
        try
        {
            var fi = new FileInfo(path);
            if (!fi.Exists || fi.Length <= 0) return null;
            try { fi.LastWriteTimeUtc = DateTime.UtcNow; } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }   // 읽기 중인 다른 렌더 — LRU 갱신만 생략
            return path;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
    }

    /// <summary>임시 렌더본을 캐시 이름으로 교체. 교체 실패(다른 렌더가 같은 레이어를 읽는 중 등) = 이미 있는 완성본, 그것도 없으면 이번 렌더만 임시본을 쓰고 끝에 지운다.</summary>
    private string Publish(string tmp, string final)
    {
        try
        {
            File.Move(tmp, final, overwrite: true);
            return final;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (TryReuse(final) is { } other) { TryDelete(tmp); return other; }
            _orphans.Add(tmp);
            return tmp;
        }
    }

    private static bool TryCreateDir(string dir)
    {
        try { Directory.CreateDirectory(dir); return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            Program.Log("PhotoStory.AtmosphereLayer.CacheDir", ex);
            return false;
        }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
    }

    /// <summary>시작된 선렌더가 모두 끝날 때까지 대기(작업 폴더 삭제 전). 렌더 작업은 예외를 내지 않는다. 캐시에 올리지 못한 임시 레이어는 여기서 지운다.</summary>
    public async Task DrainAsync()
    {
        foreach (var kv in _layers)
        {
            try { await kv.Value.Value.ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { Program.Log("PhotoStory.AtmosphereLayer", ex); }   // 정리 경로는 예외로 끊지 않는다
        }
        while (_orphans.TryTake(out var orphan)) TryDelete(orphan);
    }

    /// <summary>
    /// 컷 인자의 <c>-filter_complex</c> 안 대기 소스 체인을 선렌더 레이어(<c>movie=filename='…'</c>)로 바꾼 사본. 소스가 없거나 선렌더 실패면 원본 그대로.
    /// </summary>
    public async Task<string[]> RewriteAsync(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);
        var at = Array.IndexOf(args, "-filter_complex");
        if (at < 0 || at + 1 >= args.Length) return args;
        var graph = args[at + 1];
        var sources = FindSources(graph);
        if (sources.Count == 0) return args;
        var g = graph;
        foreach (var s in sources)
        {
            var path = await GetOrStart(s).ConfigureAwait(false);
            if (path is not null && File.Exists(path)) g = g.Replace(s, "movie=filename=" + FFmpegVideoStitchService.EscapeFilterPath(path), StringComparison.Ordinal);
        }
        if (ReferenceEquals(g, graph) || g == graph) return args;
        var copy = (string[])args.Clone();
        copy[at + 1] = g;
        Interlocked.Increment(ref _rewritten);
        return copy;
    }
}
