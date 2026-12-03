# STATUS (2026-12-03) — 스토리보드 쿼터 실패/정체 시 무한 대기 차단
## 원인
- 컷 #1(I2V) 성공 · 컷 #2/#3(T2V) `AllocationQuota.FreeTierOnly` 403 — 라이브 폴링은 `Done+Failed>=Total`일 때만 종료 → 형제 컷이 Processing이면 「완료 1/3 · 경과 1818초」 무한 대기
## 수정
- `StoryboardQuickStart`: `MaxCutWaitSeconds=240` · `CutWaitOutcome`/`CutWaitVerdict`/`CutWaitGuard`(그룹 상태 서명 무변화 → 정체, 큐 일시정지 시 리셋) · `EvaluateCutGroup`(Failed/Cancelled/쿼터 안내 즉시 실패) · `IsQuotaExhausted` · `CutFailureMessage`/`CutStallMessage` · `WaitForCutsAsync`
- `Storyboard.razor`: `TryAbortCutWait()` — 폴링 틱마다 판정, 중단 시 `CancelJobGroup`(대기/처리 중 형제만 취소, 완료 컷 MP4 보존) + 「⛔ 컷 #N 렌더 실패: 무료 할당량 소진…」 배너 · 사용자 ⏹ 중지 시 배너 생략
## 검증
- Release `-m:2 -warnaserror` Desktop/Tests 0W/0E (`bin\Release\net8.0-windows\PromptFlowStudio.exe` 갱신)
- 필터 테스트(StoryboardRenderPipelineE2e · MultiCutTransitionMode · RenderQueueResilience) 260/260 PASS · 신규 5건
## 선행 미커밋 작업(17:07~17:27, 1컷/4컷 렌더 파이프라인 복구)
- `OutputPath`=storyboard_cuts · 원격 URL 산출물 Failed · 1컷 최종 저장 · 수동 컷 편집 보호 — 본 수정이 그 위에 빌드됨
## 남은 제약
- 실 Wan 403 실기 재검수 필요 · 모바일 빌드 미검증(공유 파일은 추가형 API만)
