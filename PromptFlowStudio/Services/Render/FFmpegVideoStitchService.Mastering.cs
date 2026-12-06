using System.Globalization;
using System.Text;
using PromptFlowStudio.Services.AI;
using PromptFlowStudio.Services.Engines;
using PromptFlowStudio.Services.Export;
using PromptFlowStudio.Services.Storyboard;

namespace PromptFlowStudio.Services.Render;

/// <summary>컷 스트림 규격(ffprobe) — 하이브리드 합본의 직통 복사 판정용. 오디오가 없으면 <see cref="AudioCodec"/> null.</summary>
public sealed record StitchStreamSpec(string VideoCodec, string? PixFmt, string? AudioCodec, int AudioSampleRate, int AudioChannels);

/// <summary>BGM 덕킹 구간(초) — 자막/나레이션이 활성인 합본 타임라인 구간 [Start, End).</summary>
public readonly record struct AudioDuckWindow(double StartSec, double EndSec);

/// <summary>
/// 🎚 방송 마스터링 — ① 컷별 카메라 모션 선렌더(<see cref="MotionFilterCompiler"/>) ② 자막/나레이션 구간 BGM 사이드체인 덕킹(−8dB · 어택/릴리즈 0.15초)
/// ③ 마스터 리미터(<c>alimiter</c> 피크 클리핑 방지). 모두 실패 격리 — 모션 실패 컷은 원본, 마스터링 믹스 실패는 종전 BGM 믹스로 폴백.
/// </summary>
public sealed partial class FFmpegVideoStitchService
{
    /// <summary>덕킹 시 BGM 게인(−8dB = 10^(−8/20)).</summary>
    public const double DuckGain = 0.398;
    /// <summary>덕킹 어택(구간 시작 전 감쇠 램프) · 릴리즈(구간 종료 후 복원 램프) 길이(초).</summary>
    public const double DuckAttackSec = 0.15, DuckReleaseSec = 0.15;
    /// <summary>덕킹 식 길이 상한 — 병합 후에도 구간이 이보다 많으면 첫 구간~끝 구간을 하나로 묶는다.</summary>
    public const int MaxDuckWindows = 48;
    /// <summary>마스터 리미터 — 천장 0.95(≈ −0.45dBFS) · <c>level=0</c>(자동 메이크업 게인 금지 — 믹스 레벨 불변).</summary>
    public const string MasterLimiterFilter = "alimiter=limit=0.95:attack=5:release=50:level=0";

    /// <summary>
    /// 덕킹 구간 산출 — 컷 i 가 활성 = (나레이션 믹싱됨 ∧ 대본 있음) ∨ (자막 문구 있음). 컷 경계는 <see cref="TotalDurationOf"/> 와 같은 길이 규칙으로 누적.
    /// 어택/릴리즈 램프가 겹치는 인접 구간은 병합(연속 자막 컷 = 1구간) → 구간 사이에서 BGM 이 펌핑하지 않는다.
    /// </summary>
    public static AudioDuckWindow[] BuildDuckWindows(IReadOnlyList<StitchCut> cuts, bool narrationMuxed, IReadOnlyList<SubtitleCut>? subtitleCuts)
    {
        ArgumentNullException.ThrowIfNull(cuts);
        var list = new List<AudioDuckWindow>(cuts.Count);
        var t = 0.0;
        for (var i = 0; i < cuts.Count; i++)
        {
            var d = cuts[i].DurationSec > 0 && double.IsFinite(cuts[i].DurationSec) ? cuts[i].DurationSec : MultiDurationPlanner.ShotSeconds;
            var active = (narrationMuxed && !string.IsNullOrWhiteSpace(cuts[i].Script))
                      || (subtitleCuts is not null && i < subtitleCuts.Count && !string.IsNullOrWhiteSpace(subtitleCuts[i].Script));
            if (active)
            {
                if (list.Count > 0 && t - DuckAttackSec <= list[^1].EndSec + DuckReleaseSec) list[^1] = list[^1] with { EndSec = t + d };
                else list.Add(new AudioDuckWindow(t, t + d));
            }
            t += d;
        }
        if (list.Count > MaxDuckWindows) return [new AudioDuckWindow(list[0].StartSec, list[^1].EndSec)];
        return list.ToArray();
    }

