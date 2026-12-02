# STATUS (2026-12-02) — Phase 6 · Step 6.3 💰 일일 유료 API 호출 상한 보호

## Phase 요약
- P1–P5: Pluto 앵커·QC 자가치유 · 렌더 큐 복구 · 스타일 복제 · 멀티 엔진 우회 · 합본 BGM · 릴리스 회귀 클로저
- P6.1 멀티 컷 자동 자막 / P6.2 🎭 캐릭터 뱅크 / P6.3 💰 일일 호출 상한 가드

## Step 6.3 변경
- `EngineFallbackRouter`: `engine_health.json` 에 로컬 날짜 카운터(엔진별·합계) · `DailyPaidCallLimit`(기본 100 · 5~5000 · 0=무제한) · `EnforceDailyCallCap` · `TryReservePaidCall`/`HasPaidBudget`/`ResetTodayCounter` · 자정 자동 롤오버
- `EngineFailureKind.Budget`: 분류 최우선 · 우회/헬스 감점/일시 장애 재시도(Transient·CutRetry) 모두 제외 · 상한 시 유료 엔진 우회 후보 제외
- 실행 어댑터 `BudgetGuard`(DI 양쪽): 체크포인트 재사용·회로 차단 이후 예약 · 컷 재시도 시도마다 예약 · 차단 시 탐침 슬롯 반납
- `WanJobState`: 백오프 재제출·QC 재생성·우회 홉 모두 제출마다 예약 · 상한 시 QC 재생성 생략 → 클립 보존
- `RenderQueueService`: 상한 차단 = Failed(격리 X) · 상한 시 QC 재큐 생략
- UI: Workspace `💰 오늘 호출 N/M` 필(80% 호박 · 상한 빨강) · Settings › 영상(Wan) 상한/무제한/강제/오늘 초기화 1행

## 검증
- Desktop/Tests Release `-m:2 -p:BuildInParallel=false -warnaserror` 0W/0E
- 지정 필터(WorkspaceCompact·RenderQueueResilience·TitanRelease) 173/173 PASS(신규 Budget 21건 포함)
- 모바일 빌드 미실행 · UI 육안 확인 미실행 · Pluto 9/6/2 미변경

## 다음
- 실 앱에서 필 색상·설정 행 육안 확인 · 전체 xUnit 회귀
