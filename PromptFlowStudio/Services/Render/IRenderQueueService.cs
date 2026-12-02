using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Threading;
using System.Threading.Tasks;
using PromptFlowStudio.Services.Batch;

namespace PromptFlowStudio.Services.Render;

/// <summary>
/// [PromptFlowStudio] 전역 렌더 큐 — 대량 양산 작업을 적재하고 백그라운드 워커가 순차 렌더(Queued → Processing → Completed).
///   ⚠ <see cref="Queue"/> 변경·작업 필드 갱신은 내부 잠금 하에서만 발생 — UI 는 <see cref="Snapshot"/> 으로 읽고 <see cref="OnChange"/> 구독.
/// </summary>
public interface IRenderQueueService : IDisposable
{
    ObservableCollection<BatchRenderJob> Queue { get; }
    bool IsPaused { get; }
    /// <summary>VRAM 위험 수준(≥95%) 감지로 자동 일시정지됨 — <see cref="ResumeQueue"/> 시 해제.</summary>
    bool IsVramPaused { get; }
    /// <summary>출력 드라이브 잔여 5GB 미만 감지로 자동 일시정지됨 — <see cref="ResumeQueue"/> 시 해제.</summary>
    bool IsDiskPaused => false;
    BatchRenderJob? ActiveJob { get; }
    /// <summary>⏱️ 남은 예상 소요(표본 없음 = null).</summary>
    TimeSpan? EstimatedRemainingTime => null;
    /// <summary>⏱️ 예상 완료 시각(산출 불가 = null).</summary>
    DateTimeOffset? EstimatedCompletionTime => null;
    /// <summary>⏱️ 롤링 평균 기준 초/작업(1080p60 환산 · 표본 없음 = null) — 작업별 남은 시간 폴백.</summary>
    double? BaselineSecondsPerJob => null;

    /// <summary>큐/작업 상태 변경 알림 — 워커 스레드에서 발생할 수 있음.</summary>
    event Action? OnChange;

    /// <summary>작업 일괄 등록(Queued 로 전환) — 이미 등록된 JobId 는 건너뜀. 실제 적재 건수 반환.</summary>
    int Enqueue(IEnumerable<BatchRenderJob> jobs);

    /// <summary>
    /// 듀레이션 모드 단위 적재 — 멀티 샷(10s/15s)은 동일 그룹 키 하위 컷 2~3개로 전개해 단일 잠금 하 원자적 삽입(<see cref="MultiDurationPlanner.Expand"/>).
    /// 적재된 작업 반환(중복 등으로 일부라도 누락 시 빈 배열).
    /// </summary>
    IReadOnlyList<BatchRenderJob> EnqueueJob(BatchRenderJob job, IReadOnlyList<string?>? subPrompts = null, string? projectName = null)
    {
        ArgumentNullException.ThrowIfNull(job);
        var jobs = MultiDurationPlanner.Expand(job, subPrompts, projectName);
        return Enqueue(jobs) == jobs.Length ? jobs : Array.Empty<BatchRenderJob>();
    }
    bool CancelJob(Guid jobId);

    /// <summary>
    /// 합본 그룹(<see cref="BatchRenderJob.StitchGroupId"/>) 일괄 취소 — 대기 컷 먼저 Cancelled 확정 후 진행 중 컷 취소(엔진 프로세스 킬 · ComfyUI <c>/interrupt</c>).
    /// 기본 구현은 <see cref="Snapshot"/> + <see cref="CancelJob"/> 조합. 취소된 작업 수 반환.
    /// </summary>
    int CancelJobGroup(string stitchGroupId)
    {
        if (string.IsNullOrEmpty(stitchGroupId)) return 0;
        var snap = Snapshot();
        var n = 0;
        for (var pass = 0; pass < 2; pass++)
            for (var i = 0; i < snap.Length; i++)
            {
                var j = snap[i];
                if (!FFmpegVideoStitchService.IsInGroup(j, stitchGroupId)) continue;   // 스토리보드 전송 그룹(메타) 포함
                if ((pass == 0) == (j.Status == BatchJobStatus.Processing)) continue;   // 1패스: 대기 컷 · 2패스: 진행 컷
                if (CancelJob(j.JobId)) n++;
            }
        return n;
    }
    bool RetryJob(Guid jobId);

