using System.Globalization;
using Cellar.Text;
using Cellar.Theming;
using Cellar.Widgets;
using Microsoft.ServiceFabric.Common;
using Sfx.Core;
using Sfx.Core.Actions;

namespace Sfx.Tui;

/// <summary>A form for a catalogue action: its fields, and the inputs they make once submitted.</summary>
/// <param name="AllowUnchanged">Whether it may be submitted as it opened, e.g. one creating something with defaults.</param>
internal sealed record ActionForm(IReadOnlyList<FormField> Fields, Func<Dictionary<string, string>> Inputs, bool AllowUnchanged = true);

/// <summary>
/// The forms of the catalogue's <see cref="ActionDef.Form"/> actions: most are their inputs as fields; an application or
/// cluster upgrade and a service's settings are read from the cluster first.
/// </summary>
internal static class ActionForms
{
    private const string Keep = "keep";
    private const string DefaultChoice = "default";
    private const string PolicyPrefix = "policy.";
    private const string PolicySection = "Policy (empty keeps the cluster's defaults; monitored plans only)";

    private static readonly (string Key, string Label, string Hint)[] PolicyDurations =
    [
        ("healthCheckWait", "Health check wait", "after a domain, before checking health"),
        ("healthCheckStable", "Health check stable", "how long health must stay good"),
        ("healthCheckRetry", "Health check retry", "how long to keep retrying a failed check"),
        ("upgradeDomainTimeout", "Domain timeout", "longest one domain may take"),
        ("upgradeTimeout", "Upgrade timeout", "longest the whole upgrade may take"),
        ("replicaSetCheckTimeout", "Replica set check timeout", "how long to wait for replicas to be safe before going on anyway"),
    ];

    private static readonly (string Key, string Label)[] PolicyFlags =
    [
        ("forceRestart", "Force restart"),
        ("considerWarningAsError", "Warnings count as errors"),
    ];

    private static readonly (string Key, string Label)[] ApplicationLimits =
    [
        ("maxPercentUnhealthyDeployedApplications", "Max unhealthy deployed apps %"),
        ("maxPercentUnhealthyServices", "Max unhealthy services %"),
        ("maxPercentUnhealthyPartitionsPerService", "Max unhealthy partitions %"),
        ("maxPercentUnhealthyReplicasPerPartition", "Max unhealthy replicas %"),
    ];

    private static readonly (string Key, string Label)[] ClusterLimits =
    [
        ("maxPercentUnhealthyNodes", "Max unhealthy nodes %"),
        ("maxPercentUnhealthyApplications", "Max unhealthy applications %"),
    ];

    /// <param name="newest">For application.upgrade, start at the newest provisioned version other than today's.</param>
    public static async Task<ActionForm> LoadAsync(ActionSession session, ActionDef action, Args target, bool newest, CancellationToken ct) => action.Id switch
    {
        "application.upgrade" => ApplicationUpgrade(
            target,
            await AvailableVersionsAsync(session, target["typeName"], ct),
            await session.Lifecycle.GetParametersAsync(target["applicationId"], ct),
            newest),
        "cluster.upgrade" => ClusterUpgrade(await session.ClusterUpgrades.GetOptionsAsync(ct)),
        "service.edit" => Settings(await session.ServiceSettings.GetAsync(target["serviceId"], ct)),
        _ => Generic(action.Inputs?.Invoke(target) ?? []),
    };

    /// <summary>"Target replica set size  3 → 5" for every field the form changed.</summary>
    public static IReadOnlyList<StyledText> Changes(IEnumerable<FormField> fields)
    {
        var changed = fields.Where(field => field.IsChanged).ToList();
        var width = changed.Count == 0 ? 0 : changed.Max(field => field.Label.Length) + 2;
        return changed
            .Select(field => StyledText.Of(field.Label.PadRight(width)).Fg(Theme.Current.Muted)
                .Append(field.OriginalValue.Length == 0 ? "-" : field.OriginalValue).Fg(Theme.Current.Foreground)
                .Append(" → ").Fg(Theme.Current.Muted)
                .Append(field.Value.Length == 0 ? "-" : field.Value).Bold().Fg(Theme.Current.Accent))
            .ToList();
    }

    public static ActionForm Generic(IReadOnlyList<ActionInputDto> inputs)
    {
        var fields = inputs.Select(input => (Input: input, Field: Field(input))).ToList();
        return new ActionForm(fields.Select(f => f.Field).ToList(), () => fields.ToDictionary(f => f.Input.Name, f => Value(f.Input, f.Field)));
    }

    private static FormField Field(ActionInputDto input) => input.Kind switch
    {
        "choice" => FormField.Choice(input.Name, input.Label, Label(input, input.Default), input.Choices!.Select(c => c.Label).ToList()),
        "number" => new FormField(input.Name, input.Label, input.Default ?? "") { Kind = FormFieldKind.Number, Integer = true },
        "flag" => new FormField(input.Name, input.Label, input.Default ?? "false") { Kind = FormFieldKind.Flag },
        _ when input.Name.StartsWith(LifecycleActions.ParameterPrefix, StringComparison.Ordinal) =>
            new FormField(input.Name, input.Label, input.Default ?? "") { Section = "Parameters", Note = "default" },
        _ => new FormField(input.Name, input.Label, input.Default ?? ""),
    };

