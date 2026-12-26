# STATUS (2026-12-26) 📸 포토 스토리 29차 테스트 격리 — 부하 전용 플레이크 원인 제거(테스트 전용)
## 기준
- origin/master = origin/main = c4c5daa(41차) · 로컬 3f251c0 · 3d8db03(42차) · 4c1d438 · a07d85b(43차) + 0fa7d4f(29차 격리 테스트) + 이 문서
- push 조건: RAM ≥ 8,192 MB 에서 전수 xUnit 2청크(Speed!=Slow · Speed=Slow) 0건 실패일 때만 6커밋 일괄 push
## 원인(`Render_WhenMemoryRunsOutMidRender` · 단독 통과 · 전수에서 간헐 동시 2 · 29–48 s)
- 가짜 실행기의 첫 컷 게이트 await 에 ConfigureAwait(false) 없음 → 테스트 메서드에서 동기로 들어온 첫 컷이 xUnit 상한 컨텍스트를 붙잡음
- 부하 중 그 연속이 워커를 기다리는 사이 둘째 컷 메모리 대기(200 ms × 75 = 15 s)가 소진 → 함께 진입(동시 2)
## 수정(`PhotoStoryTwentyNinthPassTests.cs` 만 · 제품 코드 불변)
- 가짜 실행기 await 2곳 `.ConfigureAwait(false)` · `Runner`/`Stitcher` internal 공유
- 신규 `PhotoStoryTwentyNinthPassIsolatedTests`(SerialWallClock): 게시만 쌓고 실행하지 않는 컨텍스트에서 1-B 렌더 시작
  → 동시 1 · 게시 0 · 표본 < 75 · 2 s 미만 단언(실측 6회 424–502 ms · 표본 7 · 게시 0)
- 음성 대조(ConfigureAwait(false) 제거): 10,003 ms 시간 초과 · 표본 100 · 게시 1 → 실패 확인 후 원복
## 검증
- Release `-warnaserror` 0W/0E(앱 · 테스트) · 29차 필터 13/13 × 3회
- 시작 RAM 가용 10,083 MB · 페이지 파일 6,753/32,768 MB 사용 · 커밋 67,463/81,393 MB · VRAM 0/8,151 MiB 사용
- 0.75/0.95 리미터 · 24/1 · 균일 PTS · TP ≤ −1.0 dBTP · `|src:model` 캐시 분리 불변(제품 diff 0)
## 다음
- 전수 xUnit 2청크 → 0건 실패 시 origin/master · origin/main push · 2패스 +0.3 LU 원인
