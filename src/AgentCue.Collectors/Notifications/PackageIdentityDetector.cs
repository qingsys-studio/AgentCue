using System.Runtime.InteropServices;
using System.Text;

namespace AgentCue.Collectors.Notifications;

/// <summary>
/// 通过 <c>GetCurrentPackageFullName</c> 判断当前进程是否带有 MSIX / Sparse Package 包身份。
/// 未打包的绿色单文件进程返回 <c>APPMODEL_ERROR_NO_PACKAGE</c>（15700）。
/// </summary>
public static class PackageIdentityDetector
{
    public const int AppModelErrorNoPackage = 15700;
    private const int ErrorInsufficientBuffer = 122;

    public static bool HasPackageIdentity()
    {
        return TryGetPackageFullName() is not null;
    }

    public static string? TryGetPackageFullName()
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        try
        {
            var length = 0;
            var probe = GetCurrentPackageFullName(ref length, null);
            if (probe == AppModelErrorNoPackage)
            {
                return null;
            }

            if (probe != ErrorInsufficientBuffer || length <= 0)
            {
                return null;
            }

            var buffer = new StringBuilder(length);
            var status = GetCurrentPackageFullName(ref length, buffer);
            if (status != 0)
            {
                return null;
            }

            var value = buffer.ToString();
            return string.IsNullOrWhiteSpace(value) ? null : value;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = false)]
    private static extern int GetCurrentPackageFullName(ref int packageFullNameLength, StringBuilder? packageFullName);
}
