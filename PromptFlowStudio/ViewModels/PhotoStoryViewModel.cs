using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using PromptFlowStudio.Services.AI;
using PromptFlowStudio.Services.Render;

namespace PromptFlowStudio.ViewModels;

/// <summary>
/// [PromptFlowStudio] 【📸 포토 스토리】 뷰모델 — 사진 카드(최대 20장) 일괄 등록 · 순서/길이/자막/모션 편집 · ✨ 스토리 리듬 자동 배치 ·
/// 💾 저장/📂 불러오기 · 초고속 FFmpeg 합성(<see cref="PhotoStoryService"/>) 실행/취소.
///   ⚠ <see cref="Changed"/> 는 호출 스레드(합성 중에는 백그라운드)에서 발생 — Blazor 구독부는 InvokeAsync(StateHasChanged)로 마샬링한다.
/// </summary>
public sealed class PhotoStoryViewModel : IDisposable
{
    private readonly PhotoStoryService _service;
    private readonly BuiltInBgmLibraryService _bgmLibrary;
    private readonly Func<CancellationToken, Task<TransitionSfxClip?>> _resolveSfx;
    private readonly object _gate = new();
    private CancellationTokenSource? _cts;
    private bool _disposed;

    /// <param name="bgmLibrary">내장 로열티 프리 BGM 라이브러리. null = 기본 캐시 폴더.</param>
    /// <param name="resolveSfx">전환 효과음 확보(테스트 주입). null = Openverse CC0/PDM 캐시 → 로컬 Sfx 폴더.</param>
    public PhotoStoryViewModel(PhotoStoryService service, BuiltInBgmLibraryService? bgmLibrary = null, Func<CancellationToken, Task<TransitionSfxClip?>>? resolveSfx = null)
    {
        _service = service ?? throw new ArgumentNullException(nameof(service));
        _bgmLibrary = bgmLibrary ?? new BuiltInBgmLibraryService();
        // 🔊 30차 — Openverse 캐시가 비어 있는 첫 렌더(검색 예산 초과 → 워밍)에도 효과음이 빠지지 않게 내장 합성 폴백까지 포함
        _resolveSfx = resolveSfx ?? (static ct => AudioSfxEngine.ResolveTransitionSfxOrBuiltInAsync(OpenverseSfxProvider.Shared, ct: ct));
    }

    /// <summary>상태 변경 알림(카드 편집 · 진행률 · 완료).</summary>
    public event Action? Changed;

    public PhotoStoryProject Project { get; private set; } = new();
    public IReadOnlyList<PhotoStoryCard> Cards => Project.Cards;
    public int Count => Project.Cards.Count;
    public bool CanAddMore => Count < PhotoStoryComposer.MaxPhotos;

    public bool IsBusy { get; private set; }
    public string Status { get; private set; } = "";
    public bool StatusIsError { get; private set; }
    public string? LastOutputPath { get; private set; }
    /// <summary>🛡 마지막 본 렌더의 납품 검수 결과(<see cref="LastOutputPath"/> 와 짝 · 없으면 null).</summary>
    public PhotoStoryDeliveryReport? LastDelivery { get; private set; }
    public int ProgressDone { get; private set; }
    public int ProgressTotal { get; private set; }
    public string ProgressStage { get; private set; } = "";

    /// <summary>예상 완성 길이(초) — 휩 팬 겹침·아웃트로 반영.</summary>
    public double EstimatedSeconds => PhotoStoryComposer.EstimateSeconds(Project.Cards, Project.BrandOutro);

    /// <summary>휩 팬 전환 포인트 수(효과음이 들어갈 자리).</summary>
    public int WhipTransitionCount => PhotoStoryComposer.WhipCutIndices(Project.Cards).Length;

    public bool IsFfmpegAvailable => _service.IsFfmpegAvailable;

    // ───────────── ↩ 실행 취소 / ↪ 다시 실행(불변 스냅샷 · 최대 30단계) ─────────────

    private readonly PhotoStoryHistory _history = new(PhotoStoryComposer.Snapshot(new PhotoStoryProject()));

    /// <summary>⚡ 초고속 프리뷰 결과 파일(본 렌더 결과 <see cref="LastOutputPath"/> 와 별도).</summary>
    public string? LastPreviewPath { get; private set; }

    public bool CanUndo => !IsBusy && _history.CanUndo;
    public bool CanRedo => !IsBusy && _history.CanRedo;
    public int UndoCount => _history.UndoCount;
    public int RedoCount => _history.RedoCount;

