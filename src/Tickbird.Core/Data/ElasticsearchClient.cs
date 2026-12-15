using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Tickbird.Core.Data.Elasticsearch;
using Tickbird.Core.Providers;

namespace Tickbird.Core.Data;

/// <summary>
/// Elasticsearch (and OpenSearch, which speaks the same REST API) over plain HTTP. It maps onto the app's concepts so the
/// shared views work: the top level of the tree has three groups (<see cref="IndicesGroup"/>, <see cref="AliasesGroup"/>,
/// <see cref="DataStreamsGroup"/>) where other databases have databases; an index, alias or data stream is a measurement;
/// its mapping gives the field list, and keyword fields are the "tags" whose values IntelliSense offers.
/// <para>
/// A query tab runs a REST request (<c>GET my-index/_search</c> and a Query DSL body) or SQL (the <c>_sql</c> endpoint),
/// see <see cref="ElasticsearchRequest"/>. SQL can be turned into Query DSL with <see cref="TranslateQueryAsync"/>
/// (<c>_sql/translate</c>). Results are flattened by <see cref="ElasticsearchResults"/>.
/// </para>
/// Plain HttpClient keeps the client small and the same on Windows, Linux and macOS, and works with Elasticsearch 7, 8 and 9
/// and OpenSearch alike (the official client checks the product and refuses the others).
/// </summary>
public sealed class ElasticsearchClient : DatabaseClient, IDisposable
{
    /// <summary>The tree group listing the indices (hidden and system indices, whose names start with a dot, are left out).</summary>
    public const string IndicesGroup = "Indices";

    /// <summary>The tree group listing the aliases.</summary>
    public const string AliasesGroup = "Aliases";

    /// <summary>The tree group listing the data streams.</summary>
    public const string DataStreamsGroup = "Data Streams";

    /// <summary>The tree group listing the index templates (composable templates, <c>_index_template</c>).</summary>
    public const string TemplatesGroup = "Index Templates";

    /// <summary>The tree group listing the snapshot repositories; the snapshots are commands of a repository.</summary>
    public const string RepositoriesGroup = "Snapshot Repositories";

    /// <summary>The tree group listing the users of the native realm (empty when security is off).</summary>
    public const string UsersGroup = "Users";

    /// <summary>The tree group listing the security roles (empty when security is off).</summary>
    public const string RolesGroup = "Roles";

    /// <summary>The default HTTP port of Elasticsearch.</summary>
    public const ushort HttpPort = 9200;

    /// <summary>Rows asked per page of a SQL query.</summary>
    public const int SqlFetchSize = 1000;

    /// <summary>The most rows a SQL query reads (further pages are not fetched; add LIMIT or narrow the query).</summary>
    public const int SqlMaxRows = 10000;

    /// <summary>Documents shown by the starter query of an index.</summary>
    public const int SamplePageSize = 100;

    /// <summary>Values asked for one keyword field (IntelliSense and Show Keyword Values).</summary>
    public const int TagValueLimit = 500;

    private const DatabaseCapabilities Capabilities =
        DatabaseCapabilities.TagKeys | DatabaseCapabilities.TagValues | DatabaseCapabilities.FieldKeys
        | DatabaseCapabilities.Diagnostics | DatabaseCapabilities.TranslateQuery | DatabaseCapabilities.Statistics
        | DatabaseCapabilities.AllRecordOperations | DatabaseCapabilities.RunningQueries;

    /// <summary>How Elasticsearch looks in the app.</summary>
    public static readonly DatabaseProfile Profile = new(DatabaseKind.Elasticsearch, "Elasticsearch", HttpPort, isSql: true,
        AuthenticationStyle.UsernamePasswordOrApiKey, Capabilities,
        new DatabaseTerms("Index", "Indices", "Keyword Fields", "Keyword Values", "Mapping", "Shards", "Delete All Documents",
            "Continuous Query", "Retention Policy", "User", "Continuous Queries", "Retention Policies", "Users")
        {
            Database = "Group",
            Databases = "Groups"
        },
        connection => new ElasticsearchClient(connection))
    {
        UsesDatabaseName = false,
        SupportsSkipTlsVerify = true,
        SupportsMultipleHosts = true,
        SupportsCertificateFingerprint = true,
        ValidateConnection = ValidateFingerprint,
        OpenRunsSampleQuery = true,
        TranslateQueryText = "Convert to Query DSL",
        TranslateFromName = "SQL",
        TranslateToName = "Query DSL",
        VersionLabel = "Elasticsearch Version",
        UrlSchemes = new[] { "elasticsearch", "elastic", "es", "http", "https" },
        SignInHint = "Leave the user empty and put an API key in the password box to sign in with an API key. "
                     + "A new Elasticsearch 8 has the user elastic and needs HTTPS (turn on Use SSL, and Skip TLS verification for its self-signed certificate).",
        ConnectionHint = "Connects to the REST API (port 9200). For a cluster, list its nodes in Host (server1, server2, server3): the next one is used when one is down. "
                         + "Sign in with a user and password, or leave the user empty and enter an API key as the password.",
        SampleQuery = SampleSearch,
        CompletionExtras = new (string, string, bool)[]
        {
            ("MATCH()", "Full-text match (SQL)", true), ("QUERY()", "Query string (SQL)", true), ("SCORE()", "Relevance score (SQL)", true),
            ("HISTOGRAM()", "Bucket by interval (SQL)", true), ("DATE_TRUNC()", "Truncate a date (SQL)", true),
            ("TODAY()", "Today's date (SQL)", true), ("NOW()", "The current time (SQL)", true),
            ("GET", "REST request: GET index/_search", false), ("POST", "REST request: POST index/_search", false),
            ("_search", "Search endpoint", false), ("_count", "Count endpoint", false), ("_mapping", "Mapping endpoint", false),
            ("match_all", "Query DSL", false), ("bool", "Query DSL", false), ("must", "Query DSL", false), ("filter", "Query DSL", false),
            ("should", "Query DSL", false), ("must_not", "Query DSL", false), ("term", "Query DSL", false), ("terms", "Query DSL", false),
            ("range", "Query DSL", false), ("match", "Query DSL", false), ("aggs", "Query DSL", false), ("size", "Query DSL", false),
        }
    };

    /// <summary>How long connecting to one node may take before the next node is tried.</summary>
    public static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(10);

    private readonly HttpClient http;
    private readonly IReadOnlyList<Uri> nodes;
    private int current;

    public ElasticsearchClient(DatabaseConnection connection) : this(connection, null) { }

    /// <summary>Creates the client. Tests pass a handler that answers without a server.</summary>
    public ElasticsearchClient(DatabaseConnection connection, HttpMessageHandler? handler) : base(connection)
    {
        nodes = NodesOf(connection);
        http = new HttpClient(handler ?? CreateHandler(connection), disposeHandler: true) { Timeout = TimeSpan.FromMinutes(5) };
        if (AuthorizationOf(connection) is { } authorization) http.DefaultRequestHeaders.Authorization = authorization;
        http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }

    /// <summary>
    /// The handler for a real server: connecting to a node gives up after <see cref="ConnectTimeout"/> (so the next node is
    /// tried soon), and the server certificate is checked against the fingerprint, accepted as is (Skip TLS verification or
    /// the app-wide setting), or checked as usual.
    /// </summary>
    private static SocketsHttpHandler CreateHandler(DatabaseConnection connection)
    {
        var handler = new SocketsHttpHandler { ConnectCallback = ConnectWithTimeoutAsync, PooledConnectionLifetime = TimeSpan.FromMinutes(5) };
        var fingerprint = NormalizeFingerprint(connection.CertificateFingerprint);
        if (fingerprint != null)
            handler.SslOptions.RemoteCertificateValidationCallback = (_, certificate, chain, _) =>
                MatchesFingerprint(certificate as X509Certificate2, chain, fingerprint);
        else if (connection.SkipTlsVerify || DatabaseClientFactory.AllowUntrustedSsl())
            handler.SslOptions.RemoteCertificateValidationCallback = (_, _, _, _) => true;
        return handler;
    }

