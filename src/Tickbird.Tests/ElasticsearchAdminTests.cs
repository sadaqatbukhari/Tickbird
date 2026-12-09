using System.Net;
using Newtonsoft.Json.Linq;
using Tickbird.Core.Data;
using Tickbird.Core.Data.Elasticsearch;
using Tickbird.Core.Providers;
using Xunit;

namespace Tickbird.Tests;

/// <summary>Editing documents of a search result: the index of the result, the edit form and the JSON sent.</summary>
public class ElasticsearchDocumentTests
{
    private static ElasticsearchClient Client(FakeElasticsearch fake) =>
        new(new DatabaseConnection("es", "es", "localhost", 9200, "elastic", "pw", false) { Kind = DatabaseKind.Elasticsearch }, fake);

    private const string Mapping = """
        { "orders": { "mappings": { "properties": {
            "customer": { "properties": { "name": { "type": "text", "fields": { "keyword": { "type": "keyword" } } }, "country": { "type": "keyword" } } },
            "total": { "type": "double" }, "items": { "type": "integer" }, "paid": { "type": "boolean" },
            "created": { "type": "date" }, "lines": { "type": "nested", "properties": { "sku": { "type": "keyword" } } },
            "_id": { "type": "keyword" }, "full_name": { "type": "alias", "path": "customer.name" } } } } }
        """;

    [Theory]
    [InlineData("GET orders/_search\n{ \"query\": { \"match_all\": {} } }", "orders")]
    [InlineData("POST orders/_search?size=5", "orders")]
    [InlineData("GET logs-*/_search", "logs-*")]
    [InlineData("GET logs-2024.11.28/_search", "logs-2024.11.28")]
    [InlineData("# first page\nGET my%20index/_search", "my index")]
    public void ASearchOfNamedIndices_CanBeEdited(string query, string target) =>
        Assert.Equal(target, ElasticsearchDocuments.FindSearchTarget(query));

    [Theory]
    [InlineData("SELECT * FROM orders")]                       // SQL has no _id
    [InlineData("GET _search")]
    [InlineData("{ \"query\": { \"match_all\": {} } }")]        // a bare body searches everything
    [InlineData("GET orders/_count")]
    [InlineData("DELETE orders/_search")]
    [InlineData("GET orders/_search\n{ broken")]
    [InlineData("")]
    public void OtherQueries_CannotBeEdited(string query) => Assert.Null(ElasticsearchDocuments.FindSearchTarget(query));

    [Fact]
    public void TheClient_FindsTheEditableIndex_ItsOwnWay()
    {
        var client = Client(new FakeElasticsearch());
        Assert.Equal("logs-2024.11.28", client.FindRecordTable("GET logs-2024.11.28/_search"));
        Assert.Null(client.FindRecordTable("SELECT * FROM orders"));
    }

    [Fact]
    public void TheEditForm_HasIndexAndId_ThenTheFieldsOfTheDocument()
    {
        var schema = ElasticsearchDocuments.SchemaOf("orders", JObject.Parse(Mapping));
        var names = schema.Columns.Select(c => c.Name).ToList();
        Assert.Equal(new[] { "_index", "_id", "customer.name", "customer.country", "total", "items", "paid", "created", "lines", "_source._id" }, names);
        Assert.True(schema.KeyIsExact);
        Assert.True(schema.KeyIsFixed);
        Assert.Equal(new[] { "_index", "_id" }, schema.Identity.Select(c => c.Name));
        Assert.Equal("nested", schema.Find("lines")!.DataType);
        Assert.DoesNotContain("customer.name.keyword", names);     // a sub-field is not in the document
        Assert.DoesNotContain("full_name", names);                 // nor is a field alias
        Assert.Null(schema.WhyNotIdentifiable(new[] { "_index", "_id", "_score", "total" }));
        Assert.NotNull(schema.WhyNotIdentifiable(new[] { "total" }));
    }

