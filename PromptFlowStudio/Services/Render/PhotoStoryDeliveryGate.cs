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
    /// <summary>🏁 29차 — 아웃트로 로고를 지정했는데 파일이 없거나 손상돼 로고 없이(또는 아웃트로 없이) 완성됨.</summary>
    OutroLogoMissing = 512,
    /// <summary>📺 30차 — 완성 파일의 실측 트루 피크(<c>ebur128</c>)가 <see cref="PhotoStoryDeliveryGate.MaxTruePeakDb"/>(−1.0 dBTP)를 넘음.</summary>
    TruePeakExceeded = 1024,
}

/// <summary>사용자가 요청한 납품 구성 — 이 요소들이 전부 완성본에 실려야 '납품 가능'.</summary>
public sealed record PhotoStoryDeliveryExpectation(bool Bgm, bool Subtitles, bool Outro, bool TransitionSfx, bool ClipAudio, int Width, int Height, double DurationSec)
{
    /// <summary>🏁 29차 — 아웃트로가 켜져 있고 로고 경로가 지정됨.</summary>
    public bool OutroLogoRequested { get; init; }
    /// <summary>🏁 지정한 로고 파일이 실제로 있고 검사(<see cref="BrandOutro.IsLogoFileValid"/>)를 통과함 — <see cref="OutroLogoRequested"/> 가 false 면 의미 없음.</summary>
    public bool OutroLogoUsable { get; init; }
}

/// <summary>🧠 29차 — 2.5D 전경 마스크의 출처: 타원(공급자 없음) · 사이드카 파일 · 실측(깊이 모델 등 그 밖의 공급자).</summary>
public enum PhotoStoryDepthSource { Ellipse = 0, Sidecar = 1, Measured = 2 }

/// <summary>완성 파일 실측(ffprobe) — 해상도 · 오디오 스트림 유무 · 길이(초).</summary>
public sealed record PhotoStoryDeliveryProbe(int Width, int Height, bool HasAudio, double DurationSec)
{
    /// <summary>🎞 14차 — 영상 패킷의 서로 다른 PTS 수(= 실제 프레임 수). 0 = 실측 안 함(프레임 문구 생략).</summary>
    public int Frames { get; init; }
    /// <summary>🎞 정렬한 PTS 간격이 전부 같은지(CFR 균일) — <see cref="Frames"/> 가 0 이면 의미 없음.</summary>
    public bool PtsUniform { get; init; }
    /// <summary>📺 30차 — 완성 파일 오디오의 실측 트루 피크(dBTP · <c>ebur128=peak=true</c>). null = 실측 안 함(오디오 없음 · 측정 실패 → 판정 생략).</summary>
    public double? TruePeakDb { get; init; }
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

    /// <summary>
    /// 🧠 29차 — 깊이 맵 상태 칩 값(실측 · 사이드카 · 타원 대체 컷 수 · 2.5D 꺼짐) — 판정하지 않았으면 빈 문자열. <see cref="SummaryKo"/> 에는 붙지 않는다(칩 전용).
    /// </summary>
    public string DepthStateKo { get; init; } = "";

    /// <summary>🧠 상태 칩 등급 — <c>ok</c>(깊이 맵이 실리고 대체 없음) · <c>info</c>(타원 대체 있음 · 깊이 맵 없음) · <c>off</c>(2.5D 꺼짐) · 빈 문자열(미판정).</summary>
    public string DepthStateLevel { get; init; } = "";

    /// <summary>
    /// 🧠 31차 — 2.5D 강도 구분(칩 보조 문구): <c>분리 강 2컷</c>(깊이 윤곽 마스크 + 광원 스윕) · <c>폴백 약 1컷</c>(피사체 중심 타원 · 스윕 없음). 2.5D 대상 컷이 없거나 미판정이면 빈 문자열.
    /// </summary>
    public string DepthStrengthKo { get; init; } = "";

