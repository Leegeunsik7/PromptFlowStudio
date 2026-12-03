# STATUS (2026-12-03) — 100MB 참조 사진 · 빠른 썸네일 · 컷별 광고 자막 · 설정 요약 필
## 수정
- `StoryboardQuickStart.MaxReferenceImageBytes = 100MB`(MaxThumbBytes 동일) — /storyboard 컷 사진 · 워터마크 로고 · /workspace 참조 이미지 상한 6/8/32MB → 100MB
- 썸네일 data URI: 1MB 초과 원본은 System.Drawing 으로 가로 ≤ 640px JPEG(q82 · EXIF 방향 보정) 축소 · 디코드 불가 대용량은 null
- `PrepareRenderReference`: Wan 업로드 상한(32MB) 초과 원본 → 옆에 `{stem}_render.jpg`(4K q92 → 2560 q85 → 1280 q75 사다리) · 원본 보존
  - 컷 사진은 저장 후 백그라운드에서 렌더 사본 + 썸네일 캐시 예열(렌더 스레드 블록 없음)
- 컷 카드 `광고 자막 (선택)` 입력 → `cut.Caption`(기존 `ApplyStitchCaptions` 결선) · 비우면 대본 → 프롬프트 요약 자동
- `⚙️ 고급 설정` 옆 요약 필 `AdvancedSettingsSummary`(예: `16:9 가로 · 자막 ON · BGM 없음`)
- 테스트: 신규 `MultiCutTransitionModeTests.PhotoUpload100Mb`(7)
## 검증
- Desktop/Tests Release `-m:2 -warnaserror` 0W/0E → `bin\Release\net8.0-windows\PromptFlowStudio.exe` 갱신
- 대상 필터(MultiCut · FFmpegStitch · RenderQueueResilience · TitanRelease) 343/343 PASS
- Pluto 9/6/2 · DI 변경 없음 · `WanApiService.MaxUploadImageBytes`(32MB) 불변
## 남은 제약
- WebP 원본은 GDI+ 디코드 불가 시 6MB 이하만 원본 썸네일 · 32MB 초과 WebP 는 렌더 사본 미생성(업로드 단계 안내)
