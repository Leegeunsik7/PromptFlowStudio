using System.Text;

namespace PromptFlowStudio.Services.Render;

/// <summary>🛡 납품 무결성 결함 — 사용자가 요청했는데 완성본에 실리지 않은 요소 / 완성 파일 실측 이상.</summary>
[Flags]
public enum PhotoStoryDeliveryIssue
{
    None = 0,
    /// <summary>배경 음악을 골랐는데 믹싱되지 않음(음원 준비 실패 · ffmpeg 믹싱 실패).</summary>
    BgmMissing = 1,
    /// <summary>자막 문구가 있는데 화면에 번인되지 않음.</summary>
    SubtitlesMissing = 2,
    /// <summary>브랜드 아웃트로를 켰는데 붙지 않음.</summary>
    OutroMissing = 4,
    /// <summary>전환 효과음을 켰고 전환 포인트가 있는데 들어가지 않음.</summary>
    TransitionSfxMissing = 8,
    /// <summary>소리가 있는 영상 컷의 원본 오디오가 실리지 않음.</summary>
    ClipAudioMissing = 16,
    /// <summary>소리를 믹싱했다고 보고됐는데 완성 파일에 오디오 스트림이 없음.</summary>
    AudioStreamMissing = 32,
    /// <summary>완성 파일 길이가 구성과 다름(컷 누락 · 잘림).</summary>
    DurationDrift = 64,
    /// <summary>완성 파일 해상도가 요청과 다름.</summary>
    ResolutionMismatch = 128,
    /// <summary>완성 파일을 읽을 수 없음(손상).</summary>
    Unreadable = 256,
}

/// <summary>사용자가 요청한 납품 구성 — 이 요소들이 전부 완성본에 실려야 '납품 가능'.</summary>
public sealed record PhotoStoryDeliveryExpectation(bool Bgm, bool Subtitles, bool Outro, bool TransitionSfx, bool ClipAudio, int Width, int Height, double DurationSec);

/// <summary>완성 파일 실측(ffprobe) — 해상도 · 오디오 스트림 유무 · 길이(초).</summary>
public sealed record PhotoStoryDeliveryProbe(int Width, int Height, bool HasAudio, double DurationSec);

/// <summary>
/// 🛡 납품 검수 결과 — <see cref="Probed"/> = 완성 파일 실측까지 했는지(주입 실행기·프로브 없음이면 요청/적용 대조만).
/// <see cref="IsDeliverable"/> false = 요청한 요소가 빠졌거나 파일이 이상함 → 화면은 경고로 표시한다.
/// </summary>
public sealed record PhotoStoryDeliveryReport(bool Probed, PhotoStoryDeliveryIssue Issues, string SummaryKo)
{
    public bool IsDeliverable => Issues == PhotoStoryDeliveryIssue.None;

    /// <summary>🧠 깊이 맵 대체 · 보정 사유(정보 · 납품 가능 여부와 무관) — 없으면 빈 문자열. <see cref="SummaryKo"/> 끝에도 붙는다.</summary>
    public string DepthNoteKo { get; init; } = "";
}

/// <summary>
/// 🛡 포토 스토리 납품 무결성 게이트(순수 함수) — 합본 파이프라인은 일부 단계가 실패해도 영상을 살려 내도록(부분 구제) 설계돼 있어,
/// BGM · 자막 번인 · 아웃트로 · 효과음 · 원본 오디오가 빠진 영상도 '성공'으로 끝난다. 기업 홍보영상을 그대로 납품하면 사고가 되므로,
/// 본 렌더가 끝날 때 '요청한 구성' 과 '실제로 적용된 것 + 완성 파일 실측' 을 대조해 빠진 요소를 명시적으로 보고한다.
/// 영상 자체는 지우지 않는다(부분 구제 보존) — 납품 가능 여부만 판정한다.
/// </summary>
public static class PhotoStoryDeliveryGate
{
    /// <summary>길이 허용 오차(초) — 프레임 정렬 · AAC 프라이밍 · 아웃트로 재인코딩 여유. 이보다 크면 컷 누락/잘림으로 본다.</summary>
    public const double DurationToleranceSec = 0.75;
    /// <summary>길이 허용 오차(비율) — 긴 영상은 절대 오차 대신 이 비율까지 허용.</summary>
    public const double DurationToleranceRatio = 0.03;

    /// <summary>
    /// 요청 구성 산출 — BGM 선택 여부 · 자막 문구 유무 · 아웃트로(켜져 있고 문구/로고가 실제로 있음) · 전환 효과음(켜져 있고 전환 포인트가 있음) ·
    /// 원본 오디오를 살릴 영상 컷 수 · 출력 해상도 · 본편 길이(아웃트로 제외 — 아웃트로는 실제로 붙었을 때만 길이에 더한다).
    /// </summary>
    public static PhotoStoryDeliveryExpectation Expect(PhotoStoryProject project, int width, int height, int audibleVideoCuts, Func<string, bool>? fileExists = null)
    {
        ArgumentNullException.ThrowIfNull(project);
        var cards = project.Cards ?? new();
        var bgm = !string.IsNullOrWhiteSpace(project.BgmId) && !string.Equals(project.BgmId, BuiltInBgmLibraryService.NoneId, StringComparison.OrdinalIgnoreCase);
        var outro = PhotoStoryService.BuildBrandOutro(project) is { } o && o.IsUsable(fileExists ?? File.Exists);
        var sfx = project.TransitionSfx && PhotoStoryComposer.WhipCutIndices(cards).Length > 0;
        return new PhotoStoryDeliveryExpectation(bgm, PhotoStoryComposer.HasAnyCaption(cards), outro, sfx, audibleVideoCuts > 0,
            width, height, PhotoStoryComposer.EstimateSeconds(cards, brandOutro: false));
    }

