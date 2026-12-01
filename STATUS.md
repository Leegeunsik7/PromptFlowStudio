# STATUS (2026-12-01) — Phase 5 · Step 5.1 크로스 스튜디오

## Phase 요약
- P1–P4.4: Pluto 앵커·QC 자가치유 · 라이브 커머셜 · 렌더 큐 크래시 복구 · 갤러리 일괄 학습/ZIP · 인스톨러/모바일 호환 클로저
- P5.1: 🧬 갤러리 "이 스타일로 새로 만들기" · 작업실 퀵스타트 장르 칩 · 🕘 최근 성공 프롬프트

## Step 5.1 변경
- `WorkspaceRehydration`: `StyleClonePayload` · `BuildStyleClone`/`LoadStyleClone`(메타 없음/손상 → 갤러리 항목 폴백 · 원본 불변) · 주제/꼬리 분할 · 모델 계열 파싱
- `WorkspaceStarterKit`(신규): 장르 칩 4종(주제 보존·꼬리 교체·멱등) · 최근 성공 프롬프트(👍 학습 우선 · QC 경고/Mock/샘플 제외 · 중복 제거)
- `GalleryMediaService`: 복원/복제 핸드오프 3분 TTL · 마지막 의도 우선 상호 배제 · 복원 사이즈 셀렉터 3종 정규화
- `GalleryViewModel`/`MediaGallery`: 카드·인스펙터·그리드·라이트박스 🧬 버튼 + 🌱 시드 유지 토글
- `Workspace`: 1회 소비 흡수(렌더 중 보류 · 랜덤 시 핀 해제 · 모델 계열 반영) · 1줄 주제 교체 스트립 · 덮어쓰기 전 되돌리기 스냅샷 · 칩/드롭다운은 기존 되돌리기 줄에 병합(세로 증가 0)

## 검증
- Desktop/Tests Release `-m:2 -p:BuildInParallel=false -warnaserror` 0W/0E
- 대상 xUnit 146/146(Rehydration·CompactQc·GalleryQueue·Titan·GalleryMedia) + ReleaseClosureAudit 14/14
- Pluto 9/6/2 불변 · DI 변경 없음

## 다음
- 스토리보드 컷에도 🧬 스타일 복제 진입점(현재 작업실만) · 전체 xUnit 회귀 1회
