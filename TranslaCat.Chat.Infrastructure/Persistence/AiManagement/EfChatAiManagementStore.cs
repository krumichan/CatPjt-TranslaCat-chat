using TranslaCat.Chat.Infrastructure.Safety;
using TranslaCat.Chat.Application.Safety;
using System.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using TranslaCat.Chat.Application.AiManagement;
using TranslaCat.Chat.Application.OpenMembership;
using TranslaCat.Chat.Application.Rooms;
using TranslaCat.Chat.Infrastructure.Persistence.Entities;

namespace TranslaCat.Chat.Infrastructure.Persistence.AiManagement;

public sealed partial class EfChatAiManagementStore(
    IDbContextFactory<ChatDbContext> contexts,
    IOpenMembershipDelivery events,
    ILogger<EfChatAiManagementStore> logger,
    IChatRoomAccountReader? accounts = null,
    IChatAiProfileStorage? storage = null, IChatContentPolicy? policy = null) : IChatAiManagementStore
{
    /// <summary>
    /// 관리자가 접근할 수 있는 방의 활성 AI 멤버를 가입 순으로 반환한다. 전역 설정 값이 없으면 초기화할 수 있다.
    /// </summary>
    public Task<ChatAiMemberList> ListAsync(long userId, long roomId, DateTime now, CancellationToken token)
    {
        return ExecuteAsync(userId, async (db, intents) =>
        {
            await AccessAsync(db, userId, roomId, manage: true, write: false, token);
            var rows = await db.ChatRoomAiMembers.Where(row => row.ChatRoomId == roomId && row.Active && row.DeletedAt == null)
                .OrderBy(row => row.JoinedAt).ToListAsync(token);
            var settings = await EfChatAiSystemSettings.GetOrCreateWithinAsync(db, now, await AuditAsync(userId, token), token);

            // 접근과 전체 목록을 확보한 뒤 각 멤버의 표시 정보를 조립해 같은 조회 결과를 반환한다.
            var views = new List<ChatAiMember>();
            foreach (var row in rows)
            {
                views.Add(await MapAsync(db, row, token));
            }

            return new ChatAiMemberList(roomId, rows.Count, settings.MaxAiMembersPerRoom, views);
        }, token);
    }

    /// <summary>
    /// 방의 활성 AI 멤버를 찾는다. 일반 회원이 사용할 안전 프로필 경로는 활성 에이전트만 조회할 수 있다.
    /// 응답에 공개할 필드 선택은 호출자의 매핑 단계에서 적용한다.
    /// </summary>
    public Task<ChatAiMember> GetAsync(long userId, long roomId, long memberId, bool safeProfile, CancellationToken token)
    {
        return ExecuteAsync(userId, async (db, intents) =>
        {
            await AccessAsync(db, userId, roomId, manage: !safeProfile, write: false, token);
            var member = await MemberAsync(db, roomId, memberId, token);

            // 방의 활성 멤버를 확인한 뒤 연결된 에이전트도 활성일 때만 안전 프로필 경로에서 조회한다.
            if (safeProfile
                && !await db.ChatAiAgents.AnyAsync(agent => agent.Id == member.AiAgentId && agent.Active && agent.DeletedAt == null, token))
            {
                throw MemberNotFound();
            }

            return await MapAsync(db, member, token);
        }, token);
    }

    /// <summary>
    /// 방 관리 요청을 검사해 활성 멤버 한도 내에서 에이전트와 방 멤버를 등록한다.
    /// 저장을 확정한 뒤 방의 멤버 변경을 알린다. 요청 누락이나 권한·인원 제한 위반은 업무 오류로 반환한다.
    /// </summary>
    public Task<ChatAiMember> CreateAsync(long userId, long roomId, ChatAiProfileInput? profile, DateTime now, CancellationToken token)
    {
        return ExecuteAsync(userId, async (db, intents) =>
        {
            if (profile is null)
            {
                throw Error("AI 멤버 생성 요청은 필수입니다.", "REQUEST_REQUIRED");
            }

            await AccessAsync(db, userId, roomId, manage: true, write: true, token);
            var audit = await AuditAsync(userId, token);
            var settings = await EfChatAiSystemSettings.GetOrCreateWithinAsync(db, now, audit, token);
            if (await db.ChatRoomAiMembers.CountAsync(row => row.ChatRoomId == roomId && row.Active && row.DeletedAt == null, token) >= settings.MaxAiMembersPerRoom)
            {
                throw Error("채팅방 AI 멤버 최대 인원을 초과했습니다.", "MAX_MEMBER_COUNT_EXCEEDED");
            }

            // AI agent와 방 membership/settings를 하나의 transaction에 저장한다.
            var value = ChatAiProfilePolicy.Normalize(profile);
            var agent = new ChatAiAgentEntity { CreatedAt = now, UpdatedAt = now, CreatedBy = audit, UpdatedBy = audit };
            Apply(agent, value);
            db.ChatAiAgents.Add(agent);
            await db.SaveChangesAsync(token);

            // 먼저 저장해 받은 에이전트 ID로 방 멤버를 만들고 해당 멤버가 쓸 방 설정도 확보한다.
            var member = new ChatRoomAiMemberEntity
            {
                ChatRoomId = roomId,
                AiAgentId = agent.Id,
                JoinedAt = now,
                CreatedAt = now,
                UpdatedAt = now,
                CreatedBy = audit,
                UpdatedBy = audit
            };
            db.ChatRoomAiMembers.Add(member);
            await RoomSettingAsync(db, roomId, now, audit, token);
            await db.SaveChangesAsync(token);
            intents.Add(new OpenMembersChanged(roomId, now));
            return await MapAsync(db, member, token);
        }, token);
    }

    /// <summary>방의 활성 AI 멤버 프로필을 관리 권한으로 바꾸고 저장된 결과를 반환한다.</summary>
    public Task<ChatAiMember> UpdateAsync(long userId, long roomId, long memberId, ChatAiProfileInput? profile, DateTime now, CancellationToken token)
    {
        return ExecuteAsync(userId, async (db, intents) =>
        {
            if (profile is null)
            {
                throw Error("AI 멤버 수정 요청은 필수입니다.", "REQUEST_REQUIRED");
            }

            await AccessAsync(db, userId, roomId, manage: true, write: true, token);
            var member = await MemberAsync(db, roomId, memberId, token);
            // 방에 속한 멤버인지 확인한 뒤에만 연결된 에이전트를 수정한다.
            var agent = await db.ChatAiAgents.SingleAsync(row => row.Id == member.AiAgentId, token);
            Apply(agent, ChatAiProfilePolicy.Normalize(profile));
            agent.UpdatedAt = now;
            agent.UpdatedBy = await AuditAsync(userId, token);
            await db.SaveChangesAsync(token);
            intents.Add(new OpenMembersChanged(roomId, now));
            return await MapAsync(db, member, token);
        }, token);
    }

    /// <summary>
    /// 방 관리자가 지정한 활성 AI 멤버와 에이전트를 비활성화하고 삭제 시각을 기록한다.
    /// 커밋 뒤 방의 멤버 변경을 알리고 삭제 상태를 포함한 멤버를 반환한다.
    /// </summary>
    public Task<ChatAiMember> DeleteAsync(long userId, long roomId, long memberId, DateTime now, CancellationToken token)
    {
        return ExecuteAsync(userId, async (db, intents) =>
        {
            await AccessAsync(db, userId, roomId, manage: true, write: true, token);
            var member = await MemberAsync(db, roomId, memberId, token);
            var agent = await db.ChatAiAgents.SingleAsync(row => row.Id == member.AiAgentId, token);
            var audit = await AuditAsync(userId, token);

            // 원본처럼 soft-delete한다. 기존 메시지/agent/object 데이터의 물리 삭제는 하지 않는다.
            member.Active = false;
            member.LeftAt = now;
            member.DeletedAt = now;
            member.UpdatedAt = now;
            member.UpdatedBy = audit;
            agent.Active = false;
            agent.DeletedAt = now;
            agent.UpdatedAt = now;
            agent.UpdatedBy = audit;
            await db.SaveChangesAsync(token);
            intents.Add(new OpenMembersChanged(roomId, now));
            return await MapAsync(db, member, token);
        }, token);
    }

    // 작업과 이벤트의 사전 검증을 한 DB 트랜잭션에 묶는다. 저장한 결과는 커밋 뒤 이벤트 전송 실패로 되돌리지 않는다.
    private async Task<T> ExecuteAsync<T>(long userId, Func<ChatDbContext, List<OpenMembershipIntent>, Task<T>> work, CancellationToken token)
    {
        await using var db = await contexts.CreateDbContextAsync(token);
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
        // 활성 계정의 변경을 제한하는 정책이 있을 때 작업 콜백보다 먼저 계정 쓰기 잠금을 확보한다.
        if (policy is not null)
            await ChatAccountWriteGate.AcquireAsync(db, [userId], token);
        var intents = new List<OpenMembershipIntent>();
        var result = await work(db, intents);
        // 저장을 확정하기 전에 이벤트 경로를 확인한다. 실제 외부 전송은 커밋된 결과에서만 시작한다.
        await events.ValidateAvailabilityAsync(intents, token);
        await transaction.CommitAsync(token);

        // 전송 실패는 commit된 설정/멤버를 되돌리지 않는다. 로그에는 persona나 사용자 내용을 남기지 않는다.
        foreach (var intent in intents)
        {
            try
            {
                await events.DeliverAsync(intent, CancellationToken.None);
            }
            catch (Exception exception)
            {
                logger.LogWarning("AI management event failed ({FailureType}).", exception.GetType().Name);
            }
        }

        // 전송 결과에 관계없이 콜백이 계산한 커밋 결과를 반환한다.
        return result;
    }

    // 방 유형, 활성 회원·역할, 공개방 차단을 확인한다. 쓰기 요청에서는 방과 멤버의 잠금을 같은 순서로 보유한다.
    private static async Task AccessAsync(ChatDbContext db, long userId, long roomId, bool manage, bool write, CancellationToken token)
    {
        // OPEN lifecycle과 같은 잠금 순서를 사용해 종료/탈퇴와 AI 관리의 경합을 제한한다.
        if (write)
        {
            await db.OpenChatRooms.FromSqlInterpolated($"SELECT * FROM open_chat_room WHERE chat_room_id = {roomId} FOR UPDATE").ToListAsync(token);
        }

        var room = write
            ? (await db.ChatRooms.FromSqlInterpolated($"SELECT * FROM chat_room WHERE id = {roomId} AND active = 1 AND deleted_at IS NULL FOR UPDATE").ToListAsync(token)).SingleOrDefault()
            : await db.ChatRooms.SingleOrDefaultAsync(row => row.Id == roomId && row.Active && row.DeletedAt == null, token);
        if (room is null)
        {
            throw Error("활성 채팅방을 찾을 수 없습니다.", "ROOM_NOT_FOUND");
        }

        if (room.RoomType is not ("GROUP" or "OPEN"))
        {
            throw Error("AI 멤버는 GROUP 또는 OPEN 채팅방에서만 사용할 수 있습니다.", "ROOM_TYPE_NOT_SUPPORTED");
        }

        // 방이 활성 상태이며 AI 멤버를 지원해야 해당 이용자의 멤버십과 관리 역할을 확인한다.
        var member = write
            ? (await db.ChatRoomMembers.FromSqlInterpolated($"SELECT * FROM chat_room_member WHERE chat_room_id = {roomId} AND user_id = {userId} AND active = 1 AND deleted_at IS NULL FOR UPDATE").ToListAsync(token)).SingleOrDefault()
            : await db.ChatRoomMembers.SingleOrDefaultAsync(row => row.ChatRoomId == roomId && row.UserId == userId && row.Active && row.DeletedAt == null, token);
        if (member is null)
        {
            throw Error(manage && write ? "채팅방 OWNER 또는 ADMIN만 AI 멤버를 관리할 수 있습니다." : "채팅방 멤버가 아니거나 AI 설정 조회 권한이 없습니다.",
                manage && write ? "ROOM_MANAGEMENT_ACCESS_DENIED" : "ROOM_MEMBER_ACCESS_DENIED");
        }

        if (manage && member.Role is not ("OWNER" or "ADMIN"))
        {
            throw Error("채팅방 OWNER 또는 ADMIN만 AI 멤버를 관리할 수 있습니다.", "ROOM_MANAGEMENT_ACCESS_DENIED");
        }

        // 차단은 모든 접근에 적용한다. 종료방의 기록 조회는 보존하되 AI 관리 변경은 거절한다.
        if (room.RoomType == "OPEN")
        {
            if (await db.OpenChatBans.AnyAsync(row => row.ChatRoomId == roomId && row.TargetUserId == userId && row.ReleasedAt == null, token))
            {
                throw new ChatAiManagementException("차단된 OPEN 채팅방에는 접근할 수 없습니다.", "OPEN_CHAT_BANNED");
            }

            if (write && manage && await db.OpenChatRooms.AnyAsync(row => row.ChatRoomId == roomId && row.Status == "CLOSED", token))
            {
                throw new ChatAiManagementException("종료된 OPEN 채팅방에서는 해당 작업을 수행할 수 없습니다.", "OPEN_CHAT_ROOM_CLOSED");
            }
        }
    }

    // 해당 방의 활성 멤버만 조회해 다른 방의 ID나 삭제된 멤버가 노출되지 않게 한다.
    private static async Task<ChatRoomAiMemberEntity> MemberAsync(ChatDbContext db, long roomId, long memberId, CancellationToken token)
    {
        return await db.ChatRoomAiMembers.SingleOrDefaultAsync(row => row.Id == memberId && row.ChatRoomId == roomId && row.Active && row.DeletedAt == null, token)
        ?? throw MemberNotFound();
    }

    // 멤버에 연결된 에이전트를 읽고 이미지 키를 표시 URL로 바꾼다. 공개 필드의 선택은 호출자가 수행한다.
    private async Task<ChatAiMember> MapAsync(ChatDbContext db, ChatRoomAiMemberEntity member, CancellationToken token)
    {
        var agent = await db.ChatAiAgents.SingleAsync(row => row.Id == member.AiAgentId, token);
        return new(member.Id, agent.Id, member.ChatRoomId, agent.Nickname, await UrlAsync(agent.ProfileImageObjectKey, token),
            await UrlAsync(agent.ProfileBackgroundImageObjectKey, token), agent.Bio, agent.OriginalLanguageCode, agent.PersonaPrompt,
            member.Active, member.JoinedAt, member.CreatedAt, member.UpdatedAt);
    }

    // 저장된 키가 없는 이미지는 null이며, 키가 있는데 URL 변환기가 없으면 서비스의 일시 오류로 처리한다.
    private Task<string?> UrlAsync(string? key, CancellationToken token)
    {
        return string.IsNullOrWhiteSpace(key) ? Task.FromResult<string?>(null)
        : (storage ?? throw new ChatAiManagementUnavailableException()).ResolveUrlAsync(key, token);
    }

    // 사용자 조회 포트에서 DB에 넣을 감사 식별자를 받는다. 조회 서비스 또는 크기 계약을 만족하지 못하면 저장 오류로 전달한다.
    private async Task<string> AuditAsync(long userId, CancellationToken token)
    {
        var audit = await (accounts ?? throw new ChatAiManagementUnavailableException()).GetAuditIdentityAsync(userId, token);
        return audit is { Length: <= 50 } ? audit : throw new ChatAiManagementUnavailableException();
    }

    private static void Apply(ChatAiAgentEntity agent, ChatAiProfile value)
    {
        agent.Nickname = value.Nickname;
        agent.Bio = value.Bio;
        agent.OriginalLanguageCode = value.OriginalLanguageCode;
        agent.PersonaPrompt = value.PersonaPrompt;
    }

    private static ChatAiManagementException Error(string message, string code)
    {
        return ChatAiProfilePolicy.Error(message, code);
    }

    private static ChatAiManagementException MemberNotFound()
    {
        return Error("활성 AI 멤버를 찾을 수 없습니다.", "MEMBER_NOT_FOUND");
    }
}
