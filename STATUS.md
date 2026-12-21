# STATUS (2026-12-21) ♻ 포토 스토리 11차 — 렌더 전 캐시 예측 · 깊이 맵 사이드카 가드
## 기준
- 860b9b5 → 3278880(코드) · push 전(결과 확인 후 진행)
## 0. 일반 셸 잔여 점검
- `GovernanceOptTests.ProcessRunner_LaunchExternalAsync` 단독 **1/1 통과** · `Verify_Before_First_Run.bat` **EXIT=0**(1~4 전부 OK · NVENC · 720p cas 0.25→lanczos 1080p + libass)
## 변경
- ♻ `PredictCutCacheAsync`: 렌더와 같은 컷 인자 조립기 · 분석은 캐시만 엿봄(ffmpeg 0회) → VM `CachePlan`(250ms 디바운스 · 세대 번호 단일 실행 · 렌더 뒤 재계산) · 화면 칩 "캐시 적중 예상 N컷 · 재렌더 M컷"
- 🔑 컷 키: 깊이 맵 지문 = 경로/시각 → **내용 SHA-256**(같은 내용 재내보내기 = 적중 · 내용 변경 = 재렌더 · 사이드카 등장/제거 반영 확인)
- 🔁 피사체/색조 분석 단일 실행(같은 사진 여러 컷 = 1회) · 대기 레이어 Prime 은 기존 Lazy 중복 차단 확인
- 🛡 `DepthMapInspector`(BCL 헤더): PNG 전 채널/1~16비트 통과 · APNG/CMYK/12비트 JPEG/한 변 <8·>16384/손상 = 타원 폴백
- 📐 비율 불일치 깊이 맵 → 원본 비율로 늘림(90° 회전 비율 = 동일 취급 · 일치 시 그래프 종전과 동일)
- 🛡 `IsSafeDepthMaskChain`(따옴표 밖 `[ ] ;` · 미닫힘 = 타원) · 깊이 컷 ffmpeg 실패 → 그 컷 타원 재시도(캐시 확인 · 실패 내용 기억 = 다음 렌더 즉시 타원)
- 유지: 타원 폴백 · `720p cas 0.25 → lanczos 1080p`
## 검증
- Release `-warnaserror` **0W/0E** · 전체 xUnit(실 ffmpeg · QualityGuardRealFfmpeg · DeliveryGate 포함) **2,496/2,496**
- 신규 하이브리드 실측: AI 영상 mp4 2컷 + 스틸 6컷 · 자막 번인 · 깊이 사이드카(1:1 정규화 · 손상 거부) → **569/569 · PTS 균일 · 납품 검수 통과** · 예측 8/8 = 재렌더 적중 8컷
- 실측 메모: 헤더만 정상인 손상 PNG 는 ffmpeg 9 가 실패 없이 디코딩 → ffmpeg 실패 재시도 경로는 주입 실행기 테스트로 검증
## 미검증
- MAUI 빌드 · 화면 칩 실 앱 육안 확인
