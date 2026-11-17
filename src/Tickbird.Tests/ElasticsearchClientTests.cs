using System.Net;
using System.Net.Http;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Tickbird.Core.Data;
using Tickbird.Core.Data.Elasticsearch;
using Tickbird.Core.Providers;

namespace Tickbird.Tests;

/// <summary>Answers HTTP requests from a script and records them, so the Elasticsearch client is tested without a server.</summary>
internal sealed class FakeElasticsearch : HttpMessageHandler
{
    private readonly List<(Func<HttpRequestMessage, bool> Match, HttpStatusCode Status, string Body)> answers = new();

    public List<(string Method, string PathAndQuery, string? Body, string? ContentType, string? Authorization)> Requests { get; } = new();

    public FakeElasticsearch On(string method, string pathAndQuery, string body, HttpStatusCode status = HttpStatusCode.OK)
    {
        answers.Add((r => r.Method.Method == method && r.RequestUri!.PathAndQuery == pathAndQuery, status, body));
        return this;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content == null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        Requests.Add((request.Method.Method, request.RequestUri!.PathAndQuery, body, request.Content?.Headers.ContentType?.MediaType,
            request.Headers.Authorization?.ToString()));
        foreach (var (match, status, answer) in answers)
            if (match(request))
                return new HttpResponseMessage(status) { Content = new StringContent(answer, Encoding.UTF8, "application/json") };
        return new HttpResponseMessage(HttpStatusCode.NotFound)
        {
            Content = new StringContent("{\"error\":{\"root_cause\":[{\"type\":\"not_scripted\",\"reason\":\"" + request.RequestUri!.PathAndQuery + "\"}]},\"status\":404}")
        };
    }
}

public class ElasticsearchSettingsTests
{
    private static DatabaseConnection Connection(string? user = null, string? password = null, string? apiKey = null, bool ssl = false) =>
        new("es", "es", "localhost", 9200, user, password, ssl, null, InfluxDbServerVersion.InfluxDb1, apiKey) { Kind = DatabaseKind.Elasticsearch };

    [Fact]
    public void TheProfile_DescribesElasticsearch()
    {
        var profile = DatabaseProfiles.Get(DatabaseKind.Elasticsearch);
        Assert.Same(ElasticsearchClient.Profile, profile);
        Assert.Equal("Elasticsearch", profile.DisplayName);
        Assert.Equal(9200, profile.DefaultPort);
        Assert.Equal(AuthenticationStyle.UsernamePasswordOrApiKey, profile.Authentication);
        Assert.False(profile.UsesDatabaseName);
        Assert.True(profile.SupportsSkipTlsVerify);
        Assert.True(profile.OpenRunsSampleQuery);
        Assert.Equal("Convert to Query DSL", profile.TranslateQueryText);
        Assert.Equal("Index", profile.Terms.Measurement);
        Assert.Equal("Mapping", profile.Terms.FieldKeys);
        Assert.False(string.IsNullOrWhiteSpace(profile.SignInHint));
        Assert.IsType<ElasticsearchClient>(DatabaseClientFactory.Create(Connection()));
    }

    [Fact]
    public void Commands_ThatDoNotApply_AreHidden()
    {
        var profile = ElasticsearchClient.Profile;
        foreach (var supported in new[] { DatabaseCapabilities.FieldKeys, DatabaseCapabilities.TagKeys, DatabaseCapabilities.TagValues,
                     DatabaseCapabilities.Diagnostics, DatabaseCapabilities.TranslateQuery })
            Assert.True(profile.Supports(supported), supported.ToString());
        foreach (var missing in new[] { DatabaseCapabilities.RetentionPolicies, DatabaseCapabilities.ContinuousQueries, DatabaseCapabilities.Backfill,
                     DatabaseCapabilities.Users, DatabaseCapabilities.Privileges, DatabaseCapabilities.CreateDatabase, DatabaseCapabilities.DropDatabase,
                     DatabaseCapabilities.Series, DatabaseCapabilities.DropSeries, DatabaseCapabilities.DropMeasurement, DatabaseCapabilities.WriteData,
                     DatabaseCapabilities.EditRecords, DatabaseCapabilities.InsertRecords, DatabaseCapabilities.DeleteRecords, DatabaseCapabilities.RunningQueries,
                     DatabaseCapabilities.Statistics })
            Assert.False(profile.Supports(missing), missing.ToString());
        // Only Elasticsearch converts queries; the others keep their commands as they were.
        foreach (var other in Enum.GetValues<DatabaseKind>().Where(k => k != DatabaseKind.Elasticsearch).Select(DatabaseProfiles.Get))
        {
            Assert.False(other.Supports(DatabaseCapabilities.TranslateQuery), other.DisplayName);
            Assert.False(other.SupportsSkipTlsVerify, other.DisplayName);
            Assert.False(other.OpenRunsSampleQuery, other.DisplayName);
        }
    }

