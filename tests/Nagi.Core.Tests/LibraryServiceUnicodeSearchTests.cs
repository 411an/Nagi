using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Nagi.Core.Http.Pipelines;
using Nagi.Core.Helpers;
using Nagi.Core.Models;
using Nagi.Core.Services.Abstractions;
using Nagi.Core.Services.Data;
using Nagi.Core.Services.Implementations;
using Nagi.Core.Tests.Utils;
using NSubstitute;
using Xunit;

namespace Nagi.Core.Tests;

public sealed class LibraryServiceUnicodeSearchTests : IDisposable
{
    private readonly DbContextFactoryTestHelper _dbHelper = new();
    private readonly LibraryService _service;
    private readonly ProviderPipelineProvider _pipelines;

    public LibraryServiceUnicodeSearchTests()
    {
        var fileSystem = Substitute.For<IFileSystemService>();
        var metadata = Substitute.For<IMetadataService>();
        var musicBrainz = Substitute.For<IMusicBrainzService>();
        var httpFactory = Substitute.For<IHttpClientFactory>();
        var scopeFactory = Substitute.For<IServiceScopeFactory>();
        var pathConfig = Substitute.For<IPathConfiguration>();
        var settings = Substitute.For<ISettingsService>();
        var replayGain = Substitute.For<IReplayGainService>();
        var imageProcessor = Substitute.For<IImageProcessor>();
        pathConfig.AlbumArtCachePath.Returns("C:\\cache\\albumart");
        pathConfig.ArtistImageCachePath.Returns("C:\\cache\\artistimages");
        pathConfig.PlaylistImageCachePath.Returns("C:\\cache\\playlistimages");
        pathConfig.LrcCachePath.Returns("C:\\cache\\lrc");
        _pipelines = TestProviderPipeline.Build(ServiceProviderIds.ImageDownload);
        _service = new LibraryService(_dbHelper.ContextFactory, fileSystem, metadata, musicBrainz,
            httpFactory, scopeFactory, pathConfig, settings, replayGain, imageProcessor, _pipelines,
            Substitute.For<ILogger<LibraryService>>());
    }

    [Fact]
    public async Task Search_IsUnicodeCaseInsensitive_ForSongsFoldersAndArtists()
    {
        var root = new Folder { Name = "Music", Path = "C:\\Music" };
        var folder = new Folder { Name = "ОПИУМ", Path = "C:\\Music\\ОПИУМ", ParentFolder = root };
        var artist = new Artist { Name = "БИ-2" };
        var song = NewSong("ОПИУМ", "C:\\ОПИУМ\\accent.mp3", folder);
        song.ArtistName = artist.Name;
        var accentedArtist = new Artist { Name = "Beyoncé" };
        var accentedSong = NewSong("Résumé", "C:\\Music\\ОПИУМ\\resume.mp3", folder);
        accentedSong.ArtistName = accentedArtist.Name;
        await using (var db = _dbHelper.ContextFactory.CreateDbContext())
        {
            db.AddRange(root, folder, artist, accentedArtist, song, accentedSong,
                new SongArtist { Song = song, Artist = artist },
                new SongArtist { Song = accentedSong, Artist = accentedArtist });
            await db.SaveChangesAsync();
        }

        (await _service.SearchSongTextHitsAsync("опиум", 10, SongTextSearchScope.Library))
            .Should().ContainSingle(x => x.SongId == song.Id);
        (await _service.SearchSubFoldersPagedAsync(root.Id, "опиум", 0, 10))
            .Should().ContainSingle(x => x.Id == folder.Id);
        (await _service.SearchArtistsAsync("би-2")).Should().ContainSingle(x => x.Id == artist.Id);
        (await _service.SearchSongTextHitsAsync("résumé", 10, SongTextSearchScope.Library))
            .Should().ContainSingle(x => x.SongId == accentedSong.Id);
        (await _service.SearchArtistsAsync("beyoncé")).Should().ContainSingle(x => x.Id == accentedArtist.Id);
    }

    [Fact]
    public async Task Search_TreatsPercentUnderscoreAndEscapeAsLiteral()
    {
        var folder = new Folder { Name = "special", Path = "C:\\special" };
        var song = NewSong("100%_!", "C:\\special\\literal.mp3", folder);
        var percentDecoy = NewSong("1000X_!", "C:\\special\\percent-decoy.mp3", folder);
        var underscoreDecoy = NewSong("100%ZZ!", "C:\\special\\underscore-decoy.mp3", folder);
        await using (var db = _dbHelper.ContextFactory.CreateDbContext())
        {
            db.AddRange(folder, song, percentDecoy, underscoreDecoy);
            await db.SaveChangesAsync();
        }

        var hits = await _service.SearchSongTextHitsAsync("100%_!", 10, SongTextSearchScope.Library);
        hits.Should().ContainSingle(x => x.SongId == song.Id);
        (await _service.SearchSongsAsync("100%_!"))
            .Should().ContainSingle(x => x.Id == song.Id);
    }

