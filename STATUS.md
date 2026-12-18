# STATUS (2026-12-18) 🔬 포토 스토리 4차 — 스틸 선예도 · 그레인 번인 이동 · BGM 병렬 · 컷 캐시 프로브 생략
## 기준
- `master` dceaeaa(origin/master·main push 완료) 위 커밋 · push 미실행(결과 확인 후 결정)
## 변경
- 🔬 고속 렌더 스틸 업스케일 마감 cas 0.35 → **0.50**(`PhotoStoryComposer.StillUpscaleSharpenFilter`) · AI 영상 카드 0.35 유지 · lanczos 유지
  - 디테일 타깃(격자·소형 글자·대각 윤곽): 1080p 직접 연산 윤곽 72.38 대비 0.35=70.86 · **0.50=72.18** · 0.55=72.81(과선명) · spline36 은 더 무르고 zscale 의존 → 미채택
- 🎞 자막 번인 합본에서 필름 그레인을 컷 → 번인 패스(자막 아래)로 이동(`PhotoStoryLook.GrainAtMaster` · 스티처 `BurnPreFilter` · 번인 실패 시 그레인 단독 재인코딩)
- ⚡ BGM 오디오 병렬 마스터(`ParallelAudioMastering`): 무음 합본 + 번인 시 덕킹·리미터·2패스 −14 LUFS 오디오를 번인과 동시 생성 → `-c copy` 먹스 · 실패 시 종전 직렬 믹스
- 🗂 컷 캐시 `.probe.json` 사이드카 → 적중 시 `MediaProbeCache.Seed` 로 ffprobe 생략(메시지 `프로브 생략 N컷`)
## 실측(8컷 자막 · NVENC · BGM · 5회 교차 중앙값 · 전 단계 무손실 기준본, 그레인 위치 정합)
| | 시간 | SSIM | PSNR | 프레임 | 중간 컷 |
|---|---|---|---|---|---|
| base(dceaeaa 동작) | 11.92s | 0.9706 | 44.70 | 569/569 균일 | 163MB |
| 4차 | **10.72s(−10%)** | 0.9701 | 44.70 | 569/569 균일 | **68MB** |
- BGM 없음(3회): 11.02 → 10.78s · 같은 PC 부하로 dceaeaa 당시 9.94s 대비 절대값 상승 → 7~8초대 목표는 미검증
## 검증
- Release `-warnaserror` **0W/0E** · 전체 xUnit **2,441/2,441 PASS**(실 ffmpeg `PFS_FFMPEG`) · 화질 가드 기준본은 그레인 위치를 번인 패스로 정합(불일치 시 0.9667 = 노이즈 실현값 차이)
## 미검증
- MAUI 빌드 미실행 · 컷 캐시 적중 시 절감 시간 미계측(단위 테스트로 ffprobe 0회만 확인)
