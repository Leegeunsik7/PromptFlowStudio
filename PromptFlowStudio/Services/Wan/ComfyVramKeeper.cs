using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace PromptFlowStudio.Services.Wan;

/// <summary>
/// [PromptFlowStudio] 연속 컷 VRAM 유지 관리자 — Wan 래퍼(<c>comfy_wan_cli --keep-model</c>)가 성공 컷 뒤 모델을 VRAM 에 남기면
/// 다음 컷은 재로딩 없이 바로 시작하고, 마지막 컷 이후 또는 실패·취소 시에만 ComfyUI <c>POST /free</c> 로 정리한다.
///   ▸ <see cref="BeginCut"/>: 대기 중인 유휴 해제 예약을 취소(다음 컷이 이어지면 모델 유지).
///   ▸ <see cref="EndCut"/>(성공): <see cref="IdleWindow"/> 동안 새 컷이 없으면 마지막 컷으로 보고 해제.
///   ▸ <see cref="EndCut"/>(실패·취소·예외): 즉시 해제(프로세스 트리 강제 종료로 CLI 가 스스로 해제하지 못한 경우 포함).
///   ▸ <see cref="ReleaseNow"/>: 스토리보드 마지막 컷 성공 즉시 해제(유휴 창은 비상 폴백).
///   ▸ 해제 요청은 best-effort — 서버 미기동 · 타임아웃 · 예외는 격리(로그만).
/// </summary>
public sealed class ComfyVramKeeper : IDisposable
{
    /// <summary>마지막 컷 판정 유휴 창 — 직렬 컷 사이 간격(다운로드 · 정체성 점수 · 다음 컷 준비)보다 충분히 길다.</summary>
    public static readonly TimeSpan DefaultIdleWindow = TimeSpan.FromSeconds(60);

    /// <summary>ComfyUI VRAM 해제 페이로드 — 모델 언로드 + 캐시 메모리 해제.</summary>
    public const string FreeJson = "{\"unload_models\":true,\"free_memory\":true}";

    private static readonly HttpClient s_http = new() { Timeout = TimeSpan.FromSeconds(5) };

    private readonly Func<CancellationToken, Task> _free;
    private readonly object _gate = new();
    private CancellationTokenSource? _idle;
    private int _active;
    private bool _disposed;

    public ComfyVramKeeper() : this(null, DefaultIdleWindow) { }

    /// <param name="free">VRAM 해제 동작(null = ComfyUI <c>POST /free</c>).</param>
    /// <param name="idleWindow">마지막 컷 판정 유휴 창.</param>
    public ComfyVramKeeper(Func<CancellationToken, Task>? free, TimeSpan idleWindow)
    {
        _free = free ?? (ct => FreeAsync(s_http, BaseUrl(), ct));
        IdleWindow = idleWindow;
    }

    public TimeSpan IdleWindow { get; }

    /// <summary>진행 중 컷 수.</summary>
    public int ActiveCuts => Volatile.Read(ref _active);

    /// <summary>유휴 해제 예약 여부(테스트 · HUD 관측용).</summary>
    public bool IdleFreePending { get { lock (_gate) return _idle is not null; } }

    /// <summary>컷 시작 — 예약된 유휴 해제를 취소해 모델을 VRAM 에 유지.</summary>
    public void BeginCut()
    {
        lock (_gate)
        {
            _active++;
            CancelIdleLocked();
        }
    }

    /// <summary>컷 종료 — 성공이면 유휴 창 뒤 해제 예약, 실패·취소면 즉시 해제.</summary>
    public void EndCut(bool succeeded)
    {
        CancellationTokenSource? schedule = null;
        bool freeNow = false;
        lock (_gate)
        {
            if (_active > 0) _active--;
            if (_disposed) return;
            CancelIdleLocked();
            if (!succeeded) freeNow = true;
            else if (_active == 0) schedule = _idle = new CancellationTokenSource();
        }
        if (freeNow) _ = RunFreeAsync(CancellationToken.None);
        else if (schedule is not null) _ = IdleThenFreeAsync(schedule);
    }

    /// <summary>
    /// ⚡ 즉시 해제 — 스토리보드 전 컷 완료 직후 호출해 유휴 창(60초)을 기다리지 않고 바로 <c>/free</c>.
    /// 진행 중 컷이 있거나 Dispose 뒤면 아무것도 하지 않고 false(유휴 타이머는 비상 폴백으로 그대로 유지).
    /// </summary>
    public bool ReleaseNow()
    {
        lock (_gate)
        {
            if (_disposed || _active > 0) return false;
            CancelIdleLocked();
        }
        _ = RunFreeAsync(CancellationToken.None);
        return true;
    }

