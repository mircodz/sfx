using Sfx.Core;

namespace Sfx.Web;

public sealed partial class UiSession
{
    public RepairQueries Repairs { get; } = new(session.Queries);

    /// <summary>Cluster load per metric from one call, shared by every tab.</summary>
    public Task<LoadDto> GetLoadAsync(CancellationToken cancellationToken) =>
        Cache.GetAsync(Freshness.Live, nameof(GetLoadAsync), ct => ApiLoad.LoadAsync(this, includeNodes: false, ct), cancellationToken);

    /// <summary>Cluster load with each node's; one walk of the nodes serves every tab.</summary>
    public Task<LoadDto> GetNodeLoadAsync(CancellationToken cancellationToken) =>
        Cache.GetAsync(Freshness.Walk, nameof(GetNodeLoadAsync), ct => ApiLoad.LoadAsync(this, includeNodes: true, ct), cancellationToken);

    /// <summary>
    /// The manifest's declared capacities tell a capacity of 0 (nothing may be placed) from an unset one. If it can't
    /// be read, no capacity of 0 counts as a limit.
    /// </summary>
    public Task<NodeCapacities> GetDeclaredCapacitiesAsync(CancellationToken cancellationToken) =>
        Cache.GetAsync(Freshness.Settings, nameof(NodeCapacities), DeclaredCapacitiesAsync, cancellationToken);

    private async Task<NodeCapacities> DeclaredCapacitiesAsync(CancellationToken cancellationToken)
    {
        try
        {
            return NodeCapacities.Parse(await Inspector.GetClusterManifestAsync(cancellationToken));
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return NodeCapacities.None;
        }
    }

    /// <summary>
    /// Node names by id, for what the cluster reports by id only. A node keeps its id, so the list is re-asked early
    /// only when an id is missing (a node added since). If it can't be had, ids aren't resolved.
    /// </summary>
    internal async Task<IReadOnlyDictionary<string, string>> GetNodeNamesAsync(IEnumerable<string> ids, CancellationToken cancellationToken)
    {
        var wanted = ids.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (wanted.Count == 0)
        {
            return new Dictionary<string, string>();
        }
        try
        {
            var names = await Cache.GetAsync(Freshness.Settings, nameof(GetNodeNamesAsync), NodeNamesAsync, cancellationToken);
            if (wanted.Any(id => !names.ContainsKey(id)))
            {
                Cache.Forget(Freshness.Settings, nameof(GetNodeNamesAsync));
            }
            return names;
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return new Dictionary<string, string>();
        }
    }

    private async Task<IReadOnlyDictionary<string, string>> NodeNamesAsync(CancellationToken cancellationToken) =>
        ApiLoad.NamesById(await Queries.GetNodesAsync(cancellationToken));
}
