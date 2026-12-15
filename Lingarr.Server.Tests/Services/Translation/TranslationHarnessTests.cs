using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Lingarr.Contracts.Models;
using Lingarr.Core.Entities;
using Lingarr.Core.Enum;
using Lingarr.Server.Exceptions;
using Lingarr.Server.Interfaces.Services;
using Lingarr.Server.Interfaces.Services.Translation;
using Lingarr.Server.Models;
using Lingarr.Server.Models.FileSystem;
using Lingarr.Server.Models.RequestTemplates;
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
    public async Task TranslateSubtitles_SharesOneSessionAcrossChunksAndEmitsFinalLinesOnce()
    {
        var chat = new FakeChat(StandardResponder);
        var progress = NewProgress();
        var harness = new TranslationHarness(NullLogger.Instance);

        var result = await harness.TranslateSubtitles(
            Subtitles(52),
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

        var drafts = chat.Calls
            .Where(call => LastTask(call) == "translate_chunk")
            .ToList();
        Assert.Equal(2, drafts.Count);
        Assert.True(drafts[1].Count > drafts[0].Count);
        Assert.Contains(
            drafts[1],
            message => message.Role == "assistant" && message.Content.Contains("\"translations\""));
        Assert.Equal("vi 52", result[51].TranslatedLines.Single());
        progress.Verify(p => p.EmitLines(
            It.IsAny<TranslationRequest>(),
            It.Is<List<TranslatedLineData>>(lines => lines.Count == 52)), Times.Once);
    }

    [Fact]
    public async Task TranslateSubtitles_FinalReviewCanFixEarlierChunk()
    {
        var chat = new FakeChat((messages, _) =>
        {
            var task = LastTask(messages);
            if (task == "final_review")
            {
                return """{"edits":[{"position":1,"line":"Sửa cuối"}]}""";
            }

            return StandardResponder(messages);
        });
        var progress = NewProgress();
        var harness = new TranslationHarness(NullLogger.Instance);

        var result = await harness.TranslateSubtitles(
            [Subtitle(1, "一"), Subtitle(2, "二")],
            NewRequest(),
            chat,
            "LocalAI",
            Pair(),
            stripSubtitleFormatting: false,
            preserveLineBreaks: false,
            mediaContext: null,
            humanize: true,
            progress.Object,
            CancellationToken.None);

        Assert.Equal(["Sửa cuối"], result[0].TranslatedLines);
        progress.Verify(p => p.EmitLines(
            It.IsAny<TranslationRequest>(),
            It.Is<List<TranslatedLineData>>(lines =>
                lines.Single(line => line.Position == 1).Target == "Sửa cuối")), Times.Once);
    }

    [Fact]
    public async Task TranslateSubtitles_TruncatedDraftHalvesChunkAndRetries()
    {
        var draftSizes = new List<int>();
        var truncated = false;
        var chat = new FakeChat((messages, _) =>
        {
            if (LastTask(messages) != "translate_chunk")
            {
                return StandardResponder(messages);
            }

            var document = ParseLastTask(messages);
            var cues = document.RootElement.GetProperty("cues").EnumerateArray().ToList();
            draftSizes.Add(cues.Count);
            if (!truncated)
            {
                truncated = true;
                throw new TranslationOutputTruncatedException("output cut");
            }

            var translations = cues.Select(cue => new
            {
                position = cue.GetProperty("position").GetInt32(),
                line = "vi " + cue.GetProperty("position").GetInt32()
            }).ToList();
            return JsonSerializer.Serialize(new { translations });
        });
        var harness = new TranslationHarness(NullLogger.Instance);

        var result = await harness.TranslateSubtitles(
            Subtitles(4),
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

        Assert.Equal(4, draftSizes[0]);
        Assert.True(draftSizes[1] <= 2);
        Assert.All(result, subtitle => Assert.StartsWith("vi ", subtitle.TranslatedLines.Single()));
    }

    [Fact]
    public async Task TranslateSubtitles_ContextErrorCompactsSessionAndKeepsCompletedTranslations()
    {
        var failedOnce = false;
        var compactedDraftContents = new List<string>();
        var chat = new FakeChat((messages, _) =>
        {
            if (LastTask(messages) == "translate_chunk")
            {
                var document = ParseLastTask(messages);
                var positions = document.RootElement.GetProperty("positions")
                    .EnumerateArray().Select(item => item.GetInt32()).ToList();
                if (positions.Contains(51) && !failedOnce)
                {
                    failedOnce = true;
                    throw new TranslationContextException("context too long");
                }

                if (messages.Any(message => message.Content.Contains("CONTEXT COMPACTED")))
                {
                    compactedDraftContents.Add(string.Join("\n", messages.Select(message => message.Content)));
                }
            }

            return StandardResponder(messages);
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

        Assert.NotEmpty(compactedDraftContents);
        Assert.Contains("vi 1", compactedDraftContents[0]);
        Assert.Equal("vi 52", result[51].TranslatedLines.Single());
    }

    [Fact]
    public async Task TranslateSubtitles_InvalidReviewEditsKeepDraftAndContinue()
    {
        var chat = new FakeChat((messages, _) => LastTask(messages) == "review_chunk"
            ? """{"edits":[{"position":999,"line":"Sai"}]}"""
            : StandardResponder(messages));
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

        Assert.Equal(["vi 1"], result[0].TranslatedLines);
    }

    [Fact]
    public async Task TranslateSubtitles_ReviewFailureKeepsDraft()
    {
        var chat = new FakeChat((messages, _) =>
        {
            if (LastTask(messages) == "review_chunk")
            {
                throw new InvalidOperationException("review failed");
            }

            return StandardResponder(messages);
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

        Assert.Equal(["vi 1"], result[0].TranslatedLines);
    }

    [Fact]
    public async Task TranslateSubtitles_HumanizeFlagControlsReviewPrompt()
    {
        var reviewContents = new List<string>();
        var chat = new FakeChat((messages, _) =>
        {
            if (LastTask(messages) == "review_chunk")
            {
                reviewContents.Add(messages.Last().Content);
            }

            return StandardResponder(messages);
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

        Assert.Equal(2, reviewContents.Count);
        Assert.Contains("Humanize pass", reviewContents[0]);
        Assert.DoesNotContain("Humanize pass", reviewContents[1]);
    }

    [Fact]
    public async Task TranslateSubtitles_LooksUpOnlyFlaggedTerms()
    {
        var lookup = new FakeLookup("Wikipedia snippet about Haruhi");
        var chat = new FakeChat((messages, _) =>
        {
            if (LastTask(messages) == "build_glossary")
            {
                return """{"terms":[{"term":"ハルヒ","rendering":"Haruhi","notes":"","needs_lookup":true},{"term":"SOS団","rendering":"SOS Brigade","notes":"","needs_lookup":false}]}""";
            }

            return StandardResponder(messages);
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
        Assert.Contains(chat.Calls.SelectMany(call => call),
            message => message.Content.Contains("Wikipedia snippet about Haruhi"));
        Assert.Contains(chat.Calls.SelectMany(call => call),
            message => message.Content.Contains("SOS Brigade"));
    }

    [Fact]
    public async Task TranslateSubtitles_LooksUpEveryFlaggedTermWithoutCap()
    {
        var terms = Enumerable.Range(1, 35)
            .Select(index => new
            {
                term = $"term{index}",
                rendering = $"term{index}",
                notes = "",
                needs_lookup = true
            })
            .ToList();
        var lookup = new FakeLookup("snippet");
        var chat = new FakeChat((messages, _) => LastTask(messages) == "build_glossary"
            ? JsonSerializer.Serialize(new { terms })
            : StandardResponder(messages));
        var harness = new TranslationHarness(NullLogger.Instance, lookup);

        await harness.TranslateSubtitles(
            [Subtitle(1, "原文")],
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

        Assert.Equal(35, lookup.Queries.Count);
        Assert.Contains("term35", string.Join("\n", lookup.Queries));
    }

    [Fact]
    public async Task TranslateSubtitles_LooksUpDuplicateTermOnce()
    {
        const string glossary =
            """{"terms":[{"term":"ハルヒ","rendering":"Haruhi","notes":"","needs_lookup":true},{"term":"ハルヒ","rendering":"Haruhi","notes":"","needs_lookup":true}]}""";
        var lookup = new FakeLookup("snippet");
        var chat = new FakeChat((messages, _) => LastTask(messages) == "build_glossary"
            ? glossary
            : StandardResponder(messages));
        var harness = new TranslationHarness(NullLogger.Instance, lookup);

        await harness.TranslateSubtitles(
            [Subtitle(1, "原文")],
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

        Assert.Single(lookup.Queries);
    }

    [Fact]
    public async Task TranslateSubtitles_GlossaryFailureStillTranslates()
    {
        var chat = new FakeChat((messages, _) =>
        {
            if (LastTask(messages) == "build_glossary")
            {
                throw new InvalidOperationException("glossary failed");
            }

            return StandardResponder(messages);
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

        Assert.Equal(["vi 1"], result[0].TranslatedLines);
    }

    [Fact]
    public async Task TranslateSubtitles_FailureBeforeCompletionDoesNotEmitDraftLines()
    {
        var chat = new FakeChat((messages, _) =>
        {
            if (LastTask(messages) == "translate_chunk")
            {
                throw new TranslationOutputTruncatedException("always cut");
            }

            return StandardResponder(messages);
        });
        var progress = NewProgress();
        var harness = new TranslationHarness(NullLogger.Instance);

        await Assert.ThrowsAnyAsync<Exception>(() => harness.TranslateSubtitles(
            [Subtitle(1, "原文")],
            NewRequest(),
            chat,
            "LocalAI",
            Pair(),
            stripSubtitleFormatting: false,
            preserveLineBreaks: false,
            mediaContext: null,
            humanize: true,
            progress.Object,
            CancellationToken.None));

        progress.Verify(p => p.EmitLines(
            It.IsAny<TranslationRequest>(),
            It.IsAny<List<TranslatedLineData>>()), Times.Never);
    }

    private static Mock<IProgressService> NewProgress()
    {
        var progress = new Mock<IProgressService>();
        progress.Setup(p => p.EmitLines(It.IsAny<TranslationRequest>(), It.IsAny<List<TranslatedLineData>>()))
            .Returns(Task.CompletedTask);
        progress.Setup(p => p.Emit(It.IsAny<TranslationRequest>(), It.IsAny<int>()))
            .Returns(Task.CompletedTask);
        return progress;
    }

    private static string StandardResponder(IReadOnlyList<ChatMessage> messages)
    {
        var task = LastTask(messages);
        return task switch
        {
            "build_glossary" => """{"terms":[]}""",
            "translate_chunk" => TranslateCues(messages),
            "review_chunk" => """{"edits":[]}""",
            "final_review" => """{"edits":[]}""",
            _ => throw new InvalidOperationException($"Unexpected task: {task}")
        };
    }

    private static string TranslateCues(IReadOnlyList<ChatMessage> messages)
    {
        using var document = ParseLastTask(messages);
        var translations = document.RootElement.GetProperty("cues").EnumerateArray()
            .Select(cue => new
            {
                position = cue.GetProperty("position").GetInt32(),
                line = "vi " + cue.GetProperty("position").GetInt32()
            })
            .ToList();
        return JsonSerializer.Serialize(new { translations });
    }

    private static string? LastTask(IReadOnlyList<ChatMessage> messages)
    {
        var user = messages.LastOrDefault(message => message.Role == "user");
        if (user == null)
        {
            return null;
        }

        using var document = ParseContent(user.Content);
        return document.RootElement.TryGetProperty("task", out var task)
            ? task.GetString()
            : null;
    }

    private static JsonDocument ParseLastTask(IReadOnlyList<ChatMessage> messages)
    {
        var user = messages.Last(message => message.Role == "user");
        return ParseContent(user.Content);
    }

    private static JsonDocument ParseContent(string content)
    {
        var start = content.IndexOf('{');
        var end = content.LastIndexOf('}');
        return JsonDocument.Parse(content[start..(end + 1)]);
    }

    private sealed class FakeChat : IChatCompletionService
    {
        private readonly Func<IReadOnlyList<ChatMessage>, int, string> _responder;
        private int _calls;

        public FakeChat(Func<IReadOnlyList<ChatMessage>, string> responder)
            : this((messages, _) => responder(messages))
        {
        }

        public FakeChat(Func<IReadOnlyList<ChatMessage>, int, string> responder)
        {
            _responder = responder;
        }

        public List<IReadOnlyList<ChatMessage>> Calls { get; } = [];

        public Task<string> CompleteConversationAsync(
            IReadOnlyList<ChatMessage> messages,
            string sourceLanguage,
            string targetLanguage,
            CancellationToken cancellationToken)
        {
            var snapshot = messages.Select(message => new ChatMessage
            {
                Role = message.Role,
                Content = message.Content
            }).ToList();
            Calls.Add(snapshot);
            return Task.FromResult(_responder(snapshot, _calls++));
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
