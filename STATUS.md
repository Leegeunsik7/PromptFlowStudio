# STATUS (2026-12-07) 🎬 첫 GPU 렌더 직전 마감 — Undo 포커스 가드 · 저해상도 AI 영상 카드 cas 0.48 · 사전 스모크
## 기준
- `master` 2837bd5 위 커밋 · `origin/master` + `origin/main` 동기화
## 변경
- ↩ `promptflow.js` `pfsPhotoStoryUndoGuard`: `[data-photo-story]` 안 INPUT(텍스트형)·TEXTAREA·contenteditable 포커스 시 Ctrl+Z/Y/Shift+Z 를 window 캡처 단계에서 전파 차단(preventDefault 없음 → 브라우저 텍스트 되돌리기). 카드 그리드·배경·슬라이더·체크박스는 카드 히스토리 Undo/Redo 유지
- 🔬 `PhotoStoryComposer.IsLowResAiVideoCard` + `BuildFinishChain(.., lowResAiVideo)` + `BuildVideoClipArgs(.., lowResAiVideo)`: 영상 카드 소스 ≤768×432(세로형 포함)면 클립 마감 `gradfun → cas 0.48`. 스틸·고해상도 영상·해상도 불명·⚡프리뷰는 종전대로
- `PhotoStoryService.VideoSourceProber`(기본 = `MediaProbeCache` 통합 프로브, 영상 카드만 · 실패 = 0.35)
- 🧪 `Verify_Before_First_Run.bat`: ① Release exe ② `comfy_wan_cli.py` + `--turbo`/`--encoder` ③ `h264_nvenc` 1초 720p 실인코딩 · 종료코드 = FAIL 수
## 검증
- Release `-warnaserror` **0W/0E**
- 필터 테스트(PhotoStory · ZeroTrust · Mastering · Turbo): **196/196** · (LowSpec · Stitch): **114/114** PASS
- 신규 회귀 3건(`PhotoStoryNextGenTests`): `LowResAiVideoCard_UsesTurboSharpen048_StillsAndHighResVideoKeep035` · `Render_LowResAiVideoCard_GetsCas048_HighResVideoAndStillsKeep035` · `PromptflowJs_PhotoStoryUndoGuard_LetsTextInputsKeepNativeUndo`
- 스모크 배치 실측: 3항목 OK · 0.93초 · exit 0
## 편차 / 미검증
- 포토 스토리 영상 카드는 여전히 `.mp4`만 수용(`.mov`/`.mkv` 미지원 · 판정은 `IsVideo` 기반이라 확장 시 자동 적용)
- 전체 스위트 미실행(직전 2,359/2,359 기준) · JS 가드 실브라우저 육안 확인 · MAUI 빌드 미실행
