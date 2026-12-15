using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using MediaBrowser.Common.Configuration;
using Microsoft.Data.Sqlite;

namespace Jellyfin.Plugin.H4ip.Data;

/// <summary>
/// SQLite persistence for suggestions and play counts.
/// </summary>
public sealed class H4ipRepository : IDisposable
{
    private readonly string _dbPath;
    private readonly object _lock = new();
    private SqliteConnection _connection;

    /// <summary>
    /// Initializes a new instance of the <see cref="H4ipRepository"/> class.
    /// </summary>
    /// <param name="applicationPaths">Application paths.</param>
    public H4ipRepository(IApplicationPaths applicationPaths)
    {
        _dbPath = Path.Combine(applicationPaths.DataPath, "h4ip.db");
        _connection = new SqliteConnection($"Data Source={_dbPath}");
        _connection.Open();
        Initialize();
    }

    /// <summary>
    /// Initializes the database.
    /// </summary>
    private void Initialize()
    {
        using var cmd = _connection.CreateCommand();
        cmd.CommandText =
            """
            CREATE TABLE IF NOT EXISTS Suggestions (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                Artist TEXT NOT NULL,
                Notes TEXT,
                AddedAt TEXT NOT NULL,
                Done INTEGER NOT NULL DEFAULT 0,
                Skipped INTEGER NOT NULL DEFAULT 0,
                Count INTEGER NOT NULL DEFAULT 1
            );
            CREATE TABLE IF NOT EXISTS PlayCounts (
                UserId TEXT NOT NULL,
                ItemType TEXT NOT NULL,
                ItemName TEXT NOT NULL,
                Count INTEGER NOT NULL,
                PRIMARY KEY (UserId, ItemType, ItemName)
            );
            CREATE TABLE IF NOT EXISTS Announced (
                Kind TEXT NOT NULL,
                Key TEXT NOT NULL COLLATE NOCASE,
                PRIMARY KEY (Kind, Key)
            );
            """;
        cmd.ExecuteNonQuery();

        using var check = _connection.CreateCommand();
        check.CommandText = "SELECT COUNT(*) FROM pragma_table_info('Suggestions') WHERE name = 'Skipped'";
        if (Convert.ToInt64(check.ExecuteScalar(), CultureInfo.InvariantCulture) == 0)
        {
            using var alter = _connection.CreateCommand();
            alter.CommandText = "ALTER TABLE Suggestions ADD COLUMN Skipped INTEGER NOT NULL DEFAULT 0";
            alter.ExecuteNonQuery();
        }

        check.CommandText = "SELECT COUNT(*) FROM pragma_table_info('Suggestions') WHERE name = 'Count'";
        if (Convert.ToInt64(check.ExecuteScalar(), CultureInfo.InvariantCulture) == 0)
        {
            using var alter = _connection.CreateCommand();
            alter.CommandText = "ALTER TABLE Suggestions ADD COLUMN Count INTEGER NOT NULL DEFAULT 1";
            alter.ExecuteNonQuery();
        }

        check.CommandText = "SELECT COUNT(*) FROM pragma_table_info('Suggestions') WHERE name = 'Notes'";
        if (Convert.ToInt64(check.ExecuteScalar(), CultureInfo.InvariantCulture) == 0)
        {
            using var alter = _connection.CreateCommand();
            alter.CommandText = "ALTER TABLE Suggestions ADD COLUMN Notes TEXT";
            alter.ExecuteNonQuery();
        }

        using var index = _connection.CreateCommand();
        index.CommandText = "CREATE INDEX IF NOT EXISTS idx_playcounts_item ON PlayCounts(ItemType, ItemName)";
        index.ExecuteNonQuery();
    }

