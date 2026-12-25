using System.Text;
using System.Text.Json;
using TranslaCat.Chat.Application.Messaging;

namespace TranslaCat.Chat.ApiTests.Realtime;

public sealed class ChatRealtimePipelineTests
{
    // 네이티브 CONNECT가 STOMP 1.2로 협상되고 테스트 이용자의 세션을 등록하는지 확인한다.
    [Fact]
    public async Task Native_CONNECT_receives_negotiated_protocol_and_zero_server_heartbeat()
    {
        // 준비
        await using var host = await ChatRealtimeTestHost.StartAsync();

        // 실행
        using var client = await host.ConnectAsync();

        // 검증
        Assert.Equal("v12.stomp", client.Socket.SubProtocol);
        var presence = Assert.Single(host.Ports.Connected);
        Assert.Equal(73, presence.UserId);
        Assert.NotEmpty(presence.SessionId);
    }

    // 잘못된 인증, 지원하지 않는 버전 또는 연결 전 송신을 거절하고 프레임에 토큰이 되돌아오지 않는지 확인한다.
    [Theory]
    [InlineData("invalid-signature")]
    [InlineData("missing-authorization")]
    [InlineData("send-before-connect")]
    [InlineData("unsupported-version")]
    public async Task Authentication_and_protocol_failures_return_ERROR_without_creating_session(string failure)
    {
        // 준비
        await using var host = await ChatRealtimeTestHost.StartAsync();
        using var client = await host.OpenAsync();
        var token = host.CreateToken(invalidSignature: failure == "invalid-signature");

        // 같은 연결로 검사하되 실패 조건을 하나씩 적용해 어떤 경우에도 세션이 생성되지 않는지 확인한다.
        var frame = failure switch
        {
            "missing-authorization" => "CONNECT\naccept-version:1.2\n\n\0",
            "send-before-connect" => "SEND\ndestination:/app/chat/rooms/41/messages\n\n{}\0",
            "unsupported-version" => $"CONNECT\naccept-version:1.0\nAuthorization:Bearer {token}\n\n\0",
            _ => $"CONNECT\naccept-version:1.2\nAuthorization:Bearer {token}\n\n\0"
        };

        // 실행
        await client.SendAsync(frame);
        var response = await client.ReceiveAsync();

        // 검증
        Assert.StartsWith("ERROR\n", response);
        Assert.DoesNotContain(token, response);
        Assert.Empty(host.Ports.Connected);
        Assert.Empty(host.Ports.Sent);
    }

    // UTF-8 문자 중간에서 나뉜 SEND를 복원해 메시지 포트를 한 번 호출하고 이스케이프된 영수증을 반환하는지 확인한다.
    [Fact]
    public async Task Fragmented_SEND_with_utf8_length_calls_message_port_once_and_returns_escaped_receipt()
    {
        // 준비
        await using var host = await ChatRealtimeTestHost.StartAsync();
        using var client = await host.ConnectAsync();
        const string body = "{\"content\":\"합성 메시지 🌱\"}";
        var frame = $"\nSEND\ndestination:/app/chat/rooms/41/messages\ncontent-type:application/json\ncontent-length:{Encoding.UTF8.GetByteCount(body)}\nreceipt:send\\c1\n\n{body}\0";

        // 실행
        // 프레임의 첫 한글 문자가 완성되기 전 바이트에서 끊어 재조립과 content-length 계약을 함께 검사한다.
        await client.SendAsync(
            frame,
            Encoding.UTF8.GetByteCount(frame[..(frame.IndexOf("합성", StringComparison.Ordinal) + 1)]) - 1);
        var response = await client.ReceiveAsync();

        // 검증: 단순 transport 수신 확인이며 실제 DB commit 검증은 아니다.
        Assert.StartsWith("RECEIPT\n", response);
        Assert.Contains("receipt-id:send\\c1\n", response);
        Assert.Equal((73L, 41L, "합성 메시지 🌱"), Assert.Single(host.Ports.Sent));
    }

