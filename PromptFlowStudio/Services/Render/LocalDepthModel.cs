using System.Globalization;
using System.Text;
using System.Text.Json;
using PromptFlowStudio.Services.Engines;

namespace PromptFlowStudio.Services.Render;

/// <summary>
/// 🧠 35차 — 로컬 무료 깊이 모델(예: Depth Anything V2 Small ONNX · Apache-2.0) 실행 설정. 유료 API · 네트워크 없음 — 전용 가상환경의 Python 이
/// <c>scripts/depth_anything_v2.py</c> 를 한 번 띄워 사진 여러 장을 처리한다(모델 로드 1회). 앱 렌더 경로는 모델을 부르지 않는다 — 캐시 모델 칸의 PNG 만 읽는다.
/// 환경변수: <c>PFS_DEPTH_PYTHON</c>(venv python 경로) · <c>PFS_DEPTH_SCRIPT</c>(러너 스크립트) · <c>PFS_DEPTH_MODEL</c>(.onnx) 세 개가 모두 있어야 켜진다.
/// 선택: <c>PFS_DEPTH_MODEL_ID</c>(표지 · 기본 depth-anything-v2-small) · <c>PFS_DEPTH_FP16</c>(0 = 끔 · 기본 켬 — RTX 8GB 급 VRAM 절약) ·
/// <c>PFS_DEPTH_DEVICE</c>(auto · cuda · cpu) · <c>PFS_DEPTH_TIMEOUT_SEC</c>(기본 180 + 사진당 20초) · <c>PFS_DEPTH_OVERLAP</c>(0 = 러너 선기동 끔 · 기본 켬).
/// </summary>
public sealed record LocalDepthModelOptions(string PythonPath, string ScriptPath, string ModelPath)
{
    public const string PythonEnvVar = "PFS_DEPTH_PYTHON", ScriptEnvVar = "PFS_DEPTH_SCRIPT", ModelEnvVar = "PFS_DEPTH_MODEL",
                        ModelIdEnvVar = "PFS_DEPTH_MODEL_ID", Fp16EnvVar = "PFS_DEPTH_FP16", DeviceEnvVar = "PFS_DEPTH_DEVICE", TimeoutEnvVar = "PFS_DEPTH_TIMEOUT_SEC",
                        OverlapEnvVar = "PFS_DEPTH_OVERLAP";
    public const string DefaultModelId = "depth-anything-v2-small";
    public const int DefaultTimeoutSec = 180, PerImageTimeoutSec = 20;

    public string ModelId { get; init; } = DefaultModelId;
    /// <summary>FP16 추론 요청(모델 입력이 float16 이면 그대로 · 아니면 러너가 float32 로 돈다).</summary>
    public bool Fp16 { get; init; } = true;
    /// <summary><c>auto</c>(CUDA 있으면 GPU) · <c>cuda</c> · <c>cpu</c>.</summary>
    public string Device { get; init; } = "auto";
    public int TimeoutSec { get; init; } = DefaultTimeoutSec;
    /// <summary>
    /// 🧠 36차 — 러너 선기동: 러너(모델 로드 · CUDA 초기화)를 입력 PNG 준비와 동시에 띄우고, 사진마다 준비 완료 표지(<c>.ready</c> · <c>.skip</c>)로 넘긴다.
    /// false = 종전 순서(입력 전부 준비 → 러너 · <c>PFS_DEPTH_OVERLAP=0</c>). 실측(외관촬영 9컷 · fp16 · CUDA · ABBA): 종전 8.51초 → 선기동 5.52초 · 출력 바이트 동일.
    /// </summary>
    public bool OverlapInputPrep { get; init; } = true;

    /// <summary>
    /// 모델 교체 판정 표지 — <c>{ModelId}|{모델 파일 바이트 수}|{수정 시각 틱}|fp16 또는 fp32</c>. 메타의 표지와 다르면 모델 칸을 다시 만든다
    /// (깊이 맵 내용이 바뀜 → 그 컷의 캐시 키만 바뀜). 모델 파일을 읽을 수 없으면 빈 문자열.
    /// </summary>
    public string ModelTag
    {
        get
        {
            try
            {
                var fi = new FileInfo(ModelPath);
                if (!fi.Exists) return "";
                var inv = CultureInfo.InvariantCulture;
                return ModelId + "|" + fi.Length.ToString(inv) + "|" + fi.LastWriteTimeUtc.Ticks.ToString(inv) + (Fp16 ? "|fp16" : "|fp32");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException) { return ""; }
        }
    }

