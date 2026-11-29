using Sfx.Core;

namespace Sfx.Cli;

/// <summary>The scripting commands' own options; the host reads the rest (context, auth, <c>--readonly</c>).</summary>
/// <param name="Output">What <c>-o</c> asked for; null for the command's default.</param>
/// <param name="Health">The health states <c>--health</c> keeps, as the UI words (Healthy, Warning, Error, Unknown).</param>
/// <param name="Endpoint">The cluster to use instead of a saved context; it takes <c>--auth</c> and auth options.</param>
/// <param name="Args">Each <c>--arg key=value</c>, as typed.</param>
/// <param name="Wait">How long <c>--wait</c> follows a change; <see cref="DefaultWait"/> when given without a time.</param>
/// <param name="Until">The condition <c>sfx wait</c> waits for: healthy, upgraded, placed or gone.</param>
public sealed record CliOptions(
    string? Output = null,
    string? Filter = null,
    IReadOnlySet<string>? Health = null,
    bool NoHeaders = false,
    bool Long = false,
    string? Endpoint = null,
    IReadOnlyList<string>? Args = null,
    string? ArgsFile = null,
    IReadOnlyList<string>? ResetParams = null,
    bool DryRun = false,
    bool Yes = false,
    TimeSpan? Wait = null,
    TimeSpan? Timeout = null,
    string? Until = null)
{
    public static readonly TimeSpan DefaultWait = TimeSpan.FromMinutes(10);

    /// <summary>7d: well within what a timer takes, and longer than anything worth waiting on.</summary>
    private const long LongestWait = 7 * 24 * 3600;

    private static readonly string[] Conditions = ["healthy", "upgraded", "placed", "gone"];

    /// <summary>The first of these options given, as typed, to say it doesn't apply; null when there are none.</summary>
    public string? Given { get; private init; }

    /// <summary>
    /// Takes the scripting options out of <paramref name="args"/>, wherever they are, and returns the rest for the host's
    /// parser. Throws a usage <see cref="CliFailure"/> for a missing or unknown value.
    /// </summary>
    public static (CliOptions Options, IReadOnlyList<string> Remaining) Split(IReadOnlyList<string> args)
    {
        var options = new CliOptions();
        var rest = new List<string>();
        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            var (name, inline) = arg.StartsWith("--", StringComparison.Ordinal) && arg.IndexOf('=') is var eq and > 0
                ? (arg[..eq], arg[(eq + 1)..])
                : arg.StartsWith("-o", StringComparison.Ordinal) && arg.Length > 2 ? ("-o", arg[2..].TrimStart('=')) : (arg, null);

            string Value() => inline ?? (i + 1 < args.Count ? args[++i] : throw CliFailure.Usage($"{name} needs a value."));

            switch (name)
            {
                case "-o" or "--output":
                    options = options with { Output = Value().ToLowerInvariant() };
                    break;
                case "--filter":
                    options = options with { Filter = Value() };
                    break;
                case "--health":
                    options = options with { Health = HealthStates(Value()) };
                    break;
                case "--endpoint":
                    options = options with { Endpoint = Value() };
                    break;
                case "--no-headers" when inline is null:
                    options = options with { NoHeaders = true };
                    break;
                case "-l" or "--long" when inline is null:
                    options = options with { Long = true };
                    break;
                case "--arg":
                    options = options with { Args = [.. options.Args ?? [], Value()] };
                    break;
                case "--args-file":
                    options = options with { ArgsFile = Value() };
                    break;
                case "--reset-param":
                    options = options with { ResetParams = [.. options.ResetParams ?? [], Value()] };
                    break;
                case "--dry-run" when inline is null:
                    options = options with { DryRun = true };
                    break;
                case "--yes" or "-y" when inline is null:
                    options = options with { Yes = true };
                    break;
                case "--wait":
                    // The time is optional, so only a word that reads as one is taken.
                    var time = inline ?? (i + 1 < args.Count && Seconds(args[i + 1]) is not null ? args[++i] : null);
                    options = options with { Wait = time is null ? DefaultWait : Duration(name, time) };
                    break;
                case "--timeout":
                    options = options with { Timeout = Duration(name, Value()) };
                    break;
                case var flag when inline is null && flag.StartsWith("--", StringComparison.Ordinal) && Conditions.Contains(flag[2..]):
                    options = options.Until is null || options.Until == flag[2..]
                        ? options with { Until = flag[2..] }
                        : throw CliFailure.Usage($"--{options.Until} or {flag}: sfx wait waits for one condition.");
                    break;
                default:
                    rest.Add(arg);
                    continue;
            }
            options = options with { Given = options.Given ?? name };
        }
        return (options, rest);
    }

    /// <summary>"90", "90s", "10m", "2h" or "1d"; null for anything else, zero included.</summary>
    private static long? Seconds(string text) => ServiceSettings.Seconds(text) is long seconds and > 0 ? seconds : null;

    private static TimeSpan Duration(string name, string text) => Seconds(text) switch
    {
        null => throw CliFailure.Usage($"{name} expects a time like 90s, 10m or 2h, got '{text}'."),
        > LongestWait => throw CliFailure.Usage($"{name} waits 7d at most, not '{text}'."),
        var seconds => TimeSpan.FromSeconds(seconds.Value),
    };

    private static HashSet<string> HealthStates(string value)
    {
        var states = new HashSet<string>(StringComparer.Ordinal);
        foreach (var word in value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            states.Add(word.ToLowerInvariant() switch
            {
                "ok" or "healthy" => "Healthy",
                "warning" => "Warning",
                "error" => "Error",
                "unknown" => "Unknown",
                _ => throw CliFailure.Usage($"--health expects ok, warning or error (or several, comma-separated), got '{word}'."),
            });
        }
        return states.Count > 0 ? states : throw CliFailure.Usage("--health needs a value.");
    }
}
