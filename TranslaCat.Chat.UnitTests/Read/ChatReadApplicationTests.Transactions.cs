using TranslaCat.Chat.Application.Read;
using TranslaCat.Chat.Domain;

namespace TranslaCat.Chat.UnitTests.Read;

public sealed partial class ChatReadApplicationTests
{
    /// <summary>진전과 제자리 요청 모두에서 작업과 flush가 끝나도 커밋 전까지 응답과 이벤트 전달을 보류하는지 검사한다.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Callback_completion_and_flush_do_not_deliver_or_return_success_before_commit(bool noOp)
    {
        // 요청에 따라 실제 전진과 제자리 경로를 만들고 커밋 결정을 제어할 세션을 준비한다.
        var prior = new ReadCursor(noOp ? 100 : 40, PreviousReadAt);
        var session = CreateSession(prior);
        session.AddMessage(Message(100));
        var transaction = new ControlledChatReadTransaction();
        transaction.Enqueue(session);
        var service = new ChatRoomReadService(transaction, () => ReadAt);

        // 실행: callback는 완료하되 commit 결정은 보류한다.
        var operation = service.MarkAsReadAsync(UserId, RoomId, new ChatRoomReadRequest(100));
        await session.WorkCompleted;

        // 검증: 저장/등록과 외부 전달·commit·응답 완료는 서로 다른 단계다.
        Assert.False(operation.IsCompleted);
        Assert.False(session.IsCommitted);
        Assert.Equal(prior, session.CommittedCursor);
        Assert.Equal(noOp ? 0 : 1, session.Saves.Count);
        Assert.Equal(noOp ? 1 : 2, session.Registered.Count);
        Assert.Equal(session.Registered.Count, session.PendingCount);
        Assert.Empty(session.DeliveryAttempts);
        Assert.Empty(session.Delivered);

        // 실행 / 검증: 명시적인 commit 성공 뒤에만 전달 담당으로 인계한다.
        session.AllowCommit();
        var response = await operation;
        Assert.True(session.IsCommitted);
        Assert.False(session.IsRolledBack);
        Assert.Equal(session.Registered.Count, session.Delivered.Count);
        Assert.Equal(100, response.LastReadMessageId);
        Assert.Equal(0, session.PendingCount);
        // 실제 전진 경로에서는 저장과 두 이벤트가 커밋 전후에 각각 놓였는지 전체 순서를 확인한다.
        if (!noOp)
        {
            Assert.Equal(
                [
                    "begin", "access", "member", "message", "save-flush", "count",
                    "register-self", "register-room", "work-completed", "commit",
                    "deliver-self", "deliver-room"
                ],
                session.Trace);
        }
    }

    /// <summary>저장 또는 읽지 않은 개수 조회가 실패하면 호출자에게 예외를 돌려주고 위치와 발행 요청을 롤백하는지 검사한다.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Save_or_count_failure_rolls_back_without_success_events(bool failSave)
    {
        // 준비
        var prior = new ReadCursor(40, PreviousReadAt);
        var session = CreateSession(prior);
        session.AddMessage(Message(100));
        var failure = new InvalidOperationException("fixture storage failure");
        if (failSave)
        {
            session.SaveFailure = failure;
        }
        else
        {
            session.CountFailure = failure;
        }

        // 첫 번째 또는 두 번째 저장소 호출에서 동일한 예외 객체가 호출자에게 전달되는지 관측한다.
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => ExecuteCommittedAsync(session, 100));

