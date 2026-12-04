using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace PromptFlowStudio.Services.Wan;

/// <summary>ComfyUI 자동 기동 결과.</summary>
public enum ComfyLaunchOutcome
{
    /// <summary>이미 /system_stats 응답 — 기동 불필요.</summary>
    AlreadyRunning,
    /// <summary>배치 파일 실행 후 대기 시간 안에 API 응답.</summary>
    Launched,
    /// <summary>실행 배치 파일을 찾지 못함(CLI 자체 기동에 위임).</summary>
    NoScript,
    /// <summary>프로세스 시작 실패(권한 · 경로 · 비 Windows).</summary>
    LaunchFailed,
    /// <summary>배치 실행했지만 대기 시간 안에 응답 없음.</summary>
    Timeout,
    /// <summary>대기 중 취소.</summary>
    Canceled,
}

/// <summary>
/// [PromptFlowStudio] 🚀 ComfyUI 자동 기동 워치독 — 렌더 직전 <c>GET /system_stats</c> 가 응답하지 않으면 설정된 배치 파일
/// (<c>run_nvidia_gpu.bat</c> 등)을 최소화 창(<c>UseShellExecute=true</c>, <c>WindowStyle=Minimized</c>)으로 실행하고,
/// 최대 <see cref="DefaultWait"/>(90초) 동안 지수 증가 간격으로 API 응답을 폴링한다.
///   ▸ 동시 컷이 겹쳐도 기동은 1회(게이트 직렬화 + 최근 기동 후 재실행 억제).
///   ▸ 모든 실패는 격리 — 반환값으로만 보고(렌더는 CLI 자체 기동 폴백으로 계속 진행 가능).
/// </summary>
public sealed class ComfyUiLaunchWatchdog
{
    public static readonly TimeSpan DefaultWait = TimeSpan.FromSeconds(90);   // 콜드 스타트(모델 로드) 대비 최소 90초
    public static readonly TimeSpan DefaultProbeTimeout = TimeSpan.FromSeconds(2);

    private static readonly HttpClient s_http = new() { Timeout = DefaultProbeTimeout };

    private readonly Func<CancellationToken, Task<bool>> _isUp;
    private readonly Func<string, bool> _launch;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly TimeSpan _initialPoll;

    public ComfyUiLaunchWatchdog() : this(null, null, DefaultWait, TimeSpan.FromMilliseconds(500)) { }

    /// <param name="isUp">API 생존 확인(null = <c>GET {BaseUrl}/system_stats</c> 200).</param>
    /// <param name="launch">배치 실행(null = 최소화 셸 실행). true = 시작 성공.</param>
    /// <param name="maxWait">기동 후 최대 대기.</param>
    /// <param name="initialPoll">첫 폴링 간격(최대 3초까지 1.5배 증가).</param>
    public ComfyUiLaunchWatchdog(Func<CancellationToken, Task<bool>>? isUp, Func<string, bool>? launch, TimeSpan maxWait, TimeSpan initialPoll)
    {
        _isUp = isUp ?? (ct => IsUpAsync(s_http, ComfyVramKeeper.BaseUrl(), ct));
        _launch = launch ?? LaunchMinimized;
        MaxWait = maxWait;
        _initialPoll = initialPoll <= TimeSpan.Zero ? TimeSpan.FromMilliseconds(100) : initialPoll;
    }

    public TimeSpan MaxWait { get; }

    /// <summary>워치독이 배치 파일을 실행한 횟수(관측용).</summary>
    public int LaunchCount => Volatile.Read(ref _launches);
    private int _launches;

    /// <summary>
    /// ComfyUI 가 떠 있는지 확인하고, 아니면 <paramref name="scriptPath"/> 를 실행해 응답을 기다린다.
    /// </summary>
    public async Task<ComfyLaunchOutcome> EnsureRunningAsync(string? scriptPath, CancellationToken ct)
    {
        try
        {
            if (await SafeIsUpAsync(ct).ConfigureAwait(false)) return ComfyLaunchOutcome.AlreadyRunning;
            await _gate.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { return ComfyLaunchOutcome.Canceled; }
        try
        {
            // 게이트 대기 중 다른 컷이 이미 기동했을 수 있음
            if (await SafeIsUpAsync(ct).ConfigureAwait(false)) return ComfyLaunchOutcome.AlreadyRunning;
            if (string.IsNullOrWhiteSpace(scriptPath) || !File.Exists(scriptPath)) return ComfyLaunchOutcome.NoScript;
            bool started;
            try { started = _launch(scriptPath); }
            catch (Exception ex) { Program.Log("ComfyWatchdog.Launch", ex); started = false; }
            if (!started) return ComfyLaunchOutcome.LaunchFailed;
            Interlocked.Increment(ref _launches);

            var deadline = DateTime.UtcNow + MaxWait;
            var delay = _initialPoll;
            while (DateTime.UtcNow < deadline)
            {
                var left = deadline - DateTime.UtcNow;
                await Task.Delay(delay < left ? delay : (left > TimeSpan.Zero ? left : TimeSpan.Zero), ct).ConfigureAwait(false);
                if (await SafeIsUpAsync(ct).ConfigureAwait(false)) return ComfyLaunchOutcome.Launched;
                var next = TimeSpan.FromTicks((long)(delay.Ticks * 1.5));
                delay = next > TimeSpan.FromSeconds(3) ? TimeSpan.FromSeconds(3) : next;
            }
            return ComfyLaunchOutcome.Timeout;
        }
        catch (OperationCanceledException) { return ComfyLaunchOutcome.Canceled; }
        finally { _gate.Release(); }
    }

    /// <summary>결과 → 진행 메시지(한국어).</summary>
    public static string Describe(ComfyLaunchOutcome o) => o switch
    {
        ComfyLaunchOutcome.AlreadyRunning => "ComfyUI 연결됨",
        ComfyLaunchOutcome.Launched => "🚀 ComfyUI 자동 시작 완료",
        ComfyLaunchOutcome.NoScript => "ComfyUI 실행 배치 미발견 — CLI 자체 기동으로 진행",
        ComfyLaunchOutcome.LaunchFailed => "⚠️ ComfyUI 배치 실행 실패 — CLI 자체 기동으로 진행",
        ComfyLaunchOutcome.Timeout => "⚠️ ComfyUI 90초 내 응답 없음 — CLI 자체 기동으로 진행",
        _ => "취소됨",
    };

    private async Task<bool> SafeIsUpAsync(CancellationToken ct)
    {
        try { return await _isUp(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception) { return false; }
    }

    /// <summary><c>GET {baseUrl}/system_stats</c> 200 여부 — 연결 거부 · 타임아웃은 false.</summary>
    public static async Task<bool> IsUpAsync(HttpMessageInvoker http, string baseUrl, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(http);
        var root = (baseUrl ?? "").TrimEnd('/');
        if (root.Length == 0) return false;
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, root + "/system_stats");
            using var resp = await http.SendAsync(req, ct).ConfigureAwait(false);
            return resp.StatusCode == HttpStatusCode.OK;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException or InvalidOperationException) { return false; }
    }

    /// <summary>배치 파일을 최소화 창으로 셸 실행(작업 폴더 = 배치 폴더). 비 Windows 는 false(스텁).</summary>
    public static bool LaunchMinimized(string scriptPath)
    {
#if WINDOWS
        // 단일 관문(ProcessRunner) 경유 — 작업 폴더 = 배치 폴더 · 검증 · 예외 격리 동일
        return PromptFlowStudio.Services.Engines.ProcessRunner.LaunchExternalMinimized(scriptPath);
#else
        _ = scriptPath;
        return false;
#endif
    }
}
