using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using PromptFlowStudio.Services.Engines;   // ProcessRunner

namespace PromptFlowStudio.Services.Render;

/// <summary>
/// 통합 프로브 결과 — 해상도·FPS·SAR·오디오 유무(<see cref="Probe"/>) · 코덱·픽셀 포맷·오디오 규격(<see cref="Spec"/>) · 컨테이너 길이(초).
/// 영상 스트림이 없으면 <see cref="Probe"/>·<see cref="Spec"/> 은 null(오디오 전용 파일도 길이는 유효).
/// </summary>
public sealed record MediaProbeInfo(StitchProbe? Probe, StitchStreamSpec? Spec, double? DurationSec);

/// <summary>
/// [PromptFlowStudio] 🗂 미디어 프로브 캐시 — 합본 파이프라인이 같은 파일에 따로따로 띄우던 ffprobe 3종
/// (해상도/FPS · 길이 · 스트림 규격)을 <b>1회 호출</b>(<see cref="BuildProbeArgs"/>)로 합치고, 결과를 파일 지문(전체 경로 + 크기 + 수정 시각)으로 캐싱한다.
///   ▸ 컷 1개당 ffprobe 프로세스 3회 → 1회, 마스터링 단계가 같은 합본을 다시 물어볼 때는 0회.
///   ▸ 파일이 바뀌면(크기·수정 시각) 지문이 달라져 자동으로 다시 측정 — 임시본 교체(<c>File.Move</c>) 뒤에도 낡은 값을 돌려주지 않는다.
///   ▸ 실패(프로세스 오류 · 형식 위반 · 파일 없음)는 캐싱하지 않는다. 같은 파일 동시 요청은 한 번만 실행.
/// </summary>
public sealed class MediaProbeCache
{
    /// <summary>ffprobe 실행기(ffprobe 경로 · 영상 경로) → stdout JSON(실패 null).</summary>
    public delegate Task<string?> ProbeRunner(string ffprobeExe, string videoPath, CancellationToken ct);

    /// <summary>앱 공용 인스턴스.</summary>
    public static MediaProbeCache Shared { get; } = new();

    /// <summary>기본 보관 상한(파일 수) — 넘으면 통째로 비운다(컷 수십 개짜리 합본 몇 번 분량).</summary>
    public const int DefaultCapacity = 512;

    private readonly ConcurrentDictionary<string, Entry> _map = new(StringComparer.OrdinalIgnoreCase);
    private readonly ProbeRunner _run;
    private readonly int _capacity;
    private long _hits, _misses;

    private sealed record Entry(long Length, long WriteTicks, Task<MediaProbeInfo?> Task);

    public MediaProbeCache() : this(null) { }

    /// <param name="runner">ffprobe 실행기(테스트 주입 · null = <see cref="ProcessRunner"/> 경량 프로브 게이트).</param>
    /// <param name="capacity">보관 상한.</param>
    public MediaProbeCache(ProbeRunner? runner, int capacity = DefaultCapacity)
    {
        _run = runner ?? DefaultRunAsync;
        _capacity = Math.Max(1, capacity);
    }

    /// <summary>캐시 적중 수 · 실제 ffprobe 실행 수 · 보관 중인 파일 수.</summary>
    public long Hits => Interlocked.Read(ref _hits);
    public long Misses => Interlocked.Read(ref _misses);
    public int Count => _map.Count;

    /// <summary>통합 프로브 인자 — 스트림(종류·코덱·픽셀 포맷·해상도·SAR·FPS·샘플레이트·채널) + 컨테이너 길이를 JSON 한 번에.</summary>
    public static string[] BuildProbeArgs(string videoPath) =>
    [
        "-v", "error", "-show_entries",
        "stream=codec_type,codec_name,pix_fmt,width,height,sample_aspect_ratio,r_frame_rate,sample_rate,channels:format=duration",
        "-of", "json", videoPath,
    ];

