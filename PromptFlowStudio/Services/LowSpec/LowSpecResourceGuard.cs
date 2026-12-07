using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime;
using System.Threading;

namespace PromptFlowStudio.Services.LowSpec;

/// <summary>
/// [PromptFlowStudio] 🪶 저사양 리소스 가드 — ComfyUI 가 GPU 를 쥐고 추론하는 동안 앱(WinForms + WebView2)이 CPU·RAM·VRAM 을 뺏지 않게 물러난다.
///   ▸ <see cref="Enter"/> ~ <c>Dispose</c> 구간(참조 계수 · 동시 컷은 한 번만 전환):
///       ① 앱 프로세스 우선순위 <see cref="ProcessPriorityClass.BelowNormal"/>(끝나면 원래 값 복원),
///       ② 등록된 해제 콜백 실행(<see cref="Register"/> — 미리보기 영상 정지 · WebView2 메모리 목표 Low 등),
///       ③ 관리 힙 1회 압축 회수(LOH 포함)로 커밋 메모리를 OS 에 반납.
///   ▸ 구간이 끝나면 복원 콜백 → 우선순위 복원 순으로 되돌린다. 모든 콜백·OS 호출 예외는 격리(렌더에 영향 0).
///   ▸ 우선순위 변경은 Windows 에서만 시도한다(모바일 링크 빌드는 콜백·GC 만 동작).
/// </summary>
public sealed class LowSpecResourceGuard
{
    /// <summary>앱 공용 인스턴스.</summary>
    public static LowSpecResourceGuard Shared { get; } = new() { Enabled = false };

    /// <summary>
    /// 가드 사용 여부 — 새 인스턴스는 true, 공용 인스턴스는 앱 시작에서만 켠다(테스트 프로세스의 우선순위·GC 를 건드리지 않게). false 면 <see cref="Enter"/> 는 아무 일도 하지 않는다.
    /// </summary>
    public bool Enabled { get; set; } = true;

    private readonly object _gate = new();
    private readonly List<Hook> _hooks = new(4);
    private readonly Func<ProcessPriorityClass?> _getPriority;
    private readonly Action<ProcessPriorityClass> _setPriority;
    private readonly Action _trimMemory;
    private int _active;
    private ProcessPriorityClass? _saved;
    private long _entered;

    private sealed record Hook(Action Release, Action? Restore);

    public LowSpecResourceGuard() : this(null, null, null) { }

    /// <param name="getPriority">현재 프로세스 우선순위 조회(테스트 주입 · null = 실제 프로세스, 비 Windows 는 null 반환).</param>
    /// <param name="setPriority">프로세스 우선순위 설정(테스트 주입).</param>
    /// <param name="trimMemory">메모리 회수(테스트 주입 · null = 관리 힙 압축 회수).</param>
    public LowSpecResourceGuard(Func<ProcessPriorityClass?>? getPriority, Action<ProcessPriorityClass>? setPriority, Action? trimMemory)
    {
        _getPriority = getPriority ?? DefaultGetPriority;
        _setPriority = setPriority ?? DefaultSetPriority;
        _trimMemory = trimMemory ?? DefaultTrim;
    }

    /// <summary>GPU 렌더 구간 진입/이탈 방송(true = 진입). 백그라운드 스레드에서 올 수 있다 — UI 는 <c>InvokeAsync</c> 로 받을 것.</summary>
    public event Action<bool>? RenderActiveChanged;

    /// <summary>지금 GPU 렌더 구간인지 · 겹쳐 있는 구간 수 · 누적 진입 횟수.</summary>
    public bool IsRenderActive => Volatile.Read(ref _active) > 0;
    public int ActiveRenders => Volatile.Read(ref _active);
    public long TotalEntered => Interlocked.Read(ref _entered);

