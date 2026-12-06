using System.Globalization;
using System.Runtime.InteropServices;
using PromptFlowStudio.Services.Engines;

namespace PromptFlowStudio.Services.Render;

/// <summary>
/// 🥁 비트 분석 결과 — <see cref="Beats"/> = 강박(비트) 시각(초 · 오름차순) · <see cref="Onsets"/> = 에너지 급변 피크 전체 ·
/// <see cref="Bpm"/> = 추정 템포(주기성이 약하면 0) · <see cref="DurationSec"/> = 분석한 음원 길이(루프 주기).
/// </summary>
public sealed record BeatAnalysis(double[] Beats, double[] Onsets, double Bpm, double DurationSec)
{
    public static readonly BeatAnalysis Empty = new([], [], 0, 0);

    /// <summary>박자 스냅에 쓸 만큼 비트가 잡혔는가(<see cref="AudioBeatDetector.MinUsableBeats"/>개 이상).</summary>
    public bool HasBeats => Beats.Length >= AudioBeatDetector.MinUsableBeats;
}

/// <summary>
/// [PromptFlowStudio] 🥁 Pure BCL 오디오 비트 감지기 — FFmpeg 로 뽑은 모노 16kHz PCM(s16le)에서 단시간 스펙트럼 에너지 급변(Spectral Flux) 피크를 찾는다.
///   ① 512표본 Hann 창 · 10ms 홉 → 자체 radix-2 FFT → 로그 압축 크기 스펙트럼의 양(+)의 차분 합 = 플럭스
///   ② 플럭스 − 이동 평균(±0.5초) 반파 정류 → 국소 최대 + 적응 임계 = 온셋 피크
///   ③ 온셋 포락선 자기상관(60~200 BPM · 120 BPM 로그 정규 가중) → 비트 주기 → 주기 ±12% 창에서 실제 피크를 따라가는 비트 추적(누적 드리프트 없음)
/// 주기성이 약한 음원은 강한 온셋만 비트로 돌려준다. 무음·너무 짧은 음원은 <see cref="BeatAnalysis.Empty"/>.
/// 외부 라이브러리 0 — 분석은 일회성 백그라운드 작업(핫패스 아님).
/// </summary>
public static class AudioBeatDetector
{
    public const int SampleRate = 16000, FrameSize = 512, HopSize = 160;
    /// <summary>분석 상한(초) — 20장 × 4.5초 = 90초 + 여유. 더 긴 음원은 앞부분만.</summary>
    public const double MaxAnalyzeSec = 120;
    /// <summary>전체 RMS 가 이 값(풀스케일 대비 · ≈ −54 dBFS) 미만이면 무음으로 본다.</summary>
    public const double SilenceRms = 0.002;
    /// <summary>플럭스 포락선 최대값 하한(로그 스펙트럼 차분 합) — 이보다 작으면 에너지 급변이 없는 음원(박자 없음).</summary>
    public const double MinFluxPeak = 1.0;
    public const double MinBpm = 60, MaxBpm = 200, PriorBpm = 120;
    /// <summary>온셋 최소 간격(초) · 비트 추적 창(주기 대비 ±).</summary>
    public const double MinOnsetGapSec = 0.12, TrackWindowFrac = 0.12;
    /// <summary>자기상관 주기성 신뢰도 하한(지연 0 대비).</summary>
    public const double MinPeriodicity = 0.08;
    public const int MinUsableBeats = 4;
    /// <summary>PCM 임시 파일 접미사.</summary>
    public const string PcmSuffix = ".beat.pcm";

    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    /// <summary>FFmpeg PCM 추출 인자 — 모노 · 16kHz · s16le · 앞 <see cref="MaxAnalyzeSec"/>초.</summary>
    public static string[] BuildPcmExtractArgs(string audioPath, string pcmPath) =>
    [
        "-y", "-hide_banner", "-loglevel", "error", "-i", audioPath, "-vn", "-t", MaxAnalyzeSec.ToString("0", Inv),
        "-ac", "1", "-ar", SampleRate.ToString(Inv), "-f", "s16le", "-c:a", "pcm_s16le", pcmPath,
    ];

