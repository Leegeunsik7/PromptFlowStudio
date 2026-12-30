using System.Globalization;
using System.Text;
using PromptFlowStudio.Services.AI;
using PromptFlowStudio.Services.Engines;
using PromptFlowStudio.Services.Export;
using PromptFlowStudio.Services.Storyboard;

namespace PromptFlowStudio.Services.Render;

/// <summary>컷 스트림 규격(ffprobe) — 하이브리드 합본의 직통 복사 판정용. 오디오가 없으면 <see cref="AudioCodec"/> null.</summary>
public sealed record StitchStreamSpec(string VideoCodec, string? PixFmt, string? AudioCodec, int AudioSampleRate, int AudioChannels);

/// <summary>BGM 덕킹 구간(초) — 자막/나레이션이 활성인 합본 타임라인 구간 [Start, End).</summary>
public readonly record struct AudioDuckWindow(double StartSec, double EndSec);

/// <summary>
/// 🎚 방송 마스터링 — ① 컷별 카메라 모션 선렌더(<see cref="MotionFilterCompiler"/>) ② 자막/나레이션 구간 BGM 사이드체인 덕킹(−8dB · 어택/릴리즈 0.15초)
/// ③ 마스터 리미터(<c>alimiter</c> 피크 클리핑 방지). 모두 실패 격리 — 모션 실패 컷은 원본, 마스터링 믹스 실패는 종전 BGM 믹스로 폴백.
/// </summary>
public sealed partial class FFmpegVideoStitchService
{
    /// <summary>덕킹 시 BGM 게인(−8dB = 10^(−8/20)).</summary>
    public const double DuckGain = 0.398;
    /// <summary>덕킹 어택(구간 시작 전 감쇠 램프) · 릴리즈(구간 종료 후 복원 램프) 길이(초).</summary>
    public const double DuckAttackSec = 0.15, DuckReleaseSec = 0.15;
    /// <summary>덕킹 식 길이 상한 — 병합 후에도 구간이 이보다 많으면 첫 구간~끝 구간을 하나로 묶는다.</summary>
    public const int MaxDuckWindows = 48;
    /// <summary>마스터 리미터 — 천장 0.95(≈ −0.45dBFS) · <c>level=0</c>(자동 메이크업 게인 금지 — 믹스 레벨 불변).</summary>
    public const string MasterLimiterFilter = "alimiter=limit=0.95:attack=5:release=50:level=0";

    // ───────────── 📺 방송 표준 라우드니스(EBU R128) · 적응형 화질 · 대사 대역 EQ 덕킹 ─────────────

    /// <summary>📺 EBU R128 라우드니스 정규화 — 통합 −14 LUFS · 트루 피크 −1.0 dBTP · 라우드니스 범위 11 LU(스트리밍 플랫폼 공통 목표).</summary>
    public const string LoudnessNormalizeFilter = "loudnorm=I=-14:TP=-1.0:LRA=11";
    /// <summary>
    /// 📺 44차 — 1차 측정 전용 BS.1770 계측기(<c>ebur128</c> · 프레임 로그 끔 · 오디오 그대로 통과). <c>loudnorm</c> 내장 계측은 페이드 인/아웃이 있는 믹스를
    /// 0.2~0.3 LU 낮게 읽어(실측: 마스터 −36.19 vs ebur128 −35.9 · 독립 BS.1770-4 구현이 ebur128 과 일치) 2패스 선형 게인이 그만큼 커졌다(완성 파일 −13.7 LUFS).
    /// 측정 그래프에만 들어가고 완성 믹스 인자에는 없다. 넣어도 <c>loudnorm</c> JSON 은 바이트 단위로 같다(실측).
    /// </summary>
    public const string LoudnessMeterFilter = "ebur128=framelog=quiet";
    /// <summary>44차 — 계측 정렬 문턱(LU): ebur128 요약(소수 1자리)이 <c>loudnorm</c> 측정보다 이만큼 이상 높을 때만 measured_I 를 올린다(반올림 ±0.05 흡수).</summary>
    public const double MeterAlignDeadbandLu = 0.05;
    /// <summary>
    /// 📺 30차 — 출력단 트루 피크 안전 리미터(천장 0.75 ≈ −2.5 dBFS · 어택 1ms · 메이크업 게인 없음). 납품 상한은 −1.0 dBTP
    /// (<see cref="PhotoStoryDeliveryGate.MaxTruePeakDb"/>)인데 <c>loudnorm TP=-1.0</c> 뒤의 44.1kHz 복원 · AAC 192k 인코딩 오버슈트로 완성 파일이 상한을 넘었다
    /// (실측: 킥 드럼형 BGM −0.3 ~ 0.0 dBTP → 이 리미터 뒤 −1.3 dBTP). <c>loudnorm</c> 목표 자체를 낮추면 2패스 선형 정규화가 동적 모드로 떨어져
    /// 덕킹(−8dB)이 줄어들므로(실측 8 → 5dB) 목표는 그대로 두고 뒤에서 피크만 누른다. 잡음 버스트 같은 극단 소스는 그래도 넘을 수 있다 → 납품 게이트가 실측으로 잡는다.
    /// </summary>
    public const string MasterTruePeakGuardFilter = "alimiter=limit=0.75:attack=1:release=50:level=0";
    /// <summary>출력단 꼬리 — 44.1kHz 복원 → <see cref="MasterTruePeakGuardFilter"/>.</summary>
    private const string MasterOutputTail = ",aresample=44100," + MasterTruePeakGuardFilter;
    /// <summary>
    /// 오디오 최종 출력단 — 리미터(피크 안전망) → <see cref="LoudnessNormalizeFilter"/> → 44.1kHz 복원 → <see cref="MasterTruePeakGuardFilter"/>.
    /// <c>loudnorm</c> 은 트루 피크 측정을 위해 내부에서 192kHz 로 올리므로 뒤에서 표준 샘플레이트로 되돌린다(AAC 192kHz 출력 방지).
    /// </summary>
    public const string MasterOutputChain = MasterLimiterFilter + "," + LoudnessNormalizeFilter + MasterOutputTail;

    /// <summary><c>loudnorm</c> 1차 측정값(입력 통합 라우드니스 · 트루 피크 · 라우드니스 범위 · 게이트 임계 · 목표 오프셋).</summary>
    public sealed record LoudnessMeasurement(double InputI, double InputTp, double InputLra, double InputThresh, double TargetOffset);

    /// <summary>라우드니스 측정기 — <paramref name="measureArgs"/>(<see cref="BuildLoudnessMeasureArgs"/>)를 돌려 stderr 의 JSON 을 파싱. null = 측정 실패.</summary>
    public delegate Task<LoudnessMeasurement?> FfmpegLoudnessProber(string ffmpegExe, IReadOnlyList<string> measureArgs, CancellationToken ct);

    /// <summary>
    /// 📺 라우드니스 측정기. null 이면 기본 실행기일 때만 실측(주입 실행기 = 측정 생략 → 단일 패스 <see cref="LoudnessNormalizeFilter"/>).
    /// 실측이 되면 2패스 선형 정규화(<c>linear=true</c>) — 믹스 전체에 일정한 게인만 걸어 덕킹(−8dB)·페이드 같은 의도한 음량 변화를 보존한다.
    /// 단일 패스(동적 모드)는 3초 창으로 음량을 따라가며 평준화하므로 BGM 만 있는 영상에서는 덕킹을 되돌려 버린다.
    /// </summary>
    public FfmpegLoudnessProber? LoudnessProber { get; init; }

    /// <summary>
    /// ♻ 하이브리드 렌더 세그먼트 캐시 폴더(휩 팬 묶음 · 모션 세그먼트) — null = 끔(기본). <see cref="SegmentSourceKey"/> 와 함께 설정해야 동작한다.
    /// 자막 문구만 바꾼 재렌더처럼 입력 컷 · 인자가 같으면 세그먼트 재인코딩(실측 휩 팬 2컷 묶음 NVENC 1.18초)을 파일 복사로 대신한다(같은 바이트 → 프레임 · PTS 동일).
    /// </summary>
    public string? SegmentCacheDir { get; set; }

    /// <summary>세그먼트 입력 클립(전체 경로) → 내용 키(컷 캐시 키 · 같은 내용 = 같은 키). null 반환 = 그 입력은 내용 보증 불가 → 그 세그먼트는 캐시하지 않는다.</summary>
    public Func<string, string?>? SegmentSourceKey { get; set; }

    private int _segmentCacheHits;

    /// <summary>이번 인스턴스에서 캐시로 대신한 렌더 세그먼트 수.</summary>
    public int SegmentCacheHits => Volatile.Read(ref _segmentCacheHits);

