using System.Globalization;
using Microsoft.Data.Sqlite;
using AgentCue.Collectors.Notifications;
using AgentCue.Core.Config;

namespace AgentCue.Collectors.Tests;

/// <summary>
/// 针对真实 SQLite 数据库的集成测试：使用 Windows 10/11 上 <c>wpndatabase.db</c> 的原始建表语句，
/// 覆盖基线隔离、增量采集、无效载荷过滤与"数据库后到达"的自动恢复。
/// </summary>
public sealed class WpnDatabaseNotificationFeedProviderTests : IDisposable
{
    /// <summary>Windows 真实 <c>NotificationHandler</c> 结构（含 <c>RecordId</c> 主键与 <c>PrimaryId</c>）。</summary>
    private const string HandlerDdl = """
        CREATE TABLE [NotificationHandler] (
            [RecordId] INTEGER PRIMARY KEY,
            [PrimaryId] TEXT NOT NULL COLLATE NOCASE,
            [WNSId] TEXT COLLATE NOCASE,
            [HandlerType] TEXT,
            [WNFEventName] INT64,
            [SystemDataPropertySet] BLOB,
            [CreatedTime] DATETIME,
            [ModifiedTime] DATETIME,
            [ParentId] TEXT COLLATE NOCASE,
            [ContainerSid] TEXT COLLATE NOCASE
        );
        """;

    /// <summary>Windows 真实 <c>Notification</c> 结构：注意没有 <c>PrimaryId</c> 列。</summary>
    private const string NotificationDdl = """
        CREATE TABLE [Notification] (
            [Order] INTEGER NOT NULL PRIMARY KEY,
            [Id] INTEGER NOT NULL,
            [HandlerId] INTEGER CONSTRAINT[NotificationToHandler]
                REFERENCES[NotificationHandler]([RecordId]) ON DELETE CASCADE ON UPDATE CASCADE,
            [ActivityId] GUID,
            [Type] TEXT NOT NULL,
            [Payload] BLOB,
            [Tag] TEXT,
            [Group] TEXT,
            [ExpiryTime] INT64,
            [ArrivalTime] INT64,
            [DataVersion] INT64 DEFAULT '0',
            [PayloadType] TEXT NOT NULL,
            [BootId] INT64 DEFAULT '0',
            [ExpiresOnReboot] BOOLEAN DEFAULT 'FALSE',
            UNIQUE([Id]) ON CONFLICT REPLACE
        );
        """;

    private const string WorkBuddyToast = """
        <toast launch="workbuddy://task-notification?sessionId=2b80eae4-f285-4964-8d47-24f2666c6a69" activationType="protocol">
          <visual><binding template="ToastGeneric">
            <text>任务已完成</text><text>计算1到100相加之和的公式</text>
          </binding></visual><audio silent="true"/>
        </toast>
        """;

    private const string ChromeGeminiToast = """
        <toast launch="0|1|Default|Chrome|0|https://gemini.google.com/|n#https://gemini.google.com#B4FE81C21EF48F7C30D731FBDEA01F86"
               scenario="reminder" displayTimestamp="2026-12-06T12:23:31Z">
          <visual><binding template="ToastGeneric">
            <text>Gemini</text>
            <text>前置说明：本机已安装的客户端进程名无法直接读取。</text>
            <text placement="attribution">gemini.google.com</text>
          </binding></visual>
          <actions><action activationType="background" content="关闭" arguments="3|1|Default|Chrome"/></actions>
        </toast>
        """;

    private readonly string _directory;
    private readonly string _databasePath;

