# STATUS (2026-12-06) 방송 마스터링 4종 + Openverse 실측 보강
## 변경
- 🎥 `Services/Render/MotionFilterCompiler.cs` 신규: 모션 5종 이징 → `zoompan`(d=1) z/x/y 식 · 휩 팬 `gblur` 0.3s · `xfade=slideleft` 식. `StitchCut.MotionKey` 지정 컷만 선렌더(원본 컷 보존) → 모션 적용 시 copy concat 대신 정규화 재인코딩. 실패/비정방 픽셀 컷은 원본 유지
- `Storyboard.razor` 컷 카드 `[🎥 카메라 모션 프리셋]` 드롭다운(`data-cut-motion`) → `Vm.ApplyStitchMotions`(자동·수동 합본 양쪽) · 구성 저장/불러오기에 `motion` 키 유지
- 🎚 `FFmpegVideoStitchService.Mastering.cs` 신규: 자막/나레이션 구간 BGM −8dB 덕킹(`volume='…':eval=frame` · 어택/릴리즈 0.15s · 인접 구간 병합) + `alimiter=limit=0.95:level=0`. 실패 시 종전 레거시 BGM 인자로 1회 폴백
- 📖 `Services/Export/SubtitlePostProcessor.cs` 신규(100% 로컬): `%LOCALAPPDATA%\PromptFlowStudio\ProperNounDictionary.json`(내장 2건 · 손상 시 내장 폴백 · 수정 즉시 반영) + 한국어 2줄 줄바꿈(18~22자 · 조사/부호 뒤 · '의' 뒤/의존명사 앞 회피). SRT 기록·번인 직전 적용, UI `📖 고유명사 사전 편집` 버튼
- 🗂 `PromptFlowStudio.Tests/RepoSourceSnapshot.cs` 신규: 트리 1회 순회(bin/obj/.git 등 가지치기) + 본문 캐시, 스캔 테스트 8곳 이관 · `AssertNoOffenders` 로 위반 전체 일괄 보고(`docs/rules_testing.md` 규칙 추가)
- 🔧 직전 작업 보완(`OpenverseSfxProvider`): 실 API 응답 1.1~1.8초 → 1초 예산(시도 450ms)에서 검색이 항상 타임아웃되던 문제 → 즉시 로컬 폴백 + 백그라운드 워밍으로 검색 캐시(7일) 저장, 다음 실행부터 적용 · 첫 결과가 12분/15MB 녹음이던 문제 → 2~60초 우선 선택 + 상한 초과 사전 제외 · 병합 불가 캐시 파일 폐기 · 사용자 취소 시 `.part` 정리 · credits.md 동시 기록 잠금
## 검증
- Release `-warnaserror` 0W/0E
- 전체 xUnit 2191/2191 PASS(필터 없음 · 직렬 · 15 m 15 s) — 신규 `BroadcastMasteringTests` 37건 + Openverse 보강 4건
- 실 ffmpeg 9.0.2 실측(`PFS_FFMPEG` 지정): 모션 5종 파싱·픽셀 이동·프레임 수 보존, 덕킹 차이 7~9dB, 피크 ≤ −0.2dB
## 미검증 / 참고
- 스위트 시간: 트리 스캔 구간만 4.1s → 0.1s(실측). 전체는 15~16분대로 사실상 동일 — 병목은 스캔이 아니라 타이밍/GC 직렬 컬렉션
- Openverse: 실 API 는 curl 로 응답 형태·지연만 확인. 앱 내 실 다운로드→병합 E2E 는 미실행
- 앱 UI 육안 확인(드롭다운·사전 버튼) · MAUI 빌드 미실행(신규 Services 는 모바일 링크 감사 테스트 통과)
- 크로스페이드 합본의 휩 팬 `xfade` 는 식만 제공(미결선) · 자막만 있고 나레이션 없는 컷도 덕킹됨(요청 사양 그대로)
