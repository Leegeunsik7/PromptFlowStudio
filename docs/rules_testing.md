# 테스트 규칙 (xUnit · PromptFlowStudio.Tests)

## 포트 0 (Ephemeral Port)
- 고정 포트 금지(병렬 실행·CI 충돌). TCP/UDP/HttpListener는 포트 `0`으로 바인드 후 실제 포트를 읽어 사용:
  `var p = ((IPEndPoint)sock.LocalEndPoint!).Port;`
- HttpListener는 포트 0 불가 → `TcpListener(…, 0)`로 빈 포트 확보 후 즉시 해제·재사용 시 경합 가능성 인지, 가능하면 소켓 직접 바인드.
- 루프백(`IPAddress.Loopback`)만 사용, 외부 네트워크 의존 금지.

## TaskCompletionSource 동기화
- `Thread.Sleep`/고정 `Task.Delay` 대기 금지. 이벤트·콜백은 `new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously)`로 신호.
- 대기에는 항상 상한: `await tcs.Task.WaitAsync(TimeSpan.FromSeconds(5));` (타임아웃 시 실패로 즉시 가시화).
- "발생하지 않아야 함" 검증만 짧은 고정 지연 허용(최소화).
- 전 CPU 부하에서도 통과해야 함(타이밍 여유 확보) — 부하 2회 연속 통과를 안정성 기준으로.

## GC 컬렉션 격리
- 할당/GC 카운트 단언 테스트는 `[Collection("GC")]` 등 단일 컬렉션으로 직렬화(병렬 테스트의 할당이 카운터 오염).
- `ZeroGcCounters` 인스턴스 주입으로 `Global` 공유 상태 회피, 테스트 전 `Reset()`.
- `GC.TryStartNoGCRegion`은 프로세스 전역 → 테스트에서 직접 호출 금지(`ZeroGcRegionScope.EnterCritical` 경유), 종료는 `finally`.
- 측정 전 워밍업 1회(JIT 할당 제거), 필요 시 `GC.Collect(); GC.WaitForPendingFinalizers();` 후 기준선.
- 타이머/CTS/소켓은 `Dispose`, 테스트 간 정적 상태 잔류 금지.

## 장기 운용·누수 하네스
- 프로세스 전역 지표(`GC.CollectionCount(2)`·`GC.GetTotalAllocatedBytes`·`GC.GetTotalMemory`) 단언 테스트는 `[Collection("ProcessGcMode")]`(DisableParallelization)에서만.
- 워밍업(JIT·`ArrayPool` LOH 대여·캐시 초기화) 후 기준선 → 부하 → 완전 수집 2회 후 잔류 증가량 상한(예 < 2MB)으로 누수 판정. 총 할당량은 진단 메시지용, 단언은 스레드별 `GetAllocatedBytesForCurrentThread`.
- 느린 외부 의존(VLM 등)은 `TaskCompletionSource` 게이트형 페이크로 응답 시점을 테스트가 통제 → 백프레셔 드롭 수가 결정적(`요청 + 드롭 == 틱`).
- 종료 대기는 `SpinWait.SpinUntil(cond, 상한ms)`을 `Assert.True`로 감싸 무한 대기 차단.
- Gen2 "0건" 단언은 블로킹 기준: `GC.GetGCMemoryInfo(GCKind.FullBlocking).Index`를 기준선 직후/부하 직후 비교. `CollectionCount(2)`는 백그라운드(동시) Gen2까지 세어 타 할당원(메시·암호) 승격 타이밍에 따라 플래키.

## 병렬 실행 · 직렬 컬렉션 (Step 35)
- `xunit.runner.json` = 컬렉션 병렬(`maxParallelThreads` 4). `DisableParallelization` 컬렉션은 병렬 구간이 끝난 뒤 단독 실행 → 아래 테스트는 반드시 해당 컬렉션에:
  - 벽시계 µs/ms 예산 단언(엔진 내부 `Max*Us`·`Last*Ms` 포함) · `CiFrameBudget` 실측 → `[Collection("TimingSensitivePerformance")]`
  - GC 모드/프로세스 전역 GC 지표 → `[Collection("ProcessGcMode")]`
  - `Environment.SetEnvironmentVariable` → `[Collection("ProcessEnvironment")]`
- 벽시계 상한은 `CiFrameBudget.Scaled(n)`(상한) · `CiFrameBudget.MeetsFloor(값, 하한)`(처리율 하한) — 기준 통과 시 탐침 0회, 미달 시에만 외부 경합 배수(≤ 3)로 재판정.
  - 초 단위 타임아웃/폴백 벽시계 예산(`Stopwatch` 로 "N 초 안에 폴백·타임아웃" 단언) → `[Collection("SerialWallClock")]` — 풀 안에서는 async 연속 기아로 1.5 s 예산이 11.3 s 까지 밀린다. 반복 횟수·예산 값은 줄이지 않고 격리만.
