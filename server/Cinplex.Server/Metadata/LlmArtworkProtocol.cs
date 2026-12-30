using System.Text.Json;

namespace Cinplex.Server.Metadata;

internal sealed record ArtworkAnswer(int[]? Ranking, Problem? Problem = null, string? Evaluation = null);

internal sealed record SelectionRequest(string Model, string Protocol, string Effort, string BodyHash);

// Классификация и рейтинг в одном запросе без истории распознавания, поиска и инструментов.
// Порядок кодов соответствует уже перемешанному списку готовых макетов.
internal sealed class LlmArtworkProtocol(string title, bool series, int? year, bool logo, byte[][] previews,
    int standardBackdropIndex = -1)
{
    internal const string Designer = "Designer-v5";
    internal const string Logo = "Logo-v3";
    private static readonly string DesignerText = Prompt(Designer);
    private static readonly string LogoText = Prompt(Logo);
    private static readonly string[] Grades = ["Подходит", "С оговоркой", "Не подходит"];
    private static readonly string[] Kinds = ["Арт", "Символ", "Кадр"];
    private readonly string[] codes = Enumerable.Range(1, previews.Length).Select(i => (logo ? "L" : "B") + i).ToArray();

    private static string Prompt(string name)
    {
        using var stream = typeof(LlmArtworkProtocol).Assembly.GetManifestResourceStream($"Artwork.{name}.txt")!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().Trim();
    }

    private object Schema()
    {
        static object Fields(Dictionary<string, object> properties) =>
            new { type = "object", properties, required = properties.Keys.ToArray(), additionalProperties = false };
        var review = Fields(new()
        {
            [logo ? "readable" : "kind"] = logo ? new { type = "boolean" } : new { type = "string", @enum = Kinds },
            ["fit"] = new { type = "string", @enum = Grades },
            ["note"] = new { type = "string" }
        });
        var item = Fields(new()
        {
            ["code"] = new { type = "string", @enum = codes },
            ["reason"] = new { type = "string" }
        });
        return Fields(new()
        {
            ["reviews"] = Fields(codes.ToDictionary(code => code, _ => review)),
            ["ranking"] = new { type = "array", minItems = 0, maxItems = 3, items = item }
        });
    }

    internal object Body(string model, bool chat, string effort)
    {
        if (previews.Length < 1 || previews.Length > (logo ? 6 : 14))
            throw new ArgumentOutOfRangeException(nameof(previews));
        if (standardBackdropIndex < -1 || standardBackdropIndex >= previews.Length || logo && standardBackdropIndex >= 0)
            throw new ArgumentOutOfRangeException(nameof(standardBackdropIndex));
        var instructions = logo ? LogoText : DesignerText;
        if (standardBackdropIndex >= 0)
            instructions += $"\n\nСтандартный фон — {codes[standardBackdropIndex]}.";
        var schema = Schema();
        var content = new List<object>();
        void Text(string text) => content.Add(new { type = chat ? "text" : "input_text", text });
        var date = year.HasValue ? $", {year}" : "";
        Text($"{(series ? "Сериал" : "Фильм")} «{title}»{date}. Выбери {(logo ? "логотип названия" : "фон")}.");
        for (var i = 0; i < codes.Length; i++)
        {
            Text(codes[i]);
            var url = "data:image/jpeg;base64," + Convert.ToBase64String(previews[i]);
            content.Add(chat ? new { type = "image_url", image_url = new { url } }
                : new { type = "input_image", image_url = url });
        }
        var user = new { role = "user", content };
        if (chat)
        {
            var system = instructions + "\nВерни только JSON по схеме " + JsonSerializer.Serialize(schema);
            return new Dictionary<string, object>
            {
                ["model"] = model,
                ["messages"] = new object[] { new { role = "system", content = system }, user },
                ["response_format"] = new { type = "json_object" },
                ["reasoning_effort"] = effort,
                [model.StartsWith("gpt-6", StringComparison.Ordinal) ? "max_completion_tokens" : "max_tokens"] = 16384
            };
        }
        return new
        {
            model,
            reasoning = new { effort },
            store = false,
            instructions,
            input = new[] { user },
            max_output_tokens = 16384,
            text = new { format = new { type = "json_schema", name = logo ? "logos" : "backdrops", strict = true, schema } }
        };
    }

    internal ArtworkAnswer Receive(byte[] bytes, bool chat)
    {
        var invalid = new ArtworkAnswer(null, Problem.InvalidResponse);
        try
        {
            using var envelope = JsonDocument.Parse(bytes, LlmProtocol.Options);
            var root = envelope.RootElement;
            string? text;
            if (chat)
            {
                var choice = root.GetProperty("choices").EnumerateArray().Single();
                if (choice.GetProperty("finish_reason").GetString() != "stop")
                    return invalid;
                text = choice.GetProperty("message").GetProperty("content").GetString();
            }
            else
            {
                if (root.GetProperty("status").GetString() != "completed")
                    return invalid;
                var message = root.GetProperty("output").EnumerateArray()
                    .Where(x => x.GetProperty("type").GetString() != "reasoning").Single();
                if (message.GetProperty("type").GetString() != "message")
                    return invalid;
                var part = message.GetProperty("content").EnumerateArray().Single();
                if (part.GetProperty("type").GetString() != "output_text")
                    return invalid;
                text = part.GetProperty("text").GetString();
            }
            using var answer = JsonDocument.Parse(text ?? "", LlmProtocol.Options);
            var reviews = answer.RootElement.GetProperty("reviews");
            var places = answer.RootElement.GetProperty("ranking").EnumerateArray().ToArray();
            if (answer.RootElement.EnumerateObject().Count() != 2 || reviews.EnumerateObject().Count() != codes.Length ||
                places.Length > 3)
                return invalid;
            var eligible = new Dictionary<int, int>();
            var frames = new HashSet<int>();
            for (var i = 0; i < codes.Length; i++)
            {
                var review = reviews.GetProperty(codes[i]);
                var grade = Array.IndexOf(Grades, review.GetProperty("fit").GetString());
                if (review.EnumerateObject().Count() != 3 || grade < 0 ||
                    string.IsNullOrWhiteSpace(review.GetProperty("note").GetString()))
                    return invalid;
                if (logo)
                {
                    if (!review.GetProperty("readable").GetBoolean() && grade != 2)
                        return invalid;
                }
                else
                {
                    var kind = review.GetProperty("kind").GetString();
                    if (!Kinds.Contains(kind))
                        return invalid;
                    if (kind == "Кадр")
                        frames.Add(i);
                }
                if (grade < 2)
                    eligible.Add(i, grade);
            }
            if ((eligible.Count == 0) != (places.Length == 0))
                return invalid;
            if (eligible.Keys.Any(i => !frames.Contains(i)))
            {
                foreach (var i in frames)
                    if (i != standardBackdropIndex)
                        eligible.Remove(i);
            }
            else if (!logo && places.Length > 1)
                return invalid;
            var ranking = new List<int>();
            foreach (var place in places)
            {
                var index = Array.IndexOf(codes, place.GetProperty("code").GetString());
                if (place.EnumerateObject().Count() != 2 || string.IsNullOrWhiteSpace(place.GetProperty("reason").GetString()) ||
                    !eligible.Remove(index, out var grade) || logo && eligible.Values.Any(other => other < grade))
                    return invalid;
                ranking.Add(index);
            }
            // Сохраняем только прошедшие проверку reviews и ranking.
            // Конверт сервиса, внутренние рассуждения и заголовки не нужны.
            return new(ranking.ToArray(), Evaluation: answer.RootElement.GetRawText());
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return invalid;
        }
    }
}