    private static string Label(ActionInputDto input, string? value) => input.Choices!.FirstOrDefault(c => c.Value == value)?.Label ?? input.Choices![0].Label;

    private static string Value(ActionInputDto input, FormField field) => input.Kind switch
    {
        "choice" => input.Choices!.First(c => c.Label == field.Value).Value,
        "flag" => field.IsOn ? "true" : "false",
        _ => field.Value.Trim(),
    };

    private static async Task<IReadOnlyList<ApplicationTypeRow>> AvailableVersionsAsync(ActionSession session, string typeName, CancellationToken ct)
    {
        var types = await session.Queries.GetApplicationTypesAsync(ct);
        return types.Where(t => t.Name == typeName && t.Status == nameof(ApplicationTypeStatus.Available)).ToList();
    }

    /// <summary>
    /// The version (today's, or the newest other one), the plan, every parameter of any provisioned version (empty
    /// follows the version's default), and the policy.
    /// </summary>
    internal static ActionForm ApplicationUpgrade(
        Args app,
        IReadOnlyList<ApplicationTypeRow> versions,
        IReadOnlyDictionary<string, string> current,
        bool newest)
    {
        var choices = versions.Select(v => v.Version).Append(app["version"]).Distinct().Order(VersionOrder.Instance).ToList();
        var version = new FormField("version", "Version", app["version"])
        {
            Kind = FormFieldKind.Choice,
            Choices = choices,
            Note = $"now {app["version"]}",
            Hint = "the same version changes only parameters: services restart domain by domain",
        };
        if (newest)
        {
            version.Value = choices.LastOrDefault(v => v != app["version"])
                ?? throw SfxException.Conflict($"no other version of {app["typeName"]} is provisioned; :provision <path> uploads one");
        }
        var plan = PlanField();
        var parameters = ParameterFields(versions, current, app["version"]).ToList();
        var policy = PolicyFields(cluster: false).ToList();
        return new ActionForm(
            [version, plan, .. parameters, .. policy],
            () => Inputs([("version", version.Value), ("mode", PlanId(plan)), .. ParameterInputs(parameters), .. PolicyInputs(policy)]),
            AllowUnchanged: false);
    }

    private static IEnumerable<FormField> ParameterFields(
        IReadOnlyList<ApplicationTypeRow> versions,
        IReadOnlyDictionary<string, string> current,
        string currentVersion)
    {
        var defaults = versions.FirstOrDefault(v => v.Version == currentVersion)?.DefaultParameters ?? new Dictionary<string, string>();
        var names = versions.SelectMany(v => v.DefaultParameters.Keys).Concat(current.Keys).Distinct().Order(StringComparer.OrdinalIgnoreCase);
        return names.Select(name => new FormField(LifecycleActions.ParameterPrefix + name, name, current.GetValueOrDefault(name) ?? "")
        {
            Section = "Parameters",
            Note = defaults.TryGetValue(name, out var value) ? $"default {(value.Length == 0 ? "empty" : value)}"
                : $"in {string.Join(", ", versions.Where(v => v.DefaultParameters.ContainsKey(name)).Select(v => v.Version))}",
            Hint = "empty follows the version's default",
        });
    }

    /// <summary>Changed parameters: "param:{name}" sets one, "reset:{name}" (emptied) goes back to the version's default.</summary>
    private static IEnumerable<(string, string?)> ParameterInputs(IEnumerable<FormField> parameters) =>
        parameters.Where(f => f.IsChanged).Select<FormField, (string, string?)>(f => f.Value.Length == 0
            ? ("reset:" + f.Key[LifecycleActions.ParameterPrefix.Length..], "")
            : (f.Key, f.Value));

    /// <summary>Provisioned code and config versions other than today's, or keep today's; the plan; and the policy.</summary>
    internal static ActionForm ClusterUpgrade(ClusterUpgradeOptions options)
    {
        var code = VersionField("codeVersion", "Code version", options.CodeVersion, options.CodeVersions, "a provisioned Service Fabric version");
        var config = VersionField(
            "configVersion",
            "Config version",
            options.ConfigVersion,
            options.ConfigVersions,
            "a provisioned cluster configuration version");
        if (code.Choices.Count == 1 && config.Choices.Count == 1)
        {
            throw SfxException.Conflict("no other code or config version is provisioned to upgrade to");
        }
        var plan = PlanField();
        var policy = PolicyFields(cluster: true).ToList();
        return new ActionForm(
            [code, config, plan, .. policy],
            () => Inputs([(code.Key, Kept(code)), (config.Key, Kept(config)), ("mode", PlanId(plan)), .. PolicyInputs(policy)]),
            AllowUnchanged: false);
    }

