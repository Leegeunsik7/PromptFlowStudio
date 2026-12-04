# STATUS (2026-12-04) — 로컬 CLI(ComfyUI) 스토리보드 컷 직렬화 + 프로세스 하트비트
## 증상
- 로컬 CLI(`comfy_wan_cli.py`) 3컷 제작: 컷 #1 완료(~205초) 후 컷 #2 `600초 동안 진행 변화 없음` — 렌더 모드가 Cloud 면 3컷 동시 투입 · CLI 는 생성 중 진행률 20% 고정
## 변경
- `StoryboardQuickStart.IsLocalVideoEngine(key, localCliConfigured)` — ComfyUI/LocalCli 또는 Router/MultiEngine+로컬 CLI; `CutWaitSecondsFor` 가 재사용
- `RenderQueueService.ConcurrencyFor(renderMode, localVideoEngine)` — 로컬 CLI 면 동시 1(컷 직렬); `MainForm` 공급자 결선(Resolve 는 Router 계열만)
- `BatchRenderJob.Heartbeat` — `JobProgress.Report` 가 처리 중이면 진행률 불변이어도 증가
- `EvaluateCutGroup` 서명에 처리 중 컷의 Heartbeat 만 반영(대기 컷은 시계 무관)
- `ComfyUiVideoEngine.HeartbeatWhileRunningAsync` — CLI 프로세스 생존 중 10초마다 Running 보고(20→95%)
## 테스트
- `LocalCli_ThreeCuts_RunSequentially_AndHeartbeatsKeepStallGuardFromTrippingQueuedCuts` · `LocalCli_HeartbeatWhileRunning_ReportsUntilProcessExits_ThenStops`
## 검증
- Release `-warnaserror` 0W/0E(Desktop · Tests → `bin/VerifyRelease`, 앱 실행 중 bin\Release 잠김)
- 대상 xUnit 85/85 PASS · 전체 2032/2033(18분) — 실패 1건 `LiveCommerce_SalesPitch_And_Compliance_Check` 프레임 예산(중앙 틱 22.9ms, 앱 동시 실행 부하) · 단독 재실행 2/2 PASS · 변경 무관
## 불변식
- Pluto 파일/허브 미변경 · DI 신규 등록 없음(모바일은 ConcurrencyProvider 미설정 = 직렬)
