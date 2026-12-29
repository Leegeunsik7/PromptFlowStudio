using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using PromptFlowStudio.Services.Audio;
using PromptFlowStudio.Services.Batch;
using PromptFlowStudio.Services.Commercial;
using PromptFlowStudio.Services.Engines;
using PromptFlowStudio.Services.Export;

namespace PromptFlowStudio.Services.Render;

/// <summary>합본/후처리 결과 — IsVirtual=true 면 ffmpeg 부재로 실제 인코딩 없이 가상 처리(매니페스트 기록 또는 원본 유지).
/// SubtitlePath = 합본 옆 <c>.srt</c>(없으면 null) · AudioMuxed = 대본 음성 AAC 트랙 믹싱 완료.</summary>
public sealed record VideoStitchResult(bool Ok, bool IsVirtual, string? OutputPath, int PartCount, string Message, string? SubtitlePath = null, bool AudioMuxed = false, bool BgmMixed = false, bool SubtitlesBurned = false,
    bool SfxMixed = false, bool OutroAppended = false, bool ClipAudioMixed = false);

/// <summary>🎵 최종 합본 BGM — 로컬 mp3/wav/m4a · 음량 % (<see cref="MinVolumePct"/>~<see cref="MaxVolumePct"/>, 기본 <see cref="DefaultVolumePct"/>).</summary>
public sealed record StitchBgm(string Path, int VolumePct = StitchBgm.DefaultVolumePct)
{
    public const int DefaultVolumePct = 35, MinVolumePct = 10, MaxVolumePct = 100;
    /// <summary>BGM 페이드 인/아웃 길이(초).</summary>
    public const double FadeInSec = 1.0, FadeOutSec = 1.5;
    /// <summary>지원 확장자(소문자).</summary>
    public static readonly string[] SupportedExtensions = { ".mp3", ".wav", ".m4a" };

    /// <summary>음량 % 클램프(10~100).</summary>
    public static int ClampVolume(int pct) => Math.Clamp(pct, MinVolumePct, MaxVolumePct);

