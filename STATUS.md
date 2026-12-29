# STATUS (2026-12-29) ✅ 55차 — 🧯 1080p 직접 렌더 컷 커밋 예산 1,152 MB 분리 · 단위 186/186 · eval55 통과
## 기준
- 부모 7bbd6de(54차 STATUS) · 코드 7ce98ba · 납품 불변식 유지(24/1 균일 PTS · alimiter 0.75 + 0.95 · TP ≤ −1.0 · |src:model · 2pass-r128 · 정확 키 캐시) · 렌더 인자 무변경
- 근거: pass55 원장(1080p 직접 · 컷 80개) 컷 ffmpeg 개인 커밋 최고 1,092 MB · 동시 컷 1개당 시스템 커밋 여유 하락 최대 1,141 MB(run3 L4 p3) → 둘 다 종전 1,024 MB 초과
## 변경
- `RenderLoadGovernor.MasterCutCommitBytes` = 1,152 MB · `CutCommitBytes(false, false)`(FastCutRender=false · Master)가 사용 · 물리 1,024 MB · 고속 1,152/640 · 프리뷰 256/256 · 예비 2,048 MB 유지
- `PhotoStoryFiftyFifthPassTests` 4: 분리 · 예비분 표 4,096/6,144/8,192/10,240/12,288+ MB → 1/3/5/7/8(종전 예산 2/4/6/8/8) · 진입 경계 3,200/4,352 MB · 결선 8→1컷(4,096) · 8→2컷(4,352)
- `PhotoStoryFiftyThirdPassTests`: '1080p 직접 커밋 = 물리 예산' 고정 → `MasterCutCommitBytes` 고정으로 교체
## 검증
- Release `-warnaserror` 경고 0 · 오류 0(제품 23:33:38~23:36:00 · 테스트 ~23:36:21 · 이후 소스 변경 = STATUS.md 뿐)
- 단위(--no-build · CPU2/스레드2) 29·31·32·42·44 + 45~55차 186/186(23.9 s · 55차 4/4) · 40/41차는 RealFfmpeg 클래스명이라 필터 불일치로 미실행
- eval55(23:40:14~23:43:10 · PFS_EVAL_CUT_LIMIT 미지정 · 1/1 통과 2 m 52 s · ⚡ 고속 경로 회귀): p1/p2/p3 360/336/626 · 24/1 · 균일 PTS · −14.5/−2.1 · −14.0/−2.7 · −14.8/−2.3 · 전부 Linear
- 덕킹 7.67 dB · 세로 띠 1.25/1.24/1.24(기준 해시 = eval53c) · 예측 = 컷 실행 11/11행 · 가드 열 11행 전부 `-`(시작 커밋 여유 26,853~28,762 MB) · 벽시계 p1/p2/p3 19.76/13.49/33.07 s
- 감시기(-AbortMb 800 · 선기동 23:29:17): 시작 23,810 MB · 최저 20,859 MB(730.70 s) · 중단 0 · 표본 1,434 · 컷 ffmpeg 최고 785 MB(n=32) · 그 외 최고 1,108 MB(motion3)
## 다음
- 7bbd6de..HEAD 를 origin/master · origin/main 에 push(이 커밋 포함) · 전수 xUnit 2청크는 이번 차수 미실행(지정 범위만)
- 참고: pass55 run0 L1 p3 창 하락 1,273 MB(동시 컷 1 · 56차 실측 합본 겹침 0건 · 외부 커밋 변동 최대 +436 MB → 예비 2,048 MB 몫 · 1,152 MB 유지)
