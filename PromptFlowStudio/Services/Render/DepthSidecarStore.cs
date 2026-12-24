using System.Globalization;
using PromptFlowStudio.Services.Engines;

namespace PromptFlowStudio.Services.Render;

/// <summary>
/// 🗂 32차 — 깊이 맵 캐시 경로 규약. 원본 사진 폴더를 건드리지 않고(원본 경로 유지) 깊이 맵을 앱 데이터 폴더에 둔다.
/// 경로 = <c>{캐시 폴더}/depth_{사진 내용 SHA-256 앞 32자}_{바이트 수}.depth.png</c> — 사진 내용이 같으면 경로가 같고(이름 · 폴더 이동 무관), 바뀌면 다른 경로(자동 무효화).
/// 캐시 폴더 = 환경변수 <c>PFS_DEPTH_DIR</c> · 없으면 <c>%LOCALAPPDATA%/PromptFlowStudio/depth-maps</c>(컷 캐시 LRU 정리 대상 밖).
/// 조회 순서(<see cref="SidecarDepthMapProvider"/>): 사진 옆 사이드카 → 이 캐시의 모델 칸(🧠 35차 <see cref="ModelCachePathFor"/>) → 휴리스틱 칸(<see cref="CachePathFor"/>).
/// 외부 깊이 모델 출력을 손으로 넣을 때는 모델 칸 이름을 쓴다(휴리스틱 칸 이름으로 넣어도 쓰이지만 출처가 휴리스틱으로 기록된다).
/// </summary>
public static class DepthSidecarStore
{
    /// <summary>캐시 폴더 덮어쓰기 환경변수.</summary>
    public const string DirEnvVar = "PFS_DEPTH_DIR";
    public const string FilePrefix = "depth_";
    public const string FileSuffix = ".depth.png";
    /// <summary>
    /// 🧠 35차 — 로컬 깊이 모델 출력 칸. 같은 사진의 휴리스틱 칸(<see cref="FileSuffix"/>)과 이름이 달라 서로 덮어쓰지 않고, 조회는 모델 칸이 우선한다
    /// (<c>depth_{hex32}_{len}.model.depth.png</c> + 출처 메타 <c>depth_{hex32}_{len}.model.json</c>). 모델 파일을 지우면 휴리스틱 칸으로 되돌아간다.
    /// </summary>
    public const string ModelFileSuffix = ".model.depth.png";
    public const string ModelMetaSuffix = ".model.json";

    /// <summary>모델 칸 경로(존재 여부 무관). 폴더 · 지문 불가 = null.</summary>
    public static string? ModelCachePathFor(string? cacheDir, string? imagePath)
        => string.IsNullOrWhiteSpace(cacheDir) || FileNameFor(imagePath) is not { } name ? null : Path.Combine(cacheDir, name[..^FileSuffix.Length] + ModelFileSuffix);

    /// <summary>모델 칸 깊이 맵 경로 → 출처 메타 경로(<see cref="ModelMetaSuffix"/>). 모델 칸 이름이 아니면 null.</summary>
    public static string? ModelMetaPathFor(string? modelDepthPath)
        => modelDepthPath is not null && modelDepthPath.EndsWith(ModelFileSuffix, StringComparison.OrdinalIgnoreCase) ? modelDepthPath[..^ModelFileSuffix.Length] + ModelMetaSuffix : null;

