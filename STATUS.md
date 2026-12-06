# STATUS (2026-12-06) 📸 포토 스토리 · 라우드니스/디밴딩 마스터링 · EQ 덕킹 · 합본 샌드박스 · 병렬 테스트 채택
## 변경
- 📸 `포토 스토리`(`/photo-story` · `PhotoStory.razor` · `PhotoStoryViewModel` · `PhotoStoryComposer.cs`): 사진 최대 20장(jpg/png/webp 다중 선택) 카드 그리드 — 순서 이동/삭제 · 컷 1.5~4.0초(기본 2.5) · 1줄 자막 · 모션 7종(시네마틱 5 + 스무스 줌 인/아웃)
- ✨ `스토리 리듬 자동 배치`: 오프닝 overshoot/zoom-in → 전개 orbit/parallax 교차 → 4컷마다 휩 팬 0.3초 + Openverse CC0/PDM 효과음 → 엔딩 zoom-out + 1.5초 브랜드 아웃트로
- ⚡ AI 영상 생성 없이 스틸 → `MotionFilterCompiler.CompileStill`(`zoompan d=N`) 병렬 렌더(≤ 4) → `FFmpegVideoStitchService` 마스터링 직통(업스케일·색보정·자막·사전·BGM·아웃트로). 스토리 저장/불러오기(`.photostory.json`) · 결과 폴더 열기
- 🎚 마스터링: 영상 `gradfun=strength=1.2:radius=8,cas=strength=0.35`(업스케일/색보정 체인 뒤) · 음성 최종 `loudnorm=I=-14:TP=-1.0:LRA=11`
- 🎛 자막 구간 BGM 덕킹 = 볼륨 + `equalizer=f=2200:t=q:w=1.2:g=-6` 동일 `enable='between(t,…)'`
- 🧹 합본 샌드박스: TS 세그먼트·concat 목록·중간 오디오 믹스를 `.{출력}.stitch-{8hex}` 세션 폴더에서 처리, `finally` 로 성공/실패/취소 모두 삭제 + 잔존 폴더 스윕
- 🧪 `[Collection("SerialWallClock")]` 신설 — `LocalEngineProductionTests` · `CommercialLicenseSafetyTests`(초 단위 벽시계 예산, 반복·예산 불변)
## 검증
- Release `-warnaserror` 0W/0E · 전체 xUnit **2249/2249 PASS · 병렬 모드 2회 연속**(8 m 32 s · 8 m 04 s ← 직렬 14 m 31 s, ≈ −43%) — 신규 `PhotoStoryTests` 28건 · `MasteringLoudnessEqSandboxTests`
- 실 ffmpeg E2E: 사진 → 스토리 mp4(h264/yuv420p/24fps · 표준 컷 직통 복사) · 통합 라우드니스 −14 LUFS ±3 범위
- 정식 테스트 명령을 병렬로 갱신(`CLAUDE.md` · `docs/rules_testing.md` · `pfs-ship`). CI yml 은 직렬 유지(`TitanReleaseTests` 고정)
## 설계 메모 / 편차
- 단일 패스 `loudnorm` 은 동적 게인이라 −8dB 덕킹을 되돌림 → 기본 러너는 2패스(실측 → `linear=true`), 주입 러너/실측 실패 시에만 지정 문자열 단일 패스
- 직전 실행의 실패 7건 목록은 복원 불가 → 이번 병렬 실측에서 실패한 3건이 속한 2개 클래스(벽시계 6건)를 격리. `StoryboardRenderPipelineE2eTests`·`RenderQueueResilienceTests` 의 초 단위 예산은 2회 모두 통과해 풀 유지
- JPEG(yuvj420p) 입력은 `out_range=tv` 로 표준화해야 직통 복사 대상이 됨
## 미검증 / 참고
- 포토 스토리 UI 육안 확인 · MAUI 빌드 미실행(Pages/ViewModels 는 데스크톱 전용, 모바일은 `PhotoStoryService` DI 만)
- 텔레메트리 없는 모듈이라 HUD `gth-vXY` 카드 미추가 · 명령 팔레트 메뉴 목록 미수정