    /// <summary>
    /// Adds a suggestion.
    /// </summary>
    /// <param name="artist">The artist name.</param>
    /// <param name="notes">The optional notes.</param>
    public void AddSuggestion(string artist, string? notes)
    {
        lock (_lock)
        {
            using var find = _connection.CreateCommand();
            find.CommandText = "SELECT Id FROM Suggestions WHERE Artist = $artist COLLATE NOCASE AND Done = 0 AND Skipped = 0";
            find.Parameters.AddWithValue("$artist", artist);
            var existingId = find.ExecuteScalar();
            if (existingId is not null)
            {
                using var inc = _connection.CreateCommand();
                inc.CommandText = "UPDATE Suggestions SET Count = Count + 1, Notes = COALESCE(NULLIF($notes, ''), Notes) WHERE Id = $id";
                inc.Parameters.AddWithValue("$id", Convert.ToInt64(existingId, CultureInfo.InvariantCulture));
                inc.Parameters.AddWithValue("$notes", notes ?? string.Empty);
                inc.ExecuteNonQuery();
                return;
            }

            using var skipped = _connection.CreateCommand();
            skipped.CommandText = "SELECT Id FROM Suggestions WHERE Artist = $artist COLLATE NOCASE AND Skipped = 1";
            skipped.Parameters.AddWithValue("$artist", artist);
            var skippedId = skipped.ExecuteScalar();
            if (skippedId is not null)
            {
                using var resurface = _connection.CreateCommand();
                resurface.CommandText = "UPDATE Suggestions SET Skipped = 0, Done = 0, Count = Count + 1, Notes = COALESCE(NULLIF($notes, ''), Notes) WHERE Id = $id";
                resurface.Parameters.AddWithValue("$id", Convert.ToInt64(skippedId, CultureInfo.InvariantCulture));
                resurface.Parameters.AddWithValue("$notes", notes ?? string.Empty);
                resurface.ExecuteNonQuery();
                return;
            }

            using var insert = _connection.CreateCommand();
            insert.CommandText = "INSERT INTO Suggestions (Artist, Notes, AddedAt, Done, Skipped, Count) VALUES ($artist, $notes, $at, 0, 0, 1)";
            insert.Parameters.AddWithValue("$artist", artist);
            insert.Parameters.AddWithValue("$notes", notes ?? string.Empty);
            insert.Parameters.AddWithValue("$at", DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture));
            insert.ExecuteNonQuery();
        }
    }

    /// <summary>
    /// Marks existing library items as already announced.
    /// </summary>
    /// <param name="kind">The announcement kind.</param>
    /// <param name="keys">The item keys.</param>
    public void SeedAnnounced(string kind, IEnumerable<string> keys)
    {
        lock (_lock)
        {
            using var transaction = _connection.BeginTransaction();
            using var cmd = _connection.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = "INSERT OR IGNORE INTO Announced (Kind, Key) VALUES ($kind, $key)";
            var kindParam = cmd.Parameters.Add("$kind", SqliteType.Text);
            var keyParam = cmd.Parameters.Add("$key", SqliteType.Text);
            kindParam.Value = kind;
            foreach (var key in keys)
            {
                if (string.IsNullOrWhiteSpace(key))
                {
                    continue;
                }

                keyParam.Value = key;
                cmd.ExecuteNonQuery();
            }

            transaction.Commit();
        }
    }

    /// <summary>
    /// Records an announcement, returning true the first time this item is seen.
    /// </summary>
    /// <param name="kind">The announcement kind.</param>
    /// <param name="key">The item key.</param>
    /// <returns>True if the item was not announced before.</returns>
    public bool TryAnnounce(string kind, string key)
    {
        lock (_lock)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "INSERT OR IGNORE INTO Announced (Kind, Key) VALUES ($kind, $key)";
            cmd.Parameters.AddWithValue("$kind", kind);
            cmd.Parameters.AddWithValue("$key", key);
            return cmd.ExecuteNonQuery() > 0;
        }
    }

    /// <summary>
    /// Seeds a play count, overwriting any existing value for the same user and item.
    /// </summary>
    /// <param name="userId">The user ID.</param>
    /// <param name="itemType">The item type.</param>
    /// <param name="itemName">The item name.</param>
    /// <param name="count">The count.</param>
    public void SeedPlayCount(string userId, string itemType, string itemName, int count)
    {
        lock (_lock)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText =
                """
                INSERT INTO PlayCounts (UserId, ItemType, ItemName, Count)
                VALUES ($uid, $type, $name, $count)
                ON CONFLICT (UserId, ItemType, ItemName) DO UPDATE SET Count = excluded.Count
                """;
            cmd.Parameters.AddWithValue("$uid", userId);
            cmd.Parameters.AddWithValue("$type", itemType);
            cmd.Parameters.AddWithValue("$name", itemName);
            cmd.Parameters.AddWithValue("$count", count);
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>
    /// Marks a suggestion as done.
    /// </summary>
    /// <param name="artist">The artist name.</param>
    public void MarkSuggestionDone(string artist)
    {
        lock (_lock)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "UPDATE Suggestions SET Done = 1, Skipped = 0 WHERE Artist = $artist";
            cmd.Parameters.AddWithValue("$artist", artist);
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>
    /// Marks a suggestion as skipped.
    /// </summary>
    /// <param name="artist">The artist name.</param>
    public void SkipSuggestion(string artist)
    {
        lock (_lock)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "UPDATE Suggestions SET Skipped = 1, Done = 0 WHERE Artist = $artist";
            cmd.Parameters.AddWithValue("$artist", artist);
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>
    /// Lists suggestions, optionally only pending ones.
    /// </summary>
    /// <param name="pendingOnly">Whether to only return pending suggestions.</param>
    /// <returns>A list of suggestions.</returns>
    public IReadOnlyList<(long Id, string Artist, string Notes, string AddedAt, bool Done, int Count)> GetSuggestions(bool pendingOnly)
    {
        lock (_lock)
        {
            var results = new List<(long, string, string, string, bool, int)>();
            using var cmd = _connection.CreateCommand();
#pragma warning disable CA2100 // all queries are literals; values are parameterized
            cmd.CommandText = pendingOnly
                ? "SELECT Id, Artist, Notes, AddedAt, Done, Count FROM Suggestions WHERE Done = 0 AND Skipped = 0 ORDER BY Count DESC, AddedAt"
                : "SELECT Id, Artist, Notes, AddedAt, Done, Count FROM Suggestions ORDER BY Count DESC, AddedAt";
#pragma warning restore CA2100
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                results.Add((reader.GetInt64(0), reader.GetString(1), reader.IsDBNull(2) ? string.Empty : reader.GetString(2), reader.GetString(3), reader.GetInt64(4) != 0, reader.GetInt32(5)));
            }

            return results;
        }
    }

    /// <summary>
    /// Set the notes on a suggestion.
    /// </summary>
    /// <param name="artist">The artist name.</param>
    /// <param name="notes">The notes.</param>
    public void SetSuggestionNotes(string artist, string notes)
    {
        lock (_lock)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText = "UPDATE Suggestions SET Notes = $notes WHERE Artist = $artist";
            cmd.Parameters.AddWithValue("$notes", notes);
            cmd.Parameters.AddWithValue("$artist", artist);
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>
    /// Increments the play count of an item for a user.
    /// </summary>
    /// <param name="userId">The user ID.</param>
    /// <param name="itemType">The item type.</param>
    /// <param name="itemName">The item name.</param>
    public void IncrementPlayCount(string userId, string itemType, string itemName)
    {
        lock (_lock)
        {
            using var cmd = _connection.CreateCommand();
            cmd.CommandText =
                """
                INSERT INTO PlayCounts (UserId, ItemType, ItemName, Count) VALUES ($uid, $type, $name, 1)
                ON CONFLICT (UserId, ItemType, ItemName) DO UPDATE SET Count = Count + 1
                """;
            cmd.Parameters.AddWithValue("$uid", userId);
            cmd.Parameters.AddWithValue("$type", itemType);
            cmd.Parameters.AddWithValue("$name", itemName);
            cmd.ExecuteNonQuery();
        }
    }

    /// <summary>
    /// Gets a user's top items.
    /// </summary>
    /// <param name="userId">The user ID.</param>
    /// <param name="itemType">The item type.</param>
    /// <param name="limit">The number of items to return.</param>
    /// <returns>A list of top items.</returns>
    public IReadOnlyList<(string ItemName, int Count)> GetTopItems(string userId, string itemType, int limit)
    {
        lock (_lock)
        {
            var results = new List<(string, int)>();
            using var cmd = _connection.CreateCommand();
            cmd.CommandText =
                "SELECT MIN(ItemName), SUM(Count) FROM PlayCounts WHERE UserId = $uid AND ItemType = $type GROUP BY ItemName COLLATE NOCASE ORDER BY SUM(Count) DESC, MIN(ItemName) LIMIT $limit";
            cmd.Parameters.AddWithValue("$uid", userId);
            cmd.Parameters.AddWithValue("$type", itemType);
            cmd.Parameters.AddWithValue("$limit", limit);

            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                results.Add((reader.GetString(0), (int)reader.GetInt64(1)));
            }

            return results;
        }
    }

    /// <summary>
    /// Gets a user's top listeners for an item.
    /// </summary>
    /// <param name="itemType">The item type.</param>
    /// <param name="itemName">The item name.</param>
    /// <param name="limit">The number of listeners to return.</param>
    /// <returns>A list of top listeners.</returns>
    public IReadOnlyList<(string UserId, int Count)> GetTopListeners(string itemType, string itemName, int limit)
    {
        lock (_lock)
        {
            var results = new List<(string, int)>();
            using var cmd = _connection.CreateCommand();

            cmd.CommandText = "SELECT UserId, SUM(Count) FROM PlayCounts WHERE ItemType = $type AND ItemName = $name COLLATE NOCASE GROUP BY UserId ORDER BY SUM(Count) DESC, UserId LIMIT $limit";
            cmd.Parameters.AddWithValue("$type", itemType);
            cmd.Parameters.AddWithValue("$name", itemName);
            cmd.Parameters.AddWithValue("$limit", limit);

            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                results.Add((reader.GetString(0), (int)reader.GetInt64(1)));
            }

            return results;
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _connection.Dispose();
        _connection = null!;
    }
}
