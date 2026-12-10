using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.Extensions.Logging;
using Nagi.Core.Helpers;
using Nagi.Core.Models;
using Nagi.Core.Services.Abstractions;
using Nagi.Core.Services.Data;
using Nagi.WinUI.Helpers;
using Nagi.WinUI.Resources;
using Nagi.WinUI.Services.Abstractions;

namespace Nagi.WinUI.ViewModels;

public abstract class BrowseListItem : ObservableObject
{
}

public partial class BrowseAlbumHeader : BrowseListItem
{
    public BrowseAlbumHeader(string title, string subtitle, string? coverUri, int trackCount)
    {
        Title = title;
        Subtitle = subtitle;
        CoverUri = coverUri;
        TrackCountText = string.Format(Strings.Shell_TracksCount, trackCount);
    }

    public string Title { get; }
    public string Subtitle { get; }
    public string? CoverUri { get; }
    public string TrackCountText { get; }
}

public partial class BrowseSongRow : BrowseListItem
{
    public BrowseSongRow(Song song, bool showFilename)
    {
        Song = song;
        Title = song.Title;
        FileName = Path.GetFileNameWithoutExtension(song.FilePath);
        TrackNumber = song.TrackNumber;
        DurationText = FormatDuration(song.Duration);
        AlbumId = song.AlbumId;
        AlbumTitle = song.Album?.Title ?? string.Empty;
        ShowFilename = showFilename;
    }

    public Song Song { get; }
    public string Title { get; }
    public string FileName { get; }
    public int? TrackNumber { get; }
    public string TrackNumberText => TrackNumber?.ToString() ?? string.Empty;
    public string DurationText { get; }
    public Guid? AlbumId { get; }
    public string AlbumTitle { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DisplayTitle))]
    public partial bool ShowFilename { get; set; }

    [ObservableProperty] public partial bool IsNowPlaying { get; set; }

    public string DisplayTitle => Song.IsCueTrack ? Title : ShowFilename ? FileName : Title;

    private static string FormatDuration(TimeSpan duration)
    {
        return duration.TotalHours >= 1
            ? duration.ToString(@"h\:mm\:ss")
            : duration.ToString(@"m\:ss");
    }
}

public partial class BrowseSongListViewModel : ObservableObject
{
    private readonly ILibraryReader _libraryReader;
    private readonly ILogger<BrowseSongListViewModel> _logger;
    private readonly PlayerViewModel _player;
    private readonly IUISettingsService _settings;
    private CancellationTokenSource? _loadCts;
    private BrowseRequest? _request;
    private IReadOnlyList<Guid>? _queueIds;
    private long _loadVersion;

    private sealed record BrowseRequest(
        string Name,
        bool GroupByAlbum,
        Func<int, int, CancellationToken, Task<PagedResult<Song>>> Fetch,
        Func<CancellationToken, Task<IReadOnlyList<Guid>>>? Queue = null,
        int? Limit = null,
        Guid? SongId = null);

    public BrowseSongListViewModel(
        ILibraryReader libraryReader,
        PlayerViewModel player,
        IUISettingsService settings,
        ILogger<BrowseSongListViewModel> logger)
    {
        _libraryReader = libraryReader;
        _player = player;
        _settings = settings;
        _logger = logger;
        Items = new ObservableRangeCollection<BrowseListItem>();
        _player.PropertyChanged += OnPlayerPropertyChanged;
    }

    public ObservableRangeCollection<BrowseListItem> Items { get; }

    public BrowseSongRow? FindNowPlayingRow()
    {
        var playingId = _player.CurrentPlayingTrack?.Id;
        if (playingId is null) return null;
        return Items.OfType<BrowseSongRow>().FirstOrDefault(r => r.Song.Id == playingId);
    }

    public Song? FirstSong => Items.OfType<BrowseSongRow>().FirstOrDefault()?.Song;

    public BrowseSongRow? FindSongRow(Guid songId) =>
        Items.OfType<BrowseSongRow>().FirstOrDefault(r => r.Song.Id == songId);

    public IReadOnlyList<Guid> VisibleSongIds =>
        Items.OfType<BrowseSongRow>().Select(r => r.Song.Id).ToList();

    [ObservableProperty] public partial int TotalCount { get; set; }

    [ObservableProperty] public partial bool IsLoading { get; set; }

    [ObservableProperty] public partial string HeaderText { get; set; } = string.Empty;

    [ObservableProperty] public partial string HeaderSubtitle { get; set; } = string.Empty;

