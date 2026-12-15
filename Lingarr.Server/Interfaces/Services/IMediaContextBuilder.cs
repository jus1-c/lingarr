using Lingarr.Core.Enum;

namespace Lingarr.Server.Interfaces.Services;

/// <summary>
/// Builds a plain-text description of the movie or series/episode being translated,
/// using metadata synced from Radarr or Sonarr.
/// </summary>
public interface IMediaContextBuilder
{
    /// <summary>
    /// Returns the stored metadata context for the media, or null when none is available.
    /// </summary>
    Task<string?> BuildContext(int? mediaId, MediaType mediaType, CancellationToken cancellationToken = default);
}
