using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using PromptFlowStudio.Services.AI;
using PromptFlowStudio.Services.Engines;
using PromptFlowStudio.Services.Export;
using PromptFlowStudio.Services.Storyboard;

namespace PromptFlowStudio.Services.Render;

/// <summary>
/// 📸 포토 스토리 카드 1장 — 미디어 경로(사진 jpg/png/webp 또는 🎬 AI 동영상 mp4) · 컷 길이(1.5~4.5초) · 1줄 자막 · 카메라 모션 키.
/// 속성 이름 <see cref="ImagePath"/> 는 저장 파일(<c>*.photostory.json</c>) 호환을 위해 유지한다.
/// </summary>
public sealed class PhotoStoryCard
{
    public string ImagePath { get; set; } = "";
    /// <summary>🎬 동영상 카드 여부(확장자 기준 · 저장 안 함).</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsVideo => PhotoStoryComposer.IsSupportedVideo(ImagePath);
    public double DurationSec { get; set; } = PhotoStoryComposer.DefaultCutSec;
    public string Caption { get; set; } = "";
    public string MotionKey { get; set; } = MotionFilterCompiler.ZoomInKey;
    /// <summary>🥁 31차 — 이 카드의 끝 경계가 BGM 비트에 맞춰졌는지(비트 스냅이 길이를 정한 카드). 다음 컷 머리 가감속(<see cref="CutEase"/>)을 박자 임팩트로 바꾼다. 고정 리듬 = false.</summary>
    public bool BeatSnapped { get; set; }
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
    /// <summary>🎥 다이내믹 모션 — 줌/팬 가감속(easeInOutCubic)과 이동 폭을 키워 상업 CF처럼 카메라가 밀고 들어간다(정지 사진 컷).</summary>
    public bool DynamicMotion { get; set; } = true;
    /// <summary>🤲 핸드헬드 호흡 — 정지 사진 컷에 미세한 손떨림 드리프트 + 줌 호흡.</summary>
    public bool HandheldDrift { get; set; } = true;
    /// <summary>🎞 필름 질감 — 휘도 필름 그레인(+ 색보정이 꺼져 있으면 은은한 비네팅).</summary>
    public bool FilmTexture { get; set; } = true;
    /// <summary>✨ 라이트 릭 전환 — 컷 진입/이탈 0.4초 따뜻한 플래시·블룸.</summary>
    public bool LightLeak { get; set; } = true;
    /// <summary>🧊 2.5D 이중 레이어 — 패럴랙스·오빗 사진 컷을 전경(피사체)·배경 두 레이어로 나눠 서로 다른 속도로 움직인다(VRAM 0).</summary>
    public bool DualLayerParallax { get; set; } = true;
    /// <summary>🌫 대기 오버레이 — 카메라 움직임과 독립적으로 흐르는 라이트 스윕 · 부유 먼지(저해상도 CPU 레이어).</summary>
    public bool AtmosphereOverlay { get; set; } = true;
    /// <summary>🌟 하이라이트 블룸 — 라이트 릭 0.4초 구간에 밝은 영역 글로우를 screen 합성(라이트 릭이 켜져 있을 때만).</summary>
    public bool HighlightBloom { get; set; } = true;
    /// <summary>🎞 미세 필름 그레인 — 필름 질감을 더 약하게(🏢 기업 신뢰형 프리셋). false = 기본 그레인.</summary>
    public bool FilmGrainSubtle { get; set; }
    /// <summary>💬 CF급 모션 자막 — 0.25초 페이드인 + 미세 슬라이드업 등장 · 끝 0.15초 페이드아웃 퇴장 · 어절 단위 균형 2줄 줄바꿈. false = 종전 고정 자막과 동일.</summary>
    public bool KineticCaptions { get; set; } = true;
    /// <summary>
    /// 🎚 31차 — 컷 경계 가감속. 줌 인/아웃 · 다이내믹 오빗/패럴랙스 사진 컷이 속도 0 에서 출발 · 정지하지 않고 경계 속도를 이어 간다(<see cref="CutEase"/> ·
    /// 🥁 비트 스냅 경계 뒤 컷은 감속 진입). false = 종전 easeInOutSine/Cubic(컷마다 정지 → 출발).
    /// </summary>
    public bool BoundaryEasing { get; set; } = true;
    /// <summary>
    /// ⚡ 고속 렌더 — 본 렌더 컷의 무거운 연산(캔버스 · 2.5D · 블룸 · 대기 · 밴딩 제거)을 720p 로 하고, 컷 끝에서 1080p 업스케일 + cas 선예도 + 그레인으로 마감(결과는 같은 1080p).
    /// false = 컷마다 1080p 직접 렌더(종전). ⚡ 초고속 프리뷰(480p)와는 별개.
    /// </summary>
    public bool FastCutRender { get; set; } = true;
    /// <summary>🎯 피사체 중심 자동 프레이밍 — 줌·패닝·크롭 고정점을 정중앙 대신 <see cref="ImageFocalPointAnalyzer"/> 분석 좌표로.</summary>
    public bool SubjectFraming { get; set; } = true;
    /// <summary>🖼 화면 채움 — 흐린 배경 맞춤 대신 화면을 가득 채우도록 크롭(피사체 중심 기준). 기본은 원본 비율 유지.</summary>
    public bool FillFrame { get; set; }
    /// <summary>🎨 자동 색감 통일 — <see cref="SceneColorHarmonizer"/> 가 전체 컷의 기준 톤을 구해 컷별 <c>eq</c>·<c>colorbalance</c> 보정을 부드럽게 건다.</summary>
    public bool AutoColorHarmonize { get; set; } = true;
    /// <summary>🎙 영상 원본 소리 유지 — 소리가 실제로 있는 mp4 카드의 원본 오디오를 BGM·효과음과 함께 마스터 믹싱(무음 클립은 자동 제외).</summary>
    public bool KeepVideoAudio { get; set; } = true;
    /// <summary>내장 로열티 프리 BGM 프리셋 ID(<see cref="BuiltInBgmLibraryService"/>) · <c>none</c> · <c>local</c>.</summary>
    public string BgmId { get; set; } = BuiltInBgmLibraryService.NoneId;
    public string? BgmPath { get; set; }
    public int BgmVolumePct { get; set; } = StitchBgm.DefaultVolumePct;
    /// <summary>
    /// 🎯 46차 — 목표 길이(초 · 아웃트로 포함 · 0 = 자동). ✨ 리듬 배치가 예상 길이를 이 값에 맞춰 컷 길이를 배분한다(<see cref="PhotoStoryComposer.ArrangeRhythm(int, PhotoStoryStylePreset, double)"/>).
    /// 범위 밖은 <see cref="PhotoStoryComposer.ClampTargetSeconds"/> 로 정리.
    /// </summary>
    public double TargetSeconds { get; set; }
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

/// <summary>
/// 🎬 순수 로컬 시네마틱 룩 — 🎥 다이내믹 모션 · 🤲 핸드헬드 호흡(정지 사진만) · 🎞 필름 질감 · ✨ 라이트 릭 전환(사진·영상 공통).
/// 전부 CPU FFmpeg 필터(<c>zoompan</c>·<c>eq</c>·<c>vignette</c>·<c>noise</c>)라 8GB VRAM 에 부담이 없다. <c>default</c> = 종전 그래프.
/// </summary>
public readonly record struct PhotoStoryLook(bool DynamicMotion, bool Handheld, bool FilmTexture, bool LightLeak)
{
    /// <summary>🧊 2.5D 이중 레이어 패럴랙스(패럴랙스·오빗 사진 컷).</summary>
    public bool DualLayer { get; init; }
    /// <summary>🌫 독립 대기 오버레이(라이트 스윕 · 부유 먼지).</summary>
    public bool Atmosphere { get; init; }
    /// <summary>🌟 라이트 릭 하이라이트 블룸.</summary>
    public bool Bloom { get; init; }
    /// <summary>🎞 미세 필름 그레인(필름 질감이 켜져 있을 때만 의미).</summary>
    public bool SubtleGrain { get; init; }
    /// <summary>
    /// 🎞 그레인을 컷이 아니라 최종 자막 번인 패스(합본 전체 1회 재인코딩)에서 건다 — 컷 그래프에서는 그레인만 빠지고(비네팅 등 유지) 합본 단계가 번인 직전에 같은 필터를 건다.
    /// 시간축 노이즈가 중간 컷(ultrafast)에 들어가면 컷 크기 · 합본/디코드 비용이 커진다(실측 8컷: 컷 합계 163MB → 68MB · 전체 −15%). 기본 false = 종전.
    /// </summary>
    public bool GrainAtMaster { get; init; }
    /// <summary>
    /// 🏢 47차 — 차분한 오빗(<see cref="StillMotionStyle.CalmOrbit"/>): 토글 조합이 🏢 기업 신뢰형과 일치할 때(<see cref="PhotoStoryStylePresets.Detect"/>)만 켠다 —
    /// 새 저장 필드 없이 프리셋 룩 = 오빗 반경 축소. 다른 조합(사용자 지정 · CF · 미니멀) = 종전 그래프.
    /// </summary>
    public bool CalmOrbit { get; init; }
    /// <summary>컷 그래프에 그레인을 넣는지 — 필름 질감 ON 이고 마스터 패스로 미루지 않았을 때.</summary>
    public bool GrainInCut => FilmTexture && !GrainAtMaster;
    /// <summary>번인 패스로 미룬 그레인 필터(미루지 않았거나 질감 OFF = null).</summary>
    public string? DeferredGrainFilter => FilmTexture && GrainAtMaster ? (SubtleGrain ? MotionFilterCompiler.FilmGrainSubtleFilter : MotionFilterCompiler.FilmGrainFilter) : null;
    public static PhotoStoryLook Classic => default;
    public static PhotoStoryLook From(PhotoStoryProject project)
    {
        ArgumentNullException.ThrowIfNull(project);
        return new(project.DynamicMotion, project.HandheldDrift, project.FilmTexture, project.LightLeak)
        {
            DualLayer = project.DualLayerParallax,
            Atmosphere = project.AtmosphereOverlay,
            Bloom = project.HighlightBloom,
            SubtleGrain = project.FilmGrainSubtle,
            CalmOrbit = PhotoStoryStylePresets.Detect(project) == PhotoStoryStylePreset.CorporateTrust,   // 🏢 47차
        };
    }
    public StillMotionStyle MotionStyle => new(DynamicMotion, Handheld) { DualLayer = DualLayer, CalmOrbit = CalmOrbit };
}

/// <summary>🎛 원클릭 시네마틱 스타일 프리셋 — <see cref="Custom"/> = 어느 프리셋과도 일치하지 않는 개별 조합.</summary>
public enum PhotoStoryStylePreset { Custom = 0, CorporateTrust = 1, DynamicCf = 2, MinimalOriginal = 3 }

/// <summary>
/// 🎛 원클릭 시네마틱 스타일 프리셋 — 7개 룩 토글(다이내믹 모션 · 핸드헬드 · 필름 질감 · 라이트 릭 · 2.5D 이중 레이어 · 대기 오버레이 · 블룸)을 한 번에 맞춘다.
///   ▸ 🏢 기업 신뢰형: 안정적 오빗/패럴랙스(사진 컷 교차 · 다이내믹 OFF) · 핸드헬드 OFF · 미세 필름 그레인 · 라이트 릭/블룸 ON · 2.5D ON · 대기 OFF.
///   ▸ 🎬 다이내믹 CF형: 7개 전부 ON + 전환 가속 강조(스토리 리듬 모션 — 휩 팬 전환 포인트 · 전환 효과음 ON).
///   ▸ 🖼 미니멀 원본형: 원본 화질 최우선 — 7개 전부 OFF · 기본 색보정만.
/// 저사양 부하: 새 필터를 추가하지 않는다(기존 토글 조합 · 그레인 세기만 다름). 영상(mp4) 카드의 모션은 건드리지 않는다.
/// </summary>
public static class PhotoStoryStylePresets
{
    public static readonly (PhotoStoryStylePreset Preset, string Label, string Hint)[] All =
    {
        (PhotoStoryStylePreset.CorporateTrust, "🏢 기업 신뢰형", "안정적인 오빗·패럴랙스 + 2.5D · 미세 필름 질감 · 라이트 릭/블룸 — 핸드헬드 없이 차분하고 신뢰감 있게"),
        (PhotoStoryStylePreset.DynamicCf, "🎬 다이내믹 CF형", "모든 시네마틱 효과 ON + 휩 팬 전환·효과음으로 전환 가속 강조 — 상업 광고처럼 역동적으로"),
        (PhotoStoryStylePreset.MinimalOriginal, "🖼 미니멀 원본형", "원본 화질 최우선 — 2.5D·대기·핸드헬드·질감 효과를 끄고 기본 색보정만"),
    };

    /// <summary>프리셋 적용 — 룩 토글 · (프리셋별) 사진 컷 모션. 반환 = 모션을 바꾼 카드 수. <see cref="PhotoStoryStylePreset.Custom"/> 은 아무것도 바꾸지 않는다.</summary>
    public static int Apply(PhotoStoryProject project, PhotoStoryStylePreset preset)
    {
        ArgumentNullException.ThrowIfNull(project);
        switch (preset)
        {
            case PhotoStoryStylePreset.CorporateTrust:
                SetLook(project, dynamic: false, handheld: false, film: true, leak: true, dual: true, atmosphere: false, bloom: true);
                project.FilmGrainSubtle = true;
                project.CinematicGrade = true;
                return ApplyStableMotions(project.Cards);
            case PhotoStoryStylePreset.DynamicCf:
                SetLook(project, dynamic: true, handheld: true, film: true, leak: true, dual: true, atmosphere: true, bloom: true);
                project.FilmGrainSubtle = false;
                project.CinematicGrade = true;
                project.TransitionSfx = true;
                return ApplyRhythmMotions(project.Cards);
            case PhotoStoryStylePreset.MinimalOriginal:
                SetLook(project, dynamic: false, handheld: false, film: false, leak: false, dual: false, atmosphere: false, bloom: false);
                project.FilmGrainSubtle = false;
                project.CinematicGrade = true;
                return 0;
            default:
                return 0;
        }
    }

    /// <summary>
    /// 🎛 68차 — <see cref="Apply"/> 와 같은 적용 + 바뀐 카드 내역. 65~67차부터 반환 수에는 🎬 영상 카드의 휩 팬 키 변경(🏢 정리 · 🎬 CF 휩 팬 자리 기입 · 자리 밖 정리)도
    /// 들어가는데, 화면 문구는 그 수를 모두 '사진 컷 모션' 으로 적었다(7장 · 2번째 영상에 남은 휩 팬 → 사진 컷은 그대로인데 '사진 컷 모션 1장 조정').
    /// 영상 카드 키 변경은 곧 합본 경계 전환(0.3초 + 효과음 · 예상 길이 0.3초)의 추가/정리이므로 따로 센다. 카드 · 토글에 적는 값은 <see cref="Apply"/> 와 같다.
    /// </summary>
    public static PhotoStoryStyleApplyResult ApplyDetailed(PhotoStoryProject project, PhotoStoryStylePreset preset)
    {
        ArgumentNullException.ThrowIfNull(project);
        var cards = project.Cards;
        var before = new bool[cards.Count];
        for (var i = 0; i < before.Length; i++) before[i] = cards[i].IsVideo && IsWhipKey(cards[i].MotionKey);
        var moved = Apply(project, preset);
        int video = 0, added = 0, cleared = 0;
        for (var i = 0; i < before.Length && i < cards.Count; i++)
        {
            if (!cards[i].IsVideo) continue;
            var now = IsWhipKey(cards[i].MotionKey);
            if (now == before[i]) continue;
            video++;
            if (i == 0) continue;   // 첫 카드의 휩 팬 키는 전환이 아니다(전환 = 2번째 이후 진입 경계)
            if (now) added++; else cleared++;
        }
        return new PhotoStoryStyleApplyResult(moved, Math.Max(0, moved - video), added, cleared);
    }

    private static bool IsWhipKey(string? key) => string.Equals(key, CinematicMotionPresets.WhipPan.Key, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 🖼 69차 — 휩 팬 전환 자리 수(2번째 이후 카드의 휩 팬 키 — <see cref="PhotoStoryComposer.WhipCutIndices"/> 와 같은 규칙) · <paramref name="video"/> = 그중 🎬 영상 카드.
    /// </summary>
    public static int CountWhipTransitions(IReadOnlyList<PhotoStoryCard> cards, out int video)
    {
        ArgumentNullException.ThrowIfNull(cards);
        var total = 0;
        video = 0;
        for (var i = 1; i < cards.Count; i++)
        {
            if (!IsWhipKey(cards[i].MotionKey)) continue;
            total++;
            if (cards[i].IsVideo) video++;
        }
        return total;
    }

    /// <summary>
    /// 🖼 69차 — 프리셋 적용 뒤 상태 문구에 붙이는 '남은 휩 팬 전환' 조각. 🖼 미니멀 원본형은 컷 모션을 바꾸지 않아(<see cref="Apply"/> 반환 0)
    /// 앞서 CF · 리듬 배치가 적은 휩 팬 전환(0.3초 + 효과음 · 예상 길이 차감)이 사진 컷 · 🎬 영상 컷에 그대로 남는데, 68차까지 문구는 '스타일 적용 · 예상 N초' 뿐이었다
    /// (효과를 끈다는 프리셋인데 전환이 남은 것을 알 수 없음). 남은 자리가 있을 때만 ' · 컷 모션 유지 — 휩 팬 전환 N곳(영상 컷 V곳)' 을 돌려준다.
    /// 🏢 · 🎬 CF 는 모션을 다시 배치하므로(전환 추가/정리는 68차 문구) 빈 문자열 · 남은 자리 0 = 빈 문자열(68차 문구 그대로). 카드 · 토글은 읽기만 한다.
    /// </summary>
    public static string KeptWhipNote(PhotoStoryStylePreset preset, IReadOnlyList<PhotoStoryCard> cards)
    {
        ArgumentNullException.ThrowIfNull(cards);
        if (preset != PhotoStoryStylePreset.MinimalOriginal) return "";
        var total = CountWhipTransitions(cards, out var video);
        if (total <= 0) return "";
        var inv = CultureInfo.InvariantCulture;
        return " · 컷 모션 유지 — 휩 팬 전환 " + total.ToString(inv) + "곳" + (video > 0 ? "(영상 컷 " + video.ToString(inv) + "곳)" : "");
    }

    /// <summary>현재 토글 조합이 일치하는 프리셋(모션 배치는 보지 않음) — 없으면 <see cref="PhotoStoryStylePreset.Custom"/>.</summary>
    public static PhotoStoryStylePreset Detect(PhotoStoryProject project)
    {
        ArgumentNullException.ThrowIfNull(project);
        var p = project;
        if (!p.CinematicGrade) return PhotoStoryStylePreset.Custom;
        if (!p.DynamicMotion && !p.HandheldDrift && p.FilmTexture && p.FilmGrainSubtle && p.LightLeak && p.DualLayerParallax && !p.AtmosphereOverlay && p.HighlightBloom)
            return PhotoStoryStylePreset.CorporateTrust;
        if (p.DynamicMotion && p.HandheldDrift && p.FilmTexture && !p.FilmGrainSubtle && p.LightLeak && p.DualLayerParallax && p.AtmosphereOverlay && p.HighlightBloom && p.TransitionSfx)
            return PhotoStoryStylePreset.DynamicCf;
        if (!p.DynamicMotion && !p.HandheldDrift && !p.FilmTexture && !p.LightLeak && !p.DualLayerParallax && !p.AtmosphereOverlay && !p.HighlightBloom)
            return PhotoStoryStylePreset.MinimalOriginal;
        return PhotoStoryStylePreset.Custom;
    }

    /// <summary>표시 이름 — <see cref="PhotoStoryStylePreset.Custom"/> = "사용자 지정".</summary>
    public static string LabelOf(PhotoStoryStylePreset preset)
    {
        for (var i = 0; i < All.Length; i++) if (All[i].Preset == preset) return All[i].Label;
        return "🛠 사용자 지정";
    }

    private static void SetLook(PhotoStoryProject p, bool dynamic, bool handheld, bool film, bool leak, bool dual, bool atmosphere, bool bloom)
    {
        p.DynamicMotion = dynamic;
        p.HandheldDrift = handheld;
        p.FilmTexture = film;
        p.LightLeak = leak;
        p.DualLayerParallax = dual;
        p.AtmosphereOverlay = atmosphere;
        p.HighlightBloom = bloom;
    }

    /// <summary>
    /// 🏢 사진 컷을 오빗 · 패럴랙스 교차로(2.5D 이중 레이어가 걸리는 안정적 궤적). 영상 카드는 그대로.
    /// 🏢 65차 — 단, 🎬 영상 카드에 남은 휩 팬 키는 자리별 키(짝수 자리 오빗 · 홀수 자리 패럴랙스 — 🏢 리듬 배치가 영상 카드 자리에 적는 값)로 바꾼다.
    /// 영상 카드 모션 키 중 렌더에 쓰이는 것은 휩 팬뿐이다(2번째 이후 = 합본 진입 경계 0.3초 전환 + 효과음 · 예상 길이 차감 · 사진 ↔ 영상 경계 디졸브 제외).
    /// 64차까지는 CF 리듬 배치가 영상 카드에 적은 휩 팬이 🏢 전환 뒤에도 남아, 휩 팬 없는 톤인데 그 영상 컷 진입에만 전환이 걸리고
    /// 같은 🏢 요청이 '스타일' 과 '스타일 → 리듬 배치' 에서 다른 경계가 됐다. 휩 팬이 아닌 영상 카드 키 · 길이 · 영상 카드 없는 세트 = 종전.
    /// </summary>
    private static int ApplyStableMotions(List<PhotoStoryCard> cards)
    {
        var changed = 0;
        var k = 0;
        for (var i = 0; i < cards.Count; i++)
        {
            if (cards[i].IsVideo)
            {
                if (string.Equals(cards[i].MotionKey, CinematicMotionPresets.WhipPan.Key, StringComparison.OrdinalIgnoreCase))
                {
                    cards[i].MotionKey = i % 2 == 0 ? CinematicMotionPresets.Orbit.Key : CinematicMotionPresets.Parallax.Key;
                    changed++;
                }
                continue;
            }
            var key = k++ % 2 == 0 ? CinematicMotionPresets.Orbit.Key : CinematicMotionPresets.Parallax.Key;
            if (!string.Equals(cards[i].MotionKey, key, StringComparison.OrdinalIgnoreCase)) changed++;
            cards[i].MotionKey = key;
        }
        return changed;
    }

    /// <summary>
    /// 🎬 사진 컷에 스토리 리듬 모션(오프닝 오버슈트 → 오빗·패럴랙스 → 휩 팬 전환 → 줌아웃 엔딩)만 배분 — 길이(비트 스냅 포함)는 유지. 영상 카드는 휩 팬 키만 손댄다.
    /// 🎬 66차 — 리듬 계획의 휩 팬 자리(4번째 자리마다)에 놓인 🎬 영상 카드에는 휩 팬 키를 적는다(CF 리듬 배치가 그 자리에 적는 값).
    /// 영상 카드 모션 키 중 렌더에 쓰이는 것은 휩 팬뿐이라(합본 진입 경계 0.3초 전환 + 효과음 자리), 65차까지는 휩 팬 자리에 영상 카드가 오면
    /// 🎬 CF 프리셋만으로는 그 전환 포인트가 빠져(7장 · 5번째가 영상 = 전환 0곳) 같은 CF 요청이 '스타일' 과 '리듬 배치' 에서 다른 경계가 됐다.
    /// 🎬 67차 — 반대로 휩 팬 자리가 아닌 🎬 영상 카드에 남은 휩 팬 키는 그 자리의 리듬 계획 키(CF 리듬 배치가 그 자리에 적는 값)로 바꾼다.
    /// 66차까지는 그 키가 남아 계획에 없는 전환(0.3초 + 효과음 · 예상 길이 차감 · 경계 디졸브 제외)이 그 영상 컷 진입에 걸려,
    /// 같은 CF 요청이 '스타일' 과 '리듬 배치' 에서 다른 경계가 됐다(65차 🏢 정리의 CF 쪽 짝). 이제 CF 프리셋 뒤 전환 자리 = 리듬 계획의 휩 팬 자리.
    /// 휩 팬이 아닌 영상 카드 키(휩 팬 자리 밖) · 길이 · 영상 카드 없는 세트 = 종전.
    /// </summary>
    private static int ApplyRhythmMotions(List<PhotoStoryCard> cards)
    {
        var plan = PhotoStoryComposer.ArrangeRhythm(cards.Count);
        var changed = 0;
        for (var i = 0; i < cards.Count && i < plan.MotionKeys.Length; i++)
        {
            if (cards[i].IsVideo)
            {
                var slot = string.Equals(plan.MotionKeys[i], CinematicMotionPresets.WhipPan.Key, StringComparison.Ordinal);
                var whip = string.Equals(cards[i].MotionKey, CinematicMotionPresets.WhipPan.Key, StringComparison.OrdinalIgnoreCase);
                if (slot != whip)
                {
                    cards[i].MotionKey = plan.MotionKeys[i];   // 휩 팬 자리 = 휩 팬 키 · 그 밖 = 자리별 계획 키(휩 팬 아님)
                    changed++;
                }
                continue;
            }
            if (!string.Equals(cards[i].MotionKey, plan.MotionKeys[i], StringComparison.OrdinalIgnoreCase)) changed++;
            cards[i].MotionKey = plan.MotionKeys[i];
        }
        return changed;
    }
}

/// <summary>
/// 🎛 68차 — 스타일 프리셋 적용 내역. <paramref name="Moved"/> = <see cref="PhotoStoryStylePresets.Apply"/> 반환 수(바뀐 카드 전체) ·
/// <paramref name="PhotoMoved"/> = 그중 사진 컷 · <paramref name="VideoWhipAdded"/>/<paramref name="VideoWhipCleared"/> = 2번째 이후 🎬 영상 카드에 생긴/없어진 휩 팬 전환 수.
/// </summary>
public readonly record struct PhotoStoryStyleApplyResult(int Moved, int PhotoMoved, int VideoWhipAdded, int VideoWhipCleared);

/// <summary>✨ 스토리 리듬 자동 배치 결과 —카드별 모션·길이 · 휩 팬 전환이 걸리는 카드(진입 경계) · 효과음/아웃트로 권장값.</summary>
public sealed record PhotoStoryRhythmPlan(string[] MotionKeys, double[] DurationsSec, int[] WhipCutIndices, bool TransitionSfx, bool BrandOutro);

/// <summary>
/// 🥁 비트 스냅 결과 — 카드별 길이(초 · 프레임 정렬) · 비트에 맞춘 경계 수 · 화면상 컷 경계 시각(카드 k 가 끝나는 시각 · 휩 팬은 겹침 한가운데).
/// </summary>
public sealed record PhotoStoryBeatSnap(double[] DurationsSec, int Snapped, double[] BoundariesSec)
{
    /// <summary>🥁 29차 — 스냅 뒤 전체 길이 − 계획 전체 길이(초 · 프레임 정렬 기준). 경계를 계획 타임라인에 고정해 컷 수가 늘어도 반 박자 안쪽에 머문다.</summary>
    public double TotalDriftSec { get; init; }
    /// <summary>🥁 스냅한 경계와 고른 비트 사이 최대 오차(초) — 프레임 정렬 잔차(24fps 에서 최대 약 0.021초).</summary>
    public double MaxBeatErrorSec { get; init; }
    /// <summary>🥁 31차 — 컷별 적중 표지(그 카드의 끝 경계를 비트에 맞췄는가 · 길이 = 카드 수). 경계 가감속(<see cref="CutEase"/>)의 박자 임팩트 판정에 쓴다.</summary>
    public bool[] SnappedCuts { get; init; } = Array.Empty<bool>();
}

/// <summary>
/// 렌더 프로파일 — 🚀 본 렌더(1080p · 2배 슈퍼샘플 · veryfast crf 17 · 2패스 loudnorm) / ⚡ 초고속 프리뷰(854x480 · ultrafast · 1패스 오디오).
/// </summary>
public sealed record PhotoStoryRenderProfile(string Label, int LongEdge, int ShortEdge, int Supersample, string Preset, int Crf, bool FastPreview, string FileSuffix)
{
    public static readonly PhotoStoryRenderProfile Master = new("본 렌더", PhotoStoryComposer.LandscapeWidth, PhotoStoryComposer.LandscapeHeight,
        PhotoStoryComposer.SupersampleFactor, MotionFilterCompiler.StandardPreset, MotionFilterCompiler.StandardCrf, false, FFmpegVideoStitchService.FullSuffix);
    public static readonly PhotoStoryRenderProfile Preview = new("초고속 프리뷰", PhotoStoryComposer.PreviewWidth, PhotoStoryComposer.PreviewHeight,
        1, MotionFilterCompiler.PreviewPreset, MotionFilterCompiler.PreviewCrf, true, PhotoStoryComposer.PreviewSuffix);

