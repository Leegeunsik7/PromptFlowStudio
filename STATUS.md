# STATUS (2026-12-21) 🧯 포토 스토리 17차 — 손상 로고 아웃트로 정지 차단(헤더 선검증 + 타임아웃)
## 기준
- db2dc9e(origin/master · origin/main push 완료) → 8baa154(코드·테스트) · push 전(결과 확인 후 진행)
## 변경
- `BrandOutro.IsLogoFileValid/IsLogoHeaderValid`: 앞 33·끝 12바이트 경량 검사(PNG 시그니처·IHDR·IEND / JPEG·WEBP·GIF·BMP) → 무효 로고는 ffmpeg 미실행 사전 차단
- 아웃트로 ffmpeg: 호출자 취소 토큰과 연동된 타임아웃(기본 120초 + 본편 초×8 · 상한 2시간 · `OutroTimeout` 주입 · 0 이하 = 무제한)
- 결과 `BrandOutroOutcome`: 실패/차단/시간 초과 → 임시 `.outro.mp4`·문구 txt 정리 · 본편 유지 · `⚠ 브랜드 아웃트로 누락`(납품 불가) · 사용자 취소는 종전대로 `취소됨`
- 문구: `생략(ffmpeg 합성 실패)` 불변 + `생략(로고 이미지 손상 — 합성 사전 차단)` · `생략(합성 시간 초과 N초)`
- 유지: `720p cas 0.25 → lanczos 1080p` · 모션 자막 · 요약 순서(판정 → ♻ → 🎞 → 🧠) · 프리뷰 분리
## 실측(실 ffmpeg 9.0.2)
- 손상 PNG 4종(텍스트·시그니처만·잘림·IDAT 손상) 모두 `-loop 1`에서 15초 타임아웃까지 정지 확인 → 앞 3종은 헤더 차단, IDAT 손상은 타임아웃
- 텍스트 로고: 사전 차단 8.2초 · IDAT 손상: 8초 타임아웃 후 16.6초 종료 — 둘 다 **569/569** PTS 균일 · 요약 순서 각 1회 · 잔여물 없음
## 검증
- Release `-warnaserror` **0W/0E**
- 17차 단위(사전 차단·타임아웃·취소 구분·0=무제한) · `PhotoStoryQualityGuardRealFfmpegTests` **21/21** · PhotoStory/DeliveryGate **283/283**
- 전체 xUnit(실 ffmpeg `PFS_FFMPEG`) **2,563/2,563**(17분 16초, 1회)
## 알려진 격차
- 헤더는 정상이고 본문만 손상된 로고는 타임아웃(기본 수 분)까지 대기 후 누락 처리 — 디코드 검사 미도입
- 미지 컷 값에 따라 기준이 움직이는 구성은 여전히 과소 예측(과대 예측 0)
## 환경 제약
- MAUI: Android SDK 미설치(XA5300) · iOS 워크로드 없음(NETSDK1147) → 이 PC 빌드 불가 · 실 앱 육안 확인 미실시
