# STATUS (2026-12-02) — Phase 7 · Step 7.1 🎬 시리즈 자동 구성 · 🔗 연속 프레임 체이닝

## Phase 요약
- P1–P5 Pluto·QC 자가치유·렌더 큐·엔진 우회·합본 BGM / P6 자막·🎭 캐릭터 뱅크·💰 호출 상한·16.4.0 릴리스 클로저
- P7.1 시리즈 오토파일럿(캐릭터 뱅크 → 기승전결 3/4컷) + 마지막 프레임 체이닝

## Step 7.1 변경
- `SeriesAutopilotPlanner`(MultiCutContinuity.cs): 앵커+한 줄 전제(한/영) → 기·승·전·결(3컷=기·전·결) · 한/영 캡션 · 컷 원문 ≤480자(Apply 후 Wan 800자 내) · 결정적 · 제어문자 정리
- `StoryboardViewModel`: `ApplySeriesAutopilot`(슬롯 시드 → 기존 MasterSeed → 결정적 시드) · `UndoSeriesAutopilot` · `ChainLastFrame` → `LastFrameChain` 메타
- `RenderQueueService.ChainStoryboardCutAsync`: 스토리보드 그룹 완료 컷 마지막 프레임 → 다음 Queued 컷 I2V 참조(듀레이션 그룹 경로와 분리)
- `/storyboard`: 전제 입력 · 3/4컷 · `🎬 시리즈 자동 구성`(작성 컷 있으면 2단 확인) · `🔗 연속 프레임 체이닝` · `↩ 되돌리기`
- 자율 발견 보강: 💰 `RemainingPaidCalls` + 전송 시 남은 호출 < 컷 수 경고 · 🎯 지워진 앵커 이미지 T2V 전송(경고) · 기존 컷 덮어쓰기 확인/되돌리기

## 검증
- Desktop/Tests Release `-m:2 -p:BuildInParallel=false -warnaserror` 0W/0E
- 지정 필터(MultiCutTransitionMode·WorkspaceCompact·RenderQueueResilience·TitanRelease) 252/252 PASS(신규 13건) · 인접 StoryboardSync 등 25/25
- Pluto 9/6/2 · DI 등록 미변경(신규 서비스 없음) · 모바일 빌드/UI 육안 확인 미실행

## 다음
- 실 앱에서 체이닝 I2V 실렌더 확인 · 모바일 빌드
