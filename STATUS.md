# STATUS (2026-12-22) 🧯 포토 스토리 18차 — IDAT 손상 로고 사전 차단 · 아웃트로 타임아웃 현실화 · 💬 모션 자막 회귀 가드
## 기준
- 206986b(origin/master · origin/main push 완료) → 91771a3(코드·테스트) · push 전(결과 확인 후 진행)
## 변경
- `BrandOutro.IsPngBodyValid`: 청크 CRC · 연속 IDAT · zlib 해제 길이 = IHDR 기대치(Adam7) · 행 필터 0~4 → 헤더 정상·본문 손상 PNG도 ffmpeg 미실행 차단
- 아웃트로 기본 타임아웃 120초 + 본편×8(상한 2시간) → **60초 + 본편×3(상한 1시간)** · 24초 본편 312초 → 132초
- 근거 실측(1080p24 libx264 fast crf18, 24초): 16스레드 3.1초 · 2스레드 21.7초(0.9초/초) → 2코어 저사양 대비 3배+ 여유
- 실 ffmpeg 17차 가드: idat = 사전 차단으로 전환 · 헤더 정상 손상 JPEG(SOI+쓰레기+EOI, 실측 15초+ 정지) 추가 → 타임아웃 경로 유지
- 💬 15·16·17차 실측에 `📝 자막 번인 · 💬 모션 자막` 1회 · 번인 생략 없음 · `.kinetic.ass` 잔여 없음 단언 추가
- 유지: `720p cas 0.25 → lanczos 1080p` · 요약 순서(판정 → ♻ → 🎞 → 🧠) · 프리뷰 분리 · 문구 불변
## 검증
- Release `-warnaserror` **0W/0E**
- `PhotoStoryQualityGuardRealFfmpegTests` **22/22** · PhotoStory/DeliveryGate(17·18차 포함) **327/327** · ffmpeg 산출 PNG 9종 오탐 0
- 전체 xUnit(실 ffmpeg `PFS_FFMPEG`) **2,585/2,585**(16분 15초, 1회)
## 알려진 격차
- PNG 외(JPEG·WEBP·GIF·BMP) 본문 손상은 여전히 타임아웃(24초 본편 132초)까지 대기 후 누락 처리
- 미지 컷 값에 따라 기준이 움직이는 구성은 여전히 과소 예측(과대 예측 0)
## 환경 제약
- MAUI: Android SDK 미설치(XA5300) · iOS 워크로드 없음(NETSDK1147) → 이 PC 빌드 불가 · 실 앱 육안 확인 미실시
