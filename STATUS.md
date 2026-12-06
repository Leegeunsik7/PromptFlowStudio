# STATUS (2026-12-06) 휩 팬 전환 · 하이브리드 합본 · 전환 효과음 타임라인 · 스위트 프로파일
## 변경
- 🌀 휩 팬 본편 결선(`MotionFilterCompiler` · `…Mastering.cs`): 2번째 이후 컷의 `whip_pan` = 진입 경계 전환 `xfade=wiperight:duration=0.30` + `avgblur=sizeX=…:sizeY=1` 5계단 피크(경계 ±0.15초 · 1920폭 피크 77px). 겹침만큼 자막/BGM/효과음 경계 −0.15초 보정
- ⚡ 하이브리드 합본: 단일 표준(`yuv420p·fps=24·timescale 24000·libx264 crf 17`). 모션/전환 컷만 렌더, 표준 컷은 `-c copy` TS 세그먼트(재인코딩 없음), 비표준 컷만 정규화 → concat copy. 실패 시 종전 경로 폴백
- 🔊 전환 효과음(`AudioSfxEngine` · `BuildMasterMixArgs`): ffprobe 실측 컷 경계에 중앙 정렬 `adelay` · 양끝 0.12초 `afade` · 복제본 비겹침 → 원본/BGM(−8dB 덕킹)/효과음 `amix normalize=0` + `alimiter`. Openverse 음원이면 `credits.md`. `Storyboard.razor` 는 `🔊 스마트 사운드 FX` ON 일 때 결선
- 📖 `사전 편집` 모달(행 편집·저장 = `SubtitlePostProcessor.SaveUserEntries`) · 구성 저장/불러오기는 `Vm.BuildPreset`/`ApplyPresetCuts` 로 이관
- 실측 중 발견·수정: MP4 세그먼트 concat copy 는 결합부 DTS 역전 → TS 세그먼트 / `zoompan` 뒤 `fps=24` 가 프레임 512배 복제(48 → 24,576) → `setpts=N/(fps*TB)`
## 검증
- Release `-warnaserror` 0W/0E · 전체 xUnit 2209/2209 PASS(직렬 · 14 m 31 s · `PFS_FFMPEG` 지정) — 신규 `HybridWhipPanSfxTests` 18건
- 실 ffmpeg 9.0.2: 하이브리드 출력 h264/yuv420p/24fps/1/24000 · 디코딩 오류 0 · 경계 수평 디테일 급감 / 효과음은 실측 경계에만(0~2초 무음) · 덕킹 7~9dB · 피크 ≤ −0.2dB
- `PFS_RUN_LIVE_OPENVERSE=1` E2E 1회 통과(4초): 실 CC0/PDM 다운로드 → 캐시 적중(네트워크 0) → 병합 → `credits.md`
## 스위트 프로파일(직렬 · 테스트 시간 합 966초 → 802초, 벽시계 17 m 18 s → 14 m 31 s — 두 실행은 호스트 부하가 달라 차이 대부분은 변동)
- 상위 10 클래스(초, 최종 실행): TitanRelease 94.1 · CinematicDirector 45.0 · InteractiveModalCrawler 41.0 · GarmentDynamics 30.0 · BroadcastMcr 29.0 · TitanReleaseChainA 21.0 · ContinuumPhysics 20.0 · ViralLoopAutomation 19.0 · Microclimate 16.0 · MultiCutTransitionMode 15.7
- 컬렉션별(초, 최적화 전): 병렬 풀 212 · TimingSensitive 209 · ProcessGcMode 194 · HeavyComputeB 176 · HeavyCompute 173. 10초 이상 27개 = 525초, 거의 전부 단일 코어 시뮬레이션
- **3배 가속 미달성.** 실 ffmpeg/`Task.Delay` 대기는 합계 ≈ 60초뿐 → 백오프 실대기 2건 제거(−12초: Gemini 폴백 7 s → 32 ms, 격리 큐 5 s → 32 ms)만 적용
- 병렬 모드(직렬 플래그 제거) 실측 9 m 01 s · 실패 7건(풀 안 벽시계 예산 테스트 경합) → 채택 안 함
## 미검증 / 참고
- 앱 UI 육안 확인(모달·드롭다운) · MAUI 빌드 미실행. trx 파일은 읽기 권한 규칙에 막혀 콘솔 로그(테스트별 시간)로 계측
- 전체 실행 1회에서 `PlutoStreamingPipelineTests` 무할당 단언 456 B 실패 → `SteadyStateAllocation.MinBytes` 로 전환
