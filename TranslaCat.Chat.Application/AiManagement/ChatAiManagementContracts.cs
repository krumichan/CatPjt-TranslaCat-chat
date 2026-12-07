using TranslaCat.Chat.Application.Messaging;

namespace TranslaCat.Chat.Application.AiManagement;

public sealed record ChatAiProfileInput(string? Nickname, string? Bio, string? OriginalLanguageCode, string? PersonaPrompt);
public sealed record ChatAiProfile(string Nickname, string? Bio, string OriginalLanguageCode, string PersonaPrompt);
public sealed record ChatAiMember(long AiMemberId, long AiAgentId, long ChatRoomId, string Nickname,
    string? ProfileImageUrl, string? ProfileBackgroundImageUrl, string? Bio, string OriginalLanguageCode,
    string PersonaPrompt, bool Active, DateTime JoinedAt, DateTime CreatedAt, DateTime UpdatedAt);
public sealed record ChatAiMemberList(long ChatRoomId, int CurrentCount, int MaxCount, IReadOnlyList<ChatAiMember> Members);
public sealed record ChatAiRoomSettings(long ChatRoomId, bool AiEnabled, int CurrentAiMemberCount, int MaxAiMembersPerRoom,
    string DisclosureType, string MentionPermission, bool ConversationEnabled, bool RevivalEnabled);
public sealed record ChatAiRoomPatch(string? DisclosureType, string? MentionPermission, bool? ConversationEnabled, bool? RevivalEnabled);

public interface IChatAiProfileStorage
{
    Task<string?> ResolveUrlAsync(string objectKey, CancellationToken token);
}

public interface IChatAiManagementStore
{
    Task<ChatAiMemberList> ListAsync(long userId, long roomId, DateTime now, CancellationToken token);
    Task<ChatAiMember> GetAsync(long userId, long roomId, long memberId, bool safeProfile, CancellationToken token);
    Task<ChatAiMember> CreateAsync(long userId, long roomId, ChatAiProfileInput? profile, DateTime now, CancellationToken token);
    Task<ChatAiMember> UpdateAsync(long userId, long roomId, long memberId, ChatAiProfileInput? profile, DateTime now, CancellationToken token);
    Task<ChatAiMember> DeleteAsync(long userId, long roomId, long memberId, DateTime now, CancellationToken token);
    Task<ChatAiRoomSettings> RoomSettingsAsync(long userId, long roomId, ChatAiRoomPatch? patch, DateTime now, CancellationToken token);
    Task<ChatAiSystemSettings> SystemSettingsAsync(long userId, ChatAiSystemPatch? patch, DateTime now, CancellationToken token);
}

public static class ChatAiProfilePolicy
{
    /// <summary>
    /// 기존 공백·UTF-16 길이 규칙으로 입력 프로필을 검증하고 정규화한다.
    /// 선택 소개는 빈 값이면 null로 두고 언어 코드는 소문자로 반환한다. 잘못된 필수 값에는 필드의 오류 코드를 제공한다.
    /// </summary>
    public static ChatAiProfile Normalize(ChatAiProfileInput input)
    {
        // Java isBlank/trim과 UTF-16 길이를 유지하며 persona를 공개 안전 프로필에 노출하지 않는다.
        var nickname = Required(input.Nickname, 50, "AI 닉네임은 필수입니다.", "AI 닉네임은 50자 이하여야 합니다.", "NICKNAME");
        var bio = ChatMessageText.IsBlank(input.Bio) ? null : ChatMessageText.Trim(input.Bio!);
        if (bio?.Length > 200)
        {
            throw Error("AI 자기소개는 200자 이하여야 합니다.", "BIO_TOO_LONG");
        }

        // 공백 제거와 길이 확인이 끝난 원문 언어만 정규화하고 같은 규칙으로 필수 페르소나를 확인한다.
        var language = Required(input.OriginalLanguageCode, 10,
            "AI 원문 언어는 필수입니다.", "AI 원문 언어 코드는 10자 이하여야 합니다.", "LANGUAGE").ToLowerInvariant();
        var persona = Required(input.PersonaPrompt, 4000,
            "AI personaPrompt는 필수입니다.", "AI personaPrompt는 4000자 이하여야 합니다.", "PERSONA");
        return new(nickname, bio, language, persona);
    }

    // 입력을 먼저 빈 값으로 판단하고 나서 정리한다. 이후 UTF-16 길이 초과는 누락과 별도 코드로 처리한다.
    private static string Required(string? value, int maximum, string requiredMessage, string tooLongMessage, string code)
    {
        if (ChatMessageText.IsBlank(value))
        {
            throw Error(requiredMessage, code + "_REQUIRED");
        }

        var result = ChatMessageText.Trim(value!);
        if (result.Length > maximum)
        {
            throw Error(tooLongMessage, code + "_TOO_LONG");
        }

        return result;
    }

    /// <summary>업무 메시지에 CHAT AI 오류 접두사를 붙여 호출자가 매핑할 예외를 만든다.</summary>
    public static ChatAiManagementException Error(string message, string code)
    {
        return new(message, "CHAT_AI_" + code);
    }
}
