# STATUS (2026-11-30)

## 최근 작업 — Phase 2 · Step 2.4: 🖼️ 앨범 원본/보정 비교 · 👍 학습됨 필터 · 🎞️ 큐 경과/ETA · 재시도 배지
- 앨범: `GalleryFilter.Learned` 칩(개수 `LearnedCount`, 필터 재적용마다 갱신) · 인스펙터 원본 vs 플루토 보정 나란히 비교(`BuildPromptComparison`) + 각각 📋 복사 · 적용 규칙 수(`metadata["pluto.learnedRules"]` → `GalleryItem.AppliedRuleCount`) · QC 상태
- 큐: `BatchRenderJob.StartedAtUtc`(Processing 전이 시 `EtaClock` 기준 기록 · 재적재 초기화) · `UserRetryCount`(↺/🎲/재생성 누적) · `경과 m:ss · 남은 시간 약 N초`(진행률 ≥5% 외삽, 미만은 롤링 평균 폴백) · `재시도 N회` 배지
- 감사 수정: 클립보드 복사 결과 무시/예외 → `CopyPromptText` 격리+상태 안내 · 학습 등록 후 필터 미재적용 → 즉시 동기화 · 딥링크 `FocusByPath` 가 칩 필터 미해제로 선택 유실 → 칩 초기화 · 큐 1초 라이브 틱은 진행 중일 때만 렌더 + Dispose 후 콜백 차단 · VM 렌더 서명에 재시도 수 포함

## 검증
- Desktop/Tests Release `-m:2 -warnaserror` 0W/0E
- 대상 xUnit(GalleryQueueRefinement·PlutoVideoLearningMemory·MultiCutTransitionMode·TitanRelease) 160/160 · 인접(RenderQueueThrottle·GalleryMedia·GovernanceKrxGallerySnapshot·DomainIsolation·BabyStudioNavMenu) 24/24
- Pluto 9/6/2 · DI 변경 없음 · 모바일 빌드 미실행(공유 변경은 BCL·인터페이스 기본 멤버만)

## 다음
- 실기: 실제 엔진 렌더 중 경과/남은 시간 표시 · WebView2 클립보드 복사 육안 확인
