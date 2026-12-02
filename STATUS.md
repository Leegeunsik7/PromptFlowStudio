# STATUS (2026-12-02) — Phase 6 · Step 6.2 캐릭터 & 시리즈 시드 뱅크

## Phase 요약
- P1–P5: Pluto 앵커·QC 자가치유 · 렌더 큐 복구 · 스타일 복제 · 멀티 엔진 우회 · 합본 BGM · 릴리스 회귀 클로저
- P6.1 멀티 컷 자동 자막 / P6.2 🎭 캐릭터 뱅크(Workspace · Storyboard · Commercial)

## Step 6.2 변경
- `CharacterSeedVaultService`(Services/Prompt): `character_seed_vault.json` 20 슬롯 · 원자 tmp→move · `.corrupt` 백업 복구 · 제어문자 정규화 · `_vault_refs/` 참조 이미지 사본
- DI: `MainForm.cs` + `MauiProgram.cs` 동일 등록
- Workspace: 컴팩트 바 `🎭 캐릭터 뱅크` 팝오버(저장: 앵커+핀 시드+첫 프레임 / 적용: 멱등 앵커 주입·시드 핀·작업 사본 I2V 바인딩)
- Storyboard: 공유 `주인공·의상·장소 앵커` 입력 + 슬롯 적용(MasterSeed · 프로젝트 앵커 이미지) · `SubjectIdentity` 변경 시 낡은 컷 앵커 동기화
- Commercial: 슬롯 → 제품/피사체 앵커 · 조명 톤 · `PinnedSeed`(Job.Seed) · 제품 I2V
- `RenderCacheCleaner.IsPrunable`: `_vault_refs` 세그먼트 영구 보호

## 검증
- Desktop/Tests Release `-m:2 -p:BuildInParallel=false -warnaserror` 0W/0E
- 지정 필터(WorkspaceCompact·MultiCut·FinalPolish·TitanRelease) 197/197 PASS(신규 Vault 9건 포함) · 인접 VM/Cleaner 183/183 PASS
- 모바일 빌드 미실행 · UI 육안 확인 미실행

## 다음
- 실 앱에서 슬롯 저장/적용 육안 확인 · 전체 xUnit 회귀
