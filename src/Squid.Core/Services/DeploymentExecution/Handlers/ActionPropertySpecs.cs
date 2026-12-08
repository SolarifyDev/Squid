using Squid.Message.Enums.Deployments;
using Squid.Message.Models.Deployments.ActionTypes;

namespace Squid.Core.Services.DeploymentExecution.Handlers;

/// <summary>Terse builders for <see cref="PropertySpec"/> so each descriptor reads as one line per key. Adjust the rest with <c>with { … }</c>.</summary>
internal static class ActionPropertySpecs
{
    internal const string True = "True";
    internal const string False = "False";

    internal static PropertySpec StringKey(string key, string help) => Of(key, ActionPropertyType.String, help);

    internal static PropertySpec TextKey(string key, string help) => Of(key, ActionPropertyType.Text, help);

    internal static PropertySpec ScriptKey(string key, string help) => Of(key, ActionPropertyType.Script, help);

    internal static PropertySpec PathKey(string key, string help) => Of(key, ActionPropertyType.Path, help);

    internal static PropertySpec JsonKey(string key, string help) => Of(key, ActionPropertyType.Json, help);

    internal static PropertySpec YamlKey(string key, string help) => Of(key, ActionPropertyType.Yaml, help);

    internal static PropertySpec IntKey(string key, string help, string defaultValue = null) => Of(key, ActionPropertyType.Int, help) with { Default = defaultValue };

    internal static PropertySpec BoolKey(string key, string help, string defaultValue = False) => Of(key, ActionPropertyType.Bool, help) with { Default = defaultValue };

    internal static PropertySpec EnumKey(string key, string help, string defaultValue, params PropertyAllowedValue[] values) => Of(key, ActionPropertyType.Enum, help) with { Default = defaultValue, AllowedValues = values };

    internal static PropertyAllowedValue Value(string value, string label = null) => new() { Value = value, Label = label };

    internal static PropertySpec RequiredWhen(this PropertySpec spec, string key, string value) => spec with { Required = PropertyRequirement.When, RequiredWhen = $"{key}={value}" };

    internal static PropertySpec Required(this PropertySpec spec) => spec with { Required = PropertyRequirement.Always };

    internal static PropertySpec AsSecret(this PropertySpec spec) => spec with { Secret = true };

    internal static PropertySpec WithAliases(this PropertySpec spec, params string[] aliases) => spec with { Aliases = aliases };

    private static PropertySpec Of(string key, ActionPropertyType type, string help) => new() { Key = key, Type = type, Help = help };
}
