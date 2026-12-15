using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Lingarr.Contracts.Models;
using Lingarr.Core.Entities;
using Lingarr.Core.Enum;
using Lingarr.Server.Interfaces.Services;
using Lingarr.Server.Interfaces.Services.Translation;
using Lingarr.Server.Models;
using Lingarr.Server.Models.FileSystem;
using Lingarr.Server.Services.Translation;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Lingarr.Server.Tests.Services.Translation;

public class TranslationHarnessTests
{
    private static TranslationRequest NewRequest() => new()
    {
        Title = "The Melancholy of Haruhi Suzumiya",
        SourceLanguage = "ja",
        TargetLanguage = "vi",
        MediaType = MediaType.Episode,
        Status = TranslationStatus.InProgress
    };

    private static LanguagePair Pair() => new()
    {
        Source = "ja",
        Target = "vi",
        Tier = MatchTier.Exact
    };

    private static SubtitleItem Subtitle(int position, string line) => new()
    {
        Position = position,
        Lines = [line],
        PlaintextLines = [line]
    };

    private static List<SubtitleItem> Subtitles(int count) =>
        Enumerable.Range(1, count).Select(i => Subtitle(i, $"source {i}")).ToList();

    [Fact]
    public async Task TranslateSubtitles_AppliesReviewedEditsAndEmitsFinalLines()
    {
        var chat = new FakeChat((system, _) =>
        {
            if (system.Contains("translation glossary", StringComparison.OrdinalIgnoreCase))
            {
                return """{"terms":[{"term":"ハルヒ","rendering":"Haruhi","notes":"","needs_lookup":false}]}""";
            }

            if (system.Contains("reviewing a subtitle translation", StringComparison.OrdinalIgnoreCase))
            {
                return """{"edits":[{"position":2,"line":"Tạm biệt nhé."}]}""";
            }

            return """{"translations":[{"position":1,"line":"Xin chào."},{"position":2,"line":"Tạm biệt."}]}""";
        });
        var progress = new Mock<IProgressService>();
        progress.Setup(p => p.EmitLines(It.IsAny<TranslationRequest>(), It.IsAny<List<TranslatedLineData>>()))
            .Returns(Task.CompletedTask);
        progress.Setup(p => p.Emit(It.IsAny<TranslationRequest>(), It.IsAny<int>()))
            .Returns(Task.CompletedTask);
        var harness = new TranslationHarness(NullLogger.Instance);

        var result = await harness.TranslateSubtitles(
            [Subtitle(1, "こんにちは"), Subtitle(2, "さようなら")],
            NewRequest(),
            chat,
            "LocalAI",
            Pair(),
            stripSubtitleFormatting: false,
            preserveLineBreaks: false,
            mediaContext: "Series: The Melancholy of Haruhi Suzumiya",
            humanize: true,
            progress.Object,
            CancellationToken.None);

        Assert.Equal(["Xin chào."], result[0].TranslatedLines);
        Assert.Equal(["Tạm biệt nhé."], result[1].TranslatedLines);
        Assert.Contains(chat.Calls, call => call.System.Contains("Humanize pass"));
        progress.Verify(p => p.EmitLines(
            It.IsAny<TranslationRequest>(),
            It.Is<List<TranslatedLineData>>(lines =>
                lines.Count == 2 &&
                lines.Single(line => line.Position == 2).Target == "Tạm biệt nhé.")),
            Times.Once);
    }

