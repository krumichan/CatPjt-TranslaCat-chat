using Microsoft.Extensions.DependencyInjection.Extensions;

namespace TranslaCat.Chat.Api.Realtime;

public static class ChatRealtimeExtensions
{
    /// <summary>프로세스에서 공유하는 실시간 브로커, 엔드포인트와 기본 옵션을 기존 등록을 유지하며 추가한다.</summary>
    public static IServiceCollection AddChatRealtime(this IServiceCollection services)
    {
        services.TryAddSingleton<ChatRealtimeBroker>();
        services.TryAddSingleton<ChatRealtimeEndpoint>();
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<ChatRealtimeOptions>();
        return services;
    }

    /// <summary>허용한 WebSocket origin과 유지 간격을 적용하고 CHAT의 업그레이드 경로를 연결한다.</summary>
    public static WebApplication MapChatRealtime(this WebApplication application)
    {
        var options = application.Services.GetRequiredService<ChatRealtimeOptions>();
        options.Validate();
        var webSockets = new WebSocketOptions { KeepAliveInterval = options.KeepAliveInterval };
        foreach (var origin in options.AllowedOrigins)
        {
            webSockets.AllowedOrigins.Add(origin);
        }
        // 옵션을 모두 검증하고 적용한 뒤 WebSocket 미들웨어를 거쳐 경로가 처리되도록 등록한다.
        application.UseWebSockets(webSockets);
        application.MapGet("/ws/chat", (HttpContext context, ChatRealtimeEndpoint endpoint) => endpoint.HandleAsync(context));
        return application;
    }
}
