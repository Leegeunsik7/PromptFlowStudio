# STATUS (2026-12-22) 🔏 포토 스토리 21차 — VP8L 경계 고정 · 릴리스 봉인 점검
## 기준
- a2460c7(20차 · origin/master · origin/main push 완료) → 240fc01(21차 테스트) · push 전(결과 확인 후 진행)
## 변경(제품 코드 무변경)
- `PhotoStoryTwentyFirstPassTests` 7건(실 ffmpeg 불필요): VP8L 은 본문 0xFF/0/쓰레기 · 시그니처 오류 · 빈 본문 · 청크 길이 초과 · VP8X/ICCP 뒤 · 창 밖 모두 통과(헤더 검사까지) ↔ 같은 컨테이너 손실 VP8 손상은 차단
- 합본 경로: VP8L 손상 로고 → 사전 검사 통과 → `-loop 1` 아웃트로 멈춤 → '합성 시간 초과' · 본편 유지 · 임시 파일 0 / VP8 손상 → ffmpeg 미실행 '합성 사전 차단'
- 유지: `720p cas 0.25 → lanczos 1080p` · 💬 모션 자막 · 요약 순서(판정 → ♻ → 🎞 → 🧠) · 프리뷰 분리 · concat 병렬 · GIF `-stream_loop -1`
## 검증
- Release `-warnaserror` **0W/0E** · 필터 실행(실 ffmpeg: 17–21차 · QualityGuardRealFfmpeg · DeliveryGate · ArchitectureGuardrail) **108/108**(7분 55초) · 21차 단독 7/7
- 전체 xUnit 미실행(실 ffmpeg 약 19분 · 제품 코드 무변경 · 테스트 파일 1개 추가) — 마지막 전체 2,620/2,620(20차)
## 알려진 격차 · 제약
- 무손실 WEBP(VP8L) 본문 손상은 사전 차단 불가 → 앱 기본 타임아웃(60초 + 본편 초×3, 상한 1시간) 대기 후 '⚠ 브랜드 아웃트로 누락'(실측 테스트 8초는 주입값)
- MAUI: Android SDK 미설치(XA5300) · iOS 워크로드 없음(NETSDK1147) → 이 PC 빌드 불가 · 실 앱 육안 확인 미실시
## 실전 검수 · 릴리스 봉인 체크리스트
1. 앱 종료 확인 → Release `-warnaserror` 재빌드(`Start_PromptFlowStudio.bat` 은 exe 가 있으면 재빌드하지 않음 → 옛 exe 실행 위험)
2. `Verify_Before_First_Run.bat` 종료 코드 0([1] exe · [2] Wan CLI · [3] NVENC 1초 인코딩 · [4] cas 0.25 → lanczos 1080p + libass)
3. `PFS_FFMPEG` 지정 후 위 필터 실행 108건 통과 · 봉인 직전 전체 xUnit 1회
4. 실 앱: 8컷 자막·BGM·로고(PNG/GIF) 렌더 → '✅ 납품 검수 통과' · 요약 순서 · 💬 · 🏁 아웃트로 1.5초 · 재실행 ♻ 적중
5. 로고는 PNG/JPEG/GIF/손실 WEBP 권장 — 무손실 WEBP 손상본은 타임아웃까지 대기(위 격차)
