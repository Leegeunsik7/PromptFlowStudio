# STATUS (2026-12-02) — 스토리보드 UX 단순화 · 즉시 렌더 실행
## 변경
- `Storyboard.razor` 기본 화면 = 히어로 카드(주제/유튜브 URL/로컬 영상 통합 입력 · ✨ 15초 시퀀스 자동 구성 · 🎬 지금 바로 동영상 생성) + 슬림 컷 카드(썸네일 · 프롬프트 · 3초/5초 · `세부 옵션` 접힘)
- 아기 프리셋 · 바이럴 훅 · Long→Shorts · 8플랫폼 덱 · 미니 타임라인 · 스토리 아크 · BGM/자막/캐릭터 뱅크 등 전부 `⚙️ 고급 연출·후반 설정`(`_showAdvancedPanels=false`)으로 이동 — 메서드·테스트 마커 보존
- `StoryboardQuickStart`(순수 BCL · Services/Render): 입력 판별 · 텍스트 → 3컷×5초 덱(↩ 되돌리기) · 엔진 준비도 · 큐 재개 · N컷 자동 합본 판정 · 진행 라벨

## 정체 원인 · 수정
- 자동 합본이 정확히 4컷일 때만 실행 → 3컷 15초 덱은 3/3 완료 후 영원히 미합본 ⇒ 전송 그룹 실제 컷 수(2~8)로 판정 + ◀/▶ 순서 반영
- 큐 일시정지(수동·VRAM·디스크) 시 `EnsureWorker` 미기동 → 0/3 정체 ⇒ 생성 클릭 시 `ResumeQueue` 즉시 재개 · 진행바에 ▶ 큐 재개 버튼
- 엔진 미구성(키 없음) 시 컷별 실패만 남음 ⇒ 클릭 시 사전 점검 배너 + ⚙️ 설정 1클릭 링크
- 완성 시 `✅ 15초 영상 완성!` 배너: ▶ 바로 재생 · 🎞️ 로그인 배경 적용(settings?tab=loginbg) · 📂 폴더

## 검증
- 앱 미실행 · Desktop/Tests Release `-m:2 -warnaserror` 0W/0E
- 대상 필터(MultiCutTransitionMode·RenderQueueResilience·TitanRelease) 285/285 PASS · 관련 스토리보드 29/29 PASS · 신규 테스트 15
- Pluto 9/6/2 · DI 변경 없음

## 다음
- 실기기 육안 확인(히어로 → 생성 → 합본 배너) · 전체 회귀 1회
