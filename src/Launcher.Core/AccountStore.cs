using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace Launcher.Core;

public sealed class AccountStoreException(string message) : Exception(message);

/// <summary>
/// Native .NET offline LocalExile account-data store. Replaces <c>scripts/AccountData.py</c>
/// when running inside Waypoint so reading, creating, renaming, duplicating, deleting and changing
/// passwords work without Python installed.
///
/// Storage contract: legacy single-file <c>saves.db</c>, split JSON <c>characters.db</c> + <c>auth.db</c>,
/// and relational <c>characters.db</c> + <c>auth.db</c> (including <c>village_*</c> Kingsmarch tables and
/// dynamically discovered single-FK child tables of <c>character_saves(id)</c>, <c>stash_saves(id)</c> or
/// <c>items(id)</c>). Never initializes or migrates schemas.
/// </summary>
public static class AccountStore
{
    static readonly Dictionary<string, string[]> Schema = new(StringComparer.Ordinal)
    {
        ["accounts"] = ["id", "name", "account"],
        ["account_characters"] = ["id", "account_id", "name", "created_utc", "character"],
        ["characters"] = ["name", "save"],
        ["stashes"] = ["account", "save"],
        ["stash_tabs"] = ["account", "tab", "items"],
        ["deleted_characters"] = ["name", "deleted_utc", "save"],
        ["meta"] = ["key", "value"],
    };

    static readonly string[] UpdatesCols = ["name", "hash", "state", "applied_utc", "speed_ms"];

    // The servers' cache of the SQL files they have already hashed; a database has it only once a server that keeps one has started.
    static readonly string[] UpdatesVerifiedCols = ["name", "path", "size", "mtime_ticks", "hash", "verified_utc"];

    static readonly Dictionary<string, Dictionary<string, int>> Keys = new(StringComparer.Ordinal)
    {
        ["accounts"] = new(StringComparer.Ordinal) { ["id"] = 1 },
        ["account_characters"] = new(StringComparer.Ordinal) { ["id"] = 1 },
        ["characters"] = new(StringComparer.Ordinal) { ["name"] = 1 },
        ["stashes"] = new(StringComparer.Ordinal) { ["account"] = 1 },
        ["stash_tabs"] = new(StringComparer.Ordinal) { ["account"] = 1, ["tab"] = 2 },
        ["meta"] = new(StringComparer.Ordinal) { ["key"] = 1 },
        ["account_friends"] = new(StringComparer.Ordinal) { ["owner"] = 1, ["friend"] = 2 },
        ["updates"] = new(StringComparer.Ordinal) { ["name"] = 1 },
        ["updates_verified"] = new(StringComparer.Ordinal) { ["name"] = 1 },
    };

    static readonly HashSet<string> IntegerCols = new(StringComparer.Ordinal) { "tab", "speed_ms", "size", "mtime_ticks", "verified_utc" };

    static readonly string[] RelationalAccountCharacters =
    [
        "id", "account_id", "name", "class", "level", "league", "area_id", "created_utc", "last_played_utc",
        "last_town", "portrait", "portrait_frame", "hardcore_death_league", "hardcore_death_utc", "hardcore_death_permanent",
    ];

    static readonly string[] RelationalCharacterChildren =
    [
        "character_ascendancies", "character_cosmetics", "character_hideout_placements", "character_inventories",
        "character_masteries", "character_module_data", "character_monster_statues", "character_skill_bar",
        "character_skill_cosmetics", "character_tattoo_keystones", "character_tattoos", "character_tutorials",
    ];

    static readonly string[] RelationalStashChildren = ["stash_tab_headers", "stash_module_data"];

    static readonly (string Table, string FkCol)[] RelationalItemChildren =
    [
        ("item_mods", "item"),
        ("item_skin_transfers", "target"),
    ];

    static readonly string[] RelationalAccountLeagueTables =
    [
        "village_towns", "village_resources", "village_farm_plots", "village_workers", "village_recruits",
        "village_ships", "village_port_quotas", "village_map_devices", "village_reward_items", "village_disenchant_queue",
    ];

    static readonly HashSet<string> RelationalBrowseAccountCharacters = new(StringComparer.Ordinal)
    {
        "id", "account_id", "name", "class", "level", "league", "created_utc", "last_played_utc",
    };

    static readonly HashSet<string> RelationalBrowseCharacterSaves = new(StringComparer.Ordinal)
    {
        "id", "name", "deleted_utc",
    };

    static readonly string[] RelationalLegacyTables = ["characters", "deleted_characters", "stashes", "stash_tabs"];

    static readonly Dictionary<string, (string[] RequiredCols, Dictionary<string, int> PkMap)> RelationalRequired = new(StringComparer.Ordinal)
    {
        ["account_characters"] = (RelationalAccountCharacters, new(StringComparer.Ordinal) { ["id"] = 1 }),
        ["character_saves"] = (["id", "name", "deleted_utc", "vitals_character", "vitals_session", "vitals_retired"], new(StringComparer.Ordinal) { ["id"] = 1 }),
        ["character_ascendancies"] = (["save", "family", "ascendancy"], new(StringComparer.Ordinal) { ["save"] = 1 }),
        ["stash_saves"] = (["id", "account"], new(StringComparer.Ordinal) { ["id"] = 1 }),
        ["stash_tab_headers"] = (["stash", "tab"], new(StringComparer.Ordinal) { ["stash"] = 1, ["tab"] = 2 }),
        ["items"] = (["id", "character", "stash", "parent"], new(StringComparer.Ordinal) { ["id"] = 1 }),
        ["item_mods"] = (["item", "ord"], new(StringComparer.Ordinal) { ["item"] = 1, ["ord"] = 2 }),
    };

    static readonly HashSet<string> RelationalKnownMain = BuildRelationalKnownMain();

    static readonly HashSet<string> AccountFields = new(StringComparer.Ordinal)
    {
        "Id", "Name", "PasswordHash", "PasswordSalt", "CreatedUtc", "ClientDigestHash", "ScionUnlocked",
    };

    static readonly HashSet<string> CharacterFields = new(StringComparer.Ordinal)
    {
        "Id", "AccountId", "Name", "Class", "Level", "League", "AreaId", "CreatedUtc",
        "LastPlayedUtc", "LastTown", "Portrait", "HardcoreDeath", "PortraitFrame",
    };

    static readonly string[] Classes = ["Scion", "Marauder", "Ranger", "Witch", "Duelist", "Templar", "Shadow"];

    static readonly JsonSerializerOptions CompactAsciiJson = new()
    {
        WriteIndented = false,
        Encoder = JavaScriptEncoder.Default,
    };

