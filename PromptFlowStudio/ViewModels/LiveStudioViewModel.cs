using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Threading;
using Timer = System.Threading.Timer;
using PromptFlowStudio.Services.AI;
using PromptFlowStudio.Services.Batch;
using PromptFlowStudio.Services.Live;
using PromptFlowStudio.Services.Render;

namespace PromptFlowStudio.ViewModels;

/// <summary>24/7 송출 이력 1건(링 버퍼 원소).</summary>
public readonly record struct LiveOnAirEntry(DateTimeOffset At, LivePitchPhase Phase, LiveSegmentKind Kind, string Camera);

/// <summary>
/// [PromptFlowStudio] 24/7 AI 라이브 스튜디오 뷰모델 — 상품 입력 → 5단계 세일즈 피치 생성 · 1초 주기 가상 송출 · 세그먼트 렌더 큐 디스패치.
///   ▸ 송출 틱은 타이머 스레드에서 <see cref="Changed"/> 를 발생 — Blazor 는 InvokeAsync 마샬링.
///   ▸ <see cref="Segments"/> 는 <see cref="BuildPitchSequence"/>(UI 스레드)에서만 변경.
///   ▸ 무인 24/7 안정성: 송출 이력은 고정 링 버퍼(<see cref="MaxOnAirHistory"/>) · 틱 재진입 차단 · 중단/재시작 후 낡은 틱 무시 ·
///     틱 예외는 격리 후 <see cref="SelfHealAfterErrors"/>회 연속 시 피치 재생성으로 자가 복구(루프는 절대 멈추지 않음).
///   ▸ 🧠 플루토 학습 메모리(선택 주입) — 렌더 큐 디스패치 시 레시피 앵커 부착 · 회피 네거티브 메타 병합(온에어 루프는 앰비언트 가이던스).
/// </summary>
public sealed class LiveStudioViewModel : IDisposable
{
    private static readonly TimeSpan TickInterval = TimeSpan.FromSeconds(1);
    public const int MaxOnAirHistory = 60;
    public const int SelfHealAfterErrors = 3;
    public const int ToggleDebounceMs = 400;

    private readonly LiveStudioHostService _host;
    private readonly IRenderQueueService _queue;
    private readonly PlutoVideoLearningMemoryService? _memory;
    private readonly object _historyGate = new();
    private readonly object _lifeGate = new();   // 시작/중단/이탈 정리 직렬화 — 페이지 Dispose 와 토글이 겹쳐도 타이머 이중 생성/누수 없음
    private readonly LiveOnAirEntry[] _history = new LiveOnAirEntry[MaxOnAirHistory];
    private int _historyHead;   // 다음 기록 위치
    private int _historyCount;
    private Timer? _timer;
    private object? _session;   // 현재 송출 세션 토큰 — 중단/재시작 후 이전 타이머의 낡은 틱 무시
    private int _tickBusy;
    private int _consecutiveTickErrors;
    private long _lastToggleTick = long.MinValue / 2;
    private volatile bool _isLive;
    private volatile bool _disposed;

