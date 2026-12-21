# STATUS (2026-12-21) ♻ 포토 스토리 13차 — 내용 변경 1컷 캐시 예측 · 노트/칩 일관성 회귀
## 기준
- 38bf7a3(origin/master · origin/main push 완료) → 8642682(코드·테스트) · push 전(결과 확인 후 진행)
## 변경
- 🔮 `SceneColorHarmonizer.HarmonizeWithOneUnknown`: 색조 미지 컷 1개 → 기준 중앙값을 알려진 이웃 순서 통계 구간으로 한정, 구간 양 끝(±1e-9)에서 보정값 동일 + 대비·채도 문턱 비교차일 때만 확정
- ♻ `PredictCutCacheAsync`: 미지 1컷 = 확정 컷만 키 조회(나머지 재렌더) · 미지 2컷 이상 = 종전 보수 0 유지 · ffmpeg 무실행
- 유지: `720p cas 0.25 → lanczos 1080p` · 모션 자막 · 569 프레임 · 납품 게이트 규칙 · `DepthNoteKo` 형식
## 검증
- Release `-warnaserror` **0W/0E** · 전체 xUnit(실 ffmpeg `PFS_FFMPEG`) **2,519/2,519**
- 신규 13차 8건: 무작위 3,000회 대조(확정 필터 = 실제 Harmonize, 미지 값 null·극단·무작위) · 하이브리드 내용 변경 예측 4 = 실제 4(12차 0) · mp4 내용 변경 · 2컷 변경 보수 0 ≤ 실제 3
- 노트/칩: Undo/Redo 칩 대기→확정 수치 = 직접 예측 · 사이드카 삭제/복원 노트 잔존 없음 · mp4 2 + 스틸 3 노트 마스터 문구·납품 요약·프리뷰 각 1회
- `PhotoStoryQualityGuardRealFfmpegTests` 16/16(실 ffmpeg)
## 알려진 격차
- 미지 컷의 값에 따라 기준이 실제로 움직이는 구성은 여전히 과소 예측(과대 예측 없음, 테스트 고정)
## 미검증
- MAUI: Android SDK 미설치(XA5300) · iOS 워크로드 없음(NETSDK1147) → 빌드 불가 · 화면 칩 실 앱 육안 확인
