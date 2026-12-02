using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using PromptFlowStudio.Services.Wan;

namespace PromptFlowStudio.Services.Render;

/// <summary>엔진 실패 분류 — <see cref="EngineFallbackRouter.ShouldFallback"/> 가 Quota · Unavailable · RepeatQc 만 우회 대상으로 본다.
///   <c>Budget</c> = 사용자 자신의 💰 일일 유료 호출 상한 차단(엔진 결함 아님 — 헬스 감점 · 우회 · 일시 장애 재시도 모두 제외).</summary>
public enum EngineFailureKind : byte { None, Quota, Unavailable, RepeatQc, Auth, Other, Budget }

/// <summary>💰 일일 유료 호출 사용량 단계(작업실 필 색상).</summary>
public enum PaidCallUsageLevel : byte { Normal, Warn, Capped }

/// <summary>엔진 1개의 롤링 헬스 스냅샷(UI 필 · 우회 대상 선정용).</summary>
public sealed record EngineRollingHealth(string Key, int Samples, int Successes, int QcWarnings, int Failures,
    double SuccessRate, double AvgLatencySec, EngineFailureKind LastFailure, long LastFailureAtMs);

/// <summary>
/// [PromptFlowStudio] 🛡️ 스마트 멀티 엔진 우회 라우터 — 엔진별 롤링 헬스(성공 · QC 경고 · 지연 · 할당량/불가 실패)를
///   <c>%LocalAppData%\PromptFlowStudio\engine_health.json</c> 에 영속하고, 1차 엔진이 할당량 소진 · 서비스 불가 · QC 반복 결함으로
///   실패하면 '구성된(자격 증명 있음 · Enabled)' 보조 엔진 중 가장 건강한 엔진을 고른다.
///   ▸ Mock 격리: 키에 Mock/Sim 이 들어간 엔진은 명시 허용(<c>allowMock</c>) 없이는 우회 대상에서 제외.
///   ▸ 루프 방지: 이미 시도한 엔진(<c>tried</c>)과 실패 엔진 자신은 제외 · 작업당 최대 <see cref="MaxFallbackHops"/>회.
///   ▸ 영속은 원자적(tmp → Move 덮어쓰기)·유계(엔진 <see cref="MaxEngines"/>개 × 샘플 <see cref="WindowSize"/>개) · 손상 파일은 빈 상태로 복구.
///   ⚠ 렌더 1건당 수 회 호출되는 비핫패스 — 그래도 LINQ 없이 고정 크기 링으로 유지.
/// </summary>
public sealed class EngineFallbackRouter
{
    public const string FileName = "engine_health.json";
    /// <summary>엔진당 롤링 샘플 상한.</summary>
    public const int WindowSize = 40;
    /// <summary>추적 엔진 수 상한(초과 키는 무시 — 파일 무한 증가 방지).</summary>
    public const int MaxEngines = 16;
    /// <summary>엔진 키 길이 상한.</summary>
    public const int MaxKeyLength = 64;
    /// <summary>작업 1건당 최대 우회 홉 수(엔진 간 핑퐁 차단).</summary>
    public const int MaxFallbackHops = 2;
    /// <summary>최근 할당량/불가 실패 엔진의 감점 유지 시간.</summary>
    public static readonly TimeSpan FailureCooldown = TimeSpan.FromMinutes(10);
    /// <summary>지연 샘플 상한(비정상 값 클램프).</summary>
    public const int MaxLatencyMs = 3_600_000;

    public const string ToggleLabel = "🛡️ 엔진 자동 우회 보호";
    public const string FallbackBadge = "🛡️ 보조 엔진으로 자동 전환됨";

    private const byte OutcomeSuccess = 0, OutcomeQcWarn = 1, OutcomeQuota = 2, OutcomeUnavailable = 3, OutcomeRepeatQc = 4, OutcomeOther = 5, OutcomeAuth = 6;

    private readonly object _gate = new();
    private readonly string _path;
    private readonly Func<long> _clockMs;
    private readonly Dictionary<string, EngineStats> _stats = new(StringComparer.OrdinalIgnoreCase);
    private bool _autoFallback = true;
    // 💰 일일 유료 호출 카운터 — 로컬 날짜(yyyy-MM-dd) 기준 · 자정 롤오버는 접근 시점마다 판정(재시작 불필요)
    private readonly Dictionary<string, int> _todayByEngine = new(StringComparer.OrdinalIgnoreCase);
    private string _usageDate = "";
    private int _todayTotal;
    private int _dailyLimit = DefaultDailyPaidCallLimit;
    private bool _enforceCap = true;

