using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using PromptFlowStudio.Services.Engines;

namespace PromptFlowStudio.Services.Wan;

/// <summary>사전 진단 항목 상태.</summary>
public enum DiagLevel { Ok, Warn, Fail }

/// <summary>사전 진단 항목 1개(배지).</summary>
public sealed record DiagItem(string Name, DiagLevel Level, string Detail);

/// <summary>⚡ 로컬 엔진 사전 진단 결과(① ComfyUI · ② GPU · ③ CLI).</summary>
public sealed record LocalEngineDiagReport(DiagItem Comfy, DiagItem Gpu, DiagItem Cli, TimeSpan Elapsed)
{
    public bool AllOk => Comfy.Level == DiagLevel.Ok && Gpu.Level == DiagLevel.Ok && Cli.Level == DiagLevel.Ok;

    /// <summary>④ 외부 <c>comfy_wan_cli.py</c> 터보 모드(<c>--turbo</c> · <c>--encoder</c> · 768×432/8-step/65f) 호환성 — 보조 항목(<see cref="AllOk"/> 에는 넣지 않는다 · 미지원이면 앱이 일반 모드로 렌더).</summary>
    public DiagItem? Turbo { get; init; }
}

/// <summary>
/// [PromptFlowStudio] ⚡ 로컬 엔진 3초 사전 진단(Dry-Run) — 렌더 없이 병렬로 검사한다.
///   ① ComfyUI <c>/system_stats</c> 연결(장치명 · 여유 VRAM) ② <c>nvidia-smi</c> GPU 이름 · 여유 VRAM
///   ③ <c>comfy_wan_cli.py --check</c>(파이썬 문법 = 정상 기동 · UNET/CLIP/VAE 모델 파일 존재).
///   ▸ 전체 예산 <see cref="Budget"/> — 초과 항목은 Fail(시간 초과)로 보고. 모든 예외 격리.
/// </summary>
public sealed class LocalEngineDiagnostics
{
    public static readonly TimeSpan Budget = TimeSpan.FromMilliseconds(2900);
    public const string DefaultCliPath = @"D:\Project\PromptFlowStudioTools\comfy_wan_cli.py";
    private const string CliMarker = "comfy_wan_cli";

    private static readonly HttpClient s_http = new() { Timeout = TimeSpan.FromSeconds(2.5) };

    private readonly EngineConfigService? _engines;
    private readonly Func<CancellationToken, Task<string?>> _systemStats;
    private readonly Func<string, IReadOnlyList<string>, CancellationToken, Task<ProcessResult>> _run;

    public LocalEngineDiagnostics(EngineConfigService? engines) : this(engines, null, null) { }

    /// <param name="systemStats">ComfyUI <c>/system_stats</c> 본문(null = 무응답). null 이면 실제 HTTP.</param>
    /// <param name="run">프로세스 실행기. null 이면 <see cref="ProcessRunner"/>.</param>
    public LocalEngineDiagnostics(EngineConfigService? engines,
        Func<CancellationToken, Task<string?>>? systemStats,
        Func<string, IReadOnlyList<string>, CancellationToken, Task<ProcessResult>>? run)
    {
        _engines = engines;
        _systemStats = systemStats ?? FetchSystemStatsAsync;
        _run = run ?? ((exe, args, ct) => ProcessRunner.RunAsync(exe, args, ProcessCategory.LightweightProbe, ct: ct));
    }

