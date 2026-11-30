namespace NovaPlay.Models;

public class AchievementItem
{
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public string IconUrl { get; set; } = "";
    public bool Unlocked { get; set; }
    public string? UnlockDate { get; set; }
}

public class GameEntry
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Title { get; set; } = "";
    public string ExePath { get; set; } = "";
    public string LaunchUri { get; set; } = "";
    public string Arguments { get; set; } = "";
    public string WorkingDir { get; set; } = "";
    public string Source { get; set; } = "Local"; // Steam, Epic, GOG, Local, Custom
    public string? SteamAppId { get; set; }
    public bool IsInstalled { get; set; } = true;
    public string? InstallUri { get; set; }

    public string Description { get; set; } = "";
    public string ShortDescription { get; set; } = "";
    public string Developer { get; set; } = "";
    public string Publisher { get; set; } = "";
    public string ReleaseDate { get; set; } = "";
    public List<string> Genres { get; set; } = new();
    public int? MetacriticScore { get; set; }

    public int TotalAchievements { get; set; }
    public int UnlockedAchievements { get; set; }
    public List<AchievementItem> Achievements { get; set; } = new();

    // Relative filenames inside %LOCALAPPDATA%\NovaPlay\cache\
    public string? CoverFile { get; set; }
    public string? HeroFile { get; set; }
    public string? LogoFile { get; set; }
    public string? HeaderFile { get; set; }
    public string? IconFile { get; set; }
    public string? ThemeFile { get; set; }
    public string? TrailerUrl { get; set; }

    public double? HltbMainHours { get; set; }
    public double? HltbExtraHours { get; set; }

    public string AccentColor { get; set; } = "#3b82f6";
    public int PlayTimeMinutes { get; set; }
    public DateTime? LastPlayed { get; set; }
    public DateTime DateAdded { get; set; } = DateTime.UtcNow;
    public bool IsFavorite { get; set; }
    public bool IsHidden { get; set; }
    public string PlayStatus { get; set; } = ""; // "", "playing", "completed", "backlog", "dropped"
    public string Notes { get; set; } = "";
    public int PersonalRating { get; set; } // 0..10
    public bool MetadataFetched { get; set; }
    public bool AchievementsFetched { get; set; }
    public bool ThemeFetched { get; set; }
    public bool TrailerFetched { get; set; }
}
