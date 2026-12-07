using Microsoft.ServiceFabric.Common.Exceptions;
using Sfx.Core;
using Sfx.Core.Auth;
using Sfx.Web;

namespace Sfx.Cli;

/// <summary>The scripting commands: <c>sfx get</c>, <c>describe</c>, <c>health</c>, <c>actions</c>, <c>run</c>, <c>wait</c> and <c>store</c>.</summary>
public static class Scripting
{
    public static readonly IReadOnlyList<string> Commands = ["get", "describe", "health", "actions", "run", "wait", "store"];

    public static bool IsCommand(string? word) => word is not null && Commands.Contains(word);

    /// <summary>The scripting section of <c>sfx --help</c>.</summary>
    public const string Usage = """
        sfx get <kind> [<name>]     list nodes, apps, services, partitions, replicas, types, upgrades, repairs or operations
        sfx describe <entity>       what the entity's page shows
        sfx health <entity>         why it's unhealthy, down to the events
        sfx actions <entity>        what can be done to it, and the arguments each takes
        sfx run <action> <entity>   do one of them: [--arg key=value ...] [--dry-run] [--yes] [--wait [<time>]]
        sfx wait <entity> --healthy|--upgraded|--placed|--gone [--timeout <time>]
        sfx store ls|du [<path>]    the image store: what's in it, or sizes largest first
        sfx store upload|rm ...     copy a local folder into it, or delete from it

        -o <format>    get: table, wide, json or name; describe, health, run: text or json; actions: table, wide or json;
                       store: json
        <entity>       cluster, node/<name>, fabric:/<app>[/<service>] (fabric:/ optional), partition/<id>,
                       replica/<partition id>/<id>, type/<name>[@<version>], store:/<path>,
                       codepackage/<node>/<app>/<service package>/<code package>, upgrade/cluster, upgrade/<app>
        The cluster: -c <context>, --endpoint <endpoint> [--auth <methods>], or the active context.
        Only prompts (to sign in, or to confirm a change) when run in a terminal; otherwise a sign-in that needs a person
        fails with exit 5, and a change needs --yes.
        Exit codes: 0 ok, 1 the cluster call failed, found nothing, or the change failed, 2 usage or invalid input,
        3 refused (read-only, not offered, not confirmed) or the cluster's state is in the way, 4 no answer in time or
        the wait ran out, 5 couldn't connect or sign in, 130 interrupted.
        Errors go to stderr: "sfx: <message>", or {"error": "<message>"} with -o json. sfx <command> --help for more.
        """;

    public static string Help(string command) => command switch
    {
        "get" => GetCommand.Help,
        "describe" => DescribeCommand.Help,
        "health" => HealthCommand.Help,
        "actions" => ActionsCommand.Help,
        "run" => RunCommand.Help,
        "wait" => WaitCommand.Help,
        _ => StoreCommand.Help,
    };