    [Fact]
    public void TheAddress_FollowsUseSsl_AndThePort()
    {
        Assert.Equal("http://localhost:9200/", ElasticsearchClient.BaseAddressOf(Connection()).ToString());
        Assert.Equal("https://localhost:9200/", ElasticsearchClient.BaseAddressOf(Connection(ssl: true)).ToString());
        var other = Connection();
        other.Host = "https://search.example.com/";
        other.Port = 9243;
        Assert.Equal("http://search.example.com:9243/", ElasticsearchClient.BaseAddressOf(other).ToString());
        other.Host = "::1";
        Assert.Equal("http://[::1]:9243/", ElasticsearchClient.BaseAddressOf(other).ToString());
    }

    [Fact]
    public void SigningIn_UsesAnApiKey_BasicAuthentication_OrNothing()
    {
        var apiKey = ElasticsearchClient.AuthorizationOf(Connection(apiKey: "a2V5OnNlY3JldA=="));
        Assert.Equal("ApiKey", apiKey!.Scheme);
        Assert.Equal("a2V5OnNlY3JldA==", apiKey.Parameter);

        var basic = ElasticsearchClient.AuthorizationOf(Connection("elastic", "changeme"));
        Assert.Equal("Basic", basic!.Scheme);
        Assert.Equal("elastic:changeme", Encoding.UTF8.GetString(Convert.FromBase64String(basic.Parameter!)));

        Assert.Null(ElasticsearchClient.AuthorizationOf(Connection()));
    }

    [Fact]
    public async Task EveryRequest_CarriesTheSignIn()
    {
        var fake = new FakeElasticsearch().On("GET", "/", Info);
        var client = new ElasticsearchClient(Connection(apiKey: "k"), fake);
        await client.PingAsync();
        Assert.Equal("ApiKey k", fake.Requests.Single().Authorization);
    }

    [Fact]
    public void SkipTlsVerify_IsSaved_AndOlderFilesDoNotHaveIt()
    {
        var connection = Connection();
        connection.SkipTlsVerify = true;
        var copy = JsonConvert.DeserializeObject<DatabaseConnection>(JsonConvert.SerializeObject(connection))!;
        Assert.True(copy.SkipTlsVerify);
        Assert.Equal(DatabaseKind.Elasticsearch, copy.Kind);
        var old = JsonConvert.DeserializeObject<DatabaseConnection>("{\"Id\":\"1\",\"Name\":\"a\",\"Host\":\"h\",\"Port\":8086}")!;
        Assert.False(old.SkipTlsVerify);
    }

    [Fact]
    public void AConnectionString_OnPort9200_IsElasticsearch()
    {
        var parsed = ConnectionUrl.TryParse("https://elastic:secret@search.example.com:9200")!;
        Assert.Equal(DatabaseKind.Elasticsearch, parsed.Kind);
        Assert.Equal("elastic", parsed.Username);
        Assert.Equal("secret", parsed.Password);
        Assert.True(parsed.UseSsl);
        Assert.Null(parsed.Token);

        var keyed = ConnectionUrl.TryParse("elasticsearch://search.example.com?api_key=abc%3D%3D")!;
        Assert.Equal(DatabaseKind.Elasticsearch, keyed.Kind);
        Assert.Equal(9200, keyed.Port);
        Assert.Equal("abc==", keyed.Token);
        Assert.Null(keyed.Username);
    }

    [Fact]
    public void TheSuggestedName_UsesTheUser_OrTheHost()
    {
        Assert.Equal("elastic@localhost", ConnectionAdvisor.SuggestName(Connection("elastic", "x")));
        Assert.Equal("localhost", ConnectionAdvisor.SuggestName(Connection(apiKey: "k")));
    }

    [Fact]
    public void ARejectedSignIn_IsExplained()
    {
        var error = new HttpRequestException("Elasticsearch request failed (401 Unauthorized): security_exception", null, HttpStatusCode.Unauthorized);
        var (detail, hint) = ConnectionHints.Explain(error, Connection("elastic", "wrong"));
        Assert.Contains("401", detail);
        Assert.Contains("API key", hint);
    }

    internal const string Info = """
        {"name":"node-1","cluster_name":"docker-cluster","version":{"number":"8.15.0","build_hash":"abc","build_date":"2024-08-05","lucene_version":"9.11.1"},"tagline":"You Know, for Search"}
        """;
}

public class ElasticsearchRequestTests
{
    [Fact]
    public void ARequestLine_AndABody_IsARestRequest()
    {
        var request = ElasticsearchRequest.Parse("GET /logs-2024/_search\n{\n  \"query\": { \"match_all\": {} }\n}");
        Assert.Equal(ElasticsearchQueryKind.Request, request.Kind);
        Assert.Equal("GET", request.Method);
        Assert.Equal("logs-2024/_search", request.Path);
        Assert.Contains("match_all", request.Body);
    }

