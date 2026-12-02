# STATUS (2026-12-02) — 고급 설정 3카드 정리 · 🚀 원클릭 영상 제작 · 렌더 워커 라이브 진단
## 변경
- `⚙️ 고급 설정` 펼침 = 3카드만: ① 화면 비율(16:9/9:16)&컷 길이(15초 3컷/20초 4컷) ② 📝 자동 자막 · 🎵 BGM(35% 자동) ③ 기준 이미지 드롭 · 💾 저장/📂 불러오기
- 레거시(바이럴 훅 · 아기 프리셋 · Long→Shorts · 8플랫폼 · 미니 타임라인 · 스토리 아크 · 립싱크/카메라 칩)는 `ShowLegacyPanels=false` 게이트 — 메서드·마커 보존
- 히어로 2버튼: `✨ N컷 프롬프트 미리 구성` · `🚀 원클릭 15초 영상 바로 제작`(빈 덱/새 입력/컷 수 변경 시 자동 구성 → 큐 전송 → 자동 합본)
- 자동 합본이 BGM/자막 설정 시 FFmpeg 합본(BGM·자막 번인) 사용, 실패 시 기본 합본 폴백

## 렌더 정체 수정
- `RenderQueueService`: 워커 세대 가드(이전 워커 finally 가 새 워커 플래그 삭제 → 이중 워커/유휴 오판) · 예외 종료 무음 삼킴 → 로그 + `LastWorkerError` + 처리 중 컷 Queued 복귀 + 1초 후 자가 재기동
- `WakeWorker()`(인터페이스 기본 구현) — 전송 직후 · 1.5초 폴링에서 정체(대기>0·처리 0) 감지 시 즉시 기동
- UI: `PeriodicTimer` 1.5초 + `InvokeAsync(StateHasChanged)` — `[Wan 클라우드] 1/3컷 생성 중... (경과 18초 · 40%)`, 엔진/API 오류 빨간 줄, `⏹ 중지`(CancelJobGroup)
- 완성 배너: ▶ 바로 재생 · 🖼️ 로그인 배경으로 적용 · 📂 폴더 열기

## 검증
- 앱 미실행 · Desktop/Tests Release `-m:2 -warnaserror` 0W/0E
- 대상 필터(MultiCutTransitionMode·RenderQueueResilience·TitanRelease) 290/290 PASS · 스토리보드/큐/Pluto 관련 596/596 PASS · 신규 테스트 5
- Pluto 9/6/2 · DI 변경 없음

## 다음
- 실기기 육안 확인(🚀 → 라이브 줄 → 완성 배너) · 전체 회귀 1회
