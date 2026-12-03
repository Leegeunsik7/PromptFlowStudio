# STATUS (2026-12-03) — 스토리보드 폴리시: 깨진 컷 썸네일 제거 · 내장 무료 BGM 4종 + 미리듣기
## 수정
- 컷 카드 썸네일: WebView2 차단 원시 경로 → `StoryboardQuickStart.TryGetImageDataUri`(≤4MB · 경로+LastWriteTimeUtc 캐시 · 부재 시 null)
  - 이미지 없음/유실 시 깨진 아이콘 대신 `🖼️ 참조 추가`(컷 전용 I2V 참조 지정) · `<img onerror>` 가드
- `BuiltInBgmLibraryService`: FFmpeg lavfi(aevalsrc 화음 + lowpass + 에코 + 페이드) 18초 24kHz WAV 4종
  → `%LocalAppData%\PromptFlowStudio\bgm_presets\` 캐시(임시→검증→이동) · ffmpeg 부재/실패 시 null
- 자막&BGM 카드: 프리셋 `<select>`(없음 · 4종 · 로컬 파일) · `▶ 미리듣기/⏹ 정지`(data:audio `<audio>`) · 선택 즉시 35% 결선
- 마스터 접미사: 실제 총 길이 ≈15초 → `_15s.mp4`, 그 외 `_full20s.mp4` · 내보내기 파일명 동일 규칙
## 검증
- 실 ffmpeg로 4종 합성 확인(864KB · 피크 −13.5~−17.9dB → +6dB 게인 적용)
- Desktop/Tests Release `-m:2 -warnaserror` 0W/0E(bin/VerifyRelease — 앱 실행 중 잠금 회피)
- 대상 필터 310/310 + StoryboardStitchAndStock 포함 312/312 PASS · 신규 테스트 12
- Pluto 9/6/2 · DI 변경 없음(서비스는 페이지 내 인스턴스)
## 다음
- 앱 재시작 후 실화면 확인(컷 카드 참조 추가 · BGM 미리듣기 재생)
