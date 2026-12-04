# STATUS (2026-12-04) — 로컬 CLI 하트비트 · 1200초 상한 · ComfyUI 대기열 정리
## 증상
- 1컷(5초) 로컬 CLI(`comfy_wan_cli.py`) 제작이 600초에 `컷 #1 응답 없음` — 이전 취소분이 ComfyUI 대기열에 남아 새 컷이 뒤에서 대기 + CLI 가 진행률을 내보내지 않음
## 변경
- `StoryboardQuickStart.LocalCliCutWaitSeconds = 1200`(`MaxLocalCutWaitSeconds` 동일) · 클라우드 240초 유지
- `ComfyUiVideoEngine`: stdout `PROGRESS: NN%` 파싱(`TryParseProgressLine`, 할당 0) → 실제 진행률 · 10초 하트비트 10→90%
- `VideoEngineRenderExecutionEngine.InterruptAndClearComfyQueueAsync` — 취소/정체 중단 시 `/interrupt` → `/queue {"clear":true}`(각각 격리 · best-effort · 비차단), 프로세스 트리 킬은 기존 `ProcessRunner` 유지
- `D:\Project\PromptFlowStudioTools\comfy_wan_cli.py`(레포 밖): `PROGRESS: NN%` flush 출력(대기 5 · 실행 10 → 95 · 완료 100), 제출 전 `pfs/` 고아 항목 삭제/중단(`--keep-stale` · `PFS_COMFY_CLEAR_STALE=0` 해제, `--clear-pending` 전체), SIGINT/TERM/BREAK 시 자기 프롬프트 취소
## 테스트
- `LocalCli_StallBudget_Is1200Seconds_CloudStays240` · `LocalCli_TryParseProgressLine_*`(7) · `LocalCli_CancelCleanup_InterruptsThenClearsComfyQueue`(2)
- 직렬 3컷 하트비트 테스트를 컷당 1500초(>1200)로 강화 · 기존 600초 단정 → 1200초
- `comfy_wan_cli.py` py_compile + 스텁 서버 스모크(진행률 단조 · 사용자 항목 보존 · 고아 삭제/중단) OK
## 검증
- Release `-warnaserror` 0W/0E(Desktop · Tests → `bin\Release`) · 대상 xUnit 95/95 PASS · 전체 2043/2043 PASS(18분 20초)
## 불변식
- Pluto 미변경 · DI 신규 등록 없음(MainForm/MauiProgram 무변경)
