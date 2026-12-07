using System.Collections.Concurrent;

namespace AgentCue.Collectors.Notifications;

/// <summary>
/// 自发气泡登记表：解决"自己发的气泡又被自己采集回来"的回环问题。
/// <para>
/// Windows 为 <see cref="System.Windows.Forms.NotifyIcon"/> 生成的气泡 AUMID 形如
/// <c>NotifyIconGeneratedAumid_&lt;数字&gt;</c>，其中并不包含产品名，
/// 因此无法靠应用标识识别自身；只能按气泡文本内容在短时间窗内比对。
/// </para>
/// <para>线程安全；登记项在 TTL 到期或已被消费后自动失效。</para>
/// </summary>
public sealed class SelfNotificationSuppressor
{
    public static readonly TimeSpan DefaultTtl = TimeSpan.FromSeconds(15);

    private readonly ConcurrentDictionary<EntryKey, DateTimeOffset> _entries = new();
    private readonly TimeSpan _ttl;
    private readonly Func<DateTimeOffset> _clock;

    public SelfNotificationSuppressor(TimeSpan? ttl = null, Func<DateTimeOffset>? clock = null)
    {
        _ttl = ttl is { Ticks: > 0 } custom ? custom : DefaultTtl;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    public TimeSpan Ttl => _ttl;

    /// <summary>登记一条即将由本进程发出的气泡文本。</summary>
    public void Register(string? title, string? text)
    {
        if (!EntryKey.TryCreate(title, text, out var key))
        {
            return;
        }

        var now = _clock();
        Prune(now);
        _entries[key] = now + _ttl;
    }

    /// <summary>
    /// 判断一条采集到的通知是否就是本进程刚发出的气泡。命中即消费（只抑制一次）。
    /// </summary>
    public bool TryConsume(string? title, string? text, string? fallbackText = null)
    {
        var now = _clock();
        Prune(now);

        if (EntryKey.TryCreate(title, text, out var key)
            && _entries.TryRemove(key, out var expiresAt)
            && expiresAt > now)
        {
            return true;
        }

        if (EntryKey.TryCreate(title, fallbackText, out var fallbackKey)
            && !fallbackKey.Equals(key)
            && _entries.TryRemove(fallbackKey, out var fallbackExpiresAt)
            && fallbackExpiresAt > now)
        {
            return true;
        }

        return false;
    }

    /// <summary>当前仍在有效期内的登记数量（用于测试与诊断）。</summary>
    public int Count
    {
        get
        {
            Prune(_clock());
            return _entries.Count;
        }
    }

    private void Prune(DateTimeOffset now)
    {
        foreach (var pair in _entries)
        {
            if (pair.Value <= now)
            {
                _entries.TryRemove(pair.Key, out _);
            }
        }
    }

    /// <summary>归一化后的气泡标识：空白折叠、大小写不敏感。</summary>
    private readonly record struct EntryKey(string Title, string Text)
    {
        public static bool TryCreate(string? title, string? text, out EntryKey key)
        {
            var normalizedTitle = Normalize(title);
            var normalizedText = Normalize(text);
            if (normalizedTitle.Length == 0 && normalizedText.Length == 0)
            {
                key = default;
                return false;
            }

            key = new EntryKey(normalizedTitle, normalizedText);
            return true;
        }

        private static string Normalize(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return string.Empty;
            }

            return string.Join(' ', value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
                .ToLowerInvariant();
        }
    }
}
