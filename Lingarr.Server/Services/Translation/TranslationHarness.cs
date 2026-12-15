using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Lingarr.Contracts.Exceptions;
using Lingarr.Contracts.Models;
using Lingarr.Core.Entities;
using Lingarr.Server.Extensions;
using Lingarr.Server.Interfaces.Services;
using Lingarr.Server.Interfaces.Services.Translation;
using Lingarr.Server.Models;
using Lingarr.Server.Models.FileSystem;
using Lingarr.Server.Services.Subtitle;

namespace Lingarr.Server.Services.Translation;

/// <summary>
/// Small review harness: builds a glossary, translates cues in bounded chunks, then asks
/// the model to review and humanize the draft before Lingarr writes the subtitle file.
/// </summary>
public class TranslationHarness
{
    public const int ChunkSize = 50;

    private const int NeighborCount = 3;
    private const int MaxGlossaryTerms = 30;
    private const int MaxLookupTerms = 5;
    private const int MaxLineLength = 42;
    private const int DraftAttempts = 2;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly ILogger _logger;
    private readonly ITermLookupService? _termLookup;

    public TranslationHarness(ILogger logger, ITermLookupService? termLookup = null)
    {
        _logger = logger;
        _termLookup = termLookup;
    }

    public async Task<List<SubtitleItem>> TranslateSubtitles(
        List<SubtitleItem> subtitles,
        TranslationRequest request,
        IChatCompletionService chat,
        string serviceName,
        LanguagePair pair,
        bool stripSubtitleFormatting,
        bool preserveLineBreaks,
        string? mediaContext,
        bool humanize,
        IProgressService? progressService,
        CancellationToken cancellationToken)
    {
        if (subtitles.Count == 0)
        {
            return subtitles;
        }

        var glossary = await BuildGlossaryAsync(
            subtitles, request, chat, stripSubtitleFormatting, mediaContext, cancellationToken);

        for (var offset = 0; offset < subtitles.Count; offset += ChunkSize)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var chunk = subtitles.Skip(offset).Take(ChunkSize).ToList();
            var toTranslate = chunk.Where(subtitle => subtitle.TranslatedLines.Count == 0).ToList();
            if (toTranslate.Count == 0)
            {
                continue;
            }

            var contextBefore = subtitles
                .Skip(Math.Max(0, offset - NeighborCount))
                .Take(Math.Min(NeighborCount, offset))
                .ToList();
            var contextAfter = subtitles
                .Skip(offset + chunk.Count)
                .Take(NeighborCount)
                .ToList();

            var draft = await TranslateDraftAsync(
                toTranslate, contextBefore, contextAfter, request, chat,
                mediaContext, glossary, stripSubtitleFormatting, cancellationToken);
            var revised = await ReviewAsync(
                toTranslate, contextBefore, contextAfter, draft, request, chat,
                mediaContext, glossary, stripSubtitleFormatting, humanize, cancellationToken);

            foreach (var subtitle in toTranslate)
            {
                var sourceLines = GetContentLines(subtitle, stripSubtitleFormatting);
                var translated = revised[subtitle.Position];
                if (stripSubtitleFormatting)
                {
                    translated = SubtitleFormatterService.RemoveMarkup(translated);
                }

                subtitle.TranslatedLines = ToSubtitleLines(
                    translated, sourceLines.Count, preserveLineBreaks, stripSubtitleFormatting);
            }

            if (progressService != null)
            {
                var lineData = toTranslate.Select(subtitle => new TranslatedLineData
                {
                    Position = subtitle.Position,
                    Source = string.Join(" ", GetContentLines(subtitle, stripSubtitleFormatting)),
                    Target = string.Join(" ", subtitle.TranslatedLines),
                    Service = serviceName,
                    Pair = pair
                }).ToList();
                await progressService.EmitLines(request, lineData);
                var progress = (int)Math.Round(
                    (double)Math.Min(offset + chunk.Count, subtitles.Count) * 100 / subtitles.Count);
                await progressService.Emit(request, progress);
            }
        }

