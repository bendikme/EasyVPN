namespace EasyVPN;

/// <summary>
/// Sets up the "EasyVPN L2" TAP adapter, and the TAP driver every VPN client's TAP adapters share,
/// with layer2.ps1, shipped beside the exe. Changing either takes SYSTEM or an administrator.
/// </summary>
public static class Layer2Setup
{
    private static readonly string Script = Path.Combine(AppContext.BaseDirectory, "layer2.ps1");
    private static readonly TimeSpan Limit = TimeSpan.FromMinutes(2);

    /// <param name="Adapter">The adapter is there.</param>
    /// <param name="Tapctl">OpenVPN's tapctl, which makes it, is there.</param>
    /// <param name="Bridged">It is in a Network Bridge.</param>
    /// <param name="Drivers">Every TAP adapter on this machine is on the newest TAP driver: on different ones, some do not start.</param>
    /// <param name="Problem">Windows' code for why the adapter does not start; 0 when it does.</param>
    public sealed record State(bool Adapter, bool Tapctl, bool Bridged, bool Drivers = true, int Problem = 0);

    /// <param name="Busy">Nothing was changed: a VPN is up through a TAP adapter.</param>
    /// <param name="Restart">Windows wants a restart to finish.</param>
    public sealed record Change(bool Busy, bool Restart);

    public static async Task<State> StatusAsync(CancellationToken ct)
    {
        var lines = new List<string>();
        await PowerShell.RunFileAsync(Script, ["Status"], new Dictionary<string, string>(), Limit, lines.Add, ct);
        return Read(lines);
    }

    /// <summary>What the script's Status printed.</summary>
    public static State Read(IReadOnlyCollection<string> lines)
    {
        // A status cut short says nothing of the drivers: nothing to put right, then.
        var problem = lines.FirstOrDefault(l => l.StartsWith("problem=", StringComparison.OrdinalIgnoreCase))?["problem=".Length..];
        return new State(Is("adapter"), Is("tapctl"), Is("bridged"),
            !lines.Contains("drivers=False", StringComparer.OrdinalIgnoreCase),
            int.TryParse(problem, out var code) ? code : 0);

        bool Is(string name) => lines.Contains($"{name}=True", StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Moves every TAP adapter to the newest TAP driver there is, unless one of them is in use.</summary>
    /// <exception cref="InvalidOperationException">It could not be done, saying why.</exception>
    public static Task<Change> UpdateDriversAsync(Action<string> log, CancellationToken ct) => RunAsync(["Drivers"], log, ct);

    /// <summary>Adds the adapter if it is missing; a workstation's also gets a metric that keeps its default route.</summary>
    /// <exception cref="InvalidOperationException">It could not be made, saying why.</exception>
    public static Task<Change> CreateAsync(bool workstation, Action<string> log, CancellationToken ct) =>
        RunAsync(workstation ? ["Create", "-Workstation"] : ["Create"], log, ct);

    private static async Task<Change> RunAsync(string[] args, Action<string> log, CancellationToken ct)
    {
        var lines = new List<string>();
        var code = await PowerShell.RunFileAsync(Script, args, new Dictionary<string, string>(), Limit, lines.Add, ct);
        var busy = lines.Remove("busy=True");
        var restart = lines.RemoveAll(l => l == "restart=True") > 0;
        foreach (var line in lines) log(line);
        if (code != 0) throw new InvalidOperationException(lines.LastOrDefault() ?? $"layer2.ps1 failed (exit code {code}).");
        return new Change(busy, restart);
    }
}
