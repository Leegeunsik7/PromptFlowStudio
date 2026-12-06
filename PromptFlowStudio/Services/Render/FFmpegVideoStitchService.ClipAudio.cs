using System.Globalization;
using System.Text;

namespace PromptFlowStudio.Services.Render;

/// <summary>
/// 🎙 원본 오디오를 살릴 컷 — <paramref name="CutIndex"/>(합본 컷 목록의 0 기반 위치) · <paramref name="SourcePath"/>(소리가 들어 있는 원본 영상).
/// 컷 클립 자체는 무음 표준 규격 그대로 두고, 원본 소리는 타임라인 위치에 맞춘 별도 오디오 베드로 마스터 믹스에 올린다.
/// </summary>
public sealed record CutSourceAudio(int CutIndex, string SourcePath);

/// <summary>
/// 🎙 영상 컷 원본 오디오 보존 — 무음 표준 클립 타임라인 위에 '원본 오디오 베드'를 한 트랙으로 얹는다.
///   ▸ 베드 = 각 컷의 원본 소리를 컷 길이로 자르고(짧은 페이드 인/아웃 — 컷 경계 클릭 방지) 타임라인 시작 시각만큼 지연시켜 합친 WAV 1개.
///   ▸ 마스터 믹스 = [원본/나레이션] · [영상 컷 원본 오디오] · [BGM(덕킹)] · [효과음] → 리미터 → EBU R128 −14 LUFS.
///   ▸ 소리가 나는 컷 구간은 BGM 덕킹 구간에 합쳐진다(현장음·나레이션이 음악에 묻히지 않게).
/// </summary>
public sealed partial class FFmpegVideoStitchService
{
    /// <summary>원본 오디오 컷 경계 페이드(초) — 컷 시작/끝의 파형 불연속(클릭) 방지.</summary>
    public const double ClipAudioFadeInSec = 0.08, ClipAudioFadeOutSec = 0.15;
    /// <summary>원본 오디오 베드 임시 산출물 접미사(세션 디렉터리 · 합본 종료 시 삭제).</summary>
    public const string ClipBedSuffix = ".clipbed.wav";

    /// <summary>
    /// 🎙 원본 오디오를 살릴 컷 목록. null/빈 목록 = 종전 동작(컷 원본 오디오 미사용). 호출자가 오디오 유무·유효 음량을 사전 판별해 넘긴다
    /// (<see cref="ClipAudioAnalyzer"/>). 합본 1회 단위로 지정한다.
    /// </summary>
    public IReadOnlyList<CutSourceAudio>? CutSourceAudio { get; set; }

    /// <summary>베드 안에서의 원본 오디오 1개 배치 — 원본 경로 · 타임라인 시작 시각 · 재생 길이(초).</summary>
    public sealed record ClipAudioPlacement(string Path, double StartSec, double DurationSec);

    /// <summary>
    /// 원본 오디오 배치 계획 — 시작 시각 = 앞 컷 길이 누적(<paramref name="cuts"/> 는 실측 · 휩 팬 겹침 보정 후), 길이 = 그 컷 길이.
    /// 범위 밖 번호 · 빈 경로 · 같은 컷 중복 지정은 버린다. 결과는 타임라인 순.
    /// </summary>
    public static ClipAudioPlacement[] PlanClipAudio(IReadOnlyList<StitchCut> cuts, IReadOnlyList<CutSourceAudio>? sources)
    {
        ArgumentNullException.ThrowIfNull(cuts);
        if (sources is null || sources.Count == 0 || cuts.Count == 0) return [];
        var path = new string?[cuts.Count];
        for (var i = 0; i < sources.Count; i++)
        {
            var s = sources[i];
            if (s is null || s.CutIndex < 0 || s.CutIndex >= cuts.Count || string.IsNullOrWhiteSpace(s.SourcePath)) continue;
            path[s.CutIndex] ??= s.SourcePath;
        }
        var list = new List<ClipAudioPlacement>(sources.Count);
        var t = 0.0;
        for (var i = 0; i < cuts.Count; i++)
        {
            var d = cuts[i].DurationSec > 0 && double.IsFinite(cuts[i].DurationSec) ? cuts[i].DurationSec : MultiDurationPlanner.ShotSeconds;
            if (path[i] is { } p) list.Add(new ClipAudioPlacement(p, t, d));
            t += d;
        }
        return list.ToArray();
    }

