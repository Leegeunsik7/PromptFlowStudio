# STATUS (2026-12-25) 📸 포토 스토리 42차 — 아웃트로 덕킹 연장(2패스 선형 유지)
## 기준
- c4c5daa(41차) origin/master = origin/main push 완료 · 이후 3f251c0(42차 코드/테스트) + 이 문서 커밋 · push 안 함
## 원인(41차 `outro_2pass` TP+게인 +1.51)
- 전 컷 자막 → 본편 전체 BGM −8dB 덕킹 · 아웃트로 1.5초는 덕킹 밖 → 첫 프레임에서 BGM 이 솟아 measured_TP −24.76 → −19.88(I 는 −36.19 → −35.39)
- `loudnorm` 선형 조건(TP+게인 ≤ −1.0) 이탈 → 동적 모드 · 덕킹 보존 보장 없음
## 수정(1축)
- `ExtendDuckOverOutro`: 마지막 덕킹 구간이 본편 끝에 닿아 있으면 아웃트로 끝까지 연장(마지막 컷 무덕킹이면 그대로) · 아웃트로 없는 경로 불변
## 실측(`_smoke/pass42/render/ledger42.txt` · 콜드)
- outro_2pass: 569/569 · 24/1 균일 · measured TP −24.76 · TP+게인 −2.76 · 선형 · −13.9 LUFS · TP −2.7 dBTP · 검수 통과
- full_2pass(마스터): 533/533 · measured I −36.19 · TP −24.76(41차와 동일) · −13.7 LUFS · TP −2.7 · 여유 0.2 LU 그대로
- 아웃트로 포함 본편 vs 마스터: 1초 단위 음량 편차 최대 0.16 dB(이동 −0.12) → 덕킹·선형 보존
- duck_contrast(앞 4컷만 자막 · 아웃트로와 무관): TP+게인 −0.80 → 동적 모드 · 덕킹 깊이 2.31 dB(명목 8) — 미수정 · 기록만
## 검증
- 메모리: 시작 RAM 12,434 MB · VRAM 여유 836/8151 MiB → 관련 스위트 후 RAM 7,797 MB(8GB 미만 → 전수 보류)
- Release `-warnaserror` 0W/0E(앱 · 테스트) · 42차 5/5 · 관련 스위트 743/743(MaxCpuCount=2 · MaxParallelThreads=2 · 18분 46초)
- 불변식: 24/1 · 균일 PTS · alimiter 0.75/0.95 체인 불변 · TP ≤ −1.0 · 캐시 키 분리 불변
## 다음
- 전수 xUnit(RAM 여유 확보 후) · 부분 자막 구성의 무덕킹 BGM PLR > 13 dB 선형 이탈(덕킹 2.31 dB) · 2패스 +0.3 LU 원인
