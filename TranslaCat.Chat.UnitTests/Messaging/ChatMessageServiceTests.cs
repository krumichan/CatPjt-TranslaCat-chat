using TranslaCat.Chat.Application.Messaging;
using TranslaCat.Chat.Application.Realtime;

namespace TranslaCat.Chat.UnitTests.Messaging;

public sealed class ChatMessageServiceTests
{
    private static readonly DateTime Now = new(2026, 9, 26, 12, 3, 4);

    // 메시지 생성의 저장 시각·64비트 ID·번역 언어와 게시할 이벤트의 순서를 모두 비교한다.
    [Fact]
    public async Task Text_creation_preserves_id_time_translation_targets_and_event_order()
    {
        // 준비
        var transaction = new ControlledMessageTransaction
        {
            Languages = new("KO", ["ko", "KO", "ja", " JA ", null, " ", "en", "ja"])
        };
        var service = new ChatMessageService(transaction, () => Now);

        // 실행
        var result = await service.CreateTextAsync(11, 19, " \t합성 메시지 😺\r\n");

        // 검증
        Assert.Equal("합성 메시지 😺", transaction.SavedContent);
        Assert.Equal(["ja", "en"], transaction.SavedLanguages);
        Assert.Equal(Now, transaction.SavedAt);
        Assert.Equal(9007199254740993, result.Id);
        Assert.Equal(3, result.UnreadMemberCount);
        Assert.Equal([(11L, 19L, true)], transaction.AccessCalls);
        Assert.Collection(transaction.Delivered,
            value => Assert.Equal(result, Assert.IsType<ChatMessageCreatedIntent>(value).Message),
            value => Assert.Equal([100L, 101L], Assert.IsType<ChatTranslationRequestedIntent>(value).TranslationIds),
            value => Assert.Equal(Now, Assert.IsType<ChatHumanMessageRecordedIntent>(value).CreatedAt),
            value => Assert.Equal(result.Id, Assert.IsType<ChatAiTriggerRequestedIntent>(value).MessageId));
    }

    // 명시적으로 AI 실행을 끈 방에서도 일반 메시지를 저장하되 번역 행과 AI 작업 의도는 만들지 않는다.
    [Theory]
    [InlineData("GROUP")]
    [InlineData("OPEN")]
    public async Task Disabled_AI_execution_keeps_message_delivery_without_AI_or_translation(string roomType)
    {
        // 준비: 번역 언어와 AI 트리거가 원래 생성되는 방을 사용한다.
        var transaction = new ControlledMessageTransaction { Languages = new("ko", ["ja"]) };
        transaction.Member = transaction.Member with { RoomType = roomType };
        var service = new ChatMessageService(transaction, () => Now, aiExecutionEnabled: false);

        // 실행
        var created = await service.CreateTextAsync(11, 19, "합성 메시지");

        // 검증: 권한·저장·실시간 게시를 유지하며 외부 AI에 의존하는 의도는 없다.
        Assert.Equal([(11L, 19L, true)], transaction.AccessCalls);
        Assert.Equal("합성 메시지", transaction.SavedContent);
        Assert.Empty(transaction.SavedLanguages);
        Assert.Equal(0, transaction.ClockIndependentLanguageCalls);
        Assert.Collection(transaction.Delivered,
            intent => Assert.Equal(created, Assert.IsType<ChatMessageCreatedIntent>(intent).Message));
    }

    // 번역할 언어가 없으면 번역 이벤트를 추가하지 않고, 방 유형에 따라 AI·기록 이벤트는 별도 조건으로 결정한다.
    [Theory]
    [InlineData("DIRECT", 1)]
    [InlineData("GROUP", 3)]
    [InlineData("OPEN", 3)]
    public async Task No_translation_and_room_type_control_independent_intents(string roomType, int eventCount)
    {
        // 준비
        var transaction = new ControlledMessageTransaction { Languages = new("ko", ["ko"]) };
        transaction.Member = transaction.Member with
        {
            RoomType = roomType
        };

        // 실행
        await new ChatMessageService(transaction, () => Now).CreateTextAsync(11, 19, "text");

        // 검증
        Assert.Equal(eventCount, transaction.Registered.Count);
        Assert.DoesNotContain(transaction.Registered, value => value is ChatTranslationRequestedIntent);
    }