    /// <summary>🧠 31차 — 타원으로 대체된 사유를 컷 수와 함께(<c>사이드카 없음 1컷 · 헤더 검사 실패 1컷</c>) — 대체가 없으면 빈 문자열.</summary>
    public string DepthFallbackReasonKo { get; init; } = "";

    /// <summary>🎬 31차 — 영상(Wan) 컷 혼용 가드 문구(<see cref="WanMixReport.SummaryKo"/>) — 영상 컷이 없으면 빈 문자열. 확인 항목이 있을 때만 <see cref="SummaryKo"/> 끝에도 붙는다.</summary>
    public string VideoMixNoteKo { get; init; } = "";

    /// <summary>📺 30차 — 판정에 쓴 실측 트루 피크(dBTP) — 실측하지 않았으면 null.</summary>
    public double? TruePeakDb { get; init; }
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
    /// <summary>📺 30차 — 납품 트루 피크 상한(dBTP). 완성 파일 실측이 이 값을 넘으면 '납품 가능' 이 아니라 '확인 필요'.</summary>
    public const double MaxTruePeakDb = -1.0;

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
        // 🏁 29차 — 로고 노출 정합: 로고를 지정했는데 파일이 없으면 문구만으로 아웃트로가 붙어 '통과' 하던 틈을 막는다(주입 판정기 = 존재 여부만 · 기본 = 헤더/본문 검사까지)
        var logoPath = project.BrandOutro && !string.IsNullOrWhiteSpace(project.OutroLogoPath) ? project.OutroLogoPath : null;
        var logoUsable = false;
        if (logoPath is not null)
        {
            try { logoUsable = fileExists is not null ? fileExists(logoPath) : File.Exists(logoPath) && BrandOutro.IsLogoFileValid(logoPath); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
        }
        return new PhotoStoryDeliveryExpectation(bgm, PhotoStoryComposer.HasAnyCaption(cards), outro, sfx, audibleVideoCuts > 0,
            width, height, PhotoStoryComposer.EstimateSeconds(cards, brandOutro: false)) { OutroLogoRequested = logoPath is not null, OutroLogoUsable = logoUsable };
    }

    /// <summary>🧠 36차 — 모델 칸 깊이 맵 컷의 표시 이름(전경 · 중경 · 배경 3레이어 = <c>split=3</c>).</summary>
    public const string ModelLayerLabelKo = "모델 3레이어";
    /// <summary>🧠 37차 — 휴리스틱 칸 깊이 맵 컷의 칩 표시 이름(사진 옆 사이드카와 구분 · 둘 다 2레이어).</summary>
    public const string HeuristicLabelKo = "휴리스틱";

    /// <summary>
    /// 🧠 36차 — 완료 문구 <c>🧠 깊이 맵 2.5D N컷</c> 뒤에 붙는 레이어 구분. 모델 컷이 없으면 빈 문자열(종전 문구 그대로) ·
    /// 전부 모델 = <c>(모델 3레이어 5컷)</c> · 섞임 = <c>(모델 3레이어 3컷 · 사이드카·휴리스틱 2레이어 2컷)</c>.
    /// </summary>
    public static string DepthLayerSplitKo(int depthCuts, int modelCuts)
    {
        int maps = Math.Max(0, depthCuts), model = Math.Clamp(modelCuts, 0, maps), rest = maps - model;
        if (model <= 0) return "";
        var inv = CultureInfo.InvariantCulture;
        return rest <= 0 ? "(" + ModelLayerLabelKo + " " + model.ToString(inv) + "컷)"
                         : "(" + ModelLayerLabelKo + " " + model.ToString(inv) + "컷 · 사이드카·휴리스틱 2레이어 " + rest.ToString(inv) + "컷)";
    }

    /// <summary>🧠 29차 — 공급자 → 마스크 출처(null · 타원 공급자 = 타원 · 사이드카 공급자 = 사이드카 · 그 밖 = 실측).</summary>
    public static PhotoStoryDepthSource DepthSourceOf(IDepthMaskProvider? provider) => provider switch
    {
        null or EllipseDepthMaskProvider => PhotoStoryDepthSource.Ellipse,
        SidecarDepthMapProvider => PhotoStoryDepthSource.Sidecar,
        _ => PhotoStoryDepthSource.Measured,
    };

