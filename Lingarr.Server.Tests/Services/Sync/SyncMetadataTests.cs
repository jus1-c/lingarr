using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading.Tasks;
using Lingarr.Core.Data;
using Lingarr.Core.Entities;
using Lingarr.Server.Interfaces.Services.Integration;
using Lingarr.Server.Interfaces.Services.Sync;
using Lingarr.Server.Models.Integrations;
using Lingarr.Server.Services;
using Lingarr.Server.Services.Sync;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Lingarr.Server.Tests.Services.Sync;

public class SyncMetadataTests
{
    private static LingarrDbContext CreateContext()
    {
        var options = new DbContextOptionsBuilder<LingarrDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        return new LingarrDbContext(options);
    }

    private static SonarrShow NewSonarrShow() => new()
    {
        Id = 7,
        Title = "The Melancholy of Haruhi Suzumiya",
        Path = "/tv/haruhi",
        Added = "2025-01-02T03:04:05Z",
        SeasonFolder = true,
        Overview = "A high school club investigates supernatural events.",
        OriginalLanguage = new IntegrationLanguage { Name = "Japanese" }
    };

    private static SonarrEpisode NewSonarrEpisode() => new()
    {
        Id = 77,
        EpisodeNumber = 3,
        SeasonNumber = 1,
        Title = "Episode Three",
        HasFile = true,
        Monitored = true,
        Overview = "Episode three overview."
    };

    private static RadarrMovie NewRadarrMovie() => new()
    {
        Id = 9,
        Title = "The Disappearance of Haruhi Suzumiya",
        Path = "/movies/haruhi",
        RootFolderPath = "/movies",
        Added = "2025-01-02T03:04:05Z",
        HasFile = true,
        MovieFile = new RadarrMovieFile { Path = "/movies/haruhi/movie.mkv" },
        Overview = "Kyon wakes up in a world where Haruhi never existed.",
        OriginalLanguage = new IntegrationLanguage { Name = "Japanese" }
    };

    [Fact]
    public async Task ShowSync_CopiesOverviewAndOriginalLanguage()
    {
        await using var db = CreateContext();
        var sync = new ShowSync(db, new Mock<IImageSync>().Object);

        var entity = await sync.SyncShow(NewSonarrShow());

        Assert.Equal("A high school club investigates supernatural events.", entity.Overview);
        Assert.Equal("Japanese", entity.OriginalLanguage);
    }

    [Fact]
    public async Task ShowSync_UpdatesExistingOverviewAndOriginalLanguage()
    {
        await using var db = CreateContext();
        var sync = new ShowSync(db, new Mock<IImageSync>().Object);
        await sync.SyncShow(NewSonarrShow());
        await db.SaveChangesAsync();

        var changed = NewSonarrShow();
        changed.Overview = "Updated overview";
        changed.OriginalLanguage = new IntegrationLanguage { Name = "English" };
        var entity = await sync.SyncShow(changed);

        Assert.Equal("Updated overview", entity.Overview);
        Assert.Equal("English", entity.OriginalLanguage);
    }

    [Fact]
    public async Task EpisodeSync_CopiesOverview()
    {
        await using var db = CreateContext();
        var showEntity = new Show
        {
            SonarrId = 7,
            Title = "Show",
            Path = "/tv/show",
            DateAdded = DateTimeOffset.UtcNow
        };
        var season = new Season { SeasonNumber = 1, Show = showEntity };
        db.Shows.Add(showEntity);
        db.Seasons.Add(season);
        await db.SaveChangesAsync();

        var sonarrMock = new Mock<ISonarrService>();
        sonarrMock.Setup(s => s.GetEpisodes(7, 1))
            .ReturnsAsync(new List<SonarrEpisode> { NewSonarrEpisode() });
        sonarrMock.Setup(s => s.GetEpisodePath(77))
            .ReturnsAsync(new SonarrEpisodePath
            {
                EpisodeFile = new SonarrEpisodeFile { Path = "/tv/show/S01E03.mkv" }
            });

        var sync = new EpisodeSync(sonarrMock.Object, new PathConversionService(db));
        await sync.SyncEpisodes(NewSonarrShow(), season);
        await db.SaveChangesAsync();

        var episode = await db.Episodes.SingleAsync(e => e.SonarrId == 77);
        Assert.Equal("Episode three overview.", episode.Overview);
    }

