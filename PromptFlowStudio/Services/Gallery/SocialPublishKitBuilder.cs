using System;
using System.Collections.Generic;

using System.IO;
using System.Text;
using PromptFlowStudio.Services.Render;

namespace PromptFlowStudio.Services.Gallery;

/// <summary>📣 출판 키트 1건 — 훅 제목(한/영) · 설명 · 해시태그 5~8개 · 썸네일 경로(없으면 null).</summary>
public sealed record SocialPublishKit(string TitleKo, string TitleEn, string Description, IReadOnlyList<string> Hashtags, AspectCategory Aspect, string? ThumbnailPath = null)
{
    /// <summary>해시태그 한 줄(공백 구분).</summary>
    public string HashtagLine => string.Join(' ', Hashtags);

    /// <summary><c>.publish.txt</c> · 클립보드 전체 복사 본문.</summary>
    public string ToText()
    {
        var sb = new StringBuilder(512);
        sb.Append("[제목 KO] ").Append(TitleKo).Append('\n');
        sb.Append("[Title EN] ").Append(TitleEn).Append('\n');
        sb.Append('\n').Append(Description).Append('\n');
        sb.Append('\n').Append(HashtagLine).Append('\n');
        if (ThumbnailPath is { Length: > 0 } t) sb.Append('\n').Append("[Thumbnail] ").Append(Path.GetFileName(t)).Append('\n');
        return sb.ToString();
    }
}

/// <summary>
/// 📣 오프라인 소셜(Shorts/Reels/YouTube) 출판 키트 생성기 — API 비용 0 · 결정적(같은 입력 = 같은 출력) · throw 없음.
/// 원천: 클립 프롬프트(원문 우선) · 학습 스타일 단서 · 선택 <c>.srt</c> 자막 텍스트. 공개 문구에서는 렌더 지시어(4k · cinematic · seed · --ar · 가중치 괄호 · URL)를 제거한다.
/// </summary>
public static class SocialPublishKitBuilder
{
    public const int MinHashtags = 5, MaxHashtags = 8;
    /// <summary>제목 상한(YouTube 100자).</summary>
    public const int MaxTitleLength = 100;
    /// <summary>설명 상한(문자) — 소셜 미리보기 범위.</summary>
    public const int MaxDescriptionLength = 600;
    /// <summary>설명에 인용하는 자막 상한.</summary>
    public const int MaxSubtitleQuote = 200;
    private const int MaxContentTags = 4;

    private static readonly string[] VerticalTags = { "#Shorts", "#Reels", "#쇼츠" };
    private static readonly string[] LandscapeTags = { "#YouTube", "#AIFilm" };
    private static readonly string[] SquareTags = { "#Instagram", "#Reels" };
    private static readonly string[] GenericTags = { "#AI영상", "#AIvideo", "#PromptFlowStudio", "#AIart" };

