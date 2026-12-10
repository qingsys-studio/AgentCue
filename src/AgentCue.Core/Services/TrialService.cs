using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgentCue.Core.Services;

public enum TrialStatus
{
    /// <summary>剩余多于 3 天。</summary>
    Active,

    /// <summary>剩余 1 至 3 天。</summary>
    ExpiringSoon,

    /// <summary>已满 30 天，或状态被判定为不可信。</summary>
    Expired
}

/// <summary>落盘前的试用记录。字段名固定，供混淆白名单整型跳过。</summary>
public sealed class TrialRecord
{
    [JsonPropertyName("FirstRunUtc")]
    public DateTimeOffset FirstRunUtc { get; set; }

    [JsonPropertyName("LastSeenUtc")]
    public DateTimeOffset LastSeenUtc { get; set; }

    [JsonPropertyName("Tampered")]
    public bool Tampered { get; set; }

    /// <summary>最近一次“即将到期”提示的 UTC 日期（yyyy-MM-dd）。同一天不重复提示。</summary>
    [JsonPropertyName("LastNoticeDate")]
    public string? LastNoticeDate { get; set; }
}

public sealed record TrialEvaluation(
    TrialStatus Status,
    int DaysRemaining,
    bool Tampered,
    bool ClockRolledBack,
    DateTimeOffset FirstRunUtc,
    DateTimeOffset EffectiveUtc);

/// <summary>试用状态的加解密口。生产使用 DPAPI，测试注入替身，避免绑定真实用户配置目录。</summary>
public interface ITrialProtector
{
    byte[] Protect(byte[] plaintext);

    byte[] Unprotect(byte[] ciphertext);
}

/// <summary>Windows DPAPI，CurrentUser 作用域。只加密调用方给出的字节，不自行选择路径。</summary>
[SupportedOSPlatform("windows")]
public sealed class DpapiTrialProtector : ITrialProtector
{
    public byte[] Protect(byte[] plaintext)
    {
        ArgumentNullException.ThrowIfNull(plaintext);
        return ProtectedData.Protect(plaintext, optionalEntropy: null, DataProtectionScope.CurrentUser);
    }

    public byte[] Unprotect(byte[] ciphertext)
    {
        ArgumentNullException.ThrowIfNull(ciphertext);
        return ProtectedData.Unprotect(ciphertext, optionalEntropy: null, DataProtectionScope.CurrentUser);
    }
}

/// <summary>
/// 30 天公测试用。状态文件 <c>trial.dat</c> 写在调用方指定的目录，内容经保护器加密。
/// 时钟回拨超过 24 小时，或文件被破坏，都按已到期处理，不会重新发放 30 天。
/// </summary>
public sealed class TrialService
{
    public const int TrialDays = 30;

    public const string FileName = "trial.dat";

    public static readonly TimeSpan RollbackTolerance = TimeSpan.FromHours(24);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly string _filePath;
    private readonly Func<DateTimeOffset> _clock;
    private readonly ITrialProtector _protector;
    private readonly Action<string>? _diagnostic;
    private readonly object _gate = new();

    public TrialService(
        string dataDirectory,
        Func<DateTimeOffset>? clock = null,
        ITrialProtector? protector = null,
        Action<string>? diagnostic = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        _filePath = Path.Combine(dataDirectory, FileName);
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _protector = protector ?? CreateDefaultProtector();
        _diagnostic = diagnostic;
    }

    public string FilePath => _filePath;

    private static ITrialProtector CreateDefaultProtector()
    {
        if (OperatingSystem.IsWindows())
        {
            return new DpapiTrialProtector();
        }

        throw new PlatformNotSupportedException("试用状态加密需要 Windows DPAPI。");
    }