    /// <param name="path">영속 경로(null = 사용자 라이브 경로) · 테스트는 임시 경로 주입.</param>
    /// <param name="clockMs">유닉스 ms 시계 주입(테스트).</param>
    public EngineFallbackRouter(string? path = null, Func<long>? clockMs = null)
    {
        _path = string.IsNullOrWhiteSpace(path) ? DefaultPath : path;
        _clockMs = clockMs ?? (() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        Load();
    }

    /// <summary>사용자 라이브 경로(%LocalAppData%\PromptFlowStudio\engine_health.json).</summary>
    public static string DefaultPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PromptFlowStudio", FileName);

    public string FilePath => _path;

    /// <summary>헬스 · 토글 변경 방송(UI 필 갱신). 구독자 예외는 격리.</summary>
    public event Action? OnChange;

    /// <summary>🛡️ 엔진 자동 우회 보호(기본 ON · 영속).</summary>
    public bool AutoFallbackEnabled
    {
        get { lock (_gate) return _autoFallback; }
        set
        {
            lock (_gate)
            {
                if (_autoFallback == value) return;
                _autoFallback = value;
                SaveLocked();
            }
            Raise();
        }
    }

    // ── 💰 일일 유료 API 호출 상한 보호 ──

    public const int DefaultDailyPaidCallLimit = 100;
    public const int MinDailyPaidCallLimit = 5;
    public const int MaxDailyPaidCallLimit = 5000;
    /// <summary>경고(호박색) 임계 — 상한의 80% 이상.</summary>
    public const int WarnPercent = 80;
    public const string BudgetToggleLabel = "💰 일일 유료 API 호출 상한 보호";
    /// <summary>차단 메시지 접두 — 할당량/일시 장애 토큰(quota·429·소진·timeout)을 절대 포함하지 않는다(우회 · 재시도 오인 방지).</summary>
    public const string BudgetBlockPrefix = "💰 일일 유료 API 호출 상한 도달";

    /// <summary>
    /// 💰 일일 유료 호출 상한(0 = 무제한 · 그 외 <see cref="MinDailyPaidCallLimit"/>~<see cref="MaxDailyPaidCallLimit"/> 클램프 · 영속).
    /// </summary>
    public int DailyPaidCallLimit
    {
        get { lock (_gate) return _dailyLimit; }
        set
        {
            var v = NormalizeLimit(value);
            lock (_gate)
            {
                if (_dailyLimit == v) return;
                _dailyLimit = v;
                SaveLocked();
            }
            Raise();
        }
    }

    /// <summary>상한 강제 여부(기본 ON · 영속). OFF 면 카운트만 하고 차단하지 않는다.</summary>
    public bool EnforceDailyCallCap
    {
        get { lock (_gate) return _enforceCap; }
        set
        {
            lock (_gate)
            {
                if (_enforceCap == value) return;
                _enforceCap = value;
                SaveLocked();
            }
            Raise();
        }
    }

    /// <summary>0 = 무제한 · 음수 = 무제한 · 그 외 5~5000 클램프.</summary>
    public static int NormalizeLimit(int value) => value <= 0 ? 0 : Math.Clamp(value, MinDailyPaidCallLimit, MaxDailyPaidCallLimit);

    /// <summary>오늘(로컬) 유료 호출 합계 — 자정이 지났으면 먼저 0 으로 롤오버.</summary>
    public int TodayPaidCalls
    {
        get
        {
            bool rolled;
            int total;
            lock (_gate) { rolled = RollUsageLocked(); total = _todayTotal; }
            if (rolled) Raise();
            return total;
        }
    }

    /// <summary>오늘 엔진별 유료 호출 수(추적 외 키 = 0).</summary>
    public int TodayCallsFor(string? engineKey)
    {
        var key = NormalizeKey(engineKey);
        if (key is null) return 0;
        bool rolled;
        int n;
        lock (_gate) { rolled = RollUsageLocked(); n = _todayByEngine.TryGetValue(key, out var c) ? c : 0; }
        if (rolled) Raise();
        return n;
    }

    /// <summary>현재 카운터의 로컬 날짜(yyyy-MM-dd).</summary>
    public string UsageDate { get { lock (_gate) { RollUsageLocked(); return _usageDate; } } }

    /// <summary>
    /// 유료 클라우드 엔진 판정 — Mock/시뮬레이션 · 로컬(ComfyUI · Local · Stub · CLI · Ollama) 은 제외, 그 외(Wan · Alibaba · DashScope · Gemini · Veo · 미지의 플러그인)는
    /// 보수적으로 유료로 본다(알 수 없는 클라우드 플러그인이 상한을 우회하지 못하게).
    /// </summary>
    public static bool IsPaidEngineKey(string? key)
    {
        if (string.IsNullOrWhiteSpace(key) || IsMockKey(key)) return false;
        return !(Has(key, "Comfy") || Has(key, "Local") || Has(key, "Stub") || Has(key, "CLI") || Has(key, "Ollama") || Has(key, "Offline"));
    }

    /// <summary>
    /// 유료 호출 1건 예약 — 비유료(로컬/Mock) 키는 항상 통과(카운트 없음). 상한 강제 중이고 오늘 합계가 상한 이상이면 차단(false · 카운트 없음).
    /// 통과 시 엔진별 · 합계 1 증가 후 원자적 영속. 실제 프로바이더 제출 직전(재시도 시도마다) 호출한다.
    /// </summary>
    public bool TryReservePaidCall(string? engineKey, out string blockReason)
    {
        blockReason = "";
        var key = NormalizeKey(engineKey);
        if (key is null || !IsPaidEngineKey(key)) return true;
        lock (_gate)
        {
            RollUsageLocked();
            if (IsCappedLocked())
            {
                blockReason = BuildBudgetBlockMessage(_todayTotal, _dailyLimit);
                return false;
            }
            _todayTotal++;
            if (_todayByEngine.TryGetValue(key, out var c)) _todayByEngine[key] = c + 1;
            else if (_todayByEngine.Count < MaxEngines) _todayByEngine[key] = 1;   // 키 상한 초과분은 합계에만 반영(상한 우회 불가)
            SaveLocked();
        }
        Raise();
        return true;
    }

    /// <summary>예약 없이 남은 예산 확인(자가 치유 · 우회 전 사전 판정) — 비유료 키 · 강제 OFF · 무제한 = true.</summary>
    public bool HasPaidBudget(string? engineKey)
    {
        var key = NormalizeKey(engineKey);
        if (key is null || !IsPaidEngineKey(key)) return true;
        lock (_gate) { RollUsageLocked(); return !IsCappedLocked(); }
    }

    /// <summary>
    /// 오늘 남은 유료 호출 수 — 무제한(상한 0) · 강제 OFF 면 null. 상한 초과 카운트는 0 으로 바닥 처리.
    /// 멀티 컷 유료 시리즈 전송 전 사전 경고용(예약 없음).
    /// </summary>
    public int? RemainingPaidCalls
    {
        get
        {
            bool rolled;
            int? left;
            lock (_gate)
            {
                rolled = RollUsageLocked();
                left = _dailyLimit <= 0 || !_enforceCap ? null : Math.Max(0, _dailyLimit - _todayTotal);
            }
            if (rolled) Raise();
            return left;
        }
    }

    /// <summary>오늘 카운터 수동 초기화(설정 화면).</summary>
    public void ResetTodayCounter()
    {
        lock (_gate)
        {
            _usageDate = TodayLocal();
            _todayTotal = 0;
            _todayByEngine.Clear();
            SaveLocked();
        }
        Raise();
    }

    /// <summary>사용량 단계 — 무제한은 항상 Normal · 상한 도달(강제 ON) = Capped · 80% 이상 = Warn.</summary>
    public PaidCallUsageLevel UsageLevel
    {
        get
        {
            lock (_gate)
            {
                RollUsageLocked();
                return ComputeLevel(_todayTotal, _dailyLimit, _enforceCap);
            }
        }
    }

    /// <summary>작업실 필 문구 — <c>오늘 호출 12/100</c> · 무제한은 <c>오늘 호출 12/∞</c>.</summary>
    public string UsagePillLabel
    {
        get
        {
            lock (_gate)
            {
                RollUsageLocked();
                return FormatUsagePill(_todayTotal, _dailyLimit);
            }
        }
    }

    /// <summary>순수 포맷터(테스트 고정).</summary>
    public static string FormatUsagePill(int used, int limit)
        => "오늘 호출 " + used.ToString(CultureInfo.InvariantCulture) + "/" + (limit <= 0 ? "∞" : limit.ToString(CultureInfo.InvariantCulture));

    /// <summary>🩺 상태 스트립 문구 — <c>오늘 잔여 88/100회</c> · 무제한/강제 OFF 는 사용량만.</summary>
    public string RemainingPaidLabel
    {
        get
        {
            lock (_gate)
            {
                RollUsageLocked();
                return FormatRemainingPaid(_todayTotal, _dailyLimit, _enforceCap);
            }
        }
    }

    /// <summary>순수 포맷터(테스트 고정) — 상한 초과 카운트는 잔여 0 으로 바닥 처리.</summary>
    public static string FormatRemainingPaid(int used, int limit, bool enforce)
    {
        var u = Math.Max(0, used).ToString(CultureInfo.InvariantCulture);
        if (limit <= 0) return "오늘 " + u + "회 · 무제한";
        var l = limit.ToString(CultureInfo.InvariantCulture);
        if (!enforce) return "오늘 " + u + "/" + l + "회 · 상한 강제 OFF";
        return "오늘 잔여 " + Math.Max(0, limit - used).ToString(CultureInfo.InvariantCulture) + "/" + l + "회";
    }

    /// <summary>순수 단계 판정(테스트 고정).</summary>
    public static PaidCallUsageLevel ComputeLevel(int used, int limit, bool enforce)
    {
        if (limit <= 0) return PaidCallUsageLevel.Normal;
        if (used >= limit) return enforce ? PaidCallUsageLevel.Capped : PaidCallUsageLevel.Warn;
        return (long)used * 100 >= (long)limit * WarnPercent ? PaidCallUsageLevel.Warn : PaidCallUsageLevel.Normal;
    }

    /// <summary>차단 메시지(상한 · 사용량 · 해제 안내) — 숫자는 '회' 접미로 상태코드 토큰과 구분.</summary>
    public static string BuildBudgetBlockMessage(int used, int limit)
        => BudgetBlockPrefix + " — 오늘 " + used.ToString(CultureInfo.InvariantCulture) + "회 / 상한 " + limit.ToString(CultureInfo.InvariantCulture)
           + "회 · 자정(로컬)에 자동 초기화되며, 관리자 설정 › 영상(Wan) 에서 상한 조정 · 오늘 카운터 초기화가 가능합니다.";

    /// <summary>상한 차단 메시지 판정(분류기 · 재시도 정책이 가장 먼저 확인).</summary>
    public static bool IsBudgetBlockMessage(string? message)
        => !string.IsNullOrEmpty(message) && message.Contains(BudgetBlockPrefix, StringComparison.Ordinal);

    private bool IsCappedLocked() => _enforceCap && _dailyLimit > 0 && _todayTotal >= _dailyLimit;

    private string TodayLocal()
        => DateTimeOffset.FromUnixTimeMilliseconds(_clockMs()).ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>로컬 날짜가 바뀌었으면 카운터 0 으로 롤오버 + 영속(true = 롤오버 발생 · 호출부가 잠금 밖에서 방송).</summary>
    private bool RollUsageLocked()
    {
        var today = TodayLocal();
        if (string.Equals(_usageDate, today, StringComparison.Ordinal)) return false;
        var hadUsage = _todayTotal > 0 || _usageDate.Length > 0;
        _usageDate = today;
        _todayTotal = 0;
        _todayByEngine.Clear();
        if (hadUsage) SaveLocked();
        return hadUsage;
    }

    // ── 기록 ──

    /// <summary>정상 완료 1건(<paramref name="qcWarning"/>=true 면 렌더는 됐으나 QC 결함 — 성공률에서 제외).</summary>
    public void RecordSuccess(string? engineKey, TimeSpan latency, bool qcWarning = false)
        => Record(engineKey, qcWarning ? OutcomeQcWarn : OutcomeSuccess, latency);

    /// <summary>실패 1건 — 분류별 집계 + 할당량/불가는 감점 쿨다운 기점 기록.</summary>
    public void RecordFailure(string? engineKey, EngineFailureKind kind)
    {
        if (kind == EngineFailureKind.Budget) return;   // 💰 사용자 상한 차단은 엔진 결함이 아님 — 성공률 · 쿨다운 감점 금지
        Record(engineKey, kind switch
        {
            EngineFailureKind.Quota => OutcomeQuota,
            EngineFailureKind.Unavailable => OutcomeUnavailable,
            EngineFailureKind.RepeatQc => OutcomeRepeatQc,
            EngineFailureKind.Auth => OutcomeAuth,
            _ => OutcomeOther,
        }, TimeSpan.Zero);
    }

    private void Record(string? engineKey, byte outcome, TimeSpan latency)
    {
        var key = NormalizeKey(engineKey);
        if (key is null) return;
        lock (_gate)
        {
            if (!_stats.TryGetValue(key, out var s))
            {
                if (_stats.Count >= MaxEngines) return;
                s = new EngineStats();
                _stats[key] = s;
            }
            var ms = (int)Math.Clamp(latency.TotalMilliseconds, 0, MaxLatencyMs);
            s.Push(outcome, ms);
            if (outcome is OutcomeQuota or OutcomeUnavailable or OutcomeRepeatQc or OutcomeAuth)
            {
                s.LastFailure = outcome;
                s.LastFailureAtMs = _clockMs();
            }
            SaveLocked();
        }
        Raise();
    }

    // ── 조회 ──

    /// <summary>엔진 헬스 스냅샷(샘플 없음 = null).</summary>
    public EngineRollingHealth? Snapshot(string? engineKey)
    {
        var key = NormalizeKey(engineKey);
        if (key is null) return null;
        lock (_gate)
        {
            if (!_stats.TryGetValue(key, out var s) || s.Count == 0) return null;
            int ok = 0, warn = 0, fail = 0; long latSum = 0; int latN = 0;
            for (var i = 0; i < s.Count; i++)
            {
                var o = s.Outcomes[i];
                if (o == OutcomeSuccess) ok++;
                else if (o == OutcomeQcWarn) warn++;
                else fail++;
                if (o is OutcomeSuccess or OutcomeQcWarn && s.LatencyMs[i] > 0) { latSum += s.LatencyMs[i]; latN++; }
            }
            return new EngineRollingHealth(key, s.Count, ok, warn, fail, (double)ok / s.Count,
                latN == 0 ? 0 : latSum / 1000.0 / latN, ToKind(s.LastFailure), s.LastFailureAtMs);
        }
    }

    /// <summary>UI 필 문구 — <c>성공 96% · 평균 18s</c> · 샘플 없으면 null.</summary>
    public string? SummaryLabel(string? engineKey)
        => Snapshot(engineKey) is { } h ? FormatSummary(h) : null;

    /// <summary>순수 포맷터(테스트 고정) — 평균 지연이 없으면 성공률만.</summary>
    public static string FormatSummary(EngineRollingHealth h)
    {
        ArgumentNullException.ThrowIfNull(h);
        var pct = ((int)Math.Round(h.SuccessRate * 100, MidpointRounding.AwayFromZero)).ToString(CultureInfo.InvariantCulture);
        return h.AvgLatencySec > 0
            ? "성공 " + pct + "% · 평균 " + ((int)Math.Round(h.AvgLatencySec, MidpointRounding.AwayFromZero)).ToString(CultureInfo.InvariantCulture) + "s"
            : "성공 " + pct + "%";
    }

    /// <summary>
    /// 우회 점수 — 샘플 없음 0.5(중립) · 성공률 기반 · 쿨다운 내 할당량/불가/반복 QC 실패는 −1 감점(최후 후보) · 지연은 동점 분리(초당 0.001).
    /// </summary>
    public double Score(string? engineKey)
    {
        var h = Snapshot(engineKey);
        if (h is null) return 0.5;
        var score = h.SuccessRate - h.AvgLatencySec * 0.001;
        if (h.LastFailure is EngineFailureKind.Quota or EngineFailureKind.Unavailable or EngineFailureKind.RepeatQc or EngineFailureKind.Auth)
        {
            var age = _clockMs() - h.LastFailureAtMs;
            if (age >= 0 && age < (long)FailureCooldown.TotalMilliseconds) score -= 1.0;
        }
        return score;
    }

    // ── 우회 대상 선정 ──

    /// <summary>
    /// 보조 엔진 선정 — 실패 엔진 · 이미 시도한 엔진 · 미구성(<c>Enabled=false</c> = API 키/실행파일 없음) · Mock(명시 허용 없으면)은 제외,
    /// 남은 후보 중 <see cref="Score"/> 최고(동점은 등록 순서). 토글 OFF · 홉 상한 도달 · 후보 없음 = null.
    /// </summary>
    public IVideoGenerationEngine? SelectFallback(IReadOnlyList<IVideoGenerationEngine>? engines, string? failedKey,
        IReadOnlyCollection<string>? tried = null, bool allowMock = false)
    {
        if (engines is null || engines.Count == 0 || !AutoFallbackEnabled) return null;
        if (tried is not null && tried.Count > MaxFallbackHops) return null;   // 1차 + 최대 홉 소진
        IVideoGenerationEngine? best = null;
        var bestScore = double.NegativeInfinity;
        for (var i = 0; i < engines.Count; i++)
        {
            var e = engines[i];
            if (e is null) continue;
            string key; bool enabled;
            try { key = e.Key; enabled = e.Enabled; }
            catch (Exception ex) when (ex is not OutOfMemoryException) { Program.Log("EngineRouter.Probe", ex); continue; }
            if (string.IsNullOrWhiteSpace(key) || !enabled) continue;
            if (failedKey is not null && string.Equals(key, failedKey, StringComparison.OrdinalIgnoreCase)) continue;
            if (!allowMock && IsMockKey(key)) continue;
            if (Contains(tried, key)) continue;
            if (!HasPaidBudget(key)) continue;   // 💰 상한 도달 — 다른 유료 엔진으로 우회해 예산을 우회 소진하지 않음(로컬/무료만 후보)
            var sc = Score(key);
            if (sc > bestScore) { best = e; bestScore = sc; }
        }
        return best;
    }

    /// <summary>우회 대상 실패 분류인지(할당량 · 서비스 불가 · QC 반복 결함). 인증 오류는 사용자 조치가 필요하므로 숨기지 않는다.</summary>
    public static bool ShouldFallback(EngineFailureKind kind)
        => kind is EngineFailureKind.Quota or EngineFailureKind.Unavailable or EngineFailureKind.RepeatQc;

    /// <summary>Mock/시뮬레이션 엔진 키 판정.</summary>
    public static bool IsMockKey(string? key)
        => !string.IsNullOrEmpty(key) && (key.Contains("Mock", StringComparison.OrdinalIgnoreCase) || key.Contains("Simul", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// 실패 메시지 분류 — 할당량(Arrearage/quota/할당량/FreeTier/429 소진) · 불가(503/502/오프라인/회로 차단/시간 초과/미구성) · 인증(401/InvalidApiKey) · 기타.
    /// 할당량을 인증보다 먼저 본다(DashScope 할당량 응답에 'API 키' 문구가 섞일 수 있음).
    /// </summary>
    public static EngineFailureKind Classify(string? message)
    {
        if (string.IsNullOrWhiteSpace(message)) return EngineFailureKind.Other;
        if (IsBudgetBlockMessage(message)) return EngineFailureKind.Budget;   // 💰 가장 먼저 — 사용자 상한 차단을 할당량으로 오인해 우회하지 않도록
        var m = message;
        if (Has(m, "Arrearage") || Has(m, "quota") || m.Contains("할당량", StringComparison.Ordinal) || Has(m, "FreeTier")
            || TransientRetryPolicy.HasStatusToken(m, "429") || Has(m, "Too Many Requests") || Has(m, "throttl") || Has(m, "rate limit")
            || m.Contains("속도 제한", StringComparison.Ordinal) || m.Contains("소진", StringComparison.Ordinal))
            return EngineFailureKind.Quota;
        if (Has(m, "InvalidApiKey") || TransientRetryPolicy.HasStatusToken(m, "401") || Has(m, "Unauthorized") || Has(m, "AccessDenied")
            || m.Contains("인증 실패", StringComparison.Ordinal))
            return EngineFailureKind.Auth;
        if (TransientRetryPolicy.HasStatusToken(m, "503") || TransientRetryPolicy.HasStatusToken(m, "502") || TransientRetryPolicy.HasStatusToken(m, "504")
            || Has(m, "Unavailable") || Has(m, "Bad Gateway") || Has(m, "offline") || m.Contains("오프라인", StringComparison.Ordinal)
            || m.StartsWith(ProviderCircuitBreaker.OpenMessagePrefix, StringComparison.Ordinal) || m.Contains("회로 차단", StringComparison.Ordinal)
            || Has(m, "timed out") || Has(m, "timeout") || m.Contains("시간 초과", StringComparison.Ordinal)
            || m.Contains("구성되지 않았", StringComparison.Ordinal) || m.Contains("미구성", StringComparison.Ordinal)
            || m.Contains("연결할 수 없", StringComparison.Ordinal) || Has(m, "connection refused"))
            return EngineFailureKind.Unavailable;
        return EngineFailureKind.Other;
    }

    /// <summary>우회 안내 문구(배지 + 대상 표시 이름 + 사유).</summary>
    public static string BuildFallbackNotice(string? displayName, EngineFailureKind reason)
        => FallbackBadge + " → " + (string.IsNullOrWhiteSpace(displayName) ? "보조 엔진" : displayName.Trim()) + " (" + ReasonKo(reason) + ")";

    public static string ReasonKo(EngineFailureKind k) => k switch
    {
        EngineFailureKind.Quota => "1차 엔진 할당량/속도 제한",
        EngineFailureKind.Unavailable => "1차 엔진 서비스 불가",
        EngineFailureKind.RepeatQc => "1차 엔진 QC 반복 결함",
        EngineFailureKind.Auth => "1차 엔진 인증 실패",
        EngineFailureKind.Budget => "일일 유료 호출 상한 도달",
        _ => "1차 엔진 실패",
    };

    /// <summary>시도 엔진 목록 직렬화(메타 저장용 · 쉼표 구분) ↔ 역직렬화.</summary>
    public static string JoinTried(IReadOnlyCollection<string> tried) => string.Join(",", tried);

    public static List<string> ParseTried(string? csv)
    {
        var list = new List<string>();
        if (string.IsNullOrWhiteSpace(csv)) return list;
        foreach (var part in csv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            if (part.Length <= MaxKeyLength && !Contains(list, part)) list.Add(part);
        return list;
    }

    // ── 내부 ──

    private static bool Has(string s, string token) => s.Contains(token, StringComparison.OrdinalIgnoreCase);

    private static bool Contains(IReadOnlyCollection<string>? set, string key)
    {
        if (set is null) return false;
        foreach (var s in set) if (string.Equals(s, key, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private static string? NormalizeKey(string? key)
    {
        var k = (key ?? "").Trim();
        if (k.Length == 0) return null;
        return k.Length > MaxKeyLength ? k[..MaxKeyLength] : k;
    }

    private static EngineFailureKind ToKind(byte o) => o switch
    {
        OutcomeQuota => EngineFailureKind.Quota,
        OutcomeUnavailable => EngineFailureKind.Unavailable,
        OutcomeRepeatQc => EngineFailureKind.RepeatQc,
        OutcomeAuth => EngineFailureKind.Auth,
        OutcomeOther => EngineFailureKind.Other,
        _ => EngineFailureKind.None,
    };

    private void Raise()
    {
        try { OnChange?.Invoke(); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { Program.Log("EngineRouter.OnChange", ex); }
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(_path)) return;
            var dto = JsonSerializer.Deserialize<HealthFile>(File.ReadAllText(_path));
            if (dto is null) return;
            _autoFallback = dto.AutoFallback;
            _dailyLimit = NormalizeLimit(dto.DailyLimit);
            _enforceCap = dto.EnforceDailyCap;
            _usageDate = dto.UsageDate is { Length: 10 } ud ? ud : "";
            _todayTotal = Math.Max(0, dto.UsageTotal);
            if (dto.Usage is not null)
                foreach (var kv in dto.Usage)
                {
                    if (_todayByEngine.Count >= MaxEngines) break;
                    if (NormalizeKey(kv.Key) is { } uk && kv.Value > 0 && !_todayByEngine.ContainsKey(uk)) _todayByEngine[uk] = kv.Value;
                }
            if (dto.Engines is null) return;
            foreach (var kv in dto.Engines)
            {
                if (_stats.Count >= MaxEngines) break;
                var key = NormalizeKey(kv.Key);
                if (key is null || kv.Value is null || _stats.ContainsKey(key)) continue;
                var s = new EngineStats { LastFailure = kv.Value.LastFailure <= OutcomeAuth ? kv.Value.LastFailure : OutcomeOther, LastFailureAtMs = kv.Value.LastFailureAtMs };
                var o = kv.Value.Outcomes ?? Array.Empty<byte>();
                var l = kv.Value.LatencyMs ?? Array.Empty<int>();
                var start = Math.Max(0, o.Length - WindowSize);   // 유계 — 오래된 샘플부터 버림
                for (var i = start; i < o.Length; i++)
                    s.Push(o[i] <= OutcomeAuth ? o[i] : OutcomeOther, i < l.Length ? Math.Clamp(l[i], 0, MaxLatencyMs) : 0);
                _stats[key] = s;
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            Program.Log("EngineRouter.Load", ex);   // 손상 — 빈 상태로 시작(다음 기록이 원자적으로 덮어씀)
            _stats.Clear();
            _autoFallback = true;
            _dailyLimit = DefaultDailyPaidCallLimit;   // 손상 시 보호 기본값(상한 ON · 100) — 무제한으로 풀리지 않음
            _enforceCap = true;
            _usageDate = "";
            _todayTotal = 0;
            _todayByEngine.Clear();
        }
    }

    private void SaveLocked()
    {
        try
        {
            var dto = new HealthFile
            {
                AutoFallback = _autoFallback, Engines = new Dictionary<string, EngineDto>(_stats.Count, StringComparer.Ordinal),
                DailyLimit = _dailyLimit, EnforceDailyCap = _enforceCap, UsageDate = _usageDate, UsageTotal = _todayTotal,
                Usage = new Dictionary<string, int>(_todayByEngine, StringComparer.Ordinal),
            };
            foreach (var kv in _stats)
            {
                var s = kv.Value;
                var o = new byte[s.Count]; var l = new int[s.Count];
                for (var i = 0; i < s.Count; i++) { o[i] = s.Outcomes[i]; l[i] = s.LatencyMs[i]; }
                dto.Engines[kv.Key] = new EngineDto { Outcomes = o, LatencyMs = l, LastFailure = s.LastFailure, LastFailureAtMs = s.LastFailureAtMs };
            }
            var dir = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var tmp = _path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(dto));
            File.Move(tmp, _path, overwrite: true);   // 원자적 교체 — 쓰는 중 종료돼도 기존 파일 보존
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            Program.Log("EngineRouter.Save", ex);
        }
    }

    /// <summary>시간순(오래된 → 최신) 고정 크기 링 — 꽉 차면 앞쪽을 밀어낸다(최대 40개라 시프트 비용 무시 가능).</summary>
    private sealed class EngineStats
    {
        public readonly byte[] Outcomes = new byte[WindowSize];
        public readonly int[] LatencyMs = new int[WindowSize];
        public int Count;
        public byte LastFailure = OutcomeSuccess;
        public long LastFailureAtMs;

        public void Push(byte outcome, int latencyMs)
        {
            if (Count == WindowSize)
            {
                Array.Copy(Outcomes, 1, Outcomes, 0, WindowSize - 1);
                Array.Copy(LatencyMs, 1, LatencyMs, 0, WindowSize - 1);
                Count--;
            }
            Outcomes[Count] = outcome;
            LatencyMs[Count] = latencyMs;
            Count++;
        }
    }

    private sealed class HealthFile
    {
        [JsonPropertyName("autoFallback")] public bool AutoFallback { get; set; } = true;
        [JsonPropertyName("engines")] public Dictionary<string, EngineDto>? Engines { get; set; }
        [JsonPropertyName("dailyLimit")] public int DailyLimit { get; set; } = DefaultDailyPaidCallLimit;
        [JsonPropertyName("enforceDailyCap")] public bool EnforceDailyCap { get; set; } = true;
        [JsonPropertyName("usageDate")] public string? UsageDate { get; set; }
        [JsonPropertyName("usageTotal")] public int UsageTotal { get; set; }
        [JsonPropertyName("usage")] public Dictionary<string, int>? Usage { get; set; }
    }

    private sealed class EngineDto
    {
        [JsonPropertyName("o")] public byte[]? Outcomes { get; set; }
        [JsonPropertyName("ms")] public int[]? LatencyMs { get; set; }
        [JsonPropertyName("lastFailure")] public byte LastFailure { get; set; }
        [JsonPropertyName("lastFailureAtMs")] public long LastFailureAtMs { get; set; }
    }
}

/// <summary>🩺 시스템·도구 상태 점검 결과(불변 스냅숏 · UI 스레드는 이 값만 읽는다).</summary>
public sealed record SystemHealthSnapshot(string DriveName, long? FreeBytes, bool FfmpegFound, bool YtDlpFound, DateTimeOffset CheckedAt)
{
    /// <summary>여유 공간 부족(&lt; 5 GB) — 측정 불가(null)는 경고로 보지 않는다.</summary>
    public bool LowDisk => FreeBytes is long b && b < SystemHealthProbe.LowDiskBytes;
}

/// <summary>
/// [PromptFlowStudio] 🩺 설정 화면 상태 스트립용 환경 점검 — 출력 드라이브 여유 · FFmpeg · yt-dlp 감지. 순수 BCL · 모바일 공유 안전.
///   ⚠ PATH 순회 · 드라이브 조회는 느릴 수 있어 호출부가 백그라운드(<c>Task.Run</c>)에서 실행하고 결과만 캐시한다. 모든 프로브 예외는 격리(미감지/측정 불가).
/// </summary>
public static class SystemHealthProbe
{
    public const string StripTitle = "🩺 시스템·도구 상태 점검";
    public const string RefreshLabel = "🔄 지금 다시 점검";
    public const long LowDiskBytes = 5L * 1024 * 1024 * 1024;
    private const double BytesPerGb = 1024d * 1024 * 1024;

    /// <summary>출력 루트 — 렌더 산출물 · 리믹스 키프레임이 쌓이는 %LocalAppData%\PromptFlowStudio.</summary>
    public static string DefaultOutputRoot => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PromptFlowStudio");

    /// <param name="outputRoot">여유 공간을 잴 경로(null = <see cref="DefaultOutputRoot"/>).</param>
    /// <param name="resolveFfmpeg">ffmpeg 경로 해결(테스트 주입 · null = <see cref="FfmpegLocator"/>).</param>
    /// <param name="resolveYtDlp">yt-dlp 경로 해결(테스트 주입 · null = <see cref="PromptFlowStudio.Services.Engines.CliPathResolver"/>).</param>
    /// <param name="freeBytes">루트 → 여유 바이트(테스트 주입 · null = <see cref="DriveInfo"/>).</param>
    public static SystemHealthSnapshot Probe(string? outputRoot = null, Func<string?>? resolveFfmpeg = null, Func<string?>? resolveYtDlp = null,
        Func<string, long?>? freeBytes = null, DateTimeOffset? now = null)
    {
        var root = string.IsNullOrWhiteSpace(outputRoot) ? DefaultOutputRoot : outputRoot;
        string drive;
        try { drive = Path.GetPathRoot(Path.GetFullPath(root)) ?? ""; }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException or System.Security.SecurityException) { drive = ""; }
        long? free = null;
        if (drive.Length > 0)
        {
            try { free = (freeBytes ?? DefaultFreeBytes)(drive); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { free = null; }
        }
        var ff = Found(resolveFfmpeg ?? (() => FfmpegLocator.Locate().Path));
        var yt = Found(resolveYtDlp ?? (() => PromptFlowStudio.Services.Engines.CliPathResolver.GetExecutablePath("yt-dlp", OperatingSystem.IsWindows() ? "yt-dlp.exe" : "yt-dlp")));
        var name = drive.TrimEnd('\\', '/');   // "C:\" → "C:" · 유닉스 "/" 는 그대로
        return new SystemHealthSnapshot(name.Length > 0 ? name : drive, free, ff, yt, now ?? DateTimeOffset.Now);
    }

    /// <summary><c>여유 48.2 GB</c> · 측정 불가는 <c>여유 공간 확인 불가</c>.</summary>
    public static string FormatFreeSpace(long? bytes)
        => bytes is long b && b >= 0 ? "여유 " + (b / BytesPerGb).ToString("0.0", CultureInfo.InvariantCulture) + " GB" : "여유 공간 확인 불가";

    public static string FfmpegLabel(bool found) => found ? "감지됨" : "미설치";
    public static string YtDlpLabel(bool found) => found ? "감지됨" : "미설치 — 썸네일 폴백 활성";

    private static long? DefaultFreeBytes(string driveRoot)
    {
        var d = new DriveInfo(driveRoot);
        return d.IsReady ? d.AvailableFreeSpace : null;
    }

    private static bool Found(Func<string?> resolve)
    {
        try { return !string.IsNullOrEmpty(resolve()); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return false; }
    }
}
