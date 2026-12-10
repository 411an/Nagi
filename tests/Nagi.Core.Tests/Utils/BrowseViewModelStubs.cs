using System.ComponentModel;
using Nagi.Core.Models;

namespace Nagi.WinUI.ViewModels
{
    public sealed class PlayerViewModel : INotifyPropertyChanged
    {
        private Song? _currentPlayingTrack;
        private bool _showFilenameInList;

        public event PropertyChangedEventHandler? PropertyChanged;
        public Song? CurrentPlayingTrack
        {
            get => _currentPlayingTrack;
            set { _currentPlayingTrack = value; PropertyChanged?.Invoke(this, new(nameof(CurrentPlayingTrack))); }
        }
        public bool ShowFilenameInList
        {
            get => _showFilenameInList;
            set { _showFilenameInList = value; PropertyChanged?.Invoke(this, new(nameof(ShowFilenameInList))); }
        }
    }
}

namespace Nagi.WinUI.Services.Abstractions
{
    public interface IUISettingsService
    {
        Task<int> GetBrowseTrackLimitAsync();
    }
}

namespace Nagi.WinUI.Resources
{
    public static class Strings
    {
        public const string Shell_TracksCount = "{0} tracks";
        public const string Shell_LoadedTracksCount = "{0} of {1}";
    }
}

namespace Nagi.WinUI.Helpers
{
    public static class ImageUriHelper
    {
        public static string? GetUriWithCacheBuster(string? path) => path;
    }
}
