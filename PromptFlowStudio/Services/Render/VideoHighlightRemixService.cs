using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using PromptFlowStudio.Services.Engines;

namespace PromptFlowStudio.Services.Render;

/// <summary>리믹스 원천 모드 — 실제 키프레임(로컬 · yt-dlp) / 유튜브 썸네일 앵커 / 텍스트 전용.</summary>
public enum HighlightRemixMode : byte { LocalKeyframes, YouTubeKeyframes, YouTubeThumbnail, TextOnly }

/// <summary>유튜브 URL 파싱 결과 — 11자 영상 ID · 시작 초(없으면 null) · 원 입력과 무관한 정규 URL.</summary>
public readonly record struct YouTubeVideoRef(string VideoId, double? StartSec)
{
    /// <summary>yt-dlp · oEmbed 에 넘기는 유일한 URL — 사용자 문자열은 절대 그대로 전달하지 않는다.</summary>
    public string CanonicalUrl => "https://www.youtube.com/watch?v=" + VideoId;
}

/// <summary>리믹스 컷 1건 — 5초 · I2V 참조(없으면 T2V) · 원문 · 한/영 캡션.</summary>
public readonly record struct HighlightRemixCut(int CutIndex, string Prompt, string Caption, string? ReferenceImagePath);

/// <summary>리믹스 결과 — 실패 시 <see cref="Cuts"/> 빈 배열.</summary>
public sealed record HighlightRemixPlan(bool Ok, string Message, HighlightRemixMode Mode, string Title, string? BatchDirectory, HighlightRemixCut[] Cuts, int SceneHits = 0)
{
    public static HighlightRemixPlan Fail(string message) => new(false, message, HighlightRemixMode.TextOnly, "", null, Array.Empty<HighlightRemixCut>());

    /// <summary>UI 요약 배지.</summary>
    public string ModeLabel => Mode switch
    {
        HighlightRemixMode.LocalKeyframes => "🎞️ 로컬 영상 키프레임",
        HighlightRemixMode.YouTubeKeyframes => "🎞️ 유튜브 영상 키프레임(yt-dlp)",
        HighlightRemixMode.YouTubeThumbnail => "🖼️ 유튜브 썸네일 앵커(yt-dlp 없음)",
        _ => "📝 텍스트 전용(참조 이미지 없음)",
    };
}

/// <summary>키프레임 추출 결과 — 성공 시 항상 3장 · 장면 전환 적중 수.</summary>
public sealed record KeyframeExtraction(bool Ok, string[] Frames, int SceneHits, double? DurationSec, string Message);

/// <summary>프로세스 실행 시임(테스트 주입) — 기본 <see cref="ProcessRunner"/>.</summary>
public delegate Task<ProcessResult> RemixProcessRunner(string exe, IReadOnlyList<string> args, CancellationToken ct);

/// <summary>HTTP GET 시임(테스트 주입) — 2xx 본문(상한 초과 · 실패 = null).</summary>
public delegate Task<byte[]?> RemixFetcher(Uri uri, int maxBytes, CancellationToken ct);

/// <summary>
/// 🎞️ 영상/유튜브 → 15초(3컷 × 5초) 시네마틱 하이라이트 리믹스.
///   ▸ 로컬: ffprobe 길이 → 축소 프레임 장면 전환(<c>select='gt(scene,0.28)'</c> · 최대 60초 창) → 15/50/85% 근접 전환점, 없으면 균등 시각 → 그래도 실패면 첫 프레임. 항상 3장.
///   ▸ 유튜브: 엄격 파서(호스트 허용 목록 · 11자 ID) → yt-dlp 있으면 하이라이트 창(≤60초 · ≤1080p mp4)만 임시 폴더로 받아 키프레임 추출 후 즉시 삭제,
///     없으면 oEmbed 제목 + maxres/hq 썸네일 앵커(실패 시 텍스트 전용) — 어떤 경우에도 3컷 덱을 돌려준다.
///   ▸ 참조 이미지: <c>%LocalAppData%\PromptFlowStudio\remix_refs\&lt;batchId&gt;\</c> · 7일 경과 배치 자동 정리.
/// </summary>
public sealed class VideoHighlightRemixService
{
    public const string RefsFolderName = "remix_refs";
    public static readonly TimeSpan RefsRetention = TimeSpan.FromDays(7);
    public const double SceneThreshold = 0.28;
    public const int CutCount = 3;
    public const float CutSeconds = 5f;
    /// <summary>분석 · 다운로드 창 상한(초).</summary>
    public const int MaxWindowSec = 60;
    /// <summary>길이 미상일 때 균등 폴백이 가정하는 창(초).</summary>
    public const double AssumedWindowSec = 15;
    public const int MaxThumbnailBytes = 5 * 1024 * 1024, MaxMetaBytes = 64 * 1024;
    /// <summary>yt-dlp 단일 다운로드 상한.</summary>
    public const string MaxDownloadSize = "300M";
    public const int MaxDirectionLength = 160, MaxTitleLength = 100;
    public static readonly string[] LocalVideoExtensions = { ".mp4", ".mov", ".mkv", ".webm" };
    public static readonly double[] UniformFractions = { 0.15, 0.50, 0.85 };