- **정식 테스트 명령(로컬) = 컬렉션 병렬**: `dotnet test PromptFlowStudio.Tests/PromptFlowStudio.Tests.csproj -c Release` — 2026-12-06 실측 2249/2249 PASS 2회 연속(8 m 32 s · 8 m 04 s, 직렬 14 m 31 s 대비 ≈ −43%).
- CI 워크플로는 `RunConfiguration.MaxCpuCount=1 RunConfiguration.DisableParallelization=true` 로 계속 완전 직렬(보수적 게이트 · `TitanReleaseTests` 가 yml 문자열 고정).
- 병렬 실행에서만 실패하는 벽시계 테스트가 새로 나오면 예산을 늘리지 말고 위 컬렉션으로 옮긴다.
- 10 s 이상 테스트는 `[Trait("Speed", "Slow")]` — 빠른 내부 루프 `--filter "Speed!=Slow"`.

## 주기 스케줄러 · 타이머 (Step 36)
- 주기 백그라운드 서비스는 `TimeProvider` 주입 + 단발(one-shot) 타이머 재무장. 테스트는 테스트 내부 `ManualClock : TimeProvider`(외부 NuGet 0)로 `Advance` 시 예정 도달 타이머만 발화 → 벽시계 대기 0 · 결정적.
- 발화 완료 대기는 서비스 완료 이벤트 → `TaskCompletionSource` + `WaitAsync(상한)`. "발화하지 않아야 함"은 시계를 예정 직전까지 진행 후 요청 수 불변 단언.
- 완료 이벤트는 실행 중 플래그 해제 **뒤** 발생시켜야 구독자가 곧바로 일으킨 다음 발화가 '실행 중'으로 버려지지 않는다.

## 호스트 기동 데몬 · 킬 스위치 (Step 37)
- 킬 스위치를 읽는 부트스트래퍼는 `Func<string, string?>` 환경 읽기 함수를 주입받는다 → 테스트는 가짜 환경으로 분기 검증(프로세스 환경 무변경 · `ProcessEnvironment` 컬렉션 불필요). 기본 읽기 함수 경로는 모듈 초기화의 `PROMPTFLOW_PLUTO_DRIVE=off` 로 "둘 다 차단"만 단언.
- 기동 유예는 `Task.Delay(d, TimeProvider, ct)` — 수동 시계로 "유예 중 폐기 → 부활 없음"을 벽시계 대기 없이 검증.
- 백그라운드 이벤트 → 피드 기록은 호스트 싱글톤 1곳에서만 구독(페이지 재진입마다 구독 금지) · 중복 키로 재발행/재시작 재생 차단.

## 기동 선조정 · 블랙박스 진단 (Step 38)
- 기동 1회 작업(Drive 조정 등)은 단일 비행 서비스 1곳 — 호스트 초기화 · 데몬 · 페이지가 같은 `Task` 에 합류. 결선은 소스 가드(`PlutoStartupSyncWiring`)로 "호스트는 위임만 · 순서 보존"을 단언.
- 선행 단계 순서 검증은 대상 서비스의 동기 이벤트(예: 대기열 `Changed`) 안에서 후행 서비스 상태(감시기 `IsRunning` · 폴러 `IsAutoSyncArmed`)를 포착.
- 외부 마운트 대기 상한은 `WaitAsync(상한, TimeProvider, ct)` — 수동 시계 `ActiveTimers` 증가를 `SpinWait.SpinUntil` 로 확인한 뒤 `Advance`(타이머 생성 전 진행 경합 차단). 다른 타이머가 있는 시계는 공유하지 말 것.
- 피드 스팸 검증: "조용한 재시작"은 같은 영속 파일로 피드를 재생성해 건수 불변을 단언(영속 중복 키).

## 무할당 단언 · 원클릭 일괄 (Step 39)
- 스레드 국소 무할당 단언(`GetAllocatedBytesForCurrentThread`)은 직렬 컬렉션만으로 안정되지 않는다 — 측정값은 다른 스레드 할당과 무관하고, 전체 실행에서만 보이는 1회성 바이트(예: `TitanReleaseTests` CDC `FindCut` 4,688 B)는 계층 JIT 승격 · OSR 전이가 호출 스레드의 측정 창에 들어온 것(앞선 테스트의 JIT 부하가 승격 타이머를 밀어냄).
  → `SteadyStateAllocation.MinBytes(창)`(`ParallelExecutionGuards.cs`)로 같은 창을 최대 4회 측정해 최소값 0 을 단언. 진짜 할당은 매 창 재현되므로 회귀는 그대로 잡힌다. 창 람다는 측정 **전**에 만들어 둔다(대리자 생성 할당 제외).
  → `TitanReleaseTests` 는 계속 `[Collection("ProcessGcMode")]`(DisableParallelization) — 서명 모드 환경변수 · 프로세스 GC 지표 때문에 직렬 유지.
