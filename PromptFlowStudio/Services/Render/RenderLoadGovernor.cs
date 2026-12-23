using System.Diagnostics;
#if WINDOWS
using System.Runtime.InteropServices;
#endif

namespace PromptFlowStudio.Services.Render;

/// <summary>
/// 🧯 렌더 직전 시스템 부하 표본 — <see cref="CpuBusyPct"/> = 렌더 시작 전 구간의 전체 CPU 사용률(0~100 · 모르면 음수) ·
/// <see cref="AvailablePhysicalBytes"/> = 지금 비어 있는 물리 메모리(모르면 음수).
/// </summary>
public readonly record struct RenderLoadSample(double CpuBusyPct, long AvailablePhysicalBytes)
{
    /// <summary>부하를 모름 — 가드는 아무것도 줄이지 않는다.</summary>
    public static readonly RenderLoadSample Unknown = new(-1, -1);
}

/// <summary>
/// 🧯 29차 — 포토 스토리 컷 렌더 부하 가드(Pure BCL · OS API 는 <c>#if WINDOWS</c> + 스텁).
///   ▸ CPU: 다른 프로그램이 코어를 이미 쓰고 있으면(렌더 시작 전 구간 평균 85% 이상) 컷 동시 실행 수를 3/4, 95% 이상이면 5/8 로 줄인다(하한 2).
///     우리 ffmpeg 가 올린 부하를 다시 세지 않도록 표본 구간은 '직전 편집 ~ 렌더 시작' 이고, 렌더가 끝나면 구간을 새로 연다(<see cref="ResetCpuWindow"/>).
///   ▸ 메모리: 비어 있는 물리 메모리 ÷ 컷당 예산(본 렌더 1GB · 프리뷰 256MB)을 동시 실행 상한으로 삼고(하한 1),
///     렌더 도중에도 새 컷을 띄우기 직전에 다시 확인해 부족하면 진행 중인 컷이 끝나기를 기다린다(<see cref="MemoryAllowsAnotherCut"/>).
/// 감속 폭은 경험값 — 부하 조건 ABBA 실측 전이므로 <see cref="PhotoStoryService.CutRenderLimit"/> 로 고정하면 가드를 통째로 건너뛴다(벤치 A/B).
/// </summary>
public static class RenderLoadGovernor
{
    /// <summary>이 이상이면 '바쁨'(동시 실행 3/4) · '포화'(5/8).</summary>
    public const double CpuBusyThresholdPct = 85, CpuSaturatedThresholdPct = 95;
    /// <summary>새 컷 1개를 띄우려면 비어 있어야 하는 물리 메모리 — 본 렌더(실측 컷 ffmpeg 최대 RSS ≈0.7GB + 여유) · 프리뷰(480p).</summary>
    public const long MasterCutFreeBytes = 1L << 30, PreviewCutFreeBytes = 256L << 20;
    /// <summary>CPU 표본 구간 하한 · 상한(초) — 너무 짧으면 잡음, 너무 길면 지금 부하가 아니다.</summary>
    public const double MinCpuWindowSec = 0.25, MaxCpuWindowSec = 120;
    /// <summary>구간이 짧아 새로 못 잴 때 직전 값을 믿는 시간(초).</summary>
    public const double MaxLastValueAgeSec = 120;
    /// <summary>메모리 부족 대기 — 확인 간격 · 컷 1개가 기다리는 최대 횟수(= 15초 · 그 뒤에는 그대로 진행: 멈춤 방지).</summary>
    public static readonly TimeSpan MemoryHoldPoll = TimeSpan.FromMilliseconds(200);
    public const int MemoryHoldMaxPolls = 75;

    /// <summary>
    /// 컷 동시 실행 상한 조절(순수 계산) — <paramref name="baseLimit"/>(코어 · 총 메모리 기준)에서 CPU · 빈 메모리에 따라 줄이기만 한다.
    /// 부하를 모르는 항목(음수)은 건드리지 않는다. 결과는 1 이상 <paramref name="baseLimit"/> 이하.
    /// </summary>
    public static int ThrottleCutLimit(int baseLimit, RenderLoadSample load, bool fastPreview)
    {
        if (baseLimit <= 1) return 1;
        var c = baseLimit;
        if (load.CpuBusyPct >= CpuSaturatedThresholdPct) c = Math.Max(2, c - c * 3 / 8);
        else if (load.CpuBusyPct >= CpuBusyThresholdPct) c = Math.Max(2, c - c / 4);
        if (load.AvailablePhysicalBytes >= 0)
            c = (int)Math.Min(c, Math.Max(1, load.AvailablePhysicalBytes / (fastPreview ? PreviewCutFreeBytes : MasterCutFreeBytes)));
        return Math.Clamp(c, 1, baseLimit);
    }

