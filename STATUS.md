# STATUS (2026-12-25) 📸 포토 스토리 41차 — 라우드니스 방식 가르기(1패스 vs 2패스) · 플레이키 재확인 · 연출 수정 없음
## 기준
- master = e820c39(41차 테스트) + 이 문서 커밋 · origin/master(= origin/main = c760bdc) 대비 ahead 6 · push 안 함 · 제품 코드 변경 없음
## 1단계 — 메모리 가드 · 플레이키
- 시작 시 가용 RAM 14.04 / 47.48 GB · VRAM 여유 836 / 8151 MiB(`PlutoCore.exe` 가 GPU 사용 중)
- `OutroTimeout_DoesNotCountTheAudioWait`: 저병렬(MaxCpuCount=2 · MaxParallelThreads=2) 단독 10/10 통과(CPU 35~85%) · 전수 실행에서도 통과 — 재현 안 됨 · 벽시계 경합은 미확정
## 2단계 — 15초 CF −14.5 LUFS 원인(`PhotoStoryFortyFirstPassTests` opt-in 원장 · `_smoke/pass41/render/ledger41.txt`)
- 원인: 40차 원장은 주입 실행기라 합본기의 라우드니스 실측기가 꺼져 1패스(동적) `loudnorm` 으로 돌았다 — 앱 기본 실행기는 2패스 선형
- 15초 CF(같은 컷 · 같은 음원): 1패스 −14.5 LUFS · TP −3.4 → 2패스 −13.7 LUFS · TP −2.5(선형 유지: TP+게인 −2.16) — 둘 다 300/300 · 24/1 균일 · 검수 통과
- 여백: 2패스는 목표 −14 대비 +0.3 LU(±0.5 범위의 위쪽 여유 0.2 LU) · 9컷 마스터도 같은 +0.3 — 이 차이의 원인은 가르지 않았다 · 리미터 · 목표값 보정 없음
- 새로 본 1건: 아웃트로 포함 9컷은 2패스여도 TP+게인 +1.51 > −1.0 → `loudnorm` 이 동적 모드로 떨어진다(초 단위 RMS 가 1패스와 같은 꼴로 흐름) · −14.0 LUFS · TP −2.4 · 검수는 통과
- 연출(컷 전환 · 자막 · 광원): 마스터 프레임 확인 결과 수정으로 얻을 근거가 없어 변경 없음 · 컷 6 그래프(전경 구간 140..191) 유지
## 검증
- Release `-warnaserror` 0W/0E · 41차 테스트 5/5 · 전수 xUnit 2817/2817(실 ffmpeg · 기본 병렬 · 22분 44초) · 가용 RAM 전 9,356 MB → 후 10,134 MB
- 마스터(`_smoke/pass41/render/pass41_full.mp4` · 2패스): 533/533 · 24/1 균일 PTS(512 틱 × 532) · −13.7 LUFS · TP −2.7 dBTP · 검수 통과
- 캐시(같은 구성 둘째 렌더): 컷 9/9 적중 · burn 1 · `bgma_` 1 · 새 항목 0 · 첫 렌더와 바이트 동일 · 1패스로 바꾸면 `bgma_` 키가 갈려 새 항목 1
- 아웃트로 포함(`outro_2pass.mp4`): 569/569 · 24/1 균일 · −14.0 LUFS · TP −2.4 dBTP · 무손실 결합 1
- 리미터 인자 실측: `alimiter=limit=0.75:attack=1:release=50:level=0` + `alimiter=limit=0.95:attack=5:release=50:level=0`
## 다음 루프용 1줄 인계
- 아웃트로 포함 렌더의 선형 이탈(덕킹 보존 여부) · 2패스 +0.3 LU 원인 · 벽시계 제한 테스트 2건 부하 내성 · 컷 6 나사 머리(3배 확대에서만)
