using System.Globalization;

namespace PromptFlowStudio.Services.Render;

/// <summary>스토리보드 통합 입력 판별 — 비어 있음 / 유튜브 URL / 로컬 영상 경로 / 텍스트 프롬프트(테마).</summary>
public enum QuickStartInputKind : byte { Empty, YouTubeUrl, LocalVideo, TextPrompt }

/// <summary>[🎬 지금 바로 동영상 생성] 차단 사유 — None 이면 즉시 전송 가능.</summary>
public enum QuickStartBlock : byte { None, Busy, EmptyDeck, EmptyPrompt, EngineNotReady }

/// <summary>전송 그룹 라이브 렌더 상태 — 진행 컷 · 엔진 · 경과 · 오류(1.5초 폴링 스냅샷).</summary>
public readonly record struct QuickLiveStatus(int Total, int Done, int Failed, int ActiveCut, int ActivePercent, int ElapsedSec, string? Engine, string? Error, string? Notice, bool WaitingOnOther, int ActiveCount = 0);

/// <summary>
/// [PromptFlowStudio] 스토리보드 2단계 워크플로우(입력 → ✨ 15초 자동 구성 → 🎬 즉시 생성) 순수 판정기(BCL · 할당 최소).
///   ▸ 입력 판별: 유튜브 URL(SSRF 방지 파서 재사용) → 로컬 영상 확장자 → 텍스트 프롬프트.
///   ▸ 텍스트 프롬프트 → 3컷 × 5초 = 15초 덱(<see cref="VideoHighlightRemixService.BuildDeck"/> 텍스트 전용 모드 재사용 · 되돌리기는 VM 스냅샷).
///   ▸ 엔진 준비도: Mock 모드 · 활성 엔진 구성 · 클라우드 키 중 하나라도 충족해야 전송(미충족 시 /settings 안내 배너 — 무음 0/3 정체 금지).
///   ▸ 큐 일시정지(수동 · VRAM · 디스크) 상태면 생성 클릭 시 즉시 재개 — /queue 방문 없이 렌더 시작.
///   ▸ 자동 합본은 전송 그룹의 실제 컷 수(2~<see cref="MaxAutoStitchCuts"/>)로 판정 — 3컷 15초 덱도 완료 즉시 합본.
/// </summary>
/// <summary>컷 그룹 대기 판정 — 대기 중 / 전 컷 완료 / 컷 실패(쿼터 포함) / 정체.</summary>
public enum CutWaitOutcome : byte { Waiting, AllDone, CutFailed, Stalled }

/// <summary>대기 판정 결과 — <see cref="CutNumber"/>는 1-기반 컷 번호, <see cref="Reason"/>은 배너용 한국어 사유.</summary>
public readonly record struct CutWaitVerdict(CutWaitOutcome Outcome, int CutNumber, string? Reason)
{
    public bool ShouldAbort => Outcome is CutWaitOutcome.CutFailed or CutWaitOutcome.Stalled;
}

/// <summary>
/// ⛔ 컷 대기 정체 가드 — 그룹 상태 서명(상태 · 진행률 · 안내 문구)이 <see cref="MaxWaitSeconds"/>초간 변하지 않으면 정체.
/// 큐 일시정지(VRAM/디스크) 중엔 시계를 리셋한다(사용자 대기는 정체 아님). 상태는 서명 1개 + 시각 1개 — 틱당 할당 0.
/// </summary>
public sealed class CutWaitGuard
{
    private int _sig;
    private DateTimeOffset _changedAt;
    private bool _primed;

    public CutWaitGuard(int maxWaitSeconds = StoryboardQuickStart.MaxCutWaitSeconds) => MaxWaitSeconds = maxWaitSeconds > 0 ? maxWaitSeconds : StoryboardQuickStart.MaxCutWaitSeconds;

    public int MaxWaitSeconds { get; }

    public CutWaitVerdict Evaluate(IReadOnlyList<PromptFlowStudio.Services.Batch.BatchRenderJob>? snapshot, string? groupId, DateTimeOffset nowUtc, bool queuePaused)
    {
        var v = StoryboardQuickStart.EvaluateCutGroup(snapshot, groupId, out var sig);
        if (v.Outcome != CutWaitOutcome.Waiting) return v;
        if (!_primed || sig != _sig || queuePaused) { _sig = sig; _changedAt = nowUtc; _primed = true; return v; }
        return (nowUtc - _changedAt).TotalSeconds > MaxWaitSeconds
            ? new(CutWaitOutcome.Stalled, v.CutNumber, StoryboardQuickStart.CutStallMessage(v.CutNumber, MaxWaitSeconds))
            : v;
    }
}

public static class StoryboardQuickStart
{
    public const int CutCount = VideoHighlightRemixService.CutCount;
    public const float CutSeconds = VideoHighlightRemixService.CutSeconds;
    public const int MaxInputLength = 2048;
    public const int MinAutoStitchCuts = 2;
    public const int MaxAutoStitchCuts = 8;
    public const string SettingsRoute = "settings";

    public const string EmptyDeckMessage = "⚠ 구성된 컷이 없습니다 — 위에 주제 · 유튜브 URL · 로컬 영상을 넣고 「✨ 15초 시퀀스 자동 구성」을 먼저 누르세요.";
    public const string EmptyPromptMessage = "⚠ 프롬프트가 비어 있는 컷이 있습니다 — 컷 카드의 프롬프트를 채워 주세요.";
    public const string EngineNotReadyMessage = "⚠ 영상 엔진이 준비되지 않았습니다 — 관리자 설정에서 클라우드(Wan) API 키를 등록하거나 로컬 ComfyUI 엔진을 구성하세요.";
    public const string QueueResumedNotice = "▶ 일시정지된 렌더 큐를 재개했습니다";

    /// <summary>입력 판별 — 앞뒤 공백 · 따옴표(탐색기 「경로로 복사」) 제거 후 URL → 영상 경로 → 텍스트 순.</summary>
    public static QuickStartInputKind Detect(string? input)
    {
        var t = Normalize(input);
        if (t.Length == 0) return QuickStartInputKind.Empty;
        if (VideoHighlightRemixService.TryParseYouTubeUrl(t, out _)) return QuickStartInputKind.YouTubeUrl;
        if (t.IndexOf('\n') < 0 && LooksLikePath(t) && VideoHighlightRemixService.IsLocalVideo(t)) return QuickStartInputKind.LocalVideo;
        return QuickStartInputKind.TextPrompt;
    }