    /// <summary>
    /// 검수 — 요청(<paramref name="expected"/>) 대 적용(<paramref name="stitch"/> 플래그) 대조 + (<paramref name="probeAttempted"/> 이면) 완성 파일 실측 대조.
    /// 실측을 시도했는데 <paramref name="probe"/> 가 null 이면 '읽을 수 없음'.
    /// </summary>
    public static PhotoStoryDeliveryReport Evaluate(PhotoStoryDeliveryExpectation expected, VideoStitchResult stitch, PhotoStoryDeliveryProbe? probe, bool probeAttempted)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(stitch);
        var issues = PhotoStoryDeliveryIssue.None;
        if (expected.Bgm && !stitch.BgmMixed) issues |= PhotoStoryDeliveryIssue.BgmMissing;
        if (expected.Subtitles && !stitch.SubtitlesBurned) issues |= PhotoStoryDeliveryIssue.SubtitlesMissing;
        if (expected.Outro && !stitch.OutroAppended) issues |= PhotoStoryDeliveryIssue.OutroMissing;
        if (expected.TransitionSfx && !stitch.SfxMixed) issues |= PhotoStoryDeliveryIssue.TransitionSfxMissing;
        if (expected.ClipAudio && !stitch.ClipAudioMixed) issues |= PhotoStoryDeliveryIssue.ClipAudioMissing;
        if (probeAttempted)
        {
            if (probe is null || probe.Width <= 0 || probe.Height <= 0 || !(probe.DurationSec > 0)) issues |= PhotoStoryDeliveryIssue.Unreadable;
            else
            {
                if ((stitch.BgmMixed || stitch.SfxMixed || stitch.ClipAudioMixed || stitch.AudioMuxed) && !probe.HasAudio) issues |= PhotoStoryDeliveryIssue.AudioStreamMissing;
                if (expected.Width > 0 && expected.Height > 0 && (probe.Width != expected.Width || probe.Height != expected.Height)) issues |= PhotoStoryDeliveryIssue.ResolutionMismatch;
                var want = expected.DurationSec + (stitch.OutroAppended ? BrandOutro.DurationSec : 0);
                if (want > 0 && Math.Abs(probe.DurationSec - want) > Math.Max(DurationToleranceSec, want * DurationToleranceRatio)) issues |= PhotoStoryDeliveryIssue.DurationDrift;
            }
        }
        return new PhotoStoryDeliveryReport(probeAttempted, issues, Describe(issues, probeAttempted));
    }

    /// <summary>결함 → 사용자 문구. 결함이 없으면 통과 문구.</summary>
    public static string Describe(PhotoStoryDeliveryIssue issues, bool probed)
    {
        if (issues == PhotoStoryDeliveryIssue.None) return probed ? "✅ 납품 검수 통과(요청 구성 · 완성 파일 실측 일치)" : "✅ 납품 검수 통과(요청 구성 전부 적용)";
        var sb = new StringBuilder(96);
        void Add(PhotoStoryDeliveryIssue flag, string text)
        {
            if ((issues & flag) == 0) return;
            if (sb.Length > 0) sb.Append(" · ");
            sb.Append(text);
        }
        Add(PhotoStoryDeliveryIssue.Unreadable, "완성 파일을 읽을 수 없음");
        Add(PhotoStoryDeliveryIssue.BgmMissing, "배경 음악 누락");
        Add(PhotoStoryDeliveryIssue.SubtitlesMissing, "자막 번인 누락");
        Add(PhotoStoryDeliveryIssue.OutroMissing, "브랜드 아웃트로 누락");
        Add(PhotoStoryDeliveryIssue.TransitionSfxMissing, "전환 효과음 누락");
        Add(PhotoStoryDeliveryIssue.ClipAudioMissing, "영상 원본 오디오 누락");
        Add(PhotoStoryDeliveryIssue.AudioStreamMissing, "오디오 트랙 없음");
        Add(PhotoStoryDeliveryIssue.DurationDrift, "영상 길이가 구성과 다름");
        Add(PhotoStoryDeliveryIssue.ResolutionMismatch, "해상도가 요청과 다름");
        return "⚠ 납품 전 확인 필요 — " + sb.ToString();
    }

    /// <summary>
    /// 🧠 깊이 맵 진단을 납품 요약에 덧붙인다 — 결함(<see cref="PhotoStoryDeliveryReport.Issues"/>)은 그대로(타원 대체 컷도 정상 영상) · 사유만 남긴다.
    /// 진단이 없거나 비어 있으면 같은 보고서를 그대로 돌려준다.
    /// </summary>
    public static PhotoStoryDeliveryReport WithDepthNote(PhotoStoryDeliveryReport report, DepthMaskDiagnostics? depth)
    {
        ArgumentNullException.ThrowIfNull(report);
        if (depth?.SummaryKo is not { Length: > 0 } note) return report;
        return report with { DepthNoteKo = note, SummaryKo = report.SummaryKo + " · " + note };
    }

    /// <summary>기본 실측 —<see cref="MediaProbeService"/>(ffprobe JSON → 실패 시 ffmpeg 배너). 실패는 null.</summary>
    public static async Task<PhotoStoryDeliveryProbe?> ProbeFileAsync(string ffmpeg, string videoPath, CancellationToken ct = default)
    {
        var spec = await new MediaProbeService(() => ffmpeg).ProbeAsync(videoPath, ct).ConfigureAwait(false);
        return spec is null ? null : new PhotoStoryDeliveryProbe(spec.Width, spec.Height, spec.HasAudio, spec.DurationSec);
    }
}
