using System.Net;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using TranslaCat.Chat.Api.Authentication;
using TranslaCat.Chat.Api.Read;
using TranslaCat.Chat.Api.Realtime;
using TranslaCat.Chat.Api.Runtime;

namespace TranslaCat.Chat.IntegrationTests;

public sealed class ChatRuntimeTestHost : IAsyncDisposable
{
    private readonly WebApplication application;
    private readonly byte[] signingKey;
    public HttpClient Client
    {
        get;
    }
    public IServiceProvider Services => application.Services;

    // 시작한 로컬 호스트와 테스트 서명 키를 함께 보관하고 지정 주소로만 요청하는 클라이언트를 만든다.
    private ChatRuntimeTestHost(WebApplication application, Uri address, byte[] key)
    {
        this.application = application;
        signingKey = key;
        Client = new()
        {
            BaseAddress = address,
            Timeout = TimeSpan.FromSeconds(15)
        };
    }

    /// <summary>
    /// 로컬 포트에 실제 CHAT 런타임을 시작해 테스트 클라이언트를 반환한다. 필요한 MySQL과 Redis는 격리 fixture에서 공급한다.
    /// Redis를 쓰는 경우 릴레이 구독을 확인한 뒤 반환한다. 호출자가 DisposeAsync로 호스트를 정리한다.
    /// </summary>
    public static async Task<ChatRuntimeTestHost> StartAsync(ChatMySqlFixture fixture, string redisNamespace,
        bool identityConfigured = true, bool databaseConfigured = true, bool redisConfigured = true,
        Action<IServiceCollection>? configure = null,
        Action<ConfigurationManager>? configureSettings = null)
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        var settings = new Dictionary<string, string?>
        {
            ["Chat:Authentication:Enabled"] = "true",
            ["Chat:Authentication:Base64SigningKey"] = Convert.ToBase64String(key),
            ["Chat:SourceTimeZone"] = "UTC",
            ["Chat:Presence:Enabled"] = "true",
            ["Chat:Presence:SessionTtl"] = "00:00:03",
            ["Chat:Presence:RefreshInterval"] = "00:00:00.500",
            ["Chat:Presence:OfflineGrace"] = "00:00:00.300"
        };
        if (redisConfigured)
        {
            settings["Chat:Redis:ConnectionString"] = Environment.GetEnvironmentVariable("CHAT_TEST_REDIS")
                ?? throw new InvalidOperationException("Owned Redis runtime is required.");
            settings["Chat:Redis:Namespace"] = redisNamespace;
        }

        // 테스트 설정을 먼저 적용한 뒤 HTTP와 런타임을 등록해 테스트용 연결과 옵션을 사용하게 한다.
        builder.Configuration.AddInMemoryCollection(settings);
        configureSettings?.Invoke(builder.Configuration);
        builder.Services.AddChatReadHttp();
        builder.Services.AddChatRuntime(builder.Configuration);
        if (databaseConfigured)
        {
            builder.Services.AddChatDatabase(fixture.ConnectionString, isolatedTestCatalog: true);
        }

        // 실제 JWT/HTTP/EF/Redis/STOMP를 사용한다. 계정 소유 서비스만 이 테스트 구성에서 대체한다.
        if (identityConfigured)
        {
            builder.Services.AddSingleton<IChatIdentityResolver, SyntheticIdentityResolver>();
        }
        configure?.Invoke(builder.Services);
        var app = builder.Build();
        app.UseChatReadHttp();
        app.MapChatRealtime();
        app.MapChatReadiness();
        // 미들웨어와 엔드포인트를 연결한 다음에만 서버를 열어 실제 포트를 확정한다.
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        var host = new ChatRuntimeTestHost(app, new Uri(address), key);

