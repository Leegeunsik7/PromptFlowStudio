using System;
using System.Collections.Generic;
using System.Globalization;
using PromptFlowStudio.Services.AI;
using PromptFlowStudio.Services.Batch;

namespace PromptFlowStudio.Services.Render;

/// <summary>컷 간 공유 시각 앵커 — 피사체 · 의상 · 장소(각각 없으면 null).</summary>
public readonly record struct MultiCutAnchor(string? Subject, string? Wardrobe, string? Setting)
{
    public bool IsEmpty => Subject is null && Wardrobe is null && Setting is null;
}

/// <summary>컷 단위 QC 상태 — 합본 전 컷별 배지.</summary>
public enum CutQcState : byte { Waiting, Rendering, Healing, Passed, SelfHealed, Degraded, Failed }

/// <summary>합본 그룹 내 컷 1건의 상태 스냅샷.</summary>
/// <param name="EditablePrompt">인라인 수정용 컷 원문(앵커 제외) — 메타 없으면 현재 프롬프트.</param>
public readonly record struct CutStatus(int CutIndex, Guid JobId, CutQcState State, string? Diagnosis, int Regenerations, string? EditablePrompt = null);

/// <summary>
/// 🎞️ 멀티 컷(4컷 성장 일기 · 15초 릴스) 연속성 — 컷 1 피사체/의상/장소 앵커를 전 컷에 전파하고 🧠 플루토 학습 앵커를 공통 부착,
/// 하드 컷 전환을 기본으로 기록. 렌더 큐 스냅샷에서 컷별 QC 상태를 산출하고 결함 컷 1건만 재생성(전체 재렌더 없음).
/// 순수 BCL · 무상태 · throw 없음(인자 null 허용).
/// </summary>
public static class MultiCutContinuity
{
    public const string SubjectPrefix = "same subject as cut 1: ";
    public const string WardrobePrefix = "same wardrobe as cut 1: ";
    public const string SettingPrefix = "same setting as cut 1: ";
    /// <summary>컷 공통 학습 앵커 상한 — 프롬프트 비대화 방지.</summary>
    public const int MaxLearnedAnchors = 2;
    /// <summary>앵커 절 최대 길이(문자).</summary>
    public const int MaxClauseLength = 80;
    /// <summary>재생성 횟수 메타.</summary>
    public const string MetaRegenCount = "cut.regen";
    /// <summary>재생성 시드 간격 — 원 시드 계열(MasterSeed + i)과 겹치지 않게.</summary>
    public const long RegenSeedStride = 7919;
    /// <summary>컷 원문(앵커 부착 전) 메타 — 인라인 수정 입력의 초깃값.</summary>
    public const string MetaRawPrompt = "cut.raw";
    /// <summary>컷 공유 앵커 조각 메타(줄 단위 <c>종류|문구</c>) — 인라인 수정 후에도 연속성 앵커 재부착.</summary>
    public const string MetaAnchors = "cut.anchors";
    /// <summary>인라인 수정 프롬프트 최대 길이(문자) — 초과분 절단.</summary>
    public const int MaxEditedPromptLength = 2000;

    /// <summary>🎥 기본 샷 스케일 리듬 — 컷 1 설정(와이드) → 중간 컷 미디엄/미디엄 클로즈업 교차 → 마지막(4컷 이상) 마무리 와이드.</summary>
    public const string ShotEstablishing = "establishing wide shot";
    public const string ShotMedium = "medium shot";
    public const string ShotMediumCloseUp = "medium close-up shot";
    public const string ShotResolution = "medium-wide resolution shot";

    // 사용자가 카메라 거리를 이미 지정했는지 판정 — 지정 시 리듬 미부착.
    private static readonly string[] ShotKeys =
    {
        "close-up", "closeup", "close up", "wide shot", "wide-shot", "wide angle", "wide-angle", "medium shot", "medium-wide", "medium wide",
        "long shot", "full shot", "full body", "full-body", "establishing", "extreme close", "extreme wide", "aerial", "bird's-eye", "birds-eye", "overhead shot",
        "macro", "cowboy shot", "two-shot", "two shot", "over-the-shoulder", "point of view", "pov shot", "pov,", "headshot", "bust shot",
        "클로즈업", "클로즈 업", "와이드", "풀샷", "풀 샷", "미디엄", "바스트샷", "롱샷", "부감", "항공샷", "전신", "익스트림", "근접", "원경", "광각",
    };

    private static readonly string[] WardrobeKeys =
    {
        "wearing", "outfit", "dress", "shirt", "jacket", "raincoat", "coat", "uniform", "hoodie", "sweater", "onesie", "romper",
        "hanbok", "scarf", "bib", "apron",
        "옷", "의상", "원피스", "한복", "모자", "우비", "턱받이", "배냇저고리", "유니폼", "셔츠", "드레스", "점퍼", "니트", "내복",
    };

    private static readonly string[] SettingKeys =
    {
        "room", "nursery", "kitchen", "garden", "park", "beach", "studio", "background", "backdrop", "indoors", "outdoors", "street",
        "cafe", "forest", "meadow", "bedroom", "playground",
        "배경", "거실", "공원", "아기방", "실내", "야외", "해변", "스튜디오", "정원", "부엌", "놀이터", "숲", "카페", "침실",
    };

