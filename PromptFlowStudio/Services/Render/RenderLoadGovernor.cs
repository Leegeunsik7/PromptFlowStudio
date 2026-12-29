using System.Diagnostics;
#if WINDOWS
using System.Runtime.InteropServices;
#endif

namespace PromptFlowStudio.Services.Render;

/// <summary>
/// 🧯 렌더 직전 시스템 부하 표본 — <see cref="CpuBusyPct"/> = 렌더 시작 전 구간의 전체 CPU 사용률(0~100 · 모르면 음수) ·
/// <see cref="AvailablePhysicalBytes"/> = 지금 비어 있는 물리 메모리(모르면 음수) ·
/// <see cref="AvailableCommitBytes"/> = 🧯 53차 시스템 커밋 여유(커밋 한도 − 커밋 사용량 · 모르면 음수).
/// </summary>
public readonly record struct RenderLoadSample(double CpuBusyPct, long AvailablePhysicalBytes, long AvailableCommitBytes)
{
    /// <summary>커밋 여유를 모르는 표본(53차 이전 형태) — 커밋 가드는 아무것도 줄이지 않는다.</summary>
    public RenderLoadSample(double cpuBusyPct, long availablePhysicalBytes) : this(cpuBusyPct, availablePhysicalBytes, -1) { }

    /// <summary>부하를 모름 — 가드는 아무것도 줄이지 않는다.</summary>
    public static readonly RenderLoadSample Unknown = new(-1, -1, -1);
}

