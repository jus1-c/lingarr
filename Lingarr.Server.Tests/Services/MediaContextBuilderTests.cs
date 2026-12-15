using System;
using System.Threading.Tasks;
using Lingarr.Core.Data;
using Lingarr.Core.Entities;
using Lingarr.Core.Enum;
using Lingarr.Server.Services;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Lingarr.Server.Tests.Services;

public class MediaContextBuilderTests
{
    private static LingarrDbContext CreateContext()
    {
        var options = new DbContextOptionsBuilder<LingarrDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        return new LingarrDbContext(options);
    }

    private static Show CreateShow() => new()
    {
        SonarrId = 1,
        Title = "The Melancholy of Haruhi Suzumiya",
        Path = "/tv/haruhi",
        DateAdded = DateTimeOffset.UtcNow,
        Overview = "A high school club investigates supernatural events.",
        OriginalLanguage = "Japanese"
    };

    private static Season CreateSeason(Show show) => new()
    {
        SeasonNumber = 1,
        Show = show
    };

    private static Episode CreateEpisode(Season season, int episodeNumber, string title, string? overview) => new()
    {
        SonarrId = episodeNumber,
        EpisodeNumber = episodeNumber,
        Title = title,
        Overview = overview,
        Season = season
    };

    [Fact]
    public async Task BuildContext_Episode_IncludesSeriesAndEpisodeContext()
    {
        await using var db = CreateContext();
        var show = CreateShow();
        var season = CreateSeason(show);
        var episode = CreateEpisode(season, 1, "The Adventures of Mikuru Asahina Episode 00",
            "Mikuru stars in a student film.");
        db.Shows.Add(show);
        db.Seasons.Add(season);
        db.Episodes.Add(episode);
        await db.SaveChangesAsync();

        var builder = new MediaContextBuilder(db);
        var context = await builder.BuildContext(episode.Id, MediaType.Episode, TestContext.Current.CancellationToken);

        Assert.Equal(
            "Series: The Melancholy of Haruhi Suzumiya\n" +
            "Series overview: A high school club investigates supernatural events.\n" +
            "Original language: Japanese\n" +
            "Episode: S01E01 - The Adventures of Mikuru Asahina Episode 00\n" +
            "Episode overview: Mikuru stars in a student film.",
            context);
    }

    [Fact]
    public async Task BuildContext_Episode_UsesOnlyTheRequestedEpisodeContext()
    {
        await using var db = CreateContext();
        var show = CreateShow();
        var season = CreateSeason(show);
        var episode1 = CreateEpisode(season, 1, "Ep One", "First episode overview");
        var episode2 = CreateEpisode(season, 2, "Ep Two", "Second episode overview");
        db.Shows.Add(show);
        db.Seasons.Add(season);
        db.Episodes.AddRange(episode1, episode2);
        await db.SaveChangesAsync();

        var builder = new MediaContextBuilder(db);
        var context = await builder.BuildContext(episode2.Id, MediaType.Episode, TestContext.Current.CancellationToken);

        Assert.Contains("Episode: S01E02 - Ep Two", context);
        Assert.Contains("Episode overview: Second episode overview", context);
        Assert.DoesNotContain("First episode overview", context);
    }

    [Fact]
    public async Task BuildContext_EpisodeWithoutOverview_StillIncludesSeriesContext()
    {
        await using var db = CreateContext();
        var show = CreateShow();
        var season = CreateSeason(show);
        var episode = CreateEpisode(season, 5, "Episode Five", null);
        db.Shows.Add(show);
        db.Seasons.Add(season);
        db.Episodes.Add(episode);
        await db.SaveChangesAsync();

        var builder = new MediaContextBuilder(db);
        var context = await builder.BuildContext(episode.Id, MediaType.Episode, TestContext.Current.CancellationToken);

        Assert.Equal(
            "Series: The Melancholy of Haruhi Suzumiya\n" +
            "Series overview: A high school club investigates supernatural events.\n" +
            "Original language: Japanese\n" +
            "Episode: S01E05 - Episode Five",
            context);
    }

    [Fact]
    public async Task BuildContext_Movie_IncludesMovieContext()
    {
        await using var db = CreateContext();
        var movie = new Movie
        {
            RadarrId = 10,
            Title = "The Disappearance of Haruhi Suzumiya",
            FileName = "movie.mkv",
            Path = "/movies/haruhi",
            DateAdded = DateTimeOffset.UtcNow,
            Overview = "Kyon wakes up in a world where Haruhi never existed.",
            OriginalLanguage = "Japanese"
        };
        db.Movies.Add(movie);
        await db.SaveChangesAsync();

        var builder = new MediaContextBuilder(db);
        var context = await builder.BuildContext(movie.Id, MediaType.Movie, TestContext.Current.CancellationToken);

        Assert.Equal(
            "Movie: The Disappearance of Haruhi Suzumiya\n" +
            "Overview: Kyon wakes up in a world where Haruhi never existed.\n" +
            "Original language: Japanese",
            context);
    }

    [Fact]
    public async Task BuildContext_Show_IncludesSeriesContext()
    {
        await using var db = CreateContext();
        var show = CreateShow();
        db.Shows.Add(show);
        await db.SaveChangesAsync();

        var builder = new MediaContextBuilder(db);
        var context = await builder.BuildContext(show.Id, MediaType.Show, TestContext.Current.CancellationToken);

        Assert.Equal(
            "Series: The Melancholy of Haruhi Suzumiya\n" +
            "Series overview: A high school club investigates supernatural events.\n" +
            "Original language: Japanese",
            context);
    }

    [Fact]
    public async Task BuildContext_NullMediaId_ReturnsNull()
    {
        await using var db = CreateContext();
        var builder = new MediaContextBuilder(db);

        var context = await builder.BuildContext(null, MediaType.Movie, TestContext.Current.CancellationToken);

        Assert.Null(context);
    }

    [Fact]
    public async Task BuildContext_MissingMedia_ReturnsNull()
    {
        await using var db = CreateContext();
        var builder = new MediaContextBuilder(db);

        var context = await builder.BuildContext(999, MediaType.Movie, TestContext.Current.CancellationToken);

        Assert.Null(context);
    }
}
