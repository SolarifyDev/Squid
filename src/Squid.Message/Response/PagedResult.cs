namespace Squid.Message.Response;

/// <summary>One page of a canonical list: the items of the page and how many items match the request whatever the page.</summary>
public class PagedResult<T>
{
    public List<T> Items { get; set; } = new();

    public int TotalCount { get; set; }
}
