using System;
using Dapper;
using VideoSorter.Core.Repositories;

namespace VideoSorter.Data.Repositories;

// Implements spec §4.4 & §4.11: Dapper SQLite repository for persisting app settings
public class SettingsRepository : ISettingsRepository
{
    private readonly IDatabaseConnectionFactory _connectionFactory;

    public SettingsRepository(IDatabaseConnectionFactory connectionFactory)
    {
        _connectionFactory = connectionFactory ?? throw new ArgumentNullException(nameof(connectionFactory));
    }

    // Implements spec §4.4 & §4.11: Gets a setting value from SQLite by key
    public string GetSetting(string key, string defaultValue)
    {
        try
        {
            using var connection = _connectionFactory.CreateConnection();
            string? val = connection.QuerySingleOrDefault<string>(
                "SELECT value FROM Settings WHERE key = @Key;",
                new { Key = key });

            return val ?? defaultValue;
        }
        catch
        {
            return defaultValue;
        }
    }

    // Implements spec §4.4 & §4.11: Saves or updates a setting key-value pair in SQLite
    public void SetSetting(string key, string value)
    {
        using var connection = _connectionFactory.CreateConnection();
        connection.Execute(
            "INSERT INTO Settings (key, value) VALUES (@Key, @Value) ON CONFLICT(key) DO UPDATE SET value = @Value;",
            new { Key = key, Value = value });
    }
}
