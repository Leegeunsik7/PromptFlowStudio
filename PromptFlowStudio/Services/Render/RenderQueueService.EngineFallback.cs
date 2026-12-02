using System;
using System.Collections.Generic;
using PromptFlowStudio.Services.Batch;
using PromptFlowStudio.Services.Wan;

namespace PromptFlowStudio.Services.Render;

/// <summary>
/// 🛡️ 렌더 큐 스마트 멀티 엔진 우회 — 1차 엔진이 할당량 소진 · 서비스 불가 · QC 반복 결함으로 실패하면
///   <see cref="EngineFallbackRouter"/> 가 고른 구성된 보조 엔진으로 작업 메타(<see cref="VideoEngineRenderExecutionEngine.MetaEngineOverride"/>)를
///   지정해 Queued 로 되돌린다(격리 대신). 시도 엔진은 <see cref="MetaEngineFallbackTried"/> 에 누적 — 같은 엔진 재진입 · 핑퐁 차단.
/// </summary>
public sealed partial class RenderQueueService
{
    /// <summary>우회로 이미 시도한 엔진 키 목록(쉼표 구분 · 1차 포함).</summary>
    public const string MetaEngineFallbackTried = "engine.fallback.tried";
    /// <summary>우회 안내(🛡️ 보조 엔진으로 자동 전환됨 → 대상 · 사유).</summary>
    public const string MetaEngineFallbackNotice = "engine.fallback.notice";
    /// <summary>QC 반복 결함 우회 수행 표시(작업당 1회).</summary>
    public const string MetaEngineFallbackQc = "engine.fallback.qc";

    /// <summary>엔진 헬스 기록 · 우회 선정기(null = 기존 동작: 격리).</summary>
    public EngineFallbackRouter? FallbackRouter { get; set; }
    /// <summary>우회 후보 엔진(보통 <see cref="VideoEngineSelector.All"/>).</summary>
    public Func<IReadOnlyList<IVideoGenerationEngine>>? FallbackCandidates { get; set; }
    /// <summary>true 반환 시 우회 금지(Mock 렌더 모드).</summary>
    public Func<bool>? SuppressFallback { get; set; }

    /// <summary>예외 메시지 기반 우회 시도 — 실패 기록은 항상, 우회 성공 시 Queued 복귀(true).</summary>
    private bool TryEngineFallback(BatchRenderJob job, string? message)
    {
        var kind = EngineFallbackRouter.Classify(message);
        lock (_gate)
        {
            RecordEngineFailureLocked(job, kind);
            return EngineFallbackRouter.ShouldFallback(kind) && TryEngineFallbackLocked(job, kind);
        }
    }

