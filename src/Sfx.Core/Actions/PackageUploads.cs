using System.Globalization;
using Microsoft.ServiceFabric.Common;

namespace Sfx.Core.Actions;

/// <summary>Uploading a package from this machine to the image store, as an operation: the same from every front end.</summary>
public static class PackageUploads
{
    public static readonly TimeSpan Timeout = TimeSpan.FromHours(6);

    /// <summary>Refuses a type version that's already provisioned, before uploading it again.</summary>
    public static async Task RefuseProvisionedAsync(ActionSession s, string typeName, string typeVersion, CancellationToken cancellationToken)
    {
        var existing = await s.Inspector.GetApplicationTypeVersionsAsync(typeName, cancellationToken);
        if (existing.FirstOrDefault(t => t.Version == typeVersion) is { } type)
        {
            throw SfxException.Conflict(
                $"{typeName} {typeVersion} is already {(type.Status == ApplicationTypeStatus.Provisioning ? "being provisioned" : "provisioned")}. " +
                "Unprovision it first, or give the package a new version.");
        }
    }

    /// <summary>Logs the upload as requested and lists it as running.</summary>
    public static Operation Begin(ActionSession s, string storePath, string description) =>
        s.Begin(ImageStore.UploadActionId, $"store:/{storePath}", description, "Starting the upload.");

    /// <summary>
    /// Uploads <paramref name="folder"/> to <paramref name="storePath"/>; with a <paramref name="type"/>, provisions it and
    /// follows it until it's available. Finishes the operation however that ends.
    /// </summary>
    /// <param name="uploaded">Called once the files are in the store, or failed to get there: the folder can go.</param>
    public static async Task RunAsync(
        ActionSession s,
        Operation operation,
        string folder,
        string storePath,
        (string Name, string Version)? type,
        Action? uploaded = null)
    {
        using var timeout = new CancellationTokenSource(Timeout);
        string? failure = null;
        try
        {
            var reporter = new Reporter(p => s.Progress(operation, "Uploading " + Progress(p), p.Fraction));
            await s.ImageStore.UploadFolderAsync(folder, storePath, reporter, timeout.Token);
        }
        catch (Exception ex)
        {
            failure = Failure("The upload failed", ex, timeout.IsCancellationRequested);
        }
        var leftover = CleanUp(uploaded);

        if (failure is not null)
        {
            s.Finish(operation, OperationPhase.Failed, failure + leftover);
            return;
        }
        if (type is not var (name, version))
        {
            s.Finish(operation, OperationPhase.Done, $"Uploaded to {storePath}.{leftover}");
            return;
        }
        s.Progress(operation, $"Provisioning {name} {version}.{leftover}", null);
        try
        {
            await s.Lifecycle.ProvisionAsync(storePath, timeout.Token);
        }
        catch (Exception ex)
        {
            s.Finish(operation, OperationPhase.Failed, Failure($"Uploaded to {storePath}, but provisioning failed", ex, timeout.IsCancellationRequested));
            return;
        }
        var started = DateTime.UtcNow;
        await s.FollowAsync(operation, async ct => Settle.TypeProvisioned(
            (await s.Queries.GetApplicationTypesAsync(ct)).FirstOrDefault(t => t.Name == name && t.Version == version),
            name,
            version,
            DateTime.UtcNow - started));
    }

    /// <summary>"12 of 40 files, 18 of 52 MB".</summary>
    public static string Progress(UploadProgress p)
    {
        var (unit, size) = p.BytesTotal switch
        {
            >= 1L << 30 => ("GB", 1L << 30),
            >= 1L << 20 => ("MB", 1L << 20),
            _ => ("KB", 1L << 10),
        };
        static string Amount(long bytes, long size) =>
            (bytes / (double)size).ToString(bytes >= size * 10 || bytes == 0 ? "0" : "0.#", CultureInfo.InvariantCulture);
        return $"{p.FilesDone} of {p.FilesTotal} files, {Amount(p.BytesDone, size)} of {Amount(p.BytesTotal, size)} {unit}";
    }

    /// <summary>Runs the caller's clean-up; a file it can't remove (one still open, say) is said rather than thrown.</summary>
    private static string CleanUp(Action? uploaded)
    {
        try
        {
            uploaded?.Invoke();
            return "";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $" Its local copy couldn't be removed: {ex.Message.TrimEnd('.')}.";
        }
    }

    /// <param name="ranOut">Whether the whole upload's <see cref="Timeout"/> ran out, rather than one request's.</param>
    private static string Failure(string what, Exception ex, bool ranOut) => ex switch
    {
        SfxException refused => refused.Message,
        OperationCanceledException when ranOut => $"{what}: it took longer than {Timeout.TotalHours:0} hours.",
        _ => $"{what}: {ClusterConnector.Describe(ex).TrimEnd('.')}.",
    };

    /// <summary>Reports on the uploading thread, never going backwards (files upload in parallel).</summary>
    public sealed class Reporter(Action<UploadProgress> report) : IProgress<UploadProgress>
    {
        private readonly Lock _lock = new();
        private UploadProgress? _last;

        public void Report(UploadProgress value)
        {
            lock (_lock)
            {
                var next = _last is { } last
                    ? value with { FilesDone = Math.Max(value.FilesDone, last.FilesDone), BytesDone = Math.Max(value.BytesDone, last.BytesDone) }
                    : value;
                if (next == _last)
                {
                    return;
                }
                _last = next;
                report(next);
            }
        }
    }
}
