using System;
using System.Collections.Generic;
using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using PromptFlowStudio.Services.Engines;   // EngineConfigService · ProcessRunner

namespace PromptFlowStudio.Services.Wan;

/// <summary>
/// [PromptFlowStudio] 로컬 비디오 생성 엔진 플러그인 — ComfyUI/CogVideoX 등 로컬 CLI 를 <see cref="IVideoGenerationEngine"/> 로 감싼다(외부 NuGet 0).
///   ▸ 설정: EngineConfigService <c>VideoCli</c>(Exe/Args). Args 템플릿의 {prompt}{size}{out} 을 치환해 CLI 를 실행, <b>로컬 mp4</b> 를 만든다.
///   ▸ 결과의 VideoUrl 은 로컬 파일 경로 — LocalMediaService.DownloadAsync 가 로컬 경로를 인식해 미디어 루트로 복사한다.
///   ▸ Exe 미설정이면 <see cref="Enabled"/>=false(선택돼도 JobManager 가 건너뜀). 실행 실패는 Graceful(Ok=false).
///   ▸ v16.0.0 Titan 로컬 I2V: <see cref="WanVideoRequest.ImagePath"/>(로컬) 또는 http(s) <see cref="WanVideoRequest.ImageUrl"/> 를
///     임시 폴더로 스트리밍 다운로드(풀 버퍼 · 전체 로드 없음)해 {image} 자리표시자(ComfyUI LoadImage 노드 입력)로 주입 — 템플릿에 없으면 <c>--image</c> 로 덧붙인다.
///   ⚠ 업로드 API 는 미지원(로컬 엔진은 참조 이미지를 경로로 받음) — <see cref="UploadImageAsync"/> 는 Ok=false.
/// </summary>
public sealed class ComfyUiVideoEngine(EngineConfigService engines) : IVideoGenerationEngine
{
    public string Key => "ComfyUI";
    public string DisplayName => "로컬 CLI (ComfyUI/CogVideoX)";

    /// <summary>참조 이미지 다운로드 상한(32MB) — 초과 응답은 i2v 를 포기하고 t2v 로 진행.</summary>
    public const long MaxImageBytes = 32L * 1024 * 1024;
    private const int DownloadAttempts = 3;
    private const string ImageVar = "{image}";
    private const string QualityVar = "{quality}";
    private const string WanCliMarker = "comfy_wan_cli";

    // 다운로드 전용(요청 타임아웃 30s · 지수 백오프 재시도는 PrepareI2vImageAsync 가 담당).
    private static readonly HttpClient s_http = new() { Timeout = TimeSpan.FromSeconds(30) };

    /// <summary>
    /// 로컬 CLI(<c>comfy_wan_cli.py</c>) 1컷 렌더 상한 — Auto-QC 재렌더(최대 2회×5분) + 콜드 모델 로드 여유 → 1800초(30분).
    /// 반드시 ≥ <see cref="MinLocalRenderTimeoutSeconds"/>. 초과 시 프로세스 종료 후 Failed(사용자 취소와 구분).
    /// </summary>
    public static readonly TimeSpan LocalRenderTimeout = TimeSpan.FromSeconds(1800);
    /// <summary>Auto-QC 1회 재렌더를 수용하는 최소 렌더 상한(25분).</summary>
    public const int MinLocalRenderTimeoutSeconds = 1500;

    private string? Exe => engines.Resolve(EngineKeys.VideoCli);
    public bool Enabled => Exe is not null;

