# STATUS (2026-11-29)

## 최근 작업 — 24/7 AI 라이브 · 커머셜 브랜드 스튜디오 정비
- 🧠 `PlutoStudioGuidance`(신규): 학습 레시피/회피 앵커를 seed보다 먼저 배정(최대 2) · 회피 용어 → `prompt.negative` 메타 병합 · 브랜드/제품 룩과 충돌하는 회피 용어 제외 · `pluto.learnedRules/ruleIds` 메타 기록
- 🛍️ 커머셜: 🔒 제품 컬러/소재 · 조명 톤 앵커(`BrandKitProfile` 선택 인자, `commercial.productLook/lightingTone` 메타) + "identity lock across every shot" 절 · Pluto 배지 · 입력 변경 시 전송 자동 재합성
- 📺 라이브: 송출 이력 링 버퍼(60건) · 세션 토큰으로 중단/재시작 후 낡은 틱 무시 · 틱 재진입 차단 · 연속 3회 오류 시 피치 버퍼 자가 복구(루프 지속) · 큐 적재 1회 재시도 · 디스패치/온에어 루프에 Pluto 가이던스 · 해제 후 시작 불가
- 자율 발견 수정: 로고 제거가 렌더 작업 번인에서 해제되지 않던 문제 · 교체 로고 업로드 무시 · 합성 후 입력 수정 시 낡은 프롬프트 전송 · 오버레이 인자 로고/고지 모두 없을 때 필터 그래프 파손 · 온에어 루프 800자 절단 시 루프 꼬리 지시 소실 · 가상 송출 더블클릭 즉시 중단(400ms 디바운스) · 실송출 시작 직후 [중지] 오클릭(1초 가드)·중지 중 버튼 비활성 · 페이지 해제 후 지연 렌더 InvokeAsync · 커머셜 열 카드 버튼 세로 늘어남(빈 공간) · 합성/전송 오류가 먼 카드에 표시되던 문제
- Pluto 9/6/2 · DI 패리티 유지(신규 DI 없음, VM 생성자에 선택 주입)

## 검증
- Release `-m:2 -p:BuildInParallel=false -warnaserror -p:NuGetAudit=false` 경고 0 / 오류 0 (Desktop · Tests · bin/Release — 앱 미실행)
- 지정 필터 xUnit 114/114 통과(exit 0)
- 추가: `LiveCommercialRefinementTests` 11건 + `CommercialBrandTests` + `LiveStudioHostTests` 22/22 통과
- 전체 테스트 · Mobile 빌드 · 실앱 시각 확인 미실행
