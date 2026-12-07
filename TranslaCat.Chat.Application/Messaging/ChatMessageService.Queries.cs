namespace TranslaCat.Chat.Application.Messaging;

public sealed partial class ChatMessageService
{
    /// <summary>
    /// 현재 열람할 수 있는 채팅방의 이전 메시지를 최대 100개 조회해 오름차순으로 반환한다.
    /// 커서를 생략하면 최신 페이지부터 시작한다. 다음 이전 페이지가 있으면 반환한 가장 오래된 ID를 커서로 제공한다.
    /// </summary>
    /// <param name="cursorId">있으면 이 ID보다 이전 메시지만 조회하는 숫자 경계.</param>
    /// <param name="cancellationToken">멤버십 조회, 메시지 조회와 응답 변환을 중단하는 토큰.</param>
    public Task<ChatMessagePage> GetMessagesAsync(
        long userId, long roomId, long? cursorId = null, CancellationToken cancellationToken = default)
    {
        if (cursorId is <= 0)
        {
            throw new ChatMessageException("cursorId는 1 이상이어야 합니다.");
        }

        return transaction.ExecuteAsync(async (session, token) =>
        {
            // 보이는 범위는 현재 멤버십에 의해 결정되므로 방 조회 세션에서 먼저 권한을 확인한다.
            var member = await session.GetMemberAsync(userId, roomId, false, token);

            // 이전 방향 cursor는 원본처럼 숫자 경계다. cursor 행 존재 검사는 추가하지 않는다.
            var fetched = await session.FetchAsync(member, cursorId, false, 101, token);

            // 조회한 여분 한 건으로 더 있는지 판단한 뒤 사용자에게 실제 반환할 행만 시간 순으로 뒤집는다.
            bool hasNext = fetched.Count > 100;
            var page = fetched.Take(100).Reverse().ToArray();
            var messages = await session.PresentAsync(member, page, token);
            return new ChatMessagePage(messages, hasNext && page.Length > 0 ? page[0].Id : null, hasNext);
        }, cancellationToken);
    }

    /// <summary>
    /// 현재 사용자가 열람할 수 있는 기준 메시지보다 이후의 메시지를 가까운 순서로 조회한다.
    /// 크기는 기본 100, 허용 범위는 1~100이다. 다음 페이지의 커서는 마지막으로 반환한 메시지 ID다.
    /// </summary>
    /// <exception cref="ChatMessageException">기준 ID·요청 크기가 잘못됐거나 기준 메시지를 읽을 수 없는 경우.</exception>
    public Task<ChatMessagePage> GetMessagesAfterAsync(
        long userId, long roomId, long? cursorId, int? size = null, CancellationToken cancellationToken = default)
    {
        long cursor = RequiredCursor(cursorId, "cursorId");
        int pageSize = size ?? 100;
        if (pageSize is <= 0 or > 100)
        {
            throw new ChatMessageException("size는 1 이상 100 이하여야 합니다.", "CHAT_MESSAGE_FORWARD_SIZE_INVALID");
        }

        return transaction.ExecuteAsync(async (session, token) =>
        {
            var member = await session.GetMemberAsync(userId, roomId, false, token);
            // 멤버십을 확인한 뒤 현재 이용자에게 보이는 커서만 기준으로 받아 읽을 수 없는 메시지의 존재를 노출하지 않는다.
            await RequireAccessibleAsync(session, member, cursor,
                "이후 메시지 조회 기준점을 찾을 수 없거나 접근할 수 없습니다.",
                "CHAT_MESSAGE_FORWARD_CURSOR_NOT_ACCESSIBLE", token);

            // 이후 방향은 가장 가까운 메시지부터 조회하고 마지막 반환 ID로 이어 간다.
            var fetched = await session.FetchAsync(member, cursor, true, pageSize + 1, token);

            // 표시하는 페이지와 다음 페이지 유무를 분리해 여분으로 읽은 ID를 커서로 사용하지 않는다.
            bool hasNext = fetched.Count > pageSize;
            var page = fetched.Take(pageSize).ToArray();
            var messages = await session.PresentAsync(member, page, token);
            return new ChatMessagePage(messages, hasNext && page.Length > 0 ? page[^1].Id : null, hasNext);
        }, cancellationToken);
    }

