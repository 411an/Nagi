using FluentAssertions;
using System.Data.Common;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Nagi.Core.Data;
using Nagi.Core.Models;
using Nagi.Core.Services.Abstractions;
using Nagi.Core.Services.Implementations;
using Nagi.Core.Tests.Utils;
using Nagi.Core.Helpers;
using Nagi.Core.Http.Pipelines;
using NSubstitute;
using Xunit;

namespace Nagi.Core.Tests;

public sealed class LibraryExistingSongIdsTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly QueryInterceptor _interceptor = new();
    private readonly TestDbContextFactory _dbFactory;
    private readonly ProviderPipelineProvider _pipelines = TestProviderPipeline.Build(ServiceProviderIds.ImageDownload);
    private readonly LibraryService _libraryService;

    public LibraryExistingSongIdsTests()
    {
        _connection.Open();
        var options = new DbContextOptionsBuilder<MusicDbContext>()
            .UseSqlite(_connection)
            .AddInterceptors(_interceptor)
            .Options;
        _dbFactory = new TestDbContextFactory(options);
        using (var context = _dbFactory.CreateDbContext()) context.Database.EnsureCreated();
        _interceptor.Clear();
        _libraryService = new LibraryService(
            _dbFactory,
            Substitute.For<IFileSystemService>(),
            Substitute.For<IMetadataService>(),
            Substitute.For<IMusicBrainzService>(),
            Substitute.For<IHttpClientFactory>(),
            Substitute.For<IServiceScopeFactory>(),
            Substitute.For<IPathConfiguration>(),
            Substitute.For<ISettingsService>(),
            Substitute.For<IReplayGainService>(),
            Substitute.For<IImageProcessor>(),
            _pipelines,
            Substitute.For<ILogger<LibraryService>>());
    }

    public void Dispose()
    {
        _libraryService.Dispose();
        _pipelines.DisposeAsync().AsTask().GetAwaiter().GetResult();
        _connection.Dispose();
    }

    [Fact]
    public async Task GetExistingSongIdsAsync_LargeInput_ReturnsDistinctExistingIdsWithoutMaterializingSongs()
    {
        var cueIds = new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() };
        var existingIds = Enumerable.Range(0, 5001).Select(_ => Guid.NewGuid()).Concat(cueIds).ToList();

        await using (var context = _dbFactory.CreateDbContext())
        {
            var folder = new Folder { Id = Guid.NewGuid(), Path = "music", Name = "Music" };
            context.Folders.Add(folder);
            context.Songs.AddRange(existingIds.Select((id, index) => new Song
            {
                Id = id,
                FolderId = folder.Id,
                FilePath = index >= 5001 ? "album.flac" : $"song-{index}.mp3",
                CueTrackNumber = index >= 5001 ? index - 5000 : 0,
                Title = $"Song {index}"
            }));
            await context.SaveChangesAsync();
        }
        _interceptor.Clear();

        var missingId = Guid.NewGuid();
        var input = existingIds.Concat([missingId, Guid.Empty, existingIds[0], cueIds[1]]);

        var result = await _libraryService.GetExistingSongIdsAsync(input);

        result.Should().BeEquivalentTo(existingIds);
        var selectCommands = _interceptor.Commands.Where(c => c.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase)).ToList();
        selectCommands.Should().ContainSingle();
        selectCommands[0].Should().NotContainEquivalentOf("JOIN");
        selectCommands[0].Should().MatchRegex("""(?is)^\s*SELECT\s+"s"\."Id"\s+FROM""");
        selectCommands[0].Should().Contain("json_each");
        _interceptor.ParameterCounts.Should().ContainSingle().Which.Should().Be(1);
    }

    [Fact]
    public async Task GetExistingSongIdsAsync_EmptyOrNullInput_ReturnsEmpty()
    {
        (await _libraryService.GetExistingSongIdsAsync([])).Should().BeEmpty();
        (await _libraryService.GetExistingSongIdsAsync(null!)).Should().BeEmpty();
        _interceptor.Commands.Should().BeEmpty();
    }

    private sealed class TestDbContextFactory(DbContextOptions<MusicDbContext> options) : IDbContextFactory<MusicDbContext>
    {
        public MusicDbContext CreateDbContext() => new(options);
    }

    private sealed class QueryInterceptor : DbCommandInterceptor
    {
        public List<string> Commands { get; } = [];
        public List<int> ParameterCounts { get; } = [];
        public void Clear() { Commands.Clear(); ParameterCounts.Clear(); }

        public override InterceptionResult<DbDataReader> ReaderExecuting(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
        {
            Record(command);
            return base.ReaderExecuting(command, eventData, result);
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Record(command);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }

        private void Record(DbCommand command)
        {
            Commands.Add(command.CommandText);
            ParameterCounts.Add(command.Parameters.Count);
        }
    }
}