    /// <summary>새 컷을 지금 띄워도 되는가(순수 계산) — 빈 메모리를 모르면(음수) 허용.</summary>
    public static bool MemoryAllowsAnotherCut(long availablePhysicalBytes, bool fastPreview)
        => availablePhysicalBytes < 0 || availablePhysicalBytes >= (fastPreview ? PreviewCutFreeBytes : MasterCutFreeBytes);

    /// <summary>
    /// 누적 CPU 시각 두 벌 → 사용률(%)(순수 계산). <c>kernel</c> 은 유휴 시간을 포함한다(Windows <c>GetSystemTimes</c> 의미).
    /// 구간이 비었거나 역행하면 음수(모름).
    /// </summary>
    public static double BusyPct(long idle0, long kernel0, long user0, long idle1, long kernel1, long user1)
    {
        long total = (kernel1 - kernel0) + (user1 - user0), idle = idle1 - idle0;
        if (total <= 0 || idle < 0) return -1;
        return Math.Clamp((total - idle) * 100.0 / total, 0, 100);
    }

    private static readonly object s_gate = new();
    private static bool s_hasWindow;
    private static long s_windowStart, s_idle, s_kernel, s_user;
    private static double s_lastPct = -1;
    private static long s_lastAt;

    /// <summary>
    /// 지금 부하 표본 — CPU 는 '직전 호출 ~ 지금' 구간 평균(구간이 <see cref="MinCpuWindowSec"/> 미만이면 직전 값 · 상한 초과 · 첫 호출이면 모름),
    /// 메모리는 즉시값. 구간을 쟀으면 새 구간을 연다. 예외를 던지지 않는다.
    /// </summary>
    public static RenderLoadSample Sample()
    {
        var pct = -1.0;
        lock (s_gate)
        {
            if (TryReadCpuTimes(out var idle, out var kernel, out var user))
            {
                var now = Stopwatch.GetTimestamp();
                var window = s_hasWindow ? Stopwatch.GetElapsedTime(s_windowStart, now).TotalSeconds : -1;
                if (window >= MinCpuWindowSec && window <= MaxCpuWindowSec)
                {
                    var measured = BusyPct(s_idle, s_kernel, s_user, idle, kernel, user);
                    if (measured >= 0) { s_lastPct = measured; s_lastAt = now; }
                }
                if (window < 0 || window >= MinCpuWindowSec)
                {
                    s_hasWindow = true;
                    s_windowStart = now;
                    s_idle = idle; s_kernel = kernel; s_user = user;
                }
                if (s_lastPct >= 0 && Stopwatch.GetElapsedTime(s_lastAt, now).TotalSeconds <= MaxLastValueAgeSec) pct = s_lastPct;
            }
        }
        return new RenderLoadSample(pct, AvailablePhysicalBytes());
    }

    /// <summary>CPU 표본 구간을 지금부터 다시 연다(값은 계산하지 않음) — 렌더가 끝난 직후: 우리 ffmpeg 부하가 다음 표본에 섞이지 않게.</summary>
    public static void ResetCpuWindow()
    {
        lock (s_gate)
        {
            if (!TryReadCpuTimes(out var idle, out var kernel, out var user)) { s_hasWindow = false; return; }
            s_hasWindow = true;
            s_windowStart = Stopwatch.GetTimestamp();
            s_idle = idle; s_kernel = kernel; s_user = user;
        }
    }

#if WINDOWS
    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        public uint Length, MemoryLoad;
        public ulong TotalPhys, AvailPhys, TotalPageFile, AvailPageFile, TotalVirtual, AvailVirtual, AvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemTimes(out long idleTime, out long kernelTime, out long userTime);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx buffer);

    private static bool TryReadCpuTimes(out long idle, out long kernel, out long user)
    {
        try { return GetSystemTimes(out idle, out kernel, out user); }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { idle = kernel = user = 0; return false; }
    }

    /// <summary>지금 비어 있는 물리 메모리(바이트) — 조회 실패 = 음수(모름).</summary>
    public static long AvailablePhysicalBytes()
    {
        try
        {
            var m = new MemoryStatusEx { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
            return GlobalMemoryStatusEx(ref m) ? (long)Math.Min(m.AvailPhys, long.MaxValue) : -1;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { return -1; }
    }
#else
    private static bool TryReadCpuTimes(out long idle, out long kernel, out long user) { idle = kernel = user = 0; return false; }

    /// <summary>지금 비어 있는 물리 메모리(바이트) — 이 플랫폼은 조회 수단 없음 = 음수(모름 · 가드 끔).</summary>
    public static long AvailablePhysicalBytes() => -1;
#endif
}
