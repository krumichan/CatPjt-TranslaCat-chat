using System.Collections.Concurrent;
using System.Globalization;
using System.Net.WebSockets;
using System.Text.Json;
using TranslaCat.Chat.Application.Realtime;
using TranslaCat.Chat.Api.Safety;
using TranslaCat.Chat.Application.Core;

namespace TranslaCat.Chat.Api.Realtime;

public sealed class ChatRealtimeBroker(IServiceScopeFactory scopeFactory)
{
    private readonly ConcurrentDictionary<string, ChatRealtimeConnection> connections = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<ChatRealtimeTarget>> subscriptionsByDestination = new(StringComparer.Ordinal);
    private readonly object subscriptionGate = new();

    internal void Register(ChatRealtimeConnection connection)
    {
        lock (subscriptionGate)
        {
            connections.TryAdd(connection.SessionId, connection);
        }
    }

    internal void Remove(ChatRealtimeConnection connection)
    {
        lock (subscriptionGate)
        {
            if (!connections.TryGetValue(connection.SessionId, out var current) || !ReferenceEquals(current, connection))
                return;

            foreach (var subscription in connection.Subscriptions.Values.ToArray())
            {
                RemoveSubscriptionCore(connection, subscription);
            }
            connections.TryRemove(connection.SessionId, out _);
        }
    }

    internal bool Subscribe(ChatRealtimeConnection connection, ChatRealtimeSubscription subscription)
    {
        lock (subscriptionGate)
        {
            if (!connections.TryGetValue(connection.SessionId, out var current)
                || !ReferenceEquals(current, connection)
                || connection.Subscriptions.Count >= 128
                || !connection.Subscriptions.TryAdd(subscription.Id, subscription))
                return false;

            if (!subscriptionsByDestination.TryGetValue(subscription.Destination, out var targets))
            {
                targets = [];
                subscriptionsByDestination.Add(subscription.Destination, targets);
            }
            targets.Add(new(connection, subscription));
            return true;
        }
    }

    internal void Unsubscribe(ChatRealtimeConnection connection, string id, ChatRealtimeSubscription? expected = null)
    {
        lock (subscriptionGate)
        {
            if (connection.Subscriptions.TryGetValue(id, out var subscription)
                && (expected is null || ReferenceEquals(expected, subscription)))
            {
                RemoveSubscriptionCore(connection, subscription);
            }
        }
    }

    private void RemoveSubscriptionCore(ChatRealtimeConnection connection, ChatRealtimeSubscription subscription)
    {
        connection.Subscriptions.TryRemove(subscription.Id, out _);
        if (subscriptionsByDestination.TryGetValue(subscription.Destination, out var targets))
        {
            targets.Remove(new(connection, subscription));
            if (targets.Count == 0)
                subscriptionsByDestination.Remove(subscription.Destination);
        }
    }

    private ChatRealtimeTarget[] Snapshot(string destination)
    {
        lock (subscriptionGate)
        {
            return subscriptionsByDestination.TryGetValue(destination, out var targets) ? targets.ToArray() : [];
        }
    }

    public Task PublishRoomAsync(long roomId, string json, CancellationToken cancellationToken = default)
    {
        return PublishRoomCoreAsync(roomId, json, false, cancellationToken);
    }

    public Task PublishRoomClosureAsync(long roomId, string json, CancellationToken cancellationToken = default)
    {
        using var payload = JsonDocument.Parse(json);
        if (payload.RootElement.GetProperty("eventType").GetString() != "chat.room.closed"
            || payload.RootElement.GetProperty("roomId").GetInt64() != roomId)
        {
            throw new JsonException("Invalid room closure payload.");
        }
        return PublishRoomCoreAsync(roomId, json, true, cancellationToken);
    }