    [Fact]
    public void TypedText_BecomesTheValueOfTheFieldType()
    {
        Assert.Equal(JTokenType.Integer, ElasticsearchDocuments.ToJson("items", " 3 ", "integer").Type);
        Assert.Equal(12.5, (double)ElasticsearchDocuments.ToJson("total", "12.5", "double"));
        Assert.True((bool)ElasticsearchDocuments.ToJson("paid", "true", "boolean"));
        Assert.Equal("2024-05-01T12:00:00Z", (string?)ElasticsearchDocuments.ToJson("created", "2024-05-01T12:00:00Z", "date"));
        Assert.Equal(JTokenType.Array, ElasticsearchDocuments.ToJson("tags", "[\"a\",\"b\"]", "keyword").Type);
        Assert.Equal("[draft]", (string?)ElasticsearchDocuments.ToJson("note", "[draft]", "text"));   // looks like JSON, is not: stays text
        Assert.Equal(JTokenType.Null, ElasticsearchDocuments.ToJson("note", null, "text").Type);
        Assert.Contains("not a valid integer", Assert.Throws<InvalidOperationException>(() => ElasticsearchDocuments.ToJson("items", "three", "integer")).Message);
        Assert.Contains("as JSON", Assert.Throws<InvalidOperationException>(() => ElasticsearchDocuments.ToJson("lines", "sku-1", "nested")).Message);
    }

    [Fact]
    public void DottedNames_BecomeObjects()
    {
        var schema = ElasticsearchDocuments.SchemaOf("orders", JObject.Parse(Mapping));
        var document = ElasticsearchDocuments.ToDocument(schema, new Dictionary<string, object?>
        {
            ["customer.name"] = "Ada", ["customer.country"] = "UK", ["total"] = "9.5", ["_source._id"] = "inner"
        });
        Assert.Equal("""{"customer":{"name":"Ada","country":"UK"},"total":9.5,"_id":"inner"}""", document.ToString(Newtonsoft.Json.Formatting.None));
    }

    [Theory]
    [InlineData("orders-2024", null)]
    [InlineData("Orders", "lower case")]
    [InlineData("_orders", "cannot start")]
    [InlineData("my orders", "spaces")]
    [InlineData("a*b", "cannot contain *")]
    [InlineData("..", ". or ..")]
    [InlineData("", "Enter a name")]
    public void IndexNames_FollowTheRulesOfElasticsearch(string name, string? problem)
    {
        var why = ElasticsearchDocuments.WhyNotIndexName(name);
        if (problem == null) Assert.Null(why);
        else Assert.Contains(problem, why);
    }

    [Fact]
    public async Task Inserting_CreatesTheDocument_WithoutReplacingOne()
    {
        var fake = new FakeElasticsearch()
            .On("POST", "/orders/_create/A-1?refresh=wait_for", """{"_index":"orders","_id":"A-1","result":"created"}""", HttpStatusCode.Created)
            .On("POST", "/orders/_doc?refresh=wait_for", """{"_index":"orders","_id":"x7Gq","result":"created"}""", HttpStatusCode.Created);
        var client = Client(fake);
        var schema = ElasticsearchDocuments.SchemaOf("orders", JObject.Parse(Mapping));

        var withId = await client.InsertRecordAsync("Indices", schema, new Dictionary<string, object> { ["_id"] = "A-1", ["total"] = "10", ["paid"] = "false" });
        Assert.True(withId.Success, withId.Body);
        Assert.Equal("Document A-1 was added to orders.", withId.Body);
        Assert.Equal("""{"total":10.0,"paid":false}""", fake.Requests[0].Body);

        var withoutId = await client.InsertRecordAsync("Indices", schema, new Dictionary<string, object> { ["items"] = "2" });
        Assert.True(withoutId.Success, withoutId.Body);
        Assert.Contains("x7Gq", withoutId.Body);
    }

    [Fact]
    public async Task Inserting_IntoAPattern_AsksForTheIndex()
    {
        var fake = new FakeElasticsearch()
            .On("POST", "/logs-2/_doc?refresh=wait_for", """{"_index":"logs-2","_id":"q"}""", HttpStatusCode.Created);
        var client = Client(fake);
        var schema = new RecordSchema("logs-*", new[] { new RecordColumn("_index", "index", true), new RecordColumn("_id", "id", true), new RecordColumn("msg", "text") }, true, true);

        var refused = await client.InsertRecordAsync("Indices", schema, new Dictionary<string, object> { ["msg"] = "hi" });
        Assert.False(refused.Success);
        Assert.Contains("_index box", refused.Body);
        Assert.Empty(fake.Requests);

        var placed = await client.InsertRecordAsync("Indices", schema, new Dictionary<string, object> { ["_index"] = "logs-2", ["msg"] = "hi" });
        Assert.True(placed.Success, placed.Body);
    }