/// <summary>
/// 🧯 29차 — 포토 스토리 컷 렌더 부하 가드(Pure BCL · OS API 는 <c>#if WINDOWS</c> + 스텁).
///   ▸ CPU: 다른 프로그램이 코어를 이미 쓰고 있으면(렌더 시작 전 구간 평균 85% 이상) 컷 동시 실행 수를 3/4, 95% 이상이면 5/8 로 줄인다(하한 2).
///     우리 ffmpeg 가 올린 부하를 다시 세지 않도록 표본 구간은 '직전 편집 ~ 렌더 시작' 이고, 렌더가 끝나면 구간을 새로 연다(<see cref="ResetCpuWindow"/>).
///   ▸ 메모리: 비어 있는 물리 메모리 ÷ 컷당 예산(본 렌더 1GB · 프리뷰 256MB)을 동시 실행 상한으로 삼고(하한 1),
///     렌더 도중에도 새 컷을 띄우기 직전에 다시 확인해 부족하면 진행 중인 컷이 끝나기를 기다린다(<see cref="MemoryAllowsAnotherCut"/>).
///   ▸ 🧯 53차 커밋 여유: 물리 메모리가 넉넉해도 시스템 커밋 한도가 먼저 찬다(eval52: 시작 6초 만에 커밋 여유 4,989 → 656MB · eval53a: p1 컷 6개 동시 4,951 → 2,641 · p2 컷 5개 동시 3,930 → 1,110MB).
///     (커밋 여유 − <see cref="CommitReserveBytes"/>) ÷ 컷 커밋 예산(<see cref="CutCommitBytes"/>)도 상한으로 삼고(하한 1), 새 컷 진입 대기도 같은 기준으로 본다(<see cref="LoadAllowsAnotherCut"/>).
/// 감속 폭은 경험값 — 부하 조건 ABBA 실측 전이므로 <see cref="PhotoStoryService.CutRenderLimit"/> 로 고정하면 가드를 통째로 건너뛴다(벤치 A/B).
/// </summary>
public static class RenderLoadGovernor
{
    /// <summary>이 이상이면 '바쁨'(동시 실행 3/4) · '포화'(5/8).</summary>
    public const double CpuBusyThresholdPct = 85, CpuSaturatedThresholdPct = 95;
    /// <summary>새 컷 1개를 띄우려면 비어 있어야 하는 물리 메모리 — 본 렌더(실측 컷 ffmpeg 최대 RSS ≈0.7GB + 여유) · 프리뷰(480p).</summary>
    public const long MasterCutFreeBytes = 1L << 30, PreviewCutFreeBytes = 256L << 20;
    /// <summary>
    /// 🧯 31차 — ⚡ 고속 렌더(720p 연산 → 1080p 업스케일) 컷 1개 예산. 실측(다이내믹 CF 8컷 × 3초 · 컷 ffmpeg 단독 실행 최대 작업 집합):
    /// 고속 렌더 컷 407~430MB(2.5D 컷 430) · 1080p 직접 컷 487~532MB → 430MB × 1.5 ≈ 640MB. 종전에는 고속 렌더도 1GB 로 나눠 빈 메모리 3GB 에서 3컷(지금 4컷)이었다.
    /// </summary>
    public const long FastCutFreeBytes = 640L << 20;
    /// <summary>
    /// 🧯 53차 — ⚡ 고속 렌더 컷 ffmpeg 1개가 시스템 커밋에서 가져가는 양. 실측(eval53a · eval53b · 외관촬영 고속 컷 42개 · 프로세스 개인 커밋 최고치):
    /// 대부분 615~785MB · 휩 팬 컷 1개 1,125MB → 최고치를 64MB 단위로 올려 1,152MB(800MB 예산의 eval53b 는 p2 · r4 컷 3개 동시에 커밋 여유 2,301 · 2,227MB — 예비 2,048MB 직전).
    /// 같은 컷의 작업 집합(31차 407~430MB)보다 크다 — 물리 예산(<see cref="FastCutFreeBytes"/>)으로는 커밋을 못 막는다.
    /// </summary>
    public const long FastCutCommitBytes = 1152L << 20;
    /// <summary>
    /// 🧯 55차 — 1080p 직접 렌더(⚡ 고속 렌더 OFF · 본 렌더 Master 프로파일) 컷 ffmpeg 1개 커밋 예산. 53~54차는 커밋 실측 전이라 물리 예산(<see cref="MasterCutFreeBytes"/> 1,024MB)을 그대로 썼다.
    /// 55차 실측(외관촬영 p1/p2/p3 · 상한 1/0/0/4 · 컷 80개): 1080p 직접 컷 ffmpeg 개인 커밋 최고 1,092MB · 동시 컷 1개당 시스템 커밋 여유 하락 최대 1,141MB → 둘 다 1,024MB 초과 → 64MB 단위로 올려 1,152MB.
    /// 고속 예산(<see cref="FastCutCommitBytes"/>)과 값은 같지만 실측 근거가 달라 따로 둔다 · 물리 예산(<see cref="MasterCutFreeBytes"/>)은 그대로.
    /// </summary>
    public const long MasterCutCommitBytes = 1152L << 20;
    /// <summary>
    /// 🧯 53차 — 컷을 띄운 뒤에도 남겨 둘 시스템 커밋 여유 2GB(가드 밖 감시기 중단선 800MB 위에 1.2GB).
    /// 53차 근거: eval53a 컷 렌더 사이 다른 프로그램 몫만으로 표본 간 0.5~1GB 오르내림 + 합본 · 측정 ffmpeg(최고 1,116MB)이 컷 꼬리와 겹칠 수 있다는 가정.
    /// 🧯 56차 실측(pass55 원장): 합본 · 측정 ffmpeg 이 컷 꼬리와 겹친 경우 0건 · 외부 커밋 변동 최대 +436MB →
    /// 동시 컷 1개 창 하락이 컷 예산(<see cref="MasterCutCommitBytes"/> 1,152MB)을 넘은 몫(run0 L1 p3 1,273MB)은 외부 변동이며 이 예비분이 받는다 · 값 2GB · 컷 예산 1,152MB 유지.
    /// </summary>
    public const long CommitReserveBytes = 2L << 30;
    /// <summary>CPU 표본 구간 하한 · 상한(초) — 너무 짧으면 잡음, 너무 길면 지금 부하가 아니다.</summary>
    public const double MinCpuWindowSec = 0.25, MaxCpuWindowSec = 120;
    /// <summary>구간이 짧아 새로 못 잴 때 직전 값을 믿는 시간(초).</summary>
    public const double MaxLastValueAgeSec = 120;
    /// <summary>메모리 부족 대기 — 확인 간격 · 컷 1개가 기다리는 최대 횟수(= 15초 · 그 뒤에는 그대로 진행: 멈춤 방지 · 🧯 54차 빈 물리 메모리 부족만 — 커밋 여유 부족은 <see cref="HoldContinues"/>).</summary>
    public static readonly TimeSpan MemoryHoldPoll = TimeSpan.FromMilliseconds(200);
    public const int MemoryHoldMaxPolls = 75;

    /// <summary>
    /// 컷 동시 실행 상한 조절(순수 계산) — <paramref name="baseLimit"/>(코어 · 총 메모리 기준)에서 CPU · 빈 메모리에 따라 줄이기만 한다.
    /// 부하를 모르는 항목(음수)은 건드리지 않는다. 결과는 1 이상 <paramref name="baseLimit"/> 이하.
    /// </summary>
    public static int ThrottleCutLimit(int baseLimit, RenderLoadSample load, bool fastPreview)
        => ThrottleCutLimit(baseLimit, load, fastPreview ? PreviewCutFreeBytes : MasterCutFreeBytes);

