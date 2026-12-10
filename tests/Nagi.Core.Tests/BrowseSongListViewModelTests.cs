using FluentAssertions;
using Microsoft.Extensions.Logging;
using Nagi.Core.Models;
using Nagi.Core.Services.Abstractions;
using Nagi.Core.Services.Data;
using Nagi.WinUI.Services.Abstractions;
using Nagi.WinUI.ViewModels;
using NSubstitute;
using Xunit;

namespace Nagi.Core.Tests;

public sealed class BrowseSongListViewModelTests
{
    private static readonly Guid FolderId = Guid.NewGuid();

    [Fact]
    public async Task Folder_limit_zero_loads_all_701_in_order()
    {
        var songs = Songs(701);
        var vm = CreateVm(songs, 0);
        await vm.LoadFolderAsync(FolderId, "C:\\music", "Music");
        vm.VisibleSongIds.Should().Equal(songs.Select(s => s.Id));
        vm.TotalCount.Should().Be(701);
        vm.FirstSong!.Id.Should().Be(songs[0].Id);
        vm.FindSongRow(songs[^1].Id).Should().NotBeNull();
        var limited = CreateVm(songs, 200);
        await limited.LoadFolderAsync(FolderId, "C:\\music", "Music");
        limited.VisibleSongIds.Should().Equal(songs.Take(200).Select(s => s.Id));
        limited.TotalCount.Should().Be(701);
        limited.HeaderSubtitle.Should().Be("200 of 701");
    }

