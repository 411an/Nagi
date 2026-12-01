namespace Nagi.Core.Helpers;

/// <summary>Loads and persists playback volume, including the AppVolume migration.</summary>
public static class PlaybackVolumeSettings
{
    private const string LegacyKey = "AppVolume";
    private const string CurrentKey = "PlaybackVolume";

    public static double Load(JsonSettingsStore store, double defaultVolume = 1.0)
    {
        ArgumentNullException.ThrowIfNull(store);
        var fallback = ClampFiniteOrDefault(defaultVolume, 1.0);

        // A present current value always wins, even when malformed. This prevents
        // an invalid new setting from resurrecting a legacy value.
        if (store.TryGetRaw(CurrentKey, out _))
        {
            var current = store.GetValue(CurrentKey, double.NaN);
            return double.IsFinite(current) ? Math.Clamp(current, 0.0, 1.0) : fallback;
        }

        if (!store.TryGetRaw(LegacyKey, out _))
            return fallback;

        var legacy = store.GetValue(LegacyKey, 0.5);
        if (!double.IsFinite(legacy))
            legacy = 0.5;
        legacy = Math.Clamp(legacy, 0.0, 1.0);

        // The old player truncated the 0..1 value to an integer native level.
        var migrated = VlcVolumeScale.FromNative((int)(legacy * 100.0));
        store.SetValue(CurrentKey, migrated);
        store.SetValue<object?>(LegacyKey, null);
        return migrated;
    }

    public static void Save(JsonSettingsStore store, double volume)
    {
        ArgumentNullException.ThrowIfNull(store);
        if (!double.IsFinite(volume))
            throw new ArgumentOutOfRangeException(nameof(volume), "Volume must be finite.");

        store.SetValue(CurrentKey, Math.Clamp(volume, 0.0, 1.0));
        store.SetValue<object?>(LegacyKey, null);
    }

    private static double ClampFiniteOrDefault(double value, double fallback)
        => double.IsFinite(value) ? Math.Clamp(value, 0.0, 1.0) : fallback;
}
