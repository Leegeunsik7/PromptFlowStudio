using System.Globalization;
using System.Text;
using PromptFlowStudio.Services.Engines;   // SystemProcessRunner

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
public sealed record PhotoStoryDeliveryProbe(int Width, int Height, bool HasAudio, double DurationSec)
{
    /// <summary>🎞 14차 — 영상 패킷의 서로 다른 PTS 수(= 실제 프레임 수). 0 = 실측 안 함(프레임 문구 생략).</summary>
    public int Frames { get; init; }
    /// <summary>🎞 정렬한 PTS 간격이 전부 같은지(CFR 균일) — <see cref="Frames"/> 가 0 이면 의미 없음.</summary>
    public bool PtsUniform { get; init; }
}

/// <summary>
/// 🛡 납품 검수 결과 — <see cref="Probed"/> = 완성 파일 실측까지 했는지(주입 실행기·프로브 없음이면 요청/적용 대조만).
/// <see cref="IsDeliverable"/> false = 요청한 요소가 빠졌거나 파일이 이상함 → 화면은 경고로 표시한다.
/// </summary>
public sealed record PhotoStoryDeliveryReport(bool Probed, PhotoStoryDeliveryIssue Issues, string SummaryKo)
{
    public bool IsDeliverable => Issues == PhotoStoryDeliveryIssue.None;

    /// <summary>🧠 깊이 맵 대체 · 보정 사유(정보 · 납품 가능 여부와 무관) — 없으면 빈 문자열. <see cref="SummaryKo"/> 끝에도 붙는다.</summary>
    public string DepthNoteKo { get; init; } = "";

    /// <summary>♻ 14차 — 컷 캐시 적중/재렌더 비율(정보) — 캐시가 꺼져 있으면 빈 문자열.</summary>
    public string CacheNoteKo { get; init; } = "";

    /// <summary>🎞 14차 — 프레임 균일성(실측 프레임/이론 프레임 · PTS 균일, 정보) — 프레임을 실측하지 않았으면 빈 문자열.</summary>
    public string FrameNoteKo { get; init; } = "";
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

    /// <summary>
    /// 🎞 14차 — 본편(+ 실제로 붙은 아웃트로) 이론 프레임 수: 컷마다 <c>round(길이 × 24)</c> 합 − 휩 팬 전환마다 겹침 <c>round(0.30 × 24)</c> = 7프레임.
    /// 8컷 × 3초 · 휩 팬 1곳 = 576 − 7 = 569(실 ffmpeg 회귀 가드와 같은 값). 카드가 없으면 0.
    /// </summary>
    public static int ExpectedFrames(IReadOnlyList<PhotoStoryCard> cards, bool outroAppended)
    {
        ArgumentNullException.ThrowIfNull(cards);
        if (cards.Count == 0) return 0;
        const int Fps = MotionFilterCompiler.StandardFps;
        var frames = 0;
        for (var i = 0; i < cards.Count; i++) frames += MotionFilterCompiler.StillFrameCount(PhotoStoryComposer.ClampDuration(cards[i].DurationSec), Fps);
        frames -= PhotoStoryComposer.WhipCutIndices(cards).Length * MotionFilterCompiler.StillFrameCount(MotionFilterCompiler.WhipPanTransitionSec, Fps);
        if (outroAppended) frames += MotionFilterCompiler.StillFrameCount(BrandOutro.DurationSec, Fps);
        return Math.Max(0, frames);
    }

    /// <summary>
    /// ♻ 14차 — 컷 캐시 적중/재렌더 비율을 납품 요약에 덧붙인다(정보 · 결함 불변). 캐시가 꺼져 있거나 컷이 없으면 그대로.
    /// 문구: <c>♻ 캐시 적중 3/5컷 · 재렌더 2/5컷(적중률 60%)</c> — 렌더 문구의 <c>♻ 컷 캐시 N컷 재사용</c> 과 겹치지 않는 형식.
    /// 이미 붙어 있으면(같은 보고서에 두 번 호출) 다시 붙이지 않는다.
    /// </summary>
    public static PhotoStoryDeliveryReport WithCacheNote(PhotoStoryDeliveryReport report, bool cacheEnabled, int reusedCuts, int totalCuts)
    {
        ArgumentNullException.ThrowIfNull(report);
        if (!cacheEnabled || totalCuts <= 0 || report.CacheNoteKo.Length > 0) return report;
        var hits = Math.Clamp(reusedCuts, 0, totalCuts);
        var inv = CultureInfo.InvariantCulture;
        var total = totalCuts.ToString(inv);
        var pct = (int)Math.Round(hits * 100.0 / totalCuts, MidpointRounding.AwayFromZero);
        var note = "♻ 캐시 적중 " + hits.ToString(inv) + "/" + total + "컷 · 재렌더 " + (totalCuts - hits).ToString(inv) + "/" + total + "컷(적중률 " + pct.ToString(inv) + "%)";
        return report with { CacheNoteKo = note, SummaryKo = report.SummaryKo + " · " + note };
    }

