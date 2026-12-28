# STATUS (2026-12-28) ✅ 44차 — 2패스 라우드니스 계측 정렬: 마스터 −13.7 → −14.0 LUFS(상단 여유 0.2 → 0.5 LU) · 전수 xUnit 2,858/2,858 · push 완료
## 기준
- origin/master = origin/main = 8aeab0b 동기화 완료(3b30859 docs 0136·0145·0176 · 6e2e351 fix + 44차 테스트 · 8aeab0b docs 포함) · 이 문서는 후속 docs 커밋
## 원인(실측)
- 43차 마스터 완성 파일: loudnorm 내장 계측 −14.01 · LRA 8.70(1차 측정과 동일 — 게인 정확) vs ebur128 −13.7 · 독립 BS.1770-4 구현 −13.69
- 합성 신호: 정상 잡음은 일치(±0.1), 2초 페이드 포함 시 loudnorm만 0.26 LU 낮게 읽음 → 선형 게인이 그만큼 과다(동적 모드 아님 — ffmpeg 판정 Linear)
## 변경(1축 · 6e2e351)
- 1차 측정 그래프에 `ebur128=framelog=quiet`(0.95 리미터 앞) — loudnorm JSON 바이트 동일 · 완성 믹스 인자 불변
- `ParseMeasuredLoudness`: BS.1770 값이 0.05 LU 이상 높을 때만 measured_I 상향(같은 목표에서 게인 감소 · 선형 이탈 없음) · bgma 캐시 2패스 표지 `2pass-r128`(1패스 키 불변)
## 검증(실 ffmpeg · 콜드 2회 동일 값 · `pass44_full.mp4` 바이트 동일)
- 마스터 533/533 −14.0(BS.1770 −13.98) TP −2.9 · 아웃트로 569/569 −14.0(−13.95) TP −2.9 · cf15 300/300 −14.0(−13.99) TP −2.6
- 부분 자막 4컷 569/569 −14.3 TP −2.3 덕킹 7.30 dB — loudnorm 문자열 43차와 동일 · 전 렌더 선형 · 24/1 · 균일 PTS · 모델 깊이 3레이어(`|src:model`)
- 납품본 캐시: 컷 9/9 · burn 1 · bgma 1 적중(추가 0) · Release `-warnaserror` 0W/0E(앱 · 테스트)
- xUnit(`--no-build` · MaxCpuCount=2 · MaxParallelThreads=2): 표적 80/80 · 관련 스위트 875/875(17 m 12 s)
- 관련 스위트 RAM: 가용 시작 5,043 · 최저 1,578 · 종료 13,631 MB(기계 전체 · 타 세션 포함) · 자기 프로세스 트리 피크 5,654 MB
- 전수 xUnit 재실행 2청크: 2,858/2,858(청크1 2,811/2,811 · 청크2 47/47 · 실패 0) · 최저 커밋 여백: 1차(중단) 1,476 MB / 재실행 4,828 MB
## 다음
- 부하 의존 후보 3건(HungVlm · Wan21_I2V · WriteBack_OnReconnect) 격리 검토
