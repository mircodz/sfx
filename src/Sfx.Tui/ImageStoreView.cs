using System.Collections.Concurrent;
using System.Globalization;
using Cellar.Layout;
using Cellar.Text;
using Cellar.Theming;
using Cellar.Widgets;
using Sfx.Core;
using static Sfx.Tui.Styles;

namespace Sfx.Tui;

/// <summary>A folder or file in the image store, with the package a top-level folder holds.</summary>
/// <param name="Size">In bytes; for a folder, null until it's been added up.</param>
/// <param name="LookedIn">Whether it's known if the folder holds a package: a top-level folder, once the packages were read.</param>
public sealed record StoreEntry(
    string Path,
    string Name,
    bool Folder,
    long? Size,
    long? FileCount,
    DateTime? Modified,
    ImageStorePackage? Package,
    bool LookedIn);

/// <summary>
/// The image store, a folder per page under the breadcrumb: Enter opens a folder, backspace goes up. Top-level
/// folders holding a package say which type and version, and whether it's provisioned. Folder sizes are added up in
/// the background and show from the next refresh.
/// </summary>
public sealed partial class Views
{
    private static readonly TimeSpan StoreCacheFor = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan SizeBudget = TimeSpan.FromSeconds(1.5);

    private readonly ConcurrentDictionary<string, Task<long>> _folderSizes = new();
    private (DateTime At, Task<IReadOnlyList<ImageStorePackage>> Packages)? _packages;
    private (DateTime At, Task<ImageStoreUsage?> Usage)? _usage;

    public IResourceView ImageStoreRoot() => ImageStoreFolder("");

