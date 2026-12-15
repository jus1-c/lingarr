namespace Lingarr.Server.Interfaces.Services;

/// <summary>
/// Looks up a short reference snippet for a subtitle term, usually a title and a name.
/// </summary>
public interface ITermLookupService
{
    Task<string?> LookupAsync(string query, CancellationToken cancellationToken);
}
