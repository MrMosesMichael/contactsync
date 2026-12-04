using ContactSync.Core.Abstractions;
using ContactSync.Core.Matching;
using Microsoft.Data.Sqlite;

namespace ContactSync.Storage;

/// <summary>
/// Local sync state in SQLite. Schema changes go through <see cref="Migrations"/>, keyed on PRAGMA user_version.
/// Each method uses its own short-lived connection and transaction, so a crash mid-run leaves
/// committed batches intact, and the next run carries on from there.
/// </summary>
public sealed class SqliteStateStore : ISyncStateStore
{
    private readonly string _connectionString;

    private static readonly string[] Migrations =
    [
        // v1
        """
        CREATE TABLE links (
            source_id     TEXT PRIMARY KEY,
            resource_name TEXT NOT NULL,
            content_hash  TEXT NOT NULL,
            etag          TEXT,
            updated_utc   TEXT NOT NULL
        );
        CREATE INDEX ix_links_resource ON links(resource_name);
        CREATE TABLE kv (
            key   TEXT PRIMARY KEY,
            value TEXT
        );
        CREATE TABLE runs (
            id           INTEGER PRIMARY KEY AUTOINCREMENT,
            started_utc  TEXT NOT NULL,
            finished_utc TEXT,
            mode         TEXT NOT NULL,
            outcome      TEXT,
            summary      TEXT
        );
        """,
        // v2: Gmail-side content fingerprint replaces etag comparison (etags aren't per-contact).
        """
        ALTER TABLE links ADD COLUMN gmail_hash TEXT;
        """,
        // v3: duplicate review decisions (merge / not the same person).
        """
        CREATE TABLE match_decisions (
            gmail_resource TEXT NOT NULL,
            source_id      TEXT NOT NULL,
            decision       TEXT NOT NULL,
            decided_utc    TEXT NOT NULL,
            PRIMARY KEY (gmail_resource, source_id)
        );
        """,
        // v4: two-way sync. The agreed contact after the last sync (merge base) and the Outlook-side fingerprint.
        """
        ALTER TABLE links ADD COLUMN base_json TEXT;
        ALTER TABLE links ADD COLUMN outlook_hash TEXT;
        """,
    ];

