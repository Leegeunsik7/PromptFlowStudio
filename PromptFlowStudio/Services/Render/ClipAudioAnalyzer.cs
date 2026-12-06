using System.Globalization;
using PromptFlowStudio.Services.Engines;

namespace PromptFlowStudio.Services.Render;

/// <summary>
/// 🎙 영상 클립 오디오 판별 결과 — 오디오 스트림 유무 · 평균/최대 음량(dBFS · <c>volumedetect</c>).
/// 스트림이 없으면 <see cref="HasAudio"/> false(음량은 음의 무한대).
/// </summary>
public readonly record struct ClipAudioLevel(bool HasAudio, double MeanDb, double MaxDb)
{
    /// <summary>오디오 스트림 없음.</summary>
    public static readonly ClipAudioLevel None = new(false, double.NegativeInfinity, double.NegativeInfinity);

    /// <summary>
    /// 실제로 들리는 소리(나레이션 · 현장음)인가 — 평균 ≥ <see cref="ClipAudioAnalyzer.MinMeanDb"/> 그리고 최대 ≥ <see cref="ClipAudioAnalyzer.MinPeakDb"/>.
    /// 디지털 무음 트랙(Wan 2.2 기본 출력 · 평균 −91dB)과 바닥 잡음뿐인 트랙은 false.
    /// </summary>
    public bool IsAudible => HasAudio && double.IsFinite(MeanDb) && double.IsFinite(MaxDb)
                          && MeanDb >= ClipAudioAnalyzer.MinMeanDb && MaxDb >= ClipAudioAnalyzer.MinPeakDb;
}

/// <summary>
/// 🎙 영상 클립 원본 오디오 사전 판별(순수 함수 + FFmpeg <c>volumedetect</c> 1회) — 포토 스토리 합본이 '소리가 실제로 있는 영상 컷'만
/// 원본 오디오를 살리도록, 오디오 스트림 유무와 유효 음량을 잰다.
///   ▸ 스트림 없음 → <see cref="ClipAudioLevel.None"/> · 무음 트랙 → 평균 −91dB(불가청) · 나레이션/현장음 → 가청.
///   ▸ 측정 구간은 카드가 실제로 쓰는 앞부분(<c>-t</c>)으로 제한한다(뒤쪽에만 소리가 있는 긴 영상은 그 컷에서 들리지 않으므로 무음 취급).
/// </summary>
public static class ClipAudioAnalyzer
{
    /// <summary>가청 판정 하한 — 평균 음량(dBFS). 조용한 실내 현장음(−45dB 안팎)은 통과, 바닥 잡음(−60dB 이하)은 탈락.</summary>
    public const double MinMeanDb = -50;
    /// <summary>가청 판정 하한 — 최대 음량(dBFS).</summary>
    public const double MinPeakDb = -35;

    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    /// <summary>
    /// <c>volumedetect</c> 측정 인자 — 첫 오디오 스트림만(<c>-map 0:a:0</c>) · 앞 <paramref name="maxSec"/> 초 · 출력 없음(<c>-f null</c>).
    /// 결과는 stderr(info 수준)에 <c>mean_volume</c> · <c>max_volume</c> 로 찍힌다. 오디오 스트림이 없으면 ffmpeg 가 0 이 아닌 코드로 끝난다.
    /// </summary>
    public static string[] BuildVolumeDetectArgs(string videoPath, double maxSec)
    {
        ArgumentNullException.ThrowIfNull(videoPath);
        var t = maxSec > 0 && double.IsFinite(maxSec) ? maxSec : PhotoStoryComposer.MaxCutSec;
        return ["-hide_banner", "-nostats", "-i", videoPath, "-map", "0:a:0", "-t", t.ToString("0.###", Inv), "-vn", "-af", "volumedetect", "-f", "null", "-"];
    }

    /// <summary><c>volumedetect</c> stderr → 음량. <c>mean_volume</c> · <c>max_volume</c> 둘 다 있어야 한다(없으면 null = 판정 불가).</summary>
    public static ClipAudioLevel? ParseVolumeDetect(string? stderr)
    {
        if (string.IsNullOrEmpty(stderr)) return null;
        var mean = ReadDb(stderr, "mean_volume:");
        var max = ReadDb(stderr, "max_volume:");
        if (mean is null || max is null) return null;
        return new ClipAudioLevel(true, mean.Value, max.Value);
    }

    private static double? ReadDb(string text, string key)
    {
        var at = text.LastIndexOf(key, StringComparison.Ordinal);
        if (at < 0) return null;
        var s = at + key.Length;
        while (s < text.Length && text[s] == ' ') s++;
        var e = s;
        while (e < text.Length && !char.IsWhiteSpace(text[e])) e++;
        var token = text.AsSpan(s, e - s);
        if (token.Equals("-inf", StringComparison.OrdinalIgnoreCase)) return double.NegativeInfinity;
        return double.TryParse(token, NumberStyles.Float, Inv, out var v) && !double.IsNaN(v) ? v : null;
    }

    /// <summary>오디오 스트림이 없을 때 ffmpeg 가 남기는 오류 문구인가(<c>-map 0:a:0</c> 불일치).</summary>
    public static bool IsNoAudioStreamError(string? stderr)
        => !string.IsNullOrEmpty(stderr)
        && (stderr.Contains("matches no streams", StringComparison.OrdinalIgnoreCase) || stderr.Contains("does not contain any stream", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// 영상 파일의 오디오 음량 실측. 스트림 없음 = <see cref="ClipAudioLevel.None"/> · 실행 실패/판정 불가 = null(호출자는 무음 취급 — 원본 오디오 미사용).
    /// 취소만 전파.
    /// </summary>
    public static async Task<ClipAudioLevel?> AnalyzeFileAsync(string ffmpeg, string videoPath, double maxSec, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(ffmpeg);
        if (string.IsNullOrWhiteSpace(videoPath) || !File.Exists(videoPath)) return null;
        try
        {
            var r = await ProcessRunner.RunAsync(ffmpeg, BuildVolumeDetectArgs(Path.GetFullPath(videoPath), maxSec), ProcessCategory.LightweightProbe, ct: ct).ConfigureAwait(false);
            if (!r.Started) return null;
            if (r.ExitCode != 0) return IsNoAudioStreamError(r.StdErr) ? ClipAudioLevel.None : null;
            return ParseVolumeDetect(r.StdErr);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            Program.Log("ClipAudioAnalyzer.Analyze", ex);
            return null;
        }
    }
}
