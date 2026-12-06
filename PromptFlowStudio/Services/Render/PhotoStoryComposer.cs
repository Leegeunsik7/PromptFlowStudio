using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using PromptFlowStudio.Services.AI;
using PromptFlowStudio.Services.Engines;
using PromptFlowStudio.Services.Export;
using PromptFlowStudio.Services.Storyboard;

namespace PromptFlowStudio.Services.Render;

/// <summary>📸 포토 스토리 카드 1장 — 사진 경로 · 컷 길이(1.5~4.0초) · 1줄 자막 · 카메라 모션 키.</summary>
public sealed class PhotoStoryCard
{
    public string ImagePath { get; set; } = "";
    public double DurationSec { get; set; } = PhotoStoryComposer.DefaultCutSec;
    public string Caption { get; set; } = "";
    public string MotionKey { get; set; } = MotionFilterCompiler.ZoomInKey;
}

/// <summary>📸 포토 스토리 구성(저장/불러오기 단위 · <c>*.photostory.json</c>).</summary>
public sealed class PhotoStoryProject
{
    public int Version { get; set; } = PhotoStoryComposer.SchemaVersion;
    public string Title { get; set; } = "";
    /// <summary>true = 세로 1080x1920(릴스·쇼츠) · false = 가로 1920x1080.</summary>
    public bool Vertical { get; set; }
    /// <summary>🎨 시네마틱 색보정(S-커브 + 비네팅). 밴딩 제거·적응형 선명화는 항상 적용.</summary>
    public bool CinematicGrade { get; set; } = true;
    /// <summary>내장 로열티 프리 BGM 프리셋 ID(<see cref="BuiltInBgmLibraryService"/>) · <c>none</c> · <c>local</c>.</summary>
    public string BgmId { get; set; } = BuiltInBgmLibraryService.NoneId;
    public string? BgmPath { get; set; }
    public int BgmVolumePct { get; set; } = StitchBgm.DefaultVolumePct;
    /// <summary>🔊 휩 팬 전환 포인트에 Openverse CC0/PDM 전환 효과음.</summary>
    public bool TransitionSfx { get; set; } = true;
    /// <summary>🏁 1.5초 브랜드 아웃트로.</summary>
    public bool BrandOutro { get; set; }
    public string? OutroCompany { get; set; }
    public string? OutroSlogan { get; set; }
    public string? OutroLogoPath { get; set; }
    public List<PhotoStoryCard> Cards { get; set; } = new();
}

/// <summary>카드 모션 선택지 — 키 · 한글 표기.</summary>
public sealed record PhotoStoryMotionOption(string Key, string Label);

/// <summary>✨ 스토리 리듬 자동 배치 결과 — 카드별 모션·길이 · 휩 팬 전환이 걸리는 카드(진입 경계) · 효과음/아웃트로 권장값.</summary>
public sealed record PhotoStoryRhythmPlan(string[] MotionKeys, double[] DurationsSec, int[] WhipCutIndices, bool TransitionSfx, bool BrandOutro);

/// <summary>합성 진행 상황 — 단계 설명 · 완료/전체 사진 수.</summary>
public readonly record struct PhotoStoryProgress(string Stage, int Done, int Total);

/// <summary>합성 결과 — 실패 시 <see cref="OutputPath"/> null · <see cref="Message"/> 에 사유.</summary>
public sealed record PhotoStoryResult(bool Ok, string? OutputPath, string Message, int Photos, double ElapsedSec);

