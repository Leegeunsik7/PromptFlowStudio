# STATUS (2026-12-06) 첫 실 GPU 렌더 직전 현장 엣지케이스 4종
## 변경
- 📝 자막 폰트: `FFmpegVideoStitchService` force_style 이 폰트 파일 미지정·미인식 시 `FontName=Malgun Gothic` 고정(기존 반영 확인) — 회귀 테스트 추가
- ⏱ `ComfyUiVideoEngine`: CLI 대기가 무기한이던 것을 `LocalRenderTimeout`=1800초(≥`MinLocalRenderTimeoutSeconds` 1500) 연결 CTS 로 상한. 초과 시 프로세스 종료 → Failed("렌더 타임아웃"), 사용자 취소(Canceled)와 구분
- 🚀 `Start_PromptFlowStudio.bat`: `@echo off`·`chcp 65001 >nul`·`start "" /D … exe` 이미 반영 확인 — 계약 테스트 추가
- 🖼️ `EngineSettingsPanel.razor`: 아웃트로 로고 `🖼️ 로고 파일 선택` 버튼 + 다크 네이비 썸네일 미리보기(data URI, 경로 변경 시 1회 읽기·2MB 상한) + 파일명/부재 표시
## 검증
- Release `-warnaserror` 0W/0E
- 필터 xUnit 119/119 PASS (ProductionDeliveryKit · LocalEngineProduction · EngineRouting* · StoryboardRenderPipelineE2e)
## 미검증 / 참고
- 전체 스위트 미실행(필터만) · 타임아웃 실발화 경로는 단위 테스트 없음(상수 계약만)
- 미리보기 UI 실기 · MAUI 빌드 미실행
