# STATUS (2026-11-30)

## 최근 작업 — Phase 2 · Step 2.2: 🧠 플루토 학습 뇌 관리 UI · 규칙 고정/삭제 · 오래된 규칙 감쇠
- 서비스: `IsPinned` · `LastUsedUtc`(구 JSON 호환 — 누락 시 UpdatedUtc 보정) · `ListRules(filter)`(고정→가중치→최근) · `GetStats` · `TogglePinRule` · `DeleteRule`(seed/고정 거부) · `ResetUnpinnedRules` · `ApplyStaleDecay`(30일 미사용 ×0.85 · 하루 1회 · 고정 면제)
- 가이던스: 📌 고정 규칙 최우선 · 적용 시 LastUsedUtc 영속(규칙별 1일 1회 저장)
- `/settings?tab=learning` 🧠 플루토 학습 뇌 탭: 통계 · 필터 칩(전체/성공 레시피/회피 규칙/고정됨) · 📌 고정/해제 · 🗑️ 삭제 · 🧹 미고정 초기화(2단계 확인) · Changed 구독/해제
- 작업실: `🧠 플루토 학습 패턴 N건 적용됨` 배지 클릭 + `🧠 뇌 관리` 링크 → 학습 뇌 탭
- 자율 발견 수정: 손상 JSON 이 즉시 seed 로 덮여 학습 전소실 → `.corrupt` 격리 + `.bak`(직전 정상본) 복구 · 동시 Save 의 `.tmp` 경합/역순 덮어쓰기 → 저장 직렬화 · 가중치 무한 증가 → [0.1, 25] 상한 · 고정 규칙 Prune 면제에 따른 무한 증가 → 고정 상한 50 · UI 연타 경합 → busy 게이트 + IO 백그라운드
- Pluto 9/6/2 · DI 패리티 유지(신규 DI 없음)

## 검증
- Release `-m:2 -p:BuildInParallel=false -warnaserror -p:NuGetAudit=false` 경고 0 / 오류 0 (Desktop · Tests · bin/Release — 앱 미실행)
- 필터(PlutoVideoLearningMemory · SettingsLoginBackground · WorkspaceCompactAndSingleQcSelfHeal · TitanRelease) 146/146 통과(exit 0)
- 전체 xUnit 회귀 · Mobile 빌드 · 실앱 시각 확인 미실행