    [Fact]
    public void ARequestLine_WithoutABody_HasNone()
    {
        var request = ElasticsearchRequest.Parse("get _cat/indices?format=json");
        Assert.Equal("GET", request.Method);
        Assert.Equal("_cat/indices?format=json", request.Path);
        Assert.Null(request.Body);
    }

    [Fact]
    public void ABareJsonBody_SearchesAllIndices()
    {
        var request = ElasticsearchRequest.Parse("{ \"query\": { \"term\": { \"host\": \"web-1\" } } }");
        Assert.Equal(ElasticsearchQueryKind.Request, request.Kind);
        Assert.Equal("POST", request.Method);
        Assert.Equal("_search", request.Path);
    }

    [Fact]
    public void AnythingElse_IsSql_WithoutTheSemicolon()
    {
        var request = ElasticsearchRequest.Parse("# my query\nSELECT host, COUNT(*) FROM \"logs-*\" GROUP BY host;");
        Assert.Equal(ElasticsearchQueryKind.Sql, request.Kind);
        Assert.Equal("SELECT host, COUNT(*) FROM \"logs-*\" GROUP BY host", request.Text);
    }

    [Fact]
    public void LeadingComments_AreSkipped()
    {
        var request = ElasticsearchRequest.Parse("// first page\n# of the logs\n\nGET logs/_search");
        Assert.Equal("logs/_search", request.Path);
    }

    [Fact]
    public void ABrokenBody_SaysSo_BeforeAnythingIsSent()
    {
        var error = Assert.Throws<FormatException>(() => ElasticsearchRequest.Parse("POST logs/_search\n{ \"query\": "));
        Assert.Contains("not valid JSON", error.Message);
        Assert.Throws<ArgumentException>(() => ElasticsearchRequest.Parse("  \n# only a comment\n"));
    }

    [Theory]
    [InlineData("SELECT * FROM logs WHERE a = 1", "logs")]
    [InlineData("select * from \"logs-2024.01\" limit 5", "logs-2024.01")]
    [InlineData("SELECT * FROM `logs-*`", "logs-*")]
    [InlineData("SELECT COUNT(*) FROM my_index GROUP BY x", "my_index")]
    [InlineData("SHOW TABLES", null)]
    public void TheIndex_IsFoundAfterFrom(string sql, string? index) => Assert.Equal(index, ElasticsearchRequest.FindIndex(sql));
}

public class ElasticsearchTranslateTests
{
    private const string Translated = """
        {"size":10,"query":{"term":{"host.keyword":{"value":"web-1"}}},"_source":false,"fields":[{"field":"host"}],"sort":[{"_doc":{"order":"asc"}}]}
        """;

    private static ElasticsearchClient Client(FakeElasticsearch fake) =>
        new(new DatabaseConnection("es", "es", "localhost", 9200, null, null, false) { Kind = DatabaseKind.Elasticsearch }, fake);

    [Fact]
    public void TheTranslation_BecomesASearchOnTheSameIndex()
    {
        var text = ElasticsearchClient.TranslatedText("SELECT host FROM \"logs-*\" WHERE host = 'web-1' LIMIT 10", Translated);
        var lines = text.Split('\n');
        Assert.Equal("GET logs-*/_search", lines[0]);
        Assert.Equal("{", lines[1]);                                   // indented, so it can be read and edited
        // Read back, it is a request with the same Query DSL.
        var request = ElasticsearchRequest.Parse(text);
        Assert.Equal(ElasticsearchQueryKind.Request, request.Kind);
        Assert.Equal("logs-*/_search", request.Path);
        Assert.True(JToken.DeepEquals(JToken.Parse(Translated), JToken.Parse(request.Body!)));
    }

    [Fact]
    public void WithoutAnIndex_TheTranslationSearchesEverything() =>
        Assert.StartsWith("GET _search\n", ElasticsearchClient.TranslatedText("SELECT 1", "{\"size\":1}"));

    [Fact]
    public void AnIndexWithSpecialCharacters_IsEscapedInThePath() =>
        Assert.StartsWith("GET my%20index/_search", ElasticsearchClient.TranslatedText("SELECT * FROM \"my index\"", "{}"));

    [Fact]
    public async Task Converting_PostsTheSqlTo_SqlTranslate()
    {
        var fake = new FakeElasticsearch().On("POST", "/_sql/translate", Translated);
        var text = await Client(fake).TranslateQueryAsync("Indices", "SELECT host FROM logs WHERE host = 'web-1' LIMIT 10;");
        var sent = fake.Requests.Single();
        Assert.Equal("application/json", sent.ContentType);
        Assert.Equal("SELECT host FROM logs WHERE host = 'web-1' LIMIT 10", (string?)JObject.Parse(sent.Body!)["query"]);
        Assert.StartsWith("GET logs/_search\n", text);
    }

