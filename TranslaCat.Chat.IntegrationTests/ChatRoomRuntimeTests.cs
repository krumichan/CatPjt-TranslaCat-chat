using System.Data.Common;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using TranslaCat.Chat.Application.Rooms;
using TranslaCat.Chat.Infrastructure.Persistence;
using TranslaCat.Chat.Infrastructure.Persistence.Entities;
using TranslaCat.Chat.Infrastructure.Persistence.Repositories;

namespace TranslaCat.Chat.IntegrationTests;

[Collection(ChatMySqlCollection.Name)]
public sealed class ChatRoomRuntimeTests(ChatMySqlFixture fixture)
{
    [Fact]
    public async Task CreateDirect_ReusesManualRoomAndDoesNotReuseFriendRoom()
    {
        // 준비
        long owner = Random.Shared.NextInt64(1000000, 2000000);
        long target = owner + 1;
        await using var host = await HostAsync();

        // 실행
        var first = await CreateAsync(host, owner, $"{{\"roomType\":\"DIRECT\",\"name\":\"ignored\",\"memberUserIds\":[\"{target}\",{target}]}}");
        var second = await CreateAsync(host, owner, $"{{\"roomType\":0,\"memberUserIds\":[{target}]}}");

        // 검증
        var roomId = first.GetProperty("id").GetInt64();
        Assert.Equal(roomId, second.GetProperty("id").GetInt64());
        Assert.Equal(JsonValueKind.Null, first.GetProperty("name").ValueKind);
        Assert.Equal("MANUAL", first.GetProperty("sourceType").GetString());
        Assert.Equal("OWNER", first.GetProperty("myRole").GetString());
        Assert.Equal(2, first.GetProperty("memberCount").GetInt64());
        Assert.True(first.GetProperty("roomLanguageSettingApplied").GetBoolean());

        // 실행 / 검증 — source type이 다른 DIRECT를 MANUAL 재사용 대상으로 취급하지 않는다.
        await using (var context = await fixture.Contexts.CreateDbContextAsync())
        {
            await context.ChatRooms.Where(room => room.Id == roomId).ExecuteUpdateAsync(setters => setters.SetProperty(room => room.SourceType, "FRIEND"));
        }
        var third = await CreateAsync(host, owner, $"{{\"roomType\":\"DIRECT\",\"memberUserIds\":[{target}]}}");
        Assert.NotEqual(roomId, third.GetProperty("id").GetInt64());
    }

    [Fact]
    public async Task GroupCreate_PreservesNamesLanguageSnapshotAndAtomicMemberships()
    {
        // 준비
        long owner = Random.Shared.NextInt64(2000001, 3000000);
        await using (var context = await fixture.Contexts.CreateDbContextAsync())
        {
            context.UserChatLanguageSettings.Add(new UserChatLanguageSettingEntity
            {
                UserId = owner,
                OriginalLanguageCode = "en",
                TranslationLanguageCode = "ko",
                ShowOriginal = false,
                CreatedAt = ChatMySqlFixture.Epoch,
                UpdatedAt = ChatMySqlFixture.Epoch
            });
            await context.SaveChangesAsync();
        }
        await using var host = await HostAsync();

        // 실행
        var room = await CreateAsync(host, owner, $"{{\"roomType\":\" GROUP \",\"name\":\"  합성 그룹  \",\"description\":null,\"memberUserIds\":[{owner + 1},{owner + 2},{owner + 1}]}}");

        // 검증
        Assert.Equal("  합성 그룹  ", room.GetProperty("name").GetString());
        Assert.Equal("en", room.GetProperty("originalLanguageCode").GetString());
        Assert.Equal(3, room.GetProperty("memberCount").GetInt64());
        var roomId = room.GetProperty("id").GetInt64();
        await using var read = await fixture.Contexts.CreateDbContextAsync();
        var members = await read.ChatRoomMembers.Where(member => member.ChatRoomId == roomId).ToListAsync();
        Assert.Equal(3, members.Count);
        Assert.False(members.Single(member => member.UserId == owner).ShowOriginal);
        Assert.All(members, member => Assert.Null(member.LastReadMessageId));
    }

    [Theory]
    [InlineData("{\"roomType\":\"OPEN\",\"memberUserIds\":[22]}", 400)]
    [InlineData("{\"roomType\":\"DIRECT\",\"memberUserIds\":[22,23]}", 400)]
    [InlineData("{\"roomType\":\"GROUP\",\"memberUserIds\":[]}", 400)]
    [InlineData("{\"roomType\":\"GROUP\",\"memberUserIds\":[21]}", 400)]
    [InlineData("{\"roomType\":\"DIRECT\",\"memberUserIds\":null}", 500)]
    [InlineData("{\"roomType\":\"UNKNOWN\",\"memberUserIds\":[22]}", 500)]
    public async Task Create_InvalidContractsFailBeforeAnyRoomWrite(string json, int expectedStatus)
    {
        // 준비
        await using var host = await HostAsync();
        await using var read = await fixture.Contexts.CreateDbContextAsync();
        var before = await read.ChatRooms.CountAsync();

        // 실행
        using var request = Request(host, 21, HttpMethod.Post, "/api/v1/chat/rooms", json);
        using var response = await host.Client.SendAsync(request);

        // 검증
        Assert.Equal(expectedStatus, (int)response.StatusCode);
        Assert.Equal(before, await read.ChatRooms.CountAsync());
    }

