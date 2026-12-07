using System.Globalization;
using System.Text.Json;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace TranslaCat.Chat.Api.ServiceAuthentication;

public static class ChatServiceJwt
{
    public const int MaximumLifetimeSeconds = 120;
    public const int ClockSkewSeconds = 5;
    public const int MaximumTokenLength = 8192;

    /// <summary>발급자·수신자·서비스 선택과 사용할 수 있는 서명 키가 모두 설정됐는지 확인한다.</summary>
    public static bool IsConfigured(ChatServiceTokenSettings settings)
    {
        return !string.IsNullOrWhiteSpace(settings.Issuer)
               && !string.IsNullOrWhiteSpace(settings.Audience)
               && !string.IsNullOrWhiteSpace(settings.Service)
               && ReadKey(settings) is not null;
    }

    /// <summary>
    /// 양수 사용자 ID와 지정한 환경·용도·범위를 담은 단기 서비스 JWT를 발급한다.
    /// 자격 설정이나 사용자 값이 유효하지 않으면 토큰을 만들기 전에 예외를 던진다.
    /// </summary>
    public static string Issue(ChatServiceTokenSettings settings, string environment, string tokenUse,
        string scope, long userId, DateTimeOffset now)
    {
        // 기존 사용자 JWT와 다른 방향별 서비스 키로 짧은 토큰만 발급한다.
        var key = ReadKey(settings);
        if (!IsConfigured(settings) || key is null || userId <= 0 || string.IsNullOrWhiteSpace(environment))
        {
            throw new InvalidOperationException("Chat service authentication is not configured.");
        }

        // 서명 키와 입력이 유효한 뒤 동일한 시각 기준으로 발급·만료와 호출 목적을 정한다.
        var claims = new Dictionary<string, object>
        {
            ["iss"] = settings.Issuer!,
            ["aud"] = settings.Audience!,
            ["sub"] = userId.ToString(CultureInfo.InvariantCulture),
            ["service"] = settings.Service!,
            ["tokenUse"] = tokenUse,
            ["environment"] = environment,
            ["scopes"] = new[] { scope },
            ["iat"] = now.ToUnixTimeSeconds(),
            ["exp"] = now.AddSeconds(MaximumLifetimeSeconds).ToUnixTimeSeconds()
        };
        return new JsonWebTokenHandler { SetDefaultTimesOnTokenCreation = false }
            .CreateToken(JsonSerializer.Serialize(claims), new SigningCredentials(key, SecurityAlgorithms.HmacSha256));
    }

