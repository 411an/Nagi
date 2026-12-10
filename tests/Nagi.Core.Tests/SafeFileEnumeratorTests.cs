using FluentAssertions;
using Nagi.Core.Helpers;
using Xunit;

namespace Nagi.Core.Tests;

public sealed class SafeFileEnumeratorTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"NagiFileEnumeration_{Guid.NewGuid():N}");

    public SafeFileEnumeratorTests()
    {
        Directory.CreateDirectory(_root);
    }

    [Fact]
    public void EnumerateFilesWithLastWriteTime_RecursesButSkipsSystemMetadataDirectories()
    {
        var nested = Directory.CreateDirectory(Path.Combine(_root, "Album"));
        var excluded = Directory.CreateDirectory(Path.Combine(_root, "$RECYCLE.BIN"));
        var rootSong = Path.Combine(_root, "root.mp3");
        var nestedSong = Path.Combine(nested.FullName, "nested.mp3");
        File.WriteAllText(rootSong, "root");
        File.WriteAllText(nestedSong, "nested");
        File.WriteAllText(Path.Combine(excluded.FullName, "ghost.mp3"), "excluded");
        File.WriteAllText(Path.Combine(nested.FullName, "notes.txt"), "not audio");

        var files = SafeFileEnumerator
            .EnumerateFilesWithLastWriteTime(_root, "*.mp3", SearchOption.AllDirectories)
            .Select(item => item.Path)
            .ToList();

        files.Should().BeEquivalentTo(rootSong, nestedSong);
    }

    [Fact]
    public void EnumerateFilesWithLastWriteTime_TopDirectoryOnlyDoesNotDescend()
    {
        var nested = Directory.CreateDirectory(Path.Combine(_root, "Album"));
        var rootSong = Path.Combine(_root, "root.flac");
        File.WriteAllText(rootSong, "root");
        File.WriteAllText(Path.Combine(nested.FullName, "nested.flac"), "nested");

        var files = SafeFileEnumerator
            .EnumerateFilesWithLastWriteTime(_root, "*.flac", SearchOption.TopDirectoryOnly)
            .Select(item => item.Path);

        files.Should().ContainSingle().Which.Should().Be(rootSong);
    }

    [Fact]
    public void EnumerateFilesWithLastWriteTime_MissingRootReturnsEmptySequence()
    {
        var missing = Path.Combine(_root, "missing");
        var unlisted = new HashSet<string>();

        SafeFileEnumerator
            .EnumerateFilesWithLastWriteTime(missing, "*", SearchOption.AllDirectories, unlisted)
            .Should().BeEmpty();
        unlisted.Should().ContainSingle().Which.Should().Be(missing);
    }

    [Fact]
    public void EnumerateFilesWithLastWriteTime_SuccessfulListingReportsNoFailures()
    {
        var nested = Directory.CreateDirectory(Path.Combine(_root, "Album"));
        File.WriteAllText(Path.Combine(nested.FullName, "song.flac"), "audio");
        Directory.CreateDirectory(Path.Combine(_root, "$RECYCLE.BIN"));
        var unlisted = new HashSet<string>();

        SafeFileEnumerator.EnumerateFilesWithLastWriteTime(_root, "*", SearchOption.AllDirectories, unlisted)
            .Should().ContainSingle();
        unlisted.Should().BeEmpty("intentionally excluded system folders are not listing failures");
    }

    [Fact]
    public void IsExcludedDirectory_DisappearedChildIsReportedAsUnlisted()
    {
        var missing = new DirectoryInfo(Path.Combine(_root, "disappeared"));
        var unlisted = new HashSet<string>();

        SafeFileEnumerator.IsExcludedDirectory(missing, unlisted).Should().BeTrue();
        unlisted.Should().ContainSingle().Which.Should().Be(missing.FullName);
    }

    [Fact]
    public void EnumerateSafely_FailureOpeningDirectoryIsReported()
    {
        var failures = 0;
        SafeFileEnumerator.EnumerateSafely<string>(
                () => throw new UnauthorizedAccessException("Directory unavailable"), () => failures++)
            .Should().BeEmpty();
        failures.Should().Be(1);
    }

    [Fact]
    public void EnumerateSafely_PartialListingIsReportedAndIteratorIsDisposed()
    {
        var failures = 0;
        var disposed = false;
        IEnumerable<string> PartialListing()
        {
            try
            {
                yield return "album.flac";
                throw new IOException("Connection lost before album.cue was listed");
            }
            finally { disposed = true; }
        }

        SafeFileEnumerator.EnumerateSafely(PartialListing, () => failures++)
            .Should().Equal("album.flac");
        failures.Should().Be(1);
        disposed.Should().BeTrue();
    }

    [Fact]
    public void EnumerateSafely_CancellationIsNotMistakenForListingFailure()
    {
        var failures = 0;
        Action enumerate = () => SafeFileEnumerator.EnumerateSafely<string>(
            () => throw new OperationCanceledException(), () => failures++).ToList();

        enumerate.Should().Throw<OperationCanceledException>();
        failures.Should().Be(0);
    }

    [Theory]
    [InlineData(FileAttributes.ReparsePoint, true)]
    [InlineData(FileAttributes.Hidden | FileAttributes.System, true)]
    [InlineData(FileAttributes.Hidden, false)]
    [InlineData(FileAttributes.System, false)]
    [InlineData(FileAttributes.Directory, false)]
    public void IsExcludedAttributes_RejectsCycleAndOperatingSystemDirectories(
        FileAttributes attributes,
        bool expected)
    {
        SafeFileEnumerator.IsExcludedAttributes(attributes).Should().Be(expected);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