    [Fact]
    public async Task SearchSongTextHits_SearchesFilePathAndPreservesCueIdsAcrossScopes()
    {
        var root = new Folder { Name = "Root", Path = "C:\\Music" };
        var playlist = new Playlist { Name = "ОпИуМ playlist" };
        var outside = new Folder { Name = "Other", Path = "C:\\Other" };
        var album = new Album { Title = "ОПИУМ album" };
        var albumArtist = new Artist { Name = "Beyoncé" };
        album.ArtistName = albumArtist.Name;
        album.AlbumArtists.Add(new AlbumArtist { Album = album, Artist = albumArtist, Order = 0 });
        var first = NewSong("Track one", "C:\\Music\\ОПИУМ.flac", root);
        first.CueTrackNumber = 1;
        var second = NewSong("Track two", first.FilePath, root);
        second.CueTrackNumber = 2;
        first.Album = album;
        second.Album = album;
        var outsideSong = NewSong("Track outside", "C:\\Other\\ОПИУМ.flac", outside);
        outsideSong.Album = album;
        await using (var db = _dbHelper.ContextFactory.CreateDbContext())
        {
            db.AddRange(root, outside, playlist, album, albumArtist, first, second, outsideSong,
                new PlaylistSong { Playlist = playlist, Song = first },
                new PlaylistSong { Playlist = playlist, Song = second });
            await db.SaveChangesAsync();
        }

        var library = await _service.SearchSongTextHitsAsync("опиум", 10, SongTextSearchScope.Library);
        library.Select(x => x.SongId).Should().Contain(new[] { first.Id, second.Id, outsideSong.Id }).And.HaveCount(3);
        var playlistHits = await _service.SearchSongTextHitsAsync("опиум", 10, SongTextSearchScope.Playlist);
        playlistHits.Select(x => x.SongId).Should().Contain(new[] { first.Id, second.Id }).And.HaveCount(2);
        var albumArtistHits = await _service.SearchSongTextHitsAsync("опиум", 10, SongTextSearchScope.AlbumArtist);
        albumArtistHits.Select(x => x.SongId).Should().Contain(new[] { first.Id, second.Id, outsideSong.Id }).And.HaveCount(3);
        (await _service.SearchSongsInFolderPagedAsync(root.Id, "track", 1, 10))
            .Items.Select(x => x.Id).Should().BeEquivalentTo(new[] { first.Id, second.Id });
        (await _service.SearchAllSongIdsInFolderAsync(root.Id, "track", SongSortOrder.TitleAsc))
            .Should().BeEquivalentTo(new[] { first.Id, second.Id });
        (await _service.SearchSongsInPlaylistPagedAsync(playlist.Id, "track", 1, 10, SongSortOrder.TitleAsc))
            .Items.Select(x => x.Id).Should().BeEquivalentTo(new[] { first.Id, second.Id });
        (await _service.SearchAllSongIdsInPlaylistAsync(playlist.Id, "track", SongSortOrder.TitleAsc))
            .Should().BeEquivalentTo(new[] { first.Id, second.Id });
        (await _service.SearchSongTextHitsAsync("xy", 10, SongTextSearchScope.Library)).Should().BeEmpty();
        (await _service.SearchSongTextHitsAsync("опиум", 1, SongTextSearchScope.Library)).Should().HaveCount(1);
    }

    [Fact]
    public async Task Search_RegistersUnicodeLowerForFileBackedSqlite()
    {
        using var helper = new DbContextFactoryTestHelper(useFileDatabase: true);
        var folder = new Folder { Name = "ОПИУМ", Path = "C:\\FileDb" };
        var song = NewSong("БИ-2", "C:\\FileDb\\track.flac", folder);
        await using (var db = helper.ContextFactory.CreateDbContext())
        {
            db.AddRange(folder, song);
            await db.SaveChangesAsync();
        }

        await using var queryDb = await helper.ContextFactory.CreateDbContextAsync();
        var matches = await queryDb.Songs
            .Where(s => LikePatternHelper.Matches(s.Title, "%би-2%", LikePatternHelper.EscapeCharacter))
            .Select(s => s.Id)
            .ToListAsync();
        matches.Should().ContainSingle().Which.Should().Be(song.Id);
    }

    private static Song NewSong(string title, string path, Folder folder) => new()
    {
        Title = title,
        SortTitle = title,
        FilePath = path,
        DirectoryPath = folder.Path,
        Folder = folder,
        FolderId = folder.Id,
        ArtistName = Artist.UnknownArtistName,
        PrimaryArtistName = Artist.UnknownArtistName,
        PrimaryArtistSortName = Artist.UnknownArtistName
    };

    public void Dispose()
    {
        _service.Dispose();
        _pipelines.DisposeAsync().AsTask().GetAwaiter().GetResult();
        _dbHelper.Dispose();
    }
}