    /// <summary>
    /// ⚡ 고속 본 렌더 — 컷 그래프 연산은 1280x720(2배 슈퍼샘플 캔버스 · 밴딩 제거까지)으로 하고, 같은 컷 그래프 끝에서
    /// 1080p lanczos 업스케일 → cas 선예도 → 필름 그레인(<see cref="PhotoStoryComposer.BuildUpscaleTail"/>) 후 veryfast crf 17 인코딩. 결과 파일은 본 렌더와 같은 1080p.
    /// </summary>
    public static readonly PhotoStoryRenderProfile Fast = new("고속 렌더", PhotoStoryComposer.FastCutWidth, PhotoStoryComposer.FastCutHeight,
        PhotoStoryComposer.SupersampleFactor, MotionFilterCompiler.StandardPreset, MotionFilterCompiler.StandardCrf, false, FFmpegVideoStitchService.FullSuffix)
    {
        OutputLongEdge = PhotoStoryComposer.LandscapeWidth,
        OutputShortEdge = PhotoStoryComposer.LandscapeHeight,
    };

    /// <summary>본 렌더 프로파일 선택 — ⚡ 고속 렌더 토글(<see cref="PhotoStoryProject.FastCutRender"/>) ON = <see cref="Fast"/>, OFF = <see cref="Master"/>(1080p 컷 직접 렌더).</summary>
    public static PhotoStoryRenderProfile MasterFor(PhotoStoryProject project)
    {
        ArgumentNullException.ThrowIfNull(project);
        return project.FastCutRender ? Fast : Master;
    }

    /// <summary>
    /// ♻ 50차 — 렌더 버튼 → 프로파일 단일 선택기(⚡ 프리뷰 = <see cref="Preview"/> · 🚀 본 렌더 = <see cref="MasterFor"/>).
    /// 렌더와 컷 캐시 예측이 같은 선택을 쓴다 — 45차 r5 '프리뷰를 본 렌더 프로파일로 예측(6/0) · 실제 6컷 생성' 불일치의 재발 방지.
    /// </summary>
    public static PhotoStoryRenderProfile For(PhotoStoryProject project, bool preview)
    {
        ArgumentNullException.ThrowIfNull(project);
        return preview ? Preview : MasterFor(project);
    }

    /// <summary>x264 <c>-tune</c>(null = 지정 안 함 · 종전 인자와 동일).</summary>
    public string? Tune { get; init; }

    /// <summary>중간 컷 경량 인코딩 값 — 실측(1080p 3초 컷 · 무손실 기준 SSIM): veryfast crf 17 대비 CPU −33% · SSIM +0.004 · 디코드 −40% · 크기 ≈2.6배.</summary>
    public const string IntermediatePreset = "ultrafast", IntermediateTune = "fastdecode";
    public const int IntermediateCrf = 16;

    /// <summary>
    /// ⚡ 중간 컷 프로파일 — 뒤에 합본 전체 재인코딩(자막 번인)이 확정일 때만 쓴다: 압축률보다 인코딩·디코딩 속도 우선(<see cref="IntermediatePreset"/> ·
    /// crf <see cref="IntermediateCrf"/> · <see cref="IntermediateTune"/>). 해상도·업스케일 마감 등 나머지는 그대로. ⚡ 프리뷰는 자기 자신.
    /// </summary>
    public PhotoStoryRenderProfile AsIntermediate()
        => FastPreview ? this : this with { Preset = IntermediatePreset, Crf = IntermediateCrf, Tune = IntermediateTune };

    /// <summary>최종 출력 긴 변/짧은 변 — 0 = 연산 해상도와 같음(업스케일 마감 없음).</summary>
    public int OutputLongEdge { get; init; }
    public int OutputShortEdge { get; init; }

    /// <summary>연산 해상도보다 큰 출력 해상도로 컷 끝에서 업스케일 마감하는지.</summary>
    public bool UpscaleMaster => !FastPreview && OutputLongEdge > LongEdge && OutputShortEdge > ShortEdge;

    /// <summary>컷 그래프 연산 해상도 — 가로(긴 변 × 짧은 변) / 세로(뒤집음).</summary>
    public (int Width, int Height) Size(bool vertical) => vertical ? (ShortEdge, LongEdge) : (LongEdge, ShortEdge);

    /// <summary>최종 결과 해상도 — 업스케일 마스터면 출력 해상도, 아니면 <see cref="Size"/> 와 같음.</summary>
    public (int Width, int Height) OutputSize(bool vertical)
        => !UpscaleMaster ? Size(vertical) : vertical ? (OutputShortEdge, OutputLongEdge) : (OutputLongEdge, OutputShortEdge);
}

/// <summary>합성 진행 상황 — 단계 설명 · 완료/전체 사진 수.</summary>
public readonly record struct PhotoStoryProgress(string Stage, int Done, int Total);

/// <summary>
/// ♻ 렌더 전 컷 캐시 예측 — 전체 · 적중 예상 · 재렌더 예상 컷 수(<see cref="Unknown"/> = 그중 분석 캐시가 없어 판단 불가로 재렌더에 센 컷) · 캐시 켜짐 여부.
/// </summary>
public readonly record struct PhotoStoryCachePlan(int Total, int Hits, int Misses, bool Enabled, int Unknown)
{
    /// <summary>화면 표시 문구 — 캐시 꺼짐 · 컷 없음 = 빈 문자열.</summary>
    public string Summary => !Enabled || Total == 0 ? ""
        : Hits == Total ? "♻ 전체 " + Total.ToString(System.Globalization.CultureInfo.InvariantCulture) + "컷 캐시 적중 예상"
        : "♻ 캐시 적중 예상 " + Hits.ToString(System.Globalization.CultureInfo.InvariantCulture) + "컷 · 재렌더 " + Misses.ToString(System.Globalization.CultureInfo.InvariantCulture) + "컷";
}

/// <summary>♻ 캐시 예측 표시 상태 — 편집 직후(디바운스 대기) · 계산 중에는 직전 확정 수치를 보이지 않는다.</summary>
public enum PhotoStoryCachePlanState
{
    /// <summary>예측 없음(캐시 꺼짐 · 계산 전 · 실패).</summary>
    None = 0,
    /// <summary>편집 직후 — 디바운스 대기(마지막 편집 뒤 조용해지길 기다림).</summary>
    Pending = 1,
    /// <summary>예측 계산 중.</summary>
    Computing = 2,
    /// <summary>지금 구성에 대한 확정 예측.</summary>
    Ready = 3,
}

/// <summary>합성 결과 — 실패 시 <see cref="OutputPath"/> null · <see cref="Message"/> 에 사유.</summary>
public sealed record PhotoStoryResult(bool Ok, string? OutputPath, string Message, int Photos, double ElapsedSec)
{
    /// <summary>🛡 납품 검수 결과(본 렌더 성공 시에만 · 프리뷰/실패는 null). <see cref="PhotoStoryDeliveryReport.IsDeliverable"/> false = 요청 요소 누락.</summary>
    public PhotoStoryDeliveryReport? Delivery { get; init; }
}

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
    public const double MinCutSec = 1.5, MaxCutSec = 4.5, DefaultCutSec = 2.5;
    public const int MaxCaptionChars = 60, MaxTitleChars = 60;
    public const int LandscapeWidth = 1920, LandscapeHeight = 1080;
    /// <summary>⚡ 초고속 프리뷰 해상도(854x480) · 파일 접미사.</summary>
    public const int PreviewWidth = 854, PreviewHeight = 480;
    public const string PreviewSuffix = "_preview.mp4";
    /// <summary>⚡ 고속 본 렌더 컷 연산 해상도(1280x720) — 컷 끝에서 1080p 로 업스케일 마감.</summary>
    public const int FastCutWidth = 1280, FastCutHeight = 720;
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

    private static readonly JsonSerializerOptions s_snapshotOpts = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>파일 선택 대화상자 필터 — 사진 + 🎬 AI 동영상(mp4).</summary>
    public const string PickerFilter = "사진 · AI 영상 (*.jpg;*.jpeg;*.png;*.webp;*.mp4)|*.jpg;*.jpeg;*.png;*.webp;*.mp4|사진 (*.jpg;*.jpeg;*.png;*.webp)|*.jpg;*.jpeg;*.png;*.webp|AI 영상 (*.mp4)|*.mp4";
    /// <summary>🎬 동영상 카드 확장자.</summary>
    public const string VideoExtension = ".mp4";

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

    /// <summary>🎬 AI 동영상 카드(mp4 — 기존에 생성해 둔 Wan 2.2 영상 등) 여부.</summary>
    public static bool IsSupportedVideo(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        try { return string.Equals(Path.GetExtension(path), VideoExtension, StringComparison.OrdinalIgnoreCase); }
        catch (ArgumentException) { return false; }
    }

    /// <summary>카드 슬롯이 받는 미디어 — 사진(jpg/png/webp) 또는 동영상(mp4).</summary>
    public static bool IsSupportedMedia(string? path) => IsSupportedImage(path) || IsSupportedVideo(path);

    /// <summary>컷 길이 정리 — 1.5~4.5초 · 0.01초 단위(비트 스냅의 프레임 정렬 값을 보존. 화면 슬라이더는 0.1초 단위).</summary>
    public static double ClampDuration(double sec)
        => double.IsFinite(sec) ? Math.Round(Math.Clamp(sec, MinCutSec, MaxCutSec), 2, MidpointRounding.AwayFromZero) : DefaultCutSec;

    /// <summary>🎯 46차 — 목표 길이 범위(초 · 아웃트로 포함). 0 = 자동(목표 없음).</summary>
    public const double MinTargetSec = 3, MaxTargetSec = 120;

    /// <summary>🎯 46차 — 목표 길이 정리 — 0 이하 · 비유한 = 0(자동) · 그 외 <see cref="MinTargetSec"/>~<see cref="MaxTargetSec"/> · 0.1초 단위.</summary>
    public static double ClampTargetSeconds(double sec)
        => double.IsFinite(sec) && sec > 0 ? Math.Round(Math.Clamp(sec, MinTargetSec, MaxTargetSec), 1, MidpointRounding.AwayFromZero) : 0;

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
            if (!IsSupportedMedia(p)) { rejected++; continue; }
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
            if (!IsSupportedMedia(cards[i].ImagePath)) return n + "번 사진 형식을 지원하지 않습니다(jpg · png · webp · mp4).";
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
    public static PhotoStoryRhythmPlan ArrangeRhythm(int count) => ArrangeRhythm(count, PhotoStoryStylePreset.Custom, 0);

    /// <summary>
    /// ✨ 46차 — 톤 · 목표 길이 인지 리듬 배치.
    ///   ▸ <paramref name="tone"/> = <see cref="PhotoStoryStylePreset.CorporateTrust"/>: 전 컷 오빗 · 패럴랙스 교차(🏢 프리셋의 안정 궤적과 같은 배치) — 오버슈트 · 휩 팬 · 전환 효과음 없음.
    ///     <see cref="PhotoStoryStylePreset.MinimalOriginal"/>: 줌인 오프닝 → 오빗 · 패럴랙스 → 줌아웃 엔딩 — 오버슈트 · 휩 팬 · 전환 효과음 없음.
    ///     <see cref="PhotoStoryStylePreset.Custom"/> · <see cref="PhotoStoryStylePreset.DynamicCf"/> = 종전 배치(<see cref="ArrangeRhythm(int)"/> 와 같은 결과).
    ///     (45차 원장: 🏢 클로즈업 요청이 스타일 → 리듬 순서면 오버슈트 · 줌인이 프리셋 궤적을 덮어써 같은 사진 오빗 속도가 CF 와 비슷해졌다)
    ///   ▸ <paramref name="targetSec"/> &gt; 0: 예상 길이(<see cref="EstimateSeconds"/> — 휩 팬 겹침 차감 · 아웃트로 1.5초 포함)가 목표가 되도록 컷 길이를 비례 배분
    ///     (<see cref="FitDurationsToBody"/> — 1.5~4.5초 클램프 · 남는 몫은 클램프되지 않은 컷에 재분배 · 24fps 프레임 정렬). 0 · 비유한 = 종전 길이.
    ///     (45차 원장: "15초 CF" 6컷 → 예상 17.6초 · 실측 17.58초)
    /// </summary>
    public static PhotoStoryRhythmPlan ArrangeRhythm(int count, PhotoStoryStylePreset tone, double targetSec) => ArrangeRhythm(count, tone, targetSec, null);

    /// <summary>
    /// 🏢 64차 — <paramref name="videoCards"/>[i] = true 인 자리는 🎬 영상 카드. 🏢 기업 신뢰형의 오빗 · 패럴랙스 교차를 프리셋(ApplyStableMotions — 사진 컷끼리만 센다)과 같이
    /// 사진 컷끼리만 세고, 길이(오빗 3.0 · 패럴랙스 2.5초)도 그 사진의 궤적을 따른다. 영상 카드 자리는 종전 자리별 키 · 길이 그대로(영상 카드 모션은 컷 렌더에 쓰이지 않는다).
    /// 63차까지는 카드 번호로 교차해 영상 카드 뒤 사진부터 프리셋과 반대 궤적 · 길이가 되어, 같은 🏢 요청이 '스타일 → 리듬 배치' · '리듬 배치 → 스타일' 순서에 따라 다른 컷이 됐다.
    /// null · 영상 카드 없음 = 종전과 같은 결과. 다른 톤(사용자 지정 · CF · 미니멀)은 이 값을 쓰지 않는다.
    /// </summary>
    public static PhotoStoryRhythmPlan ArrangeRhythm(int count, PhotoStoryStylePreset tone, double targetSec, IReadOnlyList<bool>? videoCards)
    {
        var n = Math.Clamp(count, 0, MaxPhotos);
        var keys = new string[n];
        var durs = new double[n];
        var whips = new List<int>(n / RhythmWhipEvery + 1);
        var develop = 0;
        var photo = 0;   // 🏢 64차 — 사진 컷 순번(영상 카드는 세지 않음)
        var calm = tone is PhotoStoryStylePreset.CorporateTrust or PhotoStoryStylePreset.MinimalOriginal;
        for (var i = 0; i < n; i++)
        {
            if (tone == PhotoStoryStylePreset.CorporateTrust)
            {
                // 🏢 프리셋(ApplyStableMotions)과 같은 교차 — 길이는 자리별 리듬(오프닝 3.0 · 엔딩 3.5 · 오빗 3.0 · 패럴랙스 2.5)
                var video = videoCards is not null && i < videoCards.Count && videoCards[i];
                var orbit = (video ? i : photo++) % 2 == 0;
                keys[i] = orbit ? CinematicMotionPresets.Orbit.Key : CinematicMotionPresets.Parallax.Key;
                durs[i] = i == 0 ? OpeningSec : i == n - 1 ? EndingSec : orbit ? OrbitSec : ParallaxSec;
                continue;
            }
            if (i == 0)
            {
                keys[i] = n == 1 || calm ? MotionFilterCompiler.ZoomInKey : CinematicMotionPresets.Overshoot.Key;
                durs[i] = OpeningSec;
            }
            else if (i == n - 1) { keys[i] = MotionFilterCompiler.ZoomOutKey; durs[i] = EndingSec; }
            else if (!calm && i % RhythmWhipEvery == 0) { keys[i] = CinematicMotionPresets.WhipPan.Key; durs[i] = WhipCutSec; whips.Add(i); }
            else if (i == 1 && n >= 5) { keys[i] = MotionFilterCompiler.ZoomInKey; durs[i] = DefaultCutSec; }
            else if (develop++ % 2 == 0) { keys[i] = CinematicMotionPresets.Orbit.Key; durs[i] = OrbitSec; }
            else { keys[i] = CinematicMotionPresets.Parallax.Key; durs[i] = ParallaxSec; }
        }
        if (n > 0 && targetSec > 0 && double.IsFinite(targetSec))
            FitDurationsToBody(durs, targetSec - BrandOutro.DurationSec + whips.Count * MotionFilterCompiler.WhipPanTransitionSec);   // 계획은 아웃트로 ON(BrandOutro: n > 0)
        return new PhotoStoryRhythmPlan(keys, durs, whips.ToArray(), TransitionSfx: whips.Count > 0, BrandOutro: n > 0);
    }

    /// <summary>🏢 64차 — 카드별 🎬 영상 카드 여부(리듬 배치의 영상 카드 표지 입력).</summary>
    public static bool[] VideoCardMask(IReadOnlyList<PhotoStoryCard> cards)
    {
        ArgumentNullException.ThrowIfNull(cards);
        var mask = new bool[cards.Count];
        for (var i = 0; i < mask.Length; i++) mask[i] = cards[i].IsVideo;
        return mask;
    }

