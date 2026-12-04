# STATUS (2026-12-05) 실전 프로덕션 보완 5종 — 절전 방지 · 재합성 · 자막/아웃트로 · 구성 프리셋 · 결과 폴더
## 변경
- ☕ `RenderWakeLockService`: `SetThreadExecutionState(ES_CONTINUOUS|SYSTEM|DISPLAY)` 참조 카운트 · 전용 스레드(스레드 귀속) · `using` 해제 · 비-Windows 스텁 → `VideoEngineRenderExecutionEngine.WakeLock`(단일/배치 컷) + 재합성 중 결선, DI 데스크톱/모바일
- 🎬 Storyboard `[🎬 기존 컷으로 즉시 재합성]`: 완료 컷 mp4 존재 검증(`StoryboardRestitch`) → `TryStitchWithExtrasAsync` 마스터링 합본만 재실행(AI 재생성 없음)
- 📝 자막 force_style: `BackColour=&H73000000` · `BorderStyle=3` · `Outline=6` · `MarginV=68`
- 🏁 `BrandOutro`(기본 OFF · engines.json `LocalRender.EnableBrandOutro/로고/기업명/슬로건`) → 자막 번인 뒤 1.5초 다크 네이비 카드(로고 중앙 · textfile drawtext · 페이드 · 무음 패드) concat, 실패 시 원본 유지 · `EngineSettingsPanel` 토글/입력
- 💾 `StoryboardPresetService`(JsonNode · 스키마 검증 · 원자 저장 `{MediaRoot}/presets/*.pfspreset.json`) + `[💾 구성 저장]/[📂 구성 불러오기]` · `[📁 결과 폴더 열기]`(explorer /select)
- 이전 미커밋 포함: ComfyUI 워치독 대기 45s → 90s
## 검증
- Release `-warnaserror` 0W/0E · 전체 xUnit 2112/2112 PASS(13m19s, 직렬 · 신규 21)
- 실 ffmpeg 스모크: 2s 본편 + 아웃트로 → 3.5s · 1280x720 + AAC · 로고/한글 문구 프레임 육안 확인
## 미검증 / 참고
- 앱 UI 실기(버튼 클릭 · 실GPU 재합성 소요시간 · 절전 차단 `powercfg /requests`) 미실행
- MAUI 빌드 미실행
