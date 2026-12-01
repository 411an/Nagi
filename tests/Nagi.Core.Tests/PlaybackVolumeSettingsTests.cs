using FluentAssertions;
using Nagi.Core.Helpers;
using Xunit;

namespace Nagi.Core.Tests;

public sealed class PlaybackVolumeSettingsTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "nagi-volume-" + Guid.NewGuid().ToString("N"));
    private readonly string _filePath;

    public PlaybackVolumeSettingsTests()
    {
        Directory.CreateDirectory(_directory);
        _filePath = Path.Combine(_directory, "settings.json");
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            if (File.Exists(_filePath))
                File.Delete(_filePath);
            Directory.Delete(_directory);
        }
    }

    [Fact]
    public void LegacyValue_MigratesUsingTruncatedNativeLevel()
    {
        using var store = NewStore();
        store.SetValue("AppVolume", 0.5);

        PlaybackVolumeSettings.Load(store).Should().BeApproximately(0.125, 0.000001);
        store.TryGetRaw("AppVolume", out _).Should().BeFalse();
        store.GetValue("PlaybackVolume", -1.0).Should().BeApproximately(0.125, 0.000001);
    }

    [Fact]
    public void LegacyFraction_IsTruncatedBeforeMigration()
    {
        using var store = NewStore();
        store.SetValue("AppVolume", 0.509);

        PlaybackVolumeSettings.Load(store).Should().BeApproximately(VlcVolumeScale.FromNative(50), 0.000001);
    }

    [Fact]
    public void CurrentValue_WinsAndIsNotConvertedAgain()
    {
        using var store = NewStore();
        store.SetValue("PlaybackVolume", 0.5);
        store.SetValue("AppVolume", 0.2);

        PlaybackVolumeSettings.Load(store).Should().Be(0.5);
        store.TryGetRaw("AppVolume", out _).Should().BeTrue();
    }

    [Fact]
    public void CurrentValue_IsClamped()
    {
        using var store = NewStore();
        store.SetValue("PlaybackVolume", 2.0);

        PlaybackVolumeSettings.Load(store).Should().Be(1.0);
    }

    [Theory]
    [InlineData(-1.0, 0.0)]
    [InlineData(2.0, 1.0)]
    public void LegacyValue_IsBounded(double legacy, double expected)
    {
        using var store = NewStore();
        store.SetValue("AppVolume", legacy);

        PlaybackVolumeSettings.Load(store).Should().BeApproximately(VlcVolumeScale.FromNative((int)(expected * 100)), 0.000001);
    }

    [Fact]
    public void MissingValue_UsesDefaultWithoutWriting()
    {
        using var store = NewStore();

        PlaybackVolumeSettings.Load(store, 0.7).Should().Be(0.7);
        store.TryGetRaw("PlaybackVolume", out _).Should().BeFalse();
        File.Exists(_filePath).Should().BeFalse();
    }

    [Theory]
    [InlineData(0.0, 0)]
    [InlineData(1.0, 100)]
    public void LegacyEndpoints_MigrateExactly(double legacy, int native)
    {
        using var store = NewStore();
        store.SetValue("AppVolume", legacy);

        PlaybackVolumeSettings.Load(store).Should().Be(VlcVolumeScale.FromNative(native));
    }

    [Fact]
    public void InvalidCurrentValue_UsesDefaultAndDoesNotReadLegacy()
    {
        using var store = NewStore();
        store.SetValue("PlaybackVolume", "bad");
        store.SetValue("AppVolume", 0.5);

        PlaybackVolumeSettings.Load(store, 0.8).Should().Be(0.8);
    }

    [Fact]
    public void Save_RemovesLegacyAndClampsValue()
    {
        using var store = NewStore();
        store.SetValue("AppVolume", 0.5);

        PlaybackVolumeSettings.Save(store, 2.0);

        store.GetValue("PlaybackVolume", -1.0).Should().Be(1.0);
        store.TryGetRaw("AppVolume", out _).Should().BeFalse();
    }

    [Fact]
    public void LoadMigration_PersistsAndDoesNotCubeTwice()
    {
        using (var store = NewStore())
        {
            store.SetValue("AppVolume", 0.5);
            PlaybackVolumeSettings.Load(store).Should().BeApproximately(0.125, 0.000001);
            store.Flush();
        }

        using var reloaded = NewStore();
        PlaybackVolumeSettings.Load(reloaded).Should().BeApproximately(0.125, 0.000001);
    }

    [Fact]
    public void Save_RejectsNonFiniteValues()
    {
        using var store = NewStore();
        FluentActions.Invoking(() => PlaybackVolumeSettings.Save(store, double.NaN))
            .Should().Throw<ArgumentOutOfRangeException>();
        FluentActions.Invoking(() => PlaybackVolumeSettings.Save(store, double.PositiveInfinity))
            .Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void LegacyMalformedValue_FallsBackToHalfNative()
    {
        using var store = NewStore();
        store.SetValue("AppVolume", "bad");

        PlaybackVolumeSettings.Load(store).Should().BeApproximately(0.125, 0.000001);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(25, 0.015625)]
    [InlineData(50, 0.125)]
    [InlineData(79, 0.493039)]
    [InlineData(100, 1)]
    public void NativeScale_RoundTrips(int native, double expected)
    {
        var level = VlcVolumeScale.FromNative(native);
        level.Should().BeApproximately(expected, 0.000001);
        VlcVolumeScale.ToNative(level).Should().Be(native);
    }

    [Fact]
    public void ToNative_HalfRoundsTo79()
        => VlcVolumeScale.ToNative(0.5).Should().Be(79);

    [Theory]
    [InlineData(-1.0, 0)]
    [InlineData(2.0, 100)]
    public void ToNative_ClampsFiniteValues(double level, int native)
        => VlcVolumeScale.ToNative(level).Should().Be(native);

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    public void ToNative_RejectsNonFiniteValues(double level)
        => FluentActions.Invoking(() => VlcVolumeScale.ToNative(level))
            .Should().Throw<ArgumentOutOfRangeException>();

    private JsonSettingsStore NewStore() => new(_filePath, debounce: TimeSpan.FromHours(1));
}
