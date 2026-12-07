using Microsoft.EntityFrameworkCore;
using TranslaCat.Chat.Infrastructure.Push;
using TranslaCat.Chat.Application.Messaging;
using TranslaCat.Chat.Infrastructure.Persistence.Entities;

namespace TranslaCat.Chat.Infrastructure.Persistence.Repositories;

public sealed partial class EfChatMessageTransaction
{
    private sealed partial class Session
    {
        /// <summary>
        /// 방의 활성 회원과 개인 기본 설정에서 송신 원문 언어 및 번역 대상 언어를 계산한다.
        /// 호출자는 방의 현재 활성 회원을 전달해야 한다. 저장이나 외부 계정 조회는 수행하지 않는다.
        /// </summary>
        public async Task<ChatMessageLanguages> ResolveLanguagesAsync(
            ChatMessageMember member, CancellationToken cancellationToken)
        {
            var members = await context.ChatRoomMembers.AsNoTracking()
                .Where(candidate => candidate.ChatRoomId == member.ChatRoomId
                    && candidate.Active && candidate.DeletedAt == null)
                .ToListAsync(cancellationToken);

            // 현재 활성 회원이 확정된 뒤에만 사용자 기본값을 일괄 조회한다.
            var userIds = members.Select(candidate => candidate.UserId).ToArray();
            var defaults = await context.UserChatLanguageSettings.AsNoTracking()
                .Where(setting => userIds.Contains(setting.UserId))
                .ToDictionaryAsync(setting => setting.UserId, cancellationToken);

            // 사용자 CHAT 설정이 없으면 BE 원본의 ko/ja 기본값을 사용한다. BE 계정 DB는 조회하지 않는다.
            // 회원별 값이 있는 항목만 개인 기본값을 덮고, 사용자 설정 부재는 기존 ko/ja 기본으로 계산한다.
            (string Original, string Translation) Resolve(ChatRoomMemberEntity candidate)
            {
                defaults.TryGetValue(candidate.UserId, out var userDefault);
                string original = userDefault?.OriginalLanguageCode ?? "ko";
                string translation = userDefault?.TranslationLanguageCode ?? "ja";
                if (candidate.OriginalLanguageCode is not null || candidate.TranslationLanguageCode is not null)
                {
                    original = NormalizeLanguage(candidate.OriginalLanguageCode, original);
                    translation = NormalizeLanguage(candidate.TranslationLanguageCode, translation);
                }

                return (original, translation);
            }

            var sender = members.Single(candidate => candidate.Id == member.Id);
            return new ChatMessageLanguages(Resolve(sender).Original,
                Array.AsReadOnly(members.Select(candidate => (string?)Resolve(candidate).Translation).ToArray()));
        }

        /// <summary>
        /// 이미 검증한 텍스트를 호출자 트랜잭션에 담아 저장하고 번역과 푸시 대기 항목을 만든다.
        /// 요청 시간과 생성한 ID를 반환한다. 인증된 감사 정보가 없으면 저장 전에 업무 의존성 오류로 전달한다.
        /// </summary>
        public async Task<ChatMessageCreation> InsertTextAsync(
            ChatMessageMember member, string content, IReadOnlyList<string> translationLanguages,
            DateTime createdAt, CancellationToken cancellationToken)
        {
            // 인증된 감사 주체를 명시적인 port로 받으며 현재 프로필 이메일로 추측하지 않는다.
            var auditor = await profiles.GetAuditIdentityAsync(member.UserId, cancellationToken);
            if (auditor is null || auditor.Length > 50)
            {
                throw new ChatMessageDependencyUnavailableException("bounded authenticated audit identity");
            }

            // 본문을 먼저 저장해 생성한 메시지 ID를 번역과 푸시 대기 행에 연결한다.
            var message = new ChatMessageEntity
            {
                ChatRoomId = member.ChatRoomId,
                SenderUserId = member.UserId,
                SenderType = "USER",
                MessageType = "TEXT",
                Content = content,
                Status = "SENT",
                CreatedAt = createdAt,
                UpdatedAt = createdAt,
                CreatedBy = auditor,
                UpdatedBy = auditor
            };
            context.ChatMessages.Add(message);
            await context.SaveChangesAsync(cancellationToken);

            // pending 번역은 본문과 같은 transaction에 저장한다. 여기서는 Provider를 호출하지 않는다.
            var translations = translationLanguages.Select(language => new ChatMessageTranslationEntity
            {
                ChatMessageId = message.Id,
                LanguageCode = language,
                Status = "PENDING",
                CreatedAt = createdAt,
                UpdatedAt = createdAt,
                CreatedBy = auditor,
                UpdatedBy = auditor
            }).ToArray();
            context.ChatMessageTranslations.AddRange(translations);
            await context.SaveChangesAsync(cancellationToken);

            // 사람 TEXT만 실제 sender ID로 제외한다. OPEN 응답의 익명 DTO는 수신자 판정에 사용하지 않는다.
            // 이 저장도 바깥 메시지 transaction에 속하므로 실패/취소 시 본문과 함께 rollback된다.
            if (member.RoomType is "DIRECT" or "GROUP" or "OPEN")
            {
                var recipientIds = await context.ChatRoomMembers.AsNoTracking()
                    .Where(row => row.ChatRoomId == member.ChatRoomId && row.Active && row.DeletedAt == null
                        && row.UserId != member.UserId && row.JoinedAt <= createdAt)
                    .Select(row => row.UserId).Distinct().ToListAsync(cancellationToken);
                var nowUtc = DateTime.UtcNow;
                context.ChatPushOutbox.AddRange(recipientIds.Select(userId => new ChatPushOutboxEntity
                {
                    MessageId = message.Id,
                    RoomId = message.ChatRoomId,
                    SenderUserId = member.UserId,
                    RecipientUserId = userId,
                    EventId = Guid.NewGuid().ToString("D"),
                    CreatedAtUtc = nowUtc,
                    DueAtUtc = nowUtc
                }));
                await context.SaveChangesAsync(cancellationToken);
            }

            // 원본 managed entity처럼 요청 시각을 응답에 유지한다. 저장 후 재조회 값은 DB datetime(6) 정밀도다.
            var stored = new ChatStoredMessage(message.Id, message.ChatRoomId, message.SenderUserId,
                message.SenderAiMemberId, message.SenderType, message.MessageType, message.Content,
                message.Status, message.CreatedAt, message.UpdatedAt);
            return new ChatMessageCreation(stored, Array.AsReadOnly(translations.Select(translation => translation.Id).ToArray()));
        }

        private static string NormalizeLanguage(string? value, string fallback)
        {
            return ChatMessageText.IsBlank(value) ? fallback : ChatMessageText.Trim(value!).ToLowerInvariant();
        }
    }
}
