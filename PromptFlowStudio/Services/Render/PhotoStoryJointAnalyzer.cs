using System.Collections.Concurrent;
using System.Globalization;
using PromptFlowStudio.Services.Engines;

namespace PromptFlowStudio.Services.Render;

/// <summary>🔗 사진 1장 공동 분석 결과 — 🎯 피사체 중심 · 🎨 색조 통계(각각 실패 = null).</summary>
public readonly record struct PhotoStoryJointResult(SubjectFocalPoint? Focal, SceneToneStats? Tone);

/// <summary>
/// 🔗 31차 — 사진 1장의 🎯 피사체 분석(<see cref="ImageFocalPointAnalyzer"/>)과 🎨 색조 분석(<see cref="SceneColorHarmonizer"/>)을 ffmpeg <b>1회</b>(디코드 1회)로 합친다.
/// 종전: 첫 렌더에서 사진마다 분석 ffmpeg 2개가 같은 원본을 각각 디코드(실측 24MP JPEG 디코드 ≈0.25 CPU초 · 분석 1회 ≈0.22 CPU초 — 대부분이 디코드) + 컷 렌더의 디코드.
/// 여기서는 <c>split</c> 한 프레임에 두 분석기의 축소 필터를 <b>그대로</b>(같은 <c>scale … flags=area</c> · 같은 출력 형식) 걸어 두 원시 프레임을 한 번에 내보낸다
/// → 분석 결과는 따로 돌린 것과 같고(같은 디코드 · 같은 필터), 사진당 디코드가 3회 → 2회로 준다. 동영상 카드는 대상이 아니다(색조만 필요 · 시킹 프레임).
/// </summary>
public static class PhotoStoryJointAnalyzer
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    /// <summary>공동 추출 인자 — 출력 0 = 회색조(<see cref="ImageFocalPointAnalyzer.BuildGrayExtractArgs"/> 와 같은 필터) · 출력 1 = rgb24(<see cref="SceneColorHarmonizer.BuildRgbExtractArgs"/> 와 같은 필터).</summary>
    public static string[] BuildArgs(string imagePath, string grayPath, string rgbPath)
    {
        ArgumentNullException.ThrowIfNull(imagePath);
        ArgumentNullException.ThrowIfNull(grayPath);
        ArgumentNullException.ThrowIfNull(rgbPath);
        var size = SceneColorHarmonizer.AnalysisSize.ToString(Inv);
        var graph = "[0:v]split=2[pja][pjb];[pja]scale=" + ImageFocalPointAnalyzer.AnalysisWidth.ToString(Inv) + ":-2:flags=area,format=gray[pjg];"
                  + "[pjb]scale=" + size + ":" + size + ":flags=area,format=rgb24[pjr]";
        return
        [
            "-y", "-hide_banner", "-loglevel", "error", "-i", imagePath, "-filter_complex", graph,
            "-map", "[pjg]", "-frames:v", "1", "-f", "rawvideo", "-pix_fmt", "gray", grayPath,
            "-map", "[pjr]", "-frames:v", "1", "-f", "rawvideo", "-pix_fmt", "rgb24", rgbPath,
        ];
    }

    /// <summary>
    /// 사진 파일 → 피사체 중심 + 색조 통계(ffmpeg 1회). 실패한 쪽은 null(호출자 폴백: 정중앙 / 보정 없음). 임시 파일은 항상 삭제 · 취소만 전파.
    /// </summary>
    public static async Task<PhotoStoryJointResult> AnalyzeFileAsync(string ffmpeg, string imagePath, string? tempDir = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(ffmpeg);
        if (string.IsNullOrWhiteSpace(imagePath) || !File.Exists(imagePath)) return default;
        var stem = Path.Combine(string.IsNullOrEmpty(tempDir) ? Path.GetTempPath() : tempDir, "pfs_" + Guid.NewGuid().ToString("N"));
        string gray = stem + ImageFocalPointAnalyzer.GraySuffix, rgb = stem + SceneColorHarmonizer.RgbSuffix;
        try
        {
            var r = await ProcessRunner.RunAsync(ffmpeg, BuildArgs(Path.GetFullPath(imagePath), gray, rgb), ProcessCategory.LightweightProbe, ct: ct).ConfigureAwait(false);
            if (!r.Ok) return default;
            SubjectFocalPoint? focal = null;
            SceneToneStats? tone = null;
            if (File.Exists(gray)) focal = ImageFocalPointAnalyzer.FromRawFrame(await File.ReadAllBytesAsync(gray, ct).ConfigureAwait(false));
            if (File.Exists(rgb))
            {
                var bytes = await File.ReadAllBytesAsync(rgb, ct).ConfigureAwait(false);
                if (bytes.Length == SceneColorHarmonizer.AnalysisSize * SceneColorHarmonizer.AnalysisSize * 3) tone = SceneColorHarmonizer.Measure(bytes);
            }
            return new PhotoStoryJointResult(focal, tone);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            Program.Log("PhotoStoryJointAnalyzer.Analyze", ex);
            return default;
        }
        finally
        {
            Delete(gray);
            Delete(rgb);
        }
    }

    private static void Delete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}

/// <summary>
/// 🔗 렌더 1회 동안의 공동 분석 공유기(스레드 안전) — 같은 사진은 ffmpeg 를 1번만 띄우고, 색조 분석 단계와 컷 렌더 단계(피사체)가 같은 결과를 나눠 쓴다.
/// 색조 분석 단계가 먼저 돌므로 컷 렌더가 시작될 때 피사체 좌표는 이미 나와 있다(컷 슬롯 안에서 분석 ffmpeg 를 기다리지 않음).
/// </summary>
public sealed class PhotoStoryJointAnalysis
{
    private readonly ConcurrentDictionary<string, Task<PhotoStoryJointResult>> _tasks = new(StringComparer.OrdinalIgnoreCase);
    private readonly Func<string, string, string, CancellationToken, Task<PhotoStoryJointResult>> _analyze;
    private int _runs;

    /// <param name="analyze">공동 분석기(테스트 주입). null = <see cref="PhotoStoryJointAnalyzer.AnalyzeFileAsync"/>.</param>
    public PhotoStoryJointAnalysis(Func<string, string, string, CancellationToken, Task<PhotoStoryJointResult>>? analyze = null)
        => _analyze = analyze ?? (static (ff, img, dir, c) => PhotoStoryJointAnalyzer.AnalyzeFileAsync(ff, img, dir, c));

    /// <summary>실제로 띄운 공동 분석 횟수(사진 수 이하).</summary>
    public int Runs => Volatile.Read(ref _runs);

    public Task<PhotoStoryJointResult> GetAsync(string ffmpeg, string imagePath, string tempDir, CancellationToken ct)
        => _tasks.GetOrAdd(imagePath, (path, state) =>
        {
            Interlocked.Increment(ref state.Self._runs);
            return state.Self._analyze(state.Ffmpeg, path, state.TempDir, state.Ct);
        }, (Self: this, Ffmpeg: ffmpeg, TempDir: tempDir, Ct: ct));

    public async Task<SubjectFocalPoint?> FocalAsync(string ffmpeg, string imagePath, string tempDir, CancellationToken ct)
        => (await GetAsync(ffmpeg, imagePath, tempDir, ct).ConfigureAwait(false)).Focal;

    public async Task<SceneToneStats?> ToneAsync(string ffmpeg, string imagePath, string tempDir, CancellationToken ct)
        => (await GetAsync(ffmpeg, imagePath, tempDir, ct).ConfigureAwait(false)).Tone;
}
