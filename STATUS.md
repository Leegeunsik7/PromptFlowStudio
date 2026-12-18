# STATUS (2026-12-18) 🧊 포토 스토리 2.5D 이중 레이어 · 🌫 대기 오버레이 · 🌟 블룸 · ♻ 컷 캐시 · ⚡ 제한 병렬
## 기준
- `master` 594ddbc(origin/master·origin/main push 완료) 위 커밋
## 변경
- 🧊 `StillMotionStyle.DualLayer`(패럴랙스·오빗만): `split` → 배경(원래 궤적 + `gblur` 1.2) / 전경(줌 × (1+0.03·p)) → 1/12 해상도 피사체 타원 마스크 `alphamerge` 합성. 고스트 상한 1080p ≤ ~45px. C# 기준 `DualLayerMaskAlpha`·`DualLayerZoom`
- 🌫 `CompileCinematicOverlay(..,w,h,atmosphere,bloom)`: 1/8 해상도 geq(대각 라이트 스윕 + 4사인 준주기 부유 먼지) → 휘도 screen 0.45. 🌟 블룸 = 1/4 해상도 하이라이트 문턱×릭 포락선 → `gblur` → screen 0.65(릭 0.4초 구간 `enable`)
- 휘도 전용 합성 꼬리 `c1/c2_opacity=1` (실측: 0 이면 흑백화)
- ♻ `PhotoStoryCutCache`: SHA-256(소스 지문 경로+크기+수정시각 + 컷 렌더 인자) 키 · 원자적 저장 · LRU 정리(2GB/400개) · 피사체/색조 분석 메모. 자막·BGM·아웃트로만 바꾸면 컷 렌더 0회
- ⚡ 컷 렌더 `SemaphoreSlim` 제한 병렬 `Math.Clamp(코어/2, 2, 4)`(프리뷰 상한 8)
- 프로젝트 토글 3종(`DualLayerParallax`·`AtmosphereOverlay`·`HighlightBloom`, 기본 ON) · UI "시네마틱 모션 · 마감" 행 토글 3개. 모두 OFF = 종전 그래프 문자열 동일
## 검증
- Release `-warnaserror` **0W/0E**
- 전체 스위트(PFS_FFMPEG 실 ffmpeg): 2,382 PASS + 1 FAIL(기본 ON 문자열 고정 `PhotoStoryTests` 20장) → 단언 갱신 후 PhotoStory 125/125 PASS (제품 코드 동일)
- 신규 `PhotoStoryDepthAtmosphereCacheTests` 12건(실 ffmpeg: 프레임 수 보존·색 보존·블룸 밝기·캐시 3컷 재사용)
- 1080p 3초 컷 실측: 종전 2.06s → 신규 전부 ON 3.06s (+48%)
## 편차 / 미검증
- 2.5D 는 인페인팅 없음 → 전경 경계 소프트 고스트 · 합성 격자 사진으로만 육안 확인(실사진 미확인) · MAUI 빌드 미실행
