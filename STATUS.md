# STATUS (2026-12-04) — 로컬 Wan 2.2 품질 모드(기업 홍보 고품질 / 빠른 초안)
## 증상
- 4-step FastWan LoRA(CFG 1.0) 렌더가 프레임 간 흔들림/깜빡임 · 네거티브 프롬프트 무시 · 추상 T2V 단어(crane 등) 오해석
## 변경
- `comfy_wan_cli.py`(레포 밖): `--quality high|fast`(기본 high · `PFS_WAN_QUALITY` · `cf`=high 별칭)
  - high: LoRA 미사용 · 20-step UniPC · CFG 5.0 · shift 8.0(T2V)/5.0(I2V 구조 고정) · 흔들림 억제 네거티브 상시 병합 · 안정 촬영 힌트 · 타임아웃 1800초
  - high 후처리: ffmpeg `deflicker=mode=am:size=5` + libx264 crf 16 yuv420p(`--smooth auto|on|off` · 실패 시 원본 유지)
  - fast: 기존 4-step LoRA(CFG 1.0) · VHS 출력 crf 19→16 · `PROGRESS: NN%` 단조 유지(스무딩 91→98→100)
- `LocalVideoQuality`(High/Fast/Normalize) · `EngineConfigService.LocalVideoQualityMode`/`SetLocalVideoQuality`(engines.json "LocalVideoQuality")
- `ComfyUiVideoEngine.BuildQualityTemplate`: comfy_wan_cli 템플릿에만 `--quality {quality}` 자동 추가(명시 템플릿·타 CLI 불변)
- AI 엔진 설정 패널: 「🎞️ 로컬 렌더 품질」 선택(기업 홍보 고품질 20-step · 흔들림 억제 / 빠른 초안 4-step)
- 1200초 컷 정체 상한 · 10초 하트비트 그대로
## 테스트
- `LocalCli_QualityFlag_IsAppendedAndSubstitutedForWanWrapper`(7) · `..._RespectsExplicitTemplate_AndSkipsForeignCli` · `LocalCli_QualityMode_DefaultsHigh_AndPersists`
- py_compile OK · 스텁 그래프 검증(high 20/5.0/uni_pc/LoRA 없음/I2V shift 5.0 · fast 4/1.0/euler/LoRA) · deflicker 실 ffmpeg OK
## 검증
- Release `-warnaserror` 0W/0E(앱 실행 중 잠금 → Desktop `bin\VerifyRelease`, Tests `bin\Verify`) · 대상 37/37 · Pluto/Parity+품질 550/550 PASS
## 불변식
- Pluto 미변경 · DI 신규 등록 없음(MainForm/MauiProgram 무변경)
