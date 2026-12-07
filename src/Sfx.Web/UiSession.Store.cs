using Sfx.Core;

namespace Sfx.Web;

public sealed partial class UiSession
{
    /// <summary>Top-level folders holding a package; cached because it costs a call per folder.</summary>
    internal Task<IReadOnlyList<ImageStorePackage>> GetStorePackagesAsync(CancellationToken cancellationToken) =>
        Cache.GetAsync(Freshness.Store, nameof(ImageStorePackage), ImageStore.GetPackagesAsync, cancellationToken);

    /// <summary>Null when the cluster can't say; a missing folder is a not-found <see cref="SfxException"/> and isn't kept.</summary>
    internal Task<long?> GetFolderSizeAsync(string path, CancellationToken cancellationToken)
    {
        var key = FolderSizeKey(path);
        return Cache.GetAsync(Freshness.FolderSize, key, ct => FolderSizeAsync(key.Path, ct), cancellationToken);
    }

    /// <summary>A size read within its freshness, without asking the cluster; null otherwise.</summary>
    internal long? KnownFolderSize(string path) => Cache.TryPeek(Freshness.FolderSize, FolderSizeKey(path), out long? size) ? size : null;

    private static (string Kind, string Path) FolderSizeKey(string path) => ("folder size", ImageStore.Normalize(path));

    private async Task<long?> FolderSizeAsync(string path, CancellationToken cancellationToken)
    {
        try
        {
            return await ImageStore.GetFolderSizeAsync(path, cancellationToken);
        }
        catch (Exception ex) when (ex is not SfxException { Kind: ErrorKind.NotFound } && !cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    private Task<bool?>? _imageStoreBrowsable;

    /// <summary>
    /// False only when listing the root is refused because it isn't the native store; any other failure counts as yes
    /// and is asked again next time.
    /// </summary>
    internal async Task<bool> ImageStoreBrowsableAsync(CancellationToken cancellationToken)
    {
        var check = _imageStoreBrowsable ??= CheckImageStoreAsync();
        if (await check.WaitAsync(cancellationToken) is { } known)
        {
            return known;
        }
        _imageStoreBrowsable = null;
        return true;
    }

    private async Task<bool?> CheckImageStoreAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            await ImageStore.GetContentAsync(null, timeout.Token);
            return true;
        }
        catch (SfxException ex) when (ex.Kind is ErrorKind.Conflict)
        {
            return false;
        }
        catch (Exception)
        {
            return null;
        }
    }
}
