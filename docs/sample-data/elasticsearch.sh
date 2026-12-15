#!/bin/bash
# Seeds Elasticsearch (or OpenSearch) with the indices cpu, mem, gps and logs, through the _bulk API.
#
#   bash docs/sample-data/elasticsearch.sh
#   ES_URL=https://localhost:9200 ES_USER=elastic ES_PASSWORD=secret bash docs/sample-data/elasticsearch.sh
#   ES_URL=https://localhost:9200 ES_API_KEY=<encoded key> bash docs/sample-data/elasticsearch.sh
#
# ES_INSECURE=1 skips the certificate check (a self-signed cluster). The four indices are deleted and created again.
ES_URL=${ES_URL:-http://localhost:9200}
curl_opts=(-s -H 'Content-Type: application/json')
[ -n "$ES_USER" ] && curl_opts+=(-u "$ES_USER:$ES_PASSWORD")
[ -n "$ES_API_KEY" ] && curl_opts+=(-H "Authorization: ApiKey $ES_API_KEY")
[ -n "$ES_INSECURE" ] && curl_opts+=(-k)

es() { # method path [body file]
  if [ -n "$3" ]; then
    out=$(curl "${curl_opts[@]}" -X "$1" "$ES_URL/$2" --data-binary "@$3")
  else
    out=$(curl "${curl_opts[@]}" -X "$1" "$ES_URL/$2")
  fi
  if [ -z "$out" ] || grep -Eq '"errors" *: *true|"error" *: *\{|"status" *: *[45]' <<< "$out"; then
    [ "$1" = DELETE ] && return 0
    echo "FAILED: $1 $2"; echo "${out:0:600}"; exit 1
  fi
}

tmp=$(mktemp -d)
trap 'rm -rf "$tmp"' EXIT

for i in cpu mem gps logs; do es DELETE "$i"; done

cat > "$tmp/cpu.json" <<'EOF'
{ "mappings": { "properties": {
  "@timestamp": { "type": "date" }, "host": { "type": "keyword" }, "region": { "type": "keyword" },
  "usage_user": { "type": "double" }, "usage_system": { "type": "double" } } } }
EOF
cat > "$tmp/mem.json" <<'EOF'
{ "mappings": { "properties": {
  "@timestamp": { "type": "date" }, "host": { "type": "keyword" }, "region": { "type": "keyword" },
  "used_percent": { "type": "double" }, "free_mb": { "type": "long" } } } }
EOF
cat > "$tmp/gps.json" <<'EOF'
{ "mappings": { "properties": {
  "@timestamp": { "type": "date" }, "vehicle": { "type": "keyword" }, "state": { "type": "keyword" },
  "latitude": { "type": "double" }, "longitude": { "type": "double" }, "speed": { "type": "double" },
  "location": { "type": "geo_point" } } } }
EOF
cat > "$tmp/logs.json" <<'EOF'
{ "mappings": { "properties": {
  "@timestamp": { "type": "date" }, "level": { "type": "keyword" }, "status": { "type": "integer" },
  "client_ip": { "type": "ip" }, "duration_ms": { "type": "long" },
  "host": { "properties": { "name": { "type": "keyword" } } },
  "message": { "type": "text", "fields": { "keyword": { "type": "keyword", "ignore_above": 256 } } } } } }
EOF
for i in cpu mem gps logs; do es PUT "$i" "$tmp/$i.json"; done

# The documents, as _bulk NDJSON: cpu and mem have 24 hours, one point a minute, for three hosts; gps is a harvester
# driving laps around a field near Warsaw (every 5 seconds for 3 hours); logs has a few days of web requests.
python - "$tmp" <<'EOF'
import json, math, random, sys
from datetime import datetime, timedelta, timezone

out = sys.argv[1]
now = datetime.now(timezone.utc).replace(second=0, microsecond=0)
iso = lambda t: t.strftime("%Y-%m-%dT%H:%M:%SZ")
hosts = [(1, "web-1", "eu"), (2, "web-2", "eu"), (3, "web-3", "us")]

def write(name, docs):
    with open(f"{out}/{name}.ndjson", "w", newline="\n") as f:
        for doc in docs:
            f.write(json.dumps({"index": {"_index": name}}) + "\n" + json.dumps(doc) + "\n")

def cpu():
    for m in range(1441):
        t = now - timedelta(minutes=m)
        for n, host, region in hosts:
            e = t.timestamp()
            yield {"@timestamp": iso(t), "host": host, "region": region,
                   "usage_user": round(30 + 25 * math.sin(e / 3600 + n) + random.random() * 8, 2),
                   "usage_system": round(8 + 4 * math.sin(e / 1800 + n) + random.random() * 2, 2)}

def mem():
    for m in range(1441):
        t = now - timedelta(minutes=m)
        for n, host, region in hosts:
            used = 55 + 15 * math.sin(t.timestamp() / 7200 + n)
            yield {"@timestamp": iso(t), "host": host, "region": region,
                   "used_percent": round(used + random.random() * 3, 2), "free_mb": int(4096 - used * 40)}

def gps():
    for n in range(2161):
        t = now - timedelta(seconds=5 * n)
        working = n % 30 < 20
        lat = round(52.2300 + 0.004 * math.sin(n / 12) + n * 0.00004, 5)
        lon = round(21.0100 + 0.006 * math.cos(n / 12) + n * 0.00008, 5)
        yield {"@timestamp": iso(t), "vehicle": "harvester-1", "latitude": lat, "longitude": lon,
               "location": {"lat": lat, "lon": lon},
               "speed": round(2 + (3 if working else 0) + abs(math.sin(n / 7)) * 2, 1),
               "state": "work" if working else "turn"}

def logs():
    for d in range(4):
        for m in range(121):
            t = now - timedelta(minutes=d * 24 * 60 + m * 7)
            for _, host, _ in hosts:
                level = "error" if (d + m) % 11 == 0 else "warn" if (d + m) % 5 == 0 else "info"
                status = 500 if level == "error" else 429 if level == "warn" else 200
                yield {"@timestamp": iso(t), "host": {"name": host}, "level": level, "status": status,
                       "client_ip": f"10.0.{d}.{m % 250 + 1}", "duration_ms": 20 + (m * 37) % 900,
                       "message": f"GET /api/orders/{m} handled with {status}"}

for name, docs in [("cpu", cpu()), ("mem", mem()), ("gps", gps()), ("logs", logs())]:
    write(name, docs)
EOF
[ $? -eq 0 ] || { echo "FAILED: python could not write the documents"; exit 1; }

for i in cpu mem gps logs; do
  # _bulk takes up to about 100 MB; split anyway so each request stays small
  split -l 4000 "$tmp/$i.ndjson" "$tmp/$i.part."
  for part in "$tmp/$i.part."*; do
    out=$(curl "${curl_opts[@]}" -H 'Content-Type: application/x-ndjson' -X POST "$ES_URL/_bulk" --data-binary "@$part")
    grep -Eq '"errors" *: *false' <<< "$out" || { echo "FAILED: _bulk for $i"; echo "${out:0:600}"; exit 1; }
  done
done

es POST "cpu,mem,gps,logs/_refresh"
for i in cpu mem gps logs; do
  echo "$i $(curl "${curl_opts[@]}" "$ES_URL/$i/_count" | python -c 'import json,sys; print(json.load(sys.stdin)["count"])')"
done
