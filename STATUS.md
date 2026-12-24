# STATUS (2026-12-24) 📸 포토 스토리 40차 — 아웃트로 캐시 재렌더 실측 · 15초 CF 균일 PTS 검증 · 컷 6 그래프 유지
## 기준
- master = cb9c007(40차 테스트) + 이 문서 커밋 · origin/master(= origin/main = c760bdc) 대비 ahead 4(b5f0e7e · 9d84b1f · cb9c007 · 이 문서) · push 안 함 · 제품 코드 변경 없음
## 1단계 — 아웃트로 캐시 재렌더(실사진 9컷 · `PhotoStoryFortiethPassTests` opt-in 원장 · `_smoke/pass40/render/ledger40.txt`)
- 콜드(`outro_cold`): 569/569 균일 · 컷 9회 렌더 · 캐시 새 항목 컷 9 · burn 1 · bgma 1 · outro 1 · 세그먼트 1 · 아웃트로 무손실 결합 1
- 같은 조건 재렌더(`outro_same`): `outro_` 적중 1 · 무손실 결합 1 · `bgma_` 적중 1 · burn 적중 1 · 컷 ffmpeg 0회 · 새 항목 0 · 569/569 균일 · −13.8 LUFS · TP −2.4 dBTP · 16.74초 → 3.25초
- 아웃트로만 끈 마스터(`pass40_full.mp4`): 컷 9/9 적중 · burn 적중 · `bgma_` 는 미적중(길이가 달라 새 항목 1) · 39차 마스터와 바이트 동일 · 리미터 인자 실측 `alimiter=limit=0.75:attack=1:release=50:level=0`(+ `limit=0.95` 마스터 리미터)
## 2단계 — 컷 6 나사 머리 · 15초 CF 마감(수정 없음)
- 컷 6 끝 프레임을 납품 배율(전체 화면)로 확인: 아래쪽 나사 머리 겹침은 3배 확대에서만 보임 → 39차 그래프(전경 구간 140..191) 유지
- 15초 CF 5컷(템포 미검출 음원): 사진만 300/300 · 셋째 컷을 30fps 영상으로 바꾼 구성 300/300(경계 디졸브 1컷 · 24fps 정규화) — 둘 다 24/1 · 균일 PTS · 납품 검수 통과
- 자막 ASS 3개에서 `\fad(` 19개 확인(번인 캐시 적중 렌더 2건은 ASS 를 다시 쓰지 않음) · 15초 CF 는 −14.5 LUFS · TP −3.4 dBTP 로 허용 범위 하한
## 3단계 — 플레이키 재확인
- `Render_WhenMemoryRunsOutMidRender…`: 저병렬(MaxCpuCount=2 · MaxParallelThreads=2) 단독 10/10 통과(CPU 45~100%) · 기본 병렬 관련 스위트에서도 통과 — 재현 안 됨 · 원인 미확인(10초 게이트 대기가 후보)
- 새로 본 1건: `OutroTimeout_DoesNotCountTheAudioWait`(아웃트로 제한 0.4초)가 기본 병렬 관련 스위트에서 1회 실패("합성 시간 초과") · 단독 3/3 · 클래스 3/3 통과 → 부하 시 벽시계 경합으로 추정(미확정)
## 검증
- Release `-warnaserror` 0W/0E · 관련 스위트(`~PhotoStory` · 실 ffmpeg) 첫 실행 553/554(위 1건) · 19분 55초 · 전수 xUnit 은 돌리지 않음
- 가용 RAM: 원장 실행 전 7,951 MB → 후 10,029 MB · 관련 스위트 전 11,503 MB → 후 9,277 MB
- 마스터(`_smoke/pass40/render/pass40_full.mp4`): 533/533 · 24/1 균일 PTS · −14.1 LUFS · TP −2.5 dBTP · 검수 통과 · 🧠 칩 `모델 3레이어 5컷`
## 다음 루프용 1줄 인계
- 전수 xUnit(청크) 미실행 · 벽시계 제한 테스트 2건(`OutroTimeout…` 0.4초 · `Render_WhenMemoryRunsOutMidRender…` 10초) 부하 내성 · 15초 CF 라우드니스 하한 여유