    /// <summary>확장자 지원 여부(대소문자 무시).</summary>
    public static bool IsSupportedExtension(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        var ext = System.IO.Path.GetExtension(path);
        for (var i = 0; i < SupportedExtensions.Length; i++)
            if (string.Equals(ext, SupportedExtensions[i], StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    /// <summary>BGM 파일 검증 — null = 사용 가능, 아니면 사유(한국어). 확장자 · 실존 · 0바이트 아님.</summary>
    public static string? Validate(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "BGM 경로가 비어 있습니다.";
        if (!IsSupportedExtension(path)) return "지원하지 않는 오디오 형식입니다(mp3 / wav / m4a).";
        try
        {
            var fi = new FileInfo(path);
            if (!fi.Exists) return "BGM 파일을 찾을 수 없습니다.";
            if (fi.Length == 0) return "BGM 파일이 비어 있습니다(0바이트).";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return "BGM 파일에 접근할 수 없습니다.";
        }
        return null;
    }
}

/// <summary>합본 컷 1개 — 로컬 영상 경로 · 재생 길이(초) · 대본(TTS/자막 원천).
/// 📝 자동 자막: <paramref name="Caption"/> = 사용자 캡션(최우선) · <paramref name="Prompt"/> = 원문 프롬프트(대본·캡션 없을 때 지시어 제거 요약) ·
/// <paramref name="CutIndex"/> = 렌더 작업 컷 번호(캡션 매핑용, 없으면 null).</summary>
public sealed record StitchCut(string VideoPath, double DurationSec, string? Script, string? Caption = null, string? Prompt = null, int? CutIndex = null, string? MotionKey = null);

/// <summary>ffmpeg 실행기(테스트 주입) — 정상 종료(코드 0) 여부. 취소 시 프로세스 트리 종료 후 false.</summary>
public delegate Task<bool> FfmpegRunner(string ffmpegExe, IReadOnlyList<string> args, CancellationToken ct);

/// <summary>컷 스트림 정보 — 첫 비디오 스트림 해상도 · 오디오 스트림 유무 · 프레임레이트(0 = 불명) · 비정사각 픽셀(SAR≠1:1) 여부.</summary>
public sealed record StitchProbe(int Width, int Height, bool HasAudio, double Fps = 0, bool NonSquareSar = false);

/// <summary>컷 프로브(테스트 주입) — 실패/불명은 null.</summary>
public delegate Task<StitchProbe?> FfmpegProber(string ffmpegExe, string videoPath, CancellationToken ct);

/// <summary>🩺 렌더 후 자동 QC 결함 플래그.</summary>
[Flags]
public enum RenderQualityDefect
{
    None = 0,
    /// <summary>재생 길이 0(또는 판독 불가 수준).</summary>
    ZeroDuration = 1,
    /// <summary>시작·중간·끝 프레임이 사실상 동일(정지 화면).</summary>
    Frozen = 2,
    /// <summary>샘플 프레임 전부 거의 검정.</summary>
    NearBlack = 4,
    /// <summary>프레임 디코드 실패(손상).</summary>
    Corrupt = 8,
}

/// <summary>렌더 QC 결과 — Checked=false 면 ffmpeg/ffprobe 부재 등으로 생략(결함 아님).</summary>
public sealed record RenderQualityReport(bool Checked, RenderQualityDefect Defects, double DurationSec, string SummaryKo)
{
    public bool IsSevere => Defects != RenderQualityDefect.None;
    public static RenderQualityReport Skipped(string why) => new(false, RenderQualityDefect.None, 0, why);
}

/// <summary>QC 샘플 — 재생 길이(초) + 시작/중간/끝 32×18 그레이 썸네일(디코드 실패 = null).</summary>
public sealed record RenderFrameSamples(double DurationSec, IReadOnlyList<byte[]?> Frames);

/// <summary>QC 프레임 샘플러(테스트 주입) — null 반환 = 샘플링 불가(QC 생략).</summary>
public delegate Task<RenderFrameSamples?> RenderFrameSampler(string ffmpegExe, string videoPath, CancellationToken ct);

/// <summary>
/// [PromptFlowStudio] 멀티 컷 최종 합본 + 커머셜 로고/디스클레이머 번인 — 순수 BCL <c>ffmpeg</c> 외부 프로세스.
///   ▸ 합본: 같은 그룹(<see cref="MetaGroup"/>) 렌더 작업이 전부 Completed 면 CutIndex 순 concat demuxer(<c>-c copy</c> 무손실)로 <c>{project}_full.mp4</c>.
///   ▸ 스마트 Concat: 프로브 해상도 불일치(OOM 하향 컷 혼재) 또는 <c>-c copy</c> 실패 시 최대 해상도 기준 레터박스(<c>scale+pad</c>) <c>libx264/aac</c> 재인코딩 폴백.
///   ▸ ffmpeg 부재(테스트·오프라인): 가상 병합 — <c>{output}.stitch.json</c> 매니페스트(파트 순서)만 원자적 기록.
///   ▸ 오디오: 컷 대본(<see cref="MetaScript"/>) → <see cref="ITtsSynthesisService"/> WAV → 컷 길이로 패드/트림·concat → <c>-c:v copy -c:a aac -shortest</c> 믹싱(실패 시 무음 합본 유지).
///   ▸ 자막: 컷 길이 누적 타임코드로 <c>{project}_full.srt</c> 를 합본 옆에 기록(<see cref="SubtitleGeneratorService"/>).
///   ▸ 번인: <see cref="CommercialBrandService.BuildOverlayArgs"/> 필터(로고 overlay 세이프존 + drawtext 디스클레이머) — 실패/부재 시 원본 유지.
///   ▸ 취소는 <see cref="ProcessRunner"/> 가 프로세스 트리 종료.
/// </summary>
public sealed partial class FFmpegVideoStitchService
{
    /// <summary>렌더 작업 메타 — 합본 그룹 키(스토리보드 일괄 전송 · 숏폼 세션 단위).</summary>
    public const string MetaGroup = "stitch.group";
    /// <summary>렌더 작업 메타 — 컷 대본(TTS 음성 · SRT 자막 원천).</summary>
    public const string MetaScript = "stitch.script";
    public const string FullSuffix = "_full.mp4";
    public const string VirtualManifestExt = ".stitch.json";
    /// <summary>대본 TTS 임시 폴더 접두(%TEMP%) — 캐시 정리 대상.</summary>
    public const string TtsTempPrefix = "pfs_tts_";

    private readonly Func<string?> _resolveFfmpeg;
    private readonly FfmpegRunner _run;
    private readonly FfmpegProber _probe;
    private readonly bool _defaultRunner;

    /// <summary>프로브 불명 시 재인코딩 기준 해상도.</summary>
    public const int FallbackWidth = 1920, FallbackHeight = 1080;
    /// <summary>프레임레이트 불명 시 정규화 기준(CFR) · 상한.</summary>
    public const double DefaultNormalizeFps = 30, MaxNormalizeFps = 60;

    public FFmpegVideoStitchService() : this(null, null) { }

    public FFmpegVideoStitchService(Func<string?>? resolveFfmpeg, FfmpegRunner? runner) : this(resolveFfmpeg, runner, null) { }

    /// <param name="resolveFfmpeg">ffmpeg 경로 조회(null 반환 = 부재 → 가상 병합). null 이면 <see cref="FfmpegLocator"/>(tools 동봉 우선 → PATH).</param>
    /// <param name="runner">ffmpeg 실행기. null 이면 <see cref="ProcessRunner"/>.</param>
    /// <param name="probe">컷 프로브. null 이면 기본 실행기일 때만 ffprobe(주입 실행기는 프로브 생략 → copy 실패 시 폴백).</param>
    public FFmpegVideoStitchService(Func<string?>? resolveFfmpeg, FfmpegRunner? runner, FfmpegProber? probe)
    {
        _resolveFfmpeg = resolveFfmpeg ?? DefaultResolveFfmpeg;
        _run = runner ?? DefaultRunAsync;
        _defaultRunner = runner is null;
        _probe = probe ?? (runner is null ? DefaultProbeAsync : static (_, _, _) => Task.FromResult<StitchProbe?>(null));
    }

    public bool IsFfmpegAvailable => SafeResolve() is not null;

    public static string NewGroupId() => Guid.NewGuid().ToString("N");

    /// <summary>기존 메타 복사 + 그룹 키 부여.</summary>
    public static Dictionary<string, string> WithGroup(IReadOnlyDictionary<string, string>? meta, string groupId)
    {
        var d = new Dictionary<string, string>(StringComparer.Ordinal);
        if (meta is not null) foreach (var kv in meta) d[kv.Key] = kv.Value;
        d[MetaGroup] = groupId;
        return d;
    }

    /// <summary>그룹 진행 — 소속 작업 수 · Completed 수.</summary>
    public static (int Total, int Completed) GroupProgress(IReadOnlyList<BatchRenderJob> jobs, string? groupId)
    {
        int total = 0, done = 0;
        if (string.IsNullOrEmpty(groupId)) return (0, 0);
        for (var i = 0; i < jobs.Count; i++)
        {
            if (!InGroup(jobs[i], groupId)) continue;
            total++;
            if (jobs[i].Status == BatchJobStatus.Completed) done++;
        }
        return (total, done);
    }

    /// <summary>
    /// 그룹 완성 판정 — 소속 작업 1건 이상 · 전부 Completed · 전부 로컬 산출물 실존. CutIndex 오름차순 파트 경로.
    /// 취소/실패/진행 중 작업이 하나라도 있거나 산출물이 원격 URL·누락이면 false.
    /// </summary>
    public static bool TryCollectCompletedGroup(IReadOnlyList<BatchRenderJob> jobs, string? groupId, out string[] parts)
    {
        parts = Array.Empty<string>();
        if (!TryCollectCompletedCuts(jobs, groupId, out var cuts)) return false;
        parts = new string[cuts.Length];
        for (var i = 0; i < parts.Length; i++) parts[i] = cuts[i].VideoPath;
        return true;
    }

    /// <summary><see cref="TryCollectCompletedGroup"/> + 컷 길이·대본(<see cref="MetaScript"/>) — 오디오 믹싱/자막용.</summary>
    public static bool TryCollectCompletedCuts(IReadOnlyList<BatchRenderJob> jobs, string? groupId, out StitchCut[] cuts)
    {
        cuts = Array.Empty<StitchCut>();
        if (string.IsNullOrEmpty(groupId)) return false;
        var picked = new List<BatchRenderJob>(8);
        for (var i = 0; i < jobs.Count; i++)
        {
            var j = jobs[i];
            if (!InGroup(j, groupId)) continue;
            if (j.Status != BatchJobStatus.Completed || LocalOutputOf(j) is null) return false;
            picked.Add(j);
        }
        if (picked.Count == 0) return false;
        picked.Sort(static (a, b) => (a.CutIndex ?? int.MaxValue).CompareTo(b.CutIndex ?? int.MaxValue));
        cuts = new StitchCut[picked.Count];
        for (var i = 0; i < cuts.Length; i++)
        {
            var j = picked[i];
            var script = j.Metadata is { } m && m.TryGetValue(MetaScript, out var sc) ? sc : null;
            cuts[i] = new StitchCut(LocalOutputOf(j)!, j.DurationSec, script, null, MultiCutContinuity.EditablePromptOf(j), j.CutIndex);   // 원문 프롬프트 = 자동 자막 폴백
        }
        return true;
    }

    /// <summary>기존 메타 복사 + 그룹 키 + 대본(빈 대본은 키 생략).</summary>
    public static Dictionary<string, string> WithGroup(IReadOnlyDictionary<string, string>? meta, string groupId, string? script)
    {
        var d = WithGroup(meta, groupId);
        if (!string.IsNullOrWhiteSpace(script)) d[MetaScript] = script.Trim();
        return d;
    }

    /// <summary>작업 산출물 로컬 경로(OutputPath 우선 → ResultPath) — 실존 파일만.</summary>
    public static string? LocalOutputOf(BatchRenderJob job)
    {
        var p = !string.IsNullOrWhiteSpace(job.OutputPath) && File.Exists(job.OutputPath) ? job.OutputPath
              : !string.IsNullOrWhiteSpace(job.ResultPath) && !job.ResultPath.Contains("://", StringComparison.Ordinal) && File.Exists(job.ResultPath) ? job.ResultPath
              : null;
        return p is null ? null : Path.GetFullPath(p);
    }

    /// <summary><c>{dir}\{project}_full.mp4</c> — 파일명 금지 문자는 '_' 치환, 빈 이름은 "storyboard".</summary>
    public static string BuildFullOutputPath(string dir, string? projectName)
    {
        var name = string.IsNullOrWhiteSpace(projectName) ? "storyboard" : projectName.Trim();
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(name.Length);
        foreach (var c in name) sb.Append(Array.IndexOf(invalid, c) >= 0 ? '_' : c);
        return Path.Combine(dir, sb.ToString() + FullSuffix);
    }

    /// <summary>concat demuxer 목록 — <c>file 'C:/a/b.mp4'</c>(작은따옴표는 <c>'\''</c> 이스케이프).</summary>
    public static string BuildConcatList(IReadOnlyList<string> parts) => BuildConcatList(parts, null);

    /// <summary>
    /// <see cref="BuildConcatList(IReadOnlyList{string})"/> + 파일별 <c>duration</c> 지시자(<paramref name="durations"/>[i] &gt; 0 인 항목만 · 초 · 소수 6자리).
    /// 🧮 B프레임 원본을 직통 복사한 TS 는 컨테이너 길이 추정이 1프레임 짧을 수 있어 — 원본 MP4 실측 길이를 명시해 concat 이 다음 컷을 당기지 않게 한다(프레임 무결성).
    /// </summary>
    public static string BuildConcatList(IReadOnlyList<string> parts, IReadOnlyList<double>? durations)
    {
        var sb = new StringBuilder(parts.Count * 80);
        for (var i = 0; i < parts.Count; i++)
        {
            sb.Append("file '").Append(parts[i].Replace('\\', '/').Replace("'", "'\\''", StringComparison.Ordinal)).Append("'\n");
            if (durations is not null && i < durations.Count && durations[i] is var d && d > 0 && double.IsFinite(d))
                sb.Append("duration ").Append(d.ToString("0.######", System.Globalization.CultureInfo.InvariantCulture)).Append('\n');
        }
        return sb.ToString();
    }

    public static string[] BuildConcatArgs(string listPath, string outputPath) =>
    [
        "-y", "-hide_banner", "-loglevel", "error",
        "-f", "concat", "-safe", "0", "-i", listPath,
        "-c", "copy", "-movflags", "+faststart", outputPath,
    ];

    /// <summary>
    /// 이기종 해상도 재인코딩 합본 인자 — 컷별 <c>scale=W:H:force_original_aspect_ratio=decrease,pad=W:H:(ow-iw)/2:(oh-ih)/2,setsar=1</c>
    /// 레터박스 후 concat 필터 → <c>libx264</c>/<c>aac</c>. <paramref name="includeAudio"/>=false 면 <c>anullsrc</c> 무음 트랙(aac) 부여.
    /// </summary>
    public static string[] BuildTranscodeConcatArgs(IReadOnlyList<string> parts, int width, int height, bool includeAudio, string outputPath)
        => BuildTranscodeConcatArgs(parts, width, height, DefaultNormalizeFps, includeAudio, outputPath);

    /// <summary>
    /// 🎚️ 사전 정규화 합본 인자 — 컷별 <c>scale+pad+setsar=1+fps={fps}+format=yuv420p</c>(해상도 · 픽셀 비율 · CFR 통일) 후 concat 필터.
    /// 재생성 컷이 다른 해상도/FPS/SAR 로 나와도 concat 실패·종횡비 왜곡·타임스탬프 어긋남 없음.
    /// </summary>
    public static string[] BuildTranscodeConcatArgs(IReadOnlyList<string> parts, int width, int height, double fps, bool includeAudio, string outputPath)
    {
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        var w = (width & ~1).ToString(inv);
        var h = (height & ~1).ToString(inv);
        var r = FormatFps(fps);
        var args = new List<string>(32 + parts.Count * 2) { "-y", "-hide_banner", "-loglevel", "error" };
        for (var i = 0; i < parts.Count; i++) { args.Add("-i"); args.Add(parts[i]); }
        if (!includeAudio) { args.Add("-f"); args.Add("lavfi"); args.Add("-i"); args.Add("anullsrc=r=44100:cl=stereo"); }

        var f = new StringBuilder(parts.Count * 160);
        for (var i = 0; i < parts.Count; i++)
        {
            var n = i.ToString(inv);
            f.Append('[').Append(n).Append(":v]scale=").Append(w).Append(':').Append(h).Append(":force_original_aspect_ratio=decrease,pad=")
             .Append(w).Append(':').Append(h).Append(":(ow-iw)/2:(oh-ih)/2,setsar=1,fps=").Append(r).Append(",format=yuv420p[v").Append(n).Append("];");
            if (includeAudio)
                f.Append('[').Append(n).Append(":a]aresample=44100,aformat=sample_fmts=fltp:channel_layouts=stereo[a").Append(n).Append("];");
        }
        for (var i = 0; i < parts.Count; i++)
        {
            var n = i.ToString(inv);
            f.Append("[v").Append(n).Append(']');
            if (includeAudio) f.Append("[a").Append(n).Append(']');
        }
        f.Append("concat=n=").Append(parts.Count.ToString(inv)).Append(":v=1:a=").Append(includeAudio ? '1' : '0').Append("[vout]");
        if (includeAudio) f.Append("[aout]");
        args.Add("-filter_complex"); args.Add(f.ToString());
        args.AddRange(new[] { "-map", "[vout]", "-map", includeAudio ? "[aout]" : parts.Count.ToString(inv) + ":a" });
        args.AddRange(new[] { "-c:v", "libx264", "-preset", "veryfast", "-crf", "20", "-pix_fmt", "yuv420p", "-c:a", "aac", "-b:a", "192k" });
        if (!includeAudio) args.Add("-shortest");
        args.AddRange(new[] { "-movflags", "+faststart", outputPath });
        return args.ToArray();
    }

    /// <summary>
    /// 독립 컷 크로스페이드 합본 인자 — 컷별 레터박스 정규화(<c>scale+pad+setsar+fps+format+settb</c>) 후
    /// <c>xfade=transition=fade</c> 체인(offset = 누적 길이 − k·겹침), 전 컷 오디오면 <c>acrossfade</c> 동기, 아니면 <c>anullsrc</c> 무음 트랙.
    /// </summary>
    public static string[] BuildCrossfadeArgs(IReadOnlyList<string> parts, IReadOnlyList<double> durations, int width, int height, bool includeAudio, double crossfadeSec, string outputPath, double fps = DefaultNormalizeFps)
    {
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        var w = (width & ~1).ToString(inv);
        var h = (height & ~1).ToString(inv);
        var x = crossfadeSec.ToString("0.###", inv);
        var args = new List<string>(32 + parts.Count * 2) { "-y", "-hide_banner", "-loglevel", "error" };
        for (var i = 0; i < parts.Count; i++) { args.Add("-i"); args.Add(parts[i]); }
        if (!includeAudio) { args.Add("-f"); args.Add("lavfi"); args.Add("-i"); args.Add("anullsrc=r=44100:cl=stereo"); }

        var f = new StringBuilder(parts.Count * 220);
        for (var i = 0; i < parts.Count; i++)
        {
            var n = i.ToString(inv);
            f.Append('[').Append(n).Append(":v]scale=").Append(w).Append(':').Append(h).Append(":force_original_aspect_ratio=decrease,pad=")
             .Append(w).Append(':').Append(h).Append(":(ow-iw)/2:(oh-ih)/2,setsar=1,fps=").Append(FormatFps(fps)).Append(",format=yuv420p,settb=AVTB[v").Append(n).Append("];");
            if (includeAudio)
                f.Append('[').Append(n).Append(":a]aresample=44100,aformat=sample_fmts=fltp:channel_layouts=stereo[a").Append(n).Append("];");
        }
        var prevV = "v0";
        var prevA = "a0";
        var elapsed = 0.0;
        for (var k = 1; k < parts.Count; k++)
        {
            elapsed += durations[k - 1];
            var offset = Math.Max(0, elapsed - k * crossfadeSec);
            var n = k.ToString(inv);
            var outV = k == parts.Count - 1 ? "vout" : "xv" + n;
            f.Append('[').Append(prevV).Append("][v").Append(n).Append("]xfade=transition=fade:duration=").Append(x)
             .Append(":offset=").Append(offset.ToString("0.###", inv)).Append('[').Append(outV).Append("];");
            prevV = outV;
            if (includeAudio)
            {
                var outA = k == parts.Count - 1 ? "aout" : "xa" + n;
                f.Append('[').Append(prevA).Append("][a").Append(n).Append("]acrossfade=d=").Append(x).Append('[').Append(outA).Append("];");
                prevA = outA;
            }
        }
        if (f.Length > 0 && f[^1] == ';') f.Length--;
        args.Add("-filter_complex"); args.Add(f.ToString());
        args.AddRange(new[] { "-map", "[vout]", "-map", includeAudio ? "[aout]" : parts.Count.ToString(inv) + ":a" });
        args.AddRange(new[] { "-c:v", "libx264", "-preset", "veryfast", "-crf", "20", "-pix_fmt", "yuv420p", "-c:a", "aac", "-b:a", "192k" });
        if (!includeAudio) args.Add("-shortest");
        args.AddRange(new[] { "-movflags", "+faststart", outputPath });
        return args.ToArray();
    }

    /// <summary>
    /// 전환 방식별 그룹 합본 — <see cref="CutTransitionMode.IndependentCrossfade"/> 만 0.25초 xfade 디졸브,
    /// 기본 <see cref="CutTransitionMode.IndependentHardCut"/> · <see cref="CutTransitionMode.LastFrameChain"/> 는 0.0초 하드 컷 concat
    /// (다른 카메라 앵글 사이 반투명 고스트 잔상 없음 · 무손실 <c>-c copy</c> 우선).
    /// </summary>
    public Task<VideoStitchResult> StitchByTransitionAsync(IReadOnlyList<StitchCut> cuts, string outputPath, CutTransitionMode mode, CancellationToken ct = default)
        => mode == CutTransitionMode.IndependentCrossfade
            ? StitchCrossfadeAsync(cuts, outputPath, MultiDurationPlanner.TransitionSeconds(mode), ct)
            : StitchCutsAsync(cuts, outputPath, null, null, ct);

    /// <summary>
    /// 독립 컷 디졸브 합본 — <see cref="BuildCrossfadeArgs"/> 디졸브(0.25초 · 명시 선택 시). 컷 1개·ffmpeg 부재·xfade 실패는
    /// <see cref="StitchAsync"/>(하드 컷 concat / 가상 매니페스트)로 폴백 — 합본 자체는 잃지 않는다.
    /// </summary>
    public async Task<VideoStitchResult> StitchCrossfadeAsync(IReadOnlyList<StitchCut> cuts, string outputPath, double crossfadeSec, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(cuts);
        var parts = new string[cuts.Count];
        var durs = new double[cuts.Count];
        var minDur = double.MaxValue;
        for (var i = 0; i < parts.Length; i++)
        {
            parts[i] = cuts[i].VideoPath;
            durs[i] = cuts[i].DurationSec > 0 ? cuts[i].DurationSec : MultiDurationPlanner.ShotSeconds;
            if (durs[i] < minDur) minDur = durs[i];
        }
        var x = Math.Clamp(crossfadeSec, 0, minDur * 0.4);
        var ffmpeg = SafeResolve();
        if (parts.Length < 2 || x <= 0 || ffmpeg is null || string.IsNullOrWhiteSpace(outputPath))
            return await StitchAsync(parts, outputPath, ct).ConfigureAwait(false);
        for (var i = 0; i < parts.Length; i++)
            if (string.IsNullOrWhiteSpace(parts[i]) || !File.Exists(parts[i]))
                return new(false, false, null, parts.Length, "컷 파일 누락: " + parts[i]);

        var full = Path.GetFullPath(outputPath);
        try
        {
            var dir = Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var probes = new StitchProbe?[parts.Length];
            for (var i = 0; i < probes.Length; i++) probes[i] = await SafeProbeAsync(ffmpeg, parts[i], ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested) return new(false, false, null, parts.Length, "취소됨");
            var plan = PlanTranscode(probes);
            var rate = PlanFrameRate(probes);
            var ok = await _run(ffmpeg, BuildCrossfadeArgs(parts, durs, plan.Width, plan.Height, plan.AllAudio, x, full, rate.Fps), ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested) { TryDelete(full); return new(false, false, null, parts.Length, "취소됨"); }   // 중단된 부분 파일 제거
            if (ok && File.Exists(full) && new FileInfo(full).Length > 0)
                return new(true, false, full, parts.Length, parts.Length.ToString(System.Globalization.CultureInfo.InvariantCulture) + "컷 크로스페이드 합본 완료");
            TryDelete(full);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Program.Log("Stitch.Crossfade", ex);
        }
        return await StitchAsync(parts, outputPath, ct).ConfigureAwait(false);   // 하드 컷 폴백
    }

    /// <summary>재인코딩 기준 — 최대 해상도(픽셀 면적) 컷 · 오디오는 전 컷 보유 시만 · 프로브 불명이면 1920x1080 무음.
    /// Mixed = 알려진 해상도가 2종 이상(사전 감지 → copy 생략).</summary>
    public static (int Width, int Height, bool AllAudio, bool Mixed) PlanTranscode(IReadOnlyList<StitchProbe?> probes)
    {
        int w = 0, h = 0, fw = 0, fh = 0;
        var allAudio = probes.Count > 0;
        var mixed = false;
        for (var i = 0; i < probes.Count; i++)
        {
            var p = probes[i];
            if (p is null || p.Width <= 0 || p.Height <= 0) { allAudio = false; continue; }
            if (!p.HasAudio) allAudio = false;
            if (fw == 0) { fw = p.Width; fh = p.Height; }
            else if (p.Width != fw || p.Height != fh) mixed = true;
            if ((long)p.Width * p.Height > (long)w * h) { w = p.Width; h = p.Height; }
        }
        return w == 0 ? (FallbackWidth, FallbackHeight, false, false) : (w, h, allAudio, mixed);
    }

    /// <summary>
    /// 🎚️ 정규화 기준 프레임레이트 — 알려진 최대 FPS(상한 <see cref="MaxNormalizeFps"/>, 불명이면 <see cref="DefaultNormalizeFps"/>).
    /// Mixed = 알려진 FPS 가 0.01 이상 다르거나 비정사각 픽셀(SAR≠1:1) 컷 존재 → <c>-c copy</c> 생략하고 정규화 재인코딩.
    /// </summary>
    public static (double Fps, bool Mixed) PlanFrameRate(IReadOnlyList<StitchProbe?> probes)
    {
        double max = 0, first = 0;
        var mixed = false;
        for (var i = 0; i < probes.Count; i++)
        {
            if (probes[i] is not { } p) continue;
            if (p.NonSquareSar) mixed = true;
            if (!(p.Fps > 0) || double.IsInfinity(p.Fps)) continue;
            if (first == 0) first = p.Fps;
            else if (Math.Abs(p.Fps - first) >= 0.01) mixed = true;
            if (p.Fps > max) max = p.Fps;
        }
        return (max > 0 ? Math.Min(max, MaxNormalizeFps) : DefaultNormalizeFps, mixed);
    }

    /// <summary>합본 전 정규화 필요 여부 — 해상도 · FPS · SAR 중 하나라도 불일치.</summary>
    public static bool NeedsNormalization(IReadOnlyList<StitchProbe?> probes) => PlanTranscode(probes).Mixed || PlanFrameRate(probes).Mixed;

    /// <summary>ffprobe 유리수 프레임레이트(<c>30000/1001</c> · <c>30</c>) → double. 불명(<c>0/0</c>)·잘못된 값은 0.</summary>
    public static double ParseFrameRate(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return 0;
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        var slash = s.IndexOf('/');
        if (slash < 0) return double.TryParse(s, System.Globalization.NumberStyles.Float, inv, out var v) && v > 0 && v < 1000 ? v : 0;
        if (!double.TryParse(s.AsSpan(0, slash), System.Globalization.NumberStyles.Float, inv, out var num)
            || !double.TryParse(s.AsSpan(slash + 1), System.Globalization.NumberStyles.Float, inv, out var den) || den <= 0) return 0;
        var fps = num / den;
        return fps > 0 && fps < 1000 ? fps : 0;
    }

    private static string FormatFps(double fps)
        => (fps > 0 && !double.IsInfinity(fps) ? Math.Min(fps, MaxNormalizeFps) : DefaultNormalizeFps).ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// ffprobe <c>-show_entries stream=codec_type,width,height,sample_aspect_ratio,r_frame_rate -of csv=p=0</c> 출력 파싱 —
    /// 첫 video 해상도 · SAR(<c>a:b</c>, 1:1/0:1/N/A 는 정사각) · FPS(<c>a/b</c>) · audio 유무. 필드 순서와 무관(구분자로 식별).
    /// </summary>
    public static StitchProbe? ParseProbeOutput(string? stdout)
    {
        if (string.IsNullOrWhiteSpace(stdout)) return null;
        int w = 0, h = 0;
        var audio = false;
        double fps = 0;
        var nonSquare = false;
        foreach (var raw in stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var t = raw.Split(',', StringSplitOptions.TrimEntries);
            if (t[0] == "audio") audio = true;
            else if (t[0] == "video" && w == 0 && t.Length >= 3
                && int.TryParse(t[1], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var pw)
                && int.TryParse(t[2], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var ph)
                && pw > 0 && ph > 0)
            {
                w = pw; h = ph;
                for (var k = 3; k < t.Length; k++)
                {
                    var tok = t[k];
                    if (tok.Contains('/')) { if (fps == 0) fps = ParseFrameRate(tok); }
                    else if (tok.IndexOf(':') is var c and > 0
                        && int.TryParse(tok.AsSpan(0, c), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var sn)
                        && int.TryParse(tok.AsSpan(c + 1), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var sd)
                        && sn > 0 && sd > 0 && sn != sd) nonSquare = true;
                }
            }
        }
        return w == 0 ? null : new StitchProbe(w, h, audio, fps, nonSquare);
    }

    /// <summary>
    /// 멀티 샷 I2V 앵커 — 영상 마지막 프레임을 PNG 로 추출(<see cref="MultiDurationPlanner.BuildLastFrameArgs"/>).
    /// ffmpeg 부재·입력 누락·실패·빈 출력은 false(호출자는 T2V 폴백).
    /// </summary>
    public async Task<bool> ExtractLastFrameAsync(string videoPath, string pngPath, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(videoPath) || string.IsNullOrWhiteSpace(pngPath) || !File.Exists(videoPath)) return false;
        var ffmpeg = SafeResolve();
        if (ffmpeg is null) return false;
        try
        {
            var full = Path.GetFullPath(pngPath);
            var dir = Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var ok = await _run(ffmpeg, MultiDurationPlanner.BuildLastFrameArgs(Path.GetFullPath(videoPath), full), ct).ConfigureAwait(false);
            if (ok && !ct.IsCancellationRequested && File.Exists(full) && new FileInfo(full).Length > 0) return true;
            TryDeleteOutput(full, videoPath);   // 🧯 잘린/0바이트 PNG 가 다음 컷 I2V 앵커로 재사용되지 않게
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Program.Log("Stitch.LastFrame", ex);
            return false;
        }
    }

    // ── 📣 출판 키트 — 베스트 프레임 썸네일 ──

    /// <summary>썸네일 사이드카 접미(<c>{이름}.thumb.jpg</c>) — 갤러리 스캔에서 숨김 · 영상 삭제 시 동반 삭제.</summary>
    public const string ThumbSuffix = ".thumb.jpg";
    /// <summary>원자 기록용 임시 접미 — 실패/취소 시 삭제.</summary>
    public const string PartSuffix = ".part";
    /// <summary>thumbnail 필터 분석 프레임 수(≈ 30fps 에서 3초) — 짧은 클립은 EOF 에서 가용 프레임 중 선택.</summary>
    public const int ThumbnailAnalysisFrames = 90;
    /// <summary>썸네일 최대 긴 변(px) — 소셜 업로드 권장 범위 · 짝수 유지.</summary>
    public const int ThumbnailMaxEdge = 1280;

    /// <summary><c>{dir}\{이름}.thumb.jpg</c>.</summary>
    public static string ThumbPathFor(string videoPath) => Path.ChangeExtension(videoPath, null) + ThumbSuffix;

    private static readonly string ThumbScale = "scale='if(gt(iw,ih),min(" + ThumbnailMaxEdge.ToString(System.Globalization.CultureInfo.InvariantCulture) + ",iw),-2)':'if(gt(iw,ih),-2,min("
        + ThumbnailMaxEdge.ToString(System.Globalization.CultureInfo.InvariantCulture) + ",ih))'";

    /// <summary>
    /// 1차 — 선두 <see cref="ThumbnailAnalysisFrames"/> 프레임 중 대표(가장 평균에 가까운 = 블러·전환 프레임 회피) 1장.
    /// 출력이 <c>.part</c> 라 확장자 추론이 불가 → <c>-f image2 -c:v mjpeg -update 1</c> 명시.
    /// </summary>
    public static string[] BuildBestThumbnailArgs(string videoPath, string outputPath) =>
    [
        "-y", "-hide_banner", "-loglevel", "error",
        "-i", videoPath,
        "-vf", "thumbnail=" + ThumbnailAnalysisFrames.ToString(System.Globalization.CultureInfo.InvariantCulture) + "," + ThumbScale,
        "-frames:v", "1", "-an", "-q:v", "2", "-c:v", "mjpeg", "-f", "image2", "-update", "1", outputPath,
    ];

    /// <summary>
    /// 폴백 — 클립 중앙 1프레임. 길이 미상/0 이하면 시크 없이 첫 프레임(고정 초 시크가 1~3초 클립 끝을 넘어 빈 출력이 되는 문제 방지).
    /// </summary>
    public static string[] BuildMidFrameThumbnailArgs(string videoPath, string outputPath, double? durationSec)
    {
        var list = new List<string>(20) { "-y", "-hide_banner", "-loglevel", "error" };
        if (MidSeekSeconds(durationSec) is double s)
        {
            list.Add("-ss");
            list.Add(s.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture));
        }
        list.AddRange(new[] { "-i", videoPath, "-vf", ThumbScale, "-frames:v", "1", "-an", "-q:v", "2", "-c:v", "mjpeg", "-f", "image2", "-update", "1", outputPath });
        return list.ToArray();
    }

    /// <summary>중앙 시크 초 — 유한 양수 길이만(그 외 null = 시크 없음).</summary>
    public static double? MidSeekSeconds(double? durationSec)
        => durationSec is double d && double.IsFinite(d) && d > 0.2 ? Math.Round(d / 2, 3) : null;

    /// <summary>
    /// 📣 베스트 프레임 썸네일 — thumbnail 필터 → (빈/실패) 중앙 프레임 폴백 순으로 <c>{이름}.thumb.jpg.part</c> 에 기록 후 원자 교체.
    /// 실패 · 취소 · 예외 시 <c>.part</c> 삭제 · 기존 썸네일 보존. ffmpeg 부재 · 입력 없음 = null.
    /// </summary>
    public async Task<string?> ExtractBestThumbnailAsync(string videoPath, double? durationSec = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(videoPath) || !File.Exists(videoPath)) return null;
        var ffmpeg = SafeResolve();
        if (ffmpeg is null) return null;
        string target, part;
        try
        {
            var src = Path.GetFullPath(videoPath);
            target = ThumbPathFor(src);
            part = target + PartSuffix;
            if (string.Equals(target, src, StringComparison.OrdinalIgnoreCase)) return null;   // 이미 썸네일 파일
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
        try
        {
            var full = Path.GetFullPath(videoPath);
            if (!await TryThumbAsync(ffmpeg, BuildBestThumbnailArgs(full, part), part, ct).ConfigureAwait(false)
                && !await TryThumbAsync(ffmpeg, BuildMidFrameThumbnailArgs(full, part, durationSec), part, ct).ConfigureAwait(false))
            {
                TryDelete(part);
                return null;
            }
            File.Move(part, target, overwrite: true);
            return target;
        }
        catch (OperationCanceledException) { TryDelete(part); return null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Program.Log("Stitch.Thumbnail", ex);
            TryDelete(part);
            return null;
        }
    }

    private async Task<bool> TryThumbAsync(string ffmpeg, string[] args, string part, CancellationToken ct)
    {
        TryDelete(part);   // 이전 시도의 잔여물이 성공으로 오인되지 않게
        ct.ThrowIfCancellationRequested();
        var ok = await _run(ffmpeg, args, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return ok && File.Exists(part) && new FileInfo(part).Length > 0;
    }

    /// <summary>파트들을 단일 MP4 로 무손실 병합. ffmpeg 부재면 가상 병합 매니페스트.</summary>
    public Task<VideoStitchResult> StitchAsync(IReadOnlyList<string> parts, string outputPath, CancellationToken ct = default)
        => StitchCoreAsync(parts, outputPath, forceTranscode: false, ct);

    /// <param name="forceTranscode">true = 무손실 copy 생략(모션 선렌더 컷과 원본 컷의 인코더 파라미터가 달라 copy concat 이 깨질 수 있음) → 곧바로 정규화 재인코딩.</param>
    private async Task<VideoStitchResult> StitchCoreAsync(IReadOnlyList<string> parts, string outputPath, bool forceTranscode, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(parts);
        if (string.IsNullOrWhiteSpace(outputPath)) return new(false, false, null, 0, "출력 경로가 비어 있습니다.");
        if (parts.Count == 0) return new(false, false, null, 0, "합칠 컷이 없습니다.");
        for (var i = 0; i < parts.Count; i++)
            if (string.IsNullOrWhiteSpace(parts[i]) || !File.Exists(parts[i]))
                return new(false, false, null, parts.Count, "컷 파일 누락: " + parts[i]);

        var full = Path.GetFullPath(outputPath);
        var dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        var ffmpeg = SafeResolve();
        if (ffmpeg is null) return WriteVirtualManifest(parts, full);

        var list = SessionTemp(full + ".concat.txt");
        var count = parts.Count.ToString(System.Globalization.CultureInfo.InvariantCulture);
        try
        {
            var probes = new StitchProbe?[parts.Count];
            for (var i = 0; i < probes.Length; i++) probes[i] = await SafeProbeAsync(ffmpeg, parts[i], ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested) return new(false, false, null, parts.Count, "취소됨");
            var plan = PlanTranscode(probes);
            var rate = PlanFrameRate(probes);

            if (!forceTranscode && !plan.Mixed && !rate.Mixed)   // 해상도 · FPS · SAR 모두 일치할 때만 무손실 copy
            {
                File.WriteAllText(list, BuildConcatList(parts), new UTF8Encoding(false));
                var ok = await _run(ffmpeg, BuildConcatArgs(list, full), ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested) { TryDelete(full); return new(false, false, null, parts.Count, "취소됨"); }   // 중단된 부분 파일 제거
                if (ok && File.Exists(full) && new FileInfo(full).Length > 0)
                    return new(true, false, full, parts.Count, count + "컷 합본 완료");
                TryDelete(full);
            }

            // 해상도/FPS/SAR/코덱 불일치 — 최대 해상도 레터박스 + CFR 사전 정규화 재인코딩 폴백
            var re = await _run(ffmpeg, BuildTranscodeConcatArgs(parts, plan.Width, plan.Height, rate.Fps, plan.AllAudio, full), ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested) { TryDelete(full); return new(false, false, null, parts.Count, "취소됨"); }
            if (!re || !File.Exists(full) || new FileInfo(full).Length == 0)
            {
                TryDelete(full);   // 0바이트/부분 산출물이 갤러리·발행으로 새지 않게
                return new(false, false, null, parts.Count, "ffmpeg 합본 실패(스트림 복사·재인코딩 모두 실패).");
            }
            return new(true, false, full, parts.Count, count + "컷 합본 완료(해상도 통일 재인코딩 " + (plan.Width & ~1).ToString(System.Globalization.CultureInfo.InvariantCulture) + "x" + (plan.Height & ~1).ToString(System.Globalization.CultureInfo.InvariantCulture) + " · " + FormatFps(rate.Fps) + "fps)");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Program.Log("Stitch.Concat", ex);
            return new(false, false, null, parts.Count, "합본 실패: " + ex.Message);
        }
        finally { TryDelete(list); }
    }

    /// <summary>
    /// 컷 합본 + 대본 음성 믹싱 + 자막 — 합본(<see cref="StitchAsync"/>) 성공 후, 실제 합본이고 대본이 하나라도 있으면 컷별 TTS WAV 를
    /// 컷 길이에 맞춰 AAC 트랙으로 믹싱(원본 자리 교체 · 실패 시 무음 합본 유지), 합본 옆 <c>.srt</c> 기록(가상 병합 포함).
    /// </summary>
    public Task<VideoStitchResult> StitchCutsAsync(IReadOnlyList<StitchCut> cuts, string outputPath, ITtsSynthesisService? tts, SubtitleGeneratorService? subtitles, CancellationToken ct = default)
        => StitchCutsAsync(cuts, outputPath, tts, subtitles, null, ct);

    /// <summary>
    /// <see cref="StitchCutsAsync(IReadOnlyList{StitchCut}, string, ITtsSynthesisService?, SubtitleGeneratorService?, CancellationToken)"/> +
    /// 🎵 BGM 믹싱 — 나레이션 믹싱 후 BGM 을 합본 길이에 맞춰 루프/트림 · 1.0초 페이드 인 · 1.5초 페이드 아웃.
    /// BGM 누락/형식 오류/ffmpeg 실패는 BGM 없는 합본 유지(Ok 유지 · 메시지에 생략 사유).
    /// </summary>
    public Task<VideoStitchResult> StitchCutsAsync(IReadOnlyList<StitchCut> cuts, string outputPath, ITtsSynthesisService? tts, SubtitleGeneratorService? subtitles, StitchBgm? bgm, CancellationToken ct = default)
        => StitchCutsAsync(cuts, outputPath, tts, subtitles, bgm, burnSubtitles: false, ct);

    /// <summary>
    /// 📝 자동 자막 입히기 — <paramref name="burnSubtitles"/>=true 면 컷별 캡션(사용자 캡션 → 대본 → 지시어 제거 프롬프트 요약 · 한글 24자/라틴 42자 줄바꿈)으로
    /// 합본 옆 <c>.srt</c> 를 기록하고 나레이션·BGM 믹싱이 끝난 합본에 하단 중앙(반투명 검은 박스 + 흰 글씨 · 한글 폰트) 번인.
    /// 번인 실패는 자막 없는 합본 + <c>.srt</c> 유지(Ok 유지 · 메시지에 사유). 가상 병합은 <c>.srt</c> 만.
    /// </summary>
    public Task<VideoStitchResult> StitchCutsAsync(IReadOnlyList<StitchCut> cuts, string outputPath, ITtsSynthesisService? tts, SubtitleGeneratorService? subtitles, StitchBgm? bgm, bool burnSubtitles, CancellationToken ct = default)
        => StitchCutsAsync(cuts, outputPath, tts, subtitles, bgm, burnSubtitles, watermarkCrop: false, ct);

    /// <summary>
    /// ✂️ <paramref name="watermarkCrop"/>=true 면 합본 직후(나레이션·BGM·자막 번인 '이전') <see cref="StoryboardStitchService.WatermarkCropFilter"/>
    /// (좌상단 기준 105% 크롭 · 원본 크기)로 영상만 재인코딩 — 자막은 크롭 뒤에 입혀져 잘리지 않는다. 크롭 실패는 원본 합본 유지(Ok 유지 · 메시지에 사유).
    /// </summary>
    public Task<VideoStitchResult> StitchCutsAsync(IReadOnlyList<StitchCut> cuts, string outputPath, ITtsSynthesisService? tts, SubtitleGeneratorService? subtitles, StitchBgm? bgm, bool burnSubtitles, bool watermarkCrop, CancellationToken ct = default)
        => StitchCutsAsync(cuts, outputPath, tts, subtitles, bgm, burnSubtitles, watermarkCrop ? StoryboardStitchService.WatermarkCropFilter : null, ct);

    /// <summary>
    /// 🎬 <paramref name="videoFilter"/>(예: <see cref="StoryboardStitchService.BuildExtrasVideoFilter"/> — 워터마크 크롭 · 1080p · 색보정 · 페이드)를
    /// 합본 직후(나레이션·BGM·자막 번인 '이전') 영상에만 1회 재인코딩 적용. null/빈 값이면 생략. 실패는 원본 합본 유지(Ok 유지 · 메시지에 사유).
    /// </summary>
    public Task<VideoStitchResult> StitchCutsAsync(IReadOnlyList<StitchCut> cuts, string outputPath, ITtsSynthesisService? tts, SubtitleGeneratorService? subtitles, StitchBgm? bgm, bool burnSubtitles, string? videoFilter, CancellationToken ct = default)
        => StitchCutsAsync(cuts, outputPath, tts, subtitles, bgm, burnSubtitles, videoFilter, transitionSfx: null, ct);

    /// <summary>
    /// 🔊 <paramref name="transitionSfx"/>(예: <see cref="PromptFlowStudio.Services.AI.AudioSfxEngine.ResolveTransitionSfxAsync"/> — Openverse CC0/PDM 캐시 또는 로컬 Sfx)가 있으면
    /// 컷 전환 경계(ffprobe 실측 길이 누적)마다 효과음을 <c>adelay</c> 로 배치해 원본/나레이션 · BGM(−8dB 덕킹) · 효과음 3트랙을 마스터 리미터로 믹싱한다.
    /// 효과음 믹스 실패는 효과음 없는 종전 믹스로 폴백(Ok 유지 · 메시지에 사유).
    /// </summary>
    public async Task<VideoStitchResult> StitchCutsAsync(IReadOnlyList<StitchCut> cuts, string outputPath, ITtsSynthesisService? tts, SubtitleGeneratorService? subtitles, StitchBgm? bgm, bool burnSubtitles, string? videoFilter,
                                                         PromptFlowStudio.Services.AI.TransitionSfxClip? transitionSfx, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(cuts);
        SweepStaleIntermediates(outputPath);   // 🧯 강제 종료로 남은 .mux/.bgm/.sub/.crop 임시본 정리
        // 🧪 원자적 샌드박스 — TS 세그먼트 · concat 목록 · 중간 오디오 믹스는 전용 세션 디렉터리에서만 만들고, 완성본만 합본 자리로 이동(같은 볼륨 rename).
        //    성공·실패·취소·예외 어느 경로로 끝나든 아래 finally 가 세션을 통째로 지운다.
        var session = TryCreateSessionDir(outputPath);
        s_sessionDir.Value = session;
        try { return await StitchCutsInSessionAsync(cuts, outputPath, tts, subtitles, bgm, burnSubtitles, videoFilter, transitionSfx, ct).ConfigureAwait(false); }
        finally
        {
            s_sessionDir.Value = null;
            DeleteSessionDir(session);
            if (session is null && CutSourceAudio is { Count: > 0 }) TryDeleteClipBed(outputPath);   // 세션 밖 폴백 위치의 원본 오디오 베드
        }
    }

    private async Task<VideoStitchResult> StitchCutsInSessionAsync(IReadOnlyList<StitchCut> cuts, string outputPath, ITtsSynthesisService? tts, SubtitleGeneratorService? subtitles, StitchBgm? bgm, bool burnSubtitles, string? videoFilter,
                                                                   PromptFlowStudio.Services.AI.TransitionSfxClip? transitionSfx, CancellationToken ct)
    {
        _bgmAudioRestored = false;
        _lastVideoEncode = null;   // 🏁 이번 합본의 마지막 본편 인코딩 설정(무손실 아웃트로 클립 기준) — 번인 · 그레인 · 마스터 필터 패스가 채운다
        // ⚡ 하이브리드 합본 — 모션/휩 팬 컷만 표준 규격으로 렌더, 표준 컷은 직통 복사. 미적용/실패(Result null)면 아래 종전 경로.
        var hybrid = await TryHybridStitchAsync(cuts, outputPath, ct).ConfigureAwait(false);
        VideoStitchResult r;
        MotionPass motion;
        if (hybrid.Result is { } hr)
        {
            r = hr;
            motion = new MotionPass(hybrid.Motion, hybrid.Skipped, null);
        }
        else
        {
            var parts = new string[cuts.Count];
            for (var i = 0; i < parts.Length; i++) parts[i] = cuts[i].VideoPath;
            // 🎥 컷별 카메라 모션 프리셋(zoompan) 선렌더 — 지정 컷만 임시본으로 교체, 실패 컷은 원본 유지. 임시본은 합본 직후 정리.
            motion = await ApplyCutMotionsAsync(cuts, parts, outputPath, ct).ConfigureAwait(false);
            try { r = await StitchCoreAsync(parts, outputPath, forceTranscode: motion.Applied > 0, ct).ConfigureAwait(false); }
            finally { if (motion.Temps is not null) for (var i = 0; i < motion.Temps.Count; i++) TryDelete(motion.Temps[i]); }
        }
        if (!r.Ok || ct.IsCancellationRequested) return r;

        // ⏱ ffprobe 실측 컷 길이 → 자막 타임코드 · 나레이션 · BGM 페이드 아웃(끝 1.5초)을 실제 클립 경계에 정렬(측정 실패 컷은 계획 길이 유지)
        var synced = 0;
        if (hybrid.Result is not null && hybrid.Cuts is not null) { cuts = hybrid.Cuts; synced = hybrid.Synced; }   // 하이브리드는 이미 실측 + 휩 팬 겹침 보정
        else if (!r.IsVirtual)
        {
            (cuts, synced) = await MeasureCutDurationsAsync(cuts, ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested) return r with { Ok = false, Message = "취소됨" };
        }

        // 📝 자막 문구 확정(고유명사 사전 치환 + 한국어 의미 단위 2줄 줄바꿈 — 100% 로컬) → SRT · 번인 · BGM 덕킹 구간이 같은 문구를 공유
        var subCuts = subtitles is not null || burnSubtitles ? (SubtitlePostProcessorOverride ?? SubtitlePostProcessor.Shared).Apply(BuildSubtitleCuts(cuts, burnSubtitles)) : null;
        // 💬 모션 자막 — 어절 단위 균형 2줄(외톨이 줄 방지). 번인 직전에 같은 문구로 ASS(페이드인 · 슬라이드업)를 만든다. OFF 면 종전과 동일.
        if (KineticCaptions && subCuts is not null) subCuts = BalanceCaptionCuts(subCuts);
        // 💬 48차 — 표시용 타임라인(자막 호흡 · SRT/ASS 전용). 덕킹 구간은 아래에서 컷 단위 subCuts 그대로(오디오 무변경). 호흡 0 = 같은 참조(종전).
        var shownSubs = subCuts is null ? null : ApplyCaptionBreath(subCuts, CaptionBreathSec);

        var cropped = false;
        var wantFilter = !string.IsNullOrWhiteSpace(videoFilter);
        // ⚡ 단일 패스 마스터링 — 마스터 필터와 자막 번인이 둘 다 걸리면 `-vf "마스터 필터,subtitles=…"` 한 번의 인코딩으로 끝낸다
        //    (종전: 합본 전체를 두 번 연달아 재인코딩). 자막은 종전과 같이 마스터 필터 '뒤' 해상도에 그려진다. 실패하면 아래 종전 2패스가 그대로 돈다.
        string? srt = null;
        bool srtWritten = false, burned = false, singlePass = false, kineticBurned = false;
        if (SinglePassMastering && wantFilter && burnSubtitles && !r.IsVirtual && r.OutputPath is not null)
        {
            var srtPath = SubtitleGeneratorService.SrtPathFor(Path.GetFullPath(outputPath));
            srt = (subtitles ?? new SubtitleGeneratorService()).WriteSrt(shownSubs ?? BuildSubtitleCuts(cuts, burnSubtitles), srtPath);
            if (srt is null) TryDelete(srtPath);   // 🧹 이번 합본에 자막이 없으면 이전 실행의 낡은 .srt 가 새 영상과 함께 발행되지 않게
            srtWritten = true;
            if (srt is not null)
            {
                var master = BuildMasteringVideoFilter(videoFilter, await IsTurboUpscaleAsync(r.OutputPath, videoFilter, ct).ConfigureAwait(false));
                var ass = KineticCaptions && shownSubs is not null ? WriteKineticAss(shownSubs, outputPath) : null;   // 💬 실패 = null → SRT
                try { singlePass = cropped = burned = await ApplyFilterAndBurnAsync(r.OutputPath, master, ass ?? srt, ct).ConfigureAwait(false); }
                finally { if (ass is not null) TryDelete(ass); }
                kineticBurned = burned && ass is not null;
                if (ct.IsCancellationRequested) return r with { Ok = false, Message = "취소됨" };
            }
        }
        if (wantFilter && !cropped && !r.IsVirtual && r.OutputPath is not null)
        {
            cropped = await ApplyVideoFilterAsync(r.OutputPath, BuildMasteringVideoFilter(videoFilter, await IsTurboUpscaleAsync(r.OutputPath, videoFilter, ct).ConfigureAwait(false)), ct).ConfigureAwait(false);   // 🌈 gradfun 밴딩 제거 + 🔬 cas 적응형 선명화 결합
            if (ct.IsCancellationRequested) return r with { Ok = false, Message = "취소됨" };
        }

        var muxed = false;
        if (!r.IsVirtual && tts is not null && r.OutputPath is not null && HasAnyScript(cuts))
            muxed = await MuxNarrationAsync(r.OutputPath, cuts, tts, ct).ConfigureAwait(false);
        if (ct.IsCancellationRequested) return r with { Ok = false, Message = "취소됨" };

        // 🎚 자막/나레이션 활성 구간 → BGM −8dB 덕킹(어택/릴리즈 0.15초)
        var duck = bgm is not null ? BuildDuckWindows(cuts, muxed, subCuts) : [];

        // 🎙 영상 컷 원본 오디오 베드 — 소리가 있는 컷의 원본 오디오를 실측 타임라인 위치에 배치(컷 클립은 무음 표준 그대로). 그 구간은 BGM 덕킹에 합류.
        string? clipBed = null;
        var clipWanted = !r.IsVirtual && r.OutputPath is not null && CutSourceAudio is { Count: > 0 };
        var clipCount = 0;
        if (clipWanted)
        {
            (clipBed, var placed) = await BuildClipAudioBedAsync(cuts, r.OutputPath!, TotalDurationOf(cuts), ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested) return r with { Ok = false, Message = "취소됨" };
            clipCount = placed.Length;
            if (clipBed is not null && bgm is not null) duck = MergeDuckWindows(duck, placed);
        }
        var clipMixed = false;

        // 🔊 컷 전환 효과음 배치 계획 — 경계 = 실측(싱크 · 휩 팬 보정 후) 컷 길이 누적
        var sfxPlan = !r.IsVirtual && r.OutputPath is not null ? await BuildTransitionSfxPlanAsync(transitionSfx, cuts, ct).ConfigureAwait(false) : null;
        if (ct.IsCancellationRequested) return r with { Ok = false, Message = "취소됨" };
        var sfxMixed = false;

        // 🏁 아웃트로 ON + BGM → BGM 은 아웃트로 덧붙임 '이후' 본편+1.5초 전체에 믹싱(아웃트로 끝까지 이어지고 마지막 1.5초 afade=t=out).
        var outro = !r.IsVirtual && r.OutputPath is not null ? SafeBrandOutro() : null;
        // 🎚 42차 — 마지막 컷이 덕킹 중이면 아웃트로 1.5초도 같은 덕킹으로 잇는다(풀리면 BGM 이 +8dB 로 솟아 TP+게인 > −1 → 2패스 loudnorm 이 동적 모드로 떨어진다).
        if (outro is not null) duck = ExtendDuckOverOutro(duck, TotalDurationOf(cuts), BrandOutro.DurationSec);
        var bgmMixed = false;
        string? bgmSkip = null;
        Task<(string? AudioPath, bool Mastered)>? bgmAudioTask = null;
        if (bgm is not null && !r.IsVirtual && r.OutputPath is not null)
        {
            bgmSkip = StitchBgm.Validate(bgm.Path);
            // ⚡ 무음 합본 + 자막 번인 예정 → BGM 오디오 마스터를 번인과 동시에(번인 뒤 무손실 먹스). 오디오 유무 불명 · 다른 트랙이 섞이면 종전 직렬.
            // ⚡ 19차 — 아웃트로 ON 도 같은 조건이면 계획 길이(본편 + 1.5초)로 미리 만든다 → 아웃트로 뒤 실측 길이가 허용오차 안일 때만 먹스(아니면 종전 직렬).
            if (bgmSkip is null && (outro is null || ParallelOutroAudio) && ParallelAudioMastering && sfxPlan is null && clipBed is null && !muxed && burnSubtitles && !burned
                && SafeResolve() is { } pf && (await SafeProbeAsync(pf, r.OutputPath, ct).ConfigureAwait(false)) is { HasAudio: false })
                bgmAudioTask = RenderBgmAudioAsync(r.OutputPath, bgm, TotalDurationOf(cuts) + (outro is null ? 0 : BrandOutro.DurationSec), duck, ct);
            if (ct.IsCancellationRequested) return r with { Ok = false, Message = "취소됨" };
            if (bgmSkip is null && outro is null && bgmAudioTask is null)
            {
                if (sfxPlan is not null) bgmMixed = sfxMixed = await MixMasterWithSfxAsync(r.OutputPath, bgm, sfxPlan, TotalDurationOf(cuts), muxed, duck, ct, clipBed).ConfigureAwait(false);
                if (ct.IsCancellationRequested) return r with { Ok = false, Message = "취소됨" };
                if (!bgmMixed) bgmMixed = await MixBgmAsync(r.OutputPath, bgm, TotalDurationOf(cuts), muxed, duck, ct, clipBed).ConfigureAwait(false);   // 효과음 믹스 실패/없음 → 종전 BGM 믹스
                if (ct.IsCancellationRequested) return r with { Ok = false, Message = "취소됨" };
                if (!bgmMixed) bgmSkip = "ffmpeg BGM 믹싱 실패";
                clipMixed = bgmMixed && clipBed is not null;
            }
        }
        // 🔊 BGM 이 없거나 쓸 수 없으면 효과음만 원본 오디오에 얹는다(아웃트로 + 유효 BGM 조합은 아웃트로 덧붙임 뒤 BGM 과 함께).
        var sfxWithOutroBgm = bgm is not null && bgmSkip is null && outro is not null;
        if (sfxPlan is not null && !sfxMixed && !sfxWithOutroBgm && r.OutputPath is not null && !(bgm is not null && bgmSkip is null && outro is null))   // 방금 실패한 효과음 믹스는 재시도하지 않음
        {
            sfxMixed = await MixMasterWithSfxAsync(r.OutputPath, null, sfxPlan, TotalDurationOf(cuts), muxed || bgmMixed, null, ct, clipMixed ? null : clipBed).ConfigureAwait(false);
            if (ct.IsCancellationRequested) return r with { Ok = false, Message = "취소됨" };
            if (sfxMixed && clipBed is not null) clipMixed = true;
        }
        // 🎙 BGM · 효과음 믹스에 실리지 못한 원본 오디오(둘 다 없음 · 믹스 실패) → 원본 오디오 단독 마스터(−14 LUFS). 아웃트로 + 유효 BGM 조합은 아웃트로 뒤에서 함께.
        if (clipBed is not null && !clipMixed && !sfxWithOutroBgm && r.OutputPath is not null)
        {
            clipMixed = await MixClipAudioOnlyAsync(r.OutputPath, clipBed, TotalDurationOf(cuts), muxed || bgmMixed || sfxMixed, ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested) return r with { Ok = false, Message = "취소됨" };
        }

        if (!srtWritten && (subtitles is not null || burnSubtitles))
        {
            var srtPath = SubtitleGeneratorService.SrtPathFor(Path.GetFullPath(outputPath));
            srt = (subtitles ?? new SubtitleGeneratorService()).WriteSrt(shownSubs ?? BuildSubtitleCuts(cuts, burnSubtitles), srtPath);
            if (srt is null) TryDelete(srtPath);   // 🧹 이번 합본에 자막이 없으면 이전 실행의 낡은 .srt 가 새 영상과 함께 발행되지 않게
        }
        string? burnSkip = null;
        if (burnSubtitles && !burned)   // 단일 패스에서 이미 번인됐으면 건너뜀
        {
            if (srt is null) burnSkip = "자막 문구 없음";
            else if (r.IsVirtual || r.OutputPath is null) burnSkip = "ffmpeg 부재 — .srt 만 기록";
            else
            {
                var ass = KineticCaptions && shownSubs is not null ? WriteKineticAss(shownSubs, outputPath) : null;   // 💬 모션 자막 ASS(실패 = null → SRT)
                if (ass is not null)
                {
                    try { burned = kineticBurned = await BurnSubtitlesAsync(r.OutputPath, ass, ct).ConfigureAwait(false); }
                    finally { TryDelete(ass); }
                    if (ct.IsCancellationRequested) return r with { Ok = false, Message = "취소됨" };
                }
                if (!burned) burned = await BurnSubtitlesAsync(r.OutputPath, srt, ct).ConfigureAwait(false);   // 종전 고정 자막(모션 자막 실패 시 폴백)
                if (ct.IsCancellationRequested) return r with { Ok = false, Message = "취소됨" };
                if (!burned) burnSkip = "ffmpeg 자막 번인 실패";
            }
        }
        // 🎞 번인 패스로 미룬 선행 필터(그레인)가 번인 없이 끝났으면 그 필터만 1회 재인코딩(질감 유실 방지 · 실패 = 원본 유지)
        if (!burned && !string.IsNullOrWhiteSpace(BurnPreFilter) && !r.IsVirtual && r.OutputPath is not null)
        {
            await ApplyVideoFilterAsync(r.OutputPath, BurnPreFilter, ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested) return r with { Ok = false, Message = "취소됨" };
        }
        // ⚡ 번인과 동시에 만든 BGM 오디오 → 무손실 먹스. 실패하면 종전 직렬 믹스(덕킹 · 리미터 · 레거시 폴백 전부 포함)로 한 번 더.
        if (bgmAudioTask is not null && outro is null && r.OutputPath is not null)
        {
            var (audio, mastered) = await bgmAudioTask.ConfigureAwait(false);
            if (ct.IsCancellationRequested) { if (audio is not null) TryDelete(audio); return r with { Ok = false, Message = "취소됨" }; }
            bgmMixed = audio is not null && await MuxBgmAudioAsync(r.OutputPath, audio, TotalDurationOf(cuts), ct).ConfigureAwait(false);
            _lastBgmMastered = bgmMixed && mastered;
            NoteBgmAudioMuxed(bgmMixed);
            if (ct.IsCancellationRequested) return r with { Ok = false, Message = "취소됨" };
            if (!bgmMixed) bgmMixed = await MixBgmAsync(r.OutputPath, bgm!, TotalDurationOf(cuts), muxed, duck, ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested) return r with { Ok = false, Message = "취소됨" };
            bgmSkip = bgmMixed ? null : "ffmpeg BGM 믹싱 실패";
        }
        // 🏁 선택형 브랜드 엔딩 아웃트로(1.5초 다크 네이비 카드) — 자막 번인 '이후' 마지막 컷 뒤에 덧붙임. 실패는 원본 유지.
        var appended = false;
        var outroOutcome = BrandOutroOutcome.Failed;
        var outroTimeout = OutroTimeout ?? DefaultOutroTimeout(TotalDurationOf(cuts));
        if (outro is not null && r.OutputPath is not null)
        {
            // 🏁 24차 — 무손실 경로: 이 합본이 본편을 마지막으로 직접 인코딩했고(설정을 안다) 결합 프로브가 있으면 단독 클립(♻ 캐시)을 stream copy 로 붙인다.
            //    병렬 BGM 오디오가 준비돼 있으면 같은 ffmpeg 실행에서 먹스까지(아웃트로 결합 + BGM 먹스 = 프로세스 1회 · 본편 재인코딩 0회).
            //    불일치 · 실패 = 본편 유지(아웃트로 누락). 조건 밖(주입 실행기 · 본편 인코딩 없음)은 종전 concat 재인코딩.
            if (LosslessOutro && _lastVideoEncode is { } lastEncode && EffectiveJoinProber is not null)
            {
                // ⚡ 26차 — 병렬 BGM 오디오를 여기서 먼저 기다리지 않는다: 본편 결합 프로브 · 아웃트로 클립 준비(렌더/캐시 복원 · 규격 비교)는 오디오가 필요 없으므로
                //    오디오 마스터 꼬리와 겹치고, 결합 직전에만 오디오를 기다린다(실측: 오디오가 번인보다 ≈0.6초 늦게 끝난다 → 그만큼 직렬 대기 제거).
                var joinAudioTask = bgmAudioTask;
                bgmAudioTask = null;   // 여기서 소비 — 아래 종전 먹스 분기는 건너뛴다
                var join = await AppendBrandOutroLosslessAsync(r.OutputPath, outro, lastEncode, bgm is not null && bgmSkip is null ? joinAudioTask : null,
                    TotalDurationOf(cuts) + BrandOutro.DurationSec, outroTimeout, ct).ConfigureAwait(false);
                string? joinAudio = null;
                var joinMastered = false;
                // 결합에서 이미 기다렸거나(완료), 준비 단계 실패 · 취소로 아직 도는 중 — 끝까지 기다려 임시 파일을 정리한다(세션 폴더 삭제 전에 쓰기 종료)
                if (joinAudioTask is not null) (joinAudio, joinMastered) = await joinAudioTask.ConfigureAwait(false);
                if (joinAudio is not null) TryDelete(joinAudio);   // 먹스됐든 아니든 오디오 임시 파일 정리(안 됐으면 아래 종전 직렬 믹스)
                if (ct.IsCancellationRequested) return r with { Ok = false, Message = "취소됨" };
                outroOutcome = join.Outcome;
                if (join.AudioMuxed) { bgmMixed = true; _lastBgmMastered = joinMastered; NoteBgmAudioMuxed(true); }
            }
            else outroOutcome = await AppendBrandOutroAsync(r.OutputPath, outro, muxed || clipMixed, outroTimeout, ct).ConfigureAwait(false);
            appended = outroOutcome == BrandOutroOutcome.Appended;
            if (ct.IsCancellationRequested) return r with { Ok = false, Message = "취소됨" };
            if (bgm is not null && bgmSkip is null && !bgmMixed)
            {
                var total = TotalDurationOf(cuts) + (appended ? BrandOutro.DurationSec : 0);
                // ⏱ 아웃트로 덧붙임 후 실측 길이(ffprobe)로 atrim·afade=t=out 을 실제 파일 끝(본편+1.5초)에 정렬 — 측정 실패/이상치는 계획 길이 유지.
                if (appended) total = await MeasureFinalDurationAsync(r.OutputPath, total, ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested) return r with { Ok = false, Message = "취소됨" };
                // ⚡ 19차 — 번인·아웃트로와 동시에 만든 BGM 오디오(계획 = 본편 + 1.5초): 아웃트로가 붙고 실측 길이가 계획과 허용오차 안이면 무손실 먹스.
                //    아웃트로 실패 · 길이 어긋남 · 오디오 실패 = 버리고 아래 종전 직렬 믹스(실측 길이 정렬 · 덕킹 · 리미터 · 폴백 전부)
                if (bgmAudioTask is not null)
                {
                    var (audio, mastered) = await bgmAudioTask.ConfigureAwait(false);
                    var planned = TotalDurationOf(cuts) + BrandOutro.DurationSec;
                    if (audio is not null && appended && Math.Abs(total - planned) <= ParallelOutroAudioToleranceSec && !ct.IsCancellationRequested)
                    {
                        bgmMixed = await MuxBgmAudioAsync(r.OutputPath, audio, total, ct).ConfigureAwait(false);   // 성공 · 실패 모두 오디오 임시 파일 정리
                        _lastBgmMastered = bgmMixed && mastered;
                        NoteBgmAudioMuxed(bgmMixed);
                    }
                    else if (audio is not null) TryDelete(audio);
                    if (ct.IsCancellationRequested) return r with { Ok = false, Message = "취소됨" };
                }
                var bedLate = clipMixed ? null : clipBed;
                if (sfxPlan is not null) bgmMixed = sfxMixed = await MixMasterWithSfxAsync(r.OutputPath, bgm, sfxPlan, total, muxed, duck, ct, bedLate).ConfigureAwait(false);
                if (ct.IsCancellationRequested) return r with { Ok = false, Message = "취소됨" };
                if (!bgmMixed) bgmMixed = await MixBgmAsync(r.OutputPath, bgm, total, muxed, duck, ct, bedLate).ConfigureAwait(false);
                if (ct.IsCancellationRequested) return r with { Ok = false, Message = "취소됨" };
                if (!bgmMixed) bgmSkip = "ffmpeg BGM 믹싱 실패";
                if (bgmMixed && bedLate is not null) clipMixed = true;
                // 아웃트로 뒤 BGM 믹스까지 실패 → 원본 오디오만이라도 살린다
                if (clipBed is not null && !clipMixed)
                {
                    clipMixed = await MixClipAudioOnlyAsync(r.OutputPath, clipBed, total, muxed, ct).ConfigureAwait(false);
                    if (ct.IsCancellationRequested) return r with { Ok = false, Message = "취소됨" };
                }
            }
        }

        var msg = r.Message;
        if (cropped) msg += videoFilter!.Contains("scale=1920:1080", StringComparison.Ordinal) ? " · 🎬 시네마틱 마스터(1080p)" : "";
        if (cropped && videoFilter!.Contains(StoryboardStitchService.WatermarkCropFilter, StringComparison.Ordinal)) msg += " · ✂️ 워터마크 크롭 105%";
        else if (!cropped && wantFilter && !r.IsVirtual) msg += " · 마스터 필터 생략(ffmpeg 재인코딩 실패)";
        if (motion.Applied > 0) msg += " · 🎥 카메라 모션 " + motion.Applied.ToString(System.Globalization.CultureInfo.InvariantCulture) + "컷";
        if (motion.Skipped > 0) msg += " · 카메라 모션 생략 " + motion.Skipped.ToString(System.Globalization.CultureInfo.InvariantCulture) + "컷(원본 유지)";
        if (hybrid.Result is not null && hybrid.Whips > 0) msg += " · 🌀 휩 팬 전환 " + hybrid.Whips.ToString(System.Globalization.CultureInfo.InvariantCulture) + "곳";
        if (sfxMixed) msg += " · 🔊 전환 효과음 " + sfxPlan!.BoundariesSec.Length.ToString(System.Globalization.CultureInfo.InvariantCulture) + "곳" + (sfxPlan.Credit is not null ? "(Openverse " + sfxPlan.Credit.License.ToUpperInvariant() + ")" : "");
        else if (transitionSfx is not null && !r.IsVirtual) msg += sfxPlan is null ? " · 전환 효과음 생략(넣을 경계 없음)" : " · 전환 효과음 생략(ffmpeg 믹싱 실패)";
        if (muxed) msg += " · 대본 음성 믹싱(AAC)";
        if (clipMixed) msg += " · 🎙 영상 원본 오디오 " + clipCount.ToString(System.Globalization.CultureInfo.InvariantCulture) + "컷 유지(4트랙 마스터 −14 LUFS)";
        else if (clipWanted) msg += " · 영상 원본 오디오 생략(ffmpeg 믹싱 실패)";
        if (bgmMixed) msg += " · BGM 믹싱(" + StitchBgm.ClampVolume(bgm!.VolumePct).ToString(System.Globalization.CultureInfo.InvariantCulture) + "%)";
        else if (bgmSkip is not null) msg += " · BGM 생략(" + bgmSkip + ")";
        if (bgmMixed && _lastBgmMastered) msg += duck.Length > 0 ? " · 🎚 BGM 덕킹 −8dB + 리미터" : " · 🎚 마스터 리미터";
        if (burned) msg += (singlePass ? " · 📝 자막 번인(⚡ 마스터 필터와 단일 패스)" : " · 📝 자막 번인") + (kineticBurned ? " · 💬 모션 자막" : "");
        else if (burnSkip is not null) msg += " · 자막 번인 생략(" + burnSkip + ")";
        if (srt is not null) msg += " · 자막 " + Path.GetFileName(srt);
        if (synced > 0) msg += " · ⏱ ffprobe 싱크 보정 " + synced.ToString(System.Globalization.CultureInfo.InvariantCulture) + "컷";

        if (outro is not null) msg += OutroMessageOf(outroOutcome, bgmMixed, outroTimeout);
        return r with { Message = msg, SubtitlePath = srt, AudioMuxed = muxed, BgmMixed = bgmMixed, SubtitlesBurned = burned, SfxMixed = sfxMixed, OutroAppended = appended, ClipAudioMixed = clipMixed };
    }

    /// <summary>컷 실제 재생 시간 측정기(초) — null/0 이하 = 측정 실패.</summary>
    public delegate Task<double?> FfmpegDurationProber(string ffmpegExe, string videoPath, CancellationToken ct);

    /// <summary>
    /// ⏱ 컷 길이 측정기. null 이면 기본 실행기일 때만 ffprobe <c>format=duration</c>(주입 실행기 = 측정 생략 · 계획 길이 사용).
    /// </summary>
    public FfmpegDurationProber? DurationProber { get; init; }

    /// <summary>계획 길이와 실측이 이 값(초) 이상 다를 때만 보정.</summary>
    public const double DurationSyncToleranceSec = 0.01;

    /// <summary>
    /// 실측 길이 반영 — <paramref name="measured"/>[i] 가 유한 양수이고 계획과 <see cref="DurationSyncToleranceSec"/> 이상 다르면 교체.
    /// 반환 = (보정된 컷 목록, 보정 컷 수). 측정 실패 컷은 계획 길이 유지.
    /// </summary>
    public static (IReadOnlyList<StitchCut> Cuts, int Synced) ApplyMeasuredDurations(IReadOnlyList<StitchCut> cuts, IReadOnlyList<double?> measured)
    {
        ArgumentNullException.ThrowIfNull(cuts);
        ArgumentNullException.ThrowIfNull(measured);
        StitchCut[]? copy = null;
        var n = 0;
        for (var i = 0; i < cuts.Count && i < measured.Count; i++)
        {
            if (measured[i] is not double d || !(d > 0) || !double.IsFinite(d)) continue;
            if (Math.Abs(d - cuts[i].DurationSec) < DurationSyncToleranceSec) continue;
            if (copy is null) { copy = new StitchCut[cuts.Count]; for (var k = 0; k < copy.Length; k++) copy[k] = cuts[k]; }
            copy[i] = cuts[i] with { DurationSec = d };
            n++;
        }
        return (copy ?? cuts, n);
    }

    private async Task<(IReadOnlyList<StitchCut>, int)> MeasureCutDurationsAsync(IReadOnlyList<StitchCut> cuts, CancellationToken ct)
    {
        if (TrustedCuts is not null) return (cuts, 0);   // ⚡ 호출자가 직접 만든 표준 클립 — 길이는 프레임 수로 이미 정확(ffprobe 생략)
        var prober = DurationProber ?? (_defaultRunner ? DefaultDurationProbeAsync : null);
        if (prober is null || cuts.Count == 0) return (cuts, 0);
        var ffmpeg = SafeResolve();
        if (ffmpeg is null) return (cuts, 0);
        var measured = new double?[cuts.Count];
        for (var i = 0; i < measured.Length; i++)
        {
            try { measured[i] = await prober(ffmpeg, cuts[i].VideoPath, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return (cuts, 0); }
            catch (Exception ex) { Program.Log("Stitch.DurationProbe", ex); measured[i] = null; }
        }
        return ApplyMeasuredDurations(cuts, measured);
    }

    /// <summary>실측 최종 길이를 채택하는 계획 대비 허용 편차(초) — 이보다 크게 어긋나면 측정 이상으로 보고 계획 길이 유지.</summary>
    public const double FinalDurationMaxDriftSec = 2.0;

    /// <summary>
    /// ⏱ 아웃트로 덧붙임 후 합본 실측 길이 — 측정기 부재·실패·취소·이상치(계획 대비 <see cref="FinalDurationMaxDriftSec"/> 초과)는 <paramref name="plannedSec"/>.
    /// </summary>
    private async Task<double> MeasureFinalDurationAsync(string videoPath, double plannedSec, CancellationToken ct)
    {
        var prober = DurationProber ?? (_defaultRunner ? DefaultDurationProbeAsync : null);
        var ffmpeg = prober is null ? null : SafeResolve();
        if (prober is null || ffmpeg is null) return plannedSec;
        try
        {
            var m = await prober(ffmpeg, videoPath, ct).ConfigureAwait(false);
            return m is { } d && d > 0 && double.IsFinite(d) && Math.Abs(d - plannedSec) <= FinalDurationMaxDriftSec ? d : plannedSec;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return plannedSec; }
        catch (Exception ex) { Program.Log("Stitch.FinalDurationProbe", ex); return plannedSec; }
    }

    /// <summary>ffmpeg 옆 ffprobe(없으면 PATH) <c>-show_entries format=duration</c> — 실패는 null.</summary>
    /// <remarks>🗂 <see cref="MediaProbeCache"/> 통합 프로브 결과의 <c>format.duration</c> — 해상도 프로브와 같은 1회 호출을 공유.</remarks>
    private static async Task<double?> DefaultDurationProbeAsync(string ffmpeg, string video, CancellationToken ct)
        => (await MediaProbeCache.Shared.GetAsync(ffmpeg, video, ct).ConfigureAwait(false))?.DurationSec;

    /// <summary>
    /// 합본 컷 → SRT 자막 컷. 길이는 <see cref="TotalDurationOf"/> 와 같은 규칙(0 이하/NaN 컷 = <see cref="MultiDurationPlanner.ShotSeconds"/>)으로
    /// 실제 영상 구간과 타임코드 정렬. <paramref name="auto"/>=false 면 대본만(기존 동작), true 면 캡션 → 대본 → 프롬프트 요약 + 줄바꿈.
    /// </summary>
    public static SubtitleCut[] BuildSubtitleCuts(IReadOnlyList<StitchCut> cuts, bool auto)
    {
        ArgumentNullException.ThrowIfNull(cuts);
        var r = new SubtitleCut[cuts.Count];
        for (var i = 0; i < r.Length; i++)
        {
            var c = cuts[i];
            var d = c.DurationSec > 0 && double.IsFinite(c.DurationSec) ? c.DurationSec : MultiDurationPlanner.ShotSeconds;
            r[i] = new SubtitleCut(d, auto ? MultiCutSubtitles.ResolveCaption(c.Caption, c.Script, c.Prompt) : c.Script);
        }
        return r;
    }

    /// <summary>자막 번인 임시 산출물 접미사(합본 옆, 성공 시 원본 자리로 이동).</summary>
    public const string SubtitleTempSuffix = ".sub.mp4";
    /// <summary>나레이션 믹싱 임시 산출물 접미사.</summary>
    public const string MuxTempSuffix = ".mux.mp4";
    /// <summary>번인 기본 한글 폰트 패밀리.</summary>
    public const string DefaultSubtitleFont = "Malgun Gothic";

    /// <summary>
    /// libass <c>force_style</c> — 시네마틱 가독성 표준: 하단 중앙(<c>Alignment=2</c>) · 흰 글씨 · 반투명 다크 백드롭
    /// (<c>BorderStyle=3</c> 박스 · <c>BackColour=&amp;H73000000</c> ≈ 55% 불투명 · <c>Outline=6</c> 박스 여백) · <c>MarginV=68</c>(하단 UI/크롭 안전 여백).
    /// 밝은 배경(하늘·흰 벽)에서도 자막 대비 확보.
    /// </summary>
    public static string BuildSubtitleForceStyle(string fontFamily)
        => "FontName=" + SanitizeStyleValue(fontFamily) + ",FontSize=16,Bold=0,PrimaryColour=&H00FFFFFF,OutlineColour=&H73000000,BackColour=&H73000000,"
         + "BorderStyle=3,Outline=6,Shadow=0,Alignment=2,MarginV=68,WrapStyle=0";

    // 스타일 값에는 ASS 구분자(, : ' \ =)가 들어가면 안 됨.
    private static string SanitizeStyleValue(string v)
    {
        var sb = new StringBuilder(v.Length);
        foreach (var ch in v) if (ch is not (',' or ':' or '\'' or '\\' or '=' or ';' or '[' or ']')) sb.Append(ch);
        var s = sb.ToString().Trim();
        return s.Length == 0 ? DefaultSubtitleFont : s;
    }

    /// <summary>
    /// FFmpeg 필터그래프용 경로 값 — 2단계 이스케이프. 역슬래시 → <c>/</c>, 옵션 단계에서 <c>:</c>·<c>'</c> 를 <c>\</c> 이스케이프,
    /// 그래프 단계에서 작은따옴표로 감싸 <c>, ; [ ]</c> 를 보호(내부 <c>'</c> 는 <c>'\''</c> 로 닫고 다시 엶).
    /// 예: <c>C:\a\b.srt</c> → <c>'C\:/a/b.srt'</c>.
    /// </summary>
    public static string EscapeFilterPath(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        var lvl2 = path.Replace('\\', '/').Replace(":", "\\:", StringComparison.Ordinal).Replace("'", "\\'", StringComparison.Ordinal);
        return "'" + lvl2.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
    }

    /// <summary>폰트 파일 → libass 패밀리명(알려진 한글 폰트) · 모르면 <see cref="DefaultSubtitleFont"/>.</summary>
    public static string SubtitleFontFamilyFor(string? fontPath)
    {
        var n = Path.GetFileNameWithoutExtension(fontPath ?? "").ToLowerInvariant();
        return n.StartsWith("nanumgothic", StringComparison.Ordinal) ? "NanumGothic"
             : n.StartsWith("notosanskr", StringComparison.Ordinal) || n.StartsWith("notosanscjk", StringComparison.Ordinal) ? "Noto Sans KR"
             : n.StartsWith("gulim", StringComparison.Ordinal) ? "Gulim"
             : n.StartsWith("batang", StringComparison.Ordinal) ? "Batang"
             : DefaultSubtitleFont;
    }

    /// <summary>
    /// 📝 자막 번인 인자 — <c>-vf subtitles=filename='…':charenc=UTF-8[:fontsdir='…']:force_style='…'</c> ·
    /// 영상 <c>libx264</c> 재인코딩 · 오디오 <c>-c:a copy</c>(나레이션/BGM 믹싱 결과 보존 · 무음 영상은 <c>0:a?</c> 로 생략).
    /// </summary>
    public static string[] BuildSubtitleBurnArgs(string videoPath, string srtPath, string? fontPath, string outputPath)
        => BuildSubtitleBurnArgs(videoPath, srtPath, fontPath, outputPath, fastPreview: false);

    /// <summary><see cref="BuildSubtitleBurnArgs(string, string, string?, string)"/> + ⚡ 프리뷰(<c>ultrafast</c> · crf 28 — 화질보다 속도).</summary>
    public static string[] BuildSubtitleBurnArgs(string videoPath, string srtPath, string? fontPath, string outputPath, bool fastPreview)
        => BuildSubtitleBurnArgs(videoPath, srtPath, fontPath, outputPath, fastPreview, fontsDir: true);

    /// <summary>
    /// <see cref="BuildSubtitleBurnArgs(string, string, string?, string, bool)"/> + <paramref name="fontsDir"/> false 면 <c>fontsdir</c> 생략.
    /// 폰트가 OS 시스템 폰트 폴더에 있으면 libass(DirectWrite/fontconfig)가 이름만으로 찾는다 — <c>fontsdir=C:/Windows/Fonts</c> 는 폴더의 폰트 수백 개를
    /// 전부 읽어 번인 1회마다 1~1.5초를 쓴다(실측 733개 · 24초 1080p 번인 2.4초 → 0.9초, 렌더 결과 PSNR inf 동일).
    /// </summary>
    public static string[] BuildSubtitleBurnArgs(string videoPath, string srtPath, string? fontPath, string outputPath, bool fastPreview, bool fontsDir)
    {
        var f = new StringBuilder(320);
        f.Append("subtitles=filename=").Append(EscapeFilterPath(srtPath)).Append(":charenc=UTF-8");
        var fontDir = !fontsDir || string.IsNullOrWhiteSpace(fontPath) ? null : Path.GetDirectoryName(fontPath);
        if (!string.IsNullOrEmpty(fontDir)) f.Append(":fontsdir=").Append(EscapeFilterPath(fontDir));
        // 💬 모션 자막 ASS 는 같은 스타일을 파일 안에 담고 있다 — force_style 은 SRT(고정 자막)에만
        if (!srtPath.EndsWith(".ass", StringComparison.OrdinalIgnoreCase))
            f.Append(":force_style='").Append(BuildSubtitleForceStyle(SubtitleFontFamilyFor(fontPath))).Append('\'');
        return new[]
        {
            "-y", "-hide_banner", "-loglevel", "error", "-i", videoPath, "-vf", f.ToString(),
            "-map", "0:v:0", "-map", "0:a?", "-c:v", "libx264", "-preset", fastPreview ? MotionFilterCompiler.PreviewPreset : "veryfast",
            "-crf", fastPreview ? MotionFilterCompiler.PreviewCrf.ToString(System.Globalization.CultureInfo.InvariantCulture) : "18", "-pix_fmt", "yuv420p",
            "-c:a", "copy", "-movflags", "+faststart", outputPath,
        };
    }

    /// <summary>번인용 폰트 경로 조회(테스트 주입 가능) — 기본 <see cref="PromptFlowStudio.Services.Media.FontResolver.FindKoreanFont"/>.</summary>
    public Func<string?>? SubtitleFontResolver { get; init; }

    /// <summary>
    /// 번인 폰트에 <c>fontsdir</c> 가 필요한지 — 폰트가 OS 시스템 폰트 폴더(<see cref="Environment.SpecialFolder.Fonts"/>) 바로 아래면 false(libass 가 시스템 폰트로 찾음 ·
    /// 폴더 전체 스캔 생략). 동봉/사용자 폴더 폰트 · 시스템 폰트 폴더 불명(모바일 등)은 종전대로 true.
    /// </summary>
    public static bool NeedsFontsDir(string? fontPath) => NeedsFontsDir(fontPath, SafeSystemFontsDir());

    /// <summary><see cref="NeedsFontsDir(string?)"/> 의 순수 판정 — <paramref name="systemFontsDir"/> 와 폰트 폴더가 같은지(대소문자·끝 구분자 무시).</summary>
    public static bool NeedsFontsDir(string? fontPath, string? systemFontsDir)
    {
        if (string.IsNullOrWhiteSpace(fontPath) || string.IsNullOrWhiteSpace(systemFontsDir)) return true;
        try
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(fontPath));
            if (string.IsNullOrEmpty(dir)) return true;
            return !string.Equals(Path.TrimEndingDirectorySeparator(dir), Path.TrimEndingDirectorySeparator(Path.GetFullPath(systemFontsDir)), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return true; }
    }

    private static string? SafeSystemFontsDir()
    {
        try { return Environment.GetFolderPath(Environment.SpecialFolder.Fonts); }
        catch (PlatformNotSupportedException) { return null; }
    }

    /// <summary>자막 번인 → 합본 자리 교체. 실패·취소 시 임시 파일 정리 · 원본 유지.</summary>
    private async Task<bool> BurnSubtitlesAsync(string videoPath, string srtPath, CancellationToken ct)
    {
        var ffmpeg = SafeResolve();
        if (ffmpeg is null) return false;
        var tmp = videoPath + SubtitleTempSuffix;
        try
        {
            string? font;
            try { font = (SubtitleFontResolver ?? (static () => PromptFlowStudio.Services.Media.FontResolver.FindKoreanFont(bold: false)))(); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { Program.Log("Stitch.SubtitleFont", ex); font = null; }
            var ran = await RunBurnCachedAsync(ffmpeg, WithBurnPreFilter(BuildSubtitleBurnArgs(Path.GetFullPath(videoPath), Path.GetFullPath(srtPath), font, tmp, FastPreview, NeedsFontsDir(font)), BurnPreFilter),
                Path.GetFullPath(videoPath), Path.GetFullPath(srtPath), font, tmp, ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested || !ran || !File.Exists(tmp) || new FileInfo(tmp).Length == 0) return false;
            File.Move(tmp, videoPath, overwrite: true);
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return false; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Program.Log("Stitch.SubtitleBurn", ex);
            return false;
        }
        finally { TryDelete(tmp); }   // 🧯 실패/취소 시 부분 .sub.mp4 잔존 방지
    }

    /// <summary>
    /// ⚡ 단일 패스 마스터링(기본 ON) — 마스터 필터와 자막 번인을 한 번의 인코딩으로 합친다. false 면 종전 2패스(필터 → 번인).
    /// </summary>
    public bool SinglePassMastering { get; init; } = true;

    /// <summary>
    /// ⚡ 단일 패스 마스터링 인자 — <c>-vf "{마스터 필터},subtitles=…"</c> 1회 인코딩(자막은 마스터 필터 뒤 해상도에 그려짐 · 오디오 <c>-c:a copy</c>).
    /// 본 렌더는 마스터 필터 패스와 같은 <c>fast · crf 18</c>, ⚡ 프리뷰는 번인 패스와 같은 <c>ultrafast · crf 28</c>.
    /// </summary>
    public static string[] BuildMasterBurnArgs(string videoPath, string masterFilter, string srtPath, string? fontPath, string outputPath, bool fastPreview = false, bool fontsDir = true)
    {
        var args = BuildSubtitleBurnArgs(videoPath, srtPath, fontPath, outputPath, fastPreview, fontsDir);
        for (var i = 0; i + 1 < args.Length; i++)
        {
            if (args[i] == "-vf") args[i + 1] = masterFilter + "," + args[i + 1];
            else if (args[i] == "-preset" && !fastPreview) args[i + 1] = "fast";
        }
        return args;
    }

    /// <summary>마스터 필터 + 자막 번인 단일 패스 → 합본 자리 교체. 실패·취소 시 임시 파일 정리 · 원본 유지(호출자가 종전 2패스로 폴백).</summary>
    private async Task<bool> ApplyFilterAndBurnAsync(string videoPath, string masterFilter, string srtPath, CancellationToken ct)
    {
        var ffmpeg = SafeResolve();
        if (ffmpeg is null) return false;
        var tmp = videoPath + SubtitleTempSuffix;
        try
        {
            string? font;
            try { font = (SubtitleFontResolver ?? (static () => PromptFlowStudio.Services.Media.FontResolver.FindKoreanFont(bold: false)))(); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { Program.Log("Stitch.SubtitleFont", ex); font = null; }
            var ran = await RunBurnCachedAsync(ffmpeg, WithBurnPreFilter(BuildMasterBurnArgs(Path.GetFullPath(videoPath), masterFilter, Path.GetFullPath(srtPath), font, tmp, FastPreview, NeedsFontsDir(font)), BurnPreFilter),
                Path.GetFullPath(videoPath), Path.GetFullPath(srtPath), font, tmp, ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested || !ran || !File.Exists(tmp) || new FileInfo(tmp).Length == 0) return false;
            File.Move(tmp, videoPath, overwrite: true);
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return false; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Program.Log("Stitch.MasterBurn", ex);
            return false;
        }
        finally { TryDelete(tmp); }   // 🧯 실패/취소 시 부분 임시본 잔존 방지
    }

    /// <summary>워터마크 크롭 임시 산출물 접미사.</summary>
    public const string CropTempSuffix = ".crop.mp4";

    /// <summary>✂️ 워터마크 크롭 인자 — 영상만 libx264 재인코딩, 오디오 <c>-c:a copy</c>(무음은 <c>0:a?</c> 로 생략).</summary>
    public static string[] BuildWatermarkCropArgs(string videoPath, string outputPath)
        => BuildVideoFilterArgs(videoPath, StoryboardStitchService.WatermarkCropFilter, outputPath);

    /// <summary>단일 영상 필터 재인코딩 인자 — 영상만 libx264, 오디오 <c>-c:a copy</c>(무음은 <c>0:a?</c> 로 생략).</summary>
    public static string[] BuildVideoFilterArgs(string videoPath, string videoFilter, string outputPath) =>
    [
        "-y", "-hide_banner", "-loglevel", "error", "-i", videoPath, "-vf", videoFilter,
        "-map", "0:v:0", "-map", "0:a?", "-c:v", "libx264", "-preset", "fast", "-crf", "18", "-pix_fmt", "yuv420p",
        "-c:a", "copy", "-movflags", "+faststart", outputPath,
    ];

    /// <summary>
    /// ⚡ 터보 컷 합본(≤768×432)을 1080p 로 올리는 마스터링인지 — 업스케일 필터가 걸렸을 때만 합본 해상도를 프로브한다(캐시 공유 · 실패/불명 = false → 일반 선명화).
    /// </summary>
    private async Task<bool> IsTurboUpscaleAsync(string videoPath, string? videoFilter, CancellationToken ct)
    {
        if (StillSequenceSource) return false;   // 🖼 포토 스토리 스틸 시퀀스 — 저해상도 사진이 섞여도 기본 cas 0.35 유지(프로브도 생략)
        if (videoFilter is null || !videoFilter.Contains(StoryboardStitchService.UpscaleFilter, StringComparison.Ordinal)) return false;
        var ffmpeg = SafeResolve();
        if (ffmpeg is null) return false;
        var p = await SafeProbeAsync(ffmpeg, videoPath, ct).ConfigureAwait(false);
        return p is not null && IsTurboSource(p.Width, p.Height);
    }

    private async Task<bool> ApplyVideoFilterAsync(string videoPath, string videoFilter, CancellationToken ct)
    {
        var ffmpeg = SafeResolve();
        if (ffmpeg is null) return false;
        var tmp = videoPath + CropTempSuffix;
        try
        {
            var ran = await RunBurnCachedAsync(ffmpeg, BuildVideoFilterArgs(Path.GetFullPath(videoPath), videoFilter, tmp), Path.GetFullPath(videoPath), null, null, tmp, ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested || !ran || !File.Exists(tmp) || new FileInfo(tmp).Length == 0) return false;
            File.Move(tmp, videoPath, overwrite: true);
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return false; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Program.Log("Stitch.WatermarkCrop", ex);
            return false;
        }
        finally { TryDelete(tmp); }   // 🧯 실패/취소 시 부분 .crop.mp4 잔존 방지
    }

    /// <summary>이전 실행이 강제 종료돼 합본 옆에 남은 임시본(<c>.mux.mp4</c> · <c>.bgm.mp4</c> · <c>.sub.mp4</c> · <c>.crop.mp4</c>) 제거 — 다음 실행 파일 잠금·디스크 누수 방지.</summary>
    public static void SweepStaleIntermediates(string? outputPath)
    {
        if (string.IsNullOrWhiteSpace(outputPath)) return;
        string full;
        try { full = Path.GetFullPath(outputPath); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return; }
        TryDelete(full + MuxTempSuffix);
        TryDelete(full + BgmTempSuffix);
        TryDelete(full + SubtitleTempSuffix);
        TryDelete(full + CropTempSuffix);
        TryDelete(full + OutroTempSuffix);
        TryDelete(full + OutroClipTempSuffix);   // 🏁 세션 폴더를 못 만든 실행의 무손실 아웃트로 임시본
        TryDelete(full + OutroListTempSuffix);
        SweepMotionTemps(full);
    }

    /// <summary>합본 총 길이(초) — 컷 길이 합(0 이하 컷은 <see cref="MultiDurationPlanner.ShotSeconds"/>).</summary>
    public static double TotalDurationOf(IReadOnlyList<StitchCut> cuts)
    {
        double sum = 0;
        for (var i = 0; i < cuts.Count; i++) sum += cuts[i].DurationSec > 0 && double.IsFinite(cuts[i].DurationSec) ? cuts[i].DurationSec : MultiDurationPlanner.ShotSeconds;
        return sum;
    }

    /// <summary>
    /// 🎵 BGM 믹싱 인자 — 입력 0 = 합본 영상, 1 = BGM(<c>-stream_loop -1</c> 무한 루프 → <c>atrim=0:{길이}</c> 정확 트림).
    /// BGM: 음량 <c>volume</c> · <c>afade=t=in</c>(1.0초) · <c>afade=t=out</c>(1.5초, 끝에서). 짧은 영상은 페이드 각각 길이의 40% 이내로 축소.
    /// <paramref name="videoHasAudio"/>=true 면 원본 오디오(<c>apad</c>·트림)와 <c>amix</c>, 무음 영상이면 BGM 단독 트랙.
    /// <c>-map 0:v:0 -c:v copy -c:a aac -t {길이}</c>(영상 무손실).
    /// </summary>
    public static string[] BuildBgmMixArgs(string videoPath, string bgmPath, double videoDurationSec, int volumePct, bool videoHasAudio, string outputPath)
        => BuildBgmMixArgs(videoPath, bgmPath, videoDurationSec, volumePct, videoHasAudio, outputPath, legacyAmix: false);

    /// <param name="legacyAmix">
    /// true = FFmpeg &lt; 4.4 호환: <c>normalize</c> 옵션 생략(구버전은 미지원 옵션으로 필터 그래프 실패) +
    /// <c>amix</c> 의 입력 수 감쇠(1/2)를 <c>volume=2</c> 로 보정해 <c>normalize=0</c> 과 같은 레벨 유지.
    /// </param>
    public static string[] BuildBgmMixArgs(string videoPath, string bgmPath, double videoDurationSec, int volumePct, bool videoHasAudio, string outputPath, bool legacyAmix)
        => BuildBgmMixArgs(videoPath, bgmPath, videoDurationSec, volumePct, videoHasAudio, outputPath, legacyAmix, duckWindows: null, masterLimiter: false);

    /// <param name="duckWindows">🎚 자막/나레이션 활성 구간 — BGM 트랙에만 <see cref="BuildDuckVolumeFilter"/>(−8dB · 0.15초 램프) 적용. null/빈 = 덕킹 없음.</param>
    /// <param name="masterLimiter">true = 최종 믹스 뒤 <see cref="MasterLimiterFilter"/>(피크 클리핑 방지).</param>
    public static string[] BuildBgmMixArgs(string videoPath, string bgmPath, double videoDurationSec, int volumePct, bool videoHasAudio, string outputPath, bool legacyAmix,
                                           IReadOnlyList<AudioDuckWindow>? duckWindows, bool masterLimiter)
        => BuildBgmMixArgs(videoPath, bgmPath, videoDurationSec, volumePct, videoHasAudio, outputPath, legacyAmix, duckWindows, masterLimiter, clipAudioPath: null);

    /// <param name="clipAudioPath">
    /// 🎙 영상 컷 원본 오디오 베드(<see cref="BuildClipAudioBedArgs"/> — 타임라인 전체 길이 · 입력 2). null/빈 값 = 종전 인자와 문자열까지 동일.
    /// 있으면 [원본/나레이션] · [영상 컷 원본 오디오] · [BGM] 을 한 번에 <c>amix</c>(트랙 간 레벨 간섭 없음).
    /// </param>
    public static string[] BuildBgmMixArgs(string videoPath, string bgmPath, double videoDurationSec, int volumePct, bool videoHasAudio, string outputPath, bool legacyAmix,
                                           IReadOnlyList<AudioDuckWindow>? duckWindows, bool masterLimiter, string? clipAudioPath)
    {
        var hasClip = !string.IsNullOrWhiteSpace(clipAudioPath);
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        var d = videoDurationSec > 0 && double.IsFinite(videoDurationSec) ? videoDurationSec : MultiDurationPlanner.ShotSeconds;
        var fin = Math.Min(StitchBgm.FadeInSec, d * 0.4);
        var fout = Math.Min(StitchBgm.FadeOutSec, d * 0.4);
        var vol = StitchBgm.ClampVolume(volumePct) / 100.0;
        var ds = d.ToString("0.###", inv);
        const string norm = "aresample=44100,aformat=sample_fmts=fltp:channel_layouts=stereo";
        var f = new StringBuilder(384);
        f.Append("[1:a]").Append(norm).Append(",atrim=0:").Append(ds).Append(",asetpts=PTS-STARTPTS,volume=").Append(vol.ToString("0.###", inv))
         .Append(",afade=t=in:st=0:d=").Append(fin.ToString("0.###", inv))
         .Append(",afade=t=out:st=").Append(Math.Max(0, d - fout).ToString("0.###", inv)).Append(":d=").Append(fout.ToString("0.###", inv));
        if ((masterLimiter ? BuildDuckChain(duckWindows) : BuildDuckVolumeFilter(duckWindows)) is { } duckFilter) f.Append(',').Append(duckFilter);   // 🎙 마스터링 = 2.2kHz EQ + 전체 볼륨
        var mixOut = masterLimiter ? "[mix];[mix]" + MasterOutputChain + "[aout]" : "[aout]";   // 📺 리미터 → EBU R128 −14 LUFS
        if (videoHasAudio || hasClip)
        {
            var tracks = 1;
            f.Append("[bgm];");
            if (videoHasAudio) { f.Append("[0:a]").Append(norm).Append(",apad,atrim=0:").Append(ds).Append(",asetpts=PTS-STARTPTS[orig];"); tracks++; }
            if (hasClip) { f.Append("[2:a]").Append(norm).Append(",apad,atrim=0:").Append(ds).Append(",asetpts=PTS-STARTPTS[clip];"); tracks++; }
            if (videoHasAudio) f.Append("[orig]");
            if (hasClip) f.Append("[clip]");
            var ts = tracks.ToString(inv);
            f.Append("[bgm]amix=inputs=").Append(ts).Append(":duration=first:dropout_transition=0");
            if (legacyAmix) f.Append(",volume=").Append(ts); else f.Append(":normalize=0");
            f.Append(mixOut);
        }
        else f.Append(mixOut);
        var args = new List<string>(28) { "-y", "-hide_banner", "-loglevel", "error", "-i", videoPath, "-stream_loop", "-1", "-i", bgmPath };
        if (hasClip) { args.Add("-i"); args.Add(clipAudioPath!); }
        args.AddRange(["-filter_complex", f.ToString(), "-map", "0:v:0", "-map", "[aout]", "-c:v", "copy", "-c:a", "aac", "-b:a", "192k",
            "-t", ds, "-movflags", "+faststart", outputPath]);
        return args.ToArray();
    }

    /// <summary>BGM 믹싱 → 합본 자리 교체. 오디오 유무: 나레이션 믹싱됨이면 true, 아니면 프로브(불명 = 무음 취급). 실패·취소 시 임시 파일 정리 · 원본 유지.</summary>
    /// <summary>직전 BGM 믹스가 마스터링(덕킹/리미터) 인자로 성공했는지 — false 면 종전 인자 폴백으로 성공(또는 실패).</summary>
    private volatile bool _lastBgmMastered;

    /// <summary>자막 문구 후처리기 교체(테스트·격리용) — 기본 <see cref="SubtitlePostProcessor.Shared"/>.</summary>
    public SubtitlePostProcessor? SubtitlePostProcessorOverride { get; init; }

    private async Task<bool> MixBgmAsync(string videoPath, StitchBgm bgm, double durationSec, bool knownAudio, IReadOnlyList<AudioDuckWindow>? duck, CancellationToken ct, string? clipBed = null)
    {
        _lastBgmMastered = false;
        var ffmpeg = SafeResolve();
        if (ffmpeg is null) return false;
        var tmp = SessionTemp(videoPath + BgmTempSuffix);
        try
        {
            var hasAudio = knownAudio || (await SafeProbeAsync(ffmpeg, videoPath, ct).ConfigureAwait(false))?.HasAudio == true;
            if (ct.IsCancellationRequested) return false;
            var bgmFull = Path.GetFullPath(bgm.Path);
            // 🛡️ amix normalize 는 FFmpeg 4.4+ — 확인된 구버전이면 처음부터 레거시, 불명/신버전은 최신 인자 시도 후 실패 시 레거시 1회 재시도.
            var legacy = (hasAudio || clipBed is not null) && !await SupportsAmixNormalizeAsync(ffmpeg, ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested) return false;
            // 🎚 1차: 덕킹 + 마스터 리미터. 실패(구버전 ffmpeg 의 alimiter/eval 미지원 등)면 아래 종전 인자로 폴백 — BGM 자체는 유지.
            // 📺 실측 가능하면 2패스 선형 −14 LUFS(덕킹 보존), 아니면 단일 패스 loudnorm
            var mastered = await WithMeasuredLoudnessAsync(ffmpeg, BuildBgmMixArgs(videoPath, bgmFull, durationSec, bgm.VolumePct, hasAudio, tmp, legacy, duck, masterLimiter: true, clipBed), ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested) return false;
            var ran = await _run(ffmpeg, mastered, ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested) return false;
            if (ran && File.Exists(tmp) && new FileInfo(tmp).Length > 0)
            {
                File.Move(tmp, videoPath, overwrite: true);
                _lastBgmMastered = true;
                return true;
            }
            TryDelete(tmp);
            // 폴백 1회: 실패 원인이 amix normalize(FFmpeg<4.4)인지 alimiter/eval 인지 구분할 수 없으므로, 두 경우 모두 통과하는 종전 레거시 인자
            // (normalize 생략 + volume=2 보정 — normalize=0 과 같은 레벨)로 곧바로 재시도한다. 무음 영상은 amix 가 없어 종전 인자와 동일.
            System.Diagnostics.Debug.WriteLine("[Stitch.BgmMix] mastering/amix normalize failed → retry with FFmpeg<4.4 legacy args");
            ran = await _run(ffmpeg, clipBed is null
                ? BuildBgmMixArgs(videoPath, bgmFull, durationSec, bgm.VolumePct, hasAudio, tmp, legacyAmix: true)
                : BuildBgmMixArgs(videoPath, bgmFull, durationSec, bgm.VolumePct, hasAudio, tmp, legacyAmix: true, null, masterLimiter: false, clipBed), ct).ConfigureAwait(false);   // 🎙 폴백에서도 원본 오디오 유지
            if (ct.IsCancellationRequested || !ran || !File.Exists(tmp) || new FileInfo(tmp).Length == 0) return false;
            File.Move(tmp, videoPath, overwrite: true);
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return false; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Program.Log("Stitch.BgmMix", ex);
            return false;
        }
        finally { TryDelete(tmp); }   // 🧯 실패/취소 시 부분 .bgm.mp4 잔존 방지
    }

    /// <summary>
    /// ⚡ BGM 오디오 병렬 마스터(기본 ON) — 합본이 무음이고(효과음 · 원본 오디오 베드 · 나레이션 · 아웃트로 없음) 자막 번인이 걸릴 때,
    /// BGM 믹스(덕킹 · 리미터 · 2패스 −14 LUFS 실측)를 오디오 단독 파일로 번인 인코딩과 '동시에' 만들고 번인 뒤 무손실 먹스(<c>-c copy</c>)로 합친다.
    /// 종전: 라우드니스 실측 → 믹스(영상 복사) → 번인이 직렬. 실패 시 종전 직렬 믹스로 폴백. false = 종전.
    /// </summary>
    public bool ParallelAudioMastering { get; init; } = true;

    /// <summary>
    /// ⚡ 19차 — 브랜드 아웃트로 ON 에서도 병렬 BGM 오디오 마스터(계획 길이 = 본편 + <see cref="BrandOutro.DurationSec"/>)를 쓴다(기본 ON · <see cref="ParallelAudioMastering"/> 도 켜져 있어야 함).
    /// 아웃트로 덧붙임 뒤 실측 길이가 계획과 <see cref="ParallelOutroAudioToleranceSec"/> 넘게 다르거나 아웃트로가 실패하면 버리고 종전 직렬 믹스. false = 18차 동작.
    /// </summary>
    public bool ParallelOutroAudio { get; init; } = true;

    /// <summary>병렬 BGM 오디오(아웃트로 포함) 먹스 허용오차(초) — 24fps 1프레임(0.042초) + AAC 프레임 여유. 넘으면 종전 직렬(실측 길이 정렬).</summary>
    public const double ParallelOutroAudioToleranceSec = 0.05;

    /// <summary>병렬 BGM 오디오 단독 임시 산출물 접미사(세션 폴더).</summary>
    public const string BgmAudioTempSuffix = ".bgma.m4a";
    /// <summary>병렬 BGM 오디오 먹스 임시 산출물 접미사(합본 옆, 성공 시 원본 자리로 이동).</summary>
    public const string BgmMuxTempSuffix = ".bgmx.mp4";

    /// <summary>
    /// 무음 합본용 BGM 오디오 단독 마스터 인자 — <see cref="BuildBgmMixArgs(string, string, double, int, bool, string, bool, IReadOnlyList{AudioDuckWindow}?, bool, string?)"/>
    /// (무음 · 덕킹 · 마스터 리미터)와 같은 필터 그래프에서 입력 0(영상)만 무음 lavfi 자리표시로 바꾸고 영상 출력을 뺀다(<c>-vn</c>) → 합본 파일을 읽지 않아 번인과 동시에 돌 수 있다.
    /// </summary>
    public static string[] BuildBgmAudioOnlyArgs(string bgmPath, double videoDurationSec, int volumePct, IReadOnlyList<AudioDuckWindow>? duckWindows, string outputPath)
    {
        const string placeholder = "\u0000video";
        var mix = BuildBgmMixArgs(placeholder, bgmPath, videoDurationSec, volumePct, videoHasAudio: false, outputPath, legacyAmix: false, duckWindows, masterLimiter: true, clipAudioPath: null);
        var a = new List<string>(mix.Length + 4);
        for (var i = 0; i < mix.Length; i++)
        {
            if (mix[i] == "-i" && i + 1 < mix.Length && mix[i + 1] == placeholder) { a.AddRange(["-f", "lavfi", "-i", "anullsrc=r=44100:cl=stereo"]); i++; }
            else if (mix[i] == "-map" && i + 1 < mix.Length && mix[i + 1] == "0:v:0") i++;
            else if (mix[i] == "-c:v" && i + 1 < mix.Length) { a.Add("-vn"); i++; }
            else a.Add(mix[i]);
        }
        return a.ToArray();
    }

    /// <summary>영상(입력 0의 영상) + 마스터 오디오(입력 1) 무손실 먹스 인자 — <c>-c copy</c> · <c>-t {길이}</c>.</summary>
    public static string[] BuildAudioMuxArgs(string videoPath, string audioPath, double durationSec, string outputPath)
    {
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        var d = durationSec > 0 && double.IsFinite(durationSec) ? durationSec : MultiDurationPlanner.ShotSeconds;
        return ["-y", "-hide_banner", "-loglevel", "error", "-i", videoPath, "-i", audioPath, "-map", "0:v:0", "-map", "1:a:0", "-c", "copy",
                "-t", d.ToString("0.###", inv), "-movflags", "+faststart", outputPath];
    }

    // ───────────── ♻ 26차 — BGM 마스터 오디오 캐시 ─────────────

    /// <summary>
    /// ♻ BGM 마스터 오디오 캐시 폴더(컷 캐시 폴더 공유 · 같은 상한) — null = 끔(기본). 병렬 BGM 오디오 단독 마스터(덕킹 · 리미터 · 2패스 −14 LUFS) 결과를
    /// <c>(BGM 파일 내용 해시 + 마스터 인자(길이 · 볼륨 · 덕킹 구간 · 필터 그래프) + 라우드니스 방식 + ffmpeg 지문)</c> 키로 보관한다.
    /// 자막 문구(덕킹 구간) · 컷 길이 · BGM 파일 · 볼륨이 바뀌면 키가 달라 정상 재마스터. 영상은 읽지 않는 오디오 단독 패스라 영상 변경과는 무관하다.
    /// </summary>
    public string? BgmAudioCacheDir { get; set; }

    private int _bgmAudioCacheHits;
    private volatile bool _bgmAudioRestored;

    /// <summary>이번 인스턴스에서 캐시 복원본이 최종본에 실제로 먹스된 BGM 마스터 오디오 수(복원했지만 직렬 믹스로 떨어진 실행은 세지 않는다).</summary>
    public int BgmAudioCacheHits => Volatile.Read(ref _bgmAudioCacheHits);

    /// <summary>병렬 BGM 오디오 먹스 결과 기록 — 먹스된 오디오가 캐시 복원본이었으면 적중 1회.</summary>
    private void NoteBgmAudioMuxed(bool muxed)
    {
        if (muxed && _bgmAudioRestored) Interlocked.Increment(ref _bgmAudioCacheHits);
    }

    /// <summary>이 마스터 인자가 2패스(실측 → 선형 정규화)로 돌 계획인지 — <see cref="WithMeasuredLoudnessAsync"/> 와 같은 조건(프리뷰 아님 · 실측기 있음 · 마스터 출력단 있음).</summary>
    private bool LoudnessTwoPassPlanned(IReadOnlyList<string> mixArgs)
        => !FastPreview && (LoudnessProber is not null || _defaultRunner) && BuildLoudnessMeasureArgs(mixArgs) is not null;

    /// <summary>
    /// 44차 — BGM 마스터 캐시 키의 2패스 표지. 종전 "2pass"(loudnorm 내장 계측 게인) 항목은 BS.1770 계측 정렬(<see cref="ParseMeasuredLoudness"/>) 뒤 게인이 달라 적중시키지 않는다.
    /// </summary>
    public const string TwoPassLoudnessKeyMarker = "2pass-r128";

    /// <summary>
    /// BGM 마스터 오디오 캐시 키 — 실측 전 인자에서 BGM 경로 · 출력 경로를 고정 표지로 바꾸고 BGM 내용 해시 · ffmpeg 지문 · 라우드니스 방식(1패스/2패스)을 합친다.
    /// 2패스 실측값은 같은 입력 · 같은 인자 · 같은 ffmpeg 의 결정적 함수라 키에 넣지 않는다. BGM 해시 · ffmpeg 지문이 없으면 null(캐시 안 함).
    /// 실측 방식이 바뀌면 같은 인자라도 게인이 달라지므로 2패스 표지(<see cref="TwoPassLoudnessKeyMarker"/>)를 바꿔 종전 캐시를 재사용하지 않는다.
    /// </summary>
    public static string? ComputeBgmAudioKey(IReadOnlyList<string> preMeasureArgs, string bgmPath, string outputPath, string? bgmHash, string? ffmpegFingerprint, bool twoPass)
    {
        ArgumentNullException.ThrowIfNull(preMeasureArgs);
        if (string.IsNullOrEmpty(bgmHash) || string.IsNullOrEmpty(ffmpegFingerprint)) return null;
        var parts = new string[preMeasureArgs.Count + 3];
        parts[0] = bgmHash;
        parts[1] = ffmpegFingerprint;
        parts[2] = twoPass ? TwoPassLoudnessKeyMarker : "1pass";
        for (var i = 0; i < preMeasureArgs.Count; i++)
        {
            var a = preMeasureArgs[i];
            parts[i + 3] = string.Equals(a, bgmPath, StringComparison.Ordinal) ? "<bgm>" : string.Equals(a, outputPath, StringComparison.Ordinal) ? "<out>" : a;
        }
        return PhotoStoryCutCache.ComputeBlobKey(PhotoStoryCutCache.BgmAudioPrefix, PhotoStoryCutCache.BgmAudioKeySchema, parts);
    }

    /// <summary>
    /// ⚡ 병렬 BGM 오디오 단독 마스터 — 실측(2패스) 포함 오디오 파일 생성. 실패 · 취소 = (null, false)(임시 파일 정리) → 호출자가 종전 직렬 믹스로 폴백.
    /// </summary>
    private async Task<(string? AudioPath, bool Mastered)> RenderBgmAudioAsync(string videoPath, StitchBgm bgm, double durationSec, IReadOnlyList<AudioDuckWindow>? duck, CancellationToken ct)
    {
        var ffmpeg = SafeResolve();
        if (ffmpeg is null) return (null, false);
        var outp = SessionTemp(videoPath + BgmAudioTempSuffix);
        var ok = false;
        try
        {
            var bgmFull = Path.GetFullPath(bgm.Path);
            var pre = BuildBgmAudioOnlyArgs(bgmFull, durationSec, bgm.VolumePct, duck, outp);
            // ♻ 26차 — 마스터 오디오 캐시: 같은 BGM 내용 · 길이 · 볼륨 · 덕킹 구간 · 라우드니스 방식이면 실측(2패스) + 렌더를 통째로 생략
            var cacheDir = BgmAudioCacheDir is { Length: > 0 } cd ? cd : null;
            var twoPass = LoudnessTwoPassPlanned(pre);
            string? key = null;
            if (cacheDir is not null)
            {
                try { key = ComputeBgmAudioKey(pre, bgmFull, outp, PhotoStoryCutCache.FileSha256(bgmFull), PhotoStoryCutCache.SourceFingerprint(ffmpeg), twoPass); }
                catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException) { Program.Log("Stitch.BgmAudioKey", ex); key = null; }
            }
            if (key is not null && !ct.IsCancellationRequested && PhotoStoryCutCache.TryRestoreVerified(cacheDir!, key, outp))
            {
                _bgmAudioRestored = true;   // 적중 수는 이 오디오가 실제로 먹스됐을 때만 센다(NoteBgmAudioMuxed)
                ok = true;
                return (outp, true);
            }
            var args = await WithMeasuredLoudnessAsync(ffmpeg, pre, ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested) return (null, false);
            ok = await _run(ffmpeg, args, ct).ConfigureAwait(false) && File.Exists(outp) && new FileInfo(outp).Length > 0;
            // 보관은 계획한 방식 그대로 끝났을 때만 — 2패스 계획인데 실측이 실패해 1패스로 떨어진 결과를 2패스 키로 넣지 않는다
            if (ok && key is not null && !ct.IsCancellationRequested && (!twoPass || !ReferenceEquals(args, pre)) && PhotoStoryCutCache.StoreVerified(cacheDir!, key, outp))
                PhotoStoryCutCache.Trim(cacheDir!);
            return ok ? (outp, true) : (null, false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return (null, false); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            Program.Log("Stitch.BgmAudioParallel", ex);
            return (null, false);
        }
        finally { if (!ok) TryDelete(outp); }
    }

    /// <summary>병렬로 만든 BGM 오디오를 합본에 무손실 먹스 → 합본 자리 교체. 실패 · 취소 = false(원본 유지).</summary>
    private async Task<bool> MuxBgmAudioAsync(string videoPath, string audioPath, double durationSec, CancellationToken ct)
    {
        var ffmpeg = SafeResolve();
        if (ffmpeg is null) return false;
        var tmp = SessionTemp(videoPath + BgmMuxTempSuffix);
        try
        {
            var ran = await _run(ffmpeg, BuildAudioMuxArgs(Path.GetFullPath(videoPath), audioPath, durationSec, tmp), ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested || !ran || !File.Exists(tmp) || new FileInfo(tmp).Length == 0) return false;
            File.Move(tmp, videoPath, overwrite: true);
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return false; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Program.Log("Stitch.BgmAudioMux", ex);
            return false;
        }
        finally { TryDelete(tmp); TryDelete(audioPath); }
    }

    /// <summary><c>amix normalize</c> 옵션 최소 FFmpeg 버전.</summary>
    public static readonly Version AmixNormalizeMinVersion = new(4, 4);

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Version?> s_versionCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// <c>ffmpeg -version</c> 첫 줄 파싱 — <c>ffmpeg version [n]MAJOR.MINOR[.PATCH][-suffix]</c>.
    /// git/날짜 빌드(<c>N-109000-g…</c>, <c>2023-03-05-git-…</c>) 등 불명 형식은 null(= 최신 취급).
    /// </summary>
    public static Version? ParseFfmpegVersion(string? versionOutput)
    {
        if (string.IsNullOrEmpty(versionOutput)) return null;
        const string key = "version ";
        var at = versionOutput.IndexOf(key, StringComparison.OrdinalIgnoreCase);
        if (at < 0) return null;
        var i = at + key.Length;
        if (i < versionOutput.Length && (versionOutput[i] == 'n' || versionOutput[i] == 'N')) i++;
        var start = i;
        while (i < versionOutput.Length && (char.IsAsciiDigit(versionOutput[i]) || versionOutput[i] == '.')) i++;
        var span = versionOutput.AsSpan(start, i - start).TrimEnd('.');
        if (span.IndexOf('.') <= 0) return null;   // 점 없는 숫자(날짜·리비전) → 불명
        var dot = span.IndexOf('.');
        var rest = span[(dot + 1)..];
        var dot2 = rest.IndexOf('.');
        var minorSpan = dot2 < 0 ? rest : rest[..dot2];
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        return int.TryParse(span[..dot], System.Globalization.NumberStyles.None, inv, out var major)
            && int.TryParse(minorSpan, System.Globalization.NumberStyles.None, inv, out var minor)
            ? new Version(major, minor) : null;
    }

    /// <summary>버전 불명(null)은 최신으로 간주 — 실패 시 런타임 재시도가 레거시로 보정.</summary>
    public static bool SupportsAmixNormalize(Version? v) => v is null || v >= AmixNormalizeMinVersion;

    /// <summary>기본 실행기일 때만 <c>ffmpeg -version</c> 1회 조회(경로별 캐시). 주입 실행기·실패는 true(최신 인자 → 실패 시 레거시 재시도).</summary>
    private async Task<bool> SupportsAmixNormalizeAsync(string ffmpeg, CancellationToken ct)
    {
        if (!_defaultRunner) return true;
        if (s_versionCache.TryGetValue(ffmpeg, out var cached)) return SupportsAmixNormalize(cached);
        try
        {
            var r = await ProcessRunner.RunAsync(ffmpeg, ["-version"], ct: ct).ConfigureAwait(false);
            var v = r.Ok ? ParseFfmpegVersion(r.StdOut) : null;
            if (r.Ok) s_versionCache[ffmpeg] = v;
            return SupportsAmixNormalize(v);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return true; }
        catch (Exception ex) { Program.Log("Stitch.FfmpegVersion", ex); return true; }
    }

    /// <summary>BGM 믹싱 임시 산출물 접미사(합본 옆, 성공 시 원본 자리로 이동).</summary>
    public const string BgmTempSuffix = ".bgm.mp4";

    /// <summary>
    /// 오디오 믹싱 인자 — 입력 0 = 합본 영상, 1..N = 컷 WAV. 컷별 <c>apad,atrim=0:{길이}</c> 로 컷 경계 정렬 후 concat →
    /// <c>-map 0:v:0 -map [aout] -c:v copy -c:a aac -shortest</c>(영상 무손실).
    /// </summary>
    public static string[] BuildAudioMuxArgs(string videoPath, IReadOnlyList<string> wavs, IReadOnlyList<double> durations, string outputPath)
    {
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        var args = new List<string>(24 + wavs.Count * 2) { "-y", "-hide_banner", "-loglevel", "error", "-i", videoPath };
        for (var i = 0; i < wavs.Count; i++) { args.Add("-i"); args.Add(wavs[i]); }
        var f = new StringBuilder(wavs.Count * 112);
        for (var i = 0; i < wavs.Count; i++)
        {
            var d = durations[i] > 0 ? durations[i] : 0.1;
            f.Append('[').Append((i + 1).ToString(inv)).Append(":a]aresample=44100,aformat=sample_fmts=fltp:channel_layouts=stereo,apad,atrim=0:")
             .Append(d.ToString("0.###", inv)).Append(",asetpts=N/SR/TB[a").Append(i.ToString(inv)).Append("];");
        }
        for (var i = 0; i < wavs.Count; i++) f.Append("[a").Append(i.ToString(inv)).Append(']');
        f.Append("concat=n=").Append(wavs.Count.ToString(inv)).Append(":v=0:a=1[aout]");
        args.Add("-filter_complex"); args.Add(f.ToString());
        args.AddRange(new[] { "-map", "0:v:0", "-map", "[aout]", "-c:v", "copy", "-c:a", "aac", "-b:a", "192k", "-shortest", "-movflags", "+faststart", outputPath });
        return args.ToArray();
    }

    private static bool HasAnyScript(IReadOnlyList<StitchCut> cuts)
    {
        for (var i = 0; i < cuts.Count; i++) if (!string.IsNullOrWhiteSpace(cuts[i].Script)) return true;
        return false;
    }

    /// <summary>컷별 TTS(대본 없음/실패 → 컷 길이 무음) → ffmpeg 믹싱 → 합본 자리 교체. 실패 격리(false · 원본 유지).</summary>
    private async Task<bool> MuxNarrationAsync(string videoPath, IReadOnlyList<StitchCut> cuts, ITtsSynthesisService tts, CancellationToken ct)
    {
        var ffmpeg = SafeResolve();
        if (ffmpeg is null) return false;
        var tmpDir = Path.Combine(Path.GetTempPath(), TtsTempPrefix + Guid.NewGuid().ToString("N"));
        var muxOut = SessionTemp(videoPath + MuxTempSuffix);
        try
        {
            Directory.CreateDirectory(tmpDir);
            var wavs = new string[cuts.Count];
            var durs = new double[cuts.Count];
            for (var i = 0; i < cuts.Count; i++)
            {
                durs[i] = cuts[i].DurationSec > 0 ? cuts[i].DurationSec : 0.1;
                wavs[i] = Path.Combine(tmpDir, "cut_" + i.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".wav");
                var ok = !string.IsNullOrWhiteSpace(cuts[i].Script) && await tts.SynthesizeToFileAsync(cuts[i].Script!, wavs[i], ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested) return false;
                if (!ok && !LocalTtsSynthesisService.WriteMockWav(wavs[i], durs[i])) return false;
            }
            var ran = await _run(ffmpeg, BuildAudioMuxArgs(videoPath, wavs, durs, muxOut), ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested || !ran || !File.Exists(muxOut) || new FileInfo(muxOut).Length == 0) return false;
            File.Move(muxOut, videoPath, overwrite: true);
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return false; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Program.Log("Stitch.AudioMux", ex);
            return false;
        }
        finally
        {
            TryDelete(muxOut);
            try { if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>
    /// 커머셜 로고 PNG overlay(세이프존) + 디스클레이머 drawtext 번인 → <paramref name="outputPath"/>.
    /// 로고·디스클레이머 모두 없으면 무동작(Ok=false). ffmpeg 부재면 IsVirtual=true(원본 유지).
    /// </summary>
    public async Task<VideoStitchResult> BurnInOverlayAsync(string inputPath, string? logoPath, string? disclaimer, WatermarkPlacement placement, string outputPath, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(inputPath) || !File.Exists(inputPath)) return new(false, false, null, 0, "원본 영상 없음");
        var logo = !string.IsNullOrWhiteSpace(logoPath) && File.Exists(logoPath) ? Path.GetFullPath(logoPath) : null;
        var text = string.IsNullOrWhiteSpace(disclaimer) ? null : disclaimer.Trim();
        if (logo is null && text is null) return new(false, false, null, 0, "합성할 로고/디스클레이머 없음");

        var ffmpeg = SafeResolve();
        if (ffmpeg is null) return new(false, true, inputPath, 1, "ffmpeg 부재 — 로고/자막 합성 생략(원본 유지)");

        var full = Path.GetFullPath(outputPath);
        var dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        // drawtext 는 textfile 로 전달 — 따옴표·콜론·% 이스케이프 회피.
        var textFile = text is null ? null : Path.Combine(Path.GetTempPath(), "pfs_disclaimer_" + Guid.NewGuid().ToString("N") + ".txt");
        try
        {
            if (textFile is not null) File.WriteAllText(textFile, text, new UTF8Encoding(false));
            var args = CommercialBrandService.BuildOverlayArgs(Path.GetFullPath(inputPath), logo, textFile, PromptFlowStudio.Services.Media.FontResolver.FindKoreanFont(bold: true), placement, full);
            var ok = await _run(ffmpeg, args, ct).ConfigureAwait(false);
            // 🧯 취소·실패 시 ffmpeg 가 남긴 부분 산출물 제거(갤러리·발행 유출 · 다음 실행 파일 잠금 방지) — 원본과 같은 경로면 보존
            if (ct.IsCancellationRequested) { TryDeleteOutput(full, inputPath); return new(false, false, null, 1, "취소됨"); }
            if (!ok || !File.Exists(full) || new FileInfo(full).Length == 0) { TryDeleteOutput(full, inputPath); return new(false, false, null, 1, "ffmpeg 로고/자막 합성 실패"); }
            return new(true, false, full, 1, "로고/디스클레이머 번인 완료");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Program.Log("Stitch.Overlay", ex);
            return new(false, false, null, 1, "합성 실패: " + ex.Message);
        }
        finally { if (textFile is not null) TryDelete(textFile); }
    }

    private static VideoStitchResult WriteVirtualManifest(IReadOnlyList<string> parts, string outputPath)
    {
        var manifest = outputPath + VirtualManifestExt;
        try
        {
            var json = JsonSerializer.Serialize(new { output = outputPath, parts, createdAt = DateTimeOffset.Now, reason = "ffmpeg-unavailable" });
            var tmp = manifest + ".tmp";
            File.WriteAllText(tmp, json, new UTF8Encoding(false));
            File.Move(tmp, manifest, overwrite: true);
            return new(true, true, manifest, parts.Count, "ffmpeg 부재 — 가상 병합 매니페스트 기록(" + parts.Count.ToString(System.Globalization.CultureInfo.InvariantCulture) + "컷)");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Program.Log("Stitch.Virtual", ex);
            return new(false, true, null, parts.Count, "가상 병합 실패: " + ex.Message);
        }
    }

    // ── 🩺 렌더 후 경량 QC(길이 · 정지 화면 · 검정/손상 프레임) ──
    public const int QcThumbWidth = 32, QcThumbHeight = 18;
    /// <summary>정지 판정 — 인접 샘플 간 평균 절대 휘도 차(0~255) 상한.</summary>
    public const double QcFrozenMeanAbsDiff = 1.0;
    /// <summary>검정 판정 — 평균 휘도(0~255) 상한.</summary>
    public const double QcBlackMeanLuma = 10.0;
    public const double QcMinDurationSec = 0.2;
    /// <summary>이보다 짧은 클립은 정지 판정 생략(짧은 정적 샷 오탐 방지).</summary>
    public const double QcFrozenMinDurationSec = 1.5;

    /// <summary>QC 샘플러 주입(테스트) — null 이면 기본 실행기일 때만 ffprobe+ffmpeg 실물 샘플링, 주입 실행기면 QC 생략.</summary>
    public RenderFrameSampler? QualitySampler { get; init; }

    /// <summary>
    /// 렌더 산출물 QC — 길이 0 · 시작/중간/끝 정지 화면 · 전 프레임 검정 · 디코드 실패 판정. ffmpeg/ffprobe 부재·샘플링 실패는 Skipped(결함 아님).
    /// 호출자 취소만 OCE 전파.
    /// </summary>
    public async Task<RenderQualityReport> AnalyzeRenderQualityAsync(string? videoPath, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(videoPath) || !File.Exists(videoPath)) return RenderQualityReport.Skipped("로컬 산출 파일 없음 — QC 생략");
        var ffmpeg = SafeResolve();
        if (ffmpeg is null) return RenderQualityReport.Skipped("ffmpeg 부재 — QC 생략");
        var sampler = QualitySampler ?? (_defaultRunner ? DefaultSampleFramesAsync : null);
        if (sampler is null) return RenderQualityReport.Skipped("QC 샘플러 없음");
        RenderFrameSamples? s;
        try { s = await sampler(ffmpeg, Path.GetFullPath(videoPath), ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Program.Log("Stitch.Qc", ex);
            return RenderQualityReport.Skipped("QC 샘플링 실패");
        }
        return s is null ? RenderQualityReport.Skipped("QC 샘플링 불가") : EvaluateFrames(s.DurationSec, s.Frames);
    }

    /// <summary>순수 판정 — 샘플 길이 · 32×18 그레이 썸네일 → 결함 플래그.</summary>
    public static RenderQualityReport EvaluateFrames(double durationSec, IReadOnlyList<byte[]?>? frames)
    {
        var defects = RenderQualityDefect.None;
        if (!(durationSec >= QcMinDurationSec)) defects |= RenderQualityDefect.ZeroDuration;   // NaN 포함
        const int px = QcThumbWidth * QcThumbHeight;
        var count = frames?.Count ?? 0;
        int valid = 0, black = 0;
        for (var i = 0; i < count; i++)
        {
            var f = frames![i];
            if (f is null || f.Length < px) continue;
            valid++;
            if (MeanLuma(f, px) < QcBlackMeanLuma) black++;
        }
        if (count > 0 && valid == 0) defects |= RenderQualityDefect.Corrupt;
        if (valid > 0 && black == valid) defects |= RenderQualityDefect.NearBlack;
        if (count >= 3 && valid == count && black < valid && durationSec >= QcFrozenMinDurationSec)
        {
            var frozen = true;
            for (var i = 1; i < count && frozen; i++)
                if (MeanAbsDiff(frames![i - 1]!, frames[i]!, px) >= QcFrozenMeanAbsDiff) frozen = false;
            if (frozen) defects |= RenderQualityDefect.Frozen;
        }
        return new RenderQualityReport(true, defects, durationSec, DescribeDefects(defects));
    }

    /// <summary>결함 플래그 → 한국어 요약(없으면 "QC 통과").</summary>
    public static string DescribeDefects(RenderQualityDefect d)
    {
        if (d == RenderQualityDefect.None) return "QC 통과";
        var sb = new System.Text.StringBuilder(48);
        if ((d & RenderQualityDefect.ZeroDuration) != 0) Append(sb, "재생 길이 0");
        if ((d & RenderQualityDefect.Frozen) != 0) Append(sb, "정지 화면(시작·중간·끝 동일)");
        if ((d & RenderQualityDefect.NearBlack) != 0) Append(sb, "검정 프레임");
        if ((d & RenderQualityDefect.Corrupt) != 0) Append(sb, "프레임 손상");
        return sb.ToString();

        static void Append(System.Text.StringBuilder b, string t) { if (b.Length > 0) b.Append(" · "); b.Append(t); }
    }

    private static double MeanLuma(byte[] f, int px)
    {
        long sum = 0;
        for (var i = 0; i < px; i++) sum += f[i];
        return sum / (double)px;
    }

    private static double MeanAbsDiff(byte[] a, byte[] b, int px)
    {
        long sum = 0;
        for (var i = 0; i < px; i++) sum += Math.Abs(a[i] - b[i]);
        return sum / (double)px;
    }

    /// <summary>ffprobe 길이 + ffmpeg 시작/중간/끝 1프레임 32×18 gray rawvideo — 경량 프로브 게이트 · 임시 폴더 정리.</summary>
    private static async Task<RenderFrameSamples?> DefaultSampleFramesAsync(string ffmpeg, string video, CancellationToken ct)
    {
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        // 🗂 길이는 통합 프로브 캐시에서(합본 직후 QC 는 같은 파일을 이미 측정한 경우가 대부분 → ffprobe 0회)
        var info = await MediaProbeCache.Shared.GetAsync(ffmpeg, video, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (info is null) return null;
        if (info.DurationSec is not { } dur) return new RenderFrameSamples(0, Array.Empty<byte[]?>());
        var times = new[] { dur * 0.05, dur * 0.5, Math.Max(0, dur * 0.95 - 0.05) };
        var frames = new byte[]?[times.Length];
        var scale = "scale=" + QcThumbWidth.ToString(inv) + ":" + QcThumbHeight.ToString(inv) + ",format=gray";
        var tmp = Path.Combine(Path.GetTempPath(), "pfs_qc_" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(tmp);
            for (var i = 0; i < times.Length; i++)
            {
                var outPath = Path.Combine(tmp, "f" + i.ToString(inv) + ".gray");
                var r = await ProcessRunner.RunAsync(ffmpeg, ["-v", "error", "-y", "-ss", times[i].ToString("0.###", inv), "-i", video, "-frames:v", "1", "-vf", scale, "-f", "rawvideo", outPath],
                    ProcessCategory.LightweightProbe, ct: ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                frames[i] = r.Ok && File.Exists(outPath) ? await File.ReadAllBytesAsync(outPath, ct).ConfigureAwait(false) : null;
            }
        }
        finally
        {
            try { if (Directory.Exists(tmp)) Directory.Delete(tmp, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return new RenderFrameSamples(dur, frames);
    }

    private static bool InGroup(BatchRenderJob job, string groupId)
        => job.Metadata is { } m && m.TryGetValue(MetaGroup, out var g) && string.Equals(g, groupId, StringComparison.Ordinal);

    /// <summary>
    /// 그룹 소속 판정(라이브 상태 · ⏹ 그룹 취소 · 실패 집계 공용) — 듀레이션 그룹(<see cref="BatchRenderJob.StitchGroupId"/>)
    /// 또는 스토리보드 일괄 전송 그룹 메타(<see cref="MetaGroup"/>). 스토리보드 전송은 메타만 기록하므로 StitchGroupId 단독 비교는 0컷으로 보인다.
    /// </summary>
    public static bool IsInGroup(BatchRenderJob job, string? groupId)
        => job is not null && !string.IsNullOrEmpty(groupId)
           && (string.Equals(job.StitchGroupId, groupId, StringComparison.Ordinal) || InGroup(job, groupId));

    private string? SafeResolve()
    {
        try { return _resolveFfmpeg(); }
        catch (Exception ex) { Program.Log("Stitch.Resolve", ex); return null; }
    }

    /// <summary><see cref="FfmpegLocator"/> — tools/ffmpeg/bin → tools → 앱 폴더 → <see cref="CliPathResolver"/>(Tools 번들 → 로컬앱데이터 → PATH).</summary>
    private static string? DefaultResolveFfmpeg() => FfmpegLocator.Locate().Path;

    private async Task<StitchProbe?> SafeProbeAsync(string ffmpeg, string part, CancellationToken ct)
    {
        try { return await _probe(ffmpeg, part, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return null; }
        catch (Exception ex) { Program.Log("Stitch.Probe", ex); return null; }
    }

    /// <summary>ffmpeg 옆 ffprobe(없으면 PATH) — 실패/부재는 null(copy 시도 → 실패 시 재인코딩 폴백).</summary>
    /// <remarks>🗂 <see cref="MediaProbeCache"/> 통합 프로브 — 해상도·길이·스트림 규격을 ffprobe 1회로 얻고 파일 지문으로 캐싱(같은 파일 재질의는 프로세스 0회).</remarks>
    private static async Task<StitchProbe?> DefaultProbeAsync(string ffmpeg, string part, CancellationToken ct)
        => (await MediaProbeCache.Shared.GetAsync(ffmpeg, part, ct).ConfigureAwait(false))?.Probe;

    /// <summary>기본 실행기 — ⚡ <see cref="GpuEncodeRunner"/>(NVENC 감지 시 <c>h264_nvenc</c> 치환 → 실패하면 원본 libx264 인자로 재실행 · 꺼져 있으면 그대로 통과).</summary>
    private static Task<bool> DefaultRunAsync(string exe, IReadOnlyList<string> args, CancellationToken ct)
        => GpuEncodeRunner.Shared.RunAsync(exe, args, ct);

    /// <summary>부분 산출물 제거 — 입력과 같은 파일이면 절대 삭제하지 않음(원본 보호).</summary>
    internal static void TryDeleteOutput(string output, string? input)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(input)
                && string.Equals(Path.GetFullPath(output), Path.GetFullPath(input), StringComparison.OrdinalIgnoreCase)) return;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return; }
        TryDelete(output);
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
