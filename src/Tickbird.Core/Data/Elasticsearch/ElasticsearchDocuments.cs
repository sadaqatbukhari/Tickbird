using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Tickbird.Core.Data.Elasticsearch;

/// <summary>
/// Editing one document from a search result: which index the result came from, the columns of the edit form (the fields of
/// <c>_source</c> from the mapping), and turning the typed text back into a JSON document.
/// </summary>
public static class ElasticsearchDocuments
{
    /// <summary>The column holding the index of a hit (where an edit or delete goes).</summary>
    public const string IndexColumn = "_index";

    /// <summary>The column holding the id of a hit.</summary>
    public const string IdColumn = "_id";

    /// <summary>The prefix the results put before a <c>_source</c> field that has the name of a hit column.</summary>
    private const string SourcePrefix = "_source.";

    // GET or POST <target>/_search, with an optional query string. The target may not start with "_" (that is an API: _search, _all).
    private static readonly Regex SearchPath = new(@"^(?<target>[^/_?][^/?]*)/_search(?:\?.*)?$", RegexOptions.Compiled);

    /// <summary>
    /// The index, alias, data stream or pattern a query searches (<c>GET logs/_search</c> gives <c>logs</c>), or null when the
    /// query is not a search of named indices (SQL, which has no <c>_id</c>; aggregations of <c>_search</c> on everything; other APIs).
    /// </summary>
    public static string? FindSearchTarget(string? query)
    {
        if (string.IsNullOrWhiteSpace(query)) return null;
        ElasticsearchRequest request;
        try { request = ElasticsearchRequest.Parse(query); }
        catch (Exception ex) when (ex is FormatException or ArgumentException) { return null; }
        if (request.Kind != ElasticsearchQueryKind.Request || request.Method is not ("GET" or "POST")) return null;
        var match = SearchPath.Match(request.Path);
        return match.Success ? Uri.UnescapeDataString(match.Groups["target"].Value) : null;
    }

    /// <summary>True when a target names more than one index (a pattern or a list), so a new document has no single home.</summary>
    public static bool IsPattern(string target) => target.Contains('*') || target.Contains(',');

    /// <summary>
    /// The edit form of an index: <c>_index</c> and <c>_id</c> find the document (and cannot be changed), then every field of
    /// <c>_source</c> in the mapping, with its type. Sub-fields (<c>name.keyword</c>) are left out: they are not in the
    /// document. A nested field is one column, edited as a JSON array.
    /// </summary>
    public static RecordSchema SchemaOf(string target, JObject mappingResponse)
    {
        var columns = new List<RecordColumn> { new(IndexColumn, "index", IsKey: true), new(IdColumn, "id", IsKey: true) };
        var seen = new HashSet<string>(StringComparer.Ordinal) { IndexColumn, IdColumn };
        foreach (var index in mappingResponse.Properties())
            if (index.Value["mappings"]?["properties"] is JObject properties)
                AddSourceFields(properties, "", columns, seen);
        return new RecordSchema(target, columns, keyIsExact: true, keyIsFixed: true);
    }

    private static void AddSourceFields(JObject properties, string prefix, List<RecordColumn> into, HashSet<string> seen)
    {
        foreach (var property in properties.Properties())
        {
            if (property.Value is not JObject definition) continue;
            var name = prefix.Length == 0 ? property.Name : prefix + "." + property.Name;
            var type = (string?)definition["type"];
            if (type is "alias" or "runtime") continue;              // not stored in the document
            if (definition["properties"] is JObject children && type != "nested")
            {
                AddSourceFields(children, name, into, seen);
                continue;
            }
            // A field called _id or _index in the document is shown as _source._id (see ElasticsearchResults.FlattenHits).
            var column = seen.Contains(name) && name is IndexColumn or IdColumn ? SourcePrefix + name : name;
            if (seen.Add(column)) into.Add(new RecordColumn(column, type ?? "object"));
        }
    }