    /// <summary>
    /// 🧠 29차 — 깊이 맵 상태 칩 값(정보 · 결함 · 요약 문구 불변). <paramref name="depthCuts"/> = 깊이 맵 마스크가 실제로 실린 컷 수 ·
    /// <paramref name="fallbackCuts"/> = 공급자가 준 깊이 맵이 타원으로 대체된 컷 수(헤더 거부 · 실패 기억 · 컷 렌더 실패).
    ///   ▸ 2.5D 꺼짐 = <c>2.5D 꺼짐</c>(off) ▸ 깊이 맵 실림 = <c>사이드카 3컷</c> · <c>실측 3컷</c>(+ <c> · 타원 대체 1컷</c> → info)
    ///   ▸ 실린 컷 없음 = <c>타원 대체 N컷(깊이 맵 불량)</c> · <c>타원 마스크(사이드카 없음)</c> · <c>타원 마스크(공급자 없음)</c>(info)
    /// </summary>
    /// <param name="modelCuts">🧠 36차 — <paramref name="depthCuts"/> 중 로컬 깊이 모델 칸(3레이어) 컷 수. 0 = 종전 문구 그대로 ·
    /// 전부 모델 = <c>모델 3레이어 5컷</c> · 섞임 = <c>모델 3레이어 3컷 · 사이드카 2컷</c>(나머지 = 사이드카 · 휴리스틱 2레이어).</param>
    /// <param name="heuristicCuts">🧠 37차 — 나머지(모델 아닌 깊이 맵 컷) 중 휴리스틱 칸 컷 수. 0 = 종전 문구 그대로 · 사이드카 공급자에서만 나눈다:
    /// <c>모델 3레이어 3컷 · 사이드카 1컷 · 휴리스틱 1컷</c> · 전부 휴리스틱 = <c>휴리스틱 2컷</c>(사진 옆 사이드카로 잘못 읽히지 않게).</param>
    public static PhotoStoryDeliveryReport WithDepthState(PhotoStoryDeliveryReport report, PhotoStoryDepthSource source, bool dualLayer, int depthCuts, int fallbackCuts, int modelCuts = 0, int heuristicCuts = 0)
    {
        ArgumentNullException.ThrowIfNull(report);
        if (!dualLayer) return report with { DepthStateKo = "2.5D 꺼짐", DepthStateLevel = "off" };
        var inv = CultureInfo.InvariantCulture;
        int maps = Math.Max(0, depthCuts), fallbacks = Math.Max(0, fallbackCuts);
        if (maps > 0)
        {
            int model = Math.Clamp(modelCuts, 0, maps), rest = maps - model;
            var heuristic = source == PhotoStoryDepthSource.Sidecar ? Math.Clamp(heuristicCuts, 0, rest) : 0;
            var restText = heuristic <= 0 ? (source == PhotoStoryDepthSource.Measured ? "실측 " : "사이드카 ") + rest.ToString(inv) + "컷"
                         : heuristic >= rest ? HeuristicLabelKo + " " + heuristic.ToString(inv) + "컷"
                         : "사이드카 " + (rest - heuristic).ToString(inv) + "컷 · " + HeuristicLabelKo + " " + heuristic.ToString(inv) + "컷";
            var text = model <= 0 ? restText
                     : rest <= 0 ? ModelLayerLabelKo + " " + model.ToString(inv) + "컷"
                     : ModelLayerLabelKo + " " + model.ToString(inv) + "컷 · " + restText;
            return fallbacks > 0
                ? report with { DepthStateKo = text + " · 타원 대체 " + fallbacks.ToString(inv) + "컷", DepthStateLevel = "info" }
                : report with { DepthStateKo = text, DepthStateLevel = "ok" };
        }
        var none = fallbacks > 0 ? "타원 대체 " + fallbacks.ToString(inv) + "컷(깊이 맵 불량)"
            : source == PhotoStoryDepthSource.Sidecar ? "타원 마스크(사이드카 없음)"
            : source == PhotoStoryDepthSource.Measured ? "타원 마스크(실측 결과 없음)" : "타원 마스크(공급자 없음)";
        return report with { DepthStateKo = none, DepthStateLevel = "info" };
    }

