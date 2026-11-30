namespace Squid.Message.Requests;

/// <summary>The paging every canonical list request takes: <see cref="Skip"/> items are left out, then at most <see cref="Take"/> are returned.</summary>
public abstract class PagedRequest
{
    public const int DefaultTake = 30;

    public const int MaxTake = 500;

    public int Skip { get; set; }

    public int Take { get; set; } = DefaultTake;
}
