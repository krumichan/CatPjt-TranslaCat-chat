namespace TranslaCat.Chat.Api.Realtime;

/// <summary>실시간 연결을 수락하기 전에 Origin과 STOMP 규약을 확인한다.</summary>
internal static class ChatWebSocketUpgrade
{
    /// <summary>업그레이드할 하위 프로토콜을 정하거나 그대로 응답할 HTTP 오류 상태를 반환한다.</summary>
    internal static int? Negotiate(HttpContext context, ChatRealtimeOptions options, out string? protocol)
    {
        protocol = null;

        // 운영 브라우저 origin은 명시 목록을 요구한다. Origin 없는 내부 연결도 별도 서비스 인증을 통과해야 한다.
        if (!context.RequestServices.GetRequiredService<IHostEnvironment>().IsEnvironment("Testing")
            && context.Request.Headers.ContainsKey("Origin")
            && (context.Request.Headers.Origin.Count != 1
                || !options.AllowedOrigins.Contains(context.Request.Headers.Origin.ToString(), StringComparer.Ordinal)))
        {
            return StatusCodes.Status403Forbidden;
        }

        // native WebSocket만 이 endpoint에서 처리한다. SockJS HTTP fallback을 성공처럼 응답하지 않는다.
        if (!context.WebSockets.IsWebSocketRequest)
        {
            return StatusCodes.Status400BadRequest;
        }

        var offered = context.WebSockets.WebSocketRequestedProtocols;
        protocol = offered.Contains("v12.stomp") ? "v12.stomp" : offered.Contains("v11.stomp") ? "v11.stomp" : null;
        if (offered.Count > 0 && protocol is null)
        {
            return StatusCodes.Status400BadRequest;
        }

        return null;
    }
}
