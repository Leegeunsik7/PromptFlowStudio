using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

namespace PromptFlowStudio.Services.Render;

/// <summary>
/// [PromptFlowStudio] ⚡ 하드웨어 인코딩 실행기 — 합본·마스터링·프리뷰·포토 스토리의 <c>libx264</c> 인자를 실행 직전에
/// <c>h264_nvenc -preset p4 -rc vbr -cq 20 -b:v 0</c> 로 바꿔 돌리고, 실패하면 같은 작업을 원래 <c>libx264</c> 인자로 즉시 다시 돌린다(무중단 폴백).
///   ▸ 인자 빌더(<c>Build*Args</c>)는 손대지 않는다 — 치환은 실행 경계 한 곳에서만 일어나므로 CPU 경로가 항상 그대로 남아 있다.
///   ▸ 감지: <see cref="HardwareAccelDetector"/> 1회 캐싱(<c>ffmpeg -encoders</c> + 1프레임 실검증). NVENC 가 아니면 원본 인자 그대로 통과.
///   ▸ GPU 실패 후 CPU 가 성공하는 일이 <see cref="DemoteAfterFailures"/>회 연속이면 세션 동안 CPU 로 고정(<see cref="HardwareAccelDetector.MarkFailed"/>).
///     GPU·CPU 가 함께 실패한 작업(입력 문제)은 인코더 탓으로 세지 않는다.
///   ▸ <see cref="Enabled"/> 기본 false — 앱 시작(<see cref="EnableForApp"/>)에서만 켠다. 테스트·주입 실행기 경로는 영향 0.
/// </summary>
public sealed class GpuEncodeRunner
{
    /// <summary>앱 공용 인스턴스(공용 감지기 + 기본 프로세스 실행기).</summary>
    public static GpuEncodeRunner Shared { get; } = new(HardwareAccelDetector.Shared, null);

    /// <summary>마스터링 기본 NVENC 품질 — <c>-preset p4 -cq 20</c>.</summary>
    public const string NvencEncoder = "h264_nvenc", SoftwareEncoder = "libx264", MasterPreset = "p4", FastPreset = "p1", SlowPreset = "p6";
    public const int MasterCq = 20;
    /// <summary>이 값 이상의 CRF(저화질 프리뷰)는 CQ 로 그대로 옮긴다 — 프리뷰를 일부러 고화질로 올리지 않는다.</summary>
    public const int PreviewCrfFloor = 24;
    /// <summary>GPU 실패 → CPU 성공이 이만큼 연속되면 세션 CPU 고정.</summary>
    public const int DemoteAfterFailures = 2;
    /// <summary>동시 NVENC 인코딩 상한 — 넘치는 작업은 CPU 로 바로 돌린다.</summary>
    public const int MaxConcurrentGpuEncodes = 4;

    private readonly HardwareAccelDetector _detector;
    private readonly FfmpegRunner _inner;
    private readonly SemaphoreSlim _sessions = new(MaxConcurrentGpuEncodes, MaxConcurrentGpuEncodes);
    private int _streak;
    private long _gpuRuns, _fallbacks;
    private volatile bool _enabled;

    /// <param name="detector">GPU 인코더 감지기.</param>
    /// <param name="inner">실제 ffmpeg 실행기(null = <see cref="Engines.ProcessRunner"/>).</param>
    /// <param name="enabled">치환 사용 여부(공용 인스턴스는 앱 시작 때 켠다).</param>
    public GpuEncodeRunner(HardwareAccelDetector detector, FfmpegRunner? inner, bool enabled = false)
    {
        ArgumentNullException.ThrowIfNull(detector);
        _detector = detector;
        _inner = inner ?? DefaultRunAsync;
        _enabled = enabled;
    }

    /// <summary>NVENC 치환 사용 여부.</summary>
    public bool Enabled { get => _enabled; set => _enabled = value; }

    /// <summary>GPU 로 끝난 인코딩 수 · GPU 실패 뒤 CPU 로 구제한 수.</summary>
    public long GpuRuns => Interlocked.Read(ref _gpuRuns);
    public long CpuFallbacks => Interlocked.Read(ref _fallbacks);

    /// <summary>현재 실제로 쓰이는 인코더 이름(<c>h264_nvenc</c> | <c>libx264</c>).</summary>
    public string ActiveEncoder => _enabled && _detector.Active == GpuEncoderVendor.Nvenc ? NvencEncoder : SoftwareEncoder;

    /// <summary>앱 시작 1회 — 치환을 켜고 인코더 감지를 백그라운드로 미리 돌려 캐싱한다(첫 렌더가 감지를 기다리지 않게).</summary>
    public static void EnableForApp()
    {
        Shared.Enabled = true;
        _ = Task.Run(static async () =>
        {
            try { await HardwareAccelDetector.Shared.DetectAsync().ConfigureAwait(false); }
            catch (Exception ex) { Program.Log("GpuEncode.Warmup", ex); }
        });
    }

    /// <summary>libx264 프리셋 → NVENC 프리셋(<c>ultrafast/superfast</c> = p1 · <c>slow</c> 이하 = p6 · 그 외 = p4).</summary>
    public static string MapPreset(string? x264Preset) => x264Preset switch
    {
        "ultrafast" or "superfast" => FastPreset,
        "slow" or "slower" or "veryslow" or "placebo" => SlowPreset,
        _ => MasterPreset,
    };

    /// <summary>CRF → NVENC CQ — 본 렌더(CRF &lt; <see cref="PreviewCrfFloor"/>)는 <see cref="MasterCq"/>, 저화질 프리뷰는 같은 값 유지(상한 51).</summary>
    public static int MapCq(int crf) => crf >= PreviewCrfFloor ? Math.Min(crf, 51) : MasterCq;

