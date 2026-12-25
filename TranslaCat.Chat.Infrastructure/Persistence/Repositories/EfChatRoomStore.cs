using System.Data;
using Microsoft.EntityFrameworkCore;
using TranslaCat.Chat.Application.Language;
using TranslaCat.Chat.Application.Presence;
using TranslaCat.Chat.Application.Rooms;
using TranslaCat.Chat.Application.Safety;
using TranslaCat.Chat.Infrastructure.Safety;
using TranslaCat.Chat.Infrastructure.Persistence.Entities;

namespace TranslaCat.Chat.Infrastructure.Persistence.Repositories;

public sealed class EfChatRoomStore(
    IDbContextFactory<ChatDbContext> contexts,
    IChatRoomAccountReader? accounts = null,
    ChatPresenceCoordinator? presence = null, IChatContentPolicy? contentPolicy = null) : IChatRoomStore
{
    private const int PresenceReadBatchSize = 16;

    public async Task<long> CreateOrReuseAsync(long userId, ChatRoomCreateRequest request,
        IReadOnlyList<long?> distinctMembers, DateTime now, CancellationToken cancellationToken)
    {
        var directory = accounts ?? throw new ChatRoomDependencyUnavailableException();
        await directory.EnsureUserExistsAsync(userId, cancellationToken);
        await using var context = await contexts.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        if (contentPolicy is not null)
            await ChatAccountWriteGate.AcquireAsync(context,
            distinctMembers.Where(id => id != null).Select(id => id!.Value).Prepend(userId), cancellationToken);

        // 원본처럼 MANUAL DIRECT만 재사용하며 정확히 활성 회원 두 명인 가장 이른 방을 선택한다.
        // 원본에 없는 pair unique/분산 lock을 주장하지 않는다. 동시 최초 생성의 중복 위험은 별도 gate다.
        if (request.RoomType == "DIRECT")
        {
            var target = distinctMembers.Single();
            var reusable = await context.ChatRooms.Where(room => room.RoomType == "DIRECT" && room.SourceType == "MANUAL"
                    && room.Active && room.DeletedAt == null
                    && context.ChatRoomMembers.Count(member => member.ChatRoomId == room.Id && member.Active && member.DeletedAt == null) == 2
                    && context.ChatRoomMembers.Any(member => member.ChatRoomId == room.Id && member.UserId == userId && member.Active && member.DeletedAt == null)
                    && context.ChatRoomMembers.Any(member => member.ChatRoomId == room.Id && member.UserId == target && member.Active && member.DeletedAt == null))
                .OrderBy(room => room.Id).Select(room => (long?)room.Id).FirstOrDefaultAsync(cancellationToken);
            if (reusable is long existing)
            {
                await transaction.CommitAsync(cancellationToken);
                return existing;
            }
        }

        foreach (var memberId in distinctMembers)
        {
            await directory.EnsureUserExistsAsync(memberId, cancellationToken);
        }
        var auditor = await directory.GetAuditIdentityAsync(userId, cancellationToken);
        if (auditor.Length > 50)
        {
            throw new ChatRoomDependencyUnavailableException();
        }

        // 방과 모든 membership을 한 transaction에서 저장한다. 계정이나 인증 테이블은 생성하지 않는다.
        var roomEntity = new ChatRoomEntity
        {
            RoomType = request.RoomType!,
            SourceType = "MANUAL",
            OwnerId = userId,
            Name = request.RoomType == "DIRECT" ? null : request.Name,
            Description = request.RoomType == "DIRECT" ? null : request.Description,
            CreatedAt = now,
            UpdatedAt = now,
            CreatedBy = auditor,
            UpdatedBy = auditor
        };
        context.ChatRooms.Add(roomEntity);
        await context.SaveChangesAsync(cancellationToken);
        foreach (var memberId in new long?[] { userId }.Concat(distinctMembers))
        {
            if (memberId is null)
            {
                throw new ChatRoomException("사용자를 찾을 수 없습니다.");
            }

            var setting = await context.UserChatLanguageSettings.AsNoTracking()
                .SingleOrDefaultAsync(value => value.UserId == memberId.Value, cancellationToken);
            context.ChatRoomMembers.Add(new ChatRoomMemberEntity
            {
                ChatRoomId = roomEntity.Id,
                UserId = memberId.Value,
                Role = memberId == userId ? "OWNER" : "MEMBER",
                JoinedAt = now,
                OriginalLanguageCode = setting?.OriginalLanguageCode ?? ChatLanguageService.SystemDefault.OriginalLanguageCode,
                TranslationLanguageCode = setting?.TranslationLanguageCode ?? ChatLanguageService.SystemDefault.TranslationLanguageCode,
                ShowOriginal = setting?.ShowOriginal ?? true,
                ShowTranslation = setting?.ShowTranslation ?? true,
                CreatedAt = now,
                UpdatedAt = now,
                CreatedBy = auditor,
                UpdatedBy = auditor
            });
        }
        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return roomEntity.Id;
    }

    public async Task<ChatRoomView> GetAsync(long userId, long roomId, CancellationToken cancellationToken)
    {
        ChatRoomEntity room;
        List<ChatRoomMemberEntity> members;
        ChatRoomView snapshot;

        // 접근권과 언어 설정을 같은 DB snapshot에서 확인하고 원격 조회 전에 transaction을 닫는다.
        await using (var context = await contexts.CreateDbContextAsync(cancellationToken))
        await using (var transaction = await context.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken))
        {
            var member = await context.ChatRoomMembers.AsNoTracking().SingleOrDefaultAsync(value => value.ChatRoomId == roomId
                && value.UserId == userId && value.Active && value.DeletedAt == null, cancellationToken)
                ?? throw new ChatRoomException("채팅방에 접근할 권한이 없습니다.");
            room = await context.ChatRooms.AsNoTracking().SingleAsync(value => value.Id == roomId, cancellationToken);
            if (!room.Active || room.DeletedAt is not null)
            {
                throw new ChatRoomException("채팅방을 찾을 수 없습니다.");
            }

            members = await ActiveMembers(context, roomId).ToListAsync(cancellationToken);
            var defaults = await context.UserChatLanguageSettings.AsNoTracking()
                .SingleOrDefaultAsync(value => value.UserId == userId, cancellationToken);
            var fallback = defaults is null
                ? new ChatLanguageResult(ChatLanguageService.SystemDefault, false, "SYSTEM")
                : new ChatLanguageResult(new(defaults.OriginalLanguageCode, defaults.TranslationLanguageCode,
                    defaults.ShowOriginal, defaults.ShowTranslation), false, "DEFAULT");
            var language = ChatLanguageService.ResolveRoom(new(member.Id, member.OriginalLanguageCode,
                member.TranslationLanguageCode, member.ShowOriginal, member.ShowTranslation), fallback);
            snapshot = new(room.Id, room.RoomType, room.SourceType, room.Name, room.Description,
                room.RoomType == "OPEN" ? null : room.OwnerId, members.Count, room.Active,
                language.Values.OriginalLanguageCode, language.Values.TranslationLanguageCode,
                language.RoomLanguageSettingApplied, room.CreatedAt, room.UpdatedAt, member.Role, null);

            await transaction.CommitAsync(cancellationToken);
        }

        // 원격 Core·Presence 지연은 DB transaction과 connection을 보유하지 않는다.
        var partner = await PartnerAsync(room, userId, members, cancellationToken);
        return snapshot with { DirectPartner = partner };
    }

    public async Task<IReadOnlyList<ChatRoomListItem>> ListAsync(long userId, CancellationToken cancellationToken)
    {
        long[] blocked = contentPolicy is null ? [] : (await contentPolicy.BlockedSendersAsync(userId, cancellationToken)).ToArray();
        List<ChatRoomEntity> rooms;
        Dictionary<long, List<long>> membersByRoom;
        Dictionary<long, long> unreadByRoom;

        // 방, 활성 회원과 미읽음 집계를 한 DB snapshot에서 각각 집합 조회한다.
        await using (var context = await contexts.CreateDbContextAsync(cancellationToken))
        await using (var transaction = await context.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken))
        {
            rooms = await context.ChatRooms.AsNoTracking().Where(room => room.Active && room.DeletedAt == null
                    && context.ChatRoomMembers.Any(member => member.ChatRoomId == room.Id && member.UserId == userId && member.Active && member.DeletedAt == null)
                    && (room.RoomType != "OPEN" || context.OpenChatRooms.Any(open => open.ChatRoomId == room.Id && open.Status == "ACTIVE")))
                .OrderByDescending(room => room.UpdatedAt).ToListAsync(cancellationToken);
            var roomIds = rooms.Select(room => room.Id).ToArray();
            if (roomIds.Length == 0)
            {
                await transaction.CommitAsync(cancellationToken);
                return [];
            }

            var members = await context.ChatRoomMembers.AsNoTracking()
                .Where(member => roomIds.Contains(member.ChatRoomId) && member.Active && member.DeletedAt == null)
                .Select(member => new { member.ChatRoomId, member.UserId })
                .ToListAsync(cancellationToken);
            membersByRoom = members.GroupBy(member => member.ChatRoomId)
                .ToDictionary(group => group.Key, group => group.Select(member => member.UserId).ToList());

            var unreadRows = await (
                from message in context.ChatMessages.AsNoTracking()
                join mine in context.ChatRoomMembers.AsNoTracking() on message.ChatRoomId equals mine.ChatRoomId
                where roomIds.Contains(message.ChatRoomId)
                    && mine.UserId == userId && mine.Active && mine.DeletedAt == null
                    && message.Status == "SENT" && message.DeletedAt == null && message.MessageType != "SYSTEM"
                    && message.CreatedAt >= mine.JoinedAt
                    && (message.SenderType == "AI" || (message.SenderType == "USER"
                        && message.SenderUserId.HasValue && message.SenderUserId.Value != userId))
                    && (message.SenderUserId == null || !blocked.Contains(message.SenderUserId.Value))
                    && (mine.LastReadMessageId == null || message.Id > mine.LastReadMessageId)
                group message by message.ChatRoomId into groupByRoom
                select new { RoomId = groupByRoom.Key, Count = groupByRoom.LongCount() })
                .ToListAsync(cancellationToken);
            unreadByRoom = unreadRows.ToDictionary(row => row.RoomId, row => row.Count);

            await transaction.CommitAsync(cancellationToken);
        }

        // Core와 Presence는 DB transaction이 끝난 뒤 중복 상대 ID에 대해서만 조회한다.
        var partnerIdsByRoom = rooms.Where(room => room.RoomType == "DIRECT" && room.SourceType == "FRIEND")
            .Select(room => (room.Id, PartnerId: membersByRoom[room.Id].FirstOrDefault(id => id != userId)))
            .Where(pair => pair.PartnerId > 0)
            .ToDictionary(pair => pair.Id, pair => pair.PartnerId);
        var partnerIds = partnerIdsByRoom.Values.Distinct().ToArray();
        var partners = partnerIds.Length == 0
            ? new Dictionary<long, ChatDirectPartner>()
            : await (accounts ?? throw new ChatRoomDependencyUnavailableException())
                .GetDirectPartnersAsync(partnerIds, cancellationToken);
        var onlineByPartner = new Dictionary<long, bool?>();
        if (presence is null)
        {
            foreach (var partnerId in partnerIds)
            {
                onlineByPartner.Add(partnerId, null);
            }
        }
        else
        {
            // 고유 상대만 제한된 수로 동시에 읽고 Redis 실패는 각 상대의 null로 유지한다.
            foreach (var batch in partnerIds.Chunk(PresenceReadBatchSize))
            {
                var states = await Task.WhenAll(batch.Select(async partnerId =>
                    (PartnerId: partnerId, Online: await presence.ResolveOnlineAsync(partnerId, cancellationToken))));
                foreach (var state in states)
                {
                    onlineByPartner.Add(state.PartnerId, state.Online);
                }
            }
        }

        var result = new List<ChatRoomListItem>(rooms.Count);
        foreach (var room in rooms)
        {
            var members = membersByRoom[room.Id];
            _ = members.Single(id => id == userId);
            ChatDirectPartner? partner = null;
            if (partnerIdsByRoom.TryGetValue(room.Id, out var partnerId))
            {
                if (!partners.TryGetValue(partnerId, out partner))
                {
                    throw new ChatRoomDependencyUnavailableException();
                }

                partner = partner with { Online = onlineByPartner[partnerId] };
            }

            result.Add(new(room.Id, room.RoomType, room.SourceType, room.Name, room.Description,
                room.RoomType == "OPEN" ? null : room.OwnerId, members.Count, unreadByRoom.GetValueOrDefault(room.Id),
                room.CreatedAt, room.UpdatedAt, partner));
        }

        return result.AsReadOnly();
    }

    private static IQueryable<ChatRoomMemberEntity> ActiveMembers(ChatDbContext context, long roomId)
    {
        return context.ChatRoomMembers.AsNoTracking().Where(member => member.ChatRoomId == roomId && member.Active && member.DeletedAt == null);
    }

    private async Task<ChatDirectPartner?> PartnerAsync(ChatRoomEntity room, long userId, List<ChatRoomMemberEntity> members, CancellationToken cancellationToken)
    {
        if (room.RoomType != "DIRECT" || room.SourceType != "FRIEND")
        {
            return null;
        }

        var partner = members.FirstOrDefault(member => member.UserId != userId);
        if (partner is null)
        {
            return null;
        }

        var profile = await (accounts ?? throw new ChatRoomDependencyUnavailableException()).GetDirectPartnerAsync(partner.UserId, cancellationToken);
        var online = presence is null ? null : await presence.ResolveOnlineAsync(partner.UserId, cancellationToken);
        return profile with
        {
            Online = online
        };
    }
}