    /// <summary>
    /// 렌더 구간 동안 내려놓을 리소스 등록 — <paramref name="release"/> 는 구간 진입 때, <paramref name="restore"/> 는 구간이 모두 끝났을 때 1회씩 호출.
    /// 반환값을 <c>Dispose</c> 하면 등록 해제. 이미 렌더 중에 등록하면 즉시 <paramref name="release"/> 가 불린다.
    /// </summary>
    public IDisposable Register(Action release, Action? restore = null)
    {
        ArgumentNullException.ThrowIfNull(release);
        var hook = new Hook(release, restore);
        bool activeNow;
        lock (_gate) { _hooks.Add(hook); activeNow = _active > 0; }
        if (activeNow) Safe(release, "LowSpecGuard.Release");
        return new Scope(() => { lock (_gate) _hooks.Remove(hook); });
    }

    /// <summary>GPU 렌더 구간 진입 — 반환값 <c>Dispose</c> 로 이탈(중복 Dispose 무해). 절대 throw 하지 않는다.</summary>
    public IDisposable Enter()
    {
        if (!Enabled) return new Scope(static () => { });
        Hook[]? hooks = null;
        lock (_gate)
        {
            Interlocked.Increment(ref _entered);
            if (++_active == 1)
            {
                hooks = _hooks.ToArray();
                try
                {
                    var cur = _getPriority();
                    // 이미 낮은 등급(BelowNormal/Idle)이면 건드리지 않는다
                    if (cur is ProcessPriorityClass.Normal or ProcessPriorityClass.AboveNormal or ProcessPriorityClass.High)
                    {
                        _setPriority(ProcessPriorityClass.BelowNormal);
                        _saved = cur;
                    }
                }
                catch (Exception ex) { Program.Log("LowSpecGuard.Priority", ex); }
            }
        }
        if (hooks is not null)
        {
            for (var i = 0; i < hooks.Length; i++) Safe(hooks[i].Release, "LowSpecGuard.Release");
            Safe(_trimMemory, "LowSpecGuard.Trim");
            Raise(true);
        }
        return new Scope(Exit);
    }

    private void Exit()
    {
        Hook[]? hooks = null;
        lock (_gate)
        {
            if (_active == 0) return;
            if (--_active == 0)
            {
                hooks = _hooks.ToArray();
                if (_saved is { } p)
                {
                    try { _setPriority(p); }
                    catch (Exception ex) { Program.Log("LowSpecGuard.Priority", ex); }
                    _saved = null;
                }
            }
        }
        if (hooks is null) return;
        for (var i = 0; i < hooks.Length; i++)
            if (hooks[i].Restore is { } restore) Safe(restore, "LowSpecGuard.Restore");
        Raise(false);
    }

    private void Raise(bool active)
    {
        var handlers = RenderActiveChanged;
        if (handlers is null) return;
        foreach (var d in handlers.GetInvocationList())
        {
            try { ((Action<bool>)d)(active); }
            catch (Exception ex) { Program.Log("LowSpecGuard.Event", ex); }
        }
    }

    private static void Safe(Action a, string tag)
    {
        try { a(); }
        catch (Exception ex) { Program.Log(tag, ex); }
    }

    private static ProcessPriorityClass? DefaultGetPriority()
    {
        if (!OperatingSystem.IsWindows()) return null;
        using var p = Process.GetCurrentProcess();
        return p.PriorityClass;
    }

    private static void DefaultSetPriority(ProcessPriorityClass value)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var p = Process.GetCurrentProcess();
        p.PriorityClass = value;
    }

    /// <summary>관리 힙 1회 압축 회수(LOH 포함) — 렌더 구간 진입 때만 불리므로 핫패스 아님.</summary>
    private static void DefaultTrim()
    {
        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
    }

    private sealed class Scope(Action onDispose) : IDisposable
    {
        private Action? _onDispose = onDispose;
        public void Dispose() => Interlocked.Exchange(ref _onDispose, null)?.Invoke();
    }
}