    public WpnDatabaseNotificationFeedProviderTests()
    {
        _directory = Path.Combine(
            Path.GetTempPath(),
            "agentcue-wpn-tests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
        _databasePath = Path.Combine(_directory, "wpndatabase.db");
    }

    [Fact]
    public async Task BaselineIsolation_ThenIncrementalCapture_WithRealSchema()
    {
        using (var connection = await OpenWriterAsync().ConfigureAwait(true))
        {
            await EnsureSchemaAsync(connection).ConfigureAwait(true);
            await InsertHandlerAsync(connection, recordId: 500, primaryId: "WorkBuddy.WorkBuddy").ConfigureAwait(true);
            await InsertHandlerAsync(connection, recordId: 404, primaryId: "Chrome").ConfigureAwait(true);

            // 历史通知：建立基线时必须被跳过，绝不回放。
            await InsertToastAsync(connection, 1, 10707, 500, WorkBuddyToast).ConfigureAwait(true);
        }

        var provider = CreateProvider();
        await using var harness = new CollectHarness(provider);
        await harness.StartAsync().ConfigureAwait(true);

        await WaitUntilAsync(() => provider.HasBaseline, TimeSpan.FromSeconds(3)).ConfigureAwait(true);
        Assert.Equal(10707, provider.LastId);
        await Task.Delay(200).ConfigureAwait(true);
        Assert.Empty(harness.Snapshot());

        // 两条新通知：WorkBuddy 与 Chrome（Gemini），使用真实 UTF-8 BLOB 载荷与 FILETIME 时间戳。
        var arrival = DateTimeOffset.UtcNow;
        using (var connection = await OpenWriterAsync().ConfigureAwait(true))
        {
            await InsertToastAsync(connection, 2810, 10822, 500, WorkBuddyToast, arrival).ConfigureAwait(true);
            await InsertToastAsync(connection, 2811, 10823, 404, ChromeGeminiToast, arrival.AddSeconds(1)).ConfigureAwait(true);
        }

        var received = await harness.WaitForCountAsync(2, TimeSpan.FromSeconds(1)).ConfigureAwait(true);

        Assert.Equal(2, received.Count);
        Assert.Equal(10822, received[0].Id);
        Assert.Equal("WorkBuddy.WorkBuddy", received[0].AppId);
        Assert.Contains("<text>任务已完成</text>", received[0].PayloadXml, StringComparison.Ordinal);
        Assert.Equal(10823, received[1].Id);
        Assert.Equal("Chrome", received[1].AppId);
        Assert.Contains("gemini.google.com", received[1].PayloadXml, StringComparison.Ordinal);
        Assert.True(
            Math.Abs((received[1].ArrivalTime - arrival.AddSeconds(1)).TotalSeconds) < 5,
            "ArrivalTime 应能由 FILETIME 还原为真实时间。");

        // 载荷能被解析器归一化出正确的 appHint。
        var parser = new ToastPayloadParser(["gemini", "chatgpt", "workbuddy", "cursor"]);
        var workBuddy = parser.Parse(received[0]);
        Assert.Equal(ToastMatchKind.Accepted, workBuddy.Kind);
        Assert.Equal("workbuddy", workBuddy.Toast!.RoutePayload["appHint"]);

        var chrome = parser.Parse(received[1]);
        Assert.Equal(ToastMatchKind.Accepted, chrome.Kind);
        Assert.Equal("web", chrome.Toast!.SourceId);
        Assert.Equal("chrome", chrome.Toast.RoutePayload["appHint"]);

        // 二次轮询不应重复推送同一条通知。
        await Task.Delay(200).ConfigureAwait(true);
        Assert.Equal(2, harness.Snapshot().Count);
    }

    [Fact]
    public async Task NullPayloadAndToastCondensed_AreSkippedWithoutError()
    {
        using (var connection = await OpenWriterAsync().ConfigureAwait(true))
        {
            await EnsureSchemaAsync(connection).ConfigureAwait(true);
            await InsertHandlerAsync(connection, recordId: 500, primaryId: "WorkBuddy.WorkBuddy").ConfigureAwait(true);
            await InsertHandlerAsync(connection, recordId: 262, primaryId: "Anysphere.Cursor").ConfigureAwait(true);
            await InsertToastAsync(connection, 1, 10700, 500, WorkBuddyToast).ConfigureAwait(true);
        }

        var provider = CreateProvider();
        await using var harness = new CollectHarness(provider);
        await harness.StartAsync().ConfigureAwait(true);
        await WaitUntilAsync(() => provider.HasBaseline, TimeSpan.FromSeconds(3)).ConfigureAwait(true);

        using (var connection = await OpenWriterAsync().ConfigureAwait(true))
        {
            // 真实库里 toastCondensed 的 Payload 为 NULL。
            await InsertRawAsync(connection, order: 2797, id: 10704, handlerId: 262, type: "toastCondensed", payload: null)
                .ConfigureAwait(true);
        }

        await Task.Delay(300).ConfigureAwait(true);
        Assert.Empty(harness.Snapshot());

        // 空载荷记录不得阻断后续采集：随后到达的有效 toast 仍必须被采集到。
        using (var connection = await OpenWriterAsync().ConfigureAwait(true))
        {
            await InsertToastAsync(connection, 2810, 10822, 500, WorkBuddyToast).ConfigureAwait(true);
        }

        var received = await harness.WaitForCountAsync(1, TimeSpan.FromSeconds(3)).ConfigureAwait(true);
        Assert.Single(received);
        Assert.Equal(10822, received[0].Id);
        Assert.Equal("WorkBuddy.WorkBuddy", received[0].AppId);
    }

    [Fact]
    public async Task MissingDatabase_DoesNotThrow_AndRecoversOnceCreated()
    {
        Assert.False(File.Exists(_databasePath));

        var provider = CreateProvider();
        await using var harness = new CollectHarness(provider);

        // 数据库尚不存在：启动必须安全返回，不得抛异常。
        await harness.StartAsync().ConfigureAwait(true);
        await Task.Delay(300).ConfigureAwait(true);
        Assert.False(provider.HasBaseline);
        Assert.Empty(harness.Snapshot());

        // 之后才生成数据库（模拟 WPN 服务首次创建库）。
        using (var connection = await OpenWriterAsync().ConfigureAwait(true))
        {
            await EnsureSchemaAsync(connection).ConfigureAwait(true);
            await InsertHandlerAsync(connection, recordId: 500, primaryId: "WorkBuddy.WorkBuddy").ConfigureAwait(true);
        }

        await WaitUntilAsync(() => provider.HasBaseline, TimeSpan.FromSeconds(5)).ConfigureAwait(true);

        using (var connection = await OpenWriterAsync().ConfigureAwait(true))
        {
            await InsertToastAsync(connection, 2810, 10822, 500, WorkBuddyToast).ConfigureAwait(true);
        }

        var received = await harness.WaitForCountAsync(1, TimeSpan.FromSeconds(3)).ConfigureAwait(true);
        Assert.Single(received);
        Assert.Equal("WorkBuddy.WorkBuddy", received[0].AppId);
    }

    [Fact]
    public async Task SqlTargetsRealColumns_NotPhantomPrimaryIdOrNotificationId()
    {
        using (var connection = await OpenWriterAsync().ConfigureAwait(true))
        {
            await EnsureSchemaAsync(connection).ConfigureAwait(true);
            await InsertHandlerAsync(connection, recordId: 404, primaryId: "Chrome").ConfigureAwait(true);
            await InsertToastAsync(connection, 1, 10815, 404, ChromeGeminiToast).ConfigureAwait(true);
        }

        var provider = CreateProvider();

        // 直接查询基线：旧实现会在此抛出 "no such column: n.PrimaryId"。
        Assert.Equal(10815, await provider.QueryMaxIdAsync().ConfigureAwait(true));

        await provider.EnsureBaselineAsync().ConfigureAwait(true);
        Assert.True(provider.HasBaseline);

        // 增量查询同样必须命中真实 JOIN 键（HandlerId → RecordId）。
        using (var connection = await OpenWriterAsync().ConfigureAwait(true))
        {
            await InsertToastAsync(connection, 2811, 10816, 404, ChromeGeminiToast).ConfigureAwait(true);
        }

        var rows = await provider.QueryAsync().ConfigureAwait(true);
        Assert.Single(rows);
        Assert.Equal("Chrome", rows[0].AppId);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            if (Directory.Exists(_directory))
            {
                Directory.Delete(_directory, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    [Fact]
    public async Task FindMissing_ReturnsOnlyIdsRemovedFromTheTable()
    {
        var connection = await OpenWriterAsync();
        try
        {
            await EnsureSchemaAsync(connection);
            await InsertHandlerAsync(connection, 1, "electron.app.Antigravity");
            await InsertToastAsync(connection, 1, 101, 1, "<toast/>");
            await InsertToastAsync(connection, 2, 202, 1, "<toast/>");
            await using var delete = connection.CreateCommand();
            delete.CommandText = "DELETE FROM Notification WHERE Id = 101;";
            await delete.ExecuteNonQueryAsync();
        }
        finally
        {
            await connection.DisposeAsync();
        }

        var missing = await CreateProvider().FindMissingAsync([101L, 202L], CancellationToken.None);
        Assert.Equal([101L], missing.OrderBy(id => id).ToArray());
    }

    private WpnDatabaseNotificationFeedProvider CreateProvider()
    {
        return new WpnDatabaseNotificationFeedProvider(
            new RulesConfig { EnableDiagnosticsLog = false },
            _databasePath,
            TimeSpan.FromMilliseconds(50));
    }

    private async Task<SqliteConnection> OpenWriterAsync()
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = _databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false
        }.ToString());
        await connection.OpenAsync().ConfigureAwait(true);
        return connection;
    }

    private static async Task EnsureSchemaAsync(SqliteConnection connection)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL;" + HandlerDdl + NotificationDdl;
        await command.ExecuteNonQueryAsync().ConfigureAwait(true);
    }