    /// <summary>
    /// 원본 오디오 베드 합성 인자 — 입력 k = 배치 k 의 원본 영상. 각 트랙: 44.1kHz/fltp/스테레오 정규화 → <c>atrim</c>(컷 길이) →
    /// 페이드 인 0.08초 · 페이드 아웃 0.15초(짧은 컷은 길이의 25% 이내) → <c>adelay</c>(타임라인 시작 시각).
    /// 2개 이상이면 <c>amix normalize=0</c>(컷끼리 겹치지 않으므로 레벨 그대로) → <c>apad</c>·<c>atrim</c> 으로 타임라인 전체 길이 고정 → 16bit PCM WAV.
    /// </summary>
    public static string[] BuildClipAudioBedArgs(IReadOnlyList<ClipAudioPlacement> clips, double totalSec, string outputPath, bool legacyAmix = false)
    {
        ArgumentNullException.ThrowIfNull(clips);
        ArgumentNullException.ThrowIfNull(outputPath);
        if (clips.Count == 0) throw new ArgumentException("배치할 원본 오디오가 없습니다.", nameof(clips));
        var inv = CultureInfo.InvariantCulture;
        var total = totalSec > 0 && double.IsFinite(totalSec) ? totalSec : MultiDurationPlanner.ShotSeconds;
        var args = new List<string>(12 + clips.Count * 2) { "-y", "-hide_banner", "-loglevel", "error" };
        var f = new StringBuilder(160 * clips.Count + 96);
        for (var i = 0; i < clips.Count; i++)
        {
            var c = clips[i];
            args.Add("-i");
            args.Add(c.Path);
            var d = c.DurationSec > 0 && double.IsFinite(c.DurationSec) ? c.DurationSec : MultiDurationPlanner.ShotSeconds;
            var fin = Math.Min(ClipAudioFadeInSec, d * 0.25);
            var fout = Math.Min(ClipAudioFadeOutSec, d * 0.25);
            var ms = ((long)Math.Round(Math.Max(0, c.StartSec) * 1000, MidpointRounding.AwayFromZero)).ToString(inv);
            var k = i.ToString(inv);
            f.Append('[').Append(k).Append(":a:0]aresample=44100,aformat=sample_fmts=fltp:channel_layouts=stereo,atrim=0:").Append(d.ToString("0.###", inv))
             .Append(",asetpts=PTS-STARTPTS,afade=t=in:st=0:d=").Append(fin.ToString("0.###", inv))
             .Append(",afade=t=out:st=").Append(Math.Max(0, d - fout).ToString("0.###", inv)).Append(":d=").Append(fout.ToString("0.###", inv))
             .Append(",adelay=").Append(ms).Append('|').Append(ms);
            if (clips.Count > 1) f.Append("[cb").Append(k).Append("];");
        }
        if (clips.Count > 1)
        {
            for (var i = 0; i < clips.Count; i++) f.Append("[cb").Append(i.ToString(inv)).Append(']');
            f.Append("amix=inputs=").Append(clips.Count.ToString(inv)).Append(":duration=longest:dropout_transition=0");
            if (legacyAmix) f.Append(",volume=").Append(clips.Count.ToString(inv)); else f.Append(":normalize=0");
        }
        f.Append(",apad,atrim=0:").Append(total.ToString("0.###", inv)).Append(",asetpts=PTS-STARTPTS[bed]");
        args.AddRange(["-filter_complex", f.ToString(), "-map", "[bed]", "-vn", "-c:a", "pcm_s16le", "-ar", "44100", "-ac", "2", outputPath]);
        return args.ToArray();
    }

