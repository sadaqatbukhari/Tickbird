using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Newtonsoft.Json;
using Tickbird.Core.Data;
using Tickbird.Core.Providers;

namespace Tickbird.Tests;

/// <summary>A cluster given as several nodes: the host list, a pasted list of URLs, and failover from node to node.</summary>
public class ElasticsearchClusterTests
{
    private static DatabaseConnection Cluster(string hosts, bool ssl = true, string? fingerprint = null) =>
        new("es", "es", hosts, 9200, "elastic", "pw", ssl) { Kind = DatabaseKind.Elasticsearch, CertificateFingerprint = fingerprint };

    [Fact]
    public void AHostList_IsReadHostByHost_WithItsPorts()
    {
        Assert.True(ConnectionAdvisor.IsHostList("server1, server2;server3"));
        Assert.False(ConnectionAdvisor.IsHostList(" server1 "));
        Assert.Equal(new[] { ("server1", (ushort)9200), ("server2", (ushort)9201), ("server3", (ushort)9200), ("::1", (ushort)9202) },
            ConnectionAdvisor.HostsWithPorts("https://server1, server2:9201 \n server3/; [::1]:9202", 9200));
        Assert.False(ConnectionAdvisor.IsHostList("local host"));                     // a typing mistake, not two hosts
        Assert.Equal("server1, server2:9201, [::1]:9202", ConnectionAdvisor.CleanHost("https://elastic@server1/, server2:9201, [::1]:9202"));
        Assert.Null(ConnectionAdvisor.PortInHost("server1:9201, server2:9201"));        // a list keeps its ports in the host box
        Assert.Equal("db.example.com", ConnectionAdvisor.CleanHost("http://db.example.com:8086/"));   // one host as before
    }

    [Fact]
    public void AHostList_IsAcceptedOnlyWhereTheDatabaseTakesOne()
    {
        var es = ConnectionAdvisor.Advise(Cluster("server1, server2, server3"));
        Assert.DoesNotContain(es, a => a.Severity >= AdviceSeverity.Warning);

        var crate = new DatabaseConnection("c", "c", "server1, server2", 5432, "crate", "") { Kind = DatabaseKind.CrateDb };
        Assert.Equal("CrateDB connects to one host. Enter a single host name.", ConnectionAdvisor.FirstError(crate));

        Assert.Contains(ConnectionAdvisor.Advise(Cluster("https://server1, https://server2")), a => a.Message.Contains("https://"));
        Assert.Equal("elastic@server1 +2", ConnectionAdvisor.SuggestName(Cluster("server1, server2, server3")));
    }

    [Fact]
    public void TheNodes_AreTheHostsInOrder()
    {
        Assert.Equal(new[] { "https://server1:9200/", "https://server2:9201/", "https://server3:9200/" },
            ElasticsearchClient.NodesOf(Cluster("server1, server2:9201, server3")).Select(u => u.ToString()));
        Assert.Equal(new[] { "http://localhost:9200/" }, ElasticsearchClient.NodesOf(Cluster("localhost", ssl: false)).Select(u => u.ToString()));
    }

    [Fact]
    public void PastedUrls_AreTheNodesOfOneCluster()
    {
        var parsed = ConnectionUrl.TryParse("https://server1:9200, https://server2:9200, https://server3:9200")!;
        Assert.Equal(DatabaseKind.Elasticsearch, parsed.Kind);
        Assert.Equal("server1, server2, server3", parsed.Host);
        Assert.Equal(9200, parsed.Port);
        Assert.True(parsed.UseSsl);

        // The "urls" list of a config file, as JSON
        var json = ConnectionUrl.TryParse("[\n  \"https://elastic:pw@server1:9200\",\n  \"https://server2:9201\"\n]")!;
        Assert.Equal("server1:9200, server2:9201", json.Host);
        Assert.Equal("elastic", json.Username);
        Assert.Equal("pw", json.Password);

        var pinned = ConnectionUrl.TryParse("https://server1:9200?fingerprint=AB:CD, https://server2:9200")!;
        Assert.Equal("AB:CD", pinned.Fingerprint);

        // A database that connects to one host does not take a list.
        Assert.Null(ConnectionUrl.TryParse("postgresql://a:5432/db, postgresql://b:5432/db"));
        // A single URL reads as before.
        Assert.Equal("search.example.com", ConnectionUrl.TryParse("https://search.example.com:9200")!.Host);
    }

