using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

namespace PromptFlowStudio.Services.Render;

/// <summary>
/// [PromptFlowStudio] ⚡ 하드웨어 인코딩 실행기 — 합본·마스터링·프리뷰·포토 스토리의 <c>libx264</c> 인자를 실행 직전에
/// <c>h264_nvenc -preset p3 -rc vbr -cq 18 -b:v 0</c> 로 바꿔 돌리고, 실패하면 같은 작업을 원래 <c>libx264</c> 인자로 즉시 다시 돌린다(무중단 폴백).
///   ▸ 인자 빌더(<c>Build*Args</c>)는 손대지 않는다 — 치환은 실행 경계 한 곳에서만 일어나므로 CPU 경로가 항상 그대로 남아 있다.
///   ▸ 감지: <see cref="HardwareAccelDetector"/> 1회 캐싱(<c>ffmpeg -encoders</c> + 1프레임 실검증). NVENC 가 아니면 원본 인자 그대로 통과.
///   ▸ GPU 실패 후 CPU 가 성공하는 일이 <see cref="DemoteAfterFailures"/>회 연속이면 세션 동안 CPU 로 고정(<see cref="HardwareAccelDetector.MarkFailed"/>).
///     GPU·CPU 가 함께 실패한 작업(입력 문제)은 인코더 탓으로 세지 않는다.
///   ▸ ⏱ 스마트 길이 라우팅: <see cref="ShortClipThresholdSec"/>초 미만 개별 컷·포토 스토리 조각은 libx264 그대로(세션 초기화 > 인코딩 시간), 그 이상 합본·마스터링만 NVENC.
///   ▸ <see cref="Enabled"/> 기본 false — 앱 시작(<see cref="EnableForApp"/>)에서만 켠다. 테스트·주입 실행기 경로는 영향 0.
/// </summary>
public sealed class GpuEncodeRunner
{
    /// <summary>앱 공용 인스턴스(공용 감지기 + 기본 프로세스 실행기).</summary>
    public static GpuEncodeRunner Shared { get; } = new(HardwareAccelDetector.Shared, null, enabled: false, ProbeDurationAsync);

    /// <summary>
    /// ⏱ 스마트 길이 임계치(초) — 이보다 짧은 개별 컷·포토 스토리 조각은 NVENC 세션 초기화 비용이 인코딩 시간보다 커서 libx264 가 더 빠르다(실측 2~4초 컷 104ms 대 460ms).
    /// 이 값 이상(전체 합본·마스터링 패스 · 실측 6.5초 대 75초)과 길이 불명 작업만 <c>h264_nvenc</c> 로 보낸다.
    /// </summary>
    public const double ShortClipThresholdSec = 5.0;

    /// <summary>
    /// 마스터링 기본 NVENC 품질 — <c>-preset p3 -cq 18</c>(tune 미지정 = 드라이버 기본 hq · AQ 미사용).
    /// p4 → p2: 24초 1080p 자막 번인 실측 −0.3초(−10%) · SSIM 0.9841 → 0.9835(−0.0006) · 크기 +20%.
    /// 🛡 CQ 20 → 18(무손실 번인 기준본 대비 · 5회 교차 중앙값): p2 cq18 2.78초(p2 cq20 2.71초 · p4 cq20 3.13초) · 장면 SSIM 0.9844/PSNR 47.47
    ///   (p4 0.9831/46.93) · 자막 띠 SSIM 0.9848(p4 0.9831) · 어두운 그라데이션 PSNR 64.16(p4 63.80) — 속도는 p2 그대로, 화질은 p4 이상.
    ///   <c>-spatial-aq 1</c> 은 비트를 평탄부로 옮겨 얇은 자막 외곽선 띠 SSIM 을 0.9831 로 깎고, <c>-temporal-aq</c>(+ rc-lookahead)는 +1.1~1.8초라 쓰지 않는다.
    /// 🛡 26차 p2 → p3(같은 번인 입력 · 같은 그레인의 무손실 번인 기준본 대비): 번인 8회 교차 중앙값 1.89초 → 1.88초(차이 없음) · 크기 +0.06% ·
    ///   SSIM 0.97759 → 0.97791 · PSNR 46.08 → 46.11 dB · 자막 띠 SSIM 0.98051 → 0.98080. 전 구간(605프레임) 종전 기준본 대비 0.9710/44.72 → 0.9714/44.78.
    ///   기각: p4(PSNR ↓) · <c>-bf 2</c>(자막 띠 ↓) · <c>-multipass</c>/<c>-rc-lookahead</c>(변화 없음) · <c>-maxrate</c> 상향/CQ 16(크기 +18~63% · 종전 기준본 수치 ↓).
    /// </summary>
    public const string NvencEncoder = "h264_nvenc", SoftwareEncoder = "libx264", MasterPreset = "p3", FastPreset = "p1", SlowPreset = "p6";
    public const int MasterCq = 18;
    /// <summary>이 값 이상의 CRF(저화질 프리뷰)는 CQ 로 그대로 옮긴다 — 프리뷰를 일부러 고화질로 올리지 않는다.</summary>
    public const int PreviewCrfFloor = 24;
    /// <summary>GPU 실패 → CPU 성공이 이만큼 연속되면 세션 CPU 고정.</summary>
    public const int DemoteAfterFailures = 2;
    /// <summary>
    /// 동시 NVENC 인코딩 상한 — 넘치는 작업은 기다리지 않고 CPU 로 바로 돌린다.
    /// 2 = 노트북 RTX 5050(8GB · NVENC 엔진 1기)에서 세션을 더 열어도 엔진을 시분할할 뿐 처리량은 늘지 않고 세션별 VRAM·드라이버 세션 오류 위험만 커진다.
    /// </summary>
    public const int MaxConcurrentGpuEncodes = 2;

