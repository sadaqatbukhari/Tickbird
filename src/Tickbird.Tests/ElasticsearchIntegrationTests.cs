using Newtonsoft.Json.Linq;
using Tickbird.Core.Data;
using Tickbird.Core.Providers;

namespace Tickbird.Tests;

/// <summary>
/// Runs the Elasticsearch client against a real server. It does nothing unless TICKBIRD_ES_HOST is set, so the normal test
/// run needs no server. To run it:
/// <code>
/// docker run -d --name tickbird-es -p 9200:9200 -e discovery.type=single-node -e xpack.security.enabled=false docker.elastic.co/elasticsearch/elasticsearch:8.15.0
/// set TICKBIRD_ES_HOST=localhost
/// dotnet test src/Tickbird.Tests --filter ElasticsearchIntegrationTests
/// </code>
/// Optional: TICKBIRD_ES_PORT (9200), TICKBIRD_ES_SSL (true for https; certificates are not checked), TICKBIRD_ES_USER and
/// TICKBIRD_ES_PASSWORD, or TICKBIRD_ES_API_KEY. It creates and deletes its own index and alias, named tickbird_it_*.
/// </summary>
public class ElasticsearchIntegrationTests
{
    private static ElasticsearchClient? Connect()
    {
        var host = Environment.GetEnvironmentVariable("TICKBIRD_ES_HOST");
        if (string.IsNullOrEmpty(host)) return null;
        var port = ushort.Parse(Environment.GetEnvironmentVariable("TICKBIRD_ES_PORT") ?? "9200");
        var ssl = string.Equals(Environment.GetEnvironmentVariable("TICKBIRD_ES_SSL"), "true", StringComparison.OrdinalIgnoreCase);
        return new ElasticsearchClient(new DatabaseConnection("it", "integration", host, port,
            Environment.GetEnvironmentVariable("TICKBIRD_ES_USER"), Environment.GetEnvironmentVariable("TICKBIRD_ES_PASSWORD"), ssl, null,
            InfluxDbServerVersion.InfluxDb1, Environment.GetEnvironmentVariable("TICKBIRD_ES_API_KEY"))
        {
            Kind = DatabaseKind.Elasticsearch,
            SkipTlsVerify = true
        });
    }

    [Fact]
    public async Task EverythingTheUiDoes_WorksOnARealServer()
    {
        using var client = Connect();
        if (client == null) return;

        var ping = await client.PingAsync();
        Assert.True(ping.Success);
        Assert.Equal(new[] { "Indices", "Aliases", "Data Streams" }, await client.GetDatabaseNamesAsync());

        var index = "tickbird_it_" + Guid.NewGuid().ToString("N")[..8];
        var alias = index + "_alias";
        try
        {
            await client.QueryAsync("Indices", $$"""
                PUT {{index}}
                { "mappings": { "properties": { "@timestamp": { "type": "date" }, "host": { "properties": { "name": { "type": "keyword" } } },
                                                "bytes": { "type": "long" }, "message": { "type": "text" } } },
                  "aliases": { "{{alias}}": {} } }
                """);
            var bulk = string.Join("\n", Enumerable.Range(0, 30).SelectMany(i => new[]
            {
                $$"""{ "index": { "_index": "{{index}}", "_id": "doc-{{i}}" } }""",
                $$"""{ "@timestamp": "2024-05-01T10:{{i:00}}:00Z", "host": { "name": "web-{{i % 3}}" }, "bytes": {{i * 10}}, "message": "request {{i}}" }"""
            }));
            await client.QueryAsync("Indices", "POST _bulk?refresh=true\n" + bulk);

            // the tree
            Assert.Contains(index, await client.GetMeasurementNamesAsync("Indices"));
            Assert.Contains(alias, await client.GetMeasurementNamesAsync("Aliases"));
            await client.GetMeasurementNamesAsync("Data Streams");

            // the mapping, keyword fields and their values
            var fields = (await client.GetFieldKeysAsync("Indices", index)).ToDictionary(f => f.Name, f => f.Type);
            Assert.Equal("date", fields["@timestamp"]);
            Assert.Equal("keyword", fields["host.name"]);
            Assert.Contains("host.name", await client.GetTagKeysAsync("Indices", alias));
            Assert.Equal(new[] { "web-0", "web-1", "web-2" }, (await client.GetTagValuesAsync("Indices", index, "host.name")).Select(v => v.Value).OrderBy(v => v));
            var schema = await client.GetDatabaseSchemaAsync("Aliases");
            Assert.Contains(schema, s => s.Name == alias && s.Tags.Contains("host.name"));

            // opening the index: its first page of documents
            var page = Assert.Single(await client.QueryAsync("Indices", ElasticsearchClient.Profile.SampleQuery(index)));
            Assert.Equal(30, page.Values.Count);
            Assert.Equal(new[] { "_index", "_id", "_score", "@timestamp", "host.name", "bytes", "message" }, page.Columns);
            Assert.IsType<DateTime>(page.Values[0][3]);

            // SQL, and the same query converted to Query DSL and run
            const string where = "WHERE bytes >= 100 ORDER BY bytes LIMIT 5";
            var sql = Assert.Single(await client.QueryAsync("Indices", $"SELECT \"host.name\", bytes FROM \"{index}\" {where};"));
            Assert.Equal(new object[] { 100L, 110L, 120L, 130L, 140L }, sql.Values.Select(r => Convert.ToInt64(r[1])).Cast<object>());
            var dsl = await client.TranslateQueryAsync("Indices", $"SELECT \"host.name\", bytes FROM \"{index}\" {where}");
            Assert.StartsWith($"GET {index}/_search\n", dsl);
            var translated = Assert.Single(await client.QueryAsync("Indices", dsl));
            Assert.Equal(5, translated.Values.Count);

            // aggregations
            var aggs = await client.QueryAsync("Indices", $$"""
                GET {{index}}/_search
                { "size": 0, "aggs": { "by_host": { "terms": { "field": "host.name" }, "aggs": { "total": { "sum": { "field": "bytes" } } } } } }
                """);
            var byHost = Assert.Single(aggs);
            Assert.Equal(new[] { "key", "doc_count", "total" }, byHost.Columns);
            Assert.Equal(3, byHost.Values.Count);

            var diagnostics = await client.GetDiagnosticsAsync();
            Assert.Contains(diagnostics.Properties, p => p.Key == "Health");
        }
        finally
        {
            try { await client.QueryAsync("Indices", "DELETE " + index); } catch { /* already gone */ }
        }
    }
}
