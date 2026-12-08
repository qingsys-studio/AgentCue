using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentCue.Core.Abstractions;
using AgentCue.Core.Models;

namespace AgentCue.Core.Storage;

/// <summary>
/// 将队列写入 <c>data/queue.snapshot.json</c>（安装版位于
/// <c>%LOCALAPPDATA%\AgentCue\data</c>）。先写同目录临时文件，再
/// <see cref="File.Move(string, string, bool)"/> 覆盖目标。
/// </summary>
public sealed class JsonFileQueueStore : IQueueStore
{
    /// <summary>历史遗留的相对路径名，仅作兼容说明保留。</summary>
    public const string DefaultRelativePath = "data/queue.snapshot.json";

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>
    /// 创建队列存储；<paramref name="filePath"/> 为空时落在
    /// <see cref="AppPaths.Current"/> 的 <see cref="AppPaths.QueueSnapshotPath"/>。
    /// </summary>
    public JsonFileQueueStore(string? filePath = null)
    {
        FilePath = string.IsNullOrWhiteSpace(filePath) ? AppPaths.Current.QueueSnapshotPath : filePath;
    }

    public string FilePath { get; }

    public async Task<IReadOnlyList<AgentTaskEvent>> LoadAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ct.ThrowIfCancellationRequested();
            var fullPath = Path.GetFullPath(FilePath);
            if (!File.Exists(fullPath))
            {
                return Array.Empty<AgentTaskEvent>();
            }

            await using var stream = new FileStream(
                fullPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 4096,
                useAsync: true);
            var items = await JsonSerializer.DeserializeAsync<List<AgentTaskEvent>>(stream, Options, ct)
                .ConfigureAwait(false);
            if (items is null || items.Count == 0)
            {
                return Array.Empty<AgentTaskEvent>();
            }

            var copy = new AgentTaskEvent[items.Count];
            for (var i = 0; i < items.Count; i++)
            {
                copy[i] = Copy(items[i]);
            }

            return copy;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SaveAsync(IReadOnlyList<AgentTaskEvent> items, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(items);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        var tempPath = string.Empty;
        try
        {
            ct.ThrowIfCancellationRequested();
            var fullPath = Path.GetFullPath(FilePath);
            var directory = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            tempPath = fullPath + ".tmp";
            var json = JsonSerializer.Serialize(items, Options);
            await File.WriteAllTextAsync(tempPath, json, Encoding.UTF8, ct).ConfigureAwait(false);
            File.Move(tempPath, fullPath, overwrite: true);
            tempPath = string.Empty;
        }
        finally
        {
            if (!string.IsNullOrEmpty(tempPath))
            {
                TryDelete(tempPath);
            }

            _gate.Release();
        }
    }

    private static AgentTaskEvent Copy(AgentTaskEvent evt)
    {
        var payload = evt.RoutePayload is null
            ? new Dictionary<string, string>()
            : new Dictionary<string, string>(evt.RoutePayload);
        // 旧快照可能没有 Kind 字段（反序列化时由构造参数默认值兜底），
        // 也可能被手工改成任意值；统一在此收敛为两个合法值之一。
        return evt with { RoutePayload = payload, Kind = AgentTaskKind.Normalize(evt.Kind) };
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