    public Task<bool> LoadFolderAsync(Guid rootFolderId, string directoryPath, string displayName) =>
        LoadAsync(new BrowseRequest(displayName, true,
            (page, size, token) => _libraryReader.GetSongsInDirectoryRecursiveOffsetAsync(
                rootFolderId, directoryPath, (page - 1) * size, size, SongSortOrder.AlbumGroupedAsc, token),
            async token => await _libraryReader.GetAllSongIdsInDirectoryRecursiveAsync(
                rootFolderId, directoryPath, SongSortOrder.AlbumGroupedAsc, token)));

    public Task<bool> LoadPlaylistAsync(Guid playlistId, string displayName) =>
        LoadAsync(new BrowseRequest(displayName, false,
            (page, size, token) => _libraryReader.GetSongsByPlaylistPagedAsync(
                playlistId, page, size, SongSortOrder.PlaylistOrder, token),
            async token => await _libraryReader.GetAllSongIdsByPlaylistIdAsync(
                playlistId, SongSortOrder.PlaylistOrder, token)));

    public Task<bool> LoadArtistAsync(Guid artistId, string displayName) =>
        LoadAsync(new BrowseRequest(displayName, true,
            (page, size, token) => _libraryReader.GetSongsByArtistIdPagedAsync(
                artistId, page, size, SongSortOrder.AlbumGroupedAsc, token),
            async token => await _libraryReader.GetAllSongIdsByArtistIdAsync(
                artistId, SongSortOrder.AlbumGroupedAsc, token)));

    public Task<bool> LoadAlbumAsync(Guid albumId, string displayName) =>
        LoadAsync(new BrowseRequest(displayName, false,
            (page, size, token) => _libraryReader.GetSongsByAlbumIdPagedAsync(
                albumId, page, size, SongSortOrder.TrackNumberAsc, token),
            async token => await _libraryReader.GetAllSongIdsByAlbumIdAsync(
                albumId, SongSortOrder.TrackNumberAsc, token)));

    public Task<bool> LoadSongAsync(Guid songId, string displayName)
    {
        Task<Song?>? songTask = null;
        Task<IReadOnlyList<Song>>? cueTask = null;
        return LoadAsync(new BrowseRequest(displayName, true, async (page, size, token) =>
        {
            var song = await (songTask ??= _libraryReader.GetSongByIdAsync(songId));
            token.ThrowIfCancellationRequested();
            if (song is null) return new PagedResult<Song>();

            if (song.IsCueTrack)
            {
                var candidates = await (cueTask ??= _libraryReader.GetSongsByFilePathAsync(song.FilePath));
                token.ThrowIfCancellationRequested();
                var tracks = candidates.Where(track => track.IsCueTrack &&
                        string.Equals(track.CueFilePath, song.CueFilePath, StringComparison.OrdinalIgnoreCase))
                    .OrderBy(track => track.CueTrackNumber).ThenBy(track => track.Id).ToList();
                return new PagedResult<Song>
                {
                    Items = tracks.Skip((page - 1) * size).Take(size), TotalCount = tracks.Count,
                    PageNumber = page, PageSize = size
                };
            }

            return await _libraryReader.GetSongsInDirectoryOffsetAsync(song.FolderId,
                song.DirectoryPath, (page - 1) * size, size, SongSortOrder.AlbumGroupedAsc, token);
        }, Limit: 0, SongId: songId));
    }

    public Task<bool> ReloadAsync() => _request is { } request
        ? request.SongId is { } songId ? LoadSongAsync(songId, request.Name) : LoadAsync(request)
        : Task.FromResult(false);

    public async Task<(IReadOnlyList<Guid> Ids, int Index)> ResolveQueueAsync(Guid songId)
    {
        if (IsLoading || FindSongRow(songId) is null) return (Array.Empty<Guid>(), -1);
        var version = _loadVersion;
        var token = _loadCts?.Token ?? CancellationToken.None;
        try
        {
            var ids = _queueIds ?? (_request?.Queue is { } load
                ? await load(token) : VisibleSongIds);
            if (version != _loadVersion || token.IsCancellationRequested) return (Array.Empty<Guid>(), -1);
            _queueIds = ids;
            for (var index = 0; index < ids.Count; index++)
                if (ids[index] == songId) return (ids, index);

            // A library change must never substitute the first track for the user's choice.
            return (new[] { songId }, 0);
        }
        catch (OperationCanceledException)
        {
            return (Array.Empty<Guid>(), -1);
        }
    }

    public void Clear()
    {
        _loadCts?.Cancel();
        _loadCts?.Dispose();
        _loadCts = null;
        _loadVersion++;
        _request = null;
        _queueIds = null;
        IsLoading = false;
        Items.Clear();
        TotalCount = 0;
        HeaderText = string.Empty;
        HeaderSubtitle = string.Empty;
    }

