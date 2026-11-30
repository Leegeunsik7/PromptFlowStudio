# STATUS (2026-11-30)

## 최근 작업 — Phase 4 · Step 4.1: ♻️ 렌더 큐 크래시 복구 · ⏳ 일시 장애 백오프 · 🧯 스트림/부분파일 정리
- 체크포인트: `RenderQueueService.Checkpoint.cs` — 구조 전이마다 `%LocalAppData%\PromptFlowStudio\render_queue_checkpoint.json` 원자 교체(진행률 틱 IO 0) · 버전 단조로 늦은 스냅샷 덮어쓰기 차단 · 합본 그룹 완료 컷 동반 보존
- 복원: Processing → Failed(`이전 세션에서 중단됨` · `WasInterrupted`) · Queued → Pending(자동 디스패치 없음) · 손상 JSON `.corrupt` 격리 후 빈 큐 기동 · `RenderQueue.razor` 배너(🔄 재개 / 🧹 정리)
- 백오프: `TransientRetryPolicy`(408/429/502/503/504 · 순단 · HttpClient 타임아웃 · 숫자 경계 토큰) 최대 2회 1.5s→3.5s, 취소 즉시 중단 · 큐 엔진 실행 + `WanJobState` 생성/다운로드 · 상태 `⏳ 일시적 API 지연 재시도 중 (n/2)…`
- Wan 재제출 가드: TaskId 발번 후 진행 중일 수 있는 폴링 실패는 재제출 안 함(중복 과금 방지)
- 감사 수정: `WanJobState.OnChange` 구독자 예외 격리 · 로컬 복사 `.part` 경유 원자 교체 + 다운로드 Delete→Move 공백 제거 · 오버레이 번인 취소/실패 부분 산출물 삭제(입력 동일 경로 보호) · 0바이트 마지막 프레임 PNG 삭제(I2V 앵커 오염 차단)

## 검증
- Desktop/Tests Release `-m:2 -p:BuildInParallel=false -warnaserror` 0W/0E
- 대상 xUnit 172/172(지정 4클래스 + 신규 `RenderQueueResilienceTests` 26건, MaxCpuCount=2) · 전체 스위트 미실행
- Pluto 9/6/2 불변 · DI 등록 변경 없음(체크포인트는 DI ctor 내부 활성) · 모바일 빌드 미실행(신규 파일 BCL 만)

## 다음
- 실기: 렌더 중 강제 종료 → 재기동 시 배너 · 재개 후 합본 확인