    // 원본 규칙으로 앞뒤를 정리한 뒤 비는 메시지를 거부하고 트랜잭션을 시작하지 않는다.
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" \t\r\n\0")]
    public async Task Empty_source_trim_input_fails_before_transaction(string? content)
    {
        // 준비
        var transaction = new ControlledMessageTransaction();

        // 실행
        var error = await Assert.ThrowsAsync<ChatMessageException>(() => new ChatMessageService(transaction, () => Now)
            .CreateTextAsync(11, 19, content));

        // 검증
        Assert.Equal("", error.ErrorCode);
        Assert.Equal(0, transaction.ExecuteCount);
    }

    // 길이는 원본과 같은 UTF-16 단위로 확인하고, 공백 제거가 보존해야 할 줄바꿈 없는 공백을 삭제하지 않는다.
    [Fact]
    public async Task Service_uses_trimmed_utf16_length_and_preserves_nonbreaking_space()
    {
        // 준비
        var transaction = new ControlledMessageTransaction();
        string content = "\t" + new string('a', 4999) + "\u00a0\r";

        // 실행
        await new ChatMessageService(transaction, () => Now).CreateTextAsync(11, 19, content);

        // 검증
        Assert.Equal(5000, transaction.SavedContent!.Length);
        Assert.EndsWith("\u00a0", transaction.SavedContent);
    }

    // 길이 제한을 넘은 메시지는 권한 조회나 저장 트랜잭션을 열기 전에 거부한다.
    [Fact]
    public async Task Overlong_content_fails_before_transaction()
    {
        // 준비
        var transaction = new ControlledMessageTransaction();

        // 실행
        await Assert.ThrowsAsync<ChatMessageException>(() => new ChatMessageService(transaction, () => Now)
            .CreateTextAsync(11, 19, new string('a', 5001)));

        // 검증
        Assert.Equal(0, transaction.ExecuteCount);
    }

    // 멤버십 오류를 변환하지 않고 그대로 반환하며, 그 요청에서 메시지 저장이나 이벤트 등록이 일어나지 않는다.
    [Fact]
    public async Task Membership_failure_is_preserved_without_save_or_intents()
    {
        // 준비
        var failure = new ChatMessageException("접근 불가", "CHAT_ROOM_MEMBER_ACCESS_DENIED");
        var transaction = new ControlledMessageTransaction { AccessFailure = failure };

        // 실행
        var actual = await Assert.ThrowsAsync<ChatMessageException>(() => new ChatMessageService(transaction, () => Now)
            .CreateTextAsync(11, 19, "text"));

        // 검증
        Assert.Same(failure, actual);
        Assert.Equal(0, transaction.InsertCount);
        Assert.Empty(transaction.Registered);
    }

    // 저장 성공과 커밋 사이에는 이벤트를 전달하지 않고, 가짜 트랜잭션의 커밋을 허용한 뒤에만 전달한다.
    [Fact]
    public async Task Commit_gate_prevents_event_delivery_after_save_and_before_commit()
    {
        // 준비
        var transaction = new ControlledMessageTransaction { CommitGate = new(TaskCreationOptions.RunContinuationsAsynchronously) };

        // 실행
        var pending = new ChatMessageService(transaction, () => Now).CreateTextAsync(11, 19, "text");
        await transaction.ReachedCommit.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // 검증 — fake가 제어하는 commit 이전 경계이며 실제 DB 검증은 별도 통합 테스트다.
        Assert.Equal(1, transaction.InsertCount);
        Assert.NotEmpty(transaction.Registered);
        Assert.Empty(transaction.Delivered);
        Assert.False(pending.IsCompleted);

        // 커밋이 확정되기 전에는 대기했으므로, 게이트를 연 뒤에 등록된 모든 이벤트가 전달되는지 확인한다.
        transaction.CommitGate.SetResult(true);
        await pending;
        Assert.True(transaction.Committed);
        Assert.Equal(transaction.Registered.Count, transaction.Delivered.Count);
    }

    // 저장 후 응답 변환 또는 커밋이 실패하면 롤백하고 이벤트를 전달하지 않는다.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Presentation_or_commit_failure_never_delivers(bool failCommit)
    {
        // 준비
        var transaction = new ControlledMessageTransaction();
        if (failCommit)
        {
            transaction.CommitFailure = new InvalidOperationException("synthetic commit");
        }
        else
        {
            transaction.PresentationFailure = new ChatMessageDependencyUnavailableException("synthetic profile");
        }

        // 실행
        await Assert.ThrowsAnyAsync<Exception>(() => new ChatMessageService(transaction, () => Now).CreateTextAsync(11, 19, "text"));

        // 검증
        Assert.Equal(1, transaction.InsertCount);
        Assert.True(transaction.RolledBack);
        Assert.False(transaction.Committed);
        Assert.Empty(transaction.Delivered);
    }

    // 커밋을 기다리던 호출이 취소되면 저장 트랜잭션을 롤백하고 대기 중인 이벤트를 전달하지 않는다.
    [Fact]
    public async Task Cancellation_waiting_for_commit_does_not_deliver()
    {
        // 준비
        using var cancellation = new CancellationTokenSource();
        var transaction = new ControlledMessageTransaction { CommitGate = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        var pending = new ChatMessageService(transaction, () => Now).CreateTextAsync(11, 19, "text", cancellation.Token);
        await transaction.ReachedCommit.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // 실행
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);

        // 검증
        Assert.True(transaction.RolledBack);
        Assert.Empty(transaction.Delivered);
    }

    // 저장 세션의 번역 컬렉션이 이후 바뀌어도, 반환한 메시지와 등록한 이벤트에 담긴 번역 항목은 유지한다.
    [Fact]
    public async Task Registered_response_freezes_translation_collection()
    {
        // 준비
        var transaction = new ControlledMessageTransaction();
        transaction.MutableTranslations.Add(new(1, "ja", null, "PENDING", null, null));

        // 실행
        var response = await new ChatMessageService(transaction, () => Now).CreateTextAsync(11, 19, "text");

        // 응답을 받은 뒤 세션의 원본만 변경해 호출 결과와 이미 등록된 이벤트가 같은 가변 컬렉션을 쓰는지 확인한다.
        transaction.MutableTranslations.Clear();

        // 검증
        Assert.Single(response.Translations);
        Assert.Single(Assert.IsType<ChatMessageCreatedIntent>(transaction.Registered[0]).Message.Translations);
    }

    // 실시간 메시지 진입점도 같은 트랜잭션에서 한 번만 저장하고 생성 이벤트를 한 건만 등록한다.
    [Fact]
    public async Task Realtime_sender_uses_the_same_creation_flow_once()
    {
        // 준비
        var transaction = new ControlledMessageTransaction();
        IChatRealtimeMessageSender sender = new ChatMessageService(transaction, () => Now);

        // 실행
        await sender.SendTextAsync(11, 19, "text", CancellationToken.None);

        // 검증
        Assert.Equal(1, transaction.ExecuteCount);
        Assert.Equal(1, transaction.InsertCount);
        Assert.Single(transaction.Registered.OfType<ChatMessageCreatedIntent>());
    }
}
