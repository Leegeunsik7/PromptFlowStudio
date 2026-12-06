# STATUS (2026-12-06) 상용 배포 전 실전 안전장치 3종
## 변경
- 🎵 `FFmpegVideoStitchService`: 아웃트로 덧붙임 후 ffprobe 실측 최종 길이(`MeasureFinalDurationAsync`)로 BGM `atrim`·`-t`·마지막 1.5초 `afade=t=out` 정렬. 측정 실패/0/계획 대비 2초 초과 이상치는 계획 길이(본편+1.5초) 유지. BGM 입력 `-stream_loop -1` 무한 루프 유지
- 🚀 `Start_PromptFlowStudio.bat`(루트, CRLF): `PromptFlowStudio\bin\Release\net8.0-windows\PromptFlowStudio.exe`(→ 루트 `bin\…` 대체) 있으면 즉시 실행, 없으면 `dotnet build … -c Release` 후 실행. SDK 부재·빌드 실패 시 안내 후 중단
- 🧪 `ReleaseSafetyNetTests`(신규 6): 실측 길이 정렬 · 폴백 3종 · 런처 계약 · 실 ffmpeg E2E
## 검증
- Release `-warnaserror` 0W/0E
- 전체 xUnit 2121/2121 PASS (19m23s)
- 실 ffmpeg.exe 실측(`PFS_REQUIRE_FFMPEG=1`): 무음 3초×2 + 2초 BGM + 로고 PNG → 자막 번인 · BGM · 1.5초 아웃트로 · 105% 크롭 · 1080p 색보정
  - h264 1920×1080 + aac, 총 7.3~7.8초, 오디오가 아웃트로 끝까지 지속, BGM 원본 길이 이후 구간 유음(루프), 마지막 구간 페이드 감쇠
## 미검증 / 참고
- 런처 bat 실제 더블클릭 실행 · 앱 UI 실기 · MAUI 빌드 미실행
