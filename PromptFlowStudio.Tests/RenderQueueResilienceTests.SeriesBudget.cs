using PromptFlowStudio.Services.Render;

namespace PromptFlowStudio.Tests;

/// <summary>💰 멀티 컷 유료 시리즈 사전 점검 — 남은 오늘 유료 호출(무제한 · 강제 OFF = null · 초과 = 0 바닥).</summary>
public partial class RenderQueueResilienceTests
{
    [Fact]
    public void RemainingPaidCalls_TracksLimit_AndIsNullWhenUnlimitedOrNotEnforced()
    {
        var router = new EngineFallbackRouter(HealthPath) { DailyPaidCallLimit = 5 };
        Assert.Equal(5, router.RemainingPaidCalls);
        for (var i = 0; i < 3; i++) Assert.True(router.TryReservePaidCall("Wan", out _));
        Assert.True(router.TryReservePaidCall("ComfyUI", out _));   // 로컬 = 미소모
        Assert.Equal(2, router.RemainingPaidCalls);
        Assert.NotNull(PromptFlowStudio.ViewModels.StoryboardViewModel.BudgetShortfallWarning(router.RemainingPaidCalls, 4));
        Assert.Null(PromptFlowStudio.ViewModels.StoryboardViewModel.BudgetShortfallWarning(router.RemainingPaidCalls, 2));

        router.EnforceDailyCallCap = false;
        for (var i = 0; i < 4; i++) Assert.True(router.TryReservePaidCall("Wan", out _));   // 강제 OFF — 카운트만
        Assert.Null(router.RemainingPaidCalls);
        router.EnforceDailyCallCap = true;
        Assert.Equal(0, router.RemainingPaidCalls);                 // 7/5 → 0 바닥(음수 없음)

        router.DailyPaidCallLimit = 0;
        Assert.Null(router.RemainingPaidCalls);                     // 무제한
        router.ResetTodayCounter();
        router.DailyPaidCallLimit = 10;
        Assert.Equal(10, router.RemainingPaidCalls);
    }
}