    /// <summary>
    /// 현재 구성을 히스토리에 확정 — 직전 확정 상태와 다를 때만 1단계가 쌓인다. 화면이 <see cref="Project"/> 옵션을 직접 바꾼 뒤
    /// <see cref="NotifyOptionsChanged"/> 로 알리는 경로도 여기서 '바뀌기 전 상태'가 보존된다(직전 확정 스냅샷이 곧 그 상태).
    /// </summary>
    private void Commit()
    {
        var snapshot = PhotoStoryComposer.Snapshot(Project);
        lock (_gate)
        {
            _history.Commit(snapshot);
            _currentSnapshot = snapshot;
        }
        _ = RenderLoadGovernor.Sample();   // 🧯 편집 시점마다 CPU 표본 구간을 갱신 — 렌더 시작 때 '직전 편집 ~ 지금' 부하를 바로 쓴다(예외 없음 · 시스템 호출 2회)
        ScheduleCachePlan(snapshot);
    }

    // ───────────── 🛡 29차 — 편집 후 검수 무효화(체크리스트 '재검수 필요') ─────────────

    private string? _currentSnapshot, _renderedSnapshot, _previewedSnapshot;

    /// <summary>
    /// 🛡 직전 본 렌더(<see cref="LastOutputPath"/> · <see cref="LastDelivery"/>) 뒤에 구성이 바뀌었는가 — 자막 · 컷 순서/길이/모션 · BGM · 아웃트로 · 옵션 어느 것이든.
    /// true 면 납품 검수 결과는 지금 구성의 것이 아니다(화면 = '재검수 필요'). 편집을 되돌려 렌더한 구성과 같아지면 다시 false.
    /// </summary>
    public bool DeliveryStale => LastOutputPath is not null && IsStale(_renderedSnapshot);

    /// <summary>🛡 직전 ⚡ 프리뷰(<see cref="LastPreviewPath"/>) 뒤에 구성이 바뀌었는가 — <see cref="DeliveryStale"/> 와 같은 기준.</summary>
    public bool PreviewStale => LastPreviewPath is not null && IsStale(_previewedSnapshot);

    private bool IsStale(string? checkedSnapshot)
    {
        lock (_gate) return checkedSnapshot is not null && !string.Equals(checkedSnapshot, _currentSnapshot, StringComparison.Ordinal);
    }

    // ───────────── ♻ 렌더 전 컷 캐시 예측(디바운스 · 단일 실행) ─────────────

    private CancellationTokenSource? _planCts;
    private int _planGeneration;
    private string? _plannedSnapshot;

    /// <summary>편집이 몰릴 때 예측을 미루는 시간 — 마지막 편집 뒤 이만큼 조용하면 1번만 계산한다.</summary>
    public static readonly TimeSpan CachePlanDebounce = TimeSpan.FromMilliseconds(250);

    /// <summary>♻ 마지막 예측(캐시 적중/재렌더 예상 컷 수) — 캐시 꺼짐 · 계산 전 = null.</summary>
    public PhotoStoryCachePlan? CachePlan { get; private set; }

    /// <summary>마지막 확정 예측 문구(없으면 빈 문자열) — 편집 직후에도 직전 값을 그대로 돌려준다. 화면은 <see cref="CachePlanDisplay"/> 를 쓴다.</summary>
    public string CachePlanSummary => CachePlan is { } p ? p.Summary : "";

    /// <summary>♻ 예측 표시 상태 — 없음 · 편집 대기(디바운스) · 계산 중 · 확정.</summary>
    public PhotoStoryCachePlanState CachePlanState { get; private set; }

    /// <summary>편집 대기 · 계산 중 표시 문구(숫자 없음 — 직전 확정 수치와 겹쳐 보이지 않게).</summary>
    public const string CachePlanPendingText = "♻ 캐시 적중 예상 계산 중…";

    /// <summary>
    /// 화면 표시 문구 — 확정 = 예측 수치 · 대기/계산 중 = <see cref="CachePlanPendingText"/>(직전 구성의 수치는 숨긴다) · 없음 = 빈 문자열.
    /// 한 시점에 둘 중 하나만 보인다.
    /// </summary>
    public string CachePlanDisplay => CachePlanState switch
    {
        PhotoStoryCachePlanState.Ready => CachePlanSummary,
        PhotoStoryCachePlanState.Pending or PhotoStoryCachePlanState.Computing => CachePlanPendingText,
        _ => "",
    };

    /// <summary>표시 상태 전환(같은 세대만) — 바뀌었으면 알림.</summary>
    private void SetPlanState(int gen, PhotoStoryCachePlanState state)
    {
        lock (_gate)
        {
            if (_disposed || gen != _planGeneration || CachePlanState == state) return;
            CachePlanState = state;
        }
        Raise();
    }

