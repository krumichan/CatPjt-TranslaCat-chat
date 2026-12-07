using TranslaCat.Chat.Application.Ai;
using TranslaCat.Chat.Application.Translation;

namespace TranslaCat.Chat.Api.Configuration;

public static class ChatOutboundConfiguration
{
    /// <summary>
    /// AI와 번역 송신 옵션을 실제 소비하는 타입으로 읽고 지정한 환경에서 활성화할 수 있는지 확인한다.
    /// 오류는 섹션의 이름만 보여 주는 예외로 전달한다. 검증 과정에서 실제 외부 서버를 호출하지 않는다.
    /// </summary>
    /// <param name="environmentName">전송 URI와 예제 자격증명의 허용 여부를 결정하는 호스트 환경명.</param>
    public static void Validate(IConfiguration configuration, string environmentName)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentException.ThrowIfNullOrWhiteSpace(environmentName);

        // 실제 소비하는 Options를 그대로 읽는다. 키의 인코딩이나 업무 retry/worker 정책을 바꾸지 않는다.
        // 일반 AI 발화는 해당 옵션의 업무 설정도 검사해야 하므로 검증한 옵션의 활성 상태만 송신 정책에 전달한다.
        ValidateSection("Chat:Ai", () =>
        {
            var options = configuration.GetSection("Chat:Ai").Get<ChatAiOptions>() ?? new();
            options.Validate();
            ValidateEnabled("Chat:Ai", options.Enabled, options.AiBaseUri, options.ApiKey, environmentName);
        });

        // 번역은 AI 발화와 별도 옵션이므로 한쪽의 활성화·주소를 다른 쪽 설정으로 대신 사용하지 않는다.
        ValidateSection("Chat:Translation", () =>
        {
            var options = configuration.GetSection("Chat:Translation").Get<ChatTranslationOptions>() ?? new();
            options.Validate();
            ValidateEnabled("Chat:Translation", options.Enabled, options.AiBaseUri, options.ApiKey, environmentName);
        });
    }

    // 기능이 활성화된 경우에만 송신 주소·전용 키와 환경 정책을 확인한다. 실패하면 섹션 이름만 포함하는 예외를 던진다.
    private static void ValidateEnabled(string section, bool enabled, Uri? endpoint, string? apiKey, string environmentName)
    {
        // 비활성 기본값을 운영 연결로 승격하지 않는다. 활성화를 요청한 구성은 누락 상태로 기동하지 않는다.
        if (!enabled)
        {
            return;
        }

        if (endpoint is null
            || !endpoint.IsAbsoluteUri
            || string.IsNullOrWhiteSpace(apiKey))
        {
            throw InvalidConfiguration(section);
        }

        // 주소와 키가 있는지 먼저 판단해 URI의 스킴과 루프백을 안전하게 읽고, 개발과 운영에 다른 연결 정책을 적용한다.
        bool development = environmentName.Equals("Development", StringComparison.OrdinalIgnoreCase);
        bool production = environmentName.Equals("Production", StringComparison.OrdinalIgnoreCase);
        bool secureEndpoint = endpoint.Scheme == Uri.UriSchemeHttps;
        bool localDevelopmentEndpoint = development && endpoint.Scheme == Uri.UriSchemeHttp && endpoint.IsLoopback;
        if (!secureEndpoint && !localDevelopmentEndpoint)
        {
            throw InvalidConfiguration(section);
        }

        // 명백한 예제 문자열을 실제 운영 자격증명으로 오인하지 않는다. entropy나 서버 scope를 검증한 것은 아니다.
        if (production && IsPlaceholder(apiKey))
        {
            throw InvalidConfiguration(section);
        }
    }

    // 바인딩된 키가 명백한 환경 변수 표현 또는 문서의 예제 값인지 확인한다. 키가 실제 공급자에서 허용되는지는 판단하지 않는다.
    private static bool IsPlaceholder(string value)
    {
        string normalized = value.Trim();
        if ((normalized.StartsWith('<') && normalized.EndsWith('>'))
            || normalized.Contains("${", StringComparison.Ordinal)
            || (normalized.StartsWith('%') && normalized.EndsWith('%')))
        {
            return true;
        }

        // 치환되지 않은 환경 변수 형태를 검사한 뒤 단순 표기 변형을 정리해 알려진 예제 이름과 비교한다.
        string compact = normalized.Replace("-", "", StringComparison.Ordinal)
            .Replace("_", "", StringComparison.Ordinal).Replace(" ", "", StringComparison.Ordinal);
        return compact.Equals("changeme", StringComparison.OrdinalIgnoreCase)
            || compact.Equals("replaceme", StringComparison.OrdinalIgnoreCase)
            || compact.Equals("placeholder", StringComparison.OrdinalIgnoreCase)
            || compact.Equals("example", StringComparison.OrdinalIgnoreCase)
            || compact.Equals("yourapikey", StringComparison.OrdinalIgnoreCase)
            || normalized.StartsWith("replace-with-", StringComparison.OrdinalIgnoreCase)
            || normalized.StartsWith("replace_with_", StringComparison.OrdinalIgnoreCase)
            || normalized.StartsWith("synthetic-", StringComparison.OrdinalIgnoreCase)
            || normalized.StartsWith("test-", StringComparison.OrdinalIgnoreCase)
            || normalized.StartsWith("development-", StringComparison.OrdinalIgnoreCase);
    }

    // 옵션 형식과 값의 검증 예외를 섹션 이름이 있는 메시지로 바꿔, 원본 설정이 예외에 노출되지 않게 한다.
    private static void ValidateSection(string section, Action action)
    {
        try
        {
            action();
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or FormatException
            or TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            // Configuration binder의 원문 값/inner exception에도 주소나 자격증명이 들어갈 수 있다.
            throw InvalidConfiguration(section);
        }
    }

    private static InvalidOperationException InvalidConfiguration(string section)
    {
        return new($"{section} 송신 설정이 올바르지 않습니다. 활성화, endpoint, 자격증명 및 환경 정책을 확인하세요.");
    }
}
