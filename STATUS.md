# STATUS (2026-12-02) — Phase 5 · Step 5.2 스마트 엔진 우회

## Phase 요약
- P1–P4.4: Pluto 앵커·QC 자가치유 · 라이브 커머셜 · 렌더 큐 크래시 복구 · 갤러리 일괄 학습/ZIP · 인스톨러/모바일 호환 클로저
- P5.1: 🧬 갤러리 스타일 복제 · 퀵스타트 칩 · 최근 성공 프롬프트 / P5.2: 🛡️ 멀티 엔진 우회 · 엔진 헬스 필 · 스토리보드 🧬 스타일 가져오기

## Step 5.2 변경
- `EngineFallbackRouter`(신규): engine_health.json 롤링 헬스(엔진 16×샘플 40 · tmp→Move 원자 · 손상 복구) · 할당량/불가/QC반복 분류 · 미구성·Mock·시도 엔진 제외 · 홉 2 상한 · 최근 실패 10분 감점 · 토글 기본 ON
- `WanJobState`: 할당량/불가 즉시 보조 엔진 · QC 반복 결함 1회 우회 · 키 미구성 1차 우회 · 인증 오류는 숨기지 않음 · 🛡️ 배지/Reset 정리
- `RenderQueueService.EngineFallback`(신규) + `VideoEngineRenderExecutionEngine`: engine.key/override 메타 · 격리 대신 Queued 우회 · 수동 재시도 시 우회 이력 해제
- `Workspace`: `성공 96% · 평균 18s` 필(엔진별 비교 툴팁) · 🛡️ 엔진 자동 우회 보호 토글 · 전환 배지 · 미니 큐 우회 안내
- `Storyboard`/`StoryboardViewModel`/`GalleryMediaService`: 비소비 최근 스타일(30분) · 4컷 전 컷 멱등 적용/해제 · 화면비→해상도 · 빈 덱 4컷 전개
- DI: `MainForm`+`MauiProgram` EngineFallbackRouter 패리티 · 큐 후보/Mock 억제 결선

## 검증
- Desktop/Tests Release `-m:2 -p:BuildInParallel=false -warnaserror` 0W/0E
- 대상 xUnit 181/181(CompactQc·Rehydration·RenderQueueResilience·MultiCut·Titan) · Pluto 9/6/2 불변

## 다음
- 전체 xUnit 회귀 1회 · 실키 할당량 소진 시나리오 수동 확인
