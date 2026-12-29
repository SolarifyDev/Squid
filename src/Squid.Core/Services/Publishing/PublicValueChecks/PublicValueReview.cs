using Squid.Core.Persistence.Entities.Deployments;
using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Publishing.PublicValueChecks;

/// <summary>What is known of a version's public values and of what a person has confirmed about them.</summary>
public sealed class PublicValueReview
{
    internal PublicValueReview(BuiltInPackage package, PublicValueRecord record, IReadOnlyList<(RecordedPublicValue Value, bool Confirmed)> values)
    {
        Package = package;
        Record = record;
        Values = values;
        Shown = values.GroupBy(v => (v.Value.Name, v.Value.File)).Select(g => Show(g.Key.Name, g.Key.File, g.Where(v => v.Value.LooksPrivate).ToList())).ToList();
    }

    /// <summary>For a person to read: names and files, never a value and nothing made from one.</summary>
    public List<BuildPublicValue> Shown { get; }

    // A file may set a name more than once, and every one of its values reaches the build.
    private static BuildPublicValue Show(string name, string file, List<(RecordedPublicValue Value, bool Confirmed)> looksPrivate) => new() { Name = name, File = file, LooksPrivate = looksPrivate.Count > 0, Confirmed = looksPrivate.Count > 0 && looksPrivate.TrueForAll(v => v.Confirmed) };

    internal BuiltInPackage Package { get; }

    /// <summary>Null when nothing is known of the file the version has now.</summary>
    internal PublicValueRecord Record { get; }

    internal IReadOnlyList<(RecordedPublicValue Value, bool Confirmed)> Values { get; }
}

/// <summary>A person's word that one value may be public. Only <see cref="IPublicValueGuard"/> makes one.</summary>
public sealed record PublicValueConfirmation
{
    internal PublicValueConfirmation(BuiltInPackage package, RecordedPublicValue value, int confirmedBy)
    {
        SpaceId = package.SpaceId;
        FeedId = package.FeedId;
        PackageId = package.PackageId;
        Name = value.Name;
        ValueHash = value.Hash;
        ConfirmedBy = confirmedBy;
        Shown = new BuildPublicValue { Name = value.Name, File = value.File, LooksPrivate = true };
    }

    internal BuildPublicValue Shown { get; }

    internal int SpaceId { get; }

    internal int FeedId { get; }

    internal string PackageId { get; }

    internal string Name { get; }

    /// <summary>Null when this installation has no key: the word then counts for the publish it was given with, and for nothing after it.</summary>
    internal string ValueHash { get; }

    internal int ConfirmedBy { get; }
}