- 사이드카 묶음 원자성 검증: 사전 검증 실패는 같은 이름 폴더 심기, 커밋 도중 실패는 대상 파일을 `FileShare.None` 으로 연 채 실행 → 이전 내용 바이트 동일 · `*.tmp`/`*.bak` 잔류 0 단언.
- 단일 비행(같은 마스터) 검증은 `TaskCompletionSource` 게이트 번역기로 첫 실행을 붙잡고 진입 신호 후 두 번째 호출 `Busy` · 무기록을 단언 → 게이트 해제 후 잠금 누수 없음(재실행 가능)까지 확인. 클립 ID 는 테스트마다 GUID(프로세스 정적 단일 비행 키 충돌 방지).

## 전 언어 일괄 렌더 (Step 40)
- 렌더 오케스트레이터는 `PlutoLocaleRenderDelegate` 주입 → 테스트는 결정론 페이크 렌더러(스테이징 경로에 `ftyp` 서명 바이트만 기록 · FFmpeg 0). 로캘별 훅으로 예외 · 취소 · 손상 산출물 · 렌더 도중 게시 연결을 주입.
- 디스크 여유 공간은 `Func<string,long?>` 탐침 주입(실제 드라이브 무접촉) · 시계는 고정 `Func<DateTimeOffset>`.
- 산출물 폴더 잔류 검사(`*.rendering.mp4` · `*.tmp` · `*.bak`)를 할 때는 다른 서비스의 비동기 영속 파일(활동 피드 `*.json.tmp`)을 **별도 하위 폴더**에 둔다 — 같은 폴더면 피드 디바운스 저장과 경합해 간헐 실패.
- 단일 비행 공유(일괄 패키지 ↔ 일괄 렌더)는 `TaskCompletionSource` 게이트 렌더러로 첫 실행을 붙잡고 양쪽 두 번째 호출 `Busy` · 사이드카 무기록 → 해제 후 잠금 누수 없음까지 단언.
- `TitanReleaseTests` 의 원시 `GetAllocatedBytesForCurrentThread() - a0` 단언은 전체 실행에서 같은 JIT/OSR 1회성 바이트로 간헐 실패할 수 있다(Step 40 관측: `NeuralTemporalConsistencyGuard.Process` 7,528 B) → 실패 지점만 `SteadyStateAllocation.MinBytes` 로 외과 전환.

## 무할당 단언 전량 정상 상태화 · 외부 실행 재시도 · Stage 10 (Step 41)
- `TitanReleaseTests.cs` 의 원시 무할당 단언(`Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - a0)` · `Assert.True(… == 0, …)` · `var alloc = … - before`)은 전부 `SteadyStateAllocation.MinBytes(() => { 창 })` — 새 원시 단언 추가 금지.
  - 창 밖으로 새는 로컬(결과 · 누적기 `all`/`ok`/`acc`/`vsum`)은 창 **밖에서 선언**하고 창 첫 줄에서 리셋 → 재시도 창이 동일 작업을 측정.
  - 창이 상태를 전진(핸드오프 시퀀스 · 구독 통지 · 소비 카운터)시키면 `MinBytes(창, out var windows)` 후 `1 + windows` 로 단언(고정 `2` 금지).
  - 소비형/제자리 창(파이프라인 완주 · 채널 드레인 · 입력 버퍼 제자리 변환)은 `MinBytes(창, beforeRetry, out _)` — 재시도 직전 창 밖에서 재기동/원본 복원. 복원 없이는 재시도 창이 빈 작업으로 0 B 를 내는 공허한 통과.
  - `stackalloc` Span · `ref`/`out` 매개변수를 쓰는 창은 람다 캡처 불가 → `var p = SteadyStateAllocation.Start(); do { 창 } while (p.Retry()); Assert.Equal(0, p.MinBytes);`
  - 0 B 가 아닌 상수 메모리 차분(big − small) 측정과 프레임 게이트 누적(`if (f >= N) alloc += …`) · `await` 포함 창은 원시 단일 창 유지(재시도 대상 아님).
  - 멱등성 감사: `PFS_ALLOC_FORCE_ALL_WINDOWS=1` 로 해당 클래스를 돌리면 0 B 조기 반환 없이 항상 4 창 실행 → 재시도에 깨지는 후속 단언을 단독 실행에서도 드러낸다(변경 시 1회 권장).