    private async Task PublishRoomCoreAsync(long roomId, string json, bool closureOnly, CancellationToken cancellationToken)
    {
        var destination = $"/topic/chat/rooms/{roomId.ToString(CultureInfo.InvariantCulture)}";
        var deliveries = new List<Task>();
        foreach (var target in Snapshot(destination))
        {
            var connection = target.Connection;
            var subscription = target.Subscription;
            deliveries.Add(DeliverRoomTargetAsync(connection, subscription));

            async Task DeliverRoomTargetAsync(ChatRealtimeConnection receiver, ChatRealtimeSubscription activeSubscription)
            {
                try
                {
                    // 수신 연결의 큐에서 순서를 정하고 실제 socket 전송 직전에 접근권을 다시 읽는다.
                    await DeliverAsync(receiver, activeSubscription, async sendToken =>
                    {
                        try
                        {
                            await using var scope = scopeFactory.CreateAsyncScope();
                            var access = scope.ServiceProvider.GetRequiredService<IChatRealtimeAccess>();
                            var content = scope.ServiceProvider.GetService<ChatRealtimeContentPolicy>();
                            if (content is not null)
                                await content.RequireActiveAsync(receiver.UserId, sendToken);
                            if (closureOnly)
                            {
                                await access.ValidateRoomClosureDeliveryAsync(receiver.UserId, roomId, sendToken);
                                return json;
                            }

                            await access.ValidateRoomAccessAsync(receiver.UserId, roomId, sendToken);
                            return content is null ? json : await content.PrepareAsync(receiver.UserId, roomId, json, sendToken);
                        }
                        catch (OperationCanceledException) when (sendToken.IsCancellationRequested) { throw; }
                        catch (ChatCoreUnavailableException)
                        {
                            // 관계 조회 장애는 내용을 보내지 않되 구독을 영구 해제하지 않는다.
                            return null;
                        }
                        catch (Exception)
                        {
                            Unsubscribe(receiver, activeSubscription.Id, activeSubscription);
                            return null;
                        }
                    }, cancellationToken);
                }
                finally
                {
                    if (closureOnly)
                        Unsubscribe(receiver, activeSubscription.Id, activeSubscription);
                }
            }
        }

        // 한 수신자의 지연이 다른 연결의 권한 검사와 전송 시작을 막지 않는다.
        await Task.WhenAll(deliveries);
    }

    public async Task PublishUserAsync(string email, string queue, string json, CancellationToken cancellationToken = default)
    {
        if (!ChatRealtimeDestination.TryParseSubscription("/user" + queue, out var destination) || destination.IsRoomTopic)
        {
            throw new ArgumentException("Unsupported CHAT user queue.", nameof(queue));
        }

        // 내부 publisher가 정한 수신자에게만 보낸다. 강퇴 알림도 전달해야 하므로 private queue는 재가입을 요구하지 않는다.
        var deliveries = new List<Task>();
        foreach (var target in Snapshot("/user" + queue))
        {
            var connection = target.Connection;
            if (!string.Equals(connection.Email, email, StringComparison.Ordinal))
                continue;

            var subscription = target.Subscription;
            deliveries.Add(DeliverAsync(connection, subscription, async sendToken =>
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                var content = scope.ServiceProvider.GetService<ChatRealtimeContentPolicy>();
                if (content is null)
                    return json;

                try
                {
                    await content.RequireActiveAsync(connection.UserId, sendToken);
                    return await content.PreparePrivateAsync(connection.UserId, json, sendToken);
                }
                catch (OperationCanceledException) when (sendToken.IsCancellationRequested) { throw; }
                catch (Exception)
                {
                    connection.StopPublishing();
                    connection.Socket.Abort();
                    return null;
                }
            }, cancellationToken));
        }

        await Task.WhenAll(deliveries);
    }

    private static async Task DeliverAsync(ChatRealtimeConnection connection, ChatRealtimeSubscription subscription,
        Func<CancellationToken, Task<string?>> prepare, CancellationToken cancellationToken)
    {
        if (!connection.Subscriptions.TryGetValue(subscription.Id, out var current)
            || !ReferenceEquals(current, subscription))
        {
            return;
        }

        try
        {
            await connection.QueuePreparedAsync("MESSAGE", new Dictionary<string, string>
            {
                ["destination"] = subscription.Destination,
                ["subscription"] = subscription.Id,
                ["message-id"] = Guid.NewGuid().ToString("N"),
                ["content-type"] = "application/json"
            }, async token =>
            {
                if (!connection.Subscriptions.TryGetValue(subscription.Id, out var active)
                    || !ReferenceEquals(active, subscription))
                {
                    return null;
                }

                var body = await prepare(token);
                // 준비 중 해제된 구독에는 지연된 snapshot을 보내지 않는다.
                return connection.Subscriptions.TryGetValue(subscription.Id, out active)
                    && ReferenceEquals(active, subscription)
                    ? body : null;
            }, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is WebSocketException or ObjectDisposedException or InvalidOperationException or OperationCanceledException)
        {
            connection.Socket.Abort();
        }
    }
}

internal sealed record ChatRealtimeSubscription(string Id, string Destination);
internal sealed record ChatRealtimeTarget(ChatRealtimeConnection Connection, ChatRealtimeSubscription Subscription);

internal sealed class ChatRealtimeConnection(WebSocket socket, long userId, string email)
{
    private const int MaxPendingMessages = 128;
    private readonly SemaphoreSlim sendLock = new(1, 1);
    private readonly object deliveryGate = new();
    private Task deliveryTail = Task.CompletedTask;
    private int pendingMessages;
    private int closing;
    public string SessionId { get; } = Guid.NewGuid().ToString("N");
    public WebSocket Socket { get; } = socket;
    public long UserId { get; } = userId;
    public string Email { get; } = email;
    public ConcurrentDictionary<string, ChatRealtimeSubscription> Subscriptions { get; } = new(StringComparer.Ordinal);

