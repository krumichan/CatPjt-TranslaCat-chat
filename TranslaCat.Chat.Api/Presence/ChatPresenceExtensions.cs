using Microsoft.Extensions.DependencyInjection.Extensions;
using TranslaCat.Chat.Api.Read;
using TranslaCat.Chat.Api.Read.Contracts;
using TranslaCat.Chat.Application.Presence;
using TranslaCat.Chat.Application.Realtime;
using TranslaCat.Chat.Infrastructure.Persistence.Repositories;

namespace TranslaCat.Chat.Api.Presence;

public static class ChatPresenceExtensions
{
    /// <summary>접속 상태 이벤트 수신자를 조회하는 포트와 시간 매핑, 팬아웃 처리기를 등록한다.</summary>
    public static IServiceCollection AddChatPresenceFanout(this IServiceCollection services)
    {
        services.TryAddScoped<IChatPresenceRoomReader, EfChatPresenceRoomReader>();
        services.TryAddSingleton(provider => new ChatReadTimestampFormatter(
            provider.GetRequiredService<ChatReadLocalTime>().SourceTimeZone));
        services.TryAddScoped<ChatPresenceFanout>();
        return services;
    }

    /// <summary>호스트의 저장 포트를 사용하는 세션 생명주기와 접속 상태 작업자를 등록한다.</summary>
    public static IServiceCollection AddChatPresenceRuntime(this IServiceCollection services)
    {
        // 실제 store/publisher/coordinator 설정은 composition root가 공급한다. 운영 fake는 등록하지 않는다.
        services.TryAddSingleton<IChatRealtimeSessionLifecycle, ChatPresenceSessionLifecycle>();
        services.AddHostedService<ChatPresenceHostedService>();
        return services;
    }
}
