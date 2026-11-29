# STATUS (2026-11-29)

## 최근 작업 — Step 5: 설정 · PLUTO CORE 로그인 배경 원클릭 결선
- 🎬 `LoginBackgroundService`(신규 · DI 양쪽): MP4 검증(존재·.mp4·16KB 이상·읽기·`ftyp`) → 미디어 루트 밖 파일은 `_branding/login_bg_{시각}.mp4` 관리 사본 · `login_background.json` 원자 저장 · 파일 소실/손상 시 기본 배경 + 경고
- ⚙️ 관리자 설정 `🎞️ 로그인 배경` 탭(`?tab=loginbg`): 15초 앰비언트 우선 후보 · 📂 MP4 찾기 · 16:9 무음 루프 미리보기 · 💾 저장 · ↩️ 기본 배경으로 복원
- 🖼️ 갤러리 15초 클립 호버 퀵 액션 `🎬 로그인 배경으로` → 설정 탭 미리 선택(`&bg=`)
- 🔐 로그인: 지정 영상 재생 · `@onerror` → 기본 영상 → 그라디언트 폴백 · 로그인 직후 `<video>` 언마운트(핸들 해제)
- 🎞️ `MultiCutContinuity.Apply`: 학습 앵커 우선 → seed 보충(`PlutoStudioGuidance.PickAnchors` 공유)
- 자율 발견 수정: 미디어 루트 밖 MP4 는 WebView2 에서 재생 불가(file://) → 관리 사본 · 0바이트/비 MP4 저장 차단 · 저장 중복 클릭(서비스 Interlocked + 버튼 비활성) · 복원 전 미리보기 언마운트(공유 위반 방지) · 매 저장 고유 파일명(재생 중 덮어쓰기 충돌 방지) · 대형 미디어 폴더 스캔 상한(4000)·백그라운드
- Pluto 9/6/2 · DI 패리티 유지

## 검증
- Release `-m:2 -p:BuildInParallel=false -warnaserror -p:NuGetAudit=false` 경고 0 / 오류 0 (Desktop · Tests · bin/Release — 앱 미실행)
- `SettingsLoginBackgroundTests` 19건 포함 관련 필터 73/73 통과
- 전체 xUnit 회귀 1650/1650 통과(exit 0 · `MaxCpuCount=2` · 11분 9초)
- Mobile 빌드 · 실앱 시각 확인 미실행
