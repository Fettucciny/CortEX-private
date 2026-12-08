using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CortEX.Services.Translation;

public sealed class TranslationFailure : Exception
{
    public bool IsNetwork { get; }
    public TranslationFailure(string message, bool network = false) : base(message) { IsNetwork = network; }
}

/// Translation through the self-hosted server (Ollama serving SakuraLLM, OpenAI-compatible
/// /v1/chat/completions). Sakura's fixed format: a glossary header, then one line per bubble in,
/// one translated line per bubble out. Japanese → Simplified Chinese (Traditional by conversion).
public static class ServerTranslator
{
    public sealed record Config(Uri BaseUrl, string Model, string Glossary);

    public const string DefaultUrl = "http://192.168.50.250:11434";
    public const string DefaultModel = "cortex-translate";

    /// Sakura's system prompt, verbatim from the model card (also built into the server alias).
    public const string SystemPrompt = "你是一个视觉小说翻译模型，可以通顺地使用给定的术语表以指定的风格将日文翻译成简体中文，并联系上下文正确使用人称代词，注意不要混淆使役态和被动态的主语和宾语，不要擅自添加原文中没有的特殊符号，也不要擅自增加或减少换行。";

    internal static readonly HttpClient Http = new() { Timeout = Timeout.InfiniteTimeSpan };

    public static bool IsEnabled => Settings.GetString(Keys.TranslationEngine) == "server";

    public static bool Handles(string source, string target) =>
        IsEnabled && source.StartsWith("ja") && target.StartsWith("zh");

    public static Uri? ParseBase(string raw)
    {
        raw = raw.Trim().TrimEnd('/');
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var u)) return null;
        return u.Scheme is "http" or "https" && !string.IsNullOrEmpty(u.Host) ? u : null;
    }

    public static Config? Current()
    {
        var url = ParseBase(Settings.GetString(Keys.TranslationServerURL, DefaultUrl));
        if (url is null) return null;
        var model = Settings.GetString(Keys.TranslationServerModel, DefaultModel).Trim();
        return new Config(url, model.Length == 0 ? DefaultModel : model, Settings.GetString(Keys.TranslationGlossary));
    }

    /// Quick check that the server answers (Ollama's GET /api/version), 3 s limit.
    public static async Task<bool> IsReachable(Config s)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            using var r = await Http.GetAsync(new Uri(s.BaseUrl, "api/version"), cts.Token);
            return r.IsSuccessStatusCode;
        }
        catch { return false; }
    }

    private static string UserMessage(IReadOnlyList<string> lines, string glossary, string? history)
    {
        var terms = string.Join("\n", glossary.Split('\n', '\r')
            .Select(l => l.Trim()).Where(l => l.Contains("->")));
        var sb = new StringBuilder();
        if (!string.IsNullOrEmpty(history)) sb.Append("历史翻译：").Append(history).Append('\n');
        sb.Append("参考以下术语表（可为空，格式为src->dst #备注）：\n").Append(terms).Append('\n');
        sb.Append("根据以上术语表的对应关系和备注，结合历史剧情和上下文，将下面的文本从日文翻译成简体中文：\n");
        sb.Append(string.Join("\n", lines));
        return sb.ToString();
    }

    private static async Task<string> Complete(Config s, string user, CancellationToken ct)
    {
        var body = new JsonObject
        {
            ["model"] = s.Model,
            ["stream"] = false,
            ["temperature"] = 0.3,
            ["top_p"] = 0.8,
            ["messages"] = new JsonArray
            {
                new JsonObject { ["role"] = "system", ["content"] = SystemPrompt },
                new JsonObject { ["role"] = "user", ["content"] = user },
            },
        };
        HttpResponseMessage resp;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(45)); // first page after the server unloads the model takes ~7 s
        try
        {
            resp = await Http.PostAsync(new Uri(s.BaseUrl, "v1/chat/completions"),
                new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"), cts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TranslationFailure("Server unreachable (timed out)", network: true);
        }
        catch (HttpRequestException e)
        {
            throw new TranslationFailure($"Server unreachable ({e.Message})", network: true);
        }
        using (resp)
        {
            var text = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
                throw new TranslationFailure($"Server error HTTP {(int)resp.StatusCode}: {text[..Math.Min(160, text.Length)]}");
            try
            {
                var json = JsonNode.Parse(text);
                return json?["choices"]?[0]?["message"]?["content"]?.GetValue<string>()
                       ?? throw new TranslationFailure("Unexpected reply from the server");
            }
            catch (JsonException) { throw new TranslationFailure("Unexpected reply from the server"); }
        }
    }

    private static List<string> Lines(string reply)
    {
        // in case a thinking model is behind the alias
        while (true)
        {
            var open = reply.IndexOf("<think>", StringComparison.Ordinal);
            if (open < 0) break;
            var close = reply.IndexOf("</think>", open, StringComparison.Ordinal);
            if (close < 0) break;
            reply = reply.Remove(open, close + "</think>".Length - open);
        }
        return reply.Split('\n', '\r').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
    }

    /// One translation per bubble, same order (Simplified Chinese). Whole page with the previous page
    /// as context first; if the line count doesn't match, the page again without context, then bubble
    /// by bubble.
    public static async Task<List<string>> Translate(IReadOnlyList<string> bubbles, string? history, Config s,
                                                     CancellationToken ct = default)
    {
        var input = bubbles.Select(b => b.Replace("\r", "").Replace("\n", "")).ToList();
        if (input.Count == 0) return [];
        var attempts = new List<string?> { null };
        if (!string.IsNullOrEmpty(history)) attempts.Insert(0, history);
        foreach (var h in attempts)
        {
            var output = Lines(await Complete(s, UserMessage(input, s.Glossary, h), ct));
            if (output.Count == input.Count) return output;
            LogManager.Shared.Log("Translation", $"server: {output.Count} lines for {input.Count} bubbles (history: {h != null})");
        }
        if (input.Count <= 1) throw new TranslationFailure($"Server returned 0 lines for {input.Count} bubbles");
        var result = new List<string>();
        foreach (var line in input)
            result.Add(string.Concat(Lines(await Complete(s, UserMessage([line], s.Glossary, null), ct))));
        return result;
    }

    /// Simplified → Traditional characters (Windows NLS LCMapStringEx).
    public static string ToTraditional(string s) => ChineseConvert.ToTraditional(s);
}