    private static async Task InsertHandlerAsync(SqliteConnection connection, int recordId, string primaryId)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO NotificationHandler ([RecordId], [PrimaryId], [HandlerType], [CreatedTime], [ModifiedTime])
            VALUES ($recordId, $primaryId, 'app:desktop', '2026-11-01 12:00:00', '2026-11-01 12:00:00');
            """;
        command.Parameters.AddWithValue("$recordId", recordId);
        command.Parameters.AddWithValue("$primaryId", primaryId);
        await command.ExecuteNonQueryAsync().ConfigureAwait(true);
    }

    private static Task InsertToastAsync(
        SqliteConnection connection,
        int order,
        long id,
        int handlerId,
        string xml,
        DateTimeOffset? arrival = null)
    {
        return InsertRawAsync(
            connection,
            order,
            id,
            handlerId,
            "toast",
            System.Text.Encoding.UTF8.GetBytes(xml),
            arrival ?? DateTimeOffset.UtcNow);
    }

    private static async Task InsertRawAsync(
        SqliteConnection connection,
        int order,
        long id,
        int handlerId,
        string type,
        byte[]? payload,
        DateTimeOffset? arrival = null)
    {
        var fileTime = (arrival ?? DateTimeOffset.UtcNow).ToFileTime();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO Notification
                ([Order], [Id], [HandlerId], [ActivityId], [Type], [Payload], [Tag], [Group],
                 [ExpiryTime], [ArrivalTime], [DataVersion], [PayloadType], [BootId], [ExpiresOnReboot])
            VALUES
                ($order, $id, $handlerId, NULL, $type, $payload, $tag, 'Notifications',
                 $expiry, $arrival, 0, 'Xml', 0, 0);
            """;
        command.Parameters.AddWithValue("$order", order);
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$handlerId", handlerId);
        command.Parameters.AddWithValue("$type", type);
        command.Parameters.AddWithValue("$payload", (object?)payload ?? DBNull.Value);
        command.Parameters.AddWithValue("$tag", id.ToString(CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$expiry", fileTime + TimeSpan.FromDays(3).Ticks);
        command.Parameters.AddWithValue("$arrival", fileTime);
        await command.ExecuteNonQueryAsync().ConfigureAwait(true);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(25).ConfigureAwait(true);
        }

        Assert.Fail("等待条件超时：" + timeout.TotalSeconds.ToString(CultureInfo.InvariantCulture) + " 秒。");
    }

