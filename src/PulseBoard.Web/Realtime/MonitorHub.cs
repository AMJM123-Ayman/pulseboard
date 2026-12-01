using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using PulseBoard.Infrastructure.Scheduling;

namespace PulseBoard.Web.Realtime;

/// <summary>Each signed-in user receives updates for their own monitors only (Clients.User).</summary>
[Authorize]
public sealed class MonitorHub : Hub;

public sealed class SignalRMonitorEvents(IHubContext<MonitorHub> hub) : IMonitorEvents
{
    public Task PublishAsync(string ownerId, MonitorUpdate update, CancellationToken ct) =>
        hub.Clients.User(ownerId).SendAsync("monitor", update, ct);
}
