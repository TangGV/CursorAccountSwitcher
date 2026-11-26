using System.IO;
using Microsoft.Data.Sqlite;

namespace CursorAccountSwitcher.Services;

/// <summary>
/// Cursor 登录键值的读写。StateDbReader 只读（用于展示），这里额外提供写入，
/// 只在「还原登录态」时用，并且要求该账号的实例已经关闭。
///
/// 键值表结构（实测 3.x）：CREATE TABLE ItemTable (key TEXT UNIQUE ON CONFLICT REPLACE, value BLOB)
/// </summary>
public static class CursorAuthStore
{
    /// <summary>登录必需的键，以及界面用来识别「已登录谁」的缓存键。</summary>
    public static readonly string[] Keys =
    {
        "cursorAuth/refreshToken",
        "cursorAuth/accessToken",
        "cursorAuth/cachedEmail",
        "cursorAuth/cachedScopedProfile",
        "cursorAuth/cachedSignUpType",
        "cursorAuth/onboardingDate",
        "cursorAuth/stripeMembershipType",
        "cursorAuth/stripeMembershipAuthId",
        "cursorAuth/stripeSubscriptionStatus",
        "cursorAuth/hasInvalidatedMembershipForUnifiedSemanticsV2",
        "cursorAuth/storedServerBackendUrl",
        "glass.lastSignedInAuthId",
        "adminSettings.cachedAuthId",
    };

    /// <summary>读出这些键的原始值（可能仍是 safe storage 加密态）。缺的键不返回。</summary>
    public static Dictionary<string, string> Read(string dataDir)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        var path = StateDbReader.GetStateDbPath(dataDir);
        if (!File.Exists(path))
        {
            return result;
        }

        using var connection = Open(path, create: false);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT key, value FROM ItemTable WHERE key IN (" +
                              string.Join(",", Keys.Select((_, i) => "$k" + i)) + ")";
        for (var i = 0; i < Keys.Length; i++)
        {
            command.Parameters.AddWithValue("$k" + i, Keys[i]);
        }

        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var key = reader.GetString(0);
            result[key] = ToText(reader.GetValue(1));
        }

        return result;
    }

    /// <summary>把值写回去。数据库不存在时按 Cursor 的表结构建一份。</summary>
    public static void Write(string dataDir, IReadOnlyDictionary<string, string> values)
    {
        if (values.Count == 0)
        {
            return;
        }

        var path = StateDbReader.GetStateDbPath(dataDir);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        using var connection = Open(path, create: true);

        if (!TableExists(connection))
        {
            using var create = connection.CreateCommand();
            create.CommandText =
                "CREATE TABLE IF NOT EXISTS ItemTable (key TEXT UNIQUE ON CONFLICT REPLACE, value BLOB)";
            create.ExecuteNonQuery();
        }

        using var transaction = connection.BeginTransaction();
        foreach (var pair in values)
        {
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            // 老版本 Cursor 的 ItemTable 不一定带 ON CONFLICT 子句，用 INSERT OR REPLACE 最稳。
            command.CommandText = "INSERT OR REPLACE INTO ItemTable (key, value) VALUES ($k, $v)";
            command.Parameters.AddWithValue("$k", pair.Key);
            command.Parameters.AddWithValue("$v", pair.Value);
            command.ExecuteNonQuery();
        }

        transaction.Commit();
    }

    private static SqliteConnection Open(string path, bool create)
    {
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = create ? SqliteOpenMode.ReadWriteCreate : SqliteOpenMode.ReadOnly,
            // 只读时用 Shared 才能读到运行中实例的 WAL（StateDbReader 同理）；
            // 写入必须是 Private，否则会和正在跑的进程抢共享缓存。
            Cache = create ? SqliteCacheMode.Private : SqliteCacheMode.Shared,
            Pooling = false,
        };

        var connection = new SqliteConnection(builder.ToString());
        connection.Open();
        return connection;
    }

    private static bool TableExists(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='ItemTable'";
        return Convert.ToInt64(command.ExecuteScalar() ?? 0L) > 0;
    }

    private static string ToText(object raw) => raw switch
    {
        string s => s,
        byte[] bytes => System.Text.Encoding.UTF8.GetString(bytes),
        _ => raw.ToString() ?? string.Empty,
    };
}
