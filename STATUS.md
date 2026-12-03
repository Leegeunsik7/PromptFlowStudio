# STATUS (2026-12-03) — AI 사진 리믹스: 1080p 키프레임 · 다이내믹 I2V · 클라우드 3컷 병렬 · 완성 배너 지속
## 수정
- `YtDlpProvisioner`: `%LocalAppData%\PromptFlowStudio\Tools\yt-dlp\yt-dlp.exe`(PE 검증) → PATH 탐색, 리믹스·상태 스트립 공용
  - `⬇️ yt-dlp 고화질 추출기 설치`(사용자 클릭 시만) — 공식 GitHub 릴리스 HTTPS · 호스트 제한 · 1~200MB · MZ 헤더 · 백오프 2회
- 키프레임 사진 긴 변 1280 → 원본 최대 1920(1080p)
- I2V 프롬프트: 구도 고정 문구 제거 → 정체성 보존 + 컷별 다이내믹 모션(항공 접근 · 측면 글라이드 · 로우앵글 틸트)
- `RenderQueueService`: Cloud/Mock 최대 3 동시 · 로컬 GPU 1(기존 직렬 경로 그대로) · 마지막 프레임 체인 컷은 직렬 보장
  - 그룹 중지 시 병렬 컷 전부 취소 · 종료/크래시 시 병렬 작업 전부 Queued 복귀 · MainForm 에서 RenderMode 로 결선
- 라이브: `[Wan 클라우드] 2컷 동시 생성 중... (완료 1/3 · 경과 42초)`
- 완성 배너: 페이지 재진입 후에도 ✕ 전까지 유지(새 마스터는 재표시) · 🗂️ 미디어 갤러리 링크
- 컷 카드: `🖼️ 사진 추가` · 기존 사진 클릭 시 `🔄 사진 교체` · data URI 상한 6MB
## 검증
- Desktop/Tests Release `-m:2 -warnaserror` 0W/0E(bin/VerifyRelease)
- 대상 필터 326/326 · RenderQueue 사용 인접 클래스 + Pluto 797/797 PASS · 신규 테스트 18
- Pluto 9/6/2 · DI 등록 변경 없음(MainForm 사후 결선 1줄 · 모바일은 직렬 기본값)
## 다음
- 실 Wan 키로 3컷 병렬 소요 시간 실측(429 시 TransientBackoff 동작 확인) · yt-dlp 실설치 후 유튜브 1080p 키프레임 확인
