# STATUS (2026-12-01)

## 최근 작업 — Phase 4 · Step 4.2: 🧠 플루토 학습 뇌 한/영 의미 점수 · 📤/📥 JSON 백업 병합 · 감사 보강
- 의미 점수: `GetLearnedGuidanceForPrompt` 순위 = 📌 고정(관련 규칙 중) → 관련도 × 가중치 배율(1~2) — 관련도 = 키워드 일치(한글 조사 · 영문 복수형) + 공유 도메인 개념(night · portrait · animal · action · landscape, 한/영 동의어)
- Tokenize: 한글↔영문 경계 분리(`neon밤거리`) · 1음절 개념어(밤 · 숲 · 산 · 춤) 유지 · `산책`≠`산`
- `ExportMemoryJson`/`ExportMemoryToFile`(exports\pluto_brain_*.json 원자 · 비덮어쓰기) · `ImportAndMergeMemoryJson` → `추가 N건, 병합 N건`
- 병합: Id/내용 중복 → 높은 가중치 · 📌 OR · 키워드/네거티브 합집합 · 현재 학습 비삭제 · 200건/📌50건 한도(초과분 제외/미고정 흡수)
- Settings `?tab=learning`: 📤 학습 뇌 내보내기(파일 + 클립보드) · 📥 학습 뇌 가져오기(병합)(붙여넣기 · 📂 파일)
- 감사 수정: 1 MiB/1000건 초과 거부 · 제어문자/주입 문자 정화 · 미래 시각 클램프(로드 포함 — 감쇠 영구 회피 차단) · seed Id 탈취 재발번 · 반대 종류 동일 앵커 충돌 제외 · 파일 크기 사전 검사 + 읽기~병합 단일 바쁨 게이트

## 검증
- Desktop/Tests Release `-m:2 -p:BuildInParallel=false -warnaserror` 0W/0E
- 대상 xUnit 163/163(지정 4클래스 · `PlutoVideoLearningMemoryTests` 46건, MaxCpuCount=2) · 전체 스위트 미실행
- Pluto 9/6/2 불변 · DI 변경 없음 · 모바일 빌드 미실행

## 다음
- 실기: 설정 → 학습 뇌 내보내기 → 다른 PC 가져오기 확인
