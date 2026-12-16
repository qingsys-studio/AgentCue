using System.Diagnostics;
using System.Globalization;
using Microsoft.Data.Sqlite;
using AgentCue.Core.Config;
using AgentCue.Core.Diagnostics;

namespace AgentCue.Collectors.Notifications;

/// <summary>
/// 引擎 2：绿色单文件直通。无包身份时以严格只读短连接轮询
/// <c>%LOCALAPPDATA%\Microsoft\Windows\Notifications\wpndatabase.db</c>。
/// 启动时以当前最大 Id 为基线，绝不回放历史通知。
/// <para>
/// 表结构严格对齐 Windows 10 / Windows 11 真实架构：
/// <c>Notification.HandlerId → NotificationHandler.RecordId</c>，
/// 应用标识只能通过 <c>NotificationHandler.PrimaryId</c> 取得。
/// </para>
/// <para>
/// 稳定性约定：数据库缺失、瞬时锁定、表结构未就绪等任何异常都<b>不得</b>导致轮询循环退出，
/// 基线建立失败时会在后续周期自动重试。
/// </para>
/// </summary>
public sealed class WpnDatabaseNotificationFeedProvider : INotificationFeedProvider, INotificationPresenceProbe
{
    public const string DefaultDatabaseRelativePath = @"Microsoft\Windows\Notifications\wpndatabase.db";

    /// <summary>默认轮询周期。Chrome 等浏览器的通知记录存活期很短，500ms 可显著降低漏采概率。</summary>
    private static readonly TimeSpan DefaultPollInterval = TimeSpan.FromMilliseconds(500);

    /// <summary>基线持续失败时的日志节流窗口，避免每 500ms 写一行导致日志膨胀。</summary>
    private static readonly TimeSpan BaselineFailureLogInterval = TimeSpan.FromSeconds(15);

    private const int BusyTimeoutMilliseconds = 500;
    private const int CommandTimeoutSeconds = 2;

    private readonly string _databasePath;
    private readonly TimeSpan _pollInterval;
    private readonly bool _diagnostics;
    private readonly Func<DateTimeOffset> _clock;

    private long _lastId;
    private int _baselineEstablished;
    private long _lastBaselineFailureLogTicks;

    public WpnDatabaseNotificationFeedProvider(
        RulesConfig rules,
        string? databasePath = null,
        TimeSpan? pollInterval = null,
        Func<DateTimeOffset>? clock = null)
    {
        ArgumentNullException.ThrowIfNull(rules);
        _databasePath = string.IsNullOrWhiteSpace(databasePath) ? DefaultDatabasePath() : databasePath;
        _pollInterval = pollInterval is { Ticks: > 0 } custom ? custom : DefaultPollInterval;
        _diagnostics = rules.EnableDiagnosticsLog;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    public string EngineName => "wpn-database";

    public bool IsAvailable => File.Exists(_databasePath);

    public string DatabasePath => _databasePath;

    /// <summary>基线是否已建立。未建立前不采集任何通知，避免回放历史。</summary>
    public bool HasBaseline => Volatile.Read(ref _baselineEstablished) == 1;

    /// <summary>最近一次成功建立的基线 Id。</summary>
    public long LastId => Interlocked.Read(ref _lastId);

    public Task StartAsync(Func<RawToastNotification, Task> onReceived, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(onReceived);
        return Task.Run(() => PollLoopAsync(onReceived, ct), CancellationToken.None);
    }

    public static string DefaultDatabasePath()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(local, DefaultDatabaseRelativePath);
    }