    /// <summary>
    /// 서비스 JWT의 서명·발급 계약과 제공된 환경·용도·범위를 확인하고 사용자 ID 및 허용 범위를 반환한다.
    /// 누락하거나 잘못된 토큰은 null이다. 취소 토큰이 취소되면 호출자에게 중단을 전달한다.
    /// </summary>
    public static async Task<ChatVerifiedServiceIdentity?> ValidateAsync(string token,
        ChatServiceTokenSettings settings, string environment, string tokenUse,
        IReadOnlySet<string> allowedScopes, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var key = ReadKey(settings);
        if (!IsConfigured(settings) || key is null || string.IsNullOrEmpty(token) || token.Length > MaximumTokenLength)
        {
            return null;
        }

        // 서명, 알고리즘, 발급자, 수신자 검증이 먼저다. 내부 JWT도 미검증 claims를 신원으로 사용하지 않는다.
        var handler = new JsonWebTokenHandler { MapInboundClaims = false, MaximumTokenSizeInBytes = MaximumTokenLength };
        var parameters = new TokenValidationParameters
        {
            RequireSignedTokens = true,
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = key,
            ValidAlgorithms = [SecurityAlgorithms.HmacSha256],
            ValidateIssuer = true,
            ValidIssuer = settings.Issuer,
            ValidateAudience = true,
            ValidAudience = settings.Audience,
            RequireExpirationTime = true,
            ValidateLifetime = true,
            ClockSkew = TimeSpan.FromSeconds(ClockSkewSeconds),
            LifetimeValidator = (notBefore, expires, _, _) => expires.HasValue
                && expires.Value > now.AddSeconds(-ClockSkewSeconds).UtcDateTime
                && (!notBefore.HasValue || notBefore.Value <= now.AddSeconds(ClockSkewSeconds).UtcDateTime)
        };
        var validation = await handler.ValidateTokenAsync(token, parameters);
        cancellationToken.ThrowIfCancellationRequested();
        if (!validation.IsValid)
        {
            return null;
        }

        // 타입, 중복 필드, 사용자 범위와 최대 수명을 추가로 제한한다. 다른 서비스/환경/용도의 토큰은 거부한다.
        try
        {
            using var json = JsonDocument.Parse(Base64UrlEncoder.DecodeBytes(token.Split('.')[1]));
            var payload = json.RootElement;
            if (payload.ValueKind != JsonValueKind.Object
                || payload.EnumerateObject().Select(value => value.Name).Distinct(StringComparer.Ordinal).Count()
                   != payload.EnumerateObject().Count()
                || !Matches(payload, "service", settings.Service!)
                || !Matches(payload, "tokenUse", tokenUse)
                || !Matches(payload, "environment", environment)
                || !payload.TryGetProperty("sub", out var subject) || subject.ValueKind != JsonValueKind.String
                || !TryPositiveId(subject.GetString(), out var userId)
                || !payload.TryGetProperty("iat", out var issued) || !issued.TryGetInt64(out var issuedSeconds)
                || !payload.TryGetProperty("exp", out var expires) || !expires.TryGetInt64(out var expiresSeconds)
                || expiresSeconds <= issuedSeconds
                || expiresSeconds - (decimal)issuedSeconds > MaximumLifetimeSeconds
                || issuedSeconds > now.ToUnixTimeSeconds() + ClockSkewSeconds
                || expiresSeconds <= now.ToUnixTimeSeconds() - ClockSkewSeconds
                || !payload.TryGetProperty("scopes", out var scopes) || scopes.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            // 검증한 사용자와 시간 범위에서만 요청한 스코프를 읽고 허용 집합과 일대일로 대조한다.
            var values = scopes.EnumerateArray().ToArray();
            if (values.Length == 0 || values.Length > allowedScopes.Count
                || values.Any(value => value.ValueKind != JsonValueKind.String))
            {
                return null;
            }
            var names = values.Select(value => value.GetString()!).ToArray();
            return names.Distinct(StringComparer.Ordinal).Count() == names.Length && names.All(allowedScopes.Contains)
                ? new ChatVerifiedServiceIdentity(userId, names) : null;
        }
        catch (Exception exception) when (exception is JsonException or FormatException or InvalidOperationException or ArgumentException)
        {
            return null;
        }
    }

    // 해당 필드가 JSON 문자열이어야 하며 대소문자를 포함해 구성한 값과 그대로 비교한다.
    private static bool Matches(JsonElement payload, string name, string expected)
    {
        return payload.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
               && string.Equals(value.GetString(), expected, StringComparison.Ordinal);
    }

    // 부호나 앞자리 0이 없는 10진 문자열만 허용하고 Int64 범위를 벗어난 ID는 처리하지 않는다.
    private static bool TryPositiveId(string? value, out long userId)
    {
        userId = 0;
        return value is { Length: > 0 and <= 19 } && value[0] is >= '1' and <= '9'
            && value.All(character => character is >= '0' and <= '9')
            && long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out userId) && userId > 0;
    }

    // 지원 범위의 Base64 키만 서명 타입으로 변환한다. 없거나 유효하지 않은 키는 null이다.
    private static SymmetricSecurityKey? ReadKey(ChatServiceTokenSettings settings)
    {
        if (string.IsNullOrWhiteSpace(settings.Base64SigningKey))
        {
            return null;
        }

        try
        {
            var bytes = Convert.FromBase64String(settings.Base64SigningKey);
            return bytes.Length is >= 32 and <= 128 ? new SymmetricSecurityKey(bytes) : null;
        }
        catch (FormatException)
        {
            return null;
        }
    }
}