    /// <summary>
    /// 🎯 46차 — 컷 길이 합이 <paramref name="bodySec"/>(초)가 되도록 비례 배분 — 비율을 유지하되 <see cref="MinCutSec"/>~<see cref="MaxCutSec"/> 를 넘는 컷은 경계값에 고정하고
    /// 나머지 몫을 고정되지 않은 컷끼리 다시 나눈다. 끝으로 24fps 프레임 수로 정렬(최대 잔여 배분 — 합계 프레임 = 목표 프레임)해 0.01초 단위로 적는다.
    /// 목표가 전 컷 최소/최대 합 밖이면 전부 경계값(가능한 가장 가까운 길이). 반환 = 조정 후 합계(초).
    /// </summary>
    public static double FitDurationsToBody(double[] durs, double bodySec)
    {
        ArgumentNullException.ThrowIfNull(durs);
        var n = durs.Length;
        if (n == 0 || !double.IsFinite(bodySec)) return 0;
        const double fps = MotionFilterCompiler.StandardFps;
        var body = Math.Clamp(bodySec, n * MinCutSec, n * MaxCutSec);
        var pinned = new bool[n];
        for (var pass = 0; pass <= n; pass++)
        {
            double free = 0, fixedSum = 0;
            for (var i = 0; i < n; i++) if (pinned[i]) fixedSum += durs[i]; else free += durs[i];
            if (!(free > 0)) break;
            var f = (body - fixedSum) / free;
            var changed = false;
            for (var i = 0; i < n; i++)
            {
                if (pinned[i]) continue;
                var v = durs[i] * f;
                if (v < MinCutSec) { durs[i] = MinCutSec; pinned[i] = true; changed = true; }
                else if (v > MaxCutSec) { durs[i] = MaxCutSec; pinned[i] = true; changed = true; }
            }
            if (changed) continue;
            for (var i = 0; i < n; i++) if (!pinned[i]) durs[i] *= f;
            break;
        }
        // 프레임 정렬 — 내림 후 잔여가 큰 컷부터 1프레임씩(경계 안에서만) · 합계 = 목표 프레임
        int minF = (int)Math.Ceiling(MinCutSec * fps - 1e-9), maxF = (int)Math.Floor(MaxCutSec * fps + 1e-9);
        var frames = new int[n];
        var rem = new double[n];
        var total = 0;
        for (var i = 0; i < n; i++)
        {
            var exact = durs[i] * fps;
            frames[i] = Math.Clamp((int)Math.Floor(exact + 1e-9), minF, maxF);
            rem[i] = exact - frames[i];
            total += frames[i];
        }
        var want = (int)Math.Round(body * fps, MidpointRounding.AwayFromZero);
        while (total < want)
        {
            var best = -1;
            for (var i = 0; i < n; i++) if (frames[i] < maxF && (best < 0 || rem[i] > rem[best])) best = i;
            if (best < 0) break;
            frames[best]++; rem[best] -= 1; total++;
        }
        double sum = 0;
        for (var i = 0; i < n; i++)
        {
            durs[i] = Math.Round(frames[i] / fps, 2, MidpointRounding.AwayFromZero);   // StillFrameCount(round(d·24)) 로 같은 프레임 수가 돌아오는 표기
            sum += durs[i];
        }
        return sum;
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
            cards[i].BeatSnapped = false;   // 🥁 길이를 다시 정했다 — 비트 표지는 ApplyBeatSnapFlags 가 스냅 결과로 다시 세운다
        }
    }

    /// <summary>🥁 31차 — 비트 스냅 결과의 컷별 적중 표지를 카드에 반영(<see cref="PhotoStoryCard.BeatSnapped"/> · 길이가 다르면 겹치는 앞부분만).</summary>
    public static void ApplyBeatSnapFlags(IReadOnlyList<PhotoStoryCard> cards, PhotoStoryBeatSnap snap)
    {
        ArgumentNullException.ThrowIfNull(cards);
        ArgumentNullException.ThrowIfNull(snap);
        for (var i = 0; i < cards.Count; i++) cards[i].BeatSnapped = i < snap.SnappedCuts.Length && snap.SnappedCuts[i];
    }

    /// <summary>
    /// 🎚 31차 — 카드 <paramref name="index"/> 의 경계 가감속. 머리: 첫 컷 = 느린 출발 · 🌀 휩 팬 진입 = 전환 관성 · 앞 경계가 🥁 비트 = 감속 진입(임팩트) · 그 외 이어 달리기.
    /// 꼬리: 마지막 컷 = 안착(속도 0) · 다음이 휩 팬 = 전환으로 가속 · 🥁 비트로 끝나는 컷 = 박자를 향해 가속 · 그 외 이어 달리기.
    /// <paramref name="enabled"/> false · 범위 밖 = <see cref="CutEase.None"/>(종전 식).
    /// </summary>
    public static CutEase CutEaseFor(IReadOnlyList<PhotoStoryCard> cards, int index, bool enabled)
    {
        ArgumentNullException.ThrowIfNull(cards);
        var n = cards.Count;
        if (!enabled || index < 0 || index >= n) return CutEase.None;
        static bool Whip(PhotoStoryCard c) => string.Equals(c.MotionKey, CinematicMotionPresets.WhipPan.Key, StringComparison.OrdinalIgnoreCase);
        var head = index == 0 ? CutEase.OpenVelocity
                 : Whip(cards[index]) ? CutEase.WhipVelocity
                 : cards[index - 1].BeatSnapped ? CutEase.BeatHeadVelocity : CutEase.CarryVelocity;
        var tail = index == n - 1 ? CutEase.SettleVelocity
                 : Whip(cards[index + 1]) ? CutEase.WhipVelocity
                 : cards[index].BeatSnapped ? CutEase.BeatTailVelocity : CutEase.CarryVelocity;
        return new CutEase(true, head, tail);
    }

    /// <summary>
    /// 🥁 비트 스냅 — 카드 길이를 <paramref name="minSec"/>~<paramref name="maxSec"/> 범위에서 조정해 화면상 컷 경계를 가장 가까운 비트에 맞춘다.
    ///   ▸ 경계 시각 = 앞 카드 길이 누적 − 휩 팬 겹침(전환당 0.30초) − (다음 카드가 휩 팬이면 0.15초 — 전환 한가운데가 경계).
    ///   ▸ 카드마다 '계획 타임라인에서 이 경계가 올 시각'에 가장 가까운 비트를 고르되(29차 — 앞 컷의 스냅 오차가 누적되지 않음), 범위 안에 비트가 없으면 계획 길이 유지.
    ///   ▸ 길이는 표준 프레임률(24fps) 프레임 수로 정렬(실제 클립 길이와 같음) → 다음 경계 계산에 누적 오차가 없다.
    /// <paramref name="beats"/> 는 오름차순(초). 비어 있으면 계획 길이 그대로(<see cref="PhotoStoryBeatSnap.Snapped"/> = 0).
    ///   ▸ 🥁 39차 — <paramref name="maxShiftSec"/> 를 주면 계획 경계에서 그보다 먼 비트는 고르지 않는다(그 컷은 계획 길이 유지). 기본 = 제한 없음(종전).
    /// </summary>
    public static PhotoStoryBeatSnap SnapDurationsToBeats(IReadOnlyList<double> plannedSec, IReadOnlyList<int>? whipCutIndices, IReadOnlyList<double>? beats,
                                                          double minSec = MinCutSec, double maxSec = MaxCutSec, double maxShiftSec = double.PositiveInfinity)
    {
        ArgumentNullException.ThrowIfNull(plannedSec);
        var n = plannedSec.Count;
        var durs = new double[n];
        var bounds = new double[n];
        var whip = new bool[n + 1];
        if (whipCutIndices is not null)
            for (var i = 0; i < whipCutIndices.Count; i++)
                if (whipCutIndices[i] > 0 && whipCutIndices[i] < n) whip[whipCutIndices[i]] = true;
        const double fps = MotionFilterCompiler.StandardFps;
        int minFrames = (int)Math.Ceiling(minSec * fps - 1e-9), maxFrames = (int)Math.Floor(maxSec * fps + 1e-9);
        var snapped = 0;
        var hit = new bool[n];
        double elapsed = 0;          // 앞 카드 실제 길이 누적 − 지나온 휩 팬 겹침
        double plannedElapsed = 0;   // 🥁 29차 — 같은 누적을 '계획 길이' 로(경계 목표의 기준선 · 앞 컷의 스냅 오차가 뒤 컷 목표로 넘어가지 않는다)
        double maxErr = 0;
        for (var k = 0; k < n; k++)
        {
            if (whip[k]) { elapsed -= MotionFilterCompiler.WhipPanTransitionSec; plannedElapsed -= MotionFilterCompiler.WhipPanTransitionSec; }
            var lead = whip[k + 1] ? MotionFilterCompiler.WhipPanHalfSec : 0;   // 다음 경계가 휩 팬이면 경계 = 겹침 한가운데
            var planned = ClampDuration(plannedSec[k]);
            var plannedFrames = Math.Clamp(MotionFilterCompiler.StillFrameCount(planned, fps), minFrames, maxFrames);
            var frames = plannedFrames;
            if (beats is { Count: > 0 })
            {
                // 목표 = 계획 타임라인의 이 경계 시각(종전: 실제 누적 + 계획 길이 → 컷마다 반 박자씩 어긋난 오차가 전체 길이에 쌓였다)
                var target = plannedElapsed + planned - lead;
                var bestDist = double.MaxValue;
                var bestFrames = -1;
                var bestBeat = 0.0;
                for (var i = LowerBound(beats, elapsed + minSec - lead - 0.5 / fps); i < beats.Count; i++)
                {
                    var d = beats[i] - elapsed + lead;
                    if (d > maxSec + 0.5 / fps) break;
                    var f = (int)Math.Round(d * fps);
                    if (f < minFrames || f > maxFrames) continue;
                    var dist = Math.Abs(beats[i] - target);
                    if (dist > maxShiftSec + 0.5 / fps) continue;   // 🥁 39차 — 계획 경계에서 너무 먼 비트는 버린다(이 컷은 계획 길이 유지)
                    if (dist < bestDist) { bestDist = dist; bestFrames = f; bestBeat = beats[i]; }
                }
                if (bestFrames > 0)
                {
                    frames = bestFrames;
                    snapped++;
                    hit[k] = true;
                    maxErr = Math.Max(maxErr, Math.Abs(elapsed + frames / fps - lead - bestBeat));
                }
            }
            var actual = frames / fps;
            durs[k] = Math.Round(actual, 2, MidpointRounding.AwayFromZero);
            elapsed += actual;
            plannedElapsed += plannedFrames / fps;
            bounds[k] = elapsed - lead;
        }
        return new PhotoStoryBeatSnap(durs, snapped, bounds)
        {
            TotalDriftSec = Math.Round(elapsed - plannedElapsed, 3, MidpointRounding.AwayFromZero),
            MaxBeatErrorSec = Math.Round(maxErr, 4, MidpointRounding.AwayFromZero),
            SnappedCuts = hit,
        };
    }

    /// <summary>
    /// 🥁 39차 — 템포가 잡히지 않은 음원(<see cref="BeatAnalysis.Bpm"/> = 0 · 강한 온셋만 비트로 돌려준 경우)에서 비트 스냅이 경계를 계획 시각에서 옮길 수 있는 최대 거리(초)
    /// = 감지기 최저 템포(<see cref="AudioBeatDetector.MinBpm"/> = 60 BPM) 박자의 절반. 온셋이 드문드문해 1초 넘게 떨어진 비트로 끌려가 컷이 늘어지던 것만 막는다
    /// (실측: 15초 CF 5컷 + 피아노 패드 = 본편 +1.5초). 템포가 잡힌 음원은 느린 박자여도 종전 그대로 맞춘다.
    /// </summary>
    public const double MaxBeatSnapShiftSec = 0.5;

    private static int LowerBound(IReadOnlyList<double> sorted, double value)
    {
        int lo = 0, hi = sorted.Count;
        while (lo < hi)
        {
            var mid = (lo + hi) >>> 1;
            if (sorted[mid] < value) lo = mid + 1; else hi = mid;
        }
        return lo;
    }

