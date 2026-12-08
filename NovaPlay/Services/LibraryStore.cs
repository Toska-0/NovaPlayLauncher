using System.Text.Json;
using NovaPlay.Models;

namespace NovaPlay.Services;

public class LibraryStore
{
    public string DataDir { get; }
    public string CacheDir { get; }
    private string LibraryPath => Path.Combine(DataDir, "library.json");
    private string SettingsPath => Path.Combine(DataDir, "settings.json");

    private readonly object _lock = new();
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public List<GameEntry> Games { get; private set; } = new();
    public AppSettings Settings { get; private set; } = new();

    public LibraryStore()
    {
        DataDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "NovaPlay");
        CacheDir = Path.Combine(DataDir, "cache");
        Directory.CreateDirectory(DataDir);
        Directory.CreateDirectory(CacheDir);
        Load();
    }

    public void Load()
    {
        lock (_lock)
        {
            if (File.Exists(LibraryPath))
            {
                try
                {
                    var json = File.ReadAllText(LibraryPath);
                    Games = JsonSerializer.Deserialize<List<GameEntry>>(json, JsonOpts) ?? new();
                }
                catch
                {
                    Games = new();
                }
            }

            if (File.Exists(SettingsPath))
            {
                try
                {
                    var json = File.ReadAllText(SettingsPath);
                    Settings = JsonSerializer.Deserialize<AppSettings>(json, JsonOpts) ?? new();
                }
                catch
                {
                    Settings = new();
                }
            }
        }
    }

    public void SaveGames()
    {
        lock (_lock)
        {
            var json = JsonSerializer.Serialize(Games, JsonOpts);
            var tmp = LibraryPath + ".tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, LibraryPath, true);
        }
    }

    public void SaveSettings()
    {
        lock (_lock)
        {
            var json = JsonSerializer.Serialize(Settings, JsonOpts);
            var tmp = SettingsPath + ".tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, SettingsPath, true);
        }
    }

    public List<GameEntry> GetGamesSnapshot()
    {
        lock (_lock)
        {
            return Games.ToList();
        }
    }

    public GameEntry? FindById(string id)
    {
        lock (_lock)
        {
            return Games.FirstOrDefault(g => g.Id == id);
        }
    }

    public bool UpsertDiscoveredGames(IEnumerable<GameEntry> discovered, out int addedCount)
    {
        addedCount = 0;
        bool changed = false;
        lock (_lock)
        {
            foreach (var g in discovered)
            {
                var existing = Games.FirstOrDefault(x =>
                    (!string.IsNullOrEmpty(g.SteamAppId) && x.SteamAppId == g.SteamAppId) ||
                    (!string.IsNullOrEmpty(g.ExePath) && string.Equals(x.ExePath, g.ExePath, StringComparison.OrdinalIgnoreCase) && string.Equals(x.Arguments ?? "", g.Arguments ?? "", StringComparison.OrdinalIgnoreCase)) ||
                    (!string.IsNullOrEmpty(g.LaunchUri) && string.Equals(x.LaunchUri, g.LaunchUri, StringComparison.OrdinalIgnoreCase)) ||
                    (string.Equals(x.Title, g.Title, StringComparison.OrdinalIgnoreCase) && string.Equals(x.Source, g.Source, StringComparison.OrdinalIgnoreCase)));

                if (existing == null)
                {
                    Games.Add(g);
                    addedCount++;
                    changed = true;
                }
                else
                {
                    if (!string.IsNullOrEmpty(g.ExePath) && File.Exists(g.ExePath) &&
                        !string.Equals(existing.ExePath, g.ExePath, StringComparison.OrdinalIgnoreCase))
                    {
                        existing.ExePath = g.ExePath;
                        changed = true;
                    }
                    if (!string.IsNullOrEmpty(g.WorkingDir) && Directory.Exists(g.WorkingDir) &&
                        !string.Equals(existing.WorkingDir, g.WorkingDir, StringComparison.OrdinalIgnoreCase))
                    {
                        existing.WorkingDir = g.WorkingDir;
                        changed = true;
                    }
                    if (!string.IsNullOrEmpty(g.LaunchUri) &&
                        !string.Equals(existing.LaunchUri, g.LaunchUri, StringComparison.OrdinalIgnoreCase))
                    {
                        existing.LaunchUri = g.LaunchUri;
                        changed = true;
                    }
                    if (!existing.IsInstalled)
                    {
                        existing.IsInstalled = true;
                        changed = true;
                    }
                }
            }

            foreach (var x in Games)
            {
                if ((x.Source == "Local" || x.Source == "Custom") && !string.IsNullOrEmpty(x.ExePath))
                {
                    bool exists = File.Exists(x.ExePath);
                    if (x.IsInstalled != exists)
                    {
                        x.IsInstalled = exists;
                        changed = true;
                    }
                }
            }
        }
        if (changed) SaveGames();
        return changed;
    }

    public void UpdateGame(GameEntry updated)
    {
        lock (_lock)
        {
            var idx = Games.FindIndex(g => g.Id == updated.Id);
            if (idx >= 0) Games[idx] = updated;
            else Games.Add(updated);
        }
        SaveGames();
    }

    public void RemoveGame(string id)
    {
        lock (_lock)
        {
            Games.RemoveAll(g => g.Id == id);
        }
        SaveGames();
    }
}
