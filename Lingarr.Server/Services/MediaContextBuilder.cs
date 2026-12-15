using Lingarr.Core.Data;
using Lingarr.Core.Enum;
using Lingarr.Server.Interfaces.Services;
using Microsoft.EntityFrameworkCore;

namespace Lingarr.Server.Services;

public class MediaContextBuilder : IMediaContextBuilder
{
    private readonly LingarrDbContext _dbContext;

    public MediaContextBuilder(LingarrDbContext dbContext)
    {
        _dbContext = dbContext;
    }

    /// <inheritdoc />
    public async Task<string?> BuildContext(int? mediaId, MediaType mediaType, CancellationToken cancellationToken = default)
    {
        if (!mediaId.HasValue)
        {
            return null;
        }

        var lines = new List<string>();
        switch (mediaType)
        {
            case MediaType.Movie:
                var movie = await _dbContext.Movies
                    .AsNoTracking()
                    .FirstOrDefaultAsync(m => m.Id == mediaId.Value, cancellationToken);
                if (movie == null)
                {
                    return null;
                }

                Add(lines, "Movie", movie.Title);
                Add(lines, "Overview", movie.Overview);
                Add(lines, "Original language", movie.OriginalLanguage);
                break;

            case MediaType.Show:
                var show = await _dbContext.Shows
                    .AsNoTracking()
                    .Where(s => s.Id == mediaId.Value)
                    .Select(s => new { s.Title, s.Overview, s.OriginalLanguage })
                    .FirstOrDefaultAsync(cancellationToken);
                if (show == null)
                {
                    return null;
                }

                Add(lines, "Series", show.Title);
                Add(lines, "Series overview", show.Overview);
                Add(lines, "Original language", show.OriginalLanguage);
                break;

            case MediaType.Episode:
                var episode = await _dbContext.Episodes
                    .AsNoTracking()
                    .Where(e => e.Id == mediaId.Value)
                    .Select(e => new
                    {
                        e.Title,
                        e.EpisodeNumber,
                        e.Overview,
                        SeasonNumber = e.Season.SeasonNumber,
                        SeriesTitle = e.Season.Show.Title,
                        SeriesOverview = e.Season.Show.Overview,
                        SeriesOriginalLanguage = e.Season.Show.OriginalLanguage
                    })
                    .FirstOrDefaultAsync(cancellationToken);
                if (episode == null)
                {
                    return null;
                }

                Add(lines, "Series", episode.SeriesTitle);
                Add(lines, "Series overview", episode.SeriesOverview);
                Add(lines, "Original language", episode.SeriesOriginalLanguage);
                Add(lines, "Episode",
                    $"S{episode.SeasonNumber:D2}E{episode.EpisodeNumber:D2} - {episode.Title}");
                Add(lines, "Episode overview", episode.Overview);
                break;

            default:
                return null;
        }

        return lines.Count == 0 ? null : string.Join("\n", lines);
    }

    private static void Add(List<string> lines, string label, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            lines.Add($"{label}: {value.Trim()}");
        }
    }
}
