using PromptFlowStudio.Services.Render;
using PromptFlowStudio.Services.Wan;

namespace PromptFlowStudio.Tests;

/// <summary>💰 5초 단일 생성(WanJobState) 일일 유료 호출 상한 — 제출 전 차단 · 모든 재제출 카운트 · 상한 시 QC 재생성 생략 · 유료 엔진 우회 금지.</summary>
public partial class WorkspaceCompactAndSingleQcSelfHealTests
{
    private static void Prefill(EngineFallbackRouter router, int limit, int used)
    {
        router.DailyPaidCallLimit = limit;
        for (var i = 0; i < used; i++) Assert.True(router.TryReservePaidCall("Wan", out _));
    }

    [Fact]
    public async Task SingleGen_BudgetCapped_BlocksBeforeSubmit_NoFallbackNoHealthPenalty()
    {
        var veo = new RenderQueueResilienceTests.StubEngine("Veo", true);
        var comfy = new RenderQueueResilienceTests.StubEngine("ComfyUI", true);
        var (state, wan, router) = MakeRouted("unused", veo, comfy);
        wan.FailMessage = null;
        Prefill(router, 5, 5);

        await state.StartAsync(Req());

        Assert.Equal(WanJobPhase.Failed, state.Phase);
        Assert.Equal(0, wan.Calls + veo.Calls + comfy.Calls);   // 프로바이더 제출 0 · 사용자 상한은 우회 사유가 아님
        Assert.False(state.FallbackActivated);
        Assert.Contains(EngineFallbackRouter.BudgetBlockPrefix, state.Error, StringComparison.Ordinal);
        Assert.Null(router.Snapshot("Wan"));
        Assert.Equal(5, router.TodayPaidCalls);
    }

    [Fact]
    public async Task SingleGen_Budget_CountsEverySubmission_IncludingQcSelfHealAndBackoff()
    {
        var (state, wan, router) = MakeRouted("HTTP 503 Service Unavailable");
        var probes = 0;
        state.QualityProbe = (_, _) => Task.FromResult(++probes == 1 ? Frozen : Clean);
        wan.FailMessage = null;
        await state.StartAsync(Req());
        Assert.Equal(WanJobPhase.Completed, state.Phase);
        Assert.Equal(2, wan.Calls);                // 원본 + QC 재생성
        Assert.Equal(2, router.TodayPaidCalls);    // 둘 다 유료 호출

        var (s2, w2, r2) = MakeRouted("HTTP 503 Service Unavailable");   // 일시 장애 → 백오프 재제출 2회
        Assert.Equal(2, r2.TodayPaidCalls);   // 같은 health 파일 · 같은 날 → 영속 카운트 이어받음
        r2.ResetTodayCounter();
        await s2.StartAsync(Req());
        Assert.Equal(WanJobPhase.Failed, s2.Phase);
        Assert.Equal(1 + TransientRetryPolicy.MaxRetries, w2.Calls);
        Assert.Equal(w2.Calls, r2.TodayPaidCalls);
    }

    [Fact]
    public async Task SingleGen_QcSelfHeal_SkippedWhenBudgetExhausted_KeepsClipWithWarning()
    {
        var comfy = new RenderQueueResilienceTests.StubEngine("ComfyUI", true);
        var (state, wan, router) = MakeRouted("unused", comfy);
        wan.FailMessage = null;
        Prefill(router, 5, 4);   // 마지막 1회 — 원본 제출이 소진
        state.QualityProbe = (_, _) => Task.FromResult(Frozen);

        await state.StartAsync(Req());

        Assert.Equal(WanJobPhase.Completed, state.Phase);   // 실패로 버리지 않고 결함 클립 노출
        Assert.Equal(1, wan.Calls);
        Assert.Equal(0, comfy.Calls);
        Assert.True(state.QcBudgetSkipped);
        Assert.True(state.QcDegraded);
        Assert.False(state.QcSelfHealed);
        Assert.StartsWith(WanJobState.QcBudgetSkippedPrefix, state.StatusText, StringComparison.Ordinal);

        state.QualityProbe = (_, _) => Task.FromResult(Clean);
        router.ResetTodayCounter();
        await state.StartAsync(Req());
        Assert.False(state.QcBudgetSkipped);   // 다음 작업에 잔존 금지
    }

    [Fact]
    public async Task SingleGen_QuotaFallback_SkipsPaidEngineWhenCapReached_UsesLocalOnly()
    {
        var veo = new RenderQueueResilienceTests.StubEngine("Veo", true);
        var comfy = new RenderQueueResilienceTests.StubEngine("ComfyUI", true);
        var (state, wan, router) = MakeRouted("Arrearage: quota exhausted", veo, comfy);
        Prefill(router, 5, 4);   // Wan 제출이 마지막 1회 소진 → 실패 후 유료 Veo 로 우회 금지

        await state.StartAsync(Req());

        Assert.Equal(WanJobPhase.Completed, state.Phase);
        Assert.Equal(1, wan.Calls);
        Assert.Equal(0, veo.Calls);
        Assert.Equal(1, comfy.Calls);
        Assert.Equal(5, router.TodayPaidCalls);   // 로컬 렌더는 카운트하지 않음
    }
}
