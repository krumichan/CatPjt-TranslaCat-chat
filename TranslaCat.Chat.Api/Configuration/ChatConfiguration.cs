using System.Security.Cryptography;
using System.Text;
using TranslaCat.Chat.Api.Authentication;
using TranslaCat.Chat.Api.ServiceAuthentication;
using TranslaCat.Chat.Infrastructure.Configuration;

namespace TranslaCat.Chat.Api.Configuration;

public static class ChatConfiguration
{
    public static readonly IReadOnlyList<string> SecretKeys = Array.AsReadOnly(new[]
    {
        "Chat:Database:ConnectionString",
        "Chat:Redis:ConnectionString",
        "Chat:Redis:Password",
        "Chat:Authentication:Base64SigningKey",
        "Chat:ServiceAuthentication:Ingress:Base64SigningKey",
        "Chat:Identity:ServiceAuthentication:Base64SigningKey",
        "Chat:Core:ServiceAuthentication:Base64SigningKey",
        "Chat:Ai:ApiKey",
        "Chat:Translation:ApiKey"
    });

    /// <summary>
    /// 두 호스트 환경 값이 동시에 주어지면 같아야 한다. 생략하면 Production을 사용한다.
    /// 정해진 Development 또는 Production과 다른 값은 호스트 생성 전에 거절한다.
    /// </summary>
    public static void ValidateEnvironment(string? dotnetEnvironment, string? aspnetEnvironment)
    {
        // 환경명은 host 생성 전에 확정한다. Local/Prod 별칭과 대소문자 차이를 묵인하지 않는다.
        if (!string.IsNullOrEmpty(dotnetEnvironment) && !string.IsNullOrEmpty(aspnetEnvironment)
            && !string.Equals(dotnetEnvironment, aspnetEnvironment, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("DOTNET_ENVIRONMENT and ASPNETCORE_ENVIRONMENT must match.");
        }

        // 두 값이 일치하는지 확인한 뒤 우선순위를 적용하고 실제 운영 환경 이름을 검증한다.
        var name = dotnetEnvironment ?? aspnetEnvironment ?? Environments.Production;
        if (name != Environments.Development && name != Environments.Production)
        {
            throw new InvalidOperationException("Chat environment must be Development or Production.");
        }
    }

    public static void AddSecretFiles(ConfigurationManager configuration)
    {
        // 등록되지 않은 FILE 이름은 자동 지원되지 않는다. 오타로 인증값이 누락되는 것을 시작 전에 막는다.
        var supportedFiles = SecretKeys.Select(key => $"{key}_FILE").ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (configuration.GetSection("Chat").AsEnumerable().Any(setting =>
            setting.Key.EndsWith("_FILE", StringComparison.OrdinalIgnoreCase)
            && !supportedFiles.Contains(setting.Key)))
        {
            throw new InvalidOperationException("Unsupported Chat secret-file setting.");
        }

        // 기본 JSON/User Secrets/env/CLI provider 뒤에서 명시적 파일만 읽는다. 값+파일 충돌은 거절한다.
        var values = new Dictionary<string, string?>();
        // 허용 이름을 확인한 뒤에만 지정 파일을 읽는다. 검사 중 일부 값을 먼저 적용하지 않는다.
        foreach (var key in SecretKeys)
        {
            var path = configuration[$"{key}_FILE"];
            if (!string.IsNullOrWhiteSpace(path))
            {
                values[key] = ChatSecretFile.Resolve(configuration[key], path, key);
            }
        }
        configuration.AddInMemoryCollection(values);
    }

    public static void Validate(ConfigurationManager configuration, string environmentName)
    {
        ValidateEnvironment(environmentName, null);
        ChatOutboundConfiguration.Validate(configuration, environmentName);

        // 명시적으로 끈 실행 경로에 주소나 키가 남아 있으면 설정 누락을 비활성으로 위장할 수 없다.
        if (IsAiExecutionDisabled(configuration))
        {
            var ai = configuration.GetSection("Chat:Ai").Get<TranslaCat.Chat.Application.Ai.ChatAiOptions>() ?? new();
            var translation = configuration.GetSection("Chat:Translation")
                .Get<TranslaCat.Chat.Application.Translation.ChatTranslationOptions>() ?? new();
            if (ai.Enabled || ai.AiBaseUri is not null || ai.ApiKey is not null
                || translation.Enabled || translation.AiBaseUri is not null || translation.ApiKey is not null)
            {
                throw new InvalidOperationException("Disabled Chat AI execution must not have active AI or translation settings.");
            }
        }

        // 사용자 토큰 검증과 서비스 간 자격을 분리해, 두 기능을 서로 다른 조건으로 검사한다.
        var jwt = configuration.GetSection(ChatJwtOptions.SectionName).Get<ChatJwtOptions>() ?? new();
        if (jwt.Enabled && !HasUserSigningKey(jwt.Base64SigningKey))
        {
            throw new InvalidOperationException("Chat user JWT verification key is incomplete.");
        }

        // 명시적으로 활성화한 인증 기능은 빠진 필수값을 시작 시점에 알려준다.
        var ingress = configuration.GetSection(ChatServiceIngressOptions.SectionName).Get<ChatServiceIngressOptions>() ?? new();
        if (ingress.Enabled && !ChatServiceJwt.IsConfigured(ingress))
        {
            throw new InvalidOperationException("Chat service ingress authentication is incomplete.");
        }
        var identity = configuration.GetSection(ChatIdentityOptions.SectionName).Get<ChatIdentityOptions>() ?? new();
        if (identity.Enabled && (!ChatServiceJwt.IsConfigured(identity.ServiceAuthentication)
            || identity.TimeoutSeconds is < 1 or > 30
            || !Uri.TryCreate(identity.BaseUrl, UriKind.Absolute, out var identityUri)
            || identityUri.Scheme is not ("http" or "https") || !string.IsNullOrEmpty(identityUri.UserInfo)
            || identityUri.AbsolutePath != "/" || !string.IsNullOrEmpty(identityUri.Query) || !string.IsNullOrEmpty(identityUri.Fragment)
            || (identityUri.Scheme != "https" && !(environmentName == Environments.Development && identityUri.IsLoopback))))
        {
            throw new InvalidOperationException("Chat identity authentication or origin is incomplete.");
        }

        // 서로 다른 호출 방향과 사용자 서명 키는 같은 비밀을 사용하지 않는다.
        // reply/translation은 동일한 CHAT→AI 권한의 두 기능이므로 서로 같은 값은 허용한다.
        // 자격의 필수 조건이 확인된 뒤 서로 다른 권한 그룹 간에 동일한 값이 재사용되지 않는지 확인한다.
        var credentials = new[]
        {
            new[] { "Chat:Authentication:Base64SigningKey" },
            new[] { "Chat:ServiceAuthentication:Ingress:Base64SigningKey" },
            new[] { "Chat:Identity:ServiceAuthentication:Base64SigningKey", "Chat:Core:ServiceAuthentication:Base64SigningKey" },
            new[] { "Chat:Ai:ApiKey", "Chat:Translation:ApiKey" }
        };
        for (var left = 0; left < credentials.Length; left++)
        {
            for (var right = left + 1; right < credentials.Length; right++)
            {
                foreach (var leftKey in credentials[left])
                {
                    foreach (var rightKey in credentials[right])
                    {
                        var first = configuration[leftKey];
                        var second = configuration[rightKey];
                        if (!string.IsNullOrWhiteSpace(first) && !string.IsNullOrWhiteSpace(second)
                            && EqualSecret(NormalizeSigningKey(leftKey, first), NormalizeSigningKey(rightKey, second)))
                        {
                            throw new InvalidOperationException($"Separate credentials are required for {leftKey} and {rightKey}.");
                        }
                    }
                }
            }
        }

        if (environmentName == Environments.Production && configuration.GetSection("Chat:Testing").Exists())
        {
            throw new InvalidOperationException("Test configuration is not allowed in Production.");
        }
    }

    /// <summary>명시적인 AI 실행 비활성 설정을 확인한다. 설정이 없으면 기존 활성 계약을 유지한다.</summary>
    public static bool IsAiExecutionDisabled(IConfiguration configuration)
    {
        var raw = configuration["Chat:AiExecution:Enabled"];
        if (raw is null)
        {
            return false;
        }

        if (!bool.TryParse(raw, out var enabled))
        {
            throw new InvalidOperationException("Chat AI execution flag must be boolean.");
        }

        return !enabled;
    }

    // 앞뒤 공백을 제거한 값의 고정 길이 해시를 비교한다. 예외나 로그에 비교 대상 원문을 넣지 않는다.
    private static bool EqualSecret(string first, string second)
    {
        return CryptographicOperations.FixedTimeEquals(
                SHA256.HashData(Encoding.UTF8.GetBytes(first.Trim())),
                SHA256.HashData(Encoding.UTF8.GetBytes(second.Trim())));
    }

    // 서명 키에만 Base64 정규화를 적용해 같은 바이트를 가진 다른 표기도 동일한 자격으로 비교한다.
    private static string NormalizeSigningKey(string key, string value)
    {
        if (!key.EndsWith(":Base64SigningKey", StringComparison.Ordinal))
        {
            return value;
        }

        try
        {
            // Base64의 무시되는 공백으로 같은 key bytes의 방향별 재사용 검사를 피하지 못한다.
            return Convert.ToBase64String(Convert.FromBase64String(value));
        }
        catch (FormatException)
        {
            return value;
        }
    }

    // 사용자 서명 값이 디코딩 가능한 Base64이며 최소 서명 키 길이를 갖는지 확인한다.
    private static bool HasUserSigningKey(string? value)
    {
        try
        {
            return !string.IsNullOrWhiteSpace(value) && Convert.FromBase64String(value).Length >= 32;
        }
        catch (FormatException)
        {
            return false;
        }
    }
}
