# STATUS (2026-12-26) 📸 WhipTransition 실측 테스트 SerialWallClock 이동 — 전수 xUnit RAM 가드 중단 · push 보류
## 기준
- origin/master = origin/main = c4c5daa(41차) · 로컬 ahead 7: 3f251c0 · 3d8db03(42차) · 4c1d438 · a07d85b(43차) · 0fa7d4f · b23ce37(29차 격리) · 97a54e8(이동) + 이 문서
- push 조건: 가용 RAM ≥ 8,192 MB 유지 중 전수 xUnit 2청크(Speed!=Slow · Speed=Slow · MaxCpuCount=2 · MaxParallelThreads=2) 0건 실패
## 변경(97a54e8 · 테스트 전용 · 제품 diff 0)
- `RealFfmpeg_PhotoStory_…WhipTransition`(합성 120 s 벽시계 상한) → 신규 `PhotoStoryRealFfmpegTests`[SerialWallClock] · 트레이트(FastUnit · Speed=Slow)·예산·단언 불변
- Release `-warnaserror` 0W/0E(앱 · 테스트) · PhotoStory 필터 29/29(실 ffmpeg · 이동 테스트 11 s)
## 전수 xUnit(12:36 시작 · PFS_FFMPEG 실 ffmpeg)
- 시작 여백: 가용 RAM 13,661 MB · 커밋 69,233/82,427 MB · 페이지 파일 11,018/33,802 MB · VRAM 0/8,151 MiB · CPU 44 %
- 청크1(Speed!=Slow) 14:21 경과, 12:50:54 가용 7,114 MB < 8,192 MB → 자체 실행 트리만 중단 · TRX 미생성(총계 없음) · 청크2 미실행
- 청크1 CPU 샘플 225개 33–100 %(평균 74 · ≥ 90 % 91개)
- 중단 전 실패 3건: VisionIntelligence.HungVlm…(58 s Timeout) · WanEngine.Wan21_I2V…(52 s 제출 취소) · PlutoBidirectional.WriteBack_OnReconnect…(33 s Assert.False)
- 3건 단독 재실행 3/3 통과(123 ms · 200 ms · 10 s)
- 동시 부하: 타 세션 PlutoCore(사설 8,311 MB) · 12:49:48 타 세션 VBCSCompiler(사설 1,895 MB)
- 납품 불변식(24/1 · 균일 PTS · 0.75/0.95 리미터 · TP ≤ −1.0 dBTP · `|src:model` 캐시 분리) 불변
## 다음
- 가용 RAM 여유 확보 후 전수 2청크 재실행 → 0건 실패 시 7커밋 일괄 push · 단독 통과 3건 부하 격리 검토
