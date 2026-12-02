# STATUS (2026-12-02) — Phase 7 · Step 7.3 🎞️ 영상/유튜브 15초 하이라이트 리믹스

## Phase 요약
- P1–P6: Pluto·QC 자가치유·렌더 큐·엔진 우회·자막·🎭 캐릭터 뱅크·💰 호출 상한·16.4.0 릴리스 클로저
- P7.1 🎬 시리즈 + 🔗 체이닝 / P7.2 📣 출판 키트 / P7.3 🎞️ 하이라이트 리믹스(요청서 표기 "7.2")

## Step 7.3 변경
- `VideoHighlightRemixService`(신규 · DI 양쪽 팩토리 등록): ffprobe 길이 → 320px 축소 `select='gt(scene,0.28)'`(≤60초 창) → 15/50/85% 근접 전환점 → 균등 → 첫 프레임 폴백 · 항상 3장 `remix_refs\<batch>\key_N.jpg`(.part 원자)
- 유튜브: 엄격 파서(허용 호스트 · 사용자정보/포트 거부 · 11자 ID · t/start/#t) → yt-dlp(`--ignore-config` · ≤1080p mp4 · ≤60초 창 · 300M · 정규 URL 은 `--` 뒤) → 임시 폴더 즉시 삭제 / 부재·실패 → oEmbed 제목 + maxres→hq 썸네일 → 텍스트 전용
- 덱: 3컷 × 5초 = 15초 · 컷별 키프레임 I2V 참조 · 한/영 캡션 · 원문 ≤480자(앵커 후 800자 내)
- `StoryboardViewModel.ApplyHighlightRemix` · 컷별 참조(`_cutRefs`) · 공용 ↩ 되돌리기 / `/storyboard` 🎞️ 패널(📂 로컬 · URL · 시작 초 · 프리셋 3칩 · ✨ 자동 구성 · 취소)
- 자율 발견 보강: 리믹스 참조 7일 보호(RenderCacheCleaner) + 경과 배치 자동 정리 · HTTP 허용 호스트/리다이렉트 금지/크기 상한/지수 백오프 · 체이닝 자동 OFF(키프레임 보존) · 타임스탬프 int 오버플로 수정

## 검증
- 실행 중 앱 없음 · Desktop/Tests Release `-m:2 -p:BuildInParallel=false -warnaserror` 0W/0E
- 지정 필터(MultiCutTransitionMode·FFmpegStitch·RenderQueueResilience·TitanRelease) 261/261 PASS(신규 31) · 인접 89/89
- Pluto 9/6/2 · 실 yt-dlp/ffmpeg/네트워크 · 모바일 빌드 · UI 육안 확인 미실행

## 다음
- 실 영상/URL 로 키프레임 품질 확인 · 컷별 참조 프로젝트 저장(재로드 시 유실)