    [Fact]
    public async Task ConvertingQueryDsl_SaysItAlreadyIs()
    {
        var fake = new FakeElasticsearch();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Client(fake).TranslateQueryAsync("Indices", "GET logs/_search\n{}"));
        Assert.Contains("already", error.Message);
        Assert.Empty(fake.Requests);
    }

    [Fact]
    public async Task ASqlError_IsReportedInPlainWords()
    {
        var fake = new FakeElasticsearch().On("POST", "/_sql/translate",
            """{"error":{"root_cause":[{"type":"verification_exception","reason":"Found 1 problem\nline 1:8: Unknown column [hots]"}],"type":"verification_exception","reason":"Found 1 problem"},"status":400}""",
            HttpStatusCode.BadRequest);
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => Client(fake).TranslateQueryAsync("Indices", "SELECT hots FROM logs"));
        Assert.Equal(HttpStatusCode.BadRequest, error.StatusCode);
        Assert.Contains("verification_exception: Found 1 problem", error.Message);
        Assert.Contains("Unknown column [hots]", error.Message);
    }

    [Fact]
    public async Task TheQueryTab_OffersTheConversion_OnlyForElasticsearch()
    {
        Assert.True(ElasticsearchClient.Profile.Supports(DatabaseCapabilities.TranslateQuery));
        var influx = DatabaseClientFactory.Create(new DatabaseConnection("i", "i", "localhost", 8086, null, null, false));
        await Assert.ThrowsAsync<NotSupportedException>(() => influx.TranslateQueryAsync("db", "SELECT 1"));
    }
}

public class ElasticsearchResultTests
{
    private const string Search = """
        {
          "took": 3, "timed_out": false,
          "hits": {
            "total": { "value": 1234, "relation": "eq" },
            "max_score": 1.0,
            "hits": [
              { "_index": "logs-1", "_id": "a1", "_score": 1.0,
                "_source": { "@timestamp": "2024-05-01T10:00:00.123Z", "host": { "name": "web-1", "ip": "10.0.0.1" },
                             "status": 200, "tags": ["blue", "green"], "ok": true, "empty": {}, "note": null } },
              { "_index": "logs-2", "_id": "b2", "_score": 0.5,
                "_source": { "@timestamp": "2024-05-01T12:00:00+02:00", "host": { "name": "web-2" }, "bytes": 512, "_id": "inner" } }
            ]
          }
        }
        """;

    [Fact]
    public void Documents_AreRows_WithIdIndexAndFlattenedSource()
    {
        var series = Assert.Single(ElasticsearchResults.FromResponse(Search));
        Assert.Equal("hits (1234 total)", series.Name);
        Assert.Equal(new[] { "_index", "_id", "_score", "@timestamp", "host.name", "host.ip", "status", "tags", "ok", "empty", "note", "bytes", "_source._id" },
            series.Columns);
        Assert.Equal(2, series.Values.Count);

        var first = series.Values[0];
        Assert.Equal("logs-1", first[0]);
        Assert.Equal("a1", first[1]);
        Assert.Equal(1.0, first[2]);
        Assert.Equal(new DateTime(2024, 5, 1, 10, 0, 0, 123, DateTimeKind.Utc), first[3]);      // a time axis for the chart
        Assert.Equal(DateTimeKind.Utc, ((DateTime)first[3]).Kind);
        Assert.Equal("web-1", first[4]);
        Assert.Equal(200L, first[6]);
        Assert.Equal("[\"blue\",\"green\"]", first[7]);                                         // arrays stay one cell
        Assert.Equal(true, first[8]);
        Assert.Equal("{}", first[9]);
        Assert.Null(first[10]);
        Assert.Null(first[11]);                                                                 // a field the first document lacks

        var second = series.Values[1];
        Assert.Equal(new DateTime(2024, 5, 1, 10, 0, 0, DateTimeKind.Utc), second[3]);         // an offset is turned into UTC
        Assert.Null(second[5]);
        Assert.Equal(512L, second[11]);
        Assert.Equal("inner", second[12]);                                                      // a source field named like a hit column keeps both
    }

    [Fact]
    public void TextThatOnlyLooksLikeADate_StaysText()
    {
        Assert.Equal("2024-05-01", ElasticsearchResults.ToValue(new JValue("2024-05-01")));
        Assert.Equal("10:00", ElasticsearchResults.ToValue(new JValue("10:00")));
        Assert.Equal("v2024-05-01T10:00:00Z", ElasticsearchResults.ToValue(new JValue("v2024-05-01T10:00:00Z")));
    }

    [Fact]
    public void ASearchWithNoHits_StillHasTheDocumentColumns()
    {
        var series = Assert.Single(ElasticsearchResults.FromResponse("""{"hits":{"total":{"value":0,"relation":"eq"},"hits":[]}}"""));
        Assert.Equal(ElasticsearchResults.HitColumns, series.Columns);
        Assert.Empty(series.Values);
    }

