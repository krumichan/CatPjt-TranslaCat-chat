using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TranslaCat.Chat.Api.Read.Contracts;
using TranslaCat.Chat.Api.ServiceAuthentication;
using TranslaCat.Chat.Application.Read;

namespace TranslaCat.Chat.Api.Read;

public static class ChatReadHttpExtensions
{
    /// <summary>
    /// 읽음 API의 시간대, 계약 매핑, 인증 정책과 MVC 처리를 서비스 컬렉션에 연결한다.
    /// 실제 인증 방식과 읽음 트랜잭션 구현은 호스트가 등록한다. 트랜잭션이 없으면 읽음 서비스의 요청을 처리할 수 없다.
    /// </summary>
    public static IServiceCollection AddChatReadHttp(this IServiceCollection services)
    {
        // framework와 기존 Application만 연결한다. 운영 인증·저장소 adapter는 여기서 대체하지 않는다.
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton(new ChatReadLocalTime(TimeZoneInfo.Local));
        services.TryAddSingleton(provider => new ChatReadContractMapper(
            provider.GetRequiredService<ChatReadLocalTime>().SourceTimeZone));
        services.AddSingleton<ChatReadHttpResponses>();
        services.AddScoped(provider => new ChatRoomReadService(
            provider.GetService<IChatReadTransaction>() ?? throw new ChatReadAdapterUnavailableException(),
            () => provider.GetRequiredService<ChatReadLocalTime>().FromUtcForReadPersistence(
                provider.GetRequiredService<TimeProvider>().GetUtcNow())));

        // 외부 검증을 마친 인증 identity의 내부 user ID가 필요하다. 기본 인증 scheme은 설치하지 않는다.
        services.AddAuthentication();
        services.AddAuthorization(options => options.AddPolicy(ChatReadAuthorization.Policy, policy =>
        {
            policy.RequireAuthenticatedUser();
            policy.RequireAssertion(context => ChatReadAuthorization.TryGetUserId(context.User, out _));
        }));
        services.AddSingleton<IAuthorizationMiddlewareResultHandler, ChatReadAuthorizationResultHandler>();

        // 읽음 경로의 기존 JSON 필드와 오류 응답은 MVC에 연결하고, 다른 컨트롤러의 모델 오류 처리는 유지한다.
        services.AddControllers()
            .AddApplicationPart(typeof(ChatReadHttpExtensions).Assembly)
            .AddJsonOptions(options =>
            {
                // Jackson 필드 이름과 일치시킨다. 정밀한 long 입력 처리는 DTO converter가 담당한다.
                options.JsonSerializerOptions.PropertyNameCaseInsensitive = false;
            });

        // 읽음 엔드포인트의 속성으로 식별된 경우에만 HTTP 500 계약을 같은 오류 봉투로 돌려준다.
        services.Configure<ApiBehaviorOptions>(options =>
        {
            var original = options.InvalidModelStateResponseFactory;
            // 기존 팩토리를 확보한 뒤 읽음 전용 특성에만 오류 변환을 적용한다.
            options.InvalidModelStateResponseFactory = context =>
            {
                if (context.HttpContext.GetEndpoint()?.Metadata.GetMetadata<ChatReadEndpointAttribute>() is null)
                {
                    return original(context);
                }

                // BE 전역 Advice의 catch-all 경로를 보존한다. 400 정규화는 별도 공개 계약 결정이다.
                var responses = context.HttpContext.RequestServices.GetRequiredService<ChatReadHttpResponses>();
                return new ObjectResult(responses.Error(
                    context.HttpContext,
                    500,
                    "",
                    "Message <읽음 요청 형식 또는 입력 값이 올바르지 않습니다.>"))
                {
                    StatusCode = 500
                };
            };
        });

        return services;
    }

    /// <summary>
    /// 라우팅, 인증 주체 구성, 읽음 권한 확인과 컨트롤러 예외 처리를 웹 앱에 등록하고 같은 앱을 반환한다.
    /// </summary>
    public static WebApplication UseChatReadHttp(this WebApplication app)
    {
        // 테스트도 이 파이프라인을 사용하여 routing·인증 경계·binding·오류 처리·직렬화를 통과한다.
        app.UseRouting();
        app.UseAuthentication();

        // 내부 서비스 인증이 설정됐을 때 인가 정책이 실행되기 전에 확인된 서비스 주체를 준비한다.
        if (app.Services.GetService<ChatServiceIngressGuard>() is not null)
        {
            app.UseChatServiceAuthentication();
        }
        app.UseAuthorization();

        // 인가를 통과한 요청에서 컨트롤러와 애플리케이션 예외를 기존 읽음 HTTP 계약으로 변환한다.
        app.UseMiddleware<ChatReadExceptionMiddleware>();
        app.MapControllers();

        return app;
    }
}
