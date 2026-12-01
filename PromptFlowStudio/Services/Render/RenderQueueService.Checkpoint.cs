using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using PromptFlowStudio.Services.Batch;

namespace PromptFlowStudio.Services.Render;

/// <summary>
/// ♻️ 렌더 큐 크래시 복구 체크포인트 — 구조 전이(적재·시작·완료·취소·정리·재정렬)마다 미완료 작업을
/// <c>%LocalAppData%\PromptFlowStudio\render_queue_checkpoint.json</c> 에 원자적 교체(tmp → Move)로 기록.
///   ▸ 진행률 틱은 기록하지 않음(IO 0 핫패스).
///   ▸ 기록 대상: Pending/Queued/Processing + 중단 표시 작업 + 그 작업과 같은 합본 그룹의 끝난 컷(재개 후 합본 보존).
///   ▸ 복원: Processing 이었던 작업 → Failed(<see cref="InterruptedNotice"/>, <see cref="BatchRenderJob.WasInterrupted"/>) ·
///     Queued/Pending → Pending(자동 디스패치 없음 — 비용 발생 API 재호출은 사용자 1클릭 재개 후에만).
///   ▸ 손상 JSON 은 <c>.corrupt</c> 로 격리 보존 후 빈 큐로 기동(시작 크래시 차단).
///   ▸ 동시 기록은 버전 단조 증가로 직렬화 — 늦게 도착한 오래된 스냅샷이 최신 파일을 덮지 않음.
/// </summary>
public sealed partial class RenderQueueService
{
    public const string CheckpointFileName = "render_queue_checkpoint.json";
    public const string InterruptedNotice = "이전 세션에서 중단됨";
    public const string CorruptCheckpointSuffix = ".corrupt";

    private static readonly JsonSerializerOptions s_checkpointJson = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private readonly object _checkpointGate = new();
    private readonly HashSet<Guid> _recovered = new();
    private string? _checkpointPath;
    private long _checkpointVersion;
    private long _checkpointWritten = -1;

    /// <summary>기본 체크포인트 경로(<c>%LocalAppData%\PromptFlowStudio\render_queue_checkpoint.json</c>).</summary>
    public static string DefaultCheckpointPath
        => Path.Combine(global::PromptFlowStudio.Services.Platform.AppDataPaths.LocalAppData, "PromptFlowStudio", CheckpointFileName);

    /// <summary>활성 체크포인트 경로(null = 비활성 — 테스트 기본).</summary>
    public string? CheckpointPath { get { lock (_gate) return _checkpointPath; } }

    /// <summary>복원된 미완료 작업 중 아직 사용자 결정(재개/정리) 대기 건수.</summary>
    public int RecoverableCount
    {
        get
        {
            lock (_gate)
            {
                var n = 0;
                for (var i = 0; i < Queue.Count; i++) if (IsRecoverableUnsafe(Queue[i])) n++;
                return n;
            }
        }
    }

    /// <summary>그중 렌더 도중 중단(Failed 격하)된 건수.</summary>
    public int InterruptedCount
    {
        get
        {
            lock (_gate)
            {
                var n = 0;
                for (var i = 0; i < Queue.Count; i++) if (IsRecoverableUnsafe(Queue[i]) && Queue[i].WasInterrupted) n++;
                return n;
            }
        }
    }

    /// <summary>
    /// 체크포인트 활성화 + 직전 세션 상태 복원(1회). 복원된 재개 대상 건수 반환. 이미 활성이면 0.
    /// </summary>
    public int EnableCheckpoint(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        lock (_gate)
        {
            if (_checkpointPath is not null || _disposed) return 0;
            _checkpointPath = Path.GetFullPath(path);
        }
        SweepStaleCheckpointTemp(_checkpointPath);
        var restored = RestoreCheckpoint(_checkpointPath);
        if (restored > 0) Raise();
        PersistCheckpoint();   // 정규화(중단 표시 반영) 즉시 기록 — 재크래시 시에도 중단 이력 유지
        return restored;
    }

    private int RestoreCheckpoint(string path)
    {
        List<BatchRenderJob>? jobs;
        try
        {
            if (!File.Exists(path)) return 0;
            var env = JsonSerializer.Deserialize<CheckpointEnvelope>(File.ReadAllText(path), s_checkpointJson);
            jobs = env?.Jobs;
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or ArgumentException)
        {
            // 🧯 손상 체크포인트 — 격리 보존 후 빈 큐 기동(다음 기록이 덮어쓰기 전에 증거 보존)
            Program.Log("RenderQueue.CheckpointCorrupt", ex);
            try { File.Move(path, path + CorruptCheckpointSuffix, overwrite: true); }
            catch (Exception mv) when (mv is IOException or UnauthorizedAccessException) { Program.Log("RenderQueue.CheckpointCorrupt", mv); }
            return 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Program.Log("RenderQueue.CheckpointRead", ex);
            return 0;
        }
        if (jobs is null || jobs.Count == 0) return 0;

        var restored = 0;
        lock (_gate)
        {
            for (var i = 0; i < jobs.Count; i++)
            {
                var job = jobs[i];
                if (job is null || job.JobId == Guid.Empty || IndexOf(job.JobId) >= 0) continue;   // 스키마 검증 · alreadyRegistered
                job.Prompt ??= "";
                job.Resolution ??= RenderCostEstimatorService.DefaultResolution;
                job.UserCancelRequested = false;
                switch (job.Status)
                {
                    case BatchJobStatus.Processing:
                        job.Status = BatchJobStatus.Failed;
                        job.ProgressPercent = 0;
                        job.StartedAtUtc = null;
                        job.WasInterrupted = true;
                        job.ErrorMessage = InterruptedNotice;
                        job.IsQuarantined = false;
                        job.QuarantineReason = null;
                        break;
                    case BatchJobStatus.Queued or BatchJobStatus.Pending:
                        job.Status = BatchJobStatus.Pending;   // 자동 디스패치 금지 — 사용자 재개 대기
                        job.ProgressPercent = 0;
                        job.StartedAtUtc = null;
                        break;
                }
                Queue.Add(job);
                if (job.Status == BatchJobStatus.Pending || (job.Status == BatchJobStatus.Failed && job.WasInterrupted))
                {
                    _recovered.Add(job.JobId);
                    restored++;
                }
            }
        }
        return restored;
    }

