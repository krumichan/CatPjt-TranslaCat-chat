using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using TranslaCat.Chat.Api.ServiceAuthentication;

namespace TranslaCat.Chat.ApiTests.ServiceAuthentication;

public sealed class ChatServiceJwtTests
{
    internal static readonly DateTimeOffset Now = new(2026, 9, 27, 0, 0, 0, TimeSpan.Zero);
    internal static readonly HashSet<string> AllowedScopes = ["chat:http", "chat:realtime", "chat:admin"];

    // 지원하는 서명 키 길이의 양끝에서 양수 사용자 ID와 지정 범위가 정확히 되돌아오는지 확인한다.
    [Theory]
    [InlineData(32, 73L)]
    [InlineData(128, long.MaxValue)]
    public async Task Signed_scoped_service_identity_preserves_positive_int64(int keyLength, long userId)
    {
        // 준비
        var key = RandomNumberGenerator.GetBytes(keyLength);
        var settings = Settings(key);
        var token = ChatServiceJwt.Issue(settings, "Development", "chat-ingress", "chat:http", userId, Now);

        // 실행
        var identity = await Validate(token, settings);

        // 검증
        Assert.NotNull(identity);
        Assert.Equal(userId, identity.UserId);
        Assert.Equal(["chat:http"], identity.Scopes);
    }

    [Theory]
    [InlineData("wrong-key")]
    [InlineData("wrong-algorithm")]
    [InlineData("unsigned")]
    [InlineData("malformed")]
    [InlineData("issuer")]
    [InlineData("audience")]
    [InlineData("service")]
    [InlineData("token-use")]
    [InlineData("environment")]
    [InlineData("expired")]
    [InlineData("future-issued")]
    [InlineData("overlong-life")]
    [InlineData("reversed-life")]
    [InlineData("missing-issued")]
    [InlineData("missing-expiry")]
    [InlineData("text-issued")]
    [InlineData("text-expiry")]
    [InlineData("negative-subject")]
    [InlineData("zero-subject")]
    [InlineData("leading-zero-subject")]
    [InlineData("overflow-subject")]
    [InlineData("numeric-subject")]
    [InlineData("missing-scopes")]
    [InlineData("empty-scopes")]
    [InlineData("unknown-scope")]
    [InlineData("duplicate-scope")]
    [InlineData("scalar-scope")]
    [InlineData("duplicate-claim")]
    // 한 입력을 변화시킨 합성 토큰이 서명, 요청 목적, 시간, 사용자 또는 범위 계약을 위반할 때 거절되는지 확인한다.
    public async Task Wrong_credentials_context_types_and_lifetime_are_rejected(string failure)
    {
        // 준비: 실제 서명 토큰의 한 계약만 어긋나게 만든다.
        var key = RandomNumberGenerator.GetBytes(48);
        var claims = Claims();
        switch (failure)
        {
            case "issuer":
                claims["iss"] = "other";
                break;
            case "audience":
                claims["aud"] = "translacat-ll";
                break;
            case "service":
                claims["service"] = "translacat-ll";
                break;
            case "token-use":
                claims["tokenUse"] = "chat-identity";
                break;
            case "environment":
                claims["environment"] = "Production";
                break;
            case "expired":
                claims["iat"] = Now.AddSeconds(-120).ToUnixTimeSeconds();
                claims["exp"] = Now.AddSeconds(-5).ToUnixTimeSeconds();
                break;
            case "future-issued":
                claims["iat"] = Now.AddSeconds(6).ToUnixTimeSeconds();
                break;
            case "overlong-life":
                claims["exp"] = Now.AddSeconds(121).ToUnixTimeSeconds();
                break;
            case "reversed-life":
                claims["exp"] = Now.ToUnixTimeSeconds();
                break;
            case "missing-issued":
                claims.Remove("iat");
                break;
            case "missing-expiry":
                claims.Remove("exp");
                break;
            case "text-issued":
                claims["iat"] = Now.ToUnixTimeSeconds().ToString();
                break;
            case "text-expiry":
                claims["exp"] = Now.AddSeconds(120).ToUnixTimeSeconds().ToString();
                break;
            case "negative-subject":
                claims["sub"] = "-73";
                break;
            case "zero-subject":
                claims["sub"] = "0";
                break;
            case "leading-zero-subject":
                claims["sub"] = "073";
                break;
            case "overflow-subject":
                claims["sub"] = "9223372036854775808";
                break;
            case "numeric-subject":
                claims["sub"] = 73;
                break;
            case "missing-scopes":
                claims.Remove("scopes");
                break;
            case "empty-scopes":
                claims["scopes"] = Array.Empty<string>();
                break;
            case "unknown-scope":
                claims["scopes"] = new[] { "settings:read" };
                break;
            case "duplicate-scope":
                claims["scopes"] = new[] { "chat:http", "chat:http" };
                break;
            case "scalar-scope":
                claims["scopes"] = "chat:http";
                break;
        }

        // 사전에서 표현할 수 없는 중복 값은 문자열로 직렬화한 후에만 추가한다.
        var json = JsonSerializer.Serialize(claims);
        if (failure == "duplicate-claim")
        {
            json = json[..^1] + ",\"sub\":\"73\"}";
        }

        // 검증할 실패 종류에 따라 토큰 표현이나 서명을 바꾸되 검증 환경과 나머지 데이터는 고정한다.
        var handler = new JsonWebTokenHandler { SetDefaultTimesOnTokenCreation = false };
        var token = failure switch
        {
            "malformed" => "invalid.token",
            "unsigned" => handler.CreateToken(json),
            _ => handler.CreateToken(json, new SigningCredentials(
                new SymmetricSecurityKey(failure == "wrong-key" ? RandomNumberGenerator.GetBytes(48) : key),
                failure == "wrong-algorithm" ? SecurityAlgorithms.HmacSha384 : SecurityAlgorithms.HmacSha256))
        };

        // 실행
        var identity = await Validate(token, Settings(key));

        // 검증
        Assert.Null(identity);
    }