    /// <summary>
    /// 🧠 31차 — <see cref="WithDepthState(PhotoStoryDeliveryReport, PhotoStoryDepthSource, bool, int, int)"/> + 강도 · 사유 구분.
    /// <paramref name="dualCuts"/> = 2.5D 가 걸리는 사진 컷 수(패럴랙스 · 오빗). 깊이 맵이 실린 컷은 '분리 강'(윤곽 마스크 + 광원 스윕), 나머지는 '폴백 약'(타원 · 스윕 없음)이고
    /// 폴백 사유를 컷 수로 나눈다 — 공급자가 깊이 맵을 주지 않은 컷(사이드카 없음 · 실측 결과 없음 · 공급자 없음) + <paramref name="diagnostics"/> 의 대체 사유(헤더 검사 실패 · 실패 기억 · 컷 렌더 실패).
    /// 대상 컷이 0 이면 <c>2.5D 대상 컷 없음</c>(off). 종전 칩 문구(<see cref="PhotoStoryDeliveryReport.DepthStateKo"/>)는 그대로다.
    /// </summary>
    public static PhotoStoryDeliveryReport WithDepthState(PhotoStoryDeliveryReport report, PhotoStoryDepthSource source, bool dualLayer, int depthCuts, DepthMaskDiagnostics? diagnostics, int dualCuts, int modelCuts = 0, int heuristicCuts = 0)
    {
        var fallbacks = diagnostics?.EllipseFallbacks ?? 0;
        var r = WithDepthState(report, source, dualLayer, depthCuts, fallbacks, modelCuts, heuristicCuts);
        if (!dualLayer) return r;
        var inv = CultureInfo.InvariantCulture;
        int maps = Math.Max(0, depthCuts), total = Math.Max(dualCuts, maps);
        if (total <= 0) return r with { DepthStateKo = "2.5D 대상 컷 없음", DepthStateLevel = "off" };
        var weak = total - maps;
        var strength = maps > 0 && weak > 0 ? "분리 강 " + maps.ToString(inv) + "컷 · 폴백 약 " + weak.ToString(inv) + "컷"
                     : maps > 0 ? "분리 강 " + maps.ToString(inv) + "컷" : "폴백 약 " + weak.ToString(inv) + "컷";
        var reason = "";
        if (weak > 0)
        {
            var sb = new System.Text.StringBuilder(64);
            void Part(int count, string label)
            {
                if (count <= 0) return;
                if (sb.Length > 0) sb.Append(" · ");
                sb.Append(label).Append(' ').Append(count.ToString(inv)).Append('컷');
            }
            int hr = diagnostics?.HeaderRejected ?? 0, kb = diagnostics?.KnownBadContent ?? 0, cf = diagnostics?.CutRenderFailed ?? 0;
            Part(Math.Max(0, weak - hr - kb - cf), source == PhotoStoryDepthSource.Sidecar ? "사이드카 없음" : source == PhotoStoryDepthSource.Measured ? "실측 결과 없음" : "공급자 없음");
            Part(hr, "헤더 검사 실패");
            Part(kb, "실패 기억");
            Part(cf, "컷 렌더 실패");
            reason = sb.ToString();
        }
        return r with { DepthStrengthKo = strength, DepthFallbackReasonKo = reason };
    }