    /// <summary>참조 사진 I2V 정체성 보존(구도는 고정하지 않음 — 다이내믹 카메라 허용).</summary>
    public const string DynamicIdentitySuffix = "preserve subject identity and architecture of the photo, dynamic cinematic camera, dramatic lighting";

    /// <summary>컷 ①②③ 다이내믹 시네마틱 모션(오프닝 항공 접근 → 측면 건축 글라이드 → 로우앵글 틸트 피날레).</summary>
    public static readonly string[] DynamicMotion =
    {
        "opening, sweeping wide aerial approach, twilight light trails, dramatic reveal",
        "highlight, smooth lateral architectural glide, volumetric light reflections, depth",
        "finale, dramatic low-angle upward tilt, golden bokeh, atmospheric glow",
    };

    /// <summary>1클릭 업그레이드 프리셋(칩 라벨, 방향 문구).</summary>
    public static readonly (string Label, string Direction)[] Presets =
    {
        ("🌌 로그인 배경·야경 업그레이드", "blue hour night cityscape upgrade, drone aerial glide, glowing light trails, deep contrast, calm loop-friendly background"),
        ("🎬 시네마틱 광고 컷", "premium commercial look, anamorphic flare, controlled key light, elegant slow camera moves, polished color grade"),
        ("⚡ 다이내믹 쇼츠 하이라이트", "fast-paced shorts highlight, punchy energetic motion, bold vivid color, high-impact framing"),
    };

    private static readonly string[] AllowedHosts = { "youtube.com", "www.youtube.com", "m.youtube.com", "music.youtube.com", "youtu.be", "www.youtu.be" };
    private static readonly string[] FetchHosts = { "www.youtube.com", "i.ytimg.com" };

    private readonly Func<string?> _ffmpeg;
    private readonly Func<string?> _ytDlp;
    private readonly RemixProcessRunner _run;
    private readonly RemixFetcher _fetch;
    private readonly Func<DateTime> _utcNow;

    public string RefsRoot { get; }

    public VideoHighlightRemixService() : this(null) { }

    public VideoHighlightRemixService(string? refsRoot, Func<string?>? resolveFfmpeg = null, Func<string?>? resolveYtDlp = null,
        RemixProcessRunner? runner = null, RemixFetcher? fetch = null, Func<DateTime>? utcNow = null)
    {
        RefsRoot = string.IsNullOrWhiteSpace(refsRoot) ? DefaultRefsRoot : refsRoot;
        _ffmpeg = resolveFfmpeg ?? DefaultFfmpeg;
        _ytDlp = resolveYtDlp ?? DefaultYtDlp;
        _run = runner ?? DefaultRunAsync;
        _fetch = fetch ?? DefaultFetchAsync;
        _utcNow = utcNow ?? (static () => DateTime.UtcNow);
    }

    public static string DefaultRefsRoot => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PromptFlowStudio", RefsFolderName);

    // ── 🔗 유튜브 URL 파서(SSRF · 인자 주입 방지) ──