    public SqliteStateStore(string dbPath)
    {
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false, // don't hold the file open between runs (simpler backups/diagnostics)
        }.ToString();
        Migrate();
    }

    private SqliteConnection Open()
    {
        var conn = new SqliteConnection(_connectionString);
        conn.Open();
        using var pragma = conn.CreateCommand();
        pragma.CommandText = "PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA busy_timeout=5000;";
        pragma.ExecuteNonQuery();
        return conn;
    }

    private void Migrate()
    {
        using var conn = Open();
        using var get = conn.CreateCommand();
        get.CommandText = "PRAGMA user_version;";
        var version = Convert.ToInt32(get.ExecuteScalar());
        if (version > Migrations.Length)
            throw new InvalidOperationException($"state.db is from a newer ContactSync (schema v{version}); this build understands up to v{Migrations.Length}.");

        for (var v = version; v < Migrations.Length; v++)
        {
            using var tx = conn.BeginTransaction();
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = Migrations[v] + $"\nPRAGMA user_version = {v + 1};";
            cmd.ExecuteNonQuery();
            tx.Commit();
        }
    }

    public IReadOnlyDictionary<string, LinkState> GetLinks()
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT source_id, resource_name, content_hash, gmail_hash, updated_utc, base_json, outlook_hash FROM links;";
        using var r = cmd.ExecuteReader();
        var result = new Dictionary<string, LinkState>(StringComparer.Ordinal);
        while (r.Read())
        {
            result[r.GetString(0)] = new LinkState(
                r.GetString(0), r.GetString(1), r.GetString(2),
                r.IsDBNull(3) ? null : r.GetString(3),
                DateTimeOffset.Parse(r.GetString(4)),
                r.IsDBNull(5) ? null : r.GetString(5),
                r.IsDBNull(6) ? null : r.GetString(6));
        }
        return result;
    }

    public void UpsertLinks(IEnumerable<LinkState> links)
    {
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO links (source_id, resource_name, content_hash, gmail_hash, updated_utc, base_json, outlook_hash)
            VALUES ($s, $r, $h, $e, $u, $b, $o)
            ON CONFLICT(source_id) DO UPDATE SET
                resource_name = excluded.resource_name,
                content_hash  = excluded.content_hash,
                gmail_hash    = excluded.gmail_hash,
                updated_utc   = excluded.updated_utc,
                base_json     = excluded.base_json,
                outlook_hash  = excluded.outlook_hash;
            """;
        var ps = cmd.Parameters.Add("$s", SqliteType.Text);
        var pr = cmd.Parameters.Add("$r", SqliteType.Text);
        var ph = cmd.Parameters.Add("$h", SqliteType.Text);
        var pe = cmd.Parameters.Add("$e", SqliteType.Text);
        var pu = cmd.Parameters.Add("$u", SqliteType.Text);
        var pb = cmd.Parameters.Add("$b", SqliteType.Text);
        var po = cmd.Parameters.Add("$o", SqliteType.Text);
        foreach (var l in links)
        {
            ps.Value = l.SourceId;
            pr.Value = l.ResourceName;
            ph.Value = l.ContentHash;
            pe.Value = (object?)l.GmailHash ?? DBNull.Value;
            pu.Value = l.UpdatedUtc.ToString("O");
            pb.Value = (object?)l.BaseJson ?? DBNull.Value;
            po.Value = (object?)l.OutlookHash ?? DBNull.Value;
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    public void RemoveLinksByResourceName(IEnumerable<string> resourceNames)
    {
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "DELETE FROM links WHERE resource_name = $r;";
        var p = cmd.Parameters.Add("$r", SqliteType.Text);
        foreach (var rn in resourceNames)
        {
            p.Value = rn;
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    public void RemoveLinksBySourceId(IEnumerable<string> sourceIds)
    {
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "DELETE FROM links WHERE source_id = $s;";
        var p = cmd.Parameters.Add("$s", SqliteType.Text);
        foreach (var id in sourceIds)
        {
            p.Value = id;
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    public void ClearLinks() => Exec("DELETE FROM links;");

    public IReadOnlyList<MatchDecision> GetMatchDecisions()
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT gmail_resource, source_id, decision, decided_utc FROM match_decisions;";
        using var r = cmd.ExecuteReader();
        var list = new List<MatchDecision>();
        while (r.Read())
        {
            // Skip values written by a newer version rather than failing the whole sync.
            if (!Enum.TryParse<MatchDecisionKind>(r.GetString(2), out var kind)) continue;
            list.Add(new MatchDecision(r.GetString(0), r.GetString(1), kind, DateTimeOffset.Parse(r.GetString(3))));
        }
        return list;
    }

    public void SaveMatchDecision(MatchDecision decision)
    {
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        // A Gmail contact is merged into at most one Outlook contact.
        if (decision.Kind == MatchDecisionKind.Merge)
        {
            cmd.CommandText = "DELETE FROM match_decisions WHERE gmail_resource = $g AND decision = 'Merge';";
            cmd.Parameters.AddWithValue("$g", decision.GmailResourceName);
            cmd.ExecuteNonQuery();
            cmd.Parameters.Clear();
        }
        cmd.CommandText = """
            INSERT INTO match_decisions (gmail_resource, source_id, decision, decided_utc) VALUES ($g, $s, $d, $t)
            ON CONFLICT(gmail_resource, source_id) DO UPDATE SET decision = excluded.decision, decided_utc = excluded.decided_utc;
            """;
        cmd.Parameters.AddWithValue("$g", decision.GmailResourceName);
        cmd.Parameters.AddWithValue("$s", decision.SourceId);
        cmd.Parameters.AddWithValue("$d", decision.Kind.ToString());
        cmd.Parameters.AddWithValue("$t", decision.DecidedUtc.ToString("O"));
        cmd.ExecuteNonQuery();
        tx.Commit();
    }

    public void RemoveMatchDecisions(IEnumerable<MatchKey> keys)
    {
        using var conn = Open();
        using var tx = conn.BeginTransaction();
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "DELETE FROM match_decisions WHERE gmail_resource = $g AND source_id = $s;";
        var pg = cmd.Parameters.Add("$g", SqliteType.Text);
        var ps = cmd.Parameters.Add("$s", SqliteType.Text);
        foreach (var k in keys)
        {
            pg.Value = k.GmailResourceName;
            ps.Value = k.SourceId;
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    public void ClearMatchDecisions() => Exec("DELETE FROM match_decisions;");

    public string? GetValue(string key)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT value FROM kv WHERE key = $k;";
        cmd.Parameters.AddWithValue("$k", key);
        return cmd.ExecuteScalar() as string;
    }

    public void SetValue(string key, string? value)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        if (value is null)
        {
            cmd.CommandText = "DELETE FROM kv WHERE key = $k;";
            cmd.Parameters.AddWithValue("$k", key);
        }
        else
        {
            cmd.CommandText = "INSERT INTO kv (key, value) VALUES ($k, $v) ON CONFLICT(key) DO UPDATE SET value = excluded.value;";
            cmd.Parameters.AddWithValue("$k", key);
            cmd.Parameters.AddWithValue("$v", value);
        }
        cmd.ExecuteNonQuery();
    }

    public long StartRun(string mode)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "INSERT INTO runs (started_utc, mode) VALUES ($t, $m); SELECT last_insert_rowid();";
        cmd.Parameters.AddWithValue("$t", DateTimeOffset.UtcNow.ToString("O"));
        cmd.Parameters.AddWithValue("$m", mode);
        var id = (long)cmd.ExecuteScalar()!;
        // Keep the run history bounded.
        Exec("DELETE FROM runs WHERE id NOT IN (SELECT id FROM runs ORDER BY id DESC LIMIT 1000);");
        return id;
    }

    public void FinishRun(long runId, string outcome, string summary)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE runs SET finished_utc = $t, outcome = $o, summary = $s WHERE id = $id;";
        cmd.Parameters.AddWithValue("$t", DateTimeOffset.UtcNow.ToString("O"));
        cmd.Parameters.AddWithValue("$o", outcome);
        cmd.Parameters.AddWithValue("$s", summary);
        cmd.Parameters.AddWithValue("$id", runId);
        cmd.ExecuteNonQuery();
    }

    public IReadOnlyList<RunRecord> GetRecentRuns(int count)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, started_utc, finished_utc, mode, outcome, summary FROM runs ORDER BY id DESC LIMIT $n;";
        cmd.Parameters.AddWithValue("$n", count);
        using var r = cmd.ExecuteReader();
        var list = new List<RunRecord>();
        while (r.Read())
        {
            list.Add(new RunRecord(
                r.GetInt64(0),
                DateTimeOffset.Parse(r.GetString(1)),
                r.IsDBNull(2) ? null : DateTimeOffset.Parse(r.GetString(2)),
                r.GetString(3),
                r.IsDBNull(4) ? null : r.GetString(4),
                r.IsDBNull(5) ? null : r.GetString(5)));
        }
        return list;
    }

    private void Exec(string sql)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }
}
