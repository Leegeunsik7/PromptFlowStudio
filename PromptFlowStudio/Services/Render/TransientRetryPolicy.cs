using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Threading;

namespace PromptFlowStudio.Services.Render;

/// <summary>
/// [PromptFlowStudio] ⏳ 일시적 API/네트워크 장애 판정 + 작업 단위 유한 지수 백오프(최대 2회 · 1.5s → 3.5s).
///   ▸ 대상: HTTP 408/429/502/503/504 · 상태코드 없는 순단(HttpRequestException) · HttpClient 타임아웃(호출자 취소 아님) · TimeoutException · 소켓 IO.
///   ▸ 메시지 판정은 숫자 토큰 경계 검사(시드 "15030" 같은 숫자에 503 오탐 방지).
///   ▸ 호출자 취소는 절대 일시 장애로 보지 않음 — 대기(<c>Task.Delay(d, ct)</c>)도 즉시 중단.
/// </summary>
public static class TransientRetryPolicy
{
    public const int MaxRetries = 2;
    /// <summary>기본 대기 간격(재시도 n 번째 = 인덱스 n-1).</summary>
    public static readonly IReadOnlyList<TimeSpan> DefaultDelays = new[] { TimeSpan.FromSeconds(1.5), TimeSpan.FromSeconds(3.5) };
    public const string NoticePrefix = "⏳ 일시적 API 지연 재시도 중 (";

    /// <summary>"⏳ 일시적 API 지연 재시도 중 (1/2)…"</summary>
    public static string Notice(int attempt, int max)
        => NoticePrefix + attempt.ToString(System.Globalization.CultureInfo.InvariantCulture) + "/" + max.ToString(System.Globalization.CultureInfo.InvariantCulture) + ")…";

    public static bool IsTransientStatus(int statusCode) => statusCode is 408 or 429 or 502 or 503 or 504;

    /// <summary>예외가 일시 장애인지 — 호출자 취소(<paramref name="ct"/>)면 항상 false.</summary>
    public static bool IsTransient(Exception? ex, CancellationToken ct)
    {
        if (ex is null || ct.IsCancellationRequested) return false;
        switch (ex)
        {
            case HttpRequestException { StatusCode: { } s }: return IsTransientStatus((int)s);
            case HttpRequestException: return true;   // 상태코드 없음 = 연결 끊김/DNS/리셋
            case OperationCanceledException: return true;   // 호출자 취소 아님 → HttpClient.Timeout
            case TimeoutException: return true;
            case IOException { InnerException: System.Net.Sockets.SocketException }: return true;
        }
        return IsTransientMessage(ex.Message);
    }

    /// <summary>실패 메시지가 일시 장애 신호인지(엔진이 예외 대신 실패 결과로 돌려주는 경우).</summary>
    public static bool IsTransientMessage(string? message)
    {
        if (string.IsNullOrEmpty(message) || EngineFallbackRouter.IsBudgetBlockMessage(message)) return false;   // 💰 사용자 상한 차단은 재시도 금지(상한 429/503 등 숫자 오인 방지)
        return HasStatusToken(message, "429") || HasStatusToken(message, "502") || HasStatusToken(message, "503") || HasStatusToken(message, "504")
            || message.Contains("Too Many Requests", StringComparison.OrdinalIgnoreCase)
            || message.Contains("Service Unavailable", StringComparison.OrdinalIgnoreCase)
            || message.Contains("Bad Gateway", StringComparison.OrdinalIgnoreCase)
            || message.Contains("Gateway Timeout", StringComparison.OrdinalIgnoreCase)
            || message.Contains("rate limit", StringComparison.OrdinalIgnoreCase)
            || message.Contains("throttl", StringComparison.OrdinalIgnoreCase)
            || message.Contains("timed out", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>앞뒤가 숫자가 아닌 3자리 상태코드 토큰 존재 여부(할당 없음).</summary>
    internal static bool HasStatusToken(string s, string code)
    {
        for (var i = s.IndexOf(code, StringComparison.Ordinal); i >= 0; i = s.IndexOf(code, i + 1, StringComparison.Ordinal))
        {
            var before = i == 0 || !char.IsAsciiDigit(s[i - 1]);
            var end = i + code.Length;
            var after = end >= s.Length || !char.IsAsciiDigit(s[end]);
            if (before && after) return true;
        }
        return false;
    }
}