    /// <summary>공백 · 감싼 따옴표 제거(길이 상한 절단).</summary>
    public static string Normalize(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return string.Empty;
        var t = input.Trim();
        if (t.Length >= 2 && t[0] == '"' && t[^1] == '"') t = t[1..^1].Trim();
        return t.Length > MaxInputLength ? t[..MaxInputLength] : t;
    }

    /// <summary>판별 결과 칩 라벨.</summary>
    public static string KindLabel(QuickStartInputKind kind) => kind switch
    {
        QuickStartInputKind.YouTubeUrl => "🔗 유튜브 URL — 키프레임 3장 리믹스",
        QuickStartInputKind.LocalVideo => "📂 로컬 영상 — 키프레임 3장 리믹스",
        QuickStartInputKind.TextPrompt => "✍️ 텍스트 프롬프트 — 3컷 × 5초",
        _ => "주제 · 유튜브 URL · 로컬 영상 중 하나를 입력하세요",
    };

    /// <summary>텍스트 테마 → 3컷 × 5초 덱(오프닝 → 하이라이트 → 피날레). 빈 입력은 Fail.</summary>
    public static HighlightRemixPlan BuildTextPlan(string? theme)
    {
        var t = Normalize(theme);
        if (t.Length == 0) return HighlightRemixPlan.Fail("주제를 입력하세요");
        var plan = VideoHighlightRemixService.BuildDeck(HighlightRemixMode.TextOnly, t, null, Array.Empty<string?>(), null, 0);
        return plan with { Message = "15초(3컷×5초) 시퀀스 · 텍스트 프롬프트" };
    }

    /// <summary>
    /// 엔진 준비도 — Mock 모드(명시 시뮬레이션) · 활성 엔진 구성(<paramref name="activeEngineEnabled"/>) · 클라우드 키 중 하나.
    /// 선택기 미등록(null · 모바일/테스트)은 판단 불가 → 준비됨(큐 자체 폴백에 위임).
    /// </summary>
    public static bool IsEngineReady(bool mockMode, bool? activeEngineEnabled, bool cloudConfigured)
        => mockMode || activeEngineEnabled is null or true || cloudConfigured;

    /// <summary>클릭 시 최종 판정.</summary>
    public static QuickStartBlock Evaluate(bool busy, int cutCount, int emptyPromptCuts, bool engineReady)
    {
        if (busy) return QuickStartBlock.Busy;
        if (cutCount <= 0) return QuickStartBlock.EmptyDeck;
        if (emptyPromptCuts > 0) return QuickStartBlock.EmptyPrompt;
        if (!engineReady) return QuickStartBlock.EngineNotReady;
        return QuickStartBlock.None;
    }

    /// <summary>차단 사유 → 안내 문구(None/Busy 는 null).</summary>
    public static string? BlockMessage(QuickStartBlock block) => block switch
    {
        QuickStartBlock.EmptyDeck => EmptyDeckMessage,
        QuickStartBlock.EmptyPrompt => EmptyPromptMessage,
        QuickStartBlock.EngineNotReady => EngineNotReadyMessage,
        _ => null,
    };

    /// <summary>큐가 일시정지(수동 · VRAM · 디스크)면 즉시 재개 — 재개했으면 true. 예외는 호출자 격리.</summary>
    public static bool EnsureQueueRunning(IRenderQueueService queue)
    {
        ArgumentNullException.ThrowIfNull(queue);
        if (!queue.IsPaused) { queue.WakeWorker(); return false; }   // 실행 중이라도 유휴 워커는 즉시 기동(대기 0)
        queue.ResumeQueue();
        queue.WakeWorker();
        return true;
    }

    /// <summary>전송 그룹 자동 합본 조건 — 기대 컷 수(2~8)와 정확히 일치 · 전부 로컬 산출물 실존.</summary>
    public static bool ShouldAutoStitch(IReadOnlyList<StoryboardStitchCut>? cuts, int expectedCount)
    {
        if (cuts is null || expectedCount < MinAutoStitchCuts || expectedCount > MaxAutoStitchCuts || cuts.Count != expectedCount) return false;
        for (var i = 0; i < cuts.Count; i++)
            if (string.IsNullOrWhiteSpace(cuts[i].VideoPath) || !File.Exists(cuts[i].VideoPath)) return false;
        return true;
    }

    /// <summary>그룹 완료 수가 자동 합본 트리거 조건인지(전부 완료 · 컷 수 범위).</summary>
    public static bool IsGroupComplete(int total, int done) => total >= MinAutoStitchCuts && total <= MaxAutoStitchCuts && done == total;

    /// <summary>1컷 그룹 완료 — 합본 대상(2~8컷)은 아니지만 최종 파일 저장 · BGM/자막 후처리 · 미디어 갤러리 등록이 필요.</summary>
    public static bool IsSingleCutComplete(int total, int done) => total == 1 && done == 1;

    /// <summary>최종 마무리(합본 또는 1컷 저장) 트리거 — 1~8컷 전부 완료.</summary>
    public static bool IsFinalizeReady(int total, int done) => IsSingleCutComplete(total, done) || IsGroupComplete(total, done);

    /// <summary>1컷 마무리 조건 — 정확히 1컷 · 로컬 산출물 실존.</summary>
    public static bool ShouldFinalizeSingle(IReadOnlyList<StoryboardStitchCut>? cuts)
        => cuts is { Count: 1 } && !string.IsNullOrWhiteSpace(cuts[0].VideoPath) && File.Exists(cuts[0].VideoPath);

    /// <summary>「렌더 완료」 · 미디어 갤러리 등록 최소 크기(10 KB) — 그 미만은 손상/빈 컨테이너로 간주.</summary>
    public const long MinPlayableBytes = 10 * 1024;