    /// <summary>
    /// 🧯 31차 — <see cref="ThrottleCutLimit(int, RenderLoadSample, bool)"/> 의 컷당 메모리 예산 지정형(<see cref="CutFreeBytes"/>).
    /// ⚡ 고속 렌더(720p 연산)는 1080p 직접 렌더보다 컷 ffmpeg 가 작아, 같은 빈 메모리에서 1GB 예산으로 나누면 동시 실행을 필요 이상 깎는다.
    /// </summary>
    public static int ThrottleCutLimit(int baseLimit, RenderLoadSample load, long cutFreeBytes)
        => ThrottleCutLimit(baseLimit, load, cutFreeBytes, cutFreeBytes);

    /// <summary>
    /// 🧯 53차 — 커밋 예산 지정형: CPU · 빈 물리 메모리에 더해 커밋 여유(<see cref="CommitCutCap"/>)로도 줄인다. 커밋 여유를 모르면(음수) 종전과 같다.
    /// </summary>
    public static int ThrottleCutLimit(int baseLimit, RenderLoadSample load, long cutFreeBytes, long cutCommitBytes)
    {
        if (baseLimit <= 1) return 1;
        var c = baseLimit;
        if (load.CpuBusyPct >= CpuSaturatedThresholdPct) c = Math.Max(2, c - c * 3 / 8);
        else if (load.CpuBusyPct >= CpuBusyThresholdPct) c = Math.Max(2, c - c / 4);
        if (load.AvailablePhysicalBytes >= 0)
            c = (int)Math.Min(c, Math.Max(1, load.AvailablePhysicalBytes / Math.Max(1, cutFreeBytes)));
        c = Math.Min(c, CommitCutCap(load.AvailableCommitBytes, cutCommitBytes));
        return Math.Clamp(c, 1, baseLimit);
    }

    /// <summary>
    /// 🧯 53차 — 커밋 여유로 동시에 띄울 수 있는 컷 수(순수 계산): (여유 − <see cref="CommitReserveBytes"/>) ÷ 컷 커밋 예산, 하한 1(멈추지 않음).
    /// 여유를 모르면(음수) <see cref="int.MaxValue"/>(제한 없음).
    /// </summary>
    public static int CommitCutCap(long availableCommitBytes, long cutCommitBytes)
        => availableCommitBytes < 0 ? int.MaxValue
            : (int)Math.Clamp((availableCommitBytes - CommitReserveBytes) / Math.Max(1, cutCommitBytes), 1, int.MaxValue);

    /// <summary>🧯 53차 — 커밋 여유가 컷 1개를 더 받아도 예비분이 남는가(순수 계산) — 여유를 모르면(음수) 허용.</summary>
    public static bool CommitAllowsAnotherCut(long availableCommitBytes, long cutCommitBytes)
        => availableCommitBytes < 0 || availableCommitBytes - CommitReserveBytes >= cutCommitBytes;

    /// <summary>🧯 53차 — 새 컷 진입 판정: 빈 물리 메모리(<see cref="MemoryAllowsAnotherCut(long, long)"/>)와 커밋 여유(<see cref="CommitAllowsAnotherCut"/>) 둘 다.</summary>
    public static bool LoadAllowsAnotherCut(RenderLoadSample load, long cutFreeBytes, long cutCommitBytes)
        => MemoryAllowsAnotherCut(load.AvailablePhysicalBytes, cutFreeBytes) && CommitAllowsAnotherCut(load.AvailableCommitBytes, cutCommitBytes);

    /// <summary>
    /// 🧯 54차 — 새 컷 진입 대기를 이어 갈까(순수 계산 · <paramref name="polls"/> = 지금까지 확인 횟수 · <paramref name="commitShort"/> = 직전 확인에서 커밋 여유 부족).
    /// 빈 물리 메모리 부족은 종전대로 <see cref="MemoryHoldMaxPolls"/>회(15초) 뒤 그대로 진행(OS 가 페이징으로 버틴다) ·
    /// 커밋 여유 부족(예비분 근접)은 시한 없이 기다린다 — 커밋 한도를 넘기면 ffmpeg 할당 실패라, 시작 상한(<see cref="CommitCutCap"/> 하한 1)과 같은 최소 동시성을 렌더 도중에도 지킨다.
    /// 멈춤 없음은 호출부의 0 → 1 원자적 선점이 보장한다(도는 컷이 끝나면 기다리던 컷 1개가 들어간다).
    /// </summary>
    public static bool HoldContinues(int polls, bool commitShort) => commitShort || polls < MemoryHoldMaxPolls;

