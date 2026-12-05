using Sfx.Core;
using Sfx.Core.Actions;
using Sfx.Web;

namespace Sfx.Cli;

/// <summary><c>sfx store upload</c>: a local folder copied to the image store in chunks, logged and reported as a change.</summary>
internal static class StoreUpload
{
    private const string Warning = "Whatever is already there under that name is overwritten.";

    /// <param name="storePath">Where in the store; null for the folder's name.</param>
    public static Func<UiSession, CancellationToken, Task> Prepare(string local, string? storePath, CliOptions options, CliConsole console, bool json)
    {
        var folder = Path.GetFullPath(local);
        if (!Directory.Exists(folder))
        {
            throw CliFailure.Usage($"There's no folder {folder}.");
        }
        var path = ApiImageStore.StorePath(storePath, ImageStore.SafeName(Path.GetFileName(Path.TrimEndingDirectorySeparator(folder))));
        return (s, ct) => UploadAsync(s, folder, path, options, console, json, ct);
    }

    private static async Task UploadAsync(UiSession s, string folder, string path, CliOptions options, CliConsole console, bool json, CancellationToken ct)
    {
        RunCommand.RequireWritable(s);
        var (entity, description) = ($"store:/{path}", $"Upload {folder} to store:/{path}");
        await s.ImageStore.CheckUploadAsync(folder, path, ct);
        if (options.DryRun)
        {
            var dryRun = new RunCommand.Result(ImageStore.UploadActionId, entity, s.Context.Name, description, "dry-run", "Nothing changed.");
            RunCommand.Report(console, json, dryRun, null);
            return;
        }
        await RunCommand.ConfirmAsync(console, options, s.Context.Name, description, Warning, null, ct);
        var operation = s.Begin(ImageStore.UploadActionId, entity, description, "Starting the upload.");
        var copied = await Output.ShowingAsync(console, CopyAsync(s, operation, folder, path, ct), () => RunCommand.Status(s, operation));
        RunCommand.Report(console, json, copied, null);
    }

    private static async Task<Operation> CopyAsync(UiSession s, Operation operation, string folder, string path, CancellationToken ct)
    {
        var progress = new PackageUploads.Reporter(p => s.Progress(operation, "Uploading " + PackageUploads.Progress(p), p.Fraction));
        try
        {
            await s.ImageStore.UploadFolderAsync(folder, path, progress, ct);
            return s.Finish(operation, OperationPhase.Done, $"Uploaded to {path}.");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            s.Finish(operation, OperationPhase.Failed, "Stopped: sfx was interrupted.");
            throw new CliFailure($"Stopped uploading; store:/{path} may hold part of {folder}.", ExitCode.Interrupted);
        }
        catch (Exception ex)
        {
            // Logged as failed, then left to the error mapper, which knows which exit code the failure means.
            s.Finish(operation, OperationPhase.Failed, ex is SfxException ? ex.Message : $"The upload failed: {ex.GetBaseException().Message}");
            throw;
        }
    }
}
