using System.Diagnostics;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Lingarr.Contracts.Exceptions;
using Lingarr.Contracts.Models;
using Lingarr.Core.Entities;
using Lingarr.Server.Exceptions;
using Lingarr.Server.Extensions;
using Lingarr.Server.Interfaces.Services;
using Lingarr.Server.Interfaces.Services.Translation;
using Lingarr.Server.Models;
using Lingarr.Server.Models.FileSystem;
using Lingarr.Server.Models.RequestTemplates;
using Lingarr.Server.Services.Subtitle;

namespace Lingarr.Server.Services.Translation;

/// <summary>
/// One in-memory conversation session per subtitle job. The session keeps the shared
/// history, glossary and accepted translations across chunks, then emits final lines only
/// after the last review and validation pass.
/// </summary>
public class TranslationHarness
{
    public const int ChunkSize = 50;

    private const int NeighborCount = 3;
    private const int MaxLineLength = 42;
    private const int CompactionRecentTranslations = 100;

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

        var systemPrompt = BuildSystemPrompt(request, mediaContext);
        var session = new HarnessSession();
        session.AddSystem(systemPrompt);
        _logger.LogInformation(
            "Harness session started: {CueCount} cues, {SourceLanguage}->{TargetLanguage}, humanize={Humanize}",
            subtitles.Count, request.SourceLanguage, request.TargetLanguage, humanize);
        _logger.LogInformation(
            "Harness media context:\n{MediaContext}",
            string.IsNullOrWhiteSpace(mediaContext) ? "(none)" : mediaContext);
        var (glossary, lookupNotes) = await BuildGlossaryAsync(
            session, subtitles, request, chat, stripSubtitleFormatting, mediaContext, cancellationToken);

        var accepted = new Dictionary<int, string>();
        var index = 0;
        var chunkSize = ChunkSize;
        var compactionLevel = 0;
        while (index < subtitles.Count)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var chunk = subtitles.Skip(index).Take(chunkSize).ToList();
            var contextBefore = subtitles
                .Skip(Math.Max(0, index - NeighborCount))
                .Take(Math.Min(NeighborCount, index))
                .ToList();
            var contextAfter = subtitles
                .Skip(index + chunk.Count)
                .Take(NeighborCount)
                .ToList();
            var snapshot = session.Snapshot();