    /// <summary>
    /// 🔁 결함 컷 단건 재생성 — 끝난 작업(완료·실패·취소)을 새 시드로 같은 자리에 재적재(그룹/CutIndex 유지 → 합본 순서 보존).
    /// QC 자가 치유 메타 초기화(재시도 1회 다시 허용) · 재생성 횟수 기록. 대기/진행 중이거나 미지원 큐면 false.
    /// </summary>
    bool RegenerateJob(Guid jobId, long newSeed) => false;
    /// <summary>
    /// ✏️ 인라인 수정 재생성 — <see cref="RegenerateJob(Guid, long)"/> 과 같되 <paramref name="editedPrompt"/>(컷 원문)로 교체하고
    /// 저장된 공유 앵커(<see cref="MultiCutContinuity.MetaAnchors"/>)를 재부착. null 이면 기존 재생성, 공백뿐이면 false.
    /// 미지원 큐는 수정 없는 재생성만 허용(수정문을 조용히 버리지 않도록 false).
    /// </summary>
    bool RegenerateJob(Guid jobId, long newSeed, string? editedPrompt) => editedPrompt is null && RegenerateJob(jobId, newSeed);
    /// <summary>
    /// 🎲 1클릭 재시도 — <see cref="RegenerateJob"/> 과 같되 <paramref name="stabilize"/> 면 원문을 보존하고 QC 안정화 앵커를 붙여 재적재.
    /// 미지원 큐는 새 시드 재생성으로 폴백.
    /// </summary>
    bool RetryFresh(Guid jobId, long newSeed, bool stabilize) => RegenerateJob(jobId, newSeed);
    int ClearCompleted();
    /// <summary>🧹 완료/실패 항목 정리 — 끝난 작업(완료·실패·취소)을 목록에서만 제거(산출 미디어 보존). 미지원 큐는 완료 항목만.</summary>
    int ClearFinished() => ClearCompleted();

    /// <summary>⚡ 대기 작업 우선순위 — 바로 위 대기 작업과 자리 교환(대기/보류 상태만). 이동 시 true.</summary>
    bool MoveJobUp(Guid jobId) => false;
    /// <summary>⚡ 대기 작업 우선순위 — 바로 아래 대기 작업과 자리 교환.</summary>
    bool MoveJobDown(Guid jobId) => false;
    /// <summary>⚡ 최우선 실행 — 대기열 1순위(다음 디스패치 대상)로 즉시 끌어올림.</summary>
    bool MoveJobToTop(Guid jobId) => false;
    void PauseQueue();
    void ResumeQueue();
    /// <summary>⚡ 대기 작업이 있는데 워커가 유휴면 즉시 기동 — 기동했으면 true(일시정지 · 대기 없음 · 이미 실행 중은 false).</summary>
    bool WakeWorker() => false;
    /// <summary>백그라운드 워커 실행 중 여부(진단용).</summary>
    bool IsWorkerRunning => false;
    /// <summary>워커 루프가 예기치 않게 종료된 마지막 원인(자가 복구 후에도 진단용 보존 · 없으면 null).</summary>
    string? LastWorkerError => null;

    /// <summary>♻️ 이전 세션 체크포인트에서 복원돼 사용자 결정(재개/정리)을 기다리는 작업 수. 미지원 큐는 0.</summary>
    int RecoverableCount => 0;
    /// <summary>그중 렌더 도중 비정상 종료로 중단된 작업 수.</summary>
    int InterruptedCount => 0;
    /// <summary>🔄 중단된 작업 재개 — 복원 대상을 Queued 로 재적재. 재개 건수.</summary>
    int ResumeInterrupted() => 0;
    /// <summary>🧹 중단 기록 정리 — 복원 대상을 큐 목록에서 제거(산출 미디어 보존). 제거 건수.</summary>
    int DismissInterrupted() => 0;

    /// <summary>잠금 하 복사본 — 렌더 스레드에서 안전하게 열거.</summary>
    BatchRenderJob[] Snapshot();

    /// <summary>Queued 작업이 소진될 때까지 순차 처리(일시정지 중엔 대기).</summary>
    Task ProcessQueueAsync(CancellationToken ct);
}