    [Fact]
    public void FieldsWithoutSource_AreShownToo()
    {
        var series = ElasticsearchResults.FlattenHits(JArray.Parse("""[{"_index":"i","_id":"1","_score":null,"fields":{"host":["web-1"],"ports":[80,443]}}]"""));
        Assert.Equal(new[] { "_index", "_id", "_score", "host", "ports" }, series.Columns);
        Assert.Null(series.Values[0][2]);
        Assert.Equal("web-1", series.Values[0][3]);
        Assert.Equal("[80,443]", series.Values[0][4]);
    }

    [Fact]
    public void Aggregations_AreTables_OneRowPerBucket()
    {
        const string json = """
            {"hits":{"total":{"value":50,"relation":"eq"},"hits":[]},
             "aggregations":{
               "avg_bytes":{"value":250.5},
               "by_host":{"doc_count_error_upper_bound":0,"buckets":[
                  {"key":"web-1","doc_count":30,"avg_status":{"value":201.0},"latency":{"values":{"50.0":12.0,"99.0":80.0}}},
                  {"key":"web-2","doc_count":20,"avg_status":{"value":null}}]},
               "per_hour":{"buckets":[{"key_as_string":"2024-05-01T10:00:00.000Z","key":1714557600000,"doc_count":7}]}}}
            """;
        var tables = ElasticsearchResults.FromResponse(json);
        // size: 0 searches show only the aggregations
        Assert.Equal(new[] { "metrics", "by_host", "per_hour" }, tables.Select(t => t.Name));

        var metrics = tables[0];
        Assert.Equal(new[] { "avg_bytes" }, metrics.Columns);
        Assert.Equal(250.5, metrics.Values[0][0]);

        var byHost = tables[1];
        Assert.Equal(new[] { "key", "doc_count", "avg_status", "latency.50.0", "latency.99.0" }, byHost.Columns);
        Assert.Equal<object?>(new object?[] { "web-1", 30L, 201.0, 12.0, 80.0 }, byHost.Values[0]);
        Assert.Equal<object?>(new object?[] { "web-2", 20L, null, null, null }, byHost.Values[1]);

        Assert.Equal(new DateTime(2024, 5, 1, 10, 0, 0, DateTimeKind.Utc), tables[2].Values[0][0]);
    }

    [Fact]
    public void SqlRows_KeepTheirColumns_AndDatesBecomeDates()
    {
        const string json = """
            {"columns":[{"name":"host","type":"keyword"},{"name":"c","type":"long"},{"name":"last","type":"datetime"}],
             "rows":[["web-1",3,"2024-05-01T10:00:00.000Z"],["web-2",1,null]]}
            """;
        var series = Assert.Single(ElasticsearchResults.FromResponse(json));
        Assert.Equal(new[] { "host", "c", "last" }, series.Columns);
        Assert.Equal<object?>(new object?[] { "web-1", 3L, new DateTime(2024, 5, 1, 10, 0, 0, DateTimeKind.Utc) }, series.Values[0]);
        Assert.Null(series.Values[1][2]);
    }

    [Fact]
    public void OtherResponses_AreTablesOrPropertyRows()
    {
        var cat = Assert.Single(ElasticsearchResults.FromResponse("""[{"index":"logs","docs.count":"12"},{"index":"metrics","health":"green"}]"""));
        Assert.Equal(new[] { "index", "docs.count", "health" }, cat.Columns);
        Assert.Equal<object?>(new object?[] { "metrics", null, "green" }, cat.Values[1]);

        var health = Assert.Single(ElasticsearchResults.FromResponse("""{"cluster_name":"c","status":"yellow","indices":{"a":{"status":"green"}}}"""));
        Assert.Equal(new[] { "property", "value" }, health.Columns);
        Assert.Equal<object?>(new object?[] { "indices.a.status", "green" }, health.Values[2]);
    }

    [Fact]
    public void TheMapping_GivesEveryFieldWithItsType()
    {
        const string json = """
            {"logs-1":{"mappings":{"properties":{
                "@timestamp":{"type":"date"},
                "host":{"properties":{"name":{"type":"text","fields":{"keyword":{"type":"keyword","ignore_above":256}}},"ip":{"type":"ip"}}},
                "events":{"type":"nested","properties":{"code":{"type":"integer"}}},
                "status":{"type":"long"}}}},
             "logs-2":{"mappings":{"properties":{"status":{"type":"keyword"},"bytes":{"type":"long"}}}}}
            """;
        var fields = ElasticsearchResults.MappingFields(JObject.Parse(json));
        Assert.Equal(new[] { "@timestamp", "host.name", "host.name.keyword", "host.ip", "events", "events.code", "status", "bytes" }, fields.Select(f => f.Name));
        Assert.Equal(new[] { "date", "text", "keyword", "ip", "nested", "integer", "long", "long" }, fields.Select(f => f.Type));

        Assert.Equal(new[] { "status", "bytes" }, ElasticsearchResults.MappingFields(JObject.Parse(json), new[] { "logs-2" }).Select(f => f.Name));
    }