/// <summary>
/// 📸 포토 스토리 합성 규칙(순수 함수 · BCL) — AI 비디오 생성 없이 정지 사진을 FFmpeg 로 곧바로 영상화한다.
///   ▸ 사진 1장 = 표준 규격(<c>h264 · yuv420p · 24fps · timescale 24000</c>) 무음 클립 1개. 사진은 1회만 디코딩하고 <c>zoompan</c> 이 컷 프레임을 만든다.
///   ▸ 화면 맞춤 = 흐린 배경 + 원본 비율 유지(세로 사진·가로 사진 모두 잘리지 않음) · 2배 슈퍼샘플 캔버스에서 모션.
///   ▸ 마감 = [색보정] → <see cref="FFmpegVideoStitchService.AdaptiveQualityChain"/>(밴딩 제거 · 적응형 선명화)를 클립 렌더에 같이 태워 재인코딩 패스를 줄인다.
///   ▸ 이후 <see cref="FFmpegVideoStitchService"/> 의 <c>StitchCutsAsync</c>
///     (휩 팬 하이브리드 합본 · 자막 백드롭/고유명사 사전 · BGM 덕킹 · 전환 효과음 · 브랜드 아웃트로)에 직결.
/// </summary>
public static class PhotoStoryComposer
{
    public const int SchemaVersion = 1;
    /// <summary>사진 상한(장).</summary>
    public const int MaxPhotos = 20;
    public const double MinCutSec = 1.5, MaxCutSec = 4.0, DefaultCutSec = 2.5;
    public const int MaxCaptionChars = 60, MaxTitleChars = 60;
    public const int LandscapeWidth = 1920, LandscapeHeight = 1080;
    /// <summary>모션용 슈퍼샘플 배율(캔버스 = 출력 × 2).</summary>
    public const int SupersampleFactor = 2;
    /// <summary>흐린 배경 블러 시그마(슈퍼샘플 캔버스 기준 px) · 배경 밝기 보정.</summary>
    public const int BackdropBlurSigma = 48;
    public const double BackdropBrightness = -0.06;
    /// <summary>리듬 자동 배치 — 이 간격(장)마다 전환 포인트(휩 팬).</summary>
    public const int RhythmWhipEvery = 4;
    public const double OpeningSec = 3.0, WhipCutSec = 2.0, OrbitSec = 3.0, ParallaxSec = 2.5, EndingSec = 3.5;
    public const string ProjectExtension = ".photostory.json";
    public const string FilePrefix = "photostory_";

    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private static readonly string[] s_extensions = [".jpg", ".jpeg", ".png", ".webp"];
    private static readonly JsonSerializerOptions s_writeOpts = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static readonly JsonSerializerOptions s_readOpts = new() { PropertyNameCaseInsensitive = true, ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    /// <summary>파일 선택 대화상자 필터.</summary>
    public const string PickerFilter = "사진 (*.jpg;*.jpeg;*.png;*.webp)|*.jpg;*.jpeg;*.png;*.webp";

    /// <summary>카드 모션 선택지 7종 — 부드러운 줌인/줌아웃 + <see cref="CinematicMotionPresets"/> 5종(정의 순서).</summary>
    public static readonly IReadOnlyList<PhotoStoryMotionOption> MotionOptions = BuildMotionOptions();

    private static PhotoStoryMotionOption[] BuildMotionOptions()
    {
        var list = new List<PhotoStoryMotionOption>(2 + CinematicMotionPresets.All.Count)
        {
            new(MotionFilterCompiler.ZoomInKey, "부드러운 줌인"),
            new(MotionFilterCompiler.ZoomOutKey, "부드러운 줌아웃"),
        };
        for (var i = 0; i < CinematicMotionPresets.All.Count; i++)
        {
            var p = CinematicMotionPresets.All[i];
            list.Add(new(p.Key, p.Kind == CinematicMotionKind.WhipPan ? p.KoreanName + " (0.3초 전환)" : MotionFilterCompiler.DisplayLabel(p)));
        }
        return list.ToArray();
    }

    public static bool IsSupportedImage(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        string ext;
        try { ext = Path.GetExtension(path); }
        catch (ArgumentException) { return false; }
        for (var i = 0; i < s_extensions.Length; i++)
            if (string.Equals(ext, s_extensions[i], StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    public static double ClampDuration(double sec)
        => double.IsFinite(sec) ? Math.Round(Math.Clamp(sec, MinCutSec, MaxCutSec), 1, MidpointRounding.AwayFromZero) : DefaultCutSec;

    /// <summary>모션 키 정규화 — 선택지에 없는 값은 부드러운 줌인.</summary>
    public static string NormalizeMotionKey(string? key)
    {
        for (var i = 0; i < MotionOptions.Count; i++)
            if (string.Equals(MotionOptions[i].Key, key, StringComparison.OrdinalIgnoreCase)) return MotionOptions[i].Key;
        return MotionFilterCompiler.ZoomInKey;
    }

    /// <summary>1줄 자막 정리 — 개행·제어문자 → 공백 · 앞뒤 공백 제거 · 최대 <see cref="MaxCaptionChars"/>자.</summary>
    public static string CleanCaption(string? text) => CleanLine(text, MaxCaptionChars);

    private static string CleanLine(string? text, int max)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var sb = new StringBuilder(text.Length);
        foreach (var ch in text) sb.Append(char.IsControl(ch) ? ' ' : ch);
        var s = sb.ToString().Trim();
        return s.Length > max ? s[..max] : s;
    }

    /// <summary>
    /// 사진 추가 — 지원 형식(jpg/png/webp)만, 이미 있는 경로는 건너뛰고, 합계 <see cref="MaxPhotos"/>장에서 멈춘다.
    /// 반환 = (추가된 수, 상한 초과로 버린 수, 형식 불가·중복으로 버린 수).
    /// </summary>
    public static (int Added, int OverLimit, int Rejected) AddPhotos(List<PhotoStoryCard> cards, IReadOnlyList<string>? paths)
    {
        ArgumentNullException.ThrowIfNull(cards);
        if (paths is null) return (0, 0, 0);
        int added = 0, over = 0, rejected = 0;
        for (var i = 0; i < paths.Count; i++)
        {
            var p = paths[i];
            if (!IsSupportedImage(p)) { rejected++; continue; }
            var dup = false;
            for (var k = 0; k < cards.Count && !dup; k++) dup = string.Equals(cards[k].ImagePath, p, StringComparison.OrdinalIgnoreCase);
            if (dup) { rejected++; continue; }
            if (cards.Count >= MaxPhotos) { over++; continue; }
            cards.Add(new PhotoStoryCard { ImagePath = p });
            added++;
        }
        return (added, over, rejected);
    }

    /// <summary>합성 전 검증 — 문제 없으면 null, 있으면 사용자에게 보여 줄 사유.</summary>
    public static string? Validate(IReadOnlyList<PhotoStoryCard>? cards, Func<string, bool>? fileExists = null)
    {
        if (cards is null || cards.Count == 0) return "사진을 1장 이상 등록하세요.";
        if (cards.Count > MaxPhotos) return "사진은 최대 " + MaxPhotos.ToString(Inv) + "장까지입니다(현재 " + cards.Count.ToString(Inv) + "장).";
        fileExists ??= File.Exists;
        for (var i = 0; i < cards.Count; i++)
        {
            var n = (i + 1).ToString(Inv);
            if (!IsSupportedImage(cards[i].ImagePath)) return n + "번 사진 형식을 지원하지 않습니다(jpg · png · webp).";
            bool exists;
            try { exists = fileExists(cards[i].ImagePath); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { exists = false; }
            if (!exists) return n + "번 사진 파일을 찾을 수 없습니다: " + Path.GetFileName(cards[i].ImagePath);
        }
        return null;
    }

    /// <summary>
    /// ✨ 스토리 리듬 자동 배치 — 오프닝(오버슈트 → 줌인) → 전개(오빗 · 패럴랙스 교차) → <see cref="RhythmWhipEvery"/>장마다 전환 포인트(휩 팬 0.3초 + 효과음)
    /// → 엔딩(줌아웃 + 1.5초 브랜드 아웃트로). 길이도 구간별로 달리해(3.0 · 2.5 · 2.0 · 3.5초) 같은 박자가 반복되지 않게 한다.
    /// </summary>
    public static PhotoStoryRhythmPlan ArrangeRhythm(int count)
    {
        var n = Math.Clamp(count, 0, MaxPhotos);
        var keys = new string[n];
        var durs = new double[n];
        var whips = new List<int>(n / RhythmWhipEvery + 1);
        var develop = 0;
        for (var i = 0; i < n; i++)
        {
            if (i == 0)
            {
                keys[i] = n == 1 ? MotionFilterCompiler.ZoomInKey : CinematicMotionPresets.Overshoot.Key;
                durs[i] = OpeningSec;
            }
            else if (i == n - 1) { keys[i] = MotionFilterCompiler.ZoomOutKey; durs[i] = EndingSec; }
            else if (i % RhythmWhipEvery == 0) { keys[i] = CinematicMotionPresets.WhipPan.Key; durs[i] = WhipCutSec; whips.Add(i); }
            else if (i == 1 && n >= 5) { keys[i] = MotionFilterCompiler.ZoomInKey; durs[i] = DefaultCutSec; }
            else if (develop++ % 2 == 0) { keys[i] = CinematicMotionPresets.Orbit.Key; durs[i] = OrbitSec; }
            else { keys[i] = CinematicMotionPresets.Parallax.Key; durs[i] = ParallaxSec; }
        }
        return new PhotoStoryRhythmPlan(keys, durs, whips.ToArray(), TransitionSfx: whips.Count > 0, BrandOutro: n > 0);
    }

    /// <summary>리듬 계획을 카드에 반영(카드 수가 계획과 다르면 겹치는 앞부분만).</summary>
    public static void ApplyRhythm(IReadOnlyList<PhotoStoryCard> cards, PhotoStoryRhythmPlan plan)
    {
        ArgumentNullException.ThrowIfNull(cards);
        ArgumentNullException.ThrowIfNull(plan);
        for (var i = 0; i < cards.Count && i < plan.MotionKeys.Length; i++)
        {
            cards[i].MotionKey = plan.MotionKeys[i];
            cards[i].DurationSec = ClampDuration(plan.DurationsSec[i]);
        }
    }

    /// <summary>휩 팬 '전환'이 걸리는 카드(2번째 이후 · 모션 = 휩 팬) — 그 카드로 넘어가는 경계가 0.3초 전환 + 효과음 자리.</summary>
    public static int[] WhipCutIndices(IReadOnlyList<PhotoStoryCard> cards)
    {
        ArgumentNullException.ThrowIfNull(cards);
        var list = new List<int>(cards.Count);
        for (var i = 1; i < cards.Count; i++)
            if (string.Equals(cards[i].MotionKey, CinematicMotionPresets.WhipPan.Key, StringComparison.OrdinalIgnoreCase)) list.Add(i);
        return list.ToArray();
    }

    /// <summary>본편 예상 길이(초) — 카드 길이 합 − 휩 팬 겹침(전환당 0.30초) + (아웃트로 1.5초).</summary>
    public static double EstimateSeconds(IReadOnlyList<PhotoStoryCard> cards, bool brandOutro)
    {
        ArgumentNullException.ThrowIfNull(cards);
        double sum = 0;
        for (var i = 0; i < cards.Count; i++) sum += ClampDuration(cards[i].DurationSec);
        sum -= WhipCutIndices(cards).Length * MotionFilterCompiler.WhipPanTransitionSec;
        if (brandOutro && cards.Count > 0) sum += BrandOutro.DurationSec;
        return Math.Max(0, sum);
    }

    /// <summary>출력 해상도 — 가로 1920x1080 / 세로 1080x1920.</summary>
    public static (int Width, int Height) OutputSize(bool vertical) => vertical ? (LandscapeHeight, LandscapeWidth) : (LandscapeWidth, LandscapeHeight);

    /// <summary>
    /// 사진 화면 맞춤 체인(입력 라벨 <c>[0:v]</c> → 무라벨 출력) — 흐린 배경(커버 · <c>gblur</c>) 위에 원본 비율 사진(lanczos)을 중앙 합성한 2배 슈퍼샘플 캔버스.
    /// </summary>
    public static string BuildStillFitChain(int width, int height)
    {
        var cw = ((width & ~1) * SupersampleFactor).ToString(Inv);
        var ch = ((height & ~1) * SupersampleFactor).ToString(Inv);
        // out_range=tv — JPEG 사진은 풀레인지(yuvj420p)라 그대로 두면 클립이 표준(yuv420p · 리미티드)에서 벗어나 직통 복사에서 탈락한다(실측)
        return "[0:v]split=2[psb][psf];[psb]scale=" + cw + ":" + ch + ":force_original_aspect_ratio=increase:flags=bilinear:out_range=tv,crop=" + cw + ":" + ch
             + ",gblur=sigma=" + BackdropBlurSigma.ToString(Inv) + ",eq=brightness=" + BackdropBrightness.ToString("0.###", Inv) + "[psbg];"
             + "[psf]scale=" + cw + ":" + ch + ":force_original_aspect_ratio=decrease:flags=lanczos:out_range=tv[psfg];"
             + "[psbg][psfg]overlay=(W-w)/2:(H-h)/2,setsar=1";
    }

    /// <summary>클립 마감 체인 — [색보정(S-커브 · 비네팅)] → 밴딩 제거 → 적응형 선명화.</summary>
    public static string BuildFinishChain(bool cinematicGrade)
        => FFmpegVideoStitchService.BuildMasteringVideoFilter(cinematicGrade ? StoryboardStitchService.GradingFilter : null);

    /// <summary>카드의 '컷 내' 모션 키 — 2번째 이후 휩 팬 카드는 전환이 합본 단계에서 걸리므로 컷 안에서는 부드러운 줌인.</summary>
    public static string InCutMotionKey(IReadOnlyList<PhotoStoryCard> cards, int index)
    {
        var key = NormalizeMotionKey(cards[index].MotionKey);
        return index > 0 && string.Equals(key, CinematicMotionPresets.WhipPan.Key, StringComparison.Ordinal) ? MotionFilterCompiler.ZoomInKey : key;
    }

    /// <summary>
    /// 📸 사진 1장 → 표준 규격 무음 클립 인자. 사진은 1프레임만 디코딩(<c>-frames:v</c> 로 출력 프레임 수 고정)하고
    /// 화면 맞춤 → <see cref="MotionFilterCompiler.CompileStill"/> → 마감 체인 → <c>libx264 veryfast crf 17 · yuv420p · 24fps · timescale 24000</c>.
    /// 모션 식을 만들 수 없으면(이상치) null.
    /// </summary>
    public static string[]? BuildStillClipArgs(string imagePath, string? motionKey, double durationSec, int width, int height, bool cinematicGrade, string outputPath)
    {
        ArgumentNullException.ThrowIfNull(imagePath);
        ArgumentNullException.ThrowIfNull(outputPath);
        var d = ClampDuration(durationSec);
        int w = width & ~1, h = height & ~1;
        var motion = MotionFilterCompiler.CompileStill(NormalizeMotionKey(motionKey), w, h, MotionFilterCompiler.StandardFps, d);
        if (motion is null) return null;
        var frames = MotionFilterCompiler.StillFrameCount(d, MotionFilterCompiler.StandardFps).ToString(Inv);
        var graph = BuildStillFitChain(w, h) + "," + motion + "," + BuildFinishChain(cinematicGrade) + ",format=" + MotionFilterCompiler.StandardPixFmt + "[psv]";
        return
        [
            "-y", "-hide_banner", "-loglevel", "error", "-i", imagePath, "-filter_complex", graph, "-map", "[psv]", "-frames:v", frames,
            "-c:v", "libx264", "-preset", "veryfast", "-crf", MotionFilterCompiler.StandardCrf.ToString(Inv), "-pix_fmt", MotionFilterCompiler.StandardPixFmt,
            "-r", MotionFilterCompiler.StandardFps.ToString(Inv), "-video_track_timescale", MotionFilterCompiler.StandardTimescale.ToString(Inv),
            "-an", "-movflags", "+faststart", outputPath,
        ];
    }

    /// <summary>합본 컷 목록 — 클립 경로 · 카드 길이 · 자막(1줄) · 2번째 이후 휩 팬 카드만 <c>whip_pan</c>(진입 경계 전환).</summary>
    public static StitchCut[] BuildStitchCuts(IReadOnlyList<PhotoStoryCard> cards, IReadOnlyList<string> clipPaths)
    {
        ArgumentNullException.ThrowIfNull(cards);
        ArgumentNullException.ThrowIfNull(clipPaths);
        if (clipPaths.Count != cards.Count) throw new ArgumentException("클립 수가 카드 수와 다릅니다.", nameof(clipPaths));
        var cuts = new StitchCut[cards.Count];
        for (var i = 0; i < cuts.Length; i++)
        {
            var caption = CleanCaption(cards[i].Caption);
            var whip = i > 0 && string.Equals(cards[i].MotionKey, CinematicMotionPresets.WhipPan.Key, StringComparison.OrdinalIgnoreCase);
            cuts[i] = new StitchCut(clipPaths[i], ClampDuration(cards[i].DurationSec), null, caption.Length > 0 ? caption : null, null, i, whip ? CinematicMotionPresets.WhipPan.Key : null);
        }
        return cuts;
    }

    public static bool HasAnyCaption(IReadOnlyList<PhotoStoryCard> cards)
    {
        for (var i = 0; i < cards.Count; i++) if (CleanCaption(cards[i].Caption).Length > 0) return true;
        return false;
    }

    /// <summary>기본 결과 폴더 — 내 비디오\PromptFlowStudio\PhotoStory(내 비디오가 없으면 로컬 앱 데이터).</summary>
    public static string DefaultOutputDir()
    {
        var root = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
        if (string.IsNullOrEmpty(root)) root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(root, "PromptFlowStudio", "PhotoStory");
    }

    public static string BuildOutputPath(string dir, DateTime timestamp)
        => Path.Combine(dir, FilePrefix + timestamp.ToString("yyyyMMdd_HHmmss", Inv) + FFmpegVideoStitchService.FullSuffix);

    /// <summary>값 정리 — 길이 클램프 · 모션 키 정규화 · 자막/제목 1줄화 · 음량 클램프. 카드가 상한을 넘으면 앞 <see cref="MaxPhotos"/>장만 남기고 버린 수를 돌려준다.</summary>
    public static int Sanitize(PhotoStoryProject project)
    {
        ArgumentNullException.ThrowIfNull(project);
        project.Cards ??= new();
        project.Cards.RemoveAll(static c => c is null || string.IsNullOrWhiteSpace(c.ImagePath));
        var dropped = Math.Max(0, project.Cards.Count - MaxPhotos);
        if (dropped > 0) project.Cards.RemoveRange(MaxPhotos, dropped);
        for (var i = 0; i < project.Cards.Count; i++)
        {
            var c = project.Cards[i];
            c.DurationSec = ClampDuration(c.DurationSec);
            c.MotionKey = NormalizeMotionKey(c.MotionKey);
            c.Caption = CleanCaption(c.Caption);
        }
        project.Version = SchemaVersion;
        project.Title = CleanLine(project.Title, MaxTitleChars);
        project.BgmVolumePct = StitchBgm.ClampVolume(project.BgmVolumePct);
        if (string.IsNullOrWhiteSpace(project.BgmId)) project.BgmId = BuiltInBgmLibraryService.NoneId;
        project.OutroCompany = BrandOutro.CleanText(project.OutroCompany);
        project.OutroSlogan = BrandOutro.CleanText(project.OutroSlogan);
        return dropped;
    }

    public static string Serialize(PhotoStoryProject project)
    {
        ArgumentNullException.ThrowIfNull(project);
        return JsonSerializer.Serialize(project, s_writeOpts);
    }

    /// <summary>불러오기 — 형식 위반·상위 버전은 null + 사유. 성공 시 값 정리(<see cref="Sanitize"/>)까지 끝낸 구성과 상한 초과로 버린 카드 수.</summary>
    public static PhotoStoryProject? Deserialize(string? json, out string? error, out int dropped)
    {
        dropped = 0;
        error = null;
        if (string.IsNullOrWhiteSpace(json)) { error = "빈 파일입니다."; return null; }
        try
        {
            var p = JsonSerializer.Deserialize<PhotoStoryProject>(json, s_readOpts);
            if (p is null || p.Cards is null) { error = "포토 스토리 구성 형식이 아닙니다."; return null; }
            if (p.Version > SchemaVersion) { error = "더 새 버전에서 저장한 구성입니다(v" + p.Version.ToString(Inv) + ")."; return null; }
            dropped = Sanitize(p);
            return p;
        }
        catch (JsonException) { error = "JSON 형식 오류로 불러올 수 없습니다."; return null; }
    }

    /// <summary>구성 저장(원자적 — 임시 파일 기록 후 교체). 실패는 false.</summary>
    public static bool SaveProject(PhotoStoryProject project, string path)
    {
        ArgumentNullException.ThrowIfNull(project);
        if (string.IsNullOrWhiteSpace(path)) return false;
        var tmp = path + ".tmp";
        try
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(path));
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(tmp, Serialize(project), new UTF8Encoding(false));
            File.Move(tmp, path, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            Program.Log("PhotoStory.Save", ex);
            return false;
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    public static PhotoStoryProject? LoadProject(string path, out string? error, out int dropped)
    {
        dropped = 0;
        try { return Deserialize(File.ReadAllText(path, Encoding.UTF8), out error, out dropped); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            error = "파일을 읽을 수 없습니다: " + ex.Message;
            return null;
        }
    }
}

/// <summary>
/// 📸 초고속 포토 스토리 합성 엔진 — ① 사진별 표준 클립 병렬 렌더(전용 작업 폴더) ② <see cref="FFmpegVideoStitchService"/> 합본·마스터링 직결.
/// 작업 폴더는 성공·실패·취소 모든 경로에서 <c>finally</c> 로 삭제한다. 실패 격리 — 예외를 던지지 않고 <see cref="PhotoStoryResult"/> 로 보고(취소 포함).
/// </summary>
public sealed class PhotoStoryService
{
    /// <summary>사진 클립 동시 렌더 상한.</summary>
    public const int MaxParallelStills = 4;
    /// <summary>작업 폴더 이름 중간 표지 — <c>.{합본 파일명}.photos-{8자리}</c>.</summary>
    public const string WorkDirInfix = ".photos-";

    private readonly Func<string?> _resolveFfmpeg;
    private readonly FfmpegRunner _run;
    private readonly Func<BrandOutro?, FFmpegVideoStitchService> _stitcherFactory;

    public PhotoStoryService() : this(null, null, null) { }

    /// <param name="resolveFfmpeg">ffmpeg 경로 조회. null = <see cref="FfmpegLocator"/>.</param>
    /// <param name="runner">ffmpeg 실행기. null = <see cref="ProcessRunner"/>.</param>
    /// <param name="stitcherFactory">합본 서비스 생성(아웃트로 설정 주입). null = 같은 ffmpeg 조회·실행기를 쓰는 기본 합본 서비스.</param>
    public PhotoStoryService(Func<string?>? resolveFfmpeg, FfmpegRunner? runner, Func<BrandOutro?, FFmpegVideoStitchService>? stitcherFactory)
    {
        _resolveFfmpeg = resolveFfmpeg ?? (static () => FfmpegLocator.Locate().Path);
        _run = runner ?? DefaultRunAsync;
        _stitcherFactory = stitcherFactory ?? (outro => new FFmpegVideoStitchService(resolveFfmpeg, runner) { BrandOutroProvider = () => outro });
    }

    public bool IsFfmpegAvailable => SafeResolve() is not null;

    private string? SafeResolve()
    {
        try { return _resolveFfmpeg(); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { Program.Log("PhotoStory.Resolve", ex); return null; }
    }

    private static async Task<bool> DefaultRunAsync(string exe, IReadOnlyList<string> args, CancellationToken ct)
    {
        var r = await ProcessRunner.RunAsync(exe, args, ct: ct).ConfigureAwait(false);
        return r.Ok && r.ExitCode == 0;
    }

    /// <summary>프로젝트의 아웃트로 설정 — OFF 면 null. 기업명이 비면 제목을 쓴다(문구·로고 모두 없으면 합본 단계에서 자동 생략).</summary>
    public static BrandOutro? BuildBrandOutro(PhotoStoryProject project)
    {
        ArgumentNullException.ThrowIfNull(project);
        if (!project.BrandOutro) return null;
        var company = BrandOutro.CleanText(project.OutroCompany) ?? BrandOutro.CleanText(project.Title);
        return new BrandOutro(string.IsNullOrWhiteSpace(project.OutroLogoPath) ? null : project.OutroLogoPath, company, BrandOutro.CleanText(project.OutroSlogan));
    }

    /// <summary>
    /// 포토 스토리 합성. <paramref name="bgm"/> null = BGM 없음 · <paramref name="transitionSfx"/> null = 효과음 없음(있으면 휩 팬 전환 경계에만 배치).
    /// </summary>
    public async Task<PhotoStoryResult> RenderAsync(PhotoStoryProject project, string outputPath, StitchBgm? bgm, TransitionSfxClip? transitionSfx,
                                                    IProgress<PhotoStoryProgress>? progress = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(project);
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var cards = project.Cards ?? new();
        var n = cards.Count;
        PhotoStoryResult Fail(string why) => new(false, null, why, n, System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalSeconds);

        if (string.IsNullOrWhiteSpace(outputPath)) return Fail("출력 경로가 비어 있습니다.");
        if (PhotoStoryComposer.Validate(cards) is { } invalid) return Fail(invalid);
        var ffmpeg = SafeResolve();
        if (ffmpeg is null) return Fail("FFmpeg 를 찾을 수 없습니다 — 환경설정에서 FFmpeg 경로를 확인하세요.");

        string full, workDir;
        try
        {
            full = Path.GetFullPath(outputPath);
            var parent = Path.GetDirectoryName(full);
            if (string.IsNullOrEmpty(parent)) return Fail("출력 폴더를 확인할 수 없습니다.");
            Directory.CreateDirectory(parent);
            workDir = Path.Combine(parent, "." + Path.GetFileName(full) + WorkDirInfix + Guid.NewGuid().ToString("N")[..8]);
            var info = Directory.CreateDirectory(workDir);
            try { info.Attributes |= FileAttributes.Hidden; } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or PathTooLongException)
        {
            Program.Log("PhotoStory.WorkDir", ex);
            return Fail("결과 폴더를 만들 수 없습니다: " + ex.Message);
        }

        try
        {
            var (w, h) = PhotoStoryComposer.OutputSize(project.Vertical);
            var clips = new string[n];
            for (var i = 0; i < n; i++) clips[i] = Path.Combine(workDir, "photo_" + i.ToString("00", CultureInfo.InvariantCulture) + ".mp4");

            // ① 사진별 클립 병렬 렌더 — state[0] = 다음 작업 번호 · state[1] = 첫 실패 번호(-1 = 없음) · state[2] = 완료 수
            var state = new[] { -1, -1, 0 };
            progress?.Report(new PhotoStoryProgress("사진 클립 렌더", 0, n));
            async Task WorkerAsync()
            {
                while (true)
                {
                    var i = Interlocked.Increment(ref state[0]);
                    if (i >= n || Volatile.Read(ref state[1]) >= 0 || ct.IsCancellationRequested) return;
                    var ok = false;
                    try
                    {
                        var args = PhotoStoryComposer.BuildStillClipArgs(Path.GetFullPath(cards[i].ImagePath), PhotoStoryComposer.InCutMotionKey(cards, i),
                            cards[i].DurationSec, w, h, project.CinematicGrade, clips[i]);
                        ok = args is not null && await _run(ffmpeg, args, ct).ConfigureAwait(false) && File.Exists(clips[i]) && new FileInfo(clips[i]).Length > 0;
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { Program.Log("PhotoStory.Still", ex); }
                    if (ct.IsCancellationRequested) return;
                    if (!ok) { Interlocked.CompareExchange(ref state[1], i, -1); return; }
                    progress?.Report(new PhotoStoryProgress("사진 클립 렌더", Interlocked.Increment(ref state[2]), n));
                }
            }
            var workers = new Task[Math.Clamp(Math.Min(n, Environment.ProcessorCount / 2), 1, MaxParallelStills)];
            for (var k = 0; k < workers.Length; k++) workers[k] = WorkerAsync();
            await Task.WhenAll(workers).ConfigureAwait(false);
            if (ct.IsCancellationRequested) return Fail("취소됨");
            if (state[1] >= 0)
                return Fail((state[1] + 1).ToString(CultureInfo.InvariantCulture) + "번 사진을 영상으로 변환하지 못했습니다(" + Path.GetFileName(cards[state[1]].ImagePath) + ") — 손상되었거나 지원하지 않는 이미지입니다.");

            // ② 합본·마스터링 직결 — 휩 팬 하이브리드 · 자막 번인(백드롭 · 고유명사 사전) · BGM 덕킹/EQ/−14 LUFS · 전환 효과음 · 브랜드 아웃트로
            progress?.Report(new PhotoStoryProgress("합본 · 마스터링", n, n));
            var cuts = PhotoStoryComposer.BuildStitchCuts(cards, clips);
            var sfx = transitionSfx is null ? null : transitionSfx with { OnlyCutIndices = PhotoStoryComposer.WhipCutIndices(cards) };
            var stitcher = _stitcherFactory(BuildBrandOutro(project));
            var r = await stitcher.StitchCutsAsync(cuts, full, null, new SubtitleGeneratorService(), bgm, PhotoStoryComposer.HasAnyCaption(cards), null, sfx, ct).ConfigureAwait(false);
            var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalSeconds;
            if (!r.Ok || r.OutputPath is null || r.IsVirtual)
                return new PhotoStoryResult(false, null, ct.IsCancellationRequested ? "취소됨" : r.Message, n, elapsed);
            return new PhotoStoryResult(true, r.OutputPath,
                "📸 포토 스토리 " + n.ToString(CultureInfo.InvariantCulture) + "장 · " + elapsed.ToString("0.0", CultureInfo.InvariantCulture) + "초 만에 완성 — " + r.Message, n, elapsed);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return Fail("취소됨"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Program.Log("PhotoStory.Render", ex);
            return Fail("포토 스토리 합성 실패: " + ex.Message);
        }
        finally
        {
            // 🧯 성공·실패·취소 공통 — 사진 클립 작업 폴더 통째 삭제
            try { if (Directory.Exists(workDir)) Directory.Delete(workDir, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}
