# STATUS (2026-12-07) 📸 포토 스토리 완성도 — 🎬 실제 프레임 썸네일 · 🎙 4트랙 원본 오디오 · 🎨 자동 색감 통일 · 🛡 납품 무결성 게이트 (`master` 병합)
## 변경
- 🎬 `VideoThumbnailExtractor`(신규) + `PhotoStoryThumbnailCache.GetOrCreateAsync`: mp4 카드 등록 시 FFmpeg 로 0.3초 지점 실제 프레임(폭 240 JPEG)을 비동기 추출해 캐시(0.3초보다 짧으면 첫 프레임 · 실패는 캐시 안 함)
- 🎙 `ClipAudioAnalyzer`(신규 · `volumedetect`): 영상 카드의 오디오 유무·유효 음량(평균 ≥ −50dB ∧ 최대 ≥ −35dB) 사전 판별 → 무음(Wan 기본 출력)은 무시, 유음 컷만 `FFmpegVideoStitchService.CutSourceAudio` 베드(컷 길이 트림 · 페이드 · 타임라인 지연 WAV)로 [원본/나레이션]·[영상 원본 오디오]·[BGM 덕킹]·[효과음] 마스터 믹스(`loudnorm` −14 LUFS). 컷 클립은 무음 표준 그대로(직통 복사 유지) · 유음 구간은 BGM 덕킹에 합류 · BGM/효과음이 없으면 원본 오디오 단독 마스터
- 🎨 `SceneColorHarmonizer`(Pure BCL · 신규): 컷별 64×64 RGB → 평균 휘도·대비·RGB 편차·채도 → 기준 톤 = 중앙값 → 60%만 당김 + 안전 상한(감마 0.80~1.25 · 대비 0.92~1.10 · 채도 0.88~1.15 · 색 균형 ±0.10 · 흑백 컷 색 보정 제외) → `eq`·`colorbalance` 를 모션 뒤/색보정 앞에 삽입. 토글 `[🎨 자동 색감 통일]`(기본 ON) · `[🎙 영상 원본 소리 유지]`(기본 ON)
- 🛡 `PhotoStoryDeliveryGate`(신규 · 과제 4): 본 렌더 종료 시 요청(BGM·자막·아웃트로·효과음·원본 오디오) 대 실제 적용 + 완성 파일 실측(오디오 스트림·길이·해상도) 대조 → 누락이면 성공이어도 경고색 + `⚠ 납품 전 확인 필요` 배지. 취소/실패로 최종 파일명에 남던 반제품(무음·무자막)은 삭제(이번 실행 이후에 쓰인 파일만)
- 🧪 `RenderQueueResilienceTests` · `StoryboardRenderPipelineE2eTests` → `[Collection("SerialWallClock")]` 격리
- 🔀 `feat/photo-story-nextgen` → `master` `--no-ff` 병합(충돌 없음) · Release exe 재빌드 → `Start_PromptFlowStudio.bat` 즉시 실행
## 검증
- Release `-warnaserror` 0W/0E(병합 후 master 재빌드 포함) · 전체 xUnit **2320/2320 PASS · 병렬 모드 1회**(10 m 36 s · `PFS_FFMPEG` 실 ffmpeg 9.0.2) — 신규 37건(`PhotoStoryMasteryTests` 33 · `PhotoStoryMasteryRealFfmpegTests` 4)
- 실 ffmpeg 실측: 유음 컷 −16.2dB / 스틸·무음 영상 컷 −91dB · 880Hz 원본 오디오 +32dB(유음 구간 대 스틸) · BGM 덕킹 −8.0dB · 통합 −14.0 LUFS / 색감 통일 휘도 편차 0.327 → 0.165 · R−B 편차 0.228 → 0.111
## 과제 4 선정 근거
- 합본은 '부분 구제' 설계라 BGM 믹싱·자막 번인·아웃트로가 실패해도 `Ok=true` + 초록 문구 끝의 "…생략" 한 구절로만 알렸고, 마스터링 중 취소 시 무음·무자막 반제품이 `…_full.mp4` 로 남았다 → 기업 홍보영상을 그대로 납품하는 사고 경로. 영상은 지우지 않고(부분 구제 보존) 판정·표시만 추가
## 설계 메모 / 편차
- `colorbalance` 중간 톤(`rm/gm/bm`)만으로는 평균 색조가 움직이지 않음을 실측으로 확인 → 암부·중간·명부 3영역 균일 적용(`docs/lessons_learned.md` §12)
- 전체 스위트는 병합 전 feat 브랜치에서 1회 실행(병합 후 master 트리는 feat 과 동일 · diff 0) — 2회 연속 실행은 하지 않음
## 미검증 / 참고
- 포토 스토리 UI 육안 확인(새 토글 2개 · 납품 배지 · 영상 썸네일) · MAUI 빌드 미실행(신규 Services 파일은 와일드카드 링크 대상) · `git push` 미실행
- 유효 음량 임계(−50/−35dB)·색감 강도(60%)는 합성 소스 기준 — 실제 촬영 소재로 조정 여지
