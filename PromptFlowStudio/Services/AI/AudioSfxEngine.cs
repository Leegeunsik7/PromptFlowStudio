using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using PromptFlowStudio.Services.Engines;
using PromptFlowStudio.Services.Media;
using PromptFlowStudio.Services.SmartPublishing;   // ProceduralViralSoundFxSynthesizer(내장 합성 전환 효과음)

namespace PromptFlowStudio.Services.AI;

/// <summary>오디오 트랙 병합 결과. <see cref="Applied"/>=false 면 원본 영상(<see cref="OutputPath"/>=입력)을 그대로 쓴다(Graceful).</summary>
public sealed record AudioMuxResult(bool Ok, bool Applied, string OutputPath, string Message);

/// <summary>컷 전환 효과음 음원 — <see cref="Credit"/> 가 있으면 Openverse(CC0/PDM) 음원이라 합본 폴더 <c>credits.md</c> 에 출처를 남긴다. null = 로컬 Sfx 폴더.</summary>
public sealed record TransitionSfxClip(string Path, OpenverseSfxTrack? Credit, string Source)
{
    /// <summary>효과음을 넣을 컷(0-기반)의 '진입 경계' 목록 — null = 모든 컷 경계(종전 동작). 예: [4, 9] = 4번·9번 컷으로 넘어가는 경계에만.</summary>
    public IReadOnlyList<int>? OnlyCutIndices { get; init; }
}

/// <summary>영상 + 오디오 트랙 멀티플렉서 — 무음 Wan 2.1 클립에 효과음/앰비언스/BGM 을 입힌다.</summary>
public interface IAudioMuxer
{
    bool IsAvailable { get; }
    Task<AudioMuxResult> MuxAsync(string videoPath, string audioPath, string outputPath, CancellationToken ct = default);
}

/// <summary>
/// [PromptFlow Studio v15.9.0] AI Auto-Foley — Wan 2.1 무음 한계 보완.
///   ▸ <see cref="GenerateAudioPrompt"/>: 비디오 프롬프트 키워드 → SFX + 앰비언스 오디오 프롬프트. 결과는 정적 초기화 시
///     미리 결합한 (SFX×앰비언스) 리터럴 캐시 참조를 돌려주므로 0B(span OrdinalIgnoreCase 스캔 · 결합/소문자화 없음).
///   ▸ <see cref="AutoFoleyAsync"/>: 분류된 SFX 키로 <see cref="SfxResolver"/> 라이브러리에서 오디오를 찾아 <see cref="IAudioMuxer"/> 로 병합.
///     효과음/ffmpeg 부재·실패는 예외 없이 Applied=false(원본 유지).
/// </summary>
public static class AudioSfxEngine
{
    private sealed record Profile(string Key, string[] Keywords, string Prompt);

    // 우선순위 순(앞선 프로필이 먼저 매칭). Key = SfxResolver 파일명 키워드.
    private static readonly Profile[] Sfx =
    {
        new("explosion", new[] { "explosion", "explode", "blast", "폭발", "불꽃놀이", "firework" }, "deep cinematic explosion boom, debris rumble"),
        new("thunder",   new[] { "thunder", "storm", "lightning", "천둥", "번개", "폭풍" },          "rolling thunder crack, heavy storm gusts"),
        new("rain",      new[] { "rain", "drizzle", "비가", "빗", "장마" },                           "steady rain patter on surfaces, soft droplets"),
        new("water",     new[] { "ocean", "wave", "sea", "river", "water", "바다", "파도", "강물", "물결", "호수" }, "gentle ocean waves washing ashore, water splashes"),
        new("fire",      new[] { "fire", "flame", "campfire", "불길", "모닥불", "촛불" },               "crackling fire, warm embers popping"),
        new("engine",    new[] { "car", "engine", "motorcycle", "drift", "자동차", "엔진", "오토바이" }, "revving engine, tires on asphalt"),
        new("footstep",  new[] { "walk", "run", "footstep", "걷", "달리", "뛰" },                     "rhythmic footsteps, light cloth rustle"),
        new("laugh",     new[] { "baby", "child", "laugh", "giggle", "아기", "아이", "웃" },            "soft baby giggles, gentle cooing"),
        new("bird",      new[] { "bird", "forest", "garden", "새소리", "숲", "정원" },                      "birdsong chirps, leaves rustling"),
        new("whoosh",    new[] { "fly", "flying", "zoom", "dolly", "drone", "비행", "날아", "드론", "줌" }, "airy cinematic whoosh, smooth swoosh pass"),
    };
    private const string SfxDefaultPrompt = "subtle cinematic foley, soft room tone";
    private const string SfxDefaultKey = "ambient";

