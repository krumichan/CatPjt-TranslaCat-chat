using TranslaCat.Chat.Application.Ai;
using TranslaCat.Chat.Application.Messaging;
using TranslaCat.Chat.Application.Translation;
using TranslaCat.Chat.Infrastructure.Ai;

namespace TranslaCat.Chat.Infrastructure.Translation;

public sealed class HttpChatTranslationClient : IChatTranslationClient
{
    private readonly HttpClient client;
    private readonly ChatTranslationOptions options;
    private readonly ChatExternalApiCircuitBreaker circuit;

    /// <summary>검증한 번역 옵션과 전송 클라이언트로 구성한다. 제공된 회로가 있으면 여러 번역 클라이언트가 같은 상태를 공유한다.</summary>
    public HttpChatTranslationClient(HttpClient client, ChatTranslationOptions options,
        ChatExternalApiCircuitBreaker? circuit = null)
    {
        options.Validate();
        this.client = client;
        this.options = options;
        this.circuit = circuit ?? new ChatExternalApiCircuitBreaker(TimeProvider.System);
    }

    public bool IsConfigured => options.IsConfigured;

    /// <summary>
    /// 원문과 대상 언어를 전달해 번역하고 유효한 텍스트를 반환한다. 각 시도에는 설정된 기한이 적용된다.
    /// 공급자의 재시도 지시가 작업의 대기 범위를 넘으면 지연 예외로 전달하며, 호출자의 취소는 즉시 전파한다.
    /// </summary>
    public async Task<string> TranslateAsync(string text, string targetLanguageCode, CancellationToken cancellationToken)
    {
        if (!IsConfigured)
        {
            throw new ChatMessageDependencyUnavailableException("AI chat translation client");
        }

        // 논리 작업의 traceId와 prompt는 재시도 전체에서 고정한다.
        ChatModelExecutionCommand command = ChatTranslationExecutionPolicy.Build(
            text, targetLanguageCode, (int)options.AttemptTimeout.TotalMilliseconds);
        string? translated = null;
        for (int attempt = 1; attempt <= options.MaximumAttempts; attempt++)
        {
            try
            {
                // 각 실제 전송을 먼저 회로에서 관찰한다. 실패한 뒤 바깥 반복이 오류 분류와 남은 시도에 따라 재시도를 결정한다.
                translated = await circuit.ExecuteAsync(
                    token => SendOnceAsync(command, token), cancellationToken);
                break;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (ChatModelExecutionFailure failure)
            {
                // 먼저 공급자가 재시도할 수 있는 실패로 분류했는지 확인한다. 재시도 불가 오류를 지연 작업으로 바꾸지 않는다.
                if (!failure.Retryable)
                {
                    throw new InvalidOperationException("AI Server Chat Translation Error", failure);
                }

                // 현재 요청의 대기보다 긴 공급자 지시는 호출자에게 넘겨 조기 재시도를 피한다.
                if (failure.RetryAfterSeconds is int delay
                    && TimeSpan.FromSeconds(delay) > options.RetryWait)
                {
                    throw new ChatExecutionDeferredException(
                        "AI Server Chat Translation Error", TimeSpan.FromSeconds(delay), failure);
                }

                if (attempt == options.MaximumAttempts)
                {
                    throw new InvalidOperationException("AI Server Chat Translation Error", failure);
                }

                await Task.Delay(options.RetryWait, cancellationToken);
            }
            catch (Exception)
            {
                if (attempt == options.MaximumAttempts)
                {
                    // 주소/인증값/응답 원문을 failure_reason이나 로그에 복사하지 않는다.
                    throw new InvalidOperationException("AI Server Chat Translation Error");
                }

                await Task.Delay(options.RetryWait, cancellationToken);
            }
        }

        // 원본 empty/blank 검증은 ExternalApiClient의 Retry/CB 바깥에 있다.
        string normalized = translated is null ? "" : ChatTranslationExecutionPolicy.Normalize(
            System.Text.Json.JsonSerializer.SerializeToElement(translated));
        if (ChatMessageText.IsBlank(normalized))
        {
            throw new InvalidOperationException("AI translation response is empty.");
        }

        return ChatMessageText.Trim(normalized);
    }

    // 한 번의 HTTP 시도를 수행한다. 연결된 취소로 응답 본문까지 제한하고 문자열이 아닌 출력은 전송 형식 오류로 처리한다.
    private async Task<string?> SendOnceAsync(ChatModelExecutionCommand command, CancellationToken cancellationToken)
    {
        using var attemptTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        attemptTimeout.CancelAfter(options.AttemptTimeout);
        // 번역 전용 prompt와 결과 정제는 CHAT 정책이 소유한다.
        ChatModelExecutionResult result = await ChatModelExecutionTransport.ExecuteAsync(
            client, options.AiBaseUri!, options.ApiKey!, command, attemptTimeout.Token);
        if (result.Output.ValueKind != System.Text.Json.JsonValueKind.String)
        {
            throw new System.Text.Json.JsonException("Invalid translation execution output.");
        }

        return result.Output.GetString();
    }
}