    [Fact]
    public void TheFingerprintAndTheNodes_AreSaved()
    {
        var connection = Cluster("server1, server2", fingerprint: "AB:CD");
        var copy = JsonConvert.DeserializeObject<DatabaseConnection>(JsonConvert.SerializeObject(connection))!;
        Assert.Equal("server1, server2", copy.Host);
        Assert.Equal("AB:CD", copy.CertificateFingerprint);
        Assert.Null(JsonConvert.DeserializeObject<DatabaseConnection>("{\"Id\":\"1\",\"Name\":\"a\",\"Host\":\"h\",\"Port\":8086}")!.CertificateFingerprint);
    }

    // ------------------------------------------------------------------ failover

    /// <summary>Nodes that are down (cannot be connected to) or answer with a status.</summary>
    private sealed class Nodes : HttpMessageHandler
    {
        public HashSet<string> Down { get; } = new();
        public Dictionary<string, HttpStatusCode> Status { get; } = new();
        public HttpRequestError Failure { get; set; } = HttpRequestError.ConnectionError;
        public List<string> Asked { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var node = request.RequestUri!.Host;
            Asked.Add(node + request.RequestUri.PathAndQuery);
            if (Down.Contains(node)) throw new HttpRequestException(Failure, $"{node} is down");
            var status = Status.GetValueOrDefault(node, HttpStatusCode.OK);
            return Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(status == HttpStatusCode.OK
                    ? "{\"name\":\"" + node + "\",\"version\":{\"number\":\"8.15.0\"}}"
                    : "{\"error\":{\"root_cause\":[{\"type\":\"security_exception\",\"reason\":\"unable to authenticate\"}]},\"status\":401}")
            });
        }
    }

    [Fact]
    public async Task ANodeThatIsDown_IsSkipped_AndTheNextOneIsKept()
    {
        var nodes = new Nodes { Down = { "server1" } };
        var client = new ElasticsearchClient(Cluster("server1, server2, server3"), nodes);

        Assert.True((await client.PingAsync()).Success);
        Assert.Equal(new[] { "server1/", "server2/" }, nodes.Asked);
        Assert.Equal("server2", client.CurrentNode.Host);

        nodes.Asked.Clear();
        await client.PingAsync();
        Assert.Equal(new[] { "server2/" }, nodes.Asked);                    // the node that answered is used next

        nodes.Down.Add("server2");
        nodes.Asked.Clear();
        await client.PingAsync();
        Assert.Equal(new[] { "server2/", "server3/" }, nodes.Asked);        // and the others follow, in order
    }

    [Fact]
    public async Task AWrongPassword_IsNotANodeFailure()
    {
        var nodes = new Nodes { Status = { ["server1"] = HttpStatusCode.Unauthorized } };
        var client = new ElasticsearchClient(Cluster("server1, server2"), nodes);
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => client.PingAsync());
        Assert.Equal(HttpStatusCode.Unauthorized, error.StatusCode);
        Assert.Equal(new[] { "server1/" }, nodes.Asked);                    // the same password would fail on every node
    }

    [Fact]
    public async Task ARequestThatMayHaveReachedTheNode_IsNotSentAgain()
    {
        // The connection broke after the request was sent: sending it to another node could index a document twice.
        var nodes = new Nodes { Down = { "server1" }, Failure = HttpRequestError.ResponseEnded };
        var client = new ElasticsearchClient(Cluster("server1, server2"), nodes);
        await Assert.ThrowsAsync<HttpRequestException>(() => client.QueryAsync("Indices", "POST logs/_doc\n{\"a\":1}"));
        Assert.Single(nodes.Asked);
    }

    [Fact]
    public async Task WhenNoNodeAnswers_TheErrorNamesThemAll()
    {
        var nodes = new Nodes { Down = { "server1", "server2", "server3" } };
        var connection = Cluster("server1, server2, server3");
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => new ElasticsearchClient(connection, nodes).GetDatabaseNamesAsync());
        Assert.Contains("No node of the cluster could be reached (server1:9200, server2:9200, server3:9200)", error.Message);
        Assert.Equal(HttpRequestError.ConnectionError, error.HttpRequestError);
        Assert.Equal("server1:9200, server2:9200, server3:9200", ConnectionHints.AddressOf(connection));
    }

    [Fact]
    public async Task TheConnectionTest_UsesTheFirstNodeThatAnswers()
    {
        var resolved = new List<string>();
        var diagnostics = new ConnectionDiagnostics(
            resolve: (host, _) => { resolved.Add(host); return Task.CompletedTask; },
            connect: (host, _, _) => host == "server1" ? throw new SocketException((int)SocketError.ConnectionRefused) : Task.CompletedTask,
            createClient: c => new ElasticsearchClient(c, new Nodes { Down = { "server1" } }));
        var report = await diagnostics.RunAsync(Cluster("server1, server2, server3"));
        Assert.True(report.Success, string.Join("; ", report.Steps.Select(s => s.Name + ": " + s.Detail)));
        Assert.Equal("server2 (server1:9200 did not answer)", report.Steps[0].Detail);
        Assert.Equal("server2:9200", report.Steps[1].Detail);
        Assert.Equal(new[] { "server1", "server2" }, resolved);

        var down = new ConnectionDiagnostics(resolve: (_, _) => Task.CompletedTask,
            connect: (_, _, _) => throw new SocketException((int)SocketError.ConnectionRefused));
        var failed = await down.RunAsync(Cluster("server1, server2"));
        Assert.False(failed.Success);
        Assert.StartsWith("No node answered (server1:9200, server2:9200).", failed.Steps[0].Detail);
        Assert.Equal(StepStatus.Skipped, failed.Steps[^1].Status);
    }
}