    /// <summary>
    /// 🧯 54차 — 메모리 대기 사유 꼬리(순수 계산 · 렌더당 1회): 기다린 컷 <paramref name="held"/> 중 커밋 여유 부족 컷 <paramref name="commitHeld"/>(첫 확인 기준 · 둘 다 부족 = 커밋).
    /// 시작 상한 사유(<c>(커밋 여유 NMB)</c> · <c>(빈 메모리 부족)</c>)와 같은 낱말 · 대기 없음 = 빈 문자열.
    /// </summary>
    public static string HoldReasonSuffix(int held, int commitHeld)
        => held <= 0 ? ""
            : commitHeld <= 0 ? "(빈 메모리 부족)"
            : commitHeld >= held ? "(커밋 여유 부족)"
            : "(빈 메모리 부족 " + (held - commitHeld).ToString(System.Globalization.CultureInfo.InvariantCulture)
              + " + 커밋 여유 부족 " + commitHeld.ToString(System.Globalization.CultureInfo.InvariantCulture) + ")";

    /// <summary>
    /// 🧯 53차 — 컷 1개 커밋 예산: ⚡ 고속 렌더 = 실측 <see cref="FastCutCommitBytes"/> · 프리뷰 = 물리 예산 <see cref="PreviewCutFreeBytes"/>(eval53b r5 프리뷰 컷 커밋 225~226MB 로 안쪽) ·
    /// 🧯 55차 1080p 직접 렌더 = 실측 <see cref="MasterCutCommitBytes"/>(53~54차는 커밋 실측 전이라 물리 예산 <see cref="MasterCutFreeBytes"/> 와 같았다).
    /// </summary>
    public static long CutCommitBytes(bool fastPreview, bool upscaleMaster)
        => fastPreview ? PreviewCutFreeBytes : upscaleMaster ? FastCutCommitBytes : MasterCutCommitBytes;

    /// <summary>새 컷을 지금 띄워도 되는가(순수 계산) — 빈 메모리를 모르면(음수) 허용.</summary>
    public static bool MemoryAllowsAnotherCut(long availablePhysicalBytes, bool fastPreview)
        => MemoryAllowsAnotherCut(availablePhysicalBytes, fastPreview ? PreviewCutFreeBytes : MasterCutFreeBytes);

    /// <summary>🧯 31차 — <see cref="MemoryAllowsAnotherCut(long, bool)"/> 의 컷당 메모리 예산 지정형.</summary>
    public static bool MemoryAllowsAnotherCut(long availablePhysicalBytes, long cutFreeBytes)
        => availablePhysicalBytes < 0 || availablePhysicalBytes >= cutFreeBytes;

    /// <summary>
    /// 🧯 31차 — 컷 1개 메모리 예산: ⚡ 프리뷰(480p) <see cref="PreviewCutFreeBytes"/> · ⚡ 고속 렌더(720p 연산 → 1080p 업스케일) <see cref="FastCutFreeBytes"/> ·
    /// 1080p 직접 렌더 <see cref="MasterCutFreeBytes"/>.
    /// </summary>
    public static long CutFreeBytes(bool fastPreview, bool upscaleMaster)
        => fastPreview ? PreviewCutFreeBytes : upscaleMaster ? FastCutFreeBytes : MasterCutFreeBytes;

    /// <summary>
    /// 누적 CPU 시각 두 벌 → 사용률(%)(순수 계산). <c>kernel</c> 은 유휴 시간을 포함한다(Windows <c>GetSystemTimes</c> 의미).
    /// 구간이 비었거나 역행하면 음수(모름).
    /// </summary>
    public static double BusyPct(long idle0, long kernel0, long user0, long idle1, long kernel1, long user1)
        => BusyPct(idle0, kernel0, user0, idle1, kernel1, user1, 0);

    /// <summary>
    /// 🧯 31차 — <see cref="BusyPct(long, long, long, long, long, long)"/> 에서 <paramref name="selfCpuDelta"/>(같은 구간에 이 앱 프로세스가 쓴 CPU 시간 · 같은 단위)를 뺀 사용률.
    /// 가드가 보려는 것은 '다른 프로그램' 의 부하다 — 편집 중 이 앱이 쓴 CPU(썸네일 · 예측 · UI)를 남의 부하로 세면 렌더 병렬도를 스스로 깎는다. 음수 · 과대 값은 0 ~ 사용분으로 묶는다.
    /// </summary>
    public static double BusyPct(long idle0, long kernel0, long user0, long idle1, long kernel1, long user1, long selfCpuDelta)
    {
        long total = (kernel1 - kernel0) + (user1 - user0), idle = idle1 - idle0;
        if (total <= 0 || idle < 0) return -1;
        var busy = Math.Max(0, total - idle - Math.Max(0, selfCpuDelta));
        return Math.Clamp(busy * 100.0 / total, 0, 100);
    }