    private static readonly Profile[] Ambience =
    {
        new("city",    new[] { "city", "street", "night", "neon", "도시", "거리", "야경", "네온" }, "distant city traffic hum"),
        new("nature",  new[] { "forest", "mountain", "field", "숲", "산속", "들판", "자연" },          "open nature air, faint wind"),
        new("indoor",  new[] { "room", "home", "nursery", "studio", "아기방", "집 안", "실내", "스튜디오" }, "quiet indoor room ambience"),
        new("space",   new[] { "space", "galaxy", "planet", "우주", "은하", "행성" },               "deep space drone, low cosmic pad"),
        new("fantasy", new[] { "magic", "fairy", "dream", "마법", "요정", "몽환", "동화" },          "shimmering magical chimes, dreamy pad"),
    };
    private const string AmbienceDefaultPrompt = "neutral soft ambience";

    // [sfx(0..Sfx.Length, 마지막=기본), amb(0..Ambience.Length, 마지막=기본)] 결합 캐시 — 런타임 결합 0.
    private static readonly string[] PromptCache = BuildCache();

    private static string[] BuildCache()
    {
        var cache = new string[(Sfx.Length + 1) * (Ambience.Length + 1)];
        for (var s = 0; s <= Sfx.Length; s++)
            for (var a = 0; a <= Ambience.Length; a++)
                cache[s * (Ambience.Length + 1) + a] = "SFX: " + (s < Sfx.Length ? Sfx[s].Prompt : SfxDefaultPrompt)
                    + " | Ambience: " + (a < Ambience.Length ? Ambience[a].Prompt : AmbienceDefaultPrompt)
                    + " | no music vocals, synced to on-screen motion";
        return cache;
    }

    /// <summary>비디오 프롬프트 → 오디오(SFX+앰비언스) 프롬프트. 캐시 리터럴 참조 반환 — 0B.</summary>
    public static string GenerateAudioPrompt(string? videoPrompt)
    {
        var p = videoPrompt.AsSpan();
        return PromptCache[Match(p, Sfx) * (Ambience.Length + 1) + Match(p, Ambience)];
    }

    /// <summary>SFX 라이브러리 키(파일명 키워드). 매칭 없으면 "ambient".</summary>
    public static string ClassifySfxKey(string? videoPrompt)
    {
        var i = Match(videoPrompt.AsSpan(), Sfx);
        return i < Sfx.Length ? Sfx[i].Key : SfxDefaultKey;
    }

    private static int Match(ReadOnlySpan<char> prompt, Profile[] table)
    {
        if (prompt.IsEmpty) return table.Length;
        for (var i = 0; i < table.Length; i++)
        {
            var kws = table[i].Keywords;
            for (var k = 0; k < kws.Length; k++)
                if (prompt.IndexOf(kws[k].AsSpan(), StringComparison.OrdinalIgnoreCase) >= 0) return i;
        }
        return table.Length;
    }