    private static FormField VersionField(string key, string label, string current, IEnumerable<string> provisioned, string hint) =>
        new(key, label, Keep)
        {
            Kind = FormFieldKind.Choice,
            Choices = [Keep, .. provisioned.Where(v => v != current)],
            Note = current.Length > 0 ? $"now {current}" : null,
            Hint = hint + ", or keep today's",
        };

    private static string? Kept(FormField version) => version.Value == Keep ? null : version.Value;

    private static FormField PlanField() =>
        new("mode", "Plan", UpgradePlan.All[0].Title)
        {
            Kind = FormFieldKind.Choice,
            Choices = UpgradePlan.All.Select(p => p.Title).ToList(),
            Hint = string.Join("; ", UpgradePlan.All.Select(p => $"{p.Title.ToLowerInvariant()}: {p.Hint}")),
        };

    private static string PlanId(FormField plan) => UpgradePlan.All.First(p => p.Title == plan.Value).Id;

    /// <summary>The optional policy fields; empty ones keep the cluster's defaults.</summary>
    private static IEnumerable<FormField> PolicyFields(bool cluster)
    {
        foreach (var (key, label, hint) in PolicyDurations)
        {
            yield return new FormField(PolicyPrefix + key, label)
            {
                Kind = FormFieldKind.Duration,
                Section = PolicySection,
                Hint = hint + "; e.g. 30s, 5m, 1h",
            };
        }
        foreach (var (key, label) in PolicyFlags)
        {
            yield return new FormField(PolicyPrefix + key, label, DefaultChoice)
            {
                Kind = FormFieldKind.Choice,
                Choices = [DefaultChoice, "true", "false"],
                Section = PolicySection,
            };
        }
        foreach (var (key, label) in cluster ? ClusterLimits : ApplicationLimits)
        {
            yield return new FormField(PolicyPrefix + key, label)
            {
                Kind = FormFieldKind.Number,
                Integer = true,
                Min = 0,
                Max = 100,
                Section = PolicySection,
                Hint = "0 to 100",
            };
        }
    }

    /// <summary>The policy fields given a value, durations in whole seconds.</summary>
    private static IEnumerable<(string, string?)> PolicyInputs(IEnumerable<FormField> policy) =>
        policy.Where(f => f.Value.Trim() is { Length: > 0 } and not DefaultChoice).Select<FormField, (string, string?)>(f => (f.Key, PolicyValue(f)));

    private static string PolicyValue(FormField field) => field.Kind != FormFieldKind.Duration ? field.Value.Trim()
        : FormField.TryParseDuration(field.Value.Trim(), out var duration) ? ((long)duration.TotalSeconds).ToString(CultureInfo.InvariantCulture)
        : throw SfxException.Invalid($"{field.Label} must be a duration like 30s, 5m or 1h.");

    /// <summary>Every setting with its value; only the changed ones are sent, in one update.</summary>
    internal static ActionForm Settings(ServiceSettingSet set)
    {
        var fields = SettingFields(set);
        return new ActionForm(fields, () => fields.Where(f => f.IsChanged).ToDictionary(f => f.Key, f => f.Value), AllowUnchanged: false);
    }

    internal static IReadOnlyList<FormField> SettingFields(ServiceSettingSet set) =>
        set.Settings.Select(setting => new FormField(setting.Key, setting.Title, setting.Value)
        {
            Kind = setting.Kind switch
            {
                SettingKind.Choice or SettingKind.Flag => FormFieldKind.Choice,
                SettingKind.Count => FormFieldKind.Number,
                _ => FormFieldKind.Text,
            },
            Choices = setting.Kind is SettingKind.Choice or SettingKind.Flag ? setting.Choices ?? ["true", "false"] : [],
            Integer = setting.Kind == SettingKind.Count,
            Min = setting.Min,
            Max = setting.Max,
            Note = setting.Value.Length == 0 ? "cluster default" : setting.Kind == SettingKind.Seconds ? "seconds" : null,
            Hint = setting.Kind switch
            {
                SettingKind.Seconds => "seconds, or a number with s, m, h or d (30s, 5m, 1h)",
                SettingKind.Choice or SettingKind.Flag => "enter or ←/→ to change",
                SettingKind.Text => "empty clears it",
                _ => null,
            },
            Validate = text => Refusal(() => ServiceSettings.Parse(setting, text)),
        }).ToList();

    private static string? Refusal(Action check)
    {
        try
        {
            check();
            return null;
        }
        catch (SfxException ex)
        {
            return ex.Message;
        }
    }

    private static Dictionary<string, string> Inputs(IEnumerable<(string Key, string? Value)> values) =>
        values.Where(v => v.Value is not null).ToDictionary(v => v.Key, v => v.Value!);

    /// <summary>Orders versions like 1.2.10 after 1.2.9; anything else as text.</summary>
    private sealed class VersionOrder : IComparer<string>
    {
        public static readonly VersionOrder Instance = new();

        public int Compare(string? x, string? y) =>
            Version.TryParse(x, out var a) && Version.TryParse(y, out var b) ? a.CompareTo(b) : string.CompareOrdinal(x, y);
    }
}