    /// <summary>The field of the document a column stands for (without the <c>_source.</c> prefix of a hit column name).</summary>
    public static string FieldOf(string column) =>
        column.StartsWith(SourcePrefix, StringComparison.Ordinal) ? column[SourcePrefix.Length..] : column;

    /// <summary>
    /// Turns the text typed for a field into the JSON value Elasticsearch stores: numbers and booleans for those types, a
    /// JSON array or object when the text is one (arrays are shown as JSON in the grid), and text otherwise. An empty box is null.
    /// </summary>
    public static JToken ToJson(string field, string? text, string? type)
    {
        if (text == null) return JValue.CreateNull();
        var trimmed = text.Trim();
        if ((trimmed.StartsWith('[') && trimmed.EndsWith(']')) || (trimmed.StartsWith('{') && trimmed.EndsWith('}')))
        {
            try { return ElasticsearchResults.Parse(trimmed); }
            catch (JsonException) when (type is not ("nested" or "object" or "flattened")) { /* plain text that looks like JSON */ }
            catch (JsonException) { throw new InvalidOperationException($"The value of {field} is not valid JSON."); }
        }
        try
        {
            switch (type)
            {
                case "long" or "integer" or "short" or "byte":
                    return new JValue(long.Parse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture));
                case "unsigned_long":
                    return new JValue(ulong.Parse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture));
                case "double" or "float" or "half_float" or "scaled_float":
                    return new JValue(double.Parse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture));
                case "boolean":
                    return new JValue(bool.Parse(trimmed));
                case "nested" or "object" or "flattened":
                    throw new InvalidOperationException($"Enter {field} as JSON ({(type == "nested" ? "an array of objects" : "an object")}).");
            }
        }
        catch (FormatException) { throw new InvalidOperationException($"\"{text}\" is not a valid {type} value for {field}."); }
        catch (OverflowException) { throw new InvalidOperationException($"\"{text}\" is too large for {field}."); }
        return new JValue(text);
    }

    /// <summary>
    /// A document from the typed values, by column name: dotted names become objects (<c>user.name</c> → <c>{"user":{"name":…}}</c>),
    /// and each value is read for the type of its column (see <see cref="ToJson"/>).
    /// </summary>
    public static JObject ToDocument(RecordSchema schema, IEnumerable<KeyValuePair<string, object?>> values)
    {
        var document = new JObject();
        foreach (var (column, value) in values)
        {
            var type = schema.Find(column)?.DataType;
            var field = FieldOf(column);
            var json = value is null or string ? ToJson(field, (string?)value, type) : JToken.FromObject(value);
            Set(document, field, json);
        }
        return document;
    }

    private static void Set(JObject document, string field, JToken value)
    {
        var parts = field.Split('.');
        var target = document;
        for (var i = 0; i < parts.Length - 1; i++)
        {
            if (target[parts[i]] is not JObject child)
            {
                child = new JObject();
                target[parts[i]] = child;
            }
            target = child;
        }
        target[parts[^1]] = value;
    }

    /// <summary>
    /// Why a name cannot be a new index (the rules of Elasticsearch: lower case, none of <c>\ / * ? " &lt; &gt; | , #</c> or
    /// spaces, not starting with <c>-</c>, <c>_</c> or <c>+</c>, at most 255 bytes), or null when it can.
    /// </summary>
    public static string? WhyNotIndexName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "Enter a name for the index.";
        if (name != name.ToLowerInvariant()) return "An index name must be lower case.";
        if (name is "." or "..") return "An index cannot be called . or ..";
        if (name[0] is '-' or '_' or '+') return "An index name cannot start with -, _ or +.";
        var bad = name.FirstOrDefault(c => c is '\\' or '/' or '*' or '?' or '"' or '<' or '>' or '|' or ',' or '#' or ':' || char.IsWhiteSpace(c));
        if (bad != default) return $"An index name cannot contain {(char.IsWhiteSpace(bad) ? "spaces" : bad.ToString())}.";
        if (Encoding.UTF8.GetByteCount(name) > 255) return "An index name can be at most 255 bytes long.";
        return null;
    }
}
