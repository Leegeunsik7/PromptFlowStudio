# STATUS (2026-12-02) — Phase 6 · Step 6.1 멀티 컷 자동 자막(.srt) · FFmpeg 자막 번인

## Phase 요약
- P1–P4.4: Pluto 앵커·QC 자가치유 · 라이브 커머셜 · 렌더 큐 크래시 복구 · 갤러리 일괄 학습/ZIP · 인스톨러/모바일 호환 클로저
- P5.1 스타일 복제 / P5.2 멀티 엔진 우회 / P5.3 재배치·컷 길이·합본 BGM / P5.4 릴리스 회귀 클로저
- P6.1: 📝 자동 자막 입히기(Storyboard · Reels, 기본 OFF)

## Step 6.1 변경
- `MultiCutSubtitles`(MultiCutContinuity.cs): 캡션 → 대본 → 프롬프트 요약 · 렌더 지시어 제거 · 한글 24/라틴 42자 줄바꿈
- `FFmpegVideoStitchService`: `BuildSubtitleCuts` · `EscapeFilterPath`(C\:/ · 작은따옴표) · `BuildSubtitleBurnArgs`(Malgun Gothic, 반투명 박스, 하단 중앙, `-c:a copy`) · BGM 후 번인 · `.sub.mp4` 정리 · 강제 종료 잔존물 정리 · 낡은 `.srt` 제거
- `RenderQueueService.CleanRenderCache`: `*.mp4.bgm.mp4` · `*.mp4.sub.mp4` 정리
- VM/UI: `AutoSubtitles` 토글 + 컷별 캡션 입력(Storyboard 덱 순서 · Reels 컷 번호 매핑)

## 검증
- Desktop/Tests Release `-m:2 -p:BuildInParallel=false -warnaserror` 0W/0E
- 지정 필터(MultiCut·FFmpegStitch·MultiDuration·TitanRelease) 167/167 PASS · 인접(AudioTts·SubtitleGenerator·RenderQueueWorker 등) 60/60 PASS
- 모바일 빌드 미실행(MAUI) · 실 ffmpeg 번인 육안 확인 미실행

## 다음
- 실 ffmpeg로 한글 자막 번인/9:16 줄바꿈 육안 확인 · 전체 xUnit 회귀
