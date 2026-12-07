using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using TranslaCat.Chat.Application.ProfileImages;

namespace TranslaCat.Chat.Infrastructure.Persistence.ProfileImages;

internal static class ChatProfileImageCleanup
{
    /// <summary>커밋 시도 전 실패에서 롤백을 확인한 뒤 새 객체를 정리한다. 결과가 확실하지 않은 경우에는 객체를 보존한다.</summary>
    public static async Task RollbackAsync(IDbContextTransaction transaction, bool commitAttempted,
        IChatProfileImageObjectStore? objects, string? newKey, ILogger logger)
    {
        // COMMIT 응답 유실은 결과 불명이다. 참조된 object를 지울 위험 때문에 자동 삭제하지 않는다.
        if (commitAttempted)
        {
            logger.LogWarning("Chat image commit result is unknown; object cleanup requires reconciliation.");
            return;
        }
        try
        {
            await transaction.RollbackAsync(CancellationToken.None);
        }
        catch (Exception exception)
        {
            logger.LogWarning("Chat image rollback was not confirmed ({FailureType}); object is retained.", exception.GetType().Name);
            return;
        }

        // 참조 변경이 되돌아간 것이 확인된 후에만 새 객체의 삭제를 요청한다.
        if (objects is not null)
        {
            await DeleteAsync(objects, newKey, logger);
        }
    }

    /// <summary>비어 있지 않은 키의 객체만 제한 시간 내에 삭제를 시도한다. 저장이 끝났다면 정리 실패로 애플리케이션 오류를 다시 던지지 않는다.</summary>
    public static async Task DeleteAsync(IChatProfileImageObjectStore objects, string? key, ILogger logger)
    {
        if (ChatProfileImagePolicy.IsJavaBlank(key))
        {
            return;
        }
        try
        {
            // 요청 취소 뒤에도 이미 확정된 저장/rollback의 보상 작업을 시도한다.
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await objects.DeleteAsync(key!, deadline.Token);
        }
        catch (Exception exception)
        {
            logger.LogWarning("Chat image object cleanup failed ({FailureType}).", exception.GetType().Name);
        }
    }
}