    /// <summary>
    /// 덕킹 구간 병합 — 자막/나레이션 구간(<paramref name="windows"/>) + 원본 오디오가 나는 컷 구간. 시작 시각순으로 정렬하고
    /// 어택/릴리즈 램프가 겹치는 구간은 하나로 합친다(<see cref="BuildDuckWindows"/> 와 같은 규칙 · 상한 초과 시 전체 1구간).
    /// </summary>
    public static AudioDuckWindow[] MergeDuckWindows(IReadOnlyList<AudioDuckWindow>? windows, IReadOnlyList<ClipAudioPlacement>? clips)
    {
        var all = new List<AudioDuckWindow>((windows?.Count ?? 0) + (clips?.Count ?? 0));
        if (windows is not null)
            for (var i = 0; i < windows.Count; i++)
                if (double.IsFinite(windows[i].StartSec) && double.IsFinite(windows[i].EndSec) && windows[i].EndSec > windows[i].StartSec) all.Add(windows[i]);
        if (clips is not null)
            for (var i = 0; i < clips.Count; i++)
                if (double.IsFinite(clips[i].StartSec) && clips[i].DurationSec > 0 && double.IsFinite(clips[i].DurationSec))
                    all.Add(new AudioDuckWindow(Math.Max(0, clips[i].StartSec), Math.Max(0, clips[i].StartSec) + clips[i].DurationSec));
        if (all.Count == 0) return [];
        all.Sort(static (a, b) => a.StartSec.CompareTo(b.StartSec));
        var merged = new List<AudioDuckWindow>(all.Count) { all[0] };
        for (var i = 1; i < all.Count; i++)
        {
            var last = merged[^1];
            if (all[i].StartSec - DuckAttackSec <= last.EndSec + DuckReleaseSec) merged[^1] = last with { EndSec = Math.Max(last.EndSec, all[i].EndSec) };
            else merged.Add(all[i]);
        }
        if (merged.Count > MaxDuckWindows) return [new AudioDuckWindow(merged[0].StartSec, merged[^1].EndSec)];
        return merged.ToArray();
    }

    /// <summary>
    /// 🎙 원본 오디오 단독 마스터 인자(BGM · 효과음이 없을 때) — 입력 0 = 합본 영상, 1 = 원본 오디오 베드.
    /// 영상에 이미 오디오(나레이션)가 있으면 함께 <c>amix</c>, 없으면 베드 단독 → <see cref="MasterOutputChain"/>(리미터 → −14 LUFS).
    /// </summary>
    public static string[] BuildClipAudioMasterArgs(string videoPath, string clipAudioPath, double videoDurationSec, bool videoHasAudio, string outputPath, bool legacyAmix = false)
    {
        ArgumentNullException.ThrowIfNull(videoPath);
        ArgumentNullException.ThrowIfNull(clipAudioPath);
        ArgumentNullException.ThrowIfNull(outputPath);
        var inv = CultureInfo.InvariantCulture;
        var d = videoDurationSec > 0 && double.IsFinite(videoDurationSec) ? videoDurationSec : MultiDurationPlanner.ShotSeconds;
        var ds = d.ToString("0.###", inv);
        const string norm = "aresample=44100,aformat=sample_fmts=fltp:channel_layouts=stereo";
        var f = new StringBuilder(320);
        f.Append("[1:a]").Append(norm).Append(",apad,atrim=0:").Append(ds).Append(",asetpts=PTS-STARTPTS");
        if (videoHasAudio)
        {
            f.Append("[clip];[0:a]").Append(norm).Append(",apad,atrim=0:").Append(ds).Append(",asetpts=PTS-STARTPTS[orig];[orig][clip]amix=inputs=2:duration=first:dropout_transition=0")
             .Append(legacyAmix ? ",volume=2" : ":normalize=0");
        }
        f.Append(',').Append(MasterOutputChain).Append("[aout]");
        return
        [
            "-y", "-hide_banner", "-loglevel", "error", "-i", videoPath, "-i", clipAudioPath,
            "-filter_complex", f.ToString(), "-map", "0:v:0", "-map", "[aout]", "-c:v", "copy", "-c:a", "aac", "-b:a", "192k",
            "-t", ds, "-movflags", "+faststart", outputPath,
        ];
    }