    [Fact]
    public async Task TranslateSubtitles_UsesFiftyCueChunksAndNeighborContext()
    {
        var draftPayloads = new List<JsonDocument>();
        var chat = new FakeChat((system, user) =>
        {
            if (system.Contains("translation glossary", StringComparison.OrdinalIgnoreCase))
            {
                return """{"terms":[]}""";
            }

            if (system.Contains("reviewing a subtitle translation", StringComparison.OrdinalIgnoreCase))
            {
                return """{"edits":[]}""";
            }

            draftPayloads.Add(JsonDocument.Parse(user));
            using var doc = JsonDocument.Parse(user);
            var translations = doc.RootElement.GetProperty("lines").EnumerateArray()
                .Select(item => new
                {
                    position = item.GetProperty("position").GetInt32(),
                    line = "vi " + item.GetProperty("position").GetInt32()
                })
                .ToList();
            return JsonSerializer.Serialize(new { translations });
        });
        var harness = new TranslationHarness(NullLogger.Instance);

        var result = await harness.TranslateSubtitles(
            Subtitles(52),
            NewRequest(),
            chat,
            "LocalAI",
            Pair(),
            stripSubtitleFormatting: false,
            preserveLineBreaks: false,
            mediaContext: null,
            humanize: false,
            progressService: null,
            CancellationToken.None);

        Assert.Equal(2, draftPayloads.Count);
        Assert.Equal(50, draftPayloads[0].RootElement.GetProperty("lines").GetArrayLength());
        Assert.Equal(
            [51, 52],
            draftPayloads[0].RootElement.GetProperty("contextAfter").EnumerateArray()
                .Select(item => item.GetProperty("position").GetInt32()).ToArray());
        Assert.Equal(2, draftPayloads[1].RootElement.GetProperty("lines").GetArrayLength());
        Assert.Equal(
            [48, 49, 50],
            draftPayloads[1].RootElement.GetProperty("contextBefore").EnumerateArray()
                .Select(item => item.GetProperty("position").GetInt32()).ToArray());
        Assert.Equal("vi 52", result[51].TranslatedLines.Single());
    }

    [Fact]
    public async Task TranslateSubtitles_InvalidReviewEditsKeepDraft()
    {
        var chat = new FakeChat((system, _) =>
        {
            if (system.Contains("translation glossary", StringComparison.OrdinalIgnoreCase))
            {
                return """{"terms":[]}""";
            }

            if (system.Contains("reviewing a subtitle translation", StringComparison.OrdinalIgnoreCase))
            {
                return """{"edits":[{"position":999,"line":"Sai"}]}""";
            }

            return """{"translations":[{"position":1,"line":"Bản nháp"}]}""";
        });
        var harness = new TranslationHarness(NullLogger.Instance);

        var result = await harness.TranslateSubtitles(
            [Subtitle(1, "原文")],
            NewRequest(),
            chat,
            "LocalAI",
            Pair(),
            stripSubtitleFormatting: false,
            preserveLineBreaks: false,
            mediaContext: null,
            humanize: true,
            progressService: null,
            CancellationToken.None);

        Assert.Equal(["Bản nháp"], result[0].TranslatedLines);
    }