    [Fact]
    public async Task Editing_SendsOnlyTheChangedFields_ToTheIndexOfTheHit()
    {
        var fake = new FakeElasticsearch()
            .On("POST", "/orders-2024/_update/A%201?refresh=wait_for", """{"_index":"orders-2024","_id":"A 1","result":"updated"}""");
        var client = Client(fake);
        var schema = ElasticsearchDocuments.SchemaOf("orders-*", JObject.Parse(Mapping));
        var original = new Dictionary<string, object> { ["_index"] = "orders-2024", ["_id"] = "A 1", ["_score"] = 1.0, ["total"] = 9.5 };

        var result = await client.UpdateRecordAsync("Indices", schema, original, new Dictionary<string, object> { ["total"] = "11", ["customer.country"] = "NL" });

        Assert.True(result.Success, result.Body);
        Assert.Equal("""{"doc":{"total":11.0,"customer":{"country":"NL"}}}""", fake.Requests.Single().Body);
    }

    [Fact]
    public async Task Editing_TheIdOrIndex_IsRefused()
    {
        var fake = new FakeElasticsearch();
        var client = Client(fake);
        var schema = ElasticsearchDocuments.SchemaOf("orders", JObject.Parse(Mapping));
        var original = new Dictionary<string, object> { ["_index"] = "orders", ["_id"] = "1" };
        Assert.False((await client.UpdateRecordAsync("Indices", schema, original, new Dictionary<string, object> { ["_id"] = "2" })).Success);
        Assert.False((await client.UpdateRecordAsync("Indices", schema, new Dictionary<string, object> { ["total"] = 1 }, new Dictionary<string, object> { ["total"] = "2" })).Success);
        Assert.Empty(fake.Requests);
    }

    [Fact]
    public async Task Deleting_RemovesTheDocument_AndAMissingOneFails()
    {
        var fake = new FakeElasticsearch()
            .On("DELETE", "/orders/_doc/1?refresh=wait_for", """{"result":"deleted"}""")
            .On("DELETE", "/orders/_doc/2?refresh=wait_for", """{"result":"not_found"}""", HttpStatusCode.NotFound);
        var client = Client(fake);
        var schema = ElasticsearchDocuments.SchemaOf("orders", JObject.Parse(Mapping));

        var deleted = await client.DeleteRecordAsync("Indices", schema, new Dictionary<string, object> { ["_index"] = "orders", ["_id"] = "1" });
        Assert.True(deleted.Success);
        Assert.Equal("Document 1 was deleted from orders.", deleted.Body);
        var missing = await client.DeleteRecordAsync("Indices", schema, new Dictionary<string, object> { ["_index"] = "orders", ["_id"] = "2" });
        Assert.False(missing.Success);
        Assert.Contains("404", missing.Body);
    }

    [Fact]
    public async Task TheEditForm_IsReadFromTheMapping()
    {
        var fake = new FakeElasticsearch().On("GET", "/orders/_mapping", Mapping);
        var schema = await Client(fake).GetRecordSchemaAsync("Indices", "orders");
        Assert.Equal("orders", schema.Table);
        Assert.Contains(schema.Columns, c => c.Name == "total" && c.DataType == "double");
    }
}

/// <summary>The commands of the tree (indices, aliases, data streams) and the cluster dashboard.</summary>
public class ElasticsearchActionTests
{
    private static ElasticsearchClient Client(FakeElasticsearch fake) =>
        new(new DatabaseConnection("es", "es", "localhost", 9200, "elastic", "pw", false) { Kind = DatabaseKind.Elasticsearch }, fake);

    private static ObjectAction Action(ElasticsearchClient client, string group, string? name, string id) =>
        client.GetObjectActions(group, name!).Single(a => a.Id == id);

