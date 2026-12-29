# STATUS (2026-12-29) ✅ 48차 — 💬 숏폼 CF 자막 호흡(C축 · p1 쉼 0.00 → 0.25초) · p3 오디오 무수정 · push 보류
## 기준
- 부모 1394d28(47차) · 코드 eb33a77 · 납품 불변식 유지(24/1 균일 PTS · alimiter 0.75 + 0.95 · TP ≤ −1.0 · |src:model · 2pass-r128 · 정확 키 캐시)
- 변경: `FFmpegVideoStitchService.CaptionBreathSec`·`ApplyCaptionBreath`(SRT/ASS 표시용 타임라인만) · `PhotoStoryComposer.CaptionBreathSecFor`(🎬 감지 + 본편 ≤ 20초 → 0.25초) · 하네스 caption breath 줄 · 48차 테스트 9
## 연출 1축 — p1 자막 호흡(eval48 · 실 ffmpeg · 콜드 · 깊이 pass40)
- p1 이웃 자막 쉼 5곳 0.00 → 0.25(최소 = 평균 0.25 · 0초 0곳) · 시작 = 컷 경계 그대로(onset→beat 16/14/6/4/6 ms 동일) · 마지막 끝 13.49 그대로
- cps 최대 5.3 → 6.3(원터치 비상 정지 1.27초) · 프레임 육안 n50 자막 · n57 쉼(자막 없음) · n62 다음 자막 페이드인
- 범위 밖 그대로: p2(🏢) 쉼 0.00×4 · p3(26.1초) 0.00×2 · p2b 동일 · 1.0초 미만이 될 자막 · 빈 자막 앞 · 마지막 자막은 안 줄임
## 오디오 — 무변경(덕킹 구간 = 컷 단위 자막 유무 · 표시용 타임라인과 분리)
- p1 −14.5/−2.1 · p2 −14.0/−2.7 · p3 −14.8/−2.3 · 덕킹 7.67 dB · 전부 ffmpeg Linear · loudnorm measured 값 eval47b 와 동일
- 가짜 러너 E2E: 호흡 유무 BGM 믹스 그래프 바이트 동일(테스트)
## 검증
- Release `-warnaserror` 0W/0E(제품 08:48:10 · 테스트 08:48:36) · 45+46+47+48차+PromptEval 61/61(실 ffmpeg · 1 m 13 s) · 관련 968/968(13 m 43 s) · CPU2/스레드2
- p1/p2/p3 프레임 360/336/626 · 균일 PTS · 24/1 · r0 번인 적중 1 · r0/r1/r2 측정 적중 4 · r3 BGM 교체 측정 4회 · 적중 0 · 트림 16.1 dB
## 다음
- push 보류(전수 재실행 전) · p2 🏢 자막 쉼 0.00(cps 7.2) 확장 여부 · p3 덕킹 완화 실측 여부(사용자 결정)