    /// <summary>생성 완료 영상에 프롬프트 기반 효과음을 자동 병합 — <c>{name}.foley.mp4</c>. 실패/부재는 Applied=false(원본 유지).</summary>
    /// <remarks>[#52] <paramref name="openverse"/> 지정 시 Openverse(CC0/PDM 전용)를 먼저 시도하고, 1초 예산 내 실패하면 기존 로컬 SFX 로 폴백.
    /// Openverse 음원으로 병합 성공하면 출력 폴더 <c>credits.md</c> 에 출처를 자동 기록. null(기본)이면 종전 로컬 전용 동작 그대로.</remarks>
    public static async Task<AudioMuxResult> AutoFoleyAsync(IAudioMuxer muxer, string videoPath, string? videoPrompt, CancellationToken ct = default, OpenverseSfxProvider? openverse = null, string? openverseCacheDir = null)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(videoPath) || !File.Exists(videoPath))
                return new(false, false, videoPath ?? "", "영상 파일을 찾을 수 없습니다.");
            if (!muxer.IsAvailable) return new(true, false, videoPath, "ffmpeg 미탐지 — 무음 원본 유지.");

            var key = ClassifySfxKey(videoPrompt);
            if (openverse is not null)
            {
                var ov = await openverse.TryAcquireAsync(OpenverseQueryFor(key), openverseCacheDir ?? DefaultOpenverseCacheDir(), ct).ConfigureAwait(false);
                if (ov.LocalPath is not null && ov.Track is not null)
                {
                    var ovDir = Path.GetDirectoryName(videoPath) ?? "";
                    var ovOut = Path.Combine(ovDir, Path.GetFileNameWithoutExtension(videoPath) + ".foley.mp4");
                    var mr = await muxer.MuxAsync(videoPath, ov.LocalPath, ovOut, ct).ConfigureAwait(false);
                    if (mr.Applied)
                    {
                        SfxCreditsWriter.Append(Path.GetDirectoryName(mr.OutputPath) ?? ovDir, ov.Track);
                        return mr;
                    }
                    if (!ct.IsCancellationRequested) OpenverseSfxProvider.InvalidateCachedFile(ov.LocalPath);   // 병합 불가 음원(손상·비오디오)은 캐시에서 폐기 → 다음 실행이 같은 파일로 또 실패하지 않게
                }
            }
            var audio = SfxResolver.FindByType(key);
            // FindByType 은 기본 전환음으로 폴백하므로 키워드 일치 파일만 전체 트랙으로 사용(전환음 루프 방지).
            if (audio is null || Path.GetFileNameWithoutExtension(audio).IndexOf(key, StringComparison.OrdinalIgnoreCase) < 0)
                return new(true, false, videoPath, $"'{key}' 효과음 없음(Sfx 폴더) — 무음 원본 유지.");

            var dir = Path.GetDirectoryName(videoPath) ?? "";
            var output = Path.Combine(dir, Path.GetFileNameWithoutExtension(videoPath) + ".foley.mp4");
            return await muxer.MuxAsync(videoPath, audio, output, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { return new(false, false, videoPath ?? "", "취소됨 — 원본 유지."); }
        catch (Exception ex) { Program.Log("AudioSfxEngine.AutoFoley", ex); return new(false, false, videoPath ?? "", "Auto-Foley 실패 — 원본 유지."); }
    }

    // ───────────── 🔊 컷 경계 전환 효과음 — 합본 타임라인 정밀 배치(adelay) ─────────────

    /// <summary>전환 효과음 양끝 페이드(초) · 1회 최대 길이 · 이보다 짧게만 넣을 수 있으면 생략 · 믹스 게인 · 배치 상한.</summary>
    public const double TransitionFadeSec = 0.12, TransitionMaxClipSec = 1.2, TransitionMinClipSec = 0.1, TransitionGain = 0.8;
    public const int MaxTransitionCues = 64;
    /// <summary>전환 효과음 SFX 키(Openverse 검색어 · 로컬 파일명 키워드).</summary>
    public const string TransitionSfxKey = "whoosh";

    /// <summary>
    /// 컷 길이(실측) → 컷 전환 경계 시각(초) — 누적 합에서 마지막 컷 끝(= 영상 끝)은 제외. 0 이하/비유한 길이 컷이 있으면 그 뒤 경계를 신뢰할 수 없으므로 거기서 중단.
    /// </summary>
    public static double[] TransitionBoundaries(IReadOnlyList<double> cutDurationsSec)
    {
        ArgumentNullException.ThrowIfNull(cutDurationsSec);
        var list = new List<double>(Math.Max(0, cutDurationsSec.Count - 1));
        var t = 0.0;
        for (var i = 0; i < cutDurationsSec.Count - 1 && list.Count < MaxTransitionCues; i++)
        {
            var d = cutDurationsSec[i];
            if (!(d > 0) || !double.IsFinite(d)) break;
            t += d;
            list.Add(t);
        }
        return list.ToArray();
    }

    /// <summary>
    /// 효과음 1회 길이(초) — min(<see cref="TransitionMaxClipSec"/>, 음원 실측 길이, 인접 경계 간격, 첫 경계·끝까지 거리의 2배).
    /// 경계에 중앙 정렬하므로 이 길이 이하면 인접 효과음끼리(같은 음원의 복제본) 절대 겹치지 않는다 → 콤 필터(위상 간섭) 없음.
    /// </summary>
    public static double PlanTransitionClipSeconds(IReadOnlyList<double> boundariesSec, double totalSec, double? sourceDurationSec)
    {
        ArgumentNullException.ThrowIfNull(boundariesSec);
        if (boundariesSec.Count == 0) return 0;
        var clip = TransitionMaxClipSec;
        if (sourceDurationSec is double s && s > 0 && double.IsFinite(s)) clip = Math.Min(clip, s);
        clip = Math.Min(clip, boundariesSec[0] * 2);
        for (var i = 1; i < boundariesSec.Count; i++) clip = Math.Min(clip, boundariesSec[i] - boundariesSec[i - 1]);
        if (totalSec > 0 && double.IsFinite(totalSec)) clip = Math.Min(clip, (totalSec - boundariesSec[^1]) * 2);
        return clip >= TransitionMinClipSec ? clip : 0;
    }

    /// <summary>경계 중앙 정렬 지연(ms) — 효과음 한가운데가 컷 경계에 온다.</summary>
    public static long TransitionDelayMs(double boundarySec, double clipSec) => (long)Math.Round(Math.Max(0, boundarySec - clipSec / 2) * 1000);

    /// <summary>
    /// 효과음 트랙 필터 체인 — 음원을 <paramref name="clipSec"/> 로 자르고 양끝 <see cref="TransitionFadeSec"/> <c>afade</c>(짧으면 길이의 40%) →
    /// 경계 수만큼 <c>asplit</c> → 경계별 <c>adelay</c> → <c>amix normalize=0</c> → 합본 길이로 <c>apad/atrim</c>. 결과 라벨 <paramref name="outLabel"/>.
    /// </summary>
    public static string BuildTransitionSfxChain(string inputLabel, IReadOnlyList<double> boundariesSec, double clipSec, double totalSec, string outLabel, bool legacyAmix = false)
        => BuildTransitionSfxChain(inputLabel, boundariesSec, clipSec, totalSec, outLabel, legacyAmix, TransitionGain);

    /// <summary>
    /// 🎚 45차 — 믹스 게인 지정판(<paramref name="gain"/> = 선형 배율 · 비유한/0 이하 = <see cref="TransitionGain"/>). 기본 게인이면 위 오버로드와 문자열까지 같다.
    /// 2패스 선형 유지를 위해 효과음 트랙만 낮출 때(<c>TransitionSfxPlan.TrimDb</c>) 쓴다.
    /// </summary>
    public static string BuildTransitionSfxChain(string inputLabel, IReadOnlyList<double> boundariesSec, double clipSec, double totalSec, string outLabel, bool legacyAmix, double gain)
    {
        ArgumentNullException.ThrowIfNull(boundariesSec);
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        if (!(gain > 0) || !double.IsFinite(gain)) gain = TransitionGain;
        var n = boundariesSec.Count;
        var fade = Math.Min(TransitionFadeSec, clipSec * 0.4);
        var sb = new System.Text.StringBuilder(160 + n * 48);
        sb.Append('[').Append(inputLabel).Append("]aresample=44100,aformat=sample_fmts=fltp:channel_layouts=stereo,atrim=0:").Append(clipSec.ToString("0.###", inv))
          .Append(",asetpts=PTS-STARTPTS,volume=").Append(gain.ToString("0.####", inv))
          .Append(",afade=t=in:st=0:d=").Append(fade.ToString("0.###", inv))
          .Append(",afade=t=out:st=").Append(Math.Max(0, clipSec - fade).ToString("0.###", inv)).Append(":d=").Append(fade.ToString("0.###", inv));
        if (n == 1)
        {
            var ms = TransitionDelayMs(boundariesSec[0], clipSec).ToString(inv);
            sb.Append(",adelay=").Append(ms).Append('|').Append(ms);
        }
        else
        {
            sb.Append(",asplit=").Append(n.ToString(inv));
            for (var i = 0; i < n; i++) sb.Append("[sfs").Append(i.ToString(inv)).Append(']');
            sb.Append(';');
            for (var i = 0; i < n; i++)
            {
                var ms = TransitionDelayMs(boundariesSec[i], clipSec).ToString(inv);
                sb.Append("[sfs").Append(i.ToString(inv)).Append("]adelay=").Append(ms).Append('|').Append(ms).Append("[sfd").Append(i.ToString(inv)).Append("];");
            }
            for (var i = 0; i < n; i++) sb.Append("[sfd").Append(i.ToString(inv)).Append(']');
            sb.Append("amix=inputs=").Append(n.ToString(inv)).Append(":duration=longest:dropout_transition=0");
            if (legacyAmix) sb.Append(",volume=").Append(n.ToString(inv)); else sb.Append(":normalize=0");
        }
        var d = totalSec.ToString("0.###", inv);
        sb.Append(",apad,atrim=0:").Append(d).Append(",asetpts=PTS-STARTPTS[").Append(outLabel).Append(']');
        return sb.ToString();
    }

    /// <summary>
    /// 전환 효과음 음원 확보 — ① Openverse(CC0/PDM · 캐시 적중이면 네트워크 0, 예산 초과면 백그라운드 워밍 후 폴백) ② 로컬 Sfx 폴더(<see cref="SfxResolver.FindTransitionSfx"/>).
    /// 둘 다 없으면 null(효과음 생략). 취소 외 예외는 삼킨다.
    /// </summary>
    public static async Task<TransitionSfxClip?> ResolveTransitionSfxAsync(OpenverseSfxProvider? openverse, string? openverseCacheDir = null, Func<string?>? localFallback = null, CancellationToken ct = default)
    {
        try
        {
            if (openverse is not null)
            {
                var ov = await openverse.TryAcquireAsync(OpenverseQueryFor(TransitionSfxKey), openverseCacheDir ?? DefaultOpenverseCacheDir(), ct).ConfigureAwait(false);
                if (ov.LocalPath is not null && ov.Track is not null && File.Exists(ov.LocalPath)) return new TransitionSfxClip(ov.LocalPath, ov.Track, ov.Message);
            }
            var local = (localFallback ?? SfxResolver.FindTransitionSfx)();
            return local is not null && File.Exists(local) ? new TransitionSfxClip(local, null, "로컬 효과음") : null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { Program.Log("AudioSfxEngine.ResolveTransitionSfx", ex); return null; }
    }

    /// <summary>내장 합성 전환 효과음 파일명(효과음 캐시 폴더) — 합성 파라미터가 바뀌면 접미 버전을 올린다.</summary>
    public const string BuiltInTransitionSfxFile = "builtin_whoosh_v1.wav";

    /// <summary>
    /// 🔊 30차 — 전환 효과음 확보 + 내장 폴백: <see cref="ResolveTransitionSfxAsync"/>(Openverse 캐시 → 로컬 Sfx)가 null 이면 내장 합성 휘쉬(<see cref="EnsureBuiltInTransitionSfx"/>)를 쓴다.
    /// 종전: 첫 실행(Openverse 검색 캐시 없음 · 검색 예산 1초 초과 → 백그라운드 워밍) + 로컬 Sfx 폴더 비어 있음 = null → 첫 본 렌더에만 효과음이 빠지고
    /// 워밍이 끝난 두 번째 렌더부터 들어갔다. 내장 합성은 네트워크 · 외부 파일이 필요 없어 첫 렌더에도 반드시 실린다(합성 실패 = null → 납품 게이트가 누락으로 보고).
    /// </summary>
    public static async Task<TransitionSfxClip?> ResolveTransitionSfxOrBuiltInAsync(OpenverseSfxProvider? openverse, string? openverseCacheDir = null, Func<string?>? localFallback = null, CancellationToken ct = default)
    {
        var clip = await ResolveTransitionSfxAsync(openverse, openverseCacheDir, localFallback, ct).ConfigureAwait(false);
        if (clip is not null) return clip;
        ct.ThrowIfCancellationRequested();
        return EnsureBuiltInTransitionSfx(openverseCacheDir) is { } path ? new TransitionSfxClip(path, null, "내장 합성 효과음") : null;
    }

    /// <summary>
    /// 내장 합성 휘쉬(<see cref="ProceduralViralSoundFxSynthesizer"/> · 결정적 · 48kHz 모노 16-bit WAV 0.42초)를 <paramref name="cacheDir"/> 에 준비하고 경로를 돌려준다.
    /// 이미 같은 크기로 있으면 그대로 쓰고, 없거나 크기가 다르면(잘린 파일) 임시 파일에 쓴 뒤 교체한다. IO 실패는 null(예외 격리).
    /// </summary>
    public static string? EnsureBuiltInTransitionSfx(string? cacheDir = null)
    {
        try
        {
            var dir = string.IsNullOrWhiteSpace(cacheDir) ? DefaultOpenverseCacheDir() : cacheDir;
            var path = Path.Combine(dir, BuiltInTransitionSfxFile);
            var n = ProceduralViralSoundFxSynthesizer.LengthSamples[(int)ViralSfxKind.Whoosh];
            const int Header = 44;
            var bytes = Header + n * 2;
            if (File.Exists(path) && new FileInfo(path).Length == bytes) return path;
            var pcm = new float[n];
            ProceduralViralSoundFxSynthesizer.Render(ViralSfxKind.Whoosh, pcm, 0xF00Du);
            var wav = new byte[bytes];
            var w = wav.AsSpan();
            "RIFF"u8.CopyTo(w);
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(w[4..], bytes - 8);
            "WAVEfmt "u8.CopyTo(w[8..]);
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(w[16..], 16);
            System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(w[20..], 1);                                   // PCM
            System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(w[22..], 1);                                   // 모노
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(w[24..], ProceduralViralSoundFxSynthesizer.Fs);
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(w[28..], ProceduralViralSoundFxSynthesizer.Fs * 2);
            System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(w[32..], 2);
            System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(w[34..], 16);
            "data"u8.CopyTo(w[36..]);
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(w[40..], n * 2);
            for (var i = 0; i < n; i++)
                System.Buffers.Binary.BinaryPrimitives.WriteInt16LittleEndian(w[(Header + i * 2)..], (short)Math.Round(Math.Clamp(pcm[i], -1f, 1f) * 0.7f * short.MaxValue));
            Directory.CreateDirectory(dir);
            var tmp = path + "." + Guid.NewGuid().ToString("N") + ".part";
            try
            {
                File.WriteAllBytes(tmp, wav);
                File.Move(tmp, path, overwrite: true);
            }
            finally
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
            return path;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            Program.Log("AudioSfxEngine.BuiltInTransitionSfx", ex);
            return null;
        }
    }

    /// <summary>SFX 키 → Openverse 검색어(영문). 기본 키는 앰비언스로 검색.</summary>
    public static string OpenverseQueryFor(string sfxKey)
        => string.Equals(sfxKey, SfxDefaultKey, StringComparison.Ordinal) ? "room tone ambience" : sfxKey + " sound effect";

    /// <summary>Openverse 다운로드 캐시 폴더(%TEMP%/PromptFlowStudio/openverse-sfx).</summary>
    public static string DefaultOpenverseCacheDir() => Path.Combine(Path.GetTempPath(), "PromptFlowStudio", "openverse-sfx");
}

