namespace Nagi.Core.Helpers;

/// <summary>Converts between application volume and LibVLC4's native cubic scale.</summary>
public static class VlcVolumeScale
{
    public static int ToNative(double level)
    {
        if (!double.IsFinite(level))
            throw new ArgumentOutOfRangeException(nameof(level), "Volume must be finite.");

        level = Math.Clamp(level, 0.0, 1.0);
        return (int)Math.Round(Math.Cbrt(level) * 100.0);
    }

    public static double FromNative(int native)
    {
        native = Math.Clamp(native, 0, 100);
        return Math.Pow(native / 100.0, 3.0);
    }
}