    private static async ValueTask<Stream> ConnectWithTimeoutAsync(SocketsHttpConnectionContext context, CancellationToken cancellationToken)
    {
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(ConnectTimeout);
        try
        {
            await socket.ConnectAsync(context.DnsEndPoint, timeout.Token).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            socket.Dispose();
            throw new SocketException((int)SocketError.TimedOut);        // a node that does not answer: try the next
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>
    /// The nodes of the connection, in the order they are tried: one per host of the host box (<c>server1, server2:9201</c>),
    /// each with its own port or the connection's port, over https when Use SSL is on.
    /// </summary>
    public static IReadOnlyList<Uri> NodesOf(DatabaseConnection connection)
    {
        var port = connection.Port == 0 ? HttpPort : connection.Port;
        var scheme = connection.UseSsl ? "https" : "http";
        var hosts = ConnectionAdvisor.HostsWithPorts(connection.Host, port);
        if (hosts.Count == 0) hosts = new[] { (ConnectionAdvisor.CleanHost(connection.Host), port) };
        return hosts.Select(h =>
        {
            var host = h.Host.Contains(':') && !h.Host.StartsWith('[') ? "[" + h.Host + "]" : h.Host;      // IPv6
            return new Uri($"{scheme}://{host}:{h.Port.ToString(CultureInfo.InvariantCulture)}/");
        }).ToList();
    }

    /// <summary>The address of the REST API of the first node: <c>https://host:9200/</c>.</summary>
    public static Uri BaseAddressOf(DatabaseConnection connection) => NodesOf(connection)[0];

    /// <summary>The node requests go to now: the first one, or the last one that answered after a failover.</summary>
    public Uri CurrentNode => nodes[Volatile.Read(ref current)];

    /// <summary>
    /// True when a request failed before it reached the node (it could not be found, connected to or its certificate was not
    /// accepted), so it is safe to send it to the next node, even a write. An error answer (401, 404...) is not a node failure.
    /// </summary>
    public static bool IsUnreachable(HttpRequestException error) =>
        error.HttpRequestError is HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError or HttpRequestError.SecureConnectionError;

    // ------------------------------------------------------------------ certificate fingerprint

    /// <summary>A fingerprint as hex digits in upper case, without colons, dashes or spaces; null when empty.</summary>
    public static string? NormalizeFingerprint(string? fingerprint)
    {
        if (string.IsNullOrWhiteSpace(fingerprint)) return null;
        var hex = new string(fingerprint.Where(c => c is not (':' or '-' or ' ' or '\t')).ToArray()).ToUpperInvariant();
        return hex.Length == 0 ? null : hex;
    }

    /// <summary>True for a SHA-256 fingerprint: 64 hex digits, colons allowed (<c>AB:CD:…</c>, as openssl and Elasticsearch print it).</summary>
    public static bool IsValidFingerprint(string? fingerprint) =>
        NormalizeFingerprint(fingerprint) is { Length: 64 } hex && hex.All(Uri.IsHexDigit);

    /// <summary>
    /// True when the server's certificate, or a certificate of its chain (the CA that signed it), has the SHA-256 fingerprint.
    /// The usual checks (a trusted CA, the host name) are replaced by this one, which is what a pinned certificate means.
    /// </summary>
    public static bool MatchesFingerprint(X509Certificate2? certificate, X509Chain? chain, string fingerprint)
    {
        var wanted = NormalizeFingerprint(fingerprint);
        if (certificate == null || wanted == null) return false;
        if (Sha256(certificate) == wanted) return true;
        return chain != null && chain.ChainElements.Any(element => Sha256(element.Certificate) == wanted);
    }

    private static string Sha256(X509Certificate2 certificate) => certificate.GetCertHashString(HashAlgorithmName.SHA256);

    /// <summary>The connection checks of the dialog: a fingerprint must be a SHA-256 one, and needs Use SSL.</summary>
    public static string? ValidateFingerprint(DatabaseConnection connection)
    {
        if (string.IsNullOrWhiteSpace(connection.CertificateFingerprint)) return null;
        if (!IsValidFingerprint(connection.CertificateFingerprint))
            return "The certificate fingerprint must be a SHA-256 fingerprint: 64 hexadecimal digits (colons are allowed).";
        return connection.UseSsl ? null : "Turn on Use SSL to check the certificate fingerprint.";
    }

    /// <summary>
    /// How the connection signs in: an API key (<c>Authorization: ApiKey …</c>) when it has a token, basic authentication
    /// when it has a user, or nothing for an open cluster.
    /// </summary>
    public static AuthenticationHeaderValue? AuthorizationOf(DatabaseConnection connection)
    {
        if (!string.IsNullOrWhiteSpace(connection.Token)) return new AuthenticationHeaderValue("ApiKey", connection.Token.Trim());
        if (!string.IsNullOrWhiteSpace(connection.Username))
            return new AuthenticationHeaderValue("Basic",
                Convert.ToBase64String(Encoding.UTF8.GetBytes(connection.Username + ":" + (connection.Password ?? ""))));
        return null;
    }

    /// <summary>The starter query of an index: its first page of documents (change <c>from</c> for the next page).</summary>
    public static string SampleSearch(string index) =>
        $"GET {Uri.EscapeDataString(index).Replace("%2A", "*")}/_search\n"
        + "{\n  \"query\": { \"match_all\": {} },\n  \"from\": 0,\n  \"size\": " + SamplePageSize.ToString(CultureInfo.InvariantCulture) + "\n}";

    public void Dispose() => http.Dispose();

    // ------------------------------------------------------------------ tree

    /// <summary>
    /// The groups of the tree. Reads the cluster first, so a wrong password or host fails here (the connection test relies on it).
    /// </summary>
    public override async Task<IEnumerable<string>> GetDatabaseNamesAsync()
    {
        await GetJsonAsync("").ConfigureAwait(false);
        return new[] { IndicesGroup, AliasesGroup, DataStreamsGroup, TemplatesGroup, RepositoriesGroup, UsersGroup, RolesGroup };
    }

    public override async Task<IEnumerable<string>> GetMeasurementNamesAsync(string database)
    {
        switch (database)
        {
            case AliasesGroup:
                return (await GetAliasesAsync().ConfigureAwait(false)).Keys.OrderBy(n => n, StringComparer.Ordinal).ToList();
            case DataStreamsGroup:
                return (await GetDataStreamsAsync().ConfigureAwait(false)).Keys.OrderBy(n => n, StringComparer.Ordinal).ToList();
            case TemplatesGroup:
                return await GetTemplateNamesAsync().ConfigureAwait(false);
            case RepositoriesGroup:
                return await GetKeysAsync("_snapshot", security: false).ConfigureAwait(false);
            case UsersGroup:
                return await GetKeysAsync("_security/user", security: true).ConfigureAwait(false);
            case RolesGroup:
                return await GetKeysAsync("_security/role", security: true).ConfigureAwait(false);
            default:
                var json = await GetJsonAsync("_cat/indices?format=json&h=index&s=index").ConfigureAwait(false);
                return (json as JArray ?? new JArray()).Select(i => (string?)i["index"])
                    .Where(n => !string.IsNullOrEmpty(n) && !IsHidden(n)).Select(n => n!).ToList();
        }
    }

    /// <summary>Hidden and system indices (<c>.kibana</c>, <c>.ds-…</c> backing indices) start with a dot.</summary>
    public static bool IsHidden(string name) => name.StartsWith('.');

    /// <summary>Alias → the indices it points at.</summary>
    private async Task<Dictionary<string, List<string>>> GetAliasesAsync()
    {
        var json = await GetJsonAsync("_alias").ConfigureAwait(false) as JObject ?? new JObject();
        var result = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var index in json.Properties())
            foreach (var alias in (index.Value["aliases"] as JObject ?? new JObject()).Properties())
            {
                if (IsHidden(alias.Name)) continue;
                if (!result.TryGetValue(alias.Name, out var list)) result[alias.Name] = list = new List<string>();
                list.Add(index.Name);
            }
        return result;
    }

    /// <summary>Data stream → its backing indices. Empty on a server without data streams (before 7.9, OpenSearch 1).</summary>
    private async Task<Dictionary<string, List<string>>> GetDataStreamsAsync()
    {
        JToken json;
        try { json = await GetJsonAsync("_data_stream").ConfigureAwait(false); }
        catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.BadRequest or HttpStatusCode.MethodNotAllowed)
        {
            return new Dictionary<string, List<string>>();
        }
        var result = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var stream in (json["data_streams"] as JArray ?? new JArray()).OfType<JObject>())
        {
            var name = (string?)stream["name"];
            if (string.IsNullOrEmpty(name) || IsHidden(name)) continue;
            result[name] = (stream["indices"] as JArray ?? new JArray()).Select(i => (string?)i["index_name"]).Where(n => n != null).Select(n => n!).ToList();
        }
        return result;
    }

    /// <summary>The index templates. Empty on a server without composable templates (before 7.8).</summary>
    private async Task<IReadOnlyList<string>> GetTemplateNamesAsync()
    {
        JToken json;
        try { json = await GetJsonAsync("_index_template").ConfigureAwait(false); }
        catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.BadRequest or HttpStatusCode.MethodNotAllowed)
        {
            return Array.Empty<string>();
        }
        return (json["index_templates"] as JArray ?? new JArray()).Select(t => (string?)t["name"])
            .Where(n => !string.IsNullOrEmpty(n) && !IsHidden(n)).Select(n => n!).OrderBy(n => n, StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// The names of an API that answers an object by name (<c>_snapshot</c>, <c>_security/user</c>), without hidden ones.
    /// Empty when the server does not have it, or (<paramref name="security"/>) when security is off; a user who may not
    /// read it gets the error.
    /// </summary>
    private async Task<IReadOnlyList<string>> GetKeysAsync(string path, bool security)
    {
        JToken json;
        try { json = await GetJsonAsync(path).ConfigureAwait(false); }
        catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.BadRequest or HttpStatusCode.MethodNotAllowed
                                              || (security && ex.StatusCode == HttpStatusCode.InternalServerError))
        {
            return Array.Empty<string>();
        }
        return (json as JObject ?? new JObject()).Properties().Select(p => p.Name).Where(n => !IsHidden(n))
            .OrderBy(n => n, StringComparer.Ordinal).ToList();
    }

    /// <summary>Templates, repositories, users and roles describe the cluster; they hold no documents or fields to query.</summary>
    public override bool HoldsData(string database) => database is not (TemplatesGroup or RepositoriesGroup or UsersGroup or RolesGroup);

    // ------------------------------------------------------------------ fields

    public override async Task<IEnumerable<FieldKey>> GetFieldKeysAsync(string database, string measurement)
    {
        Require(measurement, nameof(measurement));
        var json = await GetJsonAsync(EscapePath(measurement) + "/_mapping").ConfigureAwait(false) as JObject ?? new JObject();
        return ElasticsearchResults.MappingFields(json);
    }

    public override async Task<IEnumerable<string>> GetTagKeysAsync(string database, string measurement) =>
        (await GetFieldKeysAsync(database, measurement).ConfigureAwait(false))
        .Where(f => ElasticsearchResults.IsKeywordType(f.Type)).Select(f => f.Name).ToList();

    /// <summary>The most common values of a keyword field, from a <c>terms</c> aggregation.</summary>
    public override async Task<IEnumerable<TagValue>> GetTagValuesAsync(string database, string measurement, string tag)
    {
        Require(measurement, nameof(measurement));
        Require(tag, nameof(tag));
        var body = TagValuesBody(tag);
        var json = await SendJsonAsync(HttpMethod.Post, EscapePath(measurement) + "/_search", body.ToString(Formatting.None)).ConfigureAwait(false);
        var buckets = json["aggregations"]?["values"]?["buckets"] as JArray ?? new JArray();
        return buckets.Select(b => (string?)b["key_as_string"] ?? Convert.ToString(ElasticsearchResults.ToValue(b["key"]), CultureInfo.InvariantCulture))
            .Where(v => !string.IsNullOrEmpty(v)).Select(v => new TagValue(tag, v!)).ToList();
    }

    /// <summary>The search that lists a field's values (exposed for tests).</summary>
    public static JObject TagValuesBody(string field) => new()
    {
        ["size"] = 0,
        ["aggs"] = new JObject { ["values"] = new JObject { ["terms"] = new JObject { ["field"] = field, ["size"] = TagValueLimit } } }
    };

    /// <summary>
    /// The fields of every index, alias or data stream of a group, from one <c>_mapping</c> request (and the alias or data
    /// stream list), so IntelliSense does not ask index by index.
    /// </summary>
    public override async Task<IReadOnlyList<MeasurementSchema>> GetDatabaseSchemaAsync(string database)
    {
        if (!HoldsData(database)) return Array.Empty<MeasurementSchema>();
        var mapping = await GetJsonAsync("_mapping?expand_wildcards=all").ConfigureAwait(false) as JObject ?? new JObject();
        Dictionary<string, List<string>> members = database switch
        {
            AliasesGroup => await GetAliasesAsync().ConfigureAwait(false),
            DataStreamsGroup => await GetDataStreamsAsync().ConfigureAwait(false),
            _ => mapping.Properties().Select(p => p.Name).Where(n => !IsHidden(n)).ToDictionary(n => n, n => new List<string> { n }, StringComparer.Ordinal)
        };
        return members.OrderBy(m => m.Key, StringComparer.OrdinalIgnoreCase).Select(m =>
        {
            var fields = ElasticsearchResults.MappingFields(mapping, m.Value);
            return new MeasurementSchema(m.Key, fields.Where(f => !ElasticsearchResults.IsKeywordType(f.Type)).ToList(),
                fields.Where(f => ElasticsearchResults.IsKeywordType(f.Type)).Select(f => f.Name).ToList());
        }).ToList();
    }

    // ------------------------------------------------------------------ queries

    public override Task<IEnumerable<ResultSeries>> QueryAsync(string database, string query) =>
        QueryAsync(database, query, CancellationToken.None);

    /// <summary>Runs a REST request or a SQL query (see <see cref="ElasticsearchRequest"/>).</summary>
    public override async Task<IEnumerable<ResultSeries>> QueryAsync(string database, string query, CancellationToken cancellationToken)
    {
        var request = ElasticsearchRequest.Parse(query);
        if (request.Kind == ElasticsearchQueryKind.Sql) return new[] { await QuerySqlAsync(request.Text, cancellationToken).ConfigureAwait(false) };

        var method = new HttpMethod(request.Method);
        // _bulk and _msearch take one JSON value per line.
        var ndjson = request.Path.Contains("_bulk", StringComparison.Ordinal) || request.Path.Contains("_msearch", StringComparison.Ordinal);
        var body = request.Body == null ? null : ndjson ? ToNdjson(request.Body) : request.Body;
        var text = await SendAsync(method, request.Path, body, ndjson ? "application/x-ndjson" : "application/json", cancellationToken).ConfigureAwait(false);
        if (method == HttpMethod.Head) return new[] { ElasticsearchResults.Properties(new JObject { ["exists"] = true }) };
        // _cat without format=json answers in text: one column of lines.
        if (!LooksLikeJson(text))
            return new[] { new ResultSeries(null, new List<string> { "response" }, new Dictionary<string, string>(),
                text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => (IList<object>)new List<object> { l.TrimEnd('\r') }).ToList()) };
        return ElasticsearchResults.FromResponse(text);
    }

    /// <summary>Runs SQL page by page (cursor) up to <see cref="SqlMaxRows"/> rows, then closes the cursor.</summary>
    private async Task<ResultSeries> QuerySqlAsync(string sql, CancellationToken cancellationToken)
    {
        var first = await SendJsonAsync(HttpMethod.Post, "_sql?format=json", SqlBody(sql).ToString(Formatting.None), cancellationToken).ConfigureAwait(false) as JObject
                    ?? new JObject();
        var pages = new List<JArray>();
        var rows = (first["rows"] as JArray)?.Count ?? 0;
        var cursor = (string?)first["cursor"];
        while (!string.IsNullOrEmpty(cursor) && rows < SqlMaxRows)
        {
            var next = await SendJsonAsync(HttpMethod.Post, "_sql?format=json", new JObject { ["cursor"] = cursor }.ToString(Formatting.None), cancellationToken)
                .ConfigureAwait(false);
            var page = next["rows"] as JArray ?? new JArray();
            pages.Add(page);
            rows += page.Count;
            cursor = (string?)next["cursor"];
            if (page.Count == 0) break;
        }
        if (!string.IsNullOrEmpty(cursor))
        {
            try { await SendAsync(HttpMethod.Post, "_sql/close", new JObject { ["cursor"] = cursor }.ToString(Formatting.None), "application/json", CancellationToken.None).ConfigureAwait(false); }
            catch (HttpRequestException) { /* the cursor expires by itself */ }
        }
        var result = ElasticsearchResults.FromSql(first, pages);
        while (result.Values.Count > SqlMaxRows) result.Values.RemoveAt(result.Values.Count - 1);
        return result;
    }

    /// <summary>The body of a SQL request (exposed for tests).</summary>
    public static JObject SqlBody(string sql) => new() { ["query"] = ElasticsearchRequest.CleanSql(sql), ["fetch_size"] = SqlFetchSize };

    /// <summary>
    /// Turns SQL into Query DSL with <c>_sql/translate</c> and returns the editor text <c>GET index/_search</c> followed by the
    /// DSL. Text that already is a REST request is returned unchanged.
    /// </summary>
    public override async Task<string> TranslateQueryAsync(string database, string query, CancellationToken cancellationToken = default)
    {
        var request = ElasticsearchRequest.Parse(query);
        if (request.Kind != ElasticsearchQueryKind.Sql)
            throw new InvalidOperationException("This is already a Query DSL request. Write a SQL query (SELECT … FROM index) to convert it.");
        var dsl = await SendAsync(HttpMethod.Post, "_sql/translate", new JObject { ["query"] = request.Text }.ToString(Formatting.None),
            "application/json", cancellationToken).ConfigureAwait(false);
        return TranslatedText(request.Text, dsl);
    }

    /// <summary>True for SQL, which can be converted; a REST request or a JSON body is Query DSL already.</summary>
    public override bool IsTranslatable(string query)
    {
        if (string.IsNullOrWhiteSpace(query)) return false;
        try { return ElasticsearchRequest.Parse(query).Kind == ElasticsearchQueryKind.Sql; }
        catch (Exception ex) when (ex is FormatException or ArgumentException) { return false; }   // a request with a broken body
    }

    /// <summary>The editor text for the answer of <c>_sql/translate</c> to a SQL query (exposed for tests).</summary>
    public static string TranslatedText(string sql, string translateResponse) =>
        ElasticsearchRequest.FormatSearch(ElasticsearchRequest.FindIndex(sql), translateResponse);

    // ------------------------------------------------------------------ server

    public override async Task<PingResponse> PingAsync()
    {
        var watch = Stopwatch.StartNew();
        var info = await GetJsonAsync("").ConfigureAwait(false);
        watch.Stop();
        return new PingResponse(true, watch.Elapsed, VersionOf(info));
    }

    /// <summary>The version from <c>GET /</c>: <c>8.15.0</c>, or <c>OpenSearch 2.17.0</c>.</summary>
    public static string VersionOf(JToken info)
    {
        var number = (string?)info["version"]?["number"] ?? "unknown";
        var distribution = (string?)info["version"]?["distribution"];
        if (string.IsNullOrEmpty(distribution) || distribution == "elasticsearch") return number;
        var product = distribution == "opensearch" ? "OpenSearch" : CultureInfo.InvariantCulture.TextInfo.ToTitleCase(distribution);
        return $"{product} {number}";
    }

    public override async Task<ServerDiagnostics> GetDiagnosticsAsync()
    {
        var info = await GetJsonAsync("").ConfigureAwait(false);
        var properties = new List<KeyValuePair<string, string>>
        {
            new("Cluster", (string?)info["cluster_name"] ?? ""), new("Node", (string?)info["name"] ?? ""),
            new("Version", VersionOf(info)), new("Build", (string?)info["version"]?["build_hash"] ?? ""),
            new("Build date", (string?)info["version"]?["build_date"] ?? ""), new("Lucene", (string?)info["version"]?["lucene_version"] ?? ""),
        };
        try
        {
            var health = await GetJsonAsync("_cluster/health").ConfigureAwait(false);
            foreach (var (key, label) in new[] { ("status", "Health"), ("number_of_nodes", "Nodes"), ("number_of_data_nodes", "Data nodes"),
                         ("active_primary_shards", "Primary shards"), ("active_shards", "Active shards"), ("unassigned_shards", "Unassigned shards"),
                         ("active_shards_percent_as_number", "Active shards %") })
                properties.Add(new(label, Convert.ToString(ElasticsearchResults.ToValue(health[key]), CultureInfo.InvariantCulture) ?? ""));
        }
        catch (HttpRequestException ex) { properties.Add(new("Health", "Not allowed: " + ex.Message)); }
        return new ServerDiagnostics
        {
            Hostname = Connection.Host, BuildVersion = VersionOf(info), CurrentTime = DateTime.UtcNow, Properties = properties
        };
    }

    // ------------------------------------------------------------------ documents (insert, edit, delete a record)

    /// <summary>A search of named indices can be edited (see <see cref="ElasticsearchDocuments.FindSearchTarget"/>); SQL results have no <c>_id</c>.</summary>
    public override string FindRecordTable(string query) => ElasticsearchDocuments.FindSearchTarget(query)!;

    /// <summary>The edit form of the searched index, alias or pattern: <c>_index</c>, <c>_id</c> and the fields of its mapping.</summary>
    public override async Task<RecordSchema> GetRecordSchemaAsync(string database, string table)
    {
        Require(table, nameof(table));
        var mapping = await GetJsonAsync(EscapePath(table) + "/_mapping").ConfigureAwait(false) as JObject ?? new JObject();
        return ElasticsearchDocuments.SchemaOf(table, mapping);
    }

    /// <summary>
    /// Indexes a new document into the index typed in <c>_index</c> (or the searched one), with the id typed in <c>_id</c> (or
    /// one Elasticsearch makes up). A document that already has that id is not replaced. Waits for the next refresh, so running
    /// the search again shows it.
    /// </summary>
    public override async Task<CommandResult> InsertRecordAsync(string database, RecordSchema schema, IReadOnlyDictionary<string, object> values)
    {
        var index = Text(values, ElasticsearchDocuments.IndexColumn) ?? schema.Table;
        if (ElasticsearchDocuments.IsPattern(index))
            return Failed($"{index} names several indices. Type the index the document goes into in the _index box.");
        var id = Text(values, ElasticsearchDocuments.IdColumn);
        var fields = values.Where(v => v.Key is not (ElasticsearchDocuments.IndexColumn or ElasticsearchDocuments.IdColumn))
            .Select(v => new KeyValuePair<string, object?>(v.Key, v.Value));
        var document = ElasticsearchDocuments.ToDocument(schema, fields);
        if (!document.HasValues) return Failed("Enter a value for at least one field.");
        var path = id == null ? $"{EscapePath(index)}/_doc?refresh=wait_for" : $"{EscapePath(index)}/_create/{Uri.EscapeDataString(id)}?refresh=wait_for";
        return await CommandAsync(HttpMethod.Post, path, document.ToString(Formatting.None),
            answer => $"Document {(string?)answer["_id"]} was added to {(string?)answer["_index"] ?? index}.").ConfigureAwait(false);
    }

    /// <summary>Changes the fields that were edited (a partial update: the other fields of the document stay as they are).</summary>
    public override async Task<CommandResult> UpdateRecordAsync(string database, RecordSchema schema,
        IReadOnlyDictionary<string, object> original, IReadOnlyDictionary<string, object> changes)
    {
        if (DocumentOf(original) is not { } document) return Failed("The result does not include _index and _id, so the document cannot be found.");
        var (index, id) = document;
        if (changes.Keys.Any(k => k is ElasticsearchDocuments.IndexColumn or ElasticsearchDocuments.IdColumn))
            return Failed("The index and id of a document cannot be changed. Insert a new document instead.");
        var doc = ElasticsearchDocuments.ToDocument(schema, changes.Select(c => new KeyValuePair<string, object?>(c.Key, c.Value)));
        var body = new JObject { ["doc"] = doc }.ToString(Formatting.None);
        return await CommandAsync(HttpMethod.Post, $"{EscapePath(index)}/_update/{Uri.EscapeDataString(id)}?refresh=wait_for", body,
            answer => (string?)answer["result"] == "noop" ? $"Document {id} already had those values." : $"Document {id} in {index} was changed.").ConfigureAwait(false);
    }

    public override async Task<CommandResult> DeleteRecordAsync(string database, RecordSchema schema, IReadOnlyDictionary<string, object> original)
    {
        if (DocumentOf(original) is not { } document) return Failed("The result does not include _index and _id, so the document cannot be found.");
        var (index, id) = document;
        return await CommandAsync(HttpMethod.Delete, $"{EscapePath(index)}/_doc/{Uri.EscapeDataString(id)}?refresh=wait_for", null,
            _ => $"Document {id} was deleted from {index}.").ConfigureAwait(false);
    }

    private static (string Index, string Id)? DocumentOf(IReadOnlyDictionary<string, object> record)
    {
        var index = Text(record, ElasticsearchDocuments.IndexColumn);
        var id = Text(record, ElasticsearchDocuments.IdColumn);
        return index == null || id == null ? null : (index, id);
    }

    private static string? Text(IReadOnlyDictionary<string, object> values, string key) =>
        values.TryGetValue(key, out var value) && Convert.ToString(value, CultureInfo.InvariantCulture) is { Length: > 0 } text ? text.Trim() : null;

    // ------------------------------------------------------------------ tree actions (indices, aliases, data streams)

    /// <summary>The ids of <see cref="GetObjectActions"/>.</summary>
    public static class Actions
    {
        public const string CreateIndex = "create-index", AddAlias = "add-alias", RemoveAlias = "remove-alias",
            Refresh = "refresh", Flush = "flush", ClearCache = "clear-cache", ForceMerge = "forcemerge",
            Open = "open", Close = "close", ReadOnly = "read-only", Writable = "writable",
            DeleteDocuments = "delete-documents", DeleteIndex = "delete-index",
            Rollover = "rollover", DeleteDataStream = "delete-data-stream",
            CreateTemplate = "create-template", DeleteTemplate = "delete-template",
            RegisterRepository = "register-repository", VerifyRepository = "verify-repository", RemoveRepository = "remove-repository",
            CreateSnapshot = "create-snapshot", RestoreSnapshot = "restore-snapshot", DeleteSnapshot = "delete-snapshot",
            CreateUser = "create-user", ChangePassword = "change-password", SetRoles = "set-roles", EnableUser = "enable-user",
            DisableUser = "disable-user", DeleteUser = "delete-user", CreateRole = "create-role", DeleteRole = "delete-role",
            RetryAllocation = "retry-allocation", ShardAllocation = "shard-allocation", Rebalancing = "rebalancing",
            Watermarks = "watermarks", RecoveryBandwidth = "recovery-bandwidth", ClusterReadOnly = "cluster-read-only",
            RequireNames = "require-names", AutoCreateIndex = "auto-create-index";

        /// <summary>The choice that removes a cluster setting, so its default applies again.</summary>
        public const string Default = "(default)";
    }

    public override IReadOnlyList<ObjectAction> GetObjectActions(string database, string measurement)
    {
        if (string.IsNullOrEmpty(measurement))
            return (database ?? ObjectAction.ConnectionNode) switch
            {
                IndicesGroup => new[]
                {
                    new ObjectAction(Actions.CreateIndex, "Create Index…", "CreateDatabase")
                    {
                        Inputs = new[] { new ObjectActionInput("name", "Name"), new ObjectActionInput("shards", "Primary shards", "1"), new ObjectActionInput("replicas", "Replicas", "1") },
                        Reloads = new[] { IndicesGroup }
                    }
                },
                AliasesGroup => new[]
                {
                    new ObjectAction(Actions.AddAlias, "Add Alias…", "CreateDatabase")
                    {
                        Inputs = new[] { new ObjectActionInput("alias", "Alias"), new ObjectActionInput("index", "Index or pattern") },
                        Reloads = new[] { AliasesGroup }
                    }
                },
                ObjectAction.ConnectionNode => ClusterActions(),
                RepositoriesGroup => new[]
                {
                    new ObjectAction(Actions.RegisterRepository, "Register Repository…", "CreateDatabase")
                    {
                        Inputs = new[]
                        {
                            new ObjectActionInput("name", "Name"),
                            new ObjectActionInput("type", "Type", "fs") { Choices = new[] { "fs", "url", "s3", "gcs", "azure", "hdfs", "source" } },
                            new ObjectActionInput("settings", "Settings (JSON)", "{ \"location\": \"backups\" }")
                        },
                        Reloads = new[] { RepositoriesGroup }
                    }
                },
                UsersGroup => new[]
                {
                    new ObjectAction(Actions.CreateUser, "Create User…", "Users")
                    {
                        Inputs = new[]
                        {
                            new ObjectActionInput("username", "User name"), new ObjectActionInput("password", "Password") { IsPassword = true },
                            new ObjectActionInput("roles", "Roles (comma separated)", "", Required: false),
                            new ObjectActionInput("full_name", "Full name", "", Required: false)
                        },
                        Reloads = new[] { UsersGroup }
                    }
                },
                RolesGroup => new[]
                {
                    new ObjectAction(Actions.CreateRole, "Create Role…", "Users")
                    {
                        Inputs = new[]
                        {
                            new ObjectActionInput("name", "Name"),
                            new ObjectActionInput("cluster", "Cluster privileges (comma separated)", "monitor", Required: false),
                            new ObjectActionInput("indices", "Index patterns (comma separated)"),
                            new ObjectActionInput("privileges", "Index privileges (comma separated)", "read")
                        },
                        Reloads = new[] { RolesGroup }
                    }
                },
                TemplatesGroup => new[]
                {
                    new ObjectAction(Actions.CreateTemplate, "Create Template…", "CreateDatabase")
                    {
                        Inputs = new[]
                        {
                            new ObjectActionInput("name", "Name"), new ObjectActionInput("patterns", "Index patterns (comma separated)"),
                            new ObjectActionInput("priority", "Priority", "100"), new ObjectActionInput("shards", "Primary shards", "", Required: false),
                            new ObjectActionInput("replicas", "Replicas", "", Required: false)
                        },
                        Reloads = new[] { TemplatesGroup }
                    }
                },
                _ => Array.Empty<ObjectAction>()
            };

        var path = EscapePath(measurement);
        switch (database)
        {
            case AliasesGroup:
                return new[]
                {
                    new ObjectAction("show-alias", "Show Indices", "Series") { Query = $"GET _alias/{path}" },
                    new ObjectAction(Actions.RemoveAlias, "Remove Alias", "DropMeasurement")
                    {
                        StartsGroup = true, Confirm = ObjectActionConfirm.Confirm, ConfirmButton = "Remove",
                        ConfirmMessage = $"Remove the alias \"{measurement}\" from every index it points at? The indices and their documents stay.",
                        Reloads = new[] { AliasesGroup }, RemovesObject = true
                    }
                };
            case RepositoriesGroup:
                return new[]
                {
                    new ObjectAction("show-snapshots", "Show Snapshots", "Series") { Query = $"GET _cat/snapshots/{path}?format=json", OpensOnDoubleClick = true },
                    new ObjectAction("show-repository", "Show Repository", "Stats") { Query = $"GET _snapshot/{path}" },
                    new ObjectAction(Actions.VerifyRepository, "Verify Repository", "Refresh"),
                    new ObjectAction(Actions.CreateSnapshot, "Create Snapshot…", "CreateDatabase")
                    {
                        StartsGroup = true,
                        Inputs = new[]
                        {
                            new ObjectActionInput("snapshot", "Snapshot name", "snapshot-" + DateTime.UtcNow.ToString("yyyy.MM.dd-HHmm", CultureInfo.InvariantCulture)),
                            new ObjectActionInput("indices", "Indices (comma separated, * for all)", "*")
                        }
                    },
                    new ObjectAction(Actions.RestoreSnapshot, "Restore Snapshot…", "BackFill")
                    {
                        Inputs = new[]
                        {
                            new ObjectActionInput("snapshot", "Snapshot name"), new ObjectActionInput("indices", "Indices (comma separated, * for all)", "*"),
                            new ObjectActionInput("prefix", "Restore as (prefix)", "restored-", Required: false)
                        },
                        Confirm = ObjectActionConfirm.Confirm, ConfirmButton = "Restore",
                        ConfirmMessage = "Restore the indices {indices} of snapshot \"{snapshot}\", named with the prefix {prefix}? "
                                         + "With no prefix they keep their names, and an open index of the same name makes the restore fail.",
                        Reloads = new[] { IndicesGroup }
                    },
                    new ObjectAction(Actions.DeleteSnapshot, "Delete Snapshot…", "DropSeries")
                    {
                        StartsGroup = true, Inputs = new[] { new ObjectActionInput("snapshot", "Snapshot name") },
                        Confirm = ObjectActionConfirm.TypeName, ConfirmNameInput = "snapshot", ConfirmButton = "Delete",
                        ConfirmMessage = $"Delete the snapshot \"{{snapshot}}\" from {measurement}? It cannot be restored afterwards."
                    },
                    new ObjectAction(Actions.RemoveRepository, "Remove Repository", "DropMeasurement")
                    {
                        Confirm = ObjectActionConfirm.TypeName, ConfirmButton = "Remove",
                        ConfirmMessage = $"Remove the repository \"{measurement}\" from the cluster? Its snapshots stay in the storage; register it again to use them.",
                        Reloads = new[] { RepositoriesGroup }, RemovesObject = true
                    }
                };
            case UsersGroup:
                return new[]
                {
                    new ObjectAction("show-user", "Show User", "Series") { Query = $"GET _security/user/{path}", OpensOnDoubleClick = true },
                    new ObjectAction(Actions.ChangePassword, "Change Password…", "Users")
                    {
                        StartsGroup = true, Inputs = new[] { new ObjectActionInput("password", "New password") { IsPassword = true } }
                    },
                    new ObjectAction(Actions.SetRoles, "Set Roles…", "Users")
                    {
                        Inputs = new[] { new ObjectActionInput("roles", "Roles (comma separated)", "", Required: false) },
                        Confirm = ObjectActionConfirm.Confirm, ConfirmButton = "Set Roles",
                        ConfirmMessage = $"Give {measurement} exactly these roles: {{roles}}? Roles not listed are taken away."
                    },
                    new ObjectAction(Actions.DisableUser, "Disable User", "Disconnect")
                    {
                        Confirm = ObjectActionConfirm.Confirm, ConfirmButton = "Disable",
                        ConfirmMessage = $"Disable {measurement}? The user can no longer sign in until enabled again."
                    },
                    new ObjectAction(Actions.EnableUser, "Enable User", "Connect")
                    {
                        Confirm = ObjectActionConfirm.Confirm, ConfirmButton = "Enable", ConfirmMessage = $"Enable {measurement} so the user can sign in again?"
                    },
                    new ObjectAction(Actions.DeleteUser, "Delete User", "DropMeasurement")
                    {
                        StartsGroup = true, Confirm = ObjectActionConfirm.TypeName, ConfirmButton = "Delete",
                        ConfirmMessage = $"Delete the user \"{measurement}\"? Who signs in with it can no longer do so.",
                        Reloads = new[] { UsersGroup }, RemovesObject = true
                    }
                };
            case RolesGroup:
                return new[]
                {
                    new ObjectAction("show-role", "Show Role", "Series") { Query = $"GET _security/role/{path}", OpensOnDoubleClick = true },
                    new ObjectAction(Actions.DeleteRole, "Delete Role", "DropMeasurement")
                    {
                        StartsGroup = true, Confirm = ObjectActionConfirm.TypeName, ConfirmButton = "Delete",
                        ConfirmMessage = $"Delete the role \"{measurement}\"? Users who have it lose what it allows.",
                        Reloads = new[] { RolesGroup }, RemovesObject = true
                    }
                };
            case TemplatesGroup:
                return new[]
                {
                    new ObjectAction("show-template", "Show Template", "Series") { Query = $"GET _index_template/{path}", OpensOnDoubleClick = true },
                    new ObjectAction("simulate-template", "Show Resulting Settings", "Stats") { Query = $"POST _index_template/_simulate/{path}" },
                    new ObjectAction(Actions.DeleteTemplate, "Delete Template", "DropMeasurement")
                    {
                        StartsGroup = true, Confirm = ObjectActionConfirm.TypeName, ConfirmButton = "Delete",
                        ConfirmMessage = $"Delete the index template \"{measurement}\"? Indices made from it keep their settings; new indices no longer get them.",
                        Reloads = new[] { TemplatesGroup }, RemovesObject = true
                    }
                };
            case DataStreamsGroup:
                return new[]
                {
                    new ObjectAction("show-stream", "Show Details", "Series") { Query = $"GET _data_stream/{path}" },
                    new ObjectAction(Actions.Rollover, "Roll Over", "Refresh")
                    {
                        StartsGroup = true, Confirm = ObjectActionConfirm.Confirm, ConfirmButton = "Roll Over",
                        ConfirmMessage = $"Roll over \"{measurement}\"? New documents go to a new backing index from now on."
                    },
                    new ObjectAction(Actions.DeleteDataStream, "Delete Data Stream", "DropMeasurement")
                    {
                        StartsGroup = true, Confirm = ObjectActionConfirm.TypeName, ConfirmButton = "Delete",
                        ConfirmMessage = $"Delete the data stream \"{measurement}\" and all of its backing indices? All of its documents are permanently deleted.",
                        Reloads = new[] { DataStreamsGroup }, RemovesObject = true
                    }
                };
            default:
                return new[]
                {
                    new ObjectAction("show-settings", "Show Settings", "Series") { Query = $"GET {path}/_settings" },
                    new ObjectAction("show-stats", "Show Stats", "Stats") { Query = $"GET {path}/_stats" },
                    new ObjectAction(Actions.Refresh, "Refresh Index", "Refresh") { StartsGroup = true },
                    new ObjectAction(Actions.Flush, "Flush", "Refresh"),
                    new ObjectAction(Actions.ClearCache, "Clear Cache", "Refresh"),
                    new ObjectAction(Actions.ForceMerge, "Force Merge…", "Refresh")
                    {
                        Inputs = new[] { new ObjectActionInput("segments", "Merge to this many segments", "1") },
                        Confirm = ObjectActionConfirm.Confirm, ConfirmButton = "Merge",
                        ConfirmMessage = $"Force merge \"{measurement}\"? On a large index this takes long and uses much disk and CPU; do it on indices that no longer get writes."
                    },
                    new ObjectAction(Actions.AddAlias, "Add Alias…", "CreateDatabase")
                    {
                        StartsGroup = true, Inputs = new[] { new ObjectActionInput("alias", "Alias") }, Reloads = new[] { AliasesGroup }
                    },
                    new ObjectAction(Actions.ReadOnly, "Make Read-Only", "Users")
                    {
                        Confirm = ObjectActionConfirm.Confirm, ConfirmButton = "Make Read-Only",
                        ConfirmMessage = $"Block writes to \"{measurement}\"? Documents can still be searched; adding, changing and deleting them fails until it is made writable."
                    },
                    new ObjectAction(Actions.Writable, "Make Writable", "Users")
                    {
                        Confirm = ObjectActionConfirm.Confirm, ConfirmButton = "Make Writable",
                        ConfirmMessage = $"Allow writes to \"{measurement}\" again?"
                    },
                    new ObjectAction(Actions.Open, "Open Index", "Connect")
                    {
                        Confirm = ObjectActionConfirm.Confirm, ConfirmButton = "Open", ConfirmMessage = $"Open \"{measurement}\" so it can be searched and written again?"
                    },
                    new ObjectAction(Actions.Close, "Close Index", "Disconnect")
                    {
                        Confirm = ObjectActionConfirm.TypeName, ConfirmButton = "Close",
                        ConfirmMessage = $"Close \"{measurement}\"? It can no longer be searched or written until it is opened again. Its documents are kept."
                    },
                    new ObjectAction(Actions.DeleteDocuments, "Delete All Documents", "DropSeries")
                    {
                        StartsGroup = true, Confirm = ObjectActionConfirm.TypeName, ConfirmButton = "Delete",
                        ConfirmMessage = $"Delete every document of \"{measurement}\"? The index and its mapping stay. The documents are permanently deleted."
                    },
                    new ObjectAction(Actions.DeleteIndex, "Delete Index", "DropMeasurement")
                    {
                        Confirm = ObjectActionConfirm.TypeName, ConfirmButton = "Delete",
                        ConfirmMessage = $"Delete the index \"{measurement}\"? The index, its mapping and all of its documents are permanently deleted.",
                        Reloads = new[] { IndicesGroup, AliasesGroup }, RemovesObject = true
                    },
                };
        }
    }

    public override async Task<CommandResult> RunObjectActionAsync(string database, string measurement, string actionId,
        IReadOnlyDictionary<string, string> input, CancellationToken cancellationToken = default)
    {
        string Input(string key) => input.TryGetValue(key, out var value) ? value.Trim() : "";
        var name = measurement ?? "";
        var path = EscapePath(name);
        switch (actionId)
        {
            case Actions.CreateIndex:
            {
                var index = Input("name");
                if (ElasticsearchDocuments.WhyNotIndexName(index) is { } why) return Failed(why);
                if (!int.TryParse(Input("shards"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var shards) || shards < 1)
                    return Failed("Primary shards must be a whole number of at least 1.");
                if (!int.TryParse(Input("replicas"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var replicas) || replicas < 0)
                    return Failed("Replicas must be a whole number of at least 0.");
                var body = new JObject { ["settings"] = new JObject { ["number_of_shards"] = shards, ["number_of_replicas"] = replicas } };
                return await CommandAsync(HttpMethod.Put, EscapePath(index), body.ToString(Formatting.None), _ => $"Index {index} was created.", cancellationToken).ConfigureAwait(false);
            }
            case Actions.AddAlias:
            {
                var alias = Input("alias");
                var target = string.IsNullOrEmpty(measurement) ? Input("index") : name;
                if (alias.Length == 0) return Failed("Enter the name of the alias.");
                if (target.Length == 0) return Failed("Enter the index (or pattern) the alias points at.");
                var body = new JObject { ["actions"] = new JArray(new JObject { ["add"] = new JObject { ["index"] = target, ["alias"] = alias } }) };
                return await CommandAsync(HttpMethod.Post, "_aliases", body.ToString(Formatting.None), _ => $"Alias {alias} now points at {target}.", cancellationToken).ConfigureAwait(false);
            }
            case Actions.RemoveAlias:
            {
                var indices = (await GetAliasesAsync().ConfigureAwait(false)).TryGetValue(name, out var list) ? list : new List<string>();
                if (indices.Count == 0) return Failed($"The alias {name} no longer exists.");
                var body = new JObject { ["actions"] = new JArray(new JObject { ["remove"] = new JObject { ["indices"] = new JArray(indices), ["alias"] = name } }) };
                return await CommandAsync(HttpMethod.Post, "_aliases", body.ToString(Formatting.None), _ => $"Alias {name} was removed.", cancellationToken).ConfigureAwait(false);
            }
            case Actions.Refresh:
                return await CommandAsync(HttpMethod.Post, path + "/_refresh", null, _ => $"Index {name} was refreshed.", cancellationToken).ConfigureAwait(false);
            case Actions.Flush:
                return await CommandAsync(HttpMethod.Post, path + "/_flush", null, _ => $"Index {name} was flushed.", cancellationToken).ConfigureAwait(false);
            case Actions.ClearCache:
                return await CommandAsync(HttpMethod.Post, path + "/_cache/clear", null, _ => $"The caches of {name} were cleared.", cancellationToken).ConfigureAwait(false);
            case Actions.ForceMerge:
            {
                if (!int.TryParse(Input("segments"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var segments) || segments < 1)
                    return Failed("The number of segments must be a whole number of at least 1.");
                return await CommandAsync(HttpMethod.Post, $"{path}/_forcemerge?max_num_segments={segments}", null,
                    _ => $"Index {name} was merged to at most {segments} segment(s).", cancellationToken).ConfigureAwait(false);
            }
            case Actions.Open:
                return await CommandAsync(HttpMethod.Post, path + "/_open", null, _ => $"Index {name} is open.", cancellationToken).ConfigureAwait(false);
            case Actions.Close:
                return await CommandAsync(HttpMethod.Post, path + "/_close", null, _ => $"Index {name} is closed.", cancellationToken).ConfigureAwait(false);
            case Actions.ReadOnly:
                return await CommandAsync(HttpMethod.Put, path + "/_settings", new JObject { ["index.blocks.write"] = true }.ToString(Formatting.None),
                    _ => $"Index {name} is read-only.", cancellationToken).ConfigureAwait(false);
            case Actions.Writable:
                return await CommandAsync(HttpMethod.Put, path + "/_settings",
                    new JObject { ["index.blocks.write"] = JValue.CreateNull(), ["index.blocks.read_only"] = JValue.CreateNull(), ["index.blocks.read_only_allow_delete"] = JValue.CreateNull() }.ToString(Formatting.None),
                    _ => $"Index {name} can be written again.", cancellationToken).ConfigureAwait(false);
            case Actions.DeleteDocuments:
                return await CommandAsync(HttpMethod.Post, path + "/_delete_by_query?conflicts=proceed&refresh=true",
                    new JObject { ["query"] = new JObject { ["match_all"] = new JObject() } }.ToString(Formatting.None),
                    answer => $"{(long?)answer["deleted"] ?? 0} document(s) were deleted from {name}.", cancellationToken).ConfigureAwait(false);
            case Actions.DeleteIndex:
                return await CommandAsync(HttpMethod.Delete, path, null, _ => $"Index {name} was deleted.", cancellationToken).ConfigureAwait(false);
            case Actions.Rollover:
                return await CommandAsync(HttpMethod.Post, path + "/_rollover", null,
                    answer => $"{name} now writes to {(string?)answer["new_index"]}.", cancellationToken).ConfigureAwait(false);
            case Actions.RegisterRepository:
            {
                var repository = Input("name");
                if (ElasticsearchDocuments.WhyNotIndexName(repository) is { } why) return Failed(Renamed(why, "repository"));
                JObject settings;
                try { settings = JObject.Parse(Input("settings").Length == 0 ? "{}" : Input("settings")); }
                catch (JsonException) { return Failed("The settings must be a JSON object, for example { \"location\": \"backups\" }."); }
                var body = new JObject { ["type"] = Input("type"), ["settings"] = settings };
                return await CommandAsync(HttpMethod.Put, "_snapshot/" + EscapePath(repository), body.ToString(Formatting.None),
                    _ => $"Repository {repository} was registered.", cancellationToken).ConfigureAwait(false);
            }
            case Actions.VerifyRepository:
                return await CommandAsync(HttpMethod.Post, $"_snapshot/{path}/_verify", null,
                    answer => $"Repository {name} works on {(answer["nodes"] as JObject)?.Count ?? 0} node(s).", cancellationToken).ConfigureAwait(false);
            case Actions.RemoveRepository:
                return await CommandAsync(HttpMethod.Delete, "_snapshot/" + path, null, _ => $"Repository {name} was removed.", cancellationToken).ConfigureAwait(false);
            case Actions.CreateSnapshot:
            {
                var snapshot = Input("snapshot");
                if (ElasticsearchDocuments.WhyNotIndexName(snapshot) is { } why) return Failed(Renamed(why, "snapshot"));
                var body = new JObject { ["indices"] = Input("indices").Length == 0 ? "*" : Input("indices"), ["include_global_state"] = false };
                return await CommandAsync(HttpMethod.Put, $"_snapshot/{path}/{EscapePath(snapshot)}", body.ToString(Formatting.None),
                    _ => $"Snapshot {snapshot} was started; Show Snapshots shows when it is done.", cancellationToken).ConfigureAwait(false);
            }
            case Actions.RestoreSnapshot:
            {
                var snapshot = Input("snapshot");
                if (snapshot.Length == 0) return Failed("Enter the name of the snapshot to restore.");
                var body = RestoreBody(Input("indices"), Input("prefix"));
                return await CommandAsync(HttpMethod.Post, $"_snapshot/{path}/{EscapePath(snapshot)}/_restore", body.ToString(Formatting.None),
                    _ => $"Restoring snapshot {snapshot} was started; Show Statistics > Shard Recovery shows its progress.", cancellationToken).ConfigureAwait(false);
            }
            case Actions.DeleteSnapshot:
            {
                var snapshot = Input("snapshot");
                if (snapshot.Length == 0) return Failed("Enter the name of the snapshot to delete.");
                return await CommandAsync(HttpMethod.Delete, $"_snapshot/{path}/{EscapePath(snapshot)}", null,
                    _ => $"Snapshot {snapshot} was deleted.", cancellationToken).ConfigureAwait(false);
            }
            case Actions.CreateUser:
                return await CreateUserAsync(Input("username"), Secret(input, "password"), Input("roles"), Input("full_name"), cancellationToken).ConfigureAwait(false);
            case Actions.ChangePassword:
            {
                var newPassword = Secret(input, "password");
                if (WhyNotPassword(newPassword) is { } why) return Failed(why);
                return await CommandAsync(HttpMethod.Post, $"_security/user/{path}/_password", new JObject { ["password"] = newPassword }.ToString(Formatting.None),
                    _ => $"The password of {name} was changed.", cancellationToken).ConfigureAwait(false);
            }
            case Actions.SetRoles:
                return await SetRolesAsync(name, List(Input("roles")), cancellationToken).ConfigureAwait(false);
            case Actions.EnableUser:
                return await CommandAsync(HttpMethod.Put, $"_security/user/{path}/_enable", null, _ => $"User {name} is enabled.", cancellationToken).ConfigureAwait(false);
            case Actions.DisableUser:
                return await CommandAsync(HttpMethod.Put, $"_security/user/{path}/_disable", null, _ => $"User {name} is disabled.", cancellationToken).ConfigureAwait(false);
            case Actions.DeleteUser:
                return await CommandAsync(HttpMethod.Delete, "_security/user/" + path, null, _ => $"User {name} was deleted.", cancellationToken).ConfigureAwait(false);
            case Actions.CreateRole:
                return await CreateRoleAsync(Input("name"), List(Input("cluster")), List(Input("indices")), List(Input("privileges")), cancellationToken).ConfigureAwait(false);
            case Actions.DeleteRole:
                return await CommandAsync(HttpMethod.Delete, "_security/role/" + path, null, _ => $"Role {name} was deleted.", cancellationToken).ConfigureAwait(false);
            case Actions.RetryAllocation:
                return await CommandAsync(HttpMethod.Post, "_cluster/reroute?retry_failed=true", null,
                    _ => "Shards that failed to be allocated are being tried again.", cancellationToken).ConfigureAwait(false);
            case Actions.ShardAllocation:
                return await SetClusterAsync(new() { ["cluster.routing.allocation.enable"] = Input("value") }, cancellationToken).ConfigureAwait(false);
            case Actions.Rebalancing:
                return await SetClusterAsync(new() { ["cluster.routing.rebalance.enable"] = Input("value") }, cancellationToken).ConfigureAwait(false);
            case Actions.Watermarks:
                return await SetClusterAsync(new()
                {
                    ["cluster.routing.allocation.disk.watermark.low"] = Input("low"),
                    ["cluster.routing.allocation.disk.watermark.high"] = Input("high"),
                    ["cluster.routing.allocation.disk.watermark.flood_stage"] = Input("flood"),
                }, cancellationToken).ConfigureAwait(false);
            case Actions.RecoveryBandwidth:
                return await SetClusterAsync(new() { ["indices.recovery.max_bytes_per_sec"] = Input("value") }, cancellationToken).ConfigureAwait(false);
            case Actions.ClusterReadOnly:
                return await SetClusterAsync(new()
                {
                    ["cluster.blocks.read_only"] = Input("value") == "read-only" ? "true" : Actions.Default,
                    ["cluster.blocks.read_only_allow_delete"] = Input("value") == "read-only-allow-delete" ? "true" : Actions.Default,
                }, cancellationToken).ConfigureAwait(false);
            case Actions.RequireNames:
                return await SetClusterAsync(new() { ["action.destructive_requires_name"] = Input("value") }, cancellationToken).ConfigureAwait(false);
            case Actions.AutoCreateIndex:
                return await SetClusterAsync(new() { ["action.auto_create_index"] = Input("value") }, cancellationToken).ConfigureAwait(false);
            case Actions.CreateTemplate:
                return await CreateTemplateAsync(Input("name"), Input("patterns"), Input("priority"), Input("shards"), Input("replicas"), cancellationToken).ConfigureAwait(false);
            case Actions.DeleteTemplate:
                return await CommandAsync(HttpMethod.Delete, "_index_template/" + path, null, _ => $"Index template {name} was deleted.", cancellationToken).ConfigureAwait(false);
            case Actions.DeleteDataStream:
                return await CommandAsync(HttpMethod.Delete, "_data_stream/" + path, null, _ => $"Data stream {name} was deleted.", cancellationToken).ConfigureAwait(false);
            default:
                return Failed($"Unknown command {actionId}.");
        }
    }

    private static IReadOnlyList<string> List(string text) =>
        text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>A password as typed: not trimmed, since spaces may be part of it.</summary>
    private static string Secret(IReadOnlyDictionary<string, string> input, string key) => input.TryGetValue(key, out var value) ? value : "";

    /// <summary>An index name rule told for another kind of object (the same rules apply to repositories and snapshots).</summary>
    private static string Renamed(string why, string kind) =>
        why.Replace("an index", "a " + kind, StringComparison.Ordinal).Replace("the index", "the " + kind, StringComparison.Ordinal)
           .Replace("An index", "A " + kind, StringComparison.Ordinal);

    /// <summary>The body of a restore: the indices, without the cluster state, renamed with the prefix when there is one (exposed for tests).</summary>
    public static JObject RestoreBody(string indices, string prefix)
    {
        var body = new JObject { ["indices"] = indices.Length == 0 ? "*" : indices, ["include_global_state"] = false };
        if (prefix.Length > 0)
        {
            body["rename_pattern"] = "(.+)";
            body["rename_replacement"] = prefix + "$1";
        }
        return body;
    }

    /// <summary>Why Elasticsearch would refuse a password (it needs at least 6 characters), or null.</summary>
    public static string? WhyNotPassword(string password) =>
        password.Length < 6 ? "A password needs at least 6 characters." : null;

    private async Task<bool> ExistsAsync(string path, CancellationToken cancellationToken)
    {
        try
        {
            await SendJsonAsync(HttpMethod.Get, path, null, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound) { return false; }
    }

    /// <summary>Creates a user; an existing one is not changed (the same request would update it).</summary>
    private async Task<CommandResult> CreateUserAsync(string username, string password, string roles, string fullName, CancellationToken cancellationToken)
    {
        if (username.Length == 0) return Failed("Enter a user name.");
        if (WhyNotPassword(password) is { } why) return Failed(why);
        var path = "_security/user/" + EscapePath(username);
        try { if (await ExistsAsync(path, cancellationToken).ConfigureAwait(false)) return Failed($"A user called {username} already exists."); }
        catch (HttpRequestException ex) { return new CommandResult(ex.Message, ex.StatusCode ?? HttpStatusCode.ServiceUnavailable, false); }
        var body = new JObject { ["password"] = password, ["roles"] = new JArray(List(roles)) };
        if (fullName.Length > 0) body["full_name"] = fullName;
        return await CommandAsync(HttpMethod.Post, path, body.ToString(Formatting.None), _ => $"User {username} was created.", cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Gives a user exactly these roles, keeping the rest of the user (name, email, metadata) and the password.</summary>
    private async Task<CommandResult> SetRolesAsync(string username, IReadOnlyList<string> roles, CancellationToken cancellationToken)
    {
        var path = "_security/user/" + EscapePath(username);
        try
        {
            var answer = await SendJsonAsync(HttpMethod.Get, path, null, cancellationToken).ConfigureAwait(false);
            if (answer[username] is not JObject user) return Failed($"The user {username} no longer exists.");
            var body = new JObject { ["roles"] = new JArray(roles) };
            foreach (var key in new[] { "full_name", "email", "metadata", "enabled" })
                if (user[key] is { Type: not JTokenType.Null } value) body[key] = value;
            return await CommandAsync(HttpMethod.Post, path, body.ToString(Formatting.None),
                _ => roles.Count == 0 ? $"{username} has no roles now." : $"{username} now has the roles {string.Join(", ", roles)}.", cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException ex) { return new CommandResult(ex.Message, ex.StatusCode ?? HttpStatusCode.ServiceUnavailable, false); }
    }

    /// <summary>Creates a role that allows index privileges on index patterns, and cluster privileges; an existing role is not changed.</summary>
    private async Task<CommandResult> CreateRoleAsync(string name, IReadOnlyList<string> cluster, IReadOnlyList<string> indices, IReadOnlyList<string> privileges,
        CancellationToken cancellationToken)
    {
        if (name.Length == 0) return Failed("Enter a name for the role.");
        if (indices.Count == 0) return Failed("Enter the index patterns the role gives access to, for example logs-*.");
        if (privileges.Count == 0) return Failed("Enter the index privileges, for example read.");
        var path = "_security/role/" + EscapePath(name);
        try { if (await ExistsAsync(path, cancellationToken).ConfigureAwait(false)) return Failed($"A role called {name} already exists."); }
        catch (HttpRequestException ex) { return new CommandResult(ex.Message, ex.StatusCode ?? HttpStatusCode.ServiceUnavailable, false); }
        var body = new JObject
        {
            ["cluster"] = new JArray(cluster),
            ["indices"] = new JArray(new JObject { ["names"] = new JArray(indices), ["privileges"] = new JArray(privileges) })
        };
        return await CommandAsync(HttpMethod.Put, path, body.ToString(Formatting.None), _ => $"Role {name} was created.", cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Sets cluster settings persistently (they survive a restart). <see cref="Actions.Default"/> or an empty value removes a
    /// setting so its default applies again.
    /// </summary>
    private Task<CommandResult> SetClusterAsync(Dictionary<string, string> settings, CancellationToken cancellationToken)
    {
        var body = ClusterSettingsBody(settings);
        var described = string.Join(", ", settings.Select(s => $"{s.Key} = {(IsDefault(s.Value) ? "default" : s.Value)}"));
        return CommandAsync(HttpMethod.Put, "_cluster/settings", body.ToString(Formatting.None), _ => "Cluster settings changed: " + described + ".", cancellationToken);
    }

    private static bool IsDefault(string value) => value.Length == 0 || value == Actions.Default;

    /// <summary>The body of <c>PUT _cluster/settings</c> (exposed for tests): true and false as booleans, a default as null.</summary>
    public static JObject ClusterSettingsBody(IReadOnlyDictionary<string, string> settings)
    {
        var persistent = new JObject();
        foreach (var (key, value) in settings)
            persistent[key] = IsDefault(value) ? JValue.CreateNull() : value is "true" or "false" ? new JValue(value == "true") : new JValue(value);
        return new JObject { ["persistent"] = persistent };
    }

    /// <summary>The commands of the connection: cluster settings, as on the Tools page of Elasticvue.</summary>
    private static IReadOnlyList<ObjectAction> ClusterActions()
    {
        ObjectAction Setting(string id, string title, string question, params ObjectActionInput[] inputs) => new(id, title, "Stats")
        {
            Inputs = inputs, Confirm = ObjectActionConfirm.Confirm, ConfirmButton = "Change", ConfirmMessage = question
        };
        ObjectActionInput Choice(string label, string first, params string[] more) =>
            new("value", label, first) { Choices = new[] { first }.Concat(more).ToArray() };
        return new[]
        {
            new ObjectAction("show-cluster-settings", "Show Cluster Settings", "Series") { Query = "GET _cluster/settings?flat_settings=true" },
            new ObjectAction("explain-allocation", "Explain Unassigned Shards", "Diagnostics") { Query = "GET _cluster/allocation/explain" },
            new ObjectAction(Actions.RetryAllocation, "Retry Failed Shards", "Refresh")
            {
                StartsGroup = true, Confirm = ObjectActionConfirm.Confirm, ConfirmButton = "Retry",
                ConfirmMessage = "Try again to allocate the shards that failed too often (after the cause, such as a full disk, is fixed)?"
            },
            Setting(Actions.ShardAllocation, "Shard Allocation…",
                "Set shard allocation to {value}? With none, shards are not moved or recovered (as before a rolling restart); primaries keeps only primaries allocated.",
                Choice("Allocate", "all", "primaries", "new_primaries", "none", Actions.Default)),
            Setting(Actions.Rebalancing, "Shard Rebalancing…", "Set shard rebalancing to {value}?",
                Choice("Rebalance", "all", "primaries", "replicas", "none", Actions.Default)),
            Setting(Actions.Watermarks, "Disk Watermarks…",
                "Set the disk watermarks to low {low}, high {high}, flood stage {flood}? Above high, shards move off a node; above flood stage, its indices become read-only.",
                new ObjectActionInput("low", "Low (no new shards above)", "85%"), new ObjectActionInput("high", "High (shards move off above)", "90%"),
                new ObjectActionInput("flood", "Flood stage (read-only above)", "95%")),
            Setting(Actions.RecoveryBandwidth, "Recovery Bandwidth…", "Limit shard recovery to {value} per second per node?",
                new ObjectActionInput("value", "Per second per node", "40mb")),
            Setting(Actions.ClusterReadOnly, "Cluster Read-Only…",
                "Set the cluster to {value}? read-only blocks every write and change of metadata; read-only-allow-delete still allows deleting.",
                Choice("Mode", "off", "read-only", "read-only-allow-delete")),
            Setting(Actions.RequireNames, "Require Names to Delete…",
                "Set require names to delete to {value}? When true, deleting or closing indices by * or _all is refused.",
                Choice("Require names", "true", "false", Actions.Default)),
            Setting(Actions.AutoCreateIndex, "Automatic Index Creation…",
                "Set automatic index creation to {value}? true creates an index when a document is written to a missing one; patterns such as +logs-*,-* allow only some.",
                new ObjectActionInput("value", "true, false or patterns", "true", Required: false)),
        };
    }

    private async Task<CommandResult> CreateTemplateAsync(string name, string patterns, string priority, string shards, string replicas,
        CancellationToken cancellationToken)
    {
        if (ElasticsearchDocuments.WhyNotIndexName(name) is { } why) return Failed(why.Replace("index", "template", StringComparison.Ordinal));
        var list = patterns.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (list.Length == 0) return Failed("Enter the index patterns the template applies to, for example logs-*.");
        if (!int.TryParse(priority, NumberStyles.Integer, CultureInfo.InvariantCulture, out var order) || order < 0)
            return Failed("Priority must be a whole number of at least 0.");
        var settings = new JObject();
        if (shards.Length > 0)
        {
            if (!int.TryParse(shards, NumberStyles.Integer, CultureInfo.InvariantCulture, out var count) || count < 1) return Failed("Primary shards must be a whole number of at least 1.");
            settings["number_of_shards"] = count;
        }
        if (replicas.Length > 0)
        {
            if (!int.TryParse(replicas, NumberStyles.Integer, CultureInfo.InvariantCulture, out var count) || count < 0) return Failed("Replicas must be a whole number of at least 0.");
            settings["number_of_replicas"] = count;
        }
        var body = new JObject { ["index_patterns"] = new JArray(list), ["priority"] = order, ["template"] = new JObject { ["settings"] = settings } };
        // create=true: an existing template of that name is not replaced.
        return await CommandAsync(HttpMethod.Put, $"_index_template/{EscapePath(name)}?create=true", body.ToString(Formatting.None),
            _ => $"Index template {name} was created for {string.Join(", ", list)}.", cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Sends a change and describes the answer; an error answer becomes a failed result with its message.</summary>
    private async Task<CommandResult> CommandAsync(HttpMethod method, string path, string? body, Func<JToken, string> describe,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var answer = await SendJsonAsync(method, path, body, cancellationToken).ConfigureAwait(false);
            return new CommandResult(describe(answer), HttpStatusCode.OK, true);
        }
        catch (HttpRequestException ex)
        {
            return new CommandResult(ex.Message, ex.StatusCode ?? HttpStatusCode.ServiceUnavailable, false);
        }
        catch (InvalidOperationException ex)
        {
            return Failed(ex.Message);
        }
    }

    private static CommandResult Failed(string message) => new(message, HttpStatusCode.BadRequest, false);

    // ------------------------------------------------------------------ tasks (Show Queries)

    /// <summary>
    /// The tasks running in the cluster (<c>_tasks</c>): searches, reindexing, force merges, snapshots... The Database column
    /// holds the action (<c>indices:data/read/search</c>); the Query column the description, and whether it can be cancelled.
    /// </summary>
    public override async Task<IEnumerable<RunningQuery>> GetRunningQueriesAsync()
    {
        var json = await GetJsonAsync("_tasks?detailed=true&group_by=none").ConfigureAwait(false);
        return TasksOf(json);
    }

    /// <summary>The tasks of a <c>_tasks?group_by=none</c> answer, longest running first (exposed for tests).</summary>
    public static IReadOnlyList<RunningQuery> TasksOf(JToken json) =>
        (json["tasks"] as JArray ?? new JArray()).OfType<JObject>()
            .Select(task =>
            {
                var id = $"{(string?)task["node"]}:{(long?)task["id"]}";
                var description = (string?)task["description"] ?? "";
                var cancellable = (bool?)task["cancellable"] == true;
                var query = (cancellable ? "" : "[cannot be cancelled] ") + (description.Length > 0 ? description : (string?)task["type"] ?? "");
                return (Nanos: (long?)task["running_time_in_nanos"] ?? 0, Query: new RunningQuery(id, (string?)task["action"] ?? "", Duration((long?)task["running_time_in_nanos"] ?? 0), query));
            })
            .OrderByDescending(t => t.Nanos).Select(t => t.Query).ToList();

    /// <summary>A running time as the Show Queries view reads it: <c>850ms</c>, <c>12.5s</c>, <c>3m20s</c>, <c>2h5m</c>.</summary>
    public static string Duration(long nanos)
    {
        var time = TimeSpan.FromTicks(nanos / 100);
        if (time.TotalSeconds < 1) return Math.Round(time.TotalMilliseconds).ToString("0", CultureInfo.InvariantCulture) + "ms";
        if (time.TotalMinutes < 1) return time.TotalSeconds.ToString("0.#", CultureInfo.InvariantCulture) + "s";
        if (time.TotalHours < 1) return $"{(int)time.TotalMinutes}m{time.Seconds}s";
        return $"{(int)time.TotalHours}h{time.Minutes}m";
    }

    /// <summary>
    /// Cancels a task (<c>POST _tasks/node:id/_cancel</c>). Elasticsearch answers 200 even when the task could not be cancelled
    /// (it had finished, or cannot be cancelled), with the reason in <c>node_failures</c> or <c>task_failures</c>.
    /// </summary>
    public override async Task<CommandResult> KillQueryAsync(string id)
    {
        if (string.IsNullOrWhiteSpace(id) || !id.Contains(':')) return Failed($"{id} is not a task id (node:number).");
        try
        {
            var answer = await SendJsonAsync(HttpMethod.Post, $"_tasks/{Uri.EscapeDataString(id)}/_cancel", null).ConfigureAwait(false);
            var failure = (answer["task_failures"] as JArray)?.FirstOrDefault() ?? (answer["node_failures"] as JArray)?.FirstOrDefault();
            if (failure != null)
                return Failed($"Task {id} was not cancelled: {(string?)failure["reason"]?["reason"] ?? (string?)failure["caused_by"]?["reason"] ?? failure.ToString(Formatting.None)}");
            return new CommandResult($"Task {id} was cancelled.", HttpStatusCode.OK, true);
        }
        catch (HttpRequestException ex) { return new CommandResult(ex.Message, ex.StatusCode ?? HttpStatusCode.ServiceUnavailable, false); }
    }

    // ------------------------------------------------------------------ statistics (the cluster dashboard)

    /// <summary>
    /// The cluster at a glance, as the Statistics view shows it: a Cluster summary (health, nodes, documents, storage, heap,
    /// disk), the Nodes (role, CPU, heap, disk, load), the Disk Allocation of each node, the Indices (health, status,
    /// documents, size), the Shards (state, node, why unassigned) and the Shard Recovery. A part the user may not read says
    /// so instead of failing the whole view.
    /// </summary>
    public override async Task<ServerStats> GetStatsAsync()
    {
        var stats = new ServerStats();
        stats.Custom["Cluster"] = new[] { await PartAsync("Cluster", ClusterSummaryAsync).ConfigureAwait(false) };
        stats.Custom["Nodes"] = new[] { await PartAsync("Nodes", () => CatAsync("Nodes",
            "_cat/nodes?format=json&h=name,ip,node.role,master,cpu,heap.percent,ram.percent,disk.used_percent,load_1m,uptime,version&s=name")).ConfigureAwait(false) };
        stats.Custom["Disk Allocation"] = new[] { await PartAsync("Disk Allocation", () => CatAsync("Disk Allocation",
            "_cat/allocation?format=json&h=node,host,shards,disk.indices,disk.used,disk.avail,disk.total,disk.percent&s=node")).ConfigureAwait(false) };
        stats.Custom["Indices"] = new[] { await PartAsync("Indices", () => CatAsync("Indices",
            "_cat/indices?format=json&h=index,health,status,pri,rep,docs.count,docs.deleted,store.size,pri.store.size,creation.date.string&s=index",
            row => !IsHidden((string?)row["index"] ?? ""))).ConfigureAwait(false) };
        stats.Custom["Shards"] = new[] { await PartAsync("Shards", () => CatAsync("Shards",
            "_cat/shards?format=json&h=index,shard,prirep,state,docs,store,node,ip,unassigned.reason&s=index,shard,prirep",
            row => !IsHidden((string?)row["index"] ?? ""))).ConfigureAwait(false) };
        stats.Custom["Shard Recovery"] = new[] { await PartAsync("Shard Recovery", () => CatAsync("Shard Recovery",
            "_cat/recovery?format=json&h=index,shard,type,stage,time,source_node,target_node,files_percent,bytes_percent,translog_ops_percent&s=index,shard",
            row => !IsHidden((string?)row["index"] ?? ""))).ConfigureAwait(false) };
        return stats;
    }

    private static async Task<ResultSeries> PartAsync(string name, Func<Task<ResultSeries>> read)
    {
        try { return await read().ConfigureAwait(false); }
        catch (HttpRequestException ex)
        {
            return new ResultSeries(name, new List<string> { "error" }, new Dictionary<string, string>(),
                new List<IList<object>> { new List<object> { ex.Message } });
        }
    }

    private async Task<ResultSeries> CatAsync(string name, string path, Func<JObject, bool>? keep = null)
    {
        var rows = await GetJsonAsync(path).ConfigureAwait(false) as JArray ?? new JArray();
        var kept = keep == null ? rows : new JArray(rows.OfType<JObject>().Where(keep));
        return ElasticsearchResults.FromArray(kept, name);
    }

    private async Task<ResultSeries> ClusterSummaryAsync()
    {
        var health = await GetJsonAsync("_cluster/health").ConfigureAwait(false);
        JToken? cluster = null;
        try { cluster = await GetJsonAsync("_cluster/stats").ConfigureAwait(false); }
        catch (HttpRequestException) { /* needs the monitor privilege; health alone still says much */ }
        return ElasticsearchResults.Properties(ClusterSummary(health, cluster), "Cluster");
    }

    /// <summary>The rows of the Cluster summary from <c>_cluster/health</c> and <c>_cluster/stats</c> (exposed for tests).</summary>
    public static JObject ClusterSummary(JToken health, JToken? cluster)
    {
        var summary = new JObject
        {
            ["Cluster"] = health["cluster_name"],
            ["Health"] = health["status"],
            ["Nodes"] = health["number_of_nodes"],
            ["Data nodes"] = health["number_of_data_nodes"],
            ["Primary shards"] = health["active_primary_shards"],
            ["Active shards"] = health["active_shards"],
            ["Relocating shards"] = health["relocating_shards"],
            ["Initializing shards"] = health["initializing_shards"],
            ["Unassigned shards"] = health["unassigned_shards"],
            ["Pending tasks"] = health["number_of_pending_tasks"],
        };
        if (cluster != null)
        {
            summary["Indices"] = cluster["indices"]?["count"];
            summary["Documents"] = cluster["indices"]?["docs"]?["count"];
            summary["Deleted documents"] = cluster["indices"]?["docs"]?["deleted"];
            summary["Storage"] = Bytes(cluster["indices"]?["store"]?["size_in_bytes"]);
            summary["Versions"] = string.Join(", ", (cluster["nodes"]?["versions"] as JArray ?? new JArray()).Select(v => (string?)v));
            var heapUsed = (long?)cluster["nodes"]?["jvm"]?["mem"]?["heap_used_in_bytes"];
            var heapMax = (long?)cluster["nodes"]?["jvm"]?["mem"]?["heap_max_in_bytes"];
            if (heapUsed != null && heapMax is > 0) summary["JVM heap"] = $"{Bytes(heapUsed)} of {Bytes(heapMax)} ({Percent(heapUsed.Value, heapMax.Value)})";
            var diskTotal = (long?)cluster["nodes"]?["fs"]?["total_in_bytes"];
            var diskFree = (long?)cluster["nodes"]?["fs"]?["available_in_bytes"];
            if (diskTotal is > 0 && diskFree != null)
                summary["Disk"] = $"{Bytes(diskTotal - diskFree)} used of {Bytes(diskTotal)} ({Percent(diskTotal.Value - diskFree.Value, diskTotal.Value)})";
        }
        foreach (var empty in summary.Properties().Where(p => p.Value.Type == JTokenType.Null || (p.Value.Type == JTokenType.String && string.IsNullOrEmpty((string?)p.Value))).ToList())
            empty.Remove();
        return summary;
    }

    private static string Percent(long part, long whole) => (100.0 * part / whole).ToString("0", CultureInfo.InvariantCulture) + "%";

    /// <summary>A size in bytes as people read it: 812 B, 4.2 MB, 1.5 GB.</summary>
    public static string? Bytes(JToken? token) => token == null || token.Type == JTokenType.Null ? null : Bytes((long)token);

    public static string Bytes(long? bytes)
    {
        if (bytes == null) return "";
        string[] units = { "B", "KB", "MB", "GB", "TB", "PB" };
        double value = bytes.Value;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1) { value /= 1024; unit++; }
        return (unit == 0 ? value.ToString("0", CultureInfo.InvariantCulture) : value.ToString("0.#", CultureInfo.InvariantCulture)) + " " + units[unit];
    }

    // ------------------------------------------------------------------ HTTP

    private Task<JToken> GetJsonAsync(string path) => SendJsonAsync(HttpMethod.Get, path, null);

    private async Task<JToken> SendJsonAsync(HttpMethod method, string path, string? body, CancellationToken cancellationToken = default)
    {
        var text = await SendAsync(method, path, body, "application/json", cancellationToken).ConfigureAwait(false);
        return string.IsNullOrWhiteSpace(text) ? new JObject() : ElasticsearchResults.Parse(text);
    }

    private async Task<string> SendAsync(HttpMethod method, string path, string? body, string mediaType, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // Start with the node that answered last; move on only when a node cannot be reached (see IsUnreachable).
        var start = Volatile.Read(ref current);
        HttpRequestException? unreachable = null;
        var tried = new List<string>();
        for (var attempt = 0; attempt < nodes.Count; attempt++)
        {
            var index = (start + attempt) % nodes.Count;
            // Joined as text: a path such as "remote:index/_search" (cross-cluster search) must not be read as a URI scheme.
            using var request = new HttpRequestMessage(method, new Uri(nodes[index].AbsoluteUri + path.TrimStart('/')));
            if (body != null)
            {
                request.Content = new StringContent(body, Encoding.UTF8);
                request.Content.Headers.ContentType = new MediaTypeHeaderValue(mediaType);
            }
            HttpResponseMessage response;
            try
            {
                response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            }
            catch (HttpRequestException ex) when (nodes.Count > 1 && IsUnreachable(ex))
            {
                unreachable = ex;
                tried.Add(nodes[index].Authority);
                continue;
            }
            Volatile.Write(ref current, index);
            using (response)
            {
                var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                    throw new HttpRequestException($"Elasticsearch request failed ({(int)response.StatusCode} {response.StatusCode}): {ElasticsearchResults.ErrorMessage(text)}",
                        null, response.StatusCode);
                return text;
            }
        }
        // Every node failed: say so, keeping the last error inside so the connection test can explain it.
        throw new HttpRequestException(unreachable!.HttpRequestError,
            $"No node of the cluster could be reached ({string.Join(", ", tried)}): {unreachable.Message}", unreachable);
    }

    private static bool LooksLikeJson(string text)
    {
        var trimmed = text.TrimStart();
        return trimmed.StartsWith('{') || trimmed.StartsWith('[');
    }

    /// <summary>Each JSON value of a body on its own line, as <c>_bulk</c> and <c>_msearch</c> need (with the final newline).</summary>
    public static string ToNdjson(string body)
    {
        var builder = new StringBuilder();
        using var reader = new JsonTextReader(new StringReader(body)) { SupportMultipleContent = true, DateParseHandling = DateParseHandling.None };
        while (reader.Read())
        {
            if (reader.TokenType == JsonToken.Comment) continue;
            builder.Append(JToken.ReadFrom(reader).ToString(Formatting.None)).Append('\n');
        }
        return builder.ToString();
    }

    /// <summary>An index, alias, data stream or pattern for a URL path (keeps <c>*</c> and <c>,</c>).</summary>
    public static string EscapePath(string name) =>
        string.Join(",", name.Split(',').Select(part => Uri.EscapeDataString(part.Trim()).Replace("%2A", "*")));

    private static void Require(string value, string name)
    {
        if (string.IsNullOrWhiteSpace(value)) throw new ArgumentNullException(name);
    }

    private static Task<T> Unsupported<T>(string message) => Task.FromException<T>(new NotSupportedException(message));

    // ------------------------------------------------------------------ not supported (the profile hides these commands)

    public override Task<CommandResult> CreateDatabaseAsync(string database) =>
        Unsupported<CommandResult>("Elasticsearch has no databases. Create an index with a query: PUT my-index");
    public override Task<CommandResult> DropDatabaseAsync(string database) =>
        Unsupported<CommandResult>("Elasticsearch has no databases.");
    public override Task<IEnumerable<RetentionPolicy>> GetRetentionPoliciesAsync(string database) =>
        Unsupported<IEnumerable<RetentionPolicy>>("Elasticsearch keeps data with index lifecycle policies (ILM), not retention policies.");
    public override Task<CommandResult> CreateRetentionPolicyAsync(string database, string policyName, string duration, int replication, bool isDefault = false) =>
        Unsupported<CommandResult>("Elasticsearch keeps data with index lifecycle policies (ILM), not retention policies.");
    public override Task<CommandResult> AlterRetentionPolicyAsync(string database, string policyName, string duration, int replication, bool isDefault = false) =>
        Unsupported<CommandResult>("Elasticsearch keeps data with index lifecycle policies (ILM), not retention policies.");
    public override Task<CommandResult> DropRetentionPolicyAsync(string database, string policyName) =>
        Unsupported<CommandResult>("Elasticsearch keeps data with index lifecycle policies (ILM), not retention policies.");
    public override Task<CommandResult> DropMeasurementAsync(string database, string measurement) =>
        Unsupported<CommandResult>("Delete an index with a query: DELETE my-index");
    public override Task<IEnumerable<string>> GetSeriesNamesAsync(string database, string measurement = null) =>
        Unsupported<IEnumerable<string>>("Series are an InfluxDB concept.");
    public override Task<CommandResult> DropSeriesAsync(string database, string measurement = null) =>
        Unsupported<CommandResult>("Series are an InfluxDB concept.");
    public override Task<CommandResult> KillQueryAsync(int pid) => KillQueryAsync(pid.ToString(CultureInfo.InvariantCulture));
    public override Task<IEnumerable<ContinuousQuery>> GetContinousQueriesAsync(string database) =>
        Unsupported<IEnumerable<ContinuousQuery>>("Continuous queries are an InfluxDB concept (Elasticsearch has transforms).");
    public override Task<CommandResult> CreateContinuousQueryAsync(ContinuousQueryParams cqParams) =>
        Unsupported<CommandResult>("Continuous queries are an InfluxDB concept (Elasticsearch has transforms).");
    public override Task<CommandResult> DropContinuousQueryAsync(string database, string cqName) =>
        Unsupported<CommandResult>("Continuous queries are an InfluxDB concept (Elasticsearch has transforms).");
    public override Task<CommandResult> BackfillAsync(string database, BackfillParams backfillParams) =>
        Unsupported<CommandResult>("Backfill is an InfluxDB operation.");
    public override Task<CommandResult> WriteAsync(string database, string measurement, IDictionary<string, object> tags,
        IDictionary<string, object> fields, DateTime timeStamp, string retentionPolicy = null) =>
        Unsupported<CommandResult>("Index documents with a query: POST my-index/_doc { … }");
    public override Task<CommandResult> WriteAsync(string database, DataPoint point, string retentionPolicy = null) =>
        Unsupported<CommandResult>("Index documents with a query: POST my-index/_doc { … }");
    public override Task<CommandResult> WriteAsync(string database, IEnumerable<DataPoint> points, string retentionPolicy = null) =>
        Unsupported<CommandResult>("Index documents with a query: POST _bulk");
    public override Task<IEnumerable<DatabaseUser>> GetUsersAsync() =>
        Unsupported<IEnumerable<DatabaseUser>>("Manage Elasticsearch users in Kibana or with the _security API.");
    public override Task<CommandResult> CreateUserAsync(string username, string password, bool isAdmin) =>
        Unsupported<CommandResult>("Manage Elasticsearch users in Kibana or with the _security API.");
    public override Task<CommandResult> DropUserAsync(string username) =>
        Unsupported<CommandResult>("Manage Elasticsearch users in Kibana or with the _security API.");
    public override Task<CommandResult> SetPasswordAsync(string username, string password) =>
        Unsupported<CommandResult>("Manage Elasticsearch users in Kibana or with the _security API.");
    public override Task<IEnumerable<DatabaseGrant>> GetPrivilegesAsync(string username) =>
        Unsupported<IEnumerable<DatabaseGrant>>("Manage Elasticsearch roles in Kibana or with the _security API.");
    public override Task<CommandResult> GrantAdministratorAsync(string username) =>
        Unsupported<CommandResult>("Manage Elasticsearch roles in Kibana or with the _security API.");
    public override Task<CommandResult> RevokeAdministratorAsync(string username) =>
        Unsupported<CommandResult>("Manage Elasticsearch roles in Kibana or with the _security API.");
    public override Task<CommandResult> GrantPrivilegeAsync(string username, DatabasePrivileges privilege, string database) =>
        Unsupported<CommandResult>("Manage Elasticsearch roles in Kibana or with the _security API.");
    public override Task<CommandResult> RevokePrivilegeAsync(string username, DatabasePrivileges privilege, string database) =>
        Unsupported<CommandResult>("Manage Elasticsearch roles in Kibana or with the _security API.");
}
