# STATUS (2026-12-03) — 🚀 원클릭 제작 시 컷 사진 보존 · 실제 합본 검증
## 원인
- `StoryboardViewModel.SetCutReferenceImage` 가 `_cutRefs` 만 갱신하고 연결 씬 `CutReferenceImagePath` 미기록
  → `OnAfterRender`의 `PullFromProject` → `RestoreCutReference`(씬 경로 null)가 Cut #1 사진 제거 → 클릭 시 사진 소실 · I2V 참조 없이 전송
- `AutoStitchMasterAsync` 가 산출물 미수집/합본 실패 시 무음 return → 「3/3컷 완료」만 남고 .mp4 없음
## 수정
- 컷 사진 지정/해제 즉시 씬에 기록 · `SyncAnchorToFirstCut`(기준 이미지 → 빈 Cut #1 자동 결선) · `AuthoredCutCounts`
- `StoryboardQuickStart.NeedsCompose(…, photos, prompts)` — 사진 덱 · 수동 덱은 원클릭 재구성 금지(✨ 명시 클릭만), 유지 안내 토스트
- `CountGroupOutputs` · `StitchGuardMessage` · `IsRealOutput` — 0 산출물/합본 실패/빈 파일은 상태 배너로 표면화, 실파일만 마스터 확정
- 테스트: 신규 `MultiCutTransitionModeTests.OneClickPreserve`(2)
## 검증
- 앱 실행 중(bin\Release 잠김) → Desktop/Tests `bin\VerifyRelease` Release `-m:2 -warnaserror` 0W/0E
- 대상 필터(MultiCut · FFmpegStitch · RenderQueueResilience · TitanRelease) 345/345 PASS
- Pluto 9/6/2 · DI 변경 없음
## 남은 제약
- 앱 종료 후 `bin\Release` 재빌드 필요(현재 exe 는 수정 전 빌드)