    /// <summary>환경변수에서 읽는다. 세 경로 중 하나라도 없거나 파일이 없으면 null + 사유(휴리스틱 폴백 · 프로세스를 띄우지 않으므로 즉시).</summary>
    public static LocalDepthModelOptions? FromEnvironment(out string reasonKo) => FromValues(Environment.GetEnvironmentVariable, out reasonKo);

    /// <summary><see cref="FromEnvironment"/> 의 순수 판정(테스트 노출) — <paramref name="get"/> = 변수 조회.</summary>
    public static LocalDepthModelOptions? FromValues(Func<string, string?> get, out string reasonKo)
    {
        ArgumentNullException.ThrowIfNull(get);
        string? py = get(PythonEnvVar), script = get(ScriptEnvVar), model = get(ModelEnvVar);
        if (string.IsNullOrWhiteSpace(py) || string.IsNullOrWhiteSpace(script) || string.IsNullOrWhiteSpace(model))
        {
            reasonKo = "깊이 모델 미설정(" + PythonEnvVar + " · " + ScriptEnvVar + " · " + ModelEnvVar + ")";
            return null;
        }
        try
        {
            if (!File.Exists(py)) { reasonKo = "깊이 모델 Python 없음"; return null; }
            if (!File.Exists(script)) { reasonKo = "깊이 모델 러너 스크립트 없음"; return null; }
            if (!File.Exists(model)) { reasonKo = "깊이 모델 파일 없음"; return null; }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            reasonKo = "깊이 모델 경로 확인 실패";
            return null;
        }
        var device = get(DeviceEnvVar)?.Trim().ToLowerInvariant();
        var timeout = int.TryParse(get(TimeoutEnvVar), NumberStyles.Integer, CultureInfo.InvariantCulture, out var t) ? Math.Clamp(t, 10, 3600) : DefaultTimeoutSec;
        reasonKo = "";
        return new LocalDepthModelOptions(Path.GetFullPath(py), Path.GetFullPath(script), Path.GetFullPath(model))
        {
            ModelId = get(ModelIdEnvVar) is { } id && !string.IsNullOrWhiteSpace(id) ? id.Trim() : DefaultModelId,
            Fp16 = get(Fp16EnvVar)?.Trim() is not ("0" or "false" or "False" or "off"),
            Device = device is "cuda" or "cpu" ? device : "auto",
            TimeoutSec = timeout,
            OverlapInputPrep = get(OverlapEnvVar)?.Trim() is not ("0" or "false" or "False" or "off"),
        };
    }
}

/// <summary>깊이 모델 프로세스 실행기(테스트 주입점) — true = 종료 코드 0.</summary>
public delegate Task<bool> DepthModelRunner(string exe, IReadOnlyList<string> args, CancellationToken ct);

/// <summary>
/// 🧠 38차 — 실행 게이트를 거치는 깊이 모델 실행기(테스트 주입점). 게이트 슬롯을 얻어 프로세스를 띄우기 직전에 <paramref name="onGateEntered"/> 를 한 번 부른다
/// (= 시간 상한을 그 시점부터 다시 센다). true = 종료 코드 0.
/// </summary>
public delegate Task<bool> DepthModelGatedRunner(string exe, IReadOnlyList<string> args, Action onGateEntered, CancellationToken ct);

/// <summary>모델 칸 일괄 생성 결과 — 새로 만든 수 · 이미 있던 수(사진 옆 사이드카 · 같은 모델 표지의 모델 칸) · 실패 수(휴리스틱 폴백 대상) + 사유.</summary>
public readonly record struct DepthModelBatch(int Generated, int Existing, int Failed, string NoteKo);

/// <summary>모델 우선 → 휴리스틱 폴백 일괄 생성 결과. <see cref="Existing"/> = 이미 쓸 수 있는 깊이 맵이 있던 사진 · <see cref="Failed"/> = 어느 쪽도 못 만든 사진(렌더는 타원).</summary>
public readonly record struct DepthPipelineBatch(int ModelGenerated, int HeuristicGenerated, int Existing, int Failed, string ModelNoteKo);

