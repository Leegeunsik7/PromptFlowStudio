# STATUS (2026-12-07) 📸 포토 스토리 차세대 — 🥁 비트 스냅 · 🎯 피사체 프레이밍 · ↩ Undo/Redo · ⚡ 초고속 프리뷰 · 🎬 영상+스틸 하이브리드
## 변경
- 🥁 `AudioBeatDetector`(Pure BCL · 신규): ffmpeg 모노 16 kHz s16le PCM → 512pt Hann FFT 로그 스펙트럴 플럭스 → 온셋 피킹 → 자기상관 템포(60~200 BPM) + 비트 트래킹. `✨ 스토리 리듬 자동 배치`가 선택 BGM 박자에 컷 경계를 스냅(24fps 프레임 영역 · 컷 1.5~4.5초 · 휩 팬 겹침 0.30초 반영 · 짧은 BGM 은 루프 연장). BGM 미선택/무음/박자 불명 → 기존 고정 리듬 폴백
- 🎯 `ImageFocalPointAnalyzer`(Pure BCL · 신규): 128px 그레이 프레임 Sobel + 대비 밀도 → 적분 영상 40% 창 무게 중심(0.0~1.0 · 신뢰도 0.22 미만은 중앙). `MotionFilterCompiler` 줌·오비트·휩 팬·패럴랙스·화면 채움 크롭 식이 피사체 좌표를 안전 여백 0.18 안에서 추적(중앙 좌표면 기존 식과 문자열 동일)
- ↩ `PhotoStoryHistory`(신규) + `PhotoStoryViewModel`: 불변 JSON 스냅샷 30단계 Undo/Redo — 버튼 + `Ctrl+Z` / `Ctrl+Y`(`Ctrl+Shift+Z`), 글자 입력 칸은 브라우저 자체 되돌리기 유지
- ⚡ `초고속 프리뷰`: 854x480 · `ultrafast` · crf 28 · 오디오 1패스(2패스 loudnorm 측정 생략) · 컷별 ffprobe 생략(`TrustedCuts`) · 스틸 워커 8 → `*_preview.mp4`
- 🎬 카드 슬롯이 Wan 2.2 `.mp4` 수용: `fps=24` 정규화 → 동일 fit/마감 체인 → 카드 길이까지 마지막 프레임 유지(`tpad`) → 스틸 모션 컷과 한 타임라인으로 합본
- 🧪 `SerialHeavyFfmpeg` 비병렬 컬렉션 신설 — `PhotoStoryNextGenTests`(실 ffmpeg 다중 프로세스 실측)를 병렬 풀에서 분리
## 검증
- Release `-warnaserror` 0W/0E · 전체 xUnit **2283/2283 PASS · 병렬 모드 2회 연속**(10 m 20 s · 9 m 57 s · `PFS_FFMPEG` 실 ffmpeg) — 신규 `PhotoStoryNextGenTests` 34건(비트 스냅 · 초점 크롭 좌표 · 30단계 Undo/Redo · 프리뷰/하이브리드 실측)
- 실 ffmpeg 실측: 120 BPM 클릭 트랙 117~123 BPM 검출 · 컷 경계 박자 오차 ≤ 0.07초 / 20장 프리뷰 22.8 → 9.65초 / 4컷 하이브리드 프리뷰 4.0초 vs 본 렌더 8.9초(h264 · 24fps · 디코딩 오류 0)
- 격리 전 병렬 2회는 실패(1차 2281/2282 `RenderQueueResilienceTests` 1건 · 2차 2281/2283 `StoryboardRenderPipelineE2eTests` 2건 — 모두 초 단위 벽시계 단언, 신규 실측의 CPU 포화 + 타 세션 `PlutoCore.sln` 빌드 경합) → 격리 후 2회 연속 통과
## 설계 메모 / 편차
- 컷 길이 상한 4.0 → 4.5초(요청 범위) · `ClampDuration` 0.01초 반올림 → 기존 `PhotoStoryTests` 기대값 갱신(mp4 가 지원 형식이 되어 거부 예시는 `.avi`)
- 영상 카드의 원본 음성은 버림(BGM·효과음 타임라인 유지) · 썸네일은 🎬 자리표시 · 프로브 생략은 프리뷰 전용(본 렌더는 기존 경로 그대로)
- 기존 `PlutoAudioBeatDetector`(Pluto DSP)와 별개로 요청 명칭 `AudioBeatDetector` 를 렌더 계층에 신설(파일 입력 · 루프 연장 전용) — 통합은 후속 후보
## 미검증 / 참고
- 포토 스토리 UI 육안 확인(단축키 포커스 포함) · MAUI 빌드 미실행(신규 파일은 와일드카드 링크 대상, DI 는 기존 `PhotoStoryService` 등록 그대로)
- 벽시계 단언 2개 클래스는 풀에 유지 — 외부 경합이 심한 호스트에서는 재발 가능(`SerialWallClock` 이관 후보)
