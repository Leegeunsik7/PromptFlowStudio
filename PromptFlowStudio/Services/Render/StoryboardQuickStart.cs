using System.Globalization;

namespace PromptFlowStudio.Services.Render;

/// <summary>스토리보드 통합 입력 판별 — 비어 있음 / 유튜브 URL / 로컬 영상 경로 / 텍스트 프롬프트(테마).</summary>
public enum QuickStartInputKind : byte { Empty, YouTubeUrl, LocalVideo, TextPrompt }

/// <summary>[🎬 지금 바로 동영상 생성] 차단 사유 — None 이면 즉시 전송 가능.</summary>
public enum QuickStartBlock : byte { None, Busy, EmptyDeck, EmptyPrompt, EngineNotReady }

/// <summary>
/// [PromptFlowStudio] 스토리보드 2단계 워크플로우(입력 → ✨ 15초 자동 구성 → 🎬 즉시 생성) 순수 판정기(BCL · 할당 최소).
///   ▸ 입력 판별: 유튜브 URL(SSRF 방지 파서 재사용) → 로컬 영상 확장자 → 텍스트 프롬프트.
///   ▸ 텍스트 프롬프트 → 3컷 × 5초 = 15초 덱(<see cref="VideoHighlightRemixService.BuildDeck"/> 텍스트 전용 모드 재사용 · 되돌리기는 VM 스냅샷).
///   ▸ 엔진 준비도: Mock 모드 · 활성 엔진 구성 · 클라우드 키 중 하나라도 충족해야 전송(미충족 시 /settings 안내 배너 — 무음 0/3 정체 금지).
///   ▸ 큐 일시정지(수동 · VRAM · 디스크) 상태면 생성 클릭 시 즉시 재개 — /queue 방문 없이 렌더 시작.
///   ▸ 자동 합본은 전송 그룹의 실제 컷 수(2~<see cref="MaxAutoStitchCuts"/>)로 판정 — 3컷 15초 덱도 완료 즉시 합본.
/// </summary>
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
        if (!queue.IsPaused) return false;
        queue.ResumeQueue();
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
        if (hasMaster) return "✅ 15초 영상 완성!";
        if (stitching) return "🎞️ " + total.ToString(CultureInfo.InvariantCulture) + "컷 합치는 중...";
        if (total <= 0) return "대기 중";
        var cur = Math.Clamp(done + 1, 1, total);
        return done >= total
            ? "✅ " + total.ToString(CultureInfo.InvariantCulture) + "/" + total.ToString(CultureInfo.InvariantCulture) + "컷 렌더 완료 — 합본 준비 중..."
            : "생성 중 " + cur.ToString(CultureInfo.InvariantCulture) + "/" + total.ToString(CultureInfo.InvariantCulture) + "컷...";
    }

    private static bool LooksLikePath(string t)
        => (t.Length >= 3 && char.IsLetter(t[0]) && t[1] == ':' && (t[2] == '\\' || t[2] == '/'))
           || t.StartsWith(@"\\", StringComparison.Ordinal) || t.StartsWith("/", StringComparison.Ordinal)
           || t.StartsWith("./", StringComparison.Ordinal) || t.StartsWith(@".\", StringComparison.Ordinal)
           || (t.IndexOf(' ') < 0 && t.IndexOfAny(SepChars) < 0);   // 공백 없는 파일명 단독(clip.mp4)

    private static readonly char[] SepChars = { ',', ';' };
}