    // 이미 구독한 방도 전송할 때 접근 권한을 다시 적용하고 구독을 해제하면 다음 이벤트가 전달되지 않는지 확인한다.
    [Fact]
    public async Task Room_delivery_rechecks_membership_and_unsubscribe_removes_delivery()
    {
        // 준비
        await using var host = await ChatRealtimeTestHost.StartAsync();
        using var member = await host.ConnectAsync();
        using var removedMember = await host.ConnectAsync(74);
        await member.SubscribeAsync("room", "/topic/chat/rooms/41");
        await removedMember.SubscribeAsync("room", "/topic/chat/rooms/41");

        // 구독이 실제로 등록된 뒤 접근을 차단해 기존 구독의 전송 시점 검증을 분리한다.
        host.Ports.DeniedUsers[74] = true;

        // 실행 / 검증: 탈퇴 직전 구독을 갖고 있더라도 새 메시지는 차단된다.
        await host.Broker.PublishRoomAsync(41, "{\"eventType\":\"chat.message.created\",\"messageId\":101}");
        var delivered = await member.ReceiveAsync();
        Assert.StartsWith("MESSAGE\n", delivered);
        Assert.Contains("destination:/topic/chat/rooms/41\n", delivered);
        Assert.Contains("subscription:room\n", delivered);
        Assert.Contains("\"messageId\":101", delivered);
        await removedMember.AssertBarrierAsync("no-stale-delivery");

        // 실행 / 검증: 명시적으로 구독을 제거한 뒤에도 전달하지 않는다.
        await member.SendAsync("UNSUBSCRIBE\nid:room\nreceipt:unsub\n\n\0");
        Assert.Contains("receipt-id:unsub\n", await member.ReceiveAsync());
        await host.Broker.PublishRoomAsync(41, "{\"messageId\":102}");
        await member.AssertBarrierAsync("no-unsubscribed-delivery");
    }

    // 한 수신자의 방 접근 검사가 지연되어도 다른 구독자의 이벤트 전달은 시작되는지 확인한다.
    [Fact]
    public async Task Slow_room_subscriber_does_not_block_another_connection()
    {
        // 준비
        await using var host = await ChatRealtimeTestHost.StartAsync();
        using var fast = await host.ConnectAsync(73);
        using var slow = await host.ConnectAsync(74);
        await fast.SubscribeAsync("room", "/topic/chat/rooms/41");
        await slow.SubscribeAsync("room", "/topic/chat/rooms/41");
        host.Ports.DelayedRoomAccessUserId = 74;

        // 실행: 느린 연결의 권한 검사가 대기하는 동안 다른 연결의 메시지를 받는다.
        var publishing = host.Broker.PublishRoomAsync(41, "{\"messageId\":201}");
        try
        {
            await host.Ports.RoomAccessEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var delivered = await fast.ReceiveAsync();

            // 검증
            Assert.Contains("\"messageId\":201", delivered);
            Assert.False(publishing.IsCompleted);
        }
        finally
        {
            host.Ports.RoomAccessRelease.TrySetResult();
        }

        await publishing;
        Assert.Contains("\"messageId\":201", await slow.ReceiveAsync());
    }

    // 같은 연결에 대기 중인 두 이벤트가 권한 검사 지연 이후에도 게시 순서대로 도착하는지 확인한다.
    [Fact]
    public async Task Queued_room_events_keep_order_for_one_connection()
    {
        // 준비
        await using var host = await ChatRealtimeTestHost.StartAsync();
        using var receiver = await host.ConnectAsync(74);
        await receiver.SubscribeAsync("room", "/topic/chat/rooms/41");
        host.Ports.DelayedRoomAccessUserId = 74;

        // 실행: 첫 이벤트가 수신 준비 중일 때 두 번째를 게시한다.
        var first = host.Broker.PublishRoomAsync(41, "{\"messageId\":301}");
        try
        {
            await host.Ports.RoomAccessEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var second = host.Broker.PublishRoomAsync(41, "{\"messageId\":302}");
            host.Ports.RoomAccessRelease.TrySetResult();
            await Task.WhenAll(first, second);

            // 검증
            Assert.Contains("\"messageId\":301", await receiver.ReceiveAsync());
            Assert.Contains("\"messageId\":302", await receiver.ReceiveAsync());
        }
        finally
        {
            host.Ports.RoomAccessRelease.TrySetResult();
        }
    }

