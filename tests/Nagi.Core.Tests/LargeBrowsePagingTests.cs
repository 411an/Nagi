using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Nagi.Core.Helpers;
using Nagi.Core.Http.Pipelines;
using Nagi.Core.Models;
using Nagi.Core.Services.Abstractions;
using Nagi.Core.Services.Data;
using Nagi.Core.Services.Implementations;
using Nagi.Core.Tests.Utils;
using NSubstitute;
using Xunit;

namespace Nagi.Core.Tests;

public sealed class LargeBrowsePagingTests : IDisposable
{
    private readonly DbContextFactoryTestHelper _database = new();
    private readonly LibraryService _library;
    private readonly SmartPlaylistService _smartPlaylists;
    private readonly ProviderPipelineProvider _pipelines;
    private readonly Folder _folder;

    public LargeBrowsePagingTests()
    {
        var settings = Substitute.For<ISettingsService>();
        settings.GetIgnoreLeadingArticlesOnSortEnabledAsync().Returns(false);
        _pipelines = TestProviderPipeline.Build(ServiceProviderIds.ImageDownload);
        _library = new LibraryService(
            _database.ContextFactory,
            Substitute.For<IFileSystemService>(), Substitute.For<IMetadataService>(),
            Substitute.For<IMusicBrainzService>(), Substitute.For<IHttpClientFactory>(),
            Substitute.For<IServiceScopeFactory>(), Substitute.For<IPathConfiguration>(), settings,
            Substitute.For<IReplayGainService>(), Substitute.For<IImageProcessor>(), _pipelines,
            Substitute.For<ILogger<LibraryService>>());
        _smartPlaylists = new SmartPlaylistService(
            _database.ContextFactory, Substitute.For<IFileSystemService>(), Substitute.For<IPathConfiguration>(),
            Substitute.For<IImageProcessor>(), Substitute.For<ILogger<SmartPlaylistService>>());

        _folder = new Folder { Id = Guid.NewGuid(), Name = "Music", Path = @"C:\Music" };
        using var context = _database.ContextFactory.CreateDbContext();
        context.Folders.Add(_folder);
        var songs = Enumerable.Range(1, 9999).Select(i => new Song
        {
            Id = Guid.NewGuid(), FolderId = _folder.Id, DirectoryPath = _folder.Path,
            FilePath = $@"{_folder.Path}\{i:00000}.mp3", Title = $"Song {i:00000}", SortTitle = $"Song {i:00000}"
        }).ToList();
        songs.Add(new Song
        {
            Id = Guid.NewGuid(), FolderId = _folder.Id, DirectoryPath = _folder.Path,
            FilePath = $@"{_folder.Path}\cue.flac", Title = "Cue 1", SortTitle = "Cue 1", CueTrackNumber = 1,
            CueFilePath = $@"{_folder.Path}\cue.cue"
        });
        songs.Add(new Song
        {
            Id = Guid.NewGuid(), FolderId = _folder.Id, DirectoryPath = _folder.Path,
            FilePath = $@"{_folder.Path}\cue.flac", Title = "Cue 2", SortTitle = "Cue 2", CueTrackNumber = 2,
            CueFilePath = $@"{_folder.Path}\cue.cue"
        });
        context.Songs.AddRange(songs);
        context.SaveChanges();
    }

    [Fact]
    public async Task RecursiveBrowseLoadsLargeFolderWithoutLossOrDuplicates()
    {
        var expected = await _library.GetAllSongIdsInDirectoryRecursiveAsync(_folder.Id, _folder.Path, SongSortOrder.TitleAsc);
        var calls = new List<(int Offset, int Size)>();

        Task<PagedResult<Song>> Fetch(int page, int size, CancellationToken token)
        {
            calls.Add(((page - 1) * size, size));
            return _library.GetSongsInDirectoryRecursiveOffsetAsync(_folder.Id, _folder.Path, (page - 1) * size, size, SongSortOrder.TitleAsc, token);
        }

        var all = await BrowseSongLoader.LoadAsync(Fetch, 0);
        all.Items.Select(song => song.Id).Should().Equal(expected);
        all.Items.Select(song => song.Id).Should().OnlyHaveUniqueItems();
        calls.Should().Equal((0, 5000), (5000, 5000), (10000, 5000));

        calls.Clear();
        var limited = await BrowseSongLoader.LoadAsync(Fetch, 6500);
        limited.Items.Select(song => song.Id).Should().Equal(expected.Take(6500));
        calls.Should().Equal((0, 5000), (5000, 5000));
    }

    [Fact]
    public async Task SmartPlaylistPagesUseTheLargeSharedMaximum()
    {
        var playlist = await _smartPlaylists.CreateSmartPlaylistAsync("All songs");
        var first = await _smartPlaylists.GetMatchingSongsPagedAsync(playlist!.Id, 1, 5000);
        var second = await _smartPlaylists.GetMatchingSongsPagedAsync(playlist.Id, 2, 5000);

        first.PageSize.Should().Be(5000);
        first.Items.Should().HaveCount(5000);
        second.Items.Should().HaveCount(5000);
        first.TotalCount.Should().Be(10001);
        second.TotalCount.Should().Be(10001);
        first.Items.Select(song => song.Id).Intersect(second.Items.Select(song => song.Id)).Should().BeEmpty();
    }

    public void Dispose()
    {
        _library.Dispose();
        _pipelines.DisposeAsync().AsTask().GetAwaiter().GetResult();
        _database.Dispose();
    }
}