    /// <summary>
    /// 잠금 보유 상태에서 보조 엔진 지정 + Queued 복귀. 라우터/후보 미설정 · Mock 모드 · 사용자 취소 · 후보 없음(미구성/시도함/홉 상한) = false.
    /// </summary>
    private bool TryEngineFallbackLocked(BatchRenderJob job, EngineFailureKind kind)
    {
        var router = FallbackRouter;
        var candidates = FallbackCandidates;
        if (router is null || candidates is null || job.Status == BatchJobStatus.Cancelled) return false;
        try
        {
            if (SuppressFallback?.Invoke() == true) return false;
            if (string.Equals(job.EngineKind, RenderEngineKind.Mock, StringComparison.Ordinal)) return false;   // Mock 결과는 실제 엔진과 섞지 않음
            var failed = MultiDurationPlanner.MetaOf(job, VideoEngineRenderExecutionEngine.MetaEngineKey);
            var tried = EngineFallbackRouter.ParseTried(MultiDurationPlanner.MetaOf(job, MetaEngineFallbackTried));
            if (failed is { Length: > 0 } && !ContainsKey(tried, failed)) tried.Add(failed);
            if (tried.Count == 0) return false;   // 실행 엔진 미상 — 어떤 엔진을 피해야 할지 모르면 우회하지 않음(루프 방지)
            var pick = router.SelectFallback(candidates(), failed, tried);
            if (pick is null) return false;
            tried.Add(pick.Key);
            var name = string.IsNullOrWhiteSpace(pick.DisplayName) ? pick.Key : pick.DisplayName;
            var notice = EngineFallbackRouter.BuildFallbackNotice(name, kind);
            var meta = MultiDurationPlanner.WithMeta(job.Metadata, VideoEngineRenderExecutionEngine.MetaEngineOverride, pick.Key);
            meta[MetaEngineFallbackTried] = EngineFallbackRouter.JoinTried(tried);
            meta[MetaEngineFallbackNotice] = notice;
            if (kind == EngineFailureKind.RepeatQc) meta[MetaEngineFallbackQc] = "true";
            job.Metadata = meta;
            job.Status = BatchJobStatus.Queued;
            job.ProgressPercent = 0;
            job.ErrorMessage = notice;
            job.IsQuarantined = false;
            job.QuarantineReason = null;
            Program.Log("RenderQueue.EngineFallback", new InvalidOperationException(notice));
            return true;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { Program.Log("RenderQueue.EngineFallback", ex); return false; }
    }

    /// <summary>QC 반복 결함(자가 치유 후에도 결함) — 작업당 1회만 보조 엔진으로 우회. 잠금 보유 상태에서 호출.</summary>
    private bool TryQcFallbackLocked(BatchRenderJob job)
    {
        RecordEngineFailureLocked(job, EngineFailureKind.RepeatQc);
        if (MultiDurationPlanner.MetaOf(job, MetaEngineFallbackQc) == "true") return false;
        return TryEngineFallbackLocked(job, EngineFailureKind.RepeatQc);
    }

    private void RecordEngineFailureLocked(BatchRenderJob job, EngineFailureKind kind)
    {
        var key = MultiDurationPlanner.MetaOf(job, VideoEngineRenderExecutionEngine.MetaEngineKey);
        if (key is not { Length: > 0 }) return;
        try { FallbackRouter?.RecordFailure(key, kind); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { Program.Log("RenderQueue.EngineHealth", ex); }
    }

    /// <summary>완료 1건 헬스 기록(QC 경고 포함 여부) — 실행 엔진 키가 없으면(시뮬레이션) 생략.</summary>
    private void RecordEngineSuccess(BatchRenderJob job, TimeSpan latency)
    {
        var key = MultiDurationPlanner.MetaOf(job, VideoEngineRenderExecutionEngine.MetaEngineKey);
        if (key is not { Length: > 0 } || string.Equals(job.EngineKind, RenderEngineKind.Mock, StringComparison.Ordinal)) return;
        var qcWarn = MultiDurationPlanner.MetaOf(job, MetaQcDegraded) is { Length: > 0 };
        try { FallbackRouter?.RecordSuccess(key, latency, qcWarn); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { Program.Log("RenderQueue.EngineHealth", ex); }
    }

    /// <summary>💰 QC 자가 치유를 상한 때문에 생략했을 때의 경고 접두.</summary>
    public const string QcBudgetSkippedPrefix = "⚠ QC 경고(💰 일일 유료 호출 상한 도달 — 자동 재생성 생략 · 클립 보존): ";

    /// <summary>실행 엔진(메타 키)의 남은 일일 유료 예산 — 라우터 미설정 · 키 미상 · 로컬/Mock = true.</summary>
    private bool HasPaidBudgetFor(BatchRenderJob job)
    {
        var router = FallbackRouter;
        if (router is null) return true;
        var key = MultiDurationPlanner.MetaOf(job, VideoEngineRenderExecutionEngine.MetaEngineKey);
        try { return key is not { Length: > 0 } || router.HasPaidBudget(key); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { Program.Log("RenderQueue.BudgetPeek", ex); return true; }
    }

    /// <summary>사용자 재시도 — 이전 우회 지정 · 시도 목록 해제(1차 엔진부터 다시 · 필요 시 자동 우회 재개).</summary>
    private static void ClearEngineFallbackMeta(Dictionary<string, string> meta)
    {
        meta.Remove(VideoEngineRenderExecutionEngine.MetaEngineOverride);
        meta.Remove(MetaEngineFallbackTried);
        meta.Remove(MetaEngineFallbackNotice);
        meta.Remove(MetaEngineFallbackQc);
    }

    private static bool ContainsKey(List<string> keys, string key)
    {
        for (var i = 0; i < keys.Count; i++) if (string.Equals(keys[i], key, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }
}
