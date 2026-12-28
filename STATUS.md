# STATUS (2026-12-28) ✅ 46차 — 라우드니스 정확 캐시 + 리듬 배치 톤/목표 길이 · BGM 교체 감쇠 힌트 제거 · push 보류
## 기준
- 부모 24e45e2(45차) · 납품 불변식 유지(24/1 균일 PTS · alimiter 0.75 + 0.95 · TP ≤ −1.0 · |src:model · 2pass-r128)
- 변경: `LoudnessMeasureCache`(정확 키만) · Mastering 측정 캐시 · `ArrangeRhythm(count, tone, targetSec)` · `TargetSeconds` · VM · razor 🎯 입력 · 하네스 · 46차 테스트 29
## 감쇠 힌트 제거 — BGM 교체 = 45차 순서 결정적 재측정
- 삭제: `ComputeSfxHintKey` · `Try/StoreSfxTrimHint` · `LastSfxTrimFromHint` · 효과음 마스터 병렬 힌트 측정 · Composer "효과음 감쇠 … dB 재사용" · 하네스 hint 열
- 테스트: BGM 교체 = 캐시 없는 콜드와 같은 측정 순서·같은 그래프(0 → 10.3 → 14.7 dB · 3회 · 적중 0) · 원래 BGM 복귀 = 적중 3 · 감쇠 0 선형 = 1회 · 선형 불가 = 2회 · 힌트 멤버 부재(리플렉션)
## eval46b(콜드 출력 · 실 ffmpeg · 깊이 pass40 · 타 저장소 빌드/테스트 동시 · 렌더 CPU 76–96%)
- r3 BGM 교체: 측정 4회/3.65 s · 적중 0 · 감쇠 16.1 dB(eval46 힌트 채택값 16.3 dB) · 벽시계 11.28 s(CPU 91% — 부하로 eval46 3.13 s 와 비교 불가)
- r3 −14.4 LUFS / TP −2.3 · 360 프레임 · 균일 PTS · 24/1 · 납품 통과
- r0 동일 · r1 자막 1개 · r2 자막 톤 = 측정 0 · 적중 4 · p1 −14.5/−2.1 · p3 −14.8/−2.3 · p3 덕킹 7.67 dB · p1/p2/p3 ffmpeg Linear
## 검증
- Release `-warnaserror` 0W/0E(제품 20:46:11 · 테스트 20:47:02) · 46차 29/29 · 45차 8/8 · PromptEval 1/1(실 ffmpeg 2 m 8 s) = 38/38 · 2.59 분 · CPU2/스레드2
## 다음
- push 보류(전수 재실행 전) · 부하 없는 창에서 r3 벽시계 재측정 · 프리뷰 예측 화면 분리 여부
