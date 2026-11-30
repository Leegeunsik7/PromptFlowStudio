# STATUS (2026-11-30)

## 최근 작업 — Phase 2 · Step 2.5(최종): ⏹️ 라이브 이탈 자동 중지 · 💾 브랜드 프리셋 · 🌗 로그인 오버레이
- 라이브: `LiveStudioViewModel.StopOnLeave`(기본 ON) 토글 · `OnPageLeave`/`OnPageEnter` — ON 이면 페이지 Dispose 시 타이머 정리 후 중지, OFF 면 백그라운드 송출 유지 배지
- 커머셜: `CommercialBrandService` 프리셋 저장/불러오기/삭제(`%LocalAppData%\PromptFlowStudio\commercial_brand_presets.json`, 경로 주입 가능) · VM `SaveCurrentAsPreset`/`LoadPreset`/`DeletePreset` · 스튜디오 칩 UI
- 로그인: `LoginBackgroundService.OverlayOpacityPercent`(20~85 · 기본 55 · 원자 저장) · 설정 슬라이더 실시간 미리보기(+샘플 폼) · `Login.razor` 베일에 동일 opacity 적용
- 감사 수정: 라이브 시작/중지/이탈 `_lifeGate` 직렬화 + 대기 틱 세션 재확인 · 로그인 배경 복사 실패/취소 시 `.part` 잔존 → finally 정리, 설정 저장 실패 시 고아 관리 사본 삭제, Persist 실패 시 `.tmp` 정리 · 프리셋 이름 정규화/필드 상한/50개 상한 · 손상 JSON `.corrupt` 보존(덮어쓰기 방지) · 고유 임시파일 원자 교체 + 실패 시 메모리 롤백 · `?tab=loginbg` 직결 진입 시 슬라이더 동기화

## 검증
- Desktop/Tests Release `-m:2 -warnaserror` 0W/0E
- 전체 xUnit 1700/1700 (MaxCpuCount=2, 11m46s) · 신규 `FinalPolishLiveCommercialLoginTests` 포함
- Pluto 9/6/2 불변 · DI 등록 변경 없음(DI 해석 테스트로 확인) · 모바일 빌드 미실행(공유 변경은 BCL 만)

## 다음
- 실기: 슬라이더 드래그 시 미리보기 반응 · 라이브 화면 이탈/복귀 시 배지 육안 확인
