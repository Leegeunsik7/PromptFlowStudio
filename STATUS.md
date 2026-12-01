# STATUS (2026-12-01)

## 최근 작업 — Phase 4 · Step 4.3: ☑️ 미디어 앨범 일괄 선택 액션 · 💽 디스크 점유 요약 · 감사 보강
- `☑️ 일괄 선택` + `전체 선택/해제` · 1개 이상 선택 시 sticky 일괄 액션 바(`data-gallery-batch-bar`)
- 👍 `LearnChecked`: Mock/스냅샷/샘플/이미 학습 건너뜀 · 동일 레시피 1회 기록(멱등) · 항목별 예외 격리 · 결과 `추가/건너뜀/실패`
- 📦 `ExportItemsToZip(Async)`: `MediaRoot\exports\album_batch_시각.zip` · `.part` 원자 이동 · 엔트리 `이름 (2).mp4` 중복 해소 · 기존 ZIP 비덮어쓰기
- 🗑️ 일괄 삭제(Checked/Mock/Search) 전 호버·인스펙터·라이트박스 `<video>` 전부 언마운트(`ReleaseAllPlayersAsync`)
- 💽 헤더 `총 N개 · 1.42 GB`(미디어+.meta.json+.poster.jpg 실측 · 스레드풀 · 목록 구성 변경 시에만 재계산)
- 감사 수정: 필터/검색/칩 변경 시 숨겨진 체크 자동 해제 · 사이드카 잠금 시 유령 카드 방지(영상 삭제 후 사이드카 실패 비치명 + 재시도) · 빈/취소 ZIP 미생성(.part 정리)

## 검증
- Desktop/Tests Release `-m:2 -p:BuildInParallel=false -warnaserror` 0W/0E
- 대상 xUnit 192/192(지정 4클래스 + SuiteRefineQuoteResolutionSelectTests, MaxCpuCount=2) · 전체 스위트 미실행
- Pluto 9/6/2 불변 · DI 변경 없음 · 모바일 빌드 미실행(공유 파일 수정 — BCL만 사용)

## 다음
- 실기: 재생 중 클립 포함 일괄 삭제 · 4K 다수 ZIP 내보내기 진행/취소 확인
