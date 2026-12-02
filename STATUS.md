# STATUS (2026-12-02) — Phase 5 · Step 5.3 컷 재배치 · 컷별 길이 · 합본 BGM

## Phase 요약
- P1–P4.4: Pluto 앵커·QC 자가치유 · 라이브 커머셜 · 렌더 큐 크래시 복구 · 갤러리 일괄 학습/ZIP · 인스톨러/모바일 호환 클로저
- P5.1: 🧬 스타일 복제 / P5.2: 🛡️ 멀티 엔진 우회 / P5.3: 🎞️ ◀/▶ 재배치 · ⏱️ 3초/5초 · 🎵 합본 BGM

## Step 5.3 변경
- `Storyboard`: 컷 카드 ◀/▶(참조 기반·연타 안전·합성 중 잠금) → 낡은 마스터/합본 미리보기 해제 · 3초/5초 칩 · 합본 BGM 선택/해제 + 음량 10~100%(기본 35%)
- `StoryboardViewModel`: `MoveEarlier/MoveLater` · `SetCutDuration`(선택지 검증) · 전송 순서 스냅샷 → `BuildStitchOrder`/`ApplyStitchOrder`(전송 후 재배치를 재렌더 없이 합본에 반영) · BGM 상태
- `FFmpegVideoStitchService`: `StitchBgm`(mp3/wav/m4a · 0바이트/누락 검증 · 음량 클램프) · `BuildBgmMixArgs`(`-stream_loop -1` + `atrim` 정확 길이 · 1.0s/1.5s 페이드, 짧은 영상 40% 축소 · 무음 영상 BGM 단독 / 음성 있으면 `amix`) · 실패·취소 시 `.bgm.mp4` 정리 · BGM 없는 합본 폴백

## 검증
- Desktop/Tests Release `-m:2 -p:BuildInParallel=false -warnaserror` 0W/0E
- 대상 xUnit 142/142(MultiCut·MultiDuration·Rehydration·Titan, 신규 9) · Pluto 9/6/2 · DI 패리티 불변

## 다음
- 전체 xUnit 회귀 1회 · 실 ffmpeg로 BGM 루프/페이드 청취 확인(`amix normalize` ffmpeg ≥4.4 필요)
