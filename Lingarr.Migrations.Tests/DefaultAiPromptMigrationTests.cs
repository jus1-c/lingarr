using FluentMigrator.Runner;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lingarr.Migrations.Tests;

[Trait("Category", "Integration")]
public class DefaultAiPromptMigrationTests : IDisposable
{
    private const string OldDefault =
        "Translate from {sourceLanguage} to {targetLanguage}, preserving the tone and meaning without censoring the content. Adjust punctuation as needed to make the translation sound natural. Provide only the translated text as output, with no additional comments.";

    private readonly List<string> _files = [];

    [Fact]
    public void Sqlite_NewInstallDefaultPromptUsesMediaContext()
    {
        var connectionString = CreateSqliteDatabase();

        Migrate(connectionString, upVersion: null, downVersion: null);

        Assert.Contains("{mediaContext}", ReadAiPrompt(connectionString));
    }

    [Fact]
    public void Sqlite_DefaultPromptUpgradeReplacesOldDefault()
    {
        var connectionString = CreateSqliteDatabase();

        Migrate(connectionString, upVersion: 28, downVersion: null);
        Assert.Equal(OldDefault, ReadAiPrompt(connectionString));

        Migrate(connectionString, upVersion: null, downVersion: null);

        var updated = ReadAiPrompt(connectionString);
        Assert.Contains("{mediaContext}", updated);
        Assert.NotEqual(OldDefault, updated);
    }

    [Fact]
    public void Sqlite_DefaultPromptUpgradeKeepsCustomPrompt()
    {
        var connectionString = CreateSqliteDatabase();

        Migrate(connectionString, upVersion: 28, downVersion: null);
        Execute(connectionString,
            "UPDATE settings SET \"value\" = 'My custom prompt' WHERE \"key\" = 'ai_prompt'");

        Migrate(connectionString, upVersion: null, downVersion: null);

        Assert.Equal("My custom prompt", ReadAiPrompt(connectionString));
    }

    [Fact]
    public void Sqlite_DefaultPromptRollbackRestoresOldDefault()
    {
        var connectionString = CreateSqliteDatabase();

        Migrate(connectionString, upVersion: null, downVersion: null);
        Migrate(connectionString, upVersion: null, downVersion: 28);

        Assert.Equal(OldDefault, ReadAiPrompt(connectionString));
    }

    private string CreateSqliteDatabase()
    {
        var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid()}.db");
        _files.Add(path);
        return $"Data Source={path}";
    }

    private static void Migrate(string connectionString, long? upVersion, long? downVersion)
    {
        var services = new ServiceCollection();
        services.AddFluentMigrator(connectionString, "sqlite");
        using var scope = services.BuildServiceProvider().CreateScope();
        var runner = scope.ServiceProvider.GetRequiredService<IMigrationRunner>();

        if (downVersion.HasValue)
        {
            runner.MigrateDown(downVersion.Value);
        }
        else if (upVersion.HasValue)
        {
            runner.MigrateUp(upVersion.Value);
        }
        else
        {
            runner.MigrateUp();
        }
    }

    private static string ReadAiPrompt(string connectionString)
    {
        using var connection = new SqliteConnection(connectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT \"value\" FROM settings WHERE \"key\" = 'ai_prompt'";
        return (string)command.ExecuteScalar()!;
    }

    private static void Execute(string connectionString, string sql)
    {
        using var connection = new SqliteConnection(connectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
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
