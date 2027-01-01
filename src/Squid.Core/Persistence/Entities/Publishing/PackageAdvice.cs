using Squid.Message.Enums.Publishing;

namespace Squid.Core.Persistence.Entities.Publishing;

/// <summary>One question to a model about a stored version. Read with EF; every write goes through <c>IPackageAdviceStore</c>, because it depends on who holds it.</summary>
public class PackageAdvice : IEntity<int>
{
    public int Id { get; set; }

    public int SpaceId { get; set; }

    // What it is about
    public int BuiltinPackageId { get; set; }
    public string PackageSha256 { get; set; }

    // Null: about the package itself. Otherwise about the publish of it that failed, and which text a person agreed to send; never the text.
    public int? ServerTaskId { get; set; }
    public string TextSha256 { get; set; }

    // Who asked, and with what: the rights are asked again as them.
    public int UserId { get; set; }
    public int? ApiKeyId { get; set; }
    public int? SignInVersion { get; set; }
    public int? ProjectId { get; set; }

    // Where they agreed to send it, and which words were used.
    public string Provider { get; set; }
    public string Model { get; set; }
    public int PromptVersion { get; set; }

    public PackageAdviceStatus Status { get; set; }

    public int Claim { get; set; }
    public int Failures { get; set; }
    public string LeaseOwner { get; set; }
    public DateTimeOffset? LeaseUntil { get; set; }

    public string ResultCode { get; set; }

    /// <summary>A list of <c>PackageProposal</c> as JSON.</summary>
    public string Proposals { get; set; }

    /// <summary>A <c>FailureExplanation</c> as JSON, of a failed publish only.</summary>
    public string Explanation { get; set; }

    /// <summary>Which files were sent, as JSON: paths and sizes.</summary>
    public string FilesRead { get; set; }

    // Of every attempt together.
    public long InputTokens { get; set; }
    public long OutputTokens { get; set; }

    public DateTimeOffset CreatedDate { get; set; }
    public DateTimeOffset? FinishedDate { get; set; }
}