    /// <summary>🔄 중단된 작업 재개 — 복원 대상 전부 Queued 재적재 후 워커 기동. 재개 건수.</summary>
    public int ResumeInterrupted()
    {
        var n = 0;
        lock (_gate)
        {
            for (var i = 0; i < Queue.Count; i++)
            {
                var job = Queue[i];
                if (!IsRecoverableUnsafe(job)) continue;
                job.Status = BatchJobStatus.Queued;
                job.ProgressPercent = 0;
                job.CompletedAt = null;
                ResetRunInfo(job);
                if (job.StitchGroupId is { Length: > 0 } g) _stitchedGroups.Remove(g);
                n++;
            }
            _recovered.Clear();
        }
        Raise();
        PersistCheckpoint();
        if (n > 0) EnsureWorker();
        return n;
    }

    /// <summary>🧹 중단 기록 정리 — 복원 대상 작업을 큐에서 제거(산출 미디어는 건드리지 않음). 제거 건수.</summary>
    public int DismissInterrupted()
    {
        var n = 0;
        lock (_gate)
        {
            for (var i = Queue.Count - 1; i >= 0; i--)
            {
                if (!IsRecoverableUnsafe(Queue[i])) continue;
                Queue.RemoveAt(i);
                n++;
            }
            _recovered.Clear();
        }
        Raise();
        PersistCheckpoint();
        return n;
    }

    private bool IsRecoverableUnsafe(BatchRenderJob job)
        => _recovered.Contains(job.JobId)
           && (job.Status == BatchJobStatus.Pending || (job.Status == BatchJobStatus.Failed && job.WasInterrupted));

    /// <summary>직전 세션이 tmp 기록 ~ Move 사이에 죽어 남긴 <c>.tmp</c> 고아 회수(본 파일은 보존 · 실패 격리).</summary>
    internal static bool SweepStaleCheckpointTemp(string path)
    {
        var tmp = path + ".tmp";
        try
        {
            if (!File.Exists(tmp)) return false;
            File.Delete(tmp);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            Program.Log("RenderQueue.CheckpointTmpSweep", ex);
            return false;
        }
    }

    /// <summary>구조 전이 직후 호출 — 비활성이면 무동작. 실패는 격리(큐 동작 무영향).</summary>
    private void PersistCheckpoint()
    {
        string? path;
        long version;
        string? json;
        lock (_gate)
        {
            path = _checkpointPath;
            if (path is null) return;
            version = ++_checkpointVersion;
            if (!TrySerializeCheckpointUnsafe(out json)) return;   // 직렬화 실패 — 기존 파일 보존(삭제 금지)
        }
        lock (_checkpointGate)
        {
            if (version <= _checkpointWritten) return;   // 더 새 스냅샷이 이미 기록됨
            var tmp = path + ".tmp";
            try
            {
                if (json is null) { if (File.Exists(path)) File.Delete(path); }
                else
                {
                    var dir = Path.GetDirectoryName(path);
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                    File.WriteAllText(tmp, json);
                    File.Move(tmp, path, overwrite: true);
                }
                _checkpointWritten = version;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                Program.Log("RenderQueue.CheckpointWrite", ex);
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch (Exception ex2) when (ex2 is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    /// <summary>잠금 하 — 성공 시 true(기록 대상 없으면 json=null → 파일 삭제). 직렬화 실패는 false.</summary>
    private bool TrySerializeCheckpointUnsafe(out string? json)
    {
        json = null;
        HashSet<string>? liveGroups = null;
        for (var i = 0; i < Queue.Count; i++)
            if (IsCheckpointLive(Queue[i]) && Queue[i].StitchGroupId is { Length: > 0 } g)
                (liveGroups ??= new HashSet<string>(StringComparer.Ordinal)).Add(g);
        List<BatchRenderJob>? keep = null;
        for (var i = 0; i < Queue.Count; i++)
        {
            var j = Queue[i];
            if (IsCheckpointLive(j) || (liveGroups is not null && j.StitchGroupId is { Length: > 0 } g && liveGroups.Contains(g)))
                (keep ??= new List<BatchRenderJob>()).Add(j);
        }
        if (keep is null) return true;
        try { json = JsonSerializer.Serialize(new CheckpointEnvelope { Version = 1, SavedAtUtc = DateTimeOffset.UtcNow, Jobs = keep }, s_checkpointJson); return true; }
        catch (Exception ex) when (ex is NotSupportedException or JsonException or InvalidOperationException)
        {
            Program.Log("RenderQueue.CheckpointSerialize", ex);
            return false;
        }
    }

    private static bool IsCheckpointLive(BatchRenderJob j)
        => j.Status is BatchJobStatus.Pending or BatchJobStatus.Queued or BatchJobStatus.Processing
           || (j.Status == BatchJobStatus.Failed && j.WasInterrupted);

    private sealed class CheckpointEnvelope
    {
        public int Version { get; set; }
        public DateTimeOffset SavedAtUtc { get; set; }
        public List<BatchRenderJob>? Jobs { get; set; }
    }
}