    private static readonly HashSet<string> StopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "the", "and", "with", "for", "from", "into", "onto", "over", "under", "this", "that", "its", "his", "her", "their", "very", "just",
        "same", "cut", "scene", "shot", "style", "moment", "while", "near", "behind", "front", "background", "seed", "prompt", "video",
    };

    /// <summary>
    /// 키트 생성. 프롬프트 · 자막이 모두 비면 범용 문구로 대체(빈 제목 금지). <paramref name="aspect"/> 세로면 #Shorts/#Reels 포함.
    /// </summary>
    public static SocialPublishKit Build(string? prompt, string? styleCue, string? srtText, AspectCategory aspect, string? thumbnailPath = null)
    {
        var subject = CleanPublicText(prompt);
        var style = CleanPublicText(styleCue);
        var subtitle = ClipWords(SubtitleTextOf(srtText), MaxSubtitleQuote);
        var firstLine = FirstSubtitleLine(srtText);
        var core = firstLine.Length > 0 ? firstLine : subject;
        if (core.Length == 0) core = style;

        string titleKo, titleEn;
        if (core.Length == 0)
        {
            titleKo = "✨ AI로 만든 오늘의 영상";
            titleEn = "✨ Today's AI-made clip";
        }
        else if (SeriesAutopilotPlanner.ContainsHangul(core))
        {
            titleKo = ClipWords(core, MaxTitleLength - 2) + " ✨";
            titleEn = "✨ " + ClipWords(subject.Length > 0 && !SeriesAutopilotPlanner.ContainsHangul(subject) ? Capitalize(subject) : "Watch till the end", MaxTitleLength - 20) + " | AI short";
        }
        else
        {
            titleKo = "✨ " + ClipWords(core, MaxTitleLength - 12) + " | 끝까지 보세요";
            titleEn = ClipWords(Capitalize(core), MaxTitleLength - 2) + " ✨";
        }

        var tags = BuildHashtags(subject + " " + style + " " + subtitle, aspect);

        var desc = new StringBuilder(MaxDescriptionLength);
        desc.Append(core.Length > 0 ? Capitalize(core) : "AI로 만든 짧은 영상입니다.");
        if (subtitle.Length > 0 && !string.Equals(subtitle, core, StringComparison.Ordinal)) desc.Append('\n').Append('“').Append(subtitle).Append('”');
        if (subject.Length > 0 && !string.Equals(subject, core, StringComparison.Ordinal)) desc.Append('\n').Append("🎬 ").Append(Capitalize(subject));
        if (style.Length > 0) desc.Append('\n').Append("🎨 ").Append(style);
        desc.Append('\n').Append(aspect == AspectCategory.Vertical9x16 ? "📱 세로 숏폼 · Shorts/Reels" : aspect == AspectCategory.Square1x1 ? "🟩 정사각 피드" : "🖥️ 가로 영상");
        var description = desc.Length <= MaxDescriptionLength ? desc.ToString() : desc.ToString(0, MaxDescriptionLength).TrimEnd() + "…";

        return new SocialPublishKit(titleKo, titleEn, description, tags, aspect, thumbnailPath);
    }

    /// <summary>
    /// 갤러리 항목 → 키트(사이드카 읽기 실패 · 부재 허용): 원문 프롬프트 · 🧬 학습 스타일 단서(<c>.meta.json</c>) · 같은 이름 <c>.srt</c> · 기존 <c>.thumb.jpg</c>.
    /// </summary>
    public static SocialPublishKit ForItem(GalleryItem item, string? thumbnailPath = null)
    {
        ArgumentNullException.ThrowIfNull(item);
        string? prompt = item.RawPrompt is { Length: > 0 } raw ? raw : item.Prompt;
        string? cue = null;
        try
        {
            if (WorkspaceRehydration.LoadStyleClone(item.FilePath, item, keepSeed: false, nowMs: 0) is { } style)
            {
                cue = style.LearnedStyleCue;
                if (string.IsNullOrWhiteSpace(prompt)) prompt = style.Subject;
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { Program.Log("PublishKit.Style", ex); }
        if (string.IsNullOrWhiteSpace(prompt)) prompt = item.Title;
        var srt = TryReadSidecar(Export.SubtitleGeneratorService.SrtPathFor(item.FilePath));
        var thumb = thumbnailPath ?? (SafeExists(GalleryMediaService.ThumbPathFor(item.FilePath)) ? GalleryMediaService.ThumbPathFor(item.FilePath) : null);
        return Build(prompt, cue, srt, item.AspectCategory, thumb);
    }

    /// <summary><c>{이름}.publish.txt</c> 원자 기록(tmp → 교체 · 실패 시 tmp 삭제). 성공 시 경로, 실패 null.</summary>
    public static string? SaveText(string mediaPath, SocialPublishKit kit)
    {
        ArgumentNullException.ThrowIfNull(kit);
        if (string.IsNullOrWhiteSpace(mediaPath)) return null;
        string target, tmp;
        try
        {
            target = GalleryMediaService.PublishPathFor(Path.GetFullPath(mediaPath));
            tmp = target + ".tmp";
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
        try
        {
            File.WriteAllText(tmp, kit.ToText(), new UTF8Encoding(false));
            File.Move(tmp, target, overwrite: true);
            return target;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Program.Log("PublishKit.Save", ex);
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch (Exception ex2) when (ex2 is IOException or UnauthorizedAccessException) { }
            return null;
        }
    }

    /// <summary>
    /// 공개 문구 정리 — URL · <c>seed 123</c>/<c>seed:123</c> · <c>--ar 9:16</c> 류 파라미터 · 가중치 괄호 · 렌더 지시어(4k · cinematic · 렌즈 · 샷 스케일) · 연속성 앵커 절 제거,
    /// 의미 있는 절 최대 2개. 지시어뿐이면 빈 문자열.
    /// </summary>
    public static string CleanPublicText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var t = PromptFlowStudio.Services.Prompt.CharacterSeedVaultService.Sanitize(text, 2000);
        var sb = new StringBuilder(t.Length);
        var words = t.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < words.Length; i++)
        {
            var w = words[i];
            var bare = w.TrimEnd(',', '.', ';');
            var last = w;   // 건너뛴 마지막 토큰 — 끝의 ',' 는 절 경계로 보존(앞뒤 절이 하나로 합쳐지지 않게)
            var skip = false;
            if (w.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || w.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || w.StartsWith("www.", StringComparison.OrdinalIgnoreCase)) skip = true;
            else if (bare.StartsWith("seed", StringComparison.OrdinalIgnoreCase) && IsSeedToken(bare))
            {
                skip = true;
                if (bare.Length == 4 && !w.EndsWith(',') && i + 1 < words.Length && IsDigits(words[i + 1].TrimStart(':', '=').TrimEnd(',', '.', ';'))) last = words[++i];
            }
            else if (w.StartsWith("--", StringComparison.Ordinal))
            {
                skip = true;
                if (!w.EndsWith(',') && i + 1 < words.Length && !words[i + 1].StartsWith("--", StringComparison.Ordinal)) last = words[++i];   // --ar 9:16 · --v 6
            }
            if (skip)
            {
                if (last.EndsWith(',') || last.EndsWith(';')) sb.Append(',');
                continue;
            }
            if (sb.Length > 0) sb.Append(' ');
            sb.Append(w);
        }
        return MultiCutSubtitles.CleanPromptForCaption(sb.ToString());
    }

    // seed · seed:123 · seed=123 · seed123
    private static bool IsSeedToken(string w)
    {
        if (w.Length == 4) return true;
        var rest = w[4..].TrimStart(':', '=');
        return rest.Length > 0 && IsDigits(rest);
    }

    private static bool IsDigits(string s)
    {
        if (s.Length == 0) return false;
        foreach (var ch in s) if (!char.IsAsciiDigit(ch)) return false;
        return true;
    }

    /// <summary>SRT → 대사 텍스트만(번호 · 타임코드 · 빈 줄 제거) 공백 연결. null/빈 → 빈 문자열.</summary>
    public static string SubtitleTextOf(string? srt)
    {
        if (string.IsNullOrWhiteSpace(srt)) return "";
        var sb = new StringBuilder(Math.Min(srt.Length, 1024));
        foreach (var raw in srt.Split('\n'))
        {
            var line = raw.Trim().TrimStart('﻿');
            if (line.Length == 0 || IsDigits(line) || line.Contains("-->", StringComparison.Ordinal)) continue;
            if (sb.Length > 0) sb.Append(' ');
            sb.Append(line);
            if (sb.Length > 2000) break;
        }
        return PromptFlowStudio.Services.Prompt.CharacterSeedVaultService.Sanitize(sb.ToString(), 2000);
    }

    private static string FirstSubtitleLine(string? srt)
    {
        if (string.IsNullOrWhiteSpace(srt)) return "";
        foreach (var raw in srt.Split('\n'))
        {
            var line = raw.Trim().TrimStart('﻿');
            if (line.Length == 0 || IsDigits(line) || line.Contains("-->", StringComparison.Ordinal)) continue;
            return ClipWords(PromptFlowStudio.Services.Prompt.CharacterSeedVaultService.Sanitize(line, 200), 80);
        }
        return "";
    }

    /// <summary>해시태그 5~8개 — 비율 태그(세로 = #Shorts/#Reels) → 내용 키워드(최대 4) → 범용 보충. 대소문자 무시 중복 제거.</summary>
    public static IReadOnlyList<string> BuildHashtags(string? content, AspectCategory aspect)
    {
        var list = new List<string>(MaxHashtags);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string tag) { if (list.Count < MaxHashtags && seen.Add(tag)) list.Add(tag); }

        foreach (var t in aspect == AspectCategory.Vertical9x16 ? VerticalTags : aspect == AspectCategory.Square1x1 ? SquareTags : LandscapeTags) Add(t);
        var content4 = 0;
        if (!string.IsNullOrWhiteSpace(content))
        {
            foreach (var raw in content.Split(new[] { ' ', ',', '.', '!', '?', '“', '”', '"', '\'', '\n', '|', '/', ';', ':', '(', ')' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (content4 >= MaxContentTags) break;
                var w = TagWord(raw);
                if (w is null) continue;
                var before = list.Count;
                Add("#" + w);
                if (list.Count > before) content4++;
            }
        }
        foreach (var g in GenericTags) { if (list.Count >= MinHashtags + 1) break; Add(g); }
        for (var i = 0; list.Count < MinHashtags && i < GenericTags.Length; i++) Add(GenericTags[i]);
        return list;
    }

    // 태그 단어 — 영문 ≥3자(불용어 · 숫자 제외 · 소문자) · 한글 ≥2자(조사 미처리 · 그대로).
    private static string? TagWord(string raw)
    {
        var sb = new StringBuilder(raw.Length);
        foreach (var ch in raw) if (char.IsLetterOrDigit(ch)) sb.Append(ch);
        if (sb.Length == 0) return null;
        var w = sb.ToString();
        if (IsDigits(w)) return null;
        if (SeriesAutopilotPlanner.ContainsHangul(w)) return w.Length >= 2 && w.Length <= 12 ? w : null;
        if (w.Length < 3 || w.Length > 20 || StopWords.Contains(w)) return null;
        var any = false;
        foreach (var ch in w) if (char.IsAsciiLetter(ch)) { any = true; break; }
        return any ? w.ToLowerInvariant() : null;
    }

    private static string Capitalize(string s) => s.Length == 0 || !char.IsAsciiLetterLower(s[0]) ? s : char.ToUpperInvariant(s[0]) + s[1..];

    private static string ClipWords(string s, int max) => SeriesAutopilotPlanner.Clip(s, max);

    private static string? TryReadSidecar(string path)
    {
        try { return File.Exists(path) && new FileInfo(path).Length <= 512 * 1024 ? File.ReadAllText(path) : null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { Program.Log("PublishKit.Srt", ex); return null; }
    }

    private static bool SafeExists(string path)
    {
        try { return File.Exists(path); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException) { return false; }
    }
}