    /// <summary>
    /// 음원 파일 → 비트 분석. FFmpeg 로 PCM 을 임시 파일(<paramref name="tempDir"/>)에 뽑아 <see cref="Detect"/> 에 넘긴다.
    /// 추출 실패·빈 파일은 null(호출자는 고정 리듬 폴백). 임시 파일은 항상 삭제.
    /// </summary>
    public static async Task<BeatAnalysis?> AnalyzeFileAsync(string ffmpeg, string audioPath, string? tempDir = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(ffmpeg);
        if (string.IsNullOrWhiteSpace(audioPath) || !File.Exists(audioPath)) return null;
        var pcm = Path.Combine(string.IsNullOrEmpty(tempDir) ? Path.GetTempPath() : tempDir, "pfs_" + Guid.NewGuid().ToString("N") + PcmSuffix);
        try
        {
            var r = await ProcessRunner.RunAsync(ffmpeg, BuildPcmExtractArgs(Path.GetFullPath(audioPath), pcm), ct: ct).ConfigureAwait(false);
            if (!r.Ok || !File.Exists(pcm)) return null;
            var bytes = await File.ReadAllBytesAsync(pcm, ct).ConfigureAwait(false);
            return bytes.Length < 2 ? null : Detect(MemoryMarshal.Cast<byte, short>(bytes.AsSpan(0, bytes.Length & ~1)), SampleRate);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            Program.Log("AudioBeatDetector.Analyze", ex);
            return null;
        }
        finally
        {
            try { if (File.Exists(pcm)) File.Delete(pcm); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>모노 PCM(s16) → 비트 분석. <paramref name="sampleRate"/> 는 8k~48k.</summary>
    public static BeatAnalysis Detect(ReadOnlySpan<short> pcm, int sampleRate = SampleRate)
    {
        if (sampleRate < 8000 || sampleRate > 48000 || pcm.Length < FrameSize * 8) return BeatAnalysis.Empty;
        var maxSamples = (int)(MaxAnalyzeSec * sampleRate);
        if (pcm.Length > maxSamples) pcm = pcm[..maxSamples];
        var duration = pcm.Length / (double)sampleRate;

        double sq = 0;
        for (var i = 0; i < pcm.Length; i++) { var s = pcm[i] / 32768.0; sq += s * s; }
        if (Math.Sqrt(sq / pcm.Length) < SilenceRms) return BeatAnalysis.Empty with { DurationSec = duration };

        var hop = Math.Max(1, (int)Math.Round(HopSize * (sampleRate / (double)SampleRate)));
        var fps = sampleRate / (double)hop;                       // 포락선 프레임률(≈ 100/s)
        var flux = SpectralFlux(pcm, hop);
        var env = Envelope(flux, (int)Math.Round(fps * 0.5));
        var n = env.Length;
        double envMax = 0;
        for (var i = 0; i < n; i++) if (env[i] > envMax) envMax = env[i];
        // 변화 없는 지속음·잡음 바닥의 미세 요동(양자화 잡음 ≈ 0.03)을 박자로 오인하지 않게 절대 하한을 둔다
        if (envMax < MinFluxPeak) return BeatAnalysis.Empty with { DurationSec = duration };

        // 프레임 n 의 플럭스는 창 중앙 부근의 급변을 반영 → 시각 = (n·hop + 창/2) / fs
        double TimeOf(double frame) => (frame * hop + FrameSize / 2.0) / sampleRate;

        var onsetFrames = PickOnsets(env, envMax, fps);
        var onsets = new double[onsetFrames.Count];
        for (var i = 0; i < onsets.Length; i++) onsets[i] = TimeOf(onsetFrames[i]);

        var period = EstimatePeriod(env, fps, out var confidence);
        double[] beats;
        double bpm = 0;
        if (period > 0 && confidence >= MinPeriodicity)
        {
            var tracked = TrackBeats(env, period, envMax);
            beats = new double[tracked.Count];
            for (var i = 0; i < beats.Length; i++) beats[i] = TimeOf(tracked[i]);
            bpm = 60.0 * fps / period;
        }
        else beats = StrongOnsets(env, onsetFrames, onsets);
        return new BeatAnalysis(beats, onsets, bpm, duration);
    }

    /// <summary>
    /// 비트 열을 타임라인 길이 <paramref name="untilSec"/> 까지 확장 — BGM 은 합본에서 끝없이 반복(<c>-stream_loop -1</c>)되므로
    /// 음원 길이(<see cref="BeatAnalysis.DurationSec"/>)를 주기로 비트를 되풀이한다.
    /// </summary>
    public static double[] ExtendLooped(BeatAnalysis analysis, double untilSec)
    {
        ArgumentNullException.ThrowIfNull(analysis);
        var src = analysis.Beats;
        if (src.Length == 0 || !(analysis.DurationSec > 0) || !(untilSec > analysis.DurationSec)) return src;
        var list = new List<double>(src.Length * (int)Math.Ceiling(untilSec / analysis.DurationSec));
        for (var loop = 0; loop * analysis.DurationSec < untilSec && list.Count < 100_000; loop++)
        {
            var baseSec = loop * analysis.DurationSec;
            for (var i = 0; i < src.Length; i++)
            {
                var t = baseSec + src[i];
                if (t > untilSec) break;
                if (list.Count == 0 || t - list[^1] >= MinOnsetGapSec) list.Add(t);
            }
        }
        return list.ToArray();
    }

    // ① 스펙트럴 플럭스 — 로그 압축 크기 스펙트럼의 양의 차분 합
    private static double[] SpectralFlux(ReadOnlySpan<short> pcm, int hop)
    {
        var frames = (pcm.Length - FrameSize) / hop + 1;
        var flux = new double[frames];
        var window = new double[FrameSize];
        for (var i = 0; i < FrameSize; i++) window[i] = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (FrameSize - 1));
        var re = new double[FrameSize];
        var im = new double[FrameSize];
        const int bins = FrameSize / 2;
        var prev = new double[bins];
        var (cos, sin) = FftTables(FrameSize);
        for (var f = 0; f < frames; f++)
        {
            var at = f * hop;
            for (var i = 0; i < FrameSize; i++) { re[i] = pcm[at + i] / 32768.0 * window[i]; im[i] = 0; }
            Fft(re, im, cos, sin);
            double sum = 0;
            for (var k = 1; k < bins; k++)
            {
                var mag = Math.Log(1 + 1000 * Math.Sqrt(re[k] * re[k] + im[k] * im[k]) / FrameSize);
                var d = mag - prev[k];
                if (d > 0 && f > 0) sum += d;
                prev[k] = mag;
            }
            flux[f] = sum;
        }
        return flux;
    }

    // ② 포락선 = 플럭스 − 이동 평균(±half) 반파 정류
    private static double[] Envelope(double[] flux, int half)
    {
        var n = flux.Length;
        var env = new double[n];
        var prefix = new double[n + 1];
        for (var i = 0; i < n; i++) prefix[i + 1] = prefix[i] + flux[i];
        for (var i = 0; i < n; i++)
        {
            int a = Math.Max(0, i - half), b = Math.Min(n, i + half + 1);
            var v = flux[i] - (prefix[b] - prefix[a]) / (b - a);
            env[i] = v > 0 ? v : 0;
        }
        return env;
    }

    private static List<int> PickOnsets(double[] env, double envMax, double fps)
    {
        var n = env.Length;
        var reach = Math.Max(1, (int)Math.Round(fps * 0.05));
        var gap = Math.Max(1, (int)Math.Round(fps * MinOnsetGapSec));
        var floor = envMax * 0.10;
        var list = new List<int>(64);
        for (var i = 1; i < n - 1; i++)
        {
            var v = env[i];
            if (v < floor) continue;
            var peak = true;
            for (var k = Math.Max(0, i - reach); k <= Math.Min(n - 1, i + reach) && peak; k++)
                if (env[k] > v || (env[k] == v && k < i)) peak = false;
            if (!peak) continue;
            if (list.Count > 0 && i - list[^1] < gap)
            {
                if (v > env[list[^1]]) list[^1] = i;
                continue;
            }
            list.Add(i);
        }
        return list;
    }

    // ③ 자기상관 → 비트 주기(프레임 · 포물선 보간). 신뢰도 = 가중 전 정규화 상관.
    private static double EstimatePeriod(double[] env, double fps, out double confidence)
    {
        confidence = 0;
        var n = env.Length;
        int lo = Math.Max(2, (int)Math.Floor(fps * 60 / MaxBpm)), hi = Math.Min(n / 3, (int)Math.Ceiling(fps * 60 / MinBpm));
        if (hi <= lo + 1) return 0;
        double zero = 0;
        for (var i = 0; i < n; i++) zero += env[i] * env[i];
        if (zero <= 0) return 0;
        var ac = new double[hi + 2];
        for (var lag = lo - 1; lag <= hi + 1; lag++)
        {
            double s = 0;
            for (var i = 0; i + lag < n; i++) s += env[i] * env[i + lag];
            ac[lag] = s / zero * n / (n - lag);   // 겹침 길이 보정
        }
        var prior = fps * 60 / PriorBpm;
        double best = 0;
        var bestLag = 0;
        for (var lag = lo; lag <= hi; lag++)
        {
            if (ac[lag] < ac[lag - 1] || ac[lag] < ac[lag + 1]) continue;   // 국소 최대만
            var o = Math.Log2(lag / prior) / 0.9;
            var w = ac[lag] * Math.Exp(-0.5 * o * o);
            if (w > best) { best = w; bestLag = lag; }
        }
        if (bestLag == 0) return 0;
        confidence = ac[bestLag];
        double y0 = ac[bestLag - 1], y1 = ac[bestLag], y2 = ac[bestLag + 1];
        var denom = y0 - 2 * y1 + y2;
        var shift = Math.Abs(denom) > 1e-12 ? Math.Clamp(0.5 * (y0 - y2) / denom, -0.5, 0.5) : 0;
        return bestLag + shift;
    }

    // 비트 추적 — 위상은 앞 구간 빗살 합 최대, 이후 주기 ±12% 창에서 가우시안 가중 최대 피크를 따라간다(피크가 없으면 주기만큼 전진).
    private static List<double> TrackBeats(double[] env, double period, double envMax)
    {
        var n = env.Length;
        var p = (int)Math.Round(period);
        var span = Math.Min(n, p * 16);
        double bestSum = -1;
        var phase = 0;
        for (var start = 0; start < p && start < n; start++)
        {
            double s = 0;
            for (var k = 0; ; k++)
            {
                var at = (int)Math.Round(start + k * period);
                if (at >= span) break;
                var v = env[at];
                if (at > 0 && env[at - 1] > v) v = env[at - 1];
                if (at + 1 < n && env[at + 1] > v) v = env[at + 1];
                s += v;
            }
            if (s > bestSum) { bestSum = s; phase = start; }
        }
        var beats = new List<double>((int)(n / period) + 2);
        var half = Math.Max(1, (int)Math.Round(period * TrackWindowFrac));
        var sigma = Math.Max(1.0, period * 0.06);
        var floor = envMax * 0.05;
        double cur = Refine(env, phase, Math.Min(half, 2), sigma, floor);
        while (cur < n)
        {
            beats.Add(cur);
            cur = Refine(env, cur + period, half, sigma, floor);
        }
        return beats;
    }

    private static double Refine(double[] env, double expected, int half, double sigma, double floor)
    {
        var center = (int)Math.Round(expected);
        double best = 0;
        var at = -1;
        for (var k = Math.Max(0, center - half); k <= Math.Min(env.Length - 1, center + half); k++)
        {
            if (env[k] < floor) continue;
            var d = (k - expected) / sigma;
            var w = env[k] * Math.Exp(-0.5 * d * d);
            if (w > best) { best = w; at = k; }
        }
        return at >= 0 ? at : expected;
    }

    // 주기성이 약할 때 — 중앙값 이상 세기의 온셋만 비트로
    private static double[] StrongOnsets(double[] env, List<int> frames, double[] times)
    {
        if (frames.Count == 0) return [];
        var strengths = new double[frames.Count];
        for (var i = 0; i < strengths.Length; i++) strengths[i] = env[frames[i]];
        var sorted = (double[])strengths.Clone();
        Array.Sort(sorted);
        var median = sorted[sorted.Length / 2];
        var list = new List<double>(frames.Count);
        for (var i = 0; i < strengths.Length; i++) if (strengths[i] >= median) list.Add(times[i]);
        return list.ToArray();
    }

    private static (double[] Cos, double[] Sin) FftTables(int n)
    {
        var cos = new double[n / 2];
        var sin = new double[n / 2];
        for (var i = 0; i < n / 2; i++) { cos[i] = Math.Cos(2 * Math.PI * i / n); sin[i] = Math.Sin(2 * Math.PI * i / n); }
        return (cos, sin);
    }

    // 제자리 radix-2 Cooley–Tukey FFT(길이 = 2의 거듭제곱)
    private static void Fft(double[] re, double[] im, double[] cos, double[] sin)
    {
        var n = re.Length;
        for (int i = 1, j = 0; i < n; i++)
        {
            var bit = n >> 1;
            for (; (j & bit) != 0; bit >>= 1) j ^= bit;
            j ^= bit;
            if (i < j) { (re[i], re[j]) = (re[j], re[i]); (im[i], im[j]) = (im[j], im[i]); }
        }
        for (var len = 2; len <= n; len <<= 1)
        {
            var step = n / len;
            for (var i = 0; i < n; i += len)
                for (int k = 0, t = 0; k < len / 2; k++, t += step)
                {
                    int a = i + k, b = a + len / 2;
                    double wr = cos[t], wi = -sin[t];
                    double xr = re[b] * wr - im[b] * wi, xi = re[b] * wi + im[b] * wr;
                    re[b] = re[a] - xr; im[b] = im[a] - xi;
                    re[a] += xr; im[a] += xi;
                }
        }
    }
}
