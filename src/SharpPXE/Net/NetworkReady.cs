// =====================================================================================
//  NetworkReady.cs - waiting for the network when Windows starts the service at boot
// =====================================================================================
//
//  At boot the service can start before Windows has finished with the network adapters:
//    - The adapter may not be up yet, or may still be waiting for a DHCP lease.
//    - A new address is first "tentative": it is already listed, but Windows is still checking
//      that no other computer uses it (duplicate address detection). Binding a socket to it
//      fails with WSAEADDRNOTAVAIL (10049) until that check ends, a few seconds later.
//
//  So the service waits until it can bind a socket to its addresses. This must not happen
//  before the service has told Windows that it runs: until then the Service Control Manager
//  starts nothing else, and gives up after 30 seconds. The .NET host reports it just before it
//  starts the hosted services, so StartAsync is safe to wait in. Code that runs while the host is
//  being built, such as ConfigureKestrel, is not: see HttpListeners in HttpFileServer.cs.
//
//  In a console (or from the GUI) nothing waits: the network is up by then, and a wrong bind=
//  should show at once.
// =====================================================================================

using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.WindowsServices;

namespace SharpPXE.Net;

/// <summary>Holds the other services back until the addresses to serve on can be used. Register it first.</summary>
public sealed class NetworkReady(Config cfg) : IHostedService
{
    static readonly TimeSpan Limit = TimeSpan.FromSeconds(60);
    static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// Waits, then checks that there is something to serve on. When there is not, the exception
    /// ends the process, and the service's recovery actions start it again.
    /// </summary>
    public async Task StartAsync(CancellationToken ct)
    {
        if (!WindowsServiceHelpers.IsWindowsService()) return; // Program.cs already checked
        await WaitFor(cfg, Limit, ct);
        var ifaces = cfg.ResolveInterfaces();
        if (ifaces.Count == 0)
        {
            Log.Error(Config.NoInterfaces);
            throw new InvalidOperationException(Config.NoInterfaces);
        }
        Log.Info("Interfaces: " + string.Join(", ", ifaces.Select(i => i.Ip)));
    }

    public Task StopAsync(CancellationToken ct) => Task.CompletedTask;

    /// <summary>
    /// Waits until every address can be used, up to the time limit. Returns false when one still
    /// can't. Stopping the service cancels the wait.
    /// </summary>
    internal static async Task<bool> WaitFor(Config cfg, TimeSpan limit, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        var pending = Pending(cfg);
        if (pending is null) return true;

        Log.Info($"Network: waiting for {pending}");
        while (clock.Elapsed < limit)
        {
            await Task.Delay(Interval, ct);
            pending = Pending(cfg);
            if (pending is null)
            {
                Log.Info($"Network: ready after {clock.Elapsed.TotalSeconds:0.0}s");
                return true;
            }
        }
        Log.Warn($"Network: still waiting for {pending} after {limit.TotalSeconds:0}s, going on without it");
        return false;
    }

    /// <summary>What can't be used yet, or null when everything can.</summary>
    static string? Pending(Config cfg)
    {
        var ready = cfg.ResolveInterfaces(warn: false).Select(i => i.Ip).ToList();
        var missing = cfg.Bind.Where(ip => !ready.Contains(ip))   // not on this machine yet
            .Concat(ready.Where(ip => !CanBind(ip)))              // there, but still tentative
            .ToList();
        if (missing.Count > 0) return string.Join(", ", missing);
        return ready.Count == 0 ? "a network address" : null;
    }

    /// <summary>Whether a socket can use the address now. Port 0 is any free port, so other servers don't matter.</summary>
    static bool CanBind(IPAddress ip)
    {
        using var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        try { s.Bind(new IPEndPoint(ip, 0)); return true; }
        catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AddressNotAvailable) { return false; }
    }
}