    [Theory]
    [InlineData("empty")]
    [InlineData("invalid-base64")]
    [InlineData("short-key")]
    [InlineData("long-key")]
    [InlineData("missing-issuer")]
    // 서명 또는 발급자 구성이 유효하지 않으면 테스트의 정상 토큰도 인증하지 않는지 확인한다.
    public async Task Unconfigured_credentials_cannot_authenticate(string failure)
    {
        // 준비
        var key = RandomNumberGenerator.GetBytes(32);
        var settings = Settings(key);
        settings.Base64SigningKey = failure switch
        {
            "empty" => "",
            "invalid-base64" => "?",
            "short-key" => Convert.ToBase64String(new byte[31]),
            "long-key" => Convert.ToBase64String(new byte[129]),
            _ => settings.Base64SigningKey
        };
        if (failure == "missing-issuer")
        {
            settings.Issuer = "";
        }

        var token = Sign(key, Claims());

        // 실행 / 검증
        Assert.False(ChatServiceJwt.IsConfigured(settings));
        Assert.Null(await Validate(token, settings));
    }

    // 검증 시작 전에 취소된 요청이 인증 실패 결과로 바뀌지 않고 취소 예외로 전달되는지 확인한다.
    [Fact]
    public async Task Cancellation_remains_cancellation()
    {
        // 준비
        var key = RandomNumberGenerator.GetBytes(32);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        // 실행 / 검증
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ChatServiceJwt.ValidateAsync(
            Sign(key, Claims()), Settings(key), "Development", "chat-ingress", AllowedScopes, Now, cancellation.Token));
    }

    // 인자로 전달받은 합성 키와 이 테스트의 고정 발급자·수신자·서비스로 설정을 반환한다.
    internal static ChatServiceTokenSettings Settings(byte[] key)
    {
        return new()
        {
            Issuer = "translacat-be",
            Audience = "translacat-chat",
            Service = "translacat-be",
            Base64SigningKey = Convert.ToBase64String(key)
        };
    }

    // 테스트가 한 항목씩 바꿀 수 있게 기본 클레임을 새 사전으로 반환한다. 시간 기준은 고정한다.
    internal static Dictionary<string, object> Claims(string environment = "Development", string scope = "chat:http", string subject = "73")
    {
        return new()
        {
            ["iss"] = "translacat-be",
            ["aud"] = "translacat-chat",
            ["sub"] = subject,
            ["service"] = "translacat-be",
            ["tokenUse"] = "chat-ingress",
            ["environment"] = environment,
            ["scopes"] = new[] { scope },
            ["iat"] = Now.ToUnixTimeSeconds(),
            ["exp"] = Now.AddSeconds(120).ToUnixTimeSeconds()
        };
    }

    // 합성 입력의 발급·만료 값을 그대로 사용하고 전달받은 키로 테스트 토큰을 서명한다.
    internal static string Sign(byte[] key, Dictionary<string, object> claims)
    {
        return new JsonWebTokenHandler { SetDefaultTimesOnTokenCreation = false }.CreateToken(JsonSerializer.Serialize(claims),
                new SigningCredentials(new SymmetricSecurityKey(key), SecurityAlgorithms.HmacSha256));
    }

    // 검증 대상만 바꾸고 환경, 용도, 허용 범위와 현재 시각은 모든 경우에서 같은 기준으로 적용한다.
    private static Task<ChatVerifiedServiceIdentity?> Validate(string token, ChatServiceTokenSettings settings)
    {
        return ChatServiceJwt.ValidateAsync(token, settings, "Development", "chat-ingress", AllowedScopes, Now);
    }
}
