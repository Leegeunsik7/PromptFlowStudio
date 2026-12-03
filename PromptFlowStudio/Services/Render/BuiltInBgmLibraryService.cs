using System.Globalization;
using PromptFlowStudio.Services.Engines;

namespace PromptFlowStudio.Services.Render;

/// <summary>🎵 내장 무료 BGM 프리셋 1종 — 100% 로컬 FFmpeg lavfi 합성(외부 음원·라이선스 의존 0).</summary>
public sealed record BgmPreset(string Id, string Label, string FileName, string Expr, string Filter);

/// <summary>
/// [PromptFlowStudio] 🎼 내장 로열티 프리 BGM 라이브러리 —
///   ▸ 4종 프리셋을 번들 FFmpeg(<c>aevalsrc</c> 화음 합성 + lowpass + 에코 + 페이드 인/아웃)로 18초 WAV 생성.
///   ▸ 저장 위치 <c>%LocalAppData%\PromptFlowStudio\bgm_presets\</c> — 실존(크기&gt;0) 시 재합성 생략(캐시).
///   ▸ 임시 파일 → 실물 검증 후 원자적 이동 · 실패/ffmpeg 부재 시 null(로컬 파일 직접 선택 폴백).
///   ▸ 미리듣기: 생성 WAV → <c>data:audio/wav;base64</c>(24 kHz 모노 ≈ 0.9 MB · 4 MB 상한).
/// </summary>
public sealed class BuiltInBgmLibraryService
{
    public const string NoneId = "none", LocalFileId = "local";
    public const int SampleRate = 24000;
    public const double DurationSec = 18;
    public const long MaxPreviewBytes = 4L * 1024 * 1024;

    // 공통 후처리: 고역 컷(부드럽게) · 홀 잔향 · 2초 페이드 인/아웃 · 헤드룸.
    private const string Post = "lowpass=f=3200,aecho=0.8:0.55:90|180:0.3|0.18,afade=t=in:st=0:d=2,afade=t=out:st=16:d=2,volume=2.0";   // 실측 피크 −13.5 dB → +6 dB(클리핑 없음)

    /// <summary>4종 내장 프리셋(표시 순).</summary>
    public static readonly BgmPreset[] Presets =
    {
        new("bluehour", "🌌 블루아워 시네마틱 앰비언트 (기업 홍보·야경 추천)", "bgm_bluehour_ambient.wav",
            // Am9 패드 · 0.1 Hz 숨쉬기 LFO
            "(0.13*sin(2*PI*110*t)+0.11*sin(2*PI*164.81*t)+0.1*sin(2*PI*220*t)+0.09*sin(2*PI*261.63*t)+0.08*sin(2*PI*329.63*t)+0.06*sin(2*PI*493.88*t))*(0.75+0.25*sin(2*PI*0.1*t))",
            "lowpass=f=1800," + Post),
        new("techpulse", "⚡ 퓨처 테크 & R&D 펄스 (첨단 기술·제품 소개)", "bgm_future_tech_pulse.wav",
            // Dm 화음 + 120 BPM 서브 베이스 펄스
            "0.18*sin(2*PI*73.42*t)*(0.5+0.5*sin(2*PI*2*t))+(0.1*sin(2*PI*146.83*t)+0.09*sin(2*PI*220*t)+0.08*sin(2*PI*293.66*t)+0.07*sin(2*PI*349.23*t))*(0.7+0.3*sin(2*PI*4*t))",
            Post),
        new("calmpiano", "🎹 차분한 감성 피아노 패드 (브랜드 스토리·로그인 배경)", "bgm_calm_piano_pad.wav",
            // Cmaj7 패드 + 2초마다 감쇠하는 피아노풍 타건(C5)
            "0.1*sin(2*PI*130.81*t)+0.08*sin(2*PI*196*t)+0.07*sin(2*PI*246.94*t)+0.06*sin(2*PI*329.63*t)+0.22*sin(2*PI*523.25*t)*exp(-2.5*mod(t,2))",
            Post),
        new("brightopening", "✨ 밝고 경쾌한 오프닝 코드 (숏폼·하이라이트)", "bgm_bright_opening_chord.wav",
            // G 메이저 + 4 Hz 바운스 · 고역 반짝임
            "(0.1*sin(2*PI*196*t)+0.09*sin(2*PI*246.94*t)+0.09*sin(2*PI*293.66*t)+0.08*sin(2*PI*392*t))*(0.65+0.35*sin(2*PI*4*t))+0.05*sin(2*PI*783.99*t)*(0.5+0.5*sin(2*PI*8*t))",
            Post),
    };