- 실 프로세스 생성(`cmd.exe` 등) 단언은 `ProcessEnvironment` 컬렉션 + 유효 대상만 유한 재시도(3회 · 100/200 ms) — 검증(`ValidateExternalTarget`) 통과를 먼저 단언하고 무효 대상 `false` 단언에는 재시도 금지.
- 플라이휠 자가진단은 10 단계 — Stage 10 은 고유 마스터 ID(프로세스 전역 일괄 단일 비행 슬롯 충돌 방지) · 주입 렌더러/디스크 탐침/시계/오프라인 번역기 · 카탈로그는 산출물 폴더 밖.

## 전체 스위트 벽시계 프로파일링 (Step 42)
- 측정법: `--logger "trx;LogFileName=…"` → `UnitTestResult` 의 `endTime − duration` 으로 테스트별 구간 복원 → 30 s 창 동시성 · 컬렉션별 시작/끝. 정지 의심 테스트는 testhost `TotalProcessorTime` 1 s 표본과 겹쳐 "코어 사용량 = CPU 초 / 벽시계 초"(≈ 0 이면 대기 정지).
- 구조(16 코어 실측): 벽시계 = 병렬 구간(가장 긴 컬렉션 사슬) + 비병렬 컬렉션 합(`ProcessGcMode` + `TimingSensitivePerformance` + `ProcessEnvironment`). 경량 병렬 테스트는 ≈ 35 s 에 끝나고 비병렬 구간 ≈ 800 s 는 단일 코어 계산(코어 ≈ 0.9–1.0).
- 기준 `b524f21` 15 m 48 s(948 s) → Step 42 14 m 47 s(888 s) · 1422/1422 1 회차:
  | 핫스팟 | 원인 | 조치 | 전 → 후 |
  |---|---|---|---|
  | 병렬 구간 꼬리 | `TitanHeavyCompute` 단일 직렬 사슬 15 클래스(≈ 140 s) — 35 s 이후 1/16 코어만 일함 | 측정 기반 균형 2 사슬(`TitanHeavyCompute` ≈ 71 s / `TitanHeavyComputeB` ≈ 69 s) · 둘 다 벽시계 게이트 없음 | 142.5 → 87.9 s |
  | 모달 크롤러(비병렬) | 모달마다 무조건 `Collect+WaitForPendingFinalizers+Collect` 175 회(전역 정지 · 단독 85 s 중 ≈ 32 s) + 워커 3 고정 | 작업 집합 ≥ 4 GB 일 때만 3 단 회수 · 워커 `Clamp(코어/2, 3, 6)` — 디스패치 4,140±10 · 정상률 100 % · waitsHit 10–14 동일 | 80.6 → 48.9 s(단독 85 → 29 s) |
  | 무응답 AI 마감 대기 | `PerformanceFeedbackLoopEngine.AiDeadline` 실 10 s 를 비병렬 구간에서 0.01 코어로 대기 | 인스턴스 `TuneDeadline`(init · 기본 = `AiDeadline`) 주입 300 ms · 기본 10 s 별도 단언 · 마감 발동 하한(≥ 250 ms) 추가 | 10.1 → 0.4 s |
- 배제된 가설(실측): ① "50 회 업로드" 테스트(`PlutoYouTubeApiSyncTests` 예산 50 건)는 0.08 s · Step 41 이전 커밋 — 원인 아님. ② Step 41 `SteadyStateAllocation` 재시도 창: 전체 실행 중 재시도 9 건 · 추가 비용 ≈ 0 ms. ③ 실시간 페이싱: `BroadcastMcrStudioRunner.Step()` 은 대기 없음(Sleep 은 라이브 루프 전용) — 비병렬 대형 시뮬은 순수 계산.
- 49 m 급 급등의 실측 단서: 같은 코드가 12 m 27 s / 15 m 48 s 로 갈림 — 비병렬 구간이 단일 코어 계산이라 호스트 경합(측정 시 상주 `BMSFile2Agent` ≈ 1 코어 · 타 프로젝트 `PlutoCore.E2E` ≈ 0.85 코어 · VS Code)에 선형 민감. 전체 실행 전 타 테스트/빌드 프로세스 동시 실행 금지.
- 규칙: 새 무거운 순수 계산 클래스는 짧은 쪽 `TitanHeavyCompute*` 사슬에 배치(사슬 합 균형) · 무응답 페이크로 제품 마감을 기다리지 말고 인스턴스 마감 주입점 사용 · 반복 루프 안 무조건 강제 GC 금지(임계 조건부).

