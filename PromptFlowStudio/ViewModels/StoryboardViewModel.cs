using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using PromptFlowStudio.Services.Batch;
using PromptFlowStudio.Services.Render;
using PromptFlowStudio.Services.Storyboard;

namespace PromptFlowStudio.ViewModels;

/// <summary>
/// [PromptFlowStudio] 2번 워크플로우 【스토리보드(멀티 컷)】 뷰모델 — 컷 카드 컬렉션 · 추가/삭제/순서 변경 · 대본 수신 자동 전개 · 총 재생 시간.
///   ▸ 컬렉션 변경 시 CutIndex 를 1부터 재번호, 컷 DurationSec 변경까지 구독해 <see cref="TotalDurationSec"/> 실시간 갱신.
///   ▸ MasterSeed/SubjectIdentity 지정 시 전개·재정렬 후 1번 컷 기준 일관성 재전파.
///   ▸ <see cref="AttachProject"/> 로 프로젝트 코어(Scenes)와 양방향 결선 — 덱 편집·추가/삭제/순서 즉시 반영, 로드 시 역복원.
///   ⚠ PropertyChanged 는 호출 스레드에서 발생 — Blazor 구독부는 InvokeAsync(StateHasChanged)로 마샬링한다.
/// </summary>
public sealed class StoryboardViewModel : INotifyPropertyChanged, IDisposable
{
    private readonly StoryboardSequencerService _sequencer;
    private readonly List<StoryboardCut> _tracked = new();
    private readonly Dictionary<StoryboardCut, StoryboardScene> _links = new();   // 컷 ↔ 씬(런타임 상태 보존용 동일 인스턴스 유지)
    private StoryboardProject? _project;
    private bool _suppress, _syncing, _disposed;

    private readonly PromptFlowStudio.Services.AI.PlutoVideoLearningMemoryService? _memory;

