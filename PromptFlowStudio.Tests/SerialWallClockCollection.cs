namespace PromptFlowStudio.Tests;

/// <summary>
/// 벽시계(Wall-Clock) 예산 단언 테스트 격리 — 병렬 풀에서 CPU 경합으로 실패한 "N 초 안에 폴백/타임아웃" 류 테스트를
/// 병렬 구간이 끝난 뒤 단독 실행한다(<c>DisableParallelization</c>). 반복 횟수·예산 값은 그대로 두고 경합만 차단한다.
///   ▸ 프레임 예산(µs/ms · <c>CiFrameBudget</c>) 측정은 <c>TimingSensitivePerformance</c>, 초 단위 타임아웃/폴백 예산은 이 컬렉션.
///   ▸ 병렬 모드 실측(16 코어): 풀 안에서 1.5 초 예산 폴백이 11.3 초, 5 초 상한 타임아웃이 6.7 초까지 밀렸다(async 연속 기아).
/// </summary>
[CollectionDefinition("SerialWallClock", DisableParallelization = true)]
public sealed class SerialWallClockCollection { }
