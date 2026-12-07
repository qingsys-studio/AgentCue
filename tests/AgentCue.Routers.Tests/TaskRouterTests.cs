using AgentCue.Core.Abstractions;
using AgentCue.Core.Models;
using AgentCue.Routers;

namespace AgentCue.Routers.Tests;

public class TaskRouterTests
{
    [Fact]
    public async Task Activate_RoutesByRouteType_AndUnknownReturnsFalse()
    {
        var hwnd = new RecordingActivator("hwnd");
        var workspace = new RecordingActivator("workspace");
        var router = new TaskRouter([hwnd, workspace]);

        var hwndEvent = Sample("hwnd", new Dictionary<string, string> { ["hwnd"] = "42" });
        Assert.True(await router.ActivateAsync(hwndEvent));
        Assert.Same(hwndEvent.RoutePayload, hwnd.LastPayload);
        Assert.Null(workspace.LastPayload);

        var workspaceEvent = Sample("workspace", new Dictionary<string, string> { ["workspacePath"] = "E:/work/demo" });
        Assert.True(await router.ActivateAsync(workspaceEvent));
        Assert.Same(workspaceEvent.RoutePayload, workspace.LastPayload);
        Assert.Equal(1, hwnd.Calls);

        Assert.False(router.CanRoute("cdp"));
        Assert.False(await router.ActivateAsync(Sample("cdp", new Dictionary<string, string>())));
        Assert.Equal(1, hwnd.Calls);
        Assert.Equal(1, workspace.Calls);
    }

    [Fact]
    public async Task RealActivators_RejectMissingWindowPayload()
    {
        var router = new TaskRouter([new HwndWindowActivator(), new WorkspaceWindowActivator()]);
        Assert.True(new HwndWindowActivator().CanHandle("HWND"));
        Assert.True(new WorkspaceWindowActivator().CanHandle("Workspace"));
        Assert.False(await router.ActivateAsync(Sample("hwnd", new Dictionary<string, string>())));
        Assert.False(await router.ActivateAsync(Sample("workspace", new Dictionary<string, string>())));
        Assert.False(await router.ActivateAsync(Sample("cdp", new Dictionary<string, string> { ["hwnd"] = "1" })));
    }

    private static AgentTaskEvent Sample(string routeType, Dictionary<string, string> payload)
    {
        return new AgentTaskEvent(
            "evt",
            "cursor",
            "ctx",
            "title",
            null,
            AgentTaskState.Completed,
            DateTimeOffset.UnixEpoch,
            routeType,
            payload);
    }

    private sealed class RecordingActivator : ITargetActivator
    {
        private readonly string _routeType;

        public RecordingActivator(string routeType)
        {
            _routeType = routeType;
        }

        public int Calls { get; private set; }

        public IReadOnlyDictionary<string, string>? LastPayload { get; private set; }

        public bool CanHandle(string routeType)
        {
            return string.Equals(routeType, _routeType, StringComparison.OrdinalIgnoreCase);
        }

        public Task<bool> ActivateAsync(IReadOnlyDictionary<string, string> payload, CancellationToken ct)
        {
            Calls++;
            LastPayload = payload;
            return Task.FromResult(true);
        }
    }
}
