using MySql.Data.MySqlClient;

namespace TranslaCat.Chat.Infrastructure.Persistence;

public static class ChatDatabaseTarget
{
    public const string DefaultCatalog = "translacat_chat";

    /// <summary>CHAT 연결 문자열을 검증해 반환한다. 원격 접속 전에 전용 카탈로그를 요구하고 명시한 테스트 모드에서만 고립 카탈로그를 허용한다.</summary>
    public static string Validate(string connectionString, bool allowIsolatedTestCatalog = false)
    {
        MySqlConnectionStringBuilder connection;
        try
        {
            connection = new MySqlConnectionStringBuilder(connectionString);
        }
        catch (Exception error) when (error is ArgumentException or FormatException or OverflowException or NotSupportedException)
        {
            // driver parser는 잘못된 옵션/값을 예외에 포함한다. runtime과 design-time 모두 원문을 숨긴다.
            throw new InvalidOperationException("CHAT DB 연결 설정 형식이 올바르지 않습니다.");
        }

        // 파싱한 구조에서만 카탈로그와 서버를 검사해 원본 연결 문자열 값을 오류에 노출하지 않는다.
        var catalog = connection.Database;
        var isolatedTest = allowIsolatedTestCatalog
            && System.Text.RegularExpressions.Regex.IsMatch(catalog, "^translacat_chat_test_[a-f0-9]{32}$");

        // 엔진 연결을 만들기 전에 catalog를 제한한다. BE/LL catalog로의 fallback은 없다.
        if (catalog != DefaultCatalog && !isolatedTest)
        {
            throw new InvalidOperationException("CHAT 전용 catalog만 사용할 수 있습니다.");
        }

        if (string.IsNullOrWhiteSpace(connection.Server))
        {
            throw new InvalidOperationException("CHAT DB host를 명시해야 합니다.");
        }

        return connection.ConnectionString;
    }
}
