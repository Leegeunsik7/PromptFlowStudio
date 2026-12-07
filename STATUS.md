# STATUS (2026-12-07) ⚡ 저사양 렌더 마무리 — 5초 기준 CPU/NVENC 라우팅 · 터보 업스케일 선예도 · 터보 CLI 사전 진단
## 병합
- `feat/low-vram-turbo-nvenc`(088d8e1) → `master` `--no-ff` 병합(cb6dcff). `git push` 미실행
## 변경
- ⏱ `GpuEncodeRunner` 스마트 길이 라우팅(`ShortClipThresholdSec = 5.0`): 출력 길이 5초 미만(개별 컷 · 포토 스토리 조각)은 NVENC 를 건너뛰고 원본 libx264 인자로 1회 실행, 5초 이상(전체 합본 · 마스터링)과 길이 불명만 `h264_nvenc`. 길이는 ① 인자의 `-t` / `-frames:v ÷ -r` ② 없으면 `-i` 입력 실측 길이 합(`MediaProbeCache` 공유 · 공용 인스턴스만). 라우팅은 폴백·강등 카운트에 넣지 않음(`ShortClipCpuRuns` 별도)
- 🔬 터보 업스케일 선예도: 합본 해상도가 터보 컷(긴 변 ≤ 768 · 짧은 변 ≤ 432)이고 마스터 필터에 1080p 업스케일이 있을 때만 `cas=strength=0.48`(`TurboQualityChain`), 그 외는 `0.35` 그대로. 2패스·단일 패스 마스터링 양쪽 적용
- ⚡ 사전 진단 ④ 터보 CLI: `LocalEngineDiagnostics.CheckTurboCompat` 가 외부 `comfy_wan_cli.py` 본문에서 `--turbo` · `--encoder` · 768×432 · 8-step · 65프레임을 앱 프로파일과 대조 → `EngineSettingsPanel` 4번째 배지(`data-diag-item="turbo"`). 미발견 Fail · 구버전/불일치 Warn · 일치 Ok. 보조 항목이라 `AllOk` 에는 미포함
## 검증
- Release `-warnaserror` 0W/0E
- 필터 실행만 수행(요청대로): `LowSpecTurboNvencProbeCacheTests` + 인접 `MasteringLoudnessEqSandboxTests` · `LocalEngineProductionTests` = **63/63 PASS**(신규 6건). **전체 xUnit 스위트는 이번에 돌리지 않음**
## 편차 / 미검증
- 터보 컷 판정은 설정 토글이 아니라 합본 해상도 기준 — 터보가 아닌 432p 이하 소스도 1080p 업스케일 시 0.48 적용
- 다중 입력은 길이 합으로 추정 — 짧은 영상 + 긴 BGM 을 한 번에 인코딩하는 작업은 NVENC 로 감(손해는 세션 초기화 ≈ 0.35초)
- 실 ffmpeg/NVENC 재실측 · 앱 UI 육안 확인 · MAUI 빌드 미실행