    /// <summary>
    /// 读取或创建试用状态。<paramref name="serverUtc"/> 有值时覆盖本地时钟，作为本次的有效时间。
    /// </summary>
    public TrialEvaluation Evaluate(DateTimeOffset? serverUtc = null)
    {
        lock (_gate)
        {
            var now = serverUtc ?? _clock();
            var record = LoadOrCreate(now);
            if (now + RollbackTolerance < record.LastSeenUtc)
            {
                record.Tampered = true;
                Save(record);
                Log("trial clock rollback");
                return Build(record, now, clockRolledBack: true, forceExpired: true);
            }

            if (now > record.LastSeenUtc)
            {
                record.LastSeenUtc = now;
            }

            if (record.Tampered)
            {
                Save(record);
                Log("trial record tampered");
                return Build(record, now, clockRolledBack: false, forceExpired: true);
            }

            Save(record);
            return Build(record, now, clockRolledBack: false, forceExpired: false);
        }
    }

    /// <summary>即将到期时每个 UTC 日最多消费一次提示。其他状态返回 <c>false</c>。</summary>
    public bool TryConsumeDailyNotice(TrialEvaluation evaluation)
    {
        if (evaluation.Status != TrialStatus.ExpiringSoon)
        {
            return false;
        }

        lock (_gate)
        {
            var record = LoadOrCreate(evaluation.EffectiveUtc);
            var day = evaluation.EffectiveUtc.UtcDateTime.ToString("yyyy-MM-dd");
            if (string.Equals(record.LastNoticeDate, day, StringComparison.Ordinal))
            {
                return false;
            }

            record.LastNoticeDate = day;
            if (evaluation.EffectiveUtc > record.LastSeenUtc)
            {
                record.LastSeenUtc = evaluation.EffectiveUtc;
            }

            Save(record);
            return true;
        }
    }

    private TrialRecord LoadOrCreate(DateTimeOffset now)
    {
        if (!File.Exists(_filePath))
        {
            return new TrialRecord
            {
                FirstRunUtc = now,
                LastSeenUtc = now,
                Tampered = false
            };
        }

        try
        {
            var cipher = File.ReadAllBytes(_filePath);
            var plain = _protector.Unprotect(cipher);
            var record = JsonSerializer.Deserialize<TrialRecord>(plain, JsonOptions);
            if (record is null || record.FirstRunUtc == default)
            {
                return Poison(now, "trial record empty");
            }

            return record;
        }
        catch (Exception ex)
        {
            return Poison(now, "trial record unreadable: " + ex.GetType().Name);
        }
    }

    private TrialRecord Poison(DateTimeOffset now, string reason)
    {
        Log(reason);
        return new TrialRecord
        {
            FirstRunUtc = now.AddDays(-TrialDays),
            LastSeenUtc = now,
            Tampered = true
        };
    }

    private void Save(TrialRecord record)
    {
        var directory = Path.GetDirectoryName(_filePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var plain = JsonSerializer.SerializeToUtf8Bytes(record, JsonOptions);
        var cipher = _protector.Protect(plain);
        var temp = _filePath + ".tmp";
        File.WriteAllBytes(temp, cipher);
        File.Move(temp, _filePath, overwrite: true);
    }

    private void Log(string message)
    {
        try
        {
            _diagnostic?.Invoke(message);
        }
        catch (Exception)
        {
            // 诊断日志失败不能影响试用判定。
        }
    }

    private static TrialEvaluation Build(TrialRecord record, DateTimeOffset now, bool clockRolledBack, bool forceExpired)
    {
        var elapsed = (int)Math.Floor((now - record.FirstRunUtc).TotalDays);
        if (elapsed < 0)
        {
            elapsed = 0;
        }

        var remaining = TrialDays - elapsed;
        TrialStatus status;
        if (forceExpired || record.Tampered || remaining <= 0)
        {
            status = TrialStatus.Expired;
            remaining = 0;
        }
        else if (remaining <= 3)
        {
            status = TrialStatus.ExpiringSoon;
        }
        else
        {
            status = TrialStatus.Active;
        }

        return new TrialEvaluation(status, remaining, record.Tampered || clockRolledBack, clockRolledBack, record.FirstRunUtc, now);
    }
}