    /// <summary>
    /// <c>-c:v libx264 [-preset X] [-crf N]</c> → <c>-c:v h264_nvenc -preset pN -rc vbr -cq Q -b:v 0</c>. x264 전용 옵션(<c>-tune</c> · <c>-x264-params</c> · <c>-x264opts</c>)은 버린다.
    /// 바꿀 것이 없거나(libx264 없음) NVENC 가 받을 수 없는 구성(2-pass · yuv420p/nv12 외 픽셀 포맷)은 null → 원본 인자 그대로 실행.
    /// </summary>
    public static string[]? RewriteForNvenc(IReadOnlyList<string> args)
    {
        ArgumentNullException.ThrowIfNull(args);
        var found = false;
        for (var i = 0; i + 1 < args.Count; i++)
        {
            var a = args[i];
            if (IsVideoCodecFlag(a) && string.Equals(args[i + 1], SoftwareEncoder, StringComparison.Ordinal)) found = true;
            else if (a is "-pass" or "-passlogfile") return null;
            else if (a is "-pix_fmt" && args[i + 1] is not ("yuv420p" or "nv12")) return null;
        }
        if (!found) return null;

        var o = new List<string>(args.Count + 6);
        var inEncode = false;   // 현재 출력의 libx264 를 NVENC 로 바꾼 뒤 ~ 그 출력 파일명까지
        for (var i = 0; i < args.Count; i++)
        {
            var a = args[i];
            var hasValue = i + 1 < args.Count;
            if (hasValue && IsVideoCodecFlag(a))
            {
                inEncode = string.Equals(args[i + 1], SoftwareEncoder, StringComparison.Ordinal);
                o.Add(a);
                o.Add(inEncode ? NvencEncoder : args[i + 1]);
                i++;
                if (inEncode && !HasOption(args, i + 1, "-preset")) { o.Add("-preset"); o.Add(MasterPreset); }
                continue;
            }
            if (inEncode && hasValue)
            {
                if (a is "-preset" or "-preset:v") { o.Add("-preset"); o.Add(MapPreset(args[i + 1])); i++; continue; }
                if (a is "-crf" or "-crf:v")
                {
                    var cq = int.TryParse(args[i + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var crf) ? MapCq(crf) : MasterCq;
                    o.Add("-rc"); o.Add("vbr"); o.Add("-cq"); o.Add(cq.ToString(CultureInfo.InvariantCulture)); o.Add("-b:v"); o.Add("0");
                    i++;
                    continue;
                }
                if (a is "-tune" or "-tune:v" or "-x264-params" or "-x264opts") { i++; continue; }
            }
            o.Add(a);
        }
        return o.ToArray();
    }

    private static bool IsVideoCodecFlag(string a) => a is "-c:v" or "-codec:v" or "-vcodec" or "-c:v:0";

    /// <summary><paramref name="from"/> 이후, 다음 <c>-c:v</c> 전까지 옵션이 있는지.</summary>
    private static bool HasOption(IReadOnlyList<string> args, int from, string name)
    {
        for (var i = from; i < args.Count; i++)
        {
            if (IsVideoCodecFlag(args[i])) return false;
            if (string.Equals(args[i], name, StringComparison.Ordinal)) return true;
        }
        return false;
    }

    /// <summary>
    /// ffmpeg 실행 — NVENC 사용 가능하면 치환 인자로 먼저, 실패하면 원본(libx264) 인자로 재실행. 취소는 재실행하지 않는다.
    /// <see cref="FfmpegRunner"/> 시그니처와 같아 그대로 실행기로 넘길 수 있다.
    /// </summary>
    public async Task<bool> RunAsync(string ffmpegExe, IReadOnlyList<string> args, CancellationToken ct)
    {
        if (!_enabled) return await _inner(ffmpegExe, args, ct).ConfigureAwait(false);
        string[]? gpu = null;
        try
        {
            if (await _detector.DetectAsync(ct).ConfigureAwait(false) == GpuEncoderVendor.Nvenc) gpu = RewriteForNvenc(args);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { Program.Log("GpuEncode.Detect", ex); }
        // NVENC 동시 세션 한도(드라이버별 5~8) 보호 — 자리가 없으면 기다리지 않고 이 작업만 libx264 로 돌린다(병렬 클립 렌더 유지)
        if (gpu is null || !_sessions.Wait(0, CancellationToken.None)) return await _inner(ffmpegExe, args, ct).ConfigureAwait(false);
        bool gpuOk;
        try { gpuOk = await _inner(ffmpegExe, gpu, ct).ConfigureAwait(false); }
        finally { _sessions.Release(); }
        if (gpuOk)
        {
            Interlocked.Increment(ref _gpuRuns);
            Volatile.Write(ref _streak, 0);
            return true;
        }
        if (ct.IsCancellationRequested) return false;

        // 🛟 NVENC 실패(VRAM 고갈 · 세션 한도 · 드라이버) → 같은 작업을 원래 libx264 인자로 무중단 재실행
        var ok = await _inner(ffmpegExe, args, ct).ConfigureAwait(false);
        if (ok)
        {
            Interlocked.Increment(ref _fallbacks);
            if (Interlocked.Increment(ref _streak) >= DemoteAfterFailures)
            {
                _detector.MarkFailed();
                Program.Log("GpuEncode.Fallback", new InvalidOperationException("h264_nvenc 연속 실패 — 이번 세션은 libx264 로 고정"));
            }
        }
        return ok;
    }

    private static async Task<bool> DefaultRunAsync(string exe, IReadOnlyList<string> args, CancellationToken ct)
    {
        var r = await Engines.ProcessRunner.RunAsync(exe, args, ct: ct).ConfigureAwait(false);
        return r.Ok && r.ExitCode == 0;
    }
}
