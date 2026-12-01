# STATUS (2026-12-01) — Phase 1–4 릴리스 클로저

## Phase 요약
- P1: Pluto 자동 비주얼 앵커 · 렌더 후 QC 자가치유 · 갤러리 메모리 부트스트랩 · 워크스페이스 5s QC · 멀티컷 스토리/릴스
- P2: 라이브 커머셜(학습 메모리·브랜드 앵커·24/7 루프) · 로그인 배경 · 학습 브레인 관리 UI · 샷 스케일 리듬 · 큐 ETA · 브랜드 프리셋
- P3–4.3: 렌더 큐 크래시 복구 체크포인트·일시 장애 백오프 · Pluto 이중언어 규칙 점수·JSON 백업 · 갤러리 일괄 학습/ZIP/삭제/디스크 요약
- P4.4: 인스톨러·번들 무결성 · 모바일 공유 코드 호환 정적 잠금 · 정상 종료 체크포인트 플러시

## Step 4.4 변경
- `PromptFlowStudio.csproj`: `graphify-out/**` Content/None 제외(퍼블리시·인스톨러로 2035개 개발 파일 누수 차단)
- `build_titan_release.ps1`: 서명 전 런타임 자산(wwwroot·_pfs·appsettings) 누락/개발 산출물 누수 가드(종료 23/24)
- `RenderQueueService.Dispose`: 처리 중 작업 Queued 복귀 + 체크포인트 동기 플러시(재기동 '중단됨' 오판 제거)
- `EnableCheckpoint`: 직전 크래시 `.tmp` 고아 회수
- `ReleaseClosureAuditTests`(14): FFmpeg 경로 정합·개발 PC 경로 0·모바일 링크 Services/Razor 데스크톱 전용 참조 0·플러시/고아 회수

## 검증
- Desktop/Tests Release `-m:2 -p:BuildInParallel=false -warnaserror` 0W/0E · 전체 xUnit 1767/1767 통과(MaxCpuCount=2 · 8m47s)
- 모바일 실빌드 불가(Android SDK 미설치 XA5300 · iOS 워크로드 없음) → 정적 컴파일 그래프 테스트로 대체
- Pluto 9/6/2 불변 · DI 변경 없음

## 다음
- Android SDK 설치 PC에서 `-p:TargetFrameworks=net8.0-android` 실빌드 · 실 인스톨러 ISCC 컴파일 후 verify_release.ps1