/// <summary>The certificate fingerprint: what is accepted as one, and which certificates it trusts.</summary>
public class ElasticsearchFingerprintTests
{
    private static (X509Certificate2 Ca, X509Certificate2 Leaf) CreateChain(string host = "localhost")
    {
        using var caKey = RSA.Create(2048);
        var caRequest = new CertificateRequest("CN=Tickbird Test CA", caKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        caRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        caRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        var ca = caRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));

        using var leafKey = RSA.Create(2048);
        var leafRequest = new CertificateRequest("CN=" + host, leafKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName(host);
        names.AddIpAddress(IPAddress.Loopback);
        leafRequest.CertificateExtensions.Add(names.Build());
        leafRequest.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new("1.3.6.1.5.5.7.3.1") }, false));
        using var signed = leafRequest.Create(ca, DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(10), new byte[] { 1, 2, 3, 4 });
        using var withKey = signed.CopyWithPrivateKey(leafKey);
        // Reloaded from PFX so SslStream can use the key on every platform.
        var leaf = X509CertificateLoader.LoadPkcs12(withKey.Export(X509ContentType.Pfx), null);
        return (ca, leaf);
    }

    private static string Fingerprint(X509Certificate2 certificate, bool colons = true)
    {
        var hex = certificate.GetCertHashString(HashAlgorithmName.SHA256);
        return colons ? string.Join(":", Enumerable.Range(0, hex.Length / 2).Select(i => hex.Substring(i * 2, 2))) : hex.ToLowerInvariant();
    }

    [Fact]
    public void AFingerprint_IsSha256Hex_WithOrWithoutColons()
    {
        var hex = new string('a', 64);
        Assert.True(ElasticsearchClient.IsValidFingerprint(hex));
        Assert.True(ElasticsearchClient.IsValidFingerprint(string.Join(":", Enumerable.Repeat("AB", 32))));
        Assert.False(ElasticsearchClient.IsValidFingerprint(new string('a', 40)));       // SHA-1
        Assert.False(ElasticsearchClient.IsValidFingerprint(new string('g', 64)));
        Assert.Equal("ABCD", ElasticsearchClient.NormalizeFingerprint(" ab:cd "));
        Assert.Null(ElasticsearchClient.NormalizeFingerprint("  "));
    }

    [Fact]
    public void TheDialog_ChecksTheFingerprint()
    {
        var connection = new DatabaseConnection("es", "es", "server1", 9200, "elastic", "pw", true) { Kind = DatabaseKind.Elasticsearch };
        Assert.Null(ElasticsearchClient.Profile.Validate(connection));
        connection.CertificateFingerprint = "AB:CD";
        Assert.Contains("64 hexadecimal digits", ElasticsearchClient.Profile.Validate(connection));
        connection.CertificateFingerprint = new string('a', 64);
        Assert.Null(ElasticsearchClient.Profile.Validate(connection));
        connection.UseSsl = false;
        Assert.Equal("Turn on Use SSL to check the certificate fingerprint.", ElasticsearchClient.Profile.Validate(connection));
    }

    [Fact]
    public void TheServerCertificate_OrItsCa_MatchesTheFingerprint()
    {
        var (ca, leaf) = CreateChain();
        using (ca)
        using (leaf)
        using (var chain = new X509Chain())
        {
            chain.ChainPolicy.ExtraStore.Add(ca);
            chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            chain.ChainPolicy.VerificationFlags = X509VerificationFlags.AllowUnknownCertificateAuthority;
            chain.Build(leaf);

            Assert.True(ElasticsearchClient.MatchesFingerprint(leaf, chain, Fingerprint(leaf)));
            Assert.True(ElasticsearchClient.MatchesFingerprint(leaf, chain, Fingerprint(ca, colons: false)));    // the CA, as Elasticsearch prints it
            Assert.False(ElasticsearchClient.MatchesFingerprint(leaf, null, Fingerprint(ca)));                   // the CA needs the chain
            Assert.False(ElasticsearchClient.MatchesFingerprint(leaf, chain, new string('0', 64)));
            Assert.False(ElasticsearchClient.MatchesFingerprint(null, chain, Fingerprint(leaf)));
        }
    }

    [Fact]
    public void AMismatch_IsExplained()
    {
        var connection = new DatabaseConnection("es", "es", "server1", 9200, null, null, true)
        {
            Kind = DatabaseKind.Elasticsearch, CertificateFingerprint = new string('a', 64)
        };
        var error = new HttpRequestException(HttpRequestError.SecureConnectionError, "The SSL connection could not be established",
            new System.Security.Authentication.AuthenticationException("The remote certificate was rejected"));
        var (detail, hint) = ConnectionHints.Explain(error, connection);
        Assert.Equal("The server's certificate does not match the certificate fingerprint.", detail);
        Assert.Contains("SHA-256", hint);
    }

    // ------------------------------------------------------------------ against a real TLS server on this computer

    /// <summary>An HTTPS server on 127.0.0.1 that answers every request with <c>GET /</c>'s JSON, using a certificate signed by its own CA.</summary>
    private sealed class TlsServer : IDisposable
    {
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private readonly X509Certificate2 certificate;
        private readonly CancellationTokenSource stop = new();

        public TlsServer(X509Certificate2 certificate)
        {
            this.certificate = certificate;
            listener.Start();
            _ = Task.Run(AcceptAsync);
        }

        public ushort Port => (ushort)((IPEndPoint)listener.LocalEndpoint).Port;

        private async Task AcceptAsync()
        {
            while (!stop.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await listener.AcceptTcpClientAsync(stop.Token); }
                catch { return; }
                _ = Task.Run(() => ServeAsync(client));
            }
        }

        private async Task ServeAsync(TcpClient client)
        {
            using (client)
            {
                try
                {
                    await using var ssl = new SslStream(client.GetStream());
                    await ssl.AuthenticateAsServerAsync(certificate);
                    var buffer = new byte[8192];
                    var request = new StringBuilder();
                    while (!request.ToString().Contains("\r\n\r\n"))
                    {
                        var read = await ssl.ReadAsync(buffer);
                        if (read == 0) return;
                        request.Append(Encoding.ASCII.GetString(buffer, 0, read));
                    }
                    var body = "{\"name\":\"node-1\",\"cluster_name\":\"test\",\"version\":{\"number\":\"8.15.0\"}}";
                    var response = $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}";
                    await ssl.WriteAsync(Encoding.ASCII.GetBytes(response));
                }
                catch { /* the client refused the certificate */ }
            }
        }

        public void Dispose()
        {
            stop.Cancel();
            listener.Stop();
        }
    }

    private static ushort ClosedPort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = (ushort)((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    [Fact]
    public async Task OnlyACertificateWithTheFingerprint_IsTrusted()
    {
        var (ca, leaf) = CreateChain("127.0.0.1");
        using var _ = ca;
        using var __ = leaf;
        using var server = new TlsServer(leaf);
        DatabaseConnection Connection(string? fingerprint) =>
            new("es", "es", "127.0.0.1", server.Port, null, null, true) { Kind = DatabaseKind.Elasticsearch, CertificateFingerprint = fingerprint };

        // The certificate is signed by a CA this computer does not trust: refused as usual...
        using (var plain = new ElasticsearchClient(Connection(null)))
            await Assert.ThrowsAsync<HttpRequestException>(() => plain.PingAsync());

        // ...accepted with its fingerprint...
        using (var pinned = new ElasticsearchClient(Connection(Fingerprint(leaf))))
            Assert.Equal("8.15.0", (await pinned.PingAsync()).Version);

        // ...and refused with another one, which the connection test explains.
        var wrong = Connection(new string('a', 64));
        using var refused = new ElasticsearchClient(wrong);
        var error = await Assert.ThrowsAsync<HttpRequestException>(() => refused.PingAsync());
        Assert.Equal("The server's certificate does not match the certificate fingerprint.", ConnectionHints.Explain(error, wrong).Detail);
    }

    [Fact]
    public async Task ADownNode_IsSkipped_OnARealNetwork()
    {
        var (ca, leaf) = CreateChain("127.0.0.1");
        using var _ = ca;
        using var __ = leaf;
        using var server = new TlsServer(leaf);
        var connection = new DatabaseConnection("es", "es", $"127.0.0.1:{ClosedPort()}, 127.0.0.1:{server.Port}", 9200, null, null, true)
        {
            Kind = DatabaseKind.Elasticsearch, CertificateFingerprint = Fingerprint(leaf)
        };
        using var client = new ElasticsearchClient(connection);
        Assert.Equal("8.15.0", (await client.PingAsync()).Version);
        Assert.Equal(server.Port, client.CurrentNode.Port);
    }
}
