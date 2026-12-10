namespace VideoSorter.Core.Repositories;

// Implements spec §4.4 & §4.11: Repository interface for persisting application configuration settings in SQLite
public interface ISettingsRepository
{
    // Implements spec §4.4 & §4.11: Gets a setting value by key, returning default value if key is not found
    string GetSetting(string key, string defaultValue);

    // Implements spec §4.4 & §4.11: Sets or updates a setting key-value pair in SQLite
    void SetSetting(string key, string value);
}
