using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using PromptFlowStudio.Services.Engines;

namespace PromptFlowStudio.Services.Render;

/// <summary>
/// 🎵 프리셋 1성부 — <c>Amp·sin(2π·f·t)·트레몰로·감쇠</c>. 우채널은 <c>f + Detune</c>(스테레오 쉬머).
///   ▸ 트레몰로: <c>(1 − D/2) + D/2·sin(2π·TremHz·t)</c> · 감쇠: <c>exp(−DecayRate·mod(t, DecayPeriod))</c>(피아노풍 타건).
/// </summary>
public sealed record BgmVoice(double Freq, double Amp, double TremHz = 0, double TremDepth = 0, double DecayPeriod = 0, double DecayRate = 0, double Detune = 0);

/// <summary>🎵 내장 무료 BGM 프리셋 1종 — 100% 로컬 합성(외부 음원·라이선스 의존 0). FFmpeg 식과 C# 폴백이 같은 성부 정의를 공유.</summary>
public sealed record BgmPreset(string Id, string Label, string FileName, BgmVoice[] Voices, int LowpassHz)
{
    /// <summary>"적용됨" 상태 라벨용 — 이모지·괄호 설명 제거(예: "블루아워 시네마틱 앰비언트").</summary>
    public string ShortName
    {
        get
        {
            var s = Label;
            var sp = s.IndexOf(' ');
            if (sp > 0 && sp <= 3) s = s[(sp + 1)..];
            var paren = s.IndexOf(" (", StringComparison.Ordinal);
            return paren > 0 ? s[..paren] : s;
        }
    }
}

/// <summary>
/// [PromptFlowStudio] 🎼 내장 로열티 프리 BGM 라이브러리 —
///   ▸ 4종 프리셋을 번들 FFmpeg(<c>lavfi aevalsrc</c> 화음 + lowpass + 1.5초 페이드 인/아웃)로 20초 44.1 kHz 스테레오 16-bit WAV 합성.
///   ▸ ffmpeg 부재·실패·산출물 불량 시 순수 C# PCM 합성 폴백(결정적 · 실패 없음).
///   ▸ 저장 위치 <c>%LocalAppData%\PromptFlowStudio\bgm_presets\&lt;id&gt;.wav</c> — 유효 WAV 실존 시 재합성 생략(캐시).
///   ▸ 미리듣기: <c>data:audio/wav;base64</c>(≈3.5 MB WAV · 8 MB 상한) — WebView2 로컬 파일 URI 차단 우회.
/// </summary>
public sealed class BuiltInBgmLibraryService
{
    public const string NoneId = "none", LocalFileId = "local";
    public const int SampleRate = 44100, Channels = 2, BitsPerSample = 16;
    public const double DurationSec = 20, FadeSec = 1.5;
    public const long MaxPreviewBytes = 8L * 1024 * 1024;
    public const int WavHeaderBytes = 44;

    /// <summary>프리셋 WAV 1개의 정확한 바이트 수(헤더 포함).</summary>
    public static long ExpectedWavBytes => WavHeaderBytes + (long)FrameCount * Channels * (BitsPerSample / 8);

    private static int FrameCount => (int)(SampleRate * DurationSec);

