# STATUS (2026-12-05) BGM·자막·아웃트로·재합성 엣지케이스 마무리
## 변경
- 🏁 `FFmpegVideoStitchService.StitchCutsAsync`: 아웃트로 ON + BGM → BGM 믹싱을 아웃트로 덧붙임 '이후'로 이동, 길이 = 본편 + 1.5초 → BGM이 아웃트로 끝까지 이어지고 마지막 1.5초 `afade=t=out`. 아웃트로 실패 시 본편 길이로 믹싱, OFF 시 기존 순서 유지
- 🎬 재합성: 이미 `TryStitchWithExtrasAsync` 단일 경로(워터마크 크롭 · 시네마틱 색보정 · 자막 백드롭 번인 · BGM · 아웃트로) 호출 확인 → 소스 마커 테스트로 고정
- 🔎 `BrandOutro.FindDefaultLogo`: 실행 폴더 → 상위 5단계 `logo*.png`(서수 첫 파일) · `EngineSettingsPanel` 아웃트로 ON + 로고 비어 있으면 자동 채움
- 🏢 `StoryboardPresetService.DefaultCorporateTemplate`(3컷 구도 · 1줄 자막 · `blue_hour_ambient` BGM 35% · 자동 자막) + `HasSavedPresets` → `[📂 구성 불러오기]` 저장 파일 없으면 기본 템플릿 즉시 적용, `[🏢 기본 템플릿]` 버튼 추가
## 검증
- Release `-warnaserror` 0W/0E
- 필터 xUnit: ProductionDeliveryKit·Stitch·BrandOutro·MultiCutTransitionMode·StoryboardRenderPipelineE2e 291/291 PASS, Preset·EngineSettings 67/67 PASS (신규 3)
## 미검증 / 참고
- 전체 xUnit 스위트 미실행(요청대로 필터만)
- 실 ffmpeg로 BGM+아웃트로 합본 청취 확인 · 앱 UI 실기 · MAUI 빌드 미실행
