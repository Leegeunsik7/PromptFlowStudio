# STATUS (2026-12-02) — Phase 6 · Step 6.4 릴리스 버전 정렬 · 서명 전 패키지 검증 · 전체 회귀

## Phase 요약
- P1–P5: Pluto 앵커·QC 자가치유 · 렌더 큐 복구 · 스타일 복제 · 멀티 엔진 우회 · 합본 BGM · 릴리스 회귀 클로저
- P6.1 멀티 컷 자동 자막 / P6.2 🎭 캐릭터 뱅크 / P6.3 💰 일일 호출 상한 / P6.4 릴리스 클로저

## Step 6.4 변경
- `PromptFlowStudio.csproj` Version/Assembly/File `16.4.0` — `build_titan_release.ps1 $AppVersion` 와 정렬
- `verify_release.ps1 -PreSign`: `-ExpectedVersion`(미지정 시 csproj `<Version>`) · ProductVersion(`+sha` 제거) 불일치 FAIL
- `ReleaseClosureAuditTests`: csproj ↔ 릴리스 스크립트 버전 · PreSign 버전 고정 회귀 잠금
- `PlutoAdaptiveRankerTests`: 재적재 인스턴스에 고정 시계 공유 — 실시계 반감기 감쇠로 날짜 경과 후 실패하던 시한폭탄 수정

## 검증
- Desktop/Tests Release `-m:2 -p:BuildInParallel=false -warnaserror` 0W/0E
- 전체 xUnit 3청크(클래스 접두 A–L / M–P / Q–Z·ZzCrowdProbe, 상호 배타) 386 + 820 + 664 = 1870 = 목록 전체(중복 0)
- 청크 2 의 1건(Pluto 시한폭탄) 수정 후 해당 클래스 재실행 PASS → 전량 통과
- 리포 로컬 퍼블리시(win-x64) + `verify_release.ps1 -PreSign` exit 0 · ProductVersion 16.4.0 일치

## 다음
- Phase 7 · Step 7.1 🎬 시리즈 자동 구성 + 🔗 연속 프레임 체이닝