    /// <summary>
    /// 采集主循环。任何单轮异常都被收敛在本轮内，循环只在取消时退出。
    /// </summary>
    private async Task PollLoopAsync(Func<RawToastNotification, Task> onReceived, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(_pollInterval);
        try
        {
            do
            {
                if (ct.IsCancellationRequested)
                {
                    return;
                }

                if (!await EnsureBaselineAsync(ct).ConfigureAwait(false))
                {
                    // 基线尚未建立（数据库还没生成 / 被瞬时锁定）：本轮跳过采集，下个周期重试。
                    continue;
                }

                await DrainNewNotificationsAsync(onReceived, ct).ConfigureAwait(false);
            }
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false));
        }
        catch (OperationCanceledException)
        {
            // 正常停止路径。
        }
    }

    private async Task DrainNewNotificationsAsync(Func<RawToastNotification, Task> onReceived, CancellationToken ct)
    {
        IReadOnlyList<RawToastNotification> batch;
        try
        {
            batch = await QueryAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            Log("query failed " + Describe(ex));
            return;
        }

        foreach (var raw in batch)
        {
            if (ct.IsCancellationRequested)
            {
                return;
            }

            try
            {
                await onReceived(raw).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log("handler failed " + Describe(ex));
            }
        }
    }

    /// <summary>
    /// 建立（或在失败后重建）增量基线：当前 <c>MAX(Id)</c>。绝不回放历史通知。
    /// </summary>
    /// <returns>基线是否已就绪。</returns>
    public async Task<bool> EnsureBaselineAsync(CancellationToken ct = default)
    {
        if (HasBaseline)
        {
            return true;
        }

        try
        {
            var maxId = await QueryMaxIdAsync(ct).ConfigureAwait(false);
            Interlocked.Exchange(ref _lastId, maxId);
            Volatile.Write(ref _baselineEstablished, 1);
            Log("baseline id=" + maxId.ToString(CultureInfo.InvariantCulture));
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception ex)
        {
            LogBaselineFailure(ex);
            return false;
        }
    }

    /// <summary>读取当前通知表的最大 Id；表为空或不存在时返回 0。</summary>
    public async Task<long> QueryMaxIdAsync(CancellationToken ct = default)
    {
        await using var connection = await OpenReadOnlyConnectionAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COALESCE(MAX(Id), 0) FROM Notification;";
        command.CommandTimeout = CommandTimeoutSeconds;
        var value = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return value is null or DBNull ? 0L : Convert.ToInt64(value, CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// 拉取基线之后的所有新 toast。SQL 严格对齐真实表结构：
    /// <c>Notification.HandlerId = NotificationHandler.RecordId</c>。
    /// </summary>
    public async Task<IReadOnlyList<RawToastNotification>> QueryAsync(CancellationToken ct = default)
    {
        await using var connection = await OpenReadOnlyConnectionAsync(ct).ConfigureAwait(false);

        var hasHandlerTable = await TableExistsAsync(connection, "NotificationHandler", ct).ConfigureAwait(false);
        var hasTypeColumn = await ColumnExistsAsync(connection, "Notification", "Type", ct).ConfigureAwait(false);

        await using var command = connection.CreateCommand();
        command.CommandTimeout = CommandTimeoutSeconds;

        string sql;
        if (hasHandlerTable)
        {
            sql = "SELECT n.Id, h.PrimaryId, n.Payload, n.ArrivalTime FROM Notification n"
                + " INNER JOIN NotificationHandler h ON h.RecordId = n.HandlerId"
                + " WHERE n.Id > $lastId";
        }
        else
        {
            // 极旧系统或非标准镜像的兜底：没有 Handler 表时不阻断采集，仅缺失应用标识。
            sql = "SELECT n.Id, '' AS PrimaryId, n.Payload, n.ArrivalTime FROM Notification n"
                + " WHERE n.Id > $lastId";
        }

        if (hasTypeColumn)
        {
            sql += " AND n.Type = 'toast'";
        }

        sql += " AND n.Payload IS NOT NULL ORDER BY n.Id ASC;";
        command.CommandText = sql;

        var since = Interlocked.Read(ref _lastId);
        command.Parameters.AddWithValue("$lastId", since);

        var results = new List<RawToastNotification>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var id = reader.GetInt64(0);
            if (id <= since)
            {
                continue;
            }

            var appId = reader.IsDBNull(1) ? string.Empty : reader.GetString(1);
            var payload = ReadPayload(reader, 2);
            if (string.IsNullOrWhiteSpace(payload))
            {
                // 载荷为空（例如 toastCondensed）时无法解析，安全跳过但推进基线。
                AdvanceLastId(id);
                continue;
            }

            var arrival = reader.IsDBNull(3) ? _clock() : ReadArrival(reader, 3, _clock);
            results.Add(new RawToastNotification(appId, payload, arrival, id));
            AdvanceLastId(id);
        }

        return results;
    }

    /// <summary>
    /// 返回这批 Id 里已经不在 <c>Notification</c> 表中的那些。
    /// 库打不开或查询失败时返回空，避免把还在的权限提示误判成已批准。
    /// </summary>
    public async Task<IReadOnlyCollection<long>> FindMissingAsync(IReadOnlyCollection<long> ids, CancellationToken ct)
    {
        if (ids is null || ids.Count == 0 || !File.Exists(_databasePath))
        {
            return [];
        }

        var wanted = new List<long>(Math.Min(ids.Count, 40));
        foreach (var id in ids)
        {
            if (id <= 0 || wanted.Contains(id))
            {
                continue;
            }

            wanted.Add(id);
            if (wanted.Count == 40)
            {
                break;
            }
        }

        if (wanted.Count == 0)
        {
            return [];
        }

        try
        {
            await using var connection = await OpenReadOnlyConnectionAsync(ct).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            var names = new string[wanted.Count];
            for (var i = 0; i < wanted.Count; i++)
            {
                names[i] = "$id" + i.ToString(CultureInfo.InvariantCulture);
                command.Parameters.AddWithValue(names[i], wanted[i]);
            }

            command.CommandText = "SELECT Id FROM Notification WHERE Id IN (" + string.Join(", ", names) + ");";
            command.CommandTimeout = CommandTimeoutSeconds;
            var present = new HashSet<long>();
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                if (!reader.IsDBNull(0))
                {
                    present.Add(reader.GetInt64(0));
                }
            }

            var missing = new List<long>();
            foreach (var id in wanted)
            {
                if (!present.Contains(id))
                {
                    missing.Add(id);
                }
            }

            return missing;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return [];
        }
        catch (Exception ex)
        {
            Log("presence failed: " + Describe(ex));
            return [];
        }
    }

    /// <summary>单调推进基线，避免并发通道把水位回退。</summary>
    private void AdvanceLastId(long id)
    {
        while (true)
        {
            var current = Interlocked.Read(ref _lastId);
            if (id <= current)
            {
                return;
            }

            if (Interlocked.CompareExchange(ref _lastId, id, current) == current)
            {
                return;
            }
        }
    }

    private async Task<SqliteConnection> OpenReadOnlyConnectionAsync(CancellationToken ct)
    {
        if (!File.Exists(_databasePath))
        {
            throw new FileNotFoundException("wpn database not found: " + _databasePath, _databasePath);
        }

        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = _databasePath,
            Mode = SqliteOpenMode.ReadOnly,
            Cache = SqliteCacheMode.Shared,
            Pooling = false
        };

        var connection = new SqliteConnection(builder.ToString());
        try
        {
            await connection.OpenAsync(ct).ConfigureAwait(false);
            await using var pragma = connection.CreateCommand();
            pragma.CommandText = "PRAGMA busy_timeout=" + BusyTimeoutMilliseconds.ToString(CultureInfo.InvariantCulture) + ";";
            pragma.CommandTimeout = CommandTimeoutSeconds;
            await pragma.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static async Task<bool> ColumnExistsAsync(SqliteConnection connection, string table, string column, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA table_info(" + table + ");";
        command.CommandTimeout = CommandTimeoutSeconds;
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var name = reader.IsDBNull(1) ? string.Empty : reader.GetString(1);
            if (name.Equals(column, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static async Task<bool> TableExistsAsync(SqliteConnection connection, string table, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table' AND name = $name LIMIT 1;";
        command.CommandTimeout = CommandTimeoutSeconds;
        command.Parameters.AddWithValue("$name", table);
        var value = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return value is string found && found.Equals(table, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>载荷在真实库中是 UTF-8 的 BLOB，这里同时兼容 TEXT。</summary>
    private static string ReadPayload(SqliteDataReader reader, int ordinal)
    {
        if (reader.IsDBNull(ordinal))
        {
            return string.Empty;
        }

        var raw = reader.GetValue(ordinal);
        return raw switch
        {
            string text => text,
            byte[] bytes => System.Text.Encoding.UTF8.GetString(bytes),
            _ => Convert.ToString(raw, CultureInfo.InvariantCulture) ?? string.Empty
        };
    }

    /// <summary><c>ArrivalTime</c> 是 100ns 粒度的 FILETIME。</summary>
    private static DateTimeOffset ReadArrival(SqliteDataReader reader, int ordinal, Func<DateTimeOffset> clock)
    {
        try
        {
            var value = reader.GetValue(ordinal);
            return value switch
            {
                DateTimeOffset offset => offset,
                DateTime dateTime => new DateTimeOffset(DateTime.SpecifyKind(dateTime, DateTimeKind.Utc)),
                long ticks when ticks > 100_000_000_000 => DateTimeOffset.FromFileTime(ticks),
                long ticks when ticks > 0 => DateTimeOffset.FromUnixTimeMilliseconds(ticks),
                _ => TryParseText(value, clock)
            };
        }
        catch (Exception)
        {
            return clock();
        }
    }

    private static DateTimeOffset TryParseText(object? value, Func<DateTimeOffset> clock)
    {
        return DateTimeOffset.TryParse(
            Convert.ToString(value, CultureInfo.InvariantCulture),
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal,
            out var parsed)
            ? parsed
            : clock();
    }

    private void LogBaselineFailure(Exception ex)
    {
        var now = _clock().UtcDateTime.Ticks;
        var last = Interlocked.Read(ref _lastBaselineFailureLogTicks);
        if (last != 0 && now - last < BaselineFailureLogInterval.Ticks)
        {
            return;
        }

        Interlocked.Exchange(ref _lastBaselineFailureLogTicks, now);
        Log("baseline failed: " + Describe(ex));
    }

    private static string Describe(Exception ex)
    {
        return ex.GetType().Name + ": " + ex.Message;
    }

    private void Log(string message)
    {
        DiagnosticLog.Write("wpn", message, _diagnostics);
        Debug.WriteLine("[AgentCue] wpn " + message);
    }
}