## 비병렬 컬렉션 감사 · 안전 이관 (Step 43)
- 분류 기준(클래스 단위 · 하나라도 해당하면 비병렬 유지):
  1. `GCSettings.LatencyMode` · `TryStartNoGCRegion` · `ZeroGcRegionScope` 프로세스 모드 변경 → `ProcessGcMode`
  2. 프로세스 전역 GC 지표 **단언**(`GC.CollectionCount` · `GetTotalAllocatedBytes` · `GetTotalMemory` 증가분 · `GetGCMemoryInfo`) → `ProcessGcMode` (정리용 `GC.Collect()` 호출만은 해당 없음)
  3. 실 벽시계 게이트 — 테스트 `Stopwatch` 또는 엔진 내부 실측 `Last*Us` · `Max*Us` · `LastTickMs` · `TickMsSeries` 를 임계와 비교(`CiFrameBudget` 확장 여부 무관) → `TimingSensitivePerformance`. 단언이 가상 시계(`_now` · 샘플 클록 · 프레임 수) 파생이면 해당 없음 — 엔진 소스에서 산출식 확인 필수.
  4. 단발(재시도 없는) `GetAllocatedBytesForCurrentThread` 창 — 병렬 구간 JIT 부하로 계층 승격 1 회성 바이트 노출 위험 → 비병렬 유지 또는 `SteadyStateAllocation.MaxWindows` 반복 최솟값으로 전환 후 이관
  5. 환경변수 · 정적 가변 상태 · 프로덕션 DI 그래프 마운트(모달 크롤러) · 실 프로세스 생성 → 해당 직렬 컬렉션
- 이관 조건: 위 0 건 + `Step()` 단일 스레드(라이브 루프 `Start()` 미호출) → 중량이면 `TitanHeavyCompute`/`TitanHeavyComputeB` 사슬(측정 시간 균형), 경량이면 표준 병렬.
- **동시 중량 사슬 ≤ 2** (실측): 3 번째 사슬 `TitanHeavyComputeC` + 단독 `BroadcastMcr` 로 동기 CPU 테스트 4 개가 xUnit 동기화 컨텍스트 슬롯(`maxParallelThreads` 4)을 전부 점유 → 경량 async 연속 ≈ 45 s 정지 · 타임아웃 5 건(VisionIntelligence · LocalVlmHttpClient · ServiceLifecycle · WanEngine · MediaFoundation 수명). C 사슬 폐기 · A/B 재균형(≈ 116 / 138 s).
- 게이트 분리 패턴: 단일 테스트가 "긴 결정론 시뮬 + 마지막 벽시계 예산" 이면 공용 시나리오 구동기로 분리 — 결정론 단언은 사슬, 동일 워크로드 + 동일 임계 게이트는 `TimingSensitivePerformance`(`CinematicDirectorScenario` · `BroadcastMcrFrameBudgetIsolatedTests`).
- 이관(16 클래스 + 분리 2): ProcessGcMode → GarmentDynamics · FluidWetness · SkinOptics · StrandHair · CognitiveCinematography · MassiveCrowd · InCameraVfx · TemporalDeflicker · SemanticMatting · BroadcastArGraphics · AnatomicalTissue · MarkerlessMocap / TimingSensitive → MasterPipelineRealRunner(E2E < 60 s 조대 상한 · 실측 14–18 s) · LiveDubbing(샘플 클록 지연) · CinematicDirector · BroadcastMcr(결정론분).
- 감사 발견 위해 요소(유지 · 강화):
  - `ProcessGcMode` 로 오분류된 비확장 µs 벽시계 게이트: GaussianAvatar `LastRasterUs < 1500` · FacialPerformance `solveUs < 4000`/`perHopUs < 1000` · AcesColorScience `cdlUs < 1000` · DexterousHand `LastGuardUs < 1000` · NeuralVoice 청크 실시간 비율 · Gaussian* 프레임 게이트 → 비병렬 유지.
  - AvatarActing 드레인 `LastDrainUs < 1,900 µs` 단발 게이트 — 기준 실행 7,628 µs 실패 → 임계 그대로 동일 백로그 재구성 최대 4 창 최선값.
  - BroadcastMcr 60 프레임 단발 무할당 창 → 이관 전 최대 4 창 반복 최솟값. BroadcastMasterControl 단발 창 2 개 → 비병렬 유지.
  - `RenderQueueWorkerTests.ProcessRunner_KillsProcessTree_OnCancellation` 실 `cmd.exe` 기동 실패(-1) 1 회 재현 → 기동 실패만 유한 재시도(3 회 · 100/200 ms) · `-2`/10 s 단언 그대로.
  - `PlutoBidirectionalSyncAndFullContextTests.WriteBack_OnReconnect…` 비확장 2 s 다운 창 — 병렬 구간 경합 중 잠금 쓰기 지연으로 "직후 다운" 단언 전 창 만료(1 회 실측) → 5 s 창(재연결은 기존 폴링 · 10 s 상한 · 단언 동일).
  - LiveCommerce 레이어 초과 창 게이트는 호스트 경합 민감(기준 실행 실패 · 비병렬 · 최선 5 창 기존) — 변경 없음, 타 프로세스 동시 실행 금지 재확인.
