using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Windows.Media;
using Windows.Storage;
using Windows.Storage.Streams;
using LibVLCSharp;
using Microsoft.Extensions.Logging;
using Nagi.Core.Models;
using Nagi.Core.Helpers;
using Nagi.Core.Services.Abstractions;
using System.Threading;
using Nagi.WinUI.Services.Abstractions;
using WinMediaPlayback = Windows.Media.Playback;

namespace Nagi.WinUI.Services.Implementations;

/// <summary>
///     Implements <see cref="IAudioPlayer" /> using LibVLCSharp for robust audio playback
///     and manual integration with the System Media Transport Controls (SMTC).
///     Uses lazy initialization to avoid blocking app startup.
/// </summary>
public sealed class LibVlcAudioPlayerService : IAudioPlayer, IDisposable
{
    private static readonly TimeSpan NativeStopTimeout = TimeSpan.FromSeconds(5);

    private readonly IAppInfoService _appInfoService;
    private readonly IDispatcherService _dispatcherService;
    private readonly ISettingsService _settingsService;
    private readonly ILogger<LibVlcAudioPlayerService> _logger;
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly SemaphoreSlim _vlcOperationLock = new(1, 1);
    private CancellationTokenSource? _loadCts;

    // Lazy initialization support
    private readonly SemaphoreSlim _initSemaphore = new(1, 1);
    private Task? _initTask;
    private volatile bool _isInitialized;

    // Deferred LibVLC components (nullable until initialized)
    private LibVLC? _libVlc;
    private MediaPlayer? _mediaPlayer;
    private Equalizer? _equalizer;
    private WinMediaPlayback.MediaPlayer? _dummyMediaPlayer;

    private Media? _currentMedia;
    private Song? _currentSong;
    private PreparedMedia? _preparedMedia;
    private long _mediaVersion;
    private long _preparationVersion;
    private readonly object _nativeEventsLock = new();
    private Task _nativeEvents = Task.CompletedTask;
    private sealed record PreparedMedia(Media Media, Song Song, long Id, long Version, double Gain, CancellationToken Token);
    private SystemMediaTransportControls? _smtc;

    private bool _isDisposed;
    private bool _isExplicitStop; // Prevents false PlaybackEnded events on user/error stop
    private double _replayGainOffset; // Separate tracking of ReplayGain adjustment

    // Nagi intentionally keeps approximately 2 dB of headroom below LibVLC's
    // nominal 12 dB flat/unity preset.
    private float _basePreamp = EqualizerSettings.DefaultPreampDb;

    // Fade support: tracks user-set volume separately from the live VLC volume so that
    // fade animations do not propagate to the UI or persist to settings.
    private double _userVolume = 1.0;
    private volatile bool _isFading;
    private readonly List<int> _unreportedVlcVolumes = [];
    private volatile bool _isFadeOnPlayPauseEnabled;
    private int _fadeInDurationMs = 200;
    private int _fadeOutDurationMs = 150;
    private CancellationTokenSource? _fadeCts;

    // Tracks if we are currently fading out to pause, so IsPlaying can return false early
    private volatile bool _isPausing;

