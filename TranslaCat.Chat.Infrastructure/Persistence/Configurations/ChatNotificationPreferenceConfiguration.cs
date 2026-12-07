using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using TranslaCat.Chat.Infrastructure.Persistence.Entities;

namespace TranslaCat.Chat.Infrastructure.Persistence.Configurations;

internal sealed class ChatNotificationPreferenceConfiguration : IEntityTypeConfiguration<ChatNotificationPreferenceEntity>
{
    /// <summary>사용자 ID를 직접 받는 알림 설정과 마이크로초 단위 활성 기준 시각을 저장 모델에 매핑한다.</summary>
    public void Configure(EntityTypeBuilder<ChatNotificationPreferenceEntity> builder)
    {
        builder.ToTable("chat_notification_preference");
        builder.HasKey(row => row.UserId);
        builder.Property(row => row.UserId).HasColumnName("user_id").HasColumnType("bigint").ValueGeneratedNever();
        builder.Property(row => row.PushEnabled).HasColumnName("push_enabled").HasColumnType("bit(1)");
        builder.Property(row => row.EnabledSinceUtc).HasColumnName("enabled_since_utc").HasColumnType("datetime(6)");
    }
}
