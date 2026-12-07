using TranslaCat.Chat.Infrastructure.Safety;
using TranslaCat.Chat.Application.Safety;
using Microsoft.EntityFrameworkCore;
using TranslaCat.Chat.Application.OpenMembership;
using TranslaCat.Chat.Application.OpenRooms;

namespace TranslaCat.Chat.Infrastructure.Persistence.OpenMembership;

public sealed partial class EfOpenMembershipStore
{
    /// <summary>
    /// 열린 방의 현재 소유자가 다른 활성 멤버에게 소유권을 넘기고 저장된 방 상세 결과를 반환한다.
    /// 두 멤버의 역할과 방 소유자를 함께 바꾸며 잘못된 대상은 업무 오류로 반환한다.
    /// </summary>
    public Task<OpenRoomDetail> TransferAsync(long userId, long roomId, long? targetMemberId, DateTime now, CancellationToken token)
    {
        return ExecuteAsync(userId, roomId, async (db, open, intents) =>
        {
            // 역할 변경과 방 ownerId 변경을 하나의 방 잠금/transaction으로 묶는다.
            EnsureOpen(open);
            var current = await ActiveMemberAsync(db, userId, roomId, token);
            EnsureOwner(current);
            if (targetMemberId is null or <= 0)
            {
                throw Error("OWNER 위임 대상 멤버는 필수입니다.", "OWNER_TRANSFER_TARGET_REQUIRED");
            }

            var target = await db.ChatRoomMembers.SingleOrDefaultAsync(row => row.Id == targetMemberId
                            && row.ChatRoomId == roomId && row.Active && row.DeletedAt == null, token);
            if (target is null || target.Id == current.Id)
            {
                throw Error(target is null ? "OWNER 위임 대상 멤버를 찾을 수 없습니다." : "자기 자신에게 OWNER를 위임할 수 없습니다.", "OWNER_TRANSFER_TARGET_INVALID");
            }

            if (policy is not null)
                ChatAccountWriteGate.RequireHeld(db, target.UserId);

            // 대상 계정이 쓰기 가능한지 먼저 확인한 뒤 기존 역할과 새 역할을 같은 트랜잭션에서 바꾼다.
            var audit = await AuditAsync(userId, token);
            var room = await db.ChatRooms.SingleAsync(row => row.Id == roomId, token);
            current.Role = "MEMBER";
            target.Role = "OWNER";
            Touch(current, now, audit);
            Touch(target, now, audit);
            room.OwnerId = target.UserId;
            room.UpdatedAt = now;
            room.UpdatedBy = audit;
            await db.SaveChangesAsync(token);

            // 저장한 역할을 기존 소유자, 새 소유자의 순서로 등록한다. 커밋 후 전송은 실행기가 담당한다.
            intents.Add(new OpenMemberRoleChanged(roomId, current.Id, current.UserId, current.Role, userId, room.Name, audit, now));
            intents.Add(new OpenMemberRoleChanged(roomId, target.Id, target.UserId, target.Role, userId, room.Name, audit, now));
            return await rooms.GetDetailWithinAsync(db, userId, roomId, token);
        }, token);
    }

    /// <summary>
    /// 활성 소유자가 방을 종료한 뒤 방 상세 결과를 반환한다. 이미 종료했다면 이전 종료 시각과 이벤트를 유지한다.
    /// </summary>
    public Task<OpenRoomDetail> CloseAsync(long userId, long roomId, DateTime now, CancellationToken token)
    {
        return ExecuteAsync(userId, roomId, async (db, open, intents) =>
        {
            var owner = await ActiveMemberAsync(db, userId, roomId, token);
            EnsureOwner(owner);
            if (open.Status != "CLOSED")
            {
                // 이미 종료된 방은 시각/이벤트를 갱신하지 않는다. 멤버십과 기존 데이터도 보존한다.
                var audit = await AuditAsync(userId, token);
                open.Status = "CLOSED";
                open.ClosedAt = now;
                open.UpdatedAt = now;
                open.UpdatedBy = audit;
                var room = await db.ChatRooms.SingleAsync(row => row.Id == roomId, token);
                // 종료 당시 활성 멤버를 확인해 소유자를 뺀 수신 목록을 확정한 뒤 종료 정보를 저장한다.
                var recipients = await db.ChatRoomMembers.Where(row => row.ChatRoomId == roomId
                    && row.Active && row.DeletedAt == null && row.UserId != userId).Select(row => row.UserId).ToListAsync(token);
                await db.SaveChangesAsync(token);
                intents.Add(new OpenRoomClosed(roomId, now, userId, room.Name, recipients, audit, now));
            }
            return await rooms.GetDetailWithinAsync(db, userId, roomId, token);
        }, token);
    }
}