    /// <summary>ffmpeg 옆 ffprobe(없으면 PATH 의 이름).</summary>
    public static string ResolveFfprobe(string? ffmpegExe)
    {
        var name = OperatingSystem.IsWindows() ? "ffprobe.exe" : "ffprobe";
        var dir = string.IsNullOrEmpty(ffmpegExe) ? null : Path.GetDirectoryName(ffmpegExe);
        return !string.IsNullOrEmpty(dir) && File.Exists(Path.Combine(dir, name)) ? Path.Combine(dir, name) : name;
    }

    /// <summary>
    /// 통합 JSON 파싱 — 첫 video 스트림 해상도·SAR(<c>1:1</c>/<c>0:1</c>/<c>N/A</c> = 정사각)·FPS, audio 스트림 유무, 스트림 규격, <c>format.duration</c>.
    /// 스트림도 길이도 못 읽으면 null.
    /// </summary>
    public static MediaProbeInfo? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            int w = 0, h = 0;
            double fps = 0;
            bool audio = false, nonSquare = false;
            if (root.TryGetProperty("streams", out var streams) && streams.ValueKind == JsonValueKind.Array)
            {
                foreach (var s in streams.EnumerateArray())
                {
                    if (s.ValueKind != JsonValueKind.Object) continue;
                    var type = Text(s, "codec_type");
                    if (type == "audio") audio = true;
                    else if (type == "video" && w == 0 && Int(s, "width") is > 0 and var pw && Int(s, "height") is > 0 and var ph)
                    {
                        w = pw; h = ph;
                        fps = FFmpegVideoStitchService.ParseFrameRate(Text(s, "r_frame_rate"));
                        nonSquare = IsNonSquare(Text(s, "sample_aspect_ratio"));
                    }
                }
            }
            double? duration = null;
            if (root.TryGetProperty("format", out var fmt) && fmt.ValueKind == JsonValueKind.Object
                && double.TryParse(Text(fmt, "duration"), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && d > 0 && double.IsFinite(d)) duration = d;
            var probe = w == 0 ? null : new StitchProbe(w, h, audio, fps, nonSquare);
            if (probe is null && duration is null) return null;
            return new MediaProbeInfo(probe, probe is null ? null : FFmpegVideoStitchService.ParseStreamSpecJson(json), duration);
        }
        catch (JsonException) { return null; }
    }

    private static bool IsNonSquare(string? sar)
    {
        if (string.IsNullOrEmpty(sar)) return false;
        var c = sar.IndexOf(':');
        return c > 0
            && int.TryParse(sar.AsSpan(0, c), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n)
            && int.TryParse(sar.AsSpan(c + 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out var den)
            && n > 0 && den > 0 && n != den;
    }

    private static string? Text(JsonElement o, string name)
        => !o.TryGetProperty(name, out var v) ? null
         : v.ValueKind == JsonValueKind.String ? v.GetString()
         : v.ValueKind == JsonValueKind.Number ? v.GetRawText() : null;

    private static int? Int(JsonElement o, string name)
        => int.TryParse(Text(o, name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : null;

    /// <summary>
    /// 파일 1개의 통합 프로브 — 지문이 같으면 캐시(ffprobe 0회), 다르면 1회 실행. 파일 없음·실패는 null(캐싱 안 함). 호출자 취소는 그대로 전파.
    /// </summary>
    public async Task<MediaProbeInfo?> GetAsync(string? ffmpegExe, string? videoPath, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(videoPath)) return null;
        string full;
        long length, ticks;
        try
        {
            full = Path.GetFullPath(videoPath);
            var fi = new FileInfo(full);
            if (!fi.Exists) return null;
            length = fi.Length;
            ticks = fi.LastWriteTimeUtc.Ticks;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or IOException or UnauthorizedAccessException) { return null; }

        if (_map.TryGetValue(full, out var hit) && hit.Length == length && hit.WriteTicks == ticks && !hit.Task.IsFaulted && !hit.Task.IsCanceled)
        {
            var cached = await hit.Task.WaitAsync(ct).ConfigureAwait(false);
            if (cached is not null) { Interlocked.Increment(ref _hits); return cached; }
        }

        if (_map.Count >= _capacity) Clear();
        Interlocked.Increment(ref _misses);
        // 측정 자체는 호출자 취소와 분리(다른 대기자가 같은 결과를 공유) — 대기만 취소된다
        var entry = new Entry(length, ticks, ProbeCoreAsync(ResolveFfprobe(ffmpegExe), full));
        _map[full] = entry;
        MediaProbeInfo? info;
        try { info = await entry.Task.WaitAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { Program.Log("MediaProbeCache.Probe", ex); info = null; }
        if (info is null) _map.TryRemove(new System.Collections.Generic.KeyValuePair<string, Entry>(full, entry));
        return info;
    }

    private async Task<MediaProbeInfo?> ProbeCoreAsync(string ffprobe, string full)
    {
        using var to = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            var json = await _run(ffprobe, full, to.Token).ConfigureAwait(false);
            var info = Parse(json);
            if (info is not null) _raw[full] = json!;
            return info;
        }
        catch (OperationCanceledException) { return null; }
    }

    /// <summary>성공한 프로브의 원본 JSON(경로별) — ♻ 컷 캐시가 클립 옆에 함께 보관해 적중 시 ffprobe 없이 <see cref="Seed"/> 로 되살린다.</summary>
    private readonly ConcurrentDictionary<string, string> _raw = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 지문(크기 · 수정 시각)이 지금 파일과 같은 성공 프로브의 원본 JSON. 측정 전 · 실패 · 파일이 바뀐 뒤면 null.
    /// </summary>
    public string? RawJsonFor(string? videoPath)
    {
        if (string.IsNullOrWhiteSpace(videoPath)) return null;
        try
        {
            var full = Path.GetFullPath(videoPath);
            var fi = new FileInfo(full);
            if (!fi.Exists || !_map.TryGetValue(full, out var e) || e.Length != fi.Length || e.WriteTicks != fi.LastWriteTimeUtc.Ticks
                || !e.Task.IsCompletedSuccessfully || e.Task.Result is null) return null;
            return _raw.TryGetValue(full, out var json) ? json : null;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>
    /// 이미 아는 프로브 JSON(같은 바이트의 파일을 잰 결과)으로 캐시 항목을 채운다 — 이후 <see cref="GetAsync"/> 는 ffprobe 0회.
    /// 파싱 실패 · 파일 없음은 false(아무것도 바꾸지 않음 → 종전대로 실측).
    /// </summary>
    public bool Seed(string? videoPath, string? json)
    {
        if (string.IsNullOrWhiteSpace(videoPath) || Parse(json) is not { } info) return false;
        try
        {
            var full = Path.GetFullPath(videoPath);
            var fi = new FileInfo(full);
            if (!fi.Exists) return false;
            if (_map.Count >= _capacity) Clear();
            _map[full] = new Entry(fi.Length, fi.LastWriteTimeUtc.Ticks, Task.FromResult<MediaProbeInfo?>(info));
            _raw[full] = json!;
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>파일 1개의 캐시 항목 제거(제자리 덮어쓰기 직후 등).</summary>
    public void Invalidate(string? videoPath)
    {
        if (string.IsNullOrWhiteSpace(videoPath)) return;
        try { var full = Path.GetFullPath(videoPath); _map.TryRemove(full, out _); _raw.TryRemove(full, out _); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { }
    }

    /// <summary>전체 비우기.</summary>
    public void Clear() { _map.Clear(); _raw.Clear(); }

    private static async Task<string?> DefaultRunAsync(string ffprobe, string video, CancellationToken ct)
    {
        var r = await ProcessRunner.RunAsync(ffprobe, BuildProbeArgs(video), ProcessCategory.LightweightProbe, ct: ct).ConfigureAwait(false);
        return r.Ok ? r.StdOut : null;
    }
}
