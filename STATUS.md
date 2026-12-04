# STATUS (2026-12-04) — 로컬 GPU(ComfyUI · Wan 2.2 TI2V-5B) 컷 정체 상한 600초
## 변경
- `StoryboardQuickStart`: `MaxLocalCutWaitSeconds=600` · `CutWaitSecondsFor(engineKey, localCliConfigured)` — ComfyUI/LocalCli 직접 선택 또는 Router/MultiEngine+로컬 CLI 구성 시 600초, 그 외(클라우드) 240초
- `Storyboard.razor`: `EngineConfigService` 주입 → 제작마다 `CutWaitGuard(CutWaitSecondsFor(...))`
- 테스트: `CutWaitSecondsFor_*` Theory 7건 · `CutWaitGuard_LocalGpuBudget_DoesNotStallAt240Seconds`
## 검증
- Release `-warnaserror` 0W/0E · 전체 xUnit 2031/2031 PASS(15분 18초)
## 로컬 엔진 설치(레포 밖)
- `D:\AI\ComfyUI_windows_portable` v0.47.0 + ComfyUI-GGUF · torch 2.14.1+cu130 · RTX 5050 sm_120 인식
- 모델 5종 SHA256 검증: Wan2.2-TI2V-5B-Q8_0.gguf · umt5_xxl_fp8 · wan2.2_vae · FastWan 5B LoRA(4-step)
- `%LocalAppData%\PromptFlowStudio\engines.json` VideoCli → `comfy_wan_cli.py`
## 남은 제약
- 모바일 빌드 미검증(공유 파일은 추가형 API만) · 실 Wan 403 실기 재검수