- 측정(동일 세션 · 16 코어): 기준 `225c7bd` 경합 호스트 14 m 14 s(857 s · 실패 2) / 유휴 호스트 8 m 40 s(523 s · 실패 1) → Step 43 시도 8 m 6 s(488 s · 1424/1424) · 공식 검증 9 m 44 s(588 s · 1424/1424 · 종료 코드 0). 비병렬 구간 472 → 342–432 s — 단일 코어 구간 축소로 호스트 경합 민감도 감소. 벽시계는 호스트 부하에 따라 ±100 s 변동 · 병렬 구간 꼬리는 B 사슬 ≈ 140–150 s(다음 후보: A/B 재균형).

## TitanRelease 사슬 분리 · A/B 재균형 · 창 단위 부하 표본 (Step 44)
- `TitanReleaseTests`(`ProcessGcMode` · 106 메서드 · 경합 호스트 168 s) 중 분류 기준(Step 43) 0 건인 순수 계산 · 가상 시계 메서드 19 개를 **새 컬렉션 없이** 기존 사슬로 분리 — `TitanReleaseChainATests`(`TitanHeavyCompute` · 8 메서드) / `TitanReleaseChainBTests`(`TitanHeavyComputeB` · 11 메서드). 동시 중량 사슬 ≤ 2 유지(소스 가드가 `TitanHeavy*` 컬렉션 정의 정확히 2 개를 단언).
- 제외(비병렬 유지): RealtimeGamingVision(라이브 `Fps > 20` 벽시계 게이트) · HardwareAcceleration(`SpinUntil` 1.5 s 하트비트 창 + 실 인코더 스레드) · UniversalMediaEmpire(`Task.Delay` 동시 처리 피크 단언) · 환경변수/실 프로세스/GC 모드·지표/`Stopwatch`/`CiFrameBudget` 사용 메서드 전부.
- 분리 중 발견 위해 요소(가드):
  1. **원시 문자열 리터럴 경계 함정** — `"""` 본문의 열 0 `}` · 4 칸 `    }` 줄(USDA · Razor 샘플)이 줄 기반 메서드/클래스 끝 탐지를 속여 본문이 잘림(1 차 시도 컴파일 오류 49 건) → 추출기는 `"""` 홀수 줄로 원시 문자열 상태를 추적. `[Fact]`/`[Theory]` 226 = 226 으로 테스트 손실 0 확인.
  2. **비공개 헬퍼 · 정적 가변 프로브 결합** — 이동 메서드 전용 헬퍼 12 개(`DomProbeComponent` 정적 카운터 · `NexusCapture` · `FakeMt` · `UsdResidual` 등)는 사용처와 함께 이동, 직렬 쪽과 공유하는 2 개(`CrewTestProvider` · `SineWav`)만 `internal` + `TitanReleaseTests.` 한정. 소스 가드: 직렬 클래스 `DomProbeComponent` 참조 0.
  3. **병렬 구간 GC 간섭** — 분리 클래스의 무할당 단언은 이제 A 사슬 `MassiveCrowd`(LOH · Gen2 → `ArrayPool` 트림)와 겹친다 → 전부 `SteadyStateAllocation.MinBytes` 재시도 창(사슬당 ≥ 10)만 허용 · 단발 `GetAllocatedBytesForCurrentThread` 금지(소스 가드). `PFS_ALLOC_FORCE_ALL_WINDOWS=1` 멱등성 감사 19/19 통과.
  4. 임시 경로는 전부 `GetTempPath()` + `Guid.NewGuid()` 같은 줄(소스 가드) — 병렬 구간 경로 충돌 0.
