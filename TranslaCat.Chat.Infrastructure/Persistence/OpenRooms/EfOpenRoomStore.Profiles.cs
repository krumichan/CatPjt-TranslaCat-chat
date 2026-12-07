using System.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using TranslaCat.Chat.Application.Messaging;
using TranslaCat.Chat.Application.OpenRooms;
using TranslaCat.Chat.Infrastructure.Persistence.Entities;
using TranslaCat.Chat.Infrastructure.Safety;

namespace TranslaCat.Chat.Infrastructure.Persistence.OpenRooms;

public sealed partial class EfOpenRoomStore
{
    /// <summary>활성 회원의 프로필을 조회한다. 대상 ID가 생략되면 본인을 사용하고 온라인 상태는 공개 설정이 허용할 때만 포함한다.</summary>
    public async Task<OpenProfile> GetProfileAsync(long userId, long roomId, long? memberId, CancellationToken cancellationToken)
    {
        await using var context = await contexts.CreateDbContextAsync(cancellationToken);
        var actor = await ActiveMemberAsync(context, userId, roomId, cancellationToken);
        var row = memberId is null
            ? await MyProfileAsync(context, actor.Id, cancellationToken)
            : await Profiles(context).SingleOrDefaultAsync(row => row.Member.Id == memberId
                && row.Member.ChatRoomId == roomId && row.Member.Active && row.Member.DeletedAt == null, cancellationToken)
                ?? throw OpenRoomPolicy.Error("OPEN 채팅 멤버 프로필을 찾을 수 없습니다.", "MEMBER_NOT_FOUND");

        // 선택한 멤버의 접근을 확인한 다음 공개 설정을 읽어 존재 상태를 조회해도 되는지 결정한다.
        var visible = await DisclosureAsync(context, roomId, cancellationToken) != "PRIVATE";
        var online = visible && presence is not null
            ? await presence.ResolveOnlineAsync(row.Member.UserId, cancellationToken) : null;
        return await MapProfileAsync(row, online, cancellationToken);
    }

    /// <summary>
    /// 공개방의 활성 사용자를 가입 순으로 읽고 방에서 사용할 수 있는 AI 표시 정보를 반환한다.
    /// 비공개 설정이면 사용자의 온라인 상태를 조회하지 않는다.
    /// </summary>
    public async Task<OpenMemberList> GetMembersAsync(long userId, long roomId, CancellationToken cancellationToken)
    {
        await using var context = await contexts.CreateDbContextAsync(cancellationToken);
        await ActiveMemberAsync(context, userId, roomId, cancellationToken);
        var rows = await Profiles(context).Where(row => row.Member.ChatRoomId == roomId
            && row.Member.Active && row.Member.DeletedAt == null).OrderBy(row => row.Member.JoinedAt).ToListAsync(cancellationToken);
        var disclosure = await DisclosureAsync(context, roomId, cancellationToken);
        // 모든 회원 ID를 확보하고 공개 정책을 확인한 다음 한 번에 온라인 상태를 조회한다.
        var online = disclosure != "PRIVATE" && presence is not null
            ? await presence.ResolveOnlineByUserIdsAsync(rows.Select(row => row.Member.UserId), cancellationToken)
            : new Dictionary<long, bool>();
        var members = new List<OpenProfile>();
        foreach (var row in rows)
        {
            members.Add(await MapProfileAsync(row, online.TryGetValue(row.Member.UserId, out var value) ? value : null, cancellationToken));
        }

        // PRIVATE도 원본의 안전한 AI 표시 DTO는 반환한다. persona/prompt/전역 user 정보는 노출하지 않는다.
        var aiRows = await (from member in context.ChatRoomAiMembers
                            join agent in context.ChatAiAgents on member.AiAgentId equals agent.Id
                            where member.ChatRoomId == roomId && member.Active && member.DeletedAt == null
                                && agent.Active && agent.DeletedAt == null
                            orderby member.JoinedAt
                            select new
                            {
                                Member = member,
                                Agent = agent
                            }).ToListAsync(cancellationToken);
        var aiMembers = new List<OpenAiDisplayMember>();
        foreach (var row in aiRows)
        {
            aiMembers.Add(new(row.Member.Id, row.Agent.Nickname, await UrlAsync(row.Agent.ProfileImageObjectKey, cancellationToken),
                "MEMBER", row.Member.Active, row.Member.JoinedAt));
        }
        return new(members.AsReadOnly(), aiMembers.AsReadOnly(), aiMembers.Count == 0 ? null : disclosure);
    }

    /// <summary>활성 공개방에서 호출자의 닉네임을 검증해 저장하고 변경 후 프로필을 반환한다.</summary>
    public Task<OpenProfile> UpdateNicknameAsync(long userId, long roomId, string? nickname, DateTime now, CancellationToken cancellationToken)
    {
        return ChangeProfileAsync(userId, roomId, nickname, false, now, cancellationToken);
    }

    /// <summary>현재 회원의 프로필 이미지 참조를 비우고 저장한다. 기존 이미지 객체의 정리는 커밋 이후에 시도한다.</summary>
    public Task<OpenProfile> DeleteImageAsync(long userId, long roomId, DateTime now, CancellationToken cancellationToken)
    {
        return ChangeProfileAsync(userId, roomId, null, true, now, cancellationToken);
    }

