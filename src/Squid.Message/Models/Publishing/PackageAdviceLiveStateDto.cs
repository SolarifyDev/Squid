using Squid.Message.Enums.Publishing;

namespace Squid.Message.Models.Publishing;

/// <summary>How far a question about a package is, as its live stream tells it. Once it is over, the advice itself is read anew.</summary>
public sealed record PackageAdviceLiveStateDto(int Id, PackageAdviceStatus Status, string ResultCode);