- `WindowContention`(`CiFrameBudget.cs`): 최선 창 재시도 게이트에서 **기준 초과 창 직후에만** 부하 배수를 표본해 최대값을 보관, 최종 판정 `max(창 최대 배수, 판정 시점 배수)`. 판정 시점 1 회 탐침은 "창 동안 경합 → 판정 직전 해소" 를 배수 1.0 으로 판정해 실패(LiveCommerce 기준 실행 실패 원인). 기준 상한(33.3 ms · 창 초과 6) 불변 · 유휴/기준 통과 창 탐침 0 회 · 상한 ×3. LiveCommerce 레이어 초과 창 게이트에 적용 · 재시도 루프는 기준 상한으로만 판단(기준 통과 창을 최대 5 창까지 탐색).
- 측정(16 코어): 기준 `06d15ff` 경합 호스트(타 프로젝트 테스트 동시 실행) 13 m 21 s(801 s · 1424/1424 · A 177 / B 216 / ProcessGcMode 303 / Timing 279 s) → Step 44 1 차 8 m 7 s(487 s · 1426/1426 · 첫 실행 종료 코드 0 · A 158 / B 147 / ProcessGcMode 158 / Timing 166 s) → A/B 2 메서드(ContentSecurity · GenerativeVfx) A→B 재균형 후 최종 **7 m 35 s(455 s · 1426/1426 · 첫 실행 종료 코드 0)** · A 136 / B 144 s(꼬리 148 s) · ProcessGcMode 138 s · Timing 168 s · Pluto 451/451(24 s).
- 병렬 꼬리 하한: 사슬 작업 합 ≈ 280 s ÷ 2 사슬 ≈ 140 s — 동시 중량 사슬 ≤ 2 규칙 아래 95–105 s 는 사슬 작업 자체를 줄이지 않는 한 불가(다음 후보: `CinematicDirector` 56 s · `BroadcastMcr` 48 s · `GarmentDynamics` 48 s 내부 반복 축소).

## Pluto YouTube Analytics v2 정밀 지표 · FastProbe 벽시계 재분류 (Step 45)
- 기능: `PlutoYouTubeApiSyncService` — YouTube Analytics API v2 `reports.query`(`dimensions=video` · `ids=channel==…`)로 영상별 CTR · 평균 시청 비율(유지율) 정밀 동기화. 요청 지표명은 공식 v2 `videoThumbnailImpressionsClickRate`(`AnalyticsMetrics`), 응답 파서는 `videoThumbnailImpressionsClickRate` · 레거시 `impressionsClickThroughRate` 열 모두 수용. 테스트 `PlutoYouTubeAnalyticsApiTests` 가 요청 URL 의 공식 지표명 포함 · 레거시명 미포함을 단언.
- 자체 도입 안전장치 4:
  1. **보고 지연 창** — 종료일 = 태평양 오늘 − `AnalyticsReportingLagDays`(2), 게시일이 종료일 이전(완전 집계일 ≥ 1)인 영상만 정밀 승격 → 집계 중 0/부분 CTR 이 `alreadyRegistered` 최초 기준선을 영구 오염시키는 것 차단.
  2. **범위/권한 403 격리** — Analytics 403(`insufficientPermissions` · 채널 비소유)은 `AnalyticsScopeException` 으로 채널 단위 강등(Data API 동기화 유지), 자동 동기화 인증 정지로 번지지 않음 · 재승인(`yt-analytics.readonly`) 저장 시 범위 래치 즉시 해제.
  3. **Studio 실측 우선 순서** — 정밀 지표는 관측 · 연결 · 대기열(Studio 실측) 회수 이후에만 실행 → 같은 영상의 Studio 행이 항상 먼저 기준선을 잡음.
  4. **헤더 이름 매핑 스키마 검증** — 열 위치가 아닌 `columnHeaders` 이름으로 매핑(필수 열 누락 시 거부) · 형식 위반 행 · 잘못된 영상 ID 제외 · `rows` 없음 = 정상(데이터 없음).
- 재분류: `EngineRoutingAndProjectExportTests.RenderEngine_UnprobedOfflineComfyUIWithDashScopeKey_FastProbesAndRoutesToCloudOnFirstClick` 는 `Stopwatch` 벽시계 상한(`FastProbeTimeout − 50` ~ 5000 ms) 단언 → 분류 기준 3 에 해당. 새 클래스 `EngineRoutingFastProbeTimingTests`(`[Collection("TimingSensitivePerformance")]`)로 이동(임계 5000 ms 불변). 나머지 메서드는 병렬 풀 유지, 공유 `CloudFake` 만 `internal` 로 노출.
- 측정: Pluto 루프 458/458(34 s) · 전체 **1433/1433(10 m 32 s · 첫 실행 종료 코드 0)**.