    /// <summary>
    /// 컷 1 프롬프트에서 의상 · 장소 절을 추출(피사체는 호출자가 정함). 의상 우선 — 같은 절은 장소로 중복 사용하지 않음.
    /// 피사체 문구에 이미 들어 있는 절은 생략(중복 부착 방지).
    /// </summary>
    public static MultiCutAnchor Extract(string? firstPrompt, string? subject)
    {
        var subj = string.IsNullOrWhiteSpace(subject) ? null : Clip(StripShotClauses(subject.Trim()));   // 컷 1 카메라 거리가 전 컷 피사체 앵커로 번지지 않게
        string? wardrobe = null, setting = null;
        var clauses = MultiDurationPlanner.SplitClauses(firstPrompt, true, out _, alwaysComma: true);
        for (var i = 0; i < clauses.Count; i++)
        {
            var c = clauses[i];
            if (subj is not null && subj.Contains(c, StringComparison.OrdinalIgnoreCase)) continue;
            if (wardrobe is null && ContainsAny(c, WardrobeKeys)) { wardrobe = Clip(c); continue; }
            if (setting is null && ContainsAny(c, SettingKeys)) setting = Clip(c);
        }
        return new MultiCutAnchor(subj, wardrobe, setting);
    }

    /// <summary>
    /// 컷 프롬프트에 공유 앵커 부착(멱등 · 대소문자 무시 포함 검사). 학습 앵커는 전 컷 공통(최대 <see cref="MaxLearnedAnchors"/>),
    /// 의상/장소는 컷 2부터, 피사체 구문은 항상 마지막(기존 계약: <c>…, same subject as cut 1: X</c>).
    /// <paramref name="totalCuts"/> ≥ 2 면 카메라 거리 미지정 컷에 샷 스케일 리듬(<see cref="ShotScaleFor"/>)을 원문 바로 뒤에 부착.
    /// </summary>
    public static string Apply(string? prompt, MultiCutAnchor anchor, int cutIndex, PlutoLearnedGuidance? guidance = null, int totalCuts = 0)
        => Compose(prompt, Pieces(anchor, cutIndex, guidance, totalCuts));

    /// <summary>
    /// 🎥 컷 위치별 기본 샷 스케일 — 컷 1 <see cref="ShotEstablishing"/>, 4컷 이상의 마지막 <see cref="ShotResolution"/>,
    /// 그 사이 <see cref="ShotMedium"/> ↔ <see cref="ShotMediumCloseUp"/> 교차. 단일 컷/범위 밖은 null(리듬 없음).
    /// </summary>
    public static string? ShotScaleFor(int cutIndex, int totalCuts)
    {
        if (totalCuts < 2 || cutIndex < 1 || cutIndex > totalCuts) return null;
        if (cutIndex == 1) return ShotEstablishing;
        if (totalCuts >= 4 && cutIndex == totalCuts) return ShotResolution;
        return (cutIndex & 1) == 0 ? ShotMedium : ShotMediumCloseUp;
    }

    /// <summary>프롬프트가 카메라 거리/샷 스케일을 이미 지정했는지(대소문자 무시).</summary>
    public static bool HasShotScale(string? prompt) => !string.IsNullOrEmpty(prompt) && ContainsAny(prompt, ShotKeys);

    /// <summary>앵커 조각 직렬화(<see cref="MetaAnchors"/> 값) — 인라인 수정 재생성 시 <see cref="ReapplyAnchors"/> 로 재부착.</summary>
    public static string EncodeAnchors(MultiCutAnchor anchor, int cutIndex, PlutoLearnedGuidance? guidance = null, int totalCuts = 0)
    {
        var pieces = Pieces(anchor, cutIndex, guidance, totalCuts);
        var sb = new System.Text.StringBuilder(pieces.Count * 48);
        for (var i = 0; i < pieces.Count; i++)
        {
            if (sb.Length > 0) sb.Append('\n');
            sb.Append(pieces[i].Kind).Append('|').Append(pieces[i].Text.Replace('\n', ' ').Replace('\r', ' '));
        }
        return sb.ToString();
    }

