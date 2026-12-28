using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;

namespace PromptFlowStudio.Services.Render;

/// <summary>
/// ♻ 46차 — 2패스 라우드니스 1차 측정 캐시(프로세스 메모리 · 소유자 = <see cref="PhotoStoryService"/> · 그 서비스가 만드는 스티처끼리 공유 · 스레드 안전).
///   ▸ 정확 캐시만: 측정 인자(필터 그래프 · 길이 · 볼륨 · 덕킹 구간 · 효과음 게인)에서 입력 경로를 내용 지문으로 바꾼 키 → 측정값.
///     같은 입력 · 같은 인자 · 같은 ffmpeg 면 측정을 생략한다(측정은 결정적 함수 → 결과 동일). 그래프가 읽지 않는 입력(무음 합본 영상 등)은 내용과 무관해 고정 표지 —
///     자막 번인만 바뀐 합본도 같은 키. 내용 지문을 못 구하는 입력(없음 · 64MB 초과 · 읽기 실패)이 그래프에 쓰이면 키 없음(캐시 안 함).
///   ▸ 직전 렌더의 효과음 감쇠량을 다른 입력(BGM 교체 등)에 넘겨 쓰는 근사 힌트는 두지 않는다 — 키가 다르면 45차와 같은 순서로 다시 잰다(결정적 재측정).
/// 키에는 ffmpeg 지문과 2패스 표지(<see cref="FFmpegVideoStitchService.TwoPassLoudnessKeyMarker"/>)가 들어가 측정 방식 · ffmpeg 가 바뀌면 적중하지 않는다.
/// 항목 수 상한(<see cref="Capacity"/>) 초과 = 먼저 넣은 항목부터 버린다.
/// </summary>
public sealed class LoudnessMeasureCache
{
    /// <summary>측정 키 접두 · 스키마(컷/세그먼트/BGM 키와 겹치지 않음).</summary>
    public const string MeasurePrefix = "loudm_", KeySchema = "pfs-loudm-v1";
    /// <summary>기본 상한(측정값 항목 수).</summary>
    public const int DefaultCapacity = 256;
    /// <summary>그래프가 읽지 않는 입력 자리 표지.</summary>
    public const string UnusedInputToken = "<unused>";

    private readonly object _gate = new();
    private readonly Dictionary<string, FFmpegVideoStitchService.LoudnessMeasurement> _measures = new(StringComparer.Ordinal);
    private readonly Queue<string> _measureOrder = new();
    private int _hits, _stores;

    public LoudnessMeasureCache(int capacity = DefaultCapacity) => Capacity = Math.Max(1, capacity);

    /// <summary>측정값 항목 수 상한.</summary>
    public int Capacity { get; }
    /// <summary>캐시 수명 동안 측정 적중 수 · 보관 수.</summary>
    public int Hits => Volatile.Read(ref _hits);
    public int Stores => Volatile.Read(ref _stores);
    public int Count { get { lock (_gate) return _measures.Count; } }

    /// <summary>
    /// 측정 키 — <paramref name="measureArgs"/>(<see cref="FFmpegVideoStitchService.BuildLoudnessMeasureArgs"/> 결과)의 <c>-i</c> 값을
    /// 그래프가 그 입력(<c>[n:</c>)을 읽으면 <paramref name="contentOf"/>(내용 지문), 아니면 <see cref="UnusedInputToken"/> 으로 바꾸고
    /// ffmpeg 지문 · 2패스 표지와 함께 해시. <c>-f lavfi</c> 입력은 명세 문자열 그대로. 그래프 없음 · ffmpeg 지문 없음 · 읽는 입력의 지문 없음 = null.
    /// </summary>
    public static string? ComputeMeasureKey(IReadOnlyList<string> measureArgs, string? ffmpegFingerprint, Func<string, string?> contentOf)
    {
        ArgumentNullException.ThrowIfNull(measureArgs);
        ArgumentNullException.ThrowIfNull(contentOf);
        if (string.IsNullOrEmpty(ffmpegFingerprint)) return null;
        string? graph = null;
        for (var i = 0; i < measureArgs.Count - 1 && graph is null; i++) if (measureArgs[i] == "-filter_complex") graph = measureArgs[i + 1];
        if (string.IsNullOrEmpty(graph)) return null;
        var parts = new List<string>(measureArgs.Count + 2) { ffmpegFingerprint, FFmpegVideoStitchService.TwoPassLoudnessKeyMarker };
        var input = 0;
        for (var i = 0; i < measureArgs.Count; i++)
        {
            var a = measureArgs[i];
            if (a != "-i" || i + 1 >= measureArgs.Count) { parts.Add(a); continue; }
            var src = measureArgs[i + 1];
            string? token;
            if (i >= 2 && measureArgs[i - 2] == "-f" && measureArgs[i - 1] == "lavfi") token = "lavfi:" + src;
            else if (!graph.Contains("[" + input.ToString(CultureInfo.InvariantCulture) + ":", StringComparison.Ordinal)) token = UnusedInputToken;
            else token = contentOf(src);
            if (string.IsNullOrEmpty(token)) return null;
            parts.Add("-i");
            parts.Add(token);
            i++;
            input++;
        }
        return PhotoStoryCutCache.ComputeBlobKey(MeasurePrefix, KeySchema, parts);
    }

    /// <summary>측정값 조회 — 적중 시 true(적중 수 +1).</summary>
    public bool TryGetMeasurement(string key, [System.Diagnostics.CodeAnalysis.MaybeNullWhen(false)] out FFmpegVideoStitchService.LoudnessMeasurement measurement)
    {
        ArgumentNullException.ThrowIfNull(key);
        lock (_gate)
        {
            if (_measures.TryGetValue(key, out var m))
            {
                _hits++;
                measurement = m;
                return true;
            }
        }
        measurement = null;
        return false;
    }

    /// <summary>측정값 보관(같은 키 = 덮어씀 · 상한 초과 = 가장 먼저 넣은 항목 제거).</summary>
    public void StoreMeasurement(string key, FFmpegVideoStitchService.LoudnessMeasurement measurement)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(measurement);
        lock (_gate)
        {
            if (!_measures.ContainsKey(key))
            {
                while (_measures.Count >= Capacity && _measureOrder.Count > 0) _measures.Remove(_measureOrder.Dequeue());
                _measureOrder.Enqueue(key);
            }
            _measures[key] = measurement;
            _stores++;
        }
    }
}
