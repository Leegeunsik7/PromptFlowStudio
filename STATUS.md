# STATUS (2026-12-02) — Phase 7 · Step 7.4 최종 릴리스 마감
## Phase 요약
- P1–P6: Pluto·QC 자가치유·렌더 큐·엔진 우회·예산·16.4.0 릴리스 / P7.1 시리즈 + 체이닝 / P7.2 출판 키트 / P7.3 하이라이트 리믹스

## Step 7.4 변경
- 컷별 키프레임 영속: `StoryboardScene.CutReferenceImagePath` 저장 · 재로드 복원(`StoryboardViewModel.RestoreCutReference`) · 실종 파일 → 공유 앵커 폴백 · 다음 저장에 죽은 경로 미기록
- `StoryboardSequencerService.ResolvePersistedCutReference`: 절대 로컬 경로만 · `..`/UNC/장치 경로/비이미지 확장자 거부 · 실존 확인
- 🩺 시스템·도구 상태 점검(`Settings.razor` 영상 탭): 출력 드라이브 여유(5 GB 미만 호박색) · FFmpeg · yt-dlp(미설치 = 썸네일 폴백) · `오늘 잔여 N/M회` · 🔄 지금 다시 점검
- `SystemHealthProbe`(EngineFallbackRouter.cs · 순수 BCL · 모바일 공유 안전) + `EngineFallbackRouter.RemainingPaidLabel/FormatRemainingPaid`
- 자율 보강: 프로브 Task.Run 오프로드 + 중복 클릭 차단 · 삭제 컷 키프레임 참조 정리(저장 오염 방지) · 리믹스 배치 스윕 IO 를 UI 스레드에서 분리

## 검증
- 앱 미실행 · Desktop/Tests Release `-m:2 -warnaserror` 0W/0E
- 3청크 전량 1,946/1,946 PASS(Pluto 536 · 렌더계 556 · 기타 854) · 목록 1,946 = 실행 합계(중복 0) · 신규 테스트 15
- publish win-x64 + `verify_release.ps1 -PreSign` PRESIGN_OK(PASS 4 · WARN 3 · FAIL 0 · 16.4.0)
- Pluto 9/6/2 · DI 변경 없음(정적 프로브)

## 다음
- 실기기 UI 육안 확인(상태 스트립) · 실영상 리믹스 → 저장/재로드 수동 점검