    private readonly HardwareAccelDetector _detector;
    private readonly FfmpegRunner _inner;
    private readonly SemaphoreSlim _sessions = new(MaxConcurrentGpuEncodes, MaxConcurrentGpuEncodes);
    private readonly Func<string, string, CancellationToken, Task<double?>>? _durationProbe;
    private int _streak;
    private long _gpuRuns, _fallbacks, _shortCpuRuns;
    private volatile bool _enabled;

    /// <param name="detector">GPU 인코더 감지기.</param>
    /// <param name="inner">실제 ffmpeg 실행기(null = <see cref="Engines.ProcessRunner"/>).</param>
    /// <param name="enabled">치환 사용 여부(공용 인스턴스는 앱 시작 때 켠다).</param>
    /// <param name="durationProbe">입력 파일 길이(초) 조회(ffmpeg 경로 · 입력 경로) — null 이면 인자에 적힌 <c>-t</c> 만으로 판단한다(프로세스 0회).</param>
    public GpuEncodeRunner(HardwareAccelDetector detector, FfmpegRunner? inner, bool enabled = false,
        Func<string, string, CancellationToken, Task<double?>>? durationProbe = null)
    {
        ArgumentNullException.ThrowIfNull(detector);
        _detector = detector;
        _inner = inner ?? DefaultRunAsync;
        _enabled = enabled;
        _durationProbe = durationProbe;
    }

    /// <summary>길이 임계치(<see cref="ShortClipThresholdSec"/>) 미만이라 NVENC 를 건너뛰고 libx264 로 바로 돌린 인코딩 수.</summary>
    public long ShortClipCpuRuns => Interlocked.Read(ref _shortCpuRuns);

    /// <summary>NVENC 로 보낼 길이인지 — 길이 불명(null)은 종전대로 NVENC(긴 합본을 CPU 로 떨어뜨리지 않는다).</summary>
    public static bool ShouldUseNvenc(double? outputSeconds) => outputSeconds is not { } s || s >= ShortClipThresholdSec;

    /// <summary>
    /// 인자에 적힌 출력 길이(초) — 마지막 <c>-i</c> 뒤의 <c>-t</c>(출력 제한)가 우선, 없으면 비디오/이미지 입력 쪽 <c>-t</c>(<c>-loop 1 -t N -i 사진</c>) 중 최댓값
    /// (오디오 전용 입력에 걸린 <c>-t</c> 는 제외). 없거나 해석 불가는 null.
    /// </summary>
    public static double? ExplicitOutputSeconds(IReadOnlyList<string> args)
    {
        ArgumentNullException.ThrowIfNull(args);
        var lastInput = -1;
        for (var i = 0; i + 1 < args.Count; i++) if (args[i] is "-i") lastInput = i;
        double? input = null, output = null;
        double frames = 0, rate = 0;
        for (var i = 0; i + 1 < args.Count; i++)
        {
            var a = args[i];
            if (i > lastInput && a is "-frames:v" or "-vframes") { _ = double.TryParse(args[i + 1], NumberStyles.Float, CultureInfo.InvariantCulture, out frames); continue; }
            if (i > lastInput && a is "-r" or "-r:v") { _ = double.TryParse(args[i + 1], NumberStyles.Float, CultureInfo.InvariantCulture, out rate); continue; }
            if (a is not "-t" || !TryParseSeconds(args[i + 1], out var s)) continue;
            if (i > lastInput) output = s;
            else if (IsAudioOnlyInput(NextInputAfter(args, i))) continue;   // 🎵 BGM/나레이션 입력 제한(-t 120 -i bgm.mp3)은 영상 길이가 아니다
            else if (input is not { } cur || s > cur) input = s;
        }
        // 포토 스토리 조각: `-frames:v N … -r 24` — 프레임 수 ÷ 출력 fps
        if (output is null && frames > 0 && rate > 0) output = frames / rate;
        // 🏁 19차 — 입력 -t 는 그 입력의 길이일 뿐: 길이 표기 없는 영상 파일 입력(본편)이 함께 있으면 출력 길이가 아니다
        //    (아웃트로 = 본편 + 로고 -loop 1 -t 1.5 → 1.5초 단편으로 오인해 25초 재인코딩이 libx264 로 빠지던 결함 · 실측 7.3초). → 실측 합산으로.
        if (output is null && input is not null && HasUnboundedVideoInput(args)) return null;
        return output ?? input;
    }

