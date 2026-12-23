# STATUS (2026-12-24) 📸 포토 스토리 32차 1단계 — 공동 분석 실경로 · 깊이 맵 캐시 · 휴리스틱 깊이 생성
## 기준
- 31차 0129eb4 push 완료(origin/master = origin/main = 0129eb4) · 32차 코드/테스트 29bebcd(**push 안 함**)
## 변경(32차)
- 🔗 `JointAnalyzer` 주입점 — 주입 실행기(E2E 벤치)도 공동 분석(사진당 디코드 3 → 2) · `LastJointAnalysisRuns` 보고 · 벤치 기본 공동(`PFS_BENCH_JOINT=0` = 종전)
- 🗂 깊이 맵 캐시 `%LOCALAPPDATA%/PromptFlowStudio/depth-maps/depth_{내용해시}_{크기}.depth.png`(`PFS_DEPTH_DIR`) — 원본 폴더 불변 · 사진 옆 사이드카 우선
- 🧠 `HeuristicDepthMapGenerator` — ffmpeg 1회(디테일 밀도 0.6 + 지면 경사 0.4 · 512px 회색조) · 기존 맵 덮어쓰지 않음 · `scripts/make_depth_maps.ps1`
## 검증
- 31차 전수 xUnit(실 ffmpeg) **2741/2741**(19분 20초) → push
- 32차 Release `-warnaserror` 0W/0E · 32차 테스트 18/18 · 휴리스틱 맵 위/아래 휘도 51.8/148.7
- 32차 전수 재실행은 메모리 부족으로 1분 22초에 중단됨 — 그때 `OutroTimeout_DoesNotCountTheAudioWait`(0.4초 타이밍) 1건 실패 · 단독 3회 14/14 통과
## 실측 `외관촬영` 9컷(원본 경로 · 다이내믹 CF · NVENC · 효과음 제외)
| 구성 | 첫 렌더 | 재렌더(BGM 교체+자막 1컷) | 공동 분석 | 프레임 | LUFS | TP | 🧠 |
|---|---|---|---|---|---|---|---|
| 깊이 맵 없음 | 11.29초 | 4.84초 | 9회 | 533/533 | −14.1/−14.3 | −2.5/−3.4 | 폴백 약 5컷(사이드카 없음) |
| 휴리스틱 맵(생성 2.29초) | 10.46초 | 4.26초 | 9회 | 533/533 | −14.1/−14.3 | −2.5/−3.4 | 분리 강 5컷 |
## 미검증 · 한계
- 32차 전수 xUnit 완주 · 휴리스틱 맵의 체감 품질(실사진 패럴랙스 시청) · 9컷 = 533프레임(360/360 은 다른 구성 기준) · MAUI 빌드