    public LiveStudioViewModel(LiveStudioHostService host, IRenderQueueService queue, PlutoVideoLearningMemoryService? memory = null)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _queue = queue ?? throw new ArgumentNullException(nameof(queue));
        _memory = memory;
    }

    public event Action? Changed;

    public string ProductName { get; set; } = "";
    public decimal Price { get; set; } = 39900m;
    public int DiscountRate { get; set; } = 30;
    /// <summary>셀링포인트 — 줄바꿈 또는 쉼표 구분.</summary>
    public string SellingPointsInput { get; set; } = "";
    public PromotionType PromotionType { get; set; } = PromotionType.FlashSale;

    public decimal SalePrice => LiveStudioHostService.SalePrice(Price, DiscountRate);
    public bool IsLiveStreaming => _isLive;

    /// <summary>
    /// ⏹️ 페이지 이탈 시 가상 송출 자동 중지(기본 ON — 자원 안전). OFF 면 화면을 떠나도 1초 틱 루프가 백그라운드에서 계속 송출.
    ///   싱글턴 VM 이라 앱 실행 중에는 페이지를 오가도 선택이 유지됨.
    /// </summary>
    public bool StopOnLeave { get; set; } = true;

    /// <summary>페이지 이탈 후에도 송출이 계속 중인지(자동 중지 OFF 로 떠난 경우) — 복귀 시 안내 배지.</summary>
    public bool IsRunningInBackground { get; private set; }
    public LivePitchPhase? CurrentPhase { get; private set; }
    public LivePitchSegment? ActiveSegment { get; private set; }
    public long TickCount { get; private set; }
    public long CycleCount => _host.CycleCount;
    public int DispatchedCount { get; private set; }
    public string? StatusMessage { get; private set; }
    /// <summary>격리·복구된 틱/디스패치 오류 누적.</summary>
    public int RecoveredErrorCount { get; private set; }
    /// <summary>연속 오류로 피치를 자동 재생성한 횟수.</summary>
    public int SelfHealCount { get; private set; }
    public string? LastError { get; private set; }
    /// <summary>현재 피치에 연결된 🧠 플루토 가이던스.</summary>
    public PlutoLearnedGuidance LearnedGuidance { get; private set; } = PlutoLearnedGuidance.Empty;
    public bool PlutoConnected => _memory is not null;
    public string PlutoBadge => _memory is null ? "🧠 Pluto 메모리 미연결" : PlutoStudioGuidance.BadgeText(LearnedGuidance);

    public ObservableCollection<LivePitchSegment> Segments { get; } = new();

    /// <summary>링 버퍼에 보관 중인 송출 이력 수(≤ <see cref="MaxOnAirHistory"/>).</summary>
    public int OnAirHistoryCount { get { lock (_historyGate) return _historyCount; } }

    /// <summary>최근 송출 이력(최신순 · 최대 <paramref name="max"/>건) 복사본.</summary>
    public IReadOnlyList<LiveOnAirEntry> RecentOnAir(int max = 10)
    {
        lock (_historyGate)
        {
            var n = Math.Min(Math.Max(0, max), _historyCount);
            var list = new LiveOnAirEntry[n];
            for (var i = 0; i < n; i++)
            {
                var idx = _historyHead - 1 - i;
                if (idx < 0) idx += MaxOnAirHistory;
                list[i] = _history[idx];
            }
            return list;
        }
    }

    public bool BuildPitchSequence()
    {
        var points = new List<string>();
        foreach (var raw in (SellingPointsInput ?? "").Split(new[] { '\n', ',' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            points.Add(raw);
        var spec = new LiveProductSpec(ProductName, Price, DiscountRate, points, PromotionType);
        var generated = _host.GeneratePitchSequence(spec);

        Segments.Clear();
        for (var i = 0; i < generated.Count; i++) Segments.Add(generated[i]);
        ActiveSegment = null;
        CurrentPhase = null;
        TickCount = 0;
        LearnedGuidance = PlutoStudioGuidance.Resolve(_memory, GuidanceKey());
        StatusMessage = "세일즈 피치 " + generated.Count.ToString(System.Globalization.CultureInfo.InvariantCulture) + "단계 생성 완료"
            + (LearnedGuidance.LearnedCount > 0 ? " · " + PromptPreflightDirector.LearnedLabel(LearnedGuidance.LearnedCount) : "");
        Raise();
        return generated.Count > 0;
    }

    /// <summary>UI 토글 — <see cref="ToggleDebounceMs"/> 내 연속 클릭(더블클릭)은 무시해 시작 직후 즉시 중단되는 사고 방지. 반환 = 상태 변경 여부.</summary>
    public bool ToggleLiveStream()
    {
        var now = Environment.TickCount64;
        if (now - Interlocked.Read(ref _lastToggleTick) < ToggleDebounceMs) return false;
        Interlocked.Exchange(ref _lastToggleTick, now);
        return IsLiveStreaming ? StopLiveStream() : StartLiveStream();
    }

    /// <summary>가상 송출 시작(멱등 — 이미 송출 중/해제됨이면 false).</summary>
    public bool StartLiveStream()
    {
        object session;
        lock (_lifeGate)
        {
            if (_disposed || _isLive) return false;
            if (Segments.Count == 0) BuildPitchSequence();
            session = new object();
            Volatile.Write(ref _session, session);
            Interlocked.Exchange(ref _consecutiveTickErrors, 0);
            _isLive = true;
            IsRunningInBackground = false;
            StatusMessage = "24/7 송출 중";
            var t = new Timer(OnTick, session, TickInterval, TickInterval);
            Interlocked.Exchange(ref _timer, t)?.Dispose();
        }
        SafeAdvance(session);   // 첫 스텝은 잠금 밖(구독자 Raise 가 재진입해도 교착 없음)
        return true;
    }

    /// <summary>가상 송출 중단(멱등) — 타이머 해제 · 세션 무효화로 진행 중이던 틱도 반영되지 않음.</summary>
    public bool StopLiveStream() => StopCore("송출 중단");

    private bool StopCore(string status)
    {
        lock (_lifeGate)
        {
            if (!_isLive) return false;
            _isLive = false;
            Volatile.Write(ref _session, null);
            Interlocked.Exchange(ref _timer, null)?.Dispose();
            IsRunningInBackground = false;
            StatusMessage = status;
        }
        Raise();
        return true;
    }

    /// <summary>
    /// 페이지 이탈 훅(컴포넌트 Dispose) — <see cref="StopOnLeave"/> ON 이면 타이머까지 정리해 송출 중지, OFF 면 백그라운드 유지 표시.
    ///   반환 = 이번 호출로 송출을 중지했는지. 미송출/해제 상태면 아무것도 하지 않음(멱등).
    /// </summary>
    public bool OnPageLeave()
    {
        if (_disposed || !_isLive) return false;
        if (StopOnLeave) return StopCore("⏹️ 페이지 이탈 — 가상 송출 자동 중지");
        IsRunningInBackground = true;
        StatusMessage = "🔁 백그라운드 송출 유지 중(페이지 이탈 자동 중지 OFF)";
        return false;
    }

    /// <summary>페이지 복귀 — 백그라운드 송출 표시 해제(송출은 그대로).</summary>
    public void OnPageEnter()
    {
        if (!IsRunningInBackground) return;
        IsRunningInBackground = false;
        if (_isLive) StatusMessage = "24/7 송출 중(백그라운드에서 계속됨)";
    }

    /// <summary>릴레이 1스텝 진행 — 타이머 틱 또는 테스트에서 직접 호출.</summary>
    public void Advance()
    {
        var seg = _host.GetNextSegment();
        ActiveSegment = seg;
        CurrentPhase = seg.Phase;
        TickCount++;
        Record(seg);
        Raise();
    }

    /// <summary>세그먼트 VisualPrompt(+🧠 학습 앵커)를 렌더 큐에 즉시 적재 — 적재 성공 여부 반환. 일시 오류는 1회 재시도 후 격리.</summary>
    public bool SendToRenderQueue(LivePitchSegment? segment)
    {
        if (segment is null || string.IsNullOrWhiteSpace(segment.VisualPrompt)) return false;
        var g = LearnedGuidance;
        var job = new BatchRenderJob
        {
            Prompt = PlutoStudioGuidance.ApplyAnchors(segment.VisualPrompt, g),
            Seed = segment.SegmentId.GetHashCode() & int.MaxValue,
            Metadata = PlutoStudioGuidance.WithGuidanceMeta(new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["kind"] = "live.segment",
                ["live.phase"] = segment.Phase.ToString(),
                ["live.product"] = ProductName ?? "",
            }, g),
        };
        var added = EnqueueWithRetry(job);
        if (added > 0) DispatchedCount += added;
        StatusMessage = added > 0 ? "[" + segment.Phase + "] 렌더 큐 적재" : "렌더 큐 적재 실패";
        Raise();
        return added > 0;
    }

    public const string OnAirLoopResolution = "1080x1920";
    public const float OnAirLoopDurationSec = 10f;
    private const int MaxPromptChars = 800;   // Wan 서버 프롬프트 제한
    private const string OnAirLoopTail = ", subtle ambient motion, first and last frame identical for perfect loop, no text";

    /// <summary>
    /// [🎥 온에어 배경 비디오 렌더] 피치 하이라이트(Hook · Solution · CTA 비주얼) → 무한 루프 배경 영상 작업 1건을 렌더 큐에 즉시 적재.
    ///   피치 미생성 시 먼저 생성. 🧠 앰비언트 학습 가이던스 적용. 적재 성공 여부 반환.
    /// </summary>
    public bool SendOnAirLoopToRenderQueue()
    {
        if (Segments.Count == 0 && !BuildPitchSequence()) return false;
        var g = PlutoStudioGuidance.Resolve(_memory, GuidanceKey(), isAmbientLoop: true);
        var prompt = BuildOnAirLoopPrompt(ProductName, Segments, g);
        if (prompt.Length == 0) return false;
        var job = new BatchRenderJob
        {
            Prompt = prompt,
            Seed = StableSeed(ProductName),
            Resolution = OnAirLoopResolution,
            DurationSec = OnAirLoopDurationSec,
            Metadata = PlutoStudioGuidance.WithGuidanceMeta(new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["kind"] = "live.onair-loop",
                ["loop"] = "true",
                ["live.product"] = ProductName ?? "",
                ["live.promotion"] = PromotionType.ToString(),
            }, g),
        };
        var added = EnqueueWithRetry(job);
        if (added > 0) DispatchedCount += added;
        StatusMessage = added > 0 ? "🎥 온에어 루프 배경 렌더 큐 적재" : "렌더 큐 적재 실패";
        Raise();
        return added > 0;
    }

    /// <summary>
    /// Hook · SolutionIntro · CallToAction 순 피치 비주얼(+🧠 학습 앵커)을 무한 루프 배경 프롬프트로 결합(800자 상한).
    ///   상한 초과 시 본문만 잘라 루프 꼬리 지시(첫/끝 프레임 일치 · no text)는 항상 보존.
    /// </summary>
    public static string BuildOnAirLoopPrompt(string? productName, IReadOnlyList<LivePitchSegment> segments, PlutoLearnedGuidance? guidance = null)
    {
        ArgumentNullException.ThrowIfNull(segments);
        var sb = new System.Text.StringBuilder(512);
        sb.Append("seamless looping 24/7 live commerce on-air background, studio set, ")
          .Append(string.IsNullOrWhiteSpace(productName) ? "featured product" : productName.Trim())
          .Append(" hero display");
        AppendPhase(sb, segments, LivePitchPhase.Hook);
        AppendPhase(sb, segments, LivePitchPhase.SolutionIntro);
        AppendPhase(sb, segments, LivePitchPhase.CallToAction);
        var body = PlutoStudioGuidance.ApplyAnchors(sb.ToString(), guidance);
        var maxBody = MaxPromptChars - OnAirLoopTail.Length;
        if (body.Length > maxBody) body = body.Substring(0, maxBody).TrimEnd(',', ' ');
        return body + OnAirLoopTail;
    }

    private static void AppendPhase(System.Text.StringBuilder sb, IReadOnlyList<LivePitchSegment> segments, LivePitchPhase phase)
    {
        for (var i = 0; i < segments.Count; i++)
        {
            var seg = segments[i];
            if (seg.Phase != phase || seg.Kind != LiveSegmentKind.Pitch || string.IsNullOrWhiteSpace(seg.VisualPrompt)) continue;
            sb.Append(", ").Append(seg.VisualPrompt.Trim());
            return;
        }
    }

    /// <summary>🧠 가이던스 조회 키 — 라이브 커머스 문맥 + 상품명 + 셀링포인트.</summary>
    public string GuidanceKey() => "live commerce show host " + (ProductName ?? "").Trim() + " " + (SellingPointsInput ?? "").Replace('\n', ' ').Trim();

    /// <summary>프로세스 간 결정적 시드(FNV-1a).</summary>
    private static long StableSeed(string? s)
    {
        var h = 2166136261u;
        foreach (var c in s ?? "") h = unchecked((h ^ c) * 16777619u);
        return h & int.MaxValue;
    }

    public void Dispose()
    {
        lock (_lifeGate)
        {
            _disposed = true;
            _isLive = false;
            Volatile.Write(ref _session, null);
            Interlocked.Exchange(ref _timer, null)?.Dispose();
        }
        Changed = null;
    }

    /// <summary>타이머 틱 — 세션 토큰 일치 + 재진입 차단 후 진행. 테스트에서 직접 호출 가능.</summary>
    public void OnTick(object? state)
    {
        if (!_isLive || !ReferenceEquals(state, Volatile.Read(ref _session))) return;   // 중단/재시작 후 낡은 틱
        if (Interlocked.Exchange(ref _tickBusy, 1) == 1) return;                         // 이전 틱 진행 중 — 겹침 방지
        try
        {
            if (!ReferenceEquals(state, Volatile.Read(ref _session))) return;            // 재진입 대기 중 중단(이탈 자동 중지) — 중지 후 이력 기록 금지
            SafeAdvance(state);
        }
        finally { Volatile.Write(ref _tickBusy, 0); }
    }

    private void SafeAdvance(object? session)
    {
        try
        {
            Advance();
            Interlocked.Exchange(ref _consecutiveTickErrors, 0);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            RecoveredErrorCount++;
            LastError = ex.Message;
            try { Program.Log("LiveStudioViewModel.Tick", ex); } catch { }
            if (Interlocked.Increment(ref _consecutiveTickErrors) >= SelfHealAfterErrors && ReferenceEquals(session, Volatile.Read(ref _session)))
            {
                Interlocked.Exchange(ref _consecutiveTickErrors, 0);
                try
                {
                    var points = new List<string>();
                    foreach (var raw in (SellingPointsInput ?? "").Split(new[] { '\n', ',' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) points.Add(raw);
                    _host.GeneratePitchSequence(new LiveProductSpec(ProductName, Price, DiscountRate, points, PromotionType));   // 릴레이 버퍼 재구성(Segments 컬렉션은 UI 스레드 전용이라 미변경)
                    SelfHealCount++;
                    StatusMessage = "⚠ 연속 오류 — 피치 버퍼 자가 복구 후 송출 지속";
                }
                catch (Exception healEx) when (healEx is not OutOfMemoryException) { LastError = healEx.Message; }
            }
            Raise();
        }
    }

    private int EnqueueWithRetry(BatchRenderJob job)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            try { return _queue.Enqueue(new[] { job }); }
            catch (Exception ex) when (ex is not OutOfMemoryException && ex is not ArgumentNullException)
            {
                RecoveredErrorCount++;
                LastError = ex.Message;
                try { Program.Log("LiveStudioViewModel.Enqueue", ex); } catch { }
            }
        }
        return 0;
    }

    private void Record(LivePitchSegment seg)
    {
        lock (_historyGate)
        {
            _history[_historyHead] = new LiveOnAirEntry(DateTimeOffset.Now, seg.Phase, seg.Kind, seg.RecommendedCameraMotion);
            _historyHead = (_historyHead + 1) % MaxOnAirHistory;
            if (_historyCount < MaxOnAirHistory) _historyCount++;
        }
    }

    private void Raise()
    {
        try { Changed?.Invoke(); } catch (Exception) { }
    }
}
