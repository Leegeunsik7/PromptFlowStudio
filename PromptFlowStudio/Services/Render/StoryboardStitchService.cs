using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using PromptFlowStudio.Services.Engines;

namespace PromptFlowStudio.Services.Render;

/// <summary>스토리보드 합성 컷 1개 — 로컬 영상 · 컷 프롬프트 · 길이(초).</summary>
public sealed record StoryboardStitchCut(string VideoPath, string? Prompt, double DurationSec);

/// <summary>합성 결과 — Normalized=true 면 스트림 복사 실패로 1280x720 정규화 재인코딩. MetaPath = 컷별 프롬프트·타임스탬프 사이드카.</summary>
public sealed record StoryboardStitchResult(bool Ok, string? OutputPath, string? MetaPath, bool Normalized, string Message);

/// <summary>사이드카 컷 항목(<c>.storyboard.json</c>).</summary>
public sealed record StoryboardStitchMetaCut(int Index, string Prompt, double StartSec, double EndSec, string Source);

/// <summary>사이드카 루트 — 생성 시각(UTC) · 총 길이 · 컷 목록.</summary>
public sealed record StoryboardStitchMeta(string Output, DateTime CreatedUtc, double TotalSec, bool Normalized, IReadOnlyList<StoryboardStitchMetaCut> Cuts);

/// <summary>👶 아기 릴스/쇼츠 BGM 종류 — 지정 파일 없으면 ffmpeg lavfi 합성 멜로디(BCL 폴백).</summary>
public enum BabyBgmKind { Lullaby, MusicBox, Acoustic }

/// <summary>📱 15초 성장 릴스/쇼츠 합성 옵션 — 9:16 센터 스마트 크롭 · 컷당 길이 · 아기 안전 BGM 음량.</summary>
public sealed record BabyShortsStitchOptions(int Width, int Height, double CutSec, double TotalSec, BabyBgmKind Bgm, string? BgmPath, double BgmVolume, bool MuxBgm)
{
    public string AspectRatio => Width * 16 == Height * 9 ? "9:16" : Width.ToString(CultureInfo.InvariantCulture) + ":" + Height.ToString(CultureInfo.InvariantCulture);
}

/// <summary>
/// [PromptFlowStudio] 🎬 스토리보드 4컷 자동 합성(Stitch) — 순수 BCL <c>ffmpeg</c> concat demuxer.
///   ▸ 1차: <c>-f concat -safe 0 -c:v copy -c:a copy</c> 무손실 스트림 복사.
///   ▸ 2차(실패/해상도 불일치): <c>scale=1280:720</c>(+레터박스 pad) <c>libx264/aac</c> 정규화 재인코딩.
///   ▸ 산출물 <c>storyboard_{yyyyMMdd_HHmmss}_full20s.mp4</c> — 임시 파일 → 실물 검증(존재·크기&gt;0) 후 원자적 이동.
///   ▸ 사이드카 <c>{output}.storyboard.json</c> — 컷별 프롬프트 · 시작/종료 타임스탬프 보존.
/// </summary>
public sealed class StoryboardStitchService
{
    public const int AutoStitchCutCount = 4;
    public const int NormWidth = 1280, NormHeight = 720;
    public const string FilePrefix = "storyboard_";
    public const string FileSuffix = "_full20s.mp4";
    public const string MetaExt = ".storyboard.json";

    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    private readonly Func<string?> _resolveFfmpeg;
    private readonly FfmpegRunner _run;

    public StoryboardStitchService() : this(null, null) { }

    /// <summary>🛡️ DI 주입 실행기 경유(장중 세이프가드 일원화).</summary>
    public StoryboardStitchService(IProcessRunner processRunner) : this(null, processRunner.AsFfmpegRunner()) { }

    /// <param name="resolveFfmpeg">ffmpeg 경로(null 반환 = 부재). null 이면 <see cref="FfmpegLocator"/>.</param>
    /// <param name="runner">ffmpeg 실행기(테스트 주입). null 이면 <see cref="SystemProcessRunner"/>.</param>
    public StoryboardStitchService(Func<string?>? resolveFfmpeg, FfmpegRunner? runner)
    {
        _resolveFfmpeg = resolveFfmpeg ?? DefaultResolve;
        _run = runner ?? SystemProcessRunner.Shared.AsFfmpegRunner();
    }

    public bool IsFfmpegAvailable => SafeResolve() is not null;

    /// <summary>자동 합성 조건 — 정확히 4컷 · 전부 로컬 산출물 실존.</summary>
    public static bool ShouldAutoStitch(IReadOnlyList<StoryboardStitchCut>? cuts)
    {
        if (cuts is null || cuts.Count != AutoStitchCutCount) return false;
        for (var i = 0; i < cuts.Count; i++)
            if (string.IsNullOrWhiteSpace(cuts[i].VideoPath) || !File.Exists(cuts[i].VideoPath)) return false;
        return true;
    }

