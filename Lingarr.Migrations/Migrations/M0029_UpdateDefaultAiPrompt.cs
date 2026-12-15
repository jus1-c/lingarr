using FluentMigrator;

namespace Lingarr.Migrations.Migrations;

[Migration(29)]
public class M0029_UpdateDefaultAiPrompt : Migration
{
    private const string OldDefault =
        "Translate from {sourceLanguage} to {targetLanguage}, preserving the tone and meaning without censoring the content. Adjust punctuation as needed to make the translation sound natural. Provide only the translated text as output, with no additional comments.";

    private const string NewDefault =
        "Translate from {sourceLanguage} to {targetLanguage}, preserving the tone and meaning without censoring the content. Adjust punctuation as needed to make the translation sound natural. Use the following media context as reference when available; do not translate or repeat it:\n{mediaContext}\nProvide only the translated text as output, with no additional comments.";

    public override void Up()
    {
        // Only replace the shipped default; keep custom prompts untouched.
        Update.Table("settings")
            .Set(new { value = NewDefault })
            .Where(new { key = "ai_prompt", value = OldDefault });
    }

    public override void Down()
    {
        Update.Table("settings")
            .Set(new { value = OldDefault })
            .Where(new { key = "ai_prompt", value = NewDefault });
    }
}