    /// <param name="memory">🧠 플루토 학습 메모리(선택) — 컷 1 기준 학습 앵커를 전 컷 공통 부착. null 이면 생략.</param>
    public StoryboardViewModel(StoryboardSequencerService sequencer, PromptFlowStudio.Services.AI.PlutoVideoLearningMemoryService? memory = null)
    {
        _sequencer = sequencer ?? throw new ArgumentNullException(nameof(sequencer));
        _memory = memory;
        Cuts.CollectionChanged += OnCutsChanged;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public ObservableCollection<StoryboardCut> Cuts { get; } = new();

    /// <summary>현재 결선된 프로젝트(미결선 null).</summary>
    public StoryboardProject? Project => _project;

    private float _totalDurationSec;
    public float TotalDurationSec => _totalDurationSec;

    private int _targetCutCount = 4;
    /// <summary>대본 자동 전개 시 목표 컷 수(1~24).</summary>
    public int TargetCutCount
    {
        get => _targetCutCount;
        set
        {
            var v = Math.Clamp(value, 1, StoryboardSequencerService.MaxCutCount);
            if (v == _targetCutCount) return;
            _targetCutCount = v;
            OnPropertyChanged(nameof(TargetCutCount));
        }
    }

    private long? _masterSeed;
    public long? MasterSeed { get => _masterSeed; set { if (_masterSeed == value) return; _masterSeed = value; OnPropertyChanged(nameof(MasterSeed)); Repropagate(); } }

    private string? _subjectIdentity;
    /// <summary>
    /// 공유 주인공·의상·장소 앵커. 변경 시 직전 공유 앵커를 그대로 들고 있던 컷도 함께 갱신(개별 수정 컷 보존) —
    /// MasterSeed 미지정 상태에서 1번 컷의 낡은 앵커가 <see cref="BuildRenderJobs"/> 렌더 앵커를 가리던 문제 방지.
    /// </summary>
    public string? SubjectIdentity
    {
        get => _subjectIdentity;
        set
        {
            if (_subjectIdentity == value) return;
            var previous = _subjectIdentity;
            if (!string.IsNullOrEmpty(previous))
            {
                _suppress = true;
                try
                {
                    for (var i = 0; i < Cuts.Count; i++)
                        if (string.Equals(Cuts[i].SubjectIdentity, previous, StringComparison.Ordinal)) Cuts[i].SubjectIdentity = value;
                }
                finally { _suppress = false; }
            }
            _subjectIdentity = value;
            OnPropertyChanged(nameof(SubjectIdentity));
            Repropagate();
        }
    }

    /// <summary>🎭 직전에 적용한 캐릭터 뱅크 슬롯 이름(UI 칩 · 없으면 null).</summary>
    public string? AppliedCharacterSlot { get; private set; }

    /// <summary>
    /// 🎭 캐릭터 뱅크 슬롯 1클릭 적용 — 공유 주인공·의상·장소 앵커(<see cref="SubjectIdentity"/>) 교체 + 고정 시드 → MasterSeed.
    /// 컷별 SubjectIdentity 가 직전 슬롯/공유 앵커와 같으면 함께 교체(사용자 개별 수정 컷은 보존) — 1번 컷 낡은 앵커가 렌더 앵커를 가리는 문제 방지.
    /// 빈 앵커면 false(상태 불변).
    /// </summary>
    public bool ApplyCharacterSlot(PromptFlowStudio.Services.Prompt.CharacterSlotApplication slot)
    {
        var anchor = (slot.Anchor ?? "").Trim();
        if (anchor.Length == 0) return false;
        var previous = _subjectIdentity;
        _suppress = true;
        try
        {
            for (var i = 0; i < Cuts.Count; i++)
            {
                var c = Cuts[i];
                if (string.IsNullOrWhiteSpace(c.SubjectIdentity) || string.Equals(c.SubjectIdentity, previous, StringComparison.Ordinal))
                    c.SubjectIdentity = anchor;
            }
        }
        finally { _suppress = false; }
        _subjectIdentity = anchor;
        OnPropertyChanged(nameof(SubjectIdentity));
        if (slot.Seed is int s && s > 0) { _masterSeed = s; OnPropertyChanged(nameof(MasterSeed)); }
        AppliedCharacterSlot = slot.Name;
        OnPropertyChanged(nameof(AppliedCharacterSlot));
        Repropagate();
        return true;
    }

    /// <summary>"대본 자동 생성" 수신 — 대본을 컷 카드로 즉시 전개(기존 컷 교체). 빈 대본이면 false(상태 불변).</summary>
    public bool ReceiveGeneratedScript(string? script)
    {
        var cuts = _sequencer.BreakdownScript(script, _targetCutCount);
        if (cuts.Count == 0) return false;
        if (_masterSeed is long seed) _sequencer.PropagateConsistency(cuts, seed, _subjectIdentity);

        _suppress = true;
        try
        {
            Cuts.Clear();
            foreach (var c in cuts) Cuts.Add(c);
        }
        finally { _suppress = false; }
        AfterStructureChanged();
        return true;
    }

    // ── 🎬 시리즈 자동 구성(캐릭터 뱅크 → 기승전결 3/4컷) · 🔗 연속 프레임 체이닝 ──

    private bool _chainLastFrame;
    /// <summary>
    /// 🔗 연속 프레임 체이닝 — ON 이면 전송 컷에 <see cref="CutTransitionMode.LastFrameChain"/> 을 기록해 렌더 큐가 완료 컷의 마지막 프레임을
    /// 다음 컷 I2V 시작 이미지로 주입한다(기본 OFF = 독립 하드 컷). 2컷 이상일 때만 적용.
    /// </summary>
    public bool ChainLastFrame { get => _chainLastFrame; set { if (_chainLastFrame == value) return; _chainLastFrame = value; OnPropertyChanged(nameof(ChainLastFrame)); } }

    /// <summary>시리즈 전제(한 줄) — UI 바인딩용 · 계획 시 정규화.</summary>
    public string SeriesPremise { get; set; } = "";

    private int _seriesCutCount = SeriesAutopilotPlanner.MaxCuts;
    /// <summary>시리즈 컷 수(3 · 4 클램프).</summary>
    public int SeriesCutCount { get => _seriesCutCount; set { var v = SeriesAutopilotPlanner.NormalizeCutCount(value); if (v == _seriesCutCount) return; _seriesCutCount = v; OnPropertyChanged(nameof(SeriesCutCount)); } }

    /// <summary>시리즈 적용이 덮어쓸 사용자 컷 수(원문 공백 아닌 컷) — 0 이면 확인 없이 적용.</summary>
    public int SeriesOverwriteCount
    {
        get
        {
            var n = 0;
            for (var i = 0; i < Cuts.Count; i++) if (!string.IsNullOrWhiteSpace(Cuts[i].RawPrompt)) n++;
            return n;
        }
    }

    private sealed record SeriesUndoState(StoryboardCut[] Cuts, long? MasterSeed, string? SubjectIdentity, string? AppliedSlot, bool Chain, Dictionary<StoryboardCut, string> Refs);
    private SeriesUndoState? _seriesUndo;

    /// <summary>직전 시리즈 자동 구성 · 🎞️ 하이라이트 리믹스로 교체된 덱을 되돌릴 수 있는지.</summary>
    public bool CanUndoSeries => _seriesUndo is not null;

    // 🎞️ 컷별 I2V 참조(하이라이트 리믹스 키프레임) — 컷 인스턴스 키 · 공유 앵커보다 우선.
    private readonly Dictionary<StoryboardCut, string> _cutRefs = new();

    /// <summary>컷 전용 참조 이미지(없으면 null).</summary>
    public string? CutReferenceImage(StoryboardCut? cut) => cut is not null && _cutRefs.TryGetValue(cut, out var p) ? p : null;

    private void SnapshotForUndo()
    {
        var undo = new StoryboardCut[Cuts.Count];
        Cuts.CopyTo(undo, 0);
        _seriesUndo = new SeriesUndoState(undo, _masterSeed, _subjectIdentity, AppliedCharacterSlot, _chainLastFrame, new Dictionary<StoryboardCut, string>(_cutRefs));
    }

    /// <summary>
    /// 🎞️ 15초 하이라이트 리믹스 적용 — 3컷 × 5초 덱 교체(원문 · 캡션 · 컷별 키프레임 I2V 참조) · 기존 덱 되돌리기 보관.
    /// 컷마다 자기 키프레임이 시작 이미지이므로 🔗 체이닝은 끔(되돌리면 복원). 시드: 기존 MasterSeed → 제목+원문 결정적 시드. 실패 계획이면 false(상태 불변).
    /// </summary>
    public bool ApplyHighlightRemix(HighlightRemixPlan? plan)
    {
        if (plan is not { Ok: true } || plan.Cuts.Length == 0) return false;
        SnapshotForUndo();
        var master = _masterSeed is > 0 ? _masterSeed.Value : StableSeed(plan.Title + "|" + plan.Cuts[0].Prompt);
        var subject = string.IsNullOrWhiteSpace(plan.Title) ? null : plan.Title.Trim();
        var list = new List<StoryboardCut>(plan.Cuts.Length);
        for (var i = 0; i < plan.Cuts.Length; i++)
        {
            var p = plan.Cuts[i];
            list.Add(new StoryboardCut
            {
                CutIndex = i + 1,
                RawPrompt = p.Prompt,
                Caption = p.Caption,
                DurationSec = VideoHighlightRemixService.CutSeconds,
                CameraMotion = StoryboardSequencerService.PickCameraMotion(i, plan.Cuts.Length),
            });
        }
        _sequencer.PropagateConsistency(list, master, subject);

        _suppress = true;
        try
        {
            Cuts.Clear();
            foreach (var c in list) Cuts.Add(c);
        }
        finally { _suppress = false; }
        _cutRefs.Clear();
        for (var i = 0; i < list.Count; i++)
            if (plan.Cuts[i].ReferenceImagePath is { Length: > 0 } r) _cutRefs[list[i]] = r;
        _masterSeed = master;
        _subjectIdentity = subject;
        AppliedCharacterSlot = null;
        _chainLastFrame = false;
        OnPropertyChanged(nameof(MasterSeed));
        OnPropertyChanged(nameof(SubjectIdentity));
        OnPropertyChanged(nameof(AppliedCharacterSlot));
        OnPropertyChanged(nameof(ChainLastFrame));
        OnPropertyChanged(nameof(CanUndoSeries));
        AfterStructureChanged();
        return true;
    }

    /// <summary>
    /// 🎬 시리즈 자동 구성 1클릭 — 앵커(슬롯 → 직접 입력 → 현재 공유 앵커 순) + 전제로 기승전결 컷 전 덱 교체:
    /// 원문 · 한/영 캡션 · 공유 앵커 · 고정 시드(슬롯 시드 → 기존 MasterSeed → 앵커+전제 결정적 시드). 기존 덱은 되돌리기용으로 보관.
    /// 계획 실패면 상태 불변 · Ok=false.
    /// </summary>
    public SeriesPlan ApplySeriesAutopilot(PromptFlowStudio.Services.Prompt.CharacterSlotApplication? slot, string? customAnchor, string? premise, int cutCount)
    {
        var anchor = slot is { } s && !string.IsNullOrWhiteSpace(s.Anchor) ? s.Anchor
                   : !string.IsNullOrWhiteSpace(customAnchor) ? customAnchor
                   : _subjectIdentity;
        var plan = SeriesAutopilotPlanner.Plan(anchor, premise, cutCount);
        if (!plan.Ok) return plan;

        SnapshotForUndo();
        _cutRefs.Clear();   // 새 시리즈 컷은 키프레임 참조 없음(공유 앵커 사용)

        var master = slot is { Seed: int ps } && ps > 0 ? ps
                   : _masterSeed is > 0 ? _masterSeed.Value
                   : StableSeed(plan.Anchor + "|" + plan.Premise);
        var list = new List<StoryboardCut>(plan.Cuts.Length);
        for (var i = 0; i < plan.Cuts.Length; i++)
        {
            var p = plan.Cuts[i];
            list.Add(new StoryboardCut
            {
                CutIndex = p.CutIndex,
                RawPrompt = p.Prompt,
                Caption = p.Caption,
                DurationSec = StoryboardCut.DefaultDurationSec,
                CameraMotion = StoryboardSequencerService.PickCameraMotion(i, plan.Cuts.Length),
            });
        }
        _sequencer.PropagateConsistency(list, master, plan.Anchor);

        _suppress = true;
        try
        {
            Cuts.Clear();
            foreach (var c in list) Cuts.Add(c);
        }
        finally { _suppress = false; }
        _masterSeed = master;
        _subjectIdentity = plan.Anchor;
        SeriesPremise = plan.Premise;
        _seriesCutCount = plan.Cuts.Length;
        if (slot is { } applied) AppliedCharacterSlot = applied.Name;
        OnPropertyChanged(nameof(MasterSeed));
        OnPropertyChanged(nameof(SubjectIdentity));
        OnPropertyChanged(nameof(SeriesCutCount));
        OnPropertyChanged(nameof(AppliedCharacterSlot));
        OnPropertyChanged(nameof(CanUndoSeries));
        AfterStructureChanged();
        return plan;
    }

    /// <summary>↩ 시리즈 자동 구성 되돌리기 — 교체 전 컷 인스턴스 · 시드 · 앵커 · 체이닝 상태 복원(1회). 이력 없으면 false.</summary>
    public bool UndoSeriesAutopilot()
    {
        if (_seriesUndo is not { } u) return false;
        _seriesUndo = null;
        _suppress = true;
        try
        {
            Cuts.Clear();
            foreach (var c in u.Cuts) Cuts.Add(c);
        }
        finally { _suppress = false; }
        _masterSeed = u.MasterSeed;
        _subjectIdentity = u.SubjectIdentity;
        AppliedCharacterSlot = u.AppliedSlot;
        _chainLastFrame = u.Chain;
        _cutRefs.Clear();
        foreach (var kv in u.Refs) _cutRefs[kv.Key] = kv.Value;
        OnPropertyChanged(nameof(MasterSeed));
        OnPropertyChanged(nameof(SubjectIdentity));
        OnPropertyChanged(nameof(AppliedCharacterSlot));
        OnPropertyChanged(nameof(ChainLastFrame));
        OnPropertyChanged(nameof(CanUndoSeries));
        AfterStructureChanged();
        return true;
    }

    /// <summary>
    /// 💰 유료 시리즈 사전 점검 — 남은 오늘 유료 호출(null = 무제한/강제 OFF/비유료)이 렌더할 컷 수보다 적으면 경고 문구, 충분하면 null.
    /// 순수 함수(테스트 고정).
    /// </summary>
    public static string? BudgetShortfallWarning(int? remainingPaidCalls, int cutCount)
    {
        if (remainingPaidCalls is not int r || cutCount <= 0 || r >= cutCount) return null;
        var left = Math.Max(0, r);
        return "💰 오늘 남은 유료 호출 " + left.ToString(System.Globalization.CultureInfo.InvariantCulture) + "회 < 컷 "
             + cutCount.ToString(System.Globalization.CultureInfo.InvariantCulture) + "개 — 일부 컷이 상한에 막혀 실패할 수 있습니다(재시도 · QC 재생성 시 추가 소모).";
    }

    /// <summary>
    /// 🎯 참조 이미지 실존 점검 — 프로젝트 앵커 이미지 경로가 지정됐지만 파일이 없으면 그 경로(전송 시 I2V 실패 방지용 경고/제거 대상), 아니면 null.
    /// </summary>
    public string? MissingAnchorImagePath()
    {
        var p = _project?.AnchorImagePath;
        return string.IsNullOrWhiteSpace(p) || SafeExists(p) ? null : p;
    }

    private static bool SafeExists(string path)
    {
        try { return System.IO.File.Exists(path); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return false; }
    }

    /// <summary>
    /// 작업실 단일 콘셉트 → 4컷(기승전결) 확장 — 1번 컷에 원문 주입, 시드는 MasterSeed 로 고정 후 컷별 +1 전개.
    /// 시드 미지정/0 은 콘셉트 기반 결정적 시드로 대체(0 으로 뭉개짐 방지). 빈 콘셉트면 false(상태 불변).
    /// </summary>
    public bool ExpandFromWorkspace(string? concept, long? seed, int cutCount = 4)
    {
        var cuts = _sequencer.ExpandConcept(concept, cutCount);
        if (cuts.Count == 0) return false;
        var master = seed is > 0 ? seed.Value : StableSeed(concept!);
        _masterSeed = master;
        OnPropertyChanged(nameof(MasterSeed));
        _sequencer.PropagateConsistency(cuts, master, _subjectIdentity);

        _suppress = true;
        try
        {
            Cuts.Clear();
            foreach (var c in cuts) Cuts.Add(c);
        }
        finally { _suppress = false; }
        AfterStructureChanged();
        return true;
    }

    // ── 🧬 스타일 가져오기(갤러리 Clone Style → 4컷 전 컷 일괄 적용) ──

    /// <summary>스타일 접미 상한 — Wan 프롬프트 800자 상한 안에서 컷 본문 · 연속성 앵커 자리를 남긴다.</summary>
    public const int MaxStyleSuffixChars = 240;

    /// <summary>현재 적용된 복제 스타일(없으면 null).</summary>
    public PromptFlowStudio.Services.Gallery.WorkspaceRehydration.StyleClonePayload? AppliedStyle { get; private set; }

    /// <summary>
    /// 🧬 복제 스타일 1클릭 적용 — 스타일 꼬리 + 학습 레시피 단서를 전 컷 원문에 멱등 부착(재적용 · 다른 스타일 교체 시 누적 없음),
    /// 시드 유지 복제면 MasterSeed 고정. 덱이 비어 있으면 원본 주제로 <paramref name="cutCount"/>컷을 먼저 전개. 적용 컷 수 반환(0 = 거부 · 상태 불변).
    /// </summary>
    public int ApplyStyleClone(PromptFlowStudio.Services.Gallery.WorkspaceRehydration.StyleClonePayload? style, int cutCount = 4)
    {
        if (style is null || string.IsNullOrWhiteSpace(style.Prompt)) return 0;
        var suffix = StyleSuffixOf(style);
        if (Cuts.Count == 0)
        {
            var concept = style.Subject.Length > 0 ? style.Subject : style.Prompt;
            if (!ExpandFromWorkspace(concept, style.Seed > 0 ? style.Seed : null, cutCount)) return 0;
        }
        else if (style.Seed > 0) MasterSeed = style.Seed;

        var previous = AppliedStyle is { } prev ? StyleSuffixOf(prev) : null;
        var n = 0;
        for (var i = 0; i < Cuts.Count; i++)
        {
            var cut = Cuts[i];
            var baseText = StripStyleSuffix(cut.RawPrompt, previous);   // 이전 스타일 제거 후 새 스타일 — 교체 시 누적 방지
            var next = ApplyStyleSuffix(baseText, suffix);
            if (!string.Equals(next, cut.RawPrompt, StringComparison.Ordinal)) cut.RawPrompt = next;   // 씬 동기화는 OnCutPropertyChanged
            n++;
        }
        AppliedStyle = style;
        OnPropertyChanged(nameof(AppliedStyle));
        return n;
    }

    /// <summary>적용 스타일 해제 — 전 컷 원문에서 스타일 접미를 걷어낸다(사용자 본문은 보존).</summary>
    public bool ClearAppliedStyle()
    {
        if (AppliedStyle is not { } style) return false;
        var suffix = StyleSuffixOf(style);
        for (var i = 0; i < Cuts.Count; i++)
        {
            var stripped = StripStyleSuffix(Cuts[i].RawPrompt, suffix);
            if (!string.Equals(stripped, Cuts[i].RawPrompt, StringComparison.Ordinal)) Cuts[i].RawPrompt = stripped;
        }
        AppliedStyle = null;
        OnPropertyChanged(nameof(AppliedStyle));
        return true;
    }

    /// <summary>스타일 접미 = 스타일 꼬리(주제 제외 절) + 학습 레시피 단서(꼬리에 이미 있으면 생략) · <see cref="MaxStyleSuffixChars"/> 절 단위 절단.</summary>
    public static string StyleSuffixOf(PromptFlowStudio.Services.Gallery.WorkspaceRehydration.StyleClonePayload style)
    {
        ArgumentNullException.ThrowIfNull(style);
        var tail = (style.StyleTail ?? "").Trim().Trim(',', ' ');
        var cue = (style.LearnedStyleCue ?? "").Trim().Trim(',', ' ');
        var s = tail;
        if (cue.Length > 0 && !tail.Contains(cue, StringComparison.OrdinalIgnoreCase)) s = s.Length == 0 ? cue : s + ", " + cue;
        if (s.Length <= MaxStyleSuffixChars) return s;
        var cut = s.LastIndexOf(", ", MaxStyleSuffixChars, StringComparison.Ordinal);
        return (cut > 0 ? s[..cut] : s[..MaxStyleSuffixChars]).TrimEnd(',', ' ');
    }

    /// <summary>멱등 부착 — 이미 포함(대소문자 무시)이면 그대로 · 빈 접미는 원문 그대로 · 빈 원문은 접미만.</summary>
    public static string ApplyStyleSuffix(string? prompt, string? suffix)
    {
        var p = (prompt ?? "").Trim();
        var s = (suffix ?? "").Trim();
        if (s.Length == 0) return p;
        if (p.Length == 0) return s;
        if (p.Contains(s, StringComparison.OrdinalIgnoreCase)) return p;
        return p.TrimEnd(',', '.', ' ') + ", " + s;
    }

    /// <summary>끝에 붙은 스타일 접미 제거(<c>", " + suffix</c> 꼬리만 · 본문 중간 일치는 건드리지 않음).</summary>
    public static string StripStyleSuffix(string? prompt, string? suffix)
    {
        var p = (prompt ?? "").Trim();
        var s = (suffix ?? "").Trim();
        if (s.Length == 0 || p.Length == 0) return p;
        if (string.Equals(p, s, StringComparison.OrdinalIgnoreCase)) return "";
        var tail = ", " + s;
        return p.EndsWith(tail, StringComparison.OrdinalIgnoreCase) ? p[..^tail.Length].TrimEnd() : p;
    }

    /// <summary>
    /// 복제 화면비 → 스토리보드 내보내기 해상도 — 방향이 같으면 현재 화질 유지, 다르면 FHD 프리셋(9:16 → 1080x1920 · 16:9 → 1920x1080).
    /// 1:1 등 프리셋 없는 비율은 현재 값 유지.
    /// </summary>
    public static string StyleResolutionFor(string? aspectRatio, string? currentResolution)
    {
        var current = string.IsNullOrWhiteSpace(currentResolution) ? RenderCostEstimatorService.DefaultResolution : currentResolution.Trim();
        var (w, h) = StoryboardProject.ParseResolution(current);
        return (aspectRatio ?? "").Trim() switch
        {
            "9:16" => h > w ? current : "1080x1920",
            "16:9" => w > h ? current : "1920x1080",
            _ => current,
        };
    }

    /// <summary>
    /// ✨ 제미나이 4컷 자동 디렉팅 적용 — 컷별 프롬프트 · 카메라 · 듀레이션 일괄 세팅(기존 컷 교체).
    /// 시드는 MasterSeed(없으면 스토리 기반 결정적 시드)로 고정 후 컷별 전파. 빈 샷 목록이면 false(상태 불변).
    /// </summary>
    public bool ApplyDirectorShots(IReadOnlyList<PromptFlowStudio.Services.AI.DirectorShot>? shots, string? story)
    {
        if (shots is null || shots.Count == 0) return false;
        var cuts = new List<StoryboardCut>(shots.Count);
        for (var i = 0; i < shots.Count; i++)
        {
            var sh = shots[i];
            cuts.Add(new StoryboardCut
            {
                CutIndex = i + 1,
                RawPrompt = sh.Prompt,
                CameraMotion = sh.Camera,
                DurationSec = sh.DurationSec > 0f ? sh.DurationSec : StoryboardCut.DefaultDurationSec,
                TransitionType = i == 0 ? TransitionType.Cut : TransitionType.Dissolve,
            });
        }
        var master = _masterSeed is > 0 ? _masterSeed.Value : StableSeed(string.IsNullOrWhiteSpace(story) ? shots[0].Prompt : story);
        _masterSeed = master;
        OnPropertyChanged(nameof(MasterSeed));
        _sequencer.PropagateConsistency(cuts, master, _subjectIdentity);

        _suppress = true;
        try
        {
            Cuts.Clear();
            foreach (var c in cuts) Cuts.Add(c);
        }
        finally { _suppress = false; }
        AfterStructureChanged();
        return true;
    }

    /// <summary>
    /// 전 컷 일괄 렌더 작업 생성 — 1번 컷 피사체 키워드(SubjectIdentity → 없으면 1번 컷 프롬프트)와 참조 이미지
    /// (프로젝트 앵커 → 없으면 1번 씬 i2v 이미지)를 전 컷 공통 앵커로 전파, 후속 컷 프롬프트에 앵커 구문 결합.
    /// 시드: MasterSeed 지정 시 <c>MasterSeed + (CutIndex - 1)</c>, 미지정이면 컷 시드(0 이면 결정적 대체 + 위치).
    /// </summary>
    public BatchRenderJob[] BuildRenderJobs(string resolution = RenderCostEstimatorService.DefaultResolution) => BuildRenderJobs(resolution, null);

    /// <param name="outputPathOf">컷 번호(1~) → 로컬 저장 경로(null = 미지정).</param>
    public BatchRenderJob[] BuildRenderJobs(string resolution, Func<int, string?>? outputPathOf)
    {
        if (Cuts.Count == 0) return Array.Empty<BatchRenderJob>();
        var first = Cuts[0];
        string? anchor = !string.IsNullOrWhiteSpace(first.SubjectIdentity) ? first.SubjectIdentity.Trim()
                   : !string.IsNullOrWhiteSpace(_subjectIdentity) ? _subjectIdentity.Trim()
                   : first.RawPrompt.Trim();
        if (anchor.Length == 0) anchor = null;
        var refImage = !string.IsNullOrWhiteSpace(_project?.AnchorImagePath) ? _project!.AnchorImagePath
                     : _links.TryGetValue(first, out var s0) && !string.IsNullOrWhiteSpace(s0.ImagePath) ? s0.ImagePath
                     : null;
        var fallbackSeed = _masterSeed ?? (first.Seed != 0 ? first.Seed : StableSeed(first.RawPrompt));
        var shared = MultiCutContinuity.Extract(first.RawPrompt, anchor);   // 컷 1 의상 · 장소 → 전 컷 공유
        PromptFlowStudio.Services.AI.PlutoLearnedGuidance? guidance = null;
        try { guidance = _memory?.GetLearnedGuidanceForPrompt(first.RawPrompt); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { Program.Log("Storyboard.LearnedAnchor", ex); }

        var chain = _chainLastFrame && Cuts.Count > 1;   // 🔗 체이닝 — 큐가 완료 컷 마지막 프레임을 다음 컷 시작 이미지로 주입
        var jobs = new BatchRenderJob[Cuts.Count];
        var start = 0f;
        for (var i = 0; i < jobs.Length; i++)
        {
            var cut = Cuts[i];
            var seed = _masterSeed is long m ? unchecked(m + i)
                     : cut.Seed != 0 ? cut.Seed
                     : unchecked(fallbackSeed + i);
            var prompt = MultiCutContinuity.Apply(cut.RawPrompt, shared, i + 1, guidance, Cuts.Count);   // 🎥 샷 리듬 + 학습 앵커(전 컷) + 의상/장소/피사체(컷 2~)
            jobs[i] = new BatchRenderJob
            {
                Prompt = prompt,
                Seed = seed,
                Resolution = resolution,
                DurationSec = cut.DurationSec > 0f ? cut.DurationSec : StoryboardCut.DefaultDurationSec,
                CutIndex = i + 1,
                OutputPath = outputPathOf?.Invoke(i + 1),
                StartSec = start,
                TransitionFx = cut.TransitionType.ToString(),
                SubjectAnchor = anchor,
                ReferenceImagePath = _cutRefs.TryGetValue(cut, out var cutRef) ? cutRef : refImage,   // 🎞️ 리믹스 키프레임 우선
                Metadata = MultiCutContinuity.WithCutPrompt(chain ? MultiDurationPlanner.WithTransition(null, CutTransitionMode.LastFrameChain) : MultiCutContinuity.WithHardCut(null), cut.RawPrompt,
                    MultiCutContinuity.EncodeAnchors(shared, i + 1, guidance, Cuts.Count)),   // 독립 T2V + 하드 컷 기본 · ✏️ 인라인 수정용 원문/앵커
            };
            start += jobs[i].DurationSec;
        }
        return jobs;
    }

    /// <summary>🔁 마지막 전송 그룹의 결함 컷 1건만 새 시드로 재렌더 — 나머지 컷은 그대로(전체 재렌더 없음).</summary>
    /// <param name="editedPrompt">✏️ 인라인 수정 컷 원문(null = 시드만 교체 · 공백 = 거부) — 공유 앵커는 재부착.</param>
    public bool RegenerateCut(IRenderQueueService queue, int cutIndex, string? editedPrompt = null)
        => MultiCutContinuity.RegenerateCut(queue, LastDispatchGroupId, cutIndex, editedPrompt);

    /// <summary>마지막 일괄 전송 합본 그룹(<see cref="FFmpegVideoStitchService.MetaGroup"/>) — 전 컷 Completed 시 최종 합본 대상.</summary>
    public string? LastDispatchGroupId { get; private set; }

    /// <summary>
    /// 스토리보드 씬 생성 단일 경로 — 전 컷을 렌더 큐에 일괄 적재(피사체 앵커 · MasterSeed+Index · 큐 VRAM 가드).
    /// 전송마다 새 합본 그룹 키를 부여 · 컷 대본은 메타(<see cref="FFmpegVideoStitchService.MetaScript"/>)로 동봉. 실제 적재 건수 반환.
    /// </summary>
    /// <param name="dropMissingReference">true 면 실존하지 않는 참조 이미지 경로를 제거(T2V 로 전송) — I2V 업로드 실패로 전 컷이 막히는 것 방지.</param>
    /// <param name="outputDirectory">컷 클립 로컬 저장 폴더(미디어 갤러리 루트 하위 권장). 지정 시 각 컷 <see cref="BatchRenderJob.OutputPath"/> 를
    /// <see cref="CutOutputPath"/> 로 부여 — 클라우드(Wan) 결과 URL 이 이 경로로 실물 다운로드된다(미지정이면 URL 만 남아 합본·갤러리 불가).</param>
    public int DispatchToRenderQueue(IRenderQueueService queue, string resolution = RenderCostEstimatorService.DefaultResolution, bool dropMissingReference = false, string? outputDirectory = null)
    {
        ArgumentNullException.ThrowIfNull(queue);
        var group = FFmpegVideoStitchService.NewGroupId();
        var jobs = BuildRenderJobs(resolution, string.IsNullOrWhiteSpace(outputDirectory) ? null : cutIndex => CutOutputPath(outputDirectory, group, cutIndex));
        if (jobs.Length == 0) return 0;
        if (dropMissingReference)
            for (var i = 0; i < jobs.Length; i++)
                if (jobs[i].ReferenceImagePath is { Length: > 0 } rp && !SafeExists(rp)) jobs[i].ReferenceImagePath = null;
        for (var i = 0; i < jobs.Length; i++) jobs[i].Metadata = FFmpegVideoStitchService.WithGroup(jobs[i].Metadata, group, Cuts[i].Script);   // 대본 → 합본 TTS·SRT
        var added = queue.Enqueue(jobs);
        if (added > 0)
        {
            LastDispatchGroupId = group;
            var snap = new StoryboardCut[Cuts.Count];   // 전송 시점 컷 순서 — 이후 ◀/▶ 재배치를 합본 순서에 반영
            Cuts.CopyTo(snap, 0);
            _dispatchedOrder = snap;
        }
        return added;
    }

    private StoryboardCut[]? _dispatchedOrder;

    /// <summary>스토리보드 컷 클립 저장 하위 폴더(미디어 갤러리 재귀 스캔 대상).</summary>
    public const string CutOutputFolder = "storyboard_cuts";

    /// <summary><c>{dir}\storyboard_cuts\sb_{group}_cut{NN}.mp4</c> — 전송 그룹별 고유 · 컷 번호 2자리.</summary>
    public static string CutOutputPath(string mediaRoot, string group, int cutIndex)
        => Path.Combine(Path.GetFullPath(mediaRoot), CutOutputFolder, "sb_" + group + "_cut" + cutIndex.ToString("00", System.Globalization.CultureInfo.InvariantCulture) + ".mp4");

    /// <summary>
    /// 🔀 합본 순서 맵 — 현재 덱 위치 p → 전송 당시 컷 인덱스. 전송 후 ◀/▶ 로만 재배치한 경우 재렌더 없이 새 순서로 합본.
    /// 전송 이력 없음 · 컷 추가/삭제로 구성이 달라졌으면 null(렌더 순서 유지).
    /// </summary>
    public int[]? BuildStitchOrder()
    {
        var sent = _dispatchedOrder;
        if (sent is null || sent.Length != Cuts.Count) return null;
        var order = new int[sent.Length];
        for (var p = 0; p < order.Length; p++)
        {
            var k = Array.IndexOf(sent, Cuts[p]);
            if (k < 0) return null;
            order[p] = k;
        }
        return order;
    }

    /// <summary>순서 맵 적용 — 맵이 null/길이 불일치/범위 밖이면 원본 그대로.</summary>
    public static T[] ApplyStitchOrder<T>(T[] items, int[]? order)
    {
        ArgumentNullException.ThrowIfNull(items);
        if (order is null || order.Length != items.Length) return items;
        var r = new T[items.Length];
        for (var i = 0; i < r.Length; i++)
        {
            if ((uint)order[i] >= (uint)items.Length) return items;
            r[i] = items[order[i]];
        }
        return r;
    }

    /// <summary>컷별 길이 선택지(초) — 컷 카드 3초/5초 칩.</summary>
    public static readonly float[] CutDurationChoices = { 3f, 5f };

    /// <summary>⏱️ 컷 길이 지정 — 덱에 없는 컷 · 선택지 외 값은 거부. 변경 시 true(총 길이 자동 재계산).</summary>
    public bool SetCutDuration(StoryboardCut? cut, float sec)
    {
        if (cut is null || !Cuts.Contains(cut) || Array.IndexOf(CutDurationChoices, sec) < 0) return false;
        if (cut.DurationSec == sec) return false;
        cut.DurationSec = sec;
        return true;
    }

    /// <summary>◀ 컷을 한 칸 앞으로 — 클릭 시점의 실제 위치로 해석(연타·재렌더 전 낡은 인덱스로 엉뚱한 컷 이동 방지).</summary>
    public bool MoveEarlier(StoryboardCut? cut) => cut is not null && MoveUp(Cuts.IndexOf(cut));

    /// <summary>▶ 컷을 한 칸 뒤로 — <see cref="MoveEarlier"/> 와 동일한 참조 기반 해석.</summary>
    public bool MoveLater(StoryboardCut? cut) => cut is not null && MoveDown(Cuts.IndexOf(cut));

    // ── 🎵 최종 합본 BGM ──
    private string? _stitchBgmPath;
    private int _stitchBgmVolumePct = StitchBgm.DefaultVolumePct;

    /// <summary>최종 합본 BGM 경로(null = 없음).</summary>
    public string? StitchBgmPath => _stitchBgmPath;

    /// <summary>BGM 음량 %(10~100 클램프, 기본 35).</summary>
    public int StitchBgmVolumePct
    {
        get => _stitchBgmVolumePct;
        set { var v = StitchBgm.ClampVolume(value); if (v == _stitchBgmVolumePct) return; _stitchBgmVolumePct = v; OnPropertyChanged(nameof(StitchBgmVolumePct)); }
    }

    /// <summary>BGM 지정 — 검증 실패 시 사유 반환(기존 선택 유지), 성공 시 null.</summary>
    public string? SetStitchBgm(string? path)
    {
        var err = StitchBgm.Validate(path);
        if (err is not null) return err;
        _stitchBgmPath = path;
        OnPropertyChanged(nameof(StitchBgmPath));
        return null;
    }

    /// <summary>🎵 내장 BGM 프리셋 결선 — 경로 지정 + 음량 35% 자동. 성공 시 null, 실패 시 사유(기존 선택 유지).</summary>
    public string? ApplyBgmPreset(string? presetPath)
    {
        if (string.IsNullOrEmpty(presetPath)) return StoryboardQuickStart.BgmPresetFailedMessage;
        var err = SetStitchBgm(presetPath);
        if (err is null) StitchBgmVolumePct = StitchBgm.DefaultVolumePct;
        return err;
    }

    /// <summary>🖼️ 컷 전용 참조 이미지 지정(빈 경로 = 해제).</summary>
    public void SetCutReferenceImage(StoryboardCut? cut, string? path)
    {
        if (cut is null) return;
        var p = string.IsNullOrWhiteSpace(path) ? null : path;
        if (p is null) _cutRefs.Remove(cut);
        else _cutRefs[cut] = p;
        // 연결 씬에 즉시 기록 — 미기록 시 OnAfterRender 의 PullFromProject 가 빈 씬 경로로 컷 사진을 지워 버림(🚀 원클릭 클릭 시 Cut #1 사진 소실)
        if (_links.TryGetValue(cut, out var scene)) scene.CutReferenceImagePath = p;
    }

    /// <summary>
    /// 🏢 기준 이미지(사옥·로고) → Cut #1 자동 결선 — Cut #1 에 전용 사진이 없을 때만 지정(기존 사진 보존). 지정했으면 true.
    /// </summary>
    public bool SyncAnchorToFirstCut(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || Cuts.Count == 0) return false;
        var first = Cuts[0];
        if (_cutRefs.ContainsKey(first)) return false;
        SetCutReferenceImage(first, path);
        return true;
    }

    /// <summary>사용자 작성 컷 집계 — 전용 사진 보유 컷 수 · 프롬프트 비어 있지 않은 컷 수(🚀 원클릭 재구성 보호 판정).</summary>
    public (int Photos, int Prompts) AuthoredCutCounts()
    {
        int photos = 0, prompts = 0;
        for (var i = 0; i < Cuts.Count; i++)
        {
            if (_cutRefs.ContainsKey(Cuts[i])) photos++;
            if (!string.IsNullOrWhiteSpace(Cuts[i].RawPrompt)) prompts++;
        }
        return (photos, prompts);
    }

    /// <summary>BGM 해제(파일은 유지).</summary>
    public void ClearStitchBgm()
    {
        if (_stitchBgmPath is null) return;
        _stitchBgmPath = null;
        OnPropertyChanged(nameof(StitchBgmPath));
    }

    /// <summary>합본용 BGM 옵션 — 미지정 null.</summary>
    public StitchBgm? BuildStitchBgm() => _stitchBgmPath is { } p ? new StitchBgm(p, _stitchBgmVolumePct) : null;

    // ── 📝 자동 자막 입히기 ──
    private bool _autoSubtitles;

    /// <summary>📝 자동 자막 입히기(기본 OFF — 기존 합본 흐름 불변).</summary>
    public bool AutoSubtitles
    {
        get => _autoSubtitles;
        set { if (value == _autoSubtitles) return; _autoSubtitles = value; OnPropertyChanged(nameof(AutoSubtitles)); }
    }

    /// <summary>
    /// 덱 컷 캡션을 합본 컷(이미 <see cref="ApplyStitchOrder{T}"/> 로 현재 덱 순서)에 부착. 순서 맵이 없으면(전송 이력 없음 · 컷 추가/삭제)
    /// 잘못된 컷에 캡션이 붙지 않도록 원본 유지 → 대본/프롬프트 요약 폴백.
    /// </summary>
    public StitchCut[] ApplyStitchCaptions(StitchCut[] orderedCuts)
    {
        ArgumentNullException.ThrowIfNull(orderedCuts);
        if (BuildStitchOrder() is null || orderedCuts.Length != Cuts.Count) return orderedCuts;
        var r = new StitchCut[orderedCuts.Length];
        for (var p = 0; p < r.Length; p++)
            r[p] = MultiCutSubtitles.ClampCaption(Cuts[p].Caption) is { } cap ? orderedCuts[p] with { Caption = cap } : orderedCuts[p];
        return r;
    }

    /// <summary>
    /// 🎥 덱 컷의 카메라 모션 프리셋을 합본 컷(현재 덱 순서)에 부착. <see cref="ApplyStitchCaptions"/> 와 같은 안전 규칙 —
    /// 순서 맵이 없거나 컷 수가 다르면 잘못된 컷에 모션이 걸리지 않도록 원본 유지.
    /// </summary>
    public StitchCut[] ApplyStitchMotions(StitchCut[] orderedCuts)
    {
        ArgumentNullException.ThrowIfNull(orderedCuts);
        if (BuildStitchOrder() is null || orderedCuts.Length != Cuts.Count) return orderedCuts;
        StitchCut[]? r = null;
        for (var p = 0; p < orderedCuts.Length; p++)
        {
            if (string.IsNullOrEmpty(Cuts[p].MotionPreset)) continue;
            r ??= (StitchCut[])orderedCuts.Clone();
            r[p] = orderedCuts[p] with { MotionKey = Cuts[p].MotionPreset };
        }
        return r ?? orderedCuts;
    }

    /// <summary>
    /// 💾 구성 저장용 스냅숏 — 현재 덱의 컷(참조 이미지 경로 · 프롬프트 · 1줄 자막 · 길이 · 🎥 카메라 모션 프리셋) + BGM · 자동 자막.
    /// <see cref="ApplyPresetCuts"/> 와 짝 — 저장 → 불러오기 왕복에서 컷 필드가 유실되지 않는다.
    /// </summary>
    public StoryboardPreset BuildPreset(string? title, string? bgmChoice)
    {
        var cuts = new List<StoryboardPresetCut>(Cuts.Count);
        for (var i = 0; i < Cuts.Count; i++)
        {
            var c = Cuts[i];
            cuts.Add(new StoryboardPresetCut(CutReferenceImage(c), c.RawPrompt, string.IsNullOrWhiteSpace(c.Caption) ? null : c.Caption, c.DurationSec,
                string.IsNullOrEmpty(c.MotionPreset) ? null : c.MotionPreset));
        }
        return new StoryboardPreset(title, cuts, bgmChoice, StitchBgmPath, StitchBgmVolumePct, AutoSubtitles);
    }

    /// <summary>
    /// 📂 구성 불러오기 — 덱을 비우고 프리셋 컷(프롬프트 · 자막 · 🎥 모션 · 길이 · 참조 이미지)을 순서대로 복원. 반환 = 파일이 없어 텍스트 컷이 된 이미지 수.
    /// </summary>
    public int ApplyPresetCuts(StoryboardPreset preset, Func<string, bool> fileExists)
    {
        ArgumentNullException.ThrowIfNull(preset);
        ArgumentNullException.ThrowIfNull(fileExists);
        Cuts.Clear();
        var missingImages = 0;
        for (var i = 0; i < preset.Cuts.Count; i++)
        {
            var pc = preset.Cuts[i];
            var cut = AddCut(pc.Prompt);
            cut.Caption = pc.Caption ?? "";
            cut.MotionPreset = pc.Motion ?? "";
            if (pc.DurationSec > 0) SetCutDuration(cut, (float)pc.DurationSec);
            if (pc.ImagePath is { } img)
            {
                if (fileExists(img)) SetCutReferenceImage(cut, img);
                else missingImages++;
            }
        }
        return missingImages;
    }

    /// <summary>프로세스 간 결정적 양수 시드(FNV-1a) — string.GetHashCode 는 실행마다 달라짐.</summary>
    private static long StableSeed(string text)
    {
        var h = 2166136261u;
        foreach (var c in text) h = unchecked((h ^ c) * 16777619u);
        var v = h & int.MaxValue;
        return v == 0 ? 1 : v;
    }

    /// <summary>컷 추가(끝) — 카메라 모션은 위치 기반 기본값.</summary>
    public StoryboardCut AddCut(string? rawPrompt = null)
    {
        var cut = new StoryboardCut
        {
            RawPrompt = rawPrompt ?? "",
            CameraMotion = StoryboardSequencerService.PickCameraMotion(Cuts.Count, Cuts.Count + 1),
            TransitionType = Cuts.Count == 0 ? TransitionType.Cut : TransitionType.Dissolve,
        };
        Cuts.Add(cut);
        return cut;
    }

    public bool RemoveCut(int position)
    {
        if ((uint)position >= (uint)Cuts.Count) return false;
        Cuts.RemoveAt(position);
        return true;
    }

    public bool RemoveCut(StoryboardCut cut) => Cuts.Remove(cut);

    public bool MoveUp(int position)
    {
        if (position <= 0 || position >= Cuts.Count) return false;
        Cuts.Move(position, position - 1);
        return true;
    }

    public bool MoveDown(int position)
    {
        if (position < 0 || position >= Cuts.Count - 1) return false;
        Cuts.Move(position, position + 1);
        return true;
    }

    /// <summary>
    /// 프로젝트 결선(null = 해제). 프로젝트에 작성된 씬이 있거나 덱이 비었으면 프로젝트 → 덱 복원,
    /// 빈 신규 프로젝트 + 덱 보유(대본 수신분)면 덱 → 프로젝트로 채운다.
    /// </summary>
    public void AttachProject(StoryboardProject? project)
    {
        _project = project;
        _links.Clear();
        if (project is null) return;
        if (Cuts.Count > 0 && !HasAuthoredScene(project)) { FlushToProject(); return; }
        PullFromProject();
    }

    /// <summary>프로젝트 씬 → 덱 역방향 복원. 구조가 같으면 값만 갱신(카드 인스턴스 유지), 다르면 재구성.</summary>
    public void PullFromProject()
    {
        var p = _project;
        if (p is null) return;
        var scenes = p.Scenes;
        if (IsSameStructure(scenes))
        {
            _syncing = true;
            try
            {
                for (var i = 0; i < scenes.Count; i++)
                {
                    ReadScene(scenes[i], Cuts[i], Cuts[i].CameraMotion);
                    RestoreCutReference(scenes[i], Cuts[i]);
                }
            }
            finally { _syncing = false; }
            RecalculateTotal();
            return;
        }

        _suppress = true;
        _syncing = true;
        try
        {
            Cuts.Clear();
            _links.Clear();
            _cutRefs.Clear();
            for (var i = 0; i < scenes.Count; i++)
            {
                var cut = new StoryboardCut();
                ReadScene(scenes[i], cut, StoryboardSequencerService.PickCameraMotion(i, scenes.Count));
                RestoreCutReference(scenes[i], cut);
                _links[cut] = scenes[i];
                Cuts.Add(cut);
            }
        }
        finally { _suppress = false; _syncing = false; }
        AfterStructureChanged();
    }

    /// <summary>덱 → 프로젝트 씬 전량 반영(구조 + 값). 저장 직전 호출해 누락을 차단.</summary>
    public void FlushToProject() => SyncStructureToProject();

    private void OnCutsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_suppress) return;
        AfterStructureChanged();
    }

    private void AfterStructureChanged()
    {
        Resubscribe();
        PruneCutReferences();
        for (var i = 0; i < Cuts.Count; i++) Cuts[i].CutIndex = i + 1;
        Repropagate();
        SyncStructureToProject();
        RecalculateTotal();
    }

    /// <summary>프로젝트 Scenes 를 덱 순서로 재구성 — 연결된 씬은 인스턴스 재사용(생성 결과·상태 보존), 신규 컷은 씬 생성.</summary>
    private void SyncStructureToProject()
    {
        var p = _project;
        if (p is null) return;
        var scenes = p.Scenes;
        scenes.Clear();
        for (var i = 0; i < Cuts.Count; i++)
        {
            var cut = Cuts[i];
            if (!_links.TryGetValue(cut, out var scene))
            {
                scene = new StoryboardScene();
                _links[cut] = scene;
            }
            WriteCut(cut, scene);
            scenes.Add(scene);
        }
        if (_links.Count == Cuts.Count) return;
        var stale = new List<StoryboardCut>();
        foreach (var k in _links.Keys) if (!Cuts.Contains(k)) stale.Add(k);
        foreach (var k in stale) _links.Remove(k);
    }

    private bool IsSameStructure(List<StoryboardScene> scenes)
    {
        if (scenes.Count != Cuts.Count) return false;
        for (var i = 0; i < scenes.Count; i++)
            if (!_links.TryGetValue(Cuts[i], out var s) || !ReferenceEquals(s, scenes[i])) return false;
        return true;
    }

    private static bool HasAuthoredScene(StoryboardProject project)
    {
        foreach (var s in project.Scenes)
            if (s.IsI2v || !string.IsNullOrWhiteSpace(s.Prompt) || !string.IsNullOrWhiteSpace(s.VoiceText)) return true;
        return false;
    }

    /// <summary>덱에서 빠진 컷의 키프레임 참조 제거(삭제 컷 경로 누적·저장 오염 방지). 되돌리기 스냅숏은 별도 사본이라 영향 없음.</summary>
    private void PruneCutReferences()
    {
        if (_cutRefs.Count == 0) return;
        List<StoryboardCut>? stale = null;
        foreach (var k in _cutRefs.Keys)
            if (!Cuts.Contains(k)) (stale ??= new List<StoryboardCut>()).Add(k);
        if (stale is null) return;
        foreach (var k in stale) _cutRefs.Remove(k);
    }

    /// <summary>🎞️ 저장된 컷별 키프레임 복원 — 경로 검증(트래버설·UNC·비이미지 거부) + 실존 확인, 실패 시 컷 참조 없음(공유 앵커 폴백).</summary>
    private void RestoreCutReference(StoryboardScene scene, StoryboardCut cut)
    {
        var r = StoryboardSequencerService.ResolvePersistedCutReference(scene.CutReferenceImagePath);
        if (r is not null) _cutRefs[cut] = r;
        else _cutRefs.Remove(cut);
    }

    private void WriteCut(StoryboardCut cut, StoryboardScene scene)
    {
        scene.CutReferenceImagePath = _cutRefs.TryGetValue(cut, out var cutRef) ? cutRef : null;
        scene.Prompt = cut.RawPrompt;
        scene.VoiceText = cut.Script;
        scene.CameraMotion = cut.CameraMotion.Length == 0 ? null : cut.CameraMotion;
        scene.Seed = cut.Seed == 0 ? null : cut.Seed;
        scene.DurationSec = cut.DurationSec;
        scene.CutTransition = cut.TransitionType;
    }

    private static void ReadScene(StoryboardScene scene, StoryboardCut cut, string fallbackCamera)
    {
        cut.RawPrompt = scene.Prompt;
        cut.Script = scene.VoiceText;
        cut.CameraMotion = scene.CameraMotion ?? fallbackCamera;
        cut.Seed = scene.Seed ?? 0;
        cut.DurationSec = scene.DurationSec ?? StoryboardCut.DefaultDurationSec;
        cut.TransitionType = scene.CutTransition;
    }

    /// <summary>Reset/Replace 포함 모든 변경을 단순 처리 — 이전 구독 전량 해제 후 현재 컷 재구독.</summary>
    private void Resubscribe()
    {
        foreach (var c in _tracked) c.PropertyChanged -= OnCutPropertyChanged;
        _tracked.Clear();
        foreach (var c in Cuts)
        {
            c.PropertyChanged += OnCutPropertyChanged;
            _tracked.Add(c);
        }
    }

    private void OnCutPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(StoryboardCut.DurationSec)) RecalculateTotal();
        if (_syncing || e.PropertyName == nameof(StoryboardCut.CutIndex) || sender is not StoryboardCut cut) return;
        if (_links.TryGetValue(cut, out var scene)) WriteCut(cut, scene);   // 덱 → 프로젝트 즉시 반영
    }

    private void Repropagate()
    {
        if (_masterSeed is not long seed || Cuts.Count == 0) return;
        _sequencer.PropagateConsistency(_tracked, seed, _subjectIdentity);
    }

    private void RecalculateTotal()
    {
        var sum = 0f;
        for (var i = 0; i < Cuts.Count; i++) sum += Cuts[i].DurationSec;
        if (sum == _totalDurationSec) return;
        _totalDurationSec = sum;
        OnPropertyChanged(nameof(TotalDurationSec));
    }

    private void OnPropertyChanged(string? name)
    {
        var h = PropertyChanged;
        if (h is null) return;
        try { h(this, new PropertyChangedEventArgs(name)); }
        catch (Exception ex) { Program.Log("StoryboardViewModel.PropertyChanged", ex); }   // 구독자 예외 격리
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Cuts.CollectionChanged -= OnCutsChanged;
        foreach (var c in _tracked) c.PropertyChanged -= OnCutPropertyChanged;
        _tracked.Clear();
        _links.Clear();
        _project = null;
    }
}
