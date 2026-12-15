# Elasticsearch help

Tickbird connects to Elasticsearch (7.x, 8.x, 9.x) and OpenSearch over the REST API. You can browse indices, aliases and data
streams, read an index's documents and mapping, run Query DSL requests and SQL, and turn SQL into Query DSL. This guide
covers what the [README](../../README.md#working-with-elasticsearch) does not: starting a server, a query cookbook, how each
tool behaves, what your account needs and what to do when something fails. The examples use the sample data in
[`docs/sample-data`](../sample-data).

## 1. Start a server to try

```bash
docker run -d --name tickbird-es -p 9200:9200 -e discovery.type=single-node -e xpack.security.enabled=false docker.elastic.co/elasticsearch/elasticsearch:8.15.0
```

In **Manage Connections** choose **Elasticsearch** and enter the cluster's **URL**, for example `http://localhost:9200`.
The URL is the whole address: `https://` turns on SSL (the default of Elasticsearch 8 with security), and a URL without a
port uses 9200. A user and password typed in the URL (`https://elastic:secret@host:9200`) move to their own boxes when you
leave the URL box.

Choose how to **Sign in**:

| Sign in | Fill in |
| --- | --- |
| None | nothing (a cluster without security) |
| User and password | the user, for example `elastic`, and the password |
| API key | the encoded API key (the `encoded` value of `POST _security/api_key`) |

**Certificate options**, folded under the sign-in, hold **Skip TLS certificate verification** (for a cluster's
self-signed certificate; it applies to this connection only, while *Settings › Allow untrusted certificates* applies to all)
and the **Certificate fingerprint**. They open by themselves when the connection uses one of them.

The dialog keeps its **Test connection** and **Save** buttons in view; a form taller than the screen scrolls above them.
**Test connection** opens its own window with each step (host found, port open, signed in) and its time, and says what to
try when a step fails.

The sample data (`docs/sample-data/elasticsearch.sh`, which needs `bash`, `curl` and `python`) creates the indices `cpu` and
`mem` (24 hours of one point a minute for three hosts), `gps` (a vehicle's track, for the map) and `logs` (a few days of web
requests, with an object field `host.name`, an `ip` field and a `message` text field with a `.keyword` multi-field):

```bash
bash docs/sample-data/elasticsearch.sh
ES_URL=https://localhost:9200 ES_USER=elastic ES_PASSWORD=secret ES_INSECURE=1 bash docs/sample-data/elasticsearch.sh
```

`ES_API_KEY` signs in with an API key instead; `ES_INSECURE=1` skips the certificate check. The four indices are deleted and
created again.

### A cluster of several nodes

List the nodes in **URL**, separated by commas: `https://server1:9200, https://server2:9200, https://server3:9200`. A node
may have its own port (`https://server1:9200, https://server2:9201`). Pasting the `urls` of a config file works too:

```
["https://server1:9200", "https://server2:9200", "https://server3:9200"]
```

Requests go to the first node; when a node cannot be reached (no answer within 10 seconds, connection refused, unknown host
or a refused certificate), the next one is tried and then kept.
A wrong password or any other error answer is not a reason to change node, and a request that may have reached a node is
never sent again, so a write is not repeated. **Test connection** reports which nodes did not answer.

### Certificate fingerprint

With an `https://` URL, enter the SHA-256 fingerprint of the cluster's certificate, or of the CA that signed it, in
**Certificate fingerprint** (`AB:CD:…` or plain hex). Only a certificate with that fingerprint, or one whose chain (as the server sends it) includes that CA, is
then accepted. This trusts a self-signed cluster without **Skip TLS certificate verification** and without installing the
CA. When a fingerprint is set, it is used instead of the skip option. To read it:

```bash
openssl s_client -connect server1:9200 </dev/null 2>/dev/null | openssl x509 -noout -fingerprint -sha256
```

or, for the CA, on a node: `openssl x509 -in config/certs/http_ca.crt -noout -fingerprint -sha256` (Elasticsearch 8 also prints
it when it first starts). A connection string can carry it as `?fingerprint=…`.

## 2. What you see in the tree

| Tree item | Is |
| --- | --- |
| Connection | The cluster |
| **Indices** | Every index. Hidden and system indices (names starting with `.`) are left out. |
| **Aliases** | Every alias. |
| **Data Streams** | Every data stream (empty on servers without them). |
| **Index Templates** | Every index template (`_index_template`; empty before Elasticsearch 7.8). Double-click to see its definition. |
| **Snapshot Repositories** | Every snapshot repository. Double-click to list its snapshots. |
| **Users** | The users of the native realm. Double-click to see one. Empty when security is off. |
| **Roles** | The security roles. Double-click to see one. Empty when security is off. |
| Index, alias or data stream | Double-click to open its first 100 documents. |

Right-click an index for **New Query**, **Show Keyword Fields**, **Show Keyword Values** and **Show Mapping** (every field
with its type, objects flattened as `host.name`, multi-fields as `message.keyword`). **Diagnostics** on the connection shows
the version and cluster health. Commands that do not apply (retention policies, continuous queries, users...) are hidden.

### Managing indices, aliases and data streams

The right-click menu also has the commands of Elasticsearch itself:

| On | Commands |
| --- | --- |
| **Indices** group | **Create Index…** (name, primary shards, replicas). |
| **Aliases** group | **Add Alias…** (alias, and the index or pattern it points at). |
| An index | **Show Settings**, **Show Stats** (open a query tab with `GET index/_settings` or `_stats`); **Refresh Index**, **Flush**, **Clear Cache**, **Force Merge…**; **Add Alias…**, **Make Read-Only**, **Make Writable**, **Open Index**, **Close Index**; **Delete All Documents**, **Delete Index**. |
| An alias | **Show Indices**, **Remove Alias** (from every index it points at; the indices stay). |
| A data stream | **Show Details**, **Roll Over**, **Delete Data Stream**. |
| **Index Templates** group | **Create Template…** (name, index patterns, priority, and optionally shards and replicas; an existing template is not replaced). |
| A template | **Show Template**, **Show Resulting Settings** (`_simulate`: the settings, mappings and aliases a new index would get), **Delete Template**. |
| **Snapshot Repositories** group | **Register Repository…** (name, type, and settings as JSON, such as `{ "location": "backups" }`; an `fs` location must be listed in `path.repo` of every node). |
| A repository | **Show Snapshots**, **Show Repository**, **Verify Repository**; **Create Snapshot…** (name and indices; the cluster state is not included), **Restore Snapshot…** (snapshot, indices, and a prefix for the restored names, `restored-` at first); **Delete Snapshot…**, **Remove Repository** (the snapshots stay in the storage). |
| **Users** group | **Create User…** (user name, password of at least 6 characters, roles, full name; an existing user is not changed). |
| A user | **Show User**, **Change Password…**, **Set Roles…** (exactly the roles listed; the rest of the user is kept), **Disable User**, **Enable User**, **Delete User**. |
| **Roles** group | **Create Role…** (name, cluster privileges, index patterns and index privileges; an existing role is not changed). |
| A role | **Show Role**, **Delete Role**. |

Refresh, flush and clear cache run at once. The others ask first, and what deletes documents or makes an index unavailable
(close, delete all documents, delete an index, data stream, template, repository, user or role) asks you to type its name;
deleting a snapshot asks you to type the name of the snapshot. Elasticsearch refuses to delete built-in users and roles
(`elastic`, `superuser`), and says so. The status bar says what happened;
the tree reads again the groups that changed. A command you are not allowed to run shows the error of Elasticsearch.

### Cluster dashboard

**Show Statistics** on the connection shows the cluster at a glance; **Refresh** reads it again.

| Statistic | Shows |
| --- | --- |
| **Cluster** | Health, nodes, shards (active, relocating, initializing, unassigned), indices, documents, storage, versions, JVM heap and disk use. |
| **Nodes** | One row per node: role, master, CPU, heap, RAM and disk use, load, uptime and version (`_cat/nodes`). |
| **Disk Allocation** | One row per node: shards, disk used by indices, disk used, free and total (`_cat/allocation`). |
| **Indices** | One row per index: health, status, shards, replicas, documents, size and creation date (`_cat/indices`). |
| **Shards** | One row per shard copy: primary (`p`) or replica (`r`), state, documents, size, node, and why an unassigned shard is unassigned (`_cat/shards`). |
| **Shard Recovery** | Shards being copied or recovered, and recent recoveries: type, stage, time, source and target node, progress (`_cat/recovery`). |

A user without the `monitor` privilege sees the health and an error in the parts it may not read.

### Cluster tools

The connection's right-click menu has the cluster-wide commands (the Tools page of Elasticvue):

| Command | Does |
| --- | --- |
| **Show Cluster Settings** | Opens `GET _cluster/settings` (the settings changed from their defaults). |
| **Explain Unassigned Shards** | Opens `GET _cluster/allocation/explain`: why a shard is not allocated (an error when every shard is). |
| **Retry Failed Shards** | Tries again to allocate shards that failed too often, once the cause (a full disk) is fixed. |
| **Shard Allocation…** | `all`, `primaries`, `new_primaries` or `none` (before a rolling restart). |
| **Shard Rebalancing…** | `all`, `primaries`, `replicas` or `none`. |
| **Disk Watermarks…** | Low, high and flood stage (`85%`, `90%`, `95%` at first, or sizes such as `50gb` free). |
| **Recovery Bandwidth…** | How fast a node may copy shards (`40mb` per second at first). |
| **Cluster Read-Only…** | `off`, `read-only` or `read-only-allow-delete`. |
| **Require Names to Delete…** | When `true`, deleting or closing indices with `*` or `_all` is refused. |
| **Automatic Index Creation…** | `true`, `false`, or patterns such as `+logs-*,-*`. |

Each asks first, and is saved as a persistent setting (it survives a restart). `(default)` removes the setting so the
default applies again. A transient setting of the same name, if one was set elsewhere, still wins until it is removed.

### Tasks

**Show Queries** on the connection lists the tasks running in the cluster (`_tasks`): searches, reindexing, force merges,
snapshots. Each row has the task id (`node:number`), how long it has run, its action (`indices:data/read/search`) and its
description; the longest running come first. **Kill Query** cancels the selected task. A task that cannot be cancelled is
marked `[cannot be cancelled]`, and trying says why.

## 3. Queries

A query tab takes three forms:

```
GET logs-*/_search
{
  "query": { "range": { "@timestamp": { "gte": "now-1h" } } },
  "from": 0,
  "size": 100
}
```

A **request**: a method and a path on the first line (as in Kibana Dev Tools) and an optional JSON body. Any endpoint works,
for example `GET _cat/indices?format=json`, `GET _cluster/health`, `PUT my-index` or `POST _bulk`. Change `from` for the next page.

```
{ "query": { "match": { "message": "timeout" } } }
```

A bare **JSON body**: searched across all indices (`POST _search`).

```sql
SELECT "host.name", COUNT(*) AS requests FROM "logs-*" GROUP BY "host.name" ORDER BY requests DESC LIMIT 10
```

Anything else is **SQL**, run with the `_sql` endpoint (up to 10,000 rows).

The **SQL | Query DSL** switch above the editor shows which of the two the editor holds. Click **Query DSL** to send the
SQL (or the selected SQL) to `_sql/translate` and see `GET index/_search` with the generated Query DSL, so you can read,
edit and run it. Click **SQL** to go back: both versions are kept, with your changes to each, so you can switch back and
forth. The SQL is converted again only when you changed it. A request you wrote yourself has no SQL to go back to.

Press **F5** or **Ctrl+E** to run the editor, or only the selected text. IntelliSense lists the indices and their fields.

## 4. Query cookbook

The examples run against the sample data. In SQL, quote names with dots, dashes or `@` in double quotes (`"@timestamp"`,
`"host.name"`, `"logs-*"`); SQL returns at most 10,000 rows.

**Average per 5 minutes, per host** (SQL; the result can be drawn as a chart)

```sql
SELECT HISTOGRAM("@timestamp", INTERVAL 5 MINUTES) AS bucket, host, AVG(usage_user) AS avg_user
FROM cpu
WHERE "@timestamp" > NOW() - INTERVAL 1 HOUR
GROUP BY bucket, host
ORDER BY bucket DESC
```

**Average per 5 minutes with Query DSL**: a bucket aggregation (`date_histogram`) with a metric below it gives a table of `key`, `doc_count` and the metric

```
POST cpu/_search
{
  "size": 0,
  "query": { "range": { "@timestamp": { "gte": "now-1h" } } },
  "aggs": {
    "per_5m": {
      "date_histogram": { "field": "@timestamp", "fixed_interval": "5m" },
      "aggs": { "avg_user": { "avg": { "field": "usage_user" } } }
    }
  }
}
```

**Latest and earliest value per host** (`LAST` and `FIRST` take the ordering field)

```sql
SELECT host, LAST(usage_user, "@timestamp") AS latest, FIRST(usage_user, "@timestamp") AS earliest
FROM cpu GROUP BY host ORDER BY host
```

**95th percentile and the maximum**

```sql
SELECT host, PERCENTILE(usage_user, 95) AS p95, MAX(usage_user) AS peak FROM cpu GROUP BY host ORDER BY host
```

**Which hosts have the most errors** (an object field is quoted as one name)

```sql
SELECT "host.name", COUNT(*) AS errors FROM logs WHERE level = 'error' GROUP BY "host.name" ORDER BY errors DESC
```

**Full-text search** (`MATCH` in SQL, or `match` in Query DSL)

```sql
SELECT "@timestamp", "host.name", status, message FROM logs WHERE MATCH(message, 'orders 500') ORDER BY "@timestamp" DESC LIMIT 50
```

```
GET logs/_search
{ "query": { "bool": { "must": { "match": { "message": "orders" } }, "filter": { "term": { "status": 500 } } } }, "size": 50 }
```

**Requests from a network** (an `ip` field takes CIDR ranges)

```
GET logs/_search
{ "query": { "term": { "client_ip": "10.0.1.0/24" } } }
```

**Draw a track on the map** (a result with `latitude` and `longitude` columns can be shown as a map)

```sql
SELECT "@timestamp", latitude, longitude, state, speed FROM gps ORDER BY "@timestamp"
```

**The cluster's own APIs** (any endpoint works; `format=json` makes `_cat` answers a table)

```
GET _cat/indices?format=json&s=store.size:desc
GET _cluster/health
GET cpu/_mapping
GET _cat/shards/cpu?format=json
```

**Write documents** (`_bulk` takes one JSON object per line; `refresh=wait_for` makes them visible at once)

```
POST cpu/_bulk?refresh=wait_for
{ "index": {} }
{ "@timestamp": "2026-12-15T10:00:00Z", "host": "web-9", "region": "eu", "usage_user": 12.5, "usage_system": 3.1 }
```

**Delete documents that match a query**

```
POST logs/_delete_by_query
{ "query": { "range": { "@timestamp": { "lt": "now-30d" } } } }
```

## 5. Results

| Response | Shown as |
| --- | --- |
| Search | One row per document: `_index`, `_id`, `_score`, then the `_source` fields flattened (`host.name`). Arrays stay one cell (`["a","b"]`). A field that only some documents have is blank in the others. ISO 8601 dates become dates, so the chart has a time axis. |
| Aggregations | One table per bucket aggregation (`key`, `doc_count` and each metric below it); top-level metrics in one `metrics` row. |
| SQL | The SQL columns and rows. |
| `_cat` with `format=json`, other arrays | A table. |
| Anything else | Property and value rows. |

Filter, export (CSV, JSON), chart and map work as for the other databases.

### Editing documents

The result of a search of named indices (`GET logs/_search`, `POST logs-*/_search`, and the 100 documents a double-click
opens) has an **Actions** menu:

- **Insert Record…** adds a document. Leave `_id` empty for an id made by Elasticsearch; an id that already exists is not
  replaced. When the search uses a pattern or alias, type the index in `_index`.
- **Edit Record…** changes the selected document. Only the fields you change are sent (`_update` with a partial `doc`); the
  others stay. `_index` and `_id` cannot be changed.
- **Delete Record…** deletes the selected document.

Each one shows what will change and asks first, and waits for the index to refresh so running the search again shows it.
The form lists the fields of the mapping; a dotted name such as `customer.name` becomes an object. Numbers and booleans are
typed for their field; type arrays and nested fields as JSON (`["a","b"]`). SQL results cannot be edited (they have no `_id`).

## 6. What your account needs

With security on, what you can see and do depends on the privileges of the user or API key. The built-in role `superuser`
(the `elastic` user) can do everything. A narrower role needs:

| To | Privileges |
| --- | --- |
| Connect, see the version | none beyond signing in (`GET /`) |
| See the tree and read documents | `monitor` (the index list comes from `_cat/indices`), `view_index_metadata` and `read` on the indices |
| Run SQL and convert it to Query DSL | `read` on the indices |
| Insert, edit and delete documents | `write` on the index (or `index`, `delete`) |
| Create, refresh, close or delete indices, aliases and templates | `manage` on the indices (`create_index`, `delete_index`), `manage_index_templates` on the cluster |
| Statistics, Diagnostics, tasks (Show Queries) | `monitor` on the cluster; **Kill Query** needs `manage` on the cluster |
| Cluster tools (shard allocation, watermarks...) | `manage` on the cluster |
| Snapshot repositories and snapshots | `manage` on the cluster (or `create_snapshot` to take snapshots) |
| Users and Roles | `manage_security` on the cluster (`read_security` to only see them) |

What the account may not do is still shown, and running it shows the error of Elasticsearch
(`security_exception: action [...] is unauthorized`). An API key has at most the privileges of the user who made it.

## 7. What is a tag here?

Elasticsearch has no tags. Tickbird shows the fields whose type is `keyword`, `constant_keyword`, `wildcard`, `ip` or `boolean`
as **Keyword Fields** (the tag keys), and every field with its type under **Show Mapping** (the field keys). **Show Keyword
Values** lists the most common values of a keyword field (up to 500, from a `terms` aggregation). A `text` field is not a
keyword field, but its `.keyword` multi-field is. It is a convenience only, so the same views work for all databases.

## 8. Differences to keep in mind

| | Elasticsearch | In Tickbird |
| --- | --- | --- |
| Databases | None; a cluster holds indices | The tree shows groups (Indices, Aliases, Data Streams...) in their place |
| Retention | Index lifecycle policies (ILM) | Retention-policy commands are hidden |
| Continuous queries, backfill | Transforms and rollups | Hidden; run the `_transform` APIs in a query tab |
| Series, Drop Series | Not a concept | **Delete All Documents** keeps the index and its mapping |
| Writes visible | After a refresh (about 1 s) | Record edits wait for it; `?refresh=wait_for` does the same in a request |
| SQL | Read only, at most 10,000 rows | Use a Query DSL search with `from` and `size`, or `search_after`, for more |
| Schema | Mappings; a field's type cannot be changed | Make a new index and `_reindex` into it |

## 9. When something fails

| Message | Try |
| --- | --- |
| `401 Unauthorized` / `security_exception` | Check **Sign in**: the user and password, or choose **API key**. |
| The secure connection could not be set up | Use an `https://` URL for an Elasticsearch 8 with security; for a self-signed certificate, enter its fingerprint or tick **Skip TLS certificate verification** under **Certificate options**. |
| `index_not_found_exception` | The index in the request line does not exist. |
| `verification_exception` (SQL) | A column or index name is wrong; quote names with dots or dashes: `"host.name"`, `"logs-*"`. |
| The request body is not valid JSON | Fix the body; nothing was sent. |
| Connection refused or a timeout | The server is not running or the port is not published. Check `docker ps` and that the URL has the right port (`9200`). |
| `cluster_block_exception` (read-only) | The disk passed the flood-stage watermark, so indices became read-only. Free disk space; Elasticsearch 7.4 and later lift the block by themselves, or use **Cluster Read-Only…** › `off`. |
| `search_phase_execution_exception` with `Fielddata is disabled on text fields` | Sort or aggregate on the `.keyword` multi-field (`message.keyword`) instead of the text field. |
| `illegal_argument_exception: Result window is too large` | `from` + `size` may not pass 10,000; narrow the query or use `search_after`. |
| An index is missing from the tree | Press **Refresh**. Hidden and system indices (names starting with `.`) are left out on purpose; query them by name. |
| Just-written documents are not found | Wait a second, or run `POST index/_refresh`. |

## 10. Integration tests

`ElasticsearchIntegrationTests` runs every command against a real server when `TICKBIRD_ES_HOST` is set (see the class
comment for the Docker command and the optional port, SSL, user, password and API key variables).

## Disclaimer

The program is provided AS IS with NO WARRANTY OF ANY KIND, INCLUDING THE WARRANTY OF DESIGN, MERCHANTABILITY AND FITNESS FOR A PARTICULAR PURPOSE.

The provider of this tool is not responsible or liable for any loss of data, or any other loss or damage, arising from its use. Back up your data before running commands that change or delete it.