    [Fact]
    public async Task EpisodeSync_UpdatesExistingOverview()
    {
        await using var db = CreateContext();
        var showEntity = new Show
        {
            SonarrId = 7,
            Title = "Show",
            Path = "/tv/show",
            DateAdded = DateTimeOffset.UtcNow
        };
        var season = new Season { SeasonNumber = 1, Show = showEntity };
        db.Shows.Add(showEntity);
        db.Seasons.Add(season);
        await db.SaveChangesAsync();

        var episode = NewSonarrEpisode();
        var sonarrMock = new Mock<ISonarrService>();
        sonarrMock.Setup(s => s.GetEpisodes(7, 1))
            .ReturnsAsync(new List<SonarrEpisode> { episode });
        sonarrMock.Setup(s => s.GetEpisodePath(77))
            .ReturnsAsync(new SonarrEpisodePath
            {
                EpisodeFile = new SonarrEpisodeFile { Path = "/tv/show/S01E03.mkv" }
            });
        var sync = new EpisodeSync(sonarrMock.Object, new PathConversionService(db));
        await sync.SyncEpisodes(NewSonarrShow(), season);
        await db.SaveChangesAsync();

        episode.Overview = "Updated episode overview.";
        await sync.SyncEpisodes(NewSonarrShow(), season);
        await db.SaveChangesAsync();

        var updated = await db.Episodes.SingleAsync(e => e.SonarrId == 77);
        Assert.Equal("Updated episode overview.", updated.Overview);
    }

    [Fact]
    public async Task MovieSync_CopiesOverviewAndOriginalLanguage()
    {
        await using var db = CreateContext();
        var sync = new MovieSync(
            db,
            new PathConversionService(db),
            NullLogger<MovieSync>.Instance,
            new Mock<IImageSync>().Object);

        var entity = await sync.SyncMovie(NewRadarrMovie());

        Assert.NotNull(entity);
        Assert.Equal("Kyon wakes up in a world where Haruhi never existed.", entity!.Overview);
        Assert.Equal("Japanese", entity.OriginalLanguage);
    }

    [Fact]
    public async Task MovieSync_UpdatesExistingOverviewAndOriginalLanguage()
    {
        await using var db = CreateContext();
        var sync = new MovieSync(
            db,
            new PathConversionService(db),
            NullLogger<MovieSync>.Instance,
            new Mock<IImageSync>().Object);
        await sync.SyncMovie(NewRadarrMovie());
        await db.SaveChangesAsync();

        var changed = NewRadarrMovie();
        changed.Overview = "Updated movie overview";
        changed.OriginalLanguage = new IntegrationLanguage { Name = "English" };
        var entity = await sync.SyncMovie(changed);

        Assert.NotNull(entity);
        Assert.Equal("Updated movie overview", entity!.Overview);
        Assert.Equal("English", entity.OriginalLanguage);
    }

    [Fact]
    public void JsonModels_MapMediaContextFields()
    {
        var show = JsonSerializer.Deserialize<SonarrShow>(
            "{\"id\":1,\"title\":\"Show\",\"path\":\"/tv/show\",\"added\":\"2025-01-01T00:00:00Z\",\"seasonFolder\":true,\"overview\":\"Series overview\",\"originalLanguage\":{\"id\":1,\"name\":\"Japanese\"}}");
        var episode = JsonSerializer.Deserialize<SonarrEpisode>(
            "{\"id\":2,\"episodeNumber\":1,\"title\":\"Episode\",\"seasonNumber\":1,\"hasFile\":true,\"overview\":\"Episode overview\"}");
        var movie = JsonSerializer.Deserialize<RadarrMovie>(
            "{\"id\":3,\"title\":\"Movie\",\"path\":\"/movies/movie\",\"rootFolderPath\":\"/movies\",\"added\":\"2025-01-01T00:00:00Z\",\"hasFile\":true,\"overview\":\"Movie overview\",\"originalLanguage\":{\"id\":1,\"name\":\"Japanese\"}}");

        Assert.Equal("Series overview", show!.Overview);
        Assert.Equal("Japanese", show.OriginalLanguage!.Name);
        Assert.Equal("Episode overview", episode!.Overview);
        Assert.Equal("Movie overview", movie!.Overview);
        Assert.Equal("Japanese", movie.OriginalLanguage!.Name);
    }
}