    /// <summary>
    /// Runs <paramref name="args"/> (the command first). Checks the arguments before <paramref name="connect"/> is called.
    /// Returns the exit code; see <see cref="ExitCode"/>.
    /// </summary>
    public static async Task<int> RunAsync(
        IReadOnlyList<string> args,
        CliOptions options,
        bool help,
        Func<CancellationToken, Task<UiSession>> connect,
        CliConsole console,
        CancellationToken ct)
    {
        var command = args[0];
        if (help)
        {
            console.Out.WriteLine(Help(command).TrimEnd());
            return ExitCode.Ok;
        }
        var json = options.Output == "json";
        try
        {
            var rest = args.Skip(1).ToList();
            var run = command switch
            {
                "get" => GetCommand.Prepare(rest, options, console),
                "describe" => DescribeCommand.Prepare(rest, options, console),
                "health" => HealthCommand.Prepare(rest, options, console),
                "actions" => ActionsCommand.Prepare(rest, options, console),
                "run" => RunCommand.Prepare(rest, options, console),
                "wait" => WaitCommand.Prepare(rest, options, console),
                "store" => StoreCommand.Prepare(rest, options, console),
                _ => throw CliFailure.Usage($"No command '{command}'."),
            };

            UiSession session;
            try
            {
                session = await connect(ct);
            }
            catch (Exception ex) when (ex is not (CliFailure or AuthConfigurationException or FormatException) && !ct.IsCancellationRequested)
            {
                throw new CliFailure($"could not connect: {ClusterConnector.Describe(ex)}", ExitCode.CannotConnect);
            }
            await using (session.Cluster)
            {
                // Power mode guards the UIs against a stray key; a command names its action, so it offers them all.
                session.Power = !session.ReadOnly;
                await run(session, ct);
            }
            return ExitCode.Ok;
        }
        catch (Exception ex) when (!(ex is OperationCanceledException && ct.IsCancellationRequested))
        {
            var (message, code) = Failure(ex);
            console.Error.WriteLine(json ? Output.JsonError(message) : $"sfx: {message}");
            return code;
        }
    }

    /// <summary>A usage error found before the command ran, written as <paramref name="args"/> asks: one line, or JSON for <c>-o json</c>.</summary>
    public static int Fail(IReadOnlyList<string> args, string message, TextWriter error)
    {
        string? output = null;
        try
        {
            output = CliOptions.Split(args).Options.Output;
        }
        catch (CliFailure)
        {
            // Then it isn't asking for JSON either.
        }
        return Fail(output, message, error);
    }

    /// <summary>A usage error found before the command ran, written as the <c>-o</c> already read asks.</summary>
    public static int Fail(string? output, string message, TextWriter error)
    {
        error.WriteLine(output == "json" ? Output.JsonError(message) : $"sfx: {message}");
        return ExitCode.Usage;
    }

    internal static (string Message, int Code) Failure(Exception ex) => ex switch
    {
        CliFailure f => (f.Message, f.Code),
        AuthConfigurationException or FormatException => (ex.Message, ExitCode.Usage),
        SfxException e => (e.Message, ExitCode.Of(e.Kind)),
        ServiceFabricException => (ex.Message, ExitCode.ClusterFailed),
        OperationCanceledException or TimeoutException => ($"the cluster didn't answer: {ClusterConnector.Describe(ex)}", ExitCode.Timeout),
        _ => (ex.GetBaseException().Message, ExitCode.ClusterFailed),
    };

    /// <summary>The <c>-o</c> asked for, if the command has it, else <paramref name="fallback"/>.</summary>
    internal static string OutputOf(CliOptions options, IReadOnlyList<string> allowed, string fallback) => options.Output switch
    {
        null => fallback,
        var o when allowed.Contains(o) => o,
        var o => throw CliFailure.Usage($"-o {o} isn't one of {string.Join(", ", allowed)}."),
    };

    /// <summary>A usage error for any option <paramref name="command"/> doesn't take; <c>-o</c> and <c>--endpoint</c> are checked elsewhere.</summary>
    internal static void Only(CliOptions options, string command, params string[] applies)
    {
        (string Name, bool Given)[] all =
        [
            ("--filter", options.Filter is not null),
            ("--health", options.Health is not null),
            ("--no-headers", options.NoHeaders),
            ("-l", options.Long),
            ("--arg", options.Args is not null),
            ("--args-file", options.ArgsFile is not null),
            ("--reset-param", options.ResetParams is not null),
            ("--dry-run", options.DryRun),
            ("--yes", options.Yes),
            ("--wait", options.Wait is not null),
            ("--timeout", options.Timeout is not null),
            ($"--{options.Until}", options.Until is not null),
        ];
        if (all.FirstOrDefault(o => o.Given && !applies.Contains(o.Name)) is { Name: { } wrong })
        {
            throw CliFailure.Usage($"{wrong} doesn't apply to sfx {command}.");
        }
    }
}
