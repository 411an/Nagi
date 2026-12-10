using Nagi.Core.Models;

namespace Nagi.Core.Helpers;

/// <summary>Loads the centre browse list in pages while enforcing an optional item limit.</summary>
public static class BrowseSongLoader
{
    public const int BatchSize = Paging.MaxPageSize;

    public static async Task<PagedResult<Song>> LoadAsync(
        Func<int, int, CancellationToken, Task<PagedResult<Song>>> fetchPage,
        int limit,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(fetchPage);
        ArgumentOutOfRangeException.ThrowIfNegative(limit);

        var pageSize = limit > 0 ? Math.Min(limit, BatchSize) : BatchSize;
        var songs = new List<Song>();
        var pageNumber = 1;
        var totalCount = 0;

        while (limit == 0 || songs.Count < limit)
        {
            token.ThrowIfCancellationRequested();
            var page = await fetchPage(pageNumber, pageSize, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            totalCount = page.TotalCount;

            var pageItems = page.Items?.ToList() ?? [];
            if (pageItems.Count == 0)
                break;

            var take = limit > 0 ? Math.Min(pageItems.Count, limit - songs.Count) : pageItems.Count;
            songs.AddRange(pageItems.Take(take));

            if (songs.Count >= totalCount || take < pageItems.Count)
                break;

            pageNumber++;
        }

        return new PagedResult<Song>
        {
            Items = songs,
            TotalCount = totalCount,
            PageNumber = pageNumber,
            PageSize = pageSize
        };
    }
}