/// <summary>ffmpeg 기반 <see cref="IAudioMuxer"/> — 영상 스트림 copy + 오디오 반복(-stream_loop)·aac 재인코딩·-shortest. 순수 BCL Process.</summary>
public sealed class FfmpegAudioMuxer : IAudioMuxer
{
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(2);

    public bool IsAvailable => ResolveFfmpeg() is not null;

    public async Task<AudioMuxResult> MuxAsync(string videoPath, string audioPath, string outputPath, CancellationToken ct = default)
    {
        var ffmpeg = ResolveFfmpeg();
        if (ffmpeg is null) return new(true, false, videoPath, "ffmpeg 미탐지 — 무음 원본 유지.");
        if (!File.Exists(videoPath) || !File.Exists(audioPath)) return new(false, false, videoPath, "입력 파일 없음 — 원본 유지.");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(Timeout);
        var args = new[]
        {
            "-y", "-hide_banner", "-loglevel", "error",
            "-i", videoPath, "-stream_loop", "-1", "-i", audioPath,
            "-map", "0:v:0", "-map", "1:a:0", "-c:v", "copy", "-c:a", "aac", "-b:a", "128k",
            "-shortest", "-movflags", "+faststart", outputPath,
        };
        var res = await ProcessRunner.RunAsync(ffmpeg, args, workingDir: null, onLine: null, ct: deadline.Token).ConfigureAwait(false);
        if (res.Started && res.ExitCode == 0 && File.Exists(outputPath))
            return new(true, true, outputPath, "오디오 트랙 병합 완료.");

        try { if (File.Exists(outputPath)) File.Delete(outputPath); } catch { /* 부분 산출물 정리 실패 무시 */ }
        return new(false, false, videoPath, deadline.IsCancellationRequested ? "ffmpeg 시간 초과/취소 — 원본 유지." : "ffmpeg 병합 실패 — 원본 유지.");
    }

    private static string? ResolveFfmpeg()
    {
        try
        {
            var local = Path.Combine(AppContext.BaseDirectory, "ffmpeg.exe");
            if (File.Exists(local)) return local;
            return CliPathResolver.GetExecutablePath("ffmpeg", "ffmpeg.exe");
        }
        catch { return null; }
    }
}
