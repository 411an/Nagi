using FluentAssertions;
using Nagi.Core.Helpers;
using Nagi.Core.Models;
using Xunit;

namespace Nagi.Core.Tests;

public sealed class BrowseSongLoaderTests
{
    [Fact]
    public async Task LimitZero_LoadsAllPages()
    {
        var pages = Enumerable.Range(0, 10001).Select(_ => new Song()).ToList();
        var calls = new List<(int Page, int Size)>();
        var result = await BrowseSongLoader.LoadAsync(async (page, size, _) =>
        {
            calls.Add((page, size));
            var items = pages.Skip((page - 1) * size).Take(size).ToList();
            return await Task.FromResult(new PagedResult<Song> { Items = items, TotalCount = pages.Count });
        }, 0);

        result.Items.Should().HaveCount(10001);
        calls.Should().Equal((1, 5000), (2, 5000), (3, 5000));
    }

    [Fact]
    public async Task PositiveLimit_UsesFixedBatchAndTrimsLastPage()
    {
        var calls = new List<(int Page, int Size)>();
        var result = await BrowseSongLoader.LoadAsync(async (page, size, _) =>
        {
            calls.Add((page, size));
            var items = Enumerable.Range((page - 1) * size, page == 1 ? size : 5001).Select(_ => new Song());
            return await Task.FromResult(new PagedResult<Song> { Items = items, TotalCount = 10001 });
        }, 6500);

        result.Items.Should().HaveCount(6500);
        calls.Should().Equal((1, 5000), (2, 5000));
    }

    [Fact]
    public async Task CancellationAfterIgnoredFetch_IsObserved()
    {
        using var cts = new CancellationTokenSource();
        Func<int, int, CancellationToken, Task<PagedResult<Song>>> fetch = async (_, _, _) =>
        {
            await Task.Yield();
            cts.Cancel();
            return new PagedResult<Song> { Items = [new Song()], TotalCount = 1 };
        };

        await FluentActions.Awaiting(() => BrowseSongLoader.LoadAsync(fetch, 0, cts.Token))
            .Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task EmptyPage_StopsEvenWhenTotalCountRemains()
    {
        var calls = 0;
        var result = await BrowseSongLoader.LoadAsync((_, _, _) =>
        {
            calls++;
            return Task.FromResult(new PagedResult<Song> { Items = [], TotalCount = 1000 });
        }, 0);

        calls.Should().Be(1);
        result.Items.Should().BeEmpty();
        result.TotalCount.Should().Be(1000);
    }

    [Fact]
    public async Task SameFilePathCueTracksArePreserved()
    {
        var first = new Song { FilePath = "same.flac", Id = Guid.NewGuid() };
        var second = new Song { FilePath = "same.flac", Id = Guid.NewGuid() };
        var result = await BrowseSongLoader.LoadAsync((_, _, _) => Task.FromResult(new PagedResult<Song>
        {
            Items = [first, second], TotalCount = 2
        }), 0);

        result.Items.Should().ContainInOrder(first, second);
    }
}