/// <summary>
/// 🧠 35차 — 로컬 깊이 모델 일괄 생성기. 사진을 ffmpeg 로 먼저 RGB PNG(가로 ≤ <see cref="InputMaxWidth"/>)로 풀어 주므로 러너는 PNG 만 읽으면 되고
/// (HEIC · WebP · EXIF 회전도 렌더와 같은 디코더 = 같은 기하), 출력은 헤더 검사(<see cref="DepthMapInspector"/>) 통과분만 모델 칸으로 원자적 이동 + 출처 메타 기록.
/// 실패(미설치 · 프로세스 실패 · 시간 초과 · 불량 출력)는 예외 없이 집계만 — 호출자(<see cref="DepthMapPipeline"/>)가 휴리스틱으로 폴백한다. 취소만 전파.
/// </summary>
public static class LocalDepthModelGenerator
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    /// <summary>모델 입력 PNG 최대 가로(px) — Depth Anything 입력(518)의 2배. 러너가 14 배수 크기로 다시 맞춘다.</summary>
    public const int InputMaxWidth = 1036;
    public const int MetaSchema = 1;

    /// <summary>ffmpeg 인자 — 사진 → 모델 입력 RGB PNG 1장(확대 없음).</summary>
    public static string[] BuildInputArgs(string imagePath, string outputPath)
    {
        ArgumentNullException.ThrowIfNull(imagePath);
        ArgumentNullException.ThrowIfNull(outputPath);
        return ["-y", "-hide_banner", "-loglevel", "error", "-i", imagePath, "-vf", "scale='min(" + InputMaxWidth.ToString(Inv) + ",iw)':-2:flags=area,format=rgb24",
                "-frames:v", "1", "-update", "1", "-f", "image2", "-c:v", "png", outputPath];
    }

    /// <summary>러너 인자 — <c>{script} --manifest {tsv} --model {onnx} --device {auto|cuda|cpu} --width {px} [--fp16]</c>. 매니페스트 = UTF-8 <c>입력 PNG\t출력 PNG</c> 줄.</summary>
    public static string[] BuildRunnerArgs(LocalDepthModelOptions options, string manifestPath, bool waitInputs = false)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(manifestPath);
        var a = new List<string>(11)
        {
            options.ScriptPath, "--manifest", manifestPath, "--model", options.ModelPath, "--device", options.Device,
            "--width", HeuristicDepthMapGenerator.Width.ToString(Inv),
        };
        if (options.Fp16) a.Add("--fp16");
        if (waitInputs) a.Add("--wait-inputs");
        return a.ToArray();
    }

    /// <summary>🧠 36차 — 러너 선기동 표지 접미사: 입력 PNG 옆에 <c>.ready</c>(준비 완료) 또는 <c>.skip</c>(준비 실패 — 러너가 그 사진을 건너뜀)을 둔다.</summary>
    public const string ReadySuffix = ".ready", SkipSuffix = ".skip";

    /// <summary>출처 메타 JSON(UTF-8) — <c>schema · source · modelId · modelTag · fp16 · device · createdUtc</c>.</summary>
    public static byte[] BuildMeta(LocalDepthModelOptions options, DateTime createdUtc)
    {
        ArgumentNullException.ThrowIfNull(options);
        using var ms = new MemoryStream(192);
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            w.WriteNumber("schema", MetaSchema);
            w.WriteString("source", DepthSidecarStore.SourceTag(DepthMapSource.Model));
            w.WriteString("modelId", options.ModelId);
            w.WriteString("modelTag", options.ModelTag);
            w.WriteBoolean("fp16", options.Fp16);
            w.WriteString("device", options.Device);
            w.WriteString("createdUtc", createdUtc.ToString("yyyy-MM-ddTHH:mm:ssZ", Inv));
            w.WriteEndObject();
        }
        return ms.ToArray();
    }

    /// <summary>모델 칸 깊이 맵의 메타에 적힌 모델 표지 — 메타 없음 · 손상 = null(= 다시 만들 대상).</summary>
    public static string? ReadModelTag(string? modelDepthPath)
    {
        if (DepthSidecarStore.ModelMetaPathFor(modelDepthPath) is not { } meta) return null;
        try
        {
            if (!File.Exists(meta)) return null;
            using var doc = JsonDocument.Parse(File.ReadAllBytes(meta));
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("modelTag", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException or NotSupportedException) { return null; }
    }

    /// <summary>이 사진의 모델 칸이 현재 모델 표지로 만들어져 있으면 그 경로(다시 만들 필요 없음) — 아니면 null.</summary>
    public static string? FindCurrent(LocalDepthModelOptions options, string? cacheDir, string? imagePath)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (DepthSidecarStore.FindCachedModel(cacheDir, imagePath) is not { } p) return null;
        var tag = options.ModelTag;
        return tag.Length > 0 && string.Equals(ReadModelTag(p), tag, StringComparison.Ordinal) ? p : null;
    }

    /// <summary>🧠 37차 — 러너가 끝날 때 찍는 단계별 시간 줄의 접두사(<c>import · session · wait · first · rest · total</c> 초 + <c>jobs</c>).</summary>
    public const string TimingPrefix = "PFS_DEPTH TIMING ";
    /// <summary>🧠 37차 — 기본 실행기의 러너 1회(게이트 대기 포함)가 이 초를 넘으면 단계별 시간을 진단 로그에 남긴다(36차 선기동 16.37초 이상치 = 단계 기록이 없어 원인 귀속 불가).</summary>
    public const double SlowRunnerSec = 12.0;
    private static string _lastRunnerTiming = "";
    /// <summary>기본 실행기로 돈 마지막 러너의 단계별 시간(접두사 뺀 한 줄 · 없으면 빈 문자열) — 측정 하네스 · 진단용.</summary>
    public static string LastRunnerTiming => Volatile.Read(ref _lastRunnerTiming);
    private static long _lastRunnerGateWaitTicks;
    /// <summary>🧠 38차 — 기본 실행기로 돈 마지막 러너가 실행 게이트 슬롯을 기다린 초(게이트 미설정 · 러너가 게이트 대상이 아니면 0 근처) — 측정 하네스 · 진단용.</summary>
    public static double LastRunnerGateWaitSec => TimeSpan.FromTicks(Volatile.Read(ref _lastRunnerGateWaitTicks)).TotalSeconds;

    /// <summary>러너 표준 출력에서 마지막 단계별 시간 줄(접두사 뺀 내용)을 꺼낸다 — 없으면 빈 문자열.</summary>
    public static string ExtractRunnerTiming(string? stdout)
    {
        if (string.IsNullOrEmpty(stdout)) return "";
        var at = stdout.LastIndexOf(TimingPrefix, StringComparison.Ordinal);
        if (at < 0) return "";
        var start = at + TimingPrefix.Length;
        var end = stdout.IndexOfAny(LineEnds, start);
        return (end < 0 ? stdout[start..] : stdout[start..end]).Trim();
    }

    private static readonly char[] LineEnds = ['\r', '\n'];

    /// <summary>
    /// 기본 실행기 — 중량 실행 게이트(<see cref="ProcessRunner.EncoderGate"/>) 슬롯 안에서 러너를 띄운다. 🧠 38차: 슬롯을 얻은 시점에 <paramref name="onGateEntered"/> 를 불러
    /// 호출자가 시간 상한을 다시 세게 한다(게이트 대기가 러너 몫의 상한을 깎지 않는다). 슬롯 안의 실행은 게이트 없는 분류로 한 번만 지나간다(이중 대기 없음).
    /// </summary>
    private static async Task<bool> DefaultRunAsync(string exe, IReadOnlyList<string> args, Action onGateEntered, CancellationToken ct)
    {
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        long waitTicks = -1;
        ProcessResult r;
        try
        {
            r = await ProcessRunner.RunGatedAsync(exe, ProcessCategory.HeavyEncoding, c =>
            {
                Volatile.Write(ref waitTicks, System.Diagnostics.Stopwatch.GetElapsedTime(started).Ticks);
                onGateEntered();
                return ProcessRunner.RunAsync(exe, args, ProcessCategory.ShellExternal, ct: c);
            }, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { r = new(false, -2, "", "취소됨"); }   // 슬롯 대기 중 취소(종전 = ProcessRunner 가 같은 결과로 바꿔 줌)
        var timing = ExtractRunnerTiming(r.StdOut);
        Volatile.Write(ref _lastRunnerTiming, timing);
        var total = System.Diagnostics.Stopwatch.GetElapsedTime(started);
        var wait = Volatile.Read(ref waitTicks);
        Volatile.Write(ref _lastRunnerGateWaitTicks, wait < 0 ? total.Ticks : wait);   // 슬롯을 못 얻고 끝났으면 전부 대기
        if (total.TotalSeconds >= SlowRunnerSec)
            Program.Log("LocalDepthModel.SlowRunner", new TimeoutException("깊이 모델 러너 " + total.TotalSeconds.ToString("0.00", Inv) + "초(실행 게이트 대기 "
                + LastRunnerGateWaitSec.ToString("0.00", Inv) + "초 포함) · " + (timing.Length > 0 ? timing : "단계 기록 없음")));
        return r.Ok;
    }

    /// <summary>
    /// 🧠 36차 — <see cref="LocalDepthModelOptions.OverlapInputPrep"/>(기본)이면 러너를 먼저 띄워 모델 로드와 입력 PNG 준비를 겹친다: 매니페스트 = 대상 전부,
    /// 사진마다 입력 옆 표지(<see cref="ReadySuffix"/> · <see cref="SkipSuffix"/>)로 넘긴다. 입력이 전부 실패해도 러너는 이미 떠 있다(표지를 받고 곧 끝남).
    /// 사진 여러 장의 모델 칸을 프로세스 1회로 만든다. 사진 옆 사이드카가 있거나 같은 모델 표지의 모델 칸이 있으면 건너뛴다(모델 표지가 다르면 다시 만든다 = 모델 교체).
    /// 시간 상한 = <see cref="LocalDepthModelOptions.TimeoutSec"/> + 사진당 <see cref="LocalDepthModelOptions.PerImageTimeoutSec"/> 초 — 넘으면 프로세스를 끊고 남은 사진은 실패로 집계.
    /// 🧠 38차 — 기본 실행기(· <paramref name="gatedRunner"/>)는 실행 게이트 슬롯을 얻은 시점에 같은 상한을 다시 센다: 게이트 대기는 상한 1회분까지만 기다리고,
    /// 러너는 그와 별개로 상한 1회분을 온전히 받는다. 주입 실행기(<paramref name="runner"/>)는 게이트를 모르므로 종전 그대로(한 번만 센다).
    /// </summary>
    public static async Task<DepthModelBatch> GenerateAllAsync(string ffmpeg, LocalDepthModelOptions options, IReadOnlyList<string> imagePaths, string? cacheDir,
                                                               DepthModelRunner? runner = null, FfmpegRunner? ffmpegRunner = null, CancellationToken ct = default,
                                                               DepthModelGatedRunner? gatedRunner = null)
    {
        ArgumentNullException.ThrowIfNull(ffmpeg);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(imagePaths);
        if (string.IsNullOrWhiteSpace(cacheDir)) return new DepthModelBatch(0, 0, imagePaths.Count, "깊이 맵 캐시 폴더 없음");
        if (options.ModelTag.Length == 0) return new DepthModelBatch(0, 0, imagePaths.Count, "깊이 모델 파일 없음");
        var existing = 0;
        var pending = new List<(string Image, string Target, string Input, string Output)>(imagePaths.Count);
        var work = Path.Combine(Path.GetTempPath(), "pfs_depth_model_" + Guid.NewGuid().ToString("N"));
        CancellationTokenSource? limit = null;
        Task<bool>? early = null;   // 🧠 36차 — 선기동한 러너(입력 준비와 겹쳐 돈다)
        try
        {
            for (var i = 0; i < imagePaths.Count; i++)
            {
                var img = imagePaths[i];
                if (SidecarDepthMapProvider.FindSidecar(img) is not null || FindCurrent(options, cacheDir, img) is not null) { existing++; continue; }
                if (string.IsNullOrWhiteSpace(img) || !File.Exists(img) || DepthSidecarStore.ModelCachePathFor(cacheDir, img) is not { } target) continue;   // 지문 불가 = 실패 집계(아래 차이)
                var n = pending.Count.ToString("0000", Inv);
                pending.Add((img, target, Path.Combine(work, n + ".in.png"), Path.Combine(work, n + ".out.png")));
            }
            var skipped = imagePaths.Count - existing - pending.Count;
            if (pending.Count == 0) return new DepthModelBatch(0, existing, skipped, "");
            Directory.CreateDirectory(work);
            Directory.CreateDirectory(cacheDir);
            var overlap = options.OverlapInputPrep;
            var manifest = new StringBuilder(pending.Count * 160);
            var manifestPath = Path.Combine(work, "manifest.tsv");
            limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var limitToken = limit.Token;
            // 🧠 38차 — 게이트 슬롯을 얻은 시점에 상한을 다시 센다(이미 끊겼으면 무효 · 정리 뒤 늦게 불려도 예외 없음)
            var limitSource = limit;
            var budgetSec = 0.0;
            void RearmAtGateEntry()
            {
                try { limitSource.CancelAfter(TimeSpan.FromSeconds(Volatile.Read(ref budgetSec))); }
                catch (ObjectDisposedException) { }
            }
            DepthModelRunner run = runner ?? (gatedRunner is not null
                ? (exe, a, c) => gatedRunner(exe, a, RearmAtGateEntry, c)
                : (exe, a, c) => DefaultRunAsync(exe, a, RearmAtGateEntry, c));
            if (overlap)
            {
                // 0) 🧠 36차 — 러너 선기동: 매니페스트(대상 전부)를 먼저 쓰고 러너를 띄운다. 모델 로드가 아래 입력 준비와 겹치고, 러너는 사진마다 표지를 기다린다
                for (var i = 0; i < pending.Count; i++) manifest.Append(pending[i].Input).Append('\t').Append(pending[i].Output).Append('\n');
                await File.WriteAllTextAsync(manifestPath, manifest.ToString(), new UTF8Encoding(false), ct).ConfigureAwait(false);
                Volatile.Write(ref budgetSec, options.TimeoutSec + (double)LocalDepthModelOptions.PerImageTimeoutSec * pending.Count);
                limit.CancelAfter(TimeSpan.FromSeconds(budgetSec));
                var earlyArgs = BuildRunnerArgs(options, manifestPath, waitInputs: true);
                early = Task.Run(() => run(options.PythonPath, earlyArgs, limitToken), CancellationToken.None);
            }
            // 1) 사진 → 모델 입력 PNG(렌더와 같은 디코더)
            var prepared = 0;
            var runnerGone = false;
            for (var i = 0; i < pending.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                // 🧠 37차 — 선기동한 러너가 마지막 표지를 받기 전에 이미 끝났다 = 모델 로드 실패 · 시간 상한 등으로 죽었다(정상 러너는 표지를 다 받아야 끝난다).
                //    남은 사진의 입력 PNG 를 만들어도 읽을 프로세스가 없으므로 준비를 멈추고 곧바로 폴백 집계로 간다(사유 = 러너 결과 그대로).
                if (early is { IsCompleted: true }) { runnerGone = true; break; }
                var p = pending[i];
                var args = BuildInputArgs(Path.GetFullPath(p.Image), p.Input);
                var ok = ffmpegRunner is not null
                    ? await ffmpegRunner(ffmpeg, args, ct).ConfigureAwait(false)
                    : (await ProcessRunner.RunAsync(ffmpeg, args, ProcessCategory.LightweightProbe, ct: ct).ConfigureAwait(false)).Ok;
                var ready = ok && File.Exists(p.Input);
                if (overlap) await File.WriteAllBytesAsync(p.Input + (ready ? ReadySuffix : SkipSuffix), [], CancellationToken.None).ConfigureAwait(false);
                if (!ready) continue;
                if (!overlap) manifest.Append(p.Input).Append('\t').Append(p.Output).Append('\n');
                prepared++;
            }
            // 2) 러너 1회(시간 상한 · 호출자 취소와 구분)
            var note = "";
            if (early is null)
            {
                if (prepared == 0) return new DepthModelBatch(0, existing, skipped + pending.Count, "모델 입력 준비 실패(ffmpeg)");
                await File.WriteAllTextAsync(manifestPath, manifest.ToString(), new UTF8Encoding(false), ct).ConfigureAwait(false);
                Volatile.Write(ref budgetSec, options.TimeoutSec + (double)LocalDepthModelOptions.PerImageTimeoutSec * prepared);
                limit.CancelAfter(TimeSpan.FromSeconds(budgetSec));
            }
            try
            {
                var ran = await (early ?? run(options.PythonPath, BuildRunnerArgs(options, manifestPath), limitToken)).ConfigureAwait(false);
                if (!ran) note = "깊이 모델 실행 실패(종료 코드)";
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { note = "깊이 모델 시간 초과"; }
            if (prepared == 0 && !runnerGone) return new DepthModelBatch(0, existing, skipped + pending.Count, "모델 입력 준비 실패(ffmpeg)");
            // 3) 출력 검사 → 모델 칸 + 메타(부분 성공 보존 — 러너가 실패로 끝나도 이미 나온 정상 출력은 쓴다)
            int made = 0, failed = skipped;
            var meta = BuildMeta(options, DateTime.UtcNow);
            for (var i = 0; i < pending.Count; i++)
            {
                var p = pending[i];
                if (!DepthMapInspector.TryInspect(p.Output, out _)) { failed++; continue; }
                File.Move(p.Output, p.Target, overwrite: true);
                if (DepthSidecarStore.ModelMetaPathFor(p.Target) is { } metaPath)
                {
                    var tmp = metaPath + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
                    await File.WriteAllBytesAsync(tmp, meta, ct).ConfigureAwait(false);
                    File.Move(tmp, metaPath, overwrite: true);
                }
                made++;
            }
            if (failed > skipped && note.Length == 0) note = "깊이 모델 출력 불량";
            return new DepthModelBatch(made, existing, failed, note);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or NotSupportedException or System.ComponentModel.Win32Exception)
        {
            Program.Log("LocalDepthModel.Generate", ex);
            return new DepthModelBatch(0, existing, imagePaths.Count - existing, "깊이 모델 실행 불가(" + ex.GetType().Name + ")");
        }
        finally
        {
            if (early is not null)
            {
                // 입력 준비가 취소 · 예외로 끝났으면 표지를 기다리는 러너를 끊고 끝날 때까지 기다린다(작업 폴더 삭제 전).
                // 이미 끝난 러너도 한 번 더 기다려 예외를 관찰한다(러너 실패 + 입력 준비 예외가 겹쳐도 미관찰 예외가 남지 않게).
                try
                {
                    if (!early.IsCompleted) limit?.Cancel();
                    await early.ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException) { }
            }
            limit?.Dispose();
            try { if (Directory.Exists(work)) Directory.Delete(work, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}

/// <summary>
/// 🧠 35차 — 깊이 맵 일괄 생성 파이프라인: 로컬 모델 우선 → 실패 · 미설치 사진만 휴리스틱(<see cref="HeuristicDepthMapGenerator"/>)으로 자동 폴백.
/// 두 출처는 캐시 칸이 달라 서로 덮어쓰지 않으며, 조회(<see cref="SidecarDepthMapProvider.Find"/>)는 사이드카 → 모델 → 휴리스틱 순이다.
/// </summary>
public static class DepthMapPipeline
{
    /// <param name="model">null = 모델 미설정(전부 휴리스틱). <paramref name="modelNoteKo"/> 로 미설정 사유를 그대로 실어 보낼 수 있다.</param>
    public static async Task<DepthPipelineBatch> GenerateAllAsync(string ffmpeg, LocalDepthModelOptions? model, IReadOnlyList<string> imagePaths, string? cacheDir,
                                                                  DepthModelRunner? runner = null, string modelNoteKo = "", CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(ffmpeg);
        ArgumentNullException.ThrowIfNull(imagePaths);
        var note = modelNoteKo ?? "";
        var modelMade = 0;
        if (model is not null)
        {
            var mb = await LocalDepthModelGenerator.GenerateAllAsync(ffmpeg, model, imagePaths, cacheDir, runner, null, ct).ConfigureAwait(false);
            modelMade = mb.Generated;
            note = mb.NoteKo;
        }
        int heuristicMade = 0, failed = 0;
        for (var i = 0; i < imagePaths.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var img = imagePaths[i];
            if (SidecarDepthMapProvider.FindSidecar(img) is not null || DepthSidecarStore.FindCachedModel(cacheDir, img) is not null) continue;   // 사이드카 · 모델 칸(방금 만든 것 포함)
            if (DepthSidecarStore.FindCached(cacheDir, img) is not null) continue;                                                              // 기존 휴리스틱 칸
            if (await HeuristicDepthMapGenerator.GenerateAsync(ffmpeg, img, cacheDir, false, ct).ConfigureAwait(false) is not null) heuristicMade++;
            else failed++;
        }
        var existing = imagePaths.Count - modelMade - heuristicMade - failed;   // 사이드카 · 기존 모델 칸 · 기존 휴리스틱 칸
        return new DepthPipelineBatch(modelMade, heuristicMade, Math.Max(0, existing), failed, note);
    }
}
