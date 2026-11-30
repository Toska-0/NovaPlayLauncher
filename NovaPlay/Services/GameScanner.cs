using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using NovaPlay.Models;

namespace NovaPlay.Services;

public class GameScanner
{
    private readonly LibraryStore _store;

    private static readonly string[] IgnoredExePrefixes =
    {
        "unins", "setup", "install", "crash", "unitycrash", "ue4prereq",
        "ueprereq", "vcredist", "vc_redist", "dxsetup", "dotnet", "redist",
        "easyanticheat", "battleye", "be_", "eac_", "report", "updater",
        "patcher", "helper", "webview", "cefprocess", "subprocess",
        "activation", "cleanup", "repair", "touchup", "pbsetup", "pbsvc"
    };

    private static readonly string[] IgnoredAppNames =
    {
        "steamworks common redistributables", "proton", "steam linux runtime",
        "google chrome", "microsoft edge", "mozilla firefox", "discord",
        "visual studio", "obs studio", "7-zip", "winrar", "notepad++",
        "vlc media player", "spotify", "telegram", "nvidia", "amd software",
        "epic games launcher", "ubisoft connect", "ea app", "gog galaxy",
        "riot client", "battle.net", "python", "node.js", "git"
    };

    private static readonly string[] CommonGameFolderNames =
    {
        "Games", "Игры", "PC Games", "XboxGames", "GOG Games",
        "Epic Games", "Riot Games", "EA Games"
    };

    public GameScanner(LibraryStore store)
    {
        _store = store;
    }