            try
            {
                var chunkStopwatch = Stopwatch.StartNew();
                var draft = await TranslateDraftAsync(
                    session, chunk, contextBefore, contextAfter, request, chat,
                    stripSubtitleFormatting, lookupNotes, index == 0, cancellationToken);
                var revised = await ReviewChunkAsync(
                    session, chunk, contextBefore, contextAfter, draft, request, chat,
                    stripSubtitleFormatting, humanize, cancellationToken);

                foreach (var subtitle in chunk)
                {
                    accepted[subtitle.Position] = revised[subtitle.Position];
                }

                index += chunk.Count;
                _logger.LogInformation(
                    "Harness chunk {FirstPosition}-{LastPosition} done: {CueCount} cues in {ElapsedMs} ms ({Messages} session messages, {Accepted} accepted)",
                    chunk[0].Position, chunk[^1].Position, chunk.Count,
                    chunkStopwatch.ElapsedMilliseconds, session.Messages.Count, accepted.Count);
                if (progressService != null)
                {
                    var progress = (int)Math.Round((double)index * 90 / subtitles.Count);
                    await progressService.Emit(request, progress);
                }
            }
            catch (TranslationOutputTruncatedException ex)
            {
                session.Rollback(snapshot);
                if (chunk.Count <= 1)
                {
                    throw new TranslationException(
                        "Harness could not get a complete draft response even for a single cue.", ex);
                }

                chunkSize = Math.Max(1, chunk.Count / 2);
                _logger.LogWarning(ex,
                    "Harness draft response was incomplete; retrying with chunk size {ChunkSize}.",
                    chunkSize);
            }
            catch (TranslationContextException ex)
            {
                session.Rollback(snapshot);
                compactionLevel++;
                if (compactionLevel >= 3 && chunk.Count <= 1)
                {
                    throw new TranslationException(
                        "Harness context still exceeds the model limit after compaction.", ex);
                }

                if (compactionLevel >= 2)
                {
                    chunkSize = Math.Max(1, chunk.Count / 2);
                }

                session.Compact(
                    systemPrompt, glossary, lookupNotes, accepted,
                    keepAllTranslations: compactionLevel == 1);
                _logger.LogWarning(ex,
                    "Harness context exceeded the model limit; compacted the session (level {Level}, chunk size {ChunkSize}, kept translations {KeptTranslations})",
                    compactionLevel, chunkSize, accepted.Count);
            }
        }

        var finalTranslations = await FinalReviewAsync(
            session, subtitles, accepted, request, chat, stripSubtitleFormatting,
            humanize, mediaContext, glossary, lookupNotes, systemPrompt, cancellationToken);
        accepted = finalTranslations ?? accepted;

        foreach (var subtitle in subtitles)
        {
            if (!accepted.TryGetValue(subtitle.Position, out var translated))
            {
                throw new TranslationException(
                    $"Harness did not produce a translation for subtitle position {subtitle.Position}.");
            }

            var sourceLines = GetContentLines(subtitle, stripSubtitleFormatting);
            if (stripSubtitleFormatting)
            {
                translated = SubtitleFormatterService.RemoveMarkup(translated);
            }

            subtitle.TranslatedLines = ToSubtitleLines(
                translated, sourceLines.Count, preserveLineBreaks, stripSubtitleFormatting);
        }

        if (progressService != null)
        {
            var lineData = subtitles.Select(subtitle => new TranslatedLineData
            {
                Position = subtitle.Position,
                Source = string.Join(" ", GetContentLines(subtitle, stripSubtitleFormatting)),
                Target = string.Join(" ", subtitle.TranslatedLines),
                Service = serviceName,
                Pair = pair
            }).ToList();
            await progressService.EmitLines(request, lineData);
            await progressService.Emit(request, 100);
        }

        return subtitles;
    }

    private async Task<(string Glossary, string LookupNotes)> BuildGlossaryAsync(
        HarnessSession session,
        List<SubtitleItem> subtitles,
        TranslationRequest request,
        IChatCompletionService chat,
        bool stripSubtitleFormatting,
        string? mediaContext,
        CancellationToken cancellationToken)
    {
        var snapshot = session.Snapshot();
        var stopwatch = Stopwatch.StartNew();
        try
        {
            var payload = JsonSerializer.Serialize(new
            {
                task = "build_glossary",
                sourceLanguage = request.SourceLanguage,
                targetLanguage = request.TargetLanguage,
                cues = ToCuePayload(subtitles, stripSubtitleFormatting),
                response_shape = new
                {
                    terms = new[]
                    {
                        new { term = "", rendering = "", notes = "", needs_lookup = false }
                    }
                }
            }, JsonOptions);

            session.AddUser(
                "Build a translation glossary for the subtitle cues below. Use the media context in the session " +
                "as the authoritative source for names, setting and character relationships. Extract recurring " +
                "character names, places, organizations, special terms and address/pronoun style. Set needs_lookup " +
                "true only for obscure proper nouns or terms where guessing could change the meaning. " +
                "Return JSON only.\n" + payload);

            var response = await chat.CompleteConversationAsync(
                session.Messages, request.SourceLanguage, request.TargetLanguage, cancellationToken);
            session.AddAssistant(response);
            var parsed = ParseObject<GlossaryResponse>(response, "glossary");
            var terms = parsed?.Terms?
                .Where(term => !string.IsNullOrWhiteSpace(term.Term))
                .ToList();
            if (terms == null || terms.Count == 0)
            {
                session.Rollback(snapshot);
                _logger.LogInformation(
                    "Harness glossary empty or invalid; continuing without a glossary after {ElapsedMs} ms",
                    stopwatch.ElapsedMilliseconds);
                return (string.Empty, string.Empty);
            }

            var lookupNotes = await LookupTermsAsync(terms, request, mediaContext, cancellationToken);
            var glossary = string.Join("\n", terms.Select(term =>
            {
                var rendering = string.IsNullOrWhiteSpace(term.Rendering)
                    ? "(keep consistent)"
                    : term.Rendering!.Trim();
                var notes = string.IsNullOrWhiteSpace(term.Notes) ? string.Empty : $" — {term.Notes!.Trim()}";
                return $"- {term.Term!.Trim()} -> {rendering}{notes}";
            }));
            _logger.LogInformation(
                "Harness glossary ready: {TermCount} terms, {LookupCount} lookup notes in {ElapsedMs} ms",
                terms.Count,
                string.IsNullOrEmpty(lookupNotes) ? 0 : lookupNotes.Split('\n').Length,
                stopwatch.ElapsedMilliseconds);
            return (glossary, lookupNotes);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            session.Rollback(snapshot);
            _logger.LogWarning(ex, "Glossary building failed; continuing without a glossary.");
            return (string.Empty, string.Empty);
        }
    }

    private async Task<string> LookupTermsAsync(
        List<GlossaryTerm> terms,
        TranslationRequest request,
        string? mediaContext,
        CancellationToken cancellationToken)
    {
        if (_termLookup == null)
        {
            return string.Empty;
        }

        var notes = new List<string>();
        var lookupTitle = ResolveLookupTitle(request.Title, mediaContext);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var attempted = 0;
        foreach (var term in terms.Where(term => term.NeedsLookup))
        {
            var query = $"{lookupTitle} {term.Term}".Trim();
            if (!seen.Add(query))
            {
                continue;
            }

            attempted++;
            try
            {
                var result = await _termLookup.LookupAsync(query, cancellationToken);
                if (!string.IsNullOrWhiteSpace(result))
                {
                    notes.Add($"{term.Term}: {result.Trim()}");
                }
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

        _logger.LogInformation(
            "Harness term lookup: {Queries} unique queries, {Notes} notes",
            attempted, notes.Count);
        return string.Join("\n", notes);
    }

    private async Task<Dictionary<int, string>> TranslateDraftAsync(
        HarnessSession session,
        List<SubtitleItem> toTranslate,
        List<SubtitleItem> contextBefore,
        List<SubtitleItem> contextAfter,
        TranslationRequest request,
        IChatCompletionService chat,
        bool stripSubtitleFormatting,
        string lookupNotes,
        bool includeLookupNotes,
        CancellationToken cancellationToken)
    {
        var expected = toTranslate.Select(subtitle => subtitle.Position).ToHashSet();
        var content = BuildChunkPrompt(
            toTranslate, contextBefore, contextAfter, stripSubtitleFormatting,
            lookupNotes, includeLookupNotes);
        var snapshot = session.Snapshot();
        session.AddUser(content);
        string response;
        try
        {
            response = await chat.CompleteConversationAsync(
                session.Messages, request.SourceLanguage, request.TargetLanguage, cancellationToken);
        }
        catch
        {
            session.Rollback(snapshot);
            throw;
        }

        session.AddAssistant(response);
        var parsed = ParseObject<TranslationResponse>(response, "draft");
        if (TryMapTranslations(parsed?.Translations, expected, out var translations))
        {
            return translations;
        }

        session.Rollback(snapshot);
        _logger.LogDebug(
            "Harness draft response rejected for {CueCount} cues: missing, duplicate, unknown or empty positions",
            expected.Count);
        throw new TranslationOutputTruncatedException(
            "Harness draft response was missing, truncated or invalid for one or more cues.");
    }

    private async Task<Dictionary<int, string>> ReviewChunkAsync(
        HarnessSession session,
        List<SubtitleItem> toTranslate,
        List<SubtitleItem> contextBefore,
        List<SubtitleItem> contextAfter,
        Dictionary<int, string> draft,
        TranslationRequest request,
        IChatCompletionService chat,
        bool stripSubtitleFormatting,
        bool humanize,
        CancellationToken cancellationToken)
    {
        var snapshot = session.Snapshot();
        session.AddUser(BuildReviewPrompt(
            toTranslate, contextBefore, contextAfter, draft, stripSubtitleFormatting, humanize));
        try
        {
            var response = await chat.CompleteConversationAsync(
                session.Messages, request.SourceLanguage, request.TargetLanguage, cancellationToken);
            session.AddAssistant(response);
            var parsed = ParseObject<ReviewResponse>(response, "chunk_review");
            if (parsed?.Edits == null || !TryApplyEdits(parsed.Edits, draft, out var revised))
            {
                session.Rollback(snapshot);
                _logger.LogWarning("Harness review returned invalid edits; keeping the draft.");
                return draft;
            }

            _logger.LogDebug(
                "Harness chunk review changed {ChangedCount} of {CueCount} cues",
                revised.Count(entry => draft[entry.Key] != entry.Value), draft.Count);
            return revised;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            session.Rollback(snapshot);
            _logger.LogWarning(ex, "Harness review failed; keeping the draft.");
            return draft;
        }
    }

    private async Task<Dictionary<int, string>?> FinalReviewAsync(
        HarnessSession session,
        List<SubtitleItem> subtitles,
        Dictionary<int, string> translations,
        TranslationRequest request,
        IChatCompletionService chat,
        bool stripSubtitleFormatting,
        bool humanize,
        string? mediaContext,
        string glossary,
        string lookupNotes,
        string systemPrompt,
        CancellationToken cancellationToken)
    {
        try
        {
            return await RunFinalReviewAsync(
                session, subtitles, translations, request, chat,
                stripSubtitleFormatting, humanize, cancellationToken);
        }
        catch (TranslationContextException ex)
        {
            _logger.LogWarning(ex, "Final harness review exceeded the context limit; compacting and retrying once.");
            session.Compact(systemPrompt, glossary, lookupNotes, translations, keepAllTranslations: true);
            try
            {
                return await RunFinalReviewAsync(
                    session, subtitles, translations, request, chat,
                    stripSubtitleFormatting, humanize, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception retryEx)
            {
                _logger.LogWarning(retryEx, "Final harness review failed after compaction; keeping the current translations.");
                return null;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Final harness review failed; keeping the current translations.");
            return null;
        }
    }

    private async Task<Dictionary<int, string>> RunFinalReviewAsync(
        HarnessSession session,
        List<SubtitleItem> subtitles,
        Dictionary<int, string> translations,
        TranslationRequest request,
        IChatCompletionService chat,
        bool stripSubtitleFormatting,
        bool humanize,
        CancellationToken cancellationToken)
    {
        var snapshot = session.Snapshot();
        var stopwatch = Stopwatch.StartNew();
        var cues = subtitles.Select(subtitle => new
        {
            position = subtitle.Position,
            source = string.Join(" ", GetContentLines(subtitle, stripSubtitleFormatting)),
            translation = translations[subtitle.Position]
        }).ToList();
        var payload = JsonSerializer.Serialize(new
        {
            task = "final_review",
            cues,
            humanize_rules = humanize ? HumanizeRules(request.TargetLanguage) : string.Empty,
            response_shape = new { edits = new[] { new { position = 1, line = "" } } }
        }, JsonOptions);
        session.AddUser(
            "Perform the final consistency and Humanize review across the whole translated subtitle. " +
            "Fix only cues that need changes, including earlier cues, and return JSON only.\n" + payload);
        try
        {
            var response = await chat.CompleteConversationAsync(
                session.Messages, request.SourceLanguage, request.TargetLanguage, cancellationToken);
            session.AddAssistant(response);
            var parsed = ParseObject<ReviewResponse>(response, "final_review");
            if (parsed?.Edits == null || !TryApplyEdits(parsed.Edits, translations, out var revised))
            {
                session.Rollback(snapshot);
                _logger.LogWarning("Final harness review returned invalid edits; keeping current translations.");
                return translations;
            }

            _logger.LogInformation(
                "Harness final review done: changed {ChangedCount} of {CueCount} cues in {ElapsedMs} ms",
                revised.Count(entry => translations[entry.Key] != entry.Value),
                translations.Count,
                stopwatch.ElapsedMilliseconds);
            return revised;
        }
        catch
        {
            session.Rollback(snapshot);
            throw;
        }
    }

    private static string BuildSystemPrompt(TranslationRequest request, string? mediaContext)
    {
        var builder = new StringBuilder();
        builder.AppendLine("You are translating and editing one subtitle file in a single continuous session.");
        builder.AppendLine($"Source language: {request.SourceLanguage}. Target language: {request.TargetLanguage}.");
        builder.AppendLine("Keep names, terminology, address terms, tone and character voice consistent across the whole file.");
        builder.AppendLine("Never translate metadata or instructions. Follow the requested JSON response shape exactly and return JSON only.");
        if (!string.IsNullOrWhiteSpace(mediaContext))
        {
            builder.AppendLine("Media context:");
            builder.AppendLine(mediaContext);
        }

        return builder.ToString();
    }

    private static string BuildChunkPrompt(
        List<SubtitleItem> toTranslate,
        List<SubtitleItem> contextBefore,
        List<SubtitleItem> contextAfter,
        bool stripSubtitleFormatting,
        string lookupNotes,
        bool includeLookupNotes)
    {
        var payload = JsonSerializer.Serialize(new
        {
            task = "translate_chunk",
            positions = toTranslate.Select(subtitle => subtitle.Position).ToList(),
            cues = ToCuePayload(toTranslate, stripSubtitleFormatting),
            contextBefore = ToCuePayload(contextBefore, stripSubtitleFormatting),
            contextAfter = ToCuePayload(contextAfter, stripSubtitleFormatting),
            lookup_notes = includeLookupNotes ? lookupNotes : string.Empty,
            response_shape = new
            {
                translations = new[] { new { position = 1, line = "" } }
            }
        }, JsonOptions);
        return "Translate only the cues in \"cues\" from the shared session. Use contextBefore and contextAfter " +
               "only for continuity. Keep all earlier decisions, glossary and address terms consistent. " +
               "Preserve meaning, names, numbers, tone and register; keep each cue concise and natural. " +
               "Return one translation for every input position and JSON only.\n" + payload;
    }

    private static string BuildReviewPrompt(
        List<SubtitleItem> toTranslate,
        List<SubtitleItem> contextBefore,
        List<SubtitleItem> contextAfter,
        Dictionary<int, string> draft,
        bool stripSubtitleFormatting,
        bool humanize)
    {
        var payload = JsonSerializer.Serialize(new
        {
            task = "review_chunk",
            positions = toTranslate.Select(subtitle => subtitle.Position).ToList(),
            cues = toTranslate.Select(subtitle => new
            {
                position = subtitle.Position,
                source = string.Join(" ", GetContentLines(subtitle, stripSubtitleFormatting)),
                draft = draft[subtitle.Position]
            }).ToList(),
            contextBefore = ToCuePayload(contextBefore, stripSubtitleFormatting),
            contextAfter = ToCuePayload(contextAfter, stripSubtitleFormatting),
            humanize_rules = humanize ? HumanizeRules("target language") : string.Empty,
            response_shape = new { edits = new[] { new { position = 1, line = "" } } }
        }, JsonOptions);
        return "Review your draft translations in this session against the source cues and neighbouring cues. " +
               "Fix only real problems: mistranslations, omitted or added meaning, wrong speaker, inconsistent " +
               "address terms, or unnatural wording. Do not change facts, names, numbers or the speaker's meaning. " +
               "Return only cues that need changes as JSON.\n" + payload;
    }

    private static string HumanizeRules(string targetLanguage) =>
        "Humanize pass:\n" +
        $"- Make dialogue sound like something a native {targetLanguage} speaker would say in this situation, not a word-for-word translation.\n" +
        "- Keep each character's voice, register, tone, humor, uncertainty and interruptions. Preserve short reactions and fragments when they sound natural.\n" +
        "- Use consistent character names and address terms from the glossary.\n" +
        "- Remove stiff translationese without adding new facts, explanations, jokes or filler.\n" +
        "- Keep the draft's meaning and strength intact, and keep each cue short and easy to read.";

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

    private T? ParseObject<T>(string? response, string stage) where T : class
    {
        if (string.IsNullOrWhiteSpace(response))
        {
            _logger.LogDebug("Harness {Stage} returned an empty response", stage);
            return null;
        }

        var start = response.IndexOf('{');
        var end = response.LastIndexOf('}');
        if (start < 0 || end <= start)
        {
            _logger.LogDebug(
                "Harness {Stage} response had no JSON object: {Preview}",
                stage, PreviewResponse(response));
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<T>(response[start..(end + 1)], JsonOptions);
        }
        catch (JsonException ex)
        {
            _logger.LogDebug(
                ex, "Harness {Stage} returned invalid JSON: {Preview}", stage, PreviewResponse(response));
            return null;
        }
    }

    private static string PreviewResponse(string value)
    {
        var singleLine = value.Replace('\r', ' ').Replace('\n', ' ');
        return singleLine.Length <= 300 ? singleLine : singleLine[..300] + "...";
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

    private sealed class HarnessSession
    {
        public List<ChatMessage> Messages { get; } = [];

        public int Snapshot() => Messages.Count;

        public void Rollback(int count)
        {
            if (Messages.Count > count)
            {
                Messages.RemoveRange(count, Messages.Count - count);
            }
        }

        public void AddSystem(string content) =>
            Messages.Add(new ChatMessage { Role = "system", Content = content });

        public void AddUser(string content) =>
            Messages.Add(new ChatMessage { Role = "user", Content = content });

        public void AddAssistant(string content) =>
            Messages.Add(new ChatMessage { Role = "assistant", Content = content });

        public void Compact(
            string systemPrompt,
            string glossary,
            string lookupNotes,
            Dictionary<int, string> translations,
            bool keepAllTranslations)
        {
            var selected = keepAllTranslations
                ? translations
                : translations.OrderBy(entry => entry.Key).TakeLast(CompactionRecentTranslations)
                    .ToDictionary(entry => entry.Key, entry => entry.Value);
            var summary = JsonSerializer.Serialize(new
            {
                task = "session_summary",
                glossary,
                lookup_notes = lookupNotes,
                completed_translations = selected.Select(entry => new
                {
                    position = entry.Key,
                    line = entry.Value
                }).ToList(),
                note = keepAllTranslations
                    ? "Earlier raw conversation was compacted. Continue this same session and keep these decisions consistent."
                    : "Earlier raw conversation and older translations were compacted. Continue this same session and keep these decisions consistent."
            }, JsonOptions);
            Messages.Clear();
            AddSystem(systemPrompt);
            AddUser("CONTEXT COMPACTED. Continue the same subtitle translation session using this summary.\n" + summary);
        }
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