    /// <summary>
    /// 원본 오디오 베드 생성 — 실패(원본 누락 · ffmpeg 오류)는 (null, 빈 배열): 합본은 계속하고 원본 오디오만 생략으로 보고한다.
    /// </summary>
    private async Task<(string? Bed, ClipAudioPlacement[] Placed)> BuildClipAudioBedAsync(IReadOnlyList<StitchCut> cuts, string videoPath, double totalSec, CancellationToken ct)
    {
        var ffmpeg = SafeResolve();
        if (ffmpeg is null) return (null, []);
        string bed;
        try
        {
            var planned = PlanClipAudio(cuts, CutSourceAudio);
            var placed = new List<ClipAudioPlacement>(planned.Length);
            for (var i = 0; i < planned.Length; i++)
                if (File.Exists(planned[i].Path)) placed.Add(planned[i] with { Path = Path.GetFullPath(planned[i].Path) });
            if (placed.Count == 0) return (null, []);
            bed = SessionTemp(Path.GetFullPath(videoPath) + ClipBedSuffix);
            var legacy = placed.Count > 1 && !await SupportsAmixNormalizeAsync(ffmpeg, ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested) return (null, []);
            var ok = await _run(ffmpeg, BuildClipAudioBedArgs(placed, totalSec, bed, legacy), ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested || !ok || !File.Exists(bed) || new FileInfo(bed).Length == 0)
            {
                TryDelete(bed);
                return (null, []);
            }
            return (bed, placed.ToArray());
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return (null, []); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            Program.Log("Stitch.ClipAudioBed", ex);
            return (null, []);
        }
    }

    /// <summary>🎙 원본 오디오 단독 마스터(BGM · 효과음 없음/실패) → 합본 자리 교체. 실패는 false(합본 원본 유지).</summary>
    private async Task<bool> MixClipAudioOnlyAsync(string videoPath, string clipBed, double durationSec, bool knownAudio, CancellationToken ct)
    {
        var ffmpeg = SafeResolve();
        if (ffmpeg is null) return false;
        var tmp = SessionTemp(videoPath + BgmTempSuffix);
        try
        {
            var hasAudio = knownAudio || (await SafeProbeAsync(ffmpeg, videoPath, ct).ConfigureAwait(false))?.HasAudio == true;
            if (ct.IsCancellationRequested) return false;
            var legacy = hasAudio && !await SupportsAmixNormalizeAsync(ffmpeg, ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested) return false;
            var mixArgs = await WithMeasuredLoudnessAsync(ffmpeg, BuildClipAudioMasterArgs(videoPath, clipBed, durationSec, hasAudio, tmp, legacy), ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested) return false;
            var ran = await _run(ffmpeg, mixArgs, ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested || !ran || !File.Exists(tmp) || new FileInfo(tmp).Length == 0) return false;
            File.Move(tmp, videoPath, overwrite: true);
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return false; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Program.Log("Stitch.ClipAudioMix", ex);
            return false;
        }
        finally { TryDelete(tmp); }
    }

    /// <summary>세션 밖(세션 디렉터리 생성 실패)에서 합본 옆에 남은 원본 오디오 베드 정리.</summary>
    private static void TryDeleteClipBed(string? outputPath)
    {
        if (string.IsNullOrWhiteSpace(outputPath)) return;
        try { TryDelete(Path.GetFullPath(outputPath) + ClipBedSuffix); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { }
    }
}