    private async Task IdleThenFreeAsync(CancellationTokenSource cts)
    {
        try
        {
            await Task.Delay(IdleWindow, cts.Token).ConfigureAwait(false);
            lock (_gate)
            {
                if (!ReferenceEquals(_idle, cts) || _active > 0) return;
                _idle = null;
            }
            await RunFreeAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Program.Log("ComfyVramKeeper.Idle", ex); }
        finally { cts.Dispose(); }
    }

    private async Task RunFreeAsync(CancellationToken ct)
    {
        try { await _free(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Program.Log("ComfyVramKeeper.Free", ex); }
    }

    private void CancelIdleLocked()
    {
        if (_idle is null) return;
        try { _idle.Cancel(); } catch (ObjectDisposedException) { }
        _idle = null;   // Dispose 는 IdleThenFreeAsync finally 가 담당
    }

    /// <summary>ComfyUI 주소 — <c>PFS_COMFY_URL</c> 또는 <c>PFS_COMFY_HOST</c>/<c>PFS_COMFY_PORT</c>(래퍼와 동일) · 기본 127.0.0.1:8188.</summary>
    public static string BaseUrl()
    {
        if (Environment.GetEnvironmentVariable("PFS_COMFY_URL") is { Length: > 0 } u) return u.TrimEnd('/');
        var host = Environment.GetEnvironmentVariable("PFS_COMFY_HOST") is { Length: > 0 } hv ? hv : "127.0.0.1";
        var port = Environment.GetEnvironmentVariable("PFS_COMFY_PORT") is { Length: > 0 } pv ? pv : "8188";
        return "http://" + host + ":" + port;
    }

    /// <summary>렌더 직전 선제 회수 임계(MB) — ComfyUI 가 보고한 여유 VRAM 이 이보다 적으면 캐시 모델을 <c>/free</c>.</summary>
    public const int PreRenderFreeThresholdMb = 4096;

    /// <summary><c>/system_stats</c> 본문 → devices[0].vram_free(MB). 파싱 실패 · 장치 없음은 null.</summary>
    public static int? ParseFreeVramMb(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("devices", out var devs) || devs.ValueKind != System.Text.Json.JsonValueKind.Array || devs.GetArrayLength() == 0) return null;
            return devs[0].TryGetProperty("vram_free", out var vf) && vf.TryGetInt64(out var free) && free >= 0
                ? (int)Math.Min(int.MaxValue, free / 1048576L)
                : null;
        }
        catch (System.Text.Json.JsonException) { return null; }
    }

    /// <summary>
    /// 🧹 렌더 직전 선제 회수 — ComfyUI 가 떠 있고 여유 VRAM 이 <paramref name="thresholdMb"/> 미만이면(이전 작업 캐시 모델 점유)
    /// <c>POST /free</c> 1회. 서버 미응답 · 파싱 실패는 아무것도 하지 않음(best-effort). 반환: (조회된 여유 MB, 해제 호출 여부).
    /// </summary>
    public static async Task<(int? FreeMb, bool Flushed)> FlushIfLowAsync(HttpMessageInvoker http, string baseUrl, int thresholdMb, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(http);
        var root = (baseUrl ?? "").TrimEnd('/');
        if (root.Length == 0) return (null, false);
        string? body;
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, root + "/system_stats");
            using var resp = await http.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return (null, false);
            body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException)
        {
            if (ct.IsCancellationRequested) throw;
            return (null, false);
        }
        if (ParseFreeVramMb(body) is not { } freeMb) return (null, false);
        if (freeMb >= thresholdMb) return (freeMb, false);
        await FreeAsync(http, root, ct).ConfigureAwait(false);
        return (freeMb, true);
    }

    /// <summary>기본 HTTP 로 <see cref="FlushIfLowAsync"/>(임계 <see cref="PreRenderFreeThresholdMb"/>).</summary>
    public static Task<(int? FreeMb, bool Flushed)> PreRenderFlushAsync(CancellationToken ct)
        => FlushIfLowAsync(s_http, BaseUrl(), PreRenderFreeThresholdMb, ct);

    /// <summary>ComfyUI <c>POST /free</c>(best-effort) — 서버 미기동 · 타임아웃 · 취소는 무시.</summary>
    public static async Task FreeAsync(HttpMessageInvoker http, string baseUrl, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(http);
        var root = (baseUrl ?? "").TrimEnd('/');
        if (root.Length == 0) return;
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, root + "/free")
            {
                Content = new StringContent(FreeJson, System.Text.Encoding.UTF8, "application/json"),
            };
            using var _ = await http.SendAsync(req, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException or InvalidOperationException) { }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            CancelIdleLocked();
        }
    }
}