    /// <summary>
    /// 🎞 14차 — 프레임 균일성(실측 프레임/이론 프레임 · PTS 간격)을 납품 요약에 덧붙인다(정보 · 결함 불변 — 길이 이탈은 종전 <see cref="PhotoStoryDeliveryIssue.DurationDrift"/> 가 판정).
    /// 실측 프레임이 없거나(0) 이론값이 없으면 그대로. 일치 + 균일 = <c>🎞 프레임 569/569 균일</c>, 아니면 <c>⚠ 프레임 568/569 불일치 · PTS 불균일</c>.
    /// </summary>
    public static PhotoStoryDeliveryReport WithFrameNote(PhotoStoryDeliveryReport report, PhotoStoryDeliveryProbe? probe, int expectedFrames)
    {
        ArgumentNullException.ThrowIfNull(report);
        if (probe is not { Frames: > 0 } || expectedFrames <= 0 || report.FrameNoteKo.Length > 0) return report;
        var inv = CultureInfo.InvariantCulture;
        var counts = probe.Frames.ToString(inv) + "/" + expectedFrames.ToString(inv);
        var match = probe.Frames == expectedFrames;
        var note = match && probe.PtsUniform
            ? "🎞 프레임 " + counts + " 균일"
            : "⚠ 프레임 " + counts + (match ? "" : " 불일치") + (probe.PtsUniform ? "" : " · PTS 불균일");
        return report with { FrameNoteKo = note, SummaryKo = report.SummaryKo + " · " + note };
    }

    /// <summary>
    /// 🎞 ffprobe <c>packet=pts</c> CSV → (서로 다른 PTS 수, 정렬 후 간격이 전부 같은지). 숫자가 아닌 줄(N/A · 빈 줄)은 건너뛴다.
    /// PTS 가 2개 미만이면 균일 판정 불가(false).
    /// </summary>
    public static (int Distinct, bool Uniform) ParsePacketPts(string? csv)
    {
        if (string.IsNullOrEmpty(csv)) return (0, false);
        var set = new SortedSet<long>();
        foreach (var raw in csv.Split('\n'))
        {
            var t = raw.Trim().TrimEnd(',');
            if (long.TryParse(t, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v)) set.Add(v);
        }
        var uniform = set.Count > 1;
        long prev = long.MinValue, step = 0;
        foreach (var v in set)
        {
            if (prev != long.MinValue)
            {
                var d = v - prev;
                if (step == 0) step = d;
                else if (d != step) { uniform = false; break; }
            }
            prev = v;
        }
        return (set.Count, uniform);
    }

    /// <summary>
    /// 기본 실측 —<see cref="MediaProbeService"/>(ffprobe JSON → 실패 시 ffmpeg 배너). 실패는 null.
    /// 🎞 14차 — ffprobe 패킷 PTS(디코딩 없음 · 헤더만)로 프레임 수 · 균일성도 잰다. 그 단계 실패는 <see cref="PhotoStoryDeliveryProbe.Frames"/> = 0(문구 생략 · 판정 불변).
    /// </summary>
    public static async Task<PhotoStoryDeliveryProbe?> ProbeFileAsync(string ffmpeg, string videoPath, CancellationToken ct = default)
    {
        var spec = await new MediaProbeService(() => ffmpeg).ProbeAsync(videoPath, ct).ConfigureAwait(false);
        if (spec is null) return null;
        var probe = new PhotoStoryDeliveryProbe(spec.Width, spec.Height, spec.HasAudio, spec.DurationSec);
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(20));
            var r = await SystemProcessRunner.Shared.RunAsync(MediaProbeService.ResolveProbe(ffmpeg),
                ["-v", "error", "-select_streams", "v:0", "-show_entries", "packet=pts", "-of", "csv=p=0", videoPath], ct: cts.Token).ConfigureAwait(false);
            if (r.Ok && ParsePacketPts(r.StdOut) is { Distinct: > 0 } pts) probe = probe with { Frames = pts.Distinct, PtsUniform = pts.Uniform };
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }   // 프레임 실측 시간 초과 = 문구 생략
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException) { Program.Log("PhotoStory.FrameProbe", ex); }
        return probe;
    }
}
