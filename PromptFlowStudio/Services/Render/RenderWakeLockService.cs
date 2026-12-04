#if WINDOWS
using System.Runtime.InteropServices;
#endif

namespace PromptFlowStudio.Services.Render;

/// <summary>
/// [PromptFlowStudio] ☕ 렌더 중 Windows 절전/화면 끄기 방지 — <c>SetThreadExecutionState(ES_CONTINUOUS | ES_SYSTEM_REQUIRED | ES_DISPLAY_REQUIRED)</c> 래퍼.
///   ▸ 참조 카운트: 3컷 배치(동시/연속 컷)나 단일 컷이 겹쳐도 첫 획득 시 1회 설정 · 마지막 해제 시 <c>ES_CONTINUOUS</c> 단독으로 복원.
///   ▸ 실행 상태는 '호출 스레드'에 귀속되므로(async 연속은 스레드가 바뀜) 전용 백그라운드 스레드 1개가 설정/복원을 모두 수행한다.
///   ▸ 해제는 <see cref="IDisposable"/> 임대(중복 Dispose 안전) — 완료·취소·예외 경로 모두 <c>using</c> 로 보장.
///   ▸ 비-Windows: 스텁(no-op). 설정 실패는 격리(렌더 계속).
/// </summary>
public sealed class RenderWakeLockService : IDisposable
{
    public const uint EsContinuous = 0x80000000, EsSystemRequired = 0x00000001, EsDisplayRequired = 0x00000002;
    /// <summary>렌더 중 유지 플래그.</summary>
    public const uint HoldFlags = EsContinuous | EsSystemRequired | EsDisplayRequired;
    /// <summary>해제(기본 전원 정책 복원) 플래그.</summary>
    public const uint ReleaseFlags = EsContinuous;

    /// <summary>실행 상태 설정기(테스트 주입) — 반환 0 = 실패.</summary>
    public delegate uint ExecutionStateSetter(uint flags);

    private readonly ExecutionStateSetter _set;
    private readonly bool _dedicatedThread;
    private readonly object _gate = new();
    private readonly AutoResetEvent _signal = new(false);
    private Thread? _thread;
    private int _count, _applyCount;
    private bool _applied, _disposed;
    private uint _lastFlags;

    /// <summary>유지 상태 변경(true = 절전 방지 중) — UI/HUD 표시용. 구독자 예외 격리.</summary>
    public event Action<bool>? HeldChanged;

    public RenderWakeLockService() : this(null, dedicatedThread: true) { }

    /// <param name="setter">null 이면 OS 기본(Windows P/Invoke · 그 외 no-op).</param>
    /// <param name="dedicatedThread">false = 호출 스레드에서 즉시 적용(테스트용 동기 모드).</param>
    public RenderWakeLockService(ExecutionStateSetter? setter, bool dedicatedThread)
    {
        _set = setter ?? DefaultSetter;
        _dedicatedThread = dedicatedThread;
    }

    /// <summary>활성 임대 수.</summary>
    public int ActiveCount => Volatile.Read(ref _count);
    /// <summary>OS 에 유지 플래그가 적용된 상태인지.</summary>
    public bool IsHeld { get { lock (_gate) return _applied; } }
    /// <summary>실제 설정기 호출 횟수(유지/복원 전이마다 1회).</summary>
    public int ApplyCount => Volatile.Read(ref _applyCount);
    /// <summary>마지막으로 적용한 플래그.</summary>
    public uint LastFlags { get { lock (_gate) return _lastFlags; } }

    /// <summary>절전 방지 임대 — Dispose 시 반납. 폐기된 서비스는 무동작 임대 반환.</summary>
    public IDisposable Acquire()
    {
        lock (_gate)
        {
            if (_disposed) return NoopLease.Instance;
            _count++;
            if (_count == 1) RequestApplyLocked();
        }
        return new Lease(this);
    }

    private void Release()
    {
        lock (_gate)
        {
            if (_count == 0) return;
            _count--;
            if (_count == 0 && !_disposed) RequestApplyLocked();
        }
    }

    private void RequestApplyLocked()
    {
        if (!_dedicatedThread) { ApplyLocked(); return; }
        if (_thread is null)
        {
            _thread = new Thread(Loop) { IsBackground = true, Name = "PFS.RenderWakeLock" };
            _thread.Start();
        }
        _signal.Set();
    }

    private void Loop()
    {
        while (true)
        {
            _signal.WaitOne();
            lock (_gate)
            {
                ApplyLocked();
                if (_disposed) return;   // 복원 적용 후 종료(스레드 종료 시 OS 도 상태 해제)
            }
        }
    }

    private void ApplyLocked()
    {
        var want = _count > 0 && !_disposed;
        if (want == _applied) return;
        var flags = want ? HoldFlags : ReleaseFlags;
        try { _set(flags); }
        catch (Exception ex) { Program.Log("RenderWakeLock.Set", ex); }
        _applied = want;
        _lastFlags = flags;
        _applyCount++;
        var h = HeldChanged;
        if (h is null) return;
        try { h(want); }
        catch (Exception ex) { Program.Log("RenderWakeLock.HeldChanged", ex); }
    }

    public void Dispose()
    {
        Thread? t;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _count = 0;
            t = _thread;
            if (t is null) ApplyLocked();   // 스레드 없음(동기 모드·미사용) — 즉시 복원
            else _signal.Set();
        }
        // 스레드가 끝난 경우에만 이벤트 폐기(대기 중인 스레드가 폐기된 핸들을 만나 백그라운드 예외로 죽는 일 방지)
        if (t is null || (t != Thread.CurrentThread && t.Join(TimeSpan.FromSeconds(2)))) _signal.Dispose();
    }

    private sealed class Lease(RenderWakeLockService owner) : IDisposable
    {
        private int _released;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0) owner.Release();
        }
    }

    private sealed class NoopLease : IDisposable
    {
        public static readonly NoopLease Instance = new();
        public void Dispose() { }
    }

#if WINDOWS
    private static uint DefaultSetter(uint flags) => NativeMethods.SetThreadExecutionState(flags);

    private static class NativeMethods
    {
        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern uint SetThreadExecutionState(uint esFlags);
    }
#else
    private static uint DefaultSetter(uint flags) => flags;   // 비-Windows 스텁
#endif
}
