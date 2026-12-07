using Sfx.Core;

namespace Sfx.Web;

public sealed partial class UiSession
{
    /// <summary>Shared by every tab.</summary>
    internal Task<ApiOverview.Overview> GetOverviewAsync(CancellationToken cancellationToken) =>
        Cache.GetAsync(Freshness.Live, nameof(GetOverviewAsync), ct => ApiOverview.LoadAsync(this, ct), cancellationToken);

    /// <summary>The cluster's and every application's last upgrade; cached because it costs a call per application.</summary>
    internal Task<IReadOnlyList<UpgradeRow>> GetUpgradesAsync(CancellationToken cancellationToken) =>
        Cache.GetAsync(Freshness.Upgrades, nameof(GetUpgradesAsync), Upgrades.GetUpgradesAsync, cancellationToken);
}
