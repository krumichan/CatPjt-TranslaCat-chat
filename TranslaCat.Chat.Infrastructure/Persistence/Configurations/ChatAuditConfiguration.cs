using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace TranslaCat.Chat.Infrastructure.Persistence.Configurations;

internal static class ChatAuditConfiguration
{
    /// <summary>
    /// 호출자가 공급하는 생성값과 선택적 갱신 감사값을 기존 스키마에 매핑한다.
    /// 생성 필드는 저장 후 수정되지 않는다. 시각의 생성과 시간대 변환은 호출자가 맡는다.
    /// </summary>
    public static void Configure<TEntity>(
        EntityTypeBuilder<TEntity> builder,
        bool includesUpdateAudit)
        where TEntity : class
    {
        // 감사값은 저장 호출자가 제공한다. 시각대 변환이나 현재 시각 추론은 하지 않는다.
        builder.Property<string?>("CreatedBy")
            .HasColumnName("created_by")
            .HasColumnType("varchar(50)")
            .HasMaxLength(50)
            .IsRequired(false)
            .Metadata.SetAfterSaveBehavior(PropertySaveBehavior.Ignore);

        builder.Property<DateTime>("CreatedAt")
            .HasColumnName("created_at")
            .HasColumnType("datetime(6)")
            .IsRequired()
            .Metadata.SetAfterSaveBehavior(PropertySaveBehavior.Ignore);

        // 생성 감사값을 공통으로 설정한 뒤 해당 열을 갖는 모델에만 갱신 감사값을 추가한다.
        if (!includesUpdateAudit)
        {
            return;
        }

        builder.Property<string?>("UpdatedBy")
            .HasColumnName("updated_by")
            .HasColumnType("varchar(50)")
            .HasMaxLength(50)
            .IsRequired(false);

        builder.Property<DateTime>("UpdatedAt")
            .HasColumnName("updated_at")
            .HasColumnType("datetime(6)")
            .IsRequired();
    }
}
