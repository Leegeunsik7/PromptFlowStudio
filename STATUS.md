# STATUS (2026-12-29) ✅ 49차 — 📐 세로 사진 프레이밍(B축 · 띠 1.25배) · p1 쉼 0.25 · p2 비확장 · p3 오디오 무수정 · push 보류
## 기준
- 부모 c73af84(48차) · 코드 fefd262 · 납품 불변식 유지(24/1 균일 PTS · alimiter 0.75 + 0.95 · TP ≤ −1.0 · |src:model · 2pass-r128 · 정확 키 캐시)
- 변경: `PhotoStoryComposer.PortraitFitScale`(1.25)·`PortraitFitScaleFor` · `BuildFitChain`/`BuildStillClipArgs`/`DepthMaskChain.Build`/`MapToCanvas` 배율 오버로드 · `MotionFilterCompiler.CompilePortraitBandCrop` · 하네스 [B] portrait band 줄 · 49차 테스트 6
## B축 1축 — 세로 사진 띠(eval49 · eval49b 동일 · 실 ffmpeg · 콜드 · 깊이 pass40 · 기준 eval48 같은 프레임)
- 규칙: 채움 OFF · 미니멀 원본형 아님 · 가로 캔버스 · 분석 비율 < 1 → 띠 1.25배 · 높이 80% 유지(피사체 높이 기준 크롭) · 그 외 컷 = 종전 인자(캐시 키 유지)
- 정지 기하(실 ffmpeg · 960 폭): 띠 405 → 506 px(42.2% → 52.7%) · 깊이 마스크 띠 405/506 동일 · 크롭 경계 행 사진/마스크 337/337 · 271/270 · 203/203
- 컷 중간 프레임 점유(모션 확대 포함): p1 0.479 → 0.590(3컷) · p2 0.476 → 0.592(2컷) · p3 0.481 → 0.615(6컷)
- 컷별 ×1.21–1.25 · p3 IMG_1654 ×1.49 = 기준선 띠 오른쪽 무늬 없는 면을 계측이 놓친 과소 측정(나란히 놓은 프레임 육안 = 다른 컷과 같은 확대)
- 1:1 크롭 육안: p2 이중 레이어 컷(IMG_1648 오빗 · IMG_1653 패럴랙스) 후광/이중 윤곽 신규 없음 · 슬롯 레일 블록 잔상은 eval48 에도 있음
## 유지(무변경)
- p1 쉼 0.25×5(360/360) · p2 0.00×4(cps 7.2 · 비확장) · p1 −14.5/−2.1 · p2 −14.0/−2.7 · p3 −14.8/−2.3 · 덕킹 7.67 dB · 전부 Linear · measured_I/TP eval48 과 동일
## 검증
- Release `-warnaserror` 경고 0 · 오류 0(제품 10:01:45 · 테스트 10:01:49) · 45~49차+PromptEval 67/67(실 ffmpeg · 2.6분) · 관련 704/704(PhotoStory* 외 2 · 11.6분) · CPU2/스레드2
- p1/p2/p3 프레임 360/336/626 · 균일 PTS · 24/1 · r0 번인 적중 1 · r0/r1/r2 측정 적중 4 · r3 BGM 교체 측정 4회 · 적중 0 · 트림 16.1 dB
## 다음
- push 보류(origin 대비 ahead 10) · p2 자막 쉼 확장 · p3 덕킹 완화 · 전경 3% 줌 차 깊이 분리 강화 여부(사용자 결정)