    public async Task<WanGenerationResult> GenerateAsync(WanVideoRequest request, IProgress<WanProgress>? progress = null, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var exe = Exe;
        if (exe is null)
            return new(false, WanTaskStatus.Failed, null, "로컬 비디오 CLI 가 설정되지 않았습니다(관리자 설정 › AI 엔진 › 로컬 비디오 CLI).", null, sw.Elapsed);

        var prompt = (request.Prompt ?? "").Trim();
        if (prompt.Length == 0)
            return new(false, WanTaskStatus.Failed, null, "프롬프트가 비어 있습니다.", null, sw.Elapsed);
        request = ContextAwarePromptGuard.Process(request);   // v16.9.0: Artifact Guard(로컬 엔진 동일 적용)
        prompt = request.Prompt.Trim();

        bool keepModel = false, cutOk = false;
        try
        {
            var dir = Path.Combine(Path.GetTempPath(), "promptflow-videocli");
            Directory.CreateDirectory(dir);
            var outPath = Path.Combine(dir, $"gen_{Guid.NewGuid():N}.mp4");

            // v16.0.0: 참조 이미지(I2V) 확보 — 실패 시 t2v 로 Graceful 진행.
            var wantsI2v = !string.IsNullOrWhiteSpace(request.ImagePath) || !string.IsNullOrWhiteSpace(request.ImageUrl);
            if (wantsI2v) progress?.Report(new(WanTaskStatus.Running, "참조 이미지 준비 중(로컬 I2V)…", 10, 0, sw.Elapsed, null));
            var (imagePath, ownsImage) = wantsI2v ? await PrepareI2vImageAsync(request, s_http, dir, ct).ConfigureAwait(false) : (null, false);
            try
            {
            if (ct.IsCancellationRequested)
                return new(false, WanTaskStatus.Canceled, null, "취소됨", null, sw.Elapsed);
            progress?.Report(new(WanTaskStatus.Running,
                imagePath is not null ? "로컬 엔진 생성 중(I2V)…" : wantsI2v ? "⚠️ 참조 이미지 확보 실패 → 로컬 T2V 생성 중…" : "로컬 엔진 생성 중…", 20, 0, sw.Elapsed, null));

            var cfgExe = engines.Exe(EngineKeys.VideoCli);
            var rawArgs = engines.Args(EngineKeys.VideoCli);
            // 🚀 ComfyUI 자동 기동 워치독: /system_stats 무응답 → 배치 최소화 실행 + 최대 90초 폴링(실패해도 CLI 자체 기동 폴백)
            if (engines.ComfyAutoLaunchEnabled && IsComfyBacked(rawArgs, cfgExe))
            {
                var launch = await Watchdog.EnsureRunningAsync(engines.ComfyUiLaunchScriptPath, ct).ConfigureAwait(false);
                if (launch == ComfyLaunchOutcome.Canceled || ct.IsCancellationRequested)
                    return new(false, WanTaskStatus.Canceled, null, "취소됨", null, sw.Elapsed);
                if (launch != ComfyLaunchOutcome.AlreadyRunning)
                    progress?.Report(new(WanTaskStatus.Running, ComfyUiLaunchWatchdog.Describe(launch), 20, 0, sw.Elapsed, null));
            }
            // 🧹 렌더 직전 잔여 VRAM 선제 회수: 연속 컷 체인(우리 모델 유지 중)이 아닐 때만 — 여유 < 4GB 면 /free 1회
            if (IsComfyBacked(rawArgs, cfgExe) && Vram.ActiveCuts == 0 && !Vram.IdleFreePending)
            {
                try
                {
                    var (freeMb, flushed) = await PreRenderFlush(ct).ConfigureAwait(false);
                    if (flushed)
                        progress?.Report(new(WanTaskStatus.Running, "VRAM 여유 " + (freeMb.GetValueOrDefault() / 1024.0).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + "GB → ComfyUI 캐시 해제 후 렌더", 20, 0, sw.Elapsed, null));
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex) { Program.Log("ComfyUiVideoEngine.PreFlush", ex); }   // best-effort — 렌더는 계속
            }
            var template = BuildQcTemplate(BuildMotionProfileTemplate(BuildKeepModelTemplate(BuildQualityTemplate(BuildI2vTemplate(rawArgs, imagePath), cfgExe), cfgExe), cfgExe), cfgExe, engines.AutoQcRerenderEnabled);
            // ⚡ 초경량 터보(8GB VRAM): 768×432 · 8-step · 65프레임 + GPU/고속 후처리 — 스크립트가 --turbo 를 지원할 때만 덧붙인다(구버전 CLI 보호)
            var turbo = engines.LowVramTurboEnabled;
            if (turbo)
                template = LowVramTurboProfile.BuildTemplate(template, cfgExe, true, TurboUsesNvenc(), LowVramTurboProfile.CliSupportsTurbo(LowVramTurboProfile.FindCliScript(template, cfgExe)));
            // 🧠 연속 컷 VRAM 유지: Wan 래퍼면 --keep-model 로 성공 컷 뒤 모델 유지 → 마지막 컷 · 실패 · 취소 때만 /free(Vram 관리자)
            keepModel = HasKeepModelFlag(template);
            if (keepModel) Vram.BeginCut();
            var vars = new Dictionary<string, string>
            {
                ["prompt"] = prompt,
                ["size"] = string.IsNullOrWhiteSpace(request.Size) ? "1280*720" : request.Size!,
                ["out"] = outPath,
            };
            if (turbo) vars["size"] = LowVramTurboProfile.ClampSize(vars["size"]);   // ⚡ 해상도 상한 768×432 — 래퍼가 아닌 CLI 에도 적용(VRAM 스와핑 차단)
            // v15.4.0: 튜너 값은 템플릿이 자리표시자를 쓸 때만 반영({steps} {cfg} {motion} {seed} {negative} {face_sharpen} {interp60}).
            if (request.Tuning is WanTuning t)
            {
                vars["steps"] = t.Steps.ToString(System.Globalization.CultureInfo.InvariantCulture);
                vars["cfg"] = t.CfgScale.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);
                vars["motion"] = t.MotionBucket.ToString(System.Globalization.CultureInfo.InvariantCulture);
                vars["face_sharpen"] = t.FaceSharpen ? "1" : "0";
                vars["interp60"] = t.Interpolate60 ? "1" : "0";
            }
            if (request.Seed is long seed) vars["seed"] = seed.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (!string.IsNullOrWhiteSpace(request.NegativePrompt)) vars["negative"] = request.NegativePrompt!.Trim();
            if (imagePath is not null) vars["image"] = imagePath;
            vars["mode"] = imagePath is not null ? "i2v" : "t2v";
            vars["quality"] = LocalVideoQuality.Normalize(engines.LocalVideoQualityMode);   // balanced(기본) | high | fast
            vars["motion_profile"] = DetectMotionProfile(prompt);                           // 🎥 drone | dialogue | action | none(I2V shift 자동)
            var args = ProcessRunner.Substitute(template, vars);

            // 📈 CLI stdout 「PROGRESS: NN%」 → 실제 진행률(하트비트 겸) · 예외 격리
            Action<bool, string>? onLine = progress is null ? null : (isErr, line) =>
            {
                if (!TryParseProgressLine(line, out var pct)) return;
                try { progress.Report(new(WanTaskStatus.Running, "로컬 GPU 렌더 중…", pct, 0, sw.Elapsed, null)); }
                catch (Exception ex) { Program.Log("ComfyUiVideoEngine.Progress", ex); }
            };
            // ⏱ 렌더 데드라인(Auto-QC 재렌더 최대 2회×5분 + 모델 로드 여유 수용) — 사용자 취소와 구분해 Failed 로 보고
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(LocalRenderTimeout);
            // 🪶 GPU 추론 구간 동안 앱이 물러난다(우선순위 BelowNormal · 미리보기/WebView2 메모리 해제) — ComfyUI 자동 기동 '뒤'에 진입해 서버가 낮은 우선순위를 물려받지 않게 한다
            using var lowSpec = ResourceGuard.Enter();
            var runTask = ProcessRunner.RunAsync(exe, args, workingDir: Path.GetDirectoryName(exe), onLine: onLine, ct: deadline.Token);
            await HeartbeatWhileRunningAsync(runTask, progress, sw, HeartbeatInterval, ct).ConfigureAwait(false);
            var r = await runTask.ConfigureAwait(false);
            if (ct.IsCancellationRequested)
                return new(false, WanTaskStatus.Canceled, null, "취소됨", null, sw.Elapsed);
            if (deadline.IsCancellationRequested)
                return new(false, WanTaskStatus.Failed, null, "로컬 엔진 렌더 타임아웃(" + ((int)LocalRenderTimeout.TotalSeconds).ToString(System.Globalization.CultureInfo.InvariantCulture) + "초 초과)", null, sw.Elapsed);
            if (!r.Ok || !File.Exists(outPath) || new FileInfo(outPath).Length == 0)
                return new(false, WanTaskStatus.Failed, null, "로컬 엔진 생성 실패: " + Tail(r.StdErr), null, sw.Elapsed);

            cutOk = true;
            progress?.Report(new(WanTaskStatus.Succeeded, "완성!", 100, 0, sw.Elapsed, null));
            // ⚠ VideoUrl 에 로컬 경로 반환 — DownloadAsync 가 로컬 파일을 인식해 미디어 루트로 복사한다.
            return new(true, WanTaskStatus.Succeeded, outPath, imagePath is not null ? "완료(로컬 엔진 · I2V)" : "완료(로컬 엔진)", null, sw.Elapsed);
            }
            finally
            {
                if (ownsImage && imagePath is not null) TryDelete(imagePath);   // 다운로드 임시 이미지 정리
            }
        }
        catch (OperationCanceledException) { return new(false, WanTaskStatus.Canceled, null, "취소됨", null, sw.Elapsed); }
        catch (Exception ex) { Program.Log("ComfyUiVideoEngine.Generate", ex); return new(false, WanTaskStatus.Failed, null, "로컬 엔진 실패: " + ex.Message, null, sw.Elapsed); }
        finally
        {
            if (keepModel) Vram.EndCut(cutOk && !ct.IsCancellationRequested);   // 성공: 유휴 창 뒤 해제 예약 · 실패/취소: 즉시 /free
        }
    }

    /// <summary>연속 컷 VRAM 유지 관리자(엔진 싱글턴 수명) — 마지막 컷 · 실패 · 취소 시에만 ComfyUI <c>/free</c>.</summary>
    public ComfyVramKeeper Vram { get; init; } = new();

    /// <summary>🪶 저사양 리소스 가드(테스트 주입점) — 기본 공용 인스턴스(앱 시작에서만 켜짐).</summary>
    public PromptFlowStudio.Services.LowSpec.LowSpecResourceGuard ResourceGuard { get; init; } = PromptFlowStudio.Services.LowSpec.LowSpecResourceGuard.Shared;

    /// <summary>
    /// ⚡ 터보 컷 후처리(16→24fps + 768×432 정렬 1패스) 인코더 판정(테스트 주입점) — 기본 false(libx264 veryfast).
    /// 실측(RTX 5050 · 4초 736×416 컷): libx264 0.16초 대 h264_nvenc 1.03초 — 짧은 컷은 NVENC 세션 초기화가 인코딩보다 길다. NVENC 는 긴 합본·마스터링 패스에서만 이득.
    /// </summary>
    public Func<bool> TurboUsesNvenc { get; init; } = static () => false;

    /// <summary>ComfyUI 자동 기동 워치독(엔진 싱글턴 수명 · 동시 컷 기동 1회).</summary>
    public ComfyUiLaunchWatchdog Watchdog { get; init; } = new();

    /// <summary>렌더 직전 VRAM 선제 회수(테스트 주입점) — 기본 <see cref="ComfyVramKeeper.PreRenderFlushAsync"/>.</summary>
    public Func<CancellationToken, Task<(int? FreeMb, bool Flushed)>> PreRenderFlush { get; init; } = ComfyVramKeeper.PreRenderFlushAsync;

    /// <summary>ComfyUI 기반 CLI 여부 — Exe/Args 에 "comfy" 가 보이면(Wan 래퍼 포함) 워치독 대상.</summary>
    public static bool IsComfyBacked(IReadOnlyList<string> template, string? exe)
    {
        if (exe is not null && exe.Contains("comfy", StringComparison.OrdinalIgnoreCase)) return true;
        for (int i = 0; i < template.Count; i++)
            if (template[i].Contains("comfy", StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    /// <summary>
    /// 🔁 Auto-QC 결선 — Wan 래퍼면 <c>--qc on|off</c> 를 덧붙인다(UI 토글 · 환경변수 불필요). 이미 <c>--qc</c> 가 있거나 타 CLI 면 원본 유지.
    /// </summary>
    public static IReadOnlyList<string> BuildQcTemplate(IReadOnlyList<string> template, string? exe, bool qcOn)
    {
        bool isWan = exe is not null && exe.Contains(WanCliMarker, StringComparison.OrdinalIgnoreCase);
        for (int i = 0; i < template.Count; i++)
        {
            var t = template[i];
            if (string.Equals(t, "--qc", StringComparison.Ordinal) || t.StartsWith("--qc=", StringComparison.Ordinal)) return template;
            if (t.Contains(WanCliMarker, StringComparison.OrdinalIgnoreCase)) isWan = true;
        }
        if (!isWan) return template;
        var withQc = new List<string>(template.Count + 2);
        withQc.AddRange(template);
        withQc.Add("--qc");
        withQc.Add(qcOn ? "on" : "off");
        return withQc;
    }

    private const string KeepModelFlag = "--keep-model";

    /// <summary>템플릿에 <c>--keep-model</c> 이 있는지.</summary>
    public static bool HasKeepModelFlag(IReadOnlyList<string> template)
    {
        for (int i = 0; i < template.Count; i++)
            if (string.Equals(template[i], KeepModelFlag, StringComparison.Ordinal)) return true;
        return false;
    }

    /// <summary>
    /// 연속 컷 VRAM 유지 결선 — Wan 래퍼(<c>comfy_wan_cli</c>)가 Exe/Args 에 보이면 <c>--keep-model</c> 을 덧붙인다(이미 있으면 그대로).
    /// 다른 CLI(모르는 플래그로 실패할 수 있음)는 그대로 둔다.
    /// </summary>
    public static IReadOnlyList<string> BuildKeepModelTemplate(IReadOnlyList<string> template, string? exe)
    {
        bool isWan = exe is not null && exe.Contains(WanCliMarker, StringComparison.OrdinalIgnoreCase);
        for (int i = 0; i < template.Count; i++)
        {
            if (string.Equals(template[i], KeepModelFlag, StringComparison.Ordinal)) return template;
            if (template[i].Contains(WanCliMarker, StringComparison.OrdinalIgnoreCase)) isWan = true;
        }
        if (!isWan) return template;
        var withKeep = new List<string>(template.Count + 1);
        withKeep.AddRange(template);
        withKeep.Add(KeepModelFlag);
        return withKeep;
    }

    /// <summary>💓 로컬 CLI 프로세스 생존 하트비트 주기 — 컷 정체 가드(1200초)보다 충분히 짧게.</summary>
    public static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(10);

    /// <summary>로컬 CLI 하트비트 진행률 — 10%에서 시작해 경과 8초당 +1, 90% 상한(완료 100%는 성공 보고에서만).</summary>
    public static int HeartbeatPercent(TimeSpan elapsed)
    {
        var p = 10 + (int)(elapsed.TotalSeconds / 8);
        return p < 10 ? 10 : p > 90 ? 90 : p;
    }

    /// <summary>
    /// CLI 진행 라인 파싱 — <c>PROGRESS: 15%</c> / <c>[comfy_wan_cli] PROGRESS: 42%</c>(대소문자 무시 · 선행 접두 허용). 0~99 로 클램프(100 은 성공 보고에서만). 할당 0.
    /// </summary>
    public static bool TryParseProgressLine(string? line, out int percent)
    {
        percent = 0;
        if (string.IsNullOrEmpty(line)) return false;
        var s = line.AsSpan();
        var i = s.IndexOf("PROGRESS:", StringComparison.OrdinalIgnoreCase);
        if (i < 0) return false;
        s = s.Slice(i + 9).TrimStart();
        var n = 0;
        while (n < s.Length && n < 4 && char.IsAsciiDigit(s[n])) n++;
        if (n == 0 || !int.TryParse(s.Slice(0, n), NumberStyles.None, CultureInfo.InvariantCulture, out var v)) return false;
        percent = v > 99 ? 99 : v;
        return true;
    }

    /// <summary>
    /// 💓 CLI 프로세스가 살아 있는 동안 <paramref name="interval"/>마다 Running 진행 보고 — 진행률을 내보내지 않는 장시간 GPU 렌더가
    /// 컷 정체 가드에 오탐되지 않게 한다. 프로세스 종료 · 취소 시 즉시 반환. 보고 예외는 격리(렌더 결과에 영향 0).
    /// </summary>
    public static async Task HeartbeatWhileRunningAsync(Task runTask, IProgress<WanProgress>? progress, Stopwatch sw, TimeSpan interval, CancellationToken ct)
    {
        if (progress is null || runTask.IsCompleted) return;
        using var timer = new PeriodicTimer(interval);
        using var reg = ct.Register(static s => ((PeriodicTimer)s!).Dispose(), timer);
        var tick = timer.WaitForNextTickAsync(CancellationToken.None).AsTask();
        while (true)
        {
            if (await Task.WhenAny(runTask, tick).ConfigureAwait(false) == runTask) return;
            if (!await tick.ConfigureAwait(false) || runTask.IsCompleted) return;   // 취소로 타이머 해제 → false
            try { progress.Report(new(WanTaskStatus.Running, "로컬 GPU 렌더 중…", HeartbeatPercent(sw.Elapsed), 0, sw.Elapsed, null)); }
            catch (Exception ex) { Program.Log("ComfyUiVideoEngine.Heartbeat", ex); }
            tick = timer.WaitForNextTickAsync(CancellationToken.None).AsTask();
        }
    }

    /// <summary>로컬 엔진은 i2v 참조 이미지 업로드를 지원하지 않는다(Graceful).</summary>
    public Task<WanUploadResult> UploadImageAsync(string localImagePath, string? model = null, CancellationToken ct = default)
        => Task.FromResult(new WanUploadResult(false, null, "로컬 엔진은 이미지 업로드를 지원하지 않습니다."));

    /// <summary>
    /// I2V 참조 이미지를 로컬 경로로 확보. 우선순위: 존재하는 <see cref="WanVideoRequest.ImagePath"/> → 로컬 경로형 ImageUrl → http(s) 스트리밍 다운로드.
    /// oss:// 등 클라우드 전용 URL·4xx·상한 초과·재시도 소진은 (null,false). <c>Owned</c>=true 면 호출자가 임시 파일을 삭제한다.
    /// </summary>
    public static async Task<(string? Path, bool Owned)> PrepareI2vImageAsync(WanVideoRequest request, HttpClient http, string dir, CancellationToken ct)
    {
        var local = request.ImagePath?.Trim();
        if (!string.IsNullOrEmpty(local) && File.Exists(local)) return (Path.GetFullPath(local), false);

        var url = request.ImageUrl?.Trim();
        if (string.IsNullOrEmpty(url)) return (null, false);
        if (!url.Contains("://", StringComparison.Ordinal) && File.Exists(url)) return (Path.GetFullPath(url), false);
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            return (null, false);   // oss:// 는 DashScope 내부 전용 — 로컬에서 받을 수 없음

        var ext = Path.GetExtension(uri.AbsolutePath).ToLowerInvariant();
        if (ext is not (".png" or ".jpg" or ".jpeg" or ".webp" or ".bmp")) ext = ".png";
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "i2v_" + Guid.NewGuid().ToString("N") + ext);

        for (int attempt = 0; attempt < DownloadAttempts; attempt++)
        {
            if (attempt > 0) await Task.Delay(250 << attempt, ct).ConfigureAwait(false);   // 지수 백오프 500ms · 1s
            try
            {
                using var resp = await http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                {
                    if ((int)resp.StatusCode >= 500 || resp.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout) continue;
                    return (null, false);
                }
                if (resp.Content.Headers.ContentLength is long len && len > MaxImageBytes) return (null, false);

                if (await StreamToFileAsync(resp, path, ct).ConfigureAwait(false) > 0) return (path, true);
                TryDelete(path);
                return (null, false);
            }
            catch (HttpRequestException) { TryDelete(path); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { TryDelete(path); }   // HttpClient 타임아웃
            catch (InvalidDataException) { TryDelete(path); return (null, false); }                       // 상한 초과(Content-Length 미제공)
        }
        TryDelete(path);
        return (null, false);
    }

    /// <summary>
    /// 품질 모드 결선 — Wan 래퍼(<c>comfy_wan_cli</c>)가 Exe/Args 에 보이고 템플릿에 <c>{quality}</c>·<c>--quality</c> 가 없으면
    /// <c>--quality {quality}</c> 를 덧붙인다. 다른 CLI(모르는 플래그로 실패할 수 있음)와 사용자가 직접 지정한 템플릿은 그대로 둔다.
    /// </summary>
    public const string MotionProfileVar = "{motion_profile}";
    public const string MotionNone = "none", MotionDrone = "drone", MotionDialogue = "dialogue", MotionAction = "action";

    private static readonly string[] s_droneKeys = { "aerial", "drone", "bird's-eye", "birds-eye", "bird's eye", "overhead", "flyover", "fly-over", "flythrough", "fly-through", "skyline", "panoramic", "부감", "항공", "드론", "조감" };
    private static readonly string[] s_dialogueKeys = { "engineer", "laboratory", " lab ", "scientist", "researcher", "interview", "presenter", "speaking", "talking", "portrait", "logo", "ceo", "엔지니어", "연구원", "연구소", "실험실", "인터뷰", "로고", "인물" };
    private static readonly string[] s_actionKeys = { "factory", "robotic", "robot", "machine", "machinery", "assembly line", "conveyor", "sparks", "laser", "light trail", "welding", "공장", "로봇", "기계", "레이저", "용접", "생산 라인" };

    private static int CountKeys(string text, string[] keys)
    {
        int n = 0;
        for (int i = 0; i < keys.Length; i++) if (text.Contains(keys[i], StringComparison.OrdinalIgnoreCase)) n++;
        return n;
    }

    /// <summary>
    /// 🎥 컷 역할별 모션 프로파일 — 프롬프트 키워드 점수(동점 우선순위 drone → dialogue → action):
    /// drone(aerial/drone/부감 · 완만한 전진, shift 4.2) · dialogue(engineer/laboratory/logo · 인물·로고 고정, shift 3.5) ·
    /// action(factory/robotic/laser · 역동적 기계·빛, shift 5.2). 매칭 없음 = none(품질 프로파일 기본 shift).
    /// </summary>
    public static string DetectMotionProfile(string? prompt)
    {
        if (string.IsNullOrWhiteSpace(prompt)) return MotionNone;
        var p = " " + prompt + " ";
        int d = CountKeys(p, s_droneKeys), t = CountKeys(p, s_dialogueKeys), a = CountKeys(p, s_actionKeys);
        if (d == 0 && t == 0 && a == 0) return MotionNone;
        if (d >= t && d >= a) return MotionDrone;
        return t >= a ? MotionDialogue : MotionAction;
    }

    /// <summary>Wan 래퍼(<c>comfy_wan_cli</c>)면 <c>--motion-profile {motion_profile}</c> 를 덧붙임(이미 지정됐거나 타 CLI 면 원본 유지).</summary>
    public static IReadOnlyList<string> BuildMotionProfileTemplate(IReadOnlyList<string> template, string? exe)
    {
        bool isWan = exe is not null && exe.Contains(WanCliMarker, StringComparison.OrdinalIgnoreCase);
        for (int i = 0; i < template.Count; i++)
        {
            var t = template[i];
            if (t.Contains(MotionProfileVar, StringComparison.Ordinal) || string.Equals(t, "--motion-profile", StringComparison.Ordinal)
                || t.StartsWith("--motion-profile=", StringComparison.Ordinal)) return template;
            if (t.Contains(WanCliMarker, StringComparison.OrdinalIgnoreCase)) isWan = true;
        }
        if (!isWan) return template;
        var withMotion = new List<string>(template.Count + 2);
        withMotion.AddRange(template);
        withMotion.Add("--motion-profile");
        withMotion.Add(MotionProfileVar);
        return withMotion;
    }

    public static IReadOnlyList<string> BuildQualityTemplate(IReadOnlyList<string> template, string? exe)
    {
        bool isWan = exe is not null && exe.Contains(WanCliMarker, StringComparison.OrdinalIgnoreCase);
        for (int i = 0; i < template.Count; i++)
        {
            var t = template[i];
            if (t.Contains(QualityVar, StringComparison.Ordinal) || string.Equals(t, "--quality", StringComparison.Ordinal)
                || t.StartsWith("--quality=", StringComparison.Ordinal)) return template;
            if (t.Contains(WanCliMarker, StringComparison.OrdinalIgnoreCase)) isWan = true;
        }
        if (!isWan) return template;
        var withQuality = new List<string>(template.Count + 2);
        withQuality.AddRange(template);
        withQuality.Add("--quality");
        withQuality.Add(QualityVar);
        return withQuality;
    }

    /// <summary>
    /// 인자 템플릿에 I2V 이미지 결선. 이미지 있음: {image} 자리표시자가 없으면 <c>--image {image}</c> 를 덧붙임.
    /// 이미지 없음: {image} 요소와 바로 앞의 플래그(<c>-</c> 시작)를 제거해 t2v 인자를 유지.
    /// </summary>
    public static IReadOnlyList<string> BuildI2vTemplate(IReadOnlyList<string> template, string? imagePath)
    {
        int idx = -1;
        for (int i = 0; i < template.Count; i++)
            if (template[i].Contains(ImageVar, StringComparison.Ordinal)) { idx = i; break; }

        if (imagePath is not null)
        {
            if (idx >= 0) return template;
            var withImage = new List<string>(template.Count + 2);
            withImage.AddRange(template);
            withImage.Add("--image");
            withImage.Add(ImageVar);
            return withImage;
        }
        if (idx < 0) return template;
        var stripped = new List<string>(template.Count);
        for (int i = 0; i < template.Count; i++)
        {
            if (template[i].Contains(ImageVar, StringComparison.Ordinal)) continue;
            if (i + 1 < template.Count && template[i].StartsWith('-') && template[i + 1].Contains(ImageVar, StringComparison.Ordinal)) continue;
            stripped.Add(template[i]);
        }
        return stripped;
    }

    // 풀 버퍼(81920B) 청크 복사 — 응답 본문을 메모리에 올리지 않는다. 상한 초과 시 InvalidDataException.
    private static async Task<long> StreamToFileAsync(HttpResponseMessage resp, string path, CancellationToken ct)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(81920);
        try
        {
            await using var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            await using var dst = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1, FileOptions.Asynchronous | FileOptions.SequentialScan);
            long total = 0;
            int n;
            while ((n = await src.ReadAsync(buffer.AsMemory(0, 81920), ct).ConfigureAwait(false)) > 0)
            {
                total += n;
                if (total > MaxImageBytes) throw new InvalidDataException("참조 이미지가 상한을 초과했습니다.");
                await dst.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
            }
            return total;
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static string Tail(string s, int n = 300) =>
        string.IsNullOrEmpty(s) ? "" : (s.Length <= n ? s.Trim() : "…" + s[^n..].Trim());
}