    // 중간 게시의 호출자가 취소되어도 다음 게시가 앞선 대기 메시지를 추월하지 않는지 확인한다.
    [Fact]
    public async Task Cancelled_queued_room_event_keeps_later_events_behind_previous_delivery()
    {
        // 준비: 첫 메시지의 전송 직전 권한 검사를 막고 같은 연결에 네 메시지를 예약한다.
        await using var host = await ChatRealtimeTestHost.StartAsync();
        using var receiver = await host.ConnectAsync(74);
        await receiver.SubscribeAsync("room", "/topic/chat/rooms/41");
        host.Ports.DelayedRoomAccessUserId = 74;
        using var cancelledCall = new CancellationTokenSource();

        var first = host.Broker.PublishRoomAsync(41, "{\"messageId\":401}");
        try
        {
            await host.Ports.RoomAccessEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var second = host.Broker.PublishRoomAsync(41, "{\"messageId\":402}");
            var cancelled = host.Broker.PublishRoomAsync(41, "{\"messageId\":403}", cancelledCall.Token);
            cancelledCall.Cancel();
            var fourth = host.Broker.PublishRoomAsync(41, "{\"messageId\":404}");

            // 실행: 첫 메시지를 재개한 뒤 취소된 세 번째 게시와 나머지 전달을 끝낸다.
            host.Ports.RoomAccessRelease.TrySetResult();
            await Task.WhenAll(first, second, fourth);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);

            // 검증: 두 번째를 먼저 받고 취소된 메시지 없이 네 번째가 도착한다.
            Assert.Contains("\"messageId\":401", await receiver.ReceiveAsync());
            Assert.Contains("\"messageId\":402", await receiver.ReceiveAsync());
            Assert.Contains("\"messageId\":404", await receiver.ReceiveAsync());
            await receiver.AssertBarrierAsync("cancelled-message-not-delivered");
        }
        finally
        {
            host.Ports.RoomAccessRelease.TrySetResult();
        }
    }

    // 개인 큐를 계정별로 분리하고 방 접근권을 잃은 계정에도 자신의 퇴장 알림은 전송하는지 확인한다.
    [Fact]
    public async Task User_queues_isolate_accounts_and_keep_private_removal_notice_after_membership_ends()
    {
        // 준비
        await using var host = await ChatRealtimeTestHost.StartAsync();
        using var owner = await host.ConnectAsync();
        using var other = await host.ConnectAsync(74);
        await owner.SubscribeAsync("self", "/user/queue/chat/read");
        await other.SubscribeAsync("self", "/user/queue/chat/read");
        await owner.SubscribeAsync("open", "/user/queue/chat/open-rooms/41");

        // 실행 / 검증: 이름 기반 user destination을 다른 계정에 전달하지 않는다.
        await host.Broker.PublishUserAsync("synthetic-73@example.invalid", "/queue/chat/read", "{\"unreadCount\":3}");
        Assert.Contains("\"unreadCount\":3", await owner.ReceiveAsync());
        await other.AssertBarrierAsync("not-other-account");

        // 실행 / 검증: private 강퇴/퇴장 알림은 방 접근권 상실 뒤에도 대상 계정에 전달한다.
        host.Ports.DeniedUsers[73] = true;
        await host.Broker.PublishUserAsync("synthetic-73@example.invalid", "/queue/chat/open-rooms/41", "{\"eventType\":\"chat.open.member.banned\"}");
        Assert.Contains("chat.open.member.banned", await owner.ReceiveAsync());
    }

    // 가입하지 않은 방과 지원하지 않는 목적지의 구독을 오류로 거절하는지 확인한다.
    [Theory]
    [InlineData("/topic/chat/rooms/42")]
    [InlineData("/user/queue/chat/open-rooms/42")]
    [InlineData("/topic/unrelated")]
    [InlineData("/queue/chat/read")]
    [InlineData("/user/someone/queue/chat/read")]
    public async Task Unauthorized_or_unknown_subscription_destination_is_rejected(string destination)
    {
        // 준비
        await using var host = await ChatRealtimeTestHost.StartAsync();
        using var client = await host.ConnectAsync();

        // 실행
        await client.SendAsync($"SUBSCRIBE\nid:denied\ndestination:{destination}\n\n\0");

        // 검증
        Assert.StartsWith("ERROR\n", await client.ReceiveAsync());
        Assert.Empty(host.Ports.Sent);
    }

    // 잘못된 JSON과 지원하지 않는 메시지 필드를 개인 오류로 돌려주고 메시지 포트나 연결 상태에 영향을 주지 않는지 확인한다.
    [Theory]
    [InlineData("{}")]
    [InlineData("{\"content\":null}")]
    [InlineData("{\"content\":\"   \"}")]
    [InlineData("{\"content\":[]}")]
    [InlineData("{\"content\":{}}")]
    [InlineData("invalid-json")]
    public async Task Invalid_message_body_never_calls_message_port(string body)
    {
        // 준비
        await using var host = await ChatRealtimeTestHost.StartAsync();
        using var client = await host.ConnectAsync();
        await client.SubscribeAsync("errors", "/user/queue/errors");

        // 실행
        await client.SendAsync($"SEND\ndestination:/app/chat/rooms/41/messages\n\n{body}\0");

        // 검증
        var response = await client.ReceiveAsync();
        Assert.StartsWith("MESSAGE\n", response);
        Assert.Contains("CHAT_WEBSOCKET_INTERNAL_ERROR", response);
        Assert.Empty(host.Ports.Sent);
        await client.AssertBarrierAsync("connection-remains-open");
    }

    // 기존 Java 입력 계약에 따른 스칼라 문자열 변환과 공백 판단이 메시지 포트에 전달되는 값에서 유지되는지 확인한다.
    [Theory]
    [InlineData("3", "3")]
    [InlineData("-2.5e+3", "-2.5e+3")]
    [InlineData("true", "true")]
    [InlineData("false", "false")]
    [InlineData("\"\\u00a0\"", "\u00a0")]
    [InlineData("\"\\u2003\"", "\u2003")]
    public async Task Legacy_String_scalar_coercion_and_Java_trim_validation_are_preserved(string jsonValue, string expected)
    {
        // 준비
        await using var host = await ChatRealtimeTestHost.StartAsync();
        using var client = await host.ConnectAsync();

        // 실행
        await client.SendAsync($"SEND\ndestination:/app/chat/rooms/41/messages\nreceipt:coercion\n\n{{\"content\":{jsonValue}}}\0");
        var response = await client.ReceiveAsync();

        // 검증: Application의 normalization은 port 구현 책임이다. 여기서는 원본 DTO 입력을 보존한다.
        Assert.Contains("receipt-id:coercion\n", response);
        Assert.Equal(expected, Assert.Single(host.Ports.Sent).Content);
    }

    // 5,000자의 경계는 송신을 허용하고 5,001자는 앱 메시지 포트에 도달하기 전에 거절하는지 확인한다.
    [Theory]
    [InlineData(5000, true)]
    [InlineData(5001, false)]
    public async Task Raw_message_length_limit_is_enforced_before_Application(int length, bool allowed)
    {
        // 준비
        await using var host = await ChatRealtimeTestHost.StartAsync();
        using var client = await host.ConnectAsync();
        await client.SubscribeAsync("errors", "/user/queue/errors");
        var content = new string('x', length);

        // 실행
        await client.SendAsync($"SEND\ndestination:/app/chat/rooms/41/messages\nreceipt:length\n\n{{\"content\":\"{content}\"}}\0");
        var response = await client.ReceiveAsync();

        // 검증
        Assert.StartsWith(allowed ? "RECEIPT\n" : "MESSAGE\n", response);
        Assert.Equal(allowed ? 1 : 0, host.Ports.Sent.Count);
    }

    // 업무 예외를 공통 형식의 개인 오류로 전달하고 웹소켓으로 계속 프레임을 받을 수 있는지 확인한다.
    [Fact]
    public async Task Application_business_failure_uses_private_error_envelope_and_preserves_connection()
    {
        // 준비
        await using var host = await ChatRealtimeTestHost.StartAsync();
        host.Ports.SendFailure = new ChatMessageException("합성 업무 실패", "SYNTHETIC_REASON");
        using var client = await host.ConnectAsync();
        await client.SubscribeAsync("errors", "/user/queue/errors");

        // 실행
        await client.SendAsync("SEND\ndestination:/app/chat/rooms/41/messages\n\n{\"content\":\"synthetic\"}\0");
        var response = await client.ReceiveAsync();
        // STOMP 헤더를 먼저 떼고 JSON 본문을 해석해 업무 오류 코드와 벽시계 값을 비교한다.
        using var json = JsonDocument.Parse(response[(response.IndexOf("\n\n", StringComparison.Ordinal) + 2)..^1]);

        // 검증: 원본 WS business envelope은 개별 내부 errorCode 대신 공통 code를 사용한다.
        Assert.StartsWith("MESSAGE\n", response);
        Assert.Equal("chat.error", json.RootElement.GetProperty("eventType").GetString());
        Assert.Equal("CHAT_WEBSOCKET_BUSINESS_ERROR", json.RootElement.GetProperty("errorCode").GetString());
        Assert.Equal("합성 업무 실패", json.RootElement.GetProperty("message").GetString());
        Assert.Equal(FixedReadTimeProvider.Now, json.RootElement.GetProperty("occurredAt").GetDateTimeOffset());
        Assert.Empty(host.Ports.Sent);
        await client.AssertBarrierAsync("business-error-open");
    }

    // 방 접근 또는 메시지 포트를 등록하지 않은 상태에서는 메시지를 처리하지 않고 대응하는 오류를 반환하는지 확인한다.
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Missing_production_access_or_message_adapter_fails_closed(bool registerAccess, bool registerSender)
    {
        // 준비
        await using var host = await ChatRealtimeTestHost.StartAsync(registerAccess, registerSender);
        using var client = await host.ConnectAsync();
        await client.SubscribeAsync("errors", "/user/queue/errors");

        // 실행
        await client.SendAsync("SEND\ndestination:/app/chat/rooms/41/messages\n\n{\"content\":\"synthetic\"}\0");

        // 검증
        Assert.StartsWith(registerAccess ? "MESSAGE\n" : "ERROR\n", await client.ReceiveAsync());
        Assert.Empty(host.Ports.Sent);
    }

    // 세션을 기록한 뒤 연결 과정이 실패해도 기록한 동일 세션의 종료 처리가 완료되는지 확인한다.
    [Fact]
    public async Task Partial_session_registration_failure_still_cleans_up_same_session()
    {
        // 준비
        await using var host = await ChatRealtimeTestHost.StartAsync();
        host.Ports.FailAfterSessionRegistration = true;
        using var client = await host.OpenAsync();

        // 실행
        await client.SendAsync($"CONNECT\naccept-version:1.2\nAuthorization:Bearer {host.CreateToken()}\n\n\0");
        var response = await client.ReceiveAsync();
        // 서버가 정리를 완료했다는 신호를 받은 다음에만 연결과 정리의 세션 ID를 비교한다.
        await host.Ports.DisconnectObserved.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // 검증
        Assert.StartsWith("ERROR\n", response);
        Assert.Equal(Assert.Single(host.Ports.Connected), Assert.Single(host.Ports.Disconnected));
    }

    // DISCONNECT 영수증을 읽을 수 있고 처음 등록한 동일 세션이 종료되는지 확인한다.
    [Fact]
    public async Task DISCONNECT_receipt_precedes_socket_close_and_lifecycle_cleanup()
    {
        // 준비
        await using var host = await ChatRealtimeTestHost.StartAsync();
        using var client = await host.ConnectAsync();

        // 실행
        await client.SendAsync("DISCONNECT\nreceipt:bye\n\n\0");
        var receipt = await client.ReceiveAsync();
        await host.Ports.DisconnectObserved.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // 검증
        Assert.Contains("receipt-id:bye\n", receipt);
        Assert.Equal(Assert.Single(host.Ports.Connected), Assert.Single(host.Ports.Disconnected));
    }
}