    // 닉네임 수정 또는 기존 이미지 참조 제거를 한 트랜잭션에서 수행한다. 저장 후 이벤트와 이미지 정리를 시도한다.
    private async Task<OpenProfile> ChangeProfileAsync(long userId, long roomId, string? nickname,
        bool deleteImage, DateTime now, CancellationToken token)
    {
        await using var context = await contexts.CreateDbContextAsync(token);
        await using var transaction = await context.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
        if (contentPolicy is not null)
            await ChatAccountWriteGate.AcquireAsync(context, [userId], token);

        // 첫 snapshot 조회 전에 방 lock을 얻어 종료/탈퇴 직후의 과거 membership을 읽지 않는다.
        // lock 조회 자체는 오류를 먼저 반환하지 않아 ban→membership→방 상태의 원본 판정 순서를 보존한다.
        var locked = await context.OpenChatRooms.FromSqlInterpolated($"SELECT o.* FROM open_chat_room o JOIN chat_room r ON r.id = o.chat_room_id WHERE o.chat_room_id = {roomId} AND r.active = 1 AND r.deleted_at IS NULL FOR UPDATE")
            .ToListAsync(token);
        var member = await ActiveMemberAsync(context, userId, roomId, token);
        var open = locked.SingleOrDefault() ?? throw OpenRoomPolicy.Error("OPEN 채팅방을 찾을 수 없습니다.", "ROOM_NOT_FOUND");
        if (open.Status == "CLOSED")
        {
            throw OpenRoomPolicy.Error("종료된 OPEN 채팅방에서는 해당 작업을 수행할 수 없습니다.", "ROOM_CLOSED");
        }

        // 권한과 방 상태를 확인한 뒤 자신의 프로필을 읽고 변경 후 필요한 환경 의존성을 확인한다.
        var row = await MyProfileAsync(context, member.Id, token);
        string? normalized = deleteImage ? null : OpenRoomPolicy.NormalizeNickname(nickname);
        if (events?.IsConfigured != true)
        {
            throw new OpenRoomDependencyUnavailableException();
        }

        var auditor = await AuditAsync(userId, token);
        string? oldKey = deleteImage ? row.Profile.ProfileImageObjectKey : null;
        if (!ChatMessageText.IsBlank(oldKey) && storage is null)
        {
            throw new OpenRoomDependencyUnavailableException();
        }
        if (!ChatMessageText.IsBlank(oldKey) && contentPolicy is not null && imageJournal is null)
            throw new OpenRoomDependencyUnavailableException();
        if (!ChatMessageText.IsBlank(oldKey) && imageJournal is not null)
            await imageJournal.TrackExistingAsync(userId, member.Id, oldKey!, token);

        // 이미지라면 이전 객체의 정리 정보를 먼저 보존한다. 이후 프로필 변경과 응답 조립이 성공해야 커밋한다.
        if (deleteImage)
        {
            row.Profile.ProfileImageObjectKey = null;
        }
        else
        {
            row.Profile.Nickname = normalized!;
        }
        row.Profile.UpdatedAt = now;
        row.Profile.UpdatedBy = auditor;
        await context.SaveChangesAsync(token);
        var response = await MapProfileAsync(row, null, token);
        var change = new OpenProfileChanged(roomId, member.Id, row.Profile.MemberCode,
            response.Nickname, response.ProfileImageUrl, member.Role, now);
        await transaction.CommitAsync(token);

        // 기존 object 삭제와 이벤트는 commit 이후에만 실행한다. 실패가 DB rollback을 의미하지 않는다.
        if (!ChatMessageText.IsBlank(oldKey))
        {
            if (imageJournal is not null)
                await ProcessImageJournalAsync(userId);
            else
                try
                {
                    await storage!.DeleteAsync(oldKey!, token);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    logger.LogWarning("OPEN profile image cleanup failed ({FailureType}).", exception.GetType().Name);
                }
        }
        try
        {
            await events.DeliverAsync(change, token);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning("OPEN profile event delivery failed ({FailureType}).", exception.GetType().Name);
        }
        return response;
    }

    // 차단을 먼저 검사하고 OPEN 방의 활성 회원 행만 반환한다. 방 유형 확인은 회원 확인 뒤에 수행한다.
    private static async Task<ChatRoomMemberEntity> ActiveMemberAsync(ChatDbContext context, long userId, long roomId, CancellationToken token)
    {
        if (await context.OpenChatBans.AnyAsync(ban => ban.ChatRoomId == roomId
            && ban.TargetUserId == userId && ban.ReleasedAt == null, token))
        {
            throw OpenRoomPolicy.Error("해당 OPEN 채팅방에서 차단되어 접근할 수 없습니다.", "BANNED");
        }

        var row = await (from member in context.ChatRoomMembers
                         join room in context.ChatRooms on member.ChatRoomId equals room.Id
                         where member.ChatRoomId == roomId && member.UserId == userId && member.Active && member.DeletedAt == null
                         select new
                         {
                             Member = member,
                             room.RoomType
                         }).SingleOrDefaultAsync(token)
            ?? throw OpenRoomPolicy.Error("OPEN 채팅방 멤버가 아니거나 접근 권한이 없습니다.", "MEMBER_ACCESS_DENIED");
        if (row.RoomType != "OPEN")
        {
            throw OpenRoomPolicy.Error("OPEN 채팅방을 찾을 수 없습니다.", "ROOM_NOT_FOUND");
        }
        return row.Member;
    }

    // 앞에서 인증한 회원 ID로 프로필을 확인한다. 등록된 프로필이 없으면 업무 오류를 반환한다.
    private static async Task<ProfileRow> MyProfileAsync(ChatDbContext context, long memberId, CancellationToken token)
    {
        return await Profiles(context).SingleOrDefaultAsync(row => row.Member.Id == memberId, token)
        ?? throw OpenRoomPolicy.Error("OPEN 채팅 프로필을 찾을 수 없습니다.", "PROFILE_NOT_FOUND");
    }
}
