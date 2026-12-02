# STATUS (2026-12-03) — 실 URL E2E 검증(youtu.be/fnjd9BdtWJk → 15초) · 결함 2건 수정
## E2E 결과(Release DLL 임시 하네스 · 하네스는 레포 밖)
- A 리믹스: yt-dlp 미설치 → 썸네일 앵커 모드 · oEmbed 제목 수신 · 1.2초 · 컷별 키프레임 3장(frame1~3.jpg)
- B 덱: 3컷 × 5초 = 15초 · 프롬프트 274~288자(≤800) · 컷별 참조 이미지 실존
- C(a) Wan 키 설정됨(DPAPI) · RenderMode=Cloud · 엔진 게이트 통과(유료 제출 생략)
- C(b) 실 RenderQueueService 워커 + 로컬 ffmpeg QA 엔진 3컷 → StoryboardStitchService 합본 15.02초 h264 1280×720
## 수정
- 썸네일 폴백이 3컷 모두 같은 thumb.jpg 사용 → 유튜브 자동 프레임 hq1/hq2/hq3(25/50/75%) 컷별 배정, 실패 컷만 썸네일
- 스토리보드 전송 그룹은 메타(stitch.group)에만 기록되는데 라이브 상태·⏹ CancelJobGroup·실패 집계가 StitchGroupId만 비교
  → 라이브 0컷("대기 중")·폴링 즉시 종료·중지 무효. `FFmpegVideoStitchService.IsInGroup` 공용 판정으로 통일
## 검증
- Desktop/Tests Release `-m:2 -warnaserror` 0W/0E · 대상 필터 305/305 · 인접+Pluto 633/633 PASS · 신규 테스트 2
- Pluto 9/6/2 · DI 변경 없음 · 앱 미실행
## 다음
- 마스터 파일명 접미사 `_full20s`(15초 덱도 동일) 정리 검토 · yt-dlp 설치 시 실 키프레임 모드 재검증
