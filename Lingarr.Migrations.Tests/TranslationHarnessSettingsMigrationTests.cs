using FluentMigrator.Runner;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lingarr.Migrations.Tests;

[Trait("Category", "Integration")]
public class TranslationHarnessSettingsMigrationTests : IDisposable
{
    private readonly List<string> _files = [];

    [Fact]
    public void Sqlite_SeedsTranslationHarnessSettings()
    {
        var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid()}.db");
        _files.Add(path);
        var connectionString = $"Data Source={path}";

        var services = new ServiceCollection();
        services.AddFluentMigrator(connectionString, "sqlite");
        using (var scope = services.BuildServiceProvider().CreateScope())
        {
            scope.ServiceProvider.GetRequiredService<IMigrationRunner>().MigrateUp();
        }

        using var connection = new SqliteConnection(connectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT key || '=' || value FROM settings WHERE key IN " +
            "('translation_harness_enabled', 'translation_harness_humanize') ORDER BY key";
        var values = new List<string>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            values.Add(reader.GetString(0));
        }

        Assert.Equal(
            ["translation_harness_enabled=false", "translation_harness_humanize=true"],
            values);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        foreach (var file in _files.Where(File.Exists))
        {
            try
            {
                File.Delete(file);
            }
            catch (IOException)
            {
            }
        }
    }
}