    /// <summary>모델 칸에 있는 깊이 맵(존재 · 비어 있지 않음) — 없으면 null. 예외 격리.</summary>
    public static string? FindCachedModel(string? cacheDir, string? imagePath)
    {
        try
        {
            if (ModelCachePathFor(cacheDir, imagePath) is not { } p) return null;
            var fi = new FileInfo(p);
            return fi.Exists && fi.Length > 0 ? fi.FullName : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
    }

    /// <summary>
    /// 깊이 맵 경로 → 출처(파일 이름 규약만 본다 · 입출력 없음). 캐시 이름(<c>depth_…</c>)의 모델 칸 = <see cref="DepthMapSource.Model"/> ·
    /// 휴리스틱 칸 = <see cref="DepthMapSource.Heuristic"/> · 그 외(사진 옆 사이드카 · 다른 공급자) = <see cref="DepthMapSource.Sidecar"/> · 없음 = <see cref="DepthMapSource.None"/>.
    /// </summary>
    public static DepthMapSource SourceOf(string? depthMapPath)
    {
        if (string.IsNullOrWhiteSpace(depthMapPath)) return DepthMapSource.None;
        var name = depthMapPath.AsSpan(depthMapPath.LastIndexOfAny(DirSeparators) + 1);
        if (!name.StartsWith(FilePrefix, StringComparison.OrdinalIgnoreCase)) return DepthMapSource.Sidecar;
        if (name.EndsWith(ModelFileSuffix, StringComparison.OrdinalIgnoreCase)) return DepthMapSource.Model;
        return name.EndsWith(FileSuffix, StringComparison.OrdinalIgnoreCase) ? DepthMapSource.Heuristic : DepthMapSource.Sidecar;
    }

    private static readonly char[] DirSeparators = ['/', '\\'];

    /// <summary>출처 표지(캐시 키 · 메타 · 로그) — <c>model</c> · <c>heuristic</c> · <c>sidecar</c> · <c>none</c>.</summary>
    public static string SourceTag(DepthMapSource source) => source switch
    {
        DepthMapSource.Model => "model",
        DepthMapSource.Heuristic => "heuristic",
        DepthMapSource.Sidecar => "sidecar",
        _ => "none",
    };

    /// <summary>기본 캐시 폴더 — 환경변수 우선. 확인 불가 = null(캐시 조회 · 생성 안 함).</summary>
    public static string? DefaultDir()
    {
        try
        {
            var env = Environment.GetEnvironmentVariable(DirEnvVar);
            if (!string.IsNullOrWhiteSpace(env)) return Path.GetFullPath(env);
            var root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return string.IsNullOrEmpty(root) ? null : Path.Combine(root, "PromptFlowStudio", "depth-maps");
        }
        catch (Exception ex) when (ex is PlatformNotSupportedException or ArgumentException or NotSupportedException or System.Security.SecurityException or PathTooLongException) { return null; }
    }

    /// <summary>사진 내용 지문(<see cref="PhotoStoryCutCache.ContentFingerprint"/>) → 캐시 파일 이름. 지문 불가(없음 · 너무 큼) = null.</summary>
    public static string? FileNameFor(string? imagePath)
    {
        if (PhotoStoryCutCache.ContentFingerprint(imagePath) is not { } fp) return null;
        return FileNameFromFingerprint(fp);
    }

    /// <summary><c>sha256:{hex32}|{len}</c> → <c>depth_{hex32}_{len}.depth.png</c>. 형식 불일치 = null.</summary>
    public static string? FileNameFromFingerprint(string fingerprint)
    {
        ArgumentNullException.ThrowIfNull(fingerprint);
        const string head = "sha256:";
        var bar = fingerprint.IndexOf('|');
        if (!fingerprint.StartsWith(head, StringComparison.Ordinal) || bar <= head.Length) return null;
        var hex = fingerprint.AsSpan(head.Length, bar - head.Length);
        var len = fingerprint.AsSpan(bar + 1);
        if (hex.Length != 32 || len.Length == 0) return null;
        foreach (var c in hex) if (!char.IsAsciiHexDigitLower(c) && !char.IsAsciiDigit(c)) return null;
        foreach (var c in len) if (!char.IsAsciiDigit(c)) return null;
        return FilePrefix + hex.ToString() + "_" + len.ToString() + FileSuffix;
    }

    /// <summary>캐시 경로(존재 여부 무관). 폴더 · 지문 불가 = null.</summary>
    public static string? CachePathFor(string? cacheDir, string? imagePath)
        => string.IsNullOrWhiteSpace(cacheDir) || FileNameFor(imagePath) is not { } name ? null : Path.Combine(cacheDir, name);

    /// <summary>캐시에 있는 깊이 맵(존재 · 비어 있지 않음) — 없으면 null. 예외 격리.</summary>
    public static string? FindCached(string? cacheDir, string? imagePath)
    {
        try
        {
            if (CachePathFor(cacheDir, imagePath) is not { } p) return null;
            var fi = new FileInfo(p);
            return fi.Exists && fi.Length > 0 ? fi.FullName : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
    }
}

/// <summary>🧠 35차 — 깊이 맵 출처. 컷 캐시 키(모델 = <c>|src:model</c>)와 2.5D 레이어 수(모델 = 3레이어)를 가른다.</summary>
public enum DepthMapSource
{
    None = 0,
    /// <summary>사진 옆 사이드카 · 사용자 공급자(출처 미상의 외부 깊이 맵).</summary>
    Sidecar = 1,
    /// <summary>캐시 휴리스틱 칸(<see cref="HeuristicDepthMapGenerator"/>).</summary>
    Heuristic = 2,
    /// <summary>캐시 모델 칸(<see cref="LocalDepthModelGenerator"/> — 로컬 무료 깊이 모델).</summary>
    Model = 3,
}

/// <summary>깊이 맵 일괄 생성 결과 — 새로 만든 수 · 이미 있던 수(사진 옆 또는 캐시) · 실패 수.</summary>
public readonly record struct DepthSidecarBatch(int Generated, int Existing, int Failed);

/// <summary>
/// 🧠 32차 — 로컬 휴리스틱 깊이 맵 생성기(ffmpeg 1회 · 모델 없음 · Pure BCL). 외부 깊이 모델이 없을 때 2.5D 패럴랙스 · 광원 스윕이 타원 마스크 대신
/// 사진 내용 기반 마스크로 돌게 하는 최소 구성. 깊이 = 0.6 × 디테일 밀도(sobel → 가우시안 → 정규화: 질감 많은 피사체 = 가까움)
/// + 0.4 × 세로 지면 경사(아래 = 가까움) → 제곱근 곡선으로 중간톤을 들어 올려(마스크 = 알파 · 어두우면 흐린 배경이 비침) 512px 회색조 PNG.
/// 모델 추정이 아니므로 정밀 윤곽은 아니다 — 같은 이름 규약(<see cref="DepthSidecarStore"/>)으로 모델 출력을 넣으면 그쪽이 우선(덮어쓰지 않음).
/// </summary>
public static class HeuristicDepthMapGenerator
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    /// <summary>출력 가로(px) — 렌더는 깊이 맵을 1/12 저해상도로 추적하므로 512 면 충분.</summary>
    public const int Width = 512;

    /// <summary>ffmpeg 인자 — 입력 사진 → 회색조 PNG 1장.</summary>
    public static string[] BuildArgs(string imagePath, string outputPath)
    {
        ArgumentNullException.ThrowIfNull(imagePath);
        ArgumentNullException.ThrowIfNull(outputPath);
        var graph = "[0:v]scale=" + Width.ToString(Inv) + ":-2:flags=area,format=gray,split=2[hda][hdb];"
                  + "[hda]sobel,gblur=sigma=12,normalize=smoothing=0:independence=0[hde];"
                  + "[hdb]geq=lum='255*Y/H'[hdg];"
                  + "[hde][hdg]blend=all_expr='0.6*A+0.4*B',geq=lum='clip(290*sqrt(lum(X,Y)/255)-30,0,255)',gblur=sigma=3,format=gray[hdo]";
        return ["-y", "-hide_banner", "-loglevel", "error", "-i", imagePath, "-filter_complex", graph, "-map", "[hdo]", "-frames:v", "1", "-update", "1", "-f", "image2", "-c:v", "png", outputPath];
    }

    /// <summary>
    /// 사진 1장의 깊이 맵을 캐시에 만든다. 사진 옆 사이드카나 캐시 파일이 이미 있으면 그대로 돌려준다(<paramref name="overwrite"/> = false · 모델 출력 보존).
    /// 임시 파일에 쓴 뒤 헤더 검사(<see cref="DepthMapInspector"/>) 통과 시에만 원자적 이동. 실패 = null(렌더는 타원 폴백) · 취소만 전파.
    /// </summary>
    public static async Task<string?> GenerateAsync(string ffmpeg, string imagePath, string? cacheDir, bool overwrite = false, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(ffmpeg);
        if (string.IsNullOrWhiteSpace(imagePath) || !File.Exists(imagePath) || string.IsNullOrWhiteSpace(cacheDir)) return null;
        if (!overwrite && (SidecarDepthMapProvider.FindSidecar(imagePath) ?? DepthSidecarStore.FindCached(cacheDir, imagePath)) is { } existing) return existing;
        if (DepthSidecarStore.CachePathFor(cacheDir, imagePath) is not { } target) return null;
        var tmp = target + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp.png";
        try
        {
            Directory.CreateDirectory(cacheDir);
            var r = await ProcessRunner.RunAsync(ffmpeg, BuildArgs(Path.GetFullPath(imagePath), tmp), ProcessCategory.LightweightProbe, ct: ct).ConfigureAwait(false);
            if (!r.Ok || !DepthMapInspector.TryInspect(tmp, out _)) return null;
            File.Move(tmp, target, overwrite: true);
            return target;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or System.ComponentModel.Win32Exception)
        {
            Program.Log("HeuristicDepthMap.Generate", ex);
            return null;
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>여러 사진을 순차 생성(사진당 ffmpeg 1회 · 이미 있으면 건너뜀). 사진 하나의 실패는 집계만 하고 계속.</summary>
    public static async Task<DepthSidecarBatch> GenerateAllAsync(string ffmpeg, IReadOnlyList<string> imagePaths, string? cacheDir, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(imagePaths);
        int made = 0, had = 0, failed = 0;
        for (var i = 0; i < imagePaths.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var img = imagePaths[i];
            if ((SidecarDepthMapProvider.FindSidecar(img) ?? DepthSidecarStore.FindCached(cacheDir, img)) is not null) { had++; continue; }
            if (await GenerateAsync(ffmpeg, img, cacheDir, false, ct).ConfigureAwait(false) is not null) made++;
            else failed++;
        }
        return new DepthSidecarBatch(made, had, failed);
    }
}