        // 서버 시작과 Redis 수신 준비는 시점이 다르다. 구독이 필요한 테스트에는 수신 준비까지 기다린다.
        if (redisConfigured)
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (!app.Services.GetRequiredService<ChatRealtimeRedisRelay>().IsSubscribed)
            {
                await Task.Delay(20, deadline.Token);
            }
        }
        return host;
    }

    /// <summary>테스트 이용자와 동일한 호스트 시계를 쓰는 단기 JWT를 생성한다.</summary>
    public string CreateToken(long userId)
    {
        // 고정 시각을 등록한 회귀도 실제 JWT 검증과 같은 clock으로 유효 기간을 만든다.
        var now = Services.GetRequiredService<TimeProvider>().GetUtcNow();
        var payload = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["sub"] = $"synthetic-{userId}@example.invalid",
            ["id"] = userId,
            ["iat"] = now.AddMinutes(-1).ToUnixTimeSeconds(),
            ["exp"] = now.AddHours(1).ToUnixTimeSeconds()
        });
        return new JsonWebTokenHandler { SetDefaultTimesOnTokenCreation = false }.CreateToken(payload,
            new SigningCredentials(new SymmetricSecurityKey(signingKey), SecurityAlgorithms.HmacSha256));
    }

    /// <summary>지정 사용자로 실제 읽음 API에 요청을 전송한다. 응답의 확인과 해제는 호출자가 담당한다.</summary>
    public async Task<HttpResponseMessage> MarkReadAsync(long userId, long roomId, long messageId)
    {
        using var request = new HttpRequestMessage(HttpMethod.Patch, $"/api/v1/chat/rooms/{roomId}/read");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken(userId));
        request.Content = new StringContent(JsonSerializer.Serialize(new
        {
            lastReadMessageId = messageId
        }), Encoding.UTF8, "application/json");
        return await Client.SendAsync(request);
    }

    /// <summary>로컬 웹소켓을 열고 STOMP 인증이 끝난 연결을 반환한다. 호출자가 연결을 해제한다.</summary>
    public async Task<ChatRuntimeSocket> ConnectAsync(long userId)
    {
        var socket = new ClientWebSocket();
        socket.Options.AddSubProtocol("v12.stomp");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await socket.ConnectAsync(new UriBuilder(Client.BaseAddress!) { Scheme = "ws", Path = "/ws/chat" }.Uri, deadline.Token);
        var client = new ChatRuntimeSocket(socket);
        // 전송 소켓이 열린 뒤 애플리케이션 CONNECT 응답을 확인해야 테스트가 세션을 사용할 수 있다.
        await client.SendAsync($"CONNECT\naccept-version:1.2\nAuthorization:Bearer {CreateToken(userId)}\n\n\0");
        Assert.StartsWith("CONNECTED\n", await client.ReceiveAsync());
        return client;
    }

    /// <summary>요청 클라이언트를 먼저 닫고 호스트의 수신과 자원을 순서대로 정리한다.</summary>
    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await application.StopAsync();
        await application.DisposeAsync();
    }

    private sealed class SyntheticIdentityResolver : IChatIdentityResolver
    {
        // 외부 계정 서비스 대신 검증한 토큰과 시험용 활성 사용자 역할을 같은 ID로 돌려준다.
        public Task<ChatResolvedIdentity?> ResolveAsync(ChatIdentityLookup lookup, CancellationToken cancellationToken)
        {
            return Task.FromResult<ChatResolvedIdentity?>(new(lookup.TokenUserId, lookup.Subject, "ROLE_USER", true));
        }
    }
}

public sealed class ChatRuntimeSocket : IDisposable
{
    private readonly ClientWebSocket socket;
    private readonly Queue<string> pendingMessages = new();
    public ChatRuntimeSocket(ClientWebSocket socket)
    {
        this.socket = socket;
    }

    /// <summary>문자열 프레임을 UTF-8 텍스트 메시지 한 건으로 전송한다. 소켓은 10초 동안 기다린다.</summary>
    public async Task SendAsync(string frame)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await socket.SendAsync(Encoding.UTF8.GetBytes(frame).AsMemory(), WebSocketMessageType.Text, true, deadline.Token);
    }

    /// <summary>메시지 끝까지 받은 여러 프레임을 모아 UTF-8 문자열로 반환한다. 수신 기한은 10초다.</summary>
    public async Task<string> ReceiveAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var content = new MemoryStream();
        var buffer = new byte[4096];
        ValueWebSocketReceiveResult received;
        do
        {
            received = await socket.ReceiveAsync(buffer.AsMemory(), deadline.Token);
            Assert.Equal(WebSocketMessageType.Text, received.MessageType);
            content.Write(buffer, 0, received.Count);
        } while (!received.EndOfMessage);
        // 문자 경계에서 분리됐을 수 있으므로 전체 바이트를 수신한 다음 디코딩한다.
        return Encoding.UTF8.GetString(content.ToArray());
    }

    /// <summary>구독 영수증을 확인한다. 영수증 앞에 온 업무 이벤트는 이후 읽도록 내부 큐에 보관한다.</summary>
    public async Task SubscribeAsync(string id, string destination)
    {
        await SendAsync($"SUBSCRIBE\nid:{id}\ndestination:{destination}\nreceipt:{id}\n\n\0");
        while (true)
        {
            var frame = await ReceiveAsync();
            if (frame.StartsWith("MESSAGE\n", StringComparison.Ordinal))
            {
                pendingMessages.Enqueue(frame);
                continue;
            }
            Assert.Contains($"receipt-id:{id}\n", frame);
            return;
        }
    }

    /// <summary>대기 중 메시지부터 최대 열 프레임을 읽어 요청한 종류의 복사본을 반환한다. 찾지 못하면 실패한다.</summary>
    public async Task<JsonElement> ReceiveEventAsync(string eventType)
    {
        // 온라인 알림과 업무 이벤트가 교차해도 원하는 실제 eventType을 검사한다.
        for (var index = 0; index < 10; index++)
        {
            var frame = pendingMessages.Count > 0 ? pendingMessages.Dequeue() : await ReceiveAsync();
            Assert.StartsWith("MESSAGE\n", frame);
            var body = frame[(frame.IndexOf("\n\n", StringComparison.Ordinal) + 2)..].TrimEnd('\0');
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.GetProperty("eventType").GetString() == eventType)
            {
                return document.RootElement.Clone();
            }
        }
        throw new InvalidOperationException("Expected event was not received within bounded frames.");
    }

    /// <summary>남은 수신과 전송을 종료하고 테스트 웹소켓을 폐기한다.</summary>
    public void Dispose()
    {
        socket.Abort();
        socket.Dispose();
    }
}