    /// <summary>4종 내장 프리셋(표시 순).</summary>
    public static readonly BgmPreset[] Presets =
    {
        new("blue_hour_ambient", "🌌 블루아워 시네마틱 앰비언트 (기업 홍보·야경 추천)", "blue_hour_ambient.wav",
            // Am9 따뜻한 패드 · 0.1 Hz 숨쉬기 · 0.3~0.6 Hz 디튠 쉬머
            new BgmVoice[]
            {
                new(110, 0.12, 0.1, 0.4, Detune: 0.3), new(164.81, 0.1, 0.1, 0.4, Detune: 0.4), new(220, 0.09, 0.13, 0.4, Detune: 0.5),
                new(261.63, 0.08, 0.13, 0.4, Detune: 0.6), new(329.63, 0.07, 0.17, 0.5, Detune: 0.5), new(493.88, 0.05, 0.2, 0.6, Detune: 0.7),
            }, 1800),
        new("future_tech_pulse", "⚡ 퓨처 테크 & R&D 펄스 (첨단 기술·제품 소개)", "future_tech_pulse.wav",
            // Dm 화음 4 Hz 펄스 + 73 Hz 서브 베이스 2 Hz(120 BPM)
            new BgmVoice[]
            {
                new(73.42, 0.16, 2, 1.0), new(146.83, 0.09, 4, 0.6, Detune: 0.4), new(220, 0.08, 4, 0.6, Detune: 0.5),
                new(293.66, 0.07, 4, 0.6, Detune: 0.6), new(349.23, 0.06, 4, 0.6, Detune: 0.7),
            }, 3200),
        new("calm_piano_pad", "🎹 차분한 감성 피아노 패드 (브랜드 스토리·로그인 배경)", "calm_piano_pad.wav",
            // Cmaj7 패드 + 2초마다 감쇠하는 피아노풍 타건(C5 · G4)
            new BgmVoice[]
            {
                new(130.81, 0.09, 0.08, 0.3, Detune: 0.3), new(196, 0.07, 0.08, 0.3, Detune: 0.4), new(246.94, 0.06, 0.1, 0.3, Detune: 0.5),
                new(329.63, 0.05, 0.1, 0.3, Detune: 0.5), new(523.25, 0.16, DecayPeriod: 2, DecayRate: 2.5, Detune: 0.8),
                new(392, 0.08, DecayPeriod: 4, DecayRate: 1.8, Detune: 0.6),
            }, 2600),
        new("bright_brand_opener", "✨ 밝고 경쾌한 오프닝 코드 (숏폼·하이라이트)", "bright_brand_opener.wav",
            // G 메이저 4 Hz 바운스 + 고역 차임(1초 감쇠)
            new BgmVoice[]
            {
                new(196, 0.09, 4, 0.7, Detune: 0.4), new(246.94, 0.08, 4, 0.7, Detune: 0.5), new(293.66, 0.08, 4, 0.7, Detune: 0.6),
                new(392, 0.07, 4, 0.7, Detune: 0.7), new(783.99, 0.07, DecayPeriod: 1, DecayRate: 3.5, Detune: 1.0),
            }, 4200),
    };

    private readonly string _dir;
    private readonly Func<string?> _resolveFfmpeg;
    private readonly FfmpegRunner _run;

    public BuiltInBgmLibraryService() : this(null, null, null) { }

    /// <param name="dir">프리셋 폴더(null = %LocalAppData%\PromptFlowStudio\bgm_presets).</param>
    /// <param name="resolveFfmpeg">ffmpeg 경로(null 반환 = 부재 → C# 폴백). null 이면 <see cref="FfmpegLocator"/>.</param>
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

    /// <summary>경로가 이 라이브러리의 프리셋 파일이면 그 프리셋 — 아니면 null.</summary>
    public BgmPreset? FindByPath(string? path)
    {
        if (string.IsNullOrEmpty(path)) return null;
        for (var i = 0; i < Presets.Length; i++)
            if (string.Equals(path, PathOf(Presets[i]), StringComparison.OrdinalIgnoreCase)) return Presets[i];
        return null;
    }

    public string PathOf(BgmPreset preset) => Path.Combine(_dir, preset.FileName);

    /// <summary>이미 합성된 유효 WAV(44.1 kHz 스테레오 16-bit) 프리셋 경로 — 없으면 null.</summary>
    public string? CachedPath(string? id)
    {
        if (Find(id) is not { } p) return null;
        var path = PathOf(p);
        return IsValidPresetWav(path) ? path : null;
    }

    /// <summary>RIFF/WAVE · PCM · 44.1 kHz · 2ch · 16-bit · 데이터 &gt; 0 검사.</summary>
    public static bool IsValidPresetWav(string? path) =>
        TryReadWavFormat(path, out var ch, out var sr, out var bits, out var dataBytes)
        && ch == Channels && sr == SampleRate && bits == BitsPerSample && dataBytes > 0;