    /// <summary>
    /// 덕킹 볼륨 필터 — <c>volume='1-0.602*clip(Σ min((t-(s-A))/A,(e+R-t)/R),0,1)':eval=frame</c>.
    /// 구간 안 = <see cref="DuckGain"/>, 밖 = 1.0, 경계는 선형 램프(어택은 구간 시작 '전' 0.15초에 내려가 시작 시점에 완전 감쇠). 구간 없으면 null.
    /// </summary>
    public static string? BuildDuckVolumeFilter(IReadOnlyList<AudioDuckWindow>? windows)
    {
        if (windows is null || windows.Count == 0) return null;
        var inv = CultureInfo.InvariantCulture;
        var sb = new StringBuilder(48 + windows.Count * 56);
        sb.Append("volume='1-").Append((1 - DuckGain).ToString("0.###", inv)).Append("*clip(");
        var n = 0;
        for (var i = 0; i < windows.Count; i++)
        {
            var w = windows[i];
            if (!double.IsFinite(w.StartSec) || !double.IsFinite(w.EndSec) || w.EndSec <= w.StartSec) continue;
            if (n++ > 0) sb.Append('+');
            sb.Append("clip(min((t-").Append((w.StartSec - DuckAttackSec).ToString("0.###", inv)).Append(")/").Append(DuckAttackSec.ToString("0.###", inv))
              .Append(",(").Append((w.EndSec + DuckReleaseSec).ToString("0.###", inv)).Append("-t)/").Append(DuckReleaseSec.ToString("0.###", inv)).Append("),0,1)");
        }
        if (n == 0) return null;
        return sb.Append(",0,1)':eval=frame").ToString();
    }

    /// <summary>C# 기준 구현 — 시각 <paramref name="t"/> 의 덕킹 게인(필터 식과 같은 수식 · 테스트/미리보기용).</summary>
    public static double DuckGainAt(IReadOnlyList<AudioDuckWindow>? windows, double t)
    {
        if (windows is null) return 1;
        var sum = 0.0;
        for (var i = 0; i < windows.Count; i++)
        {
            var w = windows[i];
            if (!double.IsFinite(w.StartSec) || !double.IsFinite(w.EndSec) || w.EndSec <= w.StartSec) continue;
            sum += Math.Clamp(Math.Min((t - (w.StartSec - DuckAttackSec)) / DuckAttackSec, (w.EndSec + DuckReleaseSec - t) / DuckReleaseSec), 0, 1);
        }
        return 1 - (1 - DuckGain) * Math.Clamp(sum, 0, 1);
    }

    /// <summary>컷별 모션 선렌더 결과 — Applied = 모션이 실제 적용된 컷 수 · Skipped = 프리셋은 지정됐지만 실패/프로브 불명으로 원본 유지한 컷 수.</summary>
    private readonly record struct MotionPass(int Applied, int Skipped, List<string>? Temps);

    /// <summary>
    /// 🎥 <see cref="StitchCut.MotionKey"/> 가 지정된 컷만 <c>zoompan</c> 모션으로 선렌더해 <paramref name="parts"/> 의 해당 경로를 임시본으로 교체.
    /// 원본 컷 파일(캐시 재합본 대상)은 건드리지 않는다. ffmpeg 부재 · 프로브 실패 · 인코딩 실패 컷은 원본 그대로(합본은 계속).
    /// </summary>
    private async Task<MotionPass> ApplyCutMotionsAsync(IReadOnlyList<StitchCut> cuts, string[] parts, string outputPath, CancellationToken ct)
    {
        var wanted = false;
        for (var i = 0; i < cuts.Count && !wanted; i++) wanted = !string.IsNullOrWhiteSpace(cuts[i].MotionKey);
        if (!wanted || string.IsNullOrWhiteSpace(outputPath)) return default;
        var ffmpeg = SafeResolve();
        if (ffmpeg is null) return default;
        string full;
        try { full = Path.GetFullPath(outputPath); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return default; }

        var temps = new List<string>(cuts.Count);
        int applied = 0, skipped = 0;
        for (var i = 0; i < cuts.Count; i++)
        {
            if (string.IsNullOrWhiteSpace(cuts[i].MotionKey)) continue;
            if (ct.IsCancellationRequested) break;
            if (string.IsNullOrWhiteSpace(parts[i]) || !File.Exists(parts[i])) { skipped++; continue; }   // 누락 컷은 StitchAsync 가 보고
            var tmp = full + MotionFilterCompiler.TempInfix + i.ToString(CultureInfo.InvariantCulture) + ".mp4";
            temps.Add(tmp);
            try
            {
                var probe = await SafeProbeAsync(ffmpeg, parts[i], ct).ConfigureAwait(false);
                var fps = probe is { Fps: > 0 } ? Math.Min(probe.Fps, MaxNormalizeFps) : DefaultNormalizeFps;
                // 비정방 픽셀(SAR ≠ 1) 컷은 zoompan 의 setsar=1 이 화면비를 바꾸므로 모션 생략(원본 유지)
                var filter = probe is { Width: > 0, Height: > 0, NonSquareSar: false } ? MotionFilterCompiler.Compile(cuts[i].MotionKey, probe.Width, probe.Height, fps) : null;
                if (filter is null) { skipped++; continue; }
                var dir = Path.GetDirectoryName(tmp);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                var ran = await _run(ffmpeg, MotionFilterCompiler.BuildMotionArgs(Path.GetFullPath(parts[i]), filter, tmp), ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested) break;
                if (!ran || !File.Exists(tmp) || new FileInfo(tmp).Length == 0) { TryDelete(tmp); skipped++; continue; }
                parts[i] = tmp;
                applied++;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Program.Log("Stitch.Motion", ex);
                TryDelete(tmp);
                skipped++;
            }
        }
        return new MotionPass(applied, skipped, temps);
    }

