# STATUS (2026-12-21) 🛡 포토 스토리 10차 — 측정 출처 고정 · 납품 게이트/첫 실행 점검 9차 기본값 정합
## 기준
- 0c6af16 · eb21993 → origin/master · origin/main push 완료 · `artifacts/pfs9` 삭제
## 대표 수치(Bench5 앱 경로 · 자막 8컷 NVENC · 8차 2e342b9 ↔ 9차 eb21993 교차 5쌍 · 각 N=5 중앙값)
| 지표 | 8차 | 9차 |
|---|---|---|
| 첫 렌더 중앙값(5회) | 7.91s (7.11–8.65) | **7.55s** (6.83–7.82) |
| 캐시 적중 재렌더 중앙값(5회 · 컷 렌더 0회) | 3.05s (2.33–4.36) | **2.22s** (1.99–3.17) |
| SSIM / PSNR(같은 체인 무손실 기준본 = 파이프라인 손실) | 0.9701 / 44.70 | **0.9726 / 45.03** |
| 프레임 · PTS | 569 · 균일(5/5) | 569 · 균일(5/5) |
- 쌍별 첫 렌더 차(9−8): −1.02 · −1.08 · +0.40 · −1.66 · +0.44 → 중앙값 −1.02s(5쌍 중 3쌍 단축 · 잡음 큼)
- ⚠ 측정 중 외부 프로세스 부하(측정 직전 CPU 40–90%) — 교차 순서로 편향만 상쇄 · 절대값은 부하 의존
- 출처 구분: 9차 STATUS의 첫 렌더 7.21s = 전체 실행 가드 **1회** · Bench9 SSIM 0.9671 = 1080p 직접 렌더 대비(원본 충실도 · 1회 · 기준본 다름)
- Bench5 메시지 "전환 효과음 누락" = 하네스가 효과음 클립을 넘기지 않음(게이트 정상 동작 · 회귀 아님)
## 변경
- `Verify_Before_First_Run.bat` [4]: 720p 1프레임 `cas=strength=0.25,scale=1920:1080:flags=lanczos`(실패 = FAIL) + libass `subtitles`(없음 = WARN)
- `PhotoStoryTenthPassTests`: 배치↔앱 꼬리 그래프 동기화 · 캐시 적중 + 모션 자막 번인 전부 실패 → `SubtitlesMissing`(영상 보존) · ASS만 실패 → SRT 폴백 통과 · 실 ffmpeg 1080p/libass
## 검증
- Release `-warnaserror` **0W/0E** · PhotoStory/DeliveryGate/Guardrails 218/218 · 전체 xUnit(실 ffmpeg) **2,475/2,476**
- 실패 1 = `GovernanceOptTests.ProcessRunner_LaunchExternalAsync`(cmd.exe 실행) — 이 세션에서 cmd.exe 생성 자체가 거부됨(셸 직접 실행도 Permission denied · ACL 정상) · 변경 무관 · 일반 셸 재확인 필요
## 미검증
- `Verify_Before_First_Run.bat` 직접 실행(동일 사유) · MAUI 빌드