    public void StopPublishing()
    {
        Interlocked.Exchange(ref closing, 1);
    }

    public Task SendAsync(string command, IReadOnlyDictionary<string, string>? headers, string body, CancellationToken cancellationToken)
        => SendPreparedAsync(command, headers, _ => Task.FromResult<string?>(body), cancellationToken);

    /// <summary>연결별 전달 순서를 유지하며 지연 수신자의 대기량을 제한한다.</summary>
    public Task QueuePreparedAsync(string command, IReadOnlyDictionary<string, string>? headers,
        Func<CancellationToken, Task<string?>> prepare, CancellationToken cancellationToken)
    {
        lock (deliveryGate)
        {
            if (Volatile.Read(ref closing) != 0)
                return Task.CompletedTask;

            // 느린 연결의 대기열만 끊고 다른 수신자의 전달은 계속한다.
            if (pendingMessages >= MaxPendingMessages)
            {
                StopPublishing();
                Socket.Abort();
                return Task.CompletedTask;
            }

            pendingMessages++;
            var delivery = RunQueuedAsync(deliveryTail, command, headers, prepare, cancellationToken);
            deliveryTail = delivery;
            return delivery;
        }
    }

    private async Task RunQueuedAsync(Task previous, string command, IReadOnlyDictionary<string, string>? headers,
        Func<CancellationToken, Task<string?>> prepare, CancellationToken cancellationToken)
    {
        // lock 안에서는 준비·전송을 시작하지 않고 이전 메시지의 종료를 기다린다.
        await Task.Yield();
        try
        {
            try
            {
                // 호출자가 취소되어도 앞선 항목이 끝나기 전에는 순서 체인을 완료하지 않는다.
                await previous;
            }
            catch (Exception)
            {
                // 앞선 전달 실패가 다음 이벤트의 순서 대기를 영구 중단하지 않는다.
            }

            cancellationToken.ThrowIfCancellationRequested();
            await SendPreparedAsync(command, headers, prepare, cancellationToken);
        }
        finally
        {
            lock (deliveryGate)
            {
                pendingMessages--;
            }
        }
    }

    public async Task SendPreparedAsync(string command, IReadOnlyDictionary<string, string>? headers,
        Func<CancellationToken, Task<string?>> prepare, CancellationToken cancellationToken)
    {
        // 동일 socket의 동시에 발생한 room/user 이벤트와 receipt를 하나씩 보낸다.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        await sendLock.WaitAsync(timeout.Token);
        try
        {
            if (command == "MESSAGE" && Volatile.Read(ref closing) != 0)
            {
                return;
            }

            string? body = await prepare(timeout.Token);
            if (body is null)
                return;
            if (command == "MESSAGE" && Volatile.Read(ref closing) != 0)
                return;

            var bytes = ChatStompEncoder.Encode(command, headers, body);
            await Socket.SendAsync(bytes.AsMemory(), WebSocketMessageType.Text, true, timeout.Token);
        }
        finally
        {
            sendLock.Release();
        }
    }

    public async Task CloseOutputAsync(WebSocketCloseStatus status, string description, CancellationToken cancellationToken)
    {
        StopPublishing();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        await sendLock.WaitAsync(timeout.Token);
        try
        {
            await Socket.CloseOutputAsync(status, description, timeout.Token);
        }
        finally
        {
            sendLock.Release();
        }
    }
}

internal sealed record ChatRealtimeDestination(long? RoomId, bool IsRoomTopic)
{
    public static bool TryParseSubscription(string value, out ChatRealtimeDestination destination)
    {
        destination = new(null, false);
        if (value is "/user/queue/chat/read" or "/user/queue/chat/notifications" or "/user/queue/errors")
        {
            return true;
        }
        if (TryParseId(value, "/topic/chat/rooms/", "", out var roomId))
        {
            destination = new(roomId, true);
            return true;
        }
        if (TryParseId(value, "/user/queue/chat/open-rooms/", "", out roomId))
        {
            destination = new(roomId, false);
            return true;
        }
        return false;
    }

    public static bool TryParseSend(string value, out long roomId)
    {
        return TryParseId(value, "/app/chat/rooms/", "/messages", out roomId);
    }

    private static bool TryParseId(string value, string prefix, string suffix, out long roomId)
    {
        roomId = 0;
        if (!value.StartsWith(prefix, StringComparison.Ordinal) || !value.EndsWith(suffix, StringComparison.Ordinal)
            || value.Length <= prefix.Length + suffix.Length)
        {
            return false;
        }

        var number = value.AsSpan(prefix.Length, value.Length - prefix.Length - suffix.Length);
        return long.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out roomId) && roomId > 0;
    }
}