    /// <summary>
    ///     Creates a new instance. LibVLC initialization is deferred until first use.
    /// </summary>
    public LibVlcAudioPlayerService(
        IDispatcherService dispatcherService,
        IAppInfoService appInfoService,
        ISettingsService settingsService,
        ILogger<LibVlcAudioPlayerService> logger)
    {
        _dispatcherService = dispatcherService ?? throw new ArgumentNullException(nameof(dispatcherService));
        _appInfoService = appInfoService ?? throw new ArgumentNullException(nameof(appInfoService));
        _settingsService = settingsService ?? throw new ArgumentNullException(nameof(settingsService));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <inheritdoc />
    public void EnsureInitialized()
    {
        // Fast-path: already initialized or disposed
        if (_isInitialized || _isDisposed) return;

        // Use Task.Run to execute initialization on thread pool, avoiding potential
        // deadlock if called from UI thread while initialization needs to marshal back to UI.
        // This is safer than direct .GetAwaiter().GetResult() which can deadlock.
        Task.Run(() => EnsureInitializedAsync()).GetAwaiter().GetResult();
    }

    /// <inheritdoc />
    public Task EnsureInitializedAsync()
    {
        // Fast-path: already initialized or disposed
        if (_isInitialized || _isDisposed) return Task.CompletedTask;

        // Fast-path: if initialization is in progress, await the existing task
        var task = _initTask;
        if (task is not null) return task;

        return EnsureInitializedCoreAsync();
    }

    private async Task EnsureInitializedCoreAsync()
    {
        await _initSemaphore.WaitAsync().ConfigureAwait(false);
        try
        {
            // Double-check after acquiring semaphore
            if (_isInitialized || _isDisposed) return;

            // If another caller set _initTask while we waited, await it
            if (_initTask is not null)
            {
                await _initTask.ConfigureAwait(false);
                return;
            }

            // Create a task that other callers can await while we hold the semaphore
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _initTask = tcs.Task;

            try
            {
                var useWasapiExclusive = await _settingsService.GetWasapiExclusiveModeEnabledAsync().ConfigureAwait(false);
                InitializeLibVlcCore(useWasapiExclusive);
                tcs.SetResult();
            }
            catch (Exception ex)
            {
                _initTask = null; // Allow retry on failure
                tcs.SetException(ex);
                throw;
            }
        }
        finally
        {
            _initSemaphore.Release();
        }
    }

    private void InitializeLibVlcCore(bool useWasapiExclusive)
    {
        _logger.LogDebug("Initializing LibVLC core (deferred).");

        // Register the native library resolver in the same serialized path that creates
        // LibVLC. Callers can reach this method before the background audio warm-up runs
        // (for example, while DI constructs MusicPlaybackService for the taskbar service),
        // so initialization cannot safely live in App.InitializeCoreServicesAsync.
        LibVLCSharp.Core.Initialize();

        // LibVLC explicitly does not guarantee compatibility for constructor options.
        // Keep only the two behaviors that currently lack a suitable public LibVLC API.
        var vlcOptions = new List<string> { "--no-video", "--no-volume-save" };
        if (useWasapiExclusive) vlcOptions.Add("--wasapi-exclusive");

        _logger.LogDebug("Initializing LibVLC with options: {VlcOptions}", string.Join(" ", vlcOptions));
        _libVlc = new LibVLC(false, vlcOptions.ToArray());

        // Subscribe before MediaPlayer construction so native audio-output diagnostics are captured.
        _libVlc.Log += OnLibVlcLog;

        var httpUserAgent = GetHttpUserAgent();
        _libVlc.SetUserAgent("Nagi", httpUserAgent);
        _logger.LogInformation(
            "LibVLC runtime: Version={Version}; Changeset={Changeset}; ABI={Abi}; Compiler={Compiler}; UserAgent={UserAgent}",
            _libVlc.Version,
            _libVlc.Changeset,
            _libVlc.ABI,
            _libVlc.LibVLCCompiler,
            httpUserAgent);

        _mediaPlayer = new MediaPlayer(_libVlc);
        _dummyMediaPlayer = new WinMediaPlayback.MediaPlayer { CommandManager = { IsEnabled = false } };

        _equalizer = new Equalizer();
        _equalizer.SetPreamp(_basePreamp);
        _mediaPlayer.SetEqualizer(_equalizer);

        // Register event handlers
        _mediaPlayer.PositionChanged += OnMediaPlayerPositionChanged;
        _mediaPlayer.Playing += OnMediaPlayerStateChanged;
        _mediaPlayer.Paused += OnMediaPlayerStateChanged;
        _mediaPlayer.Stopped += OnMediaPlayerStopped;
        _mediaPlayer.EncounteredError += OnMediaPlayerEncounteredError;
        _mediaPlayer.MediaChanged += OnMediaPlayerMediaChanged;
        _mediaPlayer.LengthChanged += OnMediaPlayerLengthChanged;
        _mediaPlayer.VolumeChanged += OnMediaPlayerVolumeChanged;
        _mediaPlayer.Muted += OnMediaPlayerMuteChanged;
        _mediaPlayer.Unmuted += OnMediaPlayerMuteChanged;

        _isInitialized = true;
        _logger.LogDebug("LibVLC initialization complete.");
    }

    private string GetHttpUserAgent()
    {
        try
        {
            var version = _appInfoService.GetAppVersion();
            if (!string.IsNullOrWhiteSpace(version)) return $"Nagi/{version.Trim()}";
        }
        catch (Exception ex)
        {
            // Package identity can be unavailable in some development-host scenarios.
            // User-agent metadata is useful but must never make playback initialization fatal.
            _logger.LogWarning(ex, "Could not determine the package version for LibVLC's HTTP user agent.");
        }

        return "Nagi";
    }

    private void OnLibVlcLog(object? sender, LogEventArgs e)
    {
        if (_isDisposed) return;

        var message = string.IsNullOrWhiteSpace(e.FormattedLog) ? e.Message : e.FormattedLog;
        switch (e.Level)
        {
            case LibVLCSharp.LogLevel.Error:
                _logger.LogError("LibVLC [{Module}] {Message}", e.Module, message);
                break;
            case LibVLCSharp.LogLevel.Warning:
                _logger.LogWarning("LibVLC [{Module}] {Message}", e.Module, message);
                break;
            case LibVLCSharp.LogLevel.Notice:
                _logger.LogDebug("LibVLC [{Module}] {Message}", e.Module, message);
                break;
            default:
                _logger.LogTrace("LibVLC [{Module}] {Message}", e.Module, message);
                break;
        }
    }

    private static bool UsesNativeDemuxer(string extension)
    {
        return extension is ".opus" or ".ogg" or ".oga" or ".webm";
    }

    private static string? GetAvFormatHint(string extension)
    {
        return extension switch
        {
            ".mp3" => "mp3",
            ".flac" => "flac",
            ".wav" => "wav",
            ".aac" => "aac",
            ".m4a" or ".m4b" or ".mp4" or ".m4v" => "mp4",
            ".wma" or ".asf" => "asf",
            ".aiff" => "aiff",
            ".ape" => "ape",
            ".dsf" => "dsf",
            // Musepack SV7 and SV8 use separate FFmpeg demuxers. Content probing is
            // required so an SV8 file is not forced through the SV7-only "mpc" demuxer.
            ".mpc" or ".mpp" => null,
            ".wv" => "wv",
            ".mpeg" or ".mpg" or ".mpe" => "mpeg",
            _ => null
        };
    }

    public event Action? PlaybackEnded, PositionChanged, StateChanged, VolumeChanged, MediaOpened, DurationChanged;
    public event Action<string>? ErrorOccurred;
    public event Action<long>? PreparedTrackStarted;
    public event Action? SmtcNextButtonPressed, SmtcPreviousButtonPressed, SmtcPlayButtonPressed, SmtcPauseButtonPressed;

    public bool IsPlaying => !_isDisposed && _isInitialized && !_isPausing && _mediaPlayer?.State == VLCState.Playing;
    public TimeSpan CurrentPosition => _isDisposed || !_isInitialized
        ? TimeSpan.Zero
        : _currentSong is { } song
            ? CuePlayback.ToTrackPosition(song, FromVlcMicroseconds(_mediaPlayer?.Time ?? 0))
            : FromVlcMicroseconds(_mediaPlayer?.Time ?? 0);
    public TimeSpan Duration => _isDisposed || !_isInitialized
        ? TimeSpan.Zero
        : _currentSong is { IsCueTrack: true } song ? song.Duration : FromVlcMicroseconds(_mediaPlayer?.Length ?? 0);
    public double Volume => _isDisposed || !_isInitialized ? 0 : _userVolume;
    public bool IsMuted => !_isDisposed && _isInitialized && (_mediaPlayer?.Mute ?? false);

    public void InitializeSmtc()
    {
        if (_isDisposed) return;
        EnsureInitialized();
        if (_isDisposed || _dummyMediaPlayer is null) return;

        try
        {
            _logger.LogDebug("Initializing System Media Transport Controls (SMTC).");
            _smtc = _dummyMediaPlayer.SystemMediaTransportControls;
            _smtc.IsPlayEnabled = true;
            _smtc.IsPauseEnabled = true;
            _smtc.IsNextEnabled = false;
            _smtc.IsPreviousEnabled = false;
            _smtc.ButtonPressed += OnSmtcButtonPressed;
            _smtc.IsEnabled = true;
            _smtc.PlaybackStatus = MediaPlaybackStatus.Stopped;
            _logger.LogDebug("SMTC initialized successfully.");
        }
        catch (Exception ex)
        {
            _logger.LogCritical(ex, "Failed to initialize SMTC. System media controls will be unavailable.");
        }
    }

    public void UpdateSmtcButtonStates(bool canNext, bool canPrevious)
    {
        if (_isDisposed || _smtc is null) return;
        try
        {
            _smtc.IsNextEnabled = canNext;
            _smtc.IsPreviousEnabled = canPrevious;
        }
        catch (Exception ex) when (ex.HResult == unchecked((int)0x80000013)) // RO_E_CLOSED
        {
            _logger.LogDebug("SMTC already disposed, ignoring button state update.");
        }
    }

    private static Media CreateMedia(Song song)
    {
        var media = new Media(song.FilePath, FromType.FromPath);
        try
        {
            foreach (var option in CuePlayback.GetMediaOptions(song)) media.AddOption(option);
            var extension = System.IO.Path.GetExtension(song.FilePath).ToLowerInvariant();
            if (!UsesNativeDemuxer(extension))
            {
                media.AddOption(":demux=avcodec");
                var format = GetAvFormatHint(extension);
                if (format != null) media.AddOption($":avformat-format={format}");
            }
            return media;
        }
        catch { media.Dispose(); throw; }
    }

    public async Task LoadAsync(Song song)
    {
        if (_isDisposed) return;
        await EnsureInitializedAsync().ConfigureAwait(false);
        if (_isDisposed || _mediaPlayer is null) return;
        var version = Interlocked.Increment(ref _mediaVersion);
        Interlocked.Increment(ref _preparationVersion);
        var cts = new CancellationTokenSource();
        var previous = Interlocked.Exchange(ref _loadCts, cts);
        previous?.Cancel();
        previous?.Dispose();
        var oldFade = Interlocked.Exchange(ref _fadeCts, null);
        oldFade?.Cancel();
        oldFade?.Dispose();
        _isPausing = false;
        _isFading = false;
        var token = cts.Token;

        await _vlcOperationLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_isDisposed || token.IsCancellationRequested) return;
            ClearPreparedMedia();
            // An explicit selection must replace the active input. In LibVLC 4,
            // assigning Media and issuing Play while already playing can leave the
            // old input running. Only manual loads use this stop; prepared handoffs do not.
            _isExplicitStop = true;
            await StopNativePlaybackAsync(_mediaPlayer).ConfigureAwait(false);
            if (_isDisposed || token.IsCancellationRequested || version != Volatile.Read(ref _mediaVersion)) return;
            await Task.Run(() =>
            {
                var media = CreateMedia(song);
                if (_isDisposed || token.IsCancellationRequested || version != Volatile.Read(ref _mediaVersion))
                {
                    media.Dispose();
                    return;
                }
                DisposeCurrentMedia("replacement load");
                _currentSong = song;
                _currentMedia = media;
                _mediaPlayer.Media = media;
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (version != Volatile.Read(ref _mediaVersion)) return;
            _logger.LogError(ex, "Failed to load song '{SongTitle}' from path: {FilePath}", song.Title, song.FilePath);
            _isExplicitStop = true;
            _currentSong = null;
            _mediaPlayer.Media = null;
            DisposeCurrentMedia("load failure");
            _dispatcherService.TryEnqueue(() =>
            {
                if (!_isDisposed && version == Volatile.Read(ref _mediaVersion))
                    ErrorOccurred?.Invoke(string.Format(Resources.Strings.Player_Error_LoadFailed, song.Title));
            });
        }
        finally { _vlcOperationLock.Release(); }
    }

    public async Task PrepareNextAsync(Song song, long preparationId, double replayGainDb, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_isDisposed || !_isInitialized || _mediaPlayer is null) return;
        var version = Interlocked.Increment(ref _preparationVersion);
        var currentVersion = Volatile.Read(ref _mediaVersion);
        // Construction/probing runs away from the UI and native audio callbacks.
        var media = await Task.Run(() => CreateMedia(song), cancellationToken).ConfigureAwait(false);
        try
        {
            await _vlcOperationLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (_isDisposed || cancellationToken.IsCancellationRequested
                    || version != Volatile.Read(ref _preparationVersion)
                    || currentVersion != Volatile.Read(ref _mediaVersion)
                    || _currentMedia is null) return;
                ClearPreparedMedia();
                _preparedMedia = new PreparedMedia(media, song, preparationId, version, replayGainDb, cancellationToken);
                _mediaPlayer.NextMedia = media;
                media = null!; // Ownership transferred to the queued media, then to _currentMedia.
            }
            finally { _vlcOperationLock.Release(); }
        }
        finally { media?.Dispose(); }
    }

    public async Task CancelPreparedNextAsync()
    {
        var version = Interlocked.Increment(ref _preparationVersion);
        if (_isDisposed || !_isInitialized) return;
        await _vlcOperationLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!_isDisposed && version == Volatile.Read(ref _preparationVersion)) ClearPreparedMedia();
        }
        finally { _vlcOperationLock.Release(); }
    }

    // Call only under _vlcOperationLock. MediaPlayer retains any media already in use.
    private void ClearPreparedMedia()
    {
        if (_mediaPlayer != null) _mediaPlayer.NextMedia = null;
        var prepared = _preparedMedia;
        _preparedMedia = null;
        prepared?.Media.Dispose();
    }

    public async Task PlayAsync()
    {
        if (_isDisposed) return;
        EnsureInitialized();
        if (_isDisposed || _mediaPlayer is null) return;

        // Cancel any ongoing fade (e.g. a fade-out from a previous pause that didn't complete)
        var newPlayCts = new CancellationTokenSource();
        var oldPlayCts = Interlocked.Exchange(ref _fadeCts, newPlayCts);
        oldPlayCts?.Cancel();
        oldPlayCts?.Dispose();
        var fadeCt = newPlayCts.Token;
        var startFadeIn = false;

        _isPausing = false;

        // Immediately broadcast state change so UI Play/Pause button switches
        // instantly to play (and registers that IsPausing is now false)
        _dispatcherService.TryEnqueue(() =>
        {
            if (!_isDisposed) StateChanged?.Invoke();
        });

        await _vlcOperationLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_currentMedia is not null)
            {
                if (_isDisposed) return;

                if (_isFadeOnPlayPauseEnabled)
                {
                    // Silence before playing so fade-in starts from zero.
                    _isFading = true;
                    SetVlcVolume(0);
                }
                else
                {
                    // Ensure VLC volume matches user volume; a prior fade-out could have left it at 0.
                    SetVlcVolume(VlcVolumeScale.ToNative(_userVolume));
                }

                _isExplicitStop = false;
                // LibVLC 4 queues the start command and returns immediately.
                if (_mediaPlayer.Play())
                {
                    startFadeIn = _isFadeOnPlayPauseEnabled;
                }
                else
                {
                    _isFading = false;
                    SetVlcVolume(VlcVolumeScale.ToNative(_userVolume));
                    _logger.LogWarning("LibVLC rejected the play command. Last error: {LastError}",
                        _libVlc?.LastLibVLCError);
                }
            }
            else
            {
                _logger.LogWarning("Play command received, but no media is loaded.");
            }
        }
        finally
        {
            _vlcOperationLock.Release();
        }

        if (startFadeIn)
            _ = FadeAsync(0, VlcVolumeScale.ToNative(_userVolume), TimeSpan.FromMilliseconds(_fadeInDurationMs), fadeCt);
    }

    public async Task PauseAsync()
    {
        if (_isDisposed || !_isInitialized || _mediaPlayer is null) return;

        if (_isFadeOnPlayPauseEnabled)
        {
            var newPauseCts = new CancellationTokenSource();
            var oldPauseCts = Interlocked.Exchange(ref _fadeCts, newPauseCts);
            oldPauseCts?.Cancel();
            oldPauseCts?.Dispose();
            var fadeCt = newPauseCts.Token;

            _isPausing = true;

            // Fire and forget the fade-out and pause so the UI command completes immediately
            _ = FadeAndPauseAsync(newPauseCts, _userVolume);
            return;
        }

        await _vlcOperationLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_isDisposed || _mediaPlayer is null) return;

            if (_mediaPlayer.CanPause)
                _mediaPlayer.Pause();
            else
                _logger.LogWarning("Pause command received, but player cannot be paused in its current state.");
        }
        finally
        {
            _vlcOperationLock.Release();
        }
    }

    private async Task FadeAndPauseAsync(CancellationTokenSource cts, double targetUserVolume)
    {
        var fadeCt = cts.Token;
        try
        {
            // Immediately broadcast state change so UI Play/Pause button switches
            // instantly, without waiting for the fade to finish.
            _dispatcherService.TryEnqueue(() =>
            {
                if (!_isDisposed) StateChanged?.Invoke();
            });

            // Read the actual VLC volume as the starting point rather than _userVolume.
            // If a fade-in was canceled mid-way (rapid play→pause), starting from _userVolume
            // would cause VLC to briefly ramp up before fading out — an audible blip.
            int fromVolume;
            await _vlcOperationLock.WaitAsync(fadeCt).ConfigureAwait(false);
            try
            {
                if (_isDisposed || _mediaPlayer is null) return;
                fromVolume = Math.Clamp(_mediaPlayer.Volume, 0, VlcVolumeScale.ToNative(targetUserVolume));
            }
            finally
            {
                _vlcOperationLock.Release();
            }
            await FadeAsync(fromVolume, 0, TimeSpan.FromMilliseconds(_fadeOutDurationMs), fadeCt).ConfigureAwait(false);

            if (_isDisposed || _mediaPlayer is null || fadeCt.IsCancellationRequested) return;

            await _vlcOperationLock.WaitAsync(fadeCt).ConfigureAwait(false);
            try
            {
                if (_isDisposed || _mediaPlayer is null || fadeCt.IsCancellationRequested) return;

                if (_mediaPlayer.CanPause)
                    _mediaPlayer.Pause();
            }
            finally
            {
                _vlcOperationLock.Release();
            }
        }
        catch (OperationCanceledException)
        {
            // Expected if superseded by Play/Stop/Load.
            // Clear the pausing flag since this pause attempt was aborted.
            _isPausing = false;
        }
    }

    public async Task StopAsync()
    {
        if (_isDisposed || !_isInitialized || _mediaPlayer is null) return;

        Interlocked.Increment(ref _mediaVersion);
        Interlocked.Increment(ref _preparationVersion);
        _logger.LogDebug("Stop command received.");

        // Cancel any active fade immediately so audio stops without delay
        var oldStopCts = Interlocked.Exchange(ref _fadeCts, null);
        oldStopCts?.Cancel();
        oldStopCts?.Dispose();
        _isFading = false;
        _isPausing = false;

        // Mark as explicit stop to prevent false PlaybackEnded in state changed handler
        _isExplicitStop = true;

        // Cancel any pending load — no point loading media we're about to stop
        _loadCts?.Cancel();

        await _vlcOperationLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_isDisposed || _mediaPlayer is null) return;

            ClearPreparedMedia();
            // LibVLC 4 stop is asynchronous. Wait for the native Stopped event before
            // releasing the media so a subsequent load cannot race the old pipeline.
            await StopNativePlaybackAsync(_mediaPlayer).ConfigureAwait(false);
            _currentSong = null;

            try
            {
                _mediaPlayer.Media = null;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to detach media after stopping LibVLC playback.");
            }

            DisposeCurrentMedia("stop");
        }
        finally
        {
            _vlcOperationLock.Release();
        }

        if (_smtc is not null && !_isDisposed)
        {
            try
            {
                _smtc.DisplayUpdater.ClearAll();
                _smtc.DisplayUpdater.Update();
                _smtc.PlaybackStatus = MediaPlaybackStatus.Stopped;
            }
            catch (Exception ex) when (ex.HResult == unchecked((int)0x80000013)) // RO_E_CLOSED
            {
                _logger.LogDebug("SMTC already disposed during stop.");
            }
        }
    }

    private async Task StopNativePlaybackAsync(MediaPlayer player)
    {
        var stopped = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        void OnStopped(object? sender, EventArgs args) => stopped.TrySetResult(true);

        player.Stopped += OnStopped;
        try
        {
            if (!player.Stop())
            {
                _logger.LogTrace("LibVLC stop was a no-op because no playback pipeline was active.");
                return;
            }

            try
            {
                await stopped.Task.WaitAsync(NativeStopTimeout, _disposeCts.Token).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                _logger.LogWarning("Timed out after {TimeoutMs} ms waiting for LibVLC to stop.",
                    NativeStopTimeout.TotalMilliseconds);
            }
            catch (OperationCanceledException) when (_disposeCts.IsCancellationRequested)
            {
                _logger.LogDebug("Stopped waiting for LibVLC because the audio service is being disposed.");
            }
        }
        finally
        {
            player.Stopped -= OnStopped;
        }
    }

    private void DisposeCurrentMedia(string context)
    {
        var media = _currentMedia;
        _currentMedia = null;
        if (media is null) return;

        try
        {
            media.Dispose();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Error disposing media during {Context}.", context);
        }
    }

    public Task SeekAsync(TimeSpan position)
    {
        if (_isDisposed || !_isInitialized || _mediaPlayer is null) return Task.CompletedTask;

        if (position < TimeSpan.Zero)
        {
            _logger.LogWarning("Seek command received with negative position {Position}. Clamping to Zero.", position);
            position = TimeSpan.Zero;
        }

        if (_mediaPlayer.IsSeekable)
        {
            var song = _currentSong;
            _mediaPlayer.SeekTo(song is not null ? CuePlayback.ToSeekPosition(song, position) : position,
                fast: false);
        }
        else
            _logger.LogWarning("Seek command received, but media is not seekable.");
        return Task.CompletedTask;
    }

    private static TimeSpan FromVlcMicroseconds(long microseconds)
    {
        if (microseconds <= 0) return TimeSpan.Zero;

        const long ticksPerMicrosecond = TimeSpan.TicksPerMillisecond / 1000;
        return microseconds > TimeSpan.MaxValue.Ticks / ticksPerMicrosecond
            ? TimeSpan.MaxValue
            : TimeSpan.FromTicks(microseconds * ticksPerMicrosecond);
    }

    public async Task SetVolumeAsync(double volume)
    {
        if (_isDisposed) return;
        EnsureInitialized();
        if (_isDisposed || _mediaPlayer is null) return;

        if (!double.IsFinite(volume))
        {
            _logger.LogWarning("SetVolumeAsync received invalid volume: {Volume}. Ignoring.", volume);
            return;
        }

        // Cancel any in-progress fade so the user's explicit change takes effect immediately.
        var oldVolCts = Interlocked.Exchange(ref _fadeCts, null);
        oldVolCts?.Cancel();
        oldVolCts?.Dispose();
        _isFading = false;

        await _vlcOperationLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_isDisposed || _mediaPlayer is null) return;
            _userVolume = Math.Clamp(volume, 0.0, 1.0);
            SetVlcVolume(VlcVolumeScale.ToNative(_userVolume));
        }
        finally
        {
            _vlcOperationLock.Release();
        }
    }

    public void SetFadeOnPlayPauseEnabled(bool isEnabled)
    {
        _isFadeOnPlayPauseEnabled = isEnabled;
    }

    public void SetFadeInDuration(int durationMs)
    {
        _fadeInDurationMs = durationMs;
    }

    public void SetFadeOutDuration(int durationMs)
    {
        _fadeOutDurationMs = durationMs;
    }

    public Task SetMuteAsync(bool isMuted)
    {
        if (_isDisposed || !_isInitialized || _mediaPlayer is null) return Task.CompletedTask;

        _mediaPlayer.Mute = isMuted;
        return Task.CompletedTask;
    }

    public IReadOnlyList<(uint Index, float Frequency)> GetEqualizerBands()
    {
        if (_isDisposed) return Array.Empty<(uint, float)>();
        EnsureInitialized();

        if (_isDisposed || _equalizer is null)
        {
            _logger.LogWarning("GetEqualizerBands called but equalizer is unavailable (disposed: {IsDisposed}, initialized: {IsInitialized}).", _isDisposed, _isInitialized);
            return Array.Empty<(uint, float)>();
        }

        var bandCount = _equalizer.BandCount;
        var bands = new List<(uint, float)>();
        for (uint i = 0; i < bandCount; i++) bands.Add((i, _equalizer.BandFrequency(i)));
        return bands;
    }

    public bool ApplyEqualizerSettings(EqualizerSettings settings)
    {
        if (_isDisposed || settings == null || !_isInitialized || _equalizer is null || _mediaPlayer is null)
        {
            if (settings == null) _logger.LogWarning("ApplyEqualizerSettings called with null settings. Aborting.");
            return false;
        }

        // Store the user's base preamp setting
        _basePreamp = settings.Preamp;

        // Apply combined preamp (base + ReplayGain offset)
        ApplyCombinedPreamp();

        var bandCount = _equalizer.BandCount;
        for (var i = 0; i < settings.BandGains.Count; i++)
            if (i < bandCount)
            {
                // LibVLC equalizer gain range: -20 to +20 dB
                var gain = Math.Clamp(settings.BandGains[i], -20.0f, 20.0f);
                _equalizer.SetAmp(gain, (uint)i);
            }

        var success = _mediaPlayer.SetEqualizer(_equalizer);
        _logger.LogDebug("Re-applied equalizer to MediaPlayer. Success: {Success}", success);
        return success;
    }

    public Task SetReplayGainAsync(double gainDb)
    {
        if (_isDisposed || !_isInitialized) return Task.CompletedTask;

        _replayGainOffset = gainDb;
        ApplyCombinedPreamp();
        _logger.LogDebug("Applied ReplayGain offset: {GainDb} dB (combined preamp applied)", gainDb);
        return Task.CompletedTask;
    }

    /// <summary>
    ///     Applies the combined preamp value from user EQ settings and ReplayGain offset.
    /// </summary>
    private void ApplyCombinedPreamp()
    {
        if (_isDisposed || !_isInitialized || _equalizer is null || _mediaPlayer is null) return;

        // VLC equalizer preamp range: -20 to +20 dB
        // Combine user's base preamp with ReplayGain offset
        var combinedPreamp = (float)Math.Clamp(_basePreamp + _replayGainOffset, -20.0, 20.0);
        _equalizer.SetPreamp(combinedPreamp);
        _mediaPlayer.SetEqualizer(_equalizer);
    }

    // LibVLC reports changes from its audio thread, sometimes after a fade has ended.
    // A late fade-out report must not replace the user's volume with zero.
    private void SetVlcVolume(int volume)
    {
        lock (_unreportedVlcVolumes) _unreportedVlcVolumes.Add(volume);
        _mediaPlayer!.SetVolume(volume);
    }

    private bool IsOwnVlcVolume(int reported)
    {
        lock (_unreportedVlcVolumes)
        {
            var index = _unreportedVlcVolumes.IndexOf(reported);
            if (index < 0) return false;
            _unreportedVlcVolumes.RemoveRange(0, index + 1);
            return true;
        }
    }

    /// <summary>
    ///     Ramps the native VLC volume from <paramref name="fromVolume"/> to <paramref name="toVolume"/>
    ///     over <paramref name="duration"/>, suppressing <see cref="VolumeChanged"/> events throughout.
    ///     Cancelling <paramref name="ct"/> aborts the ramp immediately.
    /// </summary>
    private async Task FadeAsync(int fromVolume, int toVolume, TimeSpan duration, CancellationToken ct)
    {
        if (_isDisposed || _mediaPlayer is null) return;

        const int stepIntervalMs = 10;
        int steps = Math.Max(1, (int)(duration.TotalMilliseconds / stepIntervalMs));
        _isFading = true;
        try
        {
            if (duration <= TimeSpan.Zero)
            {
                await SetFadeVolumeAsync(toVolume, ct).ConfigureAwait(false);
                return;
            }

            double delta = toVolume - fromVolume;

            for (int i = 1; i <= steps; i++)
            {
                if (ct.IsCancellationRequested || _isDisposed) break;
                // Equal-power curve: perceptually linear throughout the ramp.
                // A linear ramp sounds like it snaps on at the end (fade-in) or cuts off
                // at the start (fade-out) because human hearing is logarithmic.
                double t = (double)i / steps;
                double vol = fromVolume + delta * Math.Sin(t * Math.PI / 2.0);
                await SetFadeVolumeAsync((int)Math.Round(vol), ct).ConfigureAwait(false);
                try { await Task.Delay(stepIntervalMs, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }

            // Snap to target if we completed without cancellation
            if (!ct.IsCancellationRequested && !_isDisposed)
                await SetFadeVolumeAsync(toVolume, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // A manual command or a newer fade has taken ownership of the volume.
        }
        finally
        {
            // Only clear _isFading if this fade ran to completion.
            // If canceled, the caller that canceled us (StopAsync, SetVolumeAsync) sets
            // _isFading = false itself, or a new FadeAsync is already running and owns the flag.
            // Clearing here on cancellation would race with the new fade's _isFading = true.
            if (!ct.IsCancellationRequested)
                _isFading = false;
        }
    }

    private async Task SetFadeVolumeAsync(int volume, CancellationToken ct)
    {
        await _vlcOperationLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_isDisposed || _mediaPlayer is null || ct.IsCancellationRequested) return;
            SetVlcVolume(volume);
        }
        finally
        {
            _vlcOperationLock.Release();
        }
    }

    public void Dispose()
    {
        if (_isDisposed) return;

        // Signal disposal intent immediately so any in-progress initialization can check
        _disposeCts.Cancel();

        // Cancel any pending load or fade operations
        _loadCts?.Cancel();
        _fadeCts?.Cancel();
        _fadeCts?.Dispose();

        // Wait for semaphore to ensure we don't race with initialization.
        // Use a reasonable timeout to prevent indefinite blocking, but if timeout occurs,
        // we still proceed with disposal since _isDisposed flag will be set.
        var acquiredInit = _initSemaphore.Wait(millisecondsTimeout: 5000);
        if (!acquiredInit)
        {
            _logger.LogWarning("Dispose timed out waiting for initialization semaphore. Proceeding with disposal.");
        }

        // Wait for any in-flight VLC operations to complete before tearing down
        var acquiredVlc = _vlcOperationLock.Wait(millisecondsTimeout: 5000);
        if (!acquiredVlc)
        {
            _logger.LogWarning("Dispose timed out waiting for VLC operation lock. Proceeding with disposal.");
        }

        try
        {
            if (_isDisposed) return;
            _isDisposed = true;

            _logger.LogDebug("Disposing LibVlcAudioPlayerService.");

            // Only cleanup if we were initialized
            if (_isInitialized && _mediaPlayer is not null)
            {
                _mediaPlayer.PositionChanged -= OnMediaPlayerPositionChanged;
                _mediaPlayer.Playing -= OnMediaPlayerStateChanged;
                _mediaPlayer.Paused -= OnMediaPlayerStateChanged;
                _mediaPlayer.Stopped -= OnMediaPlayerStopped;
                _mediaPlayer.EncounteredError -= OnMediaPlayerEncounteredError;
                _mediaPlayer.MediaChanged -= OnMediaPlayerMediaChanged;
                _mediaPlayer.LengthChanged -= OnMediaPlayerLengthChanged;
                _mediaPlayer.VolumeChanged -= OnMediaPlayerVolumeChanged;
                _mediaPlayer.Muted -= OnMediaPlayerMuteChanged;
                _mediaPlayer.Unmuted -= OnMediaPlayerMuteChanged;
            }

            if (_smtc is not null)
            {
                try
                {
                    _smtc.ButtonPressed -= OnSmtcButtonPressed;
                    _smtc.IsEnabled = false;
                }
                catch (Exception ex) when (ex.HResult == unchecked((int)0x80000013)) // RO_E_CLOSED
                {
                    _logger.LogDebug("SMTC already disposed during cleanup.");
                }
            }

            // Release Nagi's media reference. MediaPlayer retains its own reference until
            // it is disposed below, so this ordering is safe even during shutdown.
            ClearPreparedMedia();
            DisposeCurrentMedia("audio service disposal");

            // Dispose LibVLC components if initialized
            if (_isInitialized)
            {
                _mediaPlayer?.Stop();
                _mediaPlayer?.Dispose();
                _equalizer?.Dispose();
                if (_libVlc is not null) _libVlc.Log -= OnLibVlcLog;
                _libVlc?.Dispose();
            }

            try
            {
                _dummyMediaPlayer?.Dispose();
            }
            catch (System.Runtime.InteropServices.COMException comEx) when (comEx.HResult == unchecked((int)0x80000013)) // RO_E_CLOSED
            {
                // Expected during shutdown when COM object is already closed - safe to ignore
                _logger.LogTrace("Dummy media player already closed (RO_E_CLOSED)");
            }
            catch (Exception ex)
            {
                // Unexpected exception - log as warning so it's visible but doesn't crash
                _logger.LogWarning(ex, "Unexpected error disposing dummy media player");
            }
        }
        finally
        {
            // Always release semaphores if we acquired them, then dispose
            if (acquiredVlc)
            {
                _vlcOperationLock.Release();
            }
            if (acquiredInit)
            {
                _initSemaphore.Release();
            }
            _vlcOperationLock.Dispose();
            _initSemaphore.Dispose();
            _loadCts?.Dispose();
            _disposeCts.Dispose();
        }

        GC.SuppressFinalize(this);
    }

    // Serialize native notifications away from VLC's callback thread. Never call player
    // mutators in the callback itself: VLC may hold its own player lock there.
    private void QueueNativeEvent(Func<Task> action)
    {
        lock (_nativeEventsLock)
            _nativeEvents = _nativeEvents.ContinueWith(async _ =>
            {
                try { if (!_isDisposed) await action().ConfigureAwait(false); }
                catch (Exception ex) { if (!_isDisposed) _logger.LogError(ex, "Native playback event failed."); }
            }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default).Unwrap();
    }

    private void OnMediaPlayerMediaChanged(object? sender, MediaPlayerMediaChangedEventArgs e)
    {
        if (_isDisposed || e.Media is null) return;
        var handle = e.Media.NativeReference;
        var version = Volatile.Read(ref _mediaVersion);
        QueueNativeEvent(async () =>
        {
            Song? song;
            PreparedMedia? successor = null;
            await _vlcOperationLock.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_isDisposed || version != Volatile.Read(ref _mediaVersion)) return;
                if (_preparedMedia is { } prepared && prepared.Media.NativeReference == handle
                    && prepared.Version == Volatile.Read(ref _preparationVersion) && !prepared.Token.IsCancellationRequested)
                {
                    _preparedMedia = null;
                    DisposeCurrentMedia("prepared transition");
                    _currentMedia = prepared.Media;
                    _currentSong = prepared.Song;
                    _replayGainOffset = prepared.Gain;
                    ApplyCombinedPreamp();
                    successor = prepared;
                }
                if (_currentMedia?.NativeReference != handle) return;
                song = _currentSong;
            }
            finally { _vlcOperationLock.Release(); }
            _dispatcherService.TryEnqueue(() =>
            {
                if (_isDisposed || version != Volatile.Read(ref _mediaVersion) || !ReferenceEquals(song, _currentSong)) return;
                if (successor != null)
                {
                    if (successor.Token.IsCancellationRequested || successor.Version != Volatile.Read(ref _preparationVersion)) return;
                    PreparedTrackStarted?.Invoke(successor.Id);
                    DurationChanged?.Invoke();
                    StateChanged?.Invoke();
                }
                else MediaOpened?.Invoke();
            });
            _ = UpdateSmtcDisplayAsync();
        });
    }

    private void OnMediaPlayerStopped(object? sender, EventArgs e)
    {
        var version = Volatile.Read(ref _mediaVersion);
        var explicitStop = _isExplicitStop;
        QueueNativeEvent(() =>
        {
            if (_isDisposed || version != Volatile.Read(ref _mediaVersion)) return Task.CompletedTask;
            var song = _currentSong;
            _dispatcherService.TryEnqueue(() =>
            {
                if (_isDisposed || version != Volatile.Read(ref _mediaVersion) || !ReferenceEquals(song, _currentSong)) return;
                StateChanged?.Invoke();
                if (!explicitStop && !_isExplicitStop && song != null) PlaybackEnded?.Invoke();
            });
            UpdateSmtcPlaybackStatus();
            return Task.CompletedTask;
        });
    }

    private void OnMediaPlayerLengthChanged(object? sender, MediaPlayerLengthChangedEventArgs e)
    {
        if (_isDisposed) return;
        _dispatcherService.TryEnqueue(() =>
        {
            if (_isDisposed) return;
            DurationChanged?.Invoke();
        });
    }

    private void OnMediaPlayerEncounteredError(object? sender, EventArgs e)
    {
        if (_isDisposed || _libVlc is null) return;
        var version = Volatile.Read(ref _mediaVersion);

        // LibVLC stops on its own after an error. Suppress the PlaybackEnded the state change
        // would raise: the playback service decides what follows an error, and a second
        // "ended" racing its recovery used to restart the same broken file.
        _isExplicitStop = true;

        var lastVlcError = _libVlc.LastLibVLCError;
        var errorMessage = string.IsNullOrEmpty(lastVlcError)
            ? Resources.Strings.Player_Error_LibVLC_Unspecified
            : string.Format(Resources.Strings.Player_Error_LibVLC_WithDetails, lastVlcError);
        _logger.LogError("Playback error occurred. {ErrorMessage}", errorMessage);
        QueueNativeEvent(() =>
        {
            _dispatcherService.TryEnqueue(() =>
            {
                if (!_isDisposed && version == Volatile.Read(ref _mediaVersion)) ErrorOccurred?.Invoke(errorMessage);
            });
            return Task.CompletedTask;
        });
    }

    private void OnMediaPlayerStateChanged(object? sender, EventArgs e)
    {
        if (_isDisposed || _mediaPlayer is null) return;
        var version = Volatile.Read(ref _mediaVersion);
        _dispatcherService.TryEnqueue(() =>
        {
            if (_isDisposed || version != Volatile.Read(ref _mediaVersion)) return;
            StateChanged?.Invoke();
            if (_mediaPlayer?.State == VLCState.Playing) _isPausing = false;
        });
        UpdateSmtcPlaybackStatus();
    }

    private void OnMediaPlayerPositionChanged(object? sender, MediaPlayerPositionChangedEventArgs e)
    {
        if (_isDisposed) return;
        _dispatcherService.TryEnqueue(() =>
        {
            if (_isDisposed) return;
            PositionChanged?.Invoke();
        });
    }

    private void OnMediaPlayerVolumeChanged(object? sender, MediaPlayerVolumeChangedEventArgs e)
    {
        if (_isDisposed) return;

        // LibVLC 4 uses the Windows audio-session volume. A change made in Windows Settings
        // therefore arrives here just like a change made through Nagi. Keep our user-volume
        // snapshot in sync so the next track does not restore a stale value over the user's
        // Windows mixer adjustment.
        var reportedVolume = _mediaPlayer?.Volume ?? -1;
        var isExternal = reportedVolume >= 0 && !IsOwnVlcVolume(reportedVolume);
        if (_isFading) return;
        if (isExternal)
            Interlocked.Exchange(ref _userVolume, VlcVolumeScale.FromNative(reportedVolume));

        _dispatcherService.TryEnqueue(() =>
        {
            if (_isDisposed || _isFading) return;
            VolumeChanged?.Invoke();
        });
    }

    private void OnMediaPlayerMuteChanged(object? sender, EventArgs e)
    {
        if (_isDisposed) return;
        _dispatcherService.TryEnqueue(() =>
        {
            if (_isDisposed) return;
            VolumeChanged?.Invoke();
        });
    }

    private void OnSmtcButtonPressed(SystemMediaTransportControls sender,
        SystemMediaTransportControlsButtonPressedEventArgs args)
    {
        if (_isDisposed) return;
        _logger.LogDebug("SMTC button pressed: {Button}", args.Button);
        _ = Task.Run(async () =>
        {
            try
            {
                // Every button goes to the playback service, which owns the queue, listen sessions
                // and ReplayGain. Calling LibVLC directly here skipped all of that.
                await _dispatcherService.EnqueueAsync(() =>
                {
                    if (_isDisposed) return Task.CompletedTask;
                    switch (args.Button)
                    {
                        case SystemMediaTransportControlsButton.Play: SmtcPlayButtonPressed?.Invoke(); break;
                        case SystemMediaTransportControlsButton.Pause: SmtcPauseButtonPressed?.Invoke(); break;
                        case SystemMediaTransportControlsButton.Next: SmtcNextButtonPressed?.Invoke(); break;
                        case SystemMediaTransportControlsButton.Previous: SmtcPreviousButtonPressed?.Invoke(); break;
                    }
                    return Task.CompletedTask;
                });
            }
            catch (Exception ex) when (ex.HResult == unchecked((int)0x80000013)) // RO_E_CLOSED
            {
                _logger.LogDebug("SMTC button handler interrupted during disposal.");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error handling SMTC button press for button {Button}.", args.Button);
            }
        });
    }

    private void UpdateSmtcPlaybackStatus()
    {
        if (_isDisposed || _smtc is null || _mediaPlayer is null) return;
        var newStatus = _mediaPlayer.State switch
        {
            VLCState.Playing => MediaPlaybackStatus.Playing,
            VLCState.Paused => MediaPlaybackStatus.Paused,
            VLCState.Stopped or VLCState.Error => MediaPlaybackStatus.Stopped,
            VLCState.Opening or VLCState.Stopping => MediaPlaybackStatus.Changing,
            _ => MediaPlaybackStatus.Closed
        };

        _dispatcherService.TryEnqueue(() =>
        {
            if (_isDisposed || _smtc is null) return;
            try
            {
                if (_smtc.PlaybackStatus != newStatus)
                {
                    _logger.LogDebug("Updating SMTC PlaybackStatus from {OldStatus} to {NewStatus}",
                        _smtc.PlaybackStatus, newStatus);
                    _smtc.PlaybackStatus = newStatus;
                }
            }
            catch (Exception ex) when (ex.HResult == unchecked((int)0x80000013)) // RO_E_CLOSED
            {
                _logger.LogDebug("SMTC already disposed during playback status update.");
            }
        });
    }

    private async Task UpdateSmtcDisplayAsync()
    {
        // Capture _currentSong to prevent TOCTOU race - field could become null during async operations
        var currentSong = _currentSong;
        if (_isDisposed || _smtc is null || currentSong is null) return;

        try
        {
            _logger.LogDebug("Updating SMTC display for track '{SongTitle}'.", currentSong.Title);
            var updater = _smtc.DisplayUpdater;
            updater.Type = MediaPlaybackType.Music;
            updater.MusicProperties.Title = currentSong.Title ?? string.Empty;
            updater.MusicProperties.Artist = currentSong.ArtistName;
            updater.MusicProperties.AlbumArtist =
                currentSong.Album?.ArtistName ?? currentSong.ArtistName;
            updater.MusicProperties.AlbumTitle = currentSong.Album?.Title ?? Album.UnknownAlbumName;

            updater.Thumbnail = null;

            if (!string.IsNullOrEmpty(currentSong.AlbumArtUriFromTrack))
                try
                {
                    if (_disposeCts.IsCancellationRequested) return;
                    var albumArtFile = await StorageFile.GetFileFromPathAsync(currentSong.AlbumArtUriFromTrack).AsTask().ConfigureAwait(false);
                    if (_disposeCts.IsCancellationRequested) return;
                    updater.Thumbnail = RandomAccessStreamReference.CreateFromFile(albumArtFile);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to load and set SMTC thumbnail from {AlbumArtPath}",
                        currentSong.AlbumArtUriFromTrack);
                }

            if (!_disposeCts.IsCancellationRequested)
                updater.Update();
        }
        catch (Exception ex) when (ex.HResult == unchecked((int)0x80000013)) // RO_E_CLOSED
        {
            _logger.LogDebug("SMTC already disposed during display update.");
        }
    }
}
