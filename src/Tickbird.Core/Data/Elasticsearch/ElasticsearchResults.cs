using System.Globalization;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Tickbird.Core.Data.Elasticsearch;

/// <summary>
/// Turns Elasticsearch responses into the result tables the grid, chart, map and export show. Every function is pure
/// (JSON in, <see cref="ResultSeries"/> out), so tests need no server.
/// </summary>
public static class ElasticsearchResults
{
    /// <summary>The columns every document row starts with.</summary>
    public static readonly IReadOnlyList<string> HitColumns = new[] { "_index", "_id", "_score" };

    private static readonly Regex IsoDateTime = new(
        @"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}(:\d{2}(\.\d{1,9})?)?(Z|[+\-]\d{2}:?\d{2})$", RegexOptions.Compiled);

    /// <summary>Reads JSON without turning strings into dates (the flattening decides that) and keeps big numbers exact.</summary>
    public static JToken Parse(string json)
    {
        using var reader = new JsonTextReader(new StringReader(json))
        {
            DateParseHandling = DateParseHandling.None,
            FloatParseHandling = FloatParseHandling.Double
        };
        return JToken.ReadFrom(reader);
    }

    /// <summary>
    /// The tables of any response: the documents of a search (and one table per aggregation), the rows of a SQL query, a
    /// table for a JSON array of objects (<c>_cat/indices?format=json</c>), or property / value rows for anything else.
    /// </summary>
    public static IReadOnlyList<ResultSeries> FromResponse(string json, string? name = null)
    {
        if (string.IsNullOrWhiteSpace(json)) return Array.Empty<ResultSeries>();
        var token = Parse(json);
        if (token is JObject obj)
        {
            if (obj["hits"] is JObject) return FromSearch(obj, name);
            if (obj["columns"] is JArray && obj["rows"] is JArray) return new[] { FromSql(obj) };
            if (obj["responses"] is JArray responses)           // _msearch
                return responses.OfType<JObject>().SelectMany((r, i) => FromSearch(r, $"{name ?? "search"} {i + 1}")).ToList();
            return new[] { Properties(obj, name) };
        }
        if (token is JArray array) return new[] { FromArray(array, name) };
        return new[] { new ResultSeries(name, new List<string> { "value" }, new Dictionary<string, string>(),
            new List<IList<object>> { new List<object> { ToValue(token) } }) };
    }

    /// <summary>
    /// The documents of a search response: <c>_index</c>, <c>_id</c>, <c>_score</c>, then the <c>_source</c> fields flattened
    /// into dotted names (<c>host.name</c>) in the order they are first seen. Fields that only some documents have are blank
    /// in the others. Aggregations follow as one table each.
    /// </summary>
    public static IReadOnlyList<ResultSeries> FromSearch(JObject response, string? name = null)
    {
        var result = new List<ResultSeries>();
        var hits = response["hits"]?["hits"] as JArray ?? new JArray();
        var aggregations = response["aggregations"] as JObject;
        // A size: 0 search that only aggregates shows the aggregations alone.
        if (hits.Count > 0 || aggregations == null) result.Add(FlattenHits(hits, name ?? SearchName(response)));
        if (aggregations != null) result.AddRange(FromAggregations(aggregations));
        return result;
    }

    /// <summary>The table name of a search: how many documents matched.</summary>
    private static string SearchName(JObject response)
    {
        var total = response["hits"]?["total"];
        var count = total is JObject t ? t["value"]?.ToString() : total?.ToString();
        var relation = total is JObject r && (string?)r["relation"] == "gte" ? "+" : "";
        return string.IsNullOrEmpty(count) ? "hits" : $"hits ({count}{relation} total)";
    }