    [Fact]
    public async Task TranslateSubtitles_ReviewFailureKeepsDraft()
    {
        var chat = new FakeChat((system, _) =>
        {
            if (system.Contains("translation glossary", StringComparison.OrdinalIgnoreCase))
            {
                return """{"terms":[]}""";
            }

            if (system.Contains("reviewing a subtitle translation", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("review failed");
            }

            return """{"translations":[{"position":1,"line":"Bản nháp"}]}""";
        });
        var harness = new TranslationHarness(NullLogger.Instance);

        var result = await harness.TranslateSubtitles(
            [Subtitle(1, "原文")],
            NewRequest(),
            chat,
            "LocalAI",
            Pair(),
            stripSubtitleFormatting: false,
            preserveLineBreaks: false,
            mediaContext: null,
            humanize: true,
            progressService: null,
            CancellationToken.None);

        Assert.Equal(["Bản nháp"], result[0].TranslatedLines);
    }

    [Fact]
    public async Task TranslateSubtitles_HumanizeFlagControlsReviewPrompt()
    {
        var reviewSystems = new List<string>();
        var chat = new FakeChat((system, _) =>
        {
            if (system.Contains("translation glossary", StringComparison.OrdinalIgnoreCase))
            {
                return """{"terms":[]}""";
            }

            if (system.Contains("reviewing a subtitle translation", StringComparison.OrdinalIgnoreCase))
            {
                reviewSystems.Add(system);
                return """{"edits":[]}""";
            }

            return """{"translations":[{"position":1,"line":"Bản dịch"}]}""";
        });
        var harness = new TranslationHarness(NullLogger.Instance);

        foreach (var humanize in new[] { true, false })
        {
            await harness.TranslateSubtitles(
                [Subtitle(1, "原文")],
                NewRequest(),
                chat,
                "LocalAI",
                Pair(),
                stripSubtitleFormatting: false,
                preserveLineBreaks: false,
                mediaContext: null,
                humanize,
                progressService: null,
                CancellationToken.None);
        }

        Assert.Contains("Humanize pass", reviewSystems[0]);
        Assert.DoesNotContain("Humanize pass", reviewSystems[1]);
    }

    [Fact]
    public async Task TranslateSubtitles_LooksUpOnlyFlaggedTerms()
    {
        var lookup = new FakeLookup("Wikipedia snippet about Haruhi");
        var draftSystems = new List<string>();
        var chat = new FakeChat((system, _) =>
        {
            if (system.Contains("translation glossary", StringComparison.OrdinalIgnoreCase))
            {
                return """{"terms":[{"term":"ハルヒ","rendering":"Haruhi","notes":"","needs_lookup":true},{"term":"SOS団","rendering":"SOS Brigade","notes":"","needs_lookup":false}]}""";
            }

            if (system.Contains("reviewing a subtitle translation", StringComparison.OrdinalIgnoreCase))
            {
                return """{"edits":[]}""";
            }

            draftSystems.Add(system);
            return """{"translations":[{"position":1,"line":"Haruhi"}]}""";
        });
        var harness = new TranslationHarness(NullLogger.Instance, lookup);

        await harness.TranslateSubtitles(
            [Subtitle(1, "ハルヒ")],
            NewRequest(),
            chat,
            "LocalAI",
            Pair(),
            stripSubtitleFormatting: false,
            preserveLineBreaks: false,
            mediaContext: "Series: The Melancholy of Haruhi Suzumiya\nEpisode: S01E01",
            humanize: false,
            progressService: null,
            CancellationToken.None);

        Assert.Single(lookup.Queries);
        Assert.Equal("The Melancholy of Haruhi Suzumiya ハルヒ", lookup.Queries[0]);
        Assert.Contains("Wikipedia snippet about Haruhi", draftSystems.Single());
        Assert.Contains("SOS Brigade", draftSystems.Single());
    }

    [Fact]
    public async Task TranslateSubtitles_GlossaryFailureStillTranslates()
    {
        var chat = new FakeChat((system, _) =>
        {
            if (system.Contains("translation glossary", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("glossary failed");
            }

            if (system.Contains("reviewing a subtitle translation", StringComparison.OrdinalIgnoreCase))
            {
                return """{"edits":[]}""";
            }

            return """{"translations":[{"position":1,"line":"Bản dịch"}]}""";
        });
        var harness = new TranslationHarness(NullLogger.Instance);

        var result = await harness.TranslateSubtitles(
            [Subtitle(1, "原文")],
            NewRequest(),
            chat,
            "LocalAI",
            Pair(),
            stripSubtitleFormatting: false,
            preserveLineBreaks: false,
            mediaContext: null,
            humanize: true,
            progressService: null,
            CancellationToken.None);

        Assert.Equal(["Bản dịch"], result[0].TranslatedLines);
    }

    private sealed class FakeChat(Func<string, string, string> responder) : IChatCompletionService
    {
        public List<(string System, string User)> Calls { get; } = [];

        public Task<string> CompleteAsync(
            string systemPrompt,
            string userPrompt,
            string sourceLanguage,
            string targetLanguage,
            CancellationToken cancellationToken)
        {
            Calls.Add((systemPrompt, userPrompt));
            return Task.FromResult(responder(systemPrompt, userPrompt));
        }
    }

    private sealed class FakeLookup(string result) : ITermLookupService
    {
        public List<string> Queries { get; } = [];

        public Task<string?> LookupAsync(string query, CancellationToken cancellationToken)
        {
            Queries.Add(query);
            return Task.FromResult<string?>(result);
        }
    }
}
