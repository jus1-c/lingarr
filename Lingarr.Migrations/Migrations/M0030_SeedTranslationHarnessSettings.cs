using FluentMigrator;

namespace Lingarr.Migrations.Migrations;

[Migration(30)]
public class M0030_SeedTranslationHarnessSettings : Migration
{
    public override void Up()
    {
        Insert.IntoTable("settings").Row(new { key = "translation_harness_enabled", value = "false" });
        Insert.IntoTable("settings").Row(new { key = "translation_harness_humanize", value = "true" });
    }

    public override void Down()
    {
        Delete.FromTable("settings").Row(new { key = "translation_harness_enabled" });
        Delete.FromTable("settings").Row(new { key = "translation_harness_humanize" });
    }
}
