using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.Win32;

namespace NovaPlay.Services;

public record ClientGameItem(
    string AppId,
    string Title,
    string Source,
    bool IsInstalled,
    string CoverUrl,
    string HeaderUrl,
    double HoursPlayed,
    string? InstallUri
);

public record DownloadItem(
    string AppId,
    string Title,
    string Source,
    long BytesDownloaded,
    long BytesToDownload,
    double ProgressPct,
    double SpeedMBps,
    string Status,
    string HeaderUrl,
    bool IsActive,
    bool IsPaused,
    int EtaSeconds
);

public record DriveSpaceInfo(
    string Name,
    string Label,
    long FreeBytes,
    long TotalBytes,
    double UsedPct
);

public class ClientLibraryService
{
    private readonly HttpClient _http;
    private readonly Dictionary<string, (long AcfBytes, DateTime ChangedAt, long EstBytes, DateTime LastTick)> _dlTrack = new();
    private readonly HashSet<string> _activeWatchIds = new();
    private readonly Dictionary<string, long> _lastNicRx = new();
    private DateTime _lastNetTime;
    private double _smoothedNetMBps;
    private DateTime _lastStateSave;
    private static readonly string DlStateFile = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "NovaPlay", "cache", "downloads_state.json");

    private record SavedDlState(long AcfBytes, long EstBytes, long TotalBytes);

    public ClientLibraryService()
    {
        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) NovaPlay/1.0");
        LoadDlState();
    }

    private void LoadDlState()
    {
        try
        {
            if (!File.Exists(DlStateFile)) return;
            var map = JsonSerializer.Deserialize<Dictionary<string, SavedDlState>>(File.ReadAllText(DlStateFile));
            if (map == null) return;
            var now = DateTime.UtcNow;
            foreach (var kv in map)
                _dlTrack[kv.Key] = (kv.Value.AcfBytes, now, kv.Value.EstBytes, now);
        }
        catch { }
    }

    private void SaveDlState(Dictionary<string, SavedDlState> active)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(DlStateFile)!);
            File.WriteAllText(DlStateFile, JsonSerializer.Serialize(active));
        }
        catch { }
    }

    public static string? GetSteamPath()
    {
        var p = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath", null) as string
             ?? Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath", null) as string;
        return (!string.IsNullOrEmpty(p) && Directory.Exists(p)) ? p : null;
    }

    public static string? GetLocalSteamId64()
    {
        var activeUserObj = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam\ActiveProcess", "ActiveUser", null);
        if (activeUserObj is int u && u > 0)
            return (76561197960265728L + (uint)u).ToString();

        var steamPath = GetSteamPath();
        if (string.IsNullOrEmpty(steamPath)) return null;

        var vdf = Path.Combine(steamPath, "config", "loginusers.vdf");
        if (!File.Exists(vdf)) return null;

        try
        {
            var text = File.ReadAllText(vdf);
            var matches = Regex.Matches(text, "\"(7656119\\d{10})\"\\s*\\{([^\\}]*)\\}", RegexOptions.Singleline);
            string? bestId = null;
            long bestTs = -1;
            foreach (Match m in matches)
            {
                var id = m.Groups[1].Value;
                var block = m.Groups[2].Value;
                if (Regex.IsMatch(block, "\"MostRecent\"\\s+\"1\""))
                    return id;
                var tsM = Regex.Match(block, "\"timestamp\"\\s+\"(\\d+)\"");
                long ts = tsM.Success && long.TryParse(tsM.Groups[1].Value, out var v) ? v : 0;
                if (ts > bestTs) { bestTs = ts; bestId = id; }
            }
            return bestId;
        }
        catch { return null; }
    }

    private static List<string> GetSteamLibraryFolders()
    {
        var list = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var steamPath = GetSteamPath();
        if (string.IsNullOrEmpty(steamPath)) return list.ToList();

        try { list.Add(Path.GetFullPath(steamPath).TrimEnd('\\', '/')); } catch { list.Add(steamPath); }
        var vdfPath = Path.Combine(steamPath, "steamapps", "libraryfolders.vdf");
        if (File.Exists(vdfPath))
        {
            try
            {
                foreach (Match m in Regex.Matches(File.ReadAllText(vdfPath), "\"path\"\\s+\"([^\"]+)\""))
                {
                    var raw = m.Groups[1].Value.Replace("\\\\", "\\");
                    if (Directory.Exists(raw))
                    {
                        try { list.Add(Path.GetFullPath(raw).TrimEnd('\\', '/')); } catch { list.Add(raw); }
                    }
                }
            }
            catch { }
        }
        return list.ToList();
    }

    public async Task<(List<ClientGameItem> Games, string? Note)> GetSteamLibraryAsync(CancellationToken ct = default)
    {
        var installed = new Dictionary<string, (string Name, bool Ready)>(StringComparer.OrdinalIgnoreCase);
        foreach (var lib in GetSteamLibraryFolders())
        {
            var sa = Path.Combine(lib, "steamapps");
            if (!Directory.Exists(sa)) continue;
            foreach (var acf in Directory.EnumerateFiles(sa, "appmanifest_*.acf"))
            {
                try
                {
                    var txt = File.ReadAllText(acf);
                    var id = Regex.Match(txt, "\"appid\"\\s+\"(\\d+)\"").Groups[1].Value;
                    var name = Regex.Match(txt, "\"name\"\\s+\"([^\"]+)\"").Groups[1].Value;
                    var flags = Regex.Match(txt, "\"StateFlags\"\\s+\"(\\d+)\"").Groups[1].Value;
                    if (!string.IsNullOrEmpty(id) && id != "228980")
                        installed[id] = (name, flags == "4");
                }
                catch { }
            }
        }

        var result = new Dictionary<string, ClientGameItem>(StringComparer.OrdinalIgnoreCase);
        string? note = null;

        var steamId64 = GetLocalSteamId64();
        if (!string.IsNullOrEmpty(steamId64))
        {
            try
            {
                var xml = await _http.GetStringAsync($"https://steamcommunity.com/profiles/{steamId64}/games/?tab=all&xml=1", ct);
                var doc = XDocument.Parse(xml);
                var gameNodes = doc.Descendants("game").ToList();
                if (gameNodes.Count == 0)
                {
                    note = "Список игр в профиле Steam скрыт настройками приватности (показаны локально установленные).";
                }
                foreach (var g in gameNodes)
                {
                    var id = g.Element("appID")?.Value ?? "";
                    var name = g.Element("name")?.Value ?? "";
                    if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(name) || id == "228980") continue;
                    double hrs = double.TryParse(g.Element("hoursOnRecord")?.Value?.Replace(",", ""),
                        System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var h) ? h : 0;

                    bool isInst = installed.TryGetValue(id, out var inst) && inst.Ready;
                    result[id] = new ClientGameItem(
                        id, name, "Steam", isInst,
                        $"https://shared.fastly.steamstatic.com/store_item_assets/steam/apps/{id}/library_600x900_2x.jpg",
                        $"https://shared.fastly.steamstatic.com/store_item_assets/steam/apps/{id}/header.jpg",
                        hrs,
                        $"steam://install/{id}"
                    );
                }
            }
            catch
            {
                note = "Не удалось получить список игр с серверов Steam (показаны установленные игры).";
            }
        }
        else
        {
            note = "Аккаунт Steam не найден локально.";
        }

        foreach (var kv in installed)
        {
            if (!result.ContainsKey(kv.Key))
            {
                result[kv.Key] = new ClientGameItem(
                    kv.Key, kv.Value.Name, "Steam", kv.Value.Ready,
                    $"https://shared.fastly.steamstatic.com/store_item_assets/steam/apps/{kv.Key}/library_600x900_2x.jpg",
                    $"https://shared.fastly.steamstatic.com/store_item_assets/steam/apps/{kv.Key}/header.jpg",
                    0,
                    $"steam://install/{kv.Key}"
                );
            }
        }

        // Fallback: if online profile is private, read owned AppIDs from local Steam userdata (localconfig.vdf / sharedconfig.vdf)
        if (result.Count <= installed.Count)
        {
            var localAppIds = GetLocalOwnedSteamAppIds();
            var missing = localAppIds.Where(id => !result.ContainsKey(id)).Take(40).ToList();
            if (missing.Count > 0)
            {
                using var sem = new SemaphoreSlim(6);
                var tasks = missing.Select(async id =>
                {
                    await sem.WaitAsync(ct);
                    try
                    {
                        var json = await _http.GetStringAsync($"https://store.steampowered.com/api/appdetails?appids={id}&filters=basic", ct);
                        using var doc = JsonDocument.Parse(json);
                        if (doc.RootElement.TryGetProperty(id, out var el) &&
                            el.TryGetProperty("success", out var succ) && succ.GetBoolean() &&
                            el.TryGetProperty("data", out var data))
                        {
                            var type = data.TryGetProperty("type", out var tEl) ? tEl.GetString() : "";
                            var name = data.TryGetProperty("name", out var nEl) ? nEl.GetString() : "";
                            if (type == "game" && !string.IsNullOrEmpty(name))
                            {
                                lock (result)
                                {
                                    result[id] = new ClientGameItem(
                                        id, name, "Steam", false,
                                        $"https://shared.fastly.steamstatic.com/store_item_assets/steam/apps/{id}/library_600x900_2x.jpg",
                                        $"https://shared.fastly.steamstatic.com/store_item_assets/steam/apps/{id}/header.jpg",
                                        0,
                                        $"steam://install/{id}"
                                    );
                                }
                            }
                        }
                    }
                    catch { }
                    finally { sem.Release(); }
                }).ToList();
                await Task.WhenAll(tasks);
                if (result.Count > installed.Count) note = "Загружено из локального клиента Steam";
            }
        }

        return (result.Values.OrderBy(g => g.IsInstalled ? 1 : 0).ThenBy(g => g.Title).ToList(), note);
    }

    private static List<string> GetLocalOwnedSteamAppIds()
    {
        var ids = new HashSet<string>();
        var steamPath = GetSteamPath();
        if (string.IsNullOrEmpty(steamPath)) return ids.ToList();

        var ud = Path.Combine(steamPath, "userdata");
        if (!Directory.Exists(ud)) return ids.ToList();

        foreach (var userDir in Directory.EnumerateDirectories(ud))
        {
            foreach (var rel in new[] { Path.Combine("config", "localconfig.vdf"), Path.Combine("7", "remote", "sharedconfig.vdf") })
            {
                var file = Path.Combine(userDir, rel);
                if (!File.Exists(file)) continue;
                try
                {
                    var text = File.ReadAllText(file);
                    var appsMatch = Regex.Match(text, "\"apps\"\\s*\\{", RegexOptions.IgnoreCase);
                    if (!appsMatch.Success) continue;
                    var slice = text.Substring(appsMatch.Index, Math.Min(120_000, text.Length - appsMatch.Index));
                    foreach (Match m in Regex.Matches(slice, "\"(\\d{3,8})\"\\s*\\{"))
                    {
                        var id = m.Groups[1].Value;
                        if (id != "228980") ids.Add(id);
                    }
                }
                catch { }
            }
        }
        return ids.ToList();
    }

    public List<ClientGameItem> GetEpicLibrary()
    {
        var list = new List<ClientGameItem>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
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
                        var name = root.TryGetProperty("DisplayName", out var dn) ? dn.GetString() : null;
                        var appName = root.TryGetProperty("AppName", out var an) ? an.GetString() : null;
                        var ns = root.TryGetProperty("CatalogNamespace", out var cn) ? cn.GetString() : null;
                        var itemId = root.TryGetProperty("CatalogItemId", out var ci) ? ci.GetString() : null;
                        if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(appName)) continue;

                        seen.Add(appName);
                        var uri = $"com.epicgames.launcher://apps/{ns}%3A{itemId}%3A{appName}?action=install";
                        list.Add(new ClientGameItem(appName, name, "Epic", true, "", "", 0, uri));
                    }
                    catch { }
                }
            }

            // Support Epic Games Launcher v2 (AppData\Local\com.epicgames.eglv2)
            var eglV2 = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "com.epicgames.eglv2");
            if (Directory.Exists(eglV2))
            {
                var installedItems = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
                var instFile = Path.Combine(eglV2, "installations.jsonl");
                if (File.Exists(instFile))
                {
                    foreach (var line in File.ReadLines(instFile))
                    {
                        if (string.IsNullOrWhiteSpace(line)) continue;
                        try
                        {
                            using var ldoc = JsonDocument.Parse(line);
                            var lr = ldoc.RootElement;
                            if (!lr.TryGetProperty("itemId", out var iidEl)) continue;
                            var iid = iidEl.GetString() ?? "";
                            var complete = lr.TryGetProperty("complete", out var cEl) && cEl.GetBoolean();
                            var dir = lr.TryGetProperty("dir", out var dEl) ? dEl.GetString() : null;
                            installedItems[iid] = complete && !string.IsNullOrEmpty(dir) && Directory.Exists(dir);
                        }
                        catch { }
                    }
                }

                var catFile = Path.Combine(eglV2, "cache", "prod", "catalog-cache.json");
                if (File.Exists(catFile))
                {
                    using var cdoc = JsonDocument.Parse(File.ReadAllText(catFile));
                    if (cdoc.RootElement.TryGetProperty("items", out var itemsEl) && itemsEl.ValueKind == JsonValueKind.Object)
                    {
                        foreach (var prop in itemsEl.EnumerateObject())
                        {
                            try
                            {
                                if (!prop.Value.TryGetProperty("item", out var it)) continue;
                                var ns = it.TryGetProperty("namespace", out var nEl) ? nEl.GetString() ?? "" : "";
                                if (string.Equals(ns, "ue", StringComparison.OrdinalIgnoreCase)) continue;

                                bool isGame = false;
                                if (it.TryGetProperty("categories", out var cats) && cats.ValueKind == JsonValueKind.Array)
                                {
                                    foreach (var c in cats.EnumerateArray())
                                    {
                                        var cp = c.TryGetProperty("path", out var pEl) ? pEl.GetString() ?? "" : "";
                                        if (cp.Equals("games", StringComparison.OrdinalIgnoreCase)) isGame = true;
                                    }
                                }
                                if (!isGame) continue;

                                var itemId = it.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? prop.Name : prop.Name;
                                var title = it.TryGetProperty("title", out var tEl) ? tEl.GetString() ?? "" : "";
                                if (string.IsNullOrEmpty(title)) continue;

                                string appName = itemId;
                                if (it.TryGetProperty("releaseInfo", out var ri) && ri.ValueKind == JsonValueKind.Array && ri.GetArrayLength() > 0)
                                    appName = ri[0].TryGetProperty("appId", out var aEl) ? aEl.GetString() ?? itemId : itemId;

                                if (!seen.Add(appName)) continue;

                                string cover = "", header = "";
                                if (it.TryGetProperty("keyImages", out var imgs) && imgs.ValueKind == JsonValueKind.Array)
                                {
                                    foreach (var img in imgs.EnumerateArray())
                                    {
                                        var typ = img.TryGetProperty("type", out var tyEl) ? tyEl.GetString() ?? "" : "";
                                        var url = img.TryGetProperty("url", out var uEl) ? uEl.GetString() ?? "" : "";
                                        if (typ == "DieselGameBoxTall" && string.IsNullOrEmpty(cover)) cover = url;
                                        if (typ == "DieselGameBox" && string.IsNullOrEmpty(header)) header = url;
                                    }
                                }

                                bool isInstalled = installedItems.TryGetValue(itemId, out var inst) && inst;
                                var uri = $"com.epicgames.launcher://apps/{ns}%3A{itemId}%3A{appName}?action={(isInstalled ? "launch&silent=true" : "install")}";
                                list.Add(new ClientGameItem(appName, title, "Epic", isInstalled, cover, header, 0, uri));
                            }
                            catch { }
                        }
                    }
                }
            }
        }
        catch { }
        return list.OrderByDescending(g => g.IsInstalled).ThenBy(g => g.Title).ToList();
    }

    public List<ClientGameItem> GetGogLibrary()
    {
        var list = new List<ClientGameItem>();
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WOW6432Node\GOG.com\Games");
            if (key == null) return list;
            foreach (var subName in key.GetSubKeyNames())
            {
                using var sub = key.OpenSubKey(subName);
                var name = sub?.GetValue("gameName") as string;
                if (!string.IsNullOrEmpty(name))
                    list.Add(new ClientGameItem(subName, name, "GOG", true, "", "", 0, null));
            }
        }
        catch { }
        return list;
    }

    public void StartDownload(string source, string appId, string? installUri)
    {
        if (source == "Steam")
        {
            _activeWatchIds.Add(appId);
            Process.Start(new ProcessStartInfo { FileName = $"steam://install/{appId}", UseShellExecute = true });
        }
        else if (!string.IsNullOrEmpty(installUri))
        {
            Process.Start(new ProcessStartInfo { FileName = installUri, UseShellExecute = true });
        }
    }

    public void ResumeDownload(string appId)
    {
        if (string.IsNullOrEmpty(appId)) return;
        _activeWatchIds.Add(appId);
        Process.Start(new ProcessStartInfo { FileName = $"steam://run/{appId}", UseShellExecute = true });
    }

    public void OpenSteamDownloads()
    {
        Process.Start(new ProcessStartInfo { FileName = "steam://open/downloads", UseShellExecute = true });
    }

    public Dictionary<string, (string Dir, string ExePath)> GetEpicInstallPaths()
    {
        var map = new Dictionary<string, (string Dir, string ExePath)>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var eglV2 = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "com.epicgames.eglv2");
            var instFile = Path.Combine(eglV2, "installations.jsonl");
            if (File.Exists(instFile))
            {
                var latest = new Dictionary<string, (bool Complete, string Dir, string ItemId, string ArtifactId, string Exe)>(StringComparer.OrdinalIgnoreCase);
                foreach (var line in File.ReadLines(instFile))
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    try
                    {
                        using var doc = JsonDocument.Parse(line);
                        var r = doc.RootElement;
                        var instId = r.TryGetProperty("installationId", out var ii) ? ii.GetString() : null;
                        if (string.IsNullOrEmpty(instId)) continue;
                        var complete = r.TryGetProperty("complete", out var c) && c.GetBoolean();
                        var dir = r.TryGetProperty("dir", out var d) ? d.GetString() ?? "" : "";
                        var itemId = r.TryGetProperty("itemId", out var it) ? it.GetString() ?? "" : "";
                        var artId = r.TryGetProperty("artifactId", out var a) ? a.GetString() ?? "" : "";
                        var exe = r.TryGetProperty("launchExecutable", out var e) ? e.GetString() ?? "" : "";
                        latest[instId] = (complete, dir, itemId, artId, exe);
                    }
                    catch { }
                }
                foreach (var v in latest.Values)
                {
                    if (!v.Complete || string.IsNullOrEmpty(v.Dir) || !Directory.Exists(v.Dir)) continue;
                    var fullExe = !string.IsNullOrEmpty(v.Exe) ? Path.Combine(v.Dir, v.Exe.Replace('/', '\\')) : "";
                    if (!string.IsNullOrEmpty(v.ArtifactId)) map[v.ArtifactId] = (v.Dir, fullExe);
                    if (!string.IsNullOrEmpty(v.ItemId)) map[v.ItemId] = (v.Dir, fullExe);
                }
            }
        }
        catch { }
        return map;
    }

    public HashSet<string> GetInstalledSteamAppIds()
    {
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var lib in GetSteamLibraryFolders())
            {
                var sa = Path.Combine(lib, "steamapps");
                if (!Directory.Exists(sa)) continue;
                foreach (var acf in Directory.EnumerateFiles(sa, "appmanifest_*.acf"))
                {
                    try
                    {
                        var txt = File.ReadAllText(acf);
                        var flags = Regex.Match(txt, "\"StateFlags\"\\s+\"(\\d+)\"").Groups[1].Value;
                        if (flags == "4")
                        {
                            var id = Regex.Match(txt, "\"appid\"\\s+\"(\\d+)\"").Groups[1].Value;
                            if (!string.IsNullOrEmpty(id)) ids.Add(id);
                        }
                    }
                    catch { }
                }
            }
        }
        catch { }
        return ids;
    }

    public List<DriveSpaceInfo> GetDriveSpaces()
    {
        var list = new List<DriveSpaceInfo>();
        try
        {
            foreach (var d in DriveInfo.GetDrives())
            {
                if (!d.IsReady || d.DriveType != DriveType.Fixed) continue;
                var total = d.TotalSize;
                var free = d.AvailableFreeSpace;
                var usedPct = total > 0 ? Math.Round((total - free) * 100.0 / total, 1) : 0;
                list.Add(new DriveSpaceInfo(
                    d.Name.TrimEnd('\\'),
                    d.VolumeLabel ?? "",
                    free,
                    total,
                    usedPct
                ));
            }
        }
        catch { }
        return list;
    }

    private static (string? ActiveAppId, double LogSpeedMBps, HashSet<string> PausedIds) ReadSteamLogState()
    {
        var paused = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? activeId = null;
        double speedMBps = 0;

        var steamPath = GetSteamPath();
        if (string.IsNullOrEmpty(steamPath)) return (activeId, speedMBps, paused);

        var logPath = Path.Combine(steamPath, "logs", "content_log.txt");
        if (!File.Exists(logPath)) return (activeId, speedMBps, paused);

        try
        {
            using var fs = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            const int maxTail = 48 * 1024;
            if (fs.Length > maxTail) fs.Seek(-maxTail, SeekOrigin.End);
            using var sr = new StreamReader(fs);
            var text = sr.ReadToEnd();
            var lines = text.Split('\n');

            var appStates = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var raw in lines)
            {
                var line = raw.Trim();
                if (line.Length == 0) continue;

                var rateM = Regex.Match(line, @"Current download rate:\s*([\d.]+)\s*Mbps", RegexOptions.IgnoreCase);
                if (rateM.Success && double.TryParse(rateM.Groups[1].Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var mbps))
                    speedMBps = Math.Round(mbps / 8.0, 2);

                var connRateM = Regex.Match(line, @"now\s+([\d.]+)\)", RegexOptions.IgnoreCase);
                if (connRateM.Success && line.Contains("download connections", StringComparison.OrdinalIgnoreCase) &&
                    double.TryParse(connRateM.Groups[1].Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var connMbps))
                    speedMBps = Math.Round(connMbps / 8.0, 2);

                var appM = Regex.Match(line, @"AppID\s+(\d+)\s+(?:App update changed|state changed|update canceled)\s*:\s*(.+)$", RegexOptions.IgnoreCase);
                if (appM.Success)
                    appStates[appM.Groups[1].Value] = appM.Groups[2].Value;
            }

            foreach (var kv in appStates)
            {
                var st = kv.Value;
                if (st.Contains("Downloading", StringComparison.OrdinalIgnoreCase) &&
                    !st.Contains("Stopping", StringComparison.OrdinalIgnoreCase) &&
                    !st.Contains("None", StringComparison.OrdinalIgnoreCase) &&
                    !st.Contains("Suspended", StringComparison.OrdinalIgnoreCase))
                {
                    activeId = kv.Key;
                }
                else if (st.Contains("Suspended", StringComparison.OrdinalIgnoreCase) || st.Contains("Paused", StringComparison.OrdinalIgnoreCase))
                {
                    paused.Add(kv.Key);
                }
            }

            if (activeId == null) speedMBps = 0;
        }
        catch { }

        return (activeId, speedMBps, paused);
    }

    private static bool IsPhysicalNic(NetworkInterface ni)
    {
        if (ni.OperationalStatus != OperationalStatus.Up) return false;
        if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
            ni.NetworkInterfaceType == NetworkInterfaceType.Tunnel ||
            (int)ni.NetworkInterfaceType == 53) return false; // PropVirtual
        var text = $"{ni.Name} {ni.Description}";
        if (text.Contains("Tunnel", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("Happ", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("Wintun", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("TAP-", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("VPN", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("Virtual", StringComparison.OrdinalIgnoreCase))
            return false;
        return true;
    }

    private double GetRealtimeNetworkMBps(DateTime now)
    {
        try
        {
            double dt = _lastNetTime != default ? (now - _lastNetTime).TotalSeconds : 0;
            long maxDelta = -1;

            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (!IsPhysicalNic(ni)) continue;
                var rx = ni.GetIPv4Statistics().BytesReceived;
                if (_lastNicRx.TryGetValue(ni.Id, out var prevRx) && dt >= 0.3 && rx >= prevRx)
                {
                    var d = rx - prevRx;
                    if (d > maxDelta) maxDelta = d;
                }
                if (dt >= 0.3 || !_lastNicRx.ContainsKey(ni.Id))
                    _lastNicRx[ni.Id] = rx;
            }

            if (dt >= 0.3 && maxDelta >= 0)
            {
                // Steam displays decimal MB/s (1,000,000 bytes/s) of payload (~96% of raw IPv4 Rx)
                var raw = (maxDelta * 0.96) / 1_000_000.0 / dt;
                _smoothedNetMBps = _smoothedNetMBps <= 0.01 ? raw : (raw * 0.65 + _smoothedNetMBps * 0.35);
                _lastNetTime = now;
            }
            else if (_lastNetTime == default)
            {
                _lastNetTime = now;
            }
        }
        catch { }
        return Math.Round(Math.Max(0, _smoothedNetMBps), 1);
    }

    public List<DownloadItem> PollDownloads()
    {
        var list = new List<DownloadItem>();
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var stateToSave = new Dictionary<string, SavedDlState>();
        var now = DateTime.UtcNow;
        var netMBps = GetRealtimeNetworkMBps(now);
        var (activeAppId, logSpeedMBps, pausedIds) = ReadSteamLogState();

        foreach (var lib in GetSteamLibraryFolders())
        {
            var sa = Path.Combine(lib, "steamapps");
            if (!Directory.Exists(sa)) continue;

            foreach (var acf in Directory.EnumerateFiles(sa, "appmanifest_*.acf"))
            {
                try
                {
                    var txt = File.ReadAllText(acf);
                    var id = Regex.Match(txt, "\"appid\"\\s+\"(\\d+)\"").Groups[1].Value;
                    if (string.IsNullOrEmpty(id) || !seenIds.Add(id)) continue;

                    var name = Regex.Match(txt, "\"name\"\\s+\"([^\"]+)\"").Groups[1].Value;
                    var flags = Regex.Match(txt, "\"StateFlags\"\\s+\"(\\d+)\"").Groups[1].Value;
                    long.TryParse(Regex.Match(txt, "\"BytesDownloaded\"\\s+\"(\\d+)\"").Groups[1].Value, out long acfDl);
                    long.TryParse(Regex.Match(txt, "\"BytesToDownload\"\\s+\"(\\d+)\"").Groups[1].Value, out long tot);

                    bool isDownloading = flags != "4" || (tot > 0 && acfDl < tot);
                    bool isWatched = _activeWatchIds.Contains(id);
                    if (!isDownloading && !isWatched) continue;

                    bool isActive = string.Equals(id, activeAppId, StringComparison.OrdinalIgnoreCase);
                    bool isPaused = !isActive && pausedIds.Contains(id);
                    double speed = isActive ? (netMBps >= 0.05 ? netMBps : logSpeedMBps) : 0;

                    long dl = acfDl;
                    if (_dlTrack.TryGetValue(id, out var prev))
                    {
                        if (acfDl > prev.AcfBytes)
                        {
                            dl = Math.Max(acfDl, prev.EstBytes);
                            _dlTrack[id] = (acfDl, now, dl, now);
                        }
                        else if (isActive && speed > 0 && tot > 0)
                        {
                            var dt = Math.Clamp((now - prev.LastTick).TotalSeconds, 0, 3.0);
                            var est = Math.Min(tot, Math.Max(acfDl, prev.EstBytes) + (long)(speed * 1_000_000.0 * dt));
                            dl = Math.Max(acfDl, est);
                            _dlTrack[id] = (acfDl, prev.ChangedAt, dl, now);
                        }
                        else
                        {
                            dl = Math.Max(acfDl, prev.EstBytes);
                            _dlTrack[id] = (acfDl, prev.ChangedAt, dl, now);
                        }
                    }
                    else
                    {
                        _dlTrack[id] = (acfDl, now, acfDl, now);
                    }

                    if (flags != "4" && tot > 0)
                        stateToSave[id] = new SavedDlState(acfDl, dl, tot);

                    double pct = tot > 0 ? Math.Clamp(dl * 100.0 / tot, 0, 100) : (flags == "4" ? 100 : 0);
                    int eta = (isActive && speed > 0.05 && tot > dl) ? (int)((tot - dl) / (speed * 1_000_000.0)) : 0;

                    string status = flags == "4"
                        ? "Установлена ✔"
                        : isActive ? "Загрузка..."
                        : (tot > 0 && dl >= tot) ? "Распаковка..."
                        : isPaused ? "Приостановлено"
                        : "В очереди";

                    var header = $"https://shared.akamai.steamstatic.com/store_item_assets/steam/apps/{id}/header.jpg";
                    list.Add(new DownloadItem(id, name, "Steam", dl, tot, Math.Round(pct, 1), Math.Round(speed, 1), status, header, isActive, isPaused, eta));
                }
                catch { }
            }
        }

        // Show queued Steam downloads that haven't created an .acf yet
        foreach (var id in _activeWatchIds)
        {
            if (seenIds.Add(id))
            {
                var header = $"https://shared.akamai.steamstatic.com/store_item_assets/steam/apps/{id}/header.jpg";
                list.Add(new DownloadItem(id, $"Steam App {id}", "Steam", 0, 0, 0, 0, "Ожидание ответа Steam...", header, false, false, 0));
            }
        }

        if ((now - _lastStateSave).TotalSeconds >= 3)
        {
            _lastStateSave = now;
            SaveDlState(stateToSave);
        }

        return list
            .OrderByDescending(d => d.IsActive)
            .ThenBy(d => d.Status.Contains('✔') ? 2 : d.IsPaused ? 1 : 0)
            .ThenByDescending(d => d.BytesToDownload)
            .ToList();
    }
}