    [Fact]
    public async Task Folder_limit_6500_loads_two_batches_and_keeps_last_loaded_song()
    {
        var songs = Songs(10001);
        var reader = Substitute.For<ILibraryReader>();
        var calls = 0;
        reader.GetSongsInDirectoryRecursiveOffsetAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<SongSortOrder>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                calls++;
                var offset = call.ArgAt<int>(2);
                var size = call.ArgAt<int>(3);
                return new PagedResult<Song> { Items = songs.Skip(offset).Take(size), TotalCount = songs.Count, PageNumber = offset / size + 1, PageSize = size };
            });
        var vm = CreateVm(reader, 6500);
        await vm.LoadFolderAsync(FolderId, "C:\\music", "Music");
        calls.Should().Be(2);
        vm.VisibleSongIds.Should().Equal(songs.Take(6500).Select(s => s.Id));
        vm.FindSongRow(songs[6499].Id).Should().NotBeNull();
    }

    [Fact]
    public async Task Cue_song_ignores_limit_and_queue_uses_all_matching_cue_tracks()
    {
        var cue = CueSongs();
        var vm = CreateVm(cue, 1);
        await vm.LoadSongAsync(cue[1].Id, "Search");
        vm.VisibleSongIds.Should().Equal(cue.Take(3).Select(s => s.Id));
        var queue = await vm.ResolveQueueAsync(cue[2].Id);
        queue.Ids.Should().Equal(cue.Take(3).Select(s => s.Id));
        queue.Index.Should().Be(2);
    }

    [Fact]
    public async Task Mp3_search_song_ignores_limit_and_queue_uses_direct_folder_context()
    {
        var songs = Songs(3);
        var vm = CreateVm(songs, 1);
        await vm.LoadSongAsync(songs[1].Id, "Search");
        vm.VisibleSongIds.Should().Equal(songs.Select(s => s.Id));
        var queue = await vm.ResolveQueueAsync(songs[2].Id);
        queue.Ids.Should().Equal(songs.Select(s => s.Id));
        queue.Index.Should().Be(2);
    }

    [Fact]
    public async Task Folder_queue_contains_all_ids_while_display_is_limited_and_clicked_id_index_is_exact()
    {
        var songs = Songs(701);
        var vm = CreateVm(songs, 200);
        await vm.LoadFolderAsync(FolderId, "C:\\music", "Music");
        var queue = await vm.ResolveQueueAsync(songs[150].Id);
        queue.Ids.Should().Equal(songs.Select(s => s.Id));
        queue.Index.Should().Be(150);
    }

    [Theory]
    [InlineData("playlist")]
    [InlineData("artist")]
    [InlineData("album")]
    public async Task Playlist_artist_and_album_contexts_load_all_701_when_unlimited(string context)
    {
        var songs = Songs(701);
        var reader = CreateReader(songs);
        var id = Guid.NewGuid();
        switch (context)
        {
            case "playlist":
                reader.GetSongsByPlaylistPagedAsync(id, Arg.Any<int>(), Arg.Any<int>(), Arg.Any<SongSortOrder>(), Arg.Any<CancellationToken>())
                    .Returns(call => PageAt(songs, (call.ArgAt<int>(1) - 1) * call.ArgAt<int>(2), call.ArgAt<int>(2)));
                break;
            case "artist":
                reader.GetSongsByArtistIdPagedAsync(id, Arg.Any<int>(), Arg.Any<int>(), Arg.Any<SongSortOrder>(), Arg.Any<CancellationToken>())
                    .Returns(call => PageAt(songs, (call.ArgAt<int>(1) - 1) * call.ArgAt<int>(2), call.ArgAt<int>(2)));
                break;
            default:
                reader.GetSongsByAlbumIdPagedAsync(id, Arg.Any<int>(), Arg.Any<int>(), Arg.Any<SongSortOrder>(), Arg.Any<CancellationToken>())
                    .Returns(call => PageAt(songs, (call.ArgAt<int>(1) - 1) * call.ArgAt<int>(2), call.ArgAt<int>(2)));
                break;
        }
        var vm = CreateVm(reader, 0);
        var loaded = context switch
        {
            "playlist" => await vm.LoadPlaylistAsync(id, context),
            "artist" => await vm.LoadArtistAsync(id, context),
            _ => await vm.LoadAlbumAsync(id, context)
        };
        loaded.Should().BeTrue();
        vm.VisibleSongIds.Should().Equal(songs.Select(s => s.Id));
        vm.TotalCount.Should().Be(701);
    }

    [Fact]
    public async Task Old_delayed_folder_load_cannot_replace_new_song_load()
    {
        var oldSongs = Songs(3);
        var newSongs = Songs(3);
        var reader = Substitute.For<ILibraryReader>();
        var gate = new TaskCompletionSource<PagedResult<Song>>(TaskCreationOptions.RunContinuationsAsynchronously);
        reader.GetSongsInDirectoryRecursiveOffsetAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<SongSortOrder>(), Arg.Any<CancellationToken>()).Returns(gate.Task);
        reader.GetSongByIdAsync(newSongs[1].Id).Returns(newSongs[1]);
        reader.GetSongsInDirectoryOffsetAsync(FolderId, "C:\\music", Arg.Is<int>(0), Arg.Any<int>(), Arg.Any<SongSortOrder>(), Arg.Any<CancellationToken>())
            .Returns(new PagedResult<Song> { Items = newSongs, TotalCount = newSongs.Count, PageNumber = 1, PageSize = newSongs.Count });
        var vm = CreateVm(reader, 0);
        var old = vm.LoadFolderAsync(FolderId, "C:\\music", "Old");
        await Task.Yield();
        await vm.LoadSongAsync(newSongs[1].Id, "New");
        gate.SetResult(new PagedResult<Song> { Items = oldSongs, TotalCount = oldSongs.Count, PageNumber = 1, PageSize = oldSongs.Count });
        await old;
        vm.HeaderText.Should().Be("New");
        vm.VisibleSongIds.Should().Equal(newSongs.Select(s => s.Id));
        vm.FindSongRow(oldSongs[0].Id).Should().BeNull();
    }

    [Fact]
    public async Task Delayed_old_queue_after_clear_returns_empty()
    {
        var songs = Songs(3);
        var reader = Substitute.For<ILibraryReader>();
        reader.GetSongsInDirectoryRecursiveOffsetAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<SongSortOrder>(), Arg.Any<CancellationToken>())
            .Returns(new PagedResult<Song> { Items = songs, TotalCount = songs.Count, PageNumber = 1, PageSize = songs.Count });
        var queueGate = new TaskCompletionSource<List<Guid>>(TaskCreationOptions.RunContinuationsAsynchronously);
        reader.GetAllSongIdsInDirectoryRecursiveAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<SongSortOrder>(), Arg.Any<CancellationToken>()).Returns(queueGate.Task);
        var vm = CreateVm(reader, 0);
        await vm.LoadFolderAsync(FolderId, "C:\\music", "Music");
        var pending = vm.ResolveQueueAsync(songs[0].Id);
        vm.Clear();
        queueGate.SetResult(songs.Select(s => s.Id).ToList());
        var queue = await pending;
        queue.Ids.Should().BeEmpty();
        queue.Index.Should().Be(-1);
    }

    [Fact]
    public async Task Queue_missing_clicked_visible_id_returns_only_that_id()
    {
        var songs = Songs(3);
        var reader = CreateReader(songs);
        reader.GetAllSongIdsInDirectoryRecursiveAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<SongSortOrder>(), Arg.Any<CancellationToken>())
            .Returns(songs.Where(s => s.Id != songs[1].Id).Select(s => s.Id).ToList());
        var vm = CreateVm(reader, 0);
        await vm.LoadFolderAsync(FolderId, "C:\\music", "Folder");
        var queue = await vm.ResolveQueueAsync(songs[1].Id);
        queue.Ids.Should().ContainSingle();
        queue.Ids[0].Should().Be(songs[1].Id);
        queue.Index.Should().Be(0);
    }

    private static BrowseSongListViewModel CreateVm(IReadOnlyList<Song> songs, int limit) =>
        CreateVm(CreateReader(songs), limit);

    private static BrowseSongListViewModel CreateVm(ILibraryReader reader, int limit)
    {
        var player = new PlayerViewModel();
        var settings = Substitute.For<IUISettingsService>();
        settings.GetBrowseTrackLimitAsync().Returns(limit);
        return new BrowseSongListViewModel(reader, player, settings, Substitute.For<ILogger<BrowseSongListViewModel>>());
    }

    private static ILibraryReader CreateReader(IReadOnlyList<Song> songs)
    {
        var reader = Substitute.For<ILibraryReader>();
        var page = new PagedResult<Song> { Items = songs, TotalCount = songs.Count, PageNumber = 1, PageSize = songs.Count };
        reader.GetSongsInDirectoryRecursiveOffsetAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<SongSortOrder>(), Arg.Any<CancellationToken>())
            .Returns(call => PageAt(songs, call.ArgAt<int>(2), call.ArgAt<int>(3)));
        reader.GetSongsInDirectoryOffsetAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<SongSortOrder>(), Arg.Any<CancellationToken>())
            .Returns(call => PageAt(songs, call.ArgAt<int>(2), call.ArgAt<int>(3)));
        reader.GetSongByIdAsync(Arg.Any<Guid>()).Returns(call => songs.FirstOrDefault(s => s.Id == call.Arg<Guid>()));
        reader.GetSongsInDirectoryAsync(Arg.Any<Guid>(), Arg.Any<string>()).Returns(songs);
        reader.GetSongsByFilePathAsync(Arg.Any<string>()).Returns(songs);
        reader.GetAllSongIdsInDirectoryRecursiveAsync(Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<SongSortOrder>(), Arg.Any<CancellationToken>()).Returns(songs.Select(s => s.Id).ToList());
        return reader;
    }

    private static PagedResult<Song> PageAt(IReadOnlyList<Song> songs, int offset, int take) =>
        new() { Items = songs.Skip(offset).Take(take), TotalCount = songs.Count, PageNumber = offset / Math.Max(1, take) + 1, PageSize = take };

    private static List<Song> Songs(int count) => Enumerable.Range(1, count).Select(i => new Song
    {
        Id = Guid.NewGuid(), Title = $"Song {i}", FolderId = FolderId,
        FilePath = $"C:\\music\\{i}.mp3", DirectoryPath = "C:\\music", TrackNumber = i
    }).ToList();

    private static List<Song> CueSongs()
    {
        var cuePath = "C:\\music\\album.cue";
        return Enumerable.Range(1, 3).Select(i => new Song
        {
            Id = Guid.NewGuid(), Title = $"Cue {i}", FolderId = FolderId,
            FilePath = "C:\\music\\album.flac", DirectoryPath = "C:\\music",
            CueTrackNumber = i, CueFilePath = cuePath, TrackNumber = i
        }).Concat(new[] { new Song
        {
            Id = Guid.NewGuid(), Title = "Whole file", FolderId = FolderId,
            FilePath = "C:\\music\\album.flac", DirectoryPath = "C:\\music", CueFilePath = cuePath
        }, new Song
        {
            Id = Guid.NewGuid(), Title = "Other cue", FolderId = FolderId,
            FilePath = "C:\\music\\album.flac", DirectoryPath = "C:\\music",
            CueTrackNumber = 4, CueFilePath = "C:\\music\\other.cue"
        }}).ToList();
    }
}
