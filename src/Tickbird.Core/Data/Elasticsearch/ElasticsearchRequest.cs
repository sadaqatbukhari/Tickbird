using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Tickbird.Core.Data.Elasticsearch;

/// <summary>What the text of an Elasticsearch query tab asks for.</summary>
public enum ElasticsearchQueryKind
{
    /// <summary>A REST request: <c>GET my-index/_search</c> followed by an optional JSON body (Kibana Dev Tools style).</summary>
    Request,
    /// <summary>Elasticsearch SQL, run with the <c>_sql</c> endpoint.</summary>
    Sql
}

/// <summary>
/// One query of an Elasticsearch query tab. The editor accepts three forms:
/// <list type="bullet">
/// <item><c>GET my-index/_search</c> on the first line and a Query DSL body below it (any method and path);</item>
/// <item>a bare JSON body (<c>{ "query": ... }</c>), which is searched across all indices (<c>POST _search</c>);</item>
/// <item>anything else, which is SQL (<c>SELECT * FROM "my-index" LIMIT 10</c>).</item>
/// </list>
/// Lines starting with <c>#</c> or <c>//</c> before the request are comments.
/// </summary>
public sealed class ElasticsearchRequest
{
    private static readonly Regex RequestLine = new(@"^(GET|POST|PUT|DELETE|HEAD|PATCH)\s+(\S+)\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // FROM my-index, FROM "my-index", FROM `logs-*`, FROM a.b
    private static readonly Regex FromClause = new(@"\bFROM\s+(?:""(?<name>[^""]+)""|`(?<name>[^`]+)`|(?<name>[\w\-\.\*:,]+))",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private ElasticsearchRequest(ElasticsearchQueryKind kind, string method, string path, string? body, string text)
    {
        Kind = kind;
        Method = method;
        Path = path;
        Body = body;
        Text = text;
    }

    public ElasticsearchQueryKind Kind { get; }

    /// <summary>The HTTP method of a request (upper case). SQL is sent as POST.</summary>
    public string Method { get; }

    /// <summary>The path of a request, without a leading slash (<c>my-index/_search</c>). For SQL: <c>_sql</c>.</summary>
    public string Path { get; }

    /// <summary>The JSON body of a request, or null when it has none. For SQL, null (see <see cref="Text"/>).</summary>
    public string? Body { get; }

    /// <summary>The query as typed, without leading comments (the SQL statement for SQL).</summary>
    public string Text { get; }

    /// <summary>Reads the text of a query tab.</summary>
    public static ElasticsearchRequest Parse(string query)
    {
        if (string.IsNullOrWhiteSpace(query)) throw new ArgumentException("Enter a query.", nameof(query));
        var text = StripLeadingComments(query).Trim();
        if (text.Length == 0) throw new ArgumentException("Enter a query.", nameof(query));

        var newline = text.IndexOf('\n');
        var first = (newline < 0 ? text : text[..newline]).Trim();
        var match = RequestLine.Match(first);
        if (match.Success)
        {
            var body = newline < 0 ? null : text[(newline + 1)..].Trim();
            if (string.IsNullOrEmpty(body)) body = null;
            else ValidateJson(body);
            return new ElasticsearchRequest(ElasticsearchQueryKind.Request, match.Groups[1].Value.ToUpperInvariant(),
                match.Groups[2].Value.TrimStart('/'), body, text);
        }

        if (text.StartsWith('{'))
        {
            ValidateJson(text);
            return new ElasticsearchRequest(ElasticsearchQueryKind.Request, "POST", "_search", text, text);
        }

        return new ElasticsearchRequest(ElasticsearchQueryKind.Sql, "POST", "_sql", null, CleanSql(text));
    }

    /// <summary>The SQL as Elasticsearch accepts it: without a trailing semicolon.</summary>
    public static string CleanSql(string sql) => sql.Trim().TrimEnd(';').TrimEnd();

    /// <summary>
    /// The index (or pattern, alias or data stream) named after FROM in a SQL query, or null. Used to put the translated
    /// Query DSL under <c>GET index/_search</c>.
    /// </summary>
    public static string? FindIndex(string sql)
    {
        var match = FromClause.Match(sql ?? "");
        return match.Success ? match.Groups["name"].Value : null;
    }

    /// <summary>
    /// The editor text for a translated SQL query: <c>GET index/_search</c> and the Query DSL, indented. Reading it back with
    /// <see cref="Parse"/> gives a search request on the same index.
    /// </summary>
    public static string FormatSearch(string? index, string dslJson)
    {
        // Lines end with \n like the rest of the request; Newtonsoft indents with the platform's line ending.
        var body = JToken.Parse(dslJson).ToString(Formatting.Indented).Replace("\r\n", "\n");
        var path = string.IsNullOrWhiteSpace(index) ? "_search" : ElasticsearchClient.EscapePath(index) + "/_search";
        return "GET " + path + "\n" + body;
    }

    private static void ValidateJson(string body)
    {
        try
        {
            // An ndjson body (_bulk, _msearch) has one JSON value per line; each must be valid.
            using var reader = new JsonTextReader(new StringReader(body)) { SupportMultipleContent = true };
            while (reader.Read())
            {
                if (reader.TokenType == JsonToken.Comment) continue;
                JToken.ReadFrom(reader);          // throws on a value that is cut off
            }
        }
        catch (JsonReaderException ex)
        {
            throw new FormatException("The request body is not valid JSON: " + ex.Message, ex);
        }
    }

    private static string StripLeadingComments(string query)
    {
        var lines = query.Replace("\r\n", "\n").Split('\n');
        var start = 0;
        while (start < lines.Length)
        {
            var line = lines[start].Trim();
            if (line.Length == 0 || line.StartsWith('#') || line.StartsWith("//", StringComparison.Ordinal) || line.StartsWith("--", StringComparison.Ordinal))
                start++;
            else break;
        }
        return string.Join("\n", lines.Skip(start));
    }
}