    [Fact]
    public async Task MissingAccountAdapter_FailsClosedBeforeRoomCreation()
    {
        // 준비
        await using var host = await ChatRuntimeTestHost.StartAsync(fixture, Prefix());
        await using var read = await fixture.Contexts.CreateDbContextAsync();
        var before = await read.ChatRooms.CountAsync();

        // 실행
        using var request = Request(host, 99, HttpMethod.Post, "/api/v1/chat/rooms", "{\"roomType\":\"GROUP\",\"memberUserIds\":[100]}");
        using var response = await host.Client.SendAsync(request);

        // 검증
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(before, await read.ChatRooms.CountAsync());
    }

    [Fact]
    public async Task ListAndDetail_FilterInactiveMembershipAndClosedOpenRoomButKeepUnread()
    {
        // 준비
        long owner = Random.Shared.NextInt64(3000001, 4000000);
        var group = await fixture.SeedReadRoomAsync("GROUP", owner);
        var open = await fixture.SeedReadRoomAsync("OPEN", owner);
        await using (var context = await fixture.Contexts.CreateDbContextAsync())
        {
            context.OpenChatRooms.Add(new OpenChatRoomEntity
            {
                ChatRoomId = open.RoomId,
                Status = "CLOSED",
                Visibility = "PUBLIC",
                MaxMemberCount = 10,
                CreatedAt = ChatMySqlFixture.Epoch,
                UpdatedAt = ChatMySqlFixture.Epoch
            });
            await context.SaveChangesAsync();
        }
        await using var host = await HostAsync();

        // 실행
        using var request = Request(host, owner, HttpMethod.Get, "/api/v1/chat/rooms");
        using var response = await host.Client.SendAsync(request);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        // 검증 — 목록은 종료 OPEN을 제외한다. 남은 실제 SENT 타인 메시지 두 개를 집계한다.
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var listed = Assert.Single(json.RootElement.GetProperty("body").GetProperty("chatRooms").EnumerateArray());
        Assert.Equal(group.RoomId, listed.GetProperty("id").GetInt64());
        Assert.Equal(2, listed.GetProperty("unreadCount").GetInt64());
        using var denied = Request(host, owner + 88, HttpMethod.Get, $"/api/v1/chat/rooms/{group.RoomId}");
        Assert.Equal(HttpStatusCode.BadRequest, (await host.Client.SendAsync(denied)).StatusCode);
    }

    [Fact]
    public async Task List_aggregates_unread_across_rooms_and_batches_repeated_friend_partner()
    {
        // 준비: 세 방 중 두 친구 방은 같은 상대를 갖고, 나머지는 읽음 cursor가 전진해 있다.
        long owner = Random.Shared.NextInt64(4000001, 5000000);
        long partner = owner + 1;
        var first = await fixture.SeedReadRoomAsync("DIRECT", owner);
        var second = await fixture.SeedReadRoomAsync("DIRECT", owner);
        var group = await fixture.SeedReadRoomAsync("GROUP", owner);
        await using (var context = await fixture.Contexts.CreateDbContextAsync())
        {
            await context.ChatRooms.Where(room => room.Id == first.RoomId || room.Id == second.RoomId)
                .ExecuteUpdateAsync(setters => setters.SetProperty(room => room.SourceType, "FRIEND"));
            await context.ChatRoomMembers.Where(member => member.Id == group.MemberId)
                .ExecuteUpdateAsync(setters => setters.SetProperty(member => member.LastReadMessageId, group.FirstId));
            context.ChatRoomMembers.AddRange(new ChatRoomMemberEntity
            {
                ChatRoomId = first.RoomId, UserId = partner, Role = "MEMBER",
                JoinedAt = ChatMySqlFixture.Epoch, CreatedAt = ChatMySqlFixture.Epoch, UpdatedAt = ChatMySqlFixture.Epoch
            }, new ChatRoomMemberEntity
            {
                ChatRoomId = second.RoomId, UserId = partner, Role = "MEMBER",
                JoinedAt = ChatMySqlFixture.Epoch, CreatedAt = ChatMySqlFixture.Epoch, UpdatedAt = ChatMySqlFixture.Epoch
            });
            await context.SaveChangesAsync();
        }
        var accounts = new SyntheticAccounts();
        await using var host = await ChatRuntimeTestHost.StartAsync(fixture, Prefix(),
            configure: services => services.AddSingleton<IChatRoomAccountReader>(accounts));

        // 실행
        using var request = Request(host, owner, HttpMethod.Get, "/api/v1/chat/rooms");
        using var response = await host.Client.SendAsync(request);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        // 검증: SQL 집계는 방마다 분리되고 Core 대상은 중복 없이 한 묶음이다.
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var rooms = json.RootElement.GetProperty("body").GetProperty("chatRooms").EnumerateArray()
            .ToDictionary(item => item.GetProperty("id").GetInt64());
        Assert.Equal(3, rooms.Count);
        Assert.Equal(2, rooms[first.RoomId].GetProperty("unreadCount").GetInt64());
        Assert.Equal(2, rooms[second.RoomId].GetProperty("unreadCount").GetInt64());
        Assert.Equal(1, rooms[group.RoomId].GetProperty("unreadCount").GetInt64());
        Assert.Equal(2, rooms[first.RoomId].GetProperty("memberCount").GetInt64());
        Assert.Equal(1, accounts.BatchCalls);
        Assert.Equal(new[] { partner }, accounts.LastBatch);
    }