    /// <summary>Documents as rows. <paramref name="hits"/> is the <c>hits.hits</c> array of a search.</summary>
    public static ResultSeries FlattenHits(JArray hits, string? name = "hits")
    {
        var columns = new List<string>(HitColumns);
        var index = HitColumns.Select((c, i) => (c, i)).ToDictionary(p => p.c, p => p.i, StringComparer.Ordinal);
        var rows = new List<Dictionary<string, object?>>();
        foreach (var hit in hits.OfType<JObject>())
        {
            var row = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["_index"] = (string?)hit["_index"],
                ["_id"] = (string?)hit["_id"],
                ["_score"] = hit["_score"] is JValue { Type: not JTokenType.Null } score ? ToValue(score) : null
            };
            var fields = new List<KeyValuePair<string, object?>>();
            if (hit["_source"] is JObject source) Flatten(source, "", fields);
            // "fields" (docvalue_fields, runtime fields, stored fields) when there is no _source, or extra ones besides it.
            if (hit["fields"] is JObject extra)
                foreach (var property in extra.Properties())
                    if (!fields.Any(f => f.Key == property.Name))
                        fields.Add(new(property.Name, property.Value is JArray { Count: 1 } single ? ToValue(single[0]) : ToValue(property.Value)));
            foreach (var (key, value) in fields)
            {
                var column = HitColumns.Contains(key) ? "_source." + key : key;
                if (!index.ContainsKey(column)) { index[column] = columns.Count; columns.Add(column); }
                row[column] = value;
            }
            rows.Add(row);
        }
        var values = rows.Select(r => (IList<object>)columns.Select(c => r.TryGetValue(c, out var v) ? v! : null!).ToList()).ToList();
        return new ResultSeries(name, columns, new Dictionary<string, string>(), values);
    }

    /// <summary>
    /// Flattens a JSON object into dotted names: <c>{"host":{"name":"a"}}</c> gives <c>host.name = a</c>. Arrays are kept
    /// as one value, written as compact JSON (<c>["a","b"]</c>), because their items have no column of their own.
    /// </summary>
    public static void Flatten(JObject source, string prefix, List<KeyValuePair<string, object?>> into)
    {
        foreach (var property in source.Properties())
        {
            var key = prefix.Length == 0 ? property.Name : prefix + "." + property.Name;
            if (property.Value is JObject child && child.HasValues) Flatten(child, key, into);
            else into.Add(new(key, ToValue(property.Value)));
        }
    }

    /// <summary>
    /// A JSON value as a grid value: numbers, booleans and text as themselves, ISO 8601 date-times as UTC
    /// <see cref="DateTime"/> (so the chart has a time axis), null as null, arrays and objects as compact JSON.
    /// </summary>
    public static object? ToValue(JToken? token)
    {
        switch (token)
        {
            case null: return null;
            case JValue { Type: JTokenType.Null or JTokenType.Undefined }: return null;
            case JValue { Type: JTokenType.String } text:
                var s = (string)text!;
                return LooksLikeDate(s) && TryParseDate(s, out var date) ? date : s;
            case JValue { Type: JTokenType.Date } date2: return ToUtc((DateTime)date2);
            case JValue value: return value.Value;
            case JObject { HasValues: false }: return "{}";
            default: return token.ToString(Formatting.None);
        }
    }

    private static bool LooksLikeDate(string text) => text.Length is >= 16 and <= 40 && IsoDateTime.IsMatch(text);

    private static bool TryParseDate(string text, out DateTime utc)
    {
        if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var offset))
        {
            utc = offset.UtcDateTime;
            return true;
        }
        utc = default;
        return false;
    }

    private static DateTime ToUtc(DateTime value) =>
        value.Kind == DateTimeKind.Utc ? value : value.Kind == DateTimeKind.Local ? value.ToUniversalTime() : DateTime.SpecifyKind(value, DateTimeKind.Utc);

    /// <summary>
    /// A SQL response (<c>_sql?format=json</c>): its columns and rows. Columns of type <c>datetime</c> become UTC
    /// <see cref="DateTime"/> values.
    /// </summary>
    public static ResultSeries FromSql(JObject response, IEnumerable<JArray>? moreRows = null)
    {
        var columns = (response["columns"] as JArray ?? new JArray()).OfType<JObject>().ToList();
        var names = columns.Select(c => (string?)c["name"] ?? "").ToList();
        var dates = columns.Select(c => ((string?)c["type"])?.StartsWith("date", StringComparison.OrdinalIgnoreCase) == true).ToList();
        var values = new List<IList<object>>();
        void Add(JArray? rows)
        {
            foreach (var row in (rows ?? new JArray()).OfType<JArray>())
                values.Add(row.Select((cell, i) =>
                {
                    var value = ToValue(cell);
                    if (i < dates.Count && dates[i] && value is string text && TryParseDate(text, out var date)) return date;
                    return value!;
                }).ToList());
        }
        Add(response["rows"] as JArray);
        foreach (var page in moreRows ?? Enumerable.Empty<JArray>()) Add(page);
        return new ResultSeries(null, names, new Dictionary<string, string>(), values);
    }

    /// <summary>
    /// One table per aggregation. A bucket aggregation (<c>terms</c>, <c>date_histogram</c>...) gives a row per bucket with its
    /// key, <c>doc_count</c> and the value of each metric below it; metric aggregations at the top level are gathered into one
    /// row (<c>metrics</c>).
    /// </summary>
    public static IReadOnlyList<ResultSeries> FromAggregations(JObject aggregations)
    {
        var result = new List<ResultSeries>();
        var metrics = new List<KeyValuePair<string, object?>>();
        foreach (var property in aggregations.Properties())
        {
            if (property.Value is not JObject aggregation) continue;
            if (Buckets(aggregation) is { } buckets) result.Add(FromBuckets(property.Name, buckets));
            else Metric(property.Name, aggregation, metrics);
        }
        if (metrics.Count > 0)
            result.Insert(0, new ResultSeries("metrics", metrics.Select(m => m.Key).ToList(), new Dictionary<string, string>(),
                new List<IList<object>> { metrics.Select(m => m.Value!).ToList() }));
        return result;
    }

    private static IEnumerable<(string? Key, JObject Bucket)>? Buckets(JObject aggregation)
    {
        return aggregation["buckets"] switch
        {
            JArray array => array.OfType<JObject>().Select(b => ((string?)null, b)),
            JObject keyed => keyed.Properties().Where(p => p.Value is JObject).Select(p => ((string?)p.Name, (JObject)p.Value)),
            _ => null
        };
    }

    private static ResultSeries FromBuckets(string name, IEnumerable<(string? Key, JObject Bucket)> buckets)
    {
        var columns = new List<string> { "key", "doc_count" };
        var rows = new List<Dictionary<string, object?>>();
        foreach (var (keyName, bucket) in buckets)
        {
            var row = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                // A date_histogram has key (epoch milliseconds) and key_as_string; the text reads better and becomes a date.
                ["key"] = keyName ?? ToValue(bucket["key_as_string"] ?? bucket["key"]),
                ["doc_count"] = ToValue(bucket["doc_count"])
            };
            var metrics = new List<KeyValuePair<string, object?>>();
            foreach (var property in bucket.Properties())
            {
                if (property.Name is "key" or "key_as_string" or "doc_count" or "from" or "to" or "from_as_string" or "to_as_string") continue;
                if (property.Value is JObject sub)
                {
                    if (Buckets(sub) is { } nested)
                        metrics.Add(new(property.Name, sub["buckets"]!.ToString(Formatting.None)));   // a nested bucket list stays one cell
                    else Metric(property.Name, sub, metrics);
                }
            }
            foreach (var (key, value) in metrics)
            {
                if (!columns.Contains(key)) columns.Add(key);
                row[key] = value;
            }
            rows.Add(row);
        }
        var values = rows.Select(r => (IList<object>)columns.Select(c => r.TryGetValue(c, out var v) ? v! : null!).ToList()).ToList();
        return new ResultSeries(name, columns, new Dictionary<string, string>(), values);
    }

    /// <summary>The values of a metric aggregation: <c>value</c> (avg, sum, cardinality...), or each number of a multi-value one (stats, percentiles).</summary>
    private static void Metric(string name, JObject aggregation, List<KeyValuePair<string, object?>> into)
    {
        if (aggregation.ContainsKey("value"))
        {
            into.Add(new(name, ToValue(aggregation["value_as_string"] ?? aggregation["value"])));
            return;
        }
        if (aggregation["values"] is JObject values)                     // percentiles
        {
            foreach (var p in values.Properties()) into.Add(new($"{name}.{p.Name}", ToValue(p.Value)));
            return;
        }
        if (aggregation["hits"] is JObject topHits)                       // top_hits
        {
            into.Add(new(name, (topHits["hits"] ?? new JArray()).ToString(Formatting.None)));
            return;
        }
        var flat = new List<KeyValuePair<string, object?>>();
        Flatten(aggregation, name, flat);
        into.AddRange(flat.Where(f => !f.Key.EndsWith("_as_string", StringComparison.Ordinal)));
    }

    /// <summary>A table for a JSON array: one row per object with its flattened fields, or one <c>value</c> column for plain values.</summary>
    public static ResultSeries FromArray(JArray array, string? name = null)
    {
        if (array.Count > 0 && array.All(t => t is JObject))
        {
            var columns = new List<string>();
            var rows = new List<Dictionary<string, object?>>();
            foreach (var item in array.OfType<JObject>())
            {
                var fields = new List<KeyValuePair<string, object?>>();
                Flatten(item, "", fields);
                var row = new Dictionary<string, object?>(StringComparer.Ordinal);
                foreach (var (key, value) in fields)
                {
                    if (!columns.Contains(key)) columns.Add(key);
                    row[key] = value;
                }
                rows.Add(row);
            }
            return new ResultSeries(name, columns, new Dictionary<string, string>(),
                rows.Select(r => (IList<object>)columns.Select(c => r.TryGetValue(c, out var v) ? v! : null!).ToList()).ToList());
        }
        return new ResultSeries(name, new List<string> { "value" }, new Dictionary<string, string>(),
            array.Select(t => (IList<object>)new List<object> { ToValue(t)! }).ToList());
    }

    /// <summary>Any other response (cluster health, an index created...) as property / value rows.</summary>
    public static ResultSeries Properties(JObject obj, string? name = null)
    {
        var fields = new List<KeyValuePair<string, object?>>();
        Flatten(obj, "", fields);
        return new ResultSeries(name, new List<string> { "property", "value" }, new Dictionary<string, string>(),
            fields.Select(f => (IList<object>)new List<object> { f.Key, f.Value! }).ToList());
    }

    /// <summary>
    /// The fields of a mapping response (<c>GET index/_mapping</c>) as name and type, with objects flattened into dotted
    /// names and multi-fields included (<c>name.keyword</c>). Several indices (an alias, a pattern, a data stream) are merged;
    /// the first type seen for a field wins.
    /// </summary>
    public static IReadOnlyList<FieldKey> MappingFields(JObject mappingResponse, IEnumerable<string>? onlyIndices = null)
    {
        var wanted = onlyIndices == null ? null : new HashSet<string>(onlyIndices, StringComparer.Ordinal);
        var fields = new List<FieldKey>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var index in mappingResponse.Properties())
        {
            if (wanted != null && !wanted.Contains(index.Name)) continue;
            var properties = index.Value["mappings"]?["properties"] as JObject;
            if (properties != null) AddMappingFields(properties, "", fields, seen);
        }
        return fields;
    }

    private static void AddMappingFields(JObject properties, string prefix, List<FieldKey> into, HashSet<string> seen)
    {
        foreach (var property in properties.Properties())
        {
            if (property.Value is not JObject definition) continue;
            var name = prefix.Length == 0 ? property.Name : prefix + "." + property.Name;
            var type = (string?)definition["type"];
            if (definition["properties"] is JObject children)
            {
                // object (no "type") and nested fields: list their children; a nested field itself is listed too.
                if (type == "nested" && seen.Add(name)) into.Add(new FieldKey(name, "nested"));
                AddMappingFields(children, name, into, seen);
                continue;
            }
            if (seen.Add(name)) into.Add(new FieldKey(name, type ?? "object"));
            if (definition["fields"] is JObject multi)
                foreach (var sub in multi.Properties())
                    if (sub.Value is JObject subDefinition && seen.Add(name + "." + sub.Name))
                        into.Add(new FieldKey(name + "." + sub.Name, (string?)subDefinition["type"] ?? "object"));
        }
    }

    /// <summary>Field types whose values are whole words that can be grouped (the "tags" of IntelliSense and Show Keyword Fields).</summary>
    public static bool IsKeywordType(string? type) =>
        type is "keyword" or "constant_keyword" or "wildcard" or "ip" or "boolean";

    /// <summary>
    /// The message of an error response: <c>type: reason</c> of the root cause (<c>index_not_found_exception: no such index
    /// [x]</c>), or the body itself when it is not an Elasticsearch error.
    /// </summary>
    public static string ErrorMessage(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return "No response body.";
        try
        {
            var token = Parse(body);
            if (token is JObject obj && obj["error"] is { } error)
            {
                if (error.Type == JTokenType.String) return (string)error!;
                var cause = (error["root_cause"] as JArray)?.FirstOrDefault() as JObject ?? error as JObject;
                var type = (string?)cause?["type"] ?? (string?)error["type"];
                var reason = (string?)cause?["reason"] ?? (string?)error["reason"];
                // A caused_by often says more than the root cause of a search failure (a script error, a bad query).
                var causedBy = (string?)error["caused_by"]?["reason"];
                var message = string.IsNullOrEmpty(type) ? reason ?? body : $"{type}: {reason}";
                return causedBy != null && causedBy != reason ? $"{message} ({causedBy})" : message;
            }
        }
        catch (JsonException) { }
        return body.Length > 2000 ? body[..2000] + "…" : body;
    }
}
