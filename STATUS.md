# STATUS (2026-12-03) — 스토리보드 내장 무료 BGM 4종 + 앱 내 미리듣기
## 수정
- `BuiltInBgmLibraryService`: 프리셋 ID `blue_hour_ambient` · `future_tech_pulse` · `calm_piano_pad` · `bright_brand_opener`
  - 44.1 kHz 스테레오 16-bit · 20초 · lowpass + 1.5초 페이드 인/아웃 · 우채널 디튠 쉬머
  - FFmpeg `lavfi aevalsrc` 합성 → 부재/실패/불량 WAV 시 순수 C# PCM 폴백(결정적 · 동일 성부 정의 공유)
  - 캐시 `%LocalAppData%\PromptFlowStudio\bgm_presets\<id>.wav` — WAV 헤더 검증 후 재합성 생략
  - 미리듣기 `data:audio/wav;base64` (≈3.5MB · 상한 8MB)
- `StoryboardQuickStart`: `BgmAppliedLabel`(적용됨: 이름 (35% 자동 믹싱)) · `📂 로컬 파일 선택됨` 항목
- `Storyboard.razor` 자막&BGM 카드: 숨김 `<audio>` + `pfsBgmPreview.play/stop` JS interop
  - `▶ 미리듣기`/`⏹ 정지` (무음 선택 시 비활성) · 재생 종료 시 자동 복귀 · 고급 설정 접기/Dispose 시 정지
- `promptflow.js`: `window.pfsBgmPreview`
## 검증
- Desktop/Tests Release `-m:2 -warnaserror` 0W/0E → 표준 `bin\Release\net8.0-windows\PromptFlowStudio.exe` 갱신
- 대상 필터(MultiCut · FFmpegStitch · RenderQueueResilience · TitanRelease) 334/334 PASS · 신규 테스트 8
- Pluto 9/6/2 · DI 변경 없음
## 다음
- 실제 앱에서 4종 청취 확인(음색 튜닝) · 합본 영상 35% 믹스 실청
