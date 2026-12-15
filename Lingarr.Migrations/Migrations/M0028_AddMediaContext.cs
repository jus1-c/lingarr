using FluentMigrator;

namespace Lingarr.Migrations.Migrations;

[Migration(28)]
public class M0028_AddMediaContext : Migration
{
    public override void Up()
    {
        Alter.Table("shows")
            .AddColumn("overview").AsCustom("TEXT").Nullable()
            .AddColumn("original_language").AsCustom("TEXT").Nullable();

        Alter.Table("episodes")
            .AddColumn("overview").AsCustom("TEXT").Nullable();

        Alter.Table("movies")
            .AddColumn("overview").AsCustom("TEXT").Nullable()
            .AddColumn("original_language").AsCustom("TEXT").Nullable();
    }

    public override void Down()
    {
        if (Schema.Table("movies").Column("original_language").Exists())
        {
            Delete.Column("original_language").FromTable("movies");
        }

        if (Schema.Table("movies").Column("overview").Exists())
        {
            Delete.Column("overview").FromTable("movies");
        }

        if (Schema.Table("episodes").Column("overview").Exists())
        {
            Delete.Column("overview").FromTable("episodes");
        }

        if (Schema.Table("shows").Column("original_language").Exists())
        {
            Delete.Column("original_language").FromTable("shows");
        }

        if (Schema.Table("shows").Column("overview").Exists())
        {
            Delete.Column("overview").FromTable("shows");
        }
    }
}