        // 저장 시도 이력은 남아도 커밋 위치와 발행 상태에는 실패한 요청의 결과가 반영되지 않아야 한다.
        Assert.Same(failure, error);
        Assert.Single(session.Saves);
        Assert.Equal(failSave ? 0 : 1, session.CountRequests.Count);
        Assert.Equal(prior, session.CommittedCursor);
        Assert.True(session.IsRolledBack);
        Assert.False(session.IsCommitted);
        Assert.Empty(session.Registered);
        Assert.Empty(session.Delivered);
        Assert.Equal(0, session.PendingCount);
    }

    /// <summary>트랜잭션 작업이 끝난 뒤 커밋이 실패하거나 롤백이 요청되면 등록된 알림이 폐기되는지 검사한다.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Failed_commit_or_explicit_rollback_discards_already_registered_intents(bool explicitRollback)
    {
        // 준비
        var prior = new ReadCursor(40, PreviousReadAt);
        var session = CreateSession(prior);
        session.AddMessage(Message(100));
        var transaction = new ControlledChatReadTransaction();
        transaction.Enqueue(session);
        var service = new ChatRoomReadService(transaction, () => ReadAt);

        // 실행: 성공 callback 이후 commit 결과만 실패로 전환한다.
        var operation = service.MarkAsReadAsync(UserId, RoomId, new ChatRoomReadRequest(100));
        await session.WorkCompleted;
        Assert.Equal(2, session.PendingCount);
        if (explicitRollback)
        {
            session.RequestRollback();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation);
        }
        else
        {
            var failure = new InvalidOperationException("fixture commit failure");
            session.FailCommit(failure);
            Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(() => operation));
        }

        // 검증: 등록 이력은 남지만 pending/전달/commit된 상태는 남지 않는다.
        Assert.Equal(2, session.Registered.Count);
        Assert.Equal(0, session.PendingCount);
        Assert.Equal(prior, session.CommittedCursor);
        Assert.True(session.IsRolledBack);
        Assert.False(session.IsCommitted);
        Assert.Empty(session.DeliveryAttempts);
        Assert.Empty(session.Delivered);
    }

    /// <summary>본인 알림의 게시가 실패해도 읽음 위치는 커밋 상태이고 채팅방 알림은 별도로 시도하는지 검사한다.</summary>
    [Fact]
    public async Task Publisher_failure_keeps_commit_and_attempts_remaining_independent_intent()
    {
        // 준비
        var session = CreateSession(new ReadCursor(40, PreviousReadAt));
        session.AddMessage(Message(100));
        var failure = new InvalidOperationException("fixture self publisher failure");
        session.DeliveryFailure = intent => intent is ChatReadUpdated ? failure : null;

        // 실행
        var response = await ExecuteCommittedAsync(session, 100);

        // 검증: 재시도나 durable delivery를 주장하지 않고 전달 담당의 실패 기록만 검사한다.
        Assert.True(session.IsCommitted);
        Assert.False(session.IsRolledBack);
        Assert.Equal(new ReadCursor(100, ReadAt), session.CommittedCursor);
        Assert.Equal(100, response.LastReadMessageId);
        Assert.Equal(2, session.DeliveryAttempts.Count);
        Assert.Same(failure, Assert.Single(session.DeliveryFailures));
        Assert.IsType<ChatMemberReadUpdated>(Assert.Single(session.Delivered));
        Assert.Equal(
            ["commit", "deliver-self", "delivery-failed-self", "deliver-room"],
            session.Trace.TakeLast(4));
    }

    /// <summary>첫 요청의 이벤트를 롤백한 뒤 다음 요청을 실행해 다른 채팅방이나 사용자에게 섞여 전달되지 않는지 검사한다.</summary>
    [Fact]
    public async Task Rolled_back_pending_events_do_not_leak_into_next_room_and_user_transaction()
    {
        // 준비
        var first = CreateSession();
        first.AddMessage(Message(15));
        var second = CreateSession();
        second.Member = second.Member! with
        {
            ChatRoomId = 99,
            UserId = 77,
            DestinationUsername = "next@example.test"
        };
        second.AddMessage(Message(25) with
        {
            ChatRoomId = 99
        });
        var transaction = new ControlledChatReadTransaction();
        transaction.Enqueue(first);
        transaction.Enqueue(second);
        var service = new ChatRoomReadService(transaction, () => ReadAt);

        // 실행: 첫 요청의 등록 의도를 rollback한 뒤 다른 요청을 성공시킨다.
        var failed = service.MarkAsReadAsync(UserId, RoomId, new ChatRoomReadRequest(15));
        await first.WorkCompleted;
        first.RequestRollback();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => failed);
        second.AllowCommit();
        var response = await service.MarkAsReadAsync(77, 99, new ChatRoomReadRequest(25));

        // 다음 요청의 본인·채팅방 알림을 새 사용자와 방의 ID로 대조해 트랜잭션 격리를 확인한다.
        Assert.Equal(2, transaction.ExecutionCount);
        Assert.Empty(first.Delivered);
        Assert.Equal(0, first.PendingCount);
        Assert.Equal(2, second.Delivered.Count);
        var self = Assert.IsType<ChatReadUpdated>(second.Delivered[0]);
        Assert.Equal("next@example.test", self.DestinationUsername);
        Assert.Equal(77, self.UserId);
        Assert.Equal(99, self.Response.ChatRoomId);
        var room = Assert.IsType<ChatMemberReadUpdated>(second.Delivered[1]);
        Assert.Equal(99, room.ChatRoomId);
        Assert.Equal(77, room.ReaderUserId);
        Assert.Equal(25, room.LastReadMessageId);
        Assert.Equal(99, response.ChatRoomId);
    }

    /// <summary>같거나 더 오래된 위치가 연속으로 요청되어도 커밋 위치는 전진만 하고, 변경 이벤트는 실제 전진에만 생기는지 검사한다.</summary>
    [Fact]
    public async Task Repeated_and_reverse_requests_keep_each_transactions_result_and_event_branch()
    {
        // 준비: 다음 snapshot에 직전 commit 값을 넘기며 fake에서 cursor 정책을 계산하지 않는다.
        var transaction = new ControlledChatReadTransaction();
        var service = new ChatRoomReadService(transaction, () => ReadAt);
        long[] candidates = [15, 15, 5, 30];
        long[] expectedIds = [15, 15, 15, 30];
        int[] expectedSaves = [1, 0, 0, 1];
        long?[] expectedPrevious = [null, null, null, 15];
        var committedCursor = new ReadCursor(null, null);

        for (var index = 0; index < candidates.Length; index++)
        {
            var session = CreateSession(committedCursor);
            session.AddMessage(Message(candidates[index]));
            transaction.Enqueue(session);
            session.AllowCommit();

            // 각 요청에는 직전 커밋이 반영된 세션을 제공해 서비스가 커서를 결정하게 한다.
            var response = await service.MarkAsReadAsync(UserId, RoomId, new ChatRoomReadRequest(candidates[index]));

            // 검증: 순차 요청 검증이며 DB 경쟁/lock 검증이 아니다.
            Assert.Equal(expectedIds[index], response.LastReadMessageId);
            Assert.Equal(expectedSaves[index], session.Saves.Count);
            Assert.Equal(1 + expectedSaves[index], session.Delivered.Count);
            if (expectedSaves[index] == 1)
            {
                var room = Assert.IsType<ChatMemberReadUpdated>(session.Delivered[1]);
                Assert.Equal(expectedPrevious[index], room.PreviousLastReadMessageId);
                Assert.Equal(expectedIds[index], room.LastReadMessageId);
            }

            committedCursor = session.CommittedCursor!.Value;
        }

        Assert.Equal(4, transaction.ExecutionCount);
    }

    /// <summary>알림을 등록한 뒤 원본 요청, 멤버, 읽지 않은 개수와 시계를 바꿔도 커밋 후 응답과 알림이 등록 당시 값을 사용하는지 검사한다.</summary>
    [Fact]
    public async Task Registered_snapshots_do_not_reread_mutated_fixture_request_or_clock_after_commit()
    {
        // 준비
        var session = CreateSession(new ReadCursor(40, PreviousReadAt), ChatReadRoomType.Open);
        session.AddMessage(Message(100));
        session.UnreadCount = 7;
        var transaction = new ControlledChatReadTransaction();
        transaction.Enqueue(session);
        var clock = ReadAt;
        var service = new ChatRoomReadService(transaction, () => clock);
        var request = new ChatRoomReadRequest(100);

        // 실행: 등록 후 원본처럼 보일 수 있는 대역 상태와 외부 시각을 바꾼다.
        var operation = service.MarkAsReadAsync(UserId, RoomId, request);
        await session.WorkCompleted;
        request = request with
        {
            LastReadMessageId = 200
        };
        session.Member = session.Member! with
        {
            MemberId = 999,
            ChatRoomId = 999,
            UserId = 999,
            DestinationUsername = "changed@example.test",
            Cursor = new ReadCursor(200, ReadAt.AddDays(1))
        };
        session.UnreadCount = 99;
        clock = ReadAt.AddDays(2);
        session.AllowCommit();
        var response = await operation;

        // 검증: 발생 시각은 후속 transport DTO 책임이며 기존 read 시각을 재작성하지 않는다.
        Assert.Equal(200, request.LastReadMessageId);
        Assert.Equal(new ChatRoomReadResponse(RoomId, 100, ReadAt, 7), response);
        Assert.Equal(new ChatReadUpdated(Recipient, UserId, response), Assert.IsType<ChatReadUpdated>(session.Delivered[0]));
        Assert.Equal(
            new ChatMemberReadUpdated(RoomId, null, MemberId, 40, 100, ReadAt),
            Assert.IsType<ChatMemberReadUpdated>(session.Delivered[1]));
    }

    /// <summary>이미 취소된 토큰을 전달하면 트랜잭션을 열기 전에 호출이 취소되는지 검사한다.</summary>
    [Fact]
    public async Task Already_cancelled_request_does_not_start_transaction()
    {
        // 준비
        using var source = new CancellationTokenSource();
        source.Cancel();
        var transaction = new ControlledChatReadTransaction();
        var service = new ChatRoomReadService(transaction, () => ReadAt);

        // 실행
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => service.MarkAsReadAsync(UserId, RoomId, new ChatRoomReadRequest(100), source.Token));

        // 검증
        Assert.Equal(0, transaction.ExecutionCount);
    }

    /// <summary>개수 조회 직후와 커밋 대기 중의 두 취소 시점 모두에서 미커밋 위치와 등록된 알림을 폐기하는지 검사한다.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cancellation_before_commit_discards_staged_state_and_pending_intents(bool cancelAfterCount)
    {
        // 준비
        using var source = new CancellationTokenSource();
        var prior = new ReadCursor(40, PreviousReadAt);
        var session = CreateSession(prior);
        session.AddMessage(Message(100));
        if (cancelAfterCount)
        {
            session.AfterCount = source.Cancel;
        }
        var transaction = new ControlledChatReadTransaction();
        transaction.Enqueue(session);
        var service = new ChatRoomReadService(transaction, () => ReadAt);

        // 실행: I/O 반환 직후와 callback 완료 후 commit 대기 중 취소를 각각 제어한다.
        var operation = service.MarkAsReadAsync(UserId, RoomId, new ChatRoomReadRequest(100), source.Token);
        await session.WorkCompleted;
        source.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation);

        // 취소한 지점에 따라 등록 이력 수는 달라도 최종 커밋과 실제 전달은 없어야 한다.
        Assert.All(session.Tokens, token => Assert.Equal(source.Token, token));
        Assert.Equal(cancelAfterCount ? 0 : 2, session.Registered.Count);
        Assert.Equal(prior, session.CommittedCursor);
        Assert.True(session.IsRolledBack);
        Assert.False(session.IsCommitted);
        Assert.Equal(0, session.PendingCount);
        Assert.Empty(session.Delivered);
    }

    /// <summary>커밋이 끝난 뒤 호출자가 취소해도 저장 위치와 이미 인계된 알림의 결과가 유지되는지 검사한다.</summary>
    [Fact]
    public async Task Cancellation_after_commit_does_not_reclassify_committed_read_as_rollback()
    {
        // 준비
        using var source = new CancellationTokenSource();
        var session = CreateSession();
        session.AddMessage(Message(100));
        session.DeliveryFailure = _ =>
        {
            source.Cancel();
            return null;
        };
        var transaction = new ControlledChatReadTransaction();
        transaction.Enqueue(session);
        session.AllowCommit();
        var service = new ChatRoomReadService(transaction, () => ReadAt);

        // 실행: commit 이후 전달 담당에 인계하는 동안 호출자가 취소한 상황이다.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => service.MarkAsReadAsync(UserId, RoomId, new ChatRoomReadRequest(100), source.Token));

        // 검증: 실제 adapter는 commit 결과와 취소 결과를 구분해야 한다.
        Assert.True(source.IsCancellationRequested);
        Assert.True(session.IsCommitted);
        Assert.False(session.IsRolledBack);
        Assert.Equal(new ReadCursor(100, ReadAt), session.CommittedCursor);
        Assert.Equal(2, session.Delivered.Count);
    }
}
