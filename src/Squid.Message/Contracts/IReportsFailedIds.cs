namespace Squid.Message.Contracts;

/// <summary>The data of a bulk command's response that lists the requested ids it could not act on because no such resource exists.</summary>
public interface IReportsFailedIds
{
    List<int> FailIds { get; }
}