    /// <summary>启动 Provider 并记录回调，便于断言"无回调"与"恰好 N 条"。</summary>
    private sealed class CollectHarness : IAsyncDisposable
    {
        private readonly WpnDatabaseNotificationFeedProvider _provider;
        private readonly List<RawToastNotification> _received = new();
        private readonly SemaphoreSlim _signal = new(0);
        private readonly CancellationTokenSource _cts = new();
        private Task? _loop;

        public CollectHarness(WpnDatabaseNotificationFeedProvider provider)
        {
            _provider = provider;
        }

        public Task StartAsync()
        {
            _loop = _provider.StartAsync(OnReceived, _cts.Token);
            return Task.CompletedTask;
        }

        public IReadOnlyList<RawToastNotification> Snapshot()
        {
            lock (_received)
            {
                return _received.ToArray();
            }
        }

        public async Task<IReadOnlyList<RawToastNotification>> WaitForCountAsync(int count, TimeSpan timeout)
        {
            var deadline = DateTime.UtcNow + timeout;
            while (DateTime.UtcNow < deadline)
            {
                var snapshot = Snapshot();
                if (snapshot.Count >= count)
                {
                    return snapshot;
                }

                var remaining = deadline - DateTime.UtcNow;
                if (remaining <= TimeSpan.Zero)
                {
                    break;
                }

                await _signal.WaitAsync(remaining < TimeSpan.FromMilliseconds(50) ? remaining : TimeSpan.FromMilliseconds(50))
                    .ConfigureAwait(true);
            }

            return Snapshot();
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            if (_loop is not null)
            {
                try
                {
                    await _loop.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(true);
                }
                catch (Exception)
                {
                    // 停止阶段的异常不影响断言结果。
                }
            }

            _cts.Dispose();
            _signal.Dispose();
        }

        private Task OnReceived(RawToastNotification raw)
        {
            lock (_received)
            {
                _received.Add(raw);
            }

            _signal.Release();
            return Task.CompletedTask;
        }
    }
}
