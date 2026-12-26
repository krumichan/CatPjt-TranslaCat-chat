using Microsoft.Extensions.DependencyInjection.Extensions;
using TranslaCat.Chat.Api.Read;
using TranslaCat.Chat.Application.Messaging;

namespace TranslaCat.Chat.Api.Messaging;

public static class ChatMessageHttpExtensions
{
    /// <summary>공통 읽음 HTTP 계약에 메시지 매핑과 메시지 업무 서비스를 추가한다. 실제 저장 트랜잭션은 호스트가 연결한다.</summary>
    public static IServiceCollection AddChatMessageHttp(this IServiceCollection services, bool aiExecutionEnabled = true)
    {
        // 공통 Controller/auth/envelope은 AddChatReadHttp가 제공한다. 실제 transaction은 composition root가 연결한다.
        services.TryAddSingleton(provider => new ChatMessageContractMapper(
            provider.GetRequiredService<ChatReadLocalTime>().SourceTimeZone));
        services.TryAddScoped(provider => new ChatMessageService(
            provider.GetService<IChatMessageTransaction>() ?? throw new ChatMessageDependencyUnavailableException("message transaction"),
            () => provider.GetRequiredService<ChatReadLocalTime>().FromUtc(provider.GetRequiredService<TimeProvider>().GetUtcNow()),
            aiExecutionEnabled));
        return services;
    }
}