    /// <summary>
    /// 입력 옵션에 <c>-t</c> 가 없는 영상 파일 입력이 있는지 — 오디오 전용(<see cref="IsAudioOnlyInput"/>) · 정지 이미지(루프 없으면 1프레임) ·
    /// lavfi 소스(길이는 소스 인자 안)는 제외. 이런 입력의 길이는 인자만으로 알 수 없다.
    /// </summary>
    internal static bool HasUnboundedVideoInput(IReadOnlyList<string> args)
    {
        var optStart = 0;
        for (var i = 0; i + 1 < args.Count; i++)
        {
            if (args[i] is not "-i") continue;
            var path = args[i + 1];
            var bounded = IsAudioOnlyInput(path) || IsStillImageInput(path);
            for (var j = optStart; !bounded && j + 1 < i; j++)
                if (args[j] is "-t" || (args[j] is "-f" && args[j + 1] is "lavfi")) bounded = true;
            if (!bounded) return true;
            optStart = i + 2;
        }
        return false;
    }

    /// <summary>정지 이미지 입력(<c>.png/.jpg/.jpeg/.webp/.bmp/.gif/.tif/.tiff</c>).</summary>
    private static bool IsStillImageInput(string path)
    {
        var ext = System.IO.Path.GetExtension(path.AsSpan());
        return ext.Equals(".png", StringComparison.OrdinalIgnoreCase) || ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase) || ext.Equals(".webp", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".bmp", StringComparison.OrdinalIgnoreCase) || ext.Equals(".gif", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".tif", StringComparison.OrdinalIgnoreCase) || ext.Equals(".tiff", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 오디오 전용 입력(BGM · 나레이션 · 효과음)인지 — 확장자 <c>.mp3/.wav/.m4a/.aac/.ogg/.flac</c>. 이런 입력의 길이는 출력 영상 길이 판정에서 뺀다
    /// (3초 컷 + 2분 BGM 을 123초로 세어 단편 작업이 NVENC 로 빠지던 오차 교정).
    /// </summary>
    public static bool IsAudioOnlyInput(string? path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        var ext = System.IO.Path.GetExtension(path.AsSpan());
        return ext.Equals(".mp3", StringComparison.OrdinalIgnoreCase) || ext.Equals(".wav", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".m4a", StringComparison.OrdinalIgnoreCase) || ext.Equals(".aac", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".ogg", StringComparison.OrdinalIgnoreCase) || ext.Equals(".flac", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary><paramref name="from"/> 뒤에 처음 나오는 <c>-i</c> 의 입력 경로(입력 옵션이 적용되는 대상). 없으면 null.</summary>
    private static string? NextInputAfter(IReadOnlyList<string> args, int from)
    {
        for (var i = from + 1; i + 1 < args.Count; i++) if (args[i] is "-i") return args[i + 1];
        return null;
    }

    private static bool TryParseSeconds(string text, out double seconds)
    {
        if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out seconds)) return seconds > 0;
        if (TimeSpan.TryParse(text, CultureInfo.InvariantCulture, out var ts)) { seconds = ts.TotalSeconds; return seconds > 0; }
        seconds = 0;
        return false;
    }

    /// <summary>
    /// 이 작업의 출력 길이 추정 — ① 인자의 명시적 <c>-t</c>(최우선) ② 없으면 비디오/이미지 <c>-i</c> 입력들의 실측 길이 합(이어 붙이는 합본 기준).
    /// 오디오 전용 입력(<see cref="IsAudioOnlyInput"/> — BGM · 나레이션)은 프로브도 합산도 하지 않는다. 비디오/이미지 입력 하나라도 길이를 모르면(concat 목록 · lavfi · 프로브 실패) null.
    /// </summary>
    private async Task<double?> EstimateOutputSecondsAsync(string ffmpegExe, IReadOnlyList<string> args, CancellationToken ct)
    {
        if (ExplicitOutputSeconds(args) is { } t) return t;
        if (_durationProbe is null) return null;
        double total = 0;
        var inputs = 0;
        for (var i = 0; i + 1 < args.Count; i++)
        {
            if (args[i] is not "-i" || IsAudioOnlyInput(args[i + 1])) continue;   // 🎵 오디오 전용 입력은 영상 길이가 아니다
            if (await _durationProbe(ffmpegExe, args[i + 1], ct).ConfigureAwait(false) is not { } d || d <= 0) return null;
            total += d;
            inputs++;
            if (total >= ShortClipThresholdSec) return total;   // 이미 임계치 이상 — 나머지 입력은 볼 필요 없다
        }
        return inputs == 0 ? null : total;
    }

    /// <summary>공용 인스턴스의 길이 조회 — 🗂 <see cref="MediaProbeCache"/> 통합 프로브(합본 서비스가 이미 조회한 컷은 프로세스 0회).</summary>
    private static async Task<double?> ProbeDurationAsync(string ffmpegExe, string input, CancellationToken ct)
        => (await MediaProbeCache.Shared.GetAsync(ffmpegExe, input, ct).ConfigureAwait(false))?.DurationSec;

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

    /// <summary>libx264 프리셋 → NVENC 프리셋(<c>ultrafast/superfast</c> = p1 · <c>slow</c> 이하 = p6 · 그 외 = <see cref="MasterPreset"/>).</summary>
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
        var gpu = await PlanGpuArgsAsync(ffmpegExe, args, countShort: true, ct).ConfigureAwait(false);
        // NVENC 동시 세션 한도 보호(상한 2) — 자리가 없으면 기다리지 않고 이 작업만 libx264 로 돌린다(병렬 클립 렌더 유지)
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

    /// <summary>
    /// ♻ 실행 계획 — <see cref="RunAsync"/> 가 이 인자로 처음 실행할 인자(NVENC 치환 · 스마트 길이 라우팅 반영). 치환하지 않으면 원본 그대로.
    /// 세션 자리 부족 · GPU 실패 폴백(실행 시점 사정)은 반영하지 않는다 — 캐시 키용(실제 인코더 확인은 호출자 몫). 카운터는 올리지 않는다.
    /// </summary>
    public async Task<IReadOnlyList<string>> PlanAsync(string ffmpegExe, IReadOnlyList<string> args, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(args);
        if (!_enabled) return args;
        return (IReadOnlyList<string>?)await PlanGpuArgsAsync(ffmpegExe, args, countShort: false, ct).ConfigureAwait(false) ?? args;
    }

    /// <summary>NVENC 치환 인자(감지 · 길이 라우팅 통과 시) — 아니면 null. 감지 예외는 기록만(종전 동작: 그 시점까지 정해진 값 유지).</summary>
    private async Task<string[]?> PlanGpuArgsAsync(string ffmpegExe, IReadOnlyList<string> args, bool countShort, CancellationToken ct)
    {
        if (!_enabled) return null;
        string[]? gpu = null;
        try
        {
            if (await _detector.DetectAsync(ct).ConfigureAwait(false) == GpuEncoderVendor.Nvenc) gpu = RewriteForNvenc(args);
            // ⏱ 스마트 길이 라우팅 — 5초 미만 단편 컷·조각은 NVENC 세션 초기화가 손해라 CPU 초고속 경로 유지(합본·마스터링만 GPU)
            if (gpu is not null && !ShouldUseNvenc(await EstimateOutputSecondsAsync(ffmpegExe, args, ct).ConfigureAwait(false)))
            {
                gpu = null;
                if (countShort) Interlocked.Increment(ref _shortCpuRuns);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { Program.Log("GpuEncode.Detect", ex); }
        return gpu;
    }

    private static async Task<bool> DefaultRunAsync(string exe, IReadOnlyList<string> args, CancellationToken ct)
    {
        var r = await Engines.ProcessRunner.RunAsync(exe, args, ct: ct).ConfigureAwait(false);
        return r.Ok && r.ExitCode == 0;
    }
}
