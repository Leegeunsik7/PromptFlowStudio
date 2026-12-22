# STATUS (2026-12-22) ♻ 포토 스토리 25차 — 24차 전수 xUnit 검증(코드 변경 없음)
## 기준
- ae8af3f(24차 STATUS) · 코드 = 8e1b4e3 그대로 · **push 안 함**(origin 대비 2커밋 앞섬 · 승인 대기)
## 검증 (실 ffmpeg 9.0.2 · `PFS_FFMPEG`)
- Release `-warnaserror` 두 csproj **0W/0E**
- 전수 2차 **2,660/2,660 · 33분 55초**(23:16–23:50 · 시작 부하 68% · +45초 77%) — 24차에서 생략한 전수 실행 완료(23차 2,627 + 33건)
- 전수 1차 **2,658/2,660 · 28분 27초**(22:32–23:03) — 실패 2건, 아래
## 1차 실패 2건 (재현 안 됨 · 원인 미확정)
- `ServiceLifecycleTests.InteractiveReactionEngine_ReconnectThenDisconnect_CyclesStateAndOpensFreshHandshake`(51초 · 루프백 WS `ConnectAsync` 가 `LoadSafetyNet` 45초에 취소)
- `WanEngineTests.Wan21_I2V_MultiKey_And_CrossProvider_Check`(44초 · 모의 핸들러 `SubmitAsync` 가 `제출이 취소되었습니다`)
- 둘 다 실행 시작 ≈ 1분(병렬 구간) 시점 · 단독 필터 3회 3/3 통과 · 2차 전수 통과 · 24차 diff 는 Wan 파일 미변경
- 실패 시점(22:34경) 호스트 부하는 **미측정** — 22:53 이후엔 타 세션(AutoCAD_BOM2 · StockManager) 테스트 동시 실행(CPU 96%) 확인
- 미배제 가설: 24차 실 ffmpeg 테스트 33건이 병렬 구간 부하를 키워 45초 창을 넘김 — 유휴 호스트 전수 반복으로만 판별 가능
## 한계
- 두 전수 실행 모두 기준선(23차 18분 29초)보다 느림 — 호스트 경합 상태에서 측정, 유휴 호스트 벽시계는 미확인
- 납품 게이트(실 사진 세트 렌더)는 지정 경로 대기 — 23차 그대로
- MAUI: 이 PC 는 Android SDK/iOS 워크로드 없어 모바일 빌드 미확인
- 24차 한계(자막 변경 시 번인 재실행 · 주입 실행기는 concat 재인코딩 경로)는 그대로
