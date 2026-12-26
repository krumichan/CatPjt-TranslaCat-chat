using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using StackExchange.Redis;
using TranslaCat.Chat.Api.Ai;
using TranslaCat.Chat.Api.AiManagement;
using TranslaCat.Chat.Api.Authentication;
using TranslaCat.Chat.Api.Configuration;
using TranslaCat.Chat.Api.Language;
using TranslaCat.Chat.Api.Membership;
using TranslaCat.Chat.Api.MembershipQuery;
using TranslaCat.Chat.Api.Messaging;
using TranslaCat.Chat.Api.Notifications;
using TranslaCat.Chat.Api.NotificationPreferences;
using TranslaCat.Chat.Api.OpenInvitations;
using TranslaCat.Chat.Api.OpenMembership;
using TranslaCat.Chat.Api.OpenModeration;
using TranslaCat.Chat.Api.OpenRooms;
using TranslaCat.Chat.Api.Presence;
using TranslaCat.Chat.Api.ProfileImages;
using TranslaCat.Chat.Api.Read;
using TranslaCat.Chat.Api.Realtime;
using TranslaCat.Chat.Api.Rooms;
using TranslaCat.Chat.Api.Safety;
using TranslaCat.Chat.Application.Safety;
using TranslaCat.Chat.Api.Translation;
using TranslaCat.Chat.Application.Ai;
using TranslaCat.Chat.Application.Messaging;
using TranslaCat.Chat.Application.Presence;
using TranslaCat.Chat.Application.Read;
using TranslaCat.Chat.Application.Realtime;
using TranslaCat.Chat.Application.Rooms;
using TranslaCat.Chat.Application.Translation;
using TranslaCat.Chat.Infrastructure.Persistence;
using TranslaCat.Chat.Infrastructure.Persistence.Repositories;
using TranslaCat.Chat.Infrastructure.Redis;

namespace TranslaCat.Chat.Api.Runtime;

public static class ChatRuntimeExtensions
{
    /// <summary>
    /// CHAT의 HTTP·실시간 기능을 DI에 등록하고 구성이 있으면 실제 데이터베이스와 Redis 어댑터를 연결한다.
    /// 등록 중 잘못된 옵션은 기동 오류로 전달한다. 마이그레이션과 시드 실행은 호출 범위에 포함되지 않는다.
    /// </summary>
    public static IServiceCollection AddChatRuntime(this IServiceCollection services, IConfiguration configuration)
    {
        // 인증과 실시간 옵션을 먼저 등록한 뒤 여러 컨트롤러가 같은 구성을 사용하는 업무 어댑터를 연결한다.
        services.AddChatJwtAuthentication(configuration);
        services.AddChatRealtime();
        var realtime = configuration.GetSection("Chat:Realtime").Get<ChatRealtimeOptions>() ?? new();
        realtime.Validate();
        services.Replace(ServiceDescriptor.Singleton(realtime));
        // AI 실행을 명시적으로 끈 배포는 메시지 저장에 AI 작업을 묶지 않는다.
        services.AddChatMessageHttp(!ChatConfiguration.IsAiExecutionDisabled(configuration));
        services.AddChatLanguageHttp();
        services.AddChatNotificationHttp();
        services.AddChatNotificationPreferenceHttp();
        services.AddOpenInvitationHttp();
        services.AddChatMembershipHttp();
        services.AddOpenRoomHttp();
        services.AddOpenMembershipHttp();
        services.AddOpenModerationHttp();
        services.AddChatAiManagementHttp();
        services.AddChatMemberQueryHttp();
        services.AddChatProfileImageHttp();
        services.AddChatSafety(configuration);
        services.AddChatTranslation(configuration.GetSection("Chat:Translation").Get<ChatTranslationOptions>() ?? new());
        services.AddChatAi(configuration.GetSection("Chat:Ai").Get<ChatAiOptions>() ?? new());
        services.AddHttpContextAccessor();
        services.AddSingleton<ChatRoomContractMapper>();
        services.AddScoped(provider => new ChatRoomService(
            provider.GetService<IChatRoomStore>() ?? throw new ChatRoomDependencyUnavailableException(),
            () => provider.GetRequiredService<ChatReadLocalTime>().FromUtc(provider.GetRequiredService<TimeProvider>().GetUtcNow())));

        // 방 서비스가 조회하는 시간 변환기를 구성한 뒤 저장소 어댑터를 연결한다.
        var zoneId = configuration["Chat:SourceTimeZone"];
        if (!string.IsNullOrWhiteSpace(zoneId))
        {
            services.Replace(ServiceDescriptor.Singleton(new ChatReadLocalTime(TimeZoneInfo.FindSystemTimeZoneById(zoneId))));
        }

        // 설정이 있을 때만 실제 DB adapter를 연결한다. API startup에서는 migration/seed를 실행하지 않는다.
        var database = configuration["Chat:Database:ConnectionString"];
        if (!string.IsNullOrWhiteSpace(database))
        {
            services.AddChatDatabase(database);
        }

        var redis = ChatRedisConfiguration.GetConnectionString(configuration);
        if (!string.IsNullOrWhiteSpace(redis))
        {
            var prefix = configuration["Chat:Redis:Namespace"] ?? throw new InvalidOperationException("Chat Redis namespace is required.");
            var presence = configuration.GetSection("Chat:Presence").Get<ChatPresenceOptions>() ?? new();
            services.AddChatRedis(redis, prefix, presence);
        }

        return services;
    }