        return subtitles;
    }

    private async Task<string> BuildGlossaryAsync(
        List<SubtitleItem> subtitles,
        TranslationRequest request,
        IChatCompletionService chat,
        bool stripSubtitleFormatting,
        string? mediaContext,
        CancellationToken cancellationToken)
    {
        try
        {
            var payload = JsonSerializer.Serialize(new
            {
                sourceLanguage = request.SourceLanguage,
                targetLanguage = request.TargetLanguage,
                mediaContext = mediaContext ?? string.Empty,
                lines = subtitles.Select(subtitle => new
                {
                    position = subtitle.Position,
                    line = string.Join(" ", GetContentLines(subtitle, stripSubtitleFormatting))
                }).Where(item => !string.IsNullOrWhiteSpace(item.line)).ToList()
            }, JsonOptions);

            var systemPrompt = """
                You build a translation glossary for a subtitle file. Respond with JSON only.
                Use the media context as the authoritative source for names, setting, and character relationships.
                Extract recurring character names, places, organizations, special terms, and the address/pronoun style between speakers.
                Give each term its preferred rendering in the target language and short notes.
                Set "needs_lookup" to true only for obscure proper nouns or terms where guessing could change the meaning. Do not invent facts.
                Return only this JSON shape:
                {"terms":[{"term":"...","rendering":"...","notes":"...","needs_lookup":false}]}
                """;

            var response = await chat.CompleteAsync(
                systemPrompt, payload, request.SourceLanguage, request.TargetLanguage, cancellationToken);
            var parsed = ParseObject<GlossaryResponse>(response);
            var terms = parsed?.Terms?
                .Where(term => !string.IsNullOrWhiteSpace(term.Term))
                .Take(MaxGlossaryTerms)
                .ToList();
            if (terms == null || terms.Count == 0)
            {
                return string.Empty;
            }

            if (_termLookup != null)
            {
                var lookupTitle = ResolveLookupTitle(request.Title, mediaContext);
                foreach (var term in terms.Where(term => term.NeedsLookup).Take(MaxLookupTerms))
                {
                    try
                    {
                        var query = $"{lookupTitle} {term.Term}".Trim();
                        term.Lookup = await _termLookup.LookupAsync(query, cancellationToken);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Term lookup failed for {Term}", term.Term);
                    }
                }
            }

            return string.Join("\n", terms.Select(term =>
            {
                var rendering = string.IsNullOrWhiteSpace(term.Rendering)
                    ? "(keep consistent)"
                    : term.Rendering!.Trim();
                var notes = string.IsNullOrWhiteSpace(term.Notes) ? string.Empty : $" — {term.Notes!.Trim()}";
                var lookup = string.IsNullOrWhiteSpace(term.Lookup) ? string.Empty : $" [lookup: {term.Lookup!.Trim()}]";
                return $"- {term.Term!.Trim()} -> {rendering}{notes}{lookup}";
            }));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Glossary building failed; continuing without a glossary.");
            return string.Empty;
        }
    }

    private async Task<Dictionary<int, string>> TranslateDraftAsync(
        List<SubtitleItem> toTranslate,
        List<SubtitleItem> contextBefore,
        List<SubtitleItem> contextAfter,
        TranslationRequest request,
        IChatCompletionService chat,
        string? mediaContext,
        string glossary,
        bool stripSubtitleFormatting,
        CancellationToken cancellationToken)
    {
        var expected = toTranslate.Select(subtitle => subtitle.Position).ToHashSet();
        var systemPrompt = BuildDraftPrompt(request, mediaContext, glossary);
        var userPrompt = JsonSerializer.Serialize(new
        {
            sourceLanguage = request.SourceLanguage,
            targetLanguage = request.TargetLanguage,
            contextBefore = ToCuePayload(contextBefore, stripSubtitleFormatting),
            lines = ToCuePayload(toTranslate, stripSubtitleFormatting),
            contextAfter = ToCuePayload(contextAfter, stripSubtitleFormatting)
        }, JsonOptions);

        Exception? lastError = null;
        for (var attempt = 1; attempt <= DraftAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                var response = await chat.CompleteAsync(
                    systemPrompt, userPrompt, request.SourceLanguage, request.TargetLanguage, cancellationToken);
                var parsed = ParseObject<TranslationResponse>(response);
                if (TryMapTranslations(parsed?.Translations, expected, out var translations))
                {
                    return translations;
                }

                lastError = new TranslationException("Harness draft response was missing or invalid for one or more cues.");
                _logger.LogWarning("Harness draft attempt {Attempt} returned invalid cue data.", attempt);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                lastError = ex;
                _logger.LogWarning(ex, "Harness draft attempt {Attempt} failed.", attempt);
            }
        }

        throw new TranslationException("Harness could not produce a valid draft translation.", lastError);
    }

    private async Task<Dictionary<int, string>> ReviewAsync(
        List<SubtitleItem> toTranslate,
        List<SubtitleItem> contextBefore,
        List<SubtitleItem> contextAfter,
        Dictionary<int, string> draft,
        TranslationRequest request,
        IChatCompletionService chat,
        string? mediaContext,
        string glossary,
        bool stripSubtitleFormatting,
        bool humanize,
        CancellationToken cancellationToken)
    {
        var systemPrompt = BuildReviewPrompt(request, mediaContext, glossary, humanize);
        var userPrompt = JsonSerializer.Serialize(new
        {
            lines = toTranslate.Select(subtitle => new
            {
                position = subtitle.Position,
                source = string.Join(" ", GetContentLines(subtitle, stripSubtitleFormatting)),
                draft = draft[subtitle.Position]
            }).ToList(),
            contextBefore = ToCuePayload(contextBefore, stripSubtitleFormatting),
            contextAfter = ToCuePayload(contextAfter, stripSubtitleFormatting)
        }, JsonOptions);

        try
        {
            var response = await chat.CompleteAsync(
                systemPrompt, userPrompt, request.SourceLanguage, request.TargetLanguage, cancellationToken);
            var parsed = ParseObject<ReviewResponse>(response);
            if (parsed?.Edits == null)
            {
                _logger.LogWarning("Harness review returned no valid edits object; keeping the draft.");
                return draft;
            }

            if (!TryApplyEdits(parsed.Edits, draft, out var revised))
            {
                _logger.LogWarning("Harness review returned invalid edits; keeping the draft.");
                return draft;
            }

            return revised;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Harness review failed; keeping the draft.");
            return draft;
        }
    }

    private static string BuildDraftPrompt(
        TranslationRequest request, string? mediaContext, string glossary)
    {
        var builder = new StringBuilder();
        builder.AppendLine($"Translate subtitle cues from {request.SourceLanguage} to {request.TargetLanguage}.");
        builder.AppendLine("Translate every item in \"lines\". Use \"contextBefore\" and \"contextAfter\" only for continuity; never translate or repeat those cues.");
        builder.AppendLine("Preserve meaning, names, terminology, numbers, speaker tone and register. Keep each cue concise and natural. Do not add explanations, notes, or extra cues. Return one translation for every input position.");
        builder.AppendLine("Use the media context and glossary as reference only; do not copy them into the output.");
        builder.AppendLine("Respond with JSON only in this shape: {\"translations\":[{\"position\":1,\"line\":\"...\"}]}");
        AppendReference(builder, mediaContext, glossary);
        return builder.ToString();
    }

    private static string BuildReviewPrompt(
        TranslationRequest request, string? mediaContext, string glossary, bool humanize)
    {
        var builder = new StringBuilder();
        builder.AppendLine($"You are reviewing a subtitle translation from {request.SourceLanguage} to {request.TargetLanguage}.");
        builder.AppendLine("Compare each source cue with its draft translation and the neighbouring cues.");
        builder.AppendLine("Fix only real problems: mistranslations, omitted or added meaning, wrong speaker, inconsistent address terms, or unnatural wording. Do not change facts, names, numbers, or the speaker's meaning. Keep cues concise.");
        if (humanize)
        {
            builder.AppendLine("Humanize pass:");
            builder.AppendLine($"- Make dialogue sound like something a native {request.TargetLanguage} speaker would say in this situation, not a word-for-word translation.");
            builder.AppendLine("- Keep each character's voice, register, tone, humor, uncertainty and interruptions. Preserve short reactions and fragments when they sound natural.");
            builder.AppendLine("- Use consistent character names and address terms from the glossary.");
            builder.AppendLine("- Remove stiff translationese without adding new facts, explanations, jokes or filler.");
            builder.AppendLine("- Keep the draft's meaning and strength intact, and keep each cue short and easy to read.");
        }

        builder.AppendLine("Use media context and glossary as reference only; do not translate or repeat them.");
        builder.AppendLine("Respond with JSON only: {\"edits\":[{\"position\":1,\"line\":\"revised text\"}]}. Include only cues that need changes. If no cue needs a change, return {\"edits\":[]}.");
        AppendReference(builder, mediaContext, glossary);
        return builder.ToString();
    }

    private static void AppendReference(StringBuilder builder, string? mediaContext, string glossary)
    {
        if (!string.IsNullOrWhiteSpace(mediaContext))
        {
            builder.AppendLine("Media context:");
            builder.AppendLine(mediaContext);
        }

        if (!string.IsNullOrWhiteSpace(glossary))
        {
            builder.AppendLine("Glossary:");
            builder.AppendLine(glossary);
        }
    }

    private static string ResolveLookupTitle(string requestTitle, string? mediaContext)
    {
        if (!string.IsNullOrWhiteSpace(mediaContext))
        {
            var firstLine = mediaContext.Split('\n')[0].Trim();
            foreach (var prefix in new[] { "Series: ", "Movie: " })
            {
                if (firstLine.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    return firstLine[prefix.Length..].Trim();
                }
            }
        }

        return requestTitle;
    }

    private static List<string> GetContentLines(SubtitleItem subtitle, bool stripSubtitleFormatting) =>
        stripSubtitleFormatting ? subtitle.PlaintextLines : subtitle.Lines;

    private static List<object> ToCuePayload(List<SubtitleItem> subtitles, bool stripSubtitleFormatting) =>
        subtitles.Select(subtitle => (object)new
        {
            position = subtitle.Position,
            line = string.Join(" ", GetContentLines(subtitle, stripSubtitleFormatting))
        }).ToList();

    private static List<string> ToSubtitleLines(
        string translated,
        int originalLineCount,
        bool preserveLineBreaks,
        bool stripSubtitleFormatting)
    {
        if (preserveLineBreaks && originalLineCount > 1)
        {
            var splitLines = translated.Split('\n').Select(line => line.TrimEnd('\r')).ToList();
            if (splitLines.Count == originalLineCount)
            {
                return splitLines;
            }

            return [string.Join(" ", splitLines)];
        }

        return originalLineCount > 1 && stripSubtitleFormatting
            ? translated.SplitIntoLines(MaxLineLength)
            : [translated];
    }

    private static T? ParseObject<T>(string? response) where T : class
    {
        if (string.IsNullOrWhiteSpace(response))
        {
            return null;
        }

        var start = response.IndexOf('{');
        var end = response.LastIndexOf('}');
        if (start < 0 || end <= start)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<T>(response[start..(end + 1)], JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool TryMapTranslations(
        List<CueText>? items,
        IReadOnlySet<int> expected,
        out Dictionary<int, string> translations)
    {
        translations = [];
        if (items == null)
        {
            return false;
        }

        var seen = new HashSet<int>();
        foreach (var item in items)
        {
            if (!expected.Contains(item.Position)
                || string.IsNullOrWhiteSpace(item.Line)
                || !seen.Add(item.Position))
            {
                return false;
            }

            translations[item.Position] = item.Line.Trim();
        }

        return translations.Count == expected.Count;
    }

    private static bool TryApplyEdits(
        List<CueText> edits,
        Dictionary<int, string> draft,
        out Dictionary<int, string> revised)
    {
        revised = new Dictionary<int, string>(draft);
        var seen = new HashSet<int>();
        foreach (var edit in edits)
        {
            if (!revised.ContainsKey(edit.Position)
                || string.IsNullOrWhiteSpace(edit.Line)
                || !seen.Add(edit.Position))
            {
                return false;
            }

            revised[edit.Position] = edit.Line.Trim();
        }

        return true;
    }

    private sealed class GlossaryResponse
    {
        [JsonPropertyName("terms")]
        public List<GlossaryTerm>? Terms { get; set; }
    }

    private sealed class GlossaryTerm
    {
        [JsonPropertyName("term")]
        public string? Term { get; set; }

        [JsonPropertyName("rendering")]
        public string? Rendering { get; set; }

        [JsonPropertyName("notes")]
        public string? Notes { get; set; }

        [JsonPropertyName("needs_lookup")]
        public bool NeedsLookup { get; set; }

        public string? Lookup { get; set; }
    }

    private sealed class TranslationResponse
    {
        [JsonPropertyName("translations")]
        public List<CueText>? Translations { get; set; }
    }

    private sealed class ReviewResponse
    {
        [JsonPropertyName("edits")]
        public List<CueText>? Edits { get; set; }
    }

    private sealed class CueText
    {
        [JsonPropertyName("position")]
        public int Position { get; set; }

        [JsonPropertyName("line")]
        public string? Line { get; set; }
    }
}