    /// <summary>
    /// 사용자가 열람할 수 있는 기준 메시지를 중심으로 이전·이후의 인접한 메시지를 오름차순으로 반환한다.
    /// 기본 크기는 이전 5·이후 30이며 방향별 0~100개다. 크기가 0이면 그 방향의 존재 여부를 조회하고, 이어 볼 수 있으면 기준 ID를 커서로 사용한다.
    /// </summary>
    /// <exception cref="ChatMessageException">기준 ID나 범위가 잘못됐거나 기준 메시지를 열람할 수 없는 경우.</exception>
    public Task<ChatMessageAnchorPage> GetMessagesAroundAnchorAsync(
        long userId, long roomId, long? anchorMessageId, int? beforeSize = null,
        int? afterSize = null, CancellationToken cancellationToken = default)
    {
        long anchorId = RequiredCursor(anchorMessageId, "anchorMessageId");
        int before = AnchorSize(beforeSize, 5, "beforeSize");
        int after = AnchorSize(afterSize, 30, "afterSize");

        return transaction.ExecuteAsync(async (session, token) =>
        {
            var member = await session.GetMemberAsync(userId, roomId, false, token);
            // 양방향 조회 전에 기준 행이 현재 멤버십의 가시 범위에 들어오는지 확인한다.
            var anchor = await RequireAccessibleAsync(session, member, anchorId,
                "Anchor 메시지를 찾을 수 없거나 접근할 수 없습니다.",
                "CHAT_MESSAGE_ANCHOR_NOT_ACCESSIBLE", token);

            // 0개 요청도 한 행을 더 조회하여 해당 방향에 이어 볼 메시지가 있는지 판단한다.
            var previousFetched = await session.FetchAsync(member, anchorId, false, before + 1, token);
            var nextFetched = await session.FetchAsync(member, anchorId, true, after + 1, token);
            bool hasPrevious = previousFetched.Count > before;
            bool hasNext = nextFetched.Count > after;

            // 가까운 이전과 이후 항목만 골라 그 사이에 기준 행을 한 번 넣는다.
            var previous = previousFetched.Take(before).Reverse().ToArray();
            var next = nextFetched.Take(after).ToArray();
            var page = previous.Concat([anchor]).Concat(next).ToArray();
            var messages = await session.PresentAsync(member, page, token);

            // 해당 방향 메시지가 더 있는 경우에만 다음 조회 위치를 제공한다. 0개 조회의 경계는 기준 행 자체다.
            return new ChatMessageAnchorPage(
                messages,
                anchorId,
                hasPrevious ? (previous.Length > 0 ? previous[0].Id : anchorId) : null,
                hasPrevious,
                hasNext ? (next.Length > 0 ? next[^1].Id : anchorId) : null,
                hasNext);
        }, cancellationToken);
    }

    private static long RequiredCursor(long? messageId, string field)
    {
        if (messageId is null or <= 0)
        {
            throw new ChatMessageException($"{field}는 1 이상이어야 합니다.", "CHAT_MESSAGE_CURSOR_INVALID");
        }

        return messageId.Value;
    }

    // 요청에서 생략되면 해당 방향의 기본값을 사용한다. 기준 메시지만 요청할 수 있도록 0을 허용한다.
    private static int AnchorSize(int? requested, int defaultSize, string field)
    {
        int size = requested ?? defaultSize;
        if (size is < 0 or > 100)
        {
            throw new ChatMessageException($"{field}는 0 이상 100 이하여야 합니다.", "CHAT_MESSAGE_ANCHOR_SIZE_INVALID");
        }

        return size;
    }

    private static async Task<ChatStoredMessage> RequireAccessibleAsync(
        IChatMessageSession session, ChatMessageMember member, long id,
        string message, string code, CancellationToken cancellationToken)
    {
        return await session.FindAccessibleAsync(member, id, cancellationToken)
            ?? throw new ChatMessageException(message, code);
    }
}
