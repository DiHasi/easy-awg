using Microsoft.Data.Sqlite;

namespace AwgEasy.Control;

/// <summary>
/// Connection factory and schema owner.
///
/// SQLite with hand-written SQL rather than an ORM: the model is small, the queries are simple,
/// and it keeps the panel's dependency surface close to the "no database server, just files you
/// can back up and inspect" spirit of the original.
/// </summary>
public sealed class Database(ControlOptions options, ILogger<Database> logger)
{
    private readonly string _connectionString = new SqliteConnectionStringBuilder
    {
        DataSource = options.DatabasePath,
        Mode = SqliteOpenMode.ReadWriteCreate,
        Cache = SqliteCacheMode.Shared,
        Pooling = true
    }.ToString();

    public SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();

        using var pragma = connection.CreateCommand();
        // WAL keeps readers (agent polls, stats) from blocking writers (client changes).
        pragma.CommandText = "PRAGMA journal_mode = WAL; PRAGMA foreign_keys = ON; PRAGMA busy_timeout = 5000;";
        pragma.ExecuteNonQuery();
        return connection;
    }

    public void Migrate()
    {
        var directory = Path.GetDirectoryName(options.DatabasePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        using var connection = Open();
        using (var command = connection.CreateCommand())
        {
            command.CommandText = Schema;
            command.ExecuteNonQuery();
        }

        // CREATE TABLE IF NOT EXISTS does nothing to a table that already exists, so a column
        // added after a panel was first deployed has to be filled in here. Defaulting to 1 is
        // deliberate: a node that has not yet reported its bundle schema is assumed to be the
        // older one, so it is never handed settings its AmneziaWG build would reject.
        EnsureColumn(connection, "nodes", "bundle_schema_version", "INTEGER NOT NULL DEFAULT 1");

        // Both added with DNS failover. A node fills its address in on the next status report, and
        // no fleet has an active node until an operator picks one, so NULL is the honest start.
        EnsureColumn(connection, "nodes", "public_ip", "TEXT NULL");
        EnsureColumn(connection, "fleet", "active_node_id", "TEXT NULL");
        EnsureColumn(connection, "fleet", "active_node_set_at", "TEXT NULL");

        // Automatic failover. Off until an operator arms it: a panel that starts moving DNS on its
        // own after an upgrade would be a surprise nobody asked for.
        EnsureColumn(connection, "fleet", "failover_mode", "TEXT NOT NULL DEFAULT 'manual'");
        EnsureColumn(connection, "fleet", "auto_failback", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumn(connection, "nodes", "last_up_at", "TEXT NULL");
        EnsureColumn(connection, "nodes", "failover_priority", "INTEGER NOT NULL DEFAULT 100");
        EnsureColumn(connection, "nodes", "auto_failover", "INTEGER NOT NULL DEFAULT 1");

        // Probes. Every client that exists before this is a person's, and every token a node's.
        EnsureColumn(connection, "clients", "kind", "TEXT NOT NULL DEFAULT 'user'");
        EnsureColumn(connection, "enrollment_tokens", "kind", "TEXT NOT NULL DEFAULT 'node'");
        EnsureColumn(connection, "probe_results", "handshake", "INTEGER NULL");

        // The tunnel MTU, which no panel used to set at all: awg-quick derived route-MTU minus 80
        // on the node and clients got no MTU line, which does not cover the bytes AmneziaWG 3.x
        // adds to every transport packet. Defaulting an existing fleet to 1280 is the point of the
        // change, so the column default does the work and no backfill pass is needed.
        EnsureColumn(connection, "fleet", "tunnel_mtu", "INTEGER NOT NULL DEFAULT 1280");

        // Per-node settings carried from the panel through the one-time token, so a node is born
        // with them rather than having to be corrected after it has already brought an interface
        // up. Null is the honest start: no override, and the fleet value applies.
        EnsureColumn(connection, "enrollment_tokens", "endpoint_host", "TEXT NULL");
        EnsureColumn(connection, "enrollment_tokens", "egress_interface", "TEXT NULL");
        EnsureColumn(connection, "enrollment_tokens", "mtu", "INTEGER NULL");

        // Grouping peers by the person who holds them. Filed nowhere until an operator says so,
        // so NULL is the honest start here too.
        EnsureColumn(connection, "clients", "group_id", "TEXT NULL");

        // The arrangement a panel that predates grouping never had. Defaulting every row to 0
        // would order the list by created_at alone and silently reshuffle what an operator is
        // used to seeing, so the existing order - by tunnel address, which is what the peer list
        // has always shown - is written out once.
        if (EnsureColumn(connection, "clients", "sort_order", "INTEGER NOT NULL DEFAULT 0"))
        {
            SeedSortOrderFromAddresses(connection);
        }

        // Fleet rotation. The generation a peer's config was last rendered at, so the panel can
        // say who is still holding one from before a rotation, and the generation a share link
        // was made for, so a link already in someone's hands stops resolving when the identity
        // it names is replaced.
        if (EnsureColumn(connection, "clients", "config_generation", "INTEGER NOT NULL DEFAULT 0"))
        {
            BackfillGeneration(connection, "clients", "config_generation");
        }

        if (EnsureColumn(connection, "client_shares", "generation", "INTEGER NOT NULL DEFAULT 0"))
        {
            BackfillGeneration(connection, "client_shares", "generation");
        }

        // The demo account's flag. Defaulting to 0 is the only honest start: every admin row that
        // predates this column was created as a full one, and reading an unknown flag as "demo"
        // would lock an existing operator out of their own panel.
        EnsureColumn(connection, "admins", "is_demo", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumn(connection, "admins", "passkey_user_handle", "TEXT NULL");

        // The revision the identity last changed at, which is what separates "behind by one added
        // peer" from "running the previous key pair". Zero is the honest start and needs no
        // backfill: a fleet that has never been rotated has no node behind its identity, and every
        // applied_revision is at or above zero.
        EnsureColumn(connection, "fleet", "identity_revision", "INTEGER NOT NULL DEFAULT 0");

        // The panel pair. A fleet that has never had a second panel has no term and no active
        // panel: zero and NULL are the honest start, and the panel that is already serving adopts
        // term 1 and its own id the first time a standby is enrolled.
        EnsureColumn(connection, "fleet", "panel_term", "INTEGER NOT NULL DEFAULT 0");
        EnsureColumn(connection, "fleet", "active_panel_id", "TEXT NULL");
        EnsureColumn(connection, "fleet", "panel_promoted_at", "TEXT NULL");
        // Off until armed, like node failover and for a sharper reason: a standby has no probe to
        // ask, so arming it is accepting that a network split can leave two panels believing they
        // are in charge.
        EnsureColumn(connection, "fleet", "panel_failover_mode", "TEXT NOT NULL DEFAULT 'manual'");
        EnsureColumn(connection, "panel_local", "availability_checks_cursor", "TEXT NULL");

        // When it changed, which the monitor needs for a different reason: for up to one probe
        // round after a rotation the probes are still carrying the previous config, so nodes that
        // have already converged read as blocked through no fault of their own.
        EnsureColumn(connection, "fleet", "identity_rotated_at", "TEXT NULL");

        // Letting one node hand out several source addresses. NULL on both is the honest start:
        // no plan means the kernel picks the source exactly as it did before this existed, and no
        // report means the panel has not heard from that agent yet - which is not the same as a
        // node that answered and carries nothing.
        EnsureColumn(connection, "nodes", "egress_plan", "TEXT NULL");
        EnsureColumn(connection, "nodes", "egress_report", "TEXT NULL");
        EnsureColumn(connection, "nodes", "ingress_report", "TEXT NULL");

        // And NULL here is a peer that leaves through whatever its node's default is, which is
        // every peer that existed before the column did.
        EnsureColumn(connection, "clients", "egress_label", "TEXT NULL");

        // What one peer routes into the tunnel and which resolver it uses, where the fleet's own
        // values do not suit it. NULL means the fleet value applies - never an empty string, which
        // in a config is a tunnel that comes up and routes nothing.
        EnsureColumn(connection, "clients", "allowed_ips", "TEXT NULL");
        EnsureColumn(connection, "clients", "dns", "TEXT NULL");

        // When a peer stops working on its own, and how much it may move before it does. NULL on
        // both means no limit, which is every peer that existed before these columns - a config
        // that used to last forever must not acquire an expiry because the panel was upgraded.
        EnsureColumn(connection, "clients", "expires_at", "TEXT NULL");
        EnsureColumn(connection, "clients", "quota_bytes", "INTEGER NULL");
        EnsureColumn(connection, "clients", "quota_window", "TEXT NOT NULL DEFAULT 'total'");
        EnsureColumn(connection, "clients", "quota_started_at", "TEXT NULL");
        // Accrued by UsageAccounting in the same transaction as the traffic history, so it is
        // unaffected by how long that history is kept - a quota that forgot what a peer had moved
        // because the rows behind it were pruned would hand the allowance out again.
        EnsureColumn(connection, "clients", "quota_used_bytes", "INTEGER NOT NULL DEFAULT 0");
        // Why the panel switched this peer off, so re-enabling it can say what to fix - and so a
        // monthly allowance can put back exactly the peers it took out. NULL is a peer nobody
        // automatic touched, which includes every peer an operator disabled by hand.
        EnsureColumn(connection, "clients", "disabled_by", "TEXT NULL");

        // Indexed here rather than in the schema above: a clients table written before grouping
        // has no group_id while that runs, and an index on a column that does not exist yet is
        // an error that stops the panel from opening an older database at all.
        using (var index = connection.CreateCommand())
        {
            index.CommandText = "CREATE INDEX IF NOT EXISTS ix_clients_group ON clients (group_id)";
            index.ExecuteNonQuery();
        }

        // The incremental half of panel replication reads each history table in `updated_at`
        // order from a cursor, which is a full scan of ninety days of rows without these.
        using (var index = connection.CreateCommand())
        {
            index.CommandText = """
                CREATE INDEX IF NOT EXISTS ix_client_usage_updated ON client_usage (updated_at);
                CREATE INDEX IF NOT EXISTS ix_node_availability_updated ON node_availability (updated_at);
                CREATE INDEX IF NOT EXISTS ix_probe_availability_updated ON probe_availability (updated_at);
                """;
            index.ExecuteNonQuery();
        }

        if (!OperatingSystem.IsWindows() && File.Exists(options.DatabasePath))
        {
            // The database holds the fleet private key: never group- or world-readable.
            File.SetUnixFileMode(options.DatabasePath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        logger.LogInformation("Control plane database ready at {Path}.", options.DatabasePath);
    }

    /// <returns>True when the column was missing and has just been added.</returns>
    private static bool EnsureColumn(SqliteConnection connection, string table, string column, string definition)
    {
        using var columns = connection.CreateCommand();
        columns.CommandText = $"SELECT 1 FROM pragma_table_info('{table}') WHERE name = '{column}'";
        if (columns.ExecuteScalar() is not null)
        {
            return false;
        }

        using var alter = connection.CreateCommand();
        alter.CommandText = $"ALTER TABLE {table} ADD COLUMN {column} {definition}";
        alter.ExecuteNonQuery();
        return true;
    }

    /// <summary>
    /// Stamps rows written before rotation existed with the generation they were in fact made
    /// at. A fleet only ever had one then, so every config handed out and every live share link
    /// belongs to it. Left at zero, every existing peer would read as never handed a config - so
    /// the first rotation after an upgrade would flag nobody, which is the one moment the flag
    /// exists for - and every share link already passed to somebody would stop resolving the
    /// moment the panel restarted.
    ///
    /// COALESCE because a database can reach this with the fleet row not yet written - the
    /// identity is created after the schema is - and that is a fleet at generation 1 either way.
    /// </summary>
    private static void BackfillGeneration(SqliteConnection connection, string table, string column)
    {
        using var command = connection.Sql(
            $"UPDATE {table} SET {column} = COALESCE((SELECT generation FROM fleet WHERE id = 1), 1)");

        command.ExecuteNonQuery();
    }

    /// <summary>
    /// Numbers the existing peers by tunnel address, once, so an upgraded panel opens on the list
    /// the operator already knows. SQLite cannot sort dotted quads numerically, so the ordering is
    /// worked out here and only the resulting positions are written.
    /// </summary>
    private static void SeedSortOrderFromAddresses(SqliteConnection connection)
    {
        var ids = new List<(string Id, long Order)>();
        using (var read = connection.Sql("SELECT id, address FROM clients"))
        using (var reader = read.ExecuteReader())
        {
            while (reader.Read())
            {
                ids.Add((reader.GetString("id"), AddressOrder(reader.GetString("address"))));
            }
        }

        using var transaction = connection.BeginTransaction();
        var position = 0;
        foreach (var (id, _) in ids.OrderBy(entry => entry.Order))
        {
            using var update = connection.Sql(
                "UPDATE clients SET sort_order = $order WHERE id = $id",
                ("$order", position++),
                ("$id", id));

            update.Transaction = transaction;
            update.ExecuteNonQuery();
        }

        transaction.Commit();
    }

    /// <summary>Sort key for "10.8.0.12/32", so .12 lands after .9 rather than after .1.</summary>
    private static long AddressOrder(string address)
        => address.Split('/')[0]
            .Split('.')
            .Aggregate(0L, (total, octet) => (total * 256) + (long.TryParse(octet, out var value) ? value : 0));

    private const string Schema = """
        CREATE TABLE IF NOT EXISTS fleet (
            id                   INTEGER PRIMARY KEY CHECK (id = 1),
            generation           INTEGER NOT NULL,
            server_private_key   TEXT    NOT NULL,
            server_public_key    TEXT    NOT NULL,
            signing_private_key  TEXT    NOT NULL,
            signing_public_key   TEXT    NOT NULL,
            signing_key_id       TEXT    NOT NULL,
            subnet               TEXT    NOT NULL,
            listen_port          INTEGER NOT NULL,
            client_allowed_ips   TEXT    NOT NULL,
            client_dns           TEXT    NULL,
            endpoint_host        TEXT    NOT NULL,
            obfuscation_json     TEXT    NULL,
            revision             INTEGER NOT NULL,
            active_node_id       TEXT    NULL,
            active_node_set_at   TEXT    NULL,
            failover_mode        TEXT    NOT NULL DEFAULT 'manual',
            auto_failback        INTEGER NOT NULL DEFAULT 0,
            tunnel_mtu           INTEGER NOT NULL DEFAULT 1280,
            -- The revision at which the identity last changed, and when. A node whose
            -- applied_revision is below this is running the previous key pair, the previous
            -- preshared keys and the previous wire format: it serves no config the panel has
            -- issued since, so it is not a place traffic may be sent. Zero means never rotated.
            identity_revision    INTEGER NOT NULL DEFAULT 0,
            identity_rotated_at  TEXT    NULL,
            created_at           TEXT    NOT NULL,
            updated_at           TEXT    NOT NULL
        );

        CREATE TABLE IF NOT EXISTS clients (
            id             TEXT PRIMARY KEY,
            name           TEXT    NOT NULL COLLATE NOCASE,
            address        TEXT    NOT NULL,
            private_key    TEXT    NOT NULL,
            public_key     TEXT    NOT NULL,
            preshared_key  TEXT    NOT NULL,
            enabled        INTEGER NOT NULL DEFAULT 1,
            obfuscation_json TEXT  NULL,
            kind           TEXT    NOT NULL DEFAULT 'user',
            group_id       TEXT    NULL,
            sort_order     INTEGER NOT NULL DEFAULT 0,
            -- The fleet generation this peer's config was last rendered at: after a rotation it
            -- is what separates the people who have been handed a working config from the people
            -- whose config is now dead. Left alone by a rotation on purpose - rotating is what
            -- makes it stale. Zero is "never rendered", which is not stale: nothing of that
            -- peer's is in anybody's hands.
            config_generation INTEGER NOT NULL DEFAULT 0,
            -- Which of a node's addresses this peer leaves through, by the operator's name for
            -- it. A label and not an address: addresses belong to a node, and a peer has to keep
            -- what it was given when failover moves it to another one.
            egress_label   TEXT    NULL,
            created_at     TEXT    NOT NULL,
            updated_at     TEXT    NOT NULL
        );
        CREATE UNIQUE INDEX IF NOT EXISTS ux_clients_name ON clients (name COLLATE NOCASE);
        CREATE UNIQUE INDEX IF NOT EXISTS ux_clients_address ON clients (address);
        CREATE UNIQUE INDEX IF NOT EXISTS ux_clients_public_key ON clients (public_key);

        -- How the operator files peers: one group per person, the peers in it their devices.
        -- Purely the panel's own bookkeeping - no node is ever told about it, and no client
        -- config changes when a peer is filed somewhere else. It lives here rather than in a
        -- browser so every device the operator signs in from reads the same arrangement.
        -- No foreign key on clients.group_id, like everywhere else here: deleting a group clears
        -- the column in the same transaction, which keeps the "a group never deletes a peer"
        -- rule in code that can be read.
        CREATE TABLE IF NOT EXISTS client_groups (
            id         TEXT PRIMARY KEY,
            name       TEXT    NOT NULL COLLATE NOCASE,
            sort_order INTEGER NOT NULL DEFAULT 0,
            created_at TEXT    NOT NULL,
            updated_at TEXT    NOT NULL
        );
        CREATE UNIQUE INDEX IF NOT EXISTS ux_client_groups_name ON client_groups (name COLLATE NOCASE);

        CREATE TABLE IF NOT EXISTS nodes (
            id                TEXT PRIMARY KEY,
            name              TEXT    NOT NULL,
            hostname          TEXT    NULL,
            endpoint_host     TEXT    NULL,
            agent_public_key  TEXT    NOT NULL,
            agent_version     TEXT    NULL,
            status            TEXT    NOT NULL,
            applied_revision  INTEGER NOT NULL DEFAULT 0,
            interface_up      INTEGER NOT NULL DEFAULT 0,
            backend           TEXT    NULL,
            bundle_schema_version INTEGER NOT NULL DEFAULT 1,
            egress_interface  TEXT    NULL,
            mtu               INTEGER NULL,
            public_ip         TEXT    NULL,
            last_seen_at      TEXT    NULL,
            last_error        TEXT    NULL,
            revoked           INTEGER NOT NULL DEFAULT 0,
            enrolled_at       TEXT    NOT NULL,
            last_up_at        TEXT    NULL,
            failover_priority INTEGER NOT NULL DEFAULT 100,
            auto_failover     INTEGER NOT NULL DEFAULT 1,
            -- The two halves of this node's egress, and they are different kinds of thing. The
            -- plan is the operator's: which address is the default and what the others are
            -- called. The report is the node's own answer to which addresses it carries, which
            -- is the only source the plan can be built from.
            egress_plan       TEXT    NULL,
            egress_report     TEXT    NULL
        );
        CREATE UNIQUE INDEX IF NOT EXISTS ux_nodes_agent_key ON nodes (agent_public_key);

        CREATE TABLE IF NOT EXISTS enrollment_tokens (
            token_hash      TEXT PRIMARY KEY,
            node_name       TEXT NOT NULL,
            created_at      TEXT NOT NULL,
            expires_at      TEXT NOT NULL,
            used_at         TEXT NULL,
            used_by_node_id TEXT NULL,
            kind            TEXT NOT NULL DEFAULT 'node'
        );

        -- A link resolves only while it names the generation it was made for. The token itself
        -- travelled to whoever the config was for, over whatever channel was at hand; after the
        -- fleet identity has been replaced because a server was read, that link must not be what
        -- hands the replacement key material to whoever else ended up holding it.
        CREATE TABLE IF NOT EXISTS client_shares (
            token_hash TEXT PRIMARY KEY,
            client_id  TEXT NOT NULL,
            generation INTEGER NOT NULL DEFAULT 0,
            created_at TEXT NOT NULL,
            expires_at TEXT NOT NULL
        );
        CREATE INDEX IF NOT EXISTS ix_client_shares_client ON client_shares (client_id);

        CREATE TABLE IF NOT EXISTS admins (
            id            INTEGER PRIMARY KEY AUTOINCREMENT,
            username      TEXT NOT NULL COLLATE NOCASE,
            password_hash TEXT NOT NULL,
            -- The demo account, which may read everything and change nothing. A column rather
            -- than a name the code recognizes: an account's privileges have to survive a restart
            -- and replicate to a standby, and "whichever admin is called demo" is a rule an
            -- operator could undo by renaming a row.
            is_demo       INTEGER NOT NULL DEFAULT 0,
            created_at    TEXT NOT NULL
        );
        CREATE UNIQUE INDEX IF NOT EXISTS ux_admins_username ON admins (username COLLATE NOCASE);

        CREATE TABLE IF NOT EXISTS admin_passkeys (
            credential_id TEXT PRIMARY KEY NOT NULL,
            username      TEXT NOT NULL COLLATE NOCASE REFERENCES admins (username) ON DELETE CASCADE,
            public_key    BLOB NOT NULL,
            origin        TEXT NOT NULL,
            name          TEXT NOT NULL,
            sign_count    INTEGER NOT NULL,
            created_at    TEXT NOT NULL
        );
        CREATE INDEX IF NOT EXISTS ix_admin_passkeys_username ON admin_passkeys (username);

        -- Local observations survive snapshot replacement. The snapshot prunes deleted keys.
        CREATE TABLE IF NOT EXISTS local_passkey_counters (
            credential_id TEXT PRIMARY KEY NOT NULL,
            sign_count    INTEGER NOT NULL
        );

        CREATE TABLE IF NOT EXISTS peer_stats (
            node_id             TEXT    NOT NULL,
            public_key          TEXT    NOT NULL,
            latest_handshake_at TEXT    NULL,
            received_bytes      INTEGER NOT NULL,
            transmitted_bytes   INTEGER NOT NULL,
            reported_at         TEXT    NOT NULL,
            PRIMARY KEY (node_id, public_key)
        );

        -- What a peer's counters read when an operator last zeroed them in the panel. The kernel
        -- has no way to reset a peer counter, so "reset" is a subtraction: the totals reported
        -- here are what the device reports minus this. Kept per node because the nodes count
        -- independently and restart independently.
        CREATE TABLE IF NOT EXISTS peer_stat_baselines (
            node_id           TEXT    NOT NULL,
            public_key        TEXT    NOT NULL,
            received_bytes    INTEGER NOT NULL,
            transmitted_bytes INTEGER NOT NULL,
            reset_at          TEXT    NOT NULL,
            PRIMARY KEY (node_id, public_key)
        );

        -- What each peer moved, hour by hour: the difference between two status reports, credited
        -- to the hour the later one arrived in. peer_stats answers how much a peer has ever moved;
        -- this answers when, which is the only way to say anything about a person's week.
        --
        -- Keyed by the client, not by public key: this is the panel's bookkeeping about a person,
        -- and it is deleted with them. The node is deliberately not part of the key - a peer that
        -- moves between nodes mid-hour is still one person's hour, and splitting by node would
        -- multiply every row by the size of the fleet to answer a question nobody asks here.
        CREATE TABLE IF NOT EXISTS client_usage (
            client_id         TEXT    NOT NULL,
            bucket_start      TEXT    NOT NULL,
            received_bytes    INTEGER NOT NULL,
            transmitted_bytes INTEGER NOT NULL,
            updated_at        TEXT    NOT NULL,
            PRIMARY KEY (client_id, bucket_start)
        );
        -- Retention prunes by bucket, and every read is a range over it.
        CREATE INDEX IF NOT EXISTS ix_client_usage_bucket ON client_usage (bucket_start);

        -- How each node stood, hour by hour: one sample per failover round, counted per state. The
        -- cards on the Nodes page answer what a node is now; this answers how often it has been
        -- that, which is the question behind "which node does the blocking actually reach" and
        -- "where is the next one worth putting".
        --
        -- Samples, not seconds: the round interval is a setting, so storing elapsed time would
        -- make an operator who halves AWG_FAILOVER_CHECK_SECONDS halve every hour recorded after
        -- the change. A share of samples reads the same either way. A revoked node records
        -- nothing - the panel has deliberately cut it off, and the availability of something
        -- switched off on purpose is not a measurement.
        CREATE TABLE IF NOT EXISTS node_availability (
            node_id      TEXT    NOT NULL,
            bucket_start TEXT    NOT NULL,
            samples      INTEGER NOT NULL DEFAULT 0,
            healthy      INTEGER NOT NULL DEFAULT 0,
            blocked      INTEGER NOT NULL DEFAULT 0,
            down         INTEGER NOT NULL DEFAULT 0,
            silent       INTEGER NOT NULL DEFAULT 0,
            unknown      INTEGER NOT NULL DEFAULT 0,
            updated_at   TEXT    NOT NULL,
            PRIMARY KEY (node_id, bucket_start)
        );
        -- Retention prunes by bucket, and every read is a range over it.
        CREATE INDEX IF NOT EXISTS ix_node_availability_bucket ON node_availability (bucket_start);

        -- The same hours from each probe's own vantage point. A separate table rather than a
        -- column on the one above, because the vocabulary genuinely differs: a node is healthy,
        -- blocked, down or silent, while a probe only ever says it got traffic through, it did
        -- not, or it could not run its check. The breakdown is what names the network a node is
        -- blocked in - which the combined verdict, by construction, cannot.
        CREATE TABLE IF NOT EXISTS probe_availability (
            probe_id     TEXT    NOT NULL,
            node_id      TEXT    NOT NULL,
            bucket_start TEXT    NOT NULL,
            reachable    INTEGER NOT NULL DEFAULT 0,
            unreachable  INTEGER NOT NULL DEFAULT 0,
            errors       INTEGER NOT NULL DEFAULT 0,
            -- Among the rounds that failed: a handshake that completes and then carries nothing
            -- is DPI, a handshake that never completes is the address or the port. Counted over
            -- time because which of the two it is decides what an operator does next.
            handshakes   INTEGER NOT NULL DEFAULT 0,
            updated_at   TEXT    NOT NULL,
            PRIMARY KEY (probe_id, node_id, bucket_start)
        );
        CREATE INDEX IF NOT EXISTS ix_probe_availability_bucket ON probe_availability (bucket_start);

        CREATE TABLE IF NOT EXISTS availability_checks (
            id         TEXT    PRIMARY KEY,
            node_id    TEXT    NOT NULL,
            probe_id   TEXT    NULL,
            checked_at TEXT    NOT NULL,
            outcome    TEXT    NOT NULL,
            source     TEXT    NULL,
            address    TEXT    NULL,
            handshake  INTEGER NULL,
            latency_ms INTEGER NULL,
            detail     TEXT    NULL,
            updated_at TEXT    NOT NULL
        );
        CREATE INDEX IF NOT EXISTS ix_availability_checks_time ON availability_checks (checked_at, id);
        CREATE INDEX IF NOT EXISTS ix_availability_checks_node ON availability_checks (node_id, checked_at, id);
        CREATE INDEX IF NOT EXISTS ix_availability_checks_probe ON availability_checks (probe_id);
        CREATE INDEX IF NOT EXISTS ix_availability_checks_updated ON availability_checks (updated_at);

        CREATE TABLE IF NOT EXISTS notification_queue (
            id INTEGER PRIMARY KEY,
            title TEXT NOT NULL,
            message TEXT NOT NULL,
            created INTEGER NOT NULL,
            available INTEGER NOT NULL,
            receipt TEXT UNIQUE
        );
        CREATE INDEX IF NOT EXISTS ix_notification_ready ON notification_queue (available, id);

        CREATE TABLE IF NOT EXISTS events (
            id       INTEGER PRIMARY KEY AUTOINCREMENT,
            at       TEXT NOT NULL,
            kind     TEXT NOT NULL,
            actor    TEXT NULL,
            node_id  TEXT NULL,
            message  TEXT NOT NULL
        );
        CREATE INDEX IF NOT EXISTS ix_events_at ON events (at DESC);

        -- A probe is a client of the fleet placed where clients are. It authenticates like an
        -- agent, with a key it generated itself, and tunnels with the client row it is bound to.
        CREATE TABLE IF NOT EXISTS probes (
            id               TEXT PRIMARY KEY,
            name             TEXT    NOT NULL,
            hostname         TEXT    NULL,
            agent_public_key TEXT    NOT NULL,
            agent_version    TEXT    NULL,
            client_id        TEXT    NOT NULL,
            last_seen_at     TEXT    NULL,
            revoked          INTEGER NOT NULL DEFAULT 0,
            enrolled_at      TEXT    NOT NULL
        );
        CREATE UNIQUE INDEX IF NOT EXISTS ux_probes_agent_key ON probes (agent_public_key);

        -- The latest result per probe and node, not a history. last_reachable_at and
        -- failing_since survive the rows that replace them: they are what says how long a node
        -- has been failing, which a single latest result cannot.
        -- The panels in the pair, as the fleet knows them: one row per panel, this one included.
        -- Replicated like everything else here, so a promoted standby already knows who its peer
        -- is and does not have to be told again.
        --
        -- `role`, `term`, `url`, `public_ip`, `agent_version`, `snapshot_at`, `last_seen_at` and
        -- `last_error` are what the other panel last reported about itself, not configuration:
        -- they arrive on the live stream rather than in the snapshot, because a snapshot that
        -- changed every time a peer said hello would be re-pulled whole every poll.
        CREATE TABLE IF NOT EXISTS panels (
            id               TEXT PRIMARY KEY,
            name             TEXT    NOT NULL,
            hostname         TEXT    NULL,
            agent_public_key TEXT    NOT NULL,
            url              TEXT    NULL,
            public_ip        TEXT    NULL,
            agent_version    TEXT    NULL,
            role             TEXT    NOT NULL DEFAULT 'standby',
            term             INTEGER NOT NULL DEFAULT 0,
            snapshot_at      TEXT    NULL,
            last_seen_at     TEXT    NULL,
            last_error       TEXT    NULL,
            revoked          INTEGER NOT NULL DEFAULT 0,
            enrolled_at      TEXT    NOT NULL
        );
        CREATE UNIQUE INDEX IF NOT EXISTS ux_panels_agent_key ON panels (agent_public_key);

        -- What is true of *this* panel and nobody else: which role it is in, the key pair it
        -- signs peer requests with, the signing key it pinned, and how far its replication has
        -- got. The one table a snapshot never touches.
        --
        -- It has to be outside the replicated set in both directions. A standby that replicated
        -- the active's role row would read itself as active the moment it synced; and a promotion
        -- that lived in the replicated set would be undone by the next snapshot from a panel that
        -- has not heard about it yet. Which is also why the role is here and not in the
        -- environment: an operator who promotes a standby at three in the morning must not have
        -- the container recreate itself back into a standby.
        CREATE TABLE IF NOT EXISTS panel_local (
            id                    INTEGER PRIMARY KEY CHECK (id = 1),
            role                  TEXT    NOT NULL,
            panel_id              TEXT    NOT NULL,
            agent_private_key     TEXT    NOT NULL,
            agent_public_key      TEXT    NOT NULL,
            -- Pinned at enrollment and checked on every snapshot afterwards, exactly as an agent
            -- pins it: a standby holds the whole fleet, so what it accepts as the fleet's own
            -- state must be provably from the panel that issued its identity.
            pinned_signing_key    TEXT    NULL,
            pinned_signing_key_id TEXT    NULL,
            peer_url              TEXT    NULL,
            promoted_term         INTEGER NOT NULL DEFAULT 0,
            promoted_at           TEXT    NULL,
            -- The last pull that succeeded, on this panel's own clock. What the grace period is
            -- measured against, so a peer with a wandering clock cannot hold a standby back.
            synced_at             TEXT    NULL,
            -- The stamp the active put on the snapshot last applied here. Monotonic: a snapshot
            -- older than this is refused, which is what stops a demoted panel from feeding a
            -- standby the state it had before it lost.
            snapshot_at           TEXT    NULL,
            sync_error            TEXT    NULL,
            -- The ETag of the snapshot last applied here, sent back on the next pull so an
            -- unchanged fleet costs one cheap request instead of a full transfer of itself.
            snapshot_etag         TEXT    NULL,
            -- The operator's brake, reachable on a read-only panel: an armed standby that is
            -- held never promotes itself, whatever the fleet says.
            hold                  INTEGER NOT NULL DEFAULT 0,
            usage_cursor          TEXT    NULL,
            node_availability_cursor  TEXT NULL,
            probe_availability_cursor TEXT NULL,
            created_at            TEXT    NOT NULL,
            updated_at            TEXT    NOT NULL
        );

        CREATE TABLE IF NOT EXISTS probe_egress_peers (
            probe_id TEXT NOT NULL,
            node_id TEXT NOT NULL,
            address TEXT NOT NULL,
            client_id TEXT NOT NULL UNIQUE,
            revision INTEGER NOT NULL,
            PRIMARY KEY (probe_id, node_id, address)
        );

        CREATE TABLE IF NOT EXISTS probe_address_results (
            probe_id TEXT NOT NULL,
            node_id TEXT NOT NULL,
            direction TEXT NOT NULL,
            address TEXT NOT NULL,
            ingress_address TEXT NOT NULL,
            observed_address TEXT NULL,
            outcome TEXT NOT NULL,
            checked_at TEXT NOT NULL,
            handshake INTEGER NULL,
            latency_ms INTEGER NULL,
            detail TEXT NULL,
            PRIMARY KEY (probe_id, node_id, direction, address)
        );

        CREATE TABLE IF NOT EXISTS probe_results (
            probe_id          TEXT    NOT NULL,
            node_id           TEXT    NOT NULL,
            address           TEXT    NOT NULL,
            outcome           TEXT    NOT NULL,
            checked_at        TEXT    NOT NULL,
            last_reachable_at TEXT    NULL,
            failing_since     TEXT    NULL,
            handshake         INTEGER NULL,
            latency_ms        INTEGER NULL,
            detail            TEXT    NULL,
            PRIMARY KEY (probe_id, node_id)
        );
        """;
}