    /// <summary>구성이 바뀐 확정 시점마다 예측 예약 — 캐시가 꺼진 서비스 · 같은 구성 재확정은 건너뛴다(중복 계산 없음).</summary>
    private void ScheduleCachePlan(string snapshot)
    {
        if (_service.CutCacheDir is null) return;
        lock (_gate) if (IsBusy || string.Equals(_plannedSnapshot, snapshot, StringComparison.Ordinal)) return;   // 렌더 중 = 렌더가 끝난 뒤 다시 계산
        _ = RefreshCachePlanAsync(snapshot, CachePlanDebounce);
    }

    /// <summary>
    /// ♻ 지금 구성의 컷 캐시 예측을 다시 계산(테스트 · 화면 진입). 새 호출이 진행 중인 이전 계산을 취소하고, 늦게 끝난 이전 결과는 버린다(세대 번호).
    /// 예외를 던지지 않는다(실패 · 취소 = null · 이전 값 유지).
    /// </summary>
    public Task<PhotoStoryCachePlan?> RefreshCachePlanAsync() => RefreshCachePlanAsync(PhotoStoryComposer.Snapshot(Project), TimeSpan.Zero);

    /// <summary>
    /// ♻ 50차 — 렌더 버튼별 컷 캐시 예측: ⚡ 프리뷰 = 854x480 프리뷰 프로파일 · 🚀 본 렌더 = 고속 토글을 따르는 본 렌더 프로파일(렌더와 같은 <see cref="PhotoStoryRenderProfile.For"/>).
    /// 칩(<see cref="CachePlan"/> · <see cref="CachePlanState"/> = 본 렌더 기준)은 건드리지 않는다. 예외를 던지지 않는다(실패 · 취소 · 해제 = null).
    /// </summary>
    public async Task<PhotoStoryCachePlan?> PredictCachePlanAsync(bool preview, CancellationToken ct = default)
    {
        lock (_gate) if (_disposed) return null;
        try
        {
            if (PhotoStoryComposer.RestoreSnapshot(PhotoStoryComposer.Snapshot(Project)) is not { } project) return null;   // 확정 스냅샷 기준(칩 예측과 같은 입력)
            return await _service.PredictCutCacheAsync(project, PhotoStoryRenderProfile.For(project, preview), ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { return null; }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Program.Log("PhotoStoryViewModel.PredictCachePlan", ex);   // 예측 실패는 렌더와 무관
            return null;
        }
    }

    private async Task<PhotoStoryCachePlan?> RefreshCachePlanAsync(string snapshot, TimeSpan debounce)
    {
        CancellationTokenSource cts;
        int gen;
        lock (_gate)
        {
            if (_disposed) return null;
            try { _planCts?.Cancel(); }
            catch (ObjectDisposedException) { }
            _planCts = cts = new CancellationTokenSource();
            gen = ++_planGeneration;
            _plannedSnapshot = snapshot;
            // ⏳ 직전 확정 수치는 이 순간부터 낡은 값 — 대기(디바운스) 또는 계산 중으로 표시(알림은 편집 경로의 Raise · 계산 단계 전환에서)
            CachePlanState = debounce > TimeSpan.Zero ? PhotoStoryCachePlanState.Pending : PhotoStoryCachePlanState.Computing;
        }
        try
        {
            if (debounce > TimeSpan.Zero)
            {
                await Task.Delay(debounce, cts.Token).ConfigureAwait(false);
                SetPlanState(gen, PhotoStoryCachePlanState.Computing);
            }
            if (PhotoStoryComposer.RestoreSnapshot(snapshot) is not { } project)
            {
                SetPlanState(gen, PhotoStoryCachePlanState.None);
                return null;   // 확정 스냅샷 기준(화면 스레드가 고치는 Project 를 동시에 읽지 않는다)
            }
            var plan = await _service.PredictCutCacheAsync(project, PhotoStoryRenderProfile.For(project, preview: false), cts.Token).ConfigureAwait(false);   // 칩 = 🚀 본 렌더 기준
            lock (_gate)
            {
                if (_disposed || gen != _planGeneration) return null;
                CachePlan = plan;
                CachePlanState = PhotoStoryCachePlanState.Ready;
            }
            Raise();   // 계산 중 → 확정(수치가 같아도 표시 상태가 바뀐다)
            return plan;
        }
        catch (OperationCanceledException) { return null; }   // 새 세대가 상태를 이미 가져갔다(또는 해제)
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Program.Log("PhotoStoryViewModel.CachePlan", ex);   // 예측 실패는 렌더와 무관 — 표시만 생략
            lock (_gate) if (gen == _planGeneration) _plannedSnapshot = null;
            SetPlanState(gen, PhotoStoryCachePlanState.None);
            return null;
        }
        finally
        {
            lock (_gate) if (ReferenceEquals(_planCts, cts)) _planCts = null;
            cts.Dispose();
        }
    }

