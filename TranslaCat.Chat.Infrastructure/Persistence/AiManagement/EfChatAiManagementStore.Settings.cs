using Microsoft.EntityFrameworkCore;
using TranslaCat.Chat.Application.AiManagement;
using TranslaCat.Chat.Application.OpenMembership;
using TranslaCat.Chat.Infrastructure.Persistence.Entities;

namespace TranslaCat.Chat.Infrastructure.Persistence.AiManagement;

public sealed partial class EfChatAiManagementStore
{
    /// <summary>
    /// 현재 사용자가 접근할 수 있는 채팅방의 AI 설정을 읽고, 변경 요청이 있으면 관리 권한 아래에 저장한다.
    /// 기본 설정이 없다면 조회에서도 이를 만든다. 공개 설정이 달라지면 트랜잭션의 회원 목록 변경 의도를 추가한다.
    /// </summary>
    public Task<ChatAiRoomSettings> RoomSettingsAsync(
        long userId, long roomId, ChatAiRoomPatch? patch, DateTime now, CancellationToken token)
    {
        return ExecuteAsync(userId, async (db, intents) =>
        {
            // 조회도 원본처럼 기본 설정을 저장한다. 동시 최초 생성은 동일 방 잠금으로 직렬화한다.
            await AccessAsync(db, userId, roomId, manage: patch is not null, write: true, token);
            var audit = await AuditAsync(userId, token);
            var setting = await RoomSettingAsync(db, roomId, now, audit, token);
            var previous = setting.DisclosureType;

            // 접근 권한과 현재 설정을 확인한 뒤 전달받은 항목만 바꾼다.
            if (patch is not null)
            {
                if (patch.DisclosureType is not (null or "PUBLIC" or "PRIVATE")
                    || patch.MentionPermission is not (null or "ALL_MEMBERS" or "OWNER_ADMIN_ONLY"))
                {
                    throw Error("채팅방 AI 설정 요청이 올바르지 않습니다.", "SETTING_INVALID");
                }

                setting.DisclosureType = patch.DisclosureType ?? setting.DisclosureType;
                setting.MentionPermission = patch.MentionPermission ?? setting.MentionPermission;
                setting.ConversationEnabled = patch.ConversationEnabled ?? setting.ConversationEnabled;
                setting.RevivalEnabled = patch.RevivalEnabled ?? setting.RevivalEnabled;
                setting.UpdatedAt = now;
                setting.UpdatedBy = audit;
            }

            // 현재 세션에 저장한 뒤 공개 상태 변경만 이벤트 의도로 등록한다. 게시 시점은 트랜잭션 실행기가 결정한다.
            await db.SaveChangesAsync(token);
            if (previous != setting.DisclosureType)
            {
                intents.Add(new OpenMembersChanged(roomId, now));
            }

            // 응답의 인원 수를 최신 설정과 활성 구성원 목록에서 같은 세션으로 계산한다.
            var system = await EfChatAiSystemSettings.GetOrCreateWithinAsync(db, now, audit, token);
            int count = await db.ChatRoomAiMembers.CountAsync(row => row.ChatRoomId == roomId && row.Active && row.DeletedAt == null, token);
            return new ChatAiRoomSettings(roomId, count > 0, count, system.MaxAiMembersPerRoom,
                setting.DisclosureType, setting.MentionPermission, setting.ConversationEnabled, setting.RevivalEnabled);
        }, token);
    }

    /// <summary>
    /// 전역 AI 설정 행을 읽거나 초기화한다. 변경 요청은 변경용 조회와 정책 병합을 거쳐 저장한 값을 반환한다.
    /// 호출자가 서비스 입구에서 관리 권한을 확인해야 한다.
    /// </summary>
    public Task<ChatAiSystemSettings> SystemSettingsAsync(
        long userId, ChatAiSystemPatch? patch, DateTime now, CancellationToken token)
    {
        return ExecuteAsync(userId, async (db, intents) =>
        {
            var audit = await AuditAsync(userId, token);
            var entity = await EfChatAiSystemSettings.GetOrCreateWithinAsync(db, now, audit, token, forUpdate: patch is not null);
            var value = EfChatAiSystemSettings.Map(entity);
            if (patch is not null)
            {
                // 현재값과 요청값을 정책에서 합친 뒤 유효한 값만 영속 행에 옮긴다.
                value = ChatAiSystemPolicy.Merge(value, patch);
                EfChatAiSystemSettings.Apply(entity, value);
                entity.UpdatedAt = now;
                entity.UpdatedBy = audit;
                await db.SaveChangesAsync(token);
            }
            return value;
        }, token);
    }

    // 호출자가 방 쓰기 잠금을 확보한 세션에서 기존 행을 조회한다. 없으면 새 기본값을 만들어 저장한다.
    private static async Task<ChatRoomAiSettingEntity> RoomSettingAsync(
        ChatDbContext db, long roomId, DateTime now, string audit, CancellationToken token)
    {
        var setting = await db.ChatRoomAiSettings.SingleOrDefaultAsync(row => row.ChatRoomId == roomId, token);
        if (setting is not null)
        {
            return setting;
        }

        setting = new ChatRoomAiSettingEntity
        {
            ChatRoomId = roomId,
            DisclosureType = "PUBLIC",
            MentionPermission = "ALL_MEMBERS",
            ConversationEnabled = true,
            RevivalEnabled = true,
            CreatedAt = now,
            UpdatedAt = now,
            CreatedBy = audit,
            UpdatedBy = audit
        };
        db.ChatRoomAiSettings.Add(setting);
        await db.SaveChangesAsync(token);
        return setting;
    }
}