    public IResourceView ImageStoreFolder(string path)
    {
        var folder = ImageStore.Normalize(path);
        string? note = null;
        ResourceView<StoreEntry>? view = null;
        view = new ResourceView<StoreEntry>(
            "image store" + (folder.Length > 0 ? " › " + folder : ""),
            folder.Length == 0 ? "store" : ImageStore.NameOf(folder),
            async ct =>
            {
                var (entries, usage) = await StoreEntriesAsync(folder, ct);
                note = usage;
                return entries;
            },
            e => e.Path)
            {
                OnOpen = e => e.Folder ? ImageStoreFolder(e.Path) : null,
                Empty = folder.Length == 0 ? "the image store is empty; u uploads a folder or package" : "empty folder",
                Note = () => note,
            }
            .HighlightingChanges()
            .Acting(StoreActions())
            .Offering(
                [
                    new AppAction(ImageStore.UploadActionId, "Upload a folder or package from this machine here", (string? local) => Upload(local, folder))
                    {
                        Group = "Image store",
                        Keys = ["u"],
                        Commands = ["upload"],
                        ArgumentHint = "<path>",
                        When = () => !session.ReadOnly && !ImageStore.IsReserved(folder),
                    },
                ])
            .Column(
                "NAME",
                Constraint.Fill(2),
                e => e.Folder ? Colored(e.Name + "/", Theme.Current.Accent) : Plain(e.Name),
                e => (e.Folder ? "0" : "1") + e.Name)
            .Column("SIZE", Constraint.Length(9), e => e.Size is null ? Muted(e.Folder ? "…" : "-") : Plain(Bytes(e.Size)), e => e.Size, Justify.Right)
            .Column(
                "FILES",
                Constraint.Length(6),
                e => e.FileCount is { } n ? Plain(n.ToString(CultureInfo.InvariantCulture)) : Muted("-"),
                e => e.FileCount,
                Justify.Right)
            .Column("PACKAGE", Constraint.Fill(2), e => PackageText(e.Package), e => e.Package?.TypeName)
            .Column(
                "MODIFIED",
                Constraint.Length(16),
                e => e.Modified is { } at ? Plain(at.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)) : Muted("-"),
                e => e.Modified);
        return view;
    }

    private static StyledText PackageText(ImageStorePackage? package) => package switch
    {
        null => Muted(""),
        { Provisioned: { } type } => StyledText.Of($"{type.Name} {type.Version} ").Fg(Theme.Current.Foreground)
            .Append(type.Status == "Available" ? "provisioned" : type.Status.ToLowerInvariant()).Fg(type.Status == "Available" ? Theme.Current.Success : Theme.Current.Warning),
        { TypeName: { } name } => StyledText.Of($"{name} {package.TypeVersion ?? ""}".TrimEnd() + " ").Fg(Theme.Current.Foreground)
            .Append("not provisioned").Fg(Theme.Current.Warning),
        _ => Colored("package, not provisioned", Theme.Current.Warning),
    };

    /// <summary>A folder's entries, folders first; at the root, with packages and how much of the store is used.</summary>
    private async Task<(IReadOnlyList<StoreEntry> Entries, string? Usage)> StoreEntriesAsync(string folder, CancellationToken cancellationToken)
    {
        var listing = await session.ImageStore.GetContentAsync(folder, cancellationToken);
        var root = folder.Length == 0;
        var packages = root ? Cached(ref _packages, () => session.ImageStore.GetPackagesAsync(CancellationToken.None)) : null;
        var usage = root ? Cached(ref _usage, () => session.ImageStore.GetUsageAsync(CancellationToken.None)) : null;

        // Sizes take a call per folder (more on old clusters): wait a moment for them, then leave the rest for later.
        var sizes = listing.Folders.ToDictionary(f => f.Path, f => _folderSizes.GetOrAdd(f.Path, path => FolderSizeAsync(path)));
        await Task.WhenAny(Task.WhenAll(sizes.Values), Task.Delay(SizeBudget, cancellationToken));

        Dictionary<string, ImageStorePackage>? byPath = null;
        if (packages is not null)
        {
            try
            {
                var read = await packages.WaitAsync(SizeBudget, cancellationToken);
                byPath = new Dictionary<string, ImageStorePackage>(StringComparer.OrdinalIgnoreCase);
                foreach (var package in read)
                {
                    byPath[ImageStore.Normalize(package.Path)] = package;
                }
            }
            catch (TimeoutException)
            {
            }
        }

        string? used = null;
        if (usage is not null)
        {
            try
            {
                used = UsageText(await usage.WaitAsync(SizeBudget, cancellationToken));
            }
            catch (TimeoutException)
            {
            }
        }

        var entries = listing.Folders
            .Select(f => new StoreEntry(
                f.Path,
                f.Name,
                true,
                sizes[f.Path].IsCompletedSuccessfully ? sizes[f.Path].Result : null,
                f.FileCount,
                null,
                byPath?.GetValueOrDefault(ImageStore.Normalize(f.Path)),
                byPath is not null))
            .Concat(listing.Files.Select(f => new StoreEntry(f.Path, f.Name, false, f.Size, null, f.Modified, null, false)))
            .ToList();
        return (entries, used);
    }

    private async Task<long> FolderSizeAsync(string path)
    {
        try
        {
            return await session.ImageStore.GetFolderSizeAsync(path, CancellationToken.None);
        }
        catch
        {
            // Asked again next time rather than remembered as failed.
            _folderSizes.TryRemove(path, out _);
            throw;
        }
    }

    /// <summary>"1.2 GB used · 40 GB free": what the store's parts use, and what's left on its disk.</summary>
    internal static string? UsageText(ImageStoreUsage? usage)
    {
        if (usage is null)
        {
            return null;
        }
        var parts = new[] { usage.Metadata, usage.Staging, usage.Copy, usage.Register }.Where(u => u?.Bytes is not null).ToList();
        var used = parts.Count == 0 ? null : $"{Bytes(parts.Sum(u => u!.Bytes!.Value))} used";
        var free = usage.DiskAvailable is { } available ? $"{Bytes(available)} free" : null;
        var text = string.Join(" · ", new[] { used, free }.OfType<string>());
        return text.Length == 0 ? null : text;
    }

    private static Task<T> Cached<T>(ref (DateTime At, Task<T> Value)? cache, Func<Task<T>> load)
    {
        if (cache is { } cached && DateTime.UtcNow - cached.At < StoreCacheFor && !cached.Value.IsFaulted)
        {
            return cached.Value;
        }
        var task = load();
        cache = (DateTime.UtcNow, task);
        return task;
    }

    /// <summary>Forgets what was read about the store, after a change.</summary>
    public void StoreChanged()
    {
        _packages = null;
        _usage = null;
        _folderSizes.Clear();
    }

    private void Upload(string? local, string folder)
    {
        if (string.IsNullOrWhiteSpace(local))
        {
            host.Command("upload ");
        }
        else
        {
            host.Upload(local, folder);
        }
    }
}
