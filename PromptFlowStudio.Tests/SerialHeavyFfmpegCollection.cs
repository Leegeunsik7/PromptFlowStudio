using Xunit;

namespace PromptFlowStudio.Tests;

/// <summary>
/// 실제 ffmpeg 를 다중 프로세스로 돌리는 무거운 실측 테스트 격리 — 병렬 풀 안에서 CPU 를 포화시켜
/// 다른 클래스의 초 단위 벽시계 단언(대기 루프 즉시 중단 · 백오프 취소)을 밀어내지 않도록 병렬 구간이 끝난 뒤 단독 실행한다.
///   ▸ 대상: 📸 포토 스토리 ⚡ 프리뷰(스틸 워커 8) · 하이브리드 본 렌더(2패스 loudnorm) 실측.
///   ▸ 병렬 모드 실측(16 코어): 풀 안에 둔 2회 실행에서 타 클래스 벽시계 단언 1건 · 2건이 밀렸다(2.3초 · 5.4초 · 10초 초과).
/// </summary>
[CollectionDefinition("SerialHeavyFfmpeg", DisableParallelization = true)]
public sealed class SerialHeavyFfmpegCollection { }
