# STATUS (2026-12-22) ⚡ 포토 스토리 19차 — 아웃트로 NVENC 라우팅 · 아웃트로+BGM 병렬 오디오 · JPEG/BMP 손상 본문 사전 차단
## 기준
- e4c1091(origin/master · origin/main push 완료) → f7dbf30(코드·테스트) · push 전(결과 확인 후 진행)
## 변경
- `GpuEncodeRunner.ExplicitOutputSeconds`: `-t` 없는 영상 입력(본편)이 있으면 입력 `-t`(로고 1.5초)를 출력 길이로 보지 않음 → 아웃트로가 libx264 단편으로 빠지던 결함 수정(7.15 → 1.52초)
- 아웃트로 + BGM: BGM 오디오를 번인·아웃트로와 동시에 마스터(계획 = 본편 + 1.5초) → 실측 길이 ±0.05초 안이면 무손실 먹스, 아니면 18차 직렬 그대로(`ParallelOutroAudio`)
- 로고 검사: PNG 1회 순차 읽기 · JPEG(SOS 전 마커 체인) · BMP(DIB 헤더 138B) 구조 검사 → 본문 쓰레기 JPEG/BMP(ffmpeg 무한 대기) 사전 차단 · WEBP/GIF 헤더까지
- 유지: `720p cas 0.25 → lanczos 1080p` · 💬 모션 자막 · 요약 순서(판정 → ♻ → 🎞 → 🧠) · 프리뷰 분리 · 문구 불변
## 실측(8컷 자막·NVENC·BGM·로고 아웃트로 · 18↔19 ABBA 5회 · 부하 CPU 26–68%)
- 첫 렌더 17.54초(14.23–24.09) → **10.27초**(9.60–17.49) · 캐시 적중 재렌더 10.63초(9.35–17.00) → **4.91초**(4.12–6.88)
- 프레임 605/605 PTS 균일(10/10) · 무손실 기준본 대비 SSIM 0.9714 → 0.9718 · PSNR 44.24 → 44.68dB
## 검증
- Release `-warnaserror` **0W/0E** · `PhotoStoryQualityGuardRealFfmpegTests` 25/25 · 17–19차 + DeliveryGate 88/88
- 전체 xUnit(실 ffmpeg) **2,607/2,607**(14분 41초) — 직전 회차 타이밍·할당 예산 플래키 3건(미변경 영역)은 단독 2회 통과
## 알려진 격차
- WEBP 본문 손상(VP8 0xFF)은 여전히 타임아웃까지 대기 · GIF 로고는 `-loop 1` 미지원으로 아웃트로 항상 실패(종전부터)
## 환경 제약
- MAUI: Android SDK 미설치(XA5300) · iOS 워크로드 없음(NETSDK1147) → 이 PC 빌드 불가 · 실 앱 육안 확인 미실시