    /// <summary>↩ 실행 취소(Ctrl+Z) — 합성 중이거나 되돌릴 단계가 없으면 false.</summary>
    public bool Undo() => StepHistory(undo: true);

    /// <summary>↪ 다시 실행(Ctrl+Y) — 합성 중이거나 다시 실행할 단계가 없으면 false.</summary>
    public bool Redo() => StepHistory(undo: false);

    private bool StepHistory(bool undo)
    {
        PhotoStoryProject? restored;
        int left;
        lock (_gate)
        {
            if (IsBusy || _disposed) return false;
            _history.Commit(PhotoStoryComposer.Snapshot(Project));   // 알림 없이 남은 직접 편집도 먼저 확정(그 편집이 되돌릴 대상이 된다)
            restored = PhotoStoryComposer.RestoreSnapshot(undo ? _history.Undo() : _history.Redo());
            if (restored is null) return false;
            Project = restored;
            _currentSnapshot = PhotoStoryComposer.Snapshot(restored);   // 🛡 되돌린 구성 기준으로 검수 무효화 재판정
            left = undo ? _history.UndoCount : _history.RedoCount;
        }
        var inv = CultureInfo.InvariantCulture;
        SetStatus(undo ? "↩ 실행 취소 — 남은 단계 " + left.ToString(inv) + "/" + PhotoStoryHistory.MaxSteps.ToString(inv)
                       : "↪ 다시 실행 — 남은 단계 " + left.ToString(inv));
        Raise();
        ScheduleCachePlan(PhotoStoryComposer.Snapshot(Project));   // ♻ 되돌린 구성 기준으로 예측 갱신(직전 수치가 남지 않게)
        return true;
    }