    [Theory]
    [InlineData("""{"error":{"root_cause":[{"type":"index_not_found_exception","reason":"no such index [x]"}],"type":"index_not_found_exception","reason":"no such index [x]"},"status":404}""",
        "index_not_found_exception: no such index [x]")]
    [InlineData("""{"error":"Incorrect HTTP method","status":405}""", "Incorrect HTTP method")]
    [InlineData("""{"error":{"root_cause":[{"type":"parsing_exception","reason":"unknown query [mach]"}],"type":"parsing_exception","reason":"unknown query [mach]","caused_by":{"type":"x","reason":"did you mean [match]?"}},"status":400}""",
        "parsing_exception: unknown query [mach] (did you mean [match]?)")]
    [InlineData("Bad Gateway", "Bad Gateway")]
    [InlineData("", "No response body.")]
    public void Errors_AreShortAndReadable(string body, string expected) => Assert.Equal(expected, ElasticsearchResults.ErrorMessage(body));
}

public class ElasticsearchClientTests
{
    private static ElasticsearchClient Client(FakeElasticsearch fake) =>
        new(new DatabaseConnection("es", "es", "localhost", 9200, "elastic", "pw", false) { Kind = DatabaseKind.Elasticsearch }, fake);

    [Fact]
    public async Task TheTree_HasIndicesAliasesAndDataStreams_AfterSigningIn()
    {
        var fake = new FakeElasticsearch().On("GET", "/", ElasticsearchSettingsTests.Info);
        Assert.Equal(new[] { "Indices", "Aliases", "Data Streams" }, await Client(fake).GetDatabaseNamesAsync());
        Assert.Equal("/", fake.Requests.Single().PathAndQuery);         // a wrong password fails here, so Test connection reports it
    }

