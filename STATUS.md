# STATUS (2026-12-07) ⚡ 저사양(RTX 5050 · 8GB VRAM) 렌더 병목 해소 — NVENC 자동 가속 · 초경량 터보 · 프로브 캐시 · 단일 패스 마스터링
## 변경
- ⚡ `GpuEncodeRunner`(신규): 합본·마스터링·프리뷰·포토 스토리의 `libx264` 인자를 실행 직전 `h264_nvenc -preset p4 -rc vbr -cq 20 -b:v 0` 로 치환(프리뷰 `ultrafast` → `p1` · CQ 유지) → 실패하면 같은 작업을 원본 libx264 인자로 재실행, 연속 2회면 세션 CPU 고정. 감지는 기존 `HardwareAccelDetector`(`-encoders` + 1프레임 실검증)를 앱 시작 때 1회 캐싱. 인자 빌더는 무변경 · 동시 NVENC 4개 초과분은 CPU
- ⚡ 초경량 터보(`LowVramTurboProfile` · `EngineConfigService.LowVramTurboEnabled` · 엔진 설정 패널 토글 · 기본 OFF): 출력 상한 `768×432` · `8-step` · `65프레임`. `comfy_wan_cli.py --turbo`(레포 밖 `D:\Project\PromptFlowStudioTools` · 백업 `.bak-20261207-preturbo`)가 추론 `736×416`(32px 격자) → 보간+정렬+타임스케일 24000 을 1패스로 처리. 스크립트가 `--turbo` 를 지원할 때만 플래그 부착
- 🪶 `LowSpecResourceGuard`(신규): 로컬 GPU 추론 구간 동안 앱 우선순위 `BelowNormal` · 관리 힙 압축 회수 · 미리보기 `<video>` 정지(`promptflow.renderLite`) · WebView2 `MemoryUsageTargetLevel=Low` → 종료 시 복원. CLI 가 띄우는 ComfyUI 서버는 `NORMAL_PRIORITY_CLASS` 고정
- 🗂 `MediaProbeCache`(신규): 파일별 ffprobe 3종(해상도 · 길이 · 스트림 규격)을 1회 호출로 통합 + 파일 지문(경로·크기·수정 시각) 캐싱. `FFmpegVideoStitchService` 기본 프로버 3개와 QC 길이 측정이 공유
- 🚀 자율 최적화 — 단일 패스 마스터링(`SinglePassMastering` 기본 ON): 마스터 필터와 자막 번인이 함께 걸리면 `-vf "필터,subtitles=…"` 1회 인코딩(종전 2회 연속 전체 재인코딩). 실패 시 종전 2패스 폴백
## 검증
- Release `-warnaserror` 0W/0E · 전체 xUnit **2351/2351 PASS**(병렬 모드 · 13분 · `PFS_FFMPEG` 실 ffmpeg) — 신규 31건(`LowSpecTurboNvencProbeCacheTests` 27 · `LowSpecNvencRealFfmpegTests` 3 · 토글 영속 1). 1차 실행은 2건 실패(아래) 후 수정·재실행
- 실측(RTX 5050): 60초 720p→1080p 마스터 패스 libx264 75.0초 → NVENC 6.5초(노이즈 합성 소스 = x264 최악 조건) / 30초 필터+번인 libx264 2패스 7.4초 → 단일 패스 4.0초 → NVENC 단일 패스 2.4초 / ffprobe 1회 62ms · 캐시 적중 0.15ms / NVENC+libx264 세그먼트 혼합 concat copy 디코딩 오류 0 / 폭 8192 입력은 NVENC 거부 → libx264 구제
## 편차 / 미검증
- 터보 컷 후처리는 `--encoder cpu` 기본: 4초 컷은 libx264 0.16초 대 NVENC 1.03초(세션 초기화)로 CPU 가 빠름. 짧은 세그먼트(2초 640×360)도 NVENC 460ms 대 libx264 104ms — NVENC 이득은 긴 합본·마스터링 패스
- "CPU 부하 80% 감축"은 측정하지 않음(벽시계만 실측). 터보 추론 시간은 미실측 — 연산량(픽셀×프레임×스텝)이 균형 품질의 49% 라는 계산값뿐
- `ComfyUiVideoEngine.cs` 에는 ffprobe 호출이 원래 없었음(중복 프로브는 합본 서비스에만 존재)
- `StoryboardStitchService_ExtrasPath_CropRunsBeforeSubtitleBurn` 은 '크롭 호출 뒤 번인 호출' 단언을 '한 체인 안에서 크롭 → 자막' 단언으로 갱신. 1차 실행의 다른 1건(`Lossless1080pBitstream_And_LiveChatGateway_Check` · 벽시계 예산)은 단독·재실행 통과
- 앱 UI 육안 확인(토글 · 렌더 중 미리보기 정지) · 실제 ComfyUI 터보 렌더 · MAUI 빌드 · `git push` 미실행. HUD 카드 미추가