    private readonly string _dir;
    private readonly Func<string?> _resolveFfmpeg;
    private readonly FfmpegRunner _run;

    public BuiltInBgmLibraryService() : this(null, null, null) { }

    /// <param name="dir">프리셋 폴더(null = %LocalAppData%\PromptFlowStudio\bgm_presets).</param>
    /// <param name="resolveFfmpeg">ffmpeg 경로(null 반환 = 부재). null 이면 <see cref="FfmpegLocator"/>.</param>
    /// <param name="runner">ffmpeg 실행기(테스트 주입).</param>
    public BuiltInBgmLibraryService(string? dir, Func<string?>? resolveFfmpeg, FfmpegRunner? runner)
    {
        _dir = dir ?? DefaultDir();
        _resolveFfmpeg = resolveFfmpeg ?? (() => FfmpegLocator.Locate().Path);
        _run = runner ?? SystemProcessRunner.Shared.AsFfmpegRunner();
    }

    public string Directory => _dir;

    public static string DefaultDir() =>
        Path.Combine(PromptFlowStudio.Services.Platform.AppDataPaths.LocalAppData, "PromptFlowStudio", "bgm_presets");

    public static BgmPreset? Find(string? id)
    {
        if (string.IsNullOrEmpty(id)) return null;
        for (var i = 0; i < Presets.Length; i++)
            if (string.Equals(Presets[i].Id, id, StringComparison.Ordinal)) return Presets[i];
        return null;
    }

    public string PathOf(BgmPreset preset) => Path.Combine(_dir, preset.FileName);

    /// <summary>이미 합성된(크기&gt;0) 프리셋 경로 — 없으면 null.</summary>
    public string? CachedPath(string? id)
    {
        if (Find(id) is not { } p) return null;
        var path = PathOf(p);
        try { return File.Exists(path) && new FileInfo(path).Length > 0 ? path : null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>ffmpeg lavfi 합성 인자(24 kHz 모노 PCM WAV · 18초).</summary>
    public static string[] BuildSynthArgs(BgmPreset preset, string outputPath)
    {
        var dur = DurationSec.ToString("0.###", CultureInfo.InvariantCulture);
        var sr = SampleRate.ToString(CultureInfo.InvariantCulture);
        return
        [
            "-y", "-hide_banner", "-loglevel", "error",
            "-f", "lavfi", "-i", "aevalsrc=exprs='" + preset.Expr + "':s=" + sr + ":d=" + dur,
            "-af", preset.Filter,
            "-t", dur, "-ar", sr, "-ac", "1", "-c:a", "pcm_s16le", outputPath,
        ];
    }

    /// <summary>프리셋 WAV 확보 — 캐시 적중 시 즉시, 아니면 합성(임시 → 검증 → 이동). 실패 null.</summary>
    public async Task<string?> EnsurePresetAsync(string? id, CancellationToken ct = default)
    {
        if (Find(id) is not { } preset) return null;
        if (CachedPath(id) is { } hit) return hit;
        string? ffmpeg;
        try { ffmpeg = _resolveFfmpeg(); } catch (Exception ex) { Program.Log("BuiltInBgm.Resolve", ex); ffmpeg = null; }
        if (string.IsNullOrEmpty(ffmpeg)) return null;
        var final = PathOf(preset);
        var tmp = Path.Combine(_dir, "." + Path.GetFileNameWithoutExtension(preset.FileName) + "_" + Guid.NewGuid().ToString("N") + ".wav");
        try
        {
            System.IO.Directory.CreateDirectory(_dir);
            var ok = await _run(ffmpeg, BuildSynthArgs(preset, tmp), ct).ConfigureAwait(false);
            if (!ok || !File.Exists(tmp) || new FileInfo(tmp).Length == 0) return null;
            File.Move(tmp, final, overwrite: true);
            return final;
        }
        catch (OperationCanceledException) { return null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Program.Log("BuiltInBgm.Synth", ex);
            return CachedPath(id);   // 동시 합성 경합 — 다른 쪽 산출물 사용
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>미리듣기용 data URI(<c>data:audio/…;base64,…</c>) — 부재·과대(&gt;4 MB)·미지원 형식이면 null.</summary>
    public static string? ToAudioDataUri(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        var mime = Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".wav" => "audio/wav",
            ".mp3" => "audio/mpeg",
            ".m4a" => "audio/mp4",
            _ => null,
        };
        if (mime is null) return null;
        try
        {
            var fi = new FileInfo(path);
            if (!fi.Exists || fi.Length == 0 || fi.Length > MaxPreviewBytes) return null;
            return "data:" + mime + ";base64," + Convert.ToBase64String(File.ReadAllBytes(path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
    }
}
