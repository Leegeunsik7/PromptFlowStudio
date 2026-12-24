# STATUS (2026-12-25) 📸 포토 스토리 43차 — 부분 자막 2패스 선형 유지(덕킹 깊이 복원)
## 기준
- origin/master = origin/main = c4c5daa(41차) · 로컬 3f251c0 · 3d8db03(42차) + 4c1d438(43차 코드/테스트) + 이 문서 · push 안 함(전수 단일 실행 0건 실패 미달성)
## 원인(42차 duck_contrast · 앞 4컷만 자막)
- 무덕킹 BGM 구간이 피크를 쥐어 measured I −29.91 · TP −16.71(PLR 13.2 dB) → TP+게인 −0.80 > −1.0 → `loudnorm` 동적 모드 → 덕킹 8 → 2.31 dB
## 수정(1축 · `FFmpegVideoStitchService.Mastering.cs`)
- `LinearHoldTargetI`: 선형 조건 초과가 ≤ 1 dB 이고 LRA ≤ 11 일 때만 목표 I 를 초과분 + 0.05 dB 낮춤(−14 → −14.25) · 그 외 종전 문자열 그대로
- 마스터 · 아웃트로 2패스 loudnorm 문자열 바이트 동일 · 0.75/0.95 리미터 체인 · 24/1 · 균일 PTS · `|src:model` 캐시 분리 불변
## 실측(`_smoke/pass43/render2/ledger42.txt` · 콜드)
- full_2pass(마스터): 533/533 · TP+게인 −2.57 · −13.7 LUFS · TP −2.7 dBTP(42차와 동일)
- outro_2pass: 569/569 · TP+게인 −2.76 · −13.9 LUFS · TP −2.7(동일)
- duck_contrast: 569/569 · 목표 −14.25 선형 · −14.3 LUFS(42차 −13.9) · TP −2.3 · 덕킹 깊이 7.30 dB(42차 2.31)
## 검증
- RAM: 시작 11,464 MB(VRAM 여유 836/8151 MiB · 페이지 파일 4,404/36,018 MB 사용) → 전수 중 7,393 → 16,430 → 관련 스위트 후 16,002 MB
- 전수 xUnit(HEAD 3d8db03 · 2청크 · MaxCpuCount=2 · MaxParallelThreads=2) 3회: fast 2,764/2,775 · 2,774/2,775 · 2,774/2,775 · slow 47/47 — 매회 다른 간헐 실패(타임아웃 11 · 캐시 키 mtime 틱 1 · 29차 메모리 대기 1), 모두 단독/타회차 통과
- Release `-warnaserror` 0W/0E(앱 · 테스트) · 43차 8/8 + 42차 실 ffmpeg 원장 1/1 · 관련 스위트 627/627(실 ffmpeg 원장 포함 · 14분 45초)
## 다음
- push 여부 결정 · 29차 `Render_WhenMemoryRunsOutMidRender` 부하 의존 플레이크 격리 · 2패스 +0.3 LU 원인
