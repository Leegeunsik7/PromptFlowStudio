# STATUS (2026-12-06) 상업 라이선스 안전 3종 (#46 · #52 · #13)
## 변경
- #46 Remotion: NuGet/npm(package-lock 포함)/소스 import 실의존 0건. 'remotion' 검색 적중은 `AvatarEmotionTag` 등 'Emotion' 부분일치뿐 → `LiveToShortsAutoClipperStudioRunner.cs` 감사 주석 + 회귀 테스트 3종으로 고정
- #52 `Services/AI/OpenverseSfxProvider.cs` 신규: BCL `HttpClient`·`System.Text.Json`, 쿼리 `license=cc0,pdm` 고정 + 응답 2차 화이트리스트(cc0/pdm 외 전량 폐기) · https/GUID/확장자 검증 · 검색 1초 예산(시도 450ms·백오프 50→100ms) · 다운로드 8초·20MB 상한 · `PFS_OPENVERSE_DISABLE=1` 차단
- `SfxCreditsWriter`: 병합 성공 시 출력 폴더 `credits.md`(제목·작성자·라이선스·원본 URL) 원자적 기록, URL 중복 차단, cc0/pdm 외 거부
- `AudioSfxEngine.AutoFoleyAsync`: 선택 인자 `openverse`(기본 null=종전 로컬 전용 동작). `Workspace.razor` 는 `OpenverseSfxProvider.Shared` 전달 → 실패 시 즉시 로컬 SFX 폴백
- #13 `Services/Storyboard/CinematicMotionPresets.cs` 신규: 오버슈트 0.5s · 스태거 0.07~0.16s · 오빗 3.0s · 패럴랙스 3.0s · 휩 팬 0.3s(표준 이징 수식, 0B). `StoryboardPresetService.DefaultMotionPresets` 노출
## 검증
- Release `-warnaserror` 0W/0E
- 전체 xUnit 2150/2150 PASS (신규 `CommercialLicenseSafetyTests` 포함, 필터 없음)
## 미검증 / 참고
- 실 Openverse API 라이브 호출·실 ffmpeg 병합은 미실행(가짜 핸들러/먹서로 검증)
- 모션 프리셋 UI 노출(선택 드롭다운) 미구현 — 데이터·수식 계층만
- MAUI 빌드 미실행(Services 와일드카드 링크 대상)
