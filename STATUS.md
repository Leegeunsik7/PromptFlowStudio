# STATUS (2026-12-28) ✅ 부하 플래키 격리 — 대상 3건 + 게이트 발견 2건 테스트 전용 수정 · 전수 xUnit 2,862/2,862 · push 보류
## 기준
- HEAD ee821fd(= origin/master = origin/main) 위 로컬 3a1f939 test + 이 docs 커밋 · 제품 코드 · 납품 불변식 무변경
- 사전(12:28): 가용 10,468 / 48,625 MB · 커밋 여백 15,623 MB · VRAM 7,349 / 8,151 MiB · testhost 0 · 고아 MSBuild/VBCSCompiler 유지
## 원인 · 수정(표적 `--no-build` · MaxCpuCount=2 · MaxParallelThreads=2)
- Wan21_I2V · Transient500 = 타임아웃류: 대역 await 가 xUnit 워커 컨텍스트로 복귀 → 포화 시 제품 30 s / 3 s 타임아웃 선발화 → 대역 `ConfigureAwait(false)`
- SemanticChat = 할당 측정 오염(계층 승격 1회 7,408/7,888 B · 부하 무관): TieredCompilation=0 0/8 · QuickJitForLoops=0 0/8 실패 → 3 s 루프를 `SteadyStateAllocation.MaxWindows`(4) 창 분할 · 창별 0 B 단언
- 전수 게이트 발견: HungVlm(47 s) · Timeout_ReturnsNull(46 s) 같은 포착 → 대역 ConfigureAwait(false) / 시나리오 `Task.Run`
- 보류 컨텍스트 회귀 4건(Wan · VLM · HungVlm · Timeout): 수정 전 각 0/3(posts=1) → 수정 후 각 5/5(posts=0)
## 통과율(수정 전 → 후 · 단독 / trio / 별도 프로세스 실 ffmpeg 부하)
- Wan: 6/6 · 3/3 · 3/3 → 5/5 · 3/3 · 3/3 (52–227 → 56–138 ms) · Transient500: 6/6 · 3/3 · 3/3 → 5/5 · 3/3 · 3/3 (245–376 → 265–322 ms)
- SemanticChat: 6/14 · 0/3 · 0/3 → 15/15 · 3/3 · 3/3 (실패 3 s · 통과 11–14 s · 부하 16–18 s)
## 전수 xUnit(2청크 · 같은 설정)
- 1차 2,859/2,860(HungVlm) · 2차 2,859/2,861(Timeout_ReturnsNull · LiveCommerce) · 3차 2,862/2,862(청크1 2,815 · 청크2 47)
- 3차 최저 가용 7,243 MB · 최저 커밋 여백 5,648 MB · CPU 최대 100% · Release `-warnaserror` 0W/0E
- LiveCommerce 2차 1회 실패(최선 창 레이어 초과 16 · 부하 배수 2.21) → 유휴 3/3 · 3차 통과 · rules_testing 112행 호스트 경합 민감 게이트, 무변경
## 다음
- 테스트 `ReadAs(String|ByteArray)Async` await 18곳(12파일, grep) ConfigureAwait 미적용 — 대역 여부 점검 · WriteBack_OnReconnect 격리(미검토) · push 결정