    private void Raise()
    {
        try { Changed?.Invoke(); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { Program.Log("PhotoStoryViewModel.Changed", ex); }   // 구독자 예외 격리
    }

    private void SetStatus(string text, bool error = false)
    {
        Status = text;
        StatusIsError = error;
    }

    /// <summary>사진 일괄 등록 — 상한(20장)·형식·중복 검증 결과를 상태 문구로 알린다. 반환 = 추가된 수.</summary>
    public int AddPhotos(IReadOnlyList<string>? paths)
    {
        if (IsBusy) return 0;
        var (added, over, rejected) = PhotoStoryComposer.AddPhotos(Project.Cards, paths);
        Commit();
        var inv = CultureInfo.InvariantCulture;
        var msg = added > 0 ? "📸 사진 " + added.ToString(inv) + "장 추가(총 " + Count.ToString(inv) + "/" + PhotoStoryComposer.MaxPhotos.ToString(inv) + "장)" : "추가된 사진이 없습니다";
        if (over > 0) msg += " · 최대 " + PhotoStoryComposer.MaxPhotos.ToString(inv) + "장 상한으로 " + over.ToString(inv) + "장 제외";
        if (rejected > 0) msg += " · 형식 불가/중복 " + rejected.ToString(inv) + "장 제외";
        SetStatus(msg, error: added == 0 && (over > 0 || rejected > 0));
        Raise();
        return added;
    }

    private bool InRange(int index) => index >= 0 && index < Project.Cards.Count;

    /// <summary>카드 순서 변경 — <paramref name="delta"/> −1 = 앞으로 · +1 = 뒤로.</summary>
    public bool Move(int index, int delta)
    {
        var to = index + delta;
        if (IsBusy || !InRange(index) || !InRange(to) || delta == 0) return false;
        (Project.Cards[index], Project.Cards[to]) = (Project.Cards[to], Project.Cards[index]);
        Commit();
        Raise();
        return true;
    }

    public bool Remove(int index)
    {
        if (IsBusy || !InRange(index)) return false;
        Project.Cards.RemoveAt(index);
        Commit();
        Raise();
        return true;
    }

    public void Clear()
    {
        if (IsBusy) return;
        Project.Cards.Clear();
        Commit();
        LastOutputPath = null;
        LastDelivery = null;
        SetStatus("");
        Raise();
    }

    public void SetDuration(int index, double sec)
    {
        if (IsBusy || !InRange(index)) return;
        Project.Cards[index].DurationSec = PhotoStoryComposer.ClampDuration(sec);
        Commit();
        Raise();
    }

    public void SetCaption(int index, string? caption)
    {
        if (IsBusy || !InRange(index)) return;
        Project.Cards[index].Caption = PhotoStoryComposer.CleanCaption(caption);
        Commit();
        Raise();
    }

    public void SetMotion(int index, string? key)
    {
        if (IsBusy || !InRange(index)) return;
        Project.Cards[index].MotionKey = PhotoStoryComposer.NormalizeMotionKey(key);
        Commit();
        Raise();
    }

    /// <summary>✨ 스토리 리듬 자동 배치 — 모션·길이·전환 포인트를 한 번에 배분하고 효과음·아웃트로를 켠다.</summary>
    public bool AutoArrangeRhythm()
    {
        if (IsBusy || Count == 0) return false;
        var plan = ApplyFixedRhythm();
        Commit();
        SetStatus(RhythmStatus(plan, null));
        Raise();
        return true;
    }

    private PhotoStoryRhythmPlan ApplyFixedRhythm()
    {
        // ✨ 46차 — 지금 스타일(🏢 기업 신뢰형 · 🖼 미니멀 = 오버슈트 · 휩 팬 없음)과 🎯 목표 길이를 리듬 배치에 넘긴다(그 외 · 목표 0 = 종전 배치)
        Project.TargetSeconds = PhotoStoryComposer.ClampTargetSeconds(Project.TargetSeconds);
        // 🏢 64차 — 영상 카드 표지도 넘겨 🏢 오빗 · 패럴랙스 교차를 프리셋처럼 사진 컷끼리만 센다(영상 카드 없음 = 종전)
        var plan = PhotoStoryComposer.ArrangeRhythm(Count, ActiveStylePreset, Project.TargetSeconds, PhotoStoryComposer.VideoCardMask(Project.Cards));
        PhotoStoryComposer.ApplyRhythm(Project.Cards, plan);
        Project.TransitionSfx = plan.TransitionSfx;
        Project.BrandOutro = plan.BrandOutro;
        return plan;
    }

    private string RhythmStatus(PhotoStoryRhythmPlan plan, string? beatNote)
    {
        var inv = CultureInfo.InvariantCulture;
        return "✨ 스토리 리듬 배치 완료 — 오프닝 → 전개(오빗·패럴랙스) → 휩 팬 전환 " + plan.WhipCutIndices.Length.ToString(inv) + "곳 → 엔딩 아웃트로 · 예상 "
             + EstimatedSeconds.ToString("0.0", inv) + "초"
             + (Project.TargetSeconds > 0 ? "(🎯 목표 " + Project.TargetSeconds.ToString("0.0", inv) + "초)" : "") + (beatNote ?? "");
    }

    private bool HasBgmSelected
        => !string.IsNullOrWhiteSpace(Project.BgmId) && !string.Equals(Project.BgmId, BuiltInBgmLibraryService.NoneId, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// ✨🥁 스토리 리듬 자동 배치 + 음악 박자 스냅 — 고정 리듬을 먼저 깔고, BGM 이 선택돼 있으면 실제 비트를 분석해
    /// 각 카드 길이(1.5~4.5초)를 가장 가까운 비트 경계로 맞춘다. BGM 미선택 · 무음 · 비트 미검출 · FFmpeg 부재는 고정 리듬 그대로(폴백).
    /// 전체가 실행 취소 1단계. 예외를 던지지 않는다.
    /// </summary>
    public async Task<bool> AutoArrangeRhythmAsync()
    {
        if (!HasBgmSelected) return AutoArrangeRhythm();
        CancellationTokenSource cts;
        lock (_gate)
        {
            if (IsBusy || _disposed || Count == 0) return false;
            IsBusy = true;
            _cts = cts = new CancellationTokenSource();
        }
        var plan = ApplyFixedRhythm();
        ProgressDone = 0;
        ProgressTotal = 0;
        ProgressStage = "🥁 BGM 비트 분석";
        SetStatus("🥁 BGM 비트 분석 중…");
        Raise();
        string note;
        try
        {
            var ct = cts.Token;
            var (bgm, skip) = await ResolveBgmAsync(ct).ConfigureAwait(false);
            var analysis = bgm is null ? null : await _service.AnalyzeBeatsAsync(bgm.Path, ct).ConfigureAwait(false);
            var inv = CultureInfo.InvariantCulture;
            if (PhotoStoryComposer.SnapRhythmToBeats(plan, analysis) is { } snapped)
            {
                PhotoStoryComposer.ApplyRhythm(Project.Cards, snapped.Plan);
                PhotoStoryComposer.ApplyBeatSnapFlags(Project.Cards, snapped.Snap);   // 🥁 31차 — 비트 경계 뒤 컷 머리 가감속 = 박자 임팩트
                note = " · 🥁 비트 스냅 " + snapped.Snap.Snapped.ToString(inv) + "/" + plan.DurationsSec.Length.ToString(inv) + "컷"
                     + (analysis!.Bpm > 0 ? "(" + analysis.Bpm.ToString("0", inv) + " BPM)" : "")
                     + (Math.Abs(snapped.Snap.TotalDriftSec) >= 0.05 ? " · 길이 편차 " + snapped.Snap.TotalDriftSec.ToString("+0.0#;-0.0#", inv) + "초" : "");
            }
            else note = " · 🥁 " + (skip ?? (analysis is null ? "비트 분석 불가" : "비트 미검출")) + " — 고정 리듬 유지";
        }
        catch (OperationCanceledException) { note = " · 🥁 비트 분석 취소 — 고정 리듬 유지"; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Program.Log("PhotoStoryViewModel.BeatSnap", ex);
            note = " · 🥁 비트 분석 실패 — 고정 리듬 유지";
        }
        finally
        {
            lock (_gate)
            {
                _history.Commit(_currentSnapshot = PhotoStoryComposer.Snapshot(Project));   // 고정 리듬 + 비트 스냅 = 실행 취소 1단계(🛡 검수 무효화 기준도 갱신)
                IsBusy = false;
                if (ReferenceEquals(_cts, cts)) _cts = null;
            }
            cts.Dispose();
        }
        SetStatus(RhythmStatus(plan, note));
        Raise();
        return true;
    }

    /// <summary>🎛 현재 토글 조합과 일치하는 원클릭 스타일 프리셋(없으면 사용자 지정).</summary>
    public PhotoStoryStylePreset ActiveStylePreset => PhotoStoryStylePresets.Detect(Project);

    /// <summary>🎛 원클릭 시네마틱 스타일 프리셋 적용 — 룩 토글 + (프리셋별) 사진 컷 모션을 한 번에. 실행 취소 1단계.</summary>
    public bool ApplyStylePreset(PhotoStoryStylePreset preset)
    {
        if (IsBusy || preset == PhotoStoryStylePreset.Custom) return false;
        // 🎛 68차 — 영상 카드의 휩 팬 전환 추가/정리는 '사진 컷 모션' 수에서 빼고 따로 적는다(사진만 있는 세트 = 종전 문구)
        var applied = PhotoStoryStylePresets.ApplyDetailed(Project, preset);
        Commit();
        var inv = CultureInfo.InvariantCulture;
        SetStatus(PhotoStoryStylePresets.LabelOf(preset) + " 스타일 적용"
                  + (applied.PhotoMoved > 0 ? " · 사진 컷 모션 " + applied.PhotoMoved.ToString(inv) + "장 조정" : "")
                  + (applied.VideoWhipAdded > 0 ? " · 영상 컷 휩 팬 전환 추가 " + applied.VideoWhipAdded.ToString(inv) + "곳" : "")
                  + (applied.VideoWhipCleared > 0 ? " · 영상 컷 휩 팬 전환 정리 " + applied.VideoWhipCleared.ToString(inv) + "곳" : "")
                  + PhotoStoryStylePresets.KeptWhipNote(preset, Project.Cards)   // 🖼 69차 — 미니멀은 컷 모션을 안 바꾼다: 남은 휩 팬 전환 수를 적는다(없으면 빈 문자열 = 68차 문구)
                  + " · 예상 " + EstimatedSeconds.ToString("0.0", CultureInfo.InvariantCulture) + "초");
        Raise();
        return true;
    }

    /// <summary>화면에서 프로젝트 옵션(BGM·세로·아웃트로 등)을 바꾼 뒤 호출 — 값 정리 + 알림.</summary>
    public void NotifyOptionsChanged()
    {
        Project.BgmVolumePct = StitchBgm.ClampVolume(Project.BgmVolumePct);
        Commit();
        Raise();
    }

    /// <summary>💾 스토리 저장(<c>*.photostory.json</c>).</summary>
    public bool Save(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        PhotoStoryComposer.Sanitize(Project);
        Commit();
        var ok = PhotoStoryComposer.SaveProject(Project, path);
        SetStatus(ok ? "💾 스토리 저장 완료 — " + Path.GetFileName(path) : "스토리를 저장하지 못했습니다 — 폴더 쓰기 권한을 확인하세요.", error: !ok);
        Raise();
        return ok;
    }

    /// <summary>📂 스토리 불러오기 — 실패 시 현재 구성 유지.</summary>
    public bool Load(string? path)
    {
        if (IsBusy || string.IsNullOrWhiteSpace(path)) return false;
        var loaded = PhotoStoryComposer.LoadProject(path, out var error, out var dropped);
        if (loaded is null)
        {
            SetStatus("불러오기 실패 — " + (error ?? "알 수 없는 오류"), error: true);
            Raise();
            return false;
        }
        Project = loaded;
        Commit();
        LastOutputPath = null;
        LastDelivery = null;
        var inv = CultureInfo.InvariantCulture;
        var missing = 0;
        for (var i = 0; i < loaded.Cards.Count; i++) if (!File.Exists(loaded.Cards[i].ImagePath)) missing++;
        var msg = "📂 스토리 불러오기 완료 — 사진 " + loaded.Cards.Count.ToString(inv) + "장";
        if (dropped > 0) msg += " · 최대 " + PhotoStoryComposer.MaxPhotos.ToString(inv) + "장 상한으로 " + dropped.ToString(inv) + "장 제외";
        if (missing > 0) msg += " · ⚠ 원본 사진 " + missing.ToString(inv) + "장을 찾을 수 없습니다";
        SetStatus(msg, error: missing > 0);
        Raise();
        return true;
    }

    /// <summary>기본 저장 폴더(스토리 구성 · 결과 영상 공용).</summary>
    public static string DefaultFolder => PhotoStoryComposer.DefaultOutputDir();

    /// <summary>BGM 확보 — none = null · local = 사용자 파일(검증) · 그 외 = 내장 로열티 프리 프리셋(없으면 합성 생성). 실패 사유는 튜플의 Skip.</summary>
    private async Task<(StitchBgm? Bgm, string? Skip)> ResolveBgmAsync(CancellationToken ct)
    {
        var id = Project.BgmId;
        if (string.IsNullOrWhiteSpace(id) || string.Equals(id, BuiltInBgmLibraryService.NoneId, StringComparison.OrdinalIgnoreCase)) return (null, null);
        if (string.Equals(id, BuiltInBgmLibraryService.LocalFileId, StringComparison.OrdinalIgnoreCase))
        {
            if (StitchBgm.Validate(Project.BgmPath) is { } why) return (null, why);
            return (new StitchBgm(Project.BgmPath!, Project.BgmVolumePct), null);
        }
        try
        {
            var path = await _bgmLibrary.EnsurePresetAsync(id, ct).ConfigureAwait(false);
            return path is null ? (null, "내장 BGM 을 준비하지 못했습니다") : (new StitchBgm(path, Project.BgmVolumePct), null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Program.Log("PhotoStoryViewModel.Bgm", ex);
            return (null, "내장 BGM 을 준비하지 못했습니다");
        }
    }

    /// <summary>
    /// 🚀 합성 실행 — 이미 실행 중이면 무시(null). <paramref name="outputPath"/> null = 기본 폴더에 시각 기반 파일명.
    /// 예외를 던지지 않는다(취소·실패 모두 결과로 보고).
    /// </summary>
    public Task<PhotoStoryResult?> RenderAsync(string? outputPath = null) => RenderCoreAsync(outputPath, PhotoStoryRenderProfile.For(Project, preview: false));   // ⚡ 고속 렌더 토글 = 720p 컷 → 1080p 마스터

    /// <summary>
    /// ⚡ 초고속 프리뷰 — 본 렌더(1080p · 2패스 loudnorm) 전에 박자·모션·자막 흐름을 854x480 · ultrafast · 1패스 오디오로 수 초 만에 확인.
    /// 결과는 <see cref="LastPreviewPath"/>(<c>…_preview.mp4</c>). 실행 중이면 null.
    /// </summary>
    public Task<PhotoStoryResult?> RenderPreviewAsync(string? outputPath = null) => RenderCoreAsync(outputPath, PhotoStoryRenderProfile.For(Project, preview: true));

    private async Task<PhotoStoryResult?> RenderCoreAsync(string? outputPath, PhotoStoryRenderProfile profile)
    {
        var preview = profile.FastPreview;
        CancellationTokenSource cts;
        lock (_gate)
        {
            if (IsBusy || _disposed) return null;
            if (PhotoStoryComposer.Validate(Project.Cards) is { } invalid)
            {
                SetStatus(invalid, error: true);
                Raise();
                return new PhotoStoryResult(false, null, invalid, Count, 0);
            }
            IsBusy = true;
            _cts = cts = new CancellationTokenSource();
        }
        ProgressDone = 0;
        ProgressTotal = Count;
        ProgressStage = "준비";
        if (preview) LastPreviewPath = null; else { LastOutputPath = null; LastDelivery = null; }
        SetStatus(preview ? "⚡ 초고속 프리뷰 합성 시작(854x480)…" : "🚀 포토 스토리 합성 시작…");
        Raise();

        PhotoStoryResult result;
        string? renderedSnapshot = null;
        try
        {
            var ct = cts.Token;
            PhotoStoryComposer.Sanitize(Project);
            Commit();
            lock (_gate) renderedSnapshot = _currentSnapshot;   // 🛡 이 렌더가 검수하는 구성(성공하면 무효화 판정의 기준)
            var output = string.IsNullOrWhiteSpace(outputPath) ? PhotoStoryComposer.BuildOutputPath(DefaultFolder, DateTime.Now, profile) : outputPath!;
            // ⚡ 29차 — 전환 효과음 확보(Openverse 캐시 · 네트워크)와 BGM 확보(프리셋 합성 · 파일 검증)는 서로 독립 → 겹쳐 기다린다(종전 직렬)
            var sfxTask = Project.TransitionSfx && WhipTransitionCount > 0 ? _resolveSfx(ct) : null;
            StitchBgm? bgm;
            string? bgmSkip;
            try { (bgm, bgmSkip) = await ResolveBgmAsync(ct).ConfigureAwait(false); }
            catch
            {
                // BGM 쪽이 먼저 던지면 효과음 태스크의 예외를 회수해 둔다(관찰되지 않은 태스크 예외 방지) — 원래 예외는 그대로 전파
                _ = sfxTask?.ContinueWith(static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                throw;
            }
            var sfx = sfxTask is null ? null : await sfxTask.ConfigureAwait(false);
            var progress = new InlineProgress(p =>
            {
                ProgressStage = p.Stage;
                ProgressDone = p.Done;
                ProgressTotal = p.Total;
                Raise();
            });
            result = await _service.RenderWithProfileAsync(Project, output, bgm, sfx, profile, progress, ct).ConfigureAwait(false);
            if (result.Ok && bgmSkip is not null) result = result with { Message = result.Message + " · BGM 생략(" + bgmSkip + ")" };
        }
        catch (OperationCanceledException) { result = new PhotoStoryResult(false, null, "취소됨", Count, 0); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Program.Log("PhotoStoryViewModel.Render", ex);
            result = new PhotoStoryResult(false, null, "포토 스토리 합성 실패: " + ex.Message, Count, 0);
        }
        finally
        {
            lock (_gate)
            {
                IsBusy = false;
                if (ReferenceEquals(_cts, cts)) _cts = null;
            }
            cts.Dispose();
        }
        if (preview)
        {
            LastPreviewPath = result.Ok ? result.OutputPath : null;
            _previewedSnapshot = result.Ok ? renderedSnapshot : null;
        }
        else
        {
            LastOutputPath = result.Ok ? result.OutputPath : null;
            LastDelivery = result.Ok ? result.Delivery : null;
            _renderedSnapshot = result.Ok ? renderedSnapshot : null;
        }
        // 🛡 요청한 요소(BGM · 자막 · 아웃트로 · 효과음 · 원본 오디오)가 빠진 완성본은 성공이어도 경고색으로 — 납품 전에 반드시 눈에 띄게
        SetStatus(result.Message, error: !result.Ok || result.Delivery is { IsDeliverable: false });
        Raise();
        // ♻ 렌더가 캐시를 채웠다 — 같은 구성이라도 예측을 다시(다음 렌더의 적중 예상 갱신)
        lock (_gate) _plannedSnapshot = null;
        ScheduleCachePlan(PhotoStoryComposer.Snapshot(Project));
        return result;
    }

    /// <summary>합성 취소 요청(실행 중이 아니면 무동작).</summary>
    public void Cancel()
    {
        lock (_gate)
        {
            try { _cts?.Cancel(); }
            catch (ObjectDisposedException) { }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            try { _cts?.Cancel(); }
            catch (ObjectDisposedException) { }
            try { _planCts?.Cancel(); }   // ♻ 예측 계산 취소(소유 태스크가 finally 에서 Dispose)
            catch (ObjectDisposedException) { }
        }
        Changed = null;
    }

    /// <summary>호출 스레드에서 곧바로 전달하는 진행률 수신기(<see cref="Progress{T}"/> 의 동기화 컨텍스트 게시 지연 없음).</summary>
    private sealed class InlineProgress(Action<PhotoStoryProgress> onReport) : IProgress<PhotoStoryProgress>
    {
        public void Report(PhotoStoryProgress value) => onReport(value);
    }
}
