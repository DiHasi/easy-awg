using Microsoft.Data.Sqlite;

namespace AwgEasy.Control;

internal sealed record PasskeyOwner(string Username, string PasswordHash, string? UserHandle, long Term);

internal sealed record PasskeyLogin(
    string Username, string UserHandle, byte[] PublicKey, uint SignCount);

internal sealed class PasskeyRepository(Database database)
{
    internal const string InsertSql = """
        INSERT INTO admin_passkeys (credential_id, username, public_key, origin, name, sign_count, created_at)
        VALUES ($id, $username, $publicKey, $origin, $name, $signCount, $createdAt)
        """;

    internal const string PruneCountersSql = """
        DELETE FROM local_passkey_counters
        WHERE credential_id NOT IN (SELECT credential_id FROM admin_passkeys)
        """;

    public PasskeyOwner? Owner(string username)
    {
        using var connection = database.Open();
        using var command = connection.Sql(
            """
            SELECT a.username, a.password_hash, a.passkey_user_handle, f.panel_term
            FROM admins AS a CROSS JOIN fleet AS f
            WHERE a.username = $username AND a.is_demo = 0
            """, ("$username", username));
        using var reader = command.ExecuteReader();
        return reader.Read()
            ? new(reader.GetString("username"), reader.GetString("password_hash"),
                reader.GetStringOrNull("passkey_user_handle"), reader.GetInt64("panel_term"))
            : null;
    }

    public PanelPasskeyRow[] List(string username)
    {
        using var connection = database.Open();
        using var command = connection.Sql(
            "SELECT * FROM admin_passkeys WHERE username = $username ORDER BY created_at, credential_id",
            ("$username", username));
        using var reader = command.ExecuteReader();
        var keys = new List<PanelPasskeyRow>();
        while (reader.Read())
        {
            keys.Add(Read(reader));
        }

        return [..keys];
    }

    public bool Exists(string credentialId)
    {
        using var connection = database.Open();
        using var command = connection.Sql("SELECT 1 FROM admin_passkeys WHERE credential_id = $id",
            ("$id", credentialId));
        return command.ExecuteScalar() is not null;
    }

    public bool Add(PasskeyOwner owner, string userHandle, PanelPasskeyRow key)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        using var bindOwner = connection.Sql(
            """
            UPDATE admins SET passkey_user_handle = $handle
            WHERE username = $username AND is_demo = 0 AND password_hash = $passwordHash
              AND (passkey_user_handle IS NULL OR passkey_user_handle = $handle)
              AND EXISTS (SELECT 1 FROM panel_local WHERE role = 'active')
              AND EXISTS (SELECT 1 FROM fleet WHERE panel_term = $term)
            """,
            ("$handle", userHandle), ("$username", owner.Username), ("$passwordHash", owner.PasswordHash),
            ("$term", owner.Term));
        bindOwner.Transaction = transaction;
        if (bindOwner.ExecuteNonQuery() == 0)
        {
            return false;
        }

        using var insert = connection.Sql(InsertSql + " ON CONFLICT(credential_id) DO NOTHING", Bind(owner.Username, key));
        insert.Transaction = transaction;
        if (insert.ExecuteNonQuery() == 0)
        {
            return false;
        }

        transaction.Commit();
        return true;
    }

    public bool Delete(PasskeyOwner owner, string credentialId)
    {
        using var connection = database.Open();
        using var transaction = connection.BeginTransaction();
        using var command = connection.Sql(
            """
            DELETE FROM admin_passkeys WHERE credential_id = $id AND username = $username
              AND EXISTS (SELECT 1 FROM admins WHERE username = $username AND password_hash = $passwordHash AND is_demo = 0)
              AND EXISTS (SELECT 1 FROM panel_local WHERE role = 'active')
              AND EXISTS (SELECT 1 FROM fleet WHERE panel_term = $term)
            """,
            ("$id", credentialId), ("$username", owner.Username), ("$passwordHash", owner.PasswordHash),
            ("$term", owner.Term));
        command.Transaction = transaction;
        if (command.ExecuteNonQuery() == 0)
        {
            return false;
        }

        PruneCounters(connection, transaction);
        transaction.Commit();
        return true;
    }

    public PasskeyLogin? LoginKey(string credentialId, string origin)
    {
        using var connection = database.Open();
        using var command = connection.Sql(
            """
            SELECT a.username, a.passkey_user_handle, k.public_key,
                   MAX(k.sign_count, COALESCE(c.sign_count, 0)) AS observed_count
            FROM admin_passkeys AS k JOIN admins AS a ON a.username = k.username
            LEFT JOIN local_passkey_counters AS c ON c.credential_id = k.credential_id
            WHERE k.credential_id = $id AND k.origin = $origin AND a.is_demo = 0 AND a.passkey_user_handle IS NOT NULL
            """, ("$id", credentialId), ("$origin", origin));
        using var reader = command.ExecuteReader();
        return reader.Read()
            ? new(reader.GetString("username"), reader.GetString("passkey_user_handle"),
                (byte[])reader["public_key"], checked((uint)reader.GetInt64("observed_count")))
            : null;
    }

    public bool AcceptLogin(string credentialId, string origin, PasskeyLogin key, uint counter)
    {
        using var connection = database.Open();
        using var command = connection.Sql(
            """
            INSERT INTO local_passkey_counters (credential_id, sign_count)
            SELECT k.credential_id, $counter FROM admin_passkeys AS k JOIN admins AS a ON a.username = k.username
            WHERE k.credential_id = $id AND k.origin = $origin AND k.public_key = $publicKey
              AND a.username = $username AND a.is_demo = 0 AND a.passkey_user_handle = $handle
              AND k.sign_count <= $previous
            ON CONFLICT(credential_id) DO UPDATE SET sign_count = excluded.sign_count
            WHERE local_passkey_counters.sign_count <= $previous
            """,
            ("$id", credentialId), ("$origin", origin), ("$publicKey", key.PublicKey),
            ("$username", key.Username), ("$handle", key.UserHandle), ("$previous", (long)key.SignCount),
            ("$counter", (long)counter));
        return command.ExecuteNonQuery() != 0;
    }

    public static void PruneCounters(SqliteConnection connection, SqliteTransaction transaction)
    {
        using var command = connection.Sql(PruneCountersSql);
        command.Transaction = transaction;
        command.ExecuteNonQuery();
    }

    internal static PanelPasskeyRow Read(SqliteDataReader reader)
        => new(reader.GetString("credential_id"), (byte[])reader["public_key"], reader.GetString("origin"),
            reader.GetString("name"), reader.GetInt64("sign_count"), reader.GetTimestamp("created_at"));

    internal static (string Name, object? Value)[] Bind(string username, PanelPasskeyRow key)
        =>
        [
            ("$id", key.CredentialId), ("$username", username), ("$publicKey", key.PublicKey),
            ("$origin", key.Origin), ("$name", key.Name), ("$signCount", key.SignCount),
            ("$createdAt", key.CreatedAt.ToStorage())
        ];
}
