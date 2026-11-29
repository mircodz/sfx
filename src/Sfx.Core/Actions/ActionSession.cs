namespace Sfx.Core.Actions;

/// <summary>Optional system services; what the cluster doesn't run isn't offered.</summary>
public sealed record SystemServices(bool EventStore, bool RepairManager, bool FaultAnalysis);

/// <summary>What actions need from a connection: the cluster's clients, which system services it runs, and the action log.</summary>
public class ActionSession(ClusterSession cluster, ActionLog log)
{
    private readonly Lock _logLock = new();
    private Task<SystemServices>? _systemServices;
    private (DateTime At, bool Enabled)? _defaultServicesUpgrade;
    private ApplicationLifecycle? _lifecycle;
    private ImageStore? _imageStore;
    private ServiceSettings? _serviceSettings;

    public ClusterSession Cluster => cluster;
    public ClusterContext Context => cluster.Context;
    public bool ReadOnly => cluster.Context.ReadOnly;
    public ClusterQueries Queries => cluster.Queries;
    public ClusterInspector Inspector { get; } = new(cluster.Queries.Client);
    public ClusterOperations Operations { get; } = new(cluster.Queries.Client);
    public ClusterUpgrades ClusterUpgrades { get; } = new(cluster.Queries.Client);

    /// <summary>Shares this session's cached EnableDefaultServicesUpgrade.</summary>
    public ApplicationLifecycle Lifecycle => _lifecycle ??= new(Queries.Client, DefaultServicesUpgradeEnabledAsync);

    public ImageStore ImageStore => _imageStore ??= new(Queries.Client);
    public ServiceSettings ServiceSettings => _serviceSettings ??= new(Queries.Client);

    /// <summary>
    /// Which optional system services the cluster runs; asked once per connection since they rarely change. A failed
    /// check isn't kept.
    /// </summary>
    public Task<SystemServices> GetSystemServicesAsync(CancellationToken cancellationToken)
    {
        var check = _systemServices ??= LoadSystemServicesAsync();
        if (check.IsFaulted)
        {
            _systemServices = null;
        }
        return check.WaitAsync(cancellationToken);
    }

    /// <summary>Null until checked, so nothing is hidden early.</summary>
    public SystemServices? KnownSystemServices => _systemServices is { IsCompletedSuccessfully: true } done ? done.Result : null;

    /// <summary>For tests: what the cluster runs, without asking it.</summary>
    internal void KnowSystemServices(SystemServices services) => _systemServices = Task.FromResult(services);

    private async Task<SystemServices> LoadSystemServicesAsync()
    {
        var names = (await Queries.GetServicesAsync(ClusterQueries.SystemApplicationId, CancellationToken.None))
            .Select(svc => svc.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        bool Has(string service) => names.Contains($"{ClusterQueries.SystemApplicationName}/{service}");
        return new SystemServices(Has("EventStoreService"), Has("RepairManagerService"), Has("FaultAnalysisService"));
    }

    /// <summary>ClusterManager/EnableDefaultServicesUpgrade, read from the cluster manifest.</summary>
    public async Task<bool> DefaultServicesUpgradeEnabledAsync(CancellationToken cancellationToken)
    {
        if (_defaultServicesUpgrade is { } cached && DateTime.UtcNow - cached.At < TimeSpan.FromMinutes(1))
        {
            return cached.Enabled;
        }
        var enabled = DefaultServices.UpgradeEnabled(await Inspector.GetClusterManifestAsync(cancellationToken));
        _defaultServicesUpgrade = (DateTime.UtcNow, enabled);
        return enabled;
    }

    /// <summary>Appends to the action log; returns why it couldn't, rather than throwing.</summary>
    public string? TryLog(string action, string outcome)
    {
        try
        {
            lock (_logLock)
            {
                log.Append(cluster.Context.Name, cluster.Endpoint.ToString(), action, outcome);
            }
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ex.Message;
        }
    }

    public IReadOnlyList<ActionLogEntry> ReadLog(int count)
    {
        lock (_logLock)
        {
            return log.ReadLast(count);
        }
    }
}
