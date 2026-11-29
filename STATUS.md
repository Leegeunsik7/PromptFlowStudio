# STATUS (2026-11-29)

## 최근 작업 — Phase 2 · Step 2.1: 작업실 5초 단일 생성 메타 · 👎 1줄 메모 · 시드 톤 정렬
- 🛡️ 5초 단일 생성 `.meta.json`: `rawPrompt` · `refinedPrompt` · `wasRefined` · `modelFamily` · `qcStatus` + 갤러리 호환 `metadata`(`prompt.raw`(보정 시) · `wan.family` · QC 키) — `SingleRenderMeta` · `WanJobState.StartAsync(req, meta)` · `CompletedRenderMeta()`
- 🖼️ 갤러리: `wasRefined:false` → '원문' 유지(앵커·표정 구문만 붙은 프롬프트 오표시 방지)
- ✍️ 👎 어색함 1줄 메모(선택 · 80자): 정화(제어문자/꺾쇠/중괄호 제거) → 키워드 매핑 영문 네거티브 + 메모 원문 → 유사 프롬프트 표적 회피 규칙(`사용자 메모` · 동일 메모 강화)
- 자율 발견 수정: Reset/새 작업 즉시 실패 시 QC 배지 잔존 · 렌더 중 듀레이션/화면비/시드 변경 시 5초 클립 메타 오기록(시작 시점 값 고정) · 5초 자동 첫 프레임 시드가 정체성·표정 합성 전 프롬프트로 생성되던 문제 + 시드 지시에 조명/구도 큐 · 화면비 구도 명시
- Pluto 9/6/2 · DI 패리티 유지(신규 DI 없음)

## 검증
- Release `-m:2 -p:BuildInParallel=false -warnaserror -p:NuGetAudit=false` 경고 0 / 오류 0 (Desktop · Tests · bin/Release — 앱 미실행)
- 필터(WorkspaceCompact… · PlutoVideoLearningMemory · GalleryQueueRefinement · TitanRelease) 129/129 통과(exit 0)
- 인접(WorkspaceRehydration · WorkspacePanelCleanup · GalleryMedia) 26/26 통과
- 전체 xUnit 회귀 · Mobile 빌드 · 실앱 시각 확인 미실행