    public async Task<LocalEngineDiagReport> RunAsync(CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Budget);
        var comfy = Guard("ComfyUI 8188", CheckComfyAsync(cts.Token), cts.Token);
        var gpu = Guard("GPU", CheckGpuAsync(cts.Token), cts.Token);
        var cli = Guard("comfy_wan_cli", CheckCliAsync(cts.Token), cts.Token);
        await Task.WhenAll(comfy, gpu, cli).ConfigureAwait(false);
        var turbo = CheckTurboCompat(ResolveCli().Script, _engines?.LowVramTurboEnabled ?? false);
        return new LocalEngineDiagReport(comfy.Result, ReconcileGpu(gpu.Result, comfy.Result, _lastGpuFreeMb), cli.Result, sw.Elapsed) { Turbo = turbo };
    }

    /// <summary>스크립트 본문에 있어야 하는 터보 계약 — 앱 프로파일(<see cref="LowVramTurboProfile"/>)과 같은 값이어야 한다(표시 이름 · 본문 표식).</summary>
    private static readonly (string Label, string Marker)[] s_turboContract =
    [
        ("--encoder", "\"" + LowVramTurboProfile.EncoderFlag + "\""),
        ("해상도 768×432", "TURBO_MAX_W, TURBO_MAX_H = " + LowVramTurboProfile.MaxWidth.ToString(CultureInfo.InvariantCulture) + ", " + LowVramTurboProfile.MaxHeight.ToString(CultureInfo.InvariantCulture)),
        ("8-step", "TURBO_STEPS = " + LowVramTurboProfile.Steps.ToString(CultureInfo.InvariantCulture)),
        ("65프레임", "TURBO_MAX_FRAMES = " + LowVramTurboProfile.Frames.ToString(CultureInfo.InvariantCulture)),
    ];

    /// <summary>
    /// ④ 터보 호환성 — 외부 <c>comfy_wan_cli.py</c> 에 <c>--turbo</c> 인자 정의와 터보 상수(<c>--encoder</c> · 768×432 · 8-step · 65프레임)가 앱 프로파일대로 반영돼 있는지 본문을 읽어 확인한다(프로세스 0회).
    ///   ▸ 스크립트 없음 = Fail · <c>--turbo</c> 없음(구버전) 또는 상수 불일치 = Warn · 전부 일치 = Ok. 읽기 실패는 Warn 으로 격리.
    /// </summary>
    public static DiagItem CheckTurboCompat(string? scriptPath, bool turboEnabled)
    {
        const string name = "터보 호환";
        var state = turboEnabled ? "터보 ON" : "터보 OFF";
        if (string.IsNullOrWhiteSpace(scriptPath) || !File.Exists(scriptPath)) return new DiagItem(name, DiagLevel.Fail, "comfy_wan_cli.py 미발견 — 터보 인자 확인 불가");
        string src;
        try { src = File.ReadAllText(scriptPath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or System.Security.SecurityException)
        {
            return new DiagItem(name, DiagLevel.Warn, "스크립트 읽기 실패: " + ex.Message);
        }
        if (!src.Contains("\"" + LowVramTurboProfile.TurboFlag + "\"", StringComparison.Ordinal))
            return new DiagItem(name, DiagLevel.Warn, "--turbo 인자 미반영(구버전 스크립트) — " + state + (turboEnabled ? " 이지만 일반 모드로 렌더됩니다" : ""));
        string? missing = null;
        foreach (var (label, marker) in s_turboContract)
            if (!src.Contains(marker, StringComparison.Ordinal)) missing = missing is null ? label : missing + ", " + label;
        if (missing is not null) return new DiagItem(name, DiagLevel.Warn, "--turbo 있음 · 앱 프로파일과 불일치: " + missing + " — " + state);
        return new DiagItem(name, DiagLevel.Ok, "--turbo · --encoder 반영 · 768×432 · 8-step · 65f — " + state);
    }

    private int? _lastGpuFreeMb;

    /// <summary>캐시 자동 해제 안내 문구 — "VRAM 여유 1.9GB (렌더 시 캐시 자동 해제)".</summary>
    public static string AutoFlushNote(int freeMb)
        => "VRAM 여유 " + (freeMb / 1024.0).ToString("0.0", CultureInfo.InvariantCulture) + "GB (렌더 시 캐시 자동 해제)";

    /// <summary>
    /// GPU 여유 VRAM 부족 + ComfyUI 실행 중 → 캐시 모델 점유로 보고 렌더 직전 <c>/free</c> 가 회수하므로 Ok + 안내 문구로 완화.
    /// ComfyUI 미실행이면(다른 앱 점유) 기존 경고 유지.
    /// </summary>
    public static DiagItem ReconcileGpu(DiagItem gpu, DiagItem comfy, int? gpuFreeMb)
    {
        if (gpu.Level != DiagLevel.Warn || comfy.Level != DiagLevel.Ok || gpuFreeMb is not { } free) return gpu;
        var cut = gpu.Detail.IndexOf(" · 여유 ", StringComparison.Ordinal);
        var head = cut > 0 ? gpu.Detail.Substring(0, cut) : gpu.Name;
        return new DiagItem(gpu.Name, DiagLevel.Ok, head + " · " + AutoFlushNote(free));
    }

    private static async Task<DiagItem> Guard(string name, Task<DiagItem> work, CancellationToken ct)
    {
        try
        {
            var r = await work.ConfigureAwait(false);
            return ct.IsCancellationRequested && r.Level != DiagLevel.Ok ? new DiagItem(name, DiagLevel.Fail, "시간 초과(3초)") : r;
        }
        catch (OperationCanceledException) { return new DiagItem(name, DiagLevel.Fail, "시간 초과(3초)"); }
        catch (Exception ex) { Program.Log("LocalEngineDiag." + name, ex); return new DiagItem(name, DiagLevel.Fail, ex.Message); }
    }

    // ── ① ComfyUI ──
    private async Task<DiagItem> CheckComfyAsync(CancellationToken ct)
    {
        const string name = "ComfyUI 8188";
        var body = await _systemStats(ct).ConfigureAwait(false);
        if (body is null)
        {
            var hint = _engines is { ComfyAutoLaunchEnabled: true } && _engines.ComfyUiLaunchScriptPath is { } s
                ? "미실행 — 렌더 시 자동 시작(" + Path.GetFileName(s) + ")"
                : "미실행 — 실행 배치 미발견(CLI 자체 기동)";
            return new DiagItem(name, DiagLevel.Warn, hint);
        }
        if (ComfyVramKeeper.ParseFreeVramMb(body) is { } free && free < ComfyVramKeeper.PreRenderFreeThresholdMb)
            return new DiagItem(name, DiagLevel.Ok, "연결됨 · " + AutoFlushNote(free));
        return new DiagItem(name, DiagLevel.Ok, "연결됨" + DescribeSystemStats(body));
    }

    /// <summary><c>/system_stats</c> → " · {장치} · 여유 {n}GB"(파싱 실패는 빈 문자열).</summary>
    public static string DescribeSystemStats(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return "";
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("devices", out var devs) || devs.ValueKind != JsonValueKind.Array || devs.GetArrayLength() == 0) return "";
            var d = devs[0];
            var s = "";
            if (d.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String) s += " · " + n.GetString();
            if (d.TryGetProperty("vram_free", out var vf) && vf.TryGetInt64(out var free))
                s += " · 여유 " + (free / 1073741824.0).ToString("0.0", CultureInfo.InvariantCulture) + "GB";
            return s;
        }
        catch (JsonException) { return ""; }
    }

    private static async Task<string?> FetchSystemStatsAsync(CancellationToken ct)
    {
        try
        {
            using var resp = await s_http.GetAsync(ComfyVramKeeper.BaseUrl() + "/system_stats", ct).ConfigureAwait(false);
            return resp.IsSuccessStatusCode ? await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false) : null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException) { return null; }
    }

    // ── ② GPU ──
    private async Task<DiagItem> CheckGpuAsync(CancellationToken ct)
    {
        const string name = "GPU";
        var r = await _run("nvidia-smi", new[] { "--query-gpu=name,memory.free,memory.total", "--format=csv,noheader,nounits" }, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (!r.Ok) return new DiagItem(name, DiagLevel.Fail, r.Started ? "nvidia-smi 오류: " + FirstLine(r.StdErr) : "nvidia-smi 미발견(NVIDIA 드라이버 확인)");
        if (ParseNvidiaSmi(r.StdOut) is not { } g) return new DiagItem(name, DiagLevel.Fail, "nvidia-smi 출력 해석 실패");
        _lastGpuFreeMb = g.FreeMb;
        var detail = g.Name + " · 여유 " + (g.FreeMb / 1024.0).ToString("0.0", CultureInfo.InvariantCulture) + "/" + (g.TotalMb / 1024.0).ToString("0.0", CultureInfo.InvariantCulture) + "GB";
        return new DiagItem(name, g.FreeMb >= MinFreeVramMb ? DiagLevel.Ok : DiagLevel.Warn, g.FreeMb >= MinFreeVramMb ? detail : detail + " — 여유 VRAM 부족(다른 GPU 앱 종료 권장)");
    }

    /// <summary>Wan 2.2 5B GGUF Q8 렌더 권장 최소 여유 VRAM(MB).</summary>
    public const int MinFreeVramMb = 5500;

    /// <summary><c>name, free, total</c>(MiB · nounits) 첫 줄 파싱. 실패 null.</summary>
    public static (string Name, int FreeMb, int TotalMb)? ParseNvidiaSmi(string? stdout)
    {
        var line = FirstLine(stdout);
        if (line.Length == 0) return null;
        var p = line.Split(',');
        if (p.Length < 3) return null;
        if (!int.TryParse(p[1].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var free)) return null;
        if (!int.TryParse(p[2].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var total)) return null;
        return (p[0].Trim(), free, total);
    }

    // ── ③ CLI ──
    private async Task<DiagItem> CheckCliAsync(CancellationToken ct)
    {
        const string name = "comfy_wan_cli";
        var (python, script) = ResolveCli();
        if (script is null) return new DiagItem(name, DiagLevel.Fail, "comfy_wan_cli.py 미발견");
        var args = new List<string>(4) { "-I", script, "--check" };
        var root = ComfyRootFromScript(_engines?.ComfyUiLaunchScriptPath);
        if (root is not null) { args.Add("--comfy-root"); args.Add(root); }
        var r = await _run(python, args, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return ParseCliCheck(r, Path.GetFileName(script));
    }

    /// <summary><c>--check</c> 결과 해석 — 기동 실패 = 문법/파이썬 오류, 「CHECK missing」 줄 = 누락 모델.</summary>
    public static DiagItem ParseCliCheck(ProcessResult r, string scriptName)
    {
        const string name = "comfy_wan_cli";
        if (!r.Started) return new DiagItem(name, DiagLevel.Fail, "파이썬 실행 실패(VideoCli Exe 확인)");
        var all = (r.StdOut ?? "") + "\n" + (r.StdErr ?? "");
        if (all.Contains("SyntaxError", StringComparison.Ordinal) || all.Contains("IndentationError", StringComparison.Ordinal))
            return new DiagItem(name, DiagLevel.Fail, "문법 오류: " + LastLineContaining(all, "Error"));
        int ok = 0, missing = 0;
        string? missingNames = null;
        foreach (var raw in all.Split('\n'))
        {
            var line = raw.Trim();
            if (!line.StartsWith("CHECK ", StringComparison.Ordinal)) continue;
            if (line.EndsWith(" ok", StringComparison.Ordinal)) { if (!line.StartsWith("CHECK root ", StringComparison.Ordinal)) ok++; }
            else if (line.EndsWith(" missing", StringComparison.Ordinal))
            {
                missing++;
                var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                var label = parts.Length >= 2 ? parts[1] : "?";
                missingNames = missingNames is null ? label : missingNames + ", " + label;
            }
        }
        if (missing > 0) return new DiagItem(name, DiagLevel.Fail, "모델 누락: " + missingNames);
        if (r.ExitCode != 0 || ok == 0) return new DiagItem(name, DiagLevel.Fail, "검사 실패: " + LastLineContaining(all, ""));
        return new DiagItem(name, DiagLevel.Ok, scriptName + " 문법 OK · 모델 " + ok.ToString(CultureInfo.InvariantCulture) + "/" + ok.ToString(CultureInfo.InvariantCulture));
    }

    /// <summary>파이썬 · 스크립트 경로 — VideoCli Args 의 comfy_wan_cli 인자 → 기본 경로, 파이썬은 VideoCli Exe(python*) → ComfyUI 포터블 python_embeded → PATH.</summary>
    public (string Python, string? Script) ResolveCli()
    {
        string? script = null;
        string? python = null;
        if (_engines is not null)
        {
            var args = _engines.Args(EngineKeys.VideoCli);
            for (int i = 0; i < args.Count; i++)
                if (args[i].Contains(CliMarker, StringComparison.OrdinalIgnoreCase) && args[i].EndsWith(".py", StringComparison.OrdinalIgnoreCase) && File.Exists(args[i])) { script = args[i]; break; }
            var exe = _engines.Exe(EngineKeys.VideoCli);
            if (!string.IsNullOrWhiteSpace(exe) && Path.GetFileName(exe).StartsWith("python", StringComparison.OrdinalIgnoreCase) && File.Exists(exe)) python = exe;
        }
        if (script is null && File.Exists(DefaultCliPath)) script = DefaultCliPath;
        if (python is null && ComfyRootFromScript(_engines?.ComfyUiLaunchScriptPath) is { } root)
        {
            var embedded = Path.Combine(root, "python_embeded", "python.exe");
            if (File.Exists(embedded)) python = embedded;
        }
        return (python ?? "python", script);
    }

    /// <summary>실행 배치(<c>…\ComfyUI_windows_portable\run_nvidia_gpu.bat</c>) → 포터블 루트 폴더.</summary>
    public static string? ComfyRootFromScript(string? launchScript)
        => string.IsNullOrWhiteSpace(launchScript) ? null : Path.GetDirectoryName(launchScript);

    private static string FirstLine(string? s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        var t = s.TrimStart();
        var nl = t.IndexOf('\n');
        return (nl < 0 ? t : t[..nl]).Trim();
    }

    private static string LastLineContaining(string text, string needle)
    {
        var lines = text.Split('\n');
        for (int i = lines.Length - 1; i >= 0; i--)
        {
            var l = lines[i].Trim();
            if (l.Length > 0 && (needle.Length == 0 || l.Contains(needle, StringComparison.Ordinal))) return l.Length > 160 ? l[..160] : l;
        }
        return "";
    }
}