    static HashSet<string> BuildRelationalKnownMain()
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        set.UnionWith(RelationalRequired.Keys);
        set.UnionWith(RelationalCharacterChildren);
        set.UnionWith(RelationalStashChildren);
        foreach (var (t, _) in RelationalItemChildren) set.Add(t);
        set.UnionWith(RelationalAccountLeagueTables);
        set.UnionWith(["account_characters_json", "account_friends", "characters", "deleted_characters", "stashes", "stash_tabs", "meta", "updates", "updates_verified"]);
        return set;
    }

    sealed record ColumnInfo(int Cid, string Name, string Type, int NotNull, object? DefaultValue, int Pk);
    sealed record ForeignKeyInfo(int Id, int Seq, string Table, string From, string? To);
    sealed record ChildTableSpec(string Table, string FkCol, string? SurrogatePk);
    sealed record AccountLeagueSpec(string Table, string? SurrogatePk);
    sealed record RelationalLayout(
        List<ChildTableSpec> CharChildren,
        List<ChildTableSpec> StashChildren,
        List<ChildTableSpec> ItemChildren,
        List<AccountLeagueSpec> AccountLeague,
        HashSet<string> Unknown);

    sealed class LoadedCharacter
    {
        public required string Id { get; init; }
        public required string AccountId { get; init; }
        public required string Name { get; init; }
        public required string CreatedUtc { get; init; }
        public string? RawCharacterJson { get; init; }
        public Dictionary<string, object?> Row { get; init; } = new(StringComparer.Ordinal);
        public required JsonObject Data { get; init; }
        public long? SaveId { get; set; }
        public Dictionary<string, object?>? SaveRow { get; set; }
        public string? RawSaveJson { get; set; }
        public JsonObject Progress { get; set; } = new();
        public long ItemCount { get; set; }
    }

    sealed class LoadedAccount
    {
        public required string Id { get; init; }
        public required string Name { get; init; }
        public required string RawAccountJson { get; init; }
        public required JsonObject Data { get; init; }
        public List<LoadedCharacter> Characters { get; } = [];
        public List<Dictionary<string, object?>> Stashes { get; } = [];
        public List<Dictionary<string, object?>> Tabs { get; } = [];
        public Dictionary<string, List<Dictionary<string, object?>>> Village { get; } = new(StringComparer.Ordinal);
        public string Revision { get; set; } = "";
    }

    /// <summary>Executes an account listing or mutation request against <paramref name="databasePath"/> (and optional split <paramref name="authPath"/>).</summary>
    public static AccountInventory Run(string databasePath, string root, AccountDataRequest request, string? authPath = null)
    {
        string path = AssertPhysical(databasePath);
        string? auth = string.IsNullOrEmpty(authPath) ? null : AssertPhysical(authPath);
        string action = request.Action ?? "";

        bool mainExists = File.Exists(path) || Directory.Exists(path);
        bool authExists = auth is not null && (File.Exists(auth) || Directory.Exists(auth));
        if (!mainExists && !authExists)
        {
            Require(action == "List", "No save database exists. Create an account through LocalExile first.");
            return new AccountInventory(
                Exists: false,
                Writable: false,
                Notice: "No save database exists yet. Create your first account to initialize LocalExile.",
                Accounts: [],
                CanRegister: true);
        }

        Require(File.Exists(path) && (auth is null || File.Exists(auth)), "The selected save database is not a file.");

        bool write = action != "List";
        using var db = OpenSaves(path, auth, write);
        Execute(db, "PRAGMA foreign_keys=ON");
        Execute(db, write ? "BEGIN IMMEDIATE" : "BEGIN");
        try
        {
            var (accounts, writable) = Snapshot(db);
            if (write)
            {
                Require(writable, "Account changes are disabled for this unfamiliar storage layout or pending account import.");
                Require(string.Equals(Scalar(db, "PRAGMA quick_check")?.ToString(), "ok", StringComparison.Ordinal), "The database integrity check failed.");
                ApplyChange(db, accounts, request, root);
                Require(string.Equals(Scalar(db, "PRAGMA quick_check")?.ToString(), "ok", StringComparison.Ordinal), "The changed database failed its integrity check.");
                (accounts, writable) = Snapshot(db);
            }
            bool canRegister = CanRegisterAccounts(db, accounts, writable);
            var result = BuildCatalog(accounts, writable, root, canRegister);
            Execute(db, "COMMIT");
            return result;
        }
        catch
        {
            try { Execute(db, "ROLLBACK"); } catch (SqliteException) { }
            throw;
        }
    }

    static void Require(bool condition, string message)
    {
        if (!condition) throw new AccountStoreException(message);
    }

    // Match SQLite's built-in NOCASE, which folds ASCII rather than Unicode.
    static string Fold(string value)
    {
        return string.Create(value.Length, value, static (span, src) =>
        {
            for (int i = 0; i < src.Length; i++)
            {
                char c = src[i];
                span[i] = c is >= 'A' and <= 'Z' ? (char)(c + 32) : c;
            }
        });
    }

    internal static string AssertPhysical(string path)
    {
        string full = Path.GetFullPath(path);
        string? current = full;
        while (!string.IsNullOrEmpty(current))
        {
            if (File.Exists(current) || Directory.Exists(current))
            {
                var attrs = File.GetAttributes(current);
                bool reparse = (attrs & FileAttributes.ReparsePoint) != 0;
                bool linkTarget = false;
                try
                {
                    FileSystemInfo info = Directory.Exists(current) ? new DirectoryInfo(current) : new FileInfo(current);
                    linkTarget = info.LinkTarget is not null;
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                Require(!reparse && !linkTarget, "Redirected database/data paths are not supported.");
            }
            string? parent = Path.GetDirectoryName(current);
            if (parent == current) break;
            current = parent;
        }
        return full;
    }

    static JsonObject ParseRecord(string? raw)
    {
        Require(raw is not null && raw.Length <= 16 * 1024 * 1024, "An account or save record is too large.");
        JsonNode? node;
        try { node = JsonNode.Parse(raw!); }
        catch (JsonException) { throw new AccountStoreException("An account or save record is unreadable."); }
        Require(node is JsonObject, "An account or save record is not an object.");
        return (JsonObject)node!;
    }

    static string RequireIdentity(string? value)
    {
        Require(value is not null && Guid.TryParseExact(value, "D", out var g) && string.Equals(g.ToString("D"), value, StringComparison.Ordinal),
            "An account identity is not canonical.");
        return value!;
    }

    static string RequireTargetName(string? value, int maximum = 32)
    {
        Require(value is not null && Regex.IsMatch(value, @"\A[A-Za-z0-9_-]{3," + maximum.ToString(CultureInfo.InvariantCulture) + @"}\z", RegexOptions.CultureInvariant),
            "Use 3-" + maximum.ToString(CultureInfo.InvariantCulture) + " letters, digits, underscores or hyphens for the new name.");
        return value!;
    }

    static string StashTarget(string key, string oldName, string newName)
    {
        string guild = Fold(key).StartsWith("guild:", StringComparison.Ordinal) ? "guild:" : "";
        string plain = key[guild.Length..];
        return guild + newName + plain[oldName.Length..];
    }

    static string Ident(string name) => "\"" + name.Replace("\"", "\"\"") + "\"";

    static SqliteConnection OpenSaves(string path, string? authPath, bool write)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = SqliteSaveBackup.FileUri(path, write),
            Pooling = false,
            DefaultTimeout = 2,
        }.ToString());
        db.Open();
        try
        {
            if (authPath is not null)
            {
                using var attach = db.CreateCommand();
                attach.CommandText = "ATTACH DATABASE $uri AS auth";
                attach.Parameters.AddWithValue("$uri", SqliteSaveBackup.FileUri(authPath, write));
                attach.ExecuteNonQuery();
            }
            return db;
        }
        catch
        {
            db.Dispose();
            throw;
        }
    }

    static bool IsSplit(SqliteConnection db)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "PRAGMA database_list";
        using var r = cmd.ExecuteReader();
        while (r.Read())
            if (string.Equals(r.GetString(1), "auth", StringComparison.Ordinal)) return true;
        return false;
    }

    static List<ColumnInfo> TableColumns(SqliteConnection db, string schema, string table, bool generated = false)
    {
        var list = new List<ColumnInfo>();
        using var cmd = db.CreateCommand();
        cmd.CommandText = $"PRAGMA {Ident(schema)}.{(generated ? "table_xinfo" : "table_info")}({Ident(table)})";
        using var r = cmd.ExecuteReader();
        while (r.Read())
            list.Add(new(r.GetInt32(0), r.GetString(1), r.GetString(2), r.GetInt32(3), r.IsDBNull(4) ? null : r.GetValue(4), r.GetInt32(5)));
        return list;
    }

    static HashSet<string> TableNames(SqliteConnection db, string schema, bool excludeSqliteInternal = true)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        using var cmd = db.CreateCommand();
        cmd.CommandText = excludeSqliteInternal
            ? $"SELECT name FROM {Ident(schema)}.sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%'"
            : $"SELECT name FROM {Ident(schema)}.sqlite_master WHERE type='table'";
        using var r = cmd.ExecuteReader();
        while (r.Read()) set.Add(r.GetString(0));
        return set;
    }

    static bool HasTriggersOrViews(SqliteConnection db, string schema) =>
        Scalar(db, $"SELECT 1 FROM {Ident(schema)}.sqlite_master WHERE type IN ('trigger','view') LIMIT 1") is not null;

    static bool IsRelational(SqliteConnection db)
    {
        var tables = TableNames(db, "main", excludeSqliteInternal: false);
        if (!tables.Contains("character_saves") || !tables.Contains("account_characters"))
            return false;
        var cols = TableColumns(db, "main", "account_characters").Select(c => c.Name).ToHashSet(StringComparer.Ordinal);
        return !cols.Contains("character") && cols.Contains("league");
    }

    static bool UniqueIndexesCover(SqliteConnection db, string table, string requiredCol, string? surrogatePk)
    {
        var uniqueIndexes = new List<string>();
        using (var cmd = db.CreateCommand())
        {
            cmd.CommandText = $"PRAGMA main.index_list({Ident(table)})";
            using var r = cmd.ExecuteReader();
            while (r.Read())
                if (r.GetInt32(2) == 1) uniqueIndexes.Add(r.GetString(1));
        }
        foreach (string idxName in uniqueIndexes)
        {
            var idxCols = new List<string?>();
            using (var cmd = db.CreateCommand())
            {
                cmd.CommandText = $"PRAGMA main.index_info({Ident(idxName)})";
                using var r = cmd.ExecuteReader();
                while (r.Read()) idxCols.Add(r.IsDBNull(2) ? null : r.GetString(2));
            }
            if (idxCols.Count == 0 || idxCols.Any(c => c is null)) return false;
            var colSet = idxCols.OfType<string>().ToHashSet(StringComparer.Ordinal);
            if (surrogatePk is not null && colSet.Count == 1 && colSet.Contains(surrogatePk)) continue;
            if (!colSet.Contains(requiredCol)) return false;
        }
        return true;
    }

    static bool IsWithoutRowId(SqliteConnection db, string table)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT sql FROM main.sqlite_master WHERE type='table' AND name=$t";
        cmd.Parameters.AddWithValue("$t", table);
        return cmd.ExecuteScalar() is string sql && sql.Contains("WITHOUT ROWID", StringComparison.OrdinalIgnoreCase);
    }

    static RelationalLayout DiscoverRelationalTables(SqliteConnection db, HashSet<string> mainTables, bool isSplit)
    {
        var fksByTable = new Dictionary<string, List<ForeignKeyInfo>>(StringComparer.Ordinal);
        foreach (string t in mainTables)
        {
            var fks = new List<ForeignKeyInfo>();
            using var cmd = db.CreateCommand();
            cmd.CommandText = $"PRAGMA main.foreign_key_list({Ident(t)})";
            using var r = cmd.ExecuteReader();
            while (r.Read())
                fks.Add(new(r.GetInt32(0), r.GetInt32(1), r.GetString(2), r.GetString(3), r.IsDBNull(4) ? null : r.GetString(4)));
            fksByTable[t] = fks;
        }
        var referencedTargets = fksByTable.Values.SelectMany(list => list).Select(fk => fk.Table).ToHashSet(StringComparer.Ordinal);
        var charChildren = new List<ChildTableSpec>();
        var stashChildren = new List<ChildTableSpec>();
        var itemChildren = new List<ChildTableSpec>();
        var accountLeague = new List<AccountLeagueSpec>();
        var unknown = new HashSet<string>(StringComparer.Ordinal);

        foreach (string t in RelationalCharacterChildren)
        {
            if (!mainTables.Contains(t)) continue;
            var cols = TableColumns(db, "main", t).Select(c => c.Name).ToHashSet(StringComparer.Ordinal);
            if (cols.Contains("save") && fksByTable[t].All(fk => fk.Table == "character_saves"))
                charChildren.Add(new(t, "save", null));
            else unknown.Add(t);
        }
        foreach (string t in RelationalStashChildren)
        {
            if (!mainTables.Contains(t)) continue;
            var cols = TableColumns(db, "main", t).Select(c => c.Name).ToHashSet(StringComparer.Ordinal);
            if (cols.Contains("stash") && fksByTable[t].All(fk => fk.Table == "stash_saves"))
                stashChildren.Add(new(t, "stash", null));
            else unknown.Add(t);
        }
        foreach (var (t, fkCol) in RelationalItemChildren)
        {
            if (!mainTables.Contains(t)) continue;
            var cols = TableColumns(db, "main", t).Select(c => c.Name).ToHashSet(StringComparer.Ordinal);
            if (cols.Contains(fkCol) && fksByTable[t].All(fk => fk.Table == "items"))
                itemChildren.Add(new(t, fkCol, null));
            else unknown.Add(t);
        }
        foreach (string t in RelationalAccountLeagueTables)
        {
            if (!mainTables.Contains(t)) continue;
            var info = TableColumns(db, "main", t);
            var colTypes = info.ToDictionary(c => c.Name, c => c.Type.ToUpperInvariant(), StringComparer.Ordinal);
            var pkCols = info.Where(c => c.Pk > 0).ToList();
            if (!colTypes.TryGetValue("account", out string? acctType) || acctType != "TEXT"
                || !colTypes.TryGetValue("league", out string? leagueType) || leagueType != "TEXT"
                || fksByTable[t].Count > 0 || referencedTargets.Contains(t))
            {
                unknown.Add(t);
                continue;
            }
            string? surrogatePk;
            if (pkCols.Any(c => c.Name == "account"))
                surrogatePk = null;
            else if (pkCols.Count == 1 && pkCols[0].Type.Equals("INTEGER", StringComparison.OrdinalIgnoreCase) && !IsWithoutRowId(db, t))
                surrogatePk = pkCols[0].Name;
            else
            {
                unknown.Add(t);
                continue;
            }
            if (UniqueIndexesCover(db, t, "account", surrogatePk))
                accountLeague.Add(new(t, surrogatePk));
            else unknown.Add(t);
        }

        var knownMain = new HashSet<string>(RelationalKnownMain, StringComparer.Ordinal);
        if (!isSplit) knownMain.Add("accounts");
        foreach (string t in mainTables.Except(knownMain).Order(StringComparer.Ordinal))
        {
            var fks = fksByTable[t];
            if (fks.Count != 1 || referencedTargets.Contains(t)) { unknown.Add(t); continue; }
            var fk = fks[0];
            if (fk.Table is not ("character_saves" or "stash_saves" or "items") || fk.To is not (null or "id"))
            {
                unknown.Add(t);
                continue;
            }
            var info = TableColumns(db, "main", t);
            var pkCols = info.Where(c => c.Pk > 0).ToList();
            string? surrogatePk;
            if (pkCols.Any(c => c.Name == fk.From))
                surrogatePk = null;
            else if (pkCols.Count == 1 && pkCols[0].Type.Equals("INTEGER", StringComparison.OrdinalIgnoreCase) && !IsWithoutRowId(db, t))
                surrogatePk = pkCols[0].Name;
            else { unknown.Add(t); continue; }

            if (!UniqueIndexesCover(db, t, fk.From, surrogatePk)) { unknown.Add(t); continue; }
            var spec = new ChildTableSpec(t, fk.From, surrogatePk);
            if (fk.Table == "character_saves") charChildren.Add(spec);
            else if (fk.Table == "stash_saves") stashChildren.Add(spec);
            else itemChildren.Add(spec);
        }

        return new(charChildren, stashChildren, itemChildren, accountLeague, unknown);
    }

    /// <summary>The table has exactly these columns, generated ones included, in this order, with the types and key the servers
    /// give them, and refers to no other table.</summary>
    static bool KnownShape(SqliteConnection db, string schema, string table, string[] columns)
    {
        var info = TableColumns(db, schema, table, generated: true);
        return info.Select(c => c.Name).SequenceEqual(columns, StringComparer.Ordinal)
            && info.All(c => c.Type.Equals(IntegerCols.Contains(c.Name) ? "INTEGER" : "TEXT", StringComparison.OrdinalIgnoreCase)
                && c.Pk == Keys[table].GetValueOrDefault(c.Name, 0))
            && Scalar(db, $"PRAGMA {Ident(schema)}.foreign_key_list({Ident(table)})") is null;
    }

    static bool InspectAuthSchema(SqliteConnection db)
    {
        bool isSplit = IsSplit(db);
        string authSchema = isSplit ? "auth" : "main";
        var authTables = TableNames(db, authSchema);
        Require(authTables.Contains("accounts"),
            "This database has no supported account tables. Use Create account to initialize LocalExile's account store.");
        if (isSplit)
        {
            var mainTables = TableNames(db, "main");
            Require(!mainTables.Contains("accounts"), "The account storage layout is not supported.");
        }
        var acctCols = TableColumns(db, authSchema, "accounts").Select(c => c.Name).ToArray();
        Require(Schema["accounts"].All(c => acctCols.Contains(c, StringComparer.Ordinal)), "The account storage layout is not supported.");
        bool compatible = KnownShape(db, authSchema, "accounts", Schema["accounts"]);
        if (isSplit)
        {
            compatible &= authTables.All(t => t is "accounts" or "updates" or "updates_verified")
                && authTables.Contains("updates") && KnownShape(db, "auth", "updates", UpdatesCols)
                && (!authTables.Contains("updates_verified") || KnownShape(db, "auth", "updates_verified", UpdatesVerifiedCols));
        }
        compatible &= !HasTriggersOrViews(db, authSchema);
        return compatible;
    }

    static bool CanRegisterAccounts(SqliteConnection db, List<LoadedAccount> accounts, bool writable)
    {
        if (writable) return true;
        if (!InspectAuthSchema(db)) return false;
        if (accounts.Count == 0) return true;
        var mainTables = TableNames(db, "main");
        return mainTables.Contains("meta") && Scalar(db, "SELECT 1 FROM main.meta WHERE key='accounts_imported'") is not null;
    }

    static bool InspectSchema(SqliteConnection db, bool checkImport = true)
    {
        bool isSplit = IsSplit(db);
        string[] schemas = isSplit ? ["main", "auth"] : ["main"];
        var tables = schemas.ToDictionary(s => s, s => TableNames(db, s), StringComparer.Ordinal);
        var allTables = tables.Values.SelectMany(x => x).ToHashSet(StringComparer.Ordinal);

        if (IsRelational(db))
        {
            Require(allTables.IsSupersetOf(["accounts", "account_characters", "character_saves"]),
                "This database has no supported account tables. Use Create account to initialize LocalExile's account store.");
            bool compatible = InspectAuthSchema(db);
            var relLayout = DiscoverRelationalTables(db, tables["main"], isSplit);
            compatible &= relLayout.Unknown.Count == 0;
            compatible &= !tables["main"].Contains("updates_verified") || KnownShape(db, "main", "updates_verified", UpdatesVerifiedCols);
            foreach (var (table, (requiredCols, pkMap)) in RelationalRequired)
            {
                if (!tables["main"].Contains(table))
                {
                    Require(table is not ("account_characters" or "character_saves"), "The account storage layout is not supported.");
                    compatible = false;
                    continue;
                }
                var info = TableColumns(db, "main", table);
                var cols = info.Select(c => c.Name).ToHashSet(StringComparer.Ordinal);
                if (table == "account_characters")
                    Require(cols.IsSupersetOf(RelationalBrowseAccountCharacters), "The account storage layout is not supported.");
                else if (table == "character_saves")
                    Require(cols.IsSupersetOf(RelationalBrowseCharacterSaves), "The account storage layout is not supported.");
                compatible &= cols.IsSupersetOf(requiredCols);
                compatible &= info.All(c => (!pkMap.ContainsKey(c.Name) && c.Pk == 0) || c.Pk == pkMap.GetValueOrDefault(c.Name, 0));
            }
            foreach (string s in schemas) compatible &= !HasTriggersOrViews(db, s);
            if (checkImport)
            {
                var metaKeys = new HashSet<string>(StringComparer.Ordinal);
                if (tables["main"].Contains("meta"))
                {
                    using var cmd = db.CreateCommand();
                    cmd.CommandText = "SELECT key FROM main.meta";
                    using var r = cmd.ExecuteReader();
                    while (r.Read()) metaKeys.Add(r.GetString(0));
                }
                bool hasLegacyRows = RelationalLegacyTables.Any(t =>
                    tables["main"].Contains(t) && Scalar(db, $"SELECT 1 FROM main.{Ident(t)} LIMIT 1") is not null);
                compatible &= metaKeys.Contains("accounts_imported") && (metaKeys.Contains("relational_saves") || !hasLegacyRows);
            }
            return compatible;
        }

        var expectedLayout = isSplit
            ? new Dictionary<string, Dictionary<string, string[]>>(StringComparer.Ordinal)
            {
                ["main"] = new Dictionary<string, string[]>(Schema.Where(kv => kv.Key != "accounts"), StringComparer.Ordinal)
                {
                    ["account_friends"] = ["owner", "friend"],
                    ["updates"] = UpdatesCols,
                },
                ["auth"] = new Dictionary<string, string[]>(StringComparer.Ordinal)
                {
                    ["accounts"] = Schema["accounts"],
                    ["updates"] = UpdatesCols,
                },
            }
            : new Dictionary<string, Dictionary<string, string[]>>(StringComparer.Ordinal)
            {
                ["main"] = Schema,
            };

        Require(allTables.IsSupersetOf(["accounts", "account_characters", "characters"]),
            "This database has no supported account tables. Use Create account to initialize LocalExile's account store.");
        Require(!expectedLayout.ContainsKey("auth") || (tables["auth"].Contains("accounts") && !tables["main"].Contains("accounts")),
            "The account storage layout is not supported.");

        // Checked on its own: where a server has made it, only from the database split on.
        bool ok = schemas.All(s => !(isSplit && tables[s].Remove("updates_verified")) || KnownShape(db, s, "updates_verified", UpdatesVerifiedCols));
        ok &= expectedLayout.All(kv => tables[kv.Key].SetEquals(kv.Value.Keys));
        foreach (var (schemaName, expectedTables) in expectedLayout)
        {
            foreach (var (table, expectedCols) in expectedTables)
            {
                if (!tables[schemaName].Contains(table)) { ok = false; continue; }
                var info = TableColumns(db, schemaName, table);
                var cols = info.Select(c => c.Name).ToArray();
                if (table is "accounts" or "account_characters" or "characters")
                    Require(expectedCols.All(c => cols.Contains(c, StringComparer.Ordinal)), "The account storage layout is not supported.");
                ok &= cols.SequenceEqual(expectedCols, StringComparer.Ordinal);
                var tableKeys = Keys.GetValueOrDefault(table);
                ok &= info.All(c => c.Type.Equals(IntegerCols.Contains(c.Name) ? "INTEGER" : "TEXT", StringComparison.OrdinalIgnoreCase)
                    && c.Pk == (tableKeys?.GetValueOrDefault(c.Name, 0) ?? 0));
            }
            ok &= !HasTriggersOrViews(db, schemaName);
        }
        bool imported = tables["main"].Contains("meta") && Scalar(db, "SELECT 1 FROM main.meta WHERE key='accounts_imported'") is not null;
        if (checkImport) ok &= imported;
        return ok;
    }

    static (List<LoadedAccount> Accounts, bool Writable) Snapshot(SqliteConnection db)
    {
        bool writable = InspectSchema(db);
        var accounts = new List<LoadedAccount>();
        using (var cmd = db.CreateCommand())
        {
            cmd.CommandText = "SELECT id,name,account FROM accounts ORDER BY name COLLATE NOCASE,id LIMIT 2001";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                string id = r.GetString(0);
                string name = r.GetString(1);
                string raw = r.GetString(2);
                var data = ParseRecord(raw);
                accounts.Add(new LoadedAccount { Id = id, Name = name, RawAccountJson = raw, Data = data });
            }
        }
        Require(accounts.Count <= 2000, "Too many accounts for this version of the account manager.");
        var owners = new Dictionary<string, LoadedAccount>(StringComparer.Ordinal);
        var byName = new Dictionary<string, LoadedAccount>(StringComparer.Ordinal);
        foreach (var a in accounts)
        {
            RequireIdentity(a.Id);
            Require(owners.TryAdd(a.Id, a) && byName.TryAdd(Fold(a.Name), a), "Account identities or names are not unique.");
            Require(string.Equals(a.Data["Id"]?.GetValue<string>(), a.Id, StringComparison.Ordinal)
                && string.Equals(a.Data["Name"]?.GetValue<string>(), a.Name, StringComparison.Ordinal),
                "Account identity columns and JSON disagree.");
            writable &= a.Data.All(kv => AccountFields.Contains(kv.Key));
        }
        if (IsRelational(db))
            return SnapshotRelational(db, accounts, owners, byName, writable);

        var chars = ReadRows(db, "SELECT id,account_id,name,created_utc,character FROM account_characters ORDER BY created_utc,id LIMIT 48001");
        Require(chars.Count <= 48000, "Too many characters for this version of the account manager.");
        foreach (var row in chars)
        {
            string id = RequireIdentity(row["id"]?.ToString());
            string accountId = row["account_id"]?.ToString() ?? "";
            Require(owners.TryGetValue(accountId, out var owner), "A character points to an account that is missing.");
            string charName = row["name"]?.ToString() ?? "";
            string createdUtc = row["created_utc"]?.ToString() ?? "";
            string rawChar = row["character"]?.ToString() ?? "";
            var data = ParseRecord(rawChar);
            Require(string.Equals(data["Id"]?.GetValue<string>(), id, StringComparison.Ordinal)
                && string.Equals(data["AccountId"]?.GetValue<string>(), accountId, StringComparison.Ordinal)
                && string.Equals(data["Name"]?.GetValue<string>(), charName, StringComparison.Ordinal),
                "Character identity columns and JSON disagree.");
            writable &= data.All(kv => CharacterFields.Contains(kv.Key));
            string? saveJson = Scalar(db, "SELECT save FROM characters WHERE name=$n", ("$n", charName)) as string;
            var progress = saveJson is not null ? ParseRecord(saveJson) : new JsonObject();
            owner!.Characters.Add(new LoadedCharacter
            {
                Id = id,
                AccountId = accountId,
                Name = charName,
                CreatedUtc = createdUtc,
                RawCharacterJson = rawChar,
                Row = row,
                Data = data,
                RawSaveJson = saveJson,
                Progress = progress,
            });
        }

        var mainTables = TableNames(db, "main", excludeSqliteInternal: false);
        foreach (var (table, isTabs) in new[] { ("stashes", false), ("stash_tabs", true) })
        {
            if (!mainTables.Contains(table)) continue;
            string sql = $"SELECT * FROM {Ident(table)} ORDER BY account" + (isTabs ? ",tab" : "");
            foreach (var row in ReadRows(db, sql))
            {
                string key = row["account"]?.ToString() ?? "";
                var match = MatchStashOwner(key, byName);
                if (match is null) continue;
                if (!isTabs)
                {
                    ParseRecord(row["save"]?.ToString());
                    match.Stashes.Add(row);
                }
                else
                {
                    string? items = row["items"] as string;
                    Require(items is not null && items.Length <= 16 * 1024 * 1024, "A stash tab is unreadable.");
                    JsonNode? parsed;
                    try { parsed = JsonNode.Parse(items!); }
                    catch (JsonException) { throw new AccountStoreException("A stash tab is unreadable."); }
                    Require(parsed is JsonArray, "A stash tab is unreadable.");
                    match.Tabs.Add(row);
                }
            }
        }

        foreach (var a in accounts)
        {
            var rev = new JsonObject
            {
                ["account"] = a.RawAccountJson,
                ["characters"] = new JsonArray(a.Characters.Select(ch => (JsonNode)new JsonObject
                {
                    ["account_id"] = ch.AccountId,
                    ["character"] = ch.RawCharacterJson,
                    ["created_utc"] = ch.CreatedUtc,
                    ["id"] = ch.Id,
                    ["name"] = ch.Name,
                    ["save"] = ch.RawSaveJson,
                }).ToArray()),
                ["stashes"] = new JsonArray(a.Stashes.Select(RowToSortedJson).ToArray()),
                ["tabs"] = new JsonArray(a.Tabs.Select(RowToSortedJson).ToArray()),
            };
            a.Revision = HashJson(rev);
        }
        return (accounts, writable);
    }

    static (List<LoadedAccount> Accounts, bool Writable) SnapshotRelational(
        SqliteConnection db,
        List<LoadedAccount> accounts,
        Dictionary<string, LoadedAccount> owners,
        Dictionary<string, LoadedAccount> byName,
        bool writable)
    {
        var tables = TableNames(db, "main");
        var layout = DiscoverRelationalTables(db, tables, IsSplit(db));
        var chars = ReadRows(db, "SELECT * FROM account_characters ORDER BY created_utc,id LIMIT 48001");
        Require(chars.Count <= 48000, "Too many characters for this version of the account manager.");
        bool hasAsc = tables.Contains("character_ascendancies");
        bool hasItems = tables.Contains("items");

        foreach (var row in chars)
        {
            string id = RequireIdentity(row["id"]?.ToString());
            string accountId = row["account_id"]?.ToString() ?? "";
            Require(owners.TryGetValue(accountId, out var owner), "A character points to an account that is missing.");
            string charName = row["name"]?.ToString() ?? "";
            string createdUtc = row["created_utc"]?.ToString() ?? "";
            var data = new JsonObject
            {
                ["Id"] = id,
                ["AccountId"] = accountId,
                ["Name"] = charName,
                ["Class"] = ToJsonNode(row.GetValueOrDefault("class")),
                ["Level"] = ToJsonNode(row.GetValueOrDefault("level")),
                ["League"] = ToJsonNode(row.GetValueOrDefault("league")),
                ["AreaId"] = row.GetValueOrDefault("area_id")?.ToString() ?? "",
                ["CreatedUtc"] = createdUtc,
                ["LastPlayedUtc"] = row.GetValueOrDefault("last_played_utc")?.ToString() ?? "",
                ["LastTown"] = ToJsonNode(row.GetValueOrDefault("last_town")),
                ["Portrait"] = ToJsonNode(row.GetValueOrDefault("portrait") ?? 0L),
                ["PortraitFrame"] = ToJsonNode(row.GetValueOrDefault("portrait_frame") ?? 0L),
            };

            var saveRows = ReadRows(db, "SELECT * FROM character_saves WHERE name=$n COLLATE NOCASE AND deleted_utc IS NULL", ("$n", charName));
            var saveRow = saveRows.Count > 0 ? saveRows[0] : null;
            long? saveId = saveRow is not null ? Convert.ToInt64(saveRow["id"], CultureInfo.InvariantCulture) : null;

            var progress = new JsonObject();
            if (hasAsc && saveId is { } sid)
            {
                var ascRows = ReadRows(db, "SELECT family, ascendancy FROM character_ascendancies WHERE save=$s", ("$s", sid));
                if (ascRows.Count > 0 && ascRows[0]["ascendancy"] is string ascId && ascId.Length > 0)
                {
                    progress["MainAscendancy"] = new JsonObject
                    {
                        ["Selection"] = new JsonObject
                        {
                            ["Family"] = ascRows[0]["family"]?.ToString() ?? "",
                            ["Id"] = ascId,
                        },
                    };
                }
            }

            long itemCount = hasItems && saveId is { } itemSid
                ? Convert.ToInt64(Scalar(db, "SELECT count(*) FROM items WHERE character=$s", ("$s", itemSid)) ?? 0L, CultureInfo.InvariantCulture)
                : 0L;

            owner!.Characters.Add(new LoadedCharacter
            {
                Id = id,
                AccountId = accountId,
                Name = charName,
                CreatedUtc = createdUtc,
                Row = row,
                Data = data,
                SaveId = saveId,
                SaveRow = saveRow,
                Progress = progress,
                ItemCount = itemCount,
            });
        }

        if (tables.Contains("stash_saves"))
        {
            bool hasHeaders = tables.Contains("stash_tab_headers");
            foreach (var row in ReadRows(db, "SELECT * FROM stash_saves ORDER BY account"))
            {
                string key = row["account"]?.ToString() ?? "";
                var match = MatchStashOwner(key, byName);
                if (match is null) continue;
                match.Stashes.Add(row);
                if (hasHeaders)
                {
                    long stashId = Convert.ToInt64(row["id"], CultureInfo.InvariantCulture);
                    match.Tabs.AddRange(ReadRows(db, "SELECT * FROM stash_tab_headers WHERE stash=$s ORDER BY tab", ("$s", stashId)));
                }
            }
        }

        foreach (var spec in layout.AccountLeague)
        {
            foreach (var row in ReadRows(db, $"SELECT * FROM {Ident(spec.Table)}"))
            {
                if (row.GetValueOrDefault("account") is not string acctName) continue;
                if (byName.TryGetValue(Fold(acctName), out var owner))
                {
                    if (!owner.Village.TryGetValue(spec.Table, out var list))
                        owner.Village[spec.Table] = list = [];
                    list.Add(row);
                }
            }
        }

        foreach (var a in accounts)
        {
            var villageObj = new JsonObject();
            foreach (string t in a.Village.Keys.Order(StringComparer.Ordinal))
            {
                var serialized = a.Village[t]
                    .Select(RowToSortedJson)
                    .OrderBy(n => n.ToJsonString(CompactAsciiJson), StringComparer.Ordinal)
                    .ToArray();
                villageObj[t] = new JsonArray(serialized);
            }
            var rev = new JsonObject
            {
                ["account"] = a.RawAccountJson,
                ["characters"] = new JsonArray(a.Characters.Select(ch => (JsonNode)new JsonObject
                {
                    ["items"] = ch.ItemCount,
                    ["progress"] = ch.Progress.DeepClone(),
                    ["row"] = RowToSortedJson(ch.Row),
                    ["save"] = ch.SaveRow is not null ? RowToSortedJson(ch.SaveRow) : null,
                }).ToArray()),
                ["stashes"] = new JsonArray(a.Stashes.Select(RowToSortedJson).ToArray()),
                ["tabs"] = new JsonArray(a.Tabs.Select(RowToSortedJson).ToArray()),
                ["village"] = villageObj,
            };
            a.Revision = HashJson(rev);
        }

        return (accounts, writable);
    }

    static LoadedAccount? MatchStashOwner(string key, Dictionary<string, LoadedAccount> byName)
    {
        string plain = Fold(key).StartsWith("guild:", StringComparison.Ordinal) ? key[6..] : key;
        var candidates = new HashSet<string>(StringComparer.Ordinal) { plain };
        if (plain.EndsWith(')'))
        {
            int idx = plain.IndexOf(" (", StringComparison.Ordinal);
            if (idx >= 0) candidates.Add(plain[..idx]);
        }
        var matches = candidates
            .Select(c => byName.GetValueOrDefault(Fold(c)))
            .Where(a => a is not null)
            .Distinct()
            .ToList();
        Require(matches.Count <= 1, "A stash key has ambiguous account ownership.");
        return matches.Count == 1 ? matches[0] : null;
    }

    static Dictionary<string, (string? Name, string? LeagueName)> LoadAscendancies(string root)
    {
        string jsonPath = AssertPhysical(Path.Combine(root, "data", "tables", "Ascendancy.json"));
        if (!File.Exists(jsonPath))
            return LoadClientAscendancies(root);

        Require(new FileInfo(jsonPath).Length <= 16 * 1024 * 1024, "Ascendancy table is too large.");
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(jsonPath, Encoding.UTF8));
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return [];
            var map = new Dictionary<string, (string? Name, string? LeagueName)>(StringComparer.Ordinal);
            foreach (var elem in doc.RootElement.EnumerateArray())
            {
                if (elem.ValueKind != JsonValueKind.Object) continue;
                if (!elem.TryGetProperty("Id", out var idProp) || idProp.ValueKind != JsonValueKind.String) continue;
                string id = idProp.GetString()!;
                string? name = elem.TryGetProperty("Name", out var np) && np.ValueKind == JsonValueKind.String ? np.GetString() : null;
                string? leagueName = elem.TryGetProperty("LeagueName", out var lp) && lp.ValueKind == JsonValueKind.String ? lp.GetString() : null;
                map[id] = (name, leagueName);
            }
            return map;
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    static Dictionary<string, (string? Name, string? LeagueName)> LoadClientAscendancies(string root)
    {
        string clientDb = AssertPhysical(Path.Combine(root, "data", "client.db"));
        if (!File.Exists(clientDb)) return [];
        try
        {
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = SqliteSaveBackup.FileUri(clientDb, write: false),
                Pooling = false,
                DefaultTimeout = 2,
            }.ToString());
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT Id, Name, LeagueName FROM Ascendancy";
            using var r = cmd.ExecuteReader();
            var map = new Dictionary<string, (string? Name, string? LeagueName)>(StringComparer.Ordinal);
            while (r.Read())
            {
                if (r.IsDBNull(0)) continue;
                string id = r.GetString(0);
                string? name = r.IsDBNull(1) ? null : r.GetString(1);
                string? leagueName = r.IsDBNull(2) ? null : r.GetString(2);
                map[id] = (name, leagueName);
            }
            return map;
        }
        catch (SqliteException) { return []; }
        catch (IOException) { return []; }
    }

    static AccountInventory BuildCatalog(List<LoadedAccount> accounts, bool writable, string root, bool canRegister)
    {
        var lookup = LoadAscendancies(root);
        var result = new List<PlayerAccount>(accounts.Count);
        foreach (var a in accounts)
        {
            var chars = new List<PlayerCharacter>(a.Characters.Count);
            foreach (var ch in a.Characters)
            {
                var data = ch.Data;
                string baseClass = "Unknown";
                if (data["Class"] is JsonValue cv)
                {
                    if (cv.TryGetValue<int>(out int idx) && idx >= 0 && idx < Classes.Length) baseClass = Classes[idx];
                    else if (cv.TryGetValue<long>(out long lidx) && lidx >= 0 && lidx < Classes.Length) baseClass = Classes[(int)lidx];
                    else baseClass = cv.ToString();
                }

                string asc = "";
                if (ch.Progress["MainAscendancy"] is JsonObject mainAsc
                    && mainAsc["Selection"] is JsonObject sel
                    && sel["Id"] is JsonValue idVal && idVal.TryGetValue<string>(out string? ascId) && ascId is not null)
                {
                    string? family = sel["Family"] is JsonValue fv && fv.TryGetValue<string>(out string? f) ? f : null;
                    if (lookup.TryGetValue(ascId, out var entry))
                    {
                        string? display = family == "Phrecia" ? entry.LeagueName : entry.Name;
                        asc = !string.IsNullOrEmpty(display) ? display : ascId;
                    }
                    else asc = ascId;
                }

                int level = 1;
                if (data["Level"] is JsonValue lv && lv.TryGetValue<int>(out int parsedLevel)) level = parsedLevel;
                else if (data["Level"] is JsonValue lv2 && lv2.TryGetValue<long>(out long parsedLong)) level = (int)parsedLong;

                string league = data["League"] is JsonValue lg && lg.TryGetValue<string>(out string? lgStr) ? lgStr ?? "" : "";
                string lastPlayed = data["LastPlayedUtc"] is JsonValue lp && lp.TryGetValue<string>(out string? lpStr) ? lpStr ?? "" : "";
                bool hasProgress = ch.SaveRow is not null || ch.RawSaveJson is not null;

                chars.Add(new PlayerCharacter(ch.Id, ch.Name, level, baseClass, asc, league, lastPlayed, hasProgress));
            }

            string createdUtc = a.Data["CreatedUtc"] is JsonValue cu && cu.TryGetValue<string>(out string? cuStr) ? cuStr ?? "" : "";
            int stashTabs = a.Tabs.Count(t =>
            {
                if (!t.TryGetValue("hidden", out object? h) || h is null or DBNull) return true;
                return Convert.ToInt64(h, CultureInfo.InvariantCulture) == 0;
            });

            result.Add(new PlayerAccount(a.Id, a.Name, createdUtc, a.Revision, [.. chars], stashTabs));
        }

        string notice = writable
            ? ""
            : "This storage layout can be browsed, but account changes are disabled because its schema or import state is unfamiliar.";
        return new AccountInventory(Exists: true, Writable: writable, Notice: notice, Accounts: [.. result], CanRegister: canRegister);
    }

    static (string PasswordSalt, string PasswordHash, string ClientDigestHash) ComputeCredentials(string? password)
    {
        Require(password is not null, "Password must contain 4-1024 characters.");
        // Reject unpaired UTF-16 surrogates, matching Python's utf-8 + utf-16le check.
        try { _ = new UTF8Encoding(false, throwOnInvalidBytes: true).GetBytes(password!); }
        catch (EncoderFallbackException) { throw new AccountStoreException("Password contains unsupported Unicode text."); }
        Require(password!.Length is >= 4 and <= 1024, "Password must contain 4-1024 characters.");

        byte[] salt = RandomNumberGenerator.GetBytes(16);
        static string Verifier(string text, byte[] saltBytes) =>
            Convert.ToBase64String(Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(text), saltBytes, 50_000, HashAlgorithmName.SHA256, 32));

        string clientDigestHex = Convert.ToHexString(SHA256.HashData(Encoding.Unicode.GetBytes(password)));
        return (Convert.ToBase64String(salt), Verifier(password, salt), Verifier(clientDigestHex, salt));
    }

    static void CheckCredentialsContract(string root)
    {
        // A release install has no src/ folder and ships LocalExile's verified PBKDF2-SHA256 + ClientDigestHash format.
        if (LocalExileReleases.IsInstall(root)) return;
        string path = AssertPhysical(Path.Combine(root, "src", "GameServer.Core", "Accounts", "AccountService.cs"));
        Require(File.Exists(path) && new FileInfo(path).Length < 128 * 1024, "Cannot verify this checkout's password format.");
        string text = File.ReadAllText(path, Encoding.UTF8);
        Require(Regex.IsMatch(text, @"Pbkdf2\(pw,\s*Convert\.FromBase64String\(salt\),\s*50_000,\s*HashAlgorithmName\.SHA256,\s*32\)")
            && text.Contains("SHA256.HashData(Encoding.Unicode.GetBytes(password))", StringComparison.Ordinal)
            && text.Contains("Hash(Convert.ToHexString(digest), salt)", StringComparison.Ordinal),
            "This checkout's password format is unfamiliar. No credentials were changed.");
    }

    static string Encode(JsonObject obj) => obj.ToJsonString(CompactAsciiJson);

    static void ApplyChange(SqliteConnection db, List<LoadedAccount> accounts, AccountDataRequest request, string root)
    {
        string action = request.Action ?? "";
        Require(action is "Rename" or "Password" or "Duplicate" or "Delete", "Unknown account action.");
        var account = accounts.FirstOrDefault(a => string.Equals(a.Id, request.AccountId, StringComparison.Ordinal));
        Require(account is not null, "The selected account no longer exists. Refresh the account list.");
        Require(string.Equals(request.ExpectedRevision, account!.Revision, StringComparison.Ordinal),
            "This account changed after you selected it. Refresh and review it again.");

        string oldName = account.Name;
        string now = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        string? newName = null;
        (string Salt, string Hash, string ClientDigest)? hashes = null;

        if (action is "Rename" or "Duplicate")
        {
            newName = RequireTargetName(request.Name);
            string excludeId = action == "Rename" ? account.Id : "";
            Require(Scalar(db, "SELECT 1 FROM accounts WHERE name=$n AND id<>$id", ("$n", newName), ("$id", excludeId)) is null,
                "The new account name is already in use.");
        }
        if (action is "Password" or "Duplicate")
        {
            CheckCredentialsContract(root);
            hashes = ComputeCredentials(request.Password);
        }

        if (action == "Password")
        {
            var updated = (JsonObject)account.Data.DeepClone();
            updated["PasswordSalt"] = hashes!.Value.Salt;
            updated["PasswordHash"] = hashes.Value.Hash;
            updated["ClientDigestHash"] = hashes.Value.ClientDigest;
            Execute(db, "UPDATE accounts SET account=$a WHERE id=$id", ("$a", Encode(updated)), ("$id", account.Id));
            return;
        }

        if (IsRelational(db))
        {
            ChangeRelational(db, account, action, request, oldName, now, newName, hashes);
            return;
        }

        if (action == "Delete")
        {
            Require(string.Equals(request.Name, oldName, StringComparison.Ordinal), "Enter the exact account name to confirm deletion.");
            foreach (var ch in account.Characters)
            {
                if (ch.RawSaveJson is not null)
                    Execute(db, "INSERT INTO deleted_characters VALUES($n,$t,$s)", ("$n", ch.Name), ("$t", now), ("$s", ch.RawSaveJson));
                Execute(db, "DELETE FROM characters WHERE name=$n", ("$n", ch.Name));
            }
            Execute(db, "DELETE FROM account_characters WHERE account_id=$id", ("$id", account.Id));
            if (Scalar(db, "SELECT 1 FROM main.sqlite_master WHERE type='table' AND name='account_friends'") is not null)
                Execute(db, "DELETE FROM account_friends WHERE owner=$id OR friend=$id", ("$id", account.Id));
            var stashKeys = account.Stashes.Concat(account.Tabs).Select(r => r["account"]?.ToString() ?? "").ToHashSet(StringComparer.Ordinal);
            foreach (string key in stashKeys)
            {
                Execute(db, "DELETE FROM stashes WHERE account=$k", ("$k", key));
                Execute(db, "DELETE FROM stash_tabs WHERE account=$k", ("$k", key));
            }
            Execute(db, "DELETE FROM accounts WHERE id=$id", ("$id", account.Id));
            return;
        }

        bool cloning = action == "Duplicate";
        bool includeCharacters = cloning && request.IncludeCharacters;
        bool includeStash = !cloning || request.IncludeStash;
        var mapping = request.CharacterNames ?? [];
        if (includeCharacters)
        {
            Require(mapping.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(account.Characters.Select(c => c.Id)),
                "Review the new name of every copied character.");
            var names = account.Characters.Select(ch => RequireTargetName(mapping[ch.Id], 23)).ToList();
            Require(names.Select(Fold).Distinct(StringComparer.Ordinal).Count() == names.Count, "Copied characters need unique names.");
            foreach (string n in names)
            {
                Require(Scalar(db, "SELECT 1 FROM account_characters WHERE name=$n UNION ALL SELECT 1 FROM characters WHERE name=$n", ("$n", n)) is null,
                    "A copied character name is already in use, including retained progress. Review the names again.");
            }
        }
        var allKeys = includeStash
            ? account.Stashes.Concat(account.Tabs).Select(r => r["account"]?.ToString() ?? "").ToHashSet(StringComparer.Ordinal)
            : [];
        foreach (string key in allKeys)
        {
            string dest = StashTarget(key, oldName, newName!);
            if (!cloning && Fold(dest) == Fold(key)) continue;
            Require(Scalar(db, "SELECT 1 FROM stashes WHERE account=$d UNION ALL SELECT 1 FROM stash_tabs WHERE account=$d", ("$d", dest)) is null,
                "The new account name has retained stash data. Choose another name.");
        }

        if (cloning)
        {
            string newId = Guid.NewGuid().ToString("D");
            var newAcct = (JsonObject)account.Data.DeepClone();
            newAcct["Id"] = newId;
            newAcct["Name"] = newName;
            newAcct["CreatedUtc"] = now;
            newAcct["PasswordSalt"] = hashes!.Value.Salt;
            newAcct["PasswordHash"] = hashes.Value.Hash;
            newAcct["ClientDigestHash"] = hashes.Value.ClientDigest;
            Execute(db, "INSERT INTO accounts VALUES($id,$n,$a)", ("$id", newId), ("$n", newName!), ("$a", Encode(newAcct)));
            if (includeCharacters)
            {
                foreach (var ch in account.Characters)
                {
                    string charId = Guid.NewGuid().ToString("D");
                    string charName = mapping[ch.Id];
                    var newChar = (JsonObject)ch.Data.DeepClone();
                    newChar["Id"] = charId;
                    newChar["AccountId"] = newId;
                    newChar["Name"] = charName;
                    Execute(db, "INSERT INTO account_characters VALUES($id,$aid,$n,$c,$d)",
                        ("$id", charId), ("$aid", newId), ("$n", charName), ("$c", ch.CreatedUtc), ("$d", Encode(newChar)));
                    if (ch.RawSaveJson is not null)
                    {
                        var prog = (JsonObject)ch.Progress.DeepClone();
                        if (prog.ContainsKey("VitalsOwner")) prog["VitalsOwner"] = null;
                        Execute(db, "INSERT INTO characters VALUES($n,$s)", ("$n", charName), ("$s", Encode(prog)));
                    }
                }
            }
        }
        else
        {
            var renamed = (JsonObject)account.Data.DeepClone();
            renamed["Name"] = newName;
            Execute(db, "UPDATE accounts SET name=$n,account=$a WHERE id=$id", ("$n", newName!), ("$a", Encode(renamed)), ("$id", account.Id));
        }

        if (includeStash)
        {
            foreach (var row in account.Stashes)
            {
                string oldKey = row["account"]?.ToString() ?? "";
                string dest = StashTarget(oldKey, oldName, newName!);
                if (cloning) Execute(db, "INSERT INTO stashes VALUES($a,$s)", ("$a", dest), ("$s", row["save"] ?? DBNull.Value));
                else Execute(db, "UPDATE stashes SET account=$d WHERE account=$o", ("$d", dest), ("$o", oldKey));
            }
            foreach (var row in account.Tabs)
            {
                string oldKey = row["account"]?.ToString() ?? "";
                string dest = StashTarget(oldKey, oldName, newName!);
                if (cloning) Execute(db, "INSERT INTO stash_tabs VALUES($a,$t,$i)", ("$a", dest), ("$t", row["tab"] ?? DBNull.Value), ("$i", row["items"] ?? DBNull.Value));
                else Execute(db, "UPDATE stash_tabs SET account=$d WHERE account=$o AND tab=$t", ("$d", dest), ("$o", oldKey), ("$t", row["tab"] ?? DBNull.Value));
            }
        }
    }

    static void ChangeRelational(
        SqliteConnection db,
        LoadedAccount account,
        string action,
        AccountDataRequest request,
        string oldName,
        string now,
        string? newName,
        (string Salt, string Hash, string ClientDigest)? hashes)
    {
        var tables = TableNames(db, "main");
        var layout = DiscoverRelationalTables(db, tables, IsSplit(db));

        if (action == "Delete")
        {
            Require(string.Equals(request.Name, oldName, StringComparison.Ordinal), "Enter the exact account name to confirm deletion.");
            foreach (var ch in account.Characters)
                if (ch.SaveId is { } sid)
                    Execute(db, "UPDATE character_saves SET deleted_utc=$t WHERE id=$id", ("$t", now), ("$id", sid));
            Execute(db, "DELETE FROM account_characters WHERE account_id=$id", ("$id", account.Id));
            if (tables.Contains("account_friends"))
                Execute(db, "DELETE FROM account_friends WHERE owner=$id OR friend=$id", ("$id", account.Id));
            foreach (var stash in account.Stashes)
            {
                long sid = Convert.ToInt64(stash["id"], CultureInfo.InvariantCulture);
                if (tables.Contains("items"))
                {
                    foreach (var child in layout.ItemChildren)
                        Execute(db, $"DELETE FROM {Ident(child.Table)} WHERE {Ident(child.FkCol)} IN (SELECT id FROM items WHERE stash=$s)", ("$s", sid));
                    Execute(db, "UPDATE items SET parent=NULL WHERE stash=$s", ("$s", sid));
                    Execute(db, "DELETE FROM items WHERE stash=$s", ("$s", sid));
                }
                foreach (var child in layout.StashChildren)
                    Execute(db, $"DELETE FROM {Ident(child.Table)} WHERE {Ident(child.FkCol)}=$s", ("$s", sid));
                Execute(db, "DELETE FROM stash_saves WHERE id=$s", ("$s", sid));
            }
            foreach (var spec in layout.AccountLeague)
                Execute(db, $"DELETE FROM {Ident(spec.Table)} WHERE account=$o COLLATE NOCASE", ("$o", oldName));
            Execute(db, "DELETE FROM accounts WHERE id=$id", ("$id", account.Id));
            return;
        }

        bool cloning = action == "Duplicate";
        bool includeCharacters = cloning && request.IncludeCharacters;
        bool includeStash = !cloning || request.IncludeStash;
        var mapping = request.CharacterNames ?? [];
        if (includeCharacters)
        {
            Require(mapping.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(account.Characters.Select(c => c.Id)),
                "Review the new name of every copied character.");
            var names = account.Characters.Select(ch => RequireTargetName(mapping[ch.Id], 23)).ToList();
            Require(names.Select(Fold).Distinct(StringComparer.Ordinal).Count() == names.Count, "Copied characters need unique names.");
            foreach (string n in names)
            {
                Require(Scalar(db, "SELECT 1 FROM account_characters WHERE name=$n UNION ALL SELECT 1 FROM character_saves WHERE name=$n AND deleted_utc IS NULL", ("$n", n)) is null,
                    "A copied character name is already in use, including retained progress. Review the names again.");
            }
        }
        if (includeStash)
        {
            foreach (var stash in account.Stashes)
            {
                string oldKey = stash["account"]?.ToString() ?? "";
                string dest = StashTarget(oldKey, oldName, newName!);
                if (!cloning && Fold(dest) == Fold(oldKey)) continue;
                Require(Scalar(db, "SELECT 1 FROM stash_saves WHERE account=$d", ("$d", dest)) is null,
                    "The new account name has retained stash data. Choose another name.");
            }
            if (cloning || Fold(newName!) != Fold(oldName))
            {
                foreach (var spec in layout.AccountLeague)
                {
                    Require(Scalar(db, $"SELECT 1 FROM {Ident(spec.Table)} WHERE account=$n COLLATE NOCASE LIMIT 1", ("$n", newName!)) is null,
                        "The new account name has retained village data. Choose another name.");
                }
            }
        }

        if (cloning)
        {
            string newId = Guid.NewGuid().ToString("D");
            var newAcct = (JsonObject)account.Data.DeepClone();
            newAcct["Id"] = newId;
            newAcct["Name"] = newName;
            newAcct["CreatedUtc"] = now;
            newAcct["PasswordSalt"] = hashes!.Value.Salt;
            newAcct["PasswordHash"] = hashes.Value.Hash;
            newAcct["ClientDigestHash"] = hashes.Value.ClientDigest;
            Execute(db, "INSERT INTO accounts VALUES($id,$n,$a)", ("$id", newId), ("$n", newName!), ("$a", Encode(newAcct)));

            if (includeCharacters)
            {
                var acCols = TableColumns(db, "main", "account_characters").Select(c => c.Name).ToList();
                var csCols = TableColumns(db, "main", "character_saves").Select(c => c.Name).Where(c => c != "id").ToList();
                foreach (var ch in account.Characters)
                {
                    string charId = Guid.NewGuid().ToString("D");
                    string charName = mapping[ch.Id];
                    var acVals = acCols.Select(c => c == "id" ? (object?)charId : c == "account_id" ? newId : c == "name" ? charName : ch.Row[c]).ToList();
                    InsertRow(db, "account_characters", acCols, acVals);
                    if (ch.SaveId is { } oldSaveId && ch.SaveRow is not null)
                    {
                        var csVals = csCols.Select(c =>
                            c == "name" ? (object?)charName
                            : c is "vitals_character" or "vitals_session" or "vitals_retired" ? DBNull.Value
                            : ch.SaveRow[c]).ToList();
                        long newSaveId = InsertRow(db, "character_saves", csCols, csVals);
                        foreach (var child in layout.CharChildren)
                            CloneChildRows(db, child, oldSaveId, newSaveId);
                        CloneItems(db, tables, "character", oldSaveId, newSaveId, layout.ItemChildren);
                    }
                }
            }

            if (includeStash)
            {
                var ssCols = TableColumns(db, "main", "stash_saves").Select(c => c.Name).Where(c => c != "id").ToList();
                foreach (var stash in account.Stashes)
                {
                    string oldKey = stash["account"]?.ToString() ?? "";
                    long oldStashId = Convert.ToInt64(stash["id"], CultureInfo.InvariantCulture);
                    string dest = StashTarget(oldKey, oldName, newName!);
                    var ssVals = ssCols.Select(c => c == "account" ? (object?)dest : stash[c]).ToList();
                    long newStashId = InsertRow(db, "stash_saves", ssCols, ssVals);
                    foreach (var child in layout.StashChildren)
                        CloneChildRows(db, child, oldStashId, newStashId);
                    CloneItems(db, tables, "stash", oldStashId, newStashId, layout.ItemChildren);
                }
                foreach (var spec in layout.AccountLeague)
                {
                    var vCols = TableColumns(db, "main", spec.Table).Select(c => c.Name).Where(c => c != spec.SurrogatePk).ToList();
                    foreach (var vRow in ReadRows(db, $"SELECT * FROM {Ident(spec.Table)} WHERE account=$o COLLATE NOCASE", ("$o", oldName)))
                    {
                        var vVals = vCols.Select(c => c == "account" ? (object?)newName! : vRow[c]).ToList();
                        InsertRow(db, spec.Table, vCols, vVals);
                    }
                }
            }
        }
        else
        {
            var renamed = (JsonObject)account.Data.DeepClone();
            renamed["Name"] = newName;
            Execute(db, "UPDATE accounts SET name=$n,account=$a WHERE id=$id", ("$n", newName!), ("$a", Encode(renamed)), ("$id", account.Id));
            foreach (var stash in account.Stashes)
            {
                string oldKey = stash["account"]?.ToString() ?? "";
                string dest = StashTarget(oldKey, oldName, newName!);
                Execute(db, "UPDATE stash_saves SET account=$d WHERE id=$id", ("$d", dest), ("$id", stash["id"]!));
            }
            foreach (var spec in layout.AccountLeague)
                Execute(db, $"UPDATE {Ident(spec.Table)} SET account=$n WHERE account=$o COLLATE NOCASE", ("$n", newName!), ("$o", oldName));
        }
    }

    static void CloneChildRows(SqliteConnection db, ChildTableSpec spec, long oldId, long newId)
    {
        var cols = TableColumns(db, "main", spec.Table).Select(c => c.Name).Where(c => c != spec.SurrogatePk).ToList();
        foreach (var crow in ReadRows(db, $"SELECT * FROM {Ident(spec.Table)} WHERE {Ident(spec.FkCol)}=$id", ("$id", oldId)))
        {
            var vals = cols.Select(c => c == spec.FkCol ? (object?)newId : crow[c]).ToList();
            InsertRow(db, spec.Table, cols, vals);
        }
    }

    static void CloneItems(SqliteConnection db, HashSet<string> tables, string ownerCol, long oldOwnerId, long newOwnerId, List<ChildTableSpec> itemChildren)
    {
        if (!tables.Contains("items")) return;
        var itemCols = TableColumns(db, "main", "items").Select(c => c.Name).Where(c => c != "id").ToList();
        var remaining = ReadRows(db, $"SELECT * FROM items WHERE {Ident(ownerCol)}=$id ORDER BY CASE WHEN parent IS NULL THEN 0 ELSE 1 END, id", ("$id", oldOwnerId));
        if (remaining.Count == 0) return;

        var idMap = new Dictionary<long, long>();
        while (remaining.Count > 0)
        {
            var next = new List<Dictionary<string, object?>>();
            bool progressed = false;
            foreach (var row in remaining)
            {
                long? parent = row["parent"] is null or DBNull ? null : Convert.ToInt64(row["parent"], CultureInfo.InvariantCulture);
                if (parent is { } pid && !idMap.ContainsKey(pid))
                {
                    next.Add(row);
                    continue;
                }
                var vals = itemCols.Select(c =>
                    c == ownerCol ? (object?)newOwnerId
                    : c == "parent" ? (parent is { } p ? (object)idMap[p] : DBNull.Value)
                    : row[c]).ToList();
                long newItemId = InsertRow(db, "items", itemCols, vals);
                idMap[Convert.ToInt64(row["id"], CultureInfo.InvariantCulture)] = newItemId;
                progressed = true;
            }
            Require(progressed, "Saved item parent links contain a cycle or missing parent.");
            remaining = next;
        }
        foreach (var child in itemChildren)
            foreach (var (oldItemId, newItemId) in idMap)
                CloneChildRows(db, child, oldItemId, newItemId);
    }

    static long InsertRow(SqliteConnection db, string table, List<string> cols, List<object?> values)
    {
        string sqlCols = string.Join(",", cols.Select(Ident));
        string sqlParams = string.Join(",", Enumerable.Range(0, cols.Count).Select(i => "$p" + i.ToString(CultureInfo.InvariantCulture)));
        using var cmd = db.CreateCommand();
        cmd.CommandText = $"INSERT INTO {Ident(table)}({sqlCols}) VALUES({sqlParams})";
        for (int i = 0; i < values.Count; i++)
            cmd.Parameters.AddWithValue("$p" + i.ToString(CultureInfo.InvariantCulture), values[i] ?? DBNull.Value);
        cmd.ExecuteNonQuery();
        return Convert.ToInt64(Scalar(db, "SELECT last_insert_rowid()") ?? 0L, CultureInfo.InvariantCulture);
    }

    static List<Dictionary<string, object?>> ReadRows(SqliteConnection db, string sql, params (string Name, object Value)[] parameters)
    {
        var list = new List<Dictionary<string, object?>>();
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in parameters) cmd.Parameters.AddWithValue(name, value);
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            var row = new Dictionary<string, object?>(r.FieldCount, StringComparer.Ordinal);
            for (int i = 0; i < r.FieldCount; i++)
                row[r.GetName(i)] = r.IsDBNull(i) ? null : r.GetValue(i);
            list.Add(row);
        }
        return list;
    }

    static void Execute(SqliteConnection db, string sql, params (string Name, object Value)[] parameters)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in parameters) cmd.Parameters.AddWithValue(name, value);
        cmd.ExecuteNonQuery();
    }

    static object? Scalar(SqliteConnection db, string sql, params (string Name, object Value)[] parameters)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in parameters) cmd.Parameters.AddWithValue(name, value);
        return cmd.ExecuteScalar();
    }

    static JsonNode? ToJsonNode(object? value) => value switch
    {
        null or DBNull => null,
        string s => JsonValue.Create(s),
        long l => JsonValue.Create(l),
        int i => JsonValue.Create(i),
        double d => JsonValue.Create(d),
        bool b => JsonValue.Create(b),
        byte[] bytes => JsonValue.Create(Convert.ToBase64String(bytes)),
        _ => JsonValue.Create(value.ToString()),
    };

    static JsonObject RowToSortedJson(Dictionary<string, object?> row)
    {
        var obj = new JsonObject();
        foreach (string key in row.Keys.Order(StringComparer.Ordinal))
            obj[key] = ToJsonNode(row[key]);
        return obj;
    }

    static string HashJson(JsonNode node)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(node.ToJsonString(CompactAsciiJson));
        return Convert.ToHexStringLower(SHA256.HashData(bytes));
    }
}