    private static readonly HashSet<string> IgnoredScanDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        "Windows", "ProgramData", "Users", "Recovery", "PerfLogs", "System Volume Information",
        "$RECYCLE.BIN", "$WinREAgent", "Config.Msi", "MSOCache", "Intel", "AMD", "NVIDIA",
        "DirectX", "_CommonRedist", "Redist", "node_modules", ".git", ".vs", "AppData"
    };

    public List<GameEntry> ScanFolder(string selectedFolder, Action<string>? onProgress = null)
    {
        var results = new System.Collections.Concurrent.ConcurrentBag<GameEntry>();
        if (string.IsNullOrWhiteSpace(selectedFolder) || !Directory.Exists(selectedFolder))
            return results.ToList();

        onProgress?.Invoke($"Сканирование: {selectedFolder}");

        // 1. Check if user selected a folder that directly contains .exe files (single game or flat folder of games)
        try
        {
            var directExes = Directory.EnumerateFiles(selectedFolder, "*.exe")
                .Select(f => new FileInfo(f))
                .Where(f => IsValidGameExe(f))
                .ToList();

            foreach (var exeFile in directExes)
            {
                results.Add(CreateEntryFromExe(exeFile.FullName, Path.GetFileName(selectedFolder)));
            }
        }
        catch { }

        // 2. Scan subdirectories in parallel, skipping system/non-game directories
        try
        {
            var subDirs = Directory.EnumerateDirectories(selectedFolder)
                .Where(d =>
                {
                    var name = Path.GetFileName(d);
                    return !name.StartsWith(".") && !IgnoredScanDirs.Contains(name);
                })
                .ToList();

            Parallel.ForEach(subDirs, new ParallelOptions { MaxDegreeOfParallelism = 6 }, subDir =>
            {
                var dirName = Path.GetFileName(subDir);
                var bestExe = FindBestExe(subDir, dirName);
                if (!string.IsNullOrEmpty(bestExe))
                {
                    results.Add(CreateEntryFromExe(bestExe, dirName));
                }
            });
        }
        catch { }

        return DeduplicateAndExtractIcons(results.ToList());
    }

    public List<GameEntry> ScanAll(Action<string>? onProgress = null)
    {
        var results = new List<GameEntry>();

        onProgress?.Invoke("Поиск игр Steam...");
        results.AddRange(ScanSteam());

        onProgress?.Invoke("Поиск игр Epic Games...");
        results.AddRange(ScanEpic());

        onProgress?.Invoke("Поиск игр GOG Galaxy...");
        results.AddRange(ScanGog());

        onProgress?.Invoke("Сканирование дисков и папок с играми...");
        results.AddRange(ScanDiskFolders());

        onProgress?.Invoke("Проверка ярлыков (Рабочий стол / Пуск)...");
        results.AddRange(ScanShortcuts());

        onProgress?.Invoke("Сканирование эмуляторов и ROM...");
        results.AddRange(ScanEmulators());

        return DeduplicateAndExtractIcons(results);
    }

    public List<GameEntry> ScanEmulators()
    {
        var games = new List<GameEntry>();
        foreach (var emu in _store.Settings.Emulators)
        {
            if (string.IsNullOrWhiteSpace(emu.ExePath) || !File.Exists(emu.ExePath)) continue;
            if (string.IsNullOrWhiteSpace(emu.RomFolder) || !Directory.Exists(emu.RomFolder)) continue;

            var exts = emu.Extensions
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(e => e.StartsWith('.') ? e.ToLowerInvariant() : "." + e.ToLowerInvariant())
                .ToHashSet();

            try
            {
                foreach (var file in Directory.EnumerateFiles(emu.RomFolder, "*.*", SearchOption.AllDirectories))
                {
                    var ext = Path.GetExtension(file).ToLowerInvariant();
                    if (!exts.Contains(ext)) continue;

                    var rawName = Path.GetFileNameWithoutExtension(file);
                    var args = (string.IsNullOrWhiteSpace(emu.ArgsTemplate) ? "\"{rom}\"" : emu.ArgsTemplate)
                        .Replace("{rom}", file);

                    games.Add(new GameEntry
                    {
                        Title = CleanGameTitle(rawName),
                        Source = string.IsNullOrWhiteSpace(emu.Name) ? "Emulator" : emu.Name,
                        ExePath = emu.ExePath,
                        Arguments = args,
                        WorkingDir = Path.GetDirectoryName(emu.ExePath) ?? ""
                    });
                }
            }
            catch { }
        }
        return games;
    }

    private List<GameEntry> DeduplicateAndExtractIcons(List<GameEntry> results)
    {
        var unique = new List<GameEntry>();
        var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var g in results)
        {
            if (IsIgnoredTitle(g.Title)) continue;

            var key = !string.IsNullOrEmpty(g.SteamAppId)
                ? $"steam:{g.SteamAppId}"
                : !string.IsNullOrEmpty(g.LaunchUri)
                    ? $"uri:{g.LaunchUri}"
                    : $"exe:{g.ExePath}|{g.Arguments}";

            if (seenKeys.Add(key))
            {
                ExtractFallbackIcon(g);
                unique.Add(g);
            }
        }

        return unique;
    }

    private static bool IsValidGameExe(FileInfo f)
    {
        var n = Path.GetFileNameWithoutExtension(f.Name).ToLowerInvariant();
        if (IgnoredExePrefixes.Any(p => n.StartsWith(p) || n.Contains("crashreporter") || n.Contains("unins")))
            return false;
        return f.Length > 200_000;
    }

    private static GameEntry CreateEntryFromExe(string exePath, string folderName)
    {
        var exeBase = Path.GetFileNameWithoutExtension(exePath);
        var exeTitle = CleanExeTitle(exeBase);
        var folderTitle = CleanGameTitle(folderName);

        // Prefer PE ProductName if it's clean and descriptive
        string? peProduct = null;
        try
        {
            var ver = System.Diagnostics.FileVersionInfo.GetVersionInfo(exePath);
            if (!string.IsNullOrWhiteSpace(ver.ProductName) &&
                ver.ProductName.Length >= 3 &&
                !ver.ProductName.Contains("Unreal", StringComparison.OrdinalIgnoreCase) &&
                !ver.ProductName.Contains("Unity", StringComparison.OrdinalIgnoreCase) &&
                !ver.ProductName.Contains("Bootstrap", StringComparison.OrdinalIgnoreCase))
            {
                peProduct = CleanGameTitle(ver.ProductName);
            }
        }
        catch { }

        var genericNames = new[] { "game", "shipping", "launcher", "client", "main", "app", "start", "play", "win64", "bin" };
        bool exeIsGeneric = genericNames.Any(g => exeTitle.Equals(g, StringComparison.OrdinalIgnoreCase)) || exeTitle.Length < 3;

        var title = !string.IsNullOrEmpty(peProduct)
            ? peProduct
            : (!exeIsGeneric ? exeTitle : folderTitle);

        return new GameEntry
        {
            Title = title,
            Source = "Local",
            ExePath = exePath,
            WorkingDir = Path.GetDirectoryName(exePath) ?? ""
        };
    }

    public static string CleanExeTitle(string exeBaseName)
    {
        var s = Regex.Replace(exeBaseName, @"(-|_)?(Win64|Win32|x64|x86|Shipping|DX11|DX12|Vulkan|Release|Retail|Final)$", "", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"(-|_)?(Win64|Win32|x64|x86|Shipping)$", "", RegexOptions.IgnoreCase);
        s = s.Replace('_', ' ').Replace('-', ' ').Replace('.', ' ');
        // Split CamelCase and letter-number boundaries: Cyberpunk2077 -> Cyberpunk 2077
        s = Regex.Replace(s, @"([a-zа-яё])([A-ZА-ЯЁ])", "$1 $2");
        s = Regex.Replace(s, @"([a-zA-Zа-яА-ЯёЁ])(\d)", "$1 $2");
        s = Regex.Replace(s, @"\s{2,}", " ").Trim();
        return string.IsNullOrWhiteSpace(s) ? exeBaseName : s;
    }

    private static bool IsIgnoredTitle(string title)
    {
        if (string.IsNullOrWhiteSpace(title) || title.Length < 2) return true;
        var lower = title.ToLowerInvariant();
        return IgnoredAppNames.Any(a => lower.Contains(a));
    }

    // ─── STEAM ──────────────────────────────────────────────────────────────────
    private List<GameEntry> ScanSteam()
    {
        var games = new List<GameEntry>();
        try
        {
            var steamPath = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath", null) as string
                         ?? Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath", null) as string;

            if (string.IsNullOrEmpty(steamPath) || !Directory.Exists(steamPath))
                return games;

            var libraryPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { steamPath };
            var vdfPath = Path.Combine(steamPath, "steamapps", "libraryfolders.vdf");
            if (File.Exists(vdfPath))
            {
                var vdfText = File.ReadAllText(vdfPath);
                foreach (Match m in Regex.Matches(vdfText, "\"path\"\\s+\"([^\"]+)\""))
                {
                    var p = m.Groups[1].Value.Replace("\\\\", "\\");
                    if (Directory.Exists(p)) libraryPaths.Add(p);
                }
            }

            foreach (var lib in libraryPaths)
            {
                var steamapps = Path.Combine(lib, "steamapps");
                if (!Directory.Exists(steamapps)) continue;

                foreach (var acf in Directory.EnumerateFiles(steamapps, "appmanifest_*.acf"))
                {
                    try
                    {
                        var text = File.ReadAllText(acf);
                        var appId = Regex.Match(text, "\"appid\"\\s+\"(\\d+)\"").Groups[1].Value;
                        var name = Regex.Match(text, "\"name\"\\s+\"([^\"]+)\"").Groups[1].Value;
                        var installDir = Regex.Match(text, "\"installdir\"\\s+\"([^\"]+)\"").Groups[1].Value;

                        if (string.IsNullOrEmpty(appId) || string.IsNullOrEmpty(name)) continue;
                        if (appId == "228980") continue; // Steamworks Common Redistributables

                        var gameFolder = Path.Combine(steamapps, "common", installDir);
                        var exe = Directory.Exists(gameFolder) ? FindBestExe(gameFolder, name) : "";

                        games.Add(new GameEntry
                        {
                            Title = name,
                            SteamAppId = appId,
                            Source = "Steam",
                            ExePath = exe ?? "",
                            WorkingDir = Directory.Exists(gameFolder) ? gameFolder : "",
                            LaunchUri = $"steam://rungameid/{appId}"
                        });
                    }
                    catch { }
                }
            }
        }
        catch { }
        return games;
    }

    // ─── EPIC GAMES ─────────────────────────────────────────────────────────────
    private List<GameEntry> ScanEpic()
    {
        var games = new List<GameEntry>();
        try
        {
            var manifestDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                "Epic", "EpicGamesLauncher", "Data", "Manifests");

            if (Directory.Exists(manifestDir))
            {
                foreach (var file in Directory.EnumerateFiles(manifestDir, "*.item"))
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(File.ReadAllText(file));
                        var root = doc.RootElement;
                        var displayName = root.TryGetProperty("DisplayName", out var dn) ? dn.GetString() : null;
                        var installLoc = root.TryGetProperty("InstallLocation", out var il) ? il.GetString() : null;
                        var launchExe = root.TryGetProperty("LaunchExecutable", out var le) ? le.GetString() : null;
                        var appName = root.TryGetProperty("AppName", out var an) ? an.GetString() : null;
                        var ns = root.TryGetProperty("CatalogNamespace", out var cn) ? cn.GetString() : null;
                        var itemId = root.TryGetProperty("CatalogItemId", out var ci) ? ci.GetString() : null;

                        if (string.IsNullOrWhiteSpace(displayName) || string.IsNullOrWhiteSpace(installLoc)) continue;
                        if (!Directory.Exists(installLoc)) continue;

                        var fullExe = !string.IsNullOrEmpty(launchExe) ? Path.Combine(installLoc, launchExe) : "";
                        if (!File.Exists(fullExe)) fullExe = FindBestExe(installLoc, displayName) ?? "";

                        var uri = (!string.IsNullOrEmpty(ns) && !string.IsNullOrEmpty(itemId) && !string.IsNullOrEmpty(appName))
                            ? $"com.epicgames.launcher://apps/{ns}%3A{itemId}%3A{appName}?action=launch&silent=true"
                            : "";

                        games.Add(new GameEntry
                        {
                            Title = displayName,
                            Source = "Epic",
                            ExePath = fullExe,
                            WorkingDir = installLoc,
                            LaunchUri = uri
                        });
                    }
                    catch { }
                }
            }

            // Support Epic Games Launcher v2 (AppData\Local\com.epicgames.eglv2)
            var eglV2 = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "com.epicgames.eglv2");
            var instFile = Path.Combine(eglV2, "installations.jsonl");
            if (File.Exists(instFile))
            {
                var titles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                var catFile = Path.Combine(eglV2, "cache", "prod", "catalog-cache.json");
                if (File.Exists(catFile))
                {
                    try
                    {
                        using var cdoc = JsonDocument.Parse(File.ReadAllText(catFile));
                        if (cdoc.RootElement.TryGetProperty("items", out var itemsEl) && itemsEl.ValueKind == JsonValueKind.Object)
                        {
                            foreach (var prop in itemsEl.EnumerateObject())
                            {
                                if (prop.Value.TryGetProperty("item", out var it) && it.TryGetProperty("title", out var tEl))
                                    titles[prop.Name] = tEl.GetString() ?? "";
                            }
                        }
                    }
                    catch { }
                }

                var latest = new Dictionary<string, (bool Complete, string Dir, string Ns, string ItemId, string ArtifactId, string LaunchExe)>(StringComparer.OrdinalIgnoreCase);
                foreach (var line in File.ReadLines(instFile))
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    try
                    {
                        using var ldoc = JsonDocument.Parse(line);
                        var lr = ldoc.RootElement;
                        var instId = lr.TryGetProperty("installationId", out var iiEl) ? iiEl.GetString() : null;
                        if (string.IsNullOrEmpty(instId)) continue;
                        var complete = lr.TryGetProperty("complete", out var cEl) && cEl.GetBoolean();
                        var dir = lr.TryGetProperty("dir", out var dEl) ? dEl.GetString() ?? "" : "";
                        var ns = lr.TryGetProperty("namespace", out var nEl) ? nEl.GetString() ?? "" : "";
                        var itemId = lr.TryGetProperty("itemId", out var itEl) ? itEl.GetString() ?? "" : "";
                        var artId = lr.TryGetProperty("artifactId", out var aEl) ? aEl.GetString() ?? "" : "";
                        var exe = lr.TryGetProperty("launchExecutable", out var eEl) ? eEl.GetString() ?? "" : "";
                        latest[instId] = (complete, dir, ns, itemId, artId, exe);
                    }
                    catch { }
                }

                foreach (var kv in latest.Values)
                {
                    if (!kv.Complete || string.Equals(kv.Ns, "ue", StringComparison.OrdinalIgnoreCase)) continue;
                    if (string.IsNullOrEmpty(kv.Dir) || !Directory.Exists(kv.Dir)) continue;
                    var title = titles.TryGetValue(kv.ItemId, out var t) && !string.IsNullOrEmpty(t) ? t : Path.GetFileName(kv.Dir);
                    if (games.Any(g => string.Equals(g.WorkingDir, kv.Dir, StringComparison.OrdinalIgnoreCase))) continue;

                    var fullExe = !string.IsNullOrEmpty(kv.LaunchExe) ? Path.Combine(kv.Dir, kv.LaunchExe.Replace('/', '\\')) : "";
                    if (!File.Exists(fullExe)) fullExe = FindBestExe(kv.Dir, title) ?? "";

                    var uri = $"com.epicgames.launcher://apps/{kv.Ns}%3A{kv.ItemId}%3A{kv.ArtifactId}?action=launch&silent=true";
                    games.Add(new GameEntry
                    {
                        Title = title,
                        Source = "Epic",
                        ExePath = fullExe,
                        WorkingDir = kv.Dir,
                        LaunchUri = uri
                    });
                }
            }
        }
        catch { }
        return games;
    }

    // ─── GOG GALAXY ─────────────────────────────────────────────────────────────
    private List<GameEntry> ScanGog()
    {
        var games = new List<GameEntry>();
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WOW6432Node\GOG.com\Games");
            if (key == null) return games;

            foreach (var subName in key.GetSubKeyNames())
            {
                try
                {
                    using var sub = key.OpenSubKey(subName);
                    if (sub == null) continue;
                    var name = sub.GetValue("gameName") as string;
                    var exe = sub.GetValue("exe") as string;
                    var path = sub.GetValue("path") as string;

                    if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(exe)) continue;
                    if (!File.Exists(exe)) continue;

                    games.Add(new GameEntry
                    {
                        Title = name,
                        Source = "GOG",
                        ExePath = exe,
                        WorkingDir = path ?? Path.GetDirectoryName(exe) ?? ""
                    });
                }
                catch { }
            }
        }
        catch { }
        return games;
    }

    // ─── DISK FOLDERS ───────────────────────────────────────────────────────────
    private List<GameEntry> ScanDiskFolders()
    {
        var games = new List<GameEntry>();
        var foldersToScan = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var drive in DriveInfo.GetDrives())
        {
            if (drive.DriveType != DriveType.Fixed || !drive.IsReady) continue;
            var root = drive.RootDirectory.FullName;

            foreach (var name in CommonGameFolderNames)
            {
                var p = Path.Combine(root, name);
                if (Directory.Exists(p)) foldersToScan.Add(p);
            }

            // Also check Program Files\Ubisoft, EA Games, etc.
            var pf = Path.Combine(root, "Program Files");
            var pf86 = Path.Combine(root, "Program Files (x86)");
            foreach (var basePf in new[] { pf, pf86 })
            {
                if (!Directory.Exists(basePf)) continue;
                foreach (var sub in new[] { "EA Games", "Ubisoft\\Ubisoft Game Launcher\\games", "Riot Games", "GOG Galaxy\\Games" })
                {
                    var p = Path.Combine(basePf, sub);
                    if (Directory.Exists(p)) foldersToScan.Add(p);
                }
            }
        }

        foreach (var custom in _store.Settings.CustomScanFolders)
        {
            if (Directory.Exists(custom)) foldersToScan.Add(custom);
        }

        foreach (var folder in foldersToScan)
        {
            try
            {
                foreach (var gameDir in Directory.EnumerateDirectories(folder))
                {
                    var dirName = Path.GetFileName(gameDir);
                    if (dirName.StartsWith(".") || dirName.Equals("DirectX", StringComparison.OrdinalIgnoreCase))
                        continue;

                    var exe = FindBestExe(gameDir, dirName);
                    if (string.IsNullOrEmpty(exe)) continue;

                    var cleanName = CleanGameTitle(dirName);
                    games.Add(new GameEntry
                    {
                        Title = cleanName,
                        Source = folder.Contains("Xbox", StringComparison.OrdinalIgnoreCase) ? "Xbox" : "Local",
                        ExePath = exe,
                        WorkingDir = Path.GetDirectoryName(exe) ?? gameDir
                    });
                }
            }
            catch { }
        }

        return games;
    }

    // ─── SHORTCUTS (.url Steam/Epic + .lnk in Games folders) ────────────────────
    private List<GameEntry> ScanShortcuts()
    {
        var games = new List<GameEntry>();
        var dirs = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory),
        };

        foreach (var dir in dirs)
        {
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) continue;

            // .url files (Steam / Epic desktop shortcuts)
            foreach (var urlFile in Directory.EnumerateFiles(dir, "*.url"))
            {
                try
                {
                    var content = File.ReadAllText(urlFile);
                    var m = Regex.Match(content, @"URL=(steam://rungameid/(\d+))", RegexOptions.IgnoreCase);
                    if (m.Success)
                    {
                        var title = Path.GetFileNameWithoutExtension(urlFile);
                        games.Add(new GameEntry
                        {
                            Title = title,
                            SteamAppId = m.Groups[2].Value,
                            LaunchUri = m.Groups[1].Value,
                            Source = "Steam"
                        });
                    }
                }
                catch { }
            }

            // .lnk files pointing to game folders
            foreach (var lnkFile in Directory.EnumerateFiles(dir, "*.lnk"))
            {
                try
                {
                    var target = ResolveLnkTarget(lnkFile);
                    if (string.IsNullOrEmpty(target) || !target.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (!File.Exists(target)) continue;

                    var exeName = Path.GetFileNameWithoutExtension(target).ToLowerInvariant();
                    if (IgnoredExePrefixes.Any(p => exeName.StartsWith(p))) continue;

                    // Only include .lnk if it looks like it's in a Games/Steam/Epic/GOG directory
                    var lowerPath = target.ToLowerInvariant();
                    if (lowerPath.Contains("\\games\\") || lowerPath.Contains("\\steamapps\\") ||
                        lowerPath.Contains("\\epic games\\") || lowerPath.Contains("\\gog") ||
                        lowerPath.Contains("\\xboxgames\\") || lowerPath.Contains("\\riot games\\"))
                    {
                        var title = CleanGameTitle(Path.GetFileNameWithoutExtension(lnkFile));
                        games.Add(new GameEntry
                        {
                            Title = title,
                            ExePath = target,
                            WorkingDir = Path.GetDirectoryName(target) ?? "",
                            Source = "Local"
                        });
                    }
                }
                catch { }
            }
        }

        return games;
    }

    // ─── HELPERS ────────────────────────────────────────────────────────────────
    private static string? FindBestExe(string rootDir, string gameName)
    {
        try
        {
            var candidates = new List<FileInfo>();
            // Search top level and up to 2 levels deep (e.g., Binaries\Win64)
            CollectExes(rootDir, 0, 2, candidates);

            var cleanTarget = Regex.Replace(gameName.ToLowerInvariant(), @"[^a-z0-9а-яё]", "");

            var filtered = candidates
                .Where(f =>
                {
                    var n = Path.GetFileNameWithoutExtension(f.Name).ToLowerInvariant();
                    if (IgnoredExePrefixes.Any(p => n.StartsWith(p) || n.Contains("crashreporter") || n.Contains("unins")))
                        return false;
                    return f.Length > 200_000; // > 200 KB
                })
                .OrderByDescending(f =>
                {
                    var n = Regex.Replace(Path.GetFileNameWithoutExtension(f.Name).ToLowerInvariant(), @"[^a-z0-9а-яё]", "");
                    long score = 0;
                    if (!string.IsNullOrEmpty(cleanTarget) && (n == cleanTarget || n.Contains(cleanTarget) || cleanTarget.Contains(n)))
                        score += 10_000_000_000;
                    if (n.Contains("shipping")) score += 5_000_000_000;
                    if (n.Contains("launcher")) score -= 2_000_000_000;
                    score += f.Length;
                    return score;
                })
                .ToList();

            return filtered.FirstOrDefault()?.FullName;
        }
        catch
        {
            return null;
        }
    }

    private static void CollectExes(string dir, int depth, int maxDepth, List<FileInfo> list)
    {
        try
        {
            foreach (var f in Directory.EnumerateFiles(dir, "*.exe"))
                list.Add(new FileInfo(f));

            if (depth < maxDepth)
            {
                foreach (var sub in Directory.EnumerateDirectories(dir))
                {
                    var name = Path.GetFileName(sub);
                    if (name.Equals("_CommonRedist", StringComparison.OrdinalIgnoreCase) ||
                        name.Equals("_Redist", StringComparison.OrdinalIgnoreCase) ||
                        name.Equals("Redist", StringComparison.OrdinalIgnoreCase) ||
                        name.Equals("Redistributables", StringComparison.OrdinalIgnoreCase) ||
                        name.Equals("DirectX", StringComparison.OrdinalIgnoreCase))
                        continue;
                    CollectExes(sub, depth + 1, maxDepth, list);
                }
            }
        }
        catch { }
    }

    public static string CleanGameTitle(string raw)
    {
        var s = Regex.Replace(raw, @"[\[\(].*?[\]\)]", " ");
        s = Regex.Replace(s, @"\b(v?\d+\.\d+(\.\d+)*|repack|fitgirl|dodi|gog|codex|rune|tenoke|elamigos|portable|build\s*\d+)\b", " ", RegexOptions.IgnoreCase);
        s = s.Replace('_', ' ').Replace('.', ' ');
        s = Regex.Replace(s, @"\s{2,}", " ").Trim();
        return string.IsNullOrWhiteSpace(s) ? raw : s;
    }

    private void ExtractFallbackIcon(GameEntry game)
    {
        if (!string.IsNullOrEmpty(game.IconFile)) return;
        if (string.IsNullOrEmpty(game.ExePath) || !File.Exists(game.ExePath)) return;

        try
        {
            using var icon = Icon.ExtractAssociatedIcon(game.ExePath);
            if (icon == null) return;
            using var bmp = icon.ToBitmap();
            var fileName = $"icon_{game.Id}.png";
            var dest = Path.Combine(_store.CacheDir, fileName);
            bmp.Save(dest, ImageFormat.Png);
            game.IconFile = fileName;
        }
        catch { }
    }

    // ─── IShellLinkW COM P/Invoke for .lnk resolution ───────────────────────────
    [ComImport, Guid("00021401-0000-0000-C000-000000000046")]
    private class ShellLink { }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("000214F9-0000-0000-C000-000000000046")]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszFile, int cchMaxPath, IntPtr pfd, int fFlags);
        void GetIDList(out IntPtr ppidl);
        void SetIDList(IntPtr pidl);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszName, int cchMaxName);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszDir, int cchMaxPath);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszArgs, int cchMaxPath);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);
        void GetHotkey(out short pwHotkey);
        void SetHotkey(short wHotkey);
        void GetShowCmd(out int piShowCmd);
        void SetShowCmd(int iShowCmd);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszIconPath, int cchIconPath, out int piIcon);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, int dwReserved);
        void Resolve(IntPtr hwnd, int fFlags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("0000010b-0000-0000-C000-000000000046")]
    private interface IPersistFile
    {
        void GetClassID(out Guid pClassID);
        void IsDirty();
        void Load([In, MarshalAs(UnmanagedType.LPWStr)] string pszFileName, uint dwMode);
        void Save([In, MarshalAs(UnmanagedType.LPWStr)] string pszFileName, [In, MarshalAs(UnmanagedType.Bool)] bool fRemember);
        void SaveCompleted([In, MarshalAs(UnmanagedType.LPWStr)] string pszFileName);
        void GetCurFile([Out, MarshalAs(UnmanagedType.LPWStr)] out string ppszFileName);
    }

    private static string? ResolveLnkTarget(string lnkPath)
    {
        var link = (IShellLinkW)new ShellLink();
        ((IPersistFile)link).Load(lnkPath, 0);
        var sb = new StringBuilder(512);
        link.GetPath(sb, sb.Capacity, IntPtr.Zero, 0);
        return sb.ToString();
    }
}