    private async Task<bool> LoadAsync(BrowseRequest request)
    {
        _loadCts?.Cancel();
        _loadCts?.Dispose();
        _loadCts = new CancellationTokenSource();
        var token = _loadCts.Token;
        _loadVersion++;
        _request = request;
        _queueIds = null;
        Items.Clear();
        TotalCount = 0;
        HeaderSubtitle = string.Empty;
        IsLoading = true;
        HeaderText = request.Name;

        try
        {
            var limit = request.Limit ?? await _settings.GetBrowseTrackLimitAsync();
            var page = await BrowseSongLoader.LoadAsync(request.Fetch, limit, token).ConfigureAwait(true);
            token.ThrowIfCancellationRequested();

            TotalCount = page.TotalCount;
            var songs = page.Items.ToList();
            HeaderSubtitle = string.Format(Strings.Shell_LoadedTracksCount, songs.Count, page.TotalCount);
            Items.ReplaceRange(BuildItems(songs, request.GroupByAlbum));
            return true;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to load browse list for {Name}", request.Name);
            if (!token.IsCancellationRequested)
            {
                Items.Clear();
                TotalCount = 0;
            }
        }
        finally
        {
            if (!token.IsCancellationRequested) IsLoading = false;
        }
        return false;
    }

    private IReadOnlyList<BrowseListItem> BuildItems(IEnumerable<Song> songs, bool groupByAlbum)
    {
        var songList = songs.ToList();
        var showFilename = _player.ShowFilenameInList;
        var playingId = _player.CurrentPlayingTrack?.Id;
        var items = new List<BrowseListItem>();

        var albumDirectories = songList
            .GroupBy(song => song.AlbumId ?? Guid.Empty)
            .ToDictionary(
                group => group.Key,
                group => group
                    .Select(song => song.DirectoryPath ?? string.Empty)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList());

        Guid? currentAlbum = null;
        string? currentDirectory = null;
        var albumSongs = new List<Song>();

        void FlushAlbum()
        {
            if (albumSongs.Count == 0) return;
            var first = albumSongs[0];
            var title = first.Album?.Title ?? string.Empty;
            var albumId = first.AlbumId ?? Guid.Empty;
            if (albumDirectories.TryGetValue(albumId, out var directories) && directories.Count > 1)
            {
                var directory = first.DirectoryPath ?? string.Empty;
                var folderName = Path.GetFileName(directory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                if (string.IsNullOrEmpty(folderName)) folderName = directory;

                var hasDuplicateFolderName = directories
                    .Select(path => Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)))
                    .GroupBy(name => name, StringComparer.OrdinalIgnoreCase)
                    .Any(group => group.Count() > 1 && string.Equals(group.Key, folderName, StringComparison.OrdinalIgnoreCase));
                title += $" ({(hasDuplicateFolderName ? directory : folderName)})";
            }
            var year = first.Album?.Year ?? first.Year;
            var artist = first.Album?.ArtistName ?? first.ArtistName;
            var subtitleParts = new List<string>();
            if (!string.IsNullOrWhiteSpace(artist)) subtitleParts.Add(artist);
            if (year is > 0) subtitleParts.Add(year.Value.ToString());
            items.Add(new BrowseAlbumHeader(
                title,
                string.Join("  ·  ", subtitleParts),
                ImageUriHelper.GetUriWithCacheBuster(first.Album?.CoverArtUri ?? first.AlbumArtUriFromTrack),
                albumSongs.Count));
            foreach (var song in albumSongs)
            {
                items.Add(new BrowseSongRow(song, showFilename)
                {
                    IsNowPlaying = playingId is { } id && song.Id == id
                });
            }

            albumSongs.Clear();
        }

        foreach (var song in songList)
        {
            if (groupByAlbum)
            {
                var albumId = song.AlbumId ?? Guid.Empty;
                var directory = song.DirectoryPath ?? string.Empty;
                if (currentAlbum != albumId || !string.Equals(currentDirectory, directory, StringComparison.OrdinalIgnoreCase))
                {
                    FlushAlbum();
                    currentAlbum = albumId;
                    currentDirectory = directory;
                }

                albumSongs.Add(song);
            }
            else
            {
                items.Add(new BrowseSongRow(song, showFilename)
                {
                    IsNowPlaying = playingId is { } id && song.Id == id
                });
            }
        }

        if (groupByAlbum) FlushAlbum();
        return items;
    }

    private void OnPlayerPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(PlayerViewModel.ShowFilenameInList))
        {
            foreach (var item in Items)
            {
                if (item is BrowseSongRow row)
                    row.ShowFilename = _player.ShowFilenameInList;
            }
        }
        else if (e.PropertyName == nameof(PlayerViewModel.CurrentPlayingTrack))
        {
            var playingId = _player.CurrentPlayingTrack?.Id;
            foreach (var item in Items)
            {
                if (item is BrowseSongRow row)
                    row.IsNowPlaying = playingId is { } id && row.Song.Id == id;
            }
        }
    }
}