    [Fact]
    public void EachKindOfNode_HasItsOwnCommands()
    {
        var client = Client(new FakeElasticsearch());
        Assert.Equal(new[] { "create-index" }, client.GetObjectActions(ElasticsearchClient.IndicesGroup, null!).Select(a => a.Id));
        Assert.Equal(new[] { "add-alias" }, client.GetObjectActions(ElasticsearchClient.AliasesGroup, null!).Select(a => a.Id));
        Assert.Empty(client.GetObjectActions(ElasticsearchClient.DataStreamsGroup, null!));

        var index = client.GetObjectActions(ElasticsearchClient.IndicesGroup, "orders").Select(a => a.Id).ToList();
        foreach (var id in new[] { "refresh", "flush", "clear-cache", "forcemerge", "add-alias", "read-only", "writable", "open", "close", "delete-documents", "delete-index" })
            Assert.Contains(id, index);
        Assert.Contains("remove-alias", client.GetObjectActions(ElasticsearchClient.AliasesGroup, "current").Select(a => a.Id));
        Assert.Contains("rollover", client.GetObjectActions(ElasticsearchClient.DataStreamsGroup, "logs-app").Select(a => a.Id));
    }

    [Fact]
    public void WhatLosesDataOrAccess_IsConfirmedByTypingTheName()
    {
        var client = Client(new FakeElasticsearch());
        foreach (var id in new[] { "close", "delete-documents", "delete-index" })
            Assert.Equal(ObjectActionConfirm.TypeName, Action(client, "Indices", "orders", id).Confirm);
        Assert.Equal(ObjectActionConfirm.TypeName, Action(client, "Data Streams", "logs-app", "delete-data-stream").Confirm);
        foreach (var id in new[] { "forcemerge", "read-only", "writable", "open" })
            Assert.Equal(ObjectActionConfirm.Confirm, Action(client, "Indices", "orders", id).Confirm);
        Assert.Equal(ObjectActionConfirm.Confirm, Action(client, "Aliases", "current", "remove-alias").Confirm);
        foreach (var id in new[] { "refresh", "flush", "clear-cache" })
            Assert.Equal(ObjectActionConfirm.None, Action(client, "Indices", "orders", id).Confirm);
        var delete = Action(client, "Indices", "orders", "delete-index");
        Assert.True(delete.RemovesObject);
        Assert.Equal(new[] { "Indices", "Aliases" }, delete.Reloads);
    }

    [Fact]
    public void ShowCommands_OpenAQuery()
    {
        var client = Client(new FakeElasticsearch());
        Assert.Equal("GET logs%20a/_settings", Action(client, "Indices", "logs a", "show-settings").Query);
        Assert.Equal("GET _alias/current", Action(client, "Aliases", "current", "show-alias").Query);
    }

    [Theory]
    [InlineData("refresh", "POST", "/orders/_refresh", null)]
    [InlineData("flush", "POST", "/orders/_flush", null)]
    [InlineData("clear-cache", "POST", "/orders/_cache/clear", null)]
    [InlineData("open", "POST", "/orders/_open", null)]
    [InlineData("close", "POST", "/orders/_close", null)]
    [InlineData("delete-index", "DELETE", "/orders", null)]
    [InlineData("read-only", "PUT", "/orders/_settings", """{"index.blocks.write":true}""")]
    [InlineData("delete-documents", "POST", "/orders/_delete_by_query?conflicts=proceed&refresh=true", """{"query":{"match_all":{}}}""")]
    public async Task IndexCommands_SendTheirRequest(string id, string method, string path, string? body)
    {
        var fake = new FakeElasticsearch().On(method, path, """{"acknowledged":true,"deleted":3}""");
        var result = await Client(fake).RunObjectActionAsync("Indices", "orders", id, new Dictionary<string, string>());
        Assert.True(result.Success, result.Body);
        var request = fake.Requests.Single();
        Assert.Equal((method, path), (request.Method, request.PathAndQuery));
        Assert.Equal(body, request.Body);
    }