    [Fact]
    public async Task AWrongPassword_FailsWithTheStatus()
    {
        var fake = new FakeElasticsearch().On("GET", "/",
            """{"error":{"root_cause":[{"type":"security_exception","reason":"unable to authenticate user [elastic]"}]},"status":401}""", HttpStatusCode.Unauthorized);
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => Client(fake).GetDatabaseNamesAsync());
        Assert.Equal(HttpStatusCode.Unauthorized, error.StatusCode);
        Assert.Contains("unable to authenticate user", error.Message);
    }

    [Fact]
    public async Task Indices_LeaveOutHiddenOnes()
    {
        var fake = new FakeElasticsearch().On("GET", "/_cat/indices?format=json&h=index&s=index",
            """[{"index":".kibana_1"},{"index":".ds-logs-app-2024.05.01-000001"},{"index":"logs-1"},{"index":"metrics"}]""");
        Assert.Equal(new[] { "logs-1", "metrics" }, await Client(fake).GetMeasurementNamesAsync(ElasticsearchClient.IndicesGroup));
    }

    [Fact]
    public async Task Aliases_AndDataStreams_AreListed()
    {
        var fake = new FakeElasticsearch()
            .On("GET", "/_alias", """{"logs-1":{"aliases":{"logs":{}}},"logs-2":{"aliases":{"logs":{},"recent":{}}},".kibana_1":{"aliases":{".kibana":{}}},"metrics":{"aliases":{}}}""")
            .On("GET", "/_data_stream", """{"data_streams":[{"name":"logs-app-default","indices":[{"index_name":".ds-logs-app-default-000001"}]}]}""");
        Assert.Equal(new[] { "logs", "recent" }, await Client(fake).GetMeasurementNamesAsync(ElasticsearchClient.AliasesGroup));
        Assert.Equal(new[] { "logs-app-default" }, await Client(fake).GetMeasurementNamesAsync(ElasticsearchClient.DataStreamsGroup));
    }

    [Fact]
    public async Task AServerWithoutDataStreams_ListsNone()
    {
        var fake = new FakeElasticsearch().On("GET", "/_data_stream", """{"error":"no handler found"}""", HttpStatusCode.BadRequest);
        Assert.Empty(await Client(fake).GetMeasurementNamesAsync(ElasticsearchClient.DataStreamsGroup));
    }

    [Fact]
    public async Task TheMapping_IsTheFieldList_AndKeywordsAreTheTags()
    {
        var fake = new FakeElasticsearch().On("GET", "/logs-*/_mapping",
            """{"logs-1":{"mappings":{"properties":{"host":{"type":"keyword"},"msg":{"type":"text","fields":{"keyword":{"type":"keyword"}}},"bytes":{"type":"long"}}}}}""");
        var client = Client(fake);
        Assert.Equal(new[] { "host:keyword", "msg:text", "msg.keyword:keyword", "bytes:long" },
            (await client.GetFieldKeysAsync("Indices", "logs-*")).Select(f => f.Name + ":" + f.Type));
        Assert.Equal(new[] { "host", "msg.keyword" }, await client.GetTagKeysAsync("Indices", "logs-*"));
    }

    [Fact]
    public async Task KeywordValues_ComeFromATermsAggregation()
    {
        var fake = new FakeElasticsearch().On("POST", "/logs/_search",
            """{"hits":{"hits":[]},"aggregations":{"values":{"buckets":[{"key":"web-1","doc_count":3},{"key":"web-2","doc_count":1}]}}}""");
        var values = await Client(fake).GetTagValuesAsync("Indices", "logs", "host");
        Assert.Equal(new[] { "web-1", "web-2" }, values.Select(v => v.Value));
        var body = JObject.Parse(fake.Requests.Single().Body!);
        Assert.Equal(0, (int)body["size"]!);
        Assert.Equal("host", (string?)body["aggs"]!["values"]!["terms"]!["field"]);
    }

    [Fact]
    public async Task TheSchemaForIntelliSense_ComesFromOneMappingRequest()
    {
        var fake = new FakeElasticsearch()
            .On("GET", "/_mapping?expand_wildcards=all",
                """{"logs-1":{"mappings":{"properties":{"host":{"type":"keyword"},"bytes":{"type":"long"}}}},".kibana":{"mappings":{"properties":{"x":{"type":"long"}}}},"logs-2":{"mappings":{"properties":{"region":{"type":"keyword"}}}}}""")
            .On("GET", "/_alias", """{"logs-1":{"aliases":{"logs":{}}},"logs-2":{"aliases":{"logs":{}}}}""");
        var client = Client(fake);
        var indices = await client.GetDatabaseSchemaAsync(ElasticsearchClient.IndicesGroup);
        Assert.Equal(new[] { "logs-1", "logs-2" }, indices.Select(s => s.Name));
        Assert.Equal(new[] { "bytes" }, indices[0].Fields.Select(f => f.Name));
        Assert.Equal(new[] { "host" }, indices[0].Tags);

        var aliases = await client.GetDatabaseSchemaAsync(ElasticsearchClient.AliasesGroup);
        var logs = Assert.Single(aliases);
        Assert.Equal(new[] { "host", "region" }, logs.Tags);           // an alias has the fields of all its indices
    }

    [Fact]
    public async Task ARestRequest_IsSentAsTyped()
    {
        var fake = new FakeElasticsearch().On("POST", "/logs/_search",
            """{"hits":{"total":{"value":1,"relation":"eq"},"hits":[{"_index":"logs","_id":"1","_score":1.0,"_source":{"a":1}}]}}""");
        var result = (await Client(fake).QueryAsync("Indices", "POST logs/_search\n{\"query\":{\"match_all\":{}},\"size\":5}")).ToList();
        var sent = fake.Requests.Single();
        Assert.Equal("{\"query\":{\"match_all\":{}},\"size\":5}", sent.Body);
        Assert.Equal("application/json", sent.ContentType);
        Assert.Equal(new[] { "_index", "_id", "_score", "a" }, Assert.Single(result).Columns);
    }

    [Fact]
    public async Task TheStarterQuery_OfAnIndex_ShowsItsFirstPage()
    {
        var sample = ElasticsearchClient.Profile.SampleQuery("logs-2024");
        Assert.StartsWith("GET logs-2024/_search\n", sample);
        var request = ElasticsearchRequest.Parse(sample);
        var body = JObject.Parse(request.Body!);
        Assert.Equal(0, (int)body["from"]!);
        Assert.Equal(100, (int)body["size"]!);

        var fake = new FakeElasticsearch().On("GET", "/logs-2024/_search", """{"hits":{"hits":[]}}""");
        await Client(fake).QueryAsync("Indices", sample);
        Assert.Single(fake.Requests);
    }

    [Fact]
    public async Task BulkRequests_AreSentAsNdjson()
    {
        var fake = new FakeElasticsearch().On("POST", "/_bulk", """{"took":1,"errors":false,"items":[]}""");
        await Client(fake).QueryAsync("Indices", "POST _bulk\n{ \"index\": { \"_index\": \"logs\" } }\n{ \"a\": 1 }");
        var sent = fake.Requests.Single();
        Assert.Equal("application/x-ndjson", sent.ContentType);
        Assert.Equal("{\"index\":{\"_index\":\"logs\"}}\n{\"a\":1}\n", sent.Body);
    }

    [Fact]
    public async Task TextAnswers_AreOneColumnOfLines()
    {
        var fake = new FakeElasticsearch().On("GET", "/_cat/health", "1714557600 10:00:00 docker-cluster green 1 1\n");
        var series = Assert.Single(await Client(fake).QueryAsync("Indices", "GET _cat/health"));
        Assert.Equal(new[] { "response" }, series.Columns);
        Assert.Equal("1714557600 10:00:00 docker-cluster green 1 1", series.Values.Single()[0]);
    }

    [Fact]
    public async Task Sql_IsRunPageByPage_AndTheCursorIsClosed()
    {
        var firstPage = new JObject
        {
            ["columns"] = JArray.Parse("""[{"name":"n","type":"long"}]"""),
            ["rows"] = new JArray(Enumerable.Range(0, ElasticsearchClient.SqlFetchSize).Select(i => new JArray(i))),
            ["cursor"] = "c1"
        };
        var nextPage = new JObject { ["rows"] = new JArray(Enumerable.Range(0, ElasticsearchClient.SqlMaxRows).Select(i => new JArray(i))), ["cursor"] = "c2" };
        var fake = new FakeElasticsearch()
            .On("POST", "/_sql?format=json", "")             // replaced below: the answer depends on the body
            .On("POST", "/_sql/close", """{"succeeded":true}""");
        var pages = new Queue<string>(new[] { firstPage.ToString(), nextPage.ToString() });
        var scripted = new ScriptedSql(fake, pages);
        var client = new ElasticsearchClient(new DatabaseConnection("es", "es", "localhost", 9200, null, null, false) { Kind = DatabaseKind.Elasticsearch }, scripted);

        var series = Assert.Single(await client.QueryAsync("Indices", "SELECT n FROM numbers;"));
        Assert.Equal(ElasticsearchClient.SqlMaxRows, series.Values.Count);            // never more than the limit

        var sql = fake.Requests.Where(r => r.PathAndQuery == "/_sql?format=json").ToList();
        Assert.Equal("SELECT n FROM numbers", (string?)JObject.Parse(sql[0].Body!)["query"]);
        Assert.Equal(ElasticsearchClient.SqlFetchSize, (int)JObject.Parse(sql[0].Body!)["fetch_size"]!);
        Assert.Equal("c1", (string?)JObject.Parse(sql[1].Body!)["cursor"]);
        var close = Assert.Single(fake.Requests, r => r.PathAndQuery == "/_sql/close");
        Assert.Equal("c2", (string?)JObject.Parse(close.Body!)["cursor"]);
    }

    [Fact]
    public async Task AQuery_CanBeStopped()
    {
        var fake = new FakeElasticsearch().On("GET", "/logs/_search", """{"hits":{"hits":[]}}""");
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Client(fake).QueryAsync("Indices", "GET logs/_search", cancel.Token));
    }

    [Fact]
    public async Task PingAndDiagnostics_ReadTheCluster()
    {
        var fake = new FakeElasticsearch().On("GET", "/", ElasticsearchSettingsTests.Info)
            .On("GET", "/_cluster/health", """{"cluster_name":"docker-cluster","status":"green","number_of_nodes":1,"number_of_data_nodes":1,"active_primary_shards":3,"active_shards":3,"unassigned_shards":0,"active_shards_percent_as_number":100.0}""");
        var client = Client(fake);
        Assert.Equal("8.15.0", (await client.PingAsync()).Version);
        var diagnostics = await client.GetDiagnosticsAsync();
        Assert.Contains(new KeyValuePair<string, string>("Cluster", "docker-cluster"), diagnostics.Properties);
        Assert.Contains(new KeyValuePair<string, string>("Health", "green"), diagnostics.Properties);
        Assert.Equal("OpenSearch 2.17.0", ElasticsearchClient.VersionOf(JObject.Parse("""{"version":{"distribution":"opensearch","number":"2.17.0"}}""")));
    }

    [Fact]
    public async Task UnsupportedCommands_SaySo_WithoutCallingTheServer()
    {
        var fake = new FakeElasticsearch();
        var client = Client(fake);
        await Assert.ThrowsAsync<NotSupportedException>(() => client.GetRetentionPoliciesAsync("Indices"));
        await Assert.ThrowsAsync<NotSupportedException>(() => client.GetUsersAsync());
        await Assert.ThrowsAsync<NotSupportedException>(() => client.GetRecordSchemaAsync("Indices", "logs"));
        await Assert.ThrowsAsync<NotSupportedException>(() => client.DropMeasurementAsync("Indices", "logs"));
        Assert.Empty(fake.Requests);
    }

    /// <summary>Answers SQL requests from a queue of pages and everything else from the fake.</summary>
    private sealed class ScriptedSql : DelegatingHandler
    {
        private readonly FakeElasticsearch fake;
        private readonly Queue<string> pages;

        public ScriptedSql(FakeElasticsearch fake, Queue<string> pages) : base(fake)
        {
            this.fake = fake;
            this.pages = pages;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = await base.SendAsync(request, cancellationToken);      // records the request
            if (request.RequestUri!.PathAndQuery == "/_sql?format=json" && pages.Count > 0)
                response.Content = new StringContent(pages.Dequeue(), Encoding.UTF8, "application/json");
            return response;
        }
    }
}