    /// <summary>WAV 헤더 판독(fmt/data 청크 탐색) — 실패 시 false.</summary>
    public static bool TryReadWavFormat(string? path, out int channels, out int sampleRate, out int bitsPerSample, out long dataBytes)
    {
        channels = sampleRate = bitsPerSample = 0; dataBytes = 0;
        if (string.IsNullOrWhiteSpace(path)) return false;
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            Span<byte> hdr = stackalloc byte[12];
            if (fs.Read(hdr) != 12 || !hdr[..4].SequenceEqual("RIFF"u8) || !hdr[8..12].SequenceEqual("WAVE"u8)) return false;
            Span<byte> ck = stackalloc byte[8];
            Span<byte> fmt = stackalloc byte[16];
            var haveFmt = false;
            while (fs.Read(ck) == 8)
            {
                var size = BinaryPrimitives.ReadUInt32LittleEndian(ck[4..]);
                if (ck[..4].SequenceEqual("fmt "u8) && size >= 16)
                {
                    if (fs.Read(fmt) != 16) return false;
                    if (BinaryPrimitives.ReadUInt16LittleEndian(fmt) != 1) return false;   // PCM
                    channels = BinaryPrimitives.ReadUInt16LittleEndian(fmt[2..]);
                    sampleRate = (int)BinaryPrimitives.ReadUInt32LittleEndian(fmt[4..]);
                    bitsPerSample = BinaryPrimitives.ReadUInt16LittleEndian(fmt[14..]);
                    haveFmt = true;
                    fs.Seek(size - 16 + (size & 1), SeekOrigin.Current);
                }
                else if (ck[..4].SequenceEqual("data"u8))
                {
                    dataBytes = Math.Min(size, fs.Length - fs.Position);
                    return haveFmt;
                }
                else fs.Seek(size + (size & 1), SeekOrigin.Current);
            }
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return false; }
    }

    /// <summary>FFmpeg aevalsrc 채널 식 — <paramref name="right"/>면 디튠 적용.</summary>
    public static string BuildChannelExpr(BgmPreset preset, bool right)
    {
        var inv = CultureInfo.InvariantCulture;
        var sb = new StringBuilder(256);
        for (var i = 0; i < preset.Voices.Length; i++)
        {
            var v = preset.Voices[i];
            if (i > 0) sb.Append('+');
            sb.Append(v.Amp.ToString("0.####", inv)).Append("*sin(2*PI*")
              .Append((right ? v.Freq + v.Detune : v.Freq).ToString("0.####", inv)).Append("*t)");
            if (v.TremHz > 0 && v.TremDepth > 0)
                sb.Append("*(").Append((1 - v.TremDepth / 2).ToString("0.####", inv)).Append('+')
                  .Append((v.TremDepth / 2).ToString("0.####", inv)).Append("*sin(2*PI*")
                  .Append(v.TremHz.ToString("0.####", inv)).Append("*t))");
            if (v.DecayPeriod > 0 && v.DecayRate > 0)
                sb.Append("*exp(-").Append(v.DecayRate.ToString("0.####", inv)).Append("*mod(t,")
                  .Append(v.DecayPeriod.ToString("0.####", inv)).Append("))");
        }
        return sb.ToString();
    }

    /// <summary>FFmpeg 후처리 필터 — lowpass + 1.5초 페이드 인/아웃.</summary>
    public static string BuildFilter(BgmPreset preset)
    {
        var inv = CultureInfo.InvariantCulture;
        var fade = FadeSec.ToString("0.###", inv);
        return "lowpass=f=" + preset.LowpassHz.ToString(inv)
            + ",afade=t=in:st=0:d=" + fade
            + ",afade=t=out:st=" + (DurationSec - FadeSec).ToString("0.###", inv) + ":d=" + fade;
    }

    /// <summary>ffmpeg lavfi 합성 인자(44.1 kHz 스테레오 16-bit PCM WAV · 20초).</summary>
    public static string[] BuildSynthArgs(BgmPreset preset, string outputPath)
    {
        var dur = DurationSec.ToString("0.###", CultureInfo.InvariantCulture);
        var sr = SampleRate.ToString(CultureInfo.InvariantCulture);
        return
        [
            "-y", "-hide_banner", "-loglevel", "error",
            "-f", "lavfi", "-i", "aevalsrc=exprs='" + BuildChannelExpr(preset, false) + "|" + BuildChannelExpr(preset, true) + "':s=" + sr + ":d=" + dur,
            "-af", BuildFilter(preset),
            "-t", dur, "-ar", sr, "-ac", "2", "-c:a", "pcm_s16le", outputPath,
        ];
    }

    /// <summary>순수 C# PCM 합성 — FFmpeg 경로와 같은 성부·1극 lowpass·선형 페이드. 결정적(같은 프리셋 = 같은 바이트).</summary>
    public static byte[] SynthesizeWav(BgmPreset preset)
    {
        var frames = FrameCount;
        var buf = new byte[ExpectedWavBytes];
        WriteWavHeader(buf, frames);
        var dt = 1.0 / SampleRate;
        var alpha = 1 - Math.Exp(-2 * Math.PI * preset.LowpassHz * dt);   // 1극 IIR lowpass 계수
        var fadeFrames = FadeSec * SampleRate;
        double lpL = 0, lpR = 0;
        var voices = preset.Voices;
        var o = WavHeaderBytes;
        for (var n = 0; n < frames; n++)
        {
            var t = n * dt;
            double l = 0, r = 0;
            for (var i = 0; i < voices.Length; i++)
            {
                var v = voices[i];
                var env = v.Amp;
                if (v.TremHz > 0 && v.TremDepth > 0) env *= 1 - v.TremDepth / 2 + v.TremDepth / 2 * Math.Sin(2 * Math.PI * v.TremHz * t);
                if (v.DecayPeriod > 0 && v.DecayRate > 0) env *= Math.Exp(-v.DecayRate * (t % v.DecayPeriod));
                l += env * Math.Sin(2 * Math.PI * v.Freq * t);
                r += env * Math.Sin(2 * Math.PI * (v.Freq + v.Detune) * t);
            }
            lpL += alpha * (l - lpL);
            lpR += alpha * (r - lpR);
            var g = Math.Min(1.0, Math.Min(n / fadeFrames, (frames - 1 - n) / fadeFrames));
            BinaryPrimitives.WriteInt16LittleEndian(buf.AsSpan(o), ToPcm16(lpL * g));
            BinaryPrimitives.WriteInt16LittleEndian(buf.AsSpan(o + 2), ToPcm16(lpR * g));
            o += 4;
        }
        return buf;
    }

    private static short ToPcm16(double x) => (short)Math.Round(Math.Clamp(x, -1.0, 1.0) * short.MaxValue);

    private static void WriteWavHeader(Span<byte> b, int frames)
    {
        var blockAlign = Channels * (BitsPerSample / 8);
        var dataBytes = (uint)(frames * blockAlign);
        "RIFF"u8.CopyTo(b);
        BinaryPrimitives.WriteUInt32LittleEndian(b[4..], 36 + dataBytes);
        "WAVE"u8.CopyTo(b[8..]);
        "fmt "u8.CopyTo(b[12..]);
        BinaryPrimitives.WriteUInt32LittleEndian(b[16..], 16);
        BinaryPrimitives.WriteUInt16LittleEndian(b[20..], 1);
        BinaryPrimitives.WriteUInt16LittleEndian(b[22..], Channels);
        BinaryPrimitives.WriteUInt32LittleEndian(b[24..], SampleRate);
        BinaryPrimitives.WriteUInt32LittleEndian(b[28..], (uint)(SampleRate * blockAlign));
        BinaryPrimitives.WriteUInt16LittleEndian(b[32..], (ushort)blockAlign);
        BinaryPrimitives.WriteUInt16LittleEndian(b[34..], BitsPerSample);
        "data"u8.CopyTo(b[36..]);
        BinaryPrimitives.WriteUInt32LittleEndian(b[40..], dataBytes);
    }

    /// <summary>프리셋 WAV 확보 — 캐시 적중 시 즉시, 아니면 FFmpeg 합성 → 불가/불량 시 C# 폴백(임시 → 검증 → 원자적 이동). 미지 ID·취소·I/O 실패만 null.</summary>
    public async Task<string?> EnsurePresetAsync(string? id, CancellationToken ct = default)
    {
        if (Find(id) is not { } preset) return null;
        if (CachedPath(id) is { } hit) return hit;
        var final = PathOf(preset);
        var tmp = Path.Combine(_dir, "." + preset.Id + "_" + Guid.NewGuid().ToString("N") + ".wav");
        try
        {
            System.IO.Directory.CreateDirectory(_dir);
            string? ffmpeg;
            try { ffmpeg = _resolveFfmpeg(); } catch (Exception ex) { Program.Log("BuiltInBgm.Resolve", ex); ffmpeg = null; }
            var ok = false;
            if (!string.IsNullOrEmpty(ffmpeg))
            {
                try { ok = await _run(ffmpeg, BuildSynthArgs(preset, tmp), ct).ConfigureAwait(false) && IsValidPresetWav(tmp); }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { Program.Log("BuiltInBgm.Ffmpeg", ex); ok = false; }
            }
            if (!ok)
            {
                ct.ThrowIfCancellationRequested();
                await File.WriteAllBytesAsync(tmp, SynthesizeWav(preset), ct).ConfigureAwait(false);   // 결정적 C# 폴백
            }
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

    /// <summary>미리듣기용 data URI(<c>data:audio/…;base64,…</c>) — 부재·과대(&gt;8 MB)·미지원 형식이면 null.</summary>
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
