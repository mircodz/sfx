using System.Security.Cryptography;
using System.Text;
using Sfx.Core;
using Sfx.Core.Actions;

namespace Sfx.Web;

/// <summary>One connected cluster, shared by every browser tab; <see cref="UiHost"/> replaces it on a context switch.</summary>
/// <param name="resolved">The context after folder rules, with its folder's label and color.</param>
public sealed partial class UiSession(ClusterSession session, ActionLog log, string version, ResolvedContext? resolved = null)
    : ActionSession(session, log)
{
    /// <summary>This connection, as tabs know it: switching back to it keeps it, a new connection to the same context doesn't.</summary>
    public string Id { get; } = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));

    private ResolvedContext? _resolved = resolved;
    public string? Label => _resolved?.Label;
    public string? Color => _resolved?.Color;
    public DeployedQueries Deployed { get; } = new(session.Queries.Client);
    public UpgradeQueries Upgrades { get; } = new(session.Queries);
    public EventQueries Events { get; } = new(session.Queries);
    public ClusterOverview Overview { get; } = new(session.Queries);
    public string Version => version;

    /// <summary>Whether the riskiest actions are offered; starts as the context says, then toggled from the browser.</summary>
    public bool Power { get; set; } = SavedPower(session.Context);

    /// <summary>Switched to again: power as saved, and its folder's label and color as they are now.</summary>
    internal void Reset(ResolvedContext resolved)
    {
        _resolved = resolved;
        Power = SavedPower(resolved.Context);
    }

    private static bool SavedPower(ClusterContext context) => !context.ReadOnly && context.Power;

    public async Task<bool> HasEventStoreAsync(CancellationToken cancellationToken) =>
        (await GetSystemServicesAsync(cancellationToken)).EventStore;

    /// <summary>Whether Azure's Service Fabric resource provider manages this cluster; read once from the manifest.</summary>
    internal Task<bool> IsAzureManagedAsync(CancellationToken cancellationToken) => ClusterUpgrades.IsAzureManagedAsync(cancellationToken);

    /// <summary>Whether Azure manages this cluster; null when the manifest couldn't be read.</summary>
    internal async Task<bool?> AzureManagedOrUnknownAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await IsAzureManagedAsync(cancellationToken);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    private static readonly TimeSpan ServiceReplicasLifetime = TimeSpan.FromSeconds(15);

    private readonly StaleCache<IReadOnlyList<ClusterReplicaDto>> _replicas =
        new(TimeSpan.FromMinutes(2), ct => ClusterReplicas.LoadAsync(session.Queries, ct));

    /// <summary>
    /// One walk serves every tab; once stale, the last walk is still served while a new one runs in the background, so
    /// a slow walk never holds up a poll.
    /// </summary>
    public Task<IReadOnlyList<ClusterReplicaDto>> GetClusterReplicasAsync(CancellationToken cancellationToken) =>
        _replicas.GetAsync(cancellationToken);

    private readonly Lock _serviceReplicasLock = new();
    private readonly Dictionary<string, (DateTime At, Task<IReadOnlyList<ClusterReplicaDto>> Load)> _serviceReplicas = [];

    /// <summary>Shared by every tab.</summary>
    public Task<IReadOnlyList<ClusterReplicaDto>> GetServiceReplicasAsync(string applicationId, string serviceId, CancellationToken cancellationToken)
    {
        var now = DateTime.UtcNow;
        Task<IReadOnlyList<ClusterReplicaDto>> load;
        lock (_serviceReplicasLock)
        {
            foreach (var stale in _serviceReplicas.Where(kv => kv.Value.Load.IsCompleted && now - kv.Value.At >= ServiceReplicasLifetime).Select(kv => kv.Key).ToList())
            {
                _serviceReplicas.Remove(stale);
            }

            var key = $"{applicationId}\n{serviceId}";
            // A failed load isn't kept, so the next poll asks again.
            if (!_serviceReplicas.TryGetValue(key, out var entry) || entry.Load.IsFaulted || entry.Load.IsCanceled)
            {
                entry = (now, Task.Run(async () =>
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
                    return await ClusterReplicas.LoadServiceAsync(Queries, applicationId, serviceId, timeout.Token);
                }));
                _serviceReplicas[key] = entry;
            }
            load = entry.Load;
        }
        return load.WaitAsync(cancellationToken);
    }

    private readonly byte[] _signingKey = RandomNumberGenerator.GetBytes(32);

    protected override void Changed()
    {
        ForgetUpgrades();
        ForgetStore();
    }

    /// <summary>A MAC over an action and its target, keyed per run, so the browser can hand both back but not change them.</summary>
    public string Sign(string actionId, IReadOnlyDictionary<string, string> target)
    {
        // The context is part of what's signed, and each connection has its own key: a page left open on one cluster
        // can't run its actions on another after a switch.
        var canonical = Context.Name + "\n" + actionId + "\n" +
            string.Join("\n", target.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => $"{kv.Key}={kv.Value}"));
        return Convert.ToHexStringLower(HMACSHA256.HashData(_signingKey, Encoding.UTF8.GetBytes(canonical)));
    }

    public bool Verify(string actionId, IReadOnlyDictionary<string, string> target, string? signature) =>
        signature is not null
        && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(Sign(actionId, target)), Encoding.UTF8.GetBytes(signature));
}
