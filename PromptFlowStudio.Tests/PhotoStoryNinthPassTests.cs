using System;
using PromptFlowStudio.Services.Render;
using Xunit;

namespace PromptFlowStudio.Tests;

/// <summary>
/// ⚡ 포토 스토리 9차 — 🔬 스틸 업스케일 마감을 1080p 직접 렌더 기준본으로 재평가해 <c>720p cas 0.25 → lanczos</c> 로 교체(컷 CPU −1.04초 · 원본 대비 전 지표 같거나 우위).
/// 🎨 색 균형 <c>lutrgb</c> + <c>curves</c> 단일 표 병합은 비트 동일이나 CPU 이득이 잡음 범위라 미채택(그래프 종전 그대로).
/// </summary>
[Trait("Category", "FastUnit")]
public sealed class PhotoStoryNinthPassTests
{
    private static string Graph(string[] args) => args[Array.IndexOf(args, "-filter_complex") + 1];

    private static int CountOf(string s, string part)
    {
        var n = 0;
        for (var i = s.IndexOf(part, StringComparison.Ordinal); i >= 0; i = s.IndexOf(part, i + part.Length, StringComparison.Ordinal)) n++;
        return n;
    }

    [Fact]
    public void StillTail_SharpensAt720pBeforeLanczosUpscale_Once()
    {
        Assert.Equal("cas=strength=0.25", PhotoStoryComposer.StillPreUpscaleSharpenFilter);
        var look = new PhotoStoryLook(true, true, FilmTexture: false, LightLeak: false);
        var (w, h) = PhotoStoryRenderProfile.Fast.Size(false);
        Assert.Equal(",cas=strength=0.25,scale=1920:1080:flags=lanczos", PhotoStoryComposer.BuildUpscaleTail(PhotoStoryRenderProfile.Fast, w, h, look, stillPhoto: true));

        var g = Graph(PhotoStoryComposer.BuildStillClipArgs("p.jpg", "zoom_in", 3.0, w, h, true, "o.mp4", PhotoStoryRenderProfile.Fast, false, SubjectFocalPoint.Center, null, look)!);
        Assert.Equal(1, CountOf(g, "cas="));                                                              // 선명화 1회(이중 선명화 없음)
        Assert.EndsWith(",cas=strength=0.25,scale=1920:1080:flags=lanczos,format=yuv420p[psv]", g);      // 720p 연산 끝 → 업스케일 → 출력
        Assert.DoesNotContain(PhotoStoryComposer.StillUpscaleSharpenFilter, g);                          // 8차 1080p cas 0.50 꼬리 제거
    }

    [Fact]
    public void StillTail_Vertical_SharpensBeforeUpscaleToPortrait1080()
    {
        var look = new PhotoStoryLook(true, true, FilmTexture: false, LightLeak: false);
        var (vw, vh) = PhotoStoryRenderProfile.Fast.Size(true);
        Assert.Equal(",cas=strength=0.25,scale=1080:1920:flags=lanczos", PhotoStoryComposer.BuildUpscaleTail(PhotoStoryRenderProfile.Fast, vw, vh, look, stillPhoto: true));
    }

    [Fact]
    public void VideoCardTail_AndNative1080Master_Unchanged()
    {
        var look = new PhotoStoryLook(true, true, FilmTexture: false, LightLeak: false);
        var (w, h) = PhotoStoryRenderProfile.Fast.Size(false);
        Assert.Equal(",scale=1920:1080:flags=lanczos," + FFmpegVideoStitchService.AdaptiveSharpenFilter, PhotoStoryComposer.BuildUpscaleTail(PhotoStoryRenderProfile.Fast, w, h, look, stillPhoto: false));
        Assert.Equal("", PhotoStoryComposer.BuildUpscaleTail(PhotoStoryRenderProfile.Master, 1920, 1080, look, stillPhoto: true));   // 1080p 직접 연산 = 업스케일 없음
    }

    [Fact]
    public void StillTail_GrainStaysAfterUpscale()
    {
        var look = new PhotoStoryLook(true, true, FilmTexture: true, LightLeak: false);   // 그레인 컷 내(GrainAtMaster 꺼짐)
        Assert.True(look.GrainInCut);
        var (w, h) = PhotoStoryRenderProfile.Fast.Size(false);
        Assert.Equal(",cas=strength=0.25,scale=1920:1080:flags=lanczos," + MotionFilterCompiler.FilmGrainFilter,
                     PhotoStoryComposer.BuildUpscaleTail(PhotoStoryRenderProfile.Fast, w, h, look, stillPhoto: true));   // 그레인은 1080p 에서(업스케일로 번지지 않게)
        Assert.Equal(",cas=strength=0.25,scale=1920:1080:flags=lanczos",
                     PhotoStoryComposer.BuildUpscaleTail(PhotoStoryRenderProfile.Fast, w, h, look with { GrainAtMaster = true }, stillPhoto: true));   // 번인 패스로 미룬 그레인은 꼬리에 없음
    }
}
