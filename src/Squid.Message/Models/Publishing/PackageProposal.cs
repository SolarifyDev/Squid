using System.Text.Json.Serialization;

namespace Squid.Message.Models.Publishing;

/// <summary>What an AI suggests for publishing a package, with the place in the package that shows it. A person decides: nothing is done with it on its own.</summary>
public sealed record PackageProposal
{
    /// <summary>Names it among all proposals of this server.</summary>
    public string Id { get; init; }

    /// <summary>One of <see cref="PackageProposalKinds"/>. A client leaves out a kind it does not know.</summary>
    public string Kind { get; init; }

    /// <summary>The path of the Dockerfile, the port, or the page to check. Of a variable its value, and null when it is a secret or when only a person can know it.</summary>
    public string Value { get; init; }

    /// <summary>The variable's name; null for the other kinds.</summary>
    public string Name { get; init; }

    /// <summary>Whether the variable holds a secret. Its value is then typed by the person, and never comes from here.</summary>
    public bool IsSecret { get; init; }

    /// <summary>Why, in the AI's words: plain text of one line, to be shown as such.</summary>
    public string Reason { get; init; }

    public string File { get; init; }

    /// <summary>Where the line is when it is in no file: <see cref="PackageProposalSources.Output"/>. Left out otherwise.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string Source { get; init; }

    /// <summary>From 1; null when the file itself is what is suggested.</summary>
    public int? Line { get; init; }

    /// <summary>What stands on that line, with secrets hidden; null when the file itself is what is suggested.</summary>
    public string Quote { get; init; }
}

public static class PackageProposalKinds
{
    public const string Dockerfile = "dockerfile";
    public const string Port = "port";
    public const string HealthPath = "healthPath";
    public const string Variable = "variable";
}

public static class PackageProposalSources
{
    /// <summary>What the app or its build wrote.</summary>
    public const string Output = "output";
}
