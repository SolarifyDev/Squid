using System.Text.Json.Serialization;
using Squid.Message.Attributes;

namespace Squid.Message.Models.Publishing;

/// <summary>
/// One of the variables a published app itself runs with, as a publish request gives it for the environment it publishes to. A variable the request does not name keeps what it has.
/// </summary>
public class AppVariableModel
{
    [RequiredField]
    [FieldHelp("The variable's name as the app reads it, for example DATABASE_URL.")]
    public string Name { get; set; }

    [FieldHelp("The part of the app that gets it, for an app with several parts. Leave it out to give it to the whole app.")]
    public string Part { get; set; }

    [SecretWhen(nameof(IsSensitive))]
    [FieldHelp("The value; an empty text is a value too, and #{Name} in it takes the value of that project variable. Leave it out to keep the stored one.")]
    public string Value { get; set; }

    [FieldHelp("Whether the value is a secret: stored encrypted and never shown again. It is one unless this says false.")]
    public bool IsSensitive { get; set; } = true;

    [FieldHelp("Make a random secret when the variable has no value yet; one that has a value keeps it.")]
    public bool Generate { get; set; }

    [FieldHelp("Take the variable away, so the app no longer sees it.")]
    public bool Remove { get; set; }
}

/// <summary>What a publish does to one of the app's variables. Never its value.</summary>
public class PublishPreviewVariableDto
{
    public string Name { get; set; }

    /// <summary>The part it is for; left out when it is for the whole app.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string Part { get; set; }

    public AppVariableChange Change { get; set; }

    public bool IsSensitive { get; set; }

    /// <summary>The project's Variables page has one by this name that somebody made with another scope and that applies here too. Publishing leaves it as it is, and the more specific of the two reaches the app.</summary>
    public bool AlsoOnVariablesPage { get; set; }
}

/// <summary>A variable stored earlier for a part, which the request does not mention but a person should know of before the publish.</summary>
public class PublishPreviewStoredVariableDto
{
    public string Part { get; set; }

    /// <summary>Left out when the caller may not see the project's variables: then this only says that there are some.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string Name { get; set; }

    public bool IsSensitive { get; set; }

    /// <summary>True: the part is new, and gets this one because it has the name of an earlier part. False: the app no longer has the part, so nothing uses it.</summary>
    public bool Used { get; set; }
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum AppVariableChange
{
    Keep = 1,
    Set = 2,
    Generate = 3,
    Remove = 4
}