    [Fact]
    public async Task List_SQL_read_count_is_constant_as_room_count_grows()
    {
        // 준비: 실제 MySQL과 interceptor로 방 한 개의 조회 수를 먼저 측정한다.
        long owner = Random.Shared.NextInt64(5000001, 6000000);
        await fixture.SeedReadRoomAsync("GROUP", owner);
        var counter = new CountingReaderInterceptor();
        var options = new DbContextOptionsBuilder<ChatDbContext>()
            .UseMySQL(fixture.ConnectionString).AddInterceptors(counter).Options;
        var store = new EfChatRoomStore(new PooledDbContextFactory<ChatDbContext>(options));
        await store.ListAsync(owner, default);
        counter.Reset();

        // 실행: 같은 계정의 방을 네 개로 늘리고 두 목록을 같은 저장소로 읽는다.
        var single = await store.ListAsync(owner, default);
        var oneRoomReads = counter.ReadCount;
        for (var index = 0; index < 3; index++)
        {
            await fixture.SeedReadRoomAsync("GROUP", owner);
        }
        counter.Reset();
        var many = await store.ListAsync(owner, default);
        var fourRoomReads = counter.ReadCount;

        // 검증: 방 수가 늘어도 SQL 읽기 횟수는 늘지 않는다.
        Assert.Single(single);
        Assert.Equal(4, many.Count);
        Assert.Equal(oneRoomReads, fourRoomReads);
        Assert.InRange(fourRoomReads, 1, 4);
    }

    private async Task<ChatRuntimeTestHost> HostAsync()
    {
        return await ChatRuntimeTestHost.StartAsync(fixture, Prefix(),
        configure: services => services.AddSingleton<IChatRoomAccountReader, SyntheticAccounts>());
    }

    private static string Prefix()
    {
        return "translacat:chat:test:" + Environment.GetEnvironmentVariable("CHAT_TEST_RUN_ID") + ":rooms:" + Guid.NewGuid().ToString("N");
    }

    private static HttpRequestMessage Request(ChatRuntimeTestHost host, long userId, HttpMethod method, string path, string? json = null)
    {
        var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", host.CreateToken(userId));
        if (json is not null)
        {
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }

        return request;
    }
    private static async Task<JsonElement> CreateAsync(ChatRuntimeTestHost host, long userId, string json)
    {
        using var request = Request(host, userId, HttpMethod.Post, "/api/v1/chat/rooms", json);
        using var response = await host.Client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(201, document.RootElement.GetProperty("resultCode").GetInt32());
        return document.RootElement.GetProperty("body").Clone();
    }
    private sealed class SyntheticAccounts : IChatRoomAccountReader
    {
        public int BatchCalls { get; private set; }
        public IReadOnlyList<long> LastBatch { get; private set; } = [];

        public Task EnsureUserExistsAsync(long? userId, CancellationToken cancellationToken)
        {
            return userId is null
            ? Task.FromException(new ChatRoomException("사용자를 찾을 수 없습니다.")) : Task.CompletedTask;
        }

        public Task<string> GetAuditIdentityAsync(long userId, CancellationToken cancellationToken)
        {
            return Task.FromResult($"USER:{userId}");
        }

        public Task<ChatDirectPartner> GetDirectPartnerAsync(long userId, CancellationToken cancellationToken)
        {
            return Task.FromResult(new ChatDirectPartner(userId, "synthetic", "합성 사용자", null, null, null, null));
        }

        public async Task<IReadOnlyDictionary<long, ChatDirectPartner>> GetDirectPartnersAsync(
            IReadOnlyList<long> userIds, CancellationToken cancellationToken)
        {
            BatchCalls++;
            LastBatch = userIds.ToArray();
            var partners = new Dictionary<long, ChatDirectPartner>();
            foreach (var userId in userIds)
            {
                partners.Add(userId, await GetDirectPartnerAsync(userId, cancellationToken));
            }

            return partners;
        }
    }

    private sealed class CountingReaderInterceptor : DbCommandInterceptor
    {
        private int readCount;
        public int ReadCount => Volatile.Read(ref readCount);

        // 앞선 목록 조회 뒤 다음 조회의 SQL 횟수만 잰다.
        public void Reset()
        {
            Interlocked.Exchange(ref readCount, 0);
        }

        /// <summary>실제 MySQL SELECT reader 실행 수를 센다. 트랜잭션 제어는 제외한다.</summary>
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase))
            {
                Interlocked.Increment(ref readCount);
            }

            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