    [Fact]
    public async Task CreatingAnIndex_ChecksTheName_ThenSetsShardsAndReplicas()
    {
        var fake = new FakeElasticsearch().On("PUT", "/orders-2025", """{"acknowledged":true}""");
        var client = Client(fake);
        var bad = await client.RunObjectActionAsync("Indices", null!, "create-index", new Dictionary<string, string> { ["name"] = "Orders", ["shards"] = "1", ["replicas"] = "1" });
        Assert.False(bad.Success);
        Assert.Contains("lower case", bad.Body);
        var noShards = await client.RunObjectActionAsync("Indices", null!, "create-index", new Dictionary<string, string> { ["name"] = "orders-2025", ["shards"] = "0", ["replicas"] = "1" });
        Assert.False(noShards.Success);
        Assert.Empty(fake.Requests);

        var created = await client.RunObjectActionAsync("Indices", null!, "create-index", new Dictionary<string, string> { ["name"] = "orders-2025", ["shards"] = "2", ["replicas"] = "0" });
        Assert.True(created.Success, created.Body);
        Assert.Equal("Index orders-2025 was created.", created.Body);
        Assert.Equal("""{"settings":{"number_of_shards":2,"number_of_replicas":0}}""", fake.Requests.Single().Body);
    }

    [Fact]
    public async Task Aliases_AreAddedToAnIndex_AndRemovedFromAllOfTheirIndices()
    {
        var fake = new FakeElasticsearch()
            .On("POST", "/_aliases", """{"acknowledged":true}""")
            .On("GET", "/_alias", """{"orders-1":{"aliases":{"current":{}}},"orders-2":{"aliases":{"current":{}}},"other":{"aliases":{}}}""");
        var client = Client(fake);

        var added = await client.RunObjectActionAsync("Indices", "orders-2", "add-alias", new Dictionary<string, string> { ["alias"] = "current" });
        Assert.True(added.Success, added.Body);
        Assert.Equal("""{"actions":[{"add":{"index":"orders-2","alias":"current"}}]}""", fake.Requests[0].Body);

        var fromGroup = await client.RunObjectActionAsync("Aliases", null!, "add-alias", new Dictionary<string, string> { ["alias"] = "all", ["index"] = "orders-*" });
        Assert.True(fromGroup.Success, fromGroup.Body);
        Assert.Contains("\"index\":\"orders-*\"", fake.Requests[1].Body);

        var removed = await client.RunObjectActionAsync("Aliases", "current", "remove-alias", new Dictionary<string, string>());
        Assert.True(removed.Success, removed.Body);
        Assert.Equal("""{"actions":[{"remove":{"indices":["orders-1","orders-2"],"alias":"current"}}]}""", fake.Requests.Last().Body);
    }

    [Fact]
    public async Task AFailedCommand_ReturnsTheMessageOfElasticsearch()
    {
        var fake = new FakeElasticsearch().On("POST", "/orders/_close",
            """{"error":{"root_cause":[{"type":"security_exception","reason":"action [indices:admin/close] is unauthorized"}]},"status":403}""", HttpStatusCode.Forbidden);
        var result = await Client(fake).RunObjectActionAsync("Indices", "orders", "close", new Dictionary<string, string>());
        Assert.False(result.Success);
        Assert.Equal(HttpStatusCode.Forbidden, result.StatusCode);
        Assert.Contains("unauthorized", result.Body);
    }

    [Fact]
    public async Task ForceMerge_UsesTheNumberOfSegments()
    {
        var fake = new FakeElasticsearch().On("POST", "/orders/_forcemerge?max_num_segments=1", "{}");
        var client = Client(fake);
        Assert.False((await client.RunObjectActionAsync("Indices", "orders", "forcemerge", new Dictionary<string, string> { ["segments"] = "none" })).Success);
        Assert.True((await client.RunObjectActionAsync("Indices", "orders", "forcemerge", new Dictionary<string, string> { ["segments"] = "1" })).Success);
    }

