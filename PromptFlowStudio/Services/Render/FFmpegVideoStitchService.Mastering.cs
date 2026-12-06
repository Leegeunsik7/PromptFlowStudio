using System.Globalization;
using System.Text;
using PromptFlowStudio.Services.Export;

namespace PromptFlowStudio.Services.Render;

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

    /// <summary>강제 종료로 남은 모션 선렌더 임시본(<c>{output}.motion{N}.mp4</c>) 정리.</summary>
    private static void SweepMotionTemps(string full)
    {
        try
        {
            var dir = Path.GetDirectoryName(full);
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return;
            foreach (var f in Directory.EnumerateFiles(dir, Path.GetFileName(full) + MotionFilterCompiler.TempInfix + "*.mp4")) TryDelete(f);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
    }
}
