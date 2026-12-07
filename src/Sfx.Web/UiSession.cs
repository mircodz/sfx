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

    private static long s_notices;
    private readonly Lock _noticesLock = new();
    private readonly List<NoticeDto> _notices = [];

    /// <summary>The last few things said about this connection, e.g. a sign-in code or that it was lost; a tab shows each once.</summary>
    public IReadOnlyList<NoticeDto> Notices
    {
        get
        {
            lock (_noticesLock)
            {
                return [.. _notices];
            }
        }
    }

    /// <summary>The newest notice's id, 0 for none; ids grow across connections, so a tab tells which it hasn't shown.</summary>
    public long LatestNotice
    {
        get
        {
            lock (_noticesLock)
            {
                return _notices.Count > 0 ? _notices[^1].Id : 0;
            }
        }
    }

    internal void Notice(string text, bool error)
    {
        lock (_noticesLock)
        {
            _notices.Add(new NoticeDto(Interlocked.Increment(ref s_notices), text, error));
            if (_notices.Count > 10)
            {
                _notices.RemoveAt(0);
            }
        }
    }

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

    /// <summary>One walk serves every tab; while a newer one runs, the last is served, so a slow walk never holds up a poll.</summary>
    public Task<IReadOnlyList<ClusterReplicaDto>> GetClusterReplicasAsync(CancellationToken cancellationToken) =>
        Cache.GetAsync(Freshness.Walk, nameof(GetClusterReplicasAsync), ct => ClusterReplicas.LoadAsync(Queries, ct), cancellationToken);

    /// <summary>Shared by every tab.</summary>
    public Task<IReadOnlyList<ClusterReplicaDto>> GetServiceReplicasAsync(string applicationId, string serviceId, CancellationToken cancellationToken) =>
        Cache.GetAsync(
            Freshness.Replicas,
            (nameof(GetServiceReplicasAsync), applicationId, serviceId),
            ct => ClusterReplicas.LoadServiceAsync(Queries, applicationId, serviceId, ct),
            cancellationToken);

    private readonly byte[] _signingKey = RandomNumberGenerator.GetBytes(32);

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
