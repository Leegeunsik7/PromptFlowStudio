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

    private readonly ConcurrentDictionary<string, Lazy<Task<string?>>> _layers = new(StringComparer.Ordinal);
    private readonly string _ffmpeg;
    private readonly string _dir;
    private readonly FfmpegRunner _run;
    private readonly CancellationToken _ct;
    private int _rendered, _rewritten;

    /// <param name="ffmpeg">ffmpeg 경로.</param>
    /// <param name="workDir">레이어 파일 폴더(렌더 작업 폴더 — 렌더가 끝나면 함께 지워진다).</param>
    /// <param name="run">ffmpeg 실행기(컷과 같은 실행기).</param>
    /// <param name="ct">렌더 취소 토큰.</param>
    public PhotoStoryAtmosphereLayers(string ffmpeg, string workDir, FfmpegRunner run, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ffmpeg);
        ArgumentNullException.ThrowIfNull(workDir);
        ArgumentNullException.ThrowIfNull(run);
        _ffmpeg = ffmpeg;
        _dir = workDir;
        _run = run;
        _ct = ct;
    }

    /// <summary>선렌더에 성공한 레이어 수.</summary>
    public int Rendered => Volatile.Read(ref _rendered);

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

    /// <summary>레이어 파일 이름 — 소스 체인의 SHA-256 앞 16자(같은 체인 = 같은 파일).</summary>
    public static string LayerFileName(string source)
    {
        ArgumentNullException.ThrowIfNull(source);
        return "atmo_" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(source)))[..16].ToLowerInvariant() + ".nut";
    }

    /// <summary>그래프 조각 안의 소스 체인 선렌더를 지금 시작한다(컷 렌더 전 분석 단계와 겹치게). 기다리지 않는다.</summary>
    public void Prime(string? graph)
    {
        foreach (var s in FindSources(graph)) _ = GetOrStart(s);
    }

    private Task<string?> GetOrStart(string source) => _layers.GetOrAdd(source, s => new Lazy<Task<string?>>(() => RenderAsync(s))).Value;

    private async Task<string?> RenderAsync(string source)
    {
        var path = Path.Combine(_dir, LayerFileName(source));
        try
        {
            var ok = await _run(_ffmpeg, BuildLayerArgs(source, path), _ct).ConfigureAwait(false) && File.Exists(path) && new FileInfo(path).Length > 0;
            if (!ok) return null;
            Interlocked.Increment(ref _rendered);
            return path;
        }
        catch (OperationCanceledException) { return null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            Program.Log("PhotoStory.AtmosphereLayer", ex);
            return null;
        }
    }

    /// <summary>시작된 선렌더가 모두 끝날 때까지 대기(작업 폴더 삭제 전). 렌더 작업은 예외를 내지 않는다.</summary>
    public async Task DrainAsync()
    {
        foreach (var kv in _layers)
        {
            try { await kv.Value.Value.ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { Program.Log("PhotoStory.AtmosphereLayer", ex); }   // 정리 경로는 예외로 끊지 않는다
        }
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
