// SIAARA Viewer. Copyright (c) Sthraas Intelligence Pvt Ltd.

using Microsoft.AspNetCore.Components.Server.Circuits;
using Microsoft.AspNetCore.Http;

namespace Siaara.Viewer.Web.Security;

/// <summary>The browser session of a Blazor circuit (one window): whose window it is (B15, B17, B18).</summary>
public sealed class CircuitUser
{
    /// <summary>The session, once the circuit is up.</summary>
    public ViewerWebSession? Session { get; internal set; }

    /// <summary>The window's user, or null.</summary>
    public Core.Agent.SessionUser? User => Session?.User;
}

/// <summary>
/// Gives each circuit its session (from the connection's request, which passed the launch checks) and runs every event
/// of the circuit as that session's user, so audit lines, jobs and settings are the window's user's.
/// </summary>
internal sealed class UserCircuitHandler(IHttpContextAccessor http, CircuitUser user) : CircuitHandler
{
    public override Task OnCircuitOpenedAsync(Circuit circuit, CancellationToken cancellationToken)
    {
        Capture();
        return Task.CompletedTask;
    }

    public override Task OnConnectionUpAsync(Circuit circuit, CancellationToken cancellationToken)
    {
        Capture();
        return Task.CompletedTask;
    }

    public override Func<CircuitInboundActivityContext, Task> CreateInboundActivityHandler(Func<CircuitInboundActivityContext, Task> next) =>
        async context =>
        {
            Capture();
            using (Core.Agent.CurrentUser.Use(user.User ?? Core.Agent.CurrentUser.Value))
            {
                await next(context).ConfigureAwait(false);
            }
        };

    private void Capture()
    {
        if (user.Session is null && http.HttpContext is HttpContext ctx && LaunchSecurity.SessionOf(ctx) is ViewerWebSession s)
        {
            user.Session = s;
        }
    }
}