## 일관성 · 가림 처리 패치 (Step 45.1)
- (당시) 정식 테스트 명령 = 직렬 `… -c Release -- RunConfiguration.MaxCpuCount=1 RunConfiguration.DisableParallelization=true`. 2026-12-06 부터 로컬 정식 명령은 병렬(위 "정식 테스트 명령(로컬)" 항목), 직렬은 CI 전용.
- `PlutoConsistencyAndRedactionTests`(병렬 풀 · 환경 변수 무변경): 소스 문자열 단언으로 10단계 문구 · 진단서 §1~§6 툴팁 · 예외 토스트 `Redact(ex.Message)` · 토글의 `EffectiveOn`/`ToggleStateKorean` 바인딩을 고정 + 순수 헬퍼(`ScopeModeAfterLatch` · `ComputeWorkspaceFingerprint` · `DescribeWorkspaceMismatch`) 단위 검증.
- `PlutoYouTubeAnalyticsApiTests.ScopeLatchExpiry_StaysRechecking_…`(`ProcessEnvironment` · 킬 스위치 설정): 24h 래치 만료 → `RecheckingScope` → 재403 시 `AwaitingScope` 복귀 → 성공 조회로만 `Active` · 킬 스위치 시 두 토글 실효 OFF.
- 규칙: UI 문구에 단계 수 · 섹션 목록을 하드코딩하면 상수(`StageCount` 등) 변경 시 문자열 단언을 함께 추가. UI 토스트의 예외 메시지는 항상 가림 헬퍼 경유.
- 측정: Pluto 루프 465/465(28 s) · 전체 **1440/1440(Release 직렬 · 17 m 23 s · 첫 실행 종료 코드 0)**.

## 저장소 전수 스캔 테스트 · RepoSourceSnapshot (2026-12-06)
- 소스 트리를 훑는 테스트는 `Directory.EnumerateFiles(…, AllDirectories)` + `File.ReadAllText` 를 직접 쓰지 않고 `RepoSourceSnapshot.Files(dir, pattern)` · `Read(path)` · `ReadLines(path)` 를 쓴다. 트리 순회는 프로세스당 1회(`bin` · `obj` · `.git` · `.claude` · `node_modules` · `publish` 는 디렉터리 단위 가지치기), 파일 본문은 첫 읽기만 디스크.
- 레포 밖(임시 폴더) · 가지치기 폴더의 경로는 캐시하지 않는다 — 테스트가 쓰고 다시 읽는 파일은 `RepoSourceSnapshot.Read` 를 거쳐도 항상 최신.
- **스캔 단언은 위반을 전부 모아 한 번에**: 루프 안 `Assert.False(…)` 금지(첫 위반에서 멈춰 나머지가 다음 실행까지 숨는다). 목록에 모은 뒤 `RepoSourceSnapshot.AssertNoOffenders(offenders, "무엇")` 1회 — 메시지에 건수와 전체 경로가 나온다.
- 스캔 테스트가 실패하면 고친 뒤 **그 테스트만 필터로 재실행**하고, 통과한 다음에 전체 스위트(약 16분)를 돌린다.
- 적용: `CommercialLicenseSafetyTests`(Remotion 매니페스트/임포트) · `CoreRobustnessTests` · `HeadlessUiRendererCheck.AuditRazorLifecycle` · `ReleaseClosureAuditTests`(모바일 링크 2종) · `TitanReleaseTests`(모달/구독 감사 2종). 회귀 잠금 = `BroadcastMasteringTests.RepoSnapshot_*`.

## 실행 위치 · 파라미터 부수효과 (2026-12-27)
- **레포 밖 `-o` 출력 폴더로 테스트 실행 금지** (0136): 소스 검사 테스트는 어셈블리 위치에서 위로 올라가 레포 루트(`CLAUDE.md`)를 찾으므로, 스크래치 `-o` 빌드 DLL로 돌리면 변경과 무관한 대량 적색이 난다(실측: 21/651 적색 · 25 분 손실, 같은 필터를 정식 명령으로 재실행 시 651/651). 스위트는 항상 정식 명령(출력이 레포 아래 `bin/`)으로만 돌리고, A/B 비교가 필요하면 `git worktree` 등 레포 구조를 갖춘 사본에서 돌린다. 레포 밖 `-o` 빌드는 모든 경로를 환경변수로 받는 옵트인 벤치 전용.
- **외부 도구 파라미터 변경 = 도구 내부 부수효과 먼저 나열** (0145): ffmpeg 필터·명령 인자(예: `loudnorm` `TP`/`I`, `alimiter` `limit`, 인코더 프리셋)를 바꾸면 실행 전에 그 값이 도구 안에서 함께 결정하는 모드 전환·폴백·임계값을 나열하고(예: `loudnorm` 2패스 linear↔dynamic 전환 — dynamic 이면 BGM 덕킹 8 dB → 5 dB 로 평탄화), 나열한 동작마다 테스트 1개 이상을 **첫 표적 실행**에 넣는다. 설계 중 언급된 위험은 가정으로 넓은 회귀까지 끌고 가지 않고 첫 실행에서 측정한다.