    /// <summary>렌더 큐 그룹 완성 시 컷 수집(CutIndex 순) — 프롬프트는 작업 <see cref="PromptFlowStudio.Services.Batch.BatchRenderJob.Prompt"/>.</summary>
    public static bool TryCollectGroupCuts(IReadOnlyList<PromptFlowStudio.Services.Batch.BatchRenderJob> jobs, string? groupId, out StoryboardStitchCut[] cuts)
    {
        cuts = Array.Empty<StoryboardStitchCut>();
        if (!FFmpegVideoStitchService.TryCollectCompletedCuts(jobs, groupId, out var done)) return false;
        var prompts = new Dictionary<string, string>(done.Length, StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < jobs.Count; i++)
            if (FFmpegVideoStitchService.LocalOutputOf(jobs[i]) is { } p) prompts[p] = jobs[i].Prompt;
        cuts = new StoryboardStitchCut[done.Length];
        for (var i = 0; i < done.Length; i++)
            cuts[i] = new StoryboardStitchCut(done[i].VideoPath, prompts.TryGetValue(done[i].VideoPath, out var pr) ? pr : null, done[i].DurationSec);
        return true;
    }

    /// <summary><c>{dir}\storyboard_{yyyyMMdd_HHmmss}_full20s.mp4</c>.</summary>
    public static string BuildOutputPath(string dir, DateTime timestamp) =>
        Path.Combine(dir, FilePrefix + timestamp.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture) + FileSuffix);

    public const string Suffix15 = "_15s.mp4";
    public const string SuffixSingle = "_1cut.mp4";

    /// <summary><c>{dir}\storyboard_{yyyyMMdd_HHmmss}_1cut.mp4</c> — 1컷 단편 최종본.</summary>
    public static string BuildSingleCutOutputPath(string dir, DateTime timestamp) =>
        Path.Combine(dir, FilePrefix + timestamp.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture) + SuffixSingle);

    /// <summary>실제 총 길이 기반 접미사 — ≈15초(12.5~17.5)는 <c>_15s.mp4</c>, 그 외는 <see cref="FileSuffix"/>.</summary>
    public static string DurationSuffix(double totalSec) => totalSec >= 12.5 && totalSec <= 17.5 ? Suffix15 : FileSuffix;

    /// <summary>내보내기 파일명 접미사 — 마스터가 <c>_15s.mp4</c> 면 <c>_15s</c>, 그 외 <c>_full20s</c>.</summary>
    public static string ExportSuffixOf(string? masterPath) =>
        masterPath is not null && masterPath.EndsWith(Suffix15, StringComparison.OrdinalIgnoreCase) ? "_15s" : "_full20s";

    /// <summary>컷 길이 합.</summary>
    public static double TotalSeconds(IReadOnlyList<StoryboardStitchCut>? cuts)
    {
        double s = 0;
        if (cuts is null) return s;
        for (var i = 0; i < cuts.Count; i++) s += cuts[i].DurationSec;
        return s;
    }

    /// <summary><c>{dir}\storyboard_{yyyyMMdd_HHmmss}{_15s|_full20s}.mp4</c> — 실제 총 길이 반영.</summary>
    public static string BuildOutputPath(string dir, DateTime timestamp, double totalSec) =>
        Path.Combine(dir, FilePrefix + timestamp.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture) + DurationSuffix(totalSec));

    /// <summary>concat 목록 텍스트(<see cref="FFmpegVideoStitchService.BuildConcatList"/> 재사용).</summary>
    public static string BuildConcatList(IReadOnlyList<StoryboardStitchCut> cuts)
    {
        var parts = new string[cuts.Count];
        for (var i = 0; i < parts.Length; i++) parts[i] = Path.GetFullPath(cuts[i].VideoPath);
        return FFmpegVideoStitchService.BuildConcatList(parts);
    }

    public static string[] BuildCopyArgs(string listPath, string outputPath) =>
    [
        "-y", "-hide_banner", "-loglevel", "error",
        "-f", "concat", "-safe", "0", "-i", listPath,
        "-c:v", "copy", "-c:a", "copy", "-movflags", "+faststart", outputPath,
    ];

    public static string[] BuildNormalizeArgs(string listPath, string outputPath) =>
    [
        "-y", "-hide_banner", "-loglevel", "error",
        "-f", "concat", "-safe", "0", "-i", listPath,
        "-vf", "scale=1280:720:force_original_aspect_ratio=decrease,pad=1280:720:(ow-iw)/2:(oh-ih)/2,setsar=1",
        "-c:v", "libx264", "-preset", "veryfast", "-crf", "18", "-pix_fmt", "yuv420p",
        "-c:a", "aac", "-b:a", "192k", "-movflags", "+faststart", outputPath,
    ];

    /// <summary>
    /// ✂️ 워터마크 크롭 필터(원본 해상도 유지) — 105% 확대 후 좌상단 기준 원본 크기로 잘라 우측·하단 가장자리 ≈4.8% 제거
    /// (레퍼런스 이미지 우측 하단 모서리 워터마크 제거). 짝수 정렬.
    /// </summary>
    public const string WatermarkCropFilter =
        "scale=iw*21/20:ih*21/20,crop=trunc(iw*10/21+0.5)*2:trunc(ih*10/21+0.5)*2:0:0,setsar=1";   // 105% → 원본 크기(짝수 반올림 · 832x480/1280x720/세로 검증)

    /// <summary>정규화 폴백용 워터마크 크롭 — 1344x756(105%) 커버 확대 → 좌상단 기준 1280x720 크롭.</summary>
    public const string WatermarkCropNormalizeFilter =
        "scale=1344:756:force_original_aspect_ratio=increase,crop=1280:720:0:0,setsar=1";

    /// <summary>✂️ 최종 합본 워터마크 자동 크롭(105% 안전 확대) — DI 등록 인스턴스는 <see cref="WatermarkCropDefault"/>(기본 ON).</summary>
    public bool WatermarkCrop { get => _watermarkCrop && ReadLive(WatermarkCropLive, true); init => _watermarkCrop = value; }
    private readonly bool _watermarkCrop;

    /// <summary>🎛️ 워터마크 크롭 라이브 토글(UI · EngineConfigService) — init 값(DI 기본 ON)과 AND(UI OFF 즉시 반영).</summary>
    public Func<bool>? WatermarkCropLive { get; init; }

    /// <summary>🎛️ 시네마틱 색보정 + 1080p 샤프닝 마스터링 라이브 토글 — <see cref="CinematicGrading"/>·<see cref="Upscale1080"/> init 값과 AND.</summary>
    public Func<bool>? MasteringLive { get; init; }

    private static bool ReadLive(Func<bool>? live, bool fallback)
    {
        if (live is null) return fallback;
        try { return live(); }
        catch (Exception ex) { Program.Log("StoryboardStitch.LiveToggle", ex); return fallback; }
    }

    /// <summary>워터마크 크롭 기본값 — 환경변수 <c>PFS_WATERMARK_CROP</c> 가 0/off/false 면 OFF, 그 외 ON.</summary>
    public static bool WatermarkCropDefault() => EnvFlagDefaultOn("PFS_WATERMARK_CROP");

    /// <summary>기본 ON 환경 토글 — 값이 0/off/false 면 OFF, 비었거나 그 외 ON.</summary>
    public static bool EnvFlagDefaultOn(string name)
    {
        var v = Environment.GetEnvironmentVariable(name);
        if (string.IsNullOrWhiteSpace(v)) return true;
        v = v.Trim();
        return !(v == "0" || v.Equals("off", StringComparison.OrdinalIgnoreCase) || v.Equals("false", StringComparison.OrdinalIgnoreCase));
    }

    // ══════════════════════ 🎬 시네마틱 CF 마스터링 ══════════════════════
    public const int MasterWidth = 1920, MasterHeight = 1080, MasterFps = 24;
    public const double CrossfadeSec = 0.35, FadeInSec = 0.4, FadeOutSec = 0.6;

    /// <summary>1080p 커버 업스케일(lanczos) — 832x480 등 생성본을 1920x1080 으로(종횡비 차이는 중앙 크롭).</summary>
    public const string UpscaleFilter = "scale=1920:1080:force_original_aspect_ratio=increase:flags=lanczos,crop=1920:1080";

    /// <summary>미세 선명도(업스케일 뒤 디테일 복원).</summary>
    public const string SharpenFilter = "unsharp=5:5:0.6:3:3:0.0";

    /// <summary>기업 홍보 CF 색감 — 미세 S-커브(암부 -0.03 · 명부 +0.03) 대비 + 은은한 비네팅.</summary>
    public const string GradingFilter = "curves=all='0/0 0.25/0.22 0.5/0.5 0.75/0.78 1/1',vignette=angle=PI/6";

    /// <summary>🎨 시네마틱 색보정(기본 ON — DI).</summary>
    public bool CinematicGrading { get => _cinematicGrading && ReadLive(MasteringLive, true); init => _cinematicGrading = value; }
    private readonly bool _cinematicGrading;

    /// <summary>🖥️ 1920x1080 lanczos 업스케일 + unsharp(기본 ON — DI).</summary>
    public bool Upscale1080 { get => _upscale1080 && ReadLive(MasteringLive, true); init => _upscale1080 = value; }
    private readonly bool _upscale1080;

    /// <summary>🎞️ 컷 사이 0.35초 크로스 디졸브 + 시작 0.4초 페이드 인 · 종료 0.6초 페이드 아웃(기본 ON — DI).</summary>
    public bool CrossfadeTransitions { get; init; }

    /// <summary>마스터링 경로 사용 여부(색보정 · 업스케일 · 디졸브 중 하나라도 ON).</summary>
    public bool UsesMaster => CinematicGrading || Upscale1080 || CrossfadeTransitions;

    private static double CutSec(StoryboardStitchCut c) => c.DurationSec > 0 && double.IsFinite(c.DurationSec) ? c.DurationSec : 5d;

    /// <summary>마스터 총 길이 — 컷 길이 합 − 디졸브 겹침((n−1)×0.35s, 디졸브 OFF 면 0).</summary>
    public double MasterDuration(IReadOnlyList<StoryboardStitchCut> cuts)
    {
        double s = 0;
        for (var i = 0; i < cuts.Count; i++) s += CutSec(cuts[i]);
        return CrossfadeTransitions && cuts.Count > 1 ? s - (cuts.Count - 1) * CrossfadeSec : s;
    }

    private static string F(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);

    /// <summary>합본 후 공통 마감 필터(색보정 → 선명도 → 페이드) — 없으면 빈 문자열.</summary>
    private string BuildFinishChain(double totalSec)
    {
        var sb = new StringBuilder(160);
        if (CinematicGrading) sb.Append(GradingFilter);
        if (Upscale1080) { if (sb.Length > 0) sb.Append(','); sb.Append(SharpenFilter); }
        if (CrossfadeTransitions)
        {
            if (sb.Length > 0) sb.Append(',');
            sb.Append("fade=t=in:st=0:d=").Append(F(FadeInSec));
            sb.Append(",fade=t=out:st=").Append(F(Math.Max(0, totalSec - FadeOutSec))).Append(":d=").Append(F(FadeOutSec));
        }
        return sb.ToString();
    }

    /// <summary>
    /// 🎬 마스터 인자 — 컷별 [워터마크 크롭] → 1080p lanczos(또는 1280x720 레터박스) · 24fps CFR · 정확한 길이(tpad 복제 + trim)
    /// → 0.35초 <c>xfade=transition=fade</c> 체인(또는 하드 concat) → 색보정 · unsharp · 페이드 인/아웃. 영상 전용(<c>-an</c> — Wan 컷은 무음,
    /// 나레이션 · BGM 은 BGM/자막 합본 경로가 담당).
    /// </summary>
    public string[] BuildMasterArgs(IReadOnlyList<StoryboardStitchCut> cuts, string outputPath)
    {
        ArgumentNullException.ThrowIfNull(cuts);
        var inv = CultureInfo.InvariantCulture;
        var args = new List<string>(16 + cuts.Count * 2) { "-y", "-hide_banner", "-loglevel", "error" };
        for (var i = 0; i < cuts.Count; i++) { args.Add("-i"); args.Add(Path.GetFullPath(cuts[i].VideoPath)); }
        var g = new StringBuilder(256 * cuts.Count + 256);
        var fit = Upscale1080 ? UpscaleFilter : "scale=1280:720:force_original_aspect_ratio=decrease,pad=1280:720:(ow-iw)/2:(oh-ih)/2";
        for (var i = 0; i < cuts.Count; i++)
        {
            g.Append('[').Append(i.ToString(inv)).Append(":v]");
            if (WatermarkCrop) g.Append(WatermarkCropFilter).Append(',');
            g.Append(fit).Append(",setsar=1,fps=").Append(MasterFps.ToString(inv)).Append(",format=yuv420p,tpad=stop_mode=clone:stop_duration=1,trim=duration=")
             .Append(F(CutSec(cuts[i]))).Append(",setpts=PTS-STARTPTS[v").Append(i.ToString(inv)).Append("];");
        }
        string last;
        if (cuts.Count == 1) last = "v0";
        else if (CrossfadeTransitions)
        {
            double offset = 0;
            last = "v0";
            for (var i = 1; i < cuts.Count; i++)
            {
                offset += CutSec(cuts[i - 1]) - CrossfadeSec;
                var o = "x" + i.ToString(inv);
                g.Append('[').Append(last).Append("][v").Append(i.ToString(inv)).Append("]xfade=transition=fade:duration=").Append(F(CrossfadeSec))
                 .Append(":offset=").Append(F(offset)).Append('[').Append(o).Append("];");
                last = o;
            }
        }
        else
        {
            for (var i = 0; i < cuts.Count; i++) g.Append("[v").Append(i.ToString(inv)).Append(']');
            g.Append("concat=n=").Append(cuts.Count.ToString(inv)).Append(":v=1:a=0[cat];");
            last = "cat";
        }
        var finish = BuildFinishChain(MasterDuration(cuts));
        g.Append('[').Append(last).Append(']').Append(finish.Length > 0 ? finish : "null").Append(",format=yuv420p[vout]");
        args.Add("-filter_complex"); args.Add(g.ToString());
        args.AddRange(new[] { "-map", "[vout]", "-an", "-c:v", "libx264", "-preset", "fast", "-crf", "18", "-pix_fmt", "yuv420p",
            "-r", MasterFps.ToString(inv), "-movflags", "+faststart", outputPath });
        return args.ToArray();
    }

    /// <summary>
    /// BGM/자막 합본 경로(이미 하드 concat 된 단일 영상)용 마스터 필터 — [워터마크 크롭] → [1080p 업스케일] → 색보정 · unsharp · 페이드.
    /// 전부 OFF 면 null(재인코딩 생략).
    /// </summary>
    public string? BuildExtrasVideoFilter(double totalSec)
    {
        var sb = new StringBuilder(320);
        if (WatermarkCrop) sb.Append(WatermarkCropFilter);
        if (Upscale1080) { if (sb.Length > 0) sb.Append(','); sb.Append(UpscaleFilter).Append(",setsar=1"); }
        var finish = BuildFinishChain(totalSec > 0 && double.IsFinite(totalSec) ? totalSec : 0);
        if (finish.Length > 0) { if (sb.Length > 0) sb.Append(','); sb.Append(finish); }
        return sb.Length == 0 ? null : sb.ToString();
    }

    private string MasterLabel()
    {
        var sb = new StringBuilder(64);
        if (Upscale1080) sb.Append("1080p");
        if (CrossfadeTransitions) { if (sb.Length > 0) sb.Append(" · "); sb.Append("디졸브 0.35s"); }
        if (CinematicGrading) { if (sb.Length > 0) sb.Append(" · "); sb.Append("색보정"); }
        if (WatermarkCrop) { if (sb.Length > 0) sb.Append(" · "); sb.Append("워터마크 크롭"); }
        return sb.ToString();
    }

    /// <summary>원본 해상도 유지 + 워터마크 크롭 재인코딩(스트림 복사 대신 1차 시도).</summary>
    public static string[] BuildWatermarkCropArgs(string listPath, string outputPath) =>
    [
        "-y", "-hide_banner", "-loglevel", "error",
        "-f", "concat", "-safe", "0", "-i", listPath,
        "-vf", WatermarkCropFilter,
        "-c:v", "libx264", "-preset", "veryfast", "-crf", "18", "-pix_fmt", "yuv420p",
        "-c:a", "aac", "-b:a", "192k", "-movflags", "+faststart", outputPath,
    ];

    /// <summary>1280x720 정규화 + 워터마크 크롭(해상도 불일치 폴백).</summary>
    public static string[] BuildWatermarkCropNormalizeArgs(string listPath, string outputPath) =>
    [
        "-y", "-hide_banner", "-loglevel", "error",
        "-f", "concat", "-safe", "0", "-i", listPath,
        "-vf", WatermarkCropNormalizeFilter,
        "-c:v", "libx264", "-preset", "veryfast", "-crf", "18", "-pix_fmt", "yuv420p",
        "-c:a", "aac", "-b:a", "192k", "-movflags", "+faststart", outputPath,
    ];

    /// <summary>컷별 누적 타임스탬프 메타(길이 0 이하는 5초 가정).</summary>
    public static StoryboardStitchMeta BuildMeta(IReadOnlyList<StoryboardStitchCut> cuts, string outputPath, bool normalized, DateTime createdUtc)
        => BuildMeta(cuts, outputPath, normalized, createdUtc, 0);

    /// <param name="overlapSec">컷 사이 디졸브 겹침(초) — 다음 컷 시작이 그만큼 앞당겨진다.</param>
    public static StoryboardStitchMeta BuildMeta(IReadOnlyList<StoryboardStitchCut> cuts, string outputPath, bool normalized, DateTime createdUtc, double overlapSec)
    {
        var list = new List<StoryboardStitchMetaCut>(cuts.Count);
        var t = 0d;
        for (var i = 0; i < cuts.Count; i++)
        {
            var d = cuts[i].DurationSec > 0 ? cuts[i].DurationSec : 5d;
            list.Add(new StoryboardStitchMetaCut(i + 1, cuts[i].Prompt?.Trim() ?? "", Math.Round(t, 3), Math.Round(t + d, 3), Path.GetFileName(cuts[i].VideoPath)));
            t += i < cuts.Count - 1 ? d - overlapSec : d;
        }
        return new StoryboardStitchMeta(Path.GetFileName(outputPath), createdUtc, Math.Round(t, 3), normalized, list);
    }

    /// <summary>컷 합성 — 스트림 복사 우선, 실패 시 1280x720 정규화. 결과 파일 실물 검증 후 원자적 확정.</summary>
    public async Task<StoryboardStitchResult> StitchAsync(IReadOnlyList<StoryboardStitchCut> cuts, string outputPath, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(cuts);
        if (string.IsNullOrWhiteSpace(outputPath)) return new(false, null, null, false, "출력 경로가 비어 있습니다.");
        if (cuts.Count == 0) return new(false, null, null, false, "합칠 컷이 없습니다.");
        for (var i = 0; i < cuts.Count; i++)
            if (string.IsNullOrWhiteSpace(cuts[i].VideoPath) || !File.Exists(cuts[i].VideoPath))
                return new(false, null, null, false, "컷 파일 누락: " + cuts[i].VideoPath);

        var ffmpeg = SafeResolve();
        if (ffmpeg is null) return new(false, null, null, false, "ffmpeg 미감지 — 환경설정에서 FFmpeg 경로를 지정하세요.");

        var full = Path.GetFullPath(outputPath);
        var dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var temp = full + ".part.mp4";
        var list = full + ".concat.txt";
        try
        {
            // 🎬 시네마틱 마스터(1080p · 디졸브 · 색보정) 우선 — 실패 시 기존 크롭/복사 → 정규화 폴백
            if (UsesMaster)
            {
                var mastered = await SafeRunAsync(ffmpeg, BuildMasterArgs(cuts, temp), ct).ConfigureAwait(false) && IsValidOutput(temp);
                if (ct.IsCancellationRequested) { TryDelete(temp); return new(false, null, null, false, "취소됨"); }
                if (mastered)
                {
                    File.Move(temp, full, overwrite: true);
                    if (IsValidOutput(full))
                    {
                        var overlap = CrossfadeTransitions && cuts.Count > 1 ? CrossfadeSec : 0;
                        string? mp = full + MetaExt;
                        try { File.WriteAllText(mp, JsonSerializer.Serialize(BuildMeta(cuts, full, false, DateTime.UtcNow, overlap), JsonOpts), new UTF8Encoding(false)); }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Program.Log("StoryboardStitch.Meta", ex); mp = null; }
                        return new(true, full, mp, false, cuts.Count.ToString(CultureInfo.InvariantCulture) + "컷 시네마틱 마스터 합성 완료(" + MasterLabel() + ")");
                    }
                }
                TryDelete(temp);
                Program.Log("StoryboardStitch.Master", new InvalidOperationException("시네마틱 마스터 실패 → 기본 합본 폴백"));
            }
            File.WriteAllText(list, BuildConcatList(cuts), new UTF8Encoding(false));
            var normalized = false;
            var crop = WatermarkCrop;
            var ok = await SafeRunAsync(ffmpeg, crop ? BuildWatermarkCropArgs(list, temp) : BuildCopyArgs(list, temp), ct).ConfigureAwait(false) && IsValidOutput(temp);
            if (!ok && !ct.IsCancellationRequested)
            {
                TryDelete(temp);
                normalized = true;
                ok = await SafeRunAsync(ffmpeg, crop ? BuildWatermarkCropNormalizeArgs(list, temp) : BuildNormalizeArgs(list, temp), ct).ConfigureAwait(false) && IsValidOutput(temp);
            }
            if (ct.IsCancellationRequested) { TryDelete(temp); return new(false, null, null, normalized, "취소됨"); }
            if (!ok) { TryDelete(temp); return new(false, null, null, normalized, "ffmpeg 합성 실패(스트림 복사 · 정규화 재인코딩 모두 실패)."); }

            File.Move(temp, full, overwrite: true);
            if (!IsValidOutput(full)) return new(false, null, null, normalized, "합성 산출물 검증 실패: " + Path.GetFileName(full));

            string? metaPath = full + MetaExt;
            try { File.WriteAllText(metaPath, JsonSerializer.Serialize(BuildMeta(cuts, full, normalized, DateTime.UtcNow), JsonOpts), new UTF8Encoding(false)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Program.Log("StoryboardStitch.Meta", ex); metaPath = null; }

            var n = cuts.Count.ToString(CultureInfo.InvariantCulture);
            return new(true, full, metaPath, normalized, n + "컷 마스터 합성 완료" + (normalized ? "(1280x720 정규화)" : crop ? "" : "(스트림 복사)") + (crop ? "(워터마크 크롭 105%)" : ""));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Program.Log("StoryboardStitch", ex);
            TryDelete(temp);
            return new(false, null, null, false, "합성 실패: " + ex.Message);
        }
        finally { TryDelete(list); }
    }

    // ══════════════════════ 📱 15초 성장 릴스/쇼츠(9:16) ══════════════════════
    public const int ShortsWidth = 1080, ShortsHeight = 1920;
    public const double ShortsTotalSec = 15d;
    public const double BabySafeBgmVolume = 0.25;
    public const string ShortsSuffix = "_baby_shorts15s.mp4";

    /// <summary>아기 쇼츠 옵션 — 1080x1920 · 컷당 15/n초 · 볼륨 0.05~0.5 클램프(아기 안전 기본 0.25).</summary>
    public static BabyShortsStitchOptions BuildBabyShortsOptions(int cutCount = AutoStitchCutCount, BabyBgmKind bgm = BabyBgmKind.Lullaby, string? bgmPath = null, double bgmVolume = BabySafeBgmVolume)
    {
        var n = cutCount > 0 ? cutCount : AutoStitchCutCount;
        var vol = double.IsFinite(bgmVolume) ? Math.Clamp(bgmVolume, 0.05, 0.5) : BabySafeBgmVolume;
        var path = string.IsNullOrWhiteSpace(bgmPath) ? null : bgmPath;
        return new BabyShortsStitchOptions(ShortsWidth, ShortsHeight, Math.Round(ShortsTotalSec / n, 3), ShortsTotalSec, bgm, path, vol, true);
    }

    public static string BuildShortsOutputPath(string dir, DateTime timestamp) =>
        Path.Combine(dir, FilePrefix + timestamp.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture) + ShortsSuffix);

    /// <summary>컷별 outpoint 가 지정된 concat 목록(컷당 CutSec 트림).</summary>
    public static string BuildTrimmedConcatList(IReadOnlyList<StoryboardStitchCut> cuts, double cutSec)
    {
        var sec = cutSec.ToString("0.###", CultureInfo.InvariantCulture);
        var sb = new StringBuilder(cuts.Count * 96);
        for (var i = 0; i < cuts.Count; i++)
            sb.Append("file '").Append(Path.GetFullPath(cuts[i].VideoPath).Replace('\\', '/').Replace("'", "'\\''", StringComparison.Ordinal)).Append("'\n")
              .Append("outpoint ").Append(sec).Append('\n');
        return sb.ToString();
    }

    /// <summary>BGM 폴백 — lavfi aevalsrc 아르페지오(자장가 · 오르골 · 어쿠스틱), 감쇠 엔벨로프.</summary>
    public static string BuildSynthBgmSource(BabyBgmKind kind, double totalSec)
    {
        var (a, b, c, d, rate, decay) = kind switch
        {
            BabyBgmKind.MusicBox => ("1046.5", "1318.5", "1568", "1318.5", "0.25", "6"),
            BabyBgmKind.Acoustic => ("196", "246.94", "293.66", "246.94", "0.5", "2.5"),
            _ => ("523.25", "659.25", "783.99", "659.25", "0.5", "3"),
        };
        var dur = totalSec.ToString("0.###", CultureInfo.InvariantCulture);
        var cyc = "mod(t\\," + rate + "*4)";
        return "aevalsrc=0.3*sin(2*PI*t*if(lt(" + cyc + "\\," + rate + ")\\," + a
            + "\\,if(lt(" + cyc + "\\," + rate + "*2)\\," + b
            + "\\,if(lt(" + cyc + "\\," + rate + "*3)\\," + c + "\\," + d + "))))*exp(-" + decay + "*mod(t\\," + rate + ")):s=44100:d=" + dur;
    }

    /// <summary>9:16 쇼츠 ffmpeg 인자 — 센터 스마트 크롭(cover→crop) · 15초 · BGM 믹스(볼륨·페이드).</summary>
    public static string[] BuildVerticalShortsArgs(string listPath, string outputPath, BabyShortsStitchOptions o)
    {
        var w = o.Width.ToString(CultureInfo.InvariantCulture);
        var h = o.Height.ToString(CultureInfo.InvariantCulture);
        var total = o.TotalSec.ToString("0.###", CultureInfo.InvariantCulture);
        var vol = o.BgmVolume.ToString("0.###", CultureInfo.InvariantCulture);
        var fadeOut = Math.Max(0, o.TotalSec - 1.5).ToString("0.###", CultureInfo.InvariantCulture);
        var args = new List<string>(48) { "-y", "-hide_banner", "-loglevel", "error", "-f", "concat", "-safe", "0", "-i", listPath };
        if (o.MuxBgm)
        {
            if (o.BgmPath is { } bgm) { args.Add("-stream_loop"); args.Add("-1"); args.Add("-i"); args.Add(bgm); }
            else { args.Add("-f"); args.Add("lavfi"); args.Add("-i"); args.Add(BuildSynthBgmSource(o.Bgm, o.TotalSec)); }
        }
        var vf = "[0:v]scale=" + w + ":" + h + ":force_original_aspect_ratio=increase,crop=" + w + ":" + h + ",setsar=1,fps=30[v]";
        args.Add("-filter_complex");
        args.Add(o.MuxBgm
            ? vf + ";[1:a]volume=" + vol + ",afade=t=in:st=0:d=1,afade=t=out:st=" + fadeOut + ":d=1.5[a]"
            : vf);
        args.Add("-map"); args.Add("[v]");
        if (o.MuxBgm) { args.Add("-map"); args.Add("[a]"); args.Add("-c:a"); args.Add("aac"); args.Add("-b:a"); args.Add("128k"); }
        else args.Add("-an");
        args.AddRange(new[] { "-t", total, "-c:v", "libx264", "-preset", "veryfast", "-crf", "18", "-pix_fmt", "yuv420p", "-movflags", "+faststart", outputPath });
        return args.ToArray();
    }

    /// <summary>📱 15초 성장 릴스/쇼츠로 묶기 — 4컷 × 3.75s · 9:16 · BGM. 실물 검증 후 원자적 확정.</summary>
    public async Task<StoryboardStitchResult> StitchBabyShortsAsync(IReadOnlyList<StoryboardStitchCut> cuts, string outputPath, BabyShortsStitchOptions options, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(cuts);
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(outputPath)) return new(false, null, null, false, "출력 경로가 비어 있습니다.");
        if (cuts.Count == 0) return new(false, null, null, false, "합칠 컷이 없습니다.");
        for (var i = 0; i < cuts.Count; i++)
            if (string.IsNullOrWhiteSpace(cuts[i].VideoPath) || !File.Exists(cuts[i].VideoPath))
                return new(false, null, null, false, "컷 파일 누락: " + cuts[i].VideoPath);
        var ffmpeg = SafeResolve();
        if (ffmpeg is null) return new(false, null, null, false, "ffmpeg 미감지 — 환경설정에서 FFmpeg 경로를 지정하세요.");

        var opts = options.BgmPath is { } bp && !File.Exists(bp) ? options with { BgmPath = null } : options;
        var full = Path.GetFullPath(outputPath);
        var dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var temp = full + ".part.mp4";
        var list = full + ".concat.txt";
        try
        {
            File.WriteAllText(list, BuildTrimmedConcatList(cuts, opts.CutSec), new UTF8Encoding(false));
            var ok = await SafeRunAsync(ffmpeg, BuildVerticalShortsArgs(list, temp, opts), ct).ConfigureAwait(false) && IsValidOutput(temp);
            if (!ok && !ct.IsCancellationRequested && opts.MuxBgm)
            {
                TryDelete(temp);   // [부분 구제] BGM 실패 시 무음 9:16 으로 재시도
                ok = await SafeRunAsync(ffmpeg, BuildVerticalShortsArgs(list, temp, opts with { MuxBgm = false }), ct).ConfigureAwait(false) && IsValidOutput(temp);
            }
            if (ct.IsCancellationRequested) { TryDelete(temp); return new(false, null, null, true, "취소됨"); }
            if (!ok) { TryDelete(temp); return new(false, null, null, true, "ffmpeg 9:16 쇼츠 합성 실패."); }
            File.Move(temp, full, overwrite: true);
            if (!IsValidOutput(full)) return new(false, null, null, true, "쇼츠 산출물 검증 실패: " + Path.GetFileName(full));

            var trimmed = new StoryboardStitchCut[cuts.Count];
            for (var i = 0; i < trimmed.Length; i++) trimmed[i] = cuts[i] with { DurationSec = opts.CutSec };
            string? metaPath = full + MetaExt;
            try { File.WriteAllText(metaPath, JsonSerializer.Serialize(BuildMeta(trimmed, full, true, DateTime.UtcNow), JsonOpts), new UTF8Encoding(false)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Program.Log("StoryboardStitch.ShortsMeta", ex); metaPath = null; }
            return new(true, full, metaPath, true, "📱 15초 성장 쇼츠 완성(1080x1920 · " + opts.AspectRatio + ")");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Program.Log("StoryboardStitch.Shorts", ex);
            TryDelete(temp);
            return new(false, null, null, true, "쇼츠 합성 실패: " + ex.Message);
        }
        finally { TryDelete(list); }
    }

    private static bool IsValidOutput(string path)
    {
        try { return File.Exists(path) && new FileInfo(path).Length > 0; }
        catch (IOException) { return false; }
    }

    private async Task<bool> SafeRunAsync(string exe, string[] args, CancellationToken ct)
    {
        try { return await _run(exe, args, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return false; }
        catch (Exception ex) { Program.Log("StoryboardStitch.Run", ex); return false; }
    }

    private string? SafeResolve()
    {
        try { return _resolveFfmpeg(); }
        catch (Exception ex) { Program.Log("StoryboardStitch.Resolve", ex); return null; }
    }

    private static string? DefaultResolve() => FfmpegLocator.Locate().Path;

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
