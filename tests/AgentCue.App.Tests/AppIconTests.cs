using System.IO;
using System.Reflection;

namespace AgentCue.App.Tests;

/// <summary>
/// 应用图标的守护测试：确保嵌入资源存在且是合法的 ICO，
/// 防止后续重构误删 <c>Assets\AgentCue.ico</c> 或改坏 csproj 的 EmbeddedResource 配置
/// （图标缺失在运行期只会"静默变空白"，很难在功能测试中暴露）。
/// </summary>
public class AppIconTests
{
    private const string ResourceName = "AgentCue.App.Assets.AgentCue.ico";

    private static readonly Assembly AppAssembly = typeof(AppIconTests).Assembly
        .GetReferencedAssemblies()
        .Select(Assembly.Load)
        .FirstOrDefault(assembly => assembly.GetName().Name == "AgentCue.App")
        ?? Assembly.Load("AgentCue.App");

    [Fact]
    public void Icon_IsEmbeddedAsManifestResource()
    {
        var names = AppAssembly.GetManifestResourceNames();

        Assert.Contains(ResourceName, names);
    }

    [Fact]
    public void Icon_HasValidIcoHeaderAndMultipleSizes()
    {
        using var stream = AppAssembly.GetManifestResourceStream(ResourceName);
        Assert.NotNull(stream);

        using var ms = new MemoryStream();
        stream!.CopyTo(ms);
        var bytes = ms.ToArray();

        Assert.True(bytes.Length > 1024, "图标文件过小，可能未正确生成");

        // ICONDIR: reserved(2)=0, type(2)=1, count(2)
        Assert.Equal(0, BitConverter.ToUInt16(bytes, 0));
        Assert.Equal(1, BitConverter.ToUInt16(bytes, 2));
        var count = BitConverter.ToUInt16(bytes, 4);
        Assert.True(count >= 4, $"图标应包含多个尺寸，实际只有 {count} 个");

        // 逐条校验偏移与长度都不越界，避免"看起来有图标但资源管理器显示空白"。
        for (var i = 0; i < count; i++)
        {
            var offset = 6 + (16 * i);
            var length = BitConverter.ToUInt32(bytes, offset + 8);
            var dataOffset = BitConverter.ToUInt32(bytes, offset + 12);
            Assert.True(length > 0, $"第 {i} 帧长度为 0");
            Assert.True(dataOffset + length <= bytes.Length, $"第 {i} 帧越界，文件已损坏");
        }
    }

    [Fact]
    public void Icon_ContainsSmallSizesForTray()
    {
        using var stream = AppAssembly.GetManifestResourceStream(ResourceName);
        Assert.NotNull(stream);

        using var ms = new MemoryStream();
        stream!.CopyTo(ms);
        var bytes = ms.ToArray();

        var count = BitConverter.ToUInt16(bytes, 4);
        var sizes = new List<int>();
        for (var i = 0; i < count; i++)
        {
            var offset = 6 + (16 * i);
            var width = bytes[offset];
            // ICONDIRENTRY 中用 0 表示 256
            sizes.Add(width == 0 ? 256 : width);
        }

        // 托盘需要 16px，任务栏需要 32px，高清屏需要 48/256。
        Assert.Contains(16, sizes);
        Assert.Contains(32, sizes);
        Assert.Contains(48, sizes);
        Assert.Contains(256, sizes);
    }

    [Fact]
    public void Icon_IsLoadableBySystemDrawing()
    {
        using var stream = AppAssembly.GetManifestResourceStream(ResourceName);
        Assert.NotNull(stream);

        // 这是托盘图标的实际加载路径：多尺寸 ico 必须能被 Icon 构造器解析。
        using var icon = new System.Drawing.Icon(stream!, 32, 32);

        Assert.Equal(32, icon.Width);
        Assert.Equal(32, icon.Height);
    }
}
