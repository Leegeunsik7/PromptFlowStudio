# STATUS (2026-12-17) 🎬 순수 로컬 시네마틱 모션 엔진 — 다이내믹 스틸 모션 · 핸드헬드 호흡 · 필름 질감 · 라이트 릭 전환
## 기준
- `master` 804b3c3 위 커밋
## 변경
- 🎥 `MotionFilterCompiler.CompileStill(.., StillMotionStyle)`: 다이내믹 = 줌 0.20 easeInOutCubic · 오빗 1.16+호흡 0.05(컷 전체 가감속 회전) · 패럴랙스 1.12→1.22 · 오버슈트 진입 0.18 + 안착 푸시 0.07. 스태거·휩 팬 종전 식
- 🤲 핸드헬드: 줌 헤드룸 +0.03 · 호흡 ±0.006(3.7초) · 두 사인 합 흔들림(가로 ±0.68% · 세로 ±0.53%) · `clip` 으로 크롭 창 고정. C# 기준 `DynamicEase` · `HandheldOffset`
- 🎞 `CompileCinematicOverlay`: 라이트 릭 `eq`(eval=frame · 진입/이탈 0.2초 제곱 감쇠 = 경계 0.4초 웜 플래시) → 비네팅 `PI/7`(색보정 OFF 시만) → 휘도 그레인 `noise=c0s=5:c0f=t+u`. 마감(선명화) 뒤 · CPU 필터만(VRAM 0)
- `PhotoStoryLook` + 프로젝트 토글 4종(`DynamicMotion`·`HandheldDrift`·`FilmTexture`·`LightLeak`, 기본 ON) · 사진/영상 클립 새 오버로드(`Classic` = 종전 그래프 문자열 동일) · UI "시네마틱 모션 · 마감" 행
## 검증
- Release `-warnaserror` **0W/0E**
- 전체 스위트(PFS_FFMPEG 실 ffmpeg): **2,370/2,370** PASS (11 m 8 s)
- 신규 `PhotoStoryCinematicLookTests` 7건(실 ffmpeg: 진입/이탈 프레임 밝기 > 중간 +4 · 48프레임 보존 · 종전 대비 화면 변화)
- 기존 2건 단언을 기본 ON 문자열로 갱신(`PhotoStoryTests` 20장 렌더 · `PhotoStoryNextGenTests` 하이브리드 포커스)
## 편차 / 미검증
- 라이트 릭은 컷 단위 eq 플래시(블룸 블러 없음) · 실영상 육안 확인 · MAUI 빌드 미실행
