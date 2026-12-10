using System.Text;
using AgentCue.Core.Services;

namespace AgentCue.Core.Tests;

public class TrialServiceTests
{
    private static readonly DateTimeOffset Start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void FirstRun_GrantsThirtyDays()
    {
        using var dir = new Sandbox();
        var service = Create(dir, Start);
        var state = service.Evaluate();

        Assert.Equal(TrialStatus.Active, state.Status);
        Assert.Equal(30, state.DaysRemaining);
        Assert.False(state.Tampered);
        Assert.Equal(Start, state.FirstRunUtc);
    }

    [Fact]
    public void TwentyEighthDay_IsExpiringSoon_AndThirtyFirstDay_IsExpired()
    {
        using var dir = new Sandbox();
        var now = Start;
        var service = Create(dir, () => now);
        service.Evaluate();

        now = Start.AddDays(27);
        var day28 = service.Evaluate();
        Assert.Equal(TrialStatus.ExpiringSoon, day28.Status);
        Assert.Equal(3, day28.DaysRemaining);

        now = Start.AddDays(30);
        var day31 = service.Evaluate();
        Assert.Equal(TrialStatus.Expired, day31.Status);
        Assert.Equal(0, day31.DaysRemaining);
    }

    [Fact]
    public void StoredFile_IsNotPlaintext()
    {
        using var dir = new Sandbox();
        var service = Create(dir, Start);
        service.Evaluate();

        var bytes = File.ReadAllBytes(service.FilePath);
        var text = Encoding.UTF8.GetString(bytes);
        Assert.DoesNotContain("FirstRunUtc", text, StringComparison.Ordinal);
        Assert.NotEmpty(bytes);
    }

    [Fact]
    public void DpapiFile_RoundTrips_AndIsNotPlaintext()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var dir = new Sandbox();
        if (OperatingSystem.IsWindows())
        {
            var service = new TrialService(dir.Path, () => Start, new DpapiTrialProtector());
            var state = service.Evaluate();

            Assert.Equal(TrialStatus.Active, state.Status);
            var text = Encoding.UTF8.GetString(File.ReadAllBytes(service.FilePath));
            Assert.DoesNotContain("FirstRunUtc", text, StringComparison.Ordinal);

            var again = new TrialService(dir.Path, () => Start.AddDays(1), new DpapiTrialProtector()).Evaluate();
            Assert.Equal(TrialStatus.Active, again.Status);
            Assert.Equal(29, again.DaysRemaining);
            Assert.Equal(Start, again.FirstRunUtc);
        }
    }

    [Fact]
    public void ClockRollback_BeyondOneDay_IsDetected()
    {
        using var dir = new Sandbox();
        var now = Start;
        var service = Create(dir, () => now);
        service.Evaluate();
        now = Start.AddDays(2);
        service.Evaluate();

        now = Start.AddDays(2).AddHours(-25);
        var rolled = service.Evaluate();

        Assert.True(rolled.ClockRolledBack);
        Assert.True(rolled.Tampered);
        Assert.Equal(TrialStatus.Expired, rolled.Status);
    }

    [Fact]
    public void CorruptFile_DoesNotGrantAFreshTrial()
    {
        using var dir = new Sandbox();
        var service = Create(dir, Start);
        Directory.CreateDirectory(dir.Path);
        File.WriteAllBytes(service.FilePath, [1, 2, 3, 4, 5]);

        var state = service.Evaluate();

        Assert.True(state.Tampered);
        Assert.Equal(TrialStatus.Expired, state.Status);
        Assert.Equal(0, state.DaysRemaining);
    }

    [Fact]
    public void ServerTime_OverridesLocalClock()
    {
        using var dir = new Sandbox();
        var service = Create(dir, Start);
        var local = service.Evaluate();
        Assert.Equal(30, local.DaysRemaining);

        var calibrated = service.Evaluate(Start.AddDays(10));
        Assert.Equal(TrialStatus.Active, calibrated.Status);
        Assert.Equal(20, calibrated.DaysRemaining);
        Assert.Equal(Start.AddDays(10), calibrated.EffectiveUtc);

        var expired = service.Evaluate(Start.AddDays(30));
        Assert.Equal(TrialStatus.Expired, expired.Status);
    }

    [Fact]
    public void ExpiringNotice_IsOncePerUtcDay()
    {
        using var dir = new Sandbox();
        var now = Start;
        var service = Create(dir, () => now);
        service.Evaluate();
        now = Start.AddDays(27);
        var soon = service.Evaluate();

        Assert.True(service.TryConsumeDailyNotice(soon));
        Assert.False(service.TryConsumeDailyNotice(soon));

        now = Start.AddDays(28);
        var nextDay = service.Evaluate();
        Assert.True(service.TryConsumeDailyNotice(nextDay));
    }

    private static TrialService Create(Sandbox dir, DateTimeOffset now)
    {
        return Create(dir, () => now);
    }

    private static TrialService Create(Sandbox dir, Func<DateTimeOffset> clock)
    {
        return new TrialService(dir.Path, clock, new XorProtector());
    }

    private sealed class XorProtector : ITrialProtector
    {
        public byte[] Protect(byte[] plaintext)
        {
            var output = new byte[plaintext.Length];
            for (var i = 0; i < plaintext.Length; i++)
            {
                output[i] = (byte)(plaintext[i] ^ 0x5A);
            }

            return output;
        }

        public byte[] Unprotect(byte[] ciphertext) => Protect(ciphertext);
    }

    private sealed class Sandbox : IDisposable
    {
        public Sandbox()
        {
            Path = System.IO.Path.Combine(AppContext.BaseDirectory, "trial-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Path))
                {
                    Directory.Delete(Path, recursive: true);
                }
            }
            catch (IOException)
            {
                // 测试目录被占用时留给进程退出清理，不触碰用户目录。
            }
        }
    }
}