    // ───────────── ⚡ 하이브리드 합본 — 모션/휩 팬 컷만 렌더, 표준 규격 컷은 직통 복사 ─────────────

    /// <summary>컷 스트림 규격 측정기 — null/실패 = 규격 불명(직통 복사 불가 → 표준 정규화 렌더).</summary>
    public delegate Task<StitchStreamSpec?> FfmpegStreamSpecProber(string ffmpegExe, string videoPath, CancellationToken ct);

    /// <summary>⚡ 스트림 규격 측정기. null 이면 기본 실행기일 때만 ffprobe JSON(주입 실행기 = 규격 불명 → 모든 비모션 컷 정규화 렌더).</summary>
    public FfmpegStreamSpecProber? StreamSpecProber { get; init; }

    /// <summary>ffprobe <c>-show_entries stream=codec_type,codec_name,pix_fmt,sample_rate,channels -of json</c> 파싱 — 첫 video/audio 스트림. 형식 위반은 null.</summary>
    public static StitchStreamSpec? ParseStreamSpecJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("streams", out var streams) || streams.ValueKind != System.Text.Json.JsonValueKind.Array) return null;
            string? vCodec = null, pix = null, aCodec = null;
            int rate = 0, ch = 0;
            foreach (var s in streams.EnumerateArray())
            {
                if (s.ValueKind != System.Text.Json.JsonValueKind.Object) continue;
                var type = JsonText(s, "codec_type");
                if (type == "video" && vCodec is null) { vCodec = JsonText(s, "codec_name") ?? ""; pix = JsonText(s, "pix_fmt"); }
                else if (type == "audio" && aCodec is null)
                {
                    aCodec = JsonText(s, "codec_name") ?? "";
                    _ = int.TryParse(JsonText(s, "sample_rate"), System.Globalization.NumberStyles.Integer, CultureInfo.InvariantCulture, out rate);
                    _ = int.TryParse(JsonText(s, "channels"), System.Globalization.NumberStyles.Integer, CultureInfo.InvariantCulture, out ch);
                }
            }
            return vCodec is null ? null : new StitchStreamSpec(vCodec, pix, aCodec, rate, ch);
        }
        catch (System.Text.Json.JsonException) { return null; }
    }

    private static string? JsonText(System.Text.Json.JsonElement o, string name)
        => !o.TryGetProperty(name, out var v) ? null
         : v.ValueKind == System.Text.Json.JsonValueKind.String ? v.GetString()
         : v.ValueKind == System.Text.Json.JsonValueKind.Number ? v.GetRawText() : null;

    /// <summary>
    /// 직통 복사 가능 여부 — 컷이 이미 단일 표준(h264 · yuv420p · 24fps · 정방 픽셀 · 목표 해상도)이고 오디오 구성이 합본 계획과 같을 때만 true.
    /// 계획에 오디오가 있으면 aac/44.1kHz/스테레오여야 하고, 없으면 컷에도 오디오가 없어야 한다(concat demuxer 는 스트림 구성이 같은 파일만 안전).
    /// </summary>
    public static bool IsStandardConformant(StitchProbe? probe, StitchStreamSpec? spec, int width, int height, bool planAudio)
    {
        if (probe is null || spec is null || probe.NonSquareSar) return false;
        if (probe.Width != (width & ~1) || probe.Height != (height & ~1)) return false;
        if (!(Math.Abs(probe.Fps - MotionFilterCompiler.StandardFps) < 0.01)) return false;
        if (!string.Equals(spec.VideoCodec, MotionFilterCompiler.StandardVideoCodec, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(spec.PixFmt, MotionFilterCompiler.StandardPixFmt, StringComparison.OrdinalIgnoreCase)) return false;
        if (probe.HasAudio != planAudio) return false;
        return !planAudio || (string.Equals(spec.AudioCodec, "aac", StringComparison.OrdinalIgnoreCase) && spec.AudioSampleRate == 44100 && spec.AudioChannels == 2);
    }

    private static async Task<StitchStreamSpec?> DefaultStreamSpecProbeAsync(string ffmpeg, string video, CancellationToken ct)
    {
        var dir = Path.GetDirectoryName(ffmpeg);
        var name = OperatingSystem.IsWindows() ? "ffprobe.exe" : "ffprobe";
        var probe = !string.IsNullOrEmpty(dir) && File.Exists(Path.Combine(dir, name)) ? Path.Combine(dir, name) : name;
        var pr = await ProcessRunner.RunAsync(probe, ["-v", "error", "-show_entries", "stream=codec_type,codec_name,pix_fmt,sample_rate,channels", "-of", "json", video], ProcessCategory.LightweightProbe, ct: ct).ConfigureAwait(false);
        return pr.Ok ? ParseStreamSpecJson(pr.StdOut) : null;
    }

    /// <summary>
    /// 하이브리드 합본 결과 — <see cref="Result"/> null = 하이브리드 미적용(모션 없음 · 전제 불충족 · 실패) → 호출자가 종전 경로로 진행.
    /// Cuts = 실측 길이 + 휩 팬 겹침 보정(경계 양쪽 컷 각 −0.15초)이 반영된 컷 목록(자막·나레이션·BGM·효과음 타임라인 기준).
    /// </summary>
    private readonly record struct HybridOutcome(VideoStitchResult? Result, IReadOnlyList<StitchCut>? Cuts, int Synced, int Motion, int Skipped, int Whips, int Copied, int Rendered);

    /// <summary>
    /// ⚡ 하이브리드 합본 — 모션/휩 팬 전환이 걸린 컷만 단일 표준(<c>yuv420p · 24fps · timescale 24000 · libx264 crf 17</c>)으로 렌더하고,
    /// 이미 표준인 비모션 컷은 재인코딩 없이 그대로(직통 복사), 표준이 아닌 비모션 컷만 1회 정규화 렌더 → concat demuxer <c>-c copy</c> 결합.
    /// 휩 팬(<c>whip_pan</c>) 프리셋이 2번째 이후 컷에 지정되면 그 컷의 '진입 경계'가 <c>wiperight</c> + 수평 블러 전환이 된다(첫 컷은 종전 컷 내 모션).
    /// 어떤 단계든 실패하면 임시본을 지우고 default 를 돌려 종전 경로(모션 선렌더 + 정규화 재인코딩)로 폴백한다.
    /// </summary>
    private async Task<HybridOutcome> TryHybridStitchAsync(IReadOnlyList<StitchCut> cuts, string outputPath, CancellationToken ct)
    {
        var n = cuts.Count;
        var wanted = false;
        for (var i = 0; i < n && !wanted; i++) wanted = CinematicMotionPresets.FindByKey(cuts[i].MotionKey) is not null;
        if (!wanted || string.IsNullOrWhiteSpace(outputPath)) return default;
        var ffmpeg = SafeResolve();
        if (ffmpeg is null) return default;
        for (var i = 0; i < n; i++)
            if (string.IsNullOrWhiteSpace(cuts[i].VideoPath) || !File.Exists(cuts[i].VideoPath)) return default;   // 누락 컷은 종전 경로가 보고
        string full;
        try { full = Path.GetFullPath(outputPath); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return default; }

        var temps = new List<string>(n);
        var list = full + ".concat.txt";
        var canceled = new HybridOutcome(new VideoStitchResult(false, false, null, n, "취소됨"), null, 0, 0, 0, 0, 0, 0);
        try
        {
            var dir = Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            var (measured, synced) = await MeasureCutDurationsAsync(cuts, ct).ConfigureAwait(false);
            var probes = new StitchProbe?[n];
            var known = false;
            for (var i = 0; i < n; i++)
            {
                probes[i] = await SafeProbeAsync(ffmpeg, cuts[i].VideoPath, ct).ConfigureAwait(false);
                known |= probes[i] is { Width: > 0, Height: > 0 };
            }
            if (ct.IsCancellationRequested) return canceled;
            if (!known) return default;   // 해상도 불명 → 모션 식을 만들 수 없음(종전 경로가 '생략'으로 보고)
            var plan = PlanTranscode(probes);
            int w = plan.Width & ~1, h = plan.Height & ~1;
            var audio = plan.AllAudio;

            var dur = new double[n];
            for (var i = 0; i < n; i++)
                dur[i] = measured[i].DurationSec > 0 && double.IsFinite(measured[i].DurationSec) ? measured[i].DurationSec : MultiDurationPlanner.ShotSeconds;
            // whip[i] = 컷 i 의 진입 경계(i-1 → i)가 휩 팬 전환
            var whip = new bool[n];
            for (var i = 1; i < n; i++)
                whip[i] = CinematicMotionPresets.FindByKey(cuts[i].MotionKey)?.Kind == CinematicMotionKind.WhipPan
                       && dur[i - 1] >= MotionFilterCompiler.WhipPanMinCutSec && dur[i] >= MotionFilterCompiler.WhipPanMinCutSec;

            var specProber = StreamSpecProber ?? (_defaultRunner ? DefaultStreamSpecProbeAsync : null);
            var segments = new List<string>(n);
            int motion = 0, skipped = 0, whips = 0, copied = 0, rendered = 0;
            var plain = new List<(int Segment, string Source, string Temp, bool Conformant)>(n);
            for (var s = 0; s < n;)
            {
                if (ct.IsCancellationRequested) return canceled;
                var e = s;
                while (e + 1 < n && whip[e + 1]) e++;
                var src = Path.GetFullPath(cuts[s].VideoPath);
                var tmp = full + MotionFilterCompiler.TempInfix + s.ToString(CultureInfo.InvariantCulture) + MotionFilterCompiler.SegmentExtension;

                // 묶음 첫 컷의 컷 내 모션(휩 팬 키가 2번째 이후 컷인데 전환 조건 미달이면 모션 없이 '생략')
                string? motionFilter = null;
                var preset = CinematicMotionPresets.FindByKey(cuts[s].MotionKey);
                if (preset is not null)
                {
                    var p = probes[s];
                    var fps = p is { Fps: > 0 } ? Math.Min(p.Fps, MaxNormalizeFps) : DefaultNormalizeFps;
                    if (!(s > 0 && preset.Kind == CinematicMotionKind.WhipPan) && p is { Width: > 0, Height: > 0, NonSquareSar: false })
                        motionFilter = MotionFilterCompiler.CompileForStandard(cuts[s].MotionKey, p.Width, p.Height, fps);
                    if (motionFilter is null) skipped++;
                }

                if (e > s)
                {
                    var inputs = new string[e - s + 1];
                    var filters = new string?[inputs.Length];
                    var gd = new double[inputs.Length];
                    for (var k = 0; k < inputs.Length; k++) { inputs[k] = Path.GetFullPath(cuts[s + k].VideoPath); gd[k] = dur[s + k]; }
                    filters[0] = motionFilter;
                    temps.Add(tmp);
                    var okGroup = await _run(ffmpeg, MotionFilterCompiler.BuildWhipPanGroupArgs(inputs, filters, gd, w, h, audio, tmp), ct).ConfigureAwait(false);
                    if (ct.IsCancellationRequested) return canceled;
                    if (!okGroup || !File.Exists(tmp) || new FileInfo(tmp).Length == 0) return default;
                    if (motionFilter is not null) motion++;
                    whips += e - s;
                    rendered += inputs.Length;
                    segments.Add(tmp);
                    s = e + 1;
                    continue;
                }

                if (motionFilter is not null)
                {
                    temps.Add(tmp);
                    var okMotion = await _run(ffmpeg, MotionFilterCompiler.BuildStandardSegmentArgs(src, motionFilter, w, h, audio, tmp), ct).ConfigureAwait(false);
                    if (ct.IsCancellationRequested) return canceled;
                    if (okMotion && File.Exists(tmp) && new FileInfo(tmp).Length > 0) { motion++; rendered++; segments.Add(tmp); s++; continue; }
                    TryDelete(tmp);
                    skipped++;   // 모션 인코딩 실패 → 이 컷은 모션 없이 진행
                }

                StitchStreamSpec? spec = null;
                if (specProber is not null)
                {
                    try { spec = await specProber(ffmpeg, src, ct).ConfigureAwait(false); }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { return canceled; }
                    catch (Exception ex) { Program.Log("Stitch.StreamSpecProbe", ex); }
                }
                // 모션 없는 컷은 모션 적용 여부가 확정된 뒤에 처리(모션이 하나도 안 걸리면 종전 무손실 경로로 넘기므로 미리 돌리지 않는다)
                plain.Add((segments.Count, src, tmp, IsStandardConformant(probes[s], spec, w, h, audio)));
                segments.Add(tmp);
                s++;
            }
            if (motion == 0 && whips == 0) return default;   // 실제 적용된 모션이 없으면 종전 무손실 경로가 더 낫다

            for (var i = 0; i < plain.Count; i++)
            {
                var (_, src, tmp, conformant) = plain[i];
                if (!temps.Contains(tmp)) temps.Add(tmp);
                if (conformant)
                {
                    // ⚡ 직통 복사 — 표준 규격 컷은 재인코딩 없이 스트림만 TS 세그먼트로 옮긴다
                    var okCopy = await _run(ffmpeg, MotionFilterCompiler.BuildCopySegmentArgs(src, audio, tmp), ct).ConfigureAwait(false);
                    if (ct.IsCancellationRequested) return canceled;
                    if (okCopy && File.Exists(tmp) && new FileInfo(tmp).Length > 0) { copied++; continue; }
                    TryDelete(tmp);
                }
                var okNorm = await _run(ffmpeg, MotionFilterCompiler.BuildStandardSegmentArgs(src, null, w, h, audio, tmp), ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested) return canceled;
                if (!okNorm || !File.Exists(tmp) || new FileInfo(tmp).Length == 0) return default;
                rendered++;
            }

            File.WriteAllText(list, BuildConcatList(segments), new UTF8Encoding(false));
            var ok = await _run(ffmpeg, MotionFilterCompiler.BuildHybridConcatArgs(list, full, audio), ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested) { TryDelete(full); return canceled; }
            if (!ok || !File.Exists(full) || new FileInfo(full).Length == 0) { TryDelete(full); return default; }

            // 휩 팬 겹침 0.30초 = 경계 양쪽 컷이 0.15초씩 줄어든다 → 이후 자막·나레이션·BGM·효과음 경계가 실제 전환 한가운데에 맞는다
            var adjusted = new StitchCut[n];
            for (var i = 1; i < n; i++)
            {
                if (!whip[i]) continue;
                dur[i - 1] -= MotionFilterCompiler.WhipPanHalfSec;
                dur[i] -= MotionFilterCompiler.WhipPanHalfSec;
            }
            for (var i = 0; i < n; i++)
                adjusted[i] = whip[i] || (i + 1 < n && whip[i + 1]) ? measured[i] with { DurationSec = dur[i] } : measured[i];
            var inv = CultureInfo.InvariantCulture;
            var msg = n.ToString(inv) + "컷 합본 완료(⚡ 하이브리드 — 직통 복사 " + copied.ToString(inv) + "컷 · 렌더 " + rendered.ToString(inv) + "컷 · "
                    + w.ToString(inv) + "x" + h.ToString(inv) + " · " + MotionFilterCompiler.StandardFps.ToString(inv) + "fps)";
            return new HybridOutcome(new VideoStitchResult(true, false, full, n, msg), adjusted, synced, motion, skipped, whips, copied, rendered);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return canceled; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Program.Log("Stitch.Hybrid", ex);
            TryDelete(full);
            return default;
        }
        finally
        {
            TryDelete(list);
            for (var i = 0; i < temps.Count; i++) TryDelete(temps[i]);
        }
    }

    // ───────────── 🔊 컷 경계 전환 효과음 — 3트랙(원본/나레이션 · BGM · 효과음) 마스터 믹스 ─────────────

    /// <summary>전환 효과음 배치 계획 — 경계 시각(초 · 실측 컷 길이 누적) · 1회 길이 · 출처(Openverse 면 credits.md 기록).</summary>
    public sealed record TransitionSfxPlan(string Path, double[] BoundariesSec, double ClipSec, OpenverseSfxTrack? Credit);

    /// <summary>
    /// 🎚 3트랙 마스터 믹스 인자 — 입력 0 = 합본 영상, (BGM 있으면) 1 = BGM 루프, 마지막 = 효과음.
    ///   ▸ BGM: 종전과 같은 체인(음량 · 페이드 인/아웃 · <see cref="BuildDuckVolumeFilter"/> −8dB 덕킹). 덕킹 식은 BGM 트랙에만 걸린다.
    ///   ▸ 효과음: <see cref="AudioSfxEngine.BuildTransitionSfxChain"/> — 컷 경계 중앙 정렬 <c>adelay</c> · 양끝 0.12초 <c>afade</c> · 복제본끼리 겹침 없음.
    ///   ▸ 세 트랙을 같은 44.1kHz/fltp/스테레오로 맞춘 뒤 <c>amix normalize=0</c>(트랙 간 레벨 간섭 없음) → <see cref="MasterLimiterFilter"/>.
    /// </summary>
    public static string[] BuildMasterMixArgs(string videoPath, string? bgmPath, TransitionSfxPlan sfx, double videoDurationSec, int bgmVolumePct, bool videoHasAudio,
                                              string outputPath, bool legacyAmix, IReadOnlyList<AudioDuckWindow>? duckWindows)
    {
        ArgumentNullException.ThrowIfNull(sfx);
        var inv = CultureInfo.InvariantCulture;
        var d = videoDurationSec > 0 && double.IsFinite(videoDurationSec) ? videoDurationSec : MultiDurationPlanner.ShotSeconds;
        var ds = d.ToString("0.###", inv);
        const string norm = "aresample=44100,aformat=sample_fmts=fltp:channel_layouts=stereo";
        var hasBgm = !string.IsNullOrWhiteSpace(bgmPath);
        var args = new List<string>(32) { "-y", "-hide_banner", "-loglevel", "error", "-i", videoPath };
        if (hasBgm) args.AddRange(["-stream_loop", "-1", "-i", bgmPath!]);
        args.AddRange(["-i", sfx.Path]);
        var f = new StringBuilder(512);
        var tracks = 0;
        if (videoHasAudio) { f.Append("[0:a]").Append(norm).Append(",apad,atrim=0:").Append(ds).Append(",asetpts=PTS-STARTPTS[orig];"); tracks++; }
        if (hasBgm)
        {
            var fin = Math.Min(StitchBgm.FadeInSec, d * 0.4);
            var fout = Math.Min(StitchBgm.FadeOutSec, d * 0.4);
            f.Append("[1:a]").Append(norm).Append(",atrim=0:").Append(ds).Append(",asetpts=PTS-STARTPTS,volume=").Append((StitchBgm.ClampVolume(bgmVolumePct) / 100.0).ToString("0.###", inv))
             .Append(",afade=t=in:st=0:d=").Append(fin.ToString("0.###", inv))
             .Append(",afade=t=out:st=").Append(Math.Max(0, d - fout).ToString("0.###", inv)).Append(":d=").Append(fout.ToString("0.###", inv));
            if (BuildDuckVolumeFilter(duckWindows) is { } duckFilter) f.Append(',').Append(duckFilter);
            f.Append(",apad,atrim=0:").Append(ds).Append("[bgm];");
            tracks++;
        }
        f.Append(AudioSfxEngine.BuildTransitionSfxChain((hasBgm ? "2" : "1") + ":a", sfx.BoundariesSec, sfx.ClipSec, d, "sfx", legacyAmix)).Append(';');
        tracks++;
        if (videoHasAudio) f.Append("[orig]");
        if (hasBgm) f.Append("[bgm]");
        f.Append("[sfx]");
        if (tracks > 1)
        {
            f.Append("amix=inputs=").Append(tracks.ToString(inv)).Append(":duration=first:dropout_transition=0");
            if (legacyAmix) f.Append(",volume=").Append(tracks.ToString(inv)); else f.Append(":normalize=0");
            f.Append(',');
        }
        f.Append(MasterLimiterFilter).Append("[aout]");
        args.AddRange(["-filter_complex", f.ToString(), "-map", "0:v:0", "-map", "[aout]", "-c:v", "copy", "-c:a", "aac", "-b:a", "192k", "-t", ds, "-movflags", "+faststart", outputPath]);
        return args.ToArray();
    }

    /// <summary>
    /// 효과음 배치 계획 — 경계 = 실측 컷 길이 누적(<paramref name="cuts"/> 는 ffprobe 싱크 · 휩 팬 겹침 보정 후), 1회 길이 = 음원 실측 길이와 경계 간격으로 제한.
    /// 컷 1개 · 음원 누락 · 넣을 자리가 없으면 null(효과음 생략).
    /// </summary>
    private async Task<TransitionSfxPlan?> BuildTransitionSfxPlanAsync(TransitionSfxClip? clip, IReadOnlyList<StitchCut> cuts, CancellationToken ct)
    {
        if (clip is null || cuts.Count < 2 || string.IsNullOrWhiteSpace(clip.Path) || !File.Exists(clip.Path)) return null;
        var durs = new double[cuts.Count];
        for (var i = 0; i < durs.Length; i++) durs[i] = cuts[i].DurationSec > 0 && double.IsFinite(cuts[i].DurationSec) ? cuts[i].DurationSec : MultiDurationPlanner.ShotSeconds;
        var boundaries = AudioSfxEngine.TransitionBoundaries(durs);
        if (boundaries.Length == 0) return null;
        double? srcDur = null;
        var prober = DurationProber ?? (_defaultRunner ? DefaultDurationProbeAsync : null);
        if (prober is not null && SafeResolve() is { } ffmpeg)
        {
            try { srcDur = await prober(ffmpeg, clip.Path, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return null; }
            catch (Exception ex) { Program.Log("Stitch.SfxDurationProbe", ex); }
        }
        var clipSec = AudioSfxEngine.PlanTransitionClipSeconds(boundaries, TotalDurationOf(cuts), srcDur);
        return clipSec > 0 ? new TransitionSfxPlan(Path.GetFullPath(clip.Path), boundaries, clipSec, clip.Credit) : null;
    }


    /// <summary>
    /// 🔊 효과음 포함 마스터 믹스 → 합본 자리 교체. <paramref name="bgm"/> null = 원본 오디오 + 효과음 2트랙(무음 영상이면 효과음 단독).
    /// 실패는 false(합본 원본 유지) — 호출자가 BGM 만이라도 종전 경로로 믹싱한다.
    /// </summary>
    private async Task<bool> MixMasterWithSfxAsync(string videoPath, StitchBgm? bgm, TransitionSfxPlan sfx, double durationSec, bool knownAudio, IReadOnlyList<AudioDuckWindow>? duck, CancellationToken ct)
    {
        var ffmpeg = SafeResolve();
        if (ffmpeg is null) return false;
        var tmp = videoPath + BgmTempSuffix;
        try
        {
            var hasAudio = knownAudio || (await SafeProbeAsync(ffmpeg, videoPath, ct).ConfigureAwait(false))?.HasAudio == true;
            if (ct.IsCancellationRequested) return false;
            var legacy = !await SupportsAmixNormalizeAsync(ffmpeg, ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested) return false;
            var bgmFull = bgm is null ? null : Path.GetFullPath(bgm.Path);
            var ran = await _run(ffmpeg, BuildMasterMixArgs(videoPath, bgmFull, sfx, durationSec, bgm?.VolumePct ?? StitchBgm.DefaultVolumePct, hasAudio, tmp, legacy, duck), ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested || !ran || !File.Exists(tmp) || new FileInfo(tmp).Length == 0)
            {
                if (!ct.IsCancellationRequested && sfx.Credit is not null) OpenverseSfxProvider.InvalidateCachedFile(sfx.Path);   // 병합 불가 캐시 음원 폐기
                return false;
            }
            File.Move(tmp, videoPath, overwrite: true);
            if (bgm is not null) _lastBgmMastered = true;
            if (sfx.Credit is not null) SfxCreditsWriter.Append(Path.GetDirectoryName(Path.GetFullPath(videoPath)) ?? "", sfx.Credit);   // CC0/PDM 출처 기록
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return false; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Program.Log("Stitch.MasterMix", ex);
            return false;
        }
        finally { TryDelete(tmp); }
    }

    /// <summary>강제 종료로 남은 모션 선렌더 임시본(<c>{output}.motion{N}.mp4</c>) 정리.</summary>
    private static void SweepMotionTemps(string full)
    {
        try
        {
            var dir = Path.GetDirectoryName(full);
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return;
            foreach (var f in Directory.EnumerateFiles(dir, Path.GetFileName(full) + MotionFilterCompiler.TempInfix + "*.mp4")) TryDelete(f);
            foreach (var f in Directory.EnumerateFiles(dir, Path.GetFileName(full) + MotionFilterCompiler.TempInfix + "*" + MotionFilterCompiler.SegmentExtension)) TryDelete(f);   // 하이브리드 TS 세그먼트
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
    }
}
