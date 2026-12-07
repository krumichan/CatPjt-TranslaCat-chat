using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using TranslaCat.Chat.Infrastructure.Configuration;

namespace TranslaCat.Chat.Infrastructure.Persistence;

public sealed class ChatDesignTimeDbContextFactory : IDesignTimeDbContextFactory<ChatDbContext>
{
    /// <summary>명시한 CHAT 전용 연결로 EF 설계 도구에 필요한 컨텍스트를 반환한다. 이 메서드는 웹 런타임을 구성하지 않는다.</summary>
    public ChatDbContext CreateDbContext(string[] args)
    {
        // design-time은 API/worker를 시작하지 않는다. DDL 연결은 명시적인 환경 설정만 사용한다.
        var connection = ChatSecretFile.Resolve(
            Environment.GetEnvironmentVariable("CHAT_DATABASE_CONNECTION"),
            Environment.GetEnvironmentVariable("CHAT_DATABASE_CONNECTION_FILE"),
            "CHAT_DATABASE_CONNECTION")
            ?? throw new InvalidOperationException("CHAT_DATABASE_CONNECTION을 명시해야 합니다.");
        var options = new DbContextOptionsBuilder<ChatDbContext>()
            .UseMySQL(ChatDatabaseTarget.Validate(connection))
            .Options;

        return new ChatDbContext(options);
    }
}
