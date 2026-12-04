# STATUS (2026-12-04) 로컬 엔진 출하 검수 — 렌더 직전 VRAM 선제 회수 · 전체 회귀 · 콜드 스타트 · 실GPU E2E
## 변경
- `ComfyVramKeeper.FlushIfLowAsync`/`PreRenderFlushAsync`: `/system_stats` 여유 VRAM < 4096MB 이면 렌더 전 `POST /free` 1회(미응답·파싱 실패 무동작)
- `ComfyUiVideoEngine`: 워치독 뒤 선제 회수(연속 컷 체인 중 — ActiveCuts>0 · 유휴 해제 예약 — 에는 생략) · `PreRenderFlush` 주입점
- `LocalEngineDiagnostics`: 여유 부족 + ComfyUI 실행 중 → `VRAM 여유 1.9GB (렌더 시 캐시 자동 해제)`(Ok) · ComfyUI 미실행이면 기존 경고 유지
- `ComfyUiLaunchWatchdog.LaunchMinimized` → `ProcessRunner.LaunchExternalMinimized` 단일 관문 경유(직접 `Process.Start` 제거 — TrimGovernance 가드 위반 수정)
- 이전 단계(미커밋) 포함: 자동 기동 워치독 · ReleaseNow · ffprobe 싱크 · UI 토글 4종 · ⚡ 사전 진단
## 검증
- Release `-warnaserror` 0W/0E · 전체 xUnit 2091/2091 PASS(13m49s, 직렬)
- 콜드 스타트 실측: ComfyUI 종료 → 워치독 배치 1회(최소화 창 확인) → 50.3s Ready · 재호출 AlreadyRunning
- 실GPU 2컷(3초·balanced·832x480 → 1080p 마스터) 1차 212.8s 렌더 + 5.3s 합본 / 2차 465.3s + 4.7s
- final.mp4: 1920x1080 h264 24fps + AAC 스테레오 · 6.167s · 3.8MB · SRT 경계 3.083/6.166 = ffprobe 컷 경계
- VRAM: 렌더 중 여유 최저 54MB → 컷 종료 시 7391MB 자동 복귀(ComfyUI 0.47 동적 VRAM) · ReleaseNow 7391→7423MB(+32MB)
## 미검증 / 참고
- 선제 회수 `/free` 는 실측 중 미발동(렌더 전 여유 6.9GB ≥ 4GB) — 단위 테스트로만 검증
- 2차 1컷 373s(1차 123s): 직전 ReleaseNow 의 free_memory 로 RAM 캐시가 비워져 재로딩한 것으로 추정(미확인)
- MAUI 빌드 미실행
