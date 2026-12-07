using System.IO;
using AgentCue.Core.Storage;
using Microsoft.Win32;

namespace AgentCue.App.Services;

/// <summary>
/// 当前用户级开机自启开关（HKCU Run，无需管理员权限）。
/// </summary>
internal sealed class AutoStartService
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "AgentCue";

    public bool IsEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(ValueName) is string value && value.Length > 0;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public bool SetEnabled(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            if (key is null)
            {
                return false;
            }

            if (enabled)
            {
                // 自启项必须指向安装目录的可执行文件，与 AppPaths 的数据根目录解耦。
                var exe = Path.Combine(AppPaths.Current.ExecutableDirectory, "AgentCue.App.exe");
                key.SetValue(ValueName, "\"" + exe + "\"", RegistryValueKind.String);
            }
            else
            {
                key.DeleteValue(ValueName, throwOnMissingValue: false);
            }

            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }
}
