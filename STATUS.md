# STATUS (2026-12-02) — Phase 5 · Step 5.4 전체 회귀 · amix 호환 가드 · Pre-Sign 검증

## Phase 요약
- P1–P4.4: Pluto 앵커·QC 자가치유 · 라이브 커머셜 · 렌더 큐 크래시 복구 · 갤러리 일괄 학습/ZIP · 인스톨러/모바일 호환 클로저
- P5.1: 🧬 스타일 복제 / P5.2: 🛡️ 멀티 엔진 우회 / P5.3: 🎞️ 재배치 · ⏱️ 컷 길이 · 🎵 합본 BGM / P5.4: 릴리스 회귀 클로저

## Step 5.4 변경
- `FFmpegVideoStitchService`: `amix` 구버전(ffmpeg < 4.4, `normalize` 미지원) 호환 가드
- `scripts/verify_release.ps1`: `-PreSign` 모드(서명 전 PE/퍼블리시/ffmpeg/매니페스트 점검 → `presign.verify.json` + `.sha256`)
- Tests: FFmpegStitch · StoryboardAudio · RenderQueueResilience · TitanRelease 보강

## 검증
- Tests Release `-m:2 -p:BuildInParallel=false -warnaserror` 0W/0E
- 전체 xUnit 1,819/1,819 PASS — 저메모리 3청크(`--no-build`, MaxCpuCount=1): 613 + 413 + 853 = 1,879 실행(청크1·2 패턴 중복 60건 2회 실행) → 고유 1,819, 실패 0
- `dotnet publish` win-x64 framework-dependent OK · `verify_release.ps1 -PreSign` PRESIGN_OK (PASS 4 · WARN 3 · FAIL 0), `artifacts/release/presign.verify.sha256` 생성

## 다음
- 코드 서명(`build_titan_release.ps1`) 후 post-sign 검증 · 실 ffmpeg로 BGM 루프/페이드 청취 확인