    [Fact]
    public async Task DataStreams_RollOverAndAreDeleted()
    {
        var fake = new FakeElasticsearch()
            .On("POST", "/logs-app/_rollover", """{"new_index":".ds-logs-app-000002"}""")
            .On("DELETE", "/_data_stream/logs-app", """{"acknowledged":true}""");
        var client = Client(fake);
        Assert.Equal("logs-app now writes to .ds-logs-app-000002.", (await client.RunObjectActionAsync("Data Streams", "logs-app", "rollover", new Dictionary<string, string>())).Body);
        Assert.True((await client.RunObjectActionAsync("Data Streams", "logs-app", "delete-data-stream", new Dictionary<string, string>())).Success);
    }

    [Fact]
    public async Task TheDashboard_ShowsTheCluster_ItsNodes_AndItsIndices()
    {
        var fake = new FakeElasticsearch()
            .On("GET", "/_cluster/health", """{"cluster_name":"production","status":"yellow","number_of_nodes":3,"number_of_data_nodes":3,"active_primary_shards":10,"active_shards":15,"relocating_shards":0,"initializing_shards":0,"unassigned_shards":5,"number_of_pending_tasks":0}""")
            .On("GET", "/_cluster/stats", """{"indices":{"count":10,"docs":{"count":65000,"deleted":12},"store":{"size_in_bytes":29569843}},"nodes":{"versions":["9.1.2"],"jvm":{"mem":{"heap_used_in_bytes":536870912,"heap_max_in_bytes":1073741824}},"fs":{"total_in_bytes":107374182400,"available_in_bytes":53687091200}}}""")
            .On("GET", "/_cat/nodes?format=json&h=name,ip,node.role,master,cpu,heap.percent,ram.percent,disk.used_percent,load_1m,uptime,version&s=name",
                """[{"name":"node-1","ip":"10.0.0.1","node.role":"cdfhilmrstw","master":"*","cpu":"12","heap.percent":"71"}]""")
            .On("GET", "/_cat/indices?format=json&h=index,health,status,pri,rep,docs.count,docs.deleted,store.size,pri.store.size,creation.date.string&s=index",
                """[{"index":".kibana_1","health":"green"},{"index":"orders","health":"yellow","status":"open","docs.count":"65000"}]""");

        var stats = await Client(fake).GetStatsAsync();

        Assert.Equal(new[] { "Cluster", "Nodes", "Disk Allocation", "Indices", "Shards", "Shard Recovery" }, stats.Custom.Keys);
        var cluster = stats.Custom["Cluster"].Single();
        var rows = cluster.Values.ToDictionary(r => (string)r[0], r => Convert.ToString(r[1], System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal("yellow", rows["Health"]);
        Assert.Equal("5", rows["Unassigned shards"]);
        Assert.Equal("65000", rows["Documents"]);
        Assert.Equal("28.2 MB", rows["Storage"]);
        Assert.Equal("512 MB of 1 GB (50%)", rows["JVM heap"]);
        Assert.Equal("50 GB used of 100 GB (50%)", rows["Disk"]);
        Assert.Equal("node-1", stats.Custom["Nodes"].Single().Values[0][0]);
        var indices = stats.Custom["Indices"].Single();
        Assert.Single(indices.Values);                         // the hidden .kibana index is left out
        Assert.Equal("orders", indices.Values[0][0]);
    }

    [Fact]
    public async Task TheDashboard_SaysWhatItMayNotRead_AndShowsTheRest()
    {
        var fake = new FakeElasticsearch()
            .On("GET", "/_cluster/health", """{"cluster_name":"c","status":"green","number_of_nodes":1}""")
            .On("GET", "/_cluster/stats", """{"error":"forbidden"}""", HttpStatusCode.Forbidden);
        var stats = await Client(fake).GetStatsAsync();
        var rows = stats.Custom["Cluster"].Single().Values.Select(r => (string)r[0]).ToList();
        Assert.Contains("Health", rows);
        Assert.DoesNotContain("Documents", rows);
        Assert.Equal("error", stats.Custom["Nodes"].Single().Columns.Single());
        Assert.Contains("404", (string)stats.Custom["Nodes"].Single().Values[0][0]);
    }

    [Theory]
    [InlineData(0L, "0 B")]
    [InlineData(812L, "812 B")]
    [InlineData(1536L, "1.5 KB")]
    [InlineData(29569843L, "28.2 MB")]
    [InlineData(1073741824L, "1 GB")]
    public void Sizes_AreShownAsPeopleReadThem(long bytes, string text) => Assert.Equal(text, ElasticsearchClient.Bytes(bytes));
}

/// <summary>Phase 2: tasks (Show Queries) with cancel, and index templates in the tree.</summary>
public class ElasticsearchOperationsTests
{
    private static ElasticsearchClient Client(FakeElasticsearch fake) =>
        new(new DatabaseConnection("es", "es", "localhost", 9200, "elastic", "pw", false) { Kind = DatabaseKind.Elasticsearch }, fake);

    private const string Tasks = """
        { "tasks": [
          { "node": "n1", "id": 7, "type": "transport", "action": "indices:data/read/search", "description": "indices[orders], search_type[QUERY_THEN_FETCH]",
            "running_time_in_nanos": 850000000, "cancellable": true },
          { "node": "n2", "id": 1234, "type": "transport", "action": "indices:data/write/reindex", "description": "reindex from [a] to [b]",
            "running_time_in_nanos": 200000000000, "cancellable": true },
          { "node": "n1", "id": 9, "type": "direct", "action": "cluster:monitor/tasks/lists[n]", "running_time_in_nanos": 50000, "cancellable": false }
        ] }
        """;

    [Fact]
    public async Task Tasks_AreListed_LongestRunningFirst()
    {
        var fake = new FakeElasticsearch().On("GET", "/_tasks?detailed=true&group_by=none", Tasks);
        var tasks = (await Client(fake).GetRunningQueriesAsync()).ToList();
        Assert.Equal(new[] { "n2:1234", "n1:7", "n1:9" }, tasks.Select(t => t.Id));
        Assert.Equal("3m20s", tasks[0].Duration);
        Assert.Equal("indices:data/write/reindex", tasks[0].Database);
        Assert.Equal("850ms", tasks[1].Duration);
        Assert.StartsWith("[cannot be cancelled]", tasks[2].Query);
        Assert.Equal("direct", tasks[2].Query[(tasks[2].Query.IndexOf(']') + 2)..]);   // no description: the type
    }

    [Theory]
    [InlineData(50_000L, "0ms")]
    [InlineData(850_000_000L, "850ms")]
    [InlineData(12_500_000_000L, "12.5s")]
    [InlineData(200_000_000_000L, "3m20s")]
    [InlineData(7_500_000_000_000L, "2h5m")]
    public void Durations_ReadAsTheQueryViewExpects(long nanos, string text)
    {
        Assert.Equal(text, ElasticsearchClient.Duration(nanos));
        Assert.NotNull(Tickbird.Core.Query.DurationText.ToMilliseconds(text));     // so the view can sort them
    }

    [Fact]
    public async Task CancellingATask_SaysWhetherItWorked()
    {
        var fake = new FakeElasticsearch()
            .On("POST", "/_tasks/n2%3A1234/_cancel", """{"nodes":{"n2":{"tasks":{"n2:1234":{}}}}}""")
            .On("POST", "/_tasks/n1%3A9/_cancel", """{"node_failures":[],"task_failures":[{"task_id":9,"node_id":"n1","reason":{"type":"illegal_argument_exception","reason":"task [n1:9] doesn't support cancellation"}}]}""");
        var client = Client(fake);
        var done = await client.KillQueryAsync("n2:1234");
        Assert.True(done.Success, done.Body);
        Assert.Equal("Task n2:1234 was cancelled.", done.Body);
        var refused = await client.KillQueryAsync("n1:9");
        Assert.False(refused.Success);
        Assert.Contains("doesn't support cancellation", refused.Body);
        Assert.False((await client.KillQueryAsync("12")).Success);         // not a task id: nothing is sent
        Assert.Equal(2, fake.Requests.Count);
    }

    [Fact]
    public async Task Templates_AreAGroupOfTheTree_WithoutDataToQuery()
    {
        var fake = new FakeElasticsearch().On("GET", "/_index_template",
            """{"index_templates":[{"name":"orders"},{"name":".hidden"},{"name":"logs"}]}""");
        var client = Client(fake);
        Assert.Equal(new[] { "logs", "orders" }, await client.GetMeasurementNamesAsync(ElasticsearchClient.TemplatesGroup));
        Assert.False(client.HoldsData(ElasticsearchClient.TemplatesGroup));
        Assert.True(client.HoldsData(ElasticsearchClient.IndicesGroup));
        Assert.Empty(await client.GetDatabaseSchemaAsync(ElasticsearchClient.TemplatesGroup));
    }

    [Fact]
    public async Task AServerWithoutComposableTemplates_HasAnEmptyGroup()
    {
        var fake = new FakeElasticsearch();      // answers 404
        Assert.Empty(await Client(fake).GetMeasurementNamesAsync(ElasticsearchClient.TemplatesGroup));
    }

    [Fact]
    public void ATemplate_OpensItsDefinition_AndIsDeletedByName()
    {
        var client = Client(new FakeElasticsearch());
        var actions = client.GetObjectActions(ElasticsearchClient.TemplatesGroup, "orders");
        var open = Assert.Single(actions, a => a.OpensOnDoubleClick);
        Assert.Equal("GET _index_template/orders", open.Query);
        Assert.Contains(actions, a => a.Query == "POST _index_template/_simulate/orders");
        var delete = actions.Single(a => a.Id == "delete-template");
        Assert.Equal(ObjectActionConfirm.TypeName, delete.Confirm);
        Assert.True(delete.RemovesObject);
        Assert.DoesNotContain(client.GetObjectActions(ElasticsearchClient.IndicesGroup, "orders"), a => a.OpensOnDoubleClick);
    }

    [Fact]
    public async Task CreatingATemplate_SendsPatternsPriorityAndSettings_WithoutReplacingOne()
    {
        var fake = new FakeElasticsearch()
            .On("PUT", "/_index_template/orders?create=true", """{"acknowledged":true}""")
            .On("DELETE", "/_index_template/orders", """{"acknowledged":true}""");
        var client = Client(fake);
        var input = new Dictionary<string, string> { ["name"] = "orders", ["patterns"] = "orders-*, sales-*", ["priority"] = "200", ["shards"] = "2", ["replicas"] = "" };

        var created = await client.RunObjectActionAsync(ElasticsearchClient.TemplatesGroup, null!, "create-template", input);
        Assert.True(created.Success, created.Body);
        Assert.Equal("Index template orders was created for orders-*, sales-*.", created.Body);
        Assert.Equal("""{"index_patterns":["orders-*","sales-*"],"priority":200,"template":{"settings":{"number_of_shards":2}}}""", fake.Requests[0].Body);

        input["patterns"] = " ";
        Assert.False((await client.RunObjectActionAsync(ElasticsearchClient.TemplatesGroup, null!, "create-template", input)).Success);
        input["patterns"] = "x-*"; input["name"] = "Bad Name";
        Assert.Contains("template", (await client.RunObjectActionAsync(ElasticsearchClient.TemplatesGroup, null!, "create-template", input)).Body);
        Assert.Single(fake.Requests);

        Assert.True((await client.RunObjectActionAsync(ElasticsearchClient.TemplatesGroup, "orders", "delete-template", new Dictionary<string, string>())).Success);
    }

    [Fact]
    public async Task TheDashboard_ListsShards_WithWhyOneIsUnassigned()
    {
        var fake = new FakeElasticsearch()
            .On("GET", "/_cluster/health", """{"cluster_name":"c","status":"yellow"}""")
            .On("GET", "/_cat/shards?format=json&h=index,shard,prirep,state,docs,store,node,ip,unassigned.reason&s=index,shard,prirep",
                """[{"index":"orders","shard":"0","prirep":"p","state":"STARTED","node":"node-1"},{"index":"orders","shard":"0","prirep":"r","state":"UNASSIGNED","unassigned.reason":"INDEX_CREATED"},{"index":".tasks","shard":"0","prirep":"p","state":"STARTED"}]""");
        var shards = (await Client(fake).GetStatsAsync()).Custom["Shards"].Single();
        Assert.Equal(2, shards.Values.Count);
        var reason = shards.Columns.IndexOf("unassigned.reason");
        Assert.Equal("INDEX_CREATED", shards.Values[1][reason]);
    }
}
