# STATUS (2026-12-03) — 작업실 프롬프트 2500자 + 첫 화면 미리보기 제거
## 수정
- `Workspace.razor` 메인 프롬프트 `maxlength` 800 → 2500 · 글자 수 표시 `n / 2500`(원문 길이 · 상한 도달 시 빨강)
  - 기존 표시는 Wan 합성 프롬프트(800 절삭) 기준이라 800/800 고정처럼 보였음
- `WorkspaceGenerationReadiness.PromptInputMaxChars = 2500`
- "첫 화면 미리보기" 패널 제거(참조 이미지와 무관한 Gemini 스틸 노출)
  - 마크업/CSS `.ws-ffp*` · `_ffp*` 상태 · 생성/적용/지우기 메서드 · CTS 해제 쌍 정리
  - 컷 1 시작 프레임 = 사용자 참조 이미지만 · 자동 첫 프레임 시드(`ResolveAutoAnchorAsync`)와 안내(`_anchorMsg`)는 유지
- 테스트: 신규 `MultiCutTransitionModeTests.WorkspacePromptLimit`(2) · 미리보기 마커 3개 파일 갱신
## 검증
- Desktop/Tests Release `-m:2 -warnaserror` 0W/0E → `bin\Release\net8.0-windows\PromptFlowStudio.exe` 갱신
- 대상 필터(MultiCut · RenderQueueResilience · TitanRelease · WorkspacePanelCleanup · FirstFramePreviewFallback) 355/355 PASS
- Pluto 9/6/2 · DI 변경 없음
## 남은 제약
- Wan 서버 전송 상한 800자(`WanApiService` · `PromptSynthesizerService.MaxCharacterLimit`) 유지 — 800자 초과분은 전송 시 절삭
  - 모델별 상한 확인 후 별도 결정 필요
