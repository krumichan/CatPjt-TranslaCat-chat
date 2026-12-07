using System.Globalization;
using TranslaCat.Chat.Application.Messaging;

namespace TranslaCat.Chat.Application.OpenRooms;

public static class OpenRoomPolicy
{
    public const int MemberCodeAttempts = 20;
    public const string MemberCodeAlphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
    public const string ImagePrefix = "open-chat-profiles/";

    /// <summary>
    /// OPEN 방 이름과 설명을 정규화하고 공개 범위·인원·소유자 프로필을 검증한다.
    /// 인원을 생략하면 50명을 사용한다. 실패는 첫 번째 잘못된 항목의 업무 코드와 함께 반환한다.
    /// </summary>
    public static OpenRoomValidatedCreate ValidateCreate(OpenRoomCreate? request)
    {
        if (request is null)
        {
            throw Error("OPEN 채팅방 생성 요청은 필수입니다.", "REQUEST_REQUIRED");
        }

        // 원본은 Java isBlank 후 trim된 UTF-16 길이를 검사한다.
        var name = Required(request.Name, 100, "OPEN 채팅방 이름", "NAME");
        var description = Required(request.Description, 500, "OPEN 채팅방 설명", "DESCRIPTION");
        if (request.Visibility is not ("PUBLIC" or "UNLISTED"))
        {
            throw Error("OPEN 채팅방 공개 범위는 필수입니다.", "VISIBILITY_REQUIRED");
        }

        // 공개 범위를 확인한 뒤 정원과 소유자 프로필을 차례대로 검증해 오류 응답의 순서를 유지한다.
        var count = request.MaxMemberCount ?? 50;
        if (count is < 2 or > 100)
        {
            throw Error("OPEN 채팅방 최대 인원은 2명 이상 100명 이하여야 합니다.", "MAX_MEMBER_COUNT_INVALID");
        }
        if (request.OwnerProfile is null)
        {
            throw Error("OWNER OPEN 프로필은 필수입니다.", "OWNER_PROFILE_REQUIRED");
        }

        return new(name, description, request.Visibility, count, NormalizeNickname(request.OwnerProfile.Nickname),
            NormalizeObjectKey(request.OwnerProfile.ProfileImageObjectKey));
    }

    /// <summary>기존 공백 판정과 UTF-16 길이 제한으로 공개방 닉네임을 검증하고 저장할 값을 반환한다.</summary>
    public static string NormalizeNickname(string? nickname)
    {
        return Required(nickname, 50, "OPEN 채팅 닉네임", "NICKNAME");
    }

    /// <summary>
    /// 유효한 공개방 프로필 이미지 키를 반환한다. 빈 값은 null이다. 회원 ID가 있으면 해당 회원의 경로에 있는 키만 허용한다.
    /// </summary>
    public static string? NormalizeObjectKey(string? objectKey, long? memberId = null)
    {
        if (ChatMessageText.IsBlank(objectKey))
        {
            return null;
        }

        var normalized = ChatMessageText.Trim(objectKey!);
        var prefix = memberId is > 0 ? ImagePrefix + memberId.Value.ToString(CultureInfo.InvariantCulture) + "/" : ImagePrefix;
        // 회원별 접두사에는 끝 슬래시를 포함해 비슷한 숫자로 시작하는 다른 회원 경로가 걸러지게 한다.
        if (normalized.Length > 500 || !normalized.StartsWith(prefix, StringComparison.Ordinal))
        {
            throw Error("OPEN 채팅 프로필 이미지 Object Key가 유효하지 않습니다.", "PROFILE_IMAGE_OBJECT_KEY_INVALID");
        }
        return normalized;
    }

    /// <summary>문자 집합 크기를 전달받는 난수 선택기로 다섯 글자의 코드 후보를 만든다. 저장 여부와 중복은 호출자가 확인한다.</summary>
    public static string CreateMemberCodeCandidate(Func<int, int> nextIndex)
    {
        return "OC-" + new string(Enumerable.Range(0, 5)
            .Select(_ => MemberCodeAlphabet[nextIndex(MemberCodeAlphabet.Length)]).ToArray());
    }

    /// <summary>공개방 검색어를 정리한다. 비어 있으면 null이며 기존 UTF-16 길이 한도를 넘으면 업무 오류로 처리한다.</summary>
    public static string? NormalizeKeyword(string? keyword)
    {
        if (ChatMessageText.IsBlank(keyword))
        {
            return null;
        }

        var normalized = ChatMessageText.Trim(keyword!);
        if (normalized.Length > 100)
        {
            throw Error("OPEN 채팅 검색어는 100자 이하여야 합니다.", "KEYWORD_TOO_LONG");
        }
        return normalized;
    }

    /// <summary>차단, 종료, 가입, 정원 초과의 우선순위로 가입 제한 사유를 반환한다.</summary>
    public static string JoinBlockedReason(bool banned, bool closed, bool joined, long memberCount, int maximum)
    {
        return banned ? "BANNED"
            : closed ? "ROOM_CLOSED"
            : joined ? "ALREADY_JOINED"
            : memberCount >= maximum ? "ROOM_FULL"
            : "NONE";
    }

    public static OpenRoomException Error(string message, string suffix)
    {
        return new(message, "OPEN_CHAT_" + suffix);
    }

    // 이미 사용 중인 빈 값과 길이 오류의 접미사를 유지한다. UTF-16 길이는 공백을 제거한 뒤에 확인한다.
    private static string Required(string? value, int maximum, string label, string code)
    {
        if (ChatMessageText.IsBlank(value))
        {
            throw Error(label + "은 필수입니다.", code + "_REQUIRED");
        }

        var normalized = ChatMessageText.Trim(value!);
        if (normalized.Length > maximum)
        {
            throw Error($"{label}은 {maximum}자 이하여야 합니다.", code + "_TOO_LONG");
        }
        return normalized;
    }
}