    /// <summary>
    /// 데이터베이스 대상을 검증한 뒤 EF와 CHAT 저장소 포트를 등록한다.
    /// 테스트 카탈로그는 호출자가 명시적으로 지정한다. 등록은 데이터베이스를 변경하지 않는다.
    /// </summary>
    public static IServiceCollection AddChatDatabase(this IServiceCollection services, string connectionString, bool isolatedTestCatalog = false)
    {
        var validated = ChatDatabaseTarget.Validate(connectionString, isolatedTestCatalog);
        services.AddDbContextFactory<ChatDbContext>(options => options.UseMySQL(validated));
        services.AddOpenRoomPersistence();
        services.AddOpenMembershipPersistence();
        services.AddOpenModerationPersistence();
        services.TryAddScoped<IChatReadRecipientResolver, AuthenticatedReadRecipient>();
        // 공통 컨텍스트에서 읽음과 메시지를 처리하되 각 저장 포트의 이벤트 전달과 부가 의존성을 별도로 공급한다.
        services.AddScoped<IChatReadTransaction>(provider => new EfChatReadTransaction(
            provider.GetRequiredService<IDbContextFactory<ChatDbContext>>(),
            provider.GetRequiredService<IChatReadRecipientResolver>(),
            provider.GetService<IChatReadEventDelivery>() ?? throw new ChatReadAdapterUnavailableException(),
            provider.GetRequiredService<ILogger<EfChatReadTransaction>>(), provider.GetService<IChatContentPolicy>()));
        services.AddScoped<IChatRealtimeAccess, EfChatRealtimeAccess>();
        services.AddScoped<IChatMessageEventDelivery, ChatMessageRealtimeDelivery>();
        services.AddScoped<IChatMessageTransaction>(provider => new EfChatMessageTransaction(
            provider.GetRequiredService<IDbContextFactory<ChatDbContext>>(),
            provider.GetService<IChatMessageProfileReader>() ?? throw new ChatMessageDependencyUnavailableException("account profile/storage"),
            provider.GetRequiredService<IChatMessageEventDelivery>(),
            provider.GetRequiredService<ILogger<EfChatMessageTransaction>>(), provider.GetService<IChatContentPolicy>()));
        services.AddScoped<IChatRealtimeMessageSender>(provider => provider.GetRequiredService<ChatMessageService>());
        services.AddScoped<IChatRoomStore>(provider => new EfChatRoomStore(
            provider.GetRequiredService<IDbContextFactory<ChatDbContext>>(), provider.GetService<IChatRoomAccountReader>(),
            provider.GetService<ChatPresenceCoordinator>(), provider.GetService<IChatContentPolicy>()));
        return services;
    }

    /// <summary>
    /// CHAT 전용 네임스페이스와 연결을 검증한 뒤 프로세스에서 하나의 Redis 연결로 실시간 이벤트와 접속 상태를 처리하도록 등록한다.
    /// 접속 상태 워커 실행 여부는 옵션을 따른다.
    /// </summary>
    public static IServiceCollection AddChatRedis(this IServiceCollection services, string connectionString, string prefix, ChatPresenceOptions presence)
    {
        RedisChatNamespace.Validate(prefix);
        presence.Validate();
        services.AddSingleton<IConnectionMultiplexer>(_ =>
        {
            var options = ConfigurationOptions.Parse(connectionString);
            options.AbortOnConnectFail = false;
            return ConnectionMultiplexer.Connect(options);
        });

        // 저수준 연결을 먼저 등록해 이벤트 릴레이와 상태 저장소가 같은 연결과 네임스페이스를 공유하게 한다.
        services.AddSingleton(provider => new RedisChatEventBus(provider.GetRequiredService<IConnectionMultiplexer>(), prefix));
        services.AddSingleton<ChatRealtimeRedisRelay>();
        services.AddHostedService(provider => provider.GetRequiredService<ChatRealtimeRedisRelay>());
        services.AddSingleton<IChatReadEventDelivery, ChatReadRealtimeDelivery>();

        // Presence는 명시적으로 켠 환경에서만 worker가 실행된다. 프로세스당 multiplexer 하나를 공유한다.
        services.AddSingleton(presence);
        services.AddSingleton<IChatPresenceStore>(provider => new RedisChatPresenceStore(
            provider.GetRequiredService<IConnectionMultiplexer>(), presence, prefix, provider.GetRequiredService<TimeProvider>()));
        services.AddChatPresenceFanout();
        services.AddSingleton(provider => new RedisChatPresencePublisher(
            provider.GetRequiredService<RedisChatEventBus>(),
            async change =>
            {
                // 이벤트마다 DI 범위를 열어 처리 후 종속 객체를 해제한다.
                await using var scope = provider.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<ChatPresenceFanout>().HandleAsync(change);
            },
            (operation, exception) => provider.GetRequiredService<ILogger<RedisChatPresencePublisher>>()
                .LogWarning("Chat presence {Operation} failed ({FailureType}).", operation, exception.GetType().Name)));
        services.AddSingleton<IChatPresencePublisher>(provider => provider.GetRequiredService<RedisChatPresencePublisher>());
        services.AddSingleton(provider => new ChatPresenceCoordinator(
            provider.GetRequiredService<IChatPresenceStore>(), provider.GetRequiredService<IChatPresencePublisher>(),
            presence, provider.GetRequiredService<TimeProvider>(),
            () => provider.GetRequiredService<ChatReadLocalTime>().FromUtc(provider.GetRequiredService<TimeProvider>().GetUtcNow()),
            (operation, exception) => provider.GetRequiredService<ILogger<ChatPresenceCoordinator>>()
                .LogWarning("Chat presence {Operation} failed ({FailureType}).", operation, exception.GetType().Name)));
        services.AddChatPresenceRuntime();
        return services;
    }
}
