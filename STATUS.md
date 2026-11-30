# STATUS (2026-11-30)

## 최근 작업 — Phase 2 · Step 2.3: 🎞️ 멀티 컷 샷 리듬 · ✏️ 인라인 컷 수정 재생성 · 🎚️ 합본 전 정규화
- 샷 리듬: `MultiCutContinuity.ShotScaleFor` — 컷1 establishing wide → medium ↔ medium close-up → (4컷+) 마지막 medium-wide resolution. 사용자 카메라 거리 지정 시 생략 · 피사체/의상/장소/학습 앵커 유지(피사체 마지막 계약 유지)
- 인라인 수정: `IRenderQueueService.RegenerateJob(id, seed, editedPrompt)` — 원문 교체 + `cut.anchors` 메타로 공유 앵커 재부착 · `cut.raw` 갱신 · 공백 거부 · 동일 원문은 시드만 교체. Storyboard/AiShorts ↻ 옆 입력(`data-cut-edit`)
- 정규화: ffprobe `sample_aspect_ratio,r_frame_rate` 프로브 · `PlanFrameRate`(최대 FPS ≤60, 불명 30) · FPS/SAR 불일치 시 copy 생략 → `scale+pad+setsar=1+fps` 재인코딩 · 크로스페이드도 원본 FPS
- 감사 수정: 피사체 폴백(컷1 원문)의 카메라 절 제거 · 재생성/새 전송 시 낡은 마스터(`_masterPath`) 해제 · 취소/실패 합본 부분 파일 삭제 · 새 전송 시 수정 초안 초기화

## 검증
- Desktop/Tests Release `-m:2 -warnaserror` 0W/0E
- 대상 xUnit(MultiCutTransitionMode·MultiDurationPipeline·PlutoVideoLearningMemory·TitanRelease·FFmpegStitch) 152/152 · 인접(AiShorts·Storyboard·GalleryQueue·SettingsLogin·RenderQueue) 106/106
- Pluto 9/6/2 · DI 변경 없음 · 모바일 빌드 미실행(공유 파일 변경은 BCL·선택 인자만)

## 다음
- 실기: ffmpeg 동봉 환경에서 24/30fps 혼합 컷 합본 육안 확인