    /// <summary>실존 · <see cref="MinPlayableBytes"/> 이상 로컬 MP4 인지 — 최종 완료 판정 · 갤러리 등록 전 검증.</summary>
    public static bool IsPlayableOutput(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Contains("://", StringComparison.Ordinal)) return false;
        try { var fi = new FileInfo(path); return fi.Exists && fi.Length >= MinPlayableBytes; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException) { return false; }
    }

    /// <summary>최종 산출물 검증 실패 사유(null = 통과) — 단계별 원인 문구.</summary>
    public static string? FinalOutputProblem(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "출력 경로 누락";
        if (path.Contains("://", StringComparison.Ordinal)) return "Wan URL 로컬 저장 안 됨";
        try
        {
            var fi = new FileInfo(path);
            if (!fi.Exists) return "출력 파일 없음: " + fi.Name;
            if (fi.Length < MinPlayableBytes) return "출력 파일 손상(" + fi.Length.ToString(CultureInfo.InvariantCulture) + " bytes < 10 KB): " + fi.Name;
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException)
        { return "출력 경로 접근 불가 — " + ex.Message; }
    }

    /// <summary>진행 퍼센트(0~100 · 합본 단계 95 고정 · 완성 100).</summary>
    public static int ProgressPercent(int total, int done, bool stitching, bool hasMaster)
    {
        if (hasMaster) return 100;
        if (total <= 0) return 0;
        if (stitching) return 95;
        var d = Math.Clamp(done, 0, total);
        return (int)(d * 90L / total);
    }

    /// <summary>인라인 진행 라벨 — 「생성 중 1/3컷...」 · 합본 중 · 완성.</summary>
    public static string ProgressLabel(int total, int done, bool stitching, bool hasMaster)
    {
        if (hasMaster) return total == 1 ? "✅ 1컷 영상 완성! (미디어 갤러리 등록)" : "✅ 15초 영상 완성!";
        if (stitching) return "🎞️ " + total.ToString(CultureInfo.InvariantCulture) + "컷 합치는 중...";
        if (total <= 0) return "대기 중";
        var cur = Math.Clamp(done + 1, 1, total);
        return done >= total
            ? "✅ " + total.ToString(CultureInfo.InvariantCulture) + "/" + total.ToString(CultureInfo.InvariantCulture) + "컷 렌더 완료 — 합본 준비 중..."
            : "생성 중 " + cur.ToString(CultureInfo.InvariantCulture) + "/" + total.ToString(CultureInfo.InvariantCulture) + "컷...";
    }

    // ── 🚀 원클릭 15초 영상 바로 제작(구성 → 큐 전송 → 자동 합본) · 라이브 렌더 상태 ──

    /// <summary>라이브 상태 폴링 주기(1.5초 · PeriodicTimer).</summary>
    public static readonly TimeSpan LivePollInterval = TimeSpan.FromMilliseconds(1500);
    public const int ExtendedCutCount = 4;

    /// <summary>컷 수 정규화 — 4 이상은 20초(4컷×5초), 그 외 15초(3컷×5초).</summary>
    public static int NormalizeCutCount(int cuts) => cuts >= ExtendedCutCount ? ExtendedCutCount : CutCount;

    /// <summary>컷 수 → 길이 라벨(15초 · 20초).</summary>
    public static string DurationLabel(int cuts)
        => ((int)(NormalizeCutCount(cuts) * CutSeconds)).ToString(CultureInfo.InvariantCulture) + "초";

    /// <summary>텍스트 테마 → 3컷(15초) 또는 4컷(20초) 덱 — 4컷은 3컷 덱 뒤에 에필로그 컷을 덧붙인다.</summary>
    public static HighlightRemixPlan BuildTextPlan(string? theme, int cutCount)
    {
        var plan = BuildTextPlan(theme);
        if (!plan.Ok || NormalizeCutCount(cutCount) == CutCount) return plan;
        var subject = plan.Title.Length > 0 ? plan.Title + ", " : "";
        var body = SeriesAutopilotPlanner.Clip(subject + "epilogue, gentle ambient drift, lingering hero shot, calm resolution, cohesive subject and setting across cuts",
            SeriesAutopilotPlanner.MaxCutPromptChars);
        var cuts = new HighlightRemixCut[ExtendedCutCount];
        Array.Copy(plan.Cuts, cuts, plan.Cuts.Length);
        cuts[ExtendedCutCount - 1] = new HighlightRemixCut(ExtendedCutCount, body, "④ 에필로그\nEpilogue", null);
        return plan with { Cuts = cuts, Message = "20초(4컷×5초) 시퀀스 · 텍스트 프롬프트" };
    }

    /// <summary>
    /// 원클릭 제작 시 재구성 필요 여부 — 덱이 비었거나 · 마지막 구성 입력과 다르거나 · 컷 수가 바뀌었으면 true.
    /// 같은 입력으로 이미 구성된 덱(사용자가 프롬프트를 손본 경우 포함)은 그대로 전송한다.
    /// </summary>
    public static bool NeedsCompose(string? input, string? lastComposedInput, int currentCuts, int desiredCuts)
    {
        if (currentCuts <= 0) return true;
        var n = Normalize(input);
        if (n.Length > 0 && !string.Equals(n, Normalize(lastComposedInput), StringComparison.Ordinal)) return true;
        return n.Length > 0 && currentCuts != NormalizeCutCount(desiredCuts) && Detect(n) == QuickStartInputKind.TextPrompt;
    }

    /// <summary>
    /// 🛡️ 사용자 작성 덱 보호판 — 기본 판정이 재구성이라도, 컷에 전용 사진이 붙어 있거나(<paramref name="cutsWithPhotos"/>)
    /// 상단 입력으로 구성한 적 없는 수동 덱(프롬프트 보유)이면 덮어쓰지 않는다(재구성은 「✨ 프롬프트 미리 구성」 명시 클릭만).
    /// </summary>
    public static bool NeedsCompose(string? input, string? lastComposedInput, int currentCuts, int desiredCuts, int cutsWithPhotos, int cutsWithPrompts)
    {
        if (!NeedsCompose(input, lastComposedInput, currentCuts, desiredCuts)) return false;
        if (currentCuts <= 0) return true;
        if (cutsWithPhotos > 0) return false;
        if (cutsWithPrompts > 0 && Normalize(lastComposedInput).Length == 0) return false;
        return true;
    }

    /// <summary>
    /// ➕ 수동 컷 편집 보호 — 같은 입력으로 구성한 덱에 「+ 새 컷 추가」/삭제로 컷 수만 바뀌었으면(<paramref name="manualCutEdit"/>)
    /// 15초/20초 기본 컷 수와 달라도 재구성하지 않는다(추가 컷이 3컷 재구성으로 사라지던 결함). 새 입력 · 빈 덱은 기존 판정.
    /// </summary>
    public static bool NeedsCompose(string? input, string? lastComposedInput, int currentCuts, int desiredCuts, int cutsWithPhotos, int cutsWithPrompts, bool manualCutEdit)
    {
        if (manualCutEdit && currentCuts > 0 && string.Equals(Normalize(input), Normalize(lastComposedInput), StringComparison.Ordinal)) return false;
        return NeedsCompose(input, lastComposedInput, currentCuts, desiredCuts, cutsWithPhotos, cutsWithPrompts);
    }

    /// <summary>원클릭 재구성 보호로 기존 컷을 유지했을 때 안내.</summary>
    public const string PreservedDeckNotice = "📌 기존 컷 · 첨부 사진 · 광고 문구를 그대로 사용합니다 — 새 주제로 바꾸려면 「✨ 프롬프트 미리 구성」을 먼저 누르세요";

    /// <summary>전송 그룹 산출물 집계 — 소속 컷 수 · Completed 수 · 실제 비어 있지 않은 로컬 영상 보유 수(단일 패스).</summary>
    public static (int Total, int Completed, int WithOutput) CountGroupOutputs(IReadOnlyList<PromptFlowStudio.Services.Batch.BatchRenderJob>? snapshot, string? groupId)
    {
        int total = 0, completed = 0, withOutput = 0;
        if (snapshot is null || string.IsNullOrEmpty(groupId)) return (0, 0, 0);
        for (var i = 0; i < snapshot.Count; i++)
        {
            var j = snapshot[i];
            if (!FFmpegVideoStitchService.IsInGroup(j, groupId)) continue;
            total++;
            if (j.Status != PromptFlowStudio.Services.Batch.BatchJobStatus.Completed) continue;
            completed++;
            if (IsRealOutput(FFmpegVideoStitchService.LocalOutputOf(j))) withOutput++;
        }
        return (total, completed, withOutput);
    }

    /// <summary>합본 전 가드 — 정상(전 컷 완료 · 전 컷 실제 영상)이면 null, 아니면 상태 배너 문구(「병합 완료」 허위 보고 차단).</summary>
    public static string? StitchGuardMessage(int total, int completed, int withOutput)
    {
        if (total <= 0) return "⚠ 렌더 큐에 전송된 컷이 없습니다 — 합본할 영상이 0개입니다.";
        if (completed < total) return null;   // 아직 렌더 중 — 가드 대상 아님
        if (withOutput >= total) return null;
        var t = total.ToString(CultureInfo.InvariantCulture);
        return "⚠ 합본 불가 — 렌더 완료 " + completed.ToString(CultureInfo.InvariantCulture) + "/" + t + "컷 중 실제 영상 파일 "
               + withOutput.ToString(CultureInfo.InvariantCulture) + "개(엔진 출력 없음 · 시뮬레이션 모드 여부와 엔진 설정을 확인하세요).";
    }

    /// <summary>실존 · 비어 있지 않은 로컬 파일인지.</summary>
    public static bool IsRealOutput(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        try { var fi = new FileInfo(path); return fi.Exists && fi.Length > 0; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException) { return false; }
    }

    /// <summary>엔진 종류 → 사용자 라벨.</summary>
    public static string EngineLabel(string? engineKind) => engineKind switch
    {
        RenderEngineKind.Cloud => "Wan 클라우드",
        RenderEngineKind.ComfyUi => "로컬 ComfyUI",
        RenderEngineKind.Mock => "시뮬레이션",
        null or "" => "엔진 준비",
        _ => engineKind,
    };

    /// <summary>전송 그룹 라이브 집계 — 단일 패스(LINQ 없음).</summary>
    public static QuickLiveStatus BuildLiveStatus(IReadOnlyList<PromptFlowStudio.Services.Batch.BatchRenderJob>? snapshot, string? groupId, DateTimeOffset nowUtc)
    {
        if (snapshot is null || string.IsNullOrEmpty(groupId)) return default;
        int total = 0, done = 0, failed = 0, activeCut = 0, activePct = 0, elapsed = 0, ordinal = 0, active = 0;
        string? engine = null, error = null, notice = null;
        var otherBusy = false;
        for (var i = 0; i < snapshot.Count; i++)
        {
            var j = snapshot[i];
            if (!FFmpegVideoStitchService.IsInGroup(j, groupId))
            {
                if (j.Status == PromptFlowStudio.Services.Batch.BatchJobStatus.Processing) otherBusy = true;
                continue;
            }
            total++;
            switch (j.Status)
            {
                case PromptFlowStudio.Services.Batch.BatchJobStatus.Completed: done++; break;
                case PromptFlowStudio.Services.Batch.BatchJobStatus.Failed:
                case PromptFlowStudio.Services.Batch.BatchJobStatus.Cancelled:
                    failed++;
                    error ??= string.IsNullOrWhiteSpace(j.ErrorMessage) ? (j.Status == PromptFlowStudio.Services.Batch.BatchJobStatus.Cancelled ? "컷 렌더가 취소되었습니다" : "컷 렌더 실패(원인 미상)") : j.ErrorMessage;
                    break;
                case PromptFlowStudio.Services.Batch.BatchJobStatus.Processing:
                    active++;
                    activeCut = j.CutIndex ?? total;
                    ordinal = total;
                    activePct = j.ProgressPercent;
                    engine = j.EngineKind;
                    notice = string.IsNullOrWhiteSpace(j.ErrorMessage) ? null : j.ErrorMessage;   // 일시 장애 재시도 · OOM 다운스케일 안내
                    if (j.StartedAtUtc is { } s) elapsed = Math.Max(elapsed, (int)Math.Max(0, (nowUtc - s).TotalSeconds));   // ⚡ 병렬 — 가장 먼저 시작한 컷 기준
                    break;
            }
        }
        return new QuickLiveStatus(total, done, failed, activeCut > 0 ? activeCut : ordinal, activePct, elapsed, engine, error, notice, otherBusy && activeCut == 0 && ordinal == 0, active);
    }

    /// <summary>라이브 한 줄 — 「[Wan 클라우드] 1/3컷 생성 중... (경과 18초)」.</summary>
    public static string LiveLine(in QuickLiveStatus s)
    {
        if (s.Total <= 0) return "대기 중";
        var total = s.Total.ToString(CultureInfo.InvariantCulture);
        if (s.ActiveCount > 1)   // ⚡ 클라우드 병렬 — 「[Wan 클라우드] 3컷 동시 생성 중... (완료 1/3 · 경과 42초)」
            return "[" + EngineLabel(s.Engine) + "] " + s.ActiveCount.ToString(CultureInfo.InvariantCulture) + "컷 동시 생성 중... (완료 "
                   + s.Done.ToString(CultureInfo.InvariantCulture) + "/" + total + " · 경과 " + s.ElapsedSec.ToString(CultureInfo.InvariantCulture) + "초)";
        if (s.ActiveCut > 0)
            return "[" + EngineLabel(s.Engine) + "] " + s.ActiveCut.ToString(CultureInfo.InvariantCulture) + "/" + total + "컷 생성 중... (경과 "
                   + s.ElapsedSec.ToString(CultureInfo.InvariantCulture) + "초 · " + s.ActivePercent.ToString(CultureInfo.InvariantCulture) + "%)";
        if (s.Done >= s.Total) return "✅ " + total + "/" + total + "컷 생성 완료 — 최종 MP4 저장 · 검증 중...";   // 최종 파일 검증 전엔 「렌더 완료」 단정 금지
        if (s.Failed > 0 && s.Done + s.Failed >= s.Total) return "⛔ " + s.Failed.ToString(CultureInfo.InvariantCulture) + "컷 실패 — 렌더 중단";
        if (s.WaitingOnOther) return "⏳ 앞선 렌더 작업이 끝나면 바로 시작합니다";
        return "⏳ 렌더 워커 기동 중... (" + s.Done.ToString(CultureInfo.InvariantCulture) + "/" + total + "컷 완료)";
    }

    // ── ⛔ Fail-Fast · 정체 가드 — 한 컷이라도 실패/취소(쿼터 403 포함)거나 240초간 상태 변화가 없으면 대기 즉시 중단 ──
    /// <summary>컷 그룹 상태 변화 없음 허용 상한(초) — 초과 시 정체로 판정해 대기 중단.</summary>
    public const int MaxCutWaitSeconds = 240;

    /// <summary>로컬 GPU(ComfyUI · Wan 2.2 TI2V-5B) 컷 정체 상한(초) — 8GB 노트북 GPU 는 컷당 수 분이 걸리므로 240초에 끊지 않는다.</summary>
    public const int MaxLocalCutWaitSeconds = LocalCliCutWaitSeconds;

    /// <summary>로컬 CLI(ComfyUI/CogVideoX · 단일 GPU) 컷 정체 상한(초) — 하트비트가 끊긴 뒤 1200초(20분) 무변화일 때만 정체. 클라우드는 <see cref="MaxCutWaitSeconds"/>(240) 유지.</summary>
    public const int LocalCliCutWaitSeconds = 1200;

    /// <summary>
    /// 활성 비디오 엔진별 정체 상한 — 로컬 CLI(ComfyUI) 직접 선택이거나, 멀티 엔진 루터(Router)인데 로컬 CLI 가 구성돼 있으면 1200초, 그 외(클라우드) 240초.
    /// </summary>
    public static int CutWaitSecondsFor(string? videoEngineKey, bool localCliConfigured)
        => IsLocalVideoEngine(videoEngineKey, localCliConfigured) ? MaxLocalCutWaitSeconds : MaxCutWaitSeconds;

    /// <summary>
    /// 활성 비디오 엔진이 로컬 CLI(단일 GPU)로 귀결되는지 — ComfyUI/LocalCli 직접 선택, 또는 Router/MultiEngine + 로컬 CLI 구성.
    /// 참이면 컷을 직렬(동시 1)로 렌더하고 정체 상한을 <see cref="MaxLocalCutWaitSeconds"/>로 쓴다.
    /// </summary>
    public static bool IsLocalVideoEngine(string? videoEngineKey, bool localCliConfigured)
        => string.Equals(videoEngineKey, RenderEngineKind.ComfyUi, StringComparison.OrdinalIgnoreCase)
           || string.Equals(videoEngineKey, "LocalCli", StringComparison.OrdinalIgnoreCase)
           || (localCliConfigured
               && (string.Equals(videoEngineKey, "Router", StringComparison.OrdinalIgnoreCase)
                   || string.Equals(videoEngineKey, "MultiEngine", StringComparison.OrdinalIgnoreCase)));

    /// <summary>무료 할당량 소진 안내 — Wan(DashScope) 403 AllocationQuota.FreeTierOnly.</summary>
    public const string QuotaExhaustedHint = "무료 할당량 소진(AllocationQuota) — 잔여 무료 모델(사진 첨부 I2V)만 사용하거나 스튜디오 설정에서 로컬 GPU로 전환하세요";

    /// <summary>오류 문구가 클라우드 무료/계정 할당량 소진인지(재시도해도 회복 불가).</summary>
    public static bool IsQuotaExhausted(string? error)
        => !string.IsNullOrEmpty(error)
           && (error.Contains("AllocationQuota", StringComparison.OrdinalIgnoreCase)
               || error.Contains("FreeTierOnly", StringComparison.OrdinalIgnoreCase)
               || error.Contains("free tier", StringComparison.OrdinalIgnoreCase));

    /// <summary>실패 컷 배너 — 「컷 #2 렌더 실패: 무료 할당량 소진(AllocationQuota) — …」.</summary>
    public static string CutFailureMessage(int cutNumber, string? error)
        => "컷 #" + cutNumber.ToString(CultureInfo.InvariantCulture) + " 렌더 실패: "
           + (IsQuotaExhausted(error) ? QuotaExhaustedHint : string.IsNullOrWhiteSpace(error) ? "원인 미상" : error);

    /// <summary>정체 컷 배너 — 「컷 #3 응답 없음: 240초 동안 진행 변화 없음 …」.</summary>
    public static string CutStallMessage(int cutNumber, int seconds)
        => "컷 #" + cutNumber.ToString(CultureInfo.InvariantCulture) + " 응답 없음: " + seconds.ToString(CultureInfo.InvariantCulture)
           + "초 동안 진행 변화 없음 — 남은 컷을 취소했습니다(완료된 컷 MP4는 storyboard_cuts에 보존)";

    /// <summary>컷 그룹 1회 판정 — 단일 패스(LINQ 없음). 실패/취소 컷 또는 쿼터 소진 안내가 붙은 처리 중 컷이 있으면 즉시 실패.</summary>
    public static CutWaitVerdict EvaluateCutGroup(IReadOnlyList<PromptFlowStudio.Services.Batch.BatchRenderJob>? snapshot, string? groupId, out int signature)
    {
        signature = 0;
        if (snapshot is null || string.IsNullOrEmpty(groupId)) return default;
        int total = 0, done = 0, pendingCut = 0;
        var sig = 17;
        for (var i = 0; i < snapshot.Count; i++)
        {
            var j = snapshot[i];
            if (!FFmpegVideoStitchService.IsInGroup(j, groupId)) continue;
            total++;
            var cutNo = j.CutIndex ?? total;
            sig = unchecked(sig * 31 + ((int)j.Status * 1000 + j.ProgressPercent));
            if (j.Status == PromptFlowStudio.Services.Batch.BatchJobStatus.Processing) sig = unchecked(sig * 31 + j.Heartbeat);   // 💓 처리 중 컷 생존 신호만 — 대기 컷은 시계에 무관
            sig = unchecked(sig * 31 + (j.ErrorMessage is null ? 0 : StringComparer.Ordinal.GetHashCode(j.ErrorMessage)));
            switch (j.Status)
            {
                case PromptFlowStudio.Services.Batch.BatchJobStatus.Completed: done++; break;
                case PromptFlowStudio.Services.Batch.BatchJobStatus.Failed:
                    return new(CutWaitOutcome.CutFailed, cutNo, CutFailureMessage(cutNo, j.ErrorMessage));
                case PromptFlowStudio.Services.Batch.BatchJobStatus.Cancelled:
                    return new(CutWaitOutcome.CutFailed, cutNo, CutFailureMessage(cutNo, string.IsNullOrWhiteSpace(j.ErrorMessage) ? "컷 렌더가 취소되었습니다" : j.ErrorMessage));
                default:
                    if (IsQuotaExhausted(j.ErrorMessage)) return new(CutWaitOutcome.CutFailed, cutNo, CutFailureMessage(cutNo, j.ErrorMessage));
                    if (pendingCut == 0 || cutNo < pendingCut) pendingCut = cutNo;
                    break;
            }
        }
        signature = sig;
        if (total == 0) return default;
        return done == total ? new(CutWaitOutcome.AllDone, 0, null) : new(CutWaitOutcome.Waiting, pendingCut, null);
    }

    /// <summary>
    /// 컷 대기 루프(테스트 · 비-UI 호출용) — 완료 · 첫 실패 · 정체(<paramref name="maxCutWaitSeconds"/>초 상태 무변화) 중 먼저 오는 것으로 즉시 반환.
    /// 남은 컷 취소는 호출자 몫(<see cref="IRenderQueueService.CancelJobGroup"/>) — 완료 컷 산출물은 건드리지 않는다.
    /// </summary>
    public static async Task<CutWaitVerdict> WaitForCutsAsync(Func<IReadOnlyList<PromptFlowStudio.Services.Batch.BatchRenderJob>> snapshot, string groupId,
        TimeSpan pollInterval, int maxCutWaitSeconds = MaxCutWaitSeconds, Func<DateTimeOffset>? clock = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var guard = new CutWaitGuard(maxCutWaitSeconds);
        var now = clock ?? (static () => DateTimeOffset.UtcNow);
        using var timer = new PeriodicTimer(pollInterval);
        while (true)
        {
            var v = guard.Evaluate(snapshot(), groupId, now(), queuePaused: false);
            if (v.Outcome != CutWaitOutcome.Waiting) return v;
            if (!await timer.WaitForNextTickAsync(ct).ConfigureAwait(false)) return v;
        }
    }

    /// <summary>큐가 멈춰 있는지(대기 컷 있음 · 처리 중 컷 없음 · 다른 작업도 없음) — 워커 깨우기 판단.</summary>
    public static bool LooksStalled(in QuickLiveStatus s) => s.Total > 0 && s.ActiveCut == 0 && !s.WaitingOnOther && s.Done + s.Failed < s.Total;

    private static bool LooksLikePath(string t)
        => (t.Length >= 3 && char.IsLetter(t[0]) && t[1] == ':' && (t[2] == '\\' || t[2] == '/'))
           || t.StartsWith(@"\\", StringComparison.Ordinal) || t.StartsWith("/", StringComparison.Ordinal)
           || t.StartsWith("./", StringComparison.Ordinal) || t.StartsWith(@".\", StringComparison.Ordinal)
           || (t.IndexOf(' ') < 0 && t.IndexOfAny(SepChars) < 0);   // 공백 없는 파일명 단독(clip.mp4)

    private static readonly char[] SepChars = { ',', ';' };

    // ── 🖼️ 컷 참조 썸네일 — WebView2 가 차단하는 원시 로컬 경로 대신 data URI(깨진 이미지 아이콘 원천 차단) ──
    /// <summary>📷 참조 사진/로고 업로드 상한(100 MB) — 고해상도 PNG · 드론 원본 허용(/storyboard · /workspace 공통).</summary>
    public const long MaxReferenceImageBytes = 100L * 1024 * 1024;
    /// <summary>썸네일 data URI 가 받아들이는 원본 상한 — 업로드 상한과 동일(초과분은 <see cref="ThumbDownscaleThresholdBytes"/> 로 축소).</summary>
    public const long MaxThumbBytes = MaxReferenceImageBytes;
    /// <summary>이 크기를 넘는 원본은 WebView2/SignalR DOM 비대화를 막기 위해 메모리에서 축소 JPEG 로 인코딩.</summary>
    public const long ThumbDownscaleThresholdBytes = 1L * 1024 * 1024;
    /// <summary>축소 썸네일 최대 가로(px).</summary>
    public const int ThumbMaxWidth = 640;
    /// <summary>축소 실패(디코드 불가 · 비 Windows) 시 원본 그대로 실어도 되는 레거시 상한(6 MB).</summary>
    private const long RawThumbFallbackBytes = 6L * 1024 * 1024;
    /// <summary>Wan 업로드 상한 초과 원본의 렌더 사본 최대 긴 변(px · 4K).</summary>
    public const int RenderCopyMaxEdge = 3840;
    private static readonly (int Edge, long Quality)[] RenderCopyLadder = { (RenderCopyMaxEdge, 92L), (2560, 85L), (1280, 75L) };
    private const int ThumbCacheCap = 32;
    private static readonly Dictionary<string, (DateTime Stamp, long Len, string Uri)> ThumbCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object ThumbLock = new();

    /// <summary>확장자 → 이미지 MIME(미지원 null).</summary>
    public static string? ImageMimeOf(string? path) => Path.GetExtension(path ?? "").ToLowerInvariant() switch
    {
        ".png" => "image/png",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".webp" => "image/webp",
        ".bmp" => "image/bmp",
        ".gif" => "image/gif",
        _ => null,
    };

    /// <summary>
    /// 실존 로컬 이미지(≤ 100 MB) → <c>data:image/…;base64,…</c>. 1 MB 초과 원본은 가로 ≤ 640px JPEG 로 축소 인코딩(원본 파일 불변).
    /// 부재 · 읽기 실패 · 과대 · 미지원 형식 · 축소 불가 대용량이면 null(→ <c>&lt;img&gt;</c> 미렌더).
    /// 경로 + <c>LastWriteTimeUtc</c> + 길이 키 캐시(최대 32건 · 초과 시 비움).
    /// </summary>
    public static string? TryGetImageDataUri(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        if (ImageMimeOf(path) is not { } mime) return null;
        try
        {
            var fi = new FileInfo(path);
            if (!fi.Exists || fi.Length == 0 || fi.Length > MaxThumbBytes) return null;
            var stamp = fi.LastWriteTimeUtc;
            var len = fi.Length;
            lock (ThumbLock)
                if (ThumbCache.TryGetValue(fi.FullName, out var c) && c.Stamp == stamp && c.Len == len) return c.Uri;
            string uri;
            if (len > ThumbDownscaleThresholdBytes)
            {
                if (TryEncodeScaledJpeg(fi.FullName, ThumbMaxWidth, 0, 82) is { } small) uri = "data:image/jpeg;base64," + Convert.ToBase64String(small);
                else if (len <= RawThumbFallbackBytes) uri = "data:" + mime + ";base64," + Convert.ToBase64String(File.ReadAllBytes(fi.FullName));
                else return null;   // 디코드 불가 대용량 — 수십 MB base64 를 DOM 에 싣지 않음
            }
            else uri = "data:" + mime + ";base64," + Convert.ToBase64String(File.ReadAllBytes(fi.FullName));
            lock (ThumbLock)
            {
                if (ThumbCache.Count >= ThumbCacheCap) ThumbCache.Clear();
                ThumbCache[fi.FullName] = (stamp, len, uri);
            }
            return uri;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            return null;
        }
    }

    /// <summary>
    /// 📷 렌더 참조 준비 — Wan 업로드 상한(32 MB) 이하면 원본 경로 그대로, 초과(고해상도 PNG · 드론 원본)면 긴 변 ≤ 3840px JPEG 사본
    /// (<c>{stem}_render.jpg</c>, 원본 옆)을 만들어 그 경로를 반환. 원본 파일은 디스크에 보존. 축소 실패 시 원본 경로(업로드 단계에서 안내).
    /// </summary>
    public static string PrepareRenderReference(string path, long uploadCap = PromptFlowStudio.Services.Wan.WanApiService.MaxUploadImageBytes)
    {
        if (string.IsNullOrWhiteSpace(path)) return path;
        try
        {
            var fi = new FileInfo(path);
            if (!fi.Exists || fi.Length <= uploadCap || fi.DirectoryName is not { } dir) return path;
            byte[]? bytes = null;
            for (var step = 0; step < RenderCopyLadder.Length; step++)   // 4K q92 → 2560 q85 → 1280 q75 — 상한 이하가 될 때까지
            {
                var (edge, q) = RenderCopyLadder[step];
                bytes = TryEncodeScaledJpeg(fi.FullName, 0, edge, q);
                if (bytes is null) return path;   // 디코드 불가 — 재시도 무의미
                if (bytes.LongLength <= uploadCap) break;
                bytes = null;
            }
            if (bytes is null) return path;
            var outPath = Path.Combine(dir, Path.GetFileNameWithoutExtension(fi.Name) + "_render.jpg");
            File.WriteAllBytes(outPath, bytes);
            return outPath;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            return path;
        }
    }

    /// <summary>
    /// 원본 이미지를 메모리에서 축소해 JPEG 바이트로 인코딩(Windows · System.Drawing). <paramref name="maxWidth"/> · <paramref name="maxEdge"/> 중 0 은 미적용.
    /// EXIF 방향 보정 · 투명 배경 흰색. 디코드 불가 · 비 Windows 면 null.
    /// </summary>
    internal static byte[]? TryEncodeScaledJpeg(string path, int maxWidth, int maxEdge, long quality)
    {
#if WINDOWS
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
            using var src = System.Drawing.Image.FromStream(fs, false, false);
            int w = src.Width, h = src.Height;
            if (w <= 0 || h <= 0) return null;
            var rot = ExifRotation(src);
            var swap = rot is System.Drawing.RotateFlipType.Rotate90FlipNone or System.Drawing.RotateFlipType.Rotate270FlipNone
                or System.Drawing.RotateFlipType.Rotate90FlipX or System.Drawing.RotateFlipType.Rotate270FlipX;
            int ow = swap ? h : w, oh = swap ? w : h;   // 표시 방향 기준 크기
            var s = 1.0;
            if (maxWidth > 0 && ow > maxWidth) s = Math.Min(s, (double)maxWidth / ow);
            var edge = Math.Max(ow, oh);
            if (maxEdge > 0 && edge > maxEdge) s = Math.Min(s, (double)maxEdge / edge);
            int tw = Math.Max(1, (int)Math.Round(w * s)), th = Math.Max(1, (int)Math.Round(h * s));
            using var dst = new System.Drawing.Bitmap(tw, th, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
            using (var g = System.Drawing.Graphics.FromImage(dst))
            using (var attr = new System.Drawing.Imaging.ImageAttributes())
            {
                g.Clear(System.Drawing.Color.White);
                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.HighQuality;
                g.CompositingQuality = System.Drawing.Drawing2D.CompositingQuality.HighQuality;
                attr.SetWrapMode(System.Drawing.Drawing2D.WrapMode.TileFlipXY);   // 가장자리 번짐 방지
                g.DrawImage(src, new System.Drawing.Rectangle(0, 0, tw, th), 0, 0, w, h, System.Drawing.GraphicsUnit.Pixel, attr);
            }
            if (rot != System.Drawing.RotateFlipType.RotateNoneFlipNone) dst.RotateFlip(rot);
            System.Drawing.Imaging.ImageCodecInfo? jpeg = null;
            foreach (var codec in System.Drawing.Imaging.ImageCodecInfo.GetImageEncoders())
                if (codec.FormatID == System.Drawing.Imaging.ImageFormat.Jpeg.Guid) { jpeg = codec; break; }
            using var ms = new MemoryStream();
            if (jpeg is null) dst.Save(ms, System.Drawing.Imaging.ImageFormat.Jpeg);
            else
            {
                using var ep = new System.Drawing.Imaging.EncoderParameters(1);
                ep.Param[0] = new System.Drawing.Imaging.EncoderParameter(System.Drawing.Imaging.Encoder.Quality, Math.Clamp(quality, 1L, 100L));
                dst.Save(ms, jpeg, ep);
            }
            return ms.ToArray();
        }
        catch (Exception ex) when (ex is ArgumentException or OutOfMemoryException or System.Runtime.InteropServices.ExternalException
                                       or IOException or UnauthorizedAccessException or InvalidOperationException or NotSupportedException)
        {
            return null;
        }
#else
        return null;
#endif
    }

#if WINDOWS
    private static System.Drawing.RotateFlipType ExifRotation(System.Drawing.Image img)
    {
        const int OrientationTag = 0x0112;
        if (Array.IndexOf(img.PropertyIdList, OrientationTag) < 0) return System.Drawing.RotateFlipType.RotateNoneFlipNone;
        var v = img.GetPropertyItem(OrientationTag)?.Value;
        if (v is null || v.Length < 2) return System.Drawing.RotateFlipType.RotateNoneFlipNone;
        return BitConverter.ToUInt16(v, 0) switch
        {
            2 => System.Drawing.RotateFlipType.RotateNoneFlipX,
            3 => System.Drawing.RotateFlipType.Rotate180FlipNone,
            4 => System.Drawing.RotateFlipType.Rotate180FlipX,
            5 => System.Drawing.RotateFlipType.Rotate90FlipX,
            6 => System.Drawing.RotateFlipType.Rotate90FlipNone,
            7 => System.Drawing.RotateFlipType.Rotate270FlipX,
            8 => System.Drawing.RotateFlipType.Rotate270FlipNone,
            _ => System.Drawing.RotateFlipType.RotateNoneFlipNone,
        };
    }
#endif

    // ── ⚙️ 고급 설정 접힘 요약 필 ──
    /// <summary>"16:9 가로 · 자막 ON · BGM 없음" / "9:16 세로 · 자막 OFF · 🎵 블루아워 시네마틱 앰비언트" — 접힌 상태에서도 비율 · 자막 · BGM 확인.</summary>
    public static string AdvancedSettingsSummary(bool portrait, bool autoSubtitles, BgmPreset? preset, string? bgmPath)
    {
        var ratio = portrait ? "9:16 세로" : "16:9 가로";
        var sub = autoSubtitles ? "자막 ON" : "자막 OFF";
        var bgm = string.IsNullOrEmpty(bgmPath) ? "BGM 없음"
            : "🎵 " + (preset is not null ? preset.ShortName : Path.GetFileName(bgmPath));
        return ratio + " · " + sub + " · " + bgm;
    }

    // ── 🎵 BGM 프리셋 선택 → 스토리보드 합본 BGM 결선 ──
    /// <summary>선택 드롭다운 항목(값, 라벨) — 없음(무음) + 내장 4종 + 로컬 파일 직접 선택.</summary>
    public static IReadOnlyList<KeyValuePair<string, string>> BgmChoices { get; } = BuildBgmChoices();

    private static KeyValuePair<string, string>[] BuildBgmChoices()
    {
        var p = BuiltInBgmLibraryService.Presets;
        var a = new KeyValuePair<string, string>[p.Length + 2];
        a[0] = new(BuiltInBgmLibraryService.NoneId, "없음 (무음)");
        for (var i = 0; i < p.Length; i++) a[i + 1] = new(p[i].Id, p[i].Label);
        a[^1] = new(BuiltInBgmLibraryService.LocalFileId, LocalBgmChoiceLabel);
        return a;
    }

    /// <summary>드롭다운 "로컬 파일" 항목 — 🎵 BGM 파일 추가로 고른 파일이 활성일 때 선택 표시.</summary>
    public const string LocalBgmChoiceLabel = "📂 로컬 파일 선택됨";

    public const string BgmPresetFailedMessage = "BGM 프리셋을 만들지 못했습니다(디스크 권한 확인).";

    /// <summary>활성 BGM 상태 라벨 — 프리셋 "적용됨: 이름 (35% 자동 믹싱)" · 로컬 "적용됨: 파일명 (N%)" · 없음 null.</summary>
    public static string? BgmAppliedLabel(BgmPreset? preset, string? path, int volumePct)
    {
        if (string.IsNullOrEmpty(path)) return null;
        var pct = volumePct.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return preset is not null
            ? "적용됨: " + preset.ShortName + " (" + pct + "% 자동 믹싱)"
            : "적용됨: " + Path.GetFileName(path) + " (" + pct + "%)";
    }

    // ── ✅ 완성 배너 지속 상태(프로세스 단위) — 페이지 재진입 후에도 닫기 전까지 유지, 새 마스터는 다시 표시 ──
    private static readonly object FinishedLock = new();
    private static string? _finishedMaster;
    private static bool _finishedDismissed;

    /// <summary>완성 마스터 기록 — 다른 경로면 새 알림(닫힘 해제), 같은 경로면 닫힘 상태 유지.</summary>
    public static void RememberFinished(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        lock (FinishedLock)
        {
            if (string.Equals(_finishedMaster, path, StringComparison.OrdinalIgnoreCase)) return;
            _finishedMaster = path;
            _finishedDismissed = false;
        }
    }

    /// <summary>표시할 완성 마스터 — 닫힘 · 미기록 · 파일 부재면 null.</summary>
    public static string? PendingFinished(Func<string, bool>? exists = null)
    {
        string? p;
        lock (FinishedLock) p = _finishedDismissed ? null : _finishedMaster;
        if (p is null) return null;
        try { return (exists ?? File.Exists)(p) ? p : null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }

    /// <summary>배너 닫기(✕).</summary>
    public static void DismissFinished()
    {
        lock (FinishedLock) _finishedDismissed = true;
    }
}
