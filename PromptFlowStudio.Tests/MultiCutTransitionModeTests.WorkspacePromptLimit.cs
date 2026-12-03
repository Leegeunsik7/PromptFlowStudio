using PromptFlowStudio.Services.Render;

namespace PromptFlowStudio.Tests;

/// <summary>
/// ✍️ 작업실(/workspace) 메인 프롬프트 입력 상한 2500자(800자 절삭 회귀 방지) · 🖼️ 참조 이미지와 무관한 "첫 화면 미리보기" 패널 제거.
/// </summary>
public partial class MultiCutTransitionModeTests
{
    private static string WorkspaceRazorSource()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
        {
            var p = Path.Combine(d.FullName, "PromptFlowStudio", "Blazor", "Pages", "Workspace.razor");
            if (File.Exists(p)) return File.ReadAllText(p);
        }
        throw new DirectoryNotFoundException("Workspace.razor");
    }

    [Fact]
    public void WorkspacePrompt_Allows2500Chars_WithoutInputTruncationAt800()
    {
        Assert.Equal(2500, WorkspaceGenerationReadiness.PromptInputMaxChars);
        var src = WorkspaceRazorSource();
        var ta = src.IndexOf("<textarea class=\"ws-ta\" @bind=\"_prompt\"", StringComparison.Ordinal);
        Assert.True(ta >= 0);
        var end = src.IndexOf("</textarea>", ta, StringComparison.Ordinal);
        var tag = src[ta..end];
        Assert.Contains("maxlength=\"2500\"", tag, StringComparison.Ordinal);
        Assert.DoesNotContain("maxlength=\"800\"", tag, StringComparison.Ordinal);
        Assert.Contains("data-prompt-limit=\"2500\"", src, StringComparison.Ordinal);
        Assert.Contains("/ 2500</span>", src, StringComparison.Ordinal);
        Assert.DoesNotContain("@_vm.CharacterCount / @_vm.MaxCharacterLimit", src, StringComparison.Ordinal);   // 800 고정 표시 제거

        // 2500자 프롬프트는 준비도 판정에서 그대로 유효(길이로 차단·절삭하지 않음)
        var prompt = new string('a', 2499) + ".";
        Assert.Equal(WorkspaceGenerationPath.TextToVideo, WorkspaceGenerationReadiness.ResolvePath(prompt, null));
        Assert.Equal(WorkspaceStartBlock.None, WorkspaceGenerationReadiness.Evaluate(false, prompt, null, VideoDurationMode.Sec10_Dual, false));
    }

    [Fact]
    public void WorkspacePage_NoLongerRendersFirstFramePreview()
    {
        var src = WorkspaceRazorSource();
        Assert.DoesNotContain("첫 화면 미리보기", src, StringComparison.Ordinal);
        Assert.DoesNotContain("data-first-frame-preview", src, StringComparison.Ordinal);
        Assert.DoesNotContain("GenerateFirstFramePreviewAsync", src, StringComparison.Ordinal);
        Assert.DoesNotContain("_ffp", src, StringComparison.Ordinal);
        // 컷 1 시작 프레임은 사용자 참조 이미지만(미리보기 바인딩 없음)
        Assert.Contains("ResolveCut1Reference(_imagePath, null, false, false)", src, StringComparison.Ordinal);
        Assert.Equal("user.png", WorkspaceGenerationReadiness.ResolveCut1Reference("user.png", null, false, false));
        Assert.Null(WorkspaceGenerationReadiness.ResolveCut1Reference(null, null, false, false));
    }
}