    /// <summary>
    /// ✏️ 인라인 수정 원문에 공유 앵커 재부착 — <paramref name="encoded"/>(<see cref="MetaAnchors"/>) 우선, 없으면(구 작업)
    /// <paramref name="previousPrompt"/> 의 <c>same … as cut 1:</c> 절만 보존. 수정문이 카메라 거리를 지정하면 샷 리듬 생략.
    /// </summary>
    public static string ReapplyAnchors(string? edited, string? encoded, string? previousPrompt)
    {
        var pieces = new List<(char Kind, string Text)>(6);
        if (!string.IsNullOrEmpty(encoded))
        {
            foreach (var line in encoded.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                if (line.Length > 2 && line[1] == '|' && IsPieceKind(line[0])) pieces.Add((line[0], line[2..]));
        }
        else if (!string.IsNullOrEmpty(previousPrompt))
        {
            foreach (var c in previousPrompt.Split(", ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (c.StartsWith(WardrobePrefix, StringComparison.Ordinal)) pieces.Add(('W', c[WardrobePrefix.Length..]));
                else if (c.StartsWith(SettingPrefix, StringComparison.Ordinal)) pieces.Add(('S', c[SettingPrefix.Length..]));
                else if (c.StartsWith(SubjectPrefix, StringComparison.Ordinal)) pieces.Add(('U', c[SubjectPrefix.Length..]));
            }
        }
        return Compose(edited, pieces);
    }

    /// <summary>인라인 수정 입력 정규화 — 공백/null → null(재생성 거부 근거), 길이 상한 절단.</summary>
    public static string? NormalizeEditedPrompt(string? edited)
    {
        if (string.IsNullOrWhiteSpace(edited)) return null;
        var t = edited.Trim();
        return t.Length <= MaxEditedPromptLength ? t : t[..MaxEditedPromptLength].TrimEnd();
    }

    /// <summary>작업 메타에 컷 원문 · 앵커 조각 기록(기존 키 보존).</summary>
    public static Dictionary<string, string> WithCutPrompt(IReadOnlyDictionary<string, string>? meta, string? rawPrompt, string? encodedAnchors)
    {
        var d = meta is null ? new Dictionary<string, string>(StringComparer.Ordinal) : new Dictionary<string, string>(meta, StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(rawPrompt)) d[MetaRawPrompt] = rawPrompt.Trim().TrimEnd(',', ' ');
        if (!string.IsNullOrEmpty(encodedAnchors)) d[MetaAnchors] = encodedAnchors;
        return d;
    }

    /// <summary>인라인 수정 초깃값 — 컷 원문 메타 → QC 안정화 이전 원문 → 현재 프롬프트.</summary>
    public static string EditablePromptOf(BatchRenderJob job)
    {
        ArgumentNullException.ThrowIfNull(job);
        return MultiDurationPlanner.MetaOf(job, MetaRawPrompt) is { Length: > 0 } raw ? raw
             : MultiDurationPlanner.MetaOf(job, RenderQueueService.MetaQcRawPrompt) is { Length: > 0 } qc ? qc
             : job.Prompt ?? "";
    }

    // 조각 종류: C 샷 스케일 · L 학습 앵커 · W 의상 · S 장소 · U 피사체(항상 마지막).
    private static List<(char Kind, string Text)> Pieces(MultiCutAnchor anchor, int cutIndex, PlutoLearnedGuidance? guidance, int totalCuts)
    {
        var list = new List<(char Kind, string Text)>(6);
        if (ShotScaleFor(cutIndex, totalCuts) is { } shot) list.Add(('C', shot));
        if (guidance is { PromptAnchors.Count: > 0 } g)
        {
            // 👍/👎 학습 앵커 우선 → 범용 seed 앵커 보충(PlutoStudioGuidance 와 동일 규칙) — seed 가 상한을 선점해 학습 레시피가 잘리던 문제 방지.
            var picked = PlutoStudioGuidance.PickAnchors(g, MaxLearnedAnchors);
            for (var i = 0; i < picked.Count; i++) list.Add(('L', picked[i]));
        }
        if (cutIndex <= 1) return list;
        if (anchor.Wardrobe is { } w && !ContainsIc(anchor.Subject, w)) list.Add(('W', w));
        if (anchor.Setting is { } s && !ContainsIc(anchor.Subject, s)) list.Add(('S', s));
        if (anchor.Subject is { } subj) list.Add(('U', subj));
        return list;
    }

    private static string Compose(string? prompt, List<(char Kind, string Text)> pieces)
    {
        var p = (prompt ?? "").Trim().TrimEnd(',', ' ');
        var userShot = HasShotScale(p);   // 사용자 지정 카메라 거리 우선
        for (var i = 0; i < pieces.Count; i++)
        {
            var (kind, text) = pieces[i];
            if (kind == 'C' && userShot) continue;
            p = AppendOnce(p, text, kind switch { 'W' => WardrobePrefix, 'S' => SettingPrefix, 'U' => SubjectPrefix, _ => null });
        }
        return p;
    }

    private static bool IsPieceKind(char kind) => kind is 'C' or 'L' or 'W' or 'S' or 'U';

    private static string StripShotClauses(string subject)
    {
        if (!HasShotScale(subject)) return subject;
        var clauses = MultiDurationPlanner.SplitClauses(subject, true, out _, alwaysComma: true);
        var sb = new System.Text.StringBuilder(subject.Length);
        for (var i = 0; i < clauses.Count; i++)
        {
            if (HasShotScale(clauses[i])) continue;
            if (sb.Length > 0) sb.Append(", ");
            sb.Append(clauses[i]);
        }
        return sb.Length > 0 ? sb.ToString() : subject;   // 전부 카메라 절이면 원문 유지(앵커 소실 방지)
    }

    /// <summary>작업 메타에 하드 컷 전환을 명시(기존 키 보존).</summary>
    public static Dictionary<string, string> WithHardCut(IReadOnlyDictionary<string, string>? meta)
        => MultiDurationPlanner.WithTransition(meta, CutTransitionMode.IndependentHardCut);

    /// <summary>작업 1건 → 컷 QC 상태.</summary>
    public static CutQcState StateOf(BatchRenderJob job)
    {
        ArgumentNullException.ThrowIfNull(job);
        var healed = MultiDurationPlanner.MetaOf(job, RenderQueueService.MetaQcSelfHealed) == "true";
        return job.Status switch
        {
            BatchJobStatus.Processing => CutQcState.Rendering,
            BatchJobStatus.Queued or BatchJobStatus.Pending => healed ? CutQcState.Healing : CutQcState.Waiting,
            BatchJobStatus.Completed => MultiDurationPlanner.MetaOf(job, RenderQueueService.MetaQcDegraded) is { Length: > 0 } ? CutQcState.Degraded
                                      : healed ? CutQcState.SelfHealed : CutQcState.Passed,
            _ => CutQcState.Failed,
        };
    }

    /// <summary>합본 그룹의 컷별 상태(CutIndex 오름차순). 그룹 없음 → 빈 목록.</summary>
    public static List<CutStatus> GroupStatuses(IReadOnlyList<BatchRenderJob>? jobs, string? groupId)
    {
        var list = new List<CutStatus>(4);
        if (jobs is null || string.IsNullOrEmpty(groupId)) return list;
        for (var i = 0; i < jobs.Count; i++)
        {
            var j = jobs[i];
            if (!InGroup(j, groupId)) continue;
            var regen = int.TryParse(MultiDurationPlanner.MetaOf(j, MetaRegenCount), NumberStyles.None, CultureInfo.InvariantCulture, out var r) ? r : 0;
            var state = StateOf(j);
            var diag = state is CutQcState.Failed ? j.ErrorMessage : MultiDurationPlanner.MetaOf(j, RenderQueueService.MetaQcDiagnosis);
            list.Add(new CutStatus(j.CutIndex ?? list.Count + 1, j.JobId, state, diag, regen, EditablePromptOf(j)));
        }
        list.Sort(static (a, b) => a.CutIndex.CompareTo(b.CutIndex));
        return list;
    }

    /// <summary>
    /// 🔗 스토리보드 체인 대상 판정 — 합본 그룹 메타(<see cref="FFmpegVideoStitchService.MetaGroup"/>)가 있고 듀레이션 그룹(StitchGroupId) 이 아니며
    /// 전환이 <see cref="CutTransitionMode.LastFrameChain"/> 인 컷. 듀레이션 그룹은 기존 <c>ChainDurationCutAsync</c> 경로가 담당(중복 주입 방지).
    /// </summary>
    public static bool ShouldChainStoryboardCut(BatchRenderJob? job)
        => job is { CutIndex: not null } && job.StitchGroupId is not { Length: > 0 }
           && MultiDurationPlanner.MetaOf(job, FFmpegVideoStitchService.MetaGroup) is { Length: > 0 }
           && MultiDurationPlanner.TransitionOf(job) == CutTransitionMode.LastFrameChain;

    /// <summary>같은 합본 그룹에서 CutIndex 가 바로 다음인 작업(없으면 null).</summary>
    public static BatchRenderJob? FindNextGroupCut(IReadOnlyList<BatchRenderJob>? jobs, BatchRenderJob? done)
    {
        if (jobs is null || done?.CutIndex is not int c || MultiDurationPlanner.MetaOf(done, FFmpegVideoStitchService.MetaGroup) is not { Length: > 0 } g) return null;
        for (var i = 0; i < jobs.Count; i++)
        {
            var j = jobs[i];
            if (j.CutIndex == c + 1 && !ReferenceEquals(j, done) && InGroup(j, g)) return j;
        }
        return null;
    }

    /// <summary>
    /// 그룹 컷 상태 지문(무할당) — 컷 상태/재생성 횟수가 바뀔 때만 값이 바뀜. 진행률 틱에는 불변 → UI 렌더 폭주 방지.
    /// </summary>
    public static int StatusSignature(IReadOnlyList<BatchRenderJob>? jobs, string? groupId)
    {
        if (jobs is null || string.IsNullOrEmpty(groupId)) return 0;
        var h = 17;
        for (var i = 0; i < jobs.Count; i++)
        {
            var j = jobs[i];
            if (!InGroup(j, groupId)) continue;
            h = unchecked(h * 31 + (j.CutIndex ?? 0));
            h = unchecked(h * 31 + (int)StateOf(j));
            h = unchecked(h * 31 + (int)(j.Seed & 0x7FFFFFFF));
        }
        return h;
    }

    /// <summary>그룹에 대기/진행 중 컷이 있는지 — 중복 전송 · 합본 차단용.</summary>
    public static bool IsGroupInFlight(IReadOnlyList<BatchRenderJob>? jobs, string? groupId)
    {
        if (jobs is null || string.IsNullOrEmpty(groupId)) return false;
        for (var i = 0; i < jobs.Count; i++)
        {
            var j = jobs[i];
            if (InGroup(j, groupId) && j.Status is BatchJobStatus.Queued or BatchJobStatus.Pending or BatchJobStatus.Processing) return true;
        }
        return false;
    }

    /// <summary>재생성 가능 — 끝난 컷(통과·복구·경고·실패)만. 대기/진행 중은 불가.</summary>
    public static bool CanRegenerate(CutQcState s) => s is CutQcState.Passed or CutQcState.SelfHealed or CutQcState.Degraded or CutQcState.Failed;

    /// <summary>재생성 시드 — 원 시드에서 결정적으로 이동(시도마다 다름 · 양수 유지).</summary>
    public static long RegenSeed(long seed, int attempt)
    {
        var v = unchecked(seed + RegenSeedStride * Math.Max(1, attempt)) & int.MaxValue;
        return v == 0 ? 1 : v;
    }

    /// <summary>
    /// 결함 컷 1건만 재렌더 — 그룹/CutIndex 로 작업을 찾아 새 시드로 큐에 재적재(같은 작업 · 같은 그룹 → 합본 순서 유지).
    /// 대상 없음/진행 중/큐 미지원이면 false. <paramref name="editedPrompt"/> 지정 시 ✏️ 인라인 수정 원문으로 교체(공유 앵커 재부착) —
    /// 공백뿐인 수정문은 거부(빈 프롬프트 렌더 차단), 현재 원문과 같으면 수정 없음(시드만 교체)으로 취급.
    /// </summary>
    public static bool RegenerateCut(IRenderQueueService? queue, string? groupId, int cutIndex, string? editedPrompt = null)
    {
        if (queue is null || string.IsNullOrEmpty(groupId)) return false;
        string? edit = null;
        if (editedPrompt is not null && (edit = NormalizeEditedPrompt(editedPrompt)) is null) return false;
        var snap = queue.Snapshot();
        for (var i = 0; i < snap.Length; i++)
        {
            var j = snap[i];
            if (!InGroup(j, groupId) || j.CutIndex != cutIndex) continue;
            if (!CanRegenerate(StateOf(j))) return false;
            var attempt = (int.TryParse(MultiDurationPlanner.MetaOf(j, MetaRegenCount), NumberStyles.None, CultureInfo.InvariantCulture, out var r) ? r : 0) + 1;
            if (edit is not null && string.Equals(edit, EditablePromptOf(j), StringComparison.Ordinal)) edit = null;   // 변경 없음 → 시드만 교체
            var seed = RegenSeed(j.Seed, attempt);
            return edit is null ? queue.RegenerateJob(j.JobId, seed) : queue.RegenerateJob(j.JobId, seed, edit);
        }
        return false;
    }

    /// <summary>배지 문구.</summary>
    public static string Label(CutQcState s) => s switch
    {
        CutQcState.Waiting => "⏳ 대기",
        CutQcState.Rendering => "🎬 렌더 중",
        CutQcState.Healing => "🩺 자가 복구 중",
        CutQcState.Passed => "✅ QC 통과",
        CutQcState.SelfHealed => "🩺 복구 완료",
        CutQcState.Degraded => "⚠ QC 경고",
        _ => "⛔ 실패",
    };

    /// <summary>배지 CSS 클래스(ok · warn · bad · run).</summary>
    public static string Css(CutQcState s) => s switch
    {
        CutQcState.Passed or CutQcState.SelfHealed => "ok",
        CutQcState.Degraded => "warn",
        CutQcState.Failed => "bad",
        _ => "run",
    };

    private static bool InGroup(BatchRenderJob j, string groupId)
        => string.Equals(MultiDurationPlanner.MetaOf(j, FFmpegVideoStitchService.MetaGroup), groupId, StringComparison.Ordinal);   // GroupProgress 와 동일 판정

    private static string AppendOnce(string p, string text, string? prefix)
    {
        if (p.Contains(text, StringComparison.OrdinalIgnoreCase)) return p;
        var piece = prefix is null ? text : prefix + text;
        return p.Length == 0 ? piece : p + ", " + piece;
    }

    private static bool ContainsIc(string? hay, string needle) => hay is not null && hay.Contains(needle, StringComparison.OrdinalIgnoreCase);

    private static bool ContainsAny(string text, string[] keys)
    {
        for (var i = 0; i < keys.Length; i++) if (text.Contains(keys[i], StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private static string Clip(string s) => s.Length <= MaxClauseLength ? s : s[..MaxClauseLength].TrimEnd();
}

/// <summary>
/// 📝 멀티 컷 자동 자막 — 컷별 캡션 해석(사용자 캡션 → 대본 → 프롬프트 요약) · 기술 태그 제거 · 한글/라틴 줄바꿈.
///   ▸ 프롬프트 요약은 <c>4k · cinematic · establishing wide shot · same subject as cut 1:</c> 같은 렌더 지시어를 걷어내 화면에 새지 않게 함.
///   ▸ 줄 폭: 한글/CJK ~24자 · 라틴 ~42자(가중치 7:4, 한도 168) — 공백 경계 우선, 공백 없는 긴 어절은 글자 단위 분할.
/// </summary>
public static class MultiCutSubtitles
{
    /// <summary>한 줄 폭 한도(라틴 4 · 한글/CJK 7 단위 → 라틴 42자 / 한글 24자).</summary>
    public const int LineUnits = 168, LatinUnits = 4, WideUnits = 7;
    /// <summary>프롬프트 요약 최대 줄 수(초과 시 말줄임).</summary>
    public const int SummaryMaxLines = 2;
    /// <summary>사용자 캡션 최대 길이.</summary>
    public const int MaxCaptionLength = 200;

    // 렌더 지시어(긴 구 먼저 — "slow dolly in" 이 "dolly" 보다 먼저 제거되도록 길이 내림차순 정렬).
    private static readonly string[] Jargon = BuildJargon();
    // 지시어 제거 후 이것만 남으면 절 전체 폐기.
    private static readonly HashSet<string> Filler = new(StringComparer.OrdinalIgnoreCase)
    {
        "a", "an", "the", "of", "with", "and", "in", "on", "at", "to", "by", "from", "slow", "fast", "soft", "hard", "shot", "view",
        "style", "angle", "light", "lights", "camera", "very", "ultra", "super", "highly", "quality", "focus", "motion", "movement", "&", "+", "-",
    };
    private static readonly string[] LeadingConnectors = { "of ", "with ", "and ", "in ", "at ", "on ", "featuring " };

    private static string[] BuildJargon()
    {
        var arr = new[]
        {
            "4k", "8k", "16k", "uhd", "fhd", "hdr", "1080p", "720p", "2160p", "cinematic", "cinematography", "photorealistic", "hyperrealistic", "hyper-realistic",
            "ultra realistic", "ultra-realistic", "realistic", "high quality", "best quality", "masterpiece", "highly detailed", "ultra detailed", "detailed",
            "sharp focus", "depth of field", "shallow depth of field", "bokeh", "film grain", "lighting", "volumetric", "rim light",
            "soft light", "studio light", "backlit", "dolly", "dolly in", "dolly out", "slow dolly in", "pan", "panning", "tilt", "tracking", "tracking shot",
            "orbit", "orbit around subject", "push in", "slow push in", "pull back", "slow pull back", "wide reveal", "zoom", "zoom in", "zoom out",
            "slow motion", "slow-motion", "handheld", "gimbal", "steadicam", "35mm", "50mm", "85mm", "24mm", "lens", "anamorphic", "aspect ratio",
            "unreal engine", "octane render", "render", "trending on artstation", "artstation", "dslr", "raw photo", "color graded", "color grading",
            "establishing wide shot", "medium close-up shot", "medium-wide resolution shot", "wide establishing shot", "medium tracking shot",
            "close-up", "closeup", "close up", "wide shot", "wide-shot", "wide angle", "wide-angle", "medium shot", "medium-wide", "medium wide",
            "long shot", "full shot", "full body", "full-body", "establishing", "extreme close-up", "extreme close", "extreme wide", "aerial", "bird's-eye",
            "birds-eye", "overhead shot", "macro", "cowboy shot", "two-shot", "two shot", "over-the-shoulder", "point of view", "pov shot", "pov",
            "headshot", "bust shot",
            "시네마틱", "고화질", "초고화질", "고해상도", "조명", "카메라", "렌즈", "슬로우모션", "슬로모션", "줌인", "줌아웃", "패닝", "트래킹", "실사", "극사실",
            "클로즈업", "클로즈 업", "와이드샷", "와이드 샷", "풀샷", "풀 샷", "미디엄샷", "미디엄 샷", "바스트샷", "롱샷", "항공샷",
        };
        Array.Sort(arr, static (a, b) => b.Length.CompareTo(a.Length));
        return arr;
    }

    /// <summary>캡션 해석 — 사용자 캡션(공백 아님) → 대본 → 프롬프트 요약(최대 2줄). 모두 비면 빈 문자열. 줄 구분 <c>\n</c>.</summary>
    public static string ResolveCaption(string? caption, string? script, string? prompt)
    {
        if (ClampCaption(caption) is { } c) return Wrap(c);
        if (!string.IsNullOrWhiteSpace(script)) return Wrap(script);
        var summary = CleanPromptForCaption(prompt);
        return summary.Length == 0 ? "" : Wrap(summary, SummaryMaxLines);
    }

    /// <summary>사용자 캡션 정규화 — 앞뒤 공백 제거 · 최대 길이 절단(null/공백 → null).</summary>
    public static string? ClampCaption(string? caption)
    {
        if (string.IsNullOrWhiteSpace(caption)) return null;
        var t = caption.Trim();
        return t.Length <= MaxCaptionLength ? t : t[..MaxCaptionLength].TrimEnd();
    }

    /// <summary>
    /// 프롬프트 → 시청자용 짧은 요약. 앵커 절(<c>same … as cut 1:</c>)·<c>--ar</c> 파라미터·가중치 괄호·렌더 지시어 제거,
    /// 의미 있는 절 최대 2개를 <c>", "</c> 로 연결. 지시어뿐인 프롬프트는 빈 문자열.
    /// </summary>
    public static string CleanPromptForCaption(string? prompt)
    {
        if (string.IsNullOrWhiteSpace(prompt)) return "";
        var sb = new System.Text.StringBuilder(prompt.Length);
        var kept = 0;
        foreach (var raw in prompt.Split(ClauseSeparators, StringSplitOptions.RemoveEmptyEntries))
        {
            var clause = CleanClause(raw);
            if (clause.Length == 0) continue;
            if (sb.Length > 0) sb.Append(", ");
            sb.Append(clause);
            if (++kept >= 2) break;
        }
        return sb.ToString();
    }

    private static readonly char[] ClauseSeparators = { ',', '，', ';', '|', '\n', '\r' };

    private static string CleanClause(string raw)
    {
        var c = raw.Trim();
        if (c.Length == 0) return "";
        if (c.StartsWith("same ", StringComparison.OrdinalIgnoreCase) && c.Contains(" as cut ", StringComparison.OrdinalIgnoreCase)) return "";   // 연속성 앵커
        var dd = c.IndexOf("--", StringComparison.Ordinal);
        if (dd >= 0) c = c[..dd];                                                                                                                  // --ar 9:16 등
        c = StripWeights(c);
        for (var i = 0; i < Jargon.Length; i++) c = RemoveWord(c, Jargon[i]);
        c = CollapseSpaces(c).Trim(' ', '.', '-', ':', '!', '?');
        for (var changed = true; changed;)
        {
            changed = false;
            foreach (var lc in LeadingConnectors)
                if (c.StartsWith(lc, StringComparison.OrdinalIgnoreCase)) { c = c[lc.Length..].TrimStart(); changed = true; }
        }
        if (c.Length < 2) return "";
        foreach (var tok in c.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            if (!Filler.Contains(tok) && !IsNumberLike(tok)) return c;
        return "";
    }

    // "(masterpiece:1.2)" → " masterpiece " · 괄호류 제거.
    private static string StripWeights(string s)
    {
        var sb = new System.Text.StringBuilder(s.Length);
        for (var i = 0; i < s.Length; i++)
        {
            var ch = s[i];
            if (ch is '(' or ')' or '[' or ']' or '{' or '}') { sb.Append(' '); continue; }
            if (ch == ':' && i + 1 < s.Length && (char.IsAsciiDigit(s[i + 1]) || s[i + 1] == '.'))
            {
                while (i + 1 < s.Length && (char.IsAsciiDigit(s[i + 1]) || s[i + 1] == '.')) i++;
                continue;
            }
            sb.Append(ch);
        }
        return sb.ToString();
    }

    // 단어 경계 일치만 제거 — "pan" 이 "Japan"/"panda" 를, "카메라" 가 "카메라를 든 소녀" 를 깨뜨리지 않게.
    private static string RemoveWord(string s, string word)
    {
        var from = 0;
        while (from < s.Length)
        {
            var at = s.IndexOf(word, from, StringComparison.OrdinalIgnoreCase);
            if (at < 0) break;
            var end = at + word.Length;
            var okL = at == 0 || !char.IsLetterOrDigit(s[at - 1]);
            var okR = end >= s.Length || (!char.IsLetterOrDigit(s[end]) && s[end] != '\'');
            if (okL && okR) s = string.Concat(s.AsSpan(0, at), " ", s.AsSpan(end));
            from = at + 1;
        }
        return s;
    }

    private static bool IsNumberLike(string t)
    {
        for (var i = 0; i < t.Length; i++) if (char.IsLetter(t[i])) return false;
        return true;
    }

    private static string CollapseSpaces(string s)
    {
        var sb = new System.Text.StringBuilder(s.Length);
        var sp = false;
        foreach (var ch in s)
        {
            if (char.IsWhiteSpace(ch)) { sp = true; continue; }
            if (sp && sb.Length > 0) sb.Append(' ');
            sp = false;
            sb.Append(ch);
        }
        return sb.ToString();
    }

    /// <summary>글자 폭 단위 — 한글/CJK/전각 <see cref="WideUnits"/>, 그 외 <see cref="LatinUnits"/>.</summary>
    public static int UnitsOf(char ch)
        => ch is (>= 'ᄀ' and <= 'ᅟ') or (>= '⺀' and <= '꓏') or (>= '가' and <= '힣') or (>= '豈' and <= '﫿')
                or (>= '︰' and <= '﹏') or (>= '＀' and <= '｠') or (>= '￠' and <= '￦')
            ? WideUnits : LatinUnits;

    /// <summary>
    /// 줄바꿈 — 원문 줄은 유지하고 각 줄을 <see cref="LineUnits"/> 폭으로 탐욕 분할(공백 경계 · 긴 어절은 글자 단위).
    /// <paramref name="maxLines"/> &gt; 0 이면 초과분을 잘라 마지막 줄 끝에 <c>…</c>. 줄 구분은 <c>\n</c>.
    /// </summary>
    public static string Wrap(string? text, int maxLines = 0)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var lines = new List<string>(4);
        var cur = new System.Text.StringBuilder(64);
        foreach (var para in text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n'))
        {
            var p = CollapseSpaces(para);
            if (p.Length == 0) continue;
            cur.Clear();
            var curUnits = 0;
            foreach (var word in p.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                var wu = 0;
                foreach (var ch in word) wu += UnitsOf(ch);
                var need = curUnits == 0 ? wu : curUnits + LatinUnits + wu;
                if (need <= LineUnits) { if (curUnits > 0) cur.Append(' '); cur.Append(word); curUnits = need; continue; }
                if (curUnits > 0) { lines.Add(cur.ToString()); cur.Clear(); curUnits = 0; }
                foreach (var ch in word)   // 한 줄보다 긴 어절 → 글자 단위
                {
                    var u = UnitsOf(ch);
                    if (curUnits + u > LineUnits) { lines.Add(cur.ToString()); cur.Clear(); curUnits = 0; }
                    cur.Append(ch); curUnits += u;
                }
            }
            if (curUnits > 0) lines.Add(cur.ToString());
        }
        if (maxLines > 0 && lines.Count > maxLines)
        {
            lines.RemoveRange(maxLines, lines.Count - maxLines);
            var last = lines[^1];
            var units = 0;
            foreach (var ch in last) units += UnitsOf(ch);
            while (last.Length > 0 && units + LatinUnits > LineUnits) { units -= UnitsOf(last[^1]); last = last[..^1]; }
            lines[^1] = last.TrimEnd(' ', ',', '.') + "…";
        }
        return string.Join('\n', lines);
    }
}

/// <summary>시리즈 서사 비트 — 기(Setup) → 승(Escalation) → 전(Climax) → 결(Resolution). 3컷은 승을 생략.</summary>
public enum SeriesBeat : byte { Setup, Escalation, Climax, Resolution }

/// <summary>시리즈 컷 1건 계획 — 렌더 원문(앵커 선두) · 한/영 시청자 캡션 · 합성 캡션(한 줄 KO + 한 줄 EN).</summary>
public readonly record struct SeriesCutPlan(int CutIndex, SeriesBeat Beat, string Prompt, string CaptionKo, string CaptionEn, string Caption);

/// <summary>시리즈 자동 구성 결과 — 실패 시 <see cref="Cuts"/> 는 빈 배열.</summary>
public readonly record struct SeriesPlan(bool Ok, string Message, string Anchor, string Premise, bool PremiseIsKorean, SeriesCutPlan[] Cuts);

/// <summary>
/// 🎬 시리즈 자동 구성 — 캐릭터 뱅크 슬롯(또는 직접 입력 앵커) + 한 줄 전제(한/영) + 3·4컷 → 기승전결 순차 컷.
/// 결정적(같은 입력 = 같은 출력) · 오프라인 · 순수 BCL · throw 없음. 컷 원문은 앵커를 선두에 두고 <see cref="MaxCutPromptChars"/> 이내 —
/// <see cref="MultiCutContinuity.Apply"/> 의 샷 리듬 · 의상/장소 앵커 절을 붙여도 Wan 800자 상한 안에 머문다. 샷 스케일은 넣지 않는다(리듬은 Apply 몫).
/// </summary>
public static class SeriesAutopilotPlanner
{
    public const int MinCuts = 3, MaxCuts = 4;
    /// <summary>전제 최대 길이(문자) — 초과분은 어절 경계에서 절단.</summary>
    public const int MaxPremiseLength = 160;
    /// <summary>컷 원문에 들어가는 앵커 최대 길이(문자).</summary>
    public const int MaxAnchorChars = 200;
    /// <summary>컷 원문 상한 — Wan 800자에서 연속성 앵커 절(최대 3×(접두+80)) · 샷 리듬 자리를 뺀 값.</summary>
    public const int MaxCutPromptChars = 480;
    /// <summary>Wan 프롬프트 하드 상한.</summary>
    public const int WanPromptLimit = 800;
    /// <summary>캡션 안 전제 인용 최대 길이.</summary>
    public const int MaxCaptionPremiseChars = 40;

    private static readonly SeriesBeat[] FourBeats = { SeriesBeat.Setup, SeriesBeat.Escalation, SeriesBeat.Climax, SeriesBeat.Resolution };
    private static readonly SeriesBeat[] ThreeBeats = { SeriesBeat.Setup, SeriesBeat.Climax, SeriesBeat.Resolution };

    /// <summary>컷 수에 맞는 비트 배열(3 → 기·전·결, 4 → 기·승·전·결). 범위 밖은 클램프.</summary>
    public static SeriesBeat[] BeatsFor(int cutCount) => NormalizeCutCount(cutCount) == MinCuts ? ThreeBeats : FourBeats;

    /// <summary>3 미만 → 3, 4 초과 → 4.</summary>
    public static int NormalizeCutCount(int cutCount) => cutCount <= MinCuts ? MinCuts : MaxCuts;

    /// <summary>한글 음절/자모 포함 여부.</summary>
    public static bool ContainsHangul(string? s)
    {
        if (string.IsNullOrEmpty(s)) return false;
        foreach (var ch in s)
            if (ch is >= '가' and <= '힣' or >= 'ㄱ' and <= 'ㆎ') return true;
        return false;
    }

    /// <summary>
    /// 계획 생성. 앵커 또는 전제가 비면 실패(Ok=false · 상태 불변용 메시지). 컷 수는 3/4 로 클램프.
    /// </summary>
    public static SeriesPlan Plan(string? anchor, string? premise, int cutCount)
    {
        var a = Clip(PromptFlowStudio.Services.Prompt.CharacterSeedVaultService.Sanitize(anchor, MaxAnchorChars * 2).Trim().TrimEnd(',', '.', ' '), MaxAnchorChars);
        var p = Clip(PromptFlowStudio.Services.Prompt.CharacterSeedVaultService.Sanitize(premise, MaxPremiseLength * 2).Trim().TrimEnd(',', '.', ' '), MaxPremiseLength);
        if (a.Length == 0) return new SeriesPlan(false, "캐릭터 앵커가 비어 있습니다 — 🎭 캐릭터 뱅크 슬롯을 고르거나 앵커를 입력하세요.", "", p, false, Array.Empty<SeriesCutPlan>());
        if (p.Length == 0) return new SeriesPlan(false, "시리즈 전제(한 줄 줄거리)를 입력하세요.", a, "", false, Array.Empty<SeriesCutPlan>());

        var ko = ContainsHangul(p);
        var beats = BeatsFor(cutCount);
        var cuts = new SeriesCutPlan[beats.Length];
        var quoted = Clip(p, MaxCaptionPremiseChars);
        for (var i = 0; i < beats.Length; i++)
        {
            var b = beats[i];
            var body = a + ", " + p + ", " + BeatDirection(b);
            var prompt = Clip(body, MaxCutPromptChars);
            var capKo = CaptionKo(b, quoted, ko);
            var capEn = CaptionEn(b, quoted, ko);
            var cap = MultiCutSubtitles.ClampCaption(capKo + "\n" + capEn) ?? capKo;
            cuts[i] = new SeriesCutPlan(i + 1, b, prompt, capKo, capEn, cap);
        }
        return new SeriesPlan(true, beats.Length.ToString(CultureInfo.InvariantCulture) + "컷 시리즈 구성", a, p, ko, cuts);
    }

    /// <summary>비트별 연출 지시(영문 — 렌더 엔진 친화). 샷 스케일 단어는 의도적으로 제외.</summary>
    public static string BeatDirection(SeriesBeat beat) => beat switch
    {
        SeriesBeat.Setup => "opening scene introducing the character in a calm everyday moment, curious expression, soft natural light",
        SeriesBeat.Escalation => "an unexpected challenge appears and tension rises, the character reacts with growing determination, dynamic movement",
        SeriesBeat.Climax => "the decisive peak moment of the story, emotional turning point, intense expression, dramatic lighting",
        _ => "warm resolution after the challenge, the character smiles in relief, peaceful mood, golden hour light",
    };

    private static string CaptionKo(SeriesBeat beat, string premise, bool premiseKo) => beat switch
    {
        SeriesBeat.Setup => premiseKo ? premise : "이야기가 시작된다",
        SeriesBeat.Escalation => "그런데, 예상치 못한 위기가 찾아온다",
        SeriesBeat.Climax => "모든 것을 건 결정적인 순간",
        _ => "그리고 마침내, 따뜻한 결말",
    };

    private static string CaptionEn(SeriesBeat beat, string premise, bool premiseKo) => beat switch
    {
        SeriesBeat.Setup => premiseKo ? "It all begins here" : premise,
        SeriesBeat.Escalation => "But then, trouble arrives",
        SeriesBeat.Climax => "The moment that changes everything",
        _ => "And finally, a warm ending",
    };

    /// <summary>어절 경계 절단(경계 없으면 글자 절단) — 끝 구두점 정리.</summary>
    public static string Clip(string? s, int max)
    {
        if (string.IsNullOrEmpty(s)) return "";
        if (s.Length <= max) return s;
        var cut = s.LastIndexOf(' ', max);
        var t = cut > max / 2 ? s[..cut] : s[..max];
        return t.TrimEnd(' ', ',', '.', ';');
    }
}