    /// <summary>🎬 31차 — 영상(Wan) 컷 혼용 가드 문구를 싣는다(정보 · 납품 판정 불변). 확인 항목(권장 초과 · 연속 · 슬롯 중복 · 규격 위반)이 있을 때만 요약 끝에도 붙인다.</summary>
    public static PhotoStoryDeliveryReport WithVideoMixNote(PhotoStoryDeliveryReport report, WanMixReport? mix)
    {
        ArgumentNullException.ThrowIfNull(report);
        if (mix?.SummaryKo is not { Length: > 0 } note) return report;
        return mix.HasWarning ? report with { VideoMixNoteKo = note, SummaryKo = report.SummaryKo + " · " + note } : report with { VideoMixNoteKo = note };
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
        if (expected.OutroLogoRequested && !expected.OutroLogoUsable) issues |= PhotoStoryDeliveryIssue.OutroLogoMissing;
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
                // 📺 30차 — 마스터 체인은 −1.0 dBTP 아래를 목표로 하지만 AAC 인코딩 · 폴백 믹스(리미터 없음)에서 넘을 수 있다 → 완성 파일 실측으로 판정
                if (probe.HasAudio && probe.TruePeakDb is { } tp && double.IsFinite(tp) && tp > MaxTruePeakDb) issues |= PhotoStoryDeliveryIssue.TruePeakExceeded;
            }
        }
        var truePeak = probeAttempted && probe is { HasAudio: true, TruePeakDb: { } measured } && double.IsFinite(measured) ? measured : (double?)null;
        return new PhotoStoryDeliveryReport(probeAttempted, issues, Describe(issues, probeAttempted, truePeak)) { TruePeakDb = truePeak };
    }

    /// <summary>결함 → 사용자 문구. 결함이 없으면 통과 문구.</summary>
    public static string Describe(PhotoStoryDeliveryIssue issues, bool probed) => Describe(issues, probed, truePeakDb: null);

    /// <summary>결함 → 사용자 문구 — <paramref name="truePeakDb"/> 가 있으면 트루 피크 초과 문구에 실측값을 싣는다(<c>트루 피크 −0.3 dBTP(상한 −1.0 초과)</c>).</summary>
    public static string Describe(PhotoStoryDeliveryIssue issues, bool probed, double? truePeakDb)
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
        Add(PhotoStoryDeliveryIssue.OutroLogoMissing, "아웃트로 로고 누락(파일 없음 · 손상)");
        Add(PhotoStoryDeliveryIssue.TransitionSfxMissing, "전환 효과음 누락");
        Add(PhotoStoryDeliveryIssue.ClipAudioMissing, "영상 원본 오디오 누락");
        Add(PhotoStoryDeliveryIssue.AudioStreamMissing, "오디오 트랙 없음");
        Add(PhotoStoryDeliveryIssue.DurationDrift, "영상 길이가 구성과 다름");
        Add(PhotoStoryDeliveryIssue.ResolutionMismatch, "해상도가 요청과 다름");
        Add(PhotoStoryDeliveryIssue.TruePeakExceeded, truePeakDb is { } tp && double.IsFinite(tp)
            ? "트루 피크 " + tp.ToString("0.0", CultureInfo.InvariantCulture) + " dBTP(상한 −1.0 초과)"
            : "트루 피크 상한 −1.0 dBTP 초과");
        return "⚠ 납품 전 확인 필요 — " + sb.ToString();
    }

    /// <summary>
    /// 📺 30차 — <c>ebur128=peak=true</c> 요약(stderr)에서 트루 피크(dBFS = dBTP)를 읽는다: 마지막 <c>Summary:</c> 뒤 <c>True peak:</c> 의 <c>Peak:</c> 값.
    /// 요약 없음 · 무음(<c>-inf</c>) · 형식 위반은 null.
    /// </summary>
    public static double? ParseEbur128TruePeak(string? stderr)
    {
        if (string.IsNullOrEmpty(stderr)) return null;
        var at = stderr.LastIndexOf("Summary:", StringComparison.Ordinal);
        if (at < 0) return null;
        at = stderr.IndexOf("True peak:", at, StringComparison.Ordinal);
        if (at < 0) return null;
        const string label = "Peak:";
        at = stderr.IndexOf(label, at + "True peak:".Length, StringComparison.Ordinal);
        if (at < 0) return null;
        var s = stderr.AsSpan(at + label.Length).TrimStart();
        var end = s.IndexOfAny(' ', '\r', '\n');
        if (end >= 0) s = s[..end];
        return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && double.IsFinite(v) ? v : null;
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
        // ⚡ 29차 — 규격 프로브와 패킷 PTS 프로브는 서로 독립(둘 다 헤더 읽기) → 겹쳐 실행(종전 직렬: 프로세스 기동 2회분 대기 · CPU 부하 구간에서 더 길다)
        var ptsTask = ProbePacketPtsAsync(ffmpeg, videoPath, ct);   // 예외 없음(실패 · 시간 초과 · 취소 = 0)
        var peakTask = ProbeTruePeakAsync(ffmpeg, videoPath, ct);   // 📺 30차 — 예외 없음(오디오 없음 · 실패 · 시간 초과 · 취소 = null)
        MediaSpec? spec;
        try { spec = await new MediaProbeService(() => ffmpeg).ProbeAsync(videoPath, ct).ConfigureAwait(false); }
        finally { await Task.WhenAll(ptsTask, peakTask).ConfigureAwait(false); }   // 규격 프로브가 던져도 나머지 프로브를 끝까지 회수(떠도는 태스크 없음)
        ct.ThrowIfCancellationRequested();   // 종전 의미 유지 — 취소는 호출자에게 전파
        if (spec is null) return null;
        var probe = new PhotoStoryDeliveryProbe(spec.Width, spec.Height, spec.HasAudio, spec.DurationSec) { TruePeakDb = spec.HasAudio ? peakTask.Result : null };
        return ptsTask.Result is { Distinct: > 0 } pts ? probe with { Frames = pts.Distinct, PtsUniform = pts.Uniform } : probe;
    }

    /// <summary>
    /// 📺 30차 — 완성 파일 트루 피크 실측(ffmpeg <c>ebur128=peak=true</c> · 오디오만 디코딩 · 30초 제한). 오디오 없음 · 실패 · 시간 초과 · 취소는 null. 예외를 던지지 않는다.
    /// </summary>
    private static async Task<double?> ProbeTruePeakAsync(string ffmpeg, string videoPath, CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(30));
            var r = await SystemProcessRunner.Shared.RunAsync(ffmpeg,
                ["-hide_banner", "-nostats", "-i", videoPath, "-vn", "-map", "0:a:0", "-af", "ebur128=peak=true:framelog=verbose", "-f", "null", "-"], ct: cts.Token).ConfigureAwait(false);
            return r.Ok ? ParseEbur128TruePeak(r.StdErr) : null;
        }
        catch (OperationCanceledException) { return null; }   // 시간 초과 = 판정 생략 · 호출자 취소는 호출부가 다시 던진다
        catch (Exception ex) when (ex is not OutOfMemoryException) { Program.Log("PhotoStory.TruePeakProbe", ex); return null; }
    }

    /// <summary>🎞 패킷 PTS 실측(ffprobe · 디코딩 없음 · 20초 제한) — 실패 · 시간 초과 · 취소는 (0, false). 예외를 던지지 않는다.</summary>
    private static async Task<(int Distinct, bool Uniform)> ProbePacketPtsAsync(string ffmpeg, string videoPath, CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(20));
            var r = await SystemProcessRunner.Shared.RunAsync(MediaProbeService.ResolveProbe(ffmpeg),
                ["-v", "error", "-select_streams", "v:0", "-show_entries", "packet=pts", "-of", "csv=p=0", videoPath], ct: cts.Token).ConfigureAwait(false);
            return r.Ok ? ParsePacketPts(r.StdOut) : (0, false);
        }
        catch (OperationCanceledException) { return (0, false); }   // 프레임 실측 시간 초과 = 문구 생략 · 호출자 취소는 호출부가 다시 던진다
        catch (Exception ex) when (ex is not OutOfMemoryException) { Program.Log("PhotoStory.FrameProbe", ex); return (0, false); }
    }
}