    private static readonly object s_gate = new();
    private static bool s_hasWindow;
    private static long s_windowStart, s_idle, s_kernel, s_user, s_self;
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
                var self = ReadSelfCpuTime();   // 🧯 31차 — 이 앱이 쓴 CPU 는 '다른 프로그램 부하' 에서 뺀다(조회 실패 = 0 → 종전 계산)
                if (window >= MinCpuWindowSec && window <= MaxCpuWindowSec)
                {
                    var measured = BusyPct(s_idle, s_kernel, s_user, idle, kernel, user, self - s_self);
                    if (measured >= 0) { s_lastPct = measured; s_lastAt = now; }
                }
                if (window < 0 || window >= MinCpuWindowSec)
                {
                    s_hasWindow = true;
                    s_windowStart = now;
                    s_idle = idle; s_kernel = kernel; s_user = user; s_self = self;
                }
                if (s_lastPct >= 0 && Stopwatch.GetElapsedTime(s_lastAt, now).TotalSeconds <= MaxLastValueAgeSec) pct = s_lastPct;
            }
        }
        ReadMemory(out var availPhys, out var availCommit);   // 🧯 53차 — 물리 · 커밋 여유를 한 번의 조회로
        return new RenderLoadSample(pct, availPhys, availCommit);
    }

    /// <summary>지금 비어 있는 물리 메모리(바이트) — 조회 실패 · 조회 수단 없음 = 음수(모름).</summary>
    public static long AvailablePhysicalBytes()
    {
        ReadMemory(out var availPhys, out _);
        return availPhys;
    }

    /// <summary>🧯 53차 — 지금 시스템 커밋 여유(바이트 · 이 프로세스가 더 커밋할 수 있는 양) — 조회 실패 · 조회 수단 없음 = 음수(모름).</summary>
    public static long AvailableCommitBytes()
    {
        ReadMemory(out _, out var availCommit);
        return availCommit;
    }

    /// <summary>CPU 표본 구간을 지금부터 다시 연다(값은 계산하지 않음) — 렌더가 끝난 직후: 우리 ffmpeg 부하가 다음 표본에 섞이지 않게.</summary>
    public static void ResetCpuWindow()
    {
        lock (s_gate)
        {
            if (!TryReadCpuTimes(out var idle, out var kernel, out var user)) { s_hasWindow = false; return; }
            s_hasWindow = true;
            s_windowStart = Stopwatch.GetTimestamp();
            s_idle = idle; s_kernel = kernel; s_user = user; s_self = ReadSelfCpuTime();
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

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessTimes(IntPtr process, out long creationTime, out long exitTime, out long kernelTime, out long userTime);

    /// <summary>이 프로세스가 지금까지 쓴 CPU 시간(커널 + 사용자 · <c>GetSystemTimes</c> 와 같은 100ns 단위) — 조회 실패 = 0(빼지 않음). 할당 없음.</summary>
    private static long ReadSelfCpuTime()
    {
        try { return GetProcessTimes(GetCurrentProcess(), out _, out _, out var kernel, out var user) ? kernel + user : 0; }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { return 0; }
    }

    /// <summary>
    /// 빈 물리 메모리 · 🧯 53차 커밋 여유(<c>ullAvailPageFile</c> = 이 프로세스가 더 커밋할 수 있는 양 · 시스템 커밋 여유 이하) — 조회 실패 = 둘 다 음수(모름). 할당 없음.
    /// </summary>
    private static void ReadMemory(out long availPhys, out long availCommit)
    {
        availPhys = availCommit = -1;
        try
        {
            var m = new MemoryStatusEx { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
            if (!GlobalMemoryStatusEx(ref m)) return;
            availPhys = (long)Math.Min(m.AvailPhys, long.MaxValue);
            availCommit = (long)Math.Min(m.AvailPageFile, long.MaxValue);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { availPhys = availCommit = -1; }
    }
#else
    private static bool TryReadCpuTimes(out long idle, out long kernel, out long user) { idle = kernel = user = 0; return false; }
    private static long ReadSelfCpuTime() => 0;

    /// <summary>이 플랫폼은 조회 수단 없음 = 음수(모름 · 가드 끔).</summary>
    private static void ReadMemory(out long availPhys, out long availCommit) => availPhys = availCommit = -1;
#endif
}
