# STATUS (2026-12-18) ⚡ 포토 스토리 고속화 — Fast Bloom · 720p 연산 고속 렌더 · LPT 컷 순서 · NVENC 2세션
## 기준
- `master` 8e7b4e6(origin/master·origin/main 동일 — push 확인) 위 커밋
## 변경
- ⚡ Fast Bloom: 1/4 해상도 블룸 레이어의 geq·gblur·blend 를 라이트 릭 구간(컷 앞뒤 0.2초)에서만 연산(`enable`) — 화질 동일
- ⚡ `PhotoStoryRenderProfile.Fast` + `PhotoStoryProject.FastCutRender`(기본 ON · UI 토글): 무거운 연산(2배 캔버스·2.5D·블룸·대기·gradfun)은 1280x720, 컷 그래프 끝에서 1080p lanczos → cas 0.35 → 그레인(`BuildUpscaleTail`). 블룸·대기 레이어는 1080p 기준 크기(먼지 밀도·블룸 반경 동일). 납품 게이트 = 1080p. 저해상도 AI 영상 카드는 cas 1회(이중 선명화 방지)
- 설계 편차: 지시안(합본 단일 마스터 패스 업스케일+cas)은 실측 시 cas 직렬화로 번인 패스 4.8→11.6초 → 같은 필터를 컷 끝(병렬)으로 이동
- ♻ 컷 캐시: 해상도 옵션이 렌더 인자로 키에 반영(Fast≠Master≠Preview) · 자막/BGM/아웃트로 변경 시 전 컷 재사용(테스트)
- 🧵 `CutRenderOrder`(2.5D 컷 우선 LPT) · 컷 병렬 상한 4 유지(실측 L4 < L6 < L8) · `GpuEncodeRunner.MaxConcurrentGpuEncodes` 4→2(5초 미만 컷은 원래 CPU)
## 실측(실 ffmpeg · 1080p 3초 다이내믹 CF 컷 · 교차 실행 중앙값, 타 세션 빌드 부하 공존)
- 패치 전 3.93s → Fast Bloom만 3.53s → 고속 렌더 2.21s(−44%) / 별도 세션: 5.48s → 2.37s(−57%), CPU 16.58 → 11.91 CPU-s(−28%)
- 8컷×3초 E2E(자막·NVENC): 컷 단계 ≈19.4 → 12.6s · 총 25.6→15.6s(1차) / 27.8→21.1s(고부하) — 자막 번인 5~9s 고정비
## 검증
- Release `-warnaserror` **0W/0E** · 전체 xUnit **2,418/2,418 PASS**(PFS_FFMPEG 실측 포함)
- 신규 `PhotoStoryFastRenderTests` 12건 + opt-in 벤치 2종(`PFS_BENCH_OUT` 없으면 즉시 통과)
## 편차 / 미검증
- 720p 연산이라 1:1 확대 시 극세밀 패턴은 약간 부드러움 · E2E −50% 미달(번인 고정비) · 휩 팬 하이브리드가 NVENC 경로에서 "모션 생략"(패치 전부터 존재) · MAUI 빌드 미실행
