using Dapper;
using MySqlConnector;

namespace MangosSuperUI.BotLogic.Data;

/// <summary>
/// Character guids are reused: a deleted bot's guid goes to the next character created (on 2026-12-12 one guid
/// belonged to four different bots in a day). Per-bot state in the admin DB is keyed by guid alone, and a bot can
/// be deleted where the app never sees it (the core's <c>.bot remove &lt;name&gt; purge</c>), so a new bot inherited
/// the previous one's personality, queued combat build and so on.
///
/// The owner chose "clear on spawn" (2026-12-12): <c>bot_identity</c> records which character name owns each guid's
/// state. The first time a bot is initialised under a name the app has not recorded for that guid, every per-guid
/// row is deleted before anything is loaded, then the new identity is recorded. A queued combat build addressed to
/// the new name (queued while it was offline) is kept.
/// </summary>
public static class BotIdentityGuard
{
    public const string CreateTableSql = @"
        CREATE TABLE IF NOT EXISTS bot_identity (
            bot_guid    INT NOT NULL PRIMARY KEY,
            bot_name    VARCHAR(12) NOT NULL,
            first_seen  DATETIME NOT NULL DEFAULT CURRENT_TIMESTAMP
        ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4";

    /// <summary>(table, guid column) of every admin table holding per-bot state, apart from the queue.</summary>
    public static readonly (string Table, string Column)[] PerBotTables =
    {
        ("bot_personality", "bot_guid"), ("bot_persona", "guid"), ("bot_registry", "bot_guid"),
        ("bot_wallet", "bot_guid"), ("bot_inventory", "bot_guid"), ("bot_activity_log", "bot_guid"),
        ("chat_log", "bot_guid"), ("chat_relationship", "bot_guid"), ("bot_memory", "bot_guid"),
    };

    /// <summary>
    /// The first run on a world that already has characters: all of them own what is stored under their guid. Without
    /// this every one of them would count as a newcomer and lose its rows (vanilla, 2026-12-27).
    /// </summary>
    public static async Task<int> SeedAsync(MySqlConnection admin, MySqlConnection characters)
    {
        if (await admin.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM bot_identity") > 0) return 0;
        var known = (await characters.QueryAsync<(int Guid, string Name)>("SELECT guid, name FROM characters")).ToList();
        foreach (var (guid, name) in known)
            await admin.ExecuteAsync("INSERT IGNORE INTO bot_identity (bot_guid, bot_name) VALUES (@guid, @name)", new { guid, name });
        return known.Count;
    }

    /// <summary>Claims <paramref name="guid"/> for <paramref name="name"/>. Returns the number of stale rows
    /// deleted (0 when the guid already belonged to this name).</summary>
    public static async Task<int> ClaimAsync(MySqlConnection conn, int guid, string name)
    {
        if (conn.State != System.Data.ConnectionState.Open) await conn.OpenAsync();
        string? owner = await conn.ExecuteScalarAsync<string?>(
            "SELECT bot_name FROM bot_identity WHERE bot_guid = @guid", new { guid });
        if (string.Equals(owner, name, StringComparison.Ordinal)) return 0;

        await using var tx = await conn.BeginTransactionAsync();
        int deleted = 0;
        foreach (var (table, column) in PerBotTables)
        {
            try { deleted += await conn.ExecuteAsync($"DELETE FROM `{table}` WHERE `{column}` = @guid", new { guid }, tx); }
            catch (MySqlException ex) when (ex.ErrorCode == MySqlErrorCode.NoSuchTable) { }   // feature table not created yet
        }
        try
        {
            deleted += await conn.ExecuteAsync(
                "DELETE FROM bot_combat_loadout_queue WHERE bot_guid = @guid AND (bot_name IS NULL OR bot_name <> @name)",
                new { guid, name }, tx);
        }
        catch (MySqlException ex) when (ex.ErrorCode == MySqlErrorCode.NoSuchTable) { }
        await conn.ExecuteAsync(
            "INSERT INTO bot_identity (bot_guid, bot_name) VALUES (@guid, @name) " +
            "ON DUPLICATE KEY UPDATE bot_name = VALUES(bot_name), first_seen = CURRENT_TIMESTAMP",
            new { guid, name }, tx);
        await tx.CommitAsync();
        return deleted;
    }
}