    /// <summary>
    /// 표준 유튜브 URL 만 허용 — http(s) · 허용 호스트 · 기본 포트 · 사용자 정보 없음 · 11자 ID(<c>[A-Za-z0-9_-]</c>).
    /// <c>watch?v=</c> · <c>youtu.be/</c> · <c>shorts/</c> · <c>embed/</c> · <c>live/</c> 와 <c>t=</c>/<c>start=</c>(90 · 90s · 1m30s · 1h2m3s) 지원.
    /// </summary>
    public static bool TryParseYouTubeUrl(string? input, out YouTubeVideoRef result)
    {
        result = default;
        if (string.IsNullOrWhiteSpace(input) || input.Length > 2048) return false;
        var text = input.Trim();
        if (!text.Contains("://", StringComparison.Ordinal)) text = "https://" + text;
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri)) return false;
        if (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp) return false;
        if (uri.UserInfo.Length > 0 || !uri.IsDefaultPort) return false;
        var host = uri.IdnHost.ToLowerInvariant();
        if (Array.IndexOf(AllowedHosts, host) < 0) return false;

        var segs = uri.AbsolutePath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        var query = ParseQuery(uri.Query);
        string? id = null;
        if (host.EndsWith("youtu.be", StringComparison.Ordinal)) id = segs.Length == 1 ? segs[0] : null;
        else if (segs.Length == 1 && segs[0] == "watch") id = query.TryGetValue("v", out var v) ? v : null;
        else if (segs.Length == 2 && segs[0] is "shorts" or "embed" or "live" or "v") id = segs[1];
        if (id is null || !IsValidVideoId(id)) return false;

        double? start = null;
        if ((query.TryGetValue("t", out var t) || query.TryGetValue("start", out t)) && ParseTimestamp(t) is double s) start = s;
        else if (uri.Fragment.StartsWith("#t=", StringComparison.Ordinal) && ParseTimestamp(uri.Fragment[3..]) is double fs) start = fs;
        result = new YouTubeVideoRef(id, start);
        return true;
    }

    public static bool IsValidVideoId(string? id)
    {
        if (id is null || id.Length != 11) return false;
        foreach (var ch in id) if (!(char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_')) return false;
        return true;
    }

    /// <summary><c>90</c> · <c>90s</c> · <c>1m30s</c> · <c>1h2m3s</c> → 초(0~24h). 형식 오류 null.</summary>
    public static double? ParseTimestamp(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 16) return null;
        var v = value.Trim().ToLowerInvariant();
        if (double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var plain))
            return plain is >= 0 and <= 86400 && double.IsFinite(plain) ? plain : null;
        double total = 0;
        long num = 0;   // int 이면 999999h × 3600 이 음수로 넘쳐 상한 검사를 통과

        var digits = 0;
        var any = false;
        foreach (var ch in v)
        {
            if (char.IsAsciiDigit(ch)) { if (++digits > 6) return null; num = num * 10 + (ch - '0'); continue; }
            if (digits == 0) return null;
            total += ch switch { 'h' => num * 3600, 'm' => num * 60, 's' => num, _ => double.NaN };
            if (double.IsNaN(total)) return null;
            num = 0; digits = 0; any = true;
        }
        if (digits > 0) return null;   // 단위 없는 꼬리
        return any && total <= 86400 ? total : null;
    }

    private static Dictionary<string, string> ParseQuery(string query)
    {
        var d = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var part in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = part.IndexOf('=');
            if (eq <= 0) continue;
            var k = Uri.UnescapeDataString(part[..eq]);
            if (!d.ContainsKey(k)) d[k] = Uri.UnescapeDataString(part[(eq + 1)..]);
        }
        return d;
    }

    // ── 🎞️ 로컬 영상 ──

    /// <summary>로컬 영상(<c>.mp4/.mov/.mkv/.webm</c>) → 3컷 × 5초 덱. 키프레임 추출 실패면 Ok=false(덱 불변).</summary>
    public async Task<HighlightRemixPlan> FromLocalVideoAsync(string? videoPath, double? startSec, string? direction, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(videoPath) || !File.Exists(videoPath)) return HighlightRemixPlan.Fail("영상 파일을 찾을 수 없습니다.");
        if (!IsLocalVideo(videoPath)) return HighlightRemixPlan.Fail("지원 형식: mp4 · mov · mkv · webm");
        await Task.Run(SweepStaleBatches).ConfigureAwait(false);   // 재귀 삭제 IO 를 호출(UI) 스레드에서 분리
        var dir = NewBatchDirectory();
        try
        {
            var k = await ExtractKeyframesAsync(videoPath, startSec, dir, ct).ConfigureAwait(false);
            if (!k.Ok) { TryDeleteDir(dir); return HighlightRemixPlan.Fail(k.Message); }
            var title = TitleFromFileName(videoPath);
            return BuildDeck(HighlightRemixMode.LocalKeyframes, title, direction, k.Frames, dir, k.SceneHits);
        }
        catch (OperationCanceledException) { TryDeleteDir(dir); return HighlightRemixPlan.Fail("취소됨"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Program.Log("HighlightRemix.Local", ex);
            TryDeleteDir(dir);
            return HighlightRemixPlan.Fail("키프레임 추출 실패: " + ex.Message);
        }
    }

    public static bool IsLocalVideo(string? path)
    {
        var ext = Path.GetExtension(path ?? "");
        foreach (var e in LocalVideoExtensions) if (ext.Equals(e, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    /// <summary>
    /// 키프레임 3장 추출 → <paramref name="outDir"/>\key_1..3.jpg. 장면 전환 → 균등(15/50/85%) → 첫 프레임 순 폴백.
    /// ffmpeg 부재 · 3장 미만이면 Ok=false(부분 산출물 삭제).
    /// </summary>
    public async Task<KeyframeExtraction> ExtractKeyframesAsync(string videoPath, double? startSec, string outDir, CancellationToken ct = default)
    {
        var ffmpeg = SafeResolve(_ffmpeg);
        if (ffmpeg is null) return new(false, Array.Empty<string>(), 0, null, "ffmpeg 를 찾을 수 없습니다(Tools 동봉 또는 PATH).");
        var src = Path.GetFullPath(videoPath);
        Directory.CreateDirectory(outDir);

        var duration = await ProbeDurationAsync(ffmpeg, src, ct).ConfigureAwait(false);
        var (start, window) = ResolveWindow(startSec, duration);
        var scenes = await DetectScenesAsync(ffmpeg, src, start, window ?? MaxWindowSec, ct).ConfigureAwait(false);
        var times = PickTimestamps(start, window ?? AssumedWindowSec, scenes, out var hits);

        var frames = new string[CutCount];
        for (var i = 0; i < CutCount; i++)
        {
            ct.ThrowIfCancellationRequested();
            var target = Path.Combine(outDir, "key_" + (i + 1).ToString(CultureInfo.InvariantCulture) + ".jpg");
            var uniform = start + (window ?? AssumedWindowSec) * UniformFractions[i];
            if (await TryFrameAsync(ffmpeg, src, times[i], target, ct).ConfigureAwait(false)
                || (Math.Abs(uniform - times[i]) > 0.01 && await TryFrameAsync(ffmpeg, src, uniform, target, ct).ConfigureAwait(false))
                || await TryFrameAsync(ffmpeg, src, null, target, ct).ConfigureAwait(false))
            {
                frames[i] = target;
                continue;
            }
            foreach (var f in frames) if (f is not null) TryDeleteFile(f);
            return new(false, Array.Empty<string>(), hits, duration, "키프레임 추출 실패(디코딩 불가 영상)");
        }
        return new(true, frames, hits, duration, hits > 0 ? "장면 전환 " + hits.ToString(CultureInfo.InvariantCulture) + "곳 사용" : "균등 시각 폴백");
    }

    /// <summary>분석 창 — 시작 = 오프셋(길이 안으로 클램프), 길이 = min(60, 남은 길이). 길이 미상이면 창 null.</summary>
    public static (double Start, double? Window) ResolveWindow(double? startSec, double? durationSec)
    {
        var s = startSec is double o && double.IsFinite(o) && o > 0 ? o : 0;
        if (durationSec is not double d || !double.IsFinite(d) || d <= 0) return (s, null);
        if (s >= d) s = Math.Max(0, d - Math.Min(d, AssumedWindowSec));   // 끝을 넘는 ?t= → 마지막 구간
        return (s, Math.Min(MaxWindowSec, d - s));
    }

    /// <summary>
    /// 목표 시각(창의 15/50/85%)마다 ±창/3 안의 가장 가까운 미사용 장면 전환점, 없으면 균등 시각. 장면 시각은 창 시작 기준 상대값.
    /// </summary>
    public static double[] PickTimestamps(double start, double window, IReadOnlyList<double>? sceneRelative, out int hits)
    {
        hits = 0;
        var w = window > 0 && double.IsFinite(window) ? window : AssumedWindowSec;
        var result = new double[CutCount];
        var used = new bool[sceneRelative?.Count ?? 0];
        for (var i = 0; i < CutCount; i++)
        {
            var target = w * UniformFractions[i];
            var best = -1;
            var bestDist = w / 3;
            for (var j = 0; j < used.Length; j++)
            {
                if (used[j]) continue;
                var t = sceneRelative![j];
                if (!double.IsFinite(t) || t < 0 || t > w) continue;
                var dist = Math.Abs(t - target);
                if (dist <= bestDist) { bestDist = dist; best = j; }
            }
            if (best >= 0) { used[best] = true; hits++; result[i] = start + sceneRelative![best] + 0.04; }   // 전환 직후 프레임(디졸브 중간 회피)
            else result[i] = start + target;
        }
        return result;
    }

    public static string[] BuildProbeDurationArgs(string videoPath)
        => new[] { "-v", "error", "-show_entries", "format=duration", "-of", "default=noprint_wrappers=1:nokey=1", videoPath };

    /// <summary>장면 전환 탐지 — 320px 축소 후 select+showinfo(저부하) · 창 상한. 결과는 stderr <c>pts_time:</c>.</summary>
    public static string[] BuildSceneDetectArgs(string videoPath, double start, double window)
    {
        var inv = CultureInfo.InvariantCulture;
        return new[]
        {
            "-hide_banner", "-nostdin", "-ss", start.ToString("0.###", inv), "-t", Math.Min(window, MaxWindowSec).ToString("0.###", inv), "-i", videoPath,
            "-an", "-vf", "scale=320:-2,select='gt(scene," + SceneThreshold.ToString("0.00", inv) + ")',showinfo", "-vsync", "vfr", "-f", "null", "-",
        };
    }

    /// <summary>단일 프레임(시크 null = 첫 프레임) · 원본 해상도(최대 폭 1920 · 1080p) · <c>.part</c> 라 먹서 명시.</summary>
    public static string[] BuildFrameArgs(string videoPath, double? seekSec, string outputPath)
    {
        var list = new List<string>(22) { "-y", "-hide_banner", "-loglevel", "error", "-nostdin" };
        if (seekSec is double s && s > 0) { list.Add("-ss"); list.Add(s.ToString("0.###", CultureInfo.InvariantCulture)); }
        list.AddRange(new[] { "-i", videoPath, "-frames:v", "1", "-vf", "scale='min(1920,iw)':-2", "-q:v", "2", "-c:v", "mjpeg", "-f", "image2", "-update", "1", outputPath });
        return list.ToArray();
    }

    /// <summary>showinfo stderr → <c>pts_time</c> 목록(오름차순 · 상한 200).</summary>
    public static List<double> ParseSceneTimes(string? stderr)
    {
        var list = new List<double>();
        if (string.IsNullOrEmpty(stderr)) return list;
        var i = 0;
        while (list.Count < 200 && (i = stderr.IndexOf("pts_time:", i, StringComparison.Ordinal)) >= 0)
        {
            i += 9;
            var j = i;
            while (j < stderr.Length && (char.IsAsciiDigit(stderr[j]) || stderr[j] is '.' or '-')) j++;
            if (double.TryParse(stderr.AsSpan(i, j - i), NumberStyles.Float, CultureInfo.InvariantCulture, out var t) && double.IsFinite(t) && t >= 0) list.Add(t);
            i = j;
        }
        list.Sort();
        return list;
    }

    private async Task<double?> ProbeDurationAsync(string ffmpeg, string src, CancellationToken ct)
    {
        var r = await _run(ProbeExeFor(ffmpeg), BuildProbeDurationArgs(src), ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return r.Started && r.ExitCode == 0 && double.TryParse(r.StdOut.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && double.IsFinite(d) && d > 0 ? d : null;
    }

    private async Task<List<double>> DetectScenesAsync(string ffmpeg, string src, double start, double window, CancellationToken ct)
    {
        var r = await _run(ffmpeg, BuildSceneDetectArgs(src, start, window), ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return r.Started ? ParseSceneTimes(r.StdErr + "\n" + r.StdOut) : new List<double>();
    }

    private async Task<bool> TryFrameAsync(string ffmpeg, string src, double? seek, string target, CancellationToken ct)
    {
        var part = target + ".part";
        TryDeleteFile(part);
        try
        {
            var r = await _run(ffmpeg, BuildFrameArgs(src, seek, part), ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (!r.Started || r.ExitCode != 0 || !File.Exists(part) || new FileInfo(part).Length == 0) return false;
            File.Move(part, target, overwrite: true);
            return true;
        }
        finally { TryDeleteFile(part); }
    }

    internal static string ProbeExeFor(string ffmpeg)
    {
        var name = OperatingSystem.IsWindows() ? "ffprobe.exe" : "ffprobe";
        try
        {
            var dir = Path.GetDirectoryName(ffmpeg);
            return !string.IsNullOrEmpty(dir) && File.Exists(Path.Combine(dir, name)) ? Path.Combine(dir, name) : name;
        }
        catch (Exception ex) when (ex is ArgumentException or PathTooLongException) { return name; }
    }

    // ── ▶️ 유튜브 ──

    /// <summary>
    /// 유튜브 URL → 3컷 × 5초 덱. yt-dlp 가용: 하이라이트 창만 임시 다운로드 → 키프레임 → 임시 폴더 즉시 삭제(실패/취소 포함).
    /// yt-dlp 부재/실패: oEmbed 제목 + 썸네일 앵커(실패 시 텍스트 전용). 잘못된 URL 만 Ok=false.
    /// </summary>
    public async Task<HighlightRemixPlan> FromYouTubeAsync(string? url, string? direction, CancellationToken ct = default)
    {
        if (!TryParseYouTubeUrl(url, out var video)) return HighlightRemixPlan.Fail("유튜브 영상 URL 이 아닙니다(youtube.com/watch · youtu.be · shorts 만 지원).");
        await Task.Run(SweepStaleBatches).ConfigureAwait(false);   // 재귀 삭제 IO 를 호출(UI) 스레드에서 분리
        var dir = NewBatchDirectory();
        try
        {
            var title = await FetchTitleAsync(video, ct).ConfigureAwait(false) ?? "YouTube " + video.VideoId;
            var ytdlp = SafeResolve(_ytDlp);
            var ytNote = "";
            if (ytdlp is not null)
            {
                var k = await DownloadAndExtractAsync(ytdlp, video, dir, ct).ConfigureAwait(false);
                if (k.Ok) return BuildDeck(HighlightRemixMode.YouTubeKeyframes, title, direction, k.Frames, dir, k.SceneHits);
                ytNote = " · yt-dlp 실패 → 썸네일 폴백(" + k.Message + ")";
            }
            var thumb = await FetchThumbnailAsync(video, dir, ct).ConfigureAwait(false);
            var frames = await FetchAutoFramesAsync(video, dir, thumb, ct).ConfigureAwait(false);   // 컷별 서로 다른 앵커(25/50/75% 자동 프레임) · 실패 컷만 썸네일
            var anchored = thumb is not null || Array.Exists(frames, static f => f is not null);
            var mode = anchored ? HighlightRemixMode.YouTubeThumbnail : HighlightRemixMode.TextOnly;
            if (!anchored) TryDeleteDir(dir);
            var plan = BuildDeck(mode, title, direction, frames, anchored ? dir : null, 0);
            return ytNote.Length == 0 ? plan : plan with { Message = plan.Message + ytNote };
        }
        catch (OperationCanceledException) { TryDeleteDir(dir); return HighlightRemixPlan.Fail("취소됨"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Program.Log("HighlightRemix.YouTube", ex);
            TryDeleteDir(dir);
            return HighlightRemixPlan.Fail("유튜브 리믹스 실패: " + ex.Message);
        }
    }

    /// <summary>
    /// yt-dlp 인자 — 사용자 설정 무시(<c>--ignore-config</c> · exec 훅 주입 차단) · 단일 영상 · ≤1080p mp4 · 창 ≤60초 · 용량 상한 · 정규 URL 은 <c>--</c> 뒤.
    /// </summary>
    public static string[] BuildYtDlpArgs(YouTubeVideoRef video, string outputTemplate, string? ffmpegPath)
    {
        var inv = CultureInfo.InvariantCulture;
        var start = video.StartSec ?? 0;
        var list = new List<string>(32)
        {
            "--ignore-config", "--no-playlist", "--no-progress", "--quiet", "--no-warnings", "--no-mtime", "--no-cache-dir",
            "--socket-timeout", "20", "--retries", "2", "--max-filesize", MaxDownloadSize,
            "-f", "bv*[height<=1080][ext=mp4]/b[height<=1080][ext=mp4]/bv*[height<=1080]/b[height<=1080]",
            "--download-sections", "*" + start.ToString("0.###", inv) + "-" + (start + MaxWindowSec).ToString("0.###", inv),
            "-o", outputTemplate,
        };
        if (!string.IsNullOrEmpty(ffmpegPath)) { list.Add("--ffmpeg-location"); list.Add(ffmpegPath); }
        list.Add("--");
        list.Add(video.CanonicalUrl);
        return list.ToArray();
    }

    private async Task<KeyframeExtraction> DownloadAndExtractAsync(string ytdlp, YouTubeVideoRef video, string outDir, CancellationToken ct)
    {
        var tmp = Path.Combine(Path.GetTempPath(), "pfs_remix_" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(tmp);
            var r = await _run(ytdlp, BuildYtDlpArgs(video, Path.Combine(tmp, "src.%(ext)s"), SafeResolve(_ffmpeg)), ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            string? downloaded = null;
            foreach (var f in Directory.EnumerateFiles(tmp, "src.*"))
                if (IsLocalVideo(f) && new FileInfo(f).Length > 0) { downloaded = f; break; }
            if (!r.Started || r.ExitCode != 0 || downloaded is null) return new(false, Array.Empty<string>(), 0, null, "다운로드 실패");
            return await ExtractKeyframesAsync(downloaded, 0, outDir, ct).ConfigureAwait(false);   // 이미 창만 받았으므로 오프셋 0
        }
        finally { TryDeleteDir(tmp); }   // 🧹 성공 · 실패 · 취소 모두 원본 영상 즉시 삭제(.part 포함)
    }

    private async Task<string?> FetchTitleAsync(YouTubeVideoRef video, CancellationToken ct)
    {
        var uri = new Uri("https://www.youtube.com/oembed?format=json&url=" + Uri.EscapeDataString(video.CanonicalUrl));
        var body = await SafeFetchAsync(uri, MaxMetaBytes, ct).ConfigureAwait(false);
        return body is null ? null : ParseOEmbedTitle(body);
    }

    /// <summary>oEmbed JSON 스키마 검증 — 객체 · <c>title</c> 문자열(제어문자 정리 · 100자). 그 외 null.</summary>
    public static string? ParseOEmbedTitle(byte[]? json)
    {
        if (json is null || json.Length == 0) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("title", out var t) || t.ValueKind != JsonValueKind.String) return null;
            var s = PromptFlowStudio.Services.Prompt.CharacterSeedVaultService.Sanitize(t.GetString(), MaxTitleLength);
            return s.Length == 0 ? null : s;
        }
        catch (JsonException) { return null; }
    }

    private async Task<string?> FetchThumbnailAsync(YouTubeVideoRef video, string dir, CancellationToken ct)
    {
        foreach (var name in new[] { "maxresdefault.jpg", "hqdefault.jpg" })
        {
            var bytes = await SafeFetchAsync(new Uri("https://i.ytimg.com/vi/" + video.VideoId + "/" + name), MaxThumbnailBytes, ct).ConfigureAwait(false);
            if (!IsUsableJpeg(bytes)) continue;
            return await SaveJpegAsync(bytes!, Path.Combine(dir, "thumb.jpg"), ct).ConfigureAwait(false);
        }
        return null;
    }

    /// <summary>
    /// yt-dlp 부재 폴백의 컷별 앵커 — 유튜브 자동 프레임 <c>hq1/hq2/hq3.jpg</c>(영상 25/50/75% 지점 · 480×360)를 컷 ①②③ 에 배정.
    /// 3컷이 같은 썸네일 1장을 공유하면 I2V 결과가 거의 동일한 15초가 되므로, 실패한 컷만 대표 썸네일로 채운다(전부 실패 + 썸네일 없음 = 전 컷 null).
    /// </summary>
    private async Task<string?[]> FetchAutoFramesAsync(YouTubeVideoRef video, string dir, string? thumb, CancellationToken ct)
    {
        var frames = new string?[CutCount];
        for (var i = 0; i < CutCount; i++)
        {
            var name = "hq" + (i + 1).ToString(CultureInfo.InvariantCulture) + ".jpg";
            var bytes = await SafeFetchAsync(new Uri("https://i.ytimg.com/vi/" + video.VideoId + "/" + name), MaxThumbnailBytes, ct).ConfigureAwait(false);
            frames[i] = IsUsableJpeg(bytes) ? await SaveJpegAsync(bytes!, Path.Combine(dir, "frame" + (i + 1).ToString(CultureInfo.InvariantCulture) + ".jpg"), ct).ConfigureAwait(false) : thumb;
        }
        return frames;
    }

    /// <summary>JPEG 매직 · 120×90 플레이스홀더(&lt;2KB) 거부.</summary>
    private static bool IsUsableJpeg(byte[]? bytes) => bytes is { Length: >= 2048 } && bytes[0] == 0xFF && bytes[1] == 0xD8;

    private static async Task<string> SaveJpegAsync(byte[] bytes, string target, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var part = target + ".part";
        try
        {
            await File.WriteAllBytesAsync(part, bytes, ct).ConfigureAwait(false);
            File.Move(part, target, overwrite: true);
            return target;
        }
        finally { TryDeleteFile(part); }
    }

    private async Task<byte[]?> SafeFetchAsync(Uri uri, int maxBytes, CancellationToken ct)
    {
        if (!IsAllowedFetch(uri)) return null;
        try { return await _fetch(uri, maxBytes, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException or InvalidOperationException)
        {
            Program.Log("HighlightRemix.Fetch", ex);
            return null;
        }
    }

    /// <summary>고정 호스트(https · www.youtube.com · i.ytimg.com)만 — 방어 심층(SSRF).</summary>
    public static bool IsAllowedFetch(Uri? uri)
        => uri is { IsAbsoluteUri: true } && uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort && uri.UserInfo.Length == 0
           && Array.IndexOf(FetchHosts, uri.IdnHost.ToLowerInvariant()) >= 0;

    // ── 🎬 덱 ──

    /// <summary>
    /// 3컷 × 5초 덱(순수 함수) — 컷마다 같은 순번 프레임을 I2V 참조로, 업그레이드 방향 + 비트 모션(오프닝 푸시 인 → 하이라이트 트래킹 → 피날레 풀백) 원문,
    /// 한/영 캡션. 원문은 <see cref="SeriesAutopilotPlanner.MaxCutPromptChars"/> 로 절단(연속성 앵커 부착 후 Wan 800자 이내).
    /// </summary>
    public static HighlightRemixPlan BuildDeck(HighlightRemixMode mode, string? title, string? direction, IReadOnlyList<string?> frames, string? batchDir, int sceneHits)
    {
        var dir = PromptFlowStudio.Services.Prompt.CharacterSeedVaultService.Sanitize(direction, MaxDirectionLength * 2);
        dir = SeriesAutopilotPlanner.Clip(dir.Trim().TrimEnd(',', '.', ' '), MaxDirectionLength);
        if (dir.Length == 0) dir = "cinematic upgrade, refined lighting, smooth camera motion";
        var rawTitle = PromptFlowStudio.Services.Prompt.CharacterSeedVaultService.Sanitize(title, MaxTitleLength * 2);
        var subject = PromptFlowStudio.Services.Gallery.SocialPublishKitBuilder.CleanPublicText(rawTitle);
        if (subject.Length == 0) subject = SeriesAutopilotPlanner.Clip(rawTitle, MaxTitleLength);
        subject = SeriesAutopilotPlanner.Clip(subject, MaxTitleLength);
        var anchored = mode != HighlightRemixMode.TextOnly;
        // 🎥 정지 슬라이드 방지 — 구도 고정 문구 대신 피사체/건축 정체성만 보존하고 카메라 · 조명은 적극적으로 움직이게.
        var keep = anchored ? DynamicIdentitySuffix : "cohesive subject and setting across cuts";
        var motion = DynamicMotion;
        string[] capKo = { "① 시작", "② 하이라이트", "③ 피날레" };
        string[] capEn = { "Opening", "Highlight", "Finale" };

        var cuts = new HighlightRemixCut[CutCount];
        for (var i = 0; i < CutCount; i++)
        {
            var body = (subject.Length > 0 ? subject + ", " : "") + dir + ", " + motion[i] + ", " + keep;
            var prompt = SeriesAutopilotPlanner.Clip(body, SeriesAutopilotPlanner.MaxCutPromptChars);
            var caption = (i == 0 && subject.Length > 0 ? capKo[i] + " · " + SeriesAutopilotPlanner.Clip(subject, 40) : capKo[i]) + "\n" + capEn[i];
            var frame = i < frames.Count ? frames[i] : null;
            cuts[i] = new HighlightRemixCut(i + 1, prompt, caption, anchored && !string.IsNullOrWhiteSpace(frame) ? frame : null);
        }
        var label = mode switch
        {
            HighlightRemixMode.LocalKeyframes => "로컬 영상 키프레임",
            HighlightRemixMode.YouTubeKeyframes => "유튜브 영상 키프레임",
            HighlightRemixMode.YouTubeThumbnail => "썸네일 앵커(yt-dlp 없음)",
            _ => "텍스트 전용",
        };
        var msg = "15초(3컷×5초) 리믹스 · " + label + (sceneHits > 0 ? " · 장면 전환 " + sceneHits.ToString(CultureInfo.InvariantCulture) + "곳" : "");
        return new HighlightRemixPlan(true, msg, mode, subject.Length > 0 ? subject : rawTitle, batchDir, cuts, sceneHits);
    }

    private static string TitleFromFileName(string path)
    {
        var n = Path.GetFileNameWithoutExtension(path).Replace('_', ' ').Replace('-', ' ');
        return PromptFlowStudio.Services.Prompt.CharacterSeedVaultService.Sanitize(n, MaxTitleLength);
    }

    // ── 🧹 배치 폴더 ──

    private string NewBatchDirectory()
        => Path.Combine(RefsRoot, _utcNow().ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture) + "_" + Guid.NewGuid().ToString("N")[..8]);

    /// <summary><see cref="RefsRetention"/> 경과 배치 폴더 삭제(루트 직계만 · 실패 격리). 삭제 수.</summary>
    public int SweepStaleBatches()
    {
        var n = 0;
        try
        {
            if (!Directory.Exists(RefsRoot)) return 0;
            var cutoff = _utcNow() - RefsRetention;
            foreach (var d in Directory.EnumerateDirectories(RefsRoot))
            {
                try
                {
                    if (Directory.GetLastWriteTimeUtc(d) < cutoff) { Directory.Delete(d, recursive: true); n++; }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Program.Log("HighlightRemix.Sweep", ex); }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Program.Log("HighlightRemix.Sweep", ex); }
        return n;
    }

    private static void TryDeleteDir(string? dir)
    {
        try { if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Program.Log("HighlightRemix.Cleanup", ex); }
    }

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static string? SafeResolve(Func<string?> f)
    {
        try { return f(); }
        catch (Exception ex) { Program.Log("HighlightRemix.Resolve", ex); return null; }
    }

    private static string? DefaultFfmpeg() => FfmpegLocator.Locate().Path;

    private static string? DefaultYtDlp()
        => YtDlpProvisioner.Resolve();   // ⬇️ %LocalAppData%/PromptFlowStudio/Tools/yt-dlp/yt-dlp.exe → PATH

    private static Task<ProcessResult> DefaultRunAsync(string exe, IReadOnlyList<string> args, CancellationToken ct)
        => ProcessRunner.RunAsync(exe, args, ct: ct);

    // 리다이렉트 금지(허용 호스트 밖으로 끌려가지 않게) · 15초 타임아웃 · 지수 백오프 재시도(5xx/네트워크만)
    private static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(15) };

    private static async Task<byte[]?> DefaultFetchAsync(Uri uri, int maxBytes, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            if (attempt > 0) await Task.Delay(300 * (1 << (attempt - 1)), ct).ConfigureAwait(false);
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, uri);
                req.Headers.UserAgent.ParseAdd("PromptFlowStudio/1.0");
                using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                if ((int)resp.StatusCode >= 500 || resp.StatusCode == HttpStatusCode.TooManyRequests) continue;
                if (!resp.IsSuccessStatusCode) return null;
                if (resp.Content.Headers.ContentLength is long cl && cl > maxBytes) return null;
                await using var s = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                using var ms = new MemoryStream();
                var buf = new byte[16 * 1024];
                int read;
                while ((read = await s.ReadAsync(buf, ct).ConfigureAwait(false)) > 0)
                {
                    if (ms.Length + read > maxBytes) return null;
                    ms.Write(buf, 0, read);
                }
                return ms.ToArray();
            }
            catch (HttpRequestException) when (attempt < 2) { }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested && attempt < 2) { }   // 타임아웃
        }
        return null;
    }
}
