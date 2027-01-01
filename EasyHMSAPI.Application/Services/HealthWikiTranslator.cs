using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using EasyHMSAPI.Domain.Entities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace EasyHMSAPI.Application.Services
{
    /// <summary>Rules shared by everything that touches an article's Hindi version.</summary>
    public static class HealthArticleTranslations
    {
        // A machine draft is asked for at most this often for one article, and only for an article this long.
        public static readonly TimeSpan MachineDraftEvery = TimeSpan.FromMinutes(2);
        public const int MaxSourceLength = 60000;
        public const int MaxNoteLength = 1000;

        /// <summary>A fingerprint of the English a Hindi version was checked against.</summary>
        public static string SourceHash(HealthArticle a) =>
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{a.Title}\u001f{a.Description}\u001f{a.Content}"))).ToLowerInvariant();

        public static bool IsLive(HealthArticleTranslation t) => !string.IsNullOrWhiteSpace(t.LiveContent) && !string.IsNullOrWhiteSpace(t.LiveTitle);

        public static bool IsOutOfDate(HealthArticleTranslation t, HealthArticle a) => IsLive(t) && t.LiveSourceHash != SourceHash(a);

        /// <summary>Markdown cut at blank lines into pieces of at most <paramref name="max"/> characters, so each fits one request.</summary>
        public static List<string> Pieces(string markdown, int max = 3000)
        {
            var pieces = new List<string>();
            var current = new StringBuilder();
            foreach (var block in markdown.Replace("\r\n", "\n").Split("\n\n"))
            {
                if (current.Length > 0 && current.Length + block.Length + 2 > max)
                {
                    pieces.Add(current.ToString());
                    current.Clear();
                }
                if (current.Length > 0) current.Append("\n\n");
                current.Append(block);
            }
            if (current.Length > 0) pieces.Add(current.ToString());
            return pieces;
        }
    }

    public interface IHealthWikiTranslator
    {
        /// <summary>The text in Hindi, or null when it could not be translated. Never the English back, and never an invented stand-in.</summary>
        Task<string?> ToHindiAsync(string text, bool markdown, CancellationToken ct);

        /// <summary>The same, for a part of an article whose title is already in Hindi, so the part uses the title's words.</summary>
        Task<string?> ToHindiAsync(string text, bool markdown, string? titleInHindi, CancellationToken ct) => ToHindiAsync(text, markdown, ct);
    }

    /// <summary>
    /// Makes the first Hindi draft of an article with Groq. It is only ever a draft: a person reads and corrects it before it goes
    /// live. Unlike the general translation service it fails plainly (null) instead of handing back the English.
    /// </summary>
    public class GroqHealthWikiTranslator : IHealthWikiTranslator
    {
        private const string Rules =
            "You translate health articles from English into Hindi for readers in India. Write in Devanagari script, in simple everyday Hindi "
            + "that a patient with school education understands; prefer common words over formal Sanskritised ones. Translate faithfully: do not add, "
            + "remove, soften or strengthen anything, and never add advice of your own.\n"
            + "One name for one thing: choose the Hindi word for each disease, organ, test and medicine once and use that same word every time, "
            + "in the title, the headings and the text. Do not switch between a Hindi word, a transliteration and the English word for the same thing.\n"
            + "No English left in the text: write every word in Devanagari, including a phrase inside quotation marks and the first words of a "
            + "sentence or heading. Where a reader may know the English term better, give it once, in brackets, right after the Hindi the first "
            + "time only. Short forms such as BP, MRI, ABDM and the brand name of a medicine stay as they are.\n"
            + "Numbers: keep every number, dose, unit and date exactly. Large counts are the one exception and are written the Indian way, with the "
            + "figure worked out correctly: 100 thousand = 1 लाख, 1 million = 10 लाख, 2 million = 20 लाख, 10 million = 1 करोड़, 1 billion = 100 करोड़. "
            + "Never write मिलियन or बिलियन.\n"
            + "Output only the translation, with no note before or after it.";
        private const string MarkdownRule =
            " The text is Markdown. Keep all Markdown exactly as it is: headings (#), lists, **bold**, tables (|), blank lines, and the "
            + "addresses inside links and images, which must not be translated or changed. Translate only the words a reader sees.";
        private const string TitleRule =
            " This text belongs to an article whose title you have already translated as: «{0}». Use the same Hindi words for the same things.";

        private readonly HttpClient _http;
        private readonly string? _apiKey;
        private readonly string _model;
        private readonly ILogger<GroqHealthWikiTranslator> _logger;

        public GroqHealthWikiTranslator(HttpClient http, IConfiguration configuration, ILogger<GroqHealthWikiTranslator> logger)
        {
            _http = http;
            _apiKey = configuration["Groq:ApiKey"];
            _model = configuration["HealthWiki:TranslationModel"] ?? configuration["Groq:Model"] ?? "llama-3.3-70b-versatile";
            _logger = logger;
            _http.BaseAddress = new Uri("https://api.groq.com/openai/v1/");
            _http.Timeout = TimeSpan.FromSeconds(60);
        }

        public Task<string?> ToHindiAsync(string text, bool markdown, CancellationToken ct) => ToHindiAsync(text, markdown, null, ct);

        public async Task<string?> ToHindiAsync(string text, bool markdown, string? titleInHindi, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(text)) return text;
            if (string.IsNullOrWhiteSpace(_apiKey) || _apiKey == "gsk_dummy" || _apiKey.StartsWith("<", StringComparison.Ordinal)) return null;

            var result = new List<string>();
            foreach (var piece in markdown ? HealthArticleTranslations.Pieces(text, PieceLength) : new List<string> { text })
            {
                // One more try for a piece that came back cut short or with its headings or links changed; then no draft at all,
                // because half an article that looks whole is worse than none.
                var translated = await OnePieceAsync(piece, markdown, titleInHindi, ct) ?? await OnePieceAsync(piece, markdown, titleInHindi, ct);
                if (translated == null) return null;
                result.Add(translated);
            }
            return string.Join("\n\n", result);
        }

        /// <summary>What the model is told before the text: the rules, and the title's Hindi when the text is part of an article.</summary>
        public static string Instructions(bool markdown, string? titleInHindi) =>
            Rules + (markdown ? MarkdownRule : string.Empty)
            + (string.IsNullOrWhiteSpace(titleInHindi) ? string.Empty : string.Format(TitleRule, titleInHindi.Replace('«', ' ').Replace('»', ' ').Trim()));

        // Hindi takes several tokens a word, so a piece is kept short and the answer is given plenty of room.
        public const int PieceLength = 1500;
        private const int MaxAnswerTokens = 8000;

        /// <summary>
        /// Whether a translated piece kept what must not change: as many headings, as many list lines and the very same link and
        /// picture addresses as the English. A piece that lost some was cut short or rewritten, and is not used.
        /// </summary>
        public static bool SameShape(string english, string hindi)
        {
            static int Lines(string s, Func<string, bool> test) => s.Split('\n').Count(l => test(l.TrimStart()));
            static bool Heading(string l) => l.StartsWith('#');
            static bool Item(string l) => l.StartsWith("- ") || l.StartsWith("* ") || System.Text.RegularExpressions.Regex.IsMatch(l, @"^\d+[.)] ");
            static List<string> Addresses(string s) =>
                System.Text.RegularExpressions.Regex.Matches(s, @"\]\(\s*([^)\s]+)").Select(m => m.Groups[1].Value).OrderBy(a => a, StringComparer.Ordinal).ToList();
            return Lines(english, Heading) == Lines(hindi, Heading)
                && Lines(english, Item) == Lines(hindi, Item)
                && Addresses(english).SequenceEqual(Addresses(hindi));
        }

        private async Task<string?> OnePieceAsync(string piece, bool markdown, string? titleInHindi, CancellationToken ct)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, "chat/completions");
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);
                request.Content = new StringContent(JsonSerializer.Serialize(new
                {
                    model = _model,
                    temperature = 0.2,
                    // Said outright: the service's own limit is far lower and cuts a long answer off in the middle.
                    max_completion_tokens = MaxAnswerTokens,
                    messages = new object[]
                    {
                        new { role = "system", content = Instructions(markdown, titleInHindi) },
                        new { role = "user", content = piece },
                    },
                }), Encoding.UTF8, "application/json");
                using var response = await _http.SendAsync(request, ct);
                if (!response.IsSuccessStatusCode)
                {
                    _logger.LogWarning("Hindi draft: the translation service answered {Status}", (int)response.StatusCode);
                    return null;
                }
                using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
                var choice = json.RootElement.GetProperty("choices")[0];
                var text = choice.GetProperty("message").GetProperty("content").GetString()?.Trim();
                if (string.IsNullOrWhiteSpace(text)) return null;
                // "length" means the answer ran out of room and stops mid-sentence.
                if (choice.TryGetProperty("finish_reason", out var why) && why.ValueKind == JsonValueKind.String && why.GetString() != "stop")
                {
                    _logger.LogWarning("Hindi draft: the answer was cut short ({Reason})", why.GetString());
                    return null;
                }
                if (markdown && !SameShape(piece, text))
                {
                    _logger.LogWarning("Hindi draft: a piece came back with its headings, list or links changed");
                    return null;
                }
                // A piece with real words in it must come back with Devanagari; an answer without any is not a translation. A piece that
                // is only a picture, an address or numbers has nothing to translate and may come back as it went.
                var hasWords = piece.Count(char.IsAsciiLetter) >= 40;
                return hasWords && !text.Any(c => c >= '\u0900' && c <= '\u097F') ? null : text;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Hindi draft: the translation call failed");
                return null;
            }
        }
    }
}