    /// <summary>
    /// 렌더 세그먼트 1개 실행 — ♻ 캐시 적중이면 ffmpeg 생략(복사), 아니면 렌더 후 보관(보관 실패는 격리). 캐시 꺼짐 · 입력 키 없음 = 종전 실행.
    /// </summary>
    private async Task<bool> RunSegmentCachedAsync(string ffmpeg, string[] args, IReadOnlyList<string> inputs, string output, CancellationToken ct)
    {
        string? key = null;
        var plannedNvenc = false;
        if (SegmentCacheDir is { Length: > 0 } && SegmentSourceKey is { } keyOf)
        {
            var keys = new string?[inputs.Count];
            for (var k = 0; k < inputs.Count; k++)
            {
                try { keys[k] = keyOf(inputs[k]); }
                catch (Exception ex) when (ex is not OutOfMemoryException) { Program.Log("Stitch.SegmentKey", ex); keys[k] = null; }
            }
            // 🎛 키 = 실제 실행될 인코더 인자(NVENC 치환 · 길이 라우팅 반영) — 인코더(NVENC/x264) · 그 설정이 바뀌면 다른 키
            IReadOnlyList<string> planned = args;
            if (EffectiveSegmentEncodePlanner is { } plan)
            {
                try { planned = await plan(ffmpeg, args, ct).ConfigureAwait(false); }
                catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException) { Program.Log("Stitch.SegmentPlan", ex); planned = args; }
            }
            plannedNvenc = PhotoStoryCutCache.UsesNvenc(planned);
            key = PhotoStoryCutCache.ComputeSegmentKey(planned, inputs, keys, output);
        }
        if (key is not null && PhotoStoryCutCache.TryRestore(SegmentCacheDir!, key, output, PhotoStoryCutCache.SegmentExtension))
        {
            Interlocked.Increment(ref _segmentCacheHits);
            return true;
        }
        var ok = await _run(ffmpeg, args, ct).ConfigureAwait(false);
        // 보관은 실제 인코더가 계획과 같을 때만(세션 자리 부족 · GPU 실패 → libx264 폴백 결과를 NVENC 키로 넣지 않는다)
        if (ok && key is not null && !ct.IsCancellationRequested && File.Exists(output) && new FileInfo(output).Length > 0)
        {
            if (PhotoStoryCutCache.IsX264Bitstream(output) is { } x264 && x264 != plannedNvenc)
                PhotoStoryCutCache.Store(SegmentCacheDir!, key, output, PhotoStoryCutCache.SegmentExtension);
            else Interlocked.Increment(ref _segmentCacheSkips);
        }
        return ok;
    }

    private int _segmentCacheSkips;

    /// <summary>실제 인코더가 키의 계획과 달라(폴백 · 판별 불가) 보관하지 않은 세그먼트 수.</summary>
    public int SegmentCacheEncoderSkips => Volatile.Read(ref _segmentCacheSkips);

    /// <summary>
    /// ♻ 세그먼트 캐시 키용 인코더 계획(ffmpeg · 인자 → 실제 실행될 인자). null = 기본 실행기면 <see cref="GpuEncodeRunner.Shared"/> 의
    /// <see cref="GpuEncodeRunner.PlanAsync"/>, 주입 실행기면 인자 그대로(치환하는 주입 실행기는 보관 시 비트스트림 인코더 확인에서 걸러진다).
    /// </summary>
    public Func<string, IReadOnlyList<string>, CancellationToken, Task<IReadOnlyList<string>>>? SegmentEncodePlanner { get; set; }

    private Func<string, IReadOnlyList<string>, CancellationToken, Task<IReadOnlyList<string>>>? EffectiveSegmentEncodePlanner
        => SegmentEncodePlanner ?? (_defaultRunner ? GpuEncodeRunner.Shared.PlanAsync : null);

    // ───────────── 📝 24차 — 번인 결과 캐시 ─────────────

    /// <summary>
    /// ♻ 번인 결과 캐시 폴더(컷 캐시 폴더 공유 · 같은 상한) — null = 끔(기본). 마스터 필터 · 그레인 · 자막 번인처럼 본편 전체를 재인코딩하는 패스의 결과를
    /// <c>(본편 입력 내용 해시 + 자막 파일 내용 해시 + 폰트 지문 + 실행 계획 인자(필터 · 그레인 · 프리셋/CRF · NVENC 치환) + ffmpeg 지문)</c> 키로 보관한다.
    /// BGM · 로고처럼 번인 입력이 아닌 것만 바꾼 재렌더는 번인을 건너뛰고 오디오 마스터 · 먹스 · 아웃트로 결합만 한다. 자막 · 그레인 · 인코더가 바뀌면 키가 달라 정상 재번인.
    /// </summary>
    public string? BurnCacheDir { get; set; }

    private int _burnCacheHits;

    /// <summary>이번 인스턴스에서 캐시로 대신한 번인(본편 재인코딩) 패스 수.</summary>
    public int BurnCacheHits => Volatile.Read(ref _burnCacheHits);

    /// <summary>
    /// 번인 캐시 키 — 인자의 입력/출력 경로는 고정 표지로, <c>-vf</c> 안의 자막 경로(<see cref="EscapeFilterPath"/> 형태)는 <c>&lt;sub&gt;</c> 로 바꾼다(합본 파일명이 달라도 같은 번인이면 같은 키).
    /// 본편 해시 · ffmpeg 지문이 없거나, 자막이 있는데 그 해시가 없으면 null(캐시 안 함).
    /// </summary>
    public static string? ComputeBurnKey(IReadOnlyList<string> plannedArgs, string videoPath, string outputPath, string? mainHash, string? ffmpegFingerprint,
                                         string? subtitlePath, string? subtitleHash, string? fontFingerprint)
    {
        ArgumentNullException.ThrowIfNull(plannedArgs);
        if (string.IsNullOrEmpty(mainHash) || string.IsNullOrEmpty(ffmpegFingerprint) || (subtitlePath is not null && string.IsNullOrEmpty(subtitleHash))) return null;
        var parts = new string[plannedArgs.Count + 4];
        parts[0] = mainHash;
        parts[1] = ffmpegFingerprint;
        parts[2] = subtitleHash ?? "";
        parts[3] = fontFingerprint ?? "";
        var sub = subtitlePath is null ? null : EscapeFilterPath(subtitlePath);
        for (var i = 0; i < plannedArgs.Count; i++)
        {
            var a = plannedArgs[i];
            parts[i + 4] = string.Equals(a, videoPath, StringComparison.Ordinal) ? "<in>"
                         : string.Equals(a, outputPath, StringComparison.Ordinal) ? "<out>"
                         : sub is null ? a : a.Replace(sub, "<sub>", StringComparison.Ordinal);
        }
        return PhotoStoryCutCache.ComputeBlobKey(PhotoStoryCutCache.BurnPrefix, PhotoStoryCutCache.BurnKeySchema, parts);
    }

    /// <summary>
    /// 본편 재인코딩 패스 1회 실행 — ♻ 캐시 적중(무결성 검증 통과)이면 ffmpeg 생략(복사), 아니면 실행 후 보관. 캐시 꺼짐 · 키 없음 = 종전 실행.
    /// 손상 항목은 검증에서 무효화되어 정상 재번인. 보관은 실제 인코더가 계획과 같을 때만(NVENC 실패 → libx264 폴백 결과를 NVENC 키로 넣지 않는다).
    /// </summary>
    private async Task<bool> RunBurnCachedAsync(string ffmpeg, string[] args, string videoFull, string? subtitleFull, string? fontPath, string output, CancellationToken ct)
    {
        string? key = null;
        var plannedNvenc = false;
        var cacheDir = BurnCacheDir is { Length: > 0 } cd ? cd : null;
        if (cacheDir is not null)
        {
            try
            {
                IReadOnlyList<string> planned = args;
                if (EffectiveSegmentEncodePlanner is { } plan) planned = await plan(ffmpeg, args, ct).ConfigureAwait(false);
                plannedNvenc = PhotoStoryCutCache.UsesNvenc(planned);
                key = ComputeBurnKey(planned, videoFull, output, PhotoStoryCutCache.FileSha256(videoFull), PhotoStoryCutCache.SourceFingerprint(ffmpeg),
                    subtitleFull, subtitleFull is null ? null : PhotoStoryCutCache.FileSha256(subtitleFull), PhotoStoryCutCache.SourceFingerprint(fontPath));
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException) { Program.Log("Stitch.BurnKey", ex); key = null; }
        }
        if (key is not null && !ct.IsCancellationRequested && PhotoStoryCutCache.TryRestoreVerified(cacheDir!, key, output))
        {
            Interlocked.Increment(ref _burnCacheHits);
            _lastVideoEncode = OutroEncodeOf(args) ?? _lastVideoEncode;
            return true;
        }
        var ok = await _run(ffmpeg, args, ct).ConfigureAwait(false);
        if (ok && !ct.IsCancellationRequested && File.Exists(output) && new FileInfo(output).Length > 0) _lastVideoEncode = OutroEncodeOf(args) ?? _lastVideoEncode;
        if (ok && key is not null && !ct.IsCancellationRequested && File.Exists(output) && new FileInfo(output).Length > 0
            && PhotoStoryCutCache.IsX264Bitstream(output) is { } x264 && x264 != plannedNvenc && PhotoStoryCutCache.StoreVerified(cacheDir!, key, output))
            PhotoStoryCutCache.Trim(cacheDir!);
        return ok;
    }

    /// <summary>이번 합본에서 본편 영상을 마지막으로 인코딩한 패스의 설정(번인 · 그레인 · 마스터 필터) — 없으면 null. 무손실 아웃트로 클립이 같은 설정을 쓴다.</summary>
    private OutroEncode? _lastVideoEncode;

    /// <summary>
    /// ⚡ 초고속 프리뷰 모드 — 라우드니스 실측(2패스)을 건너뛰어 1패스 <c>loudnorm</c> 만 걸고, 하이브리드 세그먼트(모션 · 휩 팬 묶음 · 정규화)를
    /// <c>ultrafast</c> 로 인코딩한다(프리뷰 스틸 클립과 같은 인코더 설정 → 직통 복사 컷과 섞여도 스트림 파라미터가 같다). 기본 false = 본 렌더.
    /// </summary>
    public bool FastPreview { get; set; }

    /// <summary>
    /// ⚡ 신뢰 컷 규격 — 호출자가 방금 직접 만든 표준 클립(h264 · yuv420p · 정방 픽셀 · 이 해상도/프레임률 · 무음)만 넘길 때 지정하면
    /// 컷별 ffprobe(길이 · 해상도 · 스트림 규격 — 컷당 3회)를 생략하고 이 값을 쓴다. 컷의 <see cref="StitchCut.DurationSec"/> 는 실제 프레임 길이여야 한다.
    /// 기본 null = 종전대로 전부 실측(외부에서 온 컷은 반드시 null).
    /// </summary>
    public StitchProbe? TrustedCuts { get; set; }

    /// <summary><c>loudnorm=…:print_format=json</c> 의 stderr 출력에서 마지막 JSON 객체를 파싱. 무음(<c>-inf</c>)·형식 위반은 null.</summary>
    public static LoudnessMeasurement? ParseLoudnormJson(string? stderr)
    {
        if (string.IsNullOrEmpty(stderr)) return null;
        var end = stderr.LastIndexOf('}');
        var start = end < 0 ? -1 : stderr.LastIndexOf('{', end);
        if (start < 0) return null;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(stderr.AsMemory(start, end - start + 1));
            var o = doc.RootElement;
            if (o.ValueKind != System.Text.Json.JsonValueKind.Object) return null;
            static double Num(System.Text.Json.JsonElement obj, string name)
                => double.TryParse(JsonText(obj, name), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : double.NaN;
            double i = Num(o, "input_i"), tp = Num(o, "input_tp"), lra = Num(o, "input_lra"), th = Num(o, "input_thresh"), off = Num(o, "target_offset");
            // loudnorm 이 받는 범위 밖(무음 −inf · 측정 불능)은 2패스 불가
            if (!double.IsFinite(i) || !double.IsFinite(tp) || !double.IsFinite(lra) || !double.IsFinite(th) || !double.IsFinite(off)) return null;
            if (i < -99 || i > 0 || tp < -99 || tp > 99 || lra < 0 || lra > 99 || th < -99 || th > 0 || off < -99 || off > 99) return null;
            return new LoudnessMeasurement(i, tp, lra, th, off);
        }
        catch (System.Text.Json.JsonException) { return null; }
    }

    /// <summary>
    /// 📺 44차 — <see cref="LoudnessMeterFilter"/> 요약(stderr)의 통합 라우드니스(LUFS · 소수 1자리): 마지막 <c>Summary:</c> 뒤 <c>Integrated loudness:</c> 의 <c>I:</c> 값.
    /// 요약 없음 · 무음(−70.0 이하) · 형식 위반은 null.
    /// </summary>
    public static double? ParseEbur128Integrated(string? stderr)
    {
        if (string.IsNullOrEmpty(stderr)) return null;
        var at = stderr.LastIndexOf("Summary:", StringComparison.Ordinal);
        if (at < 0) return null;
        const string section = "Integrated loudness:", label = "I:";
        at = stderr.IndexOf(section, at, StringComparison.Ordinal);
        if (at < 0) return null;
        at = stderr.IndexOf(label, at + section.Length, StringComparison.Ordinal);
        if (at < 0) return null;
        var s = stderr.AsSpan(at + label.Length).TrimStart();
        var end = s.IndexOfAny(' ', '\r', '\n');
        if (end >= 0) s = s[..end];
        return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && double.IsFinite(v) && v > -70 && v <= 0 ? v : null;
    }

    /// <summary>
    /// 📺 44차 — 1차 측정값(<see cref="ParseLoudnormJson"/>) + 계측 정렬: 같은 stderr 의 BS.1770 계측(<see cref="ParseEbur128Integrated"/>)이
    /// <c>loudnorm</c> 측정보다 <see cref="MeterAlignDeadbandLu"/> 이상 높으면 measured_I 를 그 값으로 올린다 — 같은 목표 I 에서 선형 게인(목표 − measured_I)은 줄고
    /// 선형 조건 초과분(<see cref="LinearHoldTargetI"/>)도 그만큼 줄어 선형 판정은 같거나 더 여유로워진다(BS.1770 기준 결과는 목표 I 이하).
    /// 계측이 더 낮거나 없으면 종전 값 그대로(측정값을 내리지 않는다).
    /// </summary>
    public static LoudnessMeasurement? ParseMeasuredLoudness(string? stderr)
    {
        var m = ParseLoudnormJson(stderr);
        if (m is null || ParseEbur128Integrated(stderr) is not { } r128) return m;
        return r128 - m.InputI >= MeterAlignDeadbandLu ? m with { InputI = r128 } : m;
    }

    /// <summary><see cref="LoudnessNormalizeFilter"/> 의 목표값(통합 LUFS · 트루 피크 dBTP · 라우드니스 범위 LU).</summary>
    public const double LoudnessTargetI = -14, LoudnessTargetTp = -1.0, LoudnessTargetLra = 11;
    /// <summary>43차 — 선형 유지를 위해 목표 I 를 낮출 수 있는 최대폭(dB) · 반올림 여유(dB).</summary>
    public const double LinearHoldMaxTrimDb = 1.0, LinearHoldMarginDb = 0.05;

    /// <summary>
    /// 🎚 43차 — 2패스 목표 통합 라우드니스. <c>loudnorm</c> 선형 조건(measured_TP + (I − measured_I) ≤ TP · measured_LRA ≤ LRA)을
    /// 근소하게(≤ <see cref="LinearHoldMaxTrimDb"/>) 넘는 측정값이면 넘친 만큼(+<see cref="LinearHoldMarginDb"/>)만 목표 I 를 낮춰 선형을 지킨다
    /// (42차 원장: 앞 4컷만 자막 · 무덕킹 BGM PLR 13.2 dB → TP+게인 −0.80 → 동적 모드 · 덕킹 8 → 2.31 dB).
    /// 조건을 이미 만족하거나 · 초과가 크거나 · LRA 초과(목표 I 로 못 고침)면 <see cref="LoudnessTargetI"/> 그대로(종전 문자열과 동일).
    /// </summary>
    public static double LinearHoldTargetI(LoudnessMeasurement m)
    {
        ArgumentNullException.ThrowIfNull(m);
        var inv = CultureInfo.InvariantCulture;
        // ffmpeg 가 판정에 쓰는 값 = 필터 문자열에 적힌 2자리 값
        var mi = double.Parse(m.InputI.ToString("0.##", inv), inv);
        var tp = double.Parse(m.InputTp.ToString("0.##", inv), inv);
        var lra = double.Parse(m.InputLra.ToString("0.##", inv), inv);
        var over = tp + (LoudnessTargetI - mi) - LoudnessTargetTp;
        if (!(over > 0) || lra > LoudnessTargetLra || over + LinearHoldMarginDb > LinearHoldMaxTrimDb) return LoudnessTargetI;
        return LoudnessTargetI - Math.Ceiling(Math.Round((over + LinearHoldMarginDb) * 100, 6)) / 100;
    }

    /// <summary>2패스 선형 정규화 필터 — <see cref="LoudnessNormalizeFilter"/>(목표 I 는 <see cref="LinearHoldTargetI"/>) + 1차 측정값 + <c>linear=true</c>.</summary>
    public static string BuildLinearLoudnessFilter(LoudnessMeasurement m)
    {
        ArgumentNullException.ThrowIfNull(m);
        var inv = CultureInfo.InvariantCulture;
        var ti = LinearHoldTargetI(m);
        var head = ti == LoudnessTargetI ? LoudnessNormalizeFilter
            : "loudnorm=I=" + ti.ToString("0.##", inv) + ":TP=" + LoudnessTargetTp.ToString("0.0", inv) + ":LRA=" + LoudnessTargetLra.ToString("0", inv);
        return head + ":measured_I=" + m.InputI.ToString("0.##", inv) + ":measured_TP=" + m.InputTp.ToString("0.##", inv)
             + ":measured_LRA=" + m.InputLra.ToString("0.##", inv) + ":measured_thresh=" + m.InputThresh.ToString("0.##", inv)
             + ":offset=" + m.TargetOffset.ToString("0.##", inv) + ":linear=true";
    }

    private const string MasterTail = MasterOutputChain + "[aout]";

    /// <summary>
    /// 마스터 믹스 인자 → 라우드니스 1차 측정 인자 — 같은 필터 그래프에서 출력단만 <c>loudnorm=…:print_format=json</c> 으로 바꾸고 오디오만 <c>-f null</c> 로 흘린다.
    /// 마스터 출력단(<see cref="MasterOutputChain"/>)이 없는 인자(종전 폴백 인자)는 null.
    /// </summary>
    public static string[]? BuildLoudnessMeasureArgs(IReadOnlyList<string> mixArgs)
    {
        ArgumentNullException.ThrowIfNull(mixArgs);
        var at = -1;
        for (var i = 0; i < mixArgs.Count - 1 && at < 0; i++) if (mixArgs[i] == "-filter_complex") at = i + 1;
        if (at < 0 || !mixArgs[at].EndsWith(MasterTail, StringComparison.Ordinal)) return null;
        var args = new List<string>(at + 10);
        for (var i = 0; i < at; i++) args.Add(mixArgs[i] == "error" && i > 0 && mixArgs[i - 1] == "-loglevel" ? "info" : mixArgs[i]);   // 측정 JSON 은 info 수준 로그
        // 44차: BS.1770 계측기를 믹스 직후(리미터 앞)에 끼워 같은 실행에서 함께 잰다 — 리미터가 걸린 극단 소스면 계측이 높게 읽혀 게인이 더 줄 뿐(안전 쪽)
        args.Add(mixArgs[at][..^MasterTail.Length] + LoudnessMeterFilter + "," + MasterLimiterFilter + "," + LoudnessNormalizeFilter + ":print_format=json[aout]");
        args.AddRange(["-map", "[aout]", "-vn"]);
        for (var i = at + 1; i < mixArgs.Count - 1; i++)
            if (mixArgs[i] == "-t") { args.Add("-t"); args.Add(mixArgs[i + 1]); break; }
        args.AddRange(["-nostats", "-f", "null", "-"]);
        return args.ToArray();
    }

    /// <summary>마스터 믹스 인자의 출력단을 2패스 선형 정규화로 교체(그 외 인자는 그대로). 마스터 출력단이 없으면 원본 반환.</summary>
    public static string[] ApplyMeasuredLoudness(IReadOnlyList<string> mixArgs, LoudnessMeasurement m)
    {
        ArgumentNullException.ThrowIfNull(mixArgs);
        var args = new string[mixArgs.Count];
        for (var i = 0; i < args.Length; i++) args[i] = mixArgs[i];
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (args[i] != "-filter_complex" || !args[i + 1].EndsWith(MasterTail, StringComparison.Ordinal)) continue;
            args[i + 1] = args[i + 1][..^MasterTail.Length] + MasterLimiterFilter + "," + BuildLinearLoudnessFilter(m) + MasterOutputTail + "[aout]";
            break;
        }
        return args;
    }

    private static async Task<LoudnessMeasurement?> DefaultLoudnessProbeAsync(string ffmpeg, IReadOnlyList<string> measureArgs, CancellationToken ct)
    {
        var pr = await ProcessRunner.RunAsync(ffmpeg, measureArgs, ct: ct).ConfigureAwait(false);
        return pr.Started && pr.ExitCode == 0 ? ParseMeasuredLoudness(pr.StdErr) : null;   // 44차: BS.1770 계측 정렬
    }

    /// <summary>실측 가능하면 2패스 선형 정규화 인자로, 아니면(주입 실행기 · 측정 실패 · 무음) 단일 패스 인자 그대로.</summary>
    private async Task<string[]> WithMeasuredLoudnessAsync(string ffmpeg, string[] mixArgs, CancellationToken ct)
    {
        var m = await MeasureLoudnessAsync(ffmpeg, mixArgs, ct).ConfigureAwait(false);
        return m is null ? mixArgs : ApplyMeasuredLoudness(mixArgs, m);
    }

    /// <summary>1차 측정 — 프리뷰 · 측정기 없음 · 마스터 출력단 없음 · 측정 실패/예외 · 취소 = null(호출자는 단일 패스 인자 유지).</summary>
    private async Task<LoudnessMeasurement?> MeasureLoudnessAsync(string ffmpeg, string[] mixArgs, CancellationToken ct)
    {
        if (FastPreview) return null;   // ⚡ 프리뷰 = 1패스 오디오(실측 생략)
        var prober = LoudnessProber ?? (_defaultRunner ? DefaultLoudnessProbeAsync : null);
        if (prober is null || BuildLoudnessMeasureArgs(mixArgs) is not { } measureArgs) return null;
        // ♻ 46차 — 같은 입력 내용 · 같은 측정 인자 · 같은 ffmpeg 면 직전 측정값 재사용(측정 = 결정적 함수 → 2패스 인자 동일)
        var cache = LoudnessMeasureCache;
        string? key = null;
        if (cache is not null)
        {
            try { key = LoudnessMeasureCache.ComputeMeasureKey(measureArgs, PhotoStoryCutCache.SourceFingerprint(ffmpeg), PhotoStoryCutCache.ContentFingerprint); }
            catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException) { Program.Log("Stitch.LoudnessMeasureKey", ex); key = null; }
            if (key is not null && cache.TryGetMeasurement(key, out var hit))
            {
                Interlocked.Increment(ref _loudnessMeasureCacheHits);
                return hit;
            }
        }
        try
        {
            Interlocked.Increment(ref _loudnessMeasureRuns);
            var m = await prober(ffmpeg, measureArgs, ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested) return null;
            if (m is not null && key is not null) cache!.StoreMeasurement(key, m);
            return m;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            Program.Log("Stitch.LoudnessProbe", ex);
            return null;
        }
    }

    /// <summary>
    /// 🎚 45차 — 효과음 포함 마스터 믹스의 2패스. 1차 측정이 <c>loudnorm</c> 선형 조건을 못 지키고(<see cref="LinearLoudnessHolds"/> false)
    /// 그 원인이 트루 피크 초과(<see cref="SfxLinearTrimDb"/> &gt; 0 — 전환 효과음 피크)면 효과음 트랙만 낮춰 다시 측정한다. 효과음은 피크뿐 아니라
    /// 통합 라우드니스도 끌어올리므로(실측: 10.3 dB 낮추자 I −31.7 → −35.2 · 게인이 그만큼 커져 TP+게인 +3.3 dBTP 잔존) 새 측정의 초과분을 누적해
    /// 최대 <see cref="SfxLinearMaxRounds"/>회 · 총 <see cref="SfxLinearMaxTrimDb"/> dB 까지 반복하고, 선형이 된 첫 믹스를 쓴다.
    /// 끝내 선형이 안 되면(베드 자체가 원인 · LRA 초과 지속 · 측정 실패) 종전 인자 그대로(동적 폴백 · 회귀 없음).
    /// 실측: 효과음 1곳 CF 6컷 measured_TP −8.52 / I −31.7 → TP+게인 +9.2 dBTP 로 ffmpeg 가 동적 모드 — 부분 자막 덕킹 대비 7.30 → 1.30 dB.
    /// 적용 후(같은 원장): CF 16.0 dB · 부분 자막 9컷 12.7 dB 감쇠(각 재측정 3회)로 ffmpeg 판정 Linear · 덕킹 대비 7.67 dB.
    /// </summary>
    private async Task<string[]> WithMeasuredLoudnessSfxAsync(string ffmpeg, Func<double, string[]> buildMix, CancellationToken ct)
    {
        LastSfxLinearTrimDb = 0;
        var mixArgs = buildMix(0);
        var m = await MeasureLoudnessAsync(ffmpeg, mixArgs, ct).ConfigureAwait(false);
        if (m is null) return mixArgs;
        var cur = m;
        double total = 0;
        for (var round = 0; round < SfxLinearMaxRounds; round++)
        {
            var step = SfxLinearTrimDb(cur);
            if (!(step > 0)) break;
            var next = Math.Round(total + step, 1, MidpointRounding.AwayFromZero);
            if (next > SfxLinearMaxTrimDb) break;
            var trimmed = buildMix(next);
            var mt = await MeasureLoudnessAsync(ffmpeg, trimmed, ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested) return mixArgs;
            if (mt is null) break;
            if (LinearLoudnessHolds(mt))
            {
                LastSfxLinearTrimDb = next;
                return ApplyMeasuredLoudness(trimmed, mt);
            }
            total = next;
            cur = mt;
        }
        return ApplyMeasuredLoudness(mixArgs, m);
    }

    /// <summary>🎚 45차 — 직전 효과음 포함 마스터 믹스에서 2패스 선형 유지를 위해 효과음 트랙을 낮춘 양(dB · 0 = 낮추지 않음/효과음 경로 아님).</summary>
    public double LastSfxLinearTrimDb { get; private set; }

    /// <summary>
    /// ♻ 46차 — 2패스 라우드니스 1차 측정 캐시(null = 끔 · 기본). <see cref="PhotoStoryService"/> 가 컷 캐시를 켠 렌더에서 서비스 소유 캐시를 넣어 스티처끼리 공유한다.
    /// 정확 캐시만(같은 입력 내용 + 측정 인자 + ffmpeg) — 키가 다르면(BGM 교체 등) 효과음 감쇠 단계까지 45차와 같은 순서로 다시 잰다. 프리뷰는 측정 자체를 하지 않는다.
    /// </summary>
    public LoudnessMeasureCache? LoudnessMeasureCache { get; set; }

    private int _loudnessMeasureCacheHits, _loudnessMeasureRuns;
    /// <summary>♻ 46차 — 이 인스턴스에서 측정 캐시가 받아 준 1차 측정 수 · 실제로 측정기를 돌린 수.</summary>
    public int LoudnessMeasureCacheHits => Volatile.Read(ref _loudnessMeasureCacheHits);
    public int LoudnessMeasureRuns => Volatile.Read(ref _loudnessMeasureRuns);

    /// <summary>🎚 45차 — 효과음 트랙 누적 감쇠 상한(dB · 기본 게인 0.8 → 약 0.1) · 재측정 횟수 상한.</summary>
    public const double SfxLinearMaxTrimDb = 18;
    public const int SfxLinearMaxRounds = 3;

    /// <summary>
    /// 🎚 45차 — ffmpeg <c>loudnorm</c> 가 2패스 인자(<see cref="BuildLinearLoudnessFilter"/>)를 선형 모드로 처리하는지 — 필터 문자열에 적힌 2자리 값으로
    /// measured_TP + (목표 I − measured_I) ≤ TP 이고 0 &lt; measured_LRA ≤ LRA(af_loudnorm 판정과 같음 · 목표 I 는 <see cref="LinearHoldTargetI"/>).
    /// </summary>
    public static bool LinearLoudnessHolds(LoudnessMeasurement m)
    {
        ArgumentNullException.ThrowIfNull(m);
        var inv = CultureInfo.InvariantCulture;
        var mi = double.Parse(m.InputI.ToString("0.##", inv), inv);
        var tp = double.Parse(m.InputTp.ToString("0.##", inv), inv);
        var lra = double.Parse(m.InputLra.ToString("0.##", inv), inv);
        var ti = LinearHoldTargetI(m);
        return tp + (ti - mi) <= LoudnessTargetTp + 1e-9 && lra > 0 && lra <= LoudnessTargetLra;
    }

    /// <summary>
    /// 🎚 45차 — 선형 조건을 트루 피크가 깨는 양(목표 I 보정 한도 <see cref="LinearHoldMaxTrimDb"/> 초과분)을 효과음 감쇠량(dB · 0.1 dB 올림)으로.
    /// 이미 선형 · TP 는 목표 I 보정으로 해결되는 근소 초과 · 상한(<see cref="SfxLinearMaxTrimDb"/>) 초과면 0.
    /// </summary>
    public static double SfxLinearTrimDb(LoudnessMeasurement m)
    {
        ArgumentNullException.ThrowIfNull(m);
        if (LinearLoudnessHolds(m)) return 0;
        var inv = CultureInfo.InvariantCulture;
        var mi = double.Parse(m.InputI.ToString("0.##", inv), inv);
        var tp = double.Parse(m.InputTp.ToString("0.##", inv), inv);
        var over = tp + (LoudnessTargetI - mi) - LoudnessTargetTp;
        if (!(over + LinearHoldMarginDb > LinearHoldMaxTrimDb)) return 0;
        var trim = Math.Ceiling(Math.Round((over + LinearHoldMarginDb) * 10, 6)) / 10;
        return trim <= SfxLinearMaxTrimDb ? trim : 0;
    }

    /// <summary>🌈 그라데이션 색 띠(밴딩) 제거 — 하늘·벽 같은 완만한 계조에 디더를 얹는다.</summary>
    public const string DebandFilter = "gradfun=strength=1.2:radius=8";
    /// <summary>🔬 적응형 선명화(CAS) — 대비가 낮은 곳만 강하게, 이미 선명한 윤곽은 약하게(후광 없음).</summary>
    public const string AdaptiveSharpenFilter = "cas=strength=0.35";
    /// <summary>적응형 화질 마감 체인 — 밴딩 제거 → 적응형 선명화(선명화가 디더를 다시 뭉개지 않는 순서).</summary>
    public const string AdaptiveQualityChain = DebandFilter + "," + AdaptiveSharpenFilter;

    /// <summary>
    /// 🎬 마스터 비디오 필터 체인 — <paramref name="baseFilter"/>(1080p 업스케일 · 색보정 · 페이드) 뒤에 <see cref="AdaptiveQualityChain"/> 결합.
    /// 마스터 마감(업스케일/색보정)이 없는 단순 필터(워터마크 크롭만)는 그대로 돌려준다 · null/빈 값 = 적응형 화질 체인 단독.
    /// </summary>
    public static string BuildMasteringVideoFilter(string? baseFilter) => BuildMasteringVideoFilter(baseFilter, turboSource: false);

    /// <summary>⚡ 터보 컷(416p 급) → 1080p 업스케일 전용 선명화 — 2.5배 확대로 무뎌진 디테일을 살리도록 일반(<see cref="AdaptiveSharpenFilter"/> 0.35)보다 강하게.</summary>
    public const string TurboSharpenFilter = "cas=strength=0.48";
    /// <summary>터보 업스케일 화질 마감 체인 — 밴딩 제거 → 강화 선명화.</summary>
    public const string TurboQualityChain = DebandFilter + "," + TurboSharpenFilter;

    /// <summary>
    /// 터보 컷 판정 — 긴 변 ≤ <see cref="Wan.LowVramTurboProfile.MaxWidth"/> · 짧은 변 ≤ <see cref="Wan.LowVramTurboProfile.MaxHeight"/>
    /// (후처리 정렬본 768×432 · 추론 격자 736×416 · 세로형 포함). 해상도 불명(0)은 false.
    /// </summary>
    public static bool IsTurboSource(int width, int height)
        => width > 0 && height > 0
        && Math.Max(width, height) <= Wan.LowVramTurboProfile.MaxWidth
        && Math.Min(width, height) <= Wan.LowVramTurboProfile.MaxHeight;

    /// <summary>
    /// 🎬 마스터 비디오 필터 체인(터보 인지) — <paramref name="turboSource"/> 이고 1080p 업스케일(<see cref="StoryboardStitchService.UpscaleFilter"/>)이 걸린 경우에만
    /// <see cref="TurboQualityChain"/>(cas 0.48), 그 외는 종전 <see cref="AdaptiveQualityChain"/>(cas 0.35) 그대로.
    /// </summary>
    public static string BuildMasteringVideoFilter(string? baseFilter, bool turboSource)
        => BuildMasteringVideoFilter(baseFilter, turboSource, stillSequence: false);

    /// <summary>
    /// 🖼 이 합본의 컷이 포토 스토리 스틸 시퀀스(사진 → 모션 클립)인지 — true 면 합본 해상도가 터보 범위(≤768×432)여도 터보 컷으로 보지 않는다.
    /// 저해상도 사진이 섞인 스틸 시퀀스에 강화 선명화(<see cref="TurboSharpenFilter"/> 0.48)가 걸려 윤곽이 과하게 서는 것을 막는다. 기본 false(AI 비디오 컷 합본).
    /// </summary>
    public bool StillSequenceSource { get; set; }

    /// <summary>
    /// 🎞 자막 번인 패스 선행 필터(예: 컷에서 미룬 필름 그레인) — 번인 인코딩의 <c>-vf</c> 맨 앞(자막 아래)에 붙는다. 자막 번인이 끝내 일어나지 않으면
    /// 합본에 이 필터만 1회 재인코딩으로 건다(질감 유실 방지 · 실패는 원본 유지). 기본 null = 종전 인자와 문자열까지 동일.
    /// </summary>
    public string? BurnPreFilter { get; set; }

    /// <summary>
    /// <paramref name="args"/> 의 <c>-vf</c> 에서 <c>subtitles=</c> 바로 앞(마스터 필터가 있으면 그 뒤 — 선명화가 그레인을 거칠게 만들지 않게)에
    /// <paramref name="preFilter"/> 를 끼운 사본. <c>subtitles=</c> 가 없으면 맨 앞. null/빈 값 = 원본 그대로.
    /// </summary>
    public static string[] WithBurnPreFilter(string[] args, string? preFilter)
    {
        ArgumentNullException.ThrowIfNull(args);
        if (string.IsNullOrWhiteSpace(preFilter)) return args;
        var a = (string[])args.Clone();
        for (var i = 0; i + 1 < a.Length; i++)
        {
            if (a[i] != "-vf") continue;
            var vf = a[i + 1];
            var at = vf.StartsWith("subtitles=", StringComparison.Ordinal) ? 0 : vf.IndexOf(",subtitles=", StringComparison.Ordinal) + 1;
            a[i + 1] = at <= 0 ? preFilter + "," + vf : vf[..at] + preFilter + "," + vf[at..];
            break;
        }
        return a;
    }

    /// <summary>
    /// 🎬 마스터 비디오 필터 체인(소스 종류 인지) — <see cref="TurboQualityChain"/>(cas 0.48)은 <b>AI 비디오 터보 컷</b>(<paramref name="turboSource"/>)의 1080p 업스케일 경로에서만.
    /// <paramref name="stillSequence"/>(포토 스토리 스틸 시퀀스)는 해상도·업스케일과 무관하게 항상 기본 <see cref="AdaptiveQualityChain"/>(cas 0.35).
    /// </summary>
    public static string BuildMasteringVideoFilter(string? baseFilter, bool turboSource, bool stillSequence)
    {
        if (stillSequence) turboSource = false;   // 🖼 스틸 시퀀스는 터보 선예도 대상이 아니다
        if (string.IsNullOrWhiteSpace(baseFilter)) return AdaptiveQualityChain;
        if (baseFilter.Contains(DebandFilter, StringComparison.Ordinal)) return baseFilter;   // 이미 결합됨(중복 방지)
        var upscale = baseFilter.Contains(StoryboardStitchService.UpscaleFilter, StringComparison.Ordinal);
        var master = upscale || baseFilter.Contains(StoryboardStitchService.GradingFilter, StringComparison.Ordinal);
        if (!master) return baseFilter;
        return baseFilter + "," + (turboSource && upscale ? TurboQualityChain : AdaptiveQualityChain);
    }

    /// <summary>🎙 대사 핵심 대역(명료도) 중심 주파수(Hz) · Q · 감쇠량(dB) — 자막 활성 구간에 BGM 의 이 대역만 추가로 눌러 대사·자막 전달력을 확보.</summary>
    public const int DuckEqFrequencyHz = 2200;
    public const double DuckEqQ = 1.2, DuckEqGainDb = -6;

    /// <summary>
    /// 주파수 대역 분리형 EQ 덕킹 필터 — <c>equalizer=f=2200:t=q:w=1.2:g=-6:enable='between(t,s,e)+…'</c>.
    /// 전체 볼륨 감쇠(<see cref="BuildDuckVolumeFilter"/>)와 같은 구간에 2.2kHz 대역만 선택 감쇠한다. 유효 구간이 없으면 null.
    /// </summary>
    public static string? BuildDuckEqFilter(IReadOnlyList<AudioDuckWindow>? windows)
    {
        if (windows is null || windows.Count == 0) return null;
        var inv = CultureInfo.InvariantCulture;
        var sb = new StringBuilder(64 + windows.Count * 28);
        sb.Append("equalizer=f=").Append(DuckEqFrequencyHz.ToString(inv)).Append(":t=q:w=").Append(DuckEqQ.ToString("0.###", inv))
          .Append(":g=").Append(DuckEqGainDb.ToString("0.###", inv)).Append(":enable='");
        var n = 0;
        for (var i = 0; i < windows.Count; i++)
        {
            var w = windows[i];
            if (!double.IsFinite(w.StartSec) || !double.IsFinite(w.EndSec) || w.EndSec <= w.StartSec) continue;
            if (n++ > 0) sb.Append('+');
            sb.Append("between(t,").Append(Math.Max(0, w.StartSec).ToString("0.###", inv)).Append(',').Append(w.EndSec.ToString("0.###", inv)).Append(')');
        }
        return n == 0 ? null : sb.Append('\'').ToString();
    }

    /// <summary>BGM 트랙 덕킹 체인 — 대사 대역 EQ(<see cref="BuildDuckEqFilter"/>) → 전체 볼륨(<see cref="BuildDuckVolumeFilter"/>). 구간 없으면 null.</summary>
    public static string? BuildDuckChain(IReadOnlyList<AudioDuckWindow>? windows)
    {
        var vol = BuildDuckVolumeFilter(windows);
        if (vol is null) return null;
        return BuildDuckEqFilter(windows) is { } eq ? eq + "," + vol : vol;
    }

    // ───────────── 🧪 원자적(Atomic) 합본 샌드박스 — 합본 1회 = 전용 임시 세션 디렉터리 1개 ─────────────

    /// <summary>세션 디렉터리 이름 중간 표지 — <c>.{합본 파일명}.stitch-{8자리}</c>(합본과 같은 폴더 = 같은 볼륨 → 결과 반영은 원자적 이동).</summary>
    public const string SessionDirInfix = ".stitch-";

    /// <summary>현재 합본 호출의 세션 디렉터리(비동기 흐름별 — 동시 합본끼리 섞이지 않는다). null = 세션 밖(임시본은 합본 옆 종전 위치).</summary>
    private static readonly AsyncLocal<string?> s_sessionDir = new();

    /// <summary>합본 경로의 세션 디렉터리 이름 접두사(강제 종료 잔류 청소 대상 판정용).</summary>
    public static string SessionDirPrefix(string outputFullPath) => "." + Path.GetFileName(outputFullPath) + SessionDirInfix;

    /// <summary>세션 디렉터리 생성 — 실패(권한·경로 오류)는 null(= 종전 '합본 옆' 임시본 경로로 계속 · 합본 자체는 막지 않는다).</summary>
    private static string? TryCreateSessionDir(string? outputPath)
    {
        if (string.IsNullOrWhiteSpace(outputPath)) return null;
        try
        {
            var full = Path.GetFullPath(outputPath);
            var parent = Path.GetDirectoryName(full);
            if (string.IsNullOrEmpty(parent)) return null;
            var dir = Path.Combine(parent, SessionDirPrefix(full) + Guid.NewGuid().ToString("N")[..8]);
            var info = Directory.CreateDirectory(dir);
            try { info.Attributes |= FileAttributes.Hidden; } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
            return dir;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
    }

    /// <summary>임시 산출물 경로 — 세션 안이면 세션 디렉터리 아래 같은 파일명, 세션 밖이면 그대로(합본 옆).</summary>
    private static string SessionTemp(string besidePath)
        => s_sessionDir.Value is { } dir ? Path.Combine(dir, Path.GetFileName(besidePath)) : besidePath;

    /// <summary>세션 디렉터리 통째 삭제(성공·실패·취소 공통 종료 경로) — 잠긴 파일이 남으면 다음 합본의 <see cref="SweepStaleSessionDirs"/> 가 다시 치운다.</summary>
    private static void DeleteSessionDir(string? dir)
    {
        if (string.IsNullOrEmpty(dir)) return;
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>강제 종료로 남은 같은 합본의 세션 디렉터리 정리(다른 합본의 세션은 이름 접두사가 달라 건드리지 않는다).</summary>
    private static void SweepStaleSessionDirs(string full)
    {
        try
        {
            var parent = Path.GetDirectoryName(full);
            if (string.IsNullOrEmpty(parent) || !Directory.Exists(parent)) return;
            foreach (var d in Directory.EnumerateDirectories(parent, SessionDirPrefix(full) + "*")) DeleteSessionDir(d);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
    }

    /// <summary>
    /// 덕킹 구간 산출 — 컷 i 가 활성 = (나레이션 믹싱됨 ∧ 대본 있음) ∨ (자막 문구 있음). 컷 경계는 <see cref="TotalDurationOf"/> 와 같은 길이 규칙으로 누적.
    /// 어택/릴리즈 램프가 겹치는 인접 구간은 병합(연속 자막 컷 = 1구간) → 구간 사이에서 BGM 이 펌핑하지 않는다.
    /// </summary>
    public static AudioDuckWindow[] BuildDuckWindows(IReadOnlyList<StitchCut> cuts, bool narrationMuxed, IReadOnlyList<SubtitleCut>? subtitleCuts)
    {
        ArgumentNullException.ThrowIfNull(cuts);
        var list = new List<AudioDuckWindow>(cuts.Count);
        var t = 0.0;
        for (var i = 0; i < cuts.Count; i++)
        {
            var d = cuts[i].DurationSec > 0 && double.IsFinite(cuts[i].DurationSec) ? cuts[i].DurationSec : MultiDurationPlanner.ShotSeconds;
            var active = (narrationMuxed && !string.IsNullOrWhiteSpace(cuts[i].Script))
                      || (subtitleCuts is not null && i < subtitleCuts.Count && !string.IsNullOrWhiteSpace(subtitleCuts[i].Script));
            if (active)
            {
                if (list.Count > 0 && t - DuckAttackSec <= list[^1].EndSec + DuckReleaseSec) list[^1] = list[^1] with { EndSec = t + d };
                else list.Add(new AudioDuckWindow(t, t + d));
            }
            t += d;
        }
        if (list.Count > MaxDuckWindows) return [new AudioDuckWindow(list[0].StartSec, list[^1].EndSec)];
        return list.ToArray();
    }

    /// <summary>
    /// 🏁 42차 — 아웃트로 덕킹 연장. 마지막 덕킹 구간이 본편 끝(<paramref name="mainSec"/>)에 닿아 있으면 그 구간을 아웃트로 끝까지 늘린다
    /// (본편 마지막 레벨 그대로 아웃트로의 페이드 아웃으로 이어짐). 늘리지 않으면 아웃트로 첫 프레임에서 BGM 이 덕킹에서 풀려 피크가 솟고
    /// (실측 measured_TP −24.76 → −19.88 · TP+게인 +1.51) <c>loudnorm</c> 2패스가 선형을 잃는다. 마지막 컷이 덕킹 밖이면 원본 그대로.
    /// </summary>
    public static AudioDuckWindow[] ExtendDuckOverOutro(AudioDuckWindow[] windows, double mainSec, double outroSec)
    {
        ArgumentNullException.ThrowIfNull(windows);
        if (windows.Length == 0 || !double.IsFinite(mainSec) || !double.IsFinite(outroSec) || outroSec <= 0) return windows;
        var last = windows[^1];
        if (!double.IsFinite(last.EndSec) || last.EndSec < mainSec - DuckReleaseSec) return windows;   // 본편 끝 전에 풀린 덕킹 = 아웃트로는 원래 무덕킹
        var copy = (AudioDuckWindow[])windows.Clone();
        copy[^1] = last with { EndSec = Math.Max(last.EndSec, mainSec + outroSec) };
        return copy;
    }

    /// <summary>
    /// 덕킹 볼륨 필터 —<c>volume='1-0.602*clip(Σ min((t-(s-A))/A,(e+R-t)/R),0,1)':eval=frame</c>.
    /// 구간 안 = <see cref="DuckGain"/>, 밖 = 1.0, 경계는 선형 램프(어택은 구간 시작 '전' 0.15초에 내려가 시작 시점에 완전 감쇠). 구간 없으면 null.
    /// </summary>
    public static string? BuildDuckVolumeFilter(IReadOnlyList<AudioDuckWindow>? windows)
    {
        if (windows is null || windows.Count == 0) return null;
        var inv = CultureInfo.InvariantCulture;
        var sb = new StringBuilder(48 + windows.Count * 56);
        sb.Append("volume='1-").Append((1 - DuckGain).ToString("0.###", inv)).Append("*clip(");
        var n = 0;
        for (var i = 0; i < windows.Count; i++)
        {
            var w = windows[i];
            if (!double.IsFinite(w.StartSec) || !double.IsFinite(w.EndSec) || w.EndSec <= w.StartSec) continue;
            if (n++ > 0) sb.Append('+');
            sb.Append("clip(min((t-").Append((w.StartSec - DuckAttackSec).ToString("0.###", inv)).Append(")/").Append(DuckAttackSec.ToString("0.###", inv))
              .Append(",(").Append((w.EndSec + DuckReleaseSec).ToString("0.###", inv)).Append("-t)/").Append(DuckReleaseSec.ToString("0.###", inv)).Append("),0,1)");
        }
        if (n == 0) return null;
        return sb.Append(",0,1)':eval=frame").ToString();
    }

    /// <summary>C# 기준 구현 — 시각 <paramref name="t"/> 의 덕킹 게인(필터 식과 같은 수식 · 테스트/미리보기용).</summary>
    public static double DuckGainAt(IReadOnlyList<AudioDuckWindow>? windows, double t)
    {
        if (windows is null) return 1;
        var sum = 0.0;
        for (var i = 0; i < windows.Count; i++)
        {
            var w = windows[i];
            if (!double.IsFinite(w.StartSec) || !double.IsFinite(w.EndSec) || w.EndSec <= w.StartSec) continue;
            sum += Math.Clamp(Math.Min((t - (w.StartSec - DuckAttackSec)) / DuckAttackSec, (w.EndSec + DuckReleaseSec - t) / DuckReleaseSec), 0, 1);
        }
        return 1 - (1 - DuckGain) * Math.Clamp(sum, 0, 1);
    }

    /// <summary>컷별 모션 선렌더 결과 — Applied = 모션이 실제 적용된 컷 수 · Skipped = 프리셋은 지정됐지만 실패/프로브 불명으로 원본 유지한 컷 수.</summary>
    private readonly record struct MotionPass(int Applied, int Skipped, List<string>? Temps);

    /// <summary>
    /// 🎥 <see cref="StitchCut.MotionKey"/> 가 지정된 컷만 <c>zoompan</c> 모션으로 선렌더해 <paramref name="parts"/> 의 해당 경로를 임시본으로 교체.
    /// 원본 컷 파일(캐시 재합본 대상)은 건드리지 않는다. ffmpeg 부재 · 프로브 실패 · 인코딩 실패 컷은 원본 그대로(합본은 계속).
    /// </summary>
    private async Task<MotionPass> ApplyCutMotionsAsync(IReadOnlyList<StitchCut> cuts, string[] parts, string outputPath, CancellationToken ct)
    {
        var wanted = false;
        for (var i = 0; i < cuts.Count && !wanted; i++) wanted = !string.IsNullOrWhiteSpace(cuts[i].MotionKey);
        if (!wanted || string.IsNullOrWhiteSpace(outputPath)) return default;
        var ffmpeg = SafeResolve();
        if (ffmpeg is null) return default;
        string full;
        try { full = Path.GetFullPath(outputPath); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return default; }

        var temps = new List<string>(cuts.Count);
        int applied = 0, skipped = 0;
        for (var i = 0; i < cuts.Count; i++)
        {
            if (string.IsNullOrWhiteSpace(cuts[i].MotionKey)) continue;
            if (ct.IsCancellationRequested) break;
            if (string.IsNullOrWhiteSpace(parts[i]) || !File.Exists(parts[i])) { skipped++; continue; }   // 누락 컷은 StitchAsync 가 보고
            var tmp = SessionTemp(full + MotionFilterCompiler.TempInfix + i.ToString(CultureInfo.InvariantCulture) + ".mp4");
            temps.Add(tmp);
            try
            {
                var probe = await SafeProbeAsync(ffmpeg, parts[i], ct).ConfigureAwait(false);
                var fps = probe is { Fps: > 0 } ? Math.Min(probe.Fps, MaxNormalizeFps) : DefaultNormalizeFps;
                // 비정방 픽셀(SAR ≠ 1) 컷은 zoompan 의 setsar=1 이 화면비를 바꾸므로 모션 생략(원본 유지)
                var filter = probe is { Width: > 0, Height: > 0, NonSquareSar: false } ? MotionFilterCompiler.Compile(cuts[i].MotionKey, probe.Width, probe.Height, fps) : null;
                if (filter is null) { skipped++; continue; }
                var dir = Path.GetDirectoryName(tmp);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                var ran = await _run(ffmpeg, MotionFilterCompiler.BuildMotionArgs(Path.GetFullPath(parts[i]), filter, tmp), ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested) break;
                if (!ran || !File.Exists(tmp) || new FileInfo(tmp).Length == 0) { TryDelete(tmp); skipped++; continue; }
                parts[i] = tmp;
                applied++;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Program.Log("Stitch.Motion", ex);
                TryDelete(tmp);
                skipped++;
            }
        }
        return new MotionPass(applied, skipped, temps);
    }

    // ───────────── ⚡ 하이브리드 합본 — 모션/휩 팬 컷만 렌더, 표준 규격 컷은 직통 복사 ─────────────

    /// <summary>컷 스트림 규격 측정기 — null/실패 = 규격 불명(직통 복사 불가 → 표준 정규화 렌더).</summary>
    public delegate Task<StitchStreamSpec?> FfmpegStreamSpecProber(string ffmpegExe, string videoPath, CancellationToken ct);

    /// <summary>⚡ 스트림 규격 측정기. null 이면 기본 실행기일 때만 ffprobe JSON(주입 실행기 = 규격 불명 → 모든 비모션 컷 정규화 렌더).</summary>
    public FfmpegStreamSpecProber? StreamSpecProber { get; init; }

    /// <summary>ffprobe <c>-show_entries stream=codec_type,codec_name,pix_fmt,sample_rate,channels -of json</c> 파싱 — 첫 video/audio 스트림. 형식 위반은 null.</summary>
    public static StitchStreamSpec? ParseStreamSpecJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("streams", out var streams) || streams.ValueKind != System.Text.Json.JsonValueKind.Array) return null;
            string? vCodec = null, pix = null, aCodec = null;
            int rate = 0, ch = 0;
            foreach (var s in streams.EnumerateArray())
            {
                if (s.ValueKind != System.Text.Json.JsonValueKind.Object) continue;
                var type = JsonText(s, "codec_type");
                if (type == "video" && vCodec is null) { vCodec = JsonText(s, "codec_name") ?? ""; pix = JsonText(s, "pix_fmt"); }
                else if (type == "audio" && aCodec is null)
                {
                    aCodec = JsonText(s, "codec_name") ?? "";
                    _ = int.TryParse(JsonText(s, "sample_rate"), System.Globalization.NumberStyles.Integer, CultureInfo.InvariantCulture, out rate);
                    _ = int.TryParse(JsonText(s, "channels"), System.Globalization.NumberStyles.Integer, CultureInfo.InvariantCulture, out ch);
                }
            }
            return vCodec is null ? null : new StitchStreamSpec(vCodec, pix, aCodec, rate, ch);
        }
        catch (System.Text.Json.JsonException) { return null; }
    }

    private static string? JsonText(System.Text.Json.JsonElement o, string name)
        => !o.TryGetProperty(name, out var v) ? null
         : v.ValueKind == System.Text.Json.JsonValueKind.String ? v.GetString()
         : v.ValueKind == System.Text.Json.JsonValueKind.Number ? v.GetRawText() : null;

    /// <summary>
    /// 직통 복사 가능 여부 — 컷이 이미 단일 표준(h264 · yuv420p · 24fps · 정방 픽셀 · 목표 해상도)이고 오디오 구성이 합본 계획과 같을 때만 true.
    /// 계획에 오디오가 있으면 aac/44.1kHz/스테레오여야 하고, 없으면 컷에도 오디오가 없어야 한다(concat demuxer 는 스트림 구성이 같은 파일만 안전).
    /// </summary>
    public static bool IsStandardConformant(StitchProbe? probe, StitchStreamSpec? spec, int width, int height, bool planAudio)
    {
        if (probe is null || spec is null || probe.NonSquareSar) return false;
        if (probe.Width != (width & ~1) || probe.Height != (height & ~1)) return false;
        if (!(Math.Abs(probe.Fps - MotionFilterCompiler.StandardFps) < 0.01)) return false;
        if (!string.Equals(spec.VideoCodec, MotionFilterCompiler.StandardVideoCodec, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(spec.PixFmt, MotionFilterCompiler.StandardPixFmt, StringComparison.OrdinalIgnoreCase)) return false;
        if (probe.HasAudio != planAudio) return false;
        return !planAudio || (string.Equals(spec.AudioCodec, "aac", StringComparison.OrdinalIgnoreCase) && spec.AudioSampleRate == 44100 && spec.AudioChannels == 2);
    }

    /// <remarks>🗂 <see cref="MediaProbeCache"/> 통합 프로브 결과의 스트림 규격 — 해상도·길이 프로브와 같은 1회 호출을 공유.</remarks>
    private static async Task<StitchStreamSpec?> DefaultStreamSpecProbeAsync(string ffmpeg, string video, CancellationToken ct)
        => (await MediaProbeCache.Shared.GetAsync(ffmpeg, video, ct).ConfigureAwait(false))?.Spec;

    /// <summary>
    /// 하이브리드 합본 결과 — <see cref="Result"/> null = 하이브리드 미적용(모션 없음 · 전제 불충족 · 실패) → 호출자가 종전 경로로 진행.
    /// Cuts = 실측 길이 + 휩 팬 겹침 보정(경계 양쪽 컷 각 −0.15초)이 반영된 컷 목록(자막·나레이션·BGM·효과음 타임라인 기준).
    /// </summary>
    private readonly record struct HybridOutcome(VideoStitchResult? Result, IReadOnlyList<StitchCut>? Cuts, int Synced, int Motion, int Skipped, int Whips, int Copied, int Rendered);

    /// <summary>
    /// ⚡ 하이브리드 합본 — 모션/휩 팬 전환이 걸린 컷만 단일 표준(<c>yuv420p · 24fps · timescale 24000 · libx264 crf 17</c>)으로 렌더하고,
    /// 이미 표준인 비모션 컷은 재인코딩 없이 그대로(직통 복사), 표준이 아닌 비모션 컷만 1회 정규화 렌더 → concat demuxer <c>-c copy</c> 결합.
    /// 휩 팬(<c>whip_pan</c>) 프리셋이 2번째 이후 컷에 지정되면 그 컷의 '진입 경계'가 <c>wiperight</c> + 수평 블러 전환이 된다(첫 컷은 종전 컷 내 모션).
    /// 어떤 단계든 실패하면 임시본을 지우고 default 를 돌려 종전 경로(모션 선렌더 + 정규화 재인코딩)로 폴백한다.
    /// </summary>
    private async Task<HybridOutcome> TryHybridStitchAsync(IReadOnlyList<StitchCut> cuts, string outputPath, CancellationToken ct)
    {
        var n = cuts.Count;
        var wanted = false;
        for (var i = 0; i < n && !wanted; i++) wanted = CinematicMotionPresets.FindByKey(cuts[i].MotionKey) is not null;
        if (!wanted || string.IsNullOrWhiteSpace(outputPath)) return default;
        var ffmpeg = SafeResolve();
        if (ffmpeg is null) return default;
        for (var i = 0; i < n; i++)
            if (string.IsNullOrWhiteSpace(cuts[i].VideoPath) || !File.Exists(cuts[i].VideoPath)) return default;   // 누락 컷은 종전 경로가 보고
        string full;
        try { full = Path.GetFullPath(outputPath); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return default; }

        var temps = new List<string>(n);
        var list = SessionTemp(full + ".concat.txt");
        var canceled = new HybridOutcome(new VideoStitchResult(false, false, null, n, "취소됨"), null, 0, 0, 0, 0, 0, 0);
        // ⚡ 20차 — 휩 팬 묶음 렌더는 띄워 두고 직통 복사 · 정규화와 겹친다(실패 = 어차피 전체 폴백이라 결과가 이후 분기를 바꾸지 않음).
        //    조기 반환 · 예외 시에는 finally 에서 취소 후 끝까지 기다린 뒤 임시본을 지운다(쓰는 중인 파일 삭제 · 잔존 방지).
        List<(Task<bool> Run, string Temp)>? groupRuns = null;
        CancellationTokenSource? groupCts = null;
        try
        {
            var dir = Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            var (measured, synced) = await MeasureCutDurationsAsync(cuts, ct).ConfigureAwait(false);
            var probes = new StitchProbe?[n];
            var known = false;
            for (var i = 0; i < n; i++)
            {
                probes[i] = TrustedCuts ?? await SafeProbeAsync(ffmpeg, cuts[i].VideoPath, ct).ConfigureAwait(false);
                known |= probes[i] is { Width: > 0, Height: > 0 };
            }
            if (ct.IsCancellationRequested) return canceled;
            if (!known) return default;   // 해상도 불명 → 모션 식을 만들 수 없음(종전 경로가 '생략'으로 보고)
            var plan = PlanTranscode(probes);
            int w = plan.Width & ~1, h = plan.Height & ~1;
            var audio = plan.AllAudio;

            var dur = new double[n];
            for (var i = 0; i < n; i++)
                dur[i] = measured[i].DurationSec > 0 && double.IsFinite(measured[i].DurationSec) ? measured[i].DurationSec : MultiDurationPlanner.ShotSeconds;
            // whip[i] = 컷 i 의 진입 경계(i-1 → i)가 휩 팬 전환
            var whip = new bool[n];
            for (var i = 1; i < n; i++)
                whip[i] = CinematicMotionPresets.FindByKey(cuts[i].MotionKey)?.Kind == CinematicMotionKind.WhipPan
                       && dur[i - 1] >= MotionFilterCompiler.WhipPanMinCutSec && dur[i] >= MotionFilterCompiler.WhipPanMinCutSec;

            var specProber = StreamSpecProber ?? (_defaultRunner ? DefaultStreamSpecProbeAsync : null);
            var segments = new List<string>(n);
            int motion = 0, skipped = 0, whips = 0, copied = 0, rendered = 0;
            var plain = new List<(int Segment, string Source, string Temp, bool Conformant, double SourceSec)>(n);
            for (var s = 0; s < n;)
            {
                if (ct.IsCancellationRequested) return canceled;
                var e = s;
                while (e + 1 < n && whip[e + 1]) e++;
                var src = Path.GetFullPath(cuts[s].VideoPath);
                var tmp = SessionTemp(full + MotionFilterCompiler.TempInfix + s.ToString(CultureInfo.InvariantCulture) + MotionFilterCompiler.SegmentExtension);

                // 묶음 첫 컷의 컷 내 모션(휩 팬 키가 2번째 이후 컷인데 전환 조건 미달이면 모션 없이 '생략')
                string? motionFilter = null;
                var preset = CinematicMotionPresets.FindByKey(cuts[s].MotionKey);
                if (preset is not null)
                {
                    var p = probes[s];
                    var fps = p is { Fps: > 0 } ? Math.Min(p.Fps, MaxNormalizeFps) : DefaultNormalizeFps;
                    if (!(s > 0 && preset.Kind == CinematicMotionKind.WhipPan) && p is { Width: > 0, Height: > 0, NonSquareSar: false })
                        motionFilter = MotionFilterCompiler.CompileForStandard(cuts[s].MotionKey, p.Width, p.Height, fps);
                    if (motionFilter is null) skipped++;
                }

                if (e > s)
                {
                    var inputs = new string[e - s + 1];
                    var filters = new string?[inputs.Length];
                    var gd = new double[inputs.Length];
                    for (var k = 0; k < inputs.Length; k++) { inputs[k] = Path.GetFullPath(cuts[s + k].VideoPath); gd[k] = dur[s + k]; }
                    filters[0] = motionFilter;
                    temps.Add(tmp);
                    groupCts ??= CancellationTokenSource.CreateLinkedTokenSource(ct);
                    (groupRuns ??= new List<(Task<bool> Run, string Temp)>(2)).Add(
                        (RunSegmentCachedAsync(ffmpeg, MotionFilterCompiler.BuildWhipPanGroupArgs(inputs, filters, gd, w, h, audio, tmp, FastPreview), inputs, tmp, groupCts.Token), tmp));
                    if (motionFilter is not null) motion++;
                    whips += e - s;
                    rendered += inputs.Length;
                    segments.Add(tmp);
                    s = e + 1;
                    continue;
                }

                if (motionFilter is not null)
                {
                    temps.Add(tmp);
                    var okMotion = await RunSegmentCachedAsync(ffmpeg, MotionFilterCompiler.BuildStandardSegmentArgs(src, motionFilter, w, h, audio, tmp, FastPreview), [src], tmp, ct).ConfigureAwait(false);
                    if (ct.IsCancellationRequested) return canceled;
                    if (okMotion && File.Exists(tmp) && new FileInfo(tmp).Length > 0) { motion++; rendered++; segments.Add(tmp); s++; continue; }
                    TryDelete(tmp);
                    skipped++;   // 모션 인코딩 실패 → 이 컷은 모션 없이 진행
                }

                StitchStreamSpec? spec = TrustedCuts is null ? null
                    : new StitchStreamSpec(MotionFilterCompiler.StandardVideoCodec, MotionFilterCompiler.StandardPixFmt, null, 0, 0);
                if (spec is null && specProber is not null)
                {
                    try { spec = await specProber(ffmpeg, src, ct).ConfigureAwait(false); }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { return canceled; }
                    catch (Exception ex) { Program.Log("Stitch.StreamSpecProbe", ex); }
                }
                // 모션 없는 컷은 모션 적용 여부가 확정된 뒤에 처리(모션이 하나도 안 걸리면 종전 무손실 경로로 넘기므로 미리 돌리지 않는다)
                plain.Add((segments.Count, src, tmp, IsStandardConformant(probes[s], spec, w, h, audio), measured[s].DurationSec));
                segments.Add(tmp);
                s++;
            }
            if (motion == 0 && whips == 0) return default;   // 실제 적용된 모션이 없으면 종전 무손실 경로가 더 낫다

            // ⚡ 직통 복사 — 표준 규격 컷은 재인코딩 없이 스트림만 TS 세그먼트로 옮긴다. 컷끼리 독립이고 비용 대부분이 프로세스 기동이라
            //    한꺼번에 병렬 실행(실측 6컷 순차 ≈0.9초 → 병렬 ≈0.3초). 복사 실패·비표준 컷의 정규화 재인코딩은 아래에서 종전대로 순차.
            for (var i = 0; i < plain.Count; i++) if (!temps.Contains(plain[i].Temp)) temps.Add(plain[i].Temp);
            var copies = new Task<bool>?[plain.Count];
            for (var i = 0; i < plain.Count; i++)
                if (plain[i].Conformant) copies[i] = _run(ffmpeg, MotionFilterCompiler.BuildCopySegmentArgs(plain[i].Source, audio, plain[i].Temp), ct);
            for (var i = 0; i < plain.Count; i++)
                if (copies[i] is { } c)
                {
                    try { await c.ConfigureAwait(false); }
                    catch (Exception ex) when (!ct.IsCancellationRequested) { Program.Log("Stitch.HybridCopy", ex); }   // 개별 실패는 아래 정규화로 구제
                }
            if (ct.IsCancellationRequested) return canceled;
            // 🧮 직통 복사 세그먼트만 원본 MP4 실측 길이를 concat duration 으로 명시(B프레임 TS 길이 추정 1프레임 부족 → PTS 겹침 · 프레임 유실 방지).
            //    렌더 세그먼트는 B프레임 0(SegmentBFrames)이라 TS 길이가 정확하다.
            var segSec = new double[segments.Count];
            for (var i = 0; i < plain.Count; i++)
            {
                var (seg, src, tmp, _, sourceSec) = plain[i];
                if (copies[i] is { IsCompletedSuccessfully: true, Result: true } && File.Exists(tmp) && new FileInfo(tmp).Length > 0) { copied++; segSec[seg] = sourceSec; continue; }
                if (copies[i] is not null) TryDelete(tmp);
                var okNorm = await _run(ffmpeg, MotionFilterCompiler.BuildStandardSegmentArgs(src, null, w, h, audio, tmp, FastPreview), ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested) return canceled;
                if (!okNorm || !File.Exists(tmp) || new FileInfo(tmp).Length == 0) return default;
                rendered++;
            }
            if (groupRuns is not null)
                for (var i = 0; i < groupRuns.Count; i++)
                {
                    var (run, gtmp) = groupRuns[i];
                    var okGroup = await run.ConfigureAwait(false);
                    if (ct.IsCancellationRequested) return canceled;
                    if (!okGroup || !File.Exists(gtmp) || new FileInfo(gtmp).Length == 0) return default;
                }

            File.WriteAllText(list, BuildConcatList(segments, segSec), new UTF8Encoding(false));
            var ok = await _run(ffmpeg, MotionFilterCompiler.BuildHybridConcatArgs(list, full, audio), ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested) { TryDelete(full); return canceled; }
            if (!ok || !File.Exists(full) || new FileInfo(full).Length == 0) { TryDelete(full); return default; }

            // 휩 팬 겹침 0.30초 = 경계 양쪽 컷이 0.15초씩 줄어든다 → 이후 자막·나레이션·BGM·효과음 경계가 실제 전환 한가운데에 맞는다
            var adjusted = new StitchCut[n];
            for (var i = 1; i < n; i++)
            {
                if (!whip[i]) continue;
                dur[i - 1] -= MotionFilterCompiler.WhipPanHalfSec;
                dur[i] -= MotionFilterCompiler.WhipPanHalfSec;
            }
            for (var i = 0; i < n; i++)
                adjusted[i] = whip[i] || (i + 1 < n && whip[i + 1]) ? measured[i] with { DurationSec = dur[i] } : measured[i];
            var inv = CultureInfo.InvariantCulture;
            var msg = n.ToString(inv) + "컷 합본 완료(⚡ 하이브리드 — 직통 복사 " + copied.ToString(inv) + "컷 · 렌더 " + rendered.ToString(inv) + "컷 · "
                    + w.ToString(inv) + "x" + h.ToString(inv) + " · " + MotionFilterCompiler.StandardFps.ToString(inv) + "fps)";
            return new HybridOutcome(new VideoStitchResult(true, false, full, n, msg), adjusted, synced, motion, skipped, whips, copied, rendered);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return canceled; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Program.Log("Stitch.Hybrid", ex);
            TryDelete(full);
            return default;
        }
        finally
        {
            if (groupRuns is not null)
            {
                var pending = false;
                for (var i = 0; i < groupRuns.Count; i++) pending |= !groupRuns[i].Run.IsCompleted;
                if (pending)
                {
                    try { groupCts!.Cancel(); }
                    catch (AggregateException ex) { Program.Log("Stitch.HybridGroupCancel", ex); }
                }
                for (var i = 0; i < groupRuns.Count; i++)
                {
                    try { await groupRuns[i].Run.ConfigureAwait(false); }
                    catch (Exception ex) when (ex is not OutOfMemoryException) { if (ex is not OperationCanceledException) Program.Log("Stitch.HybridGroup", ex); }
                }
            }
            groupCts?.Dispose();
            TryDelete(list);
            for (var i = 0; i < temps.Count; i++) TryDelete(temps[i]);
        }
    }

    // ───────────── 🔊 컷 경계 전환 효과음 — 3트랙(원본/나레이션 · BGM · 효과음) 마스터 믹스 ─────────────

    /// <summary>전환 효과음 배치 계획 — 경계 시각(초 · 실측 컷 길이 누적) · 1회 길이 · 출처(Openverse 면 credits.md 기록).</summary>
    public sealed record TransitionSfxPlan(string Path, double[] BoundariesSec, double ClipSec, OpenverseSfxTrack? Credit)
    {
        /// <summary>🎚 45차 — 2패스 선형 유지를 위해 효과음 트랙만 낮춘 양(dB · 0 = 종전 <see cref="AudioSfxEngine.TransitionGain"/> 그대로).</summary>
        public double TrimDb { get; init; }
        /// <summary>효과음 믹스 선형 게인 = <see cref="AudioSfxEngine.TransitionGain"/> × 10^(−<see cref="TrimDb"/>/20).</summary>
        public double Gain => TrimDb > 0 && double.IsFinite(TrimDb) ? AudioSfxEngine.TransitionGain * Math.Pow(10, -TrimDb / 20) : AudioSfxEngine.TransitionGain;
    }

    /// <summary>
    /// 🎚 3트랙 마스터 믹스 인자 — 입력 0 = 합본 영상, (BGM 있으면) 1 = BGM 루프, 마지막 = 효과음.
    ///   ▸ BGM: 종전과 같은 체인(음량 · 페이드 인/아웃 · <see cref="BuildDuckVolumeFilter"/> −8dB 덕킹). 덕킹 식은 BGM 트랙에만 걸린다.
    ///   ▸ 효과음: <see cref="AudioSfxEngine.BuildTransitionSfxChain"/> — 컷 경계 중앙 정렬 <c>adelay</c> · 양끝 0.12초 <c>afade</c> · 복제본끼리 겹침 없음.
    ///   ▸ 세 트랙을 같은 44.1kHz/fltp/스테레오로 맞춘 뒤 <c>amix normalize=0</c>(트랙 간 레벨 간섭 없음) → <see cref="MasterLimiterFilter"/>.
    /// </summary>
    public static string[] BuildMasterMixArgs(string videoPath, string? bgmPath, TransitionSfxPlan sfx, double videoDurationSec, int bgmVolumePct, bool videoHasAudio,
                                              string outputPath, bool legacyAmix, IReadOnlyList<AudioDuckWindow>? duckWindows)
        => BuildMasterMixArgs(videoPath, bgmPath, sfx, videoDurationSec, bgmVolumePct, videoHasAudio, outputPath, legacyAmix, duckWindows, clipAudioPath: null);

    /// <summary>
    /// 🎚 4트랙 마스터 믹스 인자 — 3트랙(<see cref="BuildMasterMixArgs(string, string?, TransitionSfxPlan, double, int, bool, string, bool, IReadOnlyList{AudioDuckWindow}?)"/>)
    /// + 🎙 영상 컷 원본 오디오 베드(<paramref name="clipAudioPath"/> — 마지막 입력). 트랙 순서 = [원본/나레이션] · [영상 컷 원본 오디오] · [BGM] · [효과음].
    /// 베드가 null/빈 값이면 3트랙 인자와 문자열까지 동일.
    /// </summary>
    public static string[] BuildMasterMixArgs(string videoPath, string? bgmPath, TransitionSfxPlan sfx, double videoDurationSec, int bgmVolumePct, bool videoHasAudio,
                                              string outputPath, bool legacyAmix, IReadOnlyList<AudioDuckWindow>? duckWindows, string? clipAudioPath)
    {
        ArgumentNullException.ThrowIfNull(sfx);
        var hasClip = !string.IsNullOrWhiteSpace(clipAudioPath);
        var inv = CultureInfo.InvariantCulture;
        var d = videoDurationSec > 0 && double.IsFinite(videoDurationSec) ? videoDurationSec : MultiDurationPlanner.ShotSeconds;
        var ds = d.ToString("0.###", inv);
        const string norm = "aresample=44100,aformat=sample_fmts=fltp:channel_layouts=stereo";
        var hasBgm = !string.IsNullOrWhiteSpace(bgmPath);
        var args = new List<string>(32) { "-y", "-hide_banner", "-loglevel", "error", "-i", videoPath };
        if (hasBgm) args.AddRange(["-stream_loop", "-1", "-i", bgmPath!]);
        args.AddRange(["-i", sfx.Path]);
        if (hasClip) args.AddRange(["-i", clipAudioPath!]);
        var f = new StringBuilder(512);
        var tracks = 0;
        if (videoHasAudio) { f.Append("[0:a]").Append(norm).Append(",apad,atrim=0:").Append(ds).Append(",asetpts=PTS-STARTPTS[orig];"); tracks++; }
        if (hasClip) { f.Append(hasBgm ? "[3:a]" : "[2:a]").Append(norm).Append(",apad,atrim=0:").Append(ds).Append(",asetpts=PTS-STARTPTS[clip];"); tracks++; }
        if (hasBgm)
        {
            var fin = Math.Min(StitchBgm.FadeInSec, d * 0.4);
            var fout = Math.Min(StitchBgm.FadeOutSec, d * 0.4);
            f.Append("[1:a]").Append(norm).Append(",atrim=0:").Append(ds).Append(",asetpts=PTS-STARTPTS,volume=").Append((StitchBgm.ClampVolume(bgmVolumePct) / 100.0).ToString("0.###", inv))
             .Append(",afade=t=in:st=0:d=").Append(fin.ToString("0.###", inv))
             .Append(",afade=t=out:st=").Append(Math.Max(0, d - fout).ToString("0.###", inv)).Append(":d=").Append(fout.ToString("0.###", inv));
            if (BuildDuckChain(duckWindows) is { } duckFilter) f.Append(',').Append(duckFilter);   // 🎙 2.2kHz 대사 대역 EQ + 전체 −8dB
            f.Append(",apad,atrim=0:").Append(ds).Append("[bgm];");
            tracks++;
        }
        f.Append(AudioSfxEngine.BuildTransitionSfxChain((hasBgm ? "2" : "1") + ":a", sfx.BoundariesSec, sfx.ClipSec, d, "sfx", legacyAmix, sfx.Gain)).Append(';');
        tracks++;
        if (videoHasAudio) f.Append("[orig]");
        if (hasClip) f.Append("[clip]");
        if (hasBgm) f.Append("[bgm]");
        f.Append("[sfx]");
        if (tracks > 1)
        {
            f.Append("amix=inputs=").Append(tracks.ToString(inv)).Append(":duration=first:dropout_transition=0");
            if (legacyAmix) f.Append(",volume=").Append(tracks.ToString(inv)); else f.Append(":normalize=0");
            f.Append(',');
        }
        f.Append(MasterOutputChain).Append("[aout]");   // 📺 리미터 → EBU R128 −14 LUFS
        args.AddRange(["-filter_complex", f.ToString(), "-map", "0:v:0", "-map", "[aout]", "-c:v", "copy", "-c:a", "aac", "-b:a", "192k", "-t", ds, "-movflags", "+faststart", outputPath]);
        return args.ToArray();
    }

    /// <summary>
    /// 효과음 배치 계획 — 경계 = 실측 컷 길이 누적(<paramref name="cuts"/> 는 ffprobe 싱크 · 휩 팬 겹침 보정 후), 1회 길이 = 음원 실측 길이와 경계 간격으로 제한.
    /// 컷 1개 · 음원 누락 · 넣을 자리가 없으면 null(효과음 생략).
    /// </summary>
    private async Task<TransitionSfxPlan?> BuildTransitionSfxPlanAsync(TransitionSfxClip? clip, IReadOnlyList<StitchCut> cuts, CancellationToken ct)
    {
        if (clip is null || cuts.Count < 2 || string.IsNullOrWhiteSpace(clip.Path) || !File.Exists(clip.Path)) return null;
        var durs = new double[cuts.Count];
        for (var i = 0; i < durs.Length; i++) durs[i] = cuts[i].DurationSec > 0 && double.IsFinite(cuts[i].DurationSec) ? cuts[i].DurationSec : MultiDurationPlanner.ShotSeconds;
        var boundaries = AudioSfxEngine.TransitionBoundaries(durs);
        if (clip.OnlyCutIndices is { } only)
        {
            // 지정 컷의 진입 경계만 남긴다 — boundaries[k] = 컷 k → k+1 경계(= 컷 k+1 진입)
            var picked = new List<double>(only.Count);
            for (var k = 0; k < boundaries.Length; k++)
                for (var j = 0; j < only.Count; j++)
                    if (only[j] == k + 1) { picked.Add(boundaries[k]); break; }
            boundaries = picked.ToArray();
        }
        if (boundaries.Length == 0) return null;
        double? srcDur = null;
        var prober = DurationProber ?? (_defaultRunner ? DefaultDurationProbeAsync : null);
        if (prober is not null && SafeResolve() is { } ffmpeg)
        {
            try { srcDur = await prober(ffmpeg, clip.Path, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return null; }
            catch (Exception ex) { Program.Log("Stitch.SfxDurationProbe", ex); }
        }
        var clipSec = AudioSfxEngine.PlanTransitionClipSeconds(boundaries, TotalDurationOf(cuts), srcDur);
        return clipSec > 0 ? new TransitionSfxPlan(Path.GetFullPath(clip.Path), boundaries, clipSec, clip.Credit) : null;
    }


    /// <summary>
    /// 🔊 효과음 포함 마스터 믹스 → 합본 자리 교체. <paramref name="bgm"/> null = 원본 오디오 + 효과음 2트랙(무음 영상이면 효과음 단독).
    /// 실패는 false(합본 원본 유지) — 호출자가 BGM 만이라도 종전 경로로 믹싱한다.
    /// </summary>
    private async Task<bool> MixMasterWithSfxAsync(string videoPath, StitchBgm? bgm, TransitionSfxPlan sfx, double durationSec, bool knownAudio, IReadOnlyList<AudioDuckWindow>? duck, CancellationToken ct, string? clipBed = null)
    {
        var ffmpeg = SafeResolve();
        if (ffmpeg is null) return false;
        var tmp = SessionTemp(videoPath + BgmTempSuffix);
        try
        {
            var hasAudio = knownAudio || (await SafeProbeAsync(ffmpeg, videoPath, ct).ConfigureAwait(false))?.HasAudio == true;
            if (ct.IsCancellationRequested) return false;
            var legacy = !await SupportsAmixNormalizeAsync(ffmpeg, ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested) return false;
            var bgmFull = bgm is null ? null : Path.GetFullPath(bgm.Path);
            var volumePct = bgm?.VolumePct ?? StitchBgm.DefaultVolumePct;
            var mixArgs = await WithMeasuredLoudnessSfxAsync(ffmpeg,
                trimDb => BuildMasterMixArgs(videoPath, bgmFull, trimDb > 0 ? sfx with { TrimDb = trimDb } : sfx, durationSec, volumePct, hasAudio, tmp, legacy, duck, clipBed), ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested) return false;
            var ran = await _run(ffmpeg, mixArgs, ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested || !ran || !File.Exists(tmp) || new FileInfo(tmp).Length == 0)
            {
                if (!ct.IsCancellationRequested && sfx.Credit is not null) OpenverseSfxProvider.InvalidateCachedFile(sfx.Path);   // 병합 불가 캐시 음원 폐기
                return false;
            }
            File.Move(tmp, videoPath, overwrite: true);
            if (bgm is not null) _lastBgmMastered = true;
            if (sfx.Credit is not null) SfxCreditsWriter.Append(Path.GetDirectoryName(Path.GetFullPath(videoPath)) ?? "", sfx.Credit);   // CC0/PDM 출처 기록
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return false; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Program.Log("Stitch.MasterMix", ex);
            return false;
        }
        finally { TryDelete(tmp); }
    }

    /// <summary>강제 종료로 남은 모션 선렌더 임시본(<c>{output}.motion{N}.mp4</c>) 정리.</summary>
    private static void SweepMotionTemps(string full)
    {
        try
        {
            var dir = Path.GetDirectoryName(full);
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return;
            foreach (var f in Directory.EnumerateFiles(dir, Path.GetFileName(full) + MotionFilterCompiler.TempInfix + "*.mp4")) TryDelete(f);
            foreach (var f in Directory.EnumerateFiles(dir, Path.GetFileName(full) + MotionFilterCompiler.TempInfix + "*" + MotionFilterCompiler.SegmentExtension)) TryDelete(f);   // 하이브리드 TS 세그먼트
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
        SweepStaleSessionDirs(full);   // 🧪 강제 종료로 남은 샌드박스 세션
    }

    // ───────────── 💬 CF급 모션 자막(Kinetic Text) — ASS 페이드인 + 미세 슬라이드업 · 어절 단위 균형 줄바꿈 ─────────────

    /// <summary>
    /// 💬 모션 자막(기본 false = 종전 SRT + <c>force_style</c> 고정 자막과 인자·문구까지 동일). true 면 번인 시 같은 스타일의 ASS 를 만들어
    /// 자막마다 <see cref="KineticFadeInMs"/> 페이드인 + <see cref="KineticSlideUp"/> 단위 슬라이드업으로 등장시키고(끝은 <see cref="KineticFadeOutMs"/> 페이드아웃 — 27차), 긴 1줄 자막은
    /// <see cref="BalanceCaptionLines"/> 로 어절 단위 균형 2줄을 만든다(합본 옆 .srt 도 같은 문구). ASS 기록·번인 실패는 종전 SRT 번인으로 폴백.
    /// libass 오버라이드 태그만 쓰므로 추가 디코드·필터 패스가 없다(저사양 부하 동일).
    /// </summary>
    public bool KineticCaptions { get; set; }

    /// <summary>등장 페이드인 길이(ms) · 슬라이드업 거리(ASS PlayRes 단위 — PlayResY 288 기준, 1080p ≈ 30px).</summary>
    public const int KineticFadeInMs = 250, KineticSlideUp = 8;
    /// <summary>ffmpeg 가 SRT 를 ASS 로 바꿀 때 쓰는 기본 PlayRes(실측 · <c>ffmpeg -i x.srt x.ass</c>) — 같은 값이라 글자 크기·여백이 고정 자막과 같다.</summary>
    public const int AssPlayResX = 384, AssPlayResY = 288;
    /// <summary>하단 여백(<see cref="BuildSubtitleForceStyle"/> 의 <c>MarginV</c>) · ffmpeg 기본 좌우 여백.</summary>
    public const int CaptionMarginV = 68, AssMarginLR = 10;
    /// <summary>균형 줄바꿈 1줄 상한 — 한글(<see cref="SubtitlePostProcessor.MaxLineChars"/>) · 라틴.</summary>
    public const int KineticLatinLineChars = 42;
    /// <summary>모션 자막 임시 ASS 접미사(합본 옆 · 번인 후 삭제).</summary>
    public const string KineticAssSuffix = ".kinetic.ass";

    /// <summary>
    /// 💬 27차 — 퇴장 페이드아웃 길이(ms). 종전에는 자막이 컷 끝에서 한 프레임에 사라졌다(등장만 부드럽고 퇴장은 뚝 끊김).
    /// 끝 0.15초(24fps ≈ 4프레임) 동안 박스째 사라지게 해 다음 자막의 등장 · 컷 전환과 이어지게 한다. 위치 이동은 없다(안착 위치 그대로 — 고정 자막과 같은 자리).
    /// </summary>
    public const int KineticFadeOutMs = 150;
    /// <summary>퇴장 페이드를 거는 최소 자막 길이(초) — 미만(등장 0.25 + 퇴장 0.15 를 빼면 읽을 시간이 0.6초도 안 남는 자막)은 종전 태그 그대로.</summary>
    public const double KineticFadeOutMinSec = 1.0;

    /// <summary>자막 1개 등장 태그 — 하단 중앙(an2) 기준점에서 <see cref="KineticSlideUp"/> 아래 → 제자리로 <see cref="KineticFadeInMs"/> 동안 이동 + 페이드인.</summary>
    public static string KineticOverrideTag() => KineticOverrideTag(fadeOut: false);

    /// <summary>
    /// <see cref="KineticOverrideTag()"/> + 자막 길이별 퇴장 — <see cref="KineticFadeOutMinSec"/> 이상이면 끝 <see cref="KineticFadeOutMs"/> 페이드아웃,
    /// 미만 · 비정상 값이면 종전 태그와 문자열까지 동일.
    /// </summary>
    public static string KineticOverrideTag(double durationSec)
        => KineticOverrideTag(fadeOut: double.IsFinite(durationSec) && durationSec >= KineticFadeOutMinSec);

    private static string KineticOverrideTag(bool fadeOut)
    {
        var inv = CultureInfo.InvariantCulture;
        var x = (AssPlayResX / 2).ToString(inv);
        var y = AssPlayResY - CaptionMarginV;
        var ms = KineticFadeInMs.ToString(inv);
        var outMs = fadeOut ? KineticFadeOutMs.ToString(inv) : "0";
        return "{\\fad(" + ms + "," + outMs + ")\\move(" + x + "," + (y + KineticSlideUp).ToString(inv) + "," + x + "," + y.ToString(inv) + ",0," + ms + ")}";
    }

    /// <summary>
    /// 💬 59차 — 같은 문구 이어짐(바로 앞 컷이 같은 문구 · <see cref="IsSameCaptionText"/>)의 둘째 이후 자막 태그: 등장 페이드인 · 슬라이드업 없이
    /// 안착 위치(<see cref="KineticOverrideTag()"/> 의 <c>\move</c> 끝점 = <c>\pos</c>)에 그대로 찍는다. <paramref name="fadeOut"/> = 이어짐의 끝에서 <see cref="KineticFadeOutMs"/> 퇴장 페이드.
    /// </summary>
    public static string KineticHoldTag(bool fadeOut)
    {
        var inv = CultureInfo.InvariantCulture;
        var outMs = fadeOut ? KineticFadeOutMs.ToString(inv) : "0";
        return "{\\fad(0," + outMs + ")\\pos(" + (AssPlayResX / 2).ToString(inv) + "," + (AssPlayResY - CaptionMarginV).ToString(inv) + ")}";
    }

    /// <summary>ASS 타임코드 <c>H:MM:SS.cc</c>(센티초 반올림 · 음수 0).</summary>
    public static string FormatAssTime(double seconds)
    {
        var cs = (long)Math.Round(Math.Max(0, double.IsFinite(seconds) ? seconds : 0) * 100.0, MidpointRounding.AwayFromZero);
        var h = cs / 360_000; cs -= h * 360_000;
        var m = cs / 6000; cs -= m * 6000;
        var s = cs / 100; cs -= s * 100;
        var inv = CultureInfo.InvariantCulture;
        return h.ToString(inv) + ":" + m.ToString("00", inv) + ":" + s.ToString("00", inv) + "." + cs.ToString("00", inv);
    }

    /// <summary>
    /// 💬 모션 자막 ASS 본문 — 타임라인은 <see cref="SubtitleGeneratorService.BuildSrt"/> 와 같은 규칙(앞 컷 길이 누적 · 빈 문구 컷은 시간만 소비).
    /// 스타일은 <see cref="BuildSubtitleForceStyle"/> 와 같은 값(하단 중앙 · 흰 글씨 · 반투명 다크 박스). 자막이 없으면 빈 문자열.
    /// 💬 59차 — 바로 이웃한 두 컷이 같은 문구(58차 쉼 생략과 같은 판정)면 앞 자막은 퇴장 페이드 없이, 뒤 자막은 <see cref="KineticHoldTag"/> 로 이어 찍는다
    /// (종전: 컷 경계에서 0.15초 꺼졌다가 0.25초 페이드인 + 슬라이드업으로 다시 뜸). 이어짐 끝 퇴장 페이드는 이어진 표시 길이 합 ≥ <see cref="KineticFadeOutMinSec"/>.
    /// 이벤트 수 · 시각 · 문구는 종전과 같고, 같은 문구 이웃이 없으면 출력 바이트 동일.
    /// </summary>
    public static string BuildKineticAss(IReadOnlyList<SubtitleCut> cuts, string fontFamily)
    {
        ArgumentNullException.ThrowIfNull(cuts);
        var inv = CultureInfo.InvariantCulture;
        var events = new StringBuilder(cuts.Count * 96);
        string tagIn = KineticOverrideTag(fadeOut: false), tagInOut = KineticOverrideTag(fadeOut: true);   // 태그 2종을 한 번만 조립
        string? holdTag = null, holdOutTag = null;   // 💬 59차 — 같은 문구 이어짐이 있을 때만 조립
        var start = 0.0;
        var runSec = 0.0;   // 💬 59차 — 같은 문구 이어짐의 누적 표시 길이(이어짐 첫 자막부터)
        var prev = -1;      // 💬 63차 — 바로 앞의 시간을 쓰는 컷(0초 · NaN 컷은 화면에 없어 이웃 판정에서 건너뜀 · ApplyCaptionBreath 와 같은 판정)
        for (var i = 0; i < cuts.Count; i++)
        {
            var dur = cuts[i].DurationSec > 0 && double.IsFinite(cuts[i].DurationSec) ? cuts[i].DurationSec : 0;
            if (!(dur > 0)) continue;   // 시간 0 컷: 이벤트 없음 · 시각 누적 없음(종전과 같음) · 이어짐을 끊지 않음(63차)
            var text = AssText(cuts[i].Script);
            if (text.Length > 0)
            {
                var next = NextTimedCut(cuts, i);
                var held = prev >= 0 && IsShownCaption(cuts[prev]) && IsSameCaptionText(cuts[prev].Script, cuts[i].Script);
                var holdsOn = next >= 0 && IsShownCaption(cuts[next]) && IsSameCaptionText(cuts[i].Script, cuts[next].Script);
                runSec = held ? runSec + dur : dur;
                string tag;
                if (!held) tag = !holdsOn && dur >= KineticFadeOutMinSec ? tagInOut : tagIn;   // 💬 27차 — 충분히 긴 자막만 퇴장 페이드(이어지면 퇴장 없음)
                else if (!holdsOn && runSec >= KineticFadeOutMinSec) tag = holdOutTag ??= KineticHoldTag(fadeOut: true);
                else tag = holdTag ??= KineticHoldTag(fadeOut: false);
                events.Append("Dialogue: 0,").Append(FormatAssTime(start)).Append(',').Append(FormatAssTime(start + dur)).Append(",Default,,0,0,0,,")
                      .Append(tag).Append(text).Append('\n');
            }
            prev = i;
            start += dur;
        }
        if (events.Length == 0) return "";
        var sb = new StringBuilder(640 + events.Length);
        sb.Append("[Script Info]\nScriptType: v4.00+\nPlayResX: ").Append(AssPlayResX.ToString(inv)).Append("\nPlayResY: ").Append(AssPlayResY.ToString(inv))
          .Append("\nScaledBorderAndShadow: yes\nWrapStyle: 0\nYCbCr Matrix: None\n\n[V4+ Styles]\n")
          .Append("Format: Name, Fontname, Fontsize, PrimaryColour, SecondaryColour, OutlineColour, BackColour, Bold, Italic, Underline, StrikeOut, ScaleX, ScaleY, Spacing, Angle, BorderStyle, Outline, Shadow, Alignment, MarginL, MarginR, MarginV, Encoding\n")
          .Append("Style: Default,").Append(SanitizeStyleValue(fontFamily)).Append(",16,&H00FFFFFF,&H00FFFFFF,&H73000000,&H73000000,0,0,0,0,100,100,0,0,3,6,0,2,")
          .Append(AssMarginLR.ToString(inv)).Append(',').Append(AssMarginLR.ToString(inv)).Append(',').Append(CaptionMarginV.ToString(inv)).Append(",1\n\n")
          .Append("[Events]\nFormat: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text\n")
          .Append(events);
        return sb.ToString();
    }

    // 문구 → ASS 텍스트: 줄 정리(앞뒤 공백 · 빈 줄 제거) → \N 결합. 중괄호는 오버라이드 블록으로 읽히지 않게 전각으로, 역슬래시는 이스케이프로 읽히지 않게 전각으로.
    private static string AssText(string? script)
    {
        if (string.IsNullOrWhiteSpace(script)) return "";
        var lines = script.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
        var sb = new StringBuilder(script.Length + 8);
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;
            if (sb.Length > 0) sb.Append("\\N");
            foreach (var ch in line)
                sb.Append(ch switch { '{' => '｛', '}' => '｝', '\\' => '＼', _ => ch });
        }
        return sb.ToString();
    }

    /// <summary>
    /// 💬 어절 단위 균형 줄바꿈 — 한 줄 상한(한글 <see cref="SubtitlePostProcessor.MaxLineChars"/> · 라틴 <see cref="KineticLatinLineChars"/>)을 넘는 문구를
    /// 두 줄 길이 차가 가장 작은 어절 경계에서 나눈다. 어절이 3개 이상이면 한 줄에 1어절만 남는 분할(외톨이 줄)을 피한다.
    /// 문장부호 뒤는 우대, 관형격 '의' 뒤는 감점. 상한 이하 · 어절 1개는 그대로(한글은 공백 정리), 줄 구분은 <c>\n</c>.
    /// </summary>
    public static string BalanceCaptionLines(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return text ?? "";
        var flat = CollapseWhitespace(text);
        var hangul = false;
        foreach (var ch in flat) if (ch is >= '가' and <= '힣') { hangul = true; break; }
        var limit = hangul ? SubtitlePostProcessor.MaxLineChars : KineticLatinLineChars;
        if (flat.Length <= limit) return hangul ? flat : text;
        var words = 1;
        foreach (var ch in flat) if (ch == ' ') words++;
        if (words < 2) return text;

        var best = -1;
        var bestScore = double.MaxValue;
        var left = 0;
        for (var i = 1; i < flat.Length - 1; i++)
        {
            if (flat[i] != ' ') continue;
            left++;
            int len1 = i, len2 = flat.Length - i - 1, right = words - left;
            double score = Math.Abs(len1 - len2) + 10.0 * (Math.Max(0, len1 - limit) + Math.Max(0, len2 - limit));
            if (words >= 3 && (left == 1 || right == 1)) score += 100;   // 외톨이 줄 방지(특히 마지막 줄 1어절)
            if (len1 > len2) score += 0.25;                              // 동률이면 아랫줄이 긴 피라미드형
            var last = flat[i - 1];
            if (last is ',' or '.' or '!' or '?' or '…' or '，' or '。' or ':' or ';') score -= 4;
            else if (last == '의' && i >= 2 && flat[i - 2] != ' ') score += 3;
            if (score < bestScore) { bestScore = score; best = i; }
        }
        return best < 0 ? text : string.Concat(flat.AsSpan(0, best), "\n", flat.AsSpan(best + 1));
    }

    /// <summary>자막 컷 전체에 <see cref="BalanceCaptionLines"/> (길이 불변 · 문구만).</summary>
    public static SubtitleCut[] BalanceCaptionCuts(SubtitleCut[] cuts)
    {
        ArgumentNullException.ThrowIfNull(cuts);
        var r = new SubtitleCut[cuts.Length];
        for (var i = 0; i < r.Length; i++)
            r[i] = string.IsNullOrWhiteSpace(cuts[i].Script) ? cuts[i] : cuts[i] with { Script = BalanceCaptionLines(cuts[i].Script) };
        return r;
    }

    /// <summary>
    /// 💬 48차 — 자막 호흡(초). 0(기본) = 종전(연속 자막이 컷 경계에서 바로 이어짐 · SRT/ASS 바이트 동일). &gt; 0 이면 '바로 다음 컷도 자막인' 자막의 끝을
    /// 이만큼 당겨 두 자막 사이에 빈 화면(숨 쉴 틈)을 둔다(<see cref="ApplyCaptionBreath"/>). 자막 시작(컷 경계 · 비트 스냅) · 총 길이 ·
    /// BGM 덕킹 구간(<see cref="BuildDuckWindows"/> — 컷 단위 자막 유무)은 그대로라 오디오는 바뀌지 않는다.
    /// </summary>
    public double CaptionBreathSec { get; set; }

    /// <summary>호흡을 뺀 뒤에도 남아야 하는 최소 표시 길이(초) — 미만이 되는 자막은 줄이지 않는다(<see cref="KineticFadeOutMinSec"/> 와 같은 값 · 퇴장 페이드 유지).</summary>
    public const double CaptionBreathMinShowSec = KineticFadeOutMinSec;

    /// <summary>
    /// 💬 62차 — 같은 문구 이어짐(58 · 59차)의 끝 컷이 쉼을 뺀 뒤 남겨야 하는 최소 길이(초) = 퇴장 페이드 길이(<see cref="KineticFadeOutMs"/>).
    /// 이어짐 끝 자막의 최소 표시 길이(<see cref="CaptionBreathMinShowSec"/>)는 이어진 길이 합으로 재고, 꼬리 컷에는 퇴장 페이드만 담기면 된다.
    /// </summary>
    public const double CaptionBreathHoldTailMinSec = KineticFadeOutMs / 1000.0;

    /// <summary>
    /// 💬 60차 — 호흡을 뺀 뒤의 읽기 속도 상한(공백 · 줄바꿈 제외 글자/초). 한글이 섞인 문구 = <see cref="CaptionBreathMaxCpsHangul"/>, 그 외 = <see cref="CaptionBreathMaxCpsLatin"/>
    /// (언어 카탈로그 <c>GlobalLanguageCatalog</c> 한국어 · 영어 MaxCps 와 같은 값 — 균형 줄바꿈의 라틴 1줄 상한 <see cref="KineticLatinLineChars"/> 도 같은 표).
    /// </summary>
    public const double CaptionBreathMaxCpsHangul = 12, CaptionBreathMaxCpsLatin = 17;

    /// <summary>
    /// 💬 60차 — <paramref name="script"/> 를 <paramref name="showSec"/> 초 보여 줄 때 읽기 속도(공백 제외 글자/초)가 상한 이하인지(할당 없음 · 빈 문구 = true · 길이 ≤ 0 · 비정상 = false).
    /// 57차부터 🎯 목표 길이 숏폼은 톤과 무관하게 쉼을 두는데, 🏢 신뢰 톤의 문장형 자막(18자 안팎)이 1.5~1.7초 컷에 오면 쉼 0.25초가 읽을 시간을 깎아 상한을 넘긴다.
    /// </summary>
    public static bool FitsCaptionReadingSpeed(string? script, double showSec)
    {
        if (string.IsNullOrWhiteSpace(script)) return true;
        if (!(showSec > 0) || !double.IsFinite(showSec)) return false;
        var chars = 0;
        var hangul = false;
        foreach (var ch in script)
        {
            if (char.IsWhiteSpace(ch)) continue;
            chars++;
            if (ch is >= '가' and <= '힣') hangul = true;
        }
        return chars <= (hangul ? CaptionBreathMaxCpsHangul : CaptionBreathMaxCpsLatin) * showSec + 1e-9;
    }

    /// <summary>
    /// 💬 48차 — 표시용 자막 타임라인. 자막 i 의 바로 다음 컷(i+1)도 자막이면 i 를 (길이 − 호흡) + 빈 컷(호흡)으로 나눈다 → SRT · ASS 에서 두 자막 사이 쉼 = 호흡.
    /// 마지막 자막 · 다음 컷이 빈 자막 · 줄인 길이가 <see cref="CaptionBreathMinShowSec"/> 미만인 자막은 그대로. 길이 합 · 자막 시작 시각 불변.
    /// 💬 58차 — 다음 컷이 같은 문구(<see cref="IsSameCaptionText"/>)면 두 컷에 걸쳐 이어지는 한 자막이라 그대로(쉼을 두면 같은 문구가 호흡만큼 꺼졌다 다시 뜬다).
    /// 💬 60차 — 줄인 길이에서 읽기 속도가 상한을 넘는 자막(<see cref="FitsCaptionReadingSpeed"/> false)도 그대로(쉼보다 읽을 시간이 먼저 · 그 경계만 쉼 0).
    /// 💬 61차 — 같은 문구 이어짐(58 · 59차)의 끝 자막은 이어진 표시 길이 합(첫 자막부터 · 쉼 뺀 뒤)으로 읽기 속도를 잰다(종전: 마지막 컷 길이만 — 2.75초 보이는 18자도 1.25초로 재서 쉼 생략).
    /// 💬 62차 — 최소 표시 길이도 이어진 표시 길이 합으로 재고(<see cref="BuildKineticAss"/> 이어짐 끝 퇴장 페이드와 같은 합 · 같은 덧셈 순서), 꼬리 컷은
    /// <see cref="CaptionBreathHoldTailMinSec"/> 만 남으면 된다(종전: 꼬리 컷 길이로만 재서 2.9초 보이는 자막도 꼬리 0.9초면 쉼 생략). 사진 스토리 컷(≥ 1.5초)은 결과 불변.
    /// 💬 63차 — '바로 앞 · 바로 다음 컷'은 시간을 쓰는 컷(길이 &gt; 0 · 유한)끼리 센다. 사이에 낀 0초 · NaN 컷은 화면에 없으므로 이어짐을 끊지 않고 쉼도 막지 않는다
    /// (종전: 같은 문구 사이 0초 컷 하나로 이어짐이 끊겨 한 화면 자막이 꺼졌다 다시 뜨고, 다른 문구 사이면 쉼 0). <see cref="BuildKineticAss"/> 도 같은 판정. 0초 · NaN 컷이 없으면 결과 불변.
    /// 결과는 컷 인덱스와 어긋나므로 SRT · ASS 기록에만 쓴다(덕킹은 원본 컷 단위 배열). 호흡 ≤ 0 · 비정상 값 · 줄일 자막이 없으면 입력 그대로(같은 참조).
    /// </summary>
    public static IReadOnlyList<SubtitleCut> ApplyCaptionBreath(IReadOnlyList<SubtitleCut> cuts, double breathSec)
    {
        ArgumentNullException.ThrowIfNull(cuts);
        if (!(breathSec > 0) || !double.IsFinite(breathSec)) return cuts;
        List<SubtitleCut>? r = null;
        // 💬 61차 · 62차 — 같은 문구 이어짐에서 이 컷 앞까지의 표시 길이 합(이어짐 아님 = 0). BuildKineticAss 59차와 같은 판정 · 같은 덧셈 순서
        //   (이어짐 안에는 쉼이 없어 원본 길이 합 + 쉼 뺀 꼬리 = 그 함수가 이어짐 끝 퇴장 페이드를 재는 runSec).
        var heldSec = 0.0;
        var prev = -1;   // 💬 63차 — 바로 앞의 '시간을 쓰는' 컷(길이 > 0 · 유한). 0초 · NaN 컷은 화면에 없으므로 이웃 판정에서 건너뛴다
        for (var i = 0; i < cuts.Count; i++)
        {
            var c = cuts[i];
            if (!IsTimedCut(c))
            {
                r?.Add(c);   // 시간 0 컷은 그대로 통과(이어짐 누적 · 이웃 관계 불변)
                continue;
            }
            var held = prev >= 0 && IsShownCaption(c) && IsShownCaption(cuts[prev]) && IsSameCaptionText(cuts[prev].Script, c.Script);
            heldSec = held ? heldSec + cuts[prev].DurationSec : 0;
            prev = i;
            var next = NextTimedCut(cuts, i);
            var tailSec = c.DurationSec - breathSec;
            var shownSec = heldSec + tailSec;   // 쉼 뺀 뒤 화면에 이어 보이는 길이(이어짐 아님 = tailSec)
            var breathe = next >= 0 && IsShownCaption(c) && IsShownCaption(cuts[next]) && !IsSameCaptionText(c.Script, cuts[next].Script)
                          && tailSec >= (held ? CaptionBreathHoldTailMinSec : CaptionBreathMinShowSec)   // 💬 62차 — 이어짐 꼬리 컷은 퇴장 페이드 길이만
                          && shownSec >= CaptionBreathMinShowSec                                          // 💬 62차 — 최소 표시 길이도 이어진 길이로
                          && FitsCaptionReadingSpeed(c.Script, shownSec);                                 // 💬 60차 · 61차 이어짐 합
            if (breathe && r is null)
            {
                r = new List<SubtitleCut>(cuts.Count * 2);
                for (var j = 0; j < i; j++) r.Add(cuts[j]);
            }
            if (r is null) continue;
            if (breathe)
            {
                r.Add(c with { DurationSec = c.DurationSec - breathSec });
                r.Add(new SubtitleCut(breathSec, null));
            }
            else r.Add(c);
        }
        return r is null ? cuts : r;
    }

    // SRT · ASS 에 실제로 찍히는 자막(문구 있음 · 길이 > 0) — BuildSrt / BuildKineticAss 와 같은 판정
    private static bool IsShownCaption(SubtitleCut c) => !string.IsNullOrWhiteSpace(c.Script) && IsTimedCut(c);

    // 💬 63차 — 타임라인에서 시간을 쓰는 컷(길이 > 0 · 유한). 아니면 BuildSrt / BuildKineticAss 가 길이 0 으로 세는 컷(문구가 있어도 화면에 없음)
    private static bool IsTimedCut(SubtitleCut c) => c.DurationSec > 0 && double.IsFinite(c.DurationSec);

    // 💬 63차 — i 뒤에서 처음 만나는 시간을 쓰는 컷의 인덱스(없으면 -1). 0초 · NaN 컷 뒤의 자막이 화면에서는 바로 이웃이다
    private static int NextTimedCut(IReadOnlyList<SubtitleCut> cuts, int i)
    {
        for (var j = i + 1; j < cuts.Count; j++)
            if (IsTimedCut(cuts[j])) return j;
        return -1;
    }

    /// <summary>
    /// 💬 58차 — 화면에 같은 글자로 찍히는 문구인지(서수 비교 · 앞뒤 공백 무시 · 공백/줄바꿈 연속은 구분자 1개로 봄 · 할당 없음).
    /// 균형 줄바꿈(<see cref="BalanceCaptionLines"/>)으로 줄 나눔만 달라진 같은 문구도 같다고 본다. 띄어쓰기 유무(<c>"정밀 제어"</c> ↔ <c>"정밀제어"</c>)는 다른 문구.
    /// </summary>
    public static bool IsSameCaptionText(string? a, string? b)
    {
        if (a is null || b is null) return false;
        int i = SkipCaptionSpace(a, 0), j = SkipCaptionSpace(b, 0);
        while (i < a.Length && j < b.Length)
        {
            bool wa = char.IsWhiteSpace(a[i]), wb = char.IsWhiteSpace(b[j]);
            if (wa || wb)
            {
                if (wa != wb) return false;
                i = SkipCaptionSpace(a, i);
                j = SkipCaptionSpace(b, j);
                continue;
            }
            if (a[i] != b[j]) return false;
            i++;
            j++;
        }
        return SkipCaptionSpace(a, i) == a.Length && SkipCaptionSpace(b, j) == b.Length;
    }

    private static int SkipCaptionSpace(string s, int i)
    {
        while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
        return i;
    }

    private static string CollapseWhitespace(string s)
    {
        var sb = new StringBuilder(s.Length);
        var space = false;
        foreach (var ch in s)
        {
            if (char.IsWhiteSpace(ch)) { space = sb.Length > 0; continue; }
            if (space) { sb.Append(' '); space = false; }
            sb.Append(ch);
        }
        return sb.ToString();
    }

    /// <summary>모션 자막 ASS 를 합본 옆(<see cref="KineticAssSuffix"/>)에 기록 — 자막이 없거나 실패하면 null(호출자는 SRT 번인으로 폴백).</summary>
    private string? WriteKineticAss(IReadOnlyList<SubtitleCut> cuts, string outputPath)
    {
        string? font;
        try { font = (SubtitleFontResolver ?? (static () => PromptFlowStudio.Services.Media.FontResolver.FindKoreanFont(bold: false)))(); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { Program.Log("Stitch.SubtitleFont", ex); font = null; }
        var body = BuildKineticAss(cuts, SubtitleFontFamilyFor(font));
        if (body.Length == 0) return null;
        var full = Path.ChangeExtension(Path.GetFullPath(outputPath), null) + KineticAssSuffix;
        var tmp = full + ".tmp";
        try
        {
            File.WriteAllText(tmp, body, new UTF8Encoding(false));
            File.Move(tmp, full, overwrite: true);
            return full;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            Program.Log("Stitch.KineticAss", ex);
            TryDelete(tmp);
            return null;
        }
    }
}