    /// <summary>
    /// 🥁 리듬 계획 + 비트 분석 → 박자에 맞춘 계획. 비트가 부족하면(<see cref="BeatAnalysis.HasBeats"/> false · null) null — 호출자는 고정 리듬 유지.
    /// BGM 은 합본에서 반복 재생되므로 비트 열도 음원 길이를 주기로 타임라인 끝까지 확장한다.
    /// </summary>
    public static (PhotoStoryRhythmPlan Plan, PhotoStoryBeatSnap Snap)? SnapRhythmToBeats(PhotoStoryRhythmPlan plan, BeatAnalysis? analysis)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (analysis is null || !analysis.HasBeats || plan.DurationsSec.Length == 0) return null;
        var beats = AudioBeatDetector.ExtendLooped(analysis, plan.DurationsSec.Length * MaxCutSec + 1);
        var snap = SnapDurationsToBeats(plan.DurationsSec, plan.WhipCutIndices, beats, maxShiftSec: analysis.Bpm > 0 ? double.PositiveInfinity : MaxBeatSnapShiftSec);
        return snap.Snapped == 0 ? null : (plan with { DurationsSec = snap.DurationsSec }, snap);
    }

    /// <summary>
    /// 컷 렌더 예상 비용(상대값) — 카드 길이 × (🧊 2.5D 이중 레이어 사진 컷 = 2 · 그 외 1). 이중 레이어는 <c>zoompan</c> 2개 + 마스크 합성이라 실측 약 2배.
    /// </summary>
    public static double EstimateCutCost(IReadOnlyList<PhotoStoryCard> cards, int index, PhotoStoryLook look)
    {
        ArgumentNullException.ThrowIfNull(cards);
        var c = cards[index];
        var d = ClampDuration(c.DurationSec);
        return !c.IsVideo && look.DualLayer && MotionFilterCompiler.IsDualLayerKey(InCutMotionKey(cards, index)) ? d * 2 : d;
    }

    /// <summary>
    /// 🧵 컷 렌더 시작 순서 — 예상 비용이 큰 컷부터(LPT · 같은 비용이면 원래 순서). 제한 병렬(세마포어 FIFO)에서 무거운 2.5D 컷이 맨 끝에 혼자 남는 꼬리를 줄인다.
    /// 결과 파일·합본 순서는 카드 순서 그대로다(시작 순서만 바뀜).
    /// </summary>
    public static int[] CutRenderOrder(IReadOnlyList<PhotoStoryCard> cards, PhotoStoryLook look)
    {
        ArgumentNullException.ThrowIfNull(cards);
        var n = cards.Count;
        var order = new int[n];
        var cost = new double[n];
        for (var i = 0; i < n; i++) { order[i] = i; cost[i] = EstimateCutCost(cards, i, look); }
        for (var i = 1; i < n; i++)   // 안정 삽입 정렬(내림차순) — 카드 ≤ 20장
        {
            var cur = order[i];
            var j = i - 1;
            while (j >= 0 && cost[order[j]] < cost[cur]) { order[j + 1] = order[j]; j--; }
            order[j + 1] = cur;
        }
        return order;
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

    /// <summary>💬 48차 — 숏폼 CF 자막 호흡(초) · 24fps 6프레임. 연속 자막 사이에 두는 빈 화면.</summary>
    public const double CfCaptionBreathSec = 0.25;
    /// <summary>💬 48차 — 자막 호흡을 거는 숏폼 상한(본편 예상 길이 · 아웃트로 제외 · 초).</summary>
    public const double CfCaptionBreathMaxMainSec = 20.0;

    /// <summary>
    /// 💬 48차 — 자막 호흡 규칙. 토글 조합이 🎬 다이내믹 CF형(<see cref="PhotoStoryStylePresets.Detect"/>)이고 본편 예상 길이(<see cref="EstimateSeconds"/> · 아웃트로 제외)가
    /// <see cref="CfCaptionBreathMaxMainSec"/> 이하인 숏폼이면 <see cref="CfCaptionBreathSec"/>, 아니면 0(종전 — 연속 자막이 컷 경계에서 바로 이어짐).
    /// 숏폼 CF 는 1.5~2.7초마다 자막이 바뀌어 숨 없이 이어지면 한 덩어리로 읽힌다(47차 원장 p1 자막 사이 쉼 5곳 전부 0.00초). 시작(컷 경계 · 비트 스냅)은 그대로.
    /// 💬 57차 — 🎯 목표 길이(<see cref="PhotoStoryProject.TargetSeconds"/> &gt; 0 · 요청한 숏폼)가 있으면 토글 조합과 무관하게 같은 규칙. eval55 r4(p1 15초 CF → 🏢 기업 신뢰형 전환)는
    /// 컷 1.67~2.71초 · 자막 6개 그대로인데 토글만 바뀌어 쉼이 0.25 → 0.00초로 사라졌다. 목표 길이 미지정(p2 🏢 · p3 26초)은 종전 그대로 · SRT/ASS 만 바뀌고 덕킹 · 라우드니스는 불변.
    /// </summary>
    public static double CaptionBreathSecFor(PhotoStoryProject project)
    {
        ArgumentNullException.ThrowIfNull(project);
        if (!(project.TargetSeconds > 0) && PhotoStoryStylePresets.Detect(project) != PhotoStoryStylePreset.DynamicCf) return 0;
        var main = EstimateSeconds(project.Cards ?? new(), brandOutro: false);
        return main > 0 && main <= CfCaptionBreathMaxMainSec ? CfCaptionBreathSec : 0;
    }

    /// <summary>출력 해상도 — 가로 1920x1080 / 세로 1080x1920.</summary>
    public static (int Width, int Height) OutputSize(bool vertical) => vertical ? (LandscapeHeight, LandscapeWidth) : (LandscapeWidth, LandscapeHeight);

    /// <summary>
    /// 사진 화면 맞춤 체인(입력 라벨 <c>[0:v]</c> → 무라벨 출력) — 흐린 배경(커버 · <c>gblur</c>) 위에 원본 비율 사진(lanczos)을 중앙 합성한 2배 슈퍼샘플 캔버스.
    /// </summary>
    public static string BuildStillFitChain(int width, int height)
        => BuildFitChain(width, height, SupersampleFactor, fill: false, 0.5, 0.5, null);

    /// <summary>
    /// 화면 맞춤 체인(일반형) — 캔버스 = 출력 × <paramref name="supersample"/>.
    ///   ▸ <paramref name="fill"/> = false: 흐린 배경 + 원본 비율 유지(종전).
    ///   ▸ <paramref name="fill"/> = true: 화면을 덮도록 키운 뒤 🎯 피사체(<paramref name="focalX"/>·<paramref name="focalY"/> — 원본 비율 좌표)가 가운데 오게 크롭
    ///     (<see cref="MotionFilterCompiler.CompileFocalCrop"/>).
    /// <paramref name="inputPrefix"/> = 입력 직후 선처리 필터(동영상 컷의 <c>fps=24,setpts=…</c>).
    /// </summary>
    public static string BuildFitChain(int width, int height, int supersample, bool fill, double focalX, double focalY, string? inputPrefix)
        => BuildFitChain(width, height, supersample, fill, focalX, focalY, inputPrefix, portraitScale: 1);

    /// <summary>
    /// <see cref="BuildFitChain(int, int, int, bool, double, double, string?)"/> + 📐 49차 세로 사진 띠 배율(<paramref name="portraitScale"/> — <see cref="PortraitFitScaleFor"/>).
    /// 맞춤(<paramref name="fill"/> = false)에서 1 초과면 사진을 캔버스 높이 × 배율로 키운 뒤 높이를 캔버스에 맞춰 🎯 피사체 높이(<paramref name="focalY"/>) 기준으로 위아래를 잘라
    /// (<see cref="MotionFilterCompiler.CompilePortraitBandCrop"/>) 흐린 배경 위 가운데에 놓는다 — 띠 폭 = 배율배. 흐린 배경 · 채움 · 배율 1 = 종전 체인과 문자열까지 동일.
    /// </summary>
    public static string BuildFitChain(int width, int height, int supersample, bool fill, double focalX, double focalY, string? inputPrefix, double portraitScale)
    {
        var ss = Math.Clamp(supersample, 1, 4);
        int cwi = (width & ~1) * ss, chi = (height & ~1) * ss;
        var cw = cwi.ToString(Inv);
        var ch = chi.ToString(Inv);
        var head = string.IsNullOrEmpty(inputPrefix) ? "[0:v]" : "[0:v]" + inputPrefix + ",";
        // out_range=tv — JPEG 사진은 풀레인지(yuvj420p)라 그대로 두면 클립이 표준(yuv420p · 리미티드)에서 벗어나 직통 복사에서 탈락한다(실측)
        if (fill)
            return head + "scale=" + cw + ":" + ch + ":force_original_aspect_ratio=increase:flags=lanczos:out_range=tv,"
                 + MotionFilterCompiler.CompileFocalCrop(cwi, chi, focalX, focalY) + ",setsar=1";
        var sigma = Math.Max(2, BackdropBlurSigma * ss / SupersampleFactor);   // 블러 반경은 캔버스 크기에 비례
        var fg = IsPortraitBand(portraitScale)
            ? "[psf]scale=" + cw + ":" + PortraitBandHeight(chi, portraitScale).ToString(Inv) + ":force_original_aspect_ratio=decrease:force_divisible_by=2:flags=lanczos:out_range=tv,"
              + MotionFilterCompiler.CompilePortraitBandCrop(chi, focalY) + "[psfg];"
            : "[psf]scale=" + cw + ":" + ch + ":force_original_aspect_ratio=decrease:flags=lanczos:out_range=tv[psfg];";
        return head + "split=2[psb][psf];[psb]scale=" + cw + ":" + ch + ":force_original_aspect_ratio=increase:flags=bilinear:out_range=tv,crop=" + cw + ":" + ch
             + ",gblur=sigma=" + sigma.ToString(Inv) + ",eq=brightness=" + BackdropBrightness.ToString("0.###", Inv) + "[psbg];"
             + fg
             + "[psbg][psfg]overlay=(W-w)/2:(H-h)/2,setsar=1";
    }

    /// <summary>
    /// 📐 49차 — 세로 사진 띠 배율. 3:4 세로 사진을 가로 16:9 캔버스에 맞추면 사진 띠가 화면 폭의 42%뿐이고 나머지 58%가 흐린 배경이었다(45차 평가 p1 · p2).
    /// 띠를 1.25배로 키우고 높이는 캔버스에 맞춰 잘라 원본 높이의 80%(위아래 합 20% · 🎯 피사체 높이 기준)를 남긴다 → 3:4 띠 42% → 53%.
    /// </summary>
    public const double PortraitFitScale = 1.25;

    /// <summary>
    /// 📐 49차 — 컷 1개의 세로 사진 띠 배율. 🖼 화면 채움이 꺼져 있고 · 🖼 미니멀 원본형(원본 그대로 보여 주는 룩)이 아니고 · 캔버스가 가로이고 ·
    /// 사진 비율(<see cref="SubjectFocalPoint.Aspect"/> — 피사체 분석이 읽은 회전 반영 가로/세로)이 세로(1 미만)이면 <see cref="PortraitFitScale"/>, 아니면 1(종전 맞춤).
    /// 비율을 모르면(분석 끔 · 실패) 1 — 가로 사진 · 동영상 컷 · 세로 출력 인자는 바뀌지 않는다(그 컷들의 캐시 키 유지).
    /// </summary>
    public static double PortraitFitScaleFor(PhotoStoryProject project, SubjectFocalPoint focal, int width, int height)
    {
        ArgumentNullException.ThrowIfNull(project);
        if (project.FillFrame || width <= height || !(focal.Aspect > 0) || focal.Aspect >= 1) return 1;
        return PhotoStoryStylePresets.Detect(project) == PhotoStoryStylePreset.MinimalOriginal ? 1 : PortraitFitScale;
    }

    /// <summary>📐 49차 — 배율이 1 을 넘는지(부동소수 오차 · NaN 은 종전 맞춤).</summary>
    public static bool IsPortraitBand(double portraitScale) => double.IsFinite(portraitScale) && portraitScale > 1.0001;

    /// <summary>📐 49차 — 세로 사진 띠를 키울 높이(px · 짝수) = 캔버스 높이 × 배율. 사진 체인과 깊이 마스크 체인이 같은 식을 쓴다(마스크가 피사체에서 어긋나지 않게).</summary>
    public static int PortraitBandHeight(int canvasHeight, double portraitScale)
        => (int)Math.Round(canvasHeight * portraitScale, MidpointRounding.AwayFromZero) & ~1;

    /// <summary>클립 마감 체인 — [색보정(S-커브 · 비네팅)] → 밴딩 제거 → 적응형 선명화.</summary>
    public static string BuildFinishChain(bool cinematicGrade)
        => FFmpegVideoStitchService.BuildMasteringVideoFilter(cinematicGrade ? StoryboardStitchService.GradingFilter : null, turboSource: false, stillSequence: true);   // 🖼 스틸은 항상 cas 0.35

    /// <summary>
    /// 프로파일별 마감 체인 — ⚡ 프리뷰는 밴딩 제거·적응형 선명화(480p 에서는 보이지 않는 비용)를 빼고 색보정만(색감은 본 렌더와 같게 확인). 없으면 null.
    /// </summary>
    public static string? BuildFinishChain(bool cinematicGrade, PhotoStoryRenderProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (!profile.FastPreview && !profile.UpscaleMaster) return BuildFinishChain(cinematicGrade);
        // ⚡ 고속 렌더 = [색보정] → 밴딩 제거(720p 연산 — 1080p 대비 픽셀 44%). cas 선예도는 BuildUpscaleTail 이 건다
        //    (영상 카드 = 1080p 업스케일 뒤 · 스틸 = 9차부터 업스케일 직전 720p — 1080p 직접 렌더 기준 실측)
        if (profile.UpscaleMaster)
            return cinematicGrade ? StoryboardStitchService.GradingFilter + "," + FFmpegVideoStitchService.DebandFilter : FFmpegVideoStitchService.DebandFilter;
        // ⚡ 프리뷰 = 색보정만
        return cinematicGrade ? StoryboardStitchService.GradingFilter : null;
    }

    /// <summary>
    /// ⚡ 고속 렌더 업스케일 마감 — <c>scale=출력:lanczos</c> → 영상 카드 <see cref="FFmpegVideoStitchService.AdaptiveSharpenFilter"/>(cas 0.35) → 필름 그레인(질감 ON 일 때).
    /// 컷 그래프 맨 끝(720p 연산 · 밴딩 제거 이후)에 붙어 컷 병렬 렌더 안에서 1080p 로 마감한다.
    /// 실측(8컷×3초 · 자막 · NVENC): 같은 체인을 합본 전체 단일 마스터 패스로 돌리면 cas 가 한 프로세스에 직렬화돼 번인 패스가 4.8초 → 11.6초로 늘었다
    /// → 컷 끝에서 병렬로 처리하면 같은 필터 · 같은 순서로 그 비용이 사라진다. 업스케일 프로파일이 아니면 빈 문자열.
    /// <paramref name="width"/>·<paramref name="height"/> = 연산(컷 그래프) 해상도 — 세로형이면 출력도 세로.
    /// </summary>
    public static string BuildUpscaleTail(PhotoStoryRenderProfile profile, int width, int height, PhotoStoryLook look)
        => BuildUpscaleTail(profile, width, height, look, stillPhoto: false);

    /// <summary>
    /// 🔬 스틸 사진 컷 업스케일 마감 선예도 — 720p 연산 → 1080p lanczos 업스케일로 무뎌진 가는 윤곽(로고 · 건축물 외곽선 · 격자)을 1080p 직접 연산 수준으로 되돌린다.
    /// 실측(가는 격자 + 소형 글자 + 대각 윤곽 · 72프레임 · 무손실): 1080p 직접 연산 윤곽 지표(전경 소벨 평균) 72.38 대비 cas 0.35 = 70.86 · 0.45 = 71.69 · <b>0.50 = 72.18</b> · 0.55 = 72.81(과선명)
    /// · SSIM 0.8243 → 0.8250 · 렌더 시간 동일. spline36(zimg) 은 같은 강도에서 윤곽이 더 무르고 빌드에 따라 zscale 이 없어 미채택.
    /// 🔬 7차 실측(미채택): 업스케일 꼬리 단일 스레드 CPU 1.84초 = lanczos 0.23(13%) + 1080p cas ≈1.6(87%) — 병목은 스케일러가 아니라 cas.
    /// 스케일러 교체(bicubic · bilinear · spline · lanczos2 · zscale spline16)는 꼬리 −7%~+9%(잡음 수준)에 윤곽 −1~14%.
    /// <c>planes=1</c>(휘도만)은 꼬리 −32% · 휘도 비트 동일이지만 E2E(종전 무손실 기준본 대비) PSNR 44.70 → 44.31dB 로 기준 미달.
    /// 🔬 8차 실측(미채택 · 8컷 NVENC BGM 3회 · 같은 기준본): cas 720p 이동(0.25 → lanczos) 컷 CPU −0.66초 · 윤곽(격자 93.3 / 사진 13.00 vs 91.3 / 12.93) 동등이나 E2E PSNR 44.49 ·
    /// 0.30 = 44.51 · unsharp 5×5(0.35/0.3) 컷 CPU −0.88초 · 사진 윤곽 −5% · PSNR 44.28 · 휘도 cas + 색차 unsharp = SSIM 0.9703 · PSNR 44.54 — 모두 44.70 미달.
    /// ⚠ 9차부터 앱 경로는 <see cref="StillPreUpscaleSharpenFilter"/>(720p cas 0.25 → lanczos). 이 값은 8차까지의 1080p 꼬리 — 벤치 비교 기준으로만 남긴다.
    /// </summary>
    public const string StillUpscaleSharpenFilter = "cas=strength=0.50";

    /// <summary>
    /// ⚡ 9차 — 스틸 사진 컷 선예도를 업스케일 <b>앞</b>(720p 연산 해상도)에서 cas 0.25 로 건 뒤 1080p lanczos. 8차 비교는 기준본 자체가 1080p cas 0.50 이라
    /// 어떤 대안도 그 기준을 넘을 수 없었다 → 기준본을 1080p 직접 렌더(중간 다운스케일 없음 · 무손실)로 바꿔 공정 비교(Bench9 · 8컷 569프레임):
    /// 사진 SSIM 0.9646 → 0.9671 · PSNR 37.28 → 37.34 · 중앙 SSIM 0.9576 → 0.9599 · 윤곽 10.68 → 10.70(원본 9.48) /
    /// 가는 격자 SSIM 0.7229 → 0.7263 · PSNR 23.66 = 23.66 · 윤곽 107.1 → 108.8(원본 127.0) — 전 지표 같거나 우위. 컷 CPU(단일 스레드) 4.28 → 3.24초(−1.04).
    /// 미채택: 720p 0.30(격자 PSNR −0.01 · CPU +0.12) · 휘도만 1080p cas(격자 SSIM 0.7130 · 윤곽 동일 · CPU −0.69) · cas 없음(격자 윤곽 97.5 — 무뎌짐).
    /// </summary>
    public const string StillPreUpscaleSharpenFilter = "cas=strength=0.25";

    /// <summary>
    /// <see cref="BuildUpscaleTail(PhotoStoryRenderProfile, int, int, PhotoStoryLook)"/> + 🖼 스틸 사진 컷(<paramref name="stillPhoto"/>)이면
    /// 업스케일 앞 <see cref="StillPreUpscaleSharpenFilter"/>(720p cas 0.25 → lanczos · 9차), 영상 카드는 종전 업스케일 뒤 <see cref="FFmpegVideoStitchService.AdaptiveSharpenFilter"/>(cas 0.35).
    /// </summary>
    public static string BuildUpscaleTail(PhotoStoryRenderProfile profile, int width, int height, PhotoStoryLook look, bool stillPhoto)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (!profile.UpscaleMaster) return "";
        var (w, h) = profile.OutputSize(vertical: height > width);
        var scale = "scale=" + w.ToString(Inv) + ":" + h.ToString(Inv) + ":flags=lanczos";
        var f = stillPhoto ? "," + StillPreUpscaleSharpenFilter + "," + scale                      // ⚡ 9차 — 스틸: 720p cas → 업스케일
                           : "," + scale + "," + FFmpegVideoStitchService.AdaptiveSharpenFilter;   // 영상 카드: 종전(업스케일 → 1080p cas 0.35)
        return look.GrainInCut ? f + "," + (look.SubtleGrain ? MotionFilterCompiler.FilmGrainSubtleFilter : MotionFilterCompiler.FilmGrainFilter) : f;
    }

    /// <summary>
    /// <see cref="BuildFinishChain(bool, PhotoStoryRenderProfile)"/> + 🎬 저해상도 AI 영상 카드(<paramref name="lowResAiVideo"/>) — 본 렌더에서만
    /// 스틸 기본(cas 0.35) 대신 AI 터보 컷과 같은 <see cref="FFmpegVideoStitchService.TurboQualityChain"/>(밴딩 제거 → cas 0.48). ⚡ 프리뷰는 종전대로 색보정만.
    /// </summary>
    public static string? BuildFinishChain(bool cinematicGrade, PhotoStoryRenderProfile profile, bool lowResAiVideo)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (!lowResAiVideo || profile.FastPreview || profile.UpscaleMaster) return BuildFinishChain(cinematicGrade, profile);   // ⚡ 고속 렌더는 업스케일 마감 cas 로 일원화(이중 선명화 방지)
        return cinematicGrade
            ? StoryboardStitchService.GradingFilter + "," + FFmpegVideoStitchService.TurboQualityChain
            : FFmpegVideoStitchService.TurboQualityChain;
    }

    /// <summary>
    /// 🎬 저해상도 AI 영상 카드 판정 — 영상 카드이고 실측 소스 해상도가 터보 범위(긴 변 ≤768 · 짧은 변 ≤432, 세로형 포함)일 때만 true.
    /// 스틸 사진 · 해상도 불명(프로브 실패/0) · 고해상도 영상은 false(기본 cas 0.35).
    /// </summary>
    public static bool IsLowResAiVideoCard(PhotoStoryCard card, int sourceWidth, int sourceHeight)
    {
        ArgumentNullException.ThrowIfNull(card);
        return card.IsVideo && FFmpegVideoStitchService.IsTurboSource(sourceWidth, sourceHeight);
    }

    private static string FinishSegment(bool cinematicGrade, PhotoStoryRenderProfile profile, bool lowResAiVideo = false)
        => BuildFinishChain(cinematicGrade, profile, lowResAiVideo) is { Length: > 0 } f ? "," + f : "";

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
        => BuildStillClipArgs(imagePath, motionKey, durationSec, width, height, cinematicGrade, outputPath, PhotoStoryRenderProfile.Master, fill: false, SubjectFocalPoint.Center);

    /// <summary>
    /// <see cref="BuildStillClipArgs(string, string?, double, int, int, bool, string)"/> + 렌더 프로파일(⚡ 프리뷰 = 1배 캔버스 · ultrafast) ·
    /// 🖼 화면 채움 · 🎯 피사체 중심(<paramref name="focal"/> — 원본 좌표. 신뢰도 0 = 정중앙).
    /// 크롭은 원본 좌표로, <c>zoompan</c> 고정점은 <see cref="ImageFocalPointAnalyzer.MapToCanvas"/> 로 옮긴 캔버스 좌표(안전 여백 내)로 건다.
    /// </summary>
    public static string[]? BuildStillClipArgs(string imagePath, string? motionKey, double durationSec, int width, int height, bool cinematicGrade, string outputPath,
                                               PhotoStoryRenderProfile profile, bool fill, SubjectFocalPoint focal)
        => BuildStillClipArgs(imagePath, motionKey, durationSec, width, height, cinematicGrade, outputPath, profile, fill, focal, toneFilter: null);

    /// <summary>
    /// <see cref="BuildStillClipArgs(string, string?, double, int, int, bool, string, PhotoStoryRenderProfile, bool, SubjectFocalPoint)"/> +
    /// 🎨 컷별 색감 통일 필터(<paramref name="toneFilter"/> — <see cref="SceneColorHarmonizer.BuildFilter"/>). 모션 뒤 · 마감 체인(색보정) 앞에 건다
    /// → 통일된 톤 위에 시네마틱 색보정이 똑같이 얹힌다. null/빈 값 = 종전 그래프와 문자열까지 동일.
    /// </summary>
    public static string[]? BuildStillClipArgs(string imagePath, string? motionKey, double durationSec, int width, int height, bool cinematicGrade, string outputPath,
                                               PhotoStoryRenderProfile profile, bool fill, SubjectFocalPoint focal, string? toneFilter)
        => BuildStillClipArgs(imagePath, motionKey, durationSec, width, height, cinematicGrade, outputPath, profile, fill, focal, toneFilter, PhotoStoryLook.Classic);

    /// <summary>
    /// <see cref="BuildStillClipArgs(string, string?, double, int, int, bool, string, PhotoStoryRenderProfile, bool, SubjectFocalPoint, string?)"/> +
    /// 🎬 시네마틱 룩(<paramref name="look"/>) — 모션은 <see cref="MotionFilterCompiler.CompileStill(string?, int, int, double, double, double, double, StillMotionStyle)"/>,
    /// 오버레이(<see cref="MotionFilterCompiler.CompileCinematicOverlay"/>)는 마감 체인(선명화) 뒤에 건다 → 그레인이 선명화로 거칠어지지 않는다.
    /// <see cref="PhotoStoryLook.Classic"/> = 종전 그래프와 문자열까지 동일.
    /// </summary>
    public static string[]? BuildStillClipArgs(string imagePath, string? motionKey, double durationSec, int width, int height, bool cinematicGrade, string outputPath,
                                               PhotoStoryRenderProfile profile, bool fill, SubjectFocalPoint focal, string? toneFilter, PhotoStoryLook look)
        => BuildStillClipArgs(imagePath, motionKey, durationSec, width, height, cinematicGrade, outputPath, profile, fill, focal, toneFilter, look, depthMapPath: null);

    /// <summary>
    /// <see cref="BuildStillClipArgs(string, string?, double, int, int, bool, string, PhotoStoryRenderProfile, bool, SubjectFocalPoint, string?, PhotoStoryLook)"/> +
    /// 🧠 깊이 맵(<paramref name="depthMapPath"/> — <see cref="IDepthMaskProvider"/> 결과). 2.5D 이중 레이어가 걸리는 컷에서만 타원 대신 피사체 윤곽 마스크를 쓴다.
    /// null 이면 종전 인자와 동일.
    /// </summary>
    public static string[]? BuildStillClipArgs(string imagePath, string? motionKey, double durationSec, int width, int height, bool cinematicGrade, string outputPath,
                                               PhotoStoryRenderProfile profile, bool fill, SubjectFocalPoint focal, string? toneFilter, PhotoStoryLook look, string? depthMapPath)
        => BuildStillClipArgs(imagePath, motionKey, durationSec, width, height, cinematicGrade, outputPath, profile, fill, focal, toneFilter, look, depthMapPath, CutEase.None);

    /// <summary>
    /// <see cref="BuildStillClipArgs(string, string?, double, int, int, bool, string, PhotoStoryRenderProfile, bool, SubjectFocalPoint, string?, PhotoStoryLook, string?)"/> +
    /// 🎚 31차 컷 경계 가감속(<paramref name="ease"/> — <see cref="CutEaseFor"/>). <see cref="CutEase.None"/> = 종전 인자와 동일.
    /// </summary>
    public static string[]? BuildStillClipArgs(string imagePath, string? motionKey, double durationSec, int width, int height, bool cinematicGrade, string outputPath,
                                               PhotoStoryRenderProfile profile, bool fill, SubjectFocalPoint focal, string? toneFilter, PhotoStoryLook look, string? depthMapPath, CutEase ease)
        => BuildStillClipArgs(imagePath, motionKey, durationSec, width, height, cinematicGrade, outputPath, profile, fill, focal, toneFilter, look, depthMapPath, ease, portraitScale: 1);

    /// <summary>
    /// <see cref="BuildStillClipArgs(string, string?, double, int, int, bool, string, PhotoStoryRenderProfile, bool, SubjectFocalPoint, string?, PhotoStoryLook, string?, CutEase)"/> +
    /// 📐 49차 세로 사진 띠 배율(<paramref name="portraitScale"/> — <see cref="PortraitFitScaleFor"/>). 사진 체인 · 깊이 마스크 체인 · 모션 고정점(피사체 캔버스 좌표)이 같은 기하를 쓴다.
    /// 1 = 종전 인자와 동일.
    /// </summary>
    public static string[]? BuildStillClipArgs(string imagePath, string? motionKey, double durationSec, int width, int height, bool cinematicGrade, string outputPath,
                                               PhotoStoryRenderProfile profile, bool fill, SubjectFocalPoint focal, string? toneFilter, PhotoStoryLook look, string? depthMapPath, CutEase ease,
                                               double portraitScale)
    {
        ArgumentNullException.ThrowIfNull(imagePath);
        ArgumentNullException.ThrowIfNull(outputPath);
        ArgumentNullException.ThrowIfNull(profile);
        var d = ClampDuration(durationSec);
        int w = width & ~1, h = height & ~1;
        var band = !fill && IsPortraitBand(portraitScale) ? portraitScale : 1;
        var tracked = focal.Confidence > 0 && focal.Aspect > 0;
        var (cx, cy) = tracked ? ImageFocalPointAnalyzer.MapToCanvas(focal, w, h, fill, band) : (0.5, 0.5);
        var key = NormalizeMotionKey(motionKey);
        var style = ease.Enabled ? look.MotionStyle with { Ease = ease } : look.MotionStyle;
        if (!string.IsNullOrWhiteSpace(depthMapPath) && look.DualLayer && MotionFilterCompiler.IsDualLayerKey(key))
            style = style with
            {
                DepthMaskChain = DepthMaskChain.Build(depthMapPath, w, h, fill, tracked ? focal.X : 0.5, tracked ? focal.Y : 0.5, imagePath, band),   // 📐 비율 불일치 = 원본 비율로 정규화 · 49차 세로 띠 = 사진과 같은 배율 · 크롭
                DepthLayers = DepthSidecarStore.SourceOf(depthMapPath) == DepthMapSource.Model ? 3 : 0,   // 🧠 35차 — 모델 칸 깊이 맵만 전경 · 중경 · 배경 3레이어
            };
        var motion = MotionFilterCompiler.CompileStill(key, w, h, MotionFilterCompiler.StandardFps, d, cx, cy, style);
        if (motion is null) return null;
        var frames = MotionFilterCompiler.StillFrameCount(d, MotionFilterCompiler.StandardFps).ToString(Inv);
        var fit = BuildFitChain(w, h, profile.Supersample, fill, tracked ? focal.X : 0.5, tracked ? focal.Y : 0.5, null, band);
        var graph = fit + "," + motion + ToneSegment(toneFilter) + FinishSegment(cinematicGrade, profile) + OverlaySegment(look, cinematicGrade, d, w, h, profile)
                  + BuildUpscaleTail(profile, w, h, look, stillPhoto: true) + ",format=" + MotionFilterCompiler.StandardPixFmt + "[psv]";
        return ClipArgs(imagePath, graph, frames, profile, outputPath);
    }

    private static string ToneSegment(string? toneFilter) => string.IsNullOrWhiteSpace(toneFilter) ? "" : "," + toneFilter;

    /// <summary>🎞 시네마틱 오버레이 체인 조각(앞 쉼표 포함) — 비네팅은 색보정이 꺼졌을 때만(색보정에 이미 포함). 없으면 빈 문자열.</summary>
    public static string OverlaySegment(PhotoStoryLook look, bool cinematicGrade, double durationSec)
        => OverlaySegment(look, cinematicGrade, durationSec, LandscapeWidth, LandscapeHeight);

    /// <summary><see cref="OverlaySegment(PhotoStoryLook, bool, double)"/> + 출력 해상도(🌫 대기 · 🌟 블룸 레이어 크기). 두 토글이 꺼져 있으면 종전 조각과 동일.</summary>
    public static string OverlaySegment(PhotoStoryLook look, bool cinematicGrade, double durationSec, int width, int height)
        => MotionFilterCompiler.CompileCinematicOverlay(look.FilmTexture, addVignette: !cinematicGrade, look.LightLeak, durationSec, width, height, look.Atmosphere, look.Bloom, look.SubtleGrain,
                                                        grain: !look.GrainAtMaster, 0, 0) is { Length: > 0 } o ? "," + o : "";

    /// <summary>
    /// <see cref="OverlaySegment(PhotoStoryLook, bool, double, int, int)"/> + 렌더 프로파일. ⚡ 고속 렌더(<see cref="PhotoStoryRenderProfile.UpscaleMaster"/>)면
    /// 그레인은 1080p 업스케일 마감 뒤로 빼고, 블룸·대기 저해상도 레이어는 최종 출력 해상도 기준 크기로 만든다(먼지 밀도 · 블룸 반경이 본 렌더와 같게). 그 외는 5인자와 동일.
    /// </summary>
    public static string OverlaySegment(PhotoStoryLook look, bool cinematicGrade, double durationSec, int width, int height, PhotoStoryRenderProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        if (!profile.UpscaleMaster) return OverlaySegment(look, cinematicGrade, durationSec, width, height);
        var (lw, lh) = profile.OutputSize(vertical: height > width);
        return MotionFilterCompiler.CompileCinematicOverlay(look.FilmTexture, addVignette: !cinematicGrade, look.LightLeak, durationSec, width, height, look.Atmosphere, look.Bloom, look.SubtleGrain,
                                                            grain: false, lw, lh) is { Length: > 0 } o ? "," + o : "";
    }

    /// <summary>
    /// 🎬 AI 동영상 컷 1개 → 스틸 클립과 같은 표준 규격 무음 클립 인자(스트림 정규화).
    ///   ▸ <c>fps=24</c>(Wan 2.2 의 16fps 등 → 표준 프레임률) · <c>setpts=PTS-STARTPTS</c> → 스틸과 같은 화면 맞춤(흐린 배경/채움) → 같은 마감 체인(색보정 · 밴딩 제거 · 선명화)
    ///   ▸ 영상이 카드 길이보다 짧으면 마지막 프레임을 유지(<c>tpad=stop_mode=clone</c>), 길면 <c>-frames:v</c> 로 자른다 → 프레임 수가 항상 카드 길이와 같다.
    ///   ▸ 클립 자체는 무음(스틸 컷과 같은 규격 → 직통 복사 유지). 소리가 실제로 있는 영상의 원본 오디오는 합본 단계에서
    ///     <see cref="FFmpegVideoStitchService.CutSourceAudio"/> 베드로 타임라인 위치에 얹어 BGM·효과음과 함께 마스터 믹싱한다.
    /// </summary>
    public static string[] BuildVideoClipArgs(string videoPath, double durationSec, int width, int height, bool cinematicGrade, string outputPath,
                                              PhotoStoryRenderProfile profile, bool fill)
        => BuildVideoClipArgs(videoPath, durationSec, width, height, cinematicGrade, outputPath, profile, fill, toneFilter: null);

    /// <summary><see cref="BuildVideoClipArgs(string, double, int, int, bool, string, PhotoStoryRenderProfile, bool)"/> + 🎨 컷별 색감 통일 필터(마감 체인 앞).</summary>
    public static string[] BuildVideoClipArgs(string videoPath, double durationSec, int width, int height, bool cinematicGrade, string outputPath,
                                              PhotoStoryRenderProfile profile, bool fill, string? toneFilter)
        => BuildVideoClipArgs(videoPath, durationSec, width, height, cinematicGrade, outputPath, profile, fill, toneFilter, lowResAiVideo: false);

    /// <summary>
    /// <see cref="BuildVideoClipArgs(string, double, int, int, bool, string, PhotoStoryRenderProfile, bool, string?)"/> +
    /// 🎬 저해상도 AI 영상 카드(<see cref="IsLowResAiVideoCard"/>)면 마감 선명화를 AI 터보 컷과 같은 cas 0.48 로.
    /// </summary>
    public static string[] BuildVideoClipArgs(string videoPath, double durationSec, int width, int height, bool cinematicGrade, string outputPath,
                                              PhotoStoryRenderProfile profile, bool fill, string? toneFilter, bool lowResAiVideo)
        => BuildVideoClipArgs(videoPath, durationSec, width, height, cinematicGrade, outputPath, profile, fill, toneFilter, lowResAiVideo, PhotoStoryLook.Classic);

    /// <summary>
    /// <see cref="BuildVideoClipArgs(string, double, int, int, bool, string, PhotoStoryRenderProfile, bool, string?, bool)"/> + 🎞 필름 질감 · ✨ 라이트 릭(마감 체인 뒤).
    /// 영상은 자체 움직임이 있으므로 다이내믹 모션·핸드헬드는 걸지 않는다. <see cref="PhotoStoryLook.Classic"/> = 종전 그래프.
    /// </summary>
    public static string[] BuildVideoClipArgs(string videoPath, double durationSec, int width, int height, bool cinematicGrade, string outputPath,
                                              PhotoStoryRenderProfile profile, bool fill, string? toneFilter, bool lowResAiVideo, PhotoStoryLook look)
    {
        ArgumentNullException.ThrowIfNull(videoPath);
        ArgumentNullException.ThrowIfNull(outputPath);
        ArgumentNullException.ThrowIfNull(profile);
        var d = ClampDuration(durationSec);
        int w = width & ~1, h = height & ~1;
        var frames = MotionFilterCompiler.StillFrameCount(d, MotionFilterCompiler.StandardFps).ToString(Inv);
        var pre = "fps=" + MotionFilterCompiler.StandardFps.ToString(Inv) + ",setpts=PTS-STARTPTS";
        var graph = BuildFitChain(w, h, 1, fill, 0.5, 0.5, pre) + ",tpad=stop_mode=clone:stop_duration=" + d.ToString("0.##", Inv)
                  + ToneSegment(toneFilter) + FinishSegment(cinematicGrade, profile, lowResAiVideo) + OverlaySegment(look, cinematicGrade, d, w, h, profile)
                  + BuildUpscaleTail(profile, w, h, look) + ",format=" + MotionFilterCompiler.StandardPixFmt + "[psv]";
        return ClipArgs(videoPath, graph, frames, profile, outputPath);
    }

    /// <summary>
    /// 🎬 31차 — 사진 ↔ 영상 경계 디졸브 패스 인자(프레임 수 불변). 이미 렌더한 영상 컷 클립 <paramref name="clipPath"/>(<paramref name="frames"/> 프레임)의
    /// 머리 <see cref="WanCutSlotGuard.EdgeDissolveFrames"/> 프레임에 앞 컷 클립의 마지막 프레임을, 꼬리 같은 수 프레임에 뒤 컷 클립의 첫 프레임을 섞는다
    /// (<see cref="WanCutSlotGuard.EdgeSelfWeight"/> · <c>blend</c> 를 그 프레임 구간에만 켜고 나머지는 원본 통과). 컷 길이 · 규격(24fps · 무음 · 타임스케일)은 컷 클립과 같다.
    /// 두 이웃이 모두 null 이거나 프레임이 2K 이하면 null(패스 생략).
    /// </summary>
    public static string[]? BuildVideoEdgeDissolveArgs(string clipPath, string? prevClipPath, string? nextClipPath, int frames, PhotoStoryRenderProfile profile, string outputPath)
    {
        ArgumentNullException.ThrowIfNull(clipPath);
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(outputPath);
        const int k = WanCutSlotGuard.EdgeDissolveFrames;
        if ((prevClipPath is null && nextClipPath is null) || frames <= 2 * k) return null;
        var a = new List<string>(40) { "-y", "-hide_banner", "-loglevel", "error", "-i", clipPath };
        var g = new StringBuilder(480);
        var ks = k.ToString(Inv);
        var den = (k + 1).ToString(Inv);
        var fpsText = MotionFilterCompiler.StandardFps.ToString(Inv);
        var fmt = ",format=" + MotionFilterCompiler.StandardPixFmt;
        var cur = "[0:v]";
        var input = 1;
        if (prevClipPath is not null)
        {
            // 앞 컷의 마지막 프레임 — 끝 0.5초만 읽어 뒤집은 첫 프레임(프레임 1장 · 이후는 blend 가 마지막 프레임을 되풀이)
            a.AddRange(["-sseof", "-0.5", "-i", prevClipPath]);
            g.Append('[').Append(input.ToString(Inv)).Append(":v]reverse,trim=end_frame=1,setpts=PTS-STARTPTS").Append(fmt).Append("[peh];")
             // 프레임 번호는 blend 식의 N 이 아니라 T×fps 로 구한다 — 실측(ffmpeg 9.0): 식의 N 은 1부터 세어 첫 프레임이 2/7 로 시작하고 마지막 프레임이 0 이 됐다
             .Append(cur).Append("setpts=PTS-STARTPTS").Append(fmt).Append("[pe0];[pe0][peh]blend=all_expr='A*(T*").Append(fpsText).Append("+1)/").Append(den)
             .Append("+B*(1-(T*").Append(fpsText).Append("+1)/").Append(den).Append(")':enable='lt(n,").Append(ks).Append(")'[pe1];");
            cur = "[pe1]";
            input++;
        }
        if (nextClipPath is not null)
        {
            var f = frames.ToString(Inv);
            a.AddRange(["-i", nextClipPath]);
            g.Append('[').Append(input.ToString(Inv)).Append(":v]trim=end_frame=1,setpts=PTS-STARTPTS").Append(fmt).Append("[pet];")
             .Append(cur).Append(prevClipPath is null ? "setpts=PTS-STARTPTS" + fmt + "[pe2];[pe2]" : "").Append("[pet]blend=all_expr='A*(").Append(f).Append("-T*").Append(fpsText).Append(")/").Append(den)
             .Append("+B*(1-(").Append(f).Append("-T*").Append(fpsText).Append(")/").Append(den).Append(")':enable='gte(n,").Append((frames - k).ToString(Inv)).Append(")'[pe3];");
            cur = "[pe3]";
        }
        g.Append(cur).Append("format=").Append(MotionFilterCompiler.StandardPixFmt).Append("[psv]");
        a.AddRange(["-filter_complex", g.ToString(), "-map", "[psv]", "-frames:v", frames.ToString(Inv), "-c:v", "libx264", "-preset", profile.Preset]);
        if (!string.IsNullOrEmpty(profile.Tune)) { a.Add("-tune"); a.Add(profile.Tune); }
        a.AddRange(new[]
        {
            "-crf", profile.Crf.ToString(Inv), "-pix_fmt", MotionFilterCompiler.StandardPixFmt,
            "-r", MotionFilterCompiler.StandardFps.ToString(Inv), "-video_track_timescale", MotionFilterCompiler.StandardTimescale.ToString(Inv),
            "-an", "-movflags", "+faststart", outputPath,
        });
        return a.ToArray();
    }

    private static string[] ClipArgs(string inputPath, string graph, string frames, PhotoStoryRenderProfile profile, string outputPath)
    {
        var a = new List<string>(32)
        {
            "-y", "-hide_banner", "-loglevel", "error", "-i", inputPath, "-filter_complex", graph, "-map", "[psv]", "-frames:v", frames,
            "-c:v", "libx264", "-preset", profile.Preset,
        };
        if (!string.IsNullOrEmpty(profile.Tune)) { a.Add("-tune"); a.Add(profile.Tune); }   // ⚡ 중간 컷 = fastdecode(없으면 종전 인자와 동일)
        a.AddRange(new[]
        {
            "-crf", profile.Crf.ToString(Inv), "-pix_fmt", MotionFilterCompiler.StandardPixFmt,
            "-r", MotionFilterCompiler.StandardFps.ToString(Inv), "-video_track_timescale", MotionFilterCompiler.StandardTimescale.ToString(Inv),
            "-an", "-movflags", "+faststart", outputPath,
        });
        return a.ToArray();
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
        => BuildOutputPath(dir, timestamp, PhotoStoryRenderProfile.Master);

    /// <summary>프로파일별 결과 파일명 — 본 렌더 <c>…_full.mp4</c> · ⚡ 프리뷰 <c>…_preview.mp4</c>.</summary>
    public static string BuildOutputPath(string dir, DateTime timestamp, PhotoStoryRenderProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        return Path.Combine(dir, FilePrefix + timestamp.ToString("yyyyMMdd_HHmmss", Inv) + profile.FileSuffix);
    }

    /// <summary>↩ 실행 취소용 불변 스냅샷 — 값 정리 없이 현재 구성을 그대로 한 줄 JSON 문자열로 고정한다.</summary>
    public static string Snapshot(PhotoStoryProject project)
    {
        ArgumentNullException.ThrowIfNull(project);
        return JsonSerializer.Serialize(project, s_snapshotOpts);
    }

    /// <summary>스냅샷 복원 — 저장 당시 값 그대로(<see cref="Sanitize"/> 미적용). 형식 위반은 null.</summary>
    public static PhotoStoryProject? RestoreSnapshot(string? snapshot)
    {
        if (string.IsNullOrEmpty(snapshot)) return null;
        try
        {
            var p = JsonSerializer.Deserialize<PhotoStoryProject>(snapshot, s_readOpts);
            if (p is null) return null;
            p.Cards ??= new();
            return p;
        }
        catch (JsonException) { return null; }
    }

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
        project.TargetSeconds = ClampTargetSeconds(project.TargetSeconds);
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
    /// <summary>
    /// 사진 클립 동시 렌더 상한 — 4 → 8(5차): 🌫 대기 레이어 선렌더로 컷 CPU 가 −35~40% 줄어 8개를 겹쳐도 코어가 포화되지 않는다.
    /// 실측(16스레드 · 8컷 · 자막 · NVENC · BGM · 5회 교차 중앙값): 상한 4 = 11.50초 · 8 = 10.91초(종전 레이어 없음 상한 4 → 8 은 13.00 → 12.98초로 이득 없음).
    /// </summary>
    public const int MaxParallelStills = 8;
    /// <summary>⚡ 프리뷰 클립 동시 렌더 상한.</summary>
    public const int MaxParallelPreviewStills = 8;
    /// <summary>작업 폴더 이름 중간 표지 — <c>.{합본 파일명}.photos-{8자리}</c>.</summary>
    public const string WorkDirInfix = ".photos-";

    private readonly Func<string?> _resolveFfmpeg;
    private readonly FfmpegRunner _run;
    private readonly Func<BrandOutro?, FFmpegVideoStitchService> _stitcherFactory;

    /// <summary>앱 기본 — 기본 ffmpeg 조회·실행기 + ♻ 컷 캐시(<see cref="PhotoStoryCutCache.DefaultDir"/>).</summary>
    public PhotoStoryService() : this(null, null, null) => CutCacheDir = PhotoStoryCutCache.DefaultDir();

    /// <summary>♻ 컷 캐시 폴더 — null = 캐시 끔(주입 생성자 기본). 앱 기본 생성자는 로컬 앱 데이터 아래 폴더를 쓴다.</summary>
    public string? CutCacheDir { get; init; }

    /// <summary>
    /// ♻ 46차 — 2패스 라우드니스 1차 측정 캐시(서비스 수명 · 메모리). 컷 캐시가 켜진 렌더(<see cref="CutCacheDir"/> 지정)에서 스티처에 넣어 재렌더끼리 공유 —
    /// 같은 입력 내용 · 측정 인자 = 측정 생략, 같은 효과음 배치 = 직전 감쇠량 힌트로 감쇠 0 · 힌트를 병렬 1회씩만 잰다.
    /// </summary>
    public LoudnessMeasureCache LoudnessMeasureCache { get; } = new();

    /// <summary>컷 동시 렌더 상한 재지정 — 0 이하 = <see cref="CutRenderConcurrency(bool)"/>(기본). 벤치·저사양 조정용.</summary>
    public int CutRenderLimit { get; init; }

    /// <summary>
    /// 🧯 29차 부하 표본기(<see cref="RenderLoadGovernor"/>) — 렌더 시작 시 1회(CPU · 빈 메모리 · 53차 커밋 여유 → 컷 동시 실행 상한 조절) + 새 컷을 띄우기 직전(빈 메모리 · 커밋 여유 → 대기).
    /// null = 기본 실행기일 때만 <see cref="RenderLoadGovernor.Sample"/>(주입 실행기 = 가드 끔 · 종전 동작). <see cref="CutRenderLimit"/> 를 고정하면 건너뛴다.
    /// </summary>
    public Func<RenderLoadSample>? LoadSampler { get; init; }

    /// <summary>
    /// 🧯 54차 — 새 컷 진입 대기 확인 간격(기본 <see cref="RenderLoadGovernor.MemoryHoldPoll"/> 200 ms · 0 이하 = 기본). 대기 횟수 경계(빈 메모리 15초 탈출 · 커밋 여유 무기한)를
    /// 테스트가 짧은 시간에 재현할 때만 줄인다 — 경계 판정은 횟수(<see cref="RenderLoadGovernor.HoldContinues"/>)라 간격과 무관.
    /// </summary>
    public TimeSpan LoadHoldPoll { get; init; }

    /// <summary>
    /// 🧠 2.5D 이중 레이어 깊이 마스크 공급자 — 기본 <see cref="SidecarDepthMapProvider"/>(사진 옆 <c>*.depth.png</c> → 32차 깊이 맵 캐시 <see cref="DepthSidecarStore"/> · 둘 다 없으면 타원).
    /// ONNX 깊이 모델 구현을 여기에 꽂으면 피사체 윤곽 마스크로 업그레이드된다. null = 항상 타원.
    /// </summary>
    public IDepthMaskProvider? DepthMaskProvider { get; init; } = SidecarDepthMapProvider.Instance;

    /// <summary>
    /// 깊이 맵 조회 — 공급자 예외·취소 격리(실패 = null → 타원 폴백). <paramref name="diag"/> 가 있으면(본 렌더) 타원 대체 사유를 집계하고 진단 로그를 남긴다 ·
    /// null(렌더 전 캐시 예측)이면 판정만 같게 하고 로그는 남기지 않는다(편집마다 같은 경고가 쌓이지 않게).
    /// </summary>
    private async Task<string?> SafeDepthMapAsync(string ffmpeg, string imagePath, string workDir, CancellationToken ct, DepthMaskDiagnostics? diag = null)
    {
        var provider = DepthMaskProvider;
        if (provider is null) return null;
        try
        {
            var path = await provider.TryGetDepthMapAsync(ffmpeg, imagePath, workDir, ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
            // 🛡 헤더 사전 검사 — 손상 · 미지원(APNG · CMYK · 12비트) · 비정상 크기 깊이 맵은 ffmpeg 에 넘기지 않고 타원 폴백(컷 렌더 실패 → 렌더 전체 실패 방지)
            if (!DepthMapInspector.TryInspect(path, out _))
            {
                if (diag is not null)
                {
                    diag.Record(DepthMaskFallbackReason.HeaderRejected);
                    Program.Log("PhotoStory.DepthMask", new InvalidDataException("깊이 맵 거부(헤더 검사 실패) — 타원 폴백: " + Path.GetFileName(path)));
                }
                return null;
            }
            // 🛡 실패 기억 — 이 프로세스 또는 컷 캐시 폴더의 영구 표지(앱을 다시 켜도 예측 = 실제: 실패할 깊이 컷 대신 곧바로 타원 키)
            if (PhotoStoryCutCache.ContentFingerprint(path) is { } dfp && IsKnownBadDepthMap(dfp, CutCacheDir))
            {
                if (diag is not null)
                {
                    diag.Record(DepthMaskFallbackReason.KnownBadContent);
                    Program.Log("PhotoStory.DepthMask", new InvalidDataException("깊이 맵 건너뜀(실패 기억 — 이전 렌더에서 ffmpeg 디코딩 실패) — 타원 폴백: " + Path.GetFileName(path)));
                }
                return null;
            }
            return Path.GetFullPath(path);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is not OutOfMemoryException) { Program.Log("PhotoStory.DepthMask", ex); return null; }   // 공급자 예외 격리
    }

    /// <summary>🛡 ffmpeg 가 디코딩에 실패한 깊이 맵 내용 지문(프로세스 수명 · 상한 256) — 헤더는 정상이지만 본문이 손상된 파일을 매 렌더 다시 시도하지 않는다. 내용이 바뀌면 지문이 달라져 다시 시도.</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> s_badDepthMaps = new(StringComparer.Ordinal);

    /// <summary>실패 기억 영구 표지 종류(컷 캐시 폴더의 사전 분석 메모와 같은 저장소 · 같은 상한 정리).</summary>
    internal const string BadDepthKind = "baddepth";

    private static bool IsKnownBadDepthMap(string contentFingerprint, string? cacheDir)
    {
        if (s_badDepthMaps.ContainsKey(contentFingerprint)) return true;
        if (cacheDir is null || !File.Exists(PhotoStoryCutCache.AnalysisPath(cacheDir, BadDepthKind, contentFingerprint))) return false;
        if (s_badDepthMaps.Count >= 256) s_badDepthMaps.Clear();
        s_badDepthMaps[contentFingerprint] = 0;   // 디스크 표지 → 메모(다음 조회는 파일 확인 없이)
        return true;
    }

    private static void MarkBadDepthMap(string path, string? cacheDir)
    {
        if (PhotoStoryCutCache.ContentFingerprint(path) is not { } dfp) return;
        if (s_badDepthMaps.Count >= 256) s_badDepthMaps.Clear();
        s_badDepthMaps[dfp] = 0;
        if (cacheDir is not null) PhotoStoryCutCache.StoreAnalysis(cacheDir, BadDepthKind, dfp, (byte)1);   // 실패 격리(보관 실패 = 프로세스 메모만)
    }

    /// <summary>🧪 앱 재시작 재현용 — 이 내용의 프로세스 메모만 지운다(디스크 표지 유지 · 다른 내용의 기억은 건드리지 않음).</summary>
    internal static bool ForgetBadDepthMapInProcess(string path)
        => PhotoStoryCutCache.ContentFingerprint(path) is { } dfp && s_badDepthMaps.TryRemove(dfp, out _);

    // ♻ 캐시가 켜져 있을 때만 쓰는 분석 결과 메모(소스 지문 → 피사체 좌표 / 색조 통계) — 자막·BGM만 바꾼 재렌더링에서 분석 ffmpeg 호출도 건너뛴다.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, SubjectFocalPoint> _focalMemo = new(StringComparer.Ordinal);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, SceneToneStats> _toneMemo = new(StringComparer.Ordinal);
    private const int MaxMemoEntries = 512;

    /// <summary>
    /// 스틸/영상 컷 동시 렌더 상한 — 본 렌더 <c>Math.Clamp(코어/2, 2, 8)</c> ∧ 물리 메모리 <see cref="CutRenderMemoryPerSlotBytes"/> 당 1 · ⚡ 프리뷰 <c>Math.Clamp(코어/2, 2, 8)</c>.
    /// </summary>
    public static int CutRenderConcurrency(bool fastPreview)
        => CutRenderConcurrency(fastPreview, Environment.ProcessorCount, GC.GetGCMemoryInfo().TotalAvailableMemoryBytes);

    /// <summary>본 렌더 컷 1개 동시 실행에 잡는 메모리 예산 — 실측 1080p 출력 컷 ffmpeg 최대 RSS ≈0.7GB(여유 포함 2GB → 16GB PC 상한 8 · 8GB PC 4).</summary>
    public const long CutRenderMemoryPerSlotBytes = 2L * 1024 * 1024 * 1024;

    /// <summary><see cref="CutRenderConcurrency(bool)"/> 의 순수 계산 — 코어 수 · 물리 메모리(0 이하 = 모름 → 메모리 상한 없음).</summary>
    public static int CutRenderConcurrency(bool fastPreview, int processorCount, long totalMemoryBytes)
    {
        var c = Math.Clamp(processorCount / 2, 2, fastPreview ? MaxParallelPreviewStills : MaxParallelStills);
        if (!fastPreview && totalMemoryBytes > 0) c = Math.Min(c, (int)Math.Max(2, totalMemoryBytes / CutRenderMemoryPerSlotBytes));
        return c;
    }

    /// <param name="resolveFfmpeg">ffmpeg 경로 조회. null = <see cref="FfmpegLocator"/>.</param>
    /// <param name="runner">ffmpeg 실행기. null = <see cref="ProcessRunner"/>.</param>
    /// <param name="stitcherFactory">합본 서비스 생성(아웃트로 설정 주입). null = 같은 ffmpeg 조회·실행기를 쓰는 기본 합본 서비스.</param>
    public PhotoStoryService(Func<string?>? resolveFfmpeg, FfmpegRunner? runner, Func<BrandOutro?, FFmpegVideoStitchService>? stitcherFactory)
    {
        _resolveFfmpeg = resolveFfmpeg ?? (static () => FfmpegLocator.Locate().Path);
        _defaultRunner = runner is null;
        _run = runner ?? DefaultRunAsync;
        _stitcherFactory = stitcherFactory ?? (outro => new FFmpegVideoStitchService(resolveFfmpeg, runner) { BrandOutroProvider = () => outro });
        PrewarmClipProbes = runner is null;
        PrerenderAtmosphereLayers = runner is null;
        VideoEdgeDissolve = runner is null;
    }

    /// <summary>
    /// 🌫 대기 레이어 1회 선렌더(<see cref="PhotoStoryAtmosphereLayers"/>) — 컷마다 같은 geq 대기 레이어를 다시 계산하지 않고 렌더당 1번 무손실로 만들어 컷이 읽는다(출력 프레임 동일 · 컷 CPU −35~40%).
    /// 기본 = 기본 실행기일 때만(주입 실행기 테스트의 실행 횟수 · 인자 유지). 실패 = 컷별 인라인 geq 폴백.
    /// </summary>
    public bool PrerenderAtmosphereLayers { get; init; }

    private readonly bool _defaultRunner;

    /// <summary>
    /// ⚡ 컷 렌더가 끝난 클립마다 🗂 <see cref="MediaProbeCache"/> 통합 프로브를 바로 띄워 남은 컷 렌더와 겹친다 — 합본 단계의 컷별 순차 ffprobe(실측 8컷 ≈0.6~1초)가 캐시 적중이 된다.
    /// 기본 = 기본 실행기일 때만(주입 실행기는 합본 프로브도 꺼져 있어 의미 없음 · 테스트 프로세스 0회 유지).
    /// </summary>
    public bool PrewarmClipProbes { get; init; }

    /// <summary>
    /// 🎬 31차 — 사진 ↔ 영상(Wan) 컷 경계 디졸브 패스(<see cref="PhotoStoryComposer.BuildVideoEdgeDissolveArgs"/> · 프레임 수 불변). 컷 렌더가 모두 끝난 뒤 영상 컷 클립만 다시 쓴다
    /// (사진 컷 · 컷 캐시 · burn_/bgma_/아웃트로 캐시는 그대로). 실패 = 디졸브 없는 원래 클립 유지(부분 구제).
    /// 기본 = 기본 실행기일 때만(주입 실행기 테스트의 실행 횟수 · 인자 유지).
    /// </summary>
    public bool VideoEdgeDissolve { get; init; }

    /// <summary>🔗 31차 — 피사체 + 색조 분석을 사진당 ffmpeg 1회로 합친다(<see cref="PhotoStoryJointAnalyzer"/> · 기본 ON · 기본 분석기 둘이 모두 쓰일 때만). false = 종전(분석기별 ffmpeg).</summary>
    public bool JointPhotoAnalysis { get; init; } = true;

    /// <summary>
    /// 🔗 32차 — 공동 분석기 주입(ffmpeg 경로 · 사진 · 작업 폴더). 설정하면 주입 실행기(E2E 벤치 · 테스트)에서도 공동 분석 경로를 탄다
    /// (<see cref="FocalAnalyzer"/>/<see cref="ToneAnalyzer"/> 를 주입하면 종전 개별 경로가 우선). null = 기본 실행기일 때만 <see cref="PhotoStoryJointAnalyzer.AnalyzeFileAsync"/>.
    /// </summary>
    public Func<string, string, string, CancellationToken, Task<PhotoStoryJointResult>>? JointAnalyzer { get; init; }

    /// <summary>🔗 32차 — 마지막 본 렌더에서 실제로 띄운 공동 분석 횟수(사진 수 이하 · 공동 경로를 안 탔으면 0) — 벤치 · 실측 보고용.</summary>
    public int LastJointAnalysisRuns => Volatile.Read(ref _lastJointRuns);
    private int _lastJointRuns;

    /// <summary>
    /// ⚡ 중간 컷 경량 인코딩(기본 ON) — 자막 번인이 걸려 합본이 어차피 1회 재인코딩될 때만 컷을 <see cref="PhotoStoryRenderProfile.AsIntermediate"/>
    /// (<c>ultrafast · crf 16 · tune fastdecode</c>)로 저장한다. 자막이 없으면 컷이 그대로 납품본에 복사되므로 종전 <c>veryfast crf 17</c> 유지. ⚡ 프리뷰는 무관.
    /// </summary>
    public bool IntermediateCutEncoding { get; init; } = true;

    /// <summary>
    /// 🎞 그레인 번인 패스 이동(기본 ON) — <see cref="IntermediateCutEncoding"/> 이 걸린 합본(자막 번인)에서만 필름 그레인을 컷 대신 자막 번인 패스(자막 아래)에 건다.
    /// 실측(8컷 · 자막 · NVENC · 3회 교차): 컷 합계 163MB → 68MB · 전체 13.85초 → 11.81초 · SSIM 0.9705 → 0.9701 · PSNR 44.67 → 44.70. false = 종전(컷에 그레인).
    /// </summary>
    public bool GrainAtBurnPass { get; init; } = true;

    /// <summary>🎯 사진 피사체 중심 분석기(ffmpeg 경로 · 사진 · 작업 폴더). null = 기본 실행기일 때만 <see cref="ImageFocalPointAnalyzer.AnalyzeFileAsync"/>(주입 실행기는 분석 생략 = 정중앙).</summary>
    public Func<string, string, string, CancellationToken, Task<SubjectFocalPoint?>>? FocalAnalyzer { get; init; }

    /// <summary>🥁 BGM 비트 분석기(ffmpeg 경로 · 음원). null = 기본 실행기일 때만 <see cref="AudioBeatDetector.AnalyzeFileAsync"/>.</summary>
    public Func<string, string, CancellationToken, Task<BeatAnalysis?>>? BeatAnalyzer { get; init; }

    /// <summary>🎨 컷 색조 분석기(ffmpeg 경로 · 미디어 · 작업 폴더). null = 기본 실행기일 때만 <see cref="SceneColorHarmonizer.AnalyzeFileAsync"/>(주입 실행기는 분석 생략 = 보정 없음).</summary>
    public Func<string, string, string, CancellationToken, Task<SceneToneStats?>>? ToneAnalyzer { get; init; }

    /// <summary>🎙 영상 컷 오디오 음량 측정기(ffmpeg 경로 · 영상 · 측정 길이 초). null = 기본 실행기일 때만 <see cref="ClipAudioAnalyzer.AnalyzeFileAsync"/>(주입 실행기는 무음 취급).</summary>
    public Func<string, string, double, CancellationToken, Task<ClipAudioLevel?>>? AudioLevelProber { get; init; }

    /// <summary>🛡 완성 파일 실측기(ffmpeg 경로 · 완성 파일). null = 기본 실행기일 때만 <see cref="PhotoStoryDeliveryGate.ProbeFileAsync"/>(주입 실행기는 요청/적용 대조만).</summary>
    public Func<string, string, CancellationToken, Task<PhotoStoryDeliveryProbe?>>? DeliveryProber { get; init; }

    /// <summary>🎬 영상 카드 소스 규격 실측기(ffmpeg 경로 · 영상). null = 기본 실행기일 때만 <see cref="MediaProbeCache"/> 통합 프로브(주입 실행기는 해상도 불명 = cas 0.35).</summary>
    public Func<string, string, CancellationToken, Task<StitchProbe?>>? VideoSourceProber { get; init; }

    /// <summary>사전 분석(색조 · 오디오 음량) 동시 실행 상한 — 프레임 1장 디코딩이라 가볍다.</summary>
    public const int MaxParallelAnalysis = 8;

    public bool IsFfmpegAvailable => SafeResolve() is not null;

    /// <summary>
    /// 사전 분석 패스 — 컷별 색조 통계(🎨 색감 통일용 · 전체 컷의 기준 톤이 필요해 렌더 전에 한꺼번에) + 영상 컷 오디오 음량(🎙 원본 오디오 보존 판별).
    /// 분석 실패는 그 컷만 '보정 없음 / 무음 취급'(렌더는 계속). 취소만 전파.
    /// </summary>
    private async Task AnalyzeScenesAsync(IReadOnlyList<PhotoStoryCard> cards, string ffmpeg, string workDir, SceneToneStats?[] tones, bool[] audible,
                                          Func<string, string, string, CancellationToken, Task<SceneToneStats?>>? toneAnalyzer,
                                          Func<string, string, double, CancellationToken, Task<ClipAudioLevel?>>? audioProber, CancellationToken ct)
    {
        var n = cards.Count;
        var next = -1;
        async Task WorkerAsync()
        {
            while (true)
            {
                var i = Interlocked.Increment(ref next);
                if (i >= n || ct.IsCancellationRequested) return;
                try
                {
                    var media = Path.GetFullPath(cards[i].ImagePath);
                    if (toneAnalyzer is not null) tones[i] = await toneAnalyzer(ffmpeg, media, workDir, ct).ConfigureAwait(false);
                    if (audioProber is not null && cards[i].IsVideo)
                        audible[i] = (await audioProber(ffmpeg, media, PhotoStoryComposer.ClampDuration(cards[i].DurationSec), ct).ConfigureAwait(false))?.IsAudible == true;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
                catch (Exception ex) when (ex is not OutOfMemoryException) { Program.Log("PhotoStory.Analyze", ex); }   // 분석기 예외 격리 — 이 컷만 생략
            }
        }
        var workers = new Task[Math.Clamp(Math.Min(n, Environment.ProcessorCount / 2), 1, MaxParallelAnalysis)];
        for (var k = 0; k < workers.Length; k++) workers[k] = WorkerAsync();
        await Task.WhenAll(workers).ConfigureAwait(false);
    }

    /// <summary>
    /// 🧯 이번 실행이 만든 미완성 산출물 정리 — 합본·마스터링 도중 취소/실패하면 BGM·자막·아웃트로가 빠진 반제품이 최종 파일명으로 남는다.
    /// 그대로 두면 납품 파일로 오인되므로 지운다. 이번 실행 시작 '이후'에 쓰인 파일만 지운다(같은 경로의 이전 완성본이 아직 그대로면 보존).
    /// </summary>
    internal static void DeletePartialOutput(string fullOutputPath, DateTime startedUtc)
    {
        DeleteIfWrittenSince(fullOutputPath, startedUtc);
        try { DeleteIfWrittenSince(Export.SubtitleGeneratorService.SrtPathFor(fullOutputPath), startedUtc); }
        catch (ArgumentException) { }
    }

    private static void DeleteIfWrittenSince(string path, DateTime startedUtc)
    {
        try
        {
            var fi = new FileInfo(path);
            if (fi.Exists && fi.LastWriteTimeUtc >= startedUtc) fi.Delete();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException) { }
    }

    /// <summary>
    /// 🥁 BGM 파일의 비트 분석 — FFmpeg 부재 · 분석기 없음(주입 실행기) · 실패는 null(호출자는 고정 리듬 폴백). 취소만 전파.
    /// </summary>
    public async Task<BeatAnalysis?> AnalyzeBeatsAsync(string? audioPath, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(audioPath)) return null;
        var analyzer = BeatAnalyzer ?? (_defaultRunner ? static (ff, path, c) => AudioBeatDetector.AnalyzeFileAsync(ff, path, null, c) : null);
        var ffmpeg = analyzer is null ? null : SafeResolve();
        if (analyzer is null || ffmpeg is null) return null;
        try { return await analyzer(ffmpeg, audioPath, ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is not OutOfMemoryException) { Program.Log("PhotoStory.Beats", ex); return null; }   // 분석기 예외 격리
    }

    private static void Remember<T>(System.Collections.Concurrent.ConcurrentDictionary<string, T> memo, string key, T value)
    {
        if (memo.Count >= MaxMemoEntries) memo.Clear();
        memo[key] = value;
    }

    /// <summary>
    /// ♻ 재저장 별칭 키 — 같은 경로 + 같은 내용(SHA-256). 같은 바이트로 다시 저장해 수정 시각만 바뀐 소스는 소스 지문이 달라져도 분석 결과를 그대로 쓴다
    /// (색조 보정값이 그대로 → 다른 컷 캐시 적중 유지 · 렌더 전 예측 = 실제). 경로를 포함해 내용이 같은 다른 사진끼리는 공유하지 않는다. 해시 불가 = null.
    /// </summary>
    internal static string? ResaveAlias(string media)
        => PhotoStoryCutCache.ContentFingerprint(media) is { } cfp ? "resave|" + Path.GetFullPath(media).ToUpperInvariant() + "|" + cfp : null;

    /// <summary>분석 메모 조회(메모 → 디스크 → 재저장 별칭) — 별칭으로 찾으면 새 지문으로도 옮겨 적는다.</summary>
    private static bool TryRecallAnalysis<T>(System.Collections.Concurrent.ConcurrentDictionary<string, T> memo, string cacheDir, string kind, string fp, string media, out T value) where T : struct
    {
        if (memo.TryGetValue(fp, out value)) return true;
        // 🔎 영구 메모(컷 캐시 폴더) — 앱 재시작 뒤 캐시 적중 재렌더도 분석 ffmpeg 생략
        if (PhotoStoryCutCache.TryReadAnalysis(cacheDir, kind, fp, out value)) { Remember(memo, fp, value); return true; }
        if (ResaveAlias(media) is { } alias && PhotoStoryCutCache.TryReadAnalysis(cacheDir, kind, alias, out value))
        {
            Remember(memo, fp, value);
            PhotoStoryCutCache.StoreAnalysis(cacheDir, kind, fp, value);
            return true;
        }
        value = default;
        return false;
    }

    /// <summary>분석 메모 보관 — 소스 지문 + 재저장 별칭.</summary>
    private static void PersistAnalysis<T>(System.Collections.Concurrent.ConcurrentDictionary<string, T> memo, string cacheDir, string kind, string fp, string media, T value) where T : struct
    {
        Remember(memo, fp, value);
        PhotoStoryCutCache.StoreAnalysis(cacheDir, kind, fp, value);
        if (ResaveAlias(media) is { } alias) PhotoStoryCutCache.StoreAnalysis(cacheDir, kind, alias, value);
    }

    /// <summary>♻ 캐시가 켜져 있으면 피사체 분석을 소스 지문으로 메모(파일이 바뀌면 지문이 달라져 다시 분석 · 같은 바이트 재저장 = 별칭으로 재사용).</summary>
    private Func<string, string, string, CancellationToken, Task<SubjectFocalPoint?>>? MemoFocal(Func<string, string, string, CancellationToken, Task<SubjectFocalPoint?>>? analyzer)
    {
        if (analyzer is null || CutCacheDir is not { } cacheDir) return analyzer;
        return async (ff, media, dir, c) =>
        {
            var fp = PhotoStoryCutCache.SourceFingerprint(media);
            if (fp is null) return await analyzer(ff, media, dir, c).ConfigureAwait(false);
            if (TryRecallAnalysis(_focalMemo, cacheDir, "focal", fp, media, out var known)) return known;
            // 🔁 같은 사진이 여러 컷에 있으면(또는 동시 호출) 분석 ffmpeg 를 1번만 — 나머지는 진행 중 결과를 기다린다
            return await SingleFlightAsync(_focalInflight, fp, async () =>
            {
                var r = await analyzer(ff, media, dir, c).ConfigureAwait(false);
                if (r is { } v) PersistAnalysis(_focalMemo, cacheDir, "focal", fp, media, v);
                return r;
            }).ConfigureAwait(false);
        };
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Task<SubjectFocalPoint?>> _focalInflight = new(StringComparer.Ordinal);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Task<SceneToneStats?>> _toneInflight = new(StringComparer.Ordinal);

    /// <summary>
    /// 🔁 키별 단일 실행 — 같은 키가 진행 중이면 그 결과를 기다리고, 아니면 <paramref name="body"/> 를 실행해 결과를 공유한다.
    /// 소유자 실패·취소 = 소유자에게만 전파, 대기자는 null(호출자 폴백: 정중앙 / 보정 없음) — 관찰되지 않은 예외를 남기지 않는다.
    /// </summary>
    internal static async Task<T?> SingleFlightAsync<T>(System.Collections.Concurrent.ConcurrentDictionary<string, Task<T?>> inflight, string key, Func<Task<T?>> body) where T : struct
    {
        var tcs = new TaskCompletionSource<T?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var running = inflight.GetOrAdd(key, tcs.Task);
        if (!ReferenceEquals(running, tcs.Task)) return await running.ConfigureAwait(false);
        try
        {
            var r = await body().ConfigureAwait(false);
            tcs.TrySetResult(r);
            return r;
        }
        catch
        {
            tcs.TrySetResult(null);
            throw;
        }
        finally { inflight.TryRemove(new KeyValuePair<string, Task<T?>>(key, tcs.Task)); }
    }

    /// <summary>♻ 캐시가 켜져 있으면 색조 분석을 소스 지문으로 메모.</summary>
    private Func<string, string, string, CancellationToken, Task<SceneToneStats?>>? MemoTone(Func<string, string, string, CancellationToken, Task<SceneToneStats?>>? analyzer)
    {
        if (analyzer is null || CutCacheDir is not { } cacheDir) return analyzer;
        return async (ff, media, dir, c) =>
        {
            var fp = PhotoStoryCutCache.SourceFingerprint(media);
            if (fp is null) return await analyzer(ff, media, dir, c).ConfigureAwait(false);
            if (TryRecallAnalysis(_toneMemo, cacheDir, "tone", fp, media, out var known)) return known;
            return await SingleFlightAsync(_toneInflight, fp, async () =>
            {
                var r = await analyzer(ff, media, dir, c).ConfigureAwait(false);
                if (r is { } v) PersistAnalysis(_toneMemo, cacheDir, "tone", fp, media, v);
                return r;
            }).ConfigureAwait(false);
        };
    }

    private async Task<SubjectFocalPoint> SafeFocalAsync(Func<string, string, string, CancellationToken, Task<SubjectFocalPoint?>>? analyzer, string ffmpeg, string imagePath, string workDir, CancellationToken ct)
    {
        if (analyzer is null) return SubjectFocalPoint.Center;
        try { return await analyzer(ffmpeg, imagePath, workDir, ct).ConfigureAwait(false) ?? SubjectFocalPoint.Center; }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is not OutOfMemoryException) { Program.Log("PhotoStory.Focal", ex); return SubjectFocalPoint.Center; }   // 분석 실패 = 정중앙
    }

    private static async Task<bool> SafeLowResVideoAsync(Func<string, string, CancellationToken, Task<StitchProbe?>>? prober, PhotoStoryCard card, string ffmpeg, string media, CancellationToken ct)
    {
        if (prober is null) return false;
        try
        {
            var p = await prober(ffmpeg, media, ct).ConfigureAwait(false);
            return p is not null && PhotoStoryComposer.IsLowResAiVideoCard(card, p.Width, p.Height);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is not OutOfMemoryException) { Program.Log("PhotoStory.VideoProbe", ex); return false; }   // 실측 실패 = 기본 cas 0.35
    }

    /// <summary>컷 1개 렌더 계획 — 인자(null = 조립 실패) · 실제 쓴 깊이 맵 · 피사체 추적 여부 · 📐 깊이 맵을 원본 비율로 보정했는지.</summary>
    private readonly record struct CutPlan(string[]? Args, string? DepthMap, bool FocalTracked, bool DepthAspectNormalized = false);

    /// <summary>🎬 룩 + ⚡ 컷 프로파일 — 자막 번인이 있으면 중간 컷은 속도 우선 인코딩 · 그레인은 번인 패스로(렌더와 예측이 같은 값을 쓰게 한 곳에서 계산).</summary>
    private (PhotoStoryLook Look, PhotoStoryRenderProfile CutProfile) CutSettings(PhotoStoryProject project, PhotoStoryRenderProfile profile)
    {
        var look = PhotoStoryLook.From(project);
        var intermediateCuts = IntermediateCutEncoding && PhotoStoryComposer.HasAnyCaption(project.Cards ?? new());
        var cutProfile = intermediateCuts ? profile.AsIntermediate() : profile;
        // 🎞 컷이 납품본에 복사되지 않고 번인 패스에서 전부 재인코딩될 때만 그레인을 그 패스로 미룬다(자막 없음 = 컷 그대로 납품 → 컷에 그레인 유지)
        if (intermediateCuts && GrainAtBurnPass) look = look with { GrainAtMaster = true };
        return (look, cutProfile);
    }

    /// <summary>컷 인자 조립(렌더 · 캐시 예측 공용) — 분석 결과는 주입 함수로 받는다(렌더 = 실제 분석 · 예측 = 캐시 엿보기).</summary>
    private static async Task<CutPlan> BuildCutPlanAsync(PhotoStoryProject project, IReadOnlyList<PhotoStoryCard> cards, int i, string media, int w, int h,
                                                         PhotoStoryRenderProfile profile, PhotoStoryRenderProfile cutProfile, PhotoStoryLook look, string? toneFilter, string clipPath,
                                                         Func<string, Task<SubjectFocalPoint>> focalAsync, Func<string, Task<string?>> depthAsync, Func<string, Task<bool>> lowResAsync)
    {
        if (cards[i].IsVideo)
        {
            var lowRes = !profile.FastPreview && await lowResAsync(media).ConfigureAwait(false);
            return new CutPlan(PhotoStoryComposer.BuildVideoClipArgs(media, cards[i].DurationSec, w, h, project.CinematicGrade, clipPath, cutProfile, project.FillFrame, toneFilter, lowRes, look), null, false);
        }
        var focal = await focalAsync(media).ConfigureAwait(false);
        var tracked = focal.Confidence > 0 && focal.Aspect > 0 && !focal.IsCenter;
        var motionKey = PhotoStoryComposer.InCutMotionKey(cards, i);
        var depthMap = look.DualLayer && MotionFilterCompiler.IsDualLayerKey(motionKey) ? await depthAsync(media).ConfigureAwait(false) : null;
        var ease = PhotoStoryComposer.CutEaseFor(cards, i, project.BoundaryEasing);   // 🎚 31차 — 경계 속도를 잇는 가감속(예측과 같은 계산)
        var portrait = PhotoStoryComposer.PortraitFitScaleFor(project, focal, w, h);   // 📐 49차 — 세로 사진 띠 배율(가로 사진 · 비율 불명 = 1 → 종전 인자 · 캐시 키 유지)
        var args = PhotoStoryComposer.BuildStillClipArgs(media, motionKey, cards[i].DurationSec, w, h, project.CinematicGrade, clipPath, cutProfile, project.FillFrame, focal, toneFilter, look, depthMap, ease, portrait);
        var normalized = depthMap is not null && args is not null && DepthMaskChain.AspectNormalizeSize(depthMap, media) is not null;   // 📐 체인 조립과 같은 판정(진단용)
        return new CutPlan(args, depthMap, tracked, normalized);
    }

    /// <summary>♻ 컷 캐시 키 — 소스 지문 + (깊이 맵을 쓴 컷이면) 깊이 맵 내용 해시 + 렌더 인자. 지문을 못 구하면 null(캐시 안 함).</summary>
    public static string? CutCacheKey(string media, string? depthMap, IReadOnlyList<string> args, string clipPath)
    {
        if (PhotoStoryCutCache.SourceFingerprint(media) is not { } fp) return null;
        // 🎬 31차 — Wan 슬롯 파일(slotNN_vK.mp4)은 경로 · 수정 시각 대신 슬롯 · 버전 표지 + 내용 해시로 키를 만든다: 버전이 다르면 내용이 같아도 다른 키,
        //    같은 버전을 다른 내용으로 덮어쓰면 다른 키, 같은 내용을 다시 저장(시각만 바뀜)하면 같은 키(불필요한 재렌더 없음). 해시 불가(없음 · 64MB 초과) = 캐시 안 함
        if (WanCutSlotGuard.CacheTag(media) is { } slotTag)
        {
            if (PhotoStoryCutCache.ContentFingerprint(media) is not { } sfp) return null;
            fp = slotTag + "|" + sfp;
        }
        if (depthMap is null) return PhotoStoryCutCache.ComputeKey(fp, args, media, clipPath);
        if (PhotoStoryCutCache.ContentFingerprint(depthMap) is not { } dfp) return null;
        // 🧠 35차 — 깊이 출처: 모델 칸이면 출처 표지를 키에 싣는다(휴리스틱 · 사이드카는 종전 키 그대로 = 기존 캐시 유지). 모델을 바꾸면 깊이 맵 내용 해시가 달라져 그 컷만 다시 렌더된다
        var src = DepthSidecarStore.SourceOf(depthMap) == DepthMapSource.Model ? "|src:" + DepthSidecarStore.SourceTag(DepthMapSource.Model) : "";
        return PhotoStoryCutCache.ComputeKey(fp + "|depth:" + dfp + src, args, media, clipPath);
    }

    /// <summary>
    /// ♻ 렌더 전 컷 캐시 예측 — 렌더와 같은 조립기로 컷별 키를 계산해 캐시 항목이 있는지 센다. ffmpeg 를 돌리지 않는다:
    /// 🎯 피사체 · 🎨 색조 분석은 메모/디스크 캐시만 엿보고(없으면 그 컷 = 재렌더 예상 · 색조는 전체 컷 기준이라 2컷 이상 없으면 전부 · 1컷만 없으면 그 값과 무관하게 보정이 확정되는 컷만 적중 후보 —
    /// <see cref="SceneColorHarmonizer.HarmonizeWithOneUnknown"/>),
    /// 🎬 영상 컷 해상도는 공유 프로브 캐시(<see cref="MediaProbeCache"/> — 렌더와 같은 항목을 미리 채우는 선예열 · 중복 실행 없음),
    /// 🧠 깊이 맵은 사이드카 · 타원 공급자만 조회(외부 모델 공급자 = 무거울 수 있어 그 컷은 재렌더 예상).
    /// </summary>
    public async Task<PhotoStoryCachePlan> PredictCutCacheAsync(PhotoStoryProject project, PhotoStoryRenderProfile profile, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(profile);
        var cards = project.Cards ?? new();
        var n = cards.Count;
        var cacheDir = CutCacheDir;
        if (n == 0 || cacheDir is null || PhotoStoryComposer.Validate(cards) is not null) return new PhotoStoryCachePlan(n, 0, n, cacheDir is not null, 0);
        var ffmpeg = SafeResolve() ?? "ffmpeg";
        var (w, h) = profile.Size(project.Vertical);
        var (look, cutProfile) = CutSettings(project, profile);

        // 🎨 색조 — 렌더와 같은 조건에서만 분석기가 있다 · 2컷 이상 캐시에 없으면 전체 보정값이 달라질 수 있어 전부 재렌더 예상
        var toneOn = project.AutoColorHarmonize && n >= 2 && (ToneAnalyzer is not null || JointAnalyzer is not null || _defaultRunner);
        var tones = new SceneToneStats?[n];
        var toneMissing = 0;
        var missingAt = -1;
        for (var i = 0; i < n && toneOn && toneMissing < 2; i++)
            if (!TryPeekTone(cards[i].ImagePath, out tones[i])) { toneMissing++; missingAt = i; }
        if (toneMissing >= 2) return new PhotoStoryCachePlan(n, 0, n, true, 0);
        // 🔮 13차 — 1컷만 모르면(내용이 바뀐 소스) 그 값과 무관하게 보정 필터가 확정되는 컷만 키를 계산 · 나머지(그 컷 포함)는 재렌더로 센다(과대 예측 없음)
        bool[]? toneDetermined = null;
        string?[] toneFilters;
        if (toneMissing == 1)
        {
            toneDetermined = new bool[n];
            toneFilters = SceneColorHarmonizer.HarmonizeWithOneUnknown(tones, missingAt, toneDetermined);
        }
        else toneFilters = SceneColorHarmonizer.Harmonize(tones);

        var focalOn = project.SubjectFraming && (FocalAnalyzer is not null || JointAnalyzer is not null || _defaultRunner);
        var hasVideo = false;
        for (var i = 0; i < n && !hasVideo; i++) hasVideo = cards[i].IsVideo;
        var videoProber = !hasVideo ? null
            : VideoSourceProber ?? (_defaultRunner ? static async (ff, media, c) => (await MediaProbeCache.Shared.GetAsync(ff, media, c).ConfigureAwait(false))?.Probe : null);
        var depthPeek = DepthMaskProvider is null or SidecarDepthMapProvider or EllipseDepthMaskProvider;
        var clip = Path.Combine(Path.GetTempPath(), "pfs-predict", "photo_00.mp4");   // 출력 경로 자리는 키에서 <out> 표지로 바뀐다

        int hits = 0, unknown = 0;
        for (var i = 0; i < n; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (toneDetermined is not null && !toneDetermined[i]) continue;   // 색조 미확정 컷 = 재렌더(종전 보수 규칙 · Unknown 미집계)
            var media = Path.GetFullPath(cards[i].ImagePath);
            var focalMiss = false;
            var depthMiss = false;
            var plan = await BuildCutPlanAsync(project, cards, i, media, w, h, profile, cutProfile, look, toneFilters[i], clip,
                m =>
                {
                    if (!focalOn) return Task.FromResult(SubjectFocalPoint.Center);
                    if (TryPeekFocal(m, out var f)) return Task.FromResult(f ?? SubjectFocalPoint.Center);
                    focalMiss = true;
                    return Task.FromResult(SubjectFocalPoint.Center);
                },
                async m =>
                {
                    if (!depthPeek) { depthMiss = true; return null; }
                    return await SafeDepthMapAsync(ffmpeg, m, Path.GetTempPath(), ct).ConfigureAwait(false);
                },
                m => SafeLowResVideoAsync(videoProber, cards[i], ffmpeg, m, ct)).ConfigureAwait(false);
            if (focalMiss || depthMiss) { unknown++; continue; }
            if (plan.Args is not null && CutCacheKey(media, plan.DepthMap, plan.Args, clip) is { } key && File.Exists(PhotoStoryCutCache.EntryPath(cacheDir, key))) hits++;
        }
        return new PhotoStoryCachePlan(n, hits, n - hits, true, unknown);
    }

    /// <summary>🎯 피사체 분석 캐시 엿보기(메모 → 디스크) — 있으면 true(값 null = 분석기가 결과 없음을 돌려준 적 없음 · 항상 값).</summary>
    private bool TryPeekFocal(string media, out SubjectFocalPoint? value)
    {
        value = null;
        if (CutCacheDir is not { } dir || PhotoStoryCutCache.SourceFingerprint(media) is not { } fp) return false;
        if (!TryRecallAnalysis(_focalMemo, dir, "focal", fp, media, out var known)) return false;   // 렌더와 같은 조회 순서(재저장 별칭 포함)
        value = known;
        return true;
    }

    private bool TryPeekTone(string imagePath, out SceneToneStats? value)
    {
        value = null;
        var media = Path.GetFullPath(imagePath);
        if (CutCacheDir is not { } dir || PhotoStoryCutCache.SourceFingerprint(media) is not { } fp) return false;
        if (!TryRecallAnalysis(_toneMemo, dir, "tone", fp, media, out var known)) return false;
        value = known;
        return true;
    }

    private string? SafeResolve()
    {
        try { return _resolveFfmpeg(); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { Program.Log("PhotoStory.Resolve", ex); return null; }
    }

    /// <summary>기본 실행기 — ⚡ <see cref="GpuEncodeRunner"/>(NVENC 감지 시 <c>h264_nvenc</c> 치환 → 실패하면 원본 libx264 인자로 재실행 · 꺼져 있으면 그대로 통과).</summary>
    private static Task<bool> DefaultRunAsync(string exe, IReadOnlyList<string> args, CancellationToken ct)
        => GpuEncodeRunner.Shared.RunAsync(exe, args, ct);

    /// <summary>🧯 부하 표본기 호출 — null · 예외 = 모름(가드가 아무것도 줄이지 않는다).</summary>
    private static RenderLoadSample SafeLoad(Func<RenderLoadSample>? sampler)
    {
        if (sampler is null) return RenderLoadSample.Unknown;
        try { return sampler(); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { Program.Log("PhotoStory.LoadSampler", ex); return RenderLoadSample.Unknown; }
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
    public Task<PhotoStoryResult> RenderAsync(PhotoStoryProject project, string outputPath, StitchBgm? bgm, TransitionSfxClip? transitionSfx,
                                              IProgress<PhotoStoryProgress>? progress = null, CancellationToken ct = default)
        => RenderWithProfileAsync(project, outputPath, bgm, transitionSfx, PhotoStoryRenderProfile.Master, progress, ct);

    /// <summary>
    /// 프로파일 지정 합성 — <see cref="PhotoStoryRenderProfile.Master"/>(1080p · 2패스 loudnorm) 또는 ⚡ <see cref="PhotoStoryRenderProfile.Preview"/>
    /// (854x480 · ultrafast · 1패스 오디오 — 박자·모션·자막 흐름 확인용). 카드가 🎬 동영상(mp4)이면 스트림 정규화 컷, 사진이면 스틸 모션 컷으로 만들어
    /// 같은 표준 규격 타임라인에 올린다.
    /// </summary>
    public async Task<PhotoStoryResult> RenderWithProfileAsync(PhotoStoryProject project, string outputPath, StitchBgm? bgm, TransitionSfxClip? transitionSfx,
                                                               PhotoStoryRenderProfile profile, IProgress<PhotoStoryProgress>? progress = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(profile);
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var startedUtc = DateTime.UtcNow.AddSeconds(-2);   // 파일 시스템 시각 해상도 여유
        var delivered = false;
        string? outputFull = null;
        var cards = project.Cards ?? new();
        var n = cards.Count;
        PhotoStoryResult Fail(string why) => new(false, null, why, n, System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalSeconds);

        if (string.IsNullOrWhiteSpace(outputPath)) return Fail("출력 경로가 비어 있습니다.");
        if (PhotoStoryComposer.Validate(cards) is { } invalid) return Fail(invalid);
        var ffmpeg = SafeResolve();
        if (ffmpeg is null) return Fail("FFmpeg 를 찾을 수 없습니다 — 환경설정에서 FFmpeg 경로를 확인하세요.");
        // 🧯 29차 — 우리 ffmpeg 를 띄우기 전에 부하 표본(다른 프로그램이 쓰는 CPU · 빈 메모리). 표본기 예외는 격리(모름 = 가드 끔)
        var loadSampler = CutRenderLimit > 0 ? null : LoadSampler ?? (_defaultRunner ? RenderLoadGovernor.Sample : null);
        var startLoad = SafeLoad(loadSampler);

        string full, workDir;
        try
        {
            outputFull = full = Path.GetFullPath(outputPath);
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

        PhotoStoryAtmosphereLayers? atmosphere = null;
        try
        {
            var (w, h) = profile.Size(project.Vertical);
            var clips = new string[n];
            for (var i = 0; i < n; i++) clips[i] = Path.Combine(workDir, "photo_" + i.ToString("00", CultureInfo.InvariantCulture) + ".mp4");
            // 🌫 대기 레이어 선렌더를 지금 시작 — 사전 분석(색감 · 피사체)과 겹쳐 컷 렌더가 시작될 때는 이미 준비돼 있다
            if (PrerenderAtmosphereLayers && PhotoStoryLook.From(project) is { Atmosphere: true } primeLook)
            {
                atmosphere = new PhotoStoryAtmosphereLayers(ffmpeg, workDir, _run, ct, CutCacheDir);   // ♻ 컷 캐시가 켜져 있으면 레이어도 영구 보관(같은 조건 재렌더 = 생성 0초)
                for (var i = 0; i < n; i++)
                    atmosphere.Prime(PhotoStoryComposer.OverlaySegment(primeLook, project.CinematicGrade, PhotoStoryComposer.ClampDuration(cards[i].DurationSec), w, h, profile));
            }
            // 🔗 31차 — 기본 분석기 둘(피사체 · 색조)이 모두 켜져 있으면 사진마다 ffmpeg 1회(디코드 1회)로 합친다(주입 분석기 · 한쪽만 켜짐 = 종전 경로)
            //    32차 — JointAnalyzer 를 주입하면 주입 실행기(E2E 벤치)에서도 같은 공동 경로
            var joint = JointPhotoAnalysis && (_defaultRunner || JointAnalyzer is not null) && FocalAnalyzer is null && ToneAnalyzer is null && project.SubjectFraming && project.AutoColorHarmonize && n >= 2
                ? new PhotoStoryJointAnalysis(JointAnalyzer) : null;
            Volatile.Write(ref _lastJointRuns, 0);
            var focalAnalyzer = MemoFocal(!project.SubjectFraming ? null
                : FocalAnalyzer ?? (joint is not null ? joint.FocalAsync
                    : _defaultRunner ? static (ff, img, dir, c) => ImageFocalPointAnalyzer.AnalyzeFileAsync(ff, img, dir, c) : null));

            // ⓪ 사전 분석 — 🎨 색감 통일(전체 컷 기준 톤) · 🎙 영상 컷 원본 오디오 유효 음량 판별
            var toneAnalyzer = MemoTone(!project.AutoColorHarmonize || n < 2 ? null
                : ToneAnalyzer ?? (joint is not null ? (ff, media, dir, c) => PhotoStoryComposer.IsSupportedVideo(media) ? SceneColorHarmonizer.AnalyzeFileAsync(ff, media, dir, c) : joint.ToneAsync(ff, media, dir, c)
                    : _defaultRunner ? static (ff, media, dir, c) => SceneColorHarmonizer.AnalyzeFileAsync(ff, media, dir, c) : null));
            var hasVideo = false;
            for (var i = 0; i < n && !hasVideo; i++) hasVideo = cards[i].IsVideo;
            var audioProber = !project.KeepVideoAudio || !hasVideo ? null
                : AudioLevelProber ?? (_defaultRunner ? static (ff, media, sec, c) => ClipAudioAnalyzer.AnalyzeFileAsync(ff, media, sec, c) : null);
            var videoProber = !hasVideo ? null
                : VideoSourceProber ?? (_defaultRunner ? static async (ff, media, c) => (await MediaProbeCache.Shared.GetAsync(ff, media, c).ConfigureAwait(false))?.Probe : null);
            var tones = new SceneToneStats?[n];
            var audible = new bool[n];
            if (toneAnalyzer is not null || audioProber is not null)
            {
                progress?.Report(new PhotoStoryProgress("색감 · 오디오 분석", 0, n));
                await AnalyzeScenesAsync(cards, ffmpeg, workDir, tones, audible, toneAnalyzer, audioProber, ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested) return Fail("취소됨");
            }
            var toneFilters = SceneColorHarmonizer.Harmonize(tones);
            var harmonized = 0;
            for (var i = 0; i < n; i++) if (toneFilters[i] is not null) harmonized++;
            var clipAudio = new List<CutSourceAudio>();
            for (var i = 0; i < n; i++) if (audible[i]) clipAudio.Add(new CutSourceAudio(i, Path.GetFullPath(cards[i].ImagePath)));

            // ① 컷별 클립 제한 병렬 렌더(SemaphoreSlim) — state[0] = 🗂 프로브 메타 재사용 컷 수 · state[1] = 첫 실패 번호(-1 = 없음) · state[2] = 완료 수 · state[3] = 피사체 추적 장수 · state[4] = ♻ 캐시 적중 수
            //    · state[5] = 🧠 깊이 맵 마스크 컷 수 · state[6] = 그중 모델 칸 깊이 맵(3레이어) 컷 수
            var (look, cutProfile) = CutSettings(project, profile);   // 🎬 순수 로컬 시네마틱 룩 + ⚡ 중간 컷 프로파일(예측과 같은 계산)
            var cutKeys = new string?[n];   // 🗂 프로브 메타를 보관할 캐시 키(새로 저장한 컷 · 메타 없던 적중 컷)
            var contentKeys = new string?[n];   // ♻ 클립 내용 = 캐시 항목과 같은 바이트임이 확인된 컷의 키(적중 복원 · 저장 성공) → 합본 세그먼트 캐시 입력 키
            var state = new[] { 0, -1, 0, 0, 0, 0, 0, 0 };   // state[7] = 🧠 37차 — 깊이 맵 컷 중 휴리스틱 칸 컷 수(칩에서 사이드카와 구분)
            var depthDiag = new DepthMaskDiagnostics();   // 🧠 깊이 맵 타원 대체 사유 · 비율 보정 컷 수(납품 요약)
            var cacheDir = CutCacheDir;
            progress?.Report(new PhotoStoryProgress("사진 클립 렌더", 0, n));
            var baseLimit = CutRenderLimit > 0 ? CutRenderLimit : CutRenderConcurrency(profile.FastPreview);
            var cutFreeBytes = RenderLoadGovernor.CutFreeBytes(profile.FastPreview, profile.UpscaleMaster);   // 🧯 31차 — ⚡ 고속 렌더(720p 연산)는 1GB 가 아니라 실측 기반 예산
            var cutCommitBytes = RenderLoadGovernor.CutCommitBytes(profile.FastPreview, profile.UpscaleMaster);   // 🧯 53차 — 커밋 여유도 같은 가드에서(물리 메모리가 넉넉해도 커밋 한도가 먼저 찬다) · 55차 1080p 직접(Master) = 1,152MB 분리 · 물리는 1GB 그대로
            var limit = loadSampler is null ? baseLimit : RenderLoadGovernor.ThrottleCutLimit(baseLimit, startLoad, cutFreeBytes, cutCommitBytes);
            var load = new[] { 0, 0, 0 };   // 🧯 [0] = 지금 ffmpeg 를 돌리는 컷 수 · [1] = 메모리 부족으로 기다린 컷 수 · [2] = 54차 그중 커밋 여유 부족(첫 확인 기준)
            // 🧯 새 컷을 띄우기 직전 — 빈 메모리 · 커밋 여유(53차 · 예비분 제외)가 컷 1개 예산보다 적으면 진행 중인 컷이 끝날 때까지 대기. 돌아올 때는 실행 수(load[0])를 이미 올린 상태.
            //    멈춤 없음: 도는 컷이 없으면 부족해도 1개는 진행(0 → 1 원자적 선점 — 기다리던 컷이 한꺼번에 풀리지 않는다) · 빈 메모리 부족은 15초가 지나면 그대로 진행.
            //    🧯 54차 — 커밋 여유 부족은 15초 탈출 없음(RenderLoadGovernor.HoldContinues): 예비분 근처에서는 시작 상한처럼 1컷씩(최소 동시성) — 넘기면 ffmpeg 할당 실패.
            var holdPoll = LoadHoldPoll > TimeSpan.Zero ? LoadHoldPoll : RenderLoadGovernor.MemoryHoldPoll;
            async Task EnterCutAsync()
            {
                if (loadSampler is not null)
                {
                    var commitShort = false;
                    for (var polls = 0; RenderLoadGovernor.HoldContinues(polls, commitShort); polls++)
                    {
                        var s = SafeLoad(loadSampler);
                        if (RenderLoadGovernor.LoadAllowsAnotherCut(s, cutFreeBytes, cutCommitBytes)) break;
                        if (Interlocked.CompareExchange(ref load[0], 1, 0) == 0) return;
                        commitShort = !RenderLoadGovernor.CommitAllowsAnotherCut(s.AvailableCommitBytes, cutCommitBytes);
                        if (polls == 0) { Interlocked.Increment(ref load[1]); if (commitShort) Interlocked.Increment(ref load[2]); }
                        await Task.Delay(holdPoll, ct).ConfigureAwait(false);
                    }
                }
                Interlocked.Increment(ref load[0]);
            }
            using var gate = new SemaphoreSlim(limit, limit);
            var prewarm = new Task<MediaProbeInfo?>?[n];
            async Task RenderCutAsync(int i)
            {
                try { await gate.WaitAsync(ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
                try
                {
                    if (Volatile.Read(ref state[1]) >= 0 || ct.IsCancellationRequested) return;
                    var ok = false;
                    try
                    {
                        var media = Path.GetFullPath(cards[i].ImagePath);
                        // 🎬 영상: 스트림 정규화(≤768×432 AI 영상 = cas 0.48) · 🖼 사진: 🎯 피사체 중심 + 🧠 깊이 맵(없으면 타원) + 🎥 모션 — 예측(PredictCutCacheAsync)과 같은 조립기
                        var focalAsync = (Func<string, Task<SubjectFocalPoint>>)(m => SafeFocalAsync(focalAnalyzer, ffmpeg, m, workDir, ct));
                        var depthAsync = (Func<string, Task<string?>>)(m => SafeDepthMapAsync(ffmpeg, m, workDir, ct, depthDiag));   // 🧠 타원 대체 사유 집계
                        var lowResAsync = (Func<string, Task<bool>>)(m => SafeLowResVideoAsync(videoProber, cards[i], ffmpeg, m, ct));
                        var plan = await BuildCutPlanAsync(project, cards, i, media, w, h, profile, cutProfile, look, toneFilters[i], clips[i], focalAsync, depthAsync, lowResAsync).ConfigureAwait(false);
                        var args = plan.Args;
                        var depthMap = plan.DepthMap;
                        if (plan.FocalTracked) Interlocked.Increment(ref state[3]);
                        if (depthMap is not null) Interlocked.Increment(ref state[5]);
                        // 🧠 36차 — 모델 칸 깊이 맵 = 3레이어 컷(BuildCutPlan 의 DepthLayers 와 같은 판정) → 완료 문구 · 상태 칩에서 사이드카 · 휴리스틱(2레이어)과 구분
                        var modelDepth = DepthSidecarStore.SourceOf(depthMap) == DepthMapSource.Model;
                        if (modelDepth) Interlocked.Increment(ref state[6]);
                        var heuristicDepth = DepthSidecarStore.SourceOf(depthMap) == DepthMapSource.Heuristic;
                        if (heuristicDepth) Interlocked.Increment(ref state[7]);
                        if (plan.DepthAspectNormalized) depthDiag.RecordAspectNormalized();
                        // ♻ 컷 캐시 — (소스 지문 + 렌더 인자) 키 적중이면 ffmpeg 생략. 자막·BGM·아웃트로는 인자에 없어 그것만 바꾼 재렌더링은 전부 적중.
                        //    🧠 깊이 맵을 쓴 컷은 깊이 맵 내용 해시도 키에 합친다(같은 경로 · 같은 크기 · 같은 시각으로 덮어써도 낡은 컷을 재사용하지 않게).
                        var key = args is not null && cacheDir is not null ? CutCacheKey(media, depthMap, args, clips[i]) : null;
                        if (key is not null && PhotoStoryCutCache.TryRestore(cacheDir!, key, clips[i]))
                        {
                            ok = true;
                            contentKeys[i] = key;
                            Interlocked.Increment(ref state[4]);
                            // 🗂 적중 = 같은 바이트 → 보관해 둔 프로브 메타로 캐시를 채워 합본 단계 ffprobe(해상도 · 길이 · 규격) 생략. 없음/손상 = 종전대로 실측.
                            if (PhotoStoryCutCache.TryReadProbe(cacheDir!, key) is { } pj && MediaProbeCache.Shared.Seed(clips[i], pj)) Interlocked.Increment(ref state[0]);
                            else cutKeys[i] = key;   // 메타가 없던 적중 컷 → 이번 실측 결과를 보관
                        }
                        else
                        {
                            await EnterCutAsync().ConfigureAwait(false);
                            try
                            {
                            var runArgs = args is not null && atmosphere is not null ? await atmosphere.RewriteAsync(args).ConfigureAwait(false) : args;   // 🌫 키는 원본 인자 · 실행은 선렌더 레이어
                            ok = runArgs is not null && await _run(ffmpeg, runArgs, ct).ConfigureAwait(false) && File.Exists(clips[i]) && new FileInfo(clips[i]).Length > 0;
                            if (!ok && depthMap is not null && !ct.IsCancellationRequested)
                            {
                                // 🛡 깊이 맵 컷 실패(헤더는 통과했지만 디코딩 불가 등) → 그 컷만 타원 마스크로 1회 재시도(렌더 전체 실패 방지 · 키도 타원 인자 기준)
                                Program.Log("PhotoStory.DepthMask", new InvalidDataException("깊이 맵 컷 렌더 실패 — 타원 폴백 재시도: " + Path.GetFileName(depthMap)));
                                Interlocked.Decrement(ref state[5]);
                                if (modelDepth) Interlocked.Decrement(ref state[6]);
                                if (heuristicDepth) Interlocked.Decrement(ref state[7]);
                                depthDiag.Record(DepthMaskFallbackReason.CutRenderFailed);
                                if (plan.DepthAspectNormalized) depthDiag.RetractAspectNormalized();   // 보정한 마스크가 결국 실리지 않음
                                MarkBadDepthMap(depthMap, cacheDir);   // 같은 내용이면 다음 렌더 · 예측도 곧바로 타원(실패할 ffmpeg 재실행 없음 · 캐시 폴더 표지 = 앱 재시작 뒤에도)
                                depthMap = null;
                                var ellipse = await BuildCutPlanAsync(project, cards, i, media, w, h, profile, cutProfile, look, toneFilters[i], clips[i],
                                    focalAsync, static _ => Task.FromResult<string?>(null), lowResAsync).ConfigureAwait(false);
                                key = ellipse.Args is not null && cacheDir is not null ? CutCacheKey(media, null, ellipse.Args, clips[i]) : null;
                                if (key is not null && PhotoStoryCutCache.TryRestore(cacheDir!, key, clips[i]))
                                {
                                    ok = true;   // 타원 컷이 이미 캐시에 있다
                                    contentKeys[i] = cutKeys[i] = key;
                                    Interlocked.Increment(ref state[4]);
                                    key = null;  // 다시 저장하지 않음
                                }
                                else
                                {
                                    runArgs = ellipse.Args is not null && atmosphere is not null ? await atmosphere.RewriteAsync(ellipse.Args).ConfigureAwait(false) : ellipse.Args;
                                    ok = runArgs is not null && await _run(ffmpeg, runArgs, ct).ConfigureAwait(false) && File.Exists(clips[i]) && new FileInfo(clips[i]).Length > 0;
                                }
                            }
                            }
                            finally { Interlocked.Decrement(ref load[0]); }   // 🧯 예외 경로에서도 실행 수 복원(다음 컷의 메모리 대기가 헛돌지 않게)
                            if (ok && key is not null && PhotoStoryCutCache.Store(cacheDir!, key, clips[i])) cutKeys[i] = contentKeys[i] = key;   // 저장 실패는 격리(렌더 결과 유지)
                        }
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { Program.Log("PhotoStory.Still", ex); }
                    if (ct.IsCancellationRequested) return;
                    if (!ok) { Interlocked.CompareExchange(ref state[1], i, -1); return; }
                    // ⚡ 합본 단계가 컷마다 순차로 부르는 통합 프로브(해상도·길이·스트림 규격)를 지금 띄워 다른 컷 렌더와 겹친다(대기는 합본 직전 1회)
                    if (PrewarmClipProbes) prewarm[i] = MediaProbeCache.Shared.GetAsync(ffmpeg, clips[i], ct);
                    progress?.Report(new PhotoStoryProgress("사진 클립 렌더", Interlocked.Increment(ref state[2]), n));
                }
                finally { gate.Release(); }
            }
            var cutTasks = new Task[n];
            var order = PhotoStoryComposer.CutRenderOrder(cards, look);   // 🧵 무거운(2.5D) 컷부터 시작 — 병렬 꼬리 단축
            for (var k = 0; k < n; k++) cutTasks[k] = RenderCutAsync(order[k]);
            await Task.WhenAll(cutTasks).ConfigureAwait(false);
            for (var i = 0; i < n; i++)
            {
                if (prewarm[i] is not { } pw) continue;
                try { await pw.ConfigureAwait(false); }
                catch (Exception ex) when (ex is not OutOfMemoryException) { }   // 프로브 실패·취소 = 합본 단계가 종전대로 다시 잰다
            }
            // 🗂 이번에 잰 컷 프로브 JSON 을 캐시 클립 옆에 보관 → 다음 적중 때 ffprobe 생략(측정 전 · 실패 = 건너뜀)
            if (cacheDir is not null)
                for (var i = 0; i < n; i++)
                    if (cutKeys[i] is { } ck && MediaProbeCache.Shared.RawJsonFor(clips[i]) is { } json) PhotoStoryCutCache.StoreProbe(cacheDir, ck, json);
            if (cacheDir is not null && state[4] < n) PhotoStoryCutCache.Trim(cacheDir);   // 새로 저장한 컷이 있을 때만 상한 정리
            if (ct.IsCancellationRequested) return Fail("취소됨");
            if (state[1] >= 0)
                return Fail(cards[state[1]].IsVideo
                    ? (state[1] + 1).ToString(CultureInfo.InvariantCulture) + "번 영상을 타임라인 규격으로 변환하지 못했습니다(" + Path.GetFileName(cards[state[1]].ImagePath) + ") — 손상되었거나 지원하지 않는 동영상입니다."
                    : (state[1] + 1).ToString(CultureInfo.InvariantCulture) + "번 사진을 영상으로 변환하지 못했습니다(" + Path.GetFileName(cards[state[1]].ImagePath) + ") — 손상되었거나 지원하지 않는 이미지입니다.");

            // ①-b 🎬 31차 — 영상(Wan) 컷 혼용 가드: 구성 점검 · 컷 클립 규격(해상도 · 24fps · 무음) 대조 · 사진 ↔ 영상 경계 디졸브(프레임 수 불변)
            var wanMix = WanCutSlotGuard.Inspect(cards);
            if (wanMix.VideoCuts > 0)
            {
                var (cw, chh) = profile.OutputSize(project.Vertical);
                var violations = 0;
                for (var i = 0; i < n; i++)
                    if (cards[i].IsVideo && prewarm[i] is { IsCompletedSuccessfully: true } pt && !WanCutSlotGuard.IsNormalized(pt.Result?.Probe, cw, chh)) violations++;
                var edge = new[] { 0, 0 };   // [0] = 디졸브를 입힌 컷 수 · [1] = 실패(원래 클립 유지)
                async Task DissolveEdgeAsync(int i, bool head, bool tail)
                {
                    try { await gate.WaitAsync(ct).ConfigureAwait(false); }
                    catch (OperationCanceledException) { return; }
                    var temp = clips[i] + ".edge.mp4";
                    try
                    {
                        var frames = MotionFilterCompiler.StillFrameCount(PhotoStoryComposer.ClampDuration(cards[i].DurationSec), MotionFilterCompiler.StandardFps);
                        var args = PhotoStoryComposer.BuildVideoEdgeDissolveArgs(clips[i], head ? clips[i - 1] : null, tail ? clips[i + 1] : null, frames, cutProfile, temp);
                        if (args is null) return;
                        // ♻ 디졸브 결과 = (자기 컷 키 + 이웃 컷 키 + 프레임 수 + 인코딩 인자) — 세 컷이 모두 캐시 내용과 같은 바이트일 때만 보관/복원
                        string? ekey = null;
                        if (cacheDir is not null && contentKeys[i] is { } self && (!head || contentKeys[i - 1] is not null) && (!tail || contentKeys[i + 1] is not null))
                            ekey = PhotoStoryCutCache.ComputeBlobKey(PhotoStoryCutCache.EdgePrefix, PhotoStoryCutCache.EdgeKeySchema,
                                [self, head ? contentKeys[i - 1]! : "-", tail ? contentKeys[i + 1]! : "-", frames.ToString(CultureInfo.InvariantCulture),
                                 cutProfile.Preset, cutProfile.Crf.ToString(CultureInfo.InvariantCulture), cutProfile.Tune ?? ""]);
                        if (ekey is not null && PhotoStoryCutCache.TryRestore(cacheDir!, ekey, clips[i]))
                        {
                            contentKeys[i] = ekey;
                            Interlocked.Increment(ref edge[0]);
                            return;
                        }
                        var ok = await _run(ffmpeg, args, ct).ConfigureAwait(false) && File.Exists(temp) && new FileInfo(temp).Length > 0;
                        if (!ok || ct.IsCancellationRequested) { Interlocked.Increment(ref edge[1]); return; }   // 실패 = 디졸브 없는 원래 클립 유지(부분 구제)
                        File.Move(temp, clips[i], overwrite: true);
                        contentKeys[i] = ekey is not null && PhotoStoryCutCache.Store(cacheDir!, ekey, clips[i]) ? ekey : null;   // 클립 내용이 바뀌었다 — 보관 못 하면 세그먼트 캐시 입력 키 없음
                        Interlocked.Increment(ref edge[0]);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                    {
                        Program.Log("PhotoStory.EdgeDissolve", ex);
                        Interlocked.Increment(ref edge[1]);
                    }
                    finally
                    {
                        try { if (File.Exists(temp)) File.Delete(temp); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                        gate.Release();
                    }
                }
                if (VideoEdgeDissolve)
                {
                    var edgeTasks = new List<Task>(2);
                    for (var i = 0; i < n; i++)
                    {
                        var (edgeHead, edgeTail) = WanCutSlotGuard.EdgeDissolveSides(cards, i);
                        if (edgeHead || edgeTail) edgeTasks.Add(DissolveEdgeAsync(i, edgeHead, edgeTail));
                    }
                    if (edgeTasks.Count > 0)
                    {
                        progress?.Report(new PhotoStoryProgress("영상 컷 경계 디졸브", n, n));
                        await Task.WhenAll(edgeTasks).ConfigureAwait(false);
                        if (ct.IsCancellationRequested) return Fail("취소됨");
                    }
                }
                wanMix = wanMix with { EdgeDissolvedCuts = edge[0], SpecViolations = violations };
            }

            // ② 합본·마스터링 직결 — 휩 팬 하이브리드 · 자막 번인(백드롭 · 고유명사 사전) · BGM 덕킹/EQ/−14 LUFS · 전환 효과음 · 브랜드 아웃트로
            progress?.Report(new PhotoStoryProgress("합본 · 마스터링", n, n));
            var cuts = PhotoStoryComposer.BuildStitchCuts(cards, clips);
            var sfx = transitionSfx is null ? null : transitionSfx with { OnlyCutIndices = PhotoStoryComposer.WhipCutIndices(cards) };
            var stitcher = _stitcherFactory(BuildBrandOutro(project));
            stitcher.FastPreview = profile.FastPreview;   // ⚡ 프리뷰 = 1패스 loudnorm · ultrafast 세그먼트/자막 번인
            stitcher.StillSequenceSource = true;          // 🖼 스틸 시퀀스 — 터보 선예도(cas 0.48) 대상 아님(기본 0.35 유지)
            stitcher.BurnPreFilter = look.DeferredGrainFilter;    // 🎞 컷에서 뺀 그레인 → 자막 번인 패스(자막 아래)
            stitcher.KineticCaptions = project.KineticCaptions;   // 💬 모션 자막(페이드인 + 슬라이드업 · 균형 줄바꿈) — OFF = 종전 고정 자막
            stitcher.CaptionBreathSec = PhotoStoryComposer.CaptionBreathSecFor(project);   // 💬 48차 — 숏폼 CF 연속 자막 사이 쉼(SRT/ASS 만 · 덕킹 무변경)
            if (clipAudio.Count > 0) stitcher.CutSourceAudio = clipAudio;   // 🎙 소리가 있는 영상 컷만 원본 오디오 베드로(4트랙 마스터)
            stitcher.LosslessOutro = true;   // 🏁 24차 — 아웃트로는 단독 클립을 번인된 본편 뒤에 stream copy(본편 재인코딩 없음 · 불일치/실패 = 본편 유지 + 아웃트로 누락)
            if (cacheDir is not null)
            {
                stitcher.OutroCacheDir = cacheDir;   // ♻ 아웃트로 단독 클립(로고 · 문구 · 규격 · 인코더 키)
                stitcher.BurnCacheDir = cacheDir;    // ♻ 번인 결과(본편 해시 + 자막 + 그레인/필터 + 인코더 키) — BGM · 로고만 바꾼 재렌더는 번인 생략
                stitcher.BgmAudioCacheDir = cacheDir;   // ♻ 26차 — BGM 마스터 오디오(BGM 내용 + 길이 · 볼륨 · 덕킹 구간 키) — 로고 · 아웃트로 문구만 바꾼 재렌더는 2패스 실측 · 마스터 생략
                stitcher.LoudnessMeasureCache ??= LoudnessMeasureCache;   // ♻ 46차 — 2패스 1차 측정값 정확 캐시(서비스 수명 공유 · 팩토리가 넣은 캐시는 존중)
                // ♻ 휩 팬 묶음 · 모션 세그먼트도 (입력 컷 내용 키 + 인자)로 캐시 — 자막만 바꾼 재렌더에서 세그먼트 재인코딩 생략
                var keyByClip = new Dictionary<string, string>(n, StringComparer.OrdinalIgnoreCase);
                for (var i = 0; i < n; i++) if (contentKeys[i] is { } ck) keyByClip[Path.GetFullPath(clips[i])] = ck;
                if (keyByClip.Count > 0)
                {
                    stitcher.SegmentCacheDir = cacheDir;
                    stitcher.SegmentSourceKey = p => keyByClip.TryGetValue(p, out var k) ? k : null;
                }
            }
            if (profile.FastPreview)
            {
                // ⚡ 방금 만든 클립은 규격을 이미 안다(표준 · 무음 · 프레임 수 고정) → 컷당 ffprobe 3회 생략. 본 렌더는 종전대로 전부 실측.
                stitcher.TrustedCuts = new StitchProbe(w, h, HasAudio: false, Fps: MotionFilterCompiler.StandardFps);
                for (var i = 0; i < cuts.Length; i++)
                    cuts[i] = cuts[i] with { DurationSec = MotionFilterCompiler.StillFrameCount(cuts[i].DurationSec, MotionFilterCompiler.StandardFps) / (double)MotionFilterCompiler.StandardFps };
            }
            var r = await stitcher.StitchCutsAsync(cuts, full, null, new SubtitleGeneratorService(), bgm, PhotoStoryComposer.HasAnyCaption(cards), null, sfx, ct).ConfigureAwait(false);
            var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalSeconds;
            if (!r.Ok || r.OutputPath is null || r.IsVirtual)
                return new PhotoStoryResult(false, null, ct.IsCancellationRequested ? "취소됨" : r.Message, n, elapsed);
            var inv = CultureInfo.InvariantCulture;
            var videos = 0;
            for (var i = 0; i < n; i++) if (cards[i].IsVideo) videos++;
            var head = profile.FastPreview
                ? "⚡ 초고속 프리뷰 " + n.ToString(inv) + "컷 · " + w.ToString(inv) + "x" + h.ToString(inv) + " · " + elapsed.ToString("0.0", inv) + "초 — "
                : "📸 포토 스토리 " + n.ToString(inv) + "장 · " + elapsed.ToString("0.0", inv) + "초 만에 완성 — ";
            var tail = "";
            if (videos > 0) tail += " · 🎬 AI 영상 " + videos.ToString(inv) + "컷 + 스틸 " + (n - videos).ToString(inv) + "컷 하이브리드";
            // 🎬 31차 — 영상 컷 혼용 가드 결과(슬롯 캐시 분리 · 경계 디졸브 · 확인 항목이 있을 때만)
            if (wanMix.SlotCuts > 0 || wanMix.EdgeDissolvedCuts > 0 || wanMix.HasWarning) tail += " · " + wanMix.SummaryKo;
            if (state[3] > 0) tail += " · 🎯 피사체 프레이밍 " + state[3].ToString(inv) + "장";
            if (harmonized > 0) tail += " · 🎨 색감 통일 " + harmonized.ToString(inv) + "컷";
            if (state[4] > 0) tail += " · ♻ 컷 캐시 " + state[4].ToString(inv) + "컷 재사용" + (state[0] > 0 ? "(🗂 프로브 생략 " + state[0].ToString(inv) + "컷)" : "");
            if (state[5] > 0) tail += " · 🧠 깊이 맵 2.5D " + state[5].ToString(inv) + "컷" + PhotoStoryDeliveryGate.DepthLayerSplitKo(state[5], state[6]);
            if (stitcher.SegmentCacheHits > 0) tail += " · ♻ 합본 세그먼트 " + stitcher.SegmentCacheHits.ToString(inv) + "개 재사용";
            if (stitcher.BurnCacheHits > 0) tail += " · ♻ 번인 캐시 재사용(재인코딩 생략)";
            if (stitcher.BgmAudioCacheHits > 0) tail += " · ♻ BGM 마스터 재사용(재마스터 생략)";   // 복원본이 최종본에 먹스된 경우에만 센다(직렬 믹스로 떨어진 실행 = 0)
            if (stitcher.LoudnessMeasureCacheHits > 0) tail += " · ♻ 라우드니스 실측 " + stitcher.LoudnessMeasureCacheHits.ToString(inv) + "회 재사용";
            if (stitcher.OutroLosslessJoins > 0) tail += stitcher.OutroCacheHits > 0 ? " · 아웃트로 무손실 결합(클립 캐시 재사용)" : " · 아웃트로 무손실 결합";
            if (atmosphere is { Reused: > 0 }) tail += " · 🌫 대기 레이어 캐시 재사용";
            // 🧯 29차 — 부하 가드가 실제로 개입했을 때만(동시 실행 축소 · 메모리 대기) 남긴다
            if (limit < baseLimit) tail += " · 🧯 부하 가드 동시 " + baseLimit.ToString(inv) + "→" + limit.ToString(inv) + "컷"
                                         + (RenderLoadGovernor.CommitCutCap(startLoad.AvailableCommitBytes, cutCommitBytes) <= limit   // 🧯 53차 — 커밋 여유가 상한을 정했으면 그쪽을 먼저 알린다
                                             ? "(커밋 여유 " + (startLoad.AvailableCommitBytes >> 20).ToString("#,0", inv) + "MB)"
                                             : startLoad.CpuBusyPct >= RenderLoadGovernor.CpuBusyThresholdPct ? "(CPU " + startLoad.CpuBusyPct.ToString("0", inv) + "%)" : "(빈 메모리 부족)");
            if (load[1] > 0) tail += " · 🧯 메모리 대기 " + load[1].ToString(inv) + "컷" + RenderLoadGovernor.HoldReasonSuffix(load[1], load[2]);   // 🧯 54차 — 대기 사유(빈 메모리 · 커밋 여유)
            // 🎨 29차 — 색감 통일 뒤에도 남는 이웃 컷 휘도 단차(보정 상한에 걸린 컷)를 확인 대상으로 알린다
            if (SceneColorHarmonizer.MaxAdjacentLumaStep(tones) is { Step: >= SceneColorHarmonizer.LumaStepNotice } jump)
                tail += " · 🎨 컷 간 휘도 단차 " + jump.Step.ToString("0.00", inv) + "(" + jump.Index.ToString(inv) + "→" + (jump.Index + 1).ToString(inv) + "번 컷 · 확인 권장)";
            var (ow, oh) = profile.OutputSize(project.Vertical);
            if (profile.UpscaleMaster) tail += " · ⚡ 고속 렌더(" + w.ToString(inv) + "x" + h.ToString(inv) + " 연산 → " + ow.ToString(inv) + "x" + oh.ToString(inv) + " 업스케일 마감)";
            delivered = true;
            if (profile.FastPreview) return new PhotoStoryResult(true, r.OutputPath, head + r.Message + tail + (depthDiag.SummaryKo is { Length: > 0 } dn ? " · " + dn : ""), n, elapsed);

            // 🛡 납품 무결성 게이트(본 렌더) — 요청한 구성 대 실제 적용 + 완성 파일 실측. 영상은 그대로 두고(부분 구제) 납품 가능 여부만 판정.
            var expected = PhotoStoryDeliveryGate.Expect(project, ow, oh, clipAudio.Count);   // 납품 해상도 = 최종 출력(고속 렌더도 1080p)
            var deliveryProber = DeliveryProber ?? (_defaultRunner ? static (ff, path, c) => PhotoStoryDeliveryGate.ProbeFileAsync(ff, path, c) : null);
            PhotoStoryDeliveryProbe? probe = null;
            if (deliveryProber is not null)
            {
                try { probe = await deliveryProber(ffmpeg, r.OutputPath, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
                catch (Exception ex) when (ex is not OutOfMemoryException) { Program.Log("PhotoStory.DeliveryProbe", ex); }   // 실측기 예외 = 읽을 수 없음
            }
            // 🛡 판정(결함) → ♻ 캐시 적중/재렌더 비율 → 🎞 프레임 균일성(실측 시) → 🧠 타원 대체 · 비율 보정 사유(정보 · 항상 맨 끝) — 각 1회
            var report = PhotoStoryDeliveryGate.Evaluate(expected, r, probe, deliveryProber is not null);
            report = PhotoStoryDeliveryGate.WithCacheNote(report, cacheDir is not null, state[4], n);
            report = PhotoStoryDeliveryGate.WithFrameNote(report, probe, PhotoStoryDeliveryGate.ExpectedFrames(cards, r.OutroAppended));
            report = PhotoStoryDeliveryGate.WithDepthNote(report, depthDiag);
            if (joint is not null) Volatile.Write(ref _lastJointRuns, joint.Runs);   // 🔗 32차 — 공동 분석 실행 수(색조 단계 + 컷 렌더 단계 공유)
            var dualCuts = 0;   // 🧠 31차 — 2.5D 가 실제로 걸리는 사진 컷 수(패럴랙스 · 오빗) → 칩이 '분리 강(깊이 윤곽 + 광원 스윕)' 과 '폴백 약(타원)' 을 컷 수로 구분
            for (var i = 0; i < n && look.DualLayer; i++)
                if (!cards[i].IsVideo && MotionFilterCompiler.IsDualLayerKey(PhotoStoryComposer.InCutMotionKey(cards, i))) dualCuts++;
            report = PhotoStoryDeliveryGate.WithDepthState(report, PhotoStoryDeliveryGate.DepthSourceOf(DepthMaskProvider), look.DualLayer, state[5], depthDiag, dualCuts, state[6], state[7]);   // 🧠 칩 값(요약 문구 불변)
            report = PhotoStoryDeliveryGate.WithVideoMixNote(report, wanMix);
            return new PhotoStoryResult(true, r.OutputPath, head + r.Message + tail + " · " + report.SummaryKo, n, System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalSeconds) { Delivery = report };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return Fail("취소됨"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Program.Log("PhotoStory.Render", ex);
            return Fail("포토 스토리 합성 실패: " + ex.Message);
        }
        finally
        {
            // 🌫 아직 도는 대기 레이어 선렌더(분석 단계 실패·취소)가 작업 폴더 파일을 쥔 채 삭제되지 않게 먼저 끝을 기다린다(취소 토큰 공유 · 예외 없음)
            if (atmosphere is not null) await atmosphere.DrainAsync().ConfigureAwait(false);
            // 🧯 성공·실패·취소 공통 — 사진 클립 작업 폴더 통째 삭제
            try { if (Directory.Exists(workDir)) Directory.Delete(workDir, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            // 🧯 취소·실패 — 마스터링이 끝나지 않은 반제품이 최종 파일명으로 남지 않게 정리(납품 오인 방지)
            if (!delivered && outputFull is not null) DeletePartialOutput(outputFull, startedUtc);
            // 🧯 우리 ffmpeg 가 올린 CPU 부하가 다음 렌더의 '렌더 전 부하' 표본에 섞이지 않게 구간을 새로 연다
            if (_defaultRunner) RenderLoadGovernor.ResetCpuWindow();
        }
    }
}
