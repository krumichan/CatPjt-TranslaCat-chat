using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using TranslaCat.Chat.Infrastructure.Persistence.Entities;

namespace TranslaCat.Chat.Infrastructure.Persistence.Configurations;

internal sealed class ChatRoomMemberConfiguration : IEntityTypeConfiguration<ChatRoomMemberEntity>
{
    /// <summary>방당 사용자 한 명의 멤버 행, 읽음과 가입 시각 정밀도, 활성 멤버 조회를 설정한다.</summary>
    public void Configure(EntityTypeBuilder<ChatRoomMemberEntity> builder)
    {
        builder.ToTable("chat_room_member");
        builder.HasKey(entity => entity.Id);

        // 기존 저장 형식과 nullable/길이를 명시해 provider 기본값에 맡기지 않는다.
        builder.Property(entity => entity.Id)
            .HasColumnName("id")
            .HasColumnType("bigint")
            .ValueGeneratedOnAdd();

        builder.Property(entity => entity.ChatRoomId)
            .HasColumnName("chat_room_id")
            .HasColumnType("bigint");

        builder.Property(entity => entity.UserId)
            .HasColumnName("user_id")
            .HasColumnType("bigint");

        builder.Property(entity => entity.Role)
            .HasColumnName("role")
            .HasMaxLength(30)
            .HasColumnType("enum('ADMIN','MEMBER','OWNER')")
            .IsRequired(true);

        builder.Property(entity => entity.OriginalLanguageCode)
            .HasColumnName("original_language_code")
            .HasMaxLength(10)
            .HasColumnType("varchar(10)")
            .IsRequired(false);

        builder.Property(entity => entity.TranslationLanguageCode)
            .HasColumnName("translation_language_code")
            .HasMaxLength(10)
            .HasColumnType("varchar(10)")
            .IsRequired(false);

        builder.Property(entity => entity.ShowOriginal)
            .HasColumnName("show_original")
            .HasColumnType("bit(1)");

        builder.Property(entity => entity.ShowTranslation)
            .HasColumnName("show_translation")
            .HasColumnType("bit(1)");

        builder.Property(entity => entity.Active)
            .HasColumnName("active")
            .HasColumnType("bit(1)");

        builder.Property(entity => entity.NotificationMuted)
            .HasColumnName("notification_muted")
            .HasColumnType("bit(1)")
            .HasDefaultValue(false);

        builder.Property(entity => entity.NotificationEnabledSinceUtc)
            .HasColumnName("notification_enabled_since_utc")
            .HasColumnType("datetime(6)");

        builder.Property(entity => entity.JoinedAt)
            .HasColumnName("joined_at")
            .HasColumnType("datetime(6)");

        builder.Property(entity => entity.LastReadMessageId)
            .HasColumnName("last_read_message_id")
            .HasColumnType("bigint");

        builder.Property(entity => entity.LastReadAt)
            .HasColumnName("last_read_at")
            .HasColumnType("datetime(6)");

        builder.Property(entity => entity.LeftAt)
            .HasColumnName("left_at")
            .HasColumnType("datetime(6)");

        builder.Property(entity => entity.DeletedAt)
            .HasColumnName("deleted_at")
            .HasColumnType("datetime(6)");

        ChatAuditConfiguration.Configure(builder, true);

        // 원본의 고유성과 조회 인덱스를 보존하며 필터를 임의로 추가하지 않는다.
        builder.HasIndex(entity => new { entity.ChatRoomId, entity.UserId }, "uk_chat_room_member_room_user")
            .HasDatabaseName("uk_chat_room_member_room_user")
            .IsUnique();

        builder.HasIndex(entity => new { entity.UserId, entity.Active }, "idx_chat_room_member_user_active")
            .HasDatabaseName("idx_chat_room_member_user_active");

        builder.HasIndex(entity => new { entity.ChatRoomId, entity.Active }, "idx_chat_room_member_room_active")
            .HasDatabaseName("idx_chat_room_member_room_active");

        // CHAT 내부 관계만 FK로 연결한다. BE 사용자 식별자는 외부 참조 값이다.
        builder.HasOne<ChatRoomEntity>()
            .WithMany()
            .HasForeignKey(entity => entity.ChatRoomId)
            .OnDelete(DeleteBehavior.Restrict);
    }
}
