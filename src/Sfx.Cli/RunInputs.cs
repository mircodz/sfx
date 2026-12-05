using System.Globalization;
using System.Text.Json;
using Sfx.Core.Actions;

namespace Sfx.Cli;

/// <summary>
/// What <c>sfx run</c> is given for an action's inputs: <c>--args-file</c>, then each <c>--arg</c> over it, and
/// <c>--reset-param</c>. Keys are the ones <c>sfx actions -o json</c> lists; an application parameter is <c>param.&lt;name&gt;</c>.
/// </summary>
internal static class RunInputs
{
    private const string Param = LifecycleActions.ParameterPrefix;
    private const string Reset = "reset:";

    /// <summary>How an input's key is typed: <c>param.Name</c> for the catalogue's <c>param:Name</c>.</summary>
    public static string Key(string name) => name.StartsWith(Param, StringComparison.Ordinal) ? "param." + name[Param.Length..] : name;

    /// <summary>The values given, by catalogue key, before the action's inputs are known; a malformed one is a usage error.</summary>
    public static IReadOnlyDictionary<string, string> Read(CliOptions options)
    {
        var values = options.ArgsFile is { } file ? FromFile(file) : new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var arg in options.Args ?? [])
        {
            var eq = arg.IndexOf('=');
            values[eq > 0 ? Name(arg[..eq]) : throw CliFailure.Usage($"--arg expects key=value, got '{arg}'.")] = arg[(eq + 1)..];
        }
        foreach (var name in options.ResetParams ?? [])
        {
            values[Reset + name] = "true";
        }
        return values;
    }

    /// <summary>
    /// The inputs to run <paramref name="action"/> with: each given value checked against what it takes, defaults for
    /// the rest. Anything it doesn't take, a required one left out, or a value it can't take is a usage error that lists
    /// what it takes.
    /// </summary>
    public static Args For(ActionDto action, IReadOnlyDictionary<string, string> given)
    {
        var parameters = action.Inputs.Any(i => i.Kind == "parameters");
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in given)
        {
            // Application parameters are checked by the action, against the version it upgrades to.
            if (parameters && (key.StartsWith(Param, StringComparison.Ordinal) || key.StartsWith(Reset, StringComparison.Ordinal)))
            {
                values[key] = value;
                continue;
            }
            // Parameter names are case-sensitive: a type may have both Foo and foo.
            var comparison = key.StartsWith(Param, StringComparison.Ordinal) ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
            var input = action.Inputs.FirstOrDefault(i => i.Name.Equals(key, comparison))
                ?? throw Wrong(action, key.StartsWith(Reset, StringComparison.Ordinal)
                    ? $"{action.Id} has no application parameters to reset"
                    : $"{action.Id} takes no {Key(key)}");
            values[input.Name] = Value(action, input, value);
        }
        foreach (var input in action.Inputs.Where(i => !values.ContainsKey(i.Name)))
        {
            if (input.Required)
            {
                throw Wrong(action, $"{action.Id} needs {Key(input.Name)}");
            }
            if (input.Default is { } fallback)
            {
                values[input.Name] = fallback;
            }
        }
        return new Args(values);
    }

    private static string Value(ActionDto action, ActionInputDto input, string value)
    {
        var key = Key(input.Name);
        return input switch
        {
            { Choices: { Count: > 0 } choices } => choices.FirstOrDefault(c => c.Value.Equals(value, StringComparison.OrdinalIgnoreCase))?.Value
                ?? throw Wrong(action, $"{key} is one of {string.Join(", ", choices.Select(c => c.Value))}, not '{value}'"),
            { Kind: "flag" } => value.ToLowerInvariant() switch
            {
                "true" or "yes" or "1" => "true",
                "false" or "no" or "0" => "false",
                _ => throw Wrong(action, $"{key} is true or false, not '{value}'"),
            },
            { Kind: "number" } => int.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _)
                ? value
                : throw Wrong(action, $"{key} is a whole number, not '{value}'"),
            _ => value,
        };
    }

    private static CliFailure Wrong(ActionDto action, string what) => CliFailure.Usage(
        action.Inputs.Count == 0 ? $"{what}; it takes no arguments." : $"{what}; it takes {ActionsCommand.Arguments(action)}.");

    /// <summary>The catalogue's key for one typed as <c>param.Name</c>.</summary>
    private static string Name(string key) => key.StartsWith("param.", StringComparison.Ordinal) ? Param + key["param.".Length..] : key;

    /// <summary>A JSON object of key: value (a string, number or true/false), and "parameters": {name: value}.</summary>
    private static Dictionary<string, string> FromFile(string path)
    {
        JsonElement root;
        try
        {
            using var stream = File.OpenRead(path);
            root = JsonDocument.Parse(stream).RootElement.Clone();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            throw CliFailure.Usage($"--args-file {path}: {ex.Message}");
        }
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw CliFailure.Usage($"--args-file {path} must hold a JSON object of key: value.");
        }
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var property in root.EnumerateObject())
        {
            if (property is { Name: "parameters", Value.ValueKind: JsonValueKind.Object })
            {
                foreach (var parameter in property.Value.EnumerateObject())
                {
                    values[Param + parameter.Name] = Scalar(path, parameter);
                }
            }
            else
            {
                values[Name(property.Name)] = Scalar(path, property);
            }
        }
        return values;
    }

    private static string Scalar(string path, JsonProperty property) => property.Value.ValueKind switch
    {
        JsonValueKind.String => property.Value.GetString()!,
        JsonValueKind.Number => property.Value.GetRawText(),
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        _ => throw CliFailure.Usage($"--args-file {path}: {property.Name} must be a string, number or true/false."),
    };
}
