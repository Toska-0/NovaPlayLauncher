using System.Drawing;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.Win32;
using NovaPlay.Models;

namespace NovaPlay.Services;

public record SteamSearchResult(string AppId, string Name, string TinyImage);
public record GameNewsItem(string Title, string Date, string Summary, string Url);

public class MetadataFetcher
{
    private readonly LibraryStore _store;
    private readonly HttpClient _http;

    public MetadataFetcher(LibraryStore store)
    {
        _store = store;
        _http = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(6)
        };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) NovaPlay/1.0");
    }

    public async Task<List<SteamSearchResult>> SearchSteamAsync(string query, CancellationToken ct = default)
    {
        var list = new List<SteamSearchResult>();
        if (string.IsNullOrWhiteSpace(query)) return list;

        try
        {
            var url = $"https://store.steampowered.com/api/storesearch/?term={Uri.EscapeDataString(query)}&l=english&cc=us";
            var json = await _http.GetStringAsync(url, ct);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in items.EnumerateArray())
                {
                    var id = item.TryGetProperty("id", out var idEl) ? idEl.GetInt64().ToString() : "";
                    var name = item.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? "" : "";
                    var img = item.TryGetProperty("tiny_image", out var iEl) ? iEl.GetString() ?? "" : "";
                    if (!string.IsNullOrEmpty(id) && !string.IsNullOrEmpty(name))
                        list.Add(new SteamSearchResult(id, name, img));
                }
            }
        }
        catch { }

        return list;
    }

    private static List<string> BuildSearchCandidates(GameEntry game)
    {
        var candidates = new List<string>();
        void Add(string? q)
        {
            if (string.IsNullOrWhiteSpace(q)) return;
            var trimmed = q.Trim();
            if (trimmed.Length >= 2 && !candidates.Contains(trimmed, StringComparer.OrdinalIgnoreCase))
                candidates.Add(trimmed);
        }

        Add(game.Title);

        if (!string.IsNullOrEmpty(game.ExePath))
        {
            var exeName = Path.GetFileNameWithoutExtension(game.ExePath);
            Add(GameScanner.CleanExeTitle(exeName));

            var dir = Path.GetDirectoryName(game.ExePath);
            if (!string.IsNullOrEmpty(dir))
            {
                var dirName = Path.GetFileName(dir);
                if (!dirName.Equals("bin", StringComparison.OrdinalIgnoreCase) &&
                    !dirName.Equals("x64", StringComparison.OrdinalIgnoreCase) &&
                    !dirName.Equals("Win64", StringComparison.OrdinalIgnoreCase))
                {
                    Add(GameScanner.CleanGameTitle(dirName));
                }
            }
        }

        // Fallback: first 2-3 words of Title if it's long
        var words = game.Title.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length > 3)
            Add(string.Join(' ', words.Take(3)));

        return candidates;
    }

    private static string NormalizeTitle(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return "";
        var chars = s.ToLowerInvariant().Where(c => char.IsLetterOrDigit(c) || char.IsWhiteSpace(c)).ToArray();
        return Regex.Replace(new string(chars), @"\s+", " ").Trim();
    }

    private static SteamSearchResult? FindBestSteamMatch(List<SteamSearchResult> results, string query)
    {
        if (results.Count == 0) return null;
        var normQ = NormalizeTitle(query);
        if (string.IsNullOrEmpty(normQ)) return null;

        var exact = results.FirstOrDefault(r => NormalizeTitle(r.Name) == normQ);
        if (exact != null) return exact;

        var qTokens = normQ.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet();
        if (qTokens.Count == 0) return null;

        SteamSearchResult? best = null;
        double bestScore = 0;
        foreach (var r in results)
        {
            var rTokens = NormalizeTitle(r.Name).Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet();
            if (rTokens.Count == 0) continue;
            int inter = qTokens.Count(t => rTokens.Contains(t));
            double score = (double)inter / Math.Max(qTokens.Count, rTokens.Count);
            if (score >= 0.75 && score > bestScore)
            {
                bestScore = score;
                best = r;
            }
        }
        return best;
    }

    public async Task<bool> FetchForGameAsync(GameEntry game, bool force = false, CancellationToken ct = default)
    {
        if (game.MetadataFetched && game.AchievementsFetched && !force && !string.IsNullOrEmpty(game.CoverFile))
            return false;

        try
        {
            if (game.MetadataFetched && !game.AchievementsFetched && !force && !string.IsNullOrEmpty(game.SteamAppId))
            {
                await FetchAppDetailsAsync(game, game.SteamAppId, "russian", ct);
                await FetchSteamUserAchievementsAsync(game, game.SteamAppId, ct);
                game.AchievementsFetched = true;
                _store.UpdateGame(game);
                return true;
            }
            if (string.IsNullOrEmpty(game.SteamAppId))
            {
                foreach (var query in BuildSearchCandidates(game))
                {
                    var results = await SearchSteamAsync(query, ct);
                    var match = FindBestSteamMatch(results, query);
                    if (match != null)
                    {
                        game.SteamAppId = match.AppId;
                        break;
                    }
                }
            }

            if (string.IsNullOrEmpty(game.SteamAppId))
            {
                game.MetadataFetched = true;
                _store.UpdateGame(game);
                return false;
            }

            var appId = game.SteamAppId;
            await FetchAppDetailsAsync(game, appId, "russian", ct);
            if (string.IsNullOrWhiteSpace(game.ShortDescription))
            {
                await FetchAppDetailsAsync(game, appId, "english", ct);
            }
            await FetchSteamUserAchievementsAsync(game, appId, ct);
            await FetchHltbAsync(game, ct);

            // Download artwork from Steam CDN
            var cdnBases = new[]
            {
                $"https://shared.fastly.steamstatic.com/store_item_assets/steam/apps/{appId}",
                $"https://cdn.cloudflare.steamstatic.com/steam/apps/{appId}"
            };

            var coverTask = DownloadFirstAvailableAsync(
                new[]
                {
                    $"{cdnBases[0]}/library_600x900_2x.jpg",
                    $"{cdnBases[0]}/library_600x900.jpg",
                    $"{cdnBases[1]}/library_600x900_2x.jpg",
                    $"{cdnBases[0]}/header.jpg"
                },
                $"cover_{appId}.jpg",
                ct);

            var heroTask = DownloadFirstAvailableAsync(
                new[]
                {
                    $"{cdnBases[0]}/library_hero.jpg",
                    $"{cdnBases[1]}/library_hero.jpg",
                    $"{cdnBases[0]}/header.jpg"
                },
                $"hero_{appId}.jpg",
                ct);

            var logoTask = DownloadFirstAvailableAsync(
                new[]
                {
                    $"{cdnBases[0]}/logo.png",
                    $"{cdnBases[1]}/logo.png"
                },
                $"logo_{appId}.png",
                ct);

            var headerTask = DownloadFirstAvailableAsync(
                new[]
                {
                    $"{cdnBases[0]}/header.jpg",
                    $"{cdnBases[1]}/header.jpg"
                },
                $"header_{appId}.jpg",
                ct);

            await Task.WhenAll(coverTask, heroTask, logoTask, headerTask);
            game.CoverFile = coverTask.Result ?? game.CoverFile;
            game.HeroFile = heroTask.Result ?? game.HeroFile;
            game.LogoFile = logoTask.Result ?? game.LogoFile;
            game.HeaderFile = headerTask.Result ?? game.HeaderFile;

            // Compute vibrant accent color from hero or cover
            var colorSource = game.HeroFile ?? game.CoverFile;
            if (!string.IsNullOrEmpty(colorSource))
            {
                var fullPath = Path.Combine(_store.CacheDir, colorSource);
                if (File.Exists(fullPath))
                {
                    game.AccentColor = ExtractVibrantColor(fullPath);
                }
            }

            game.MetadataFetched = true;
            game.AchievementsFetched = true;
            game.TrailerFetched = true;
            _store.UpdateGame(game);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private async Task FetchAppDetailsAsync(GameEntry game, string appId, string lang, CancellationToken ct)
    {
        try
        {
            var url = $"https://store.steampowered.com/api/appdetails?appids={appId}&l={lang}";
            var json = await _http.GetStringAsync(url, ct);
            using var doc = JsonDocument.Parse(json);

            if (!doc.RootElement.TryGetProperty(appId, out var appEl)) return;
            if (!appEl.TryGetProperty("success", out var succ) || !succ.GetBoolean()) return;
            if (!appEl.TryGetProperty("data", out var data)) return;

            if (string.IsNullOrWhiteSpace(game.ShortDescription) && data.TryGetProperty("short_description", out var sd))
                game.ShortDescription = CleanHtml(sd.GetString() ?? "");

            if (string.IsNullOrWhiteSpace(game.Description) && data.TryGetProperty("detailed_description", out var dd))
                game.Description = CleanHtml(dd.GetString() ?? "");

            if (string.IsNullOrWhiteSpace(game.Description))
                game.Description = game.ShortDescription;

            if (data.TryGetProperty("developers", out var devs) && devs.ValueKind == JsonValueKind.Array)
                game.Developer = string.Join(", ", devs.EnumerateArray().Select(x => x.GetString()).Where(x => !string.IsNullOrEmpty(x)));

            if (data.TryGetProperty("publishers", out var pubs) && pubs.ValueKind == JsonValueKind.Array)
                game.Publisher = string.Join(", ", pubs.EnumerateArray().Select(x => x.GetString()).Where(x => !string.IsNullOrEmpty(x)));

            if (data.TryGetProperty("release_date", out var rd) && rd.TryGetProperty("date", out var rdDate))
                game.ReleaseDate = rdDate.GetString() ?? game.ReleaseDate;

            if (data.TryGetProperty("genres", out var genres) && genres.ValueKind == JsonValueKind.Array)
            {
                var gList = genres.EnumerateArray()
                    .Select(x => x.TryGetProperty("description", out var d) ? d.GetString() : null)
                    .Where(x => !string.IsNullOrEmpty(x))
                    .Cast<string>()
                    .Take(4)
                    .ToList();
                if (gList.Count > 0) game.Genres = gList;
            }

            if (data.TryGetProperty("metacritic", out var mc) && mc.TryGetProperty("score", out var score))
                game.MetacriticScore = score.GetInt32();

            if (string.IsNullOrEmpty(game.TrailerUrl) && data.TryGetProperty("movies", out var movies) && movies.ValueKind == JsonValueKind.Array)
            {
                foreach (var mov in movies.EnumerateArray())
                {
                    if (mov.TryGetProperty("mp4", out var mp4))
                    {
                        if (mp4.TryGetProperty("480", out var m480)) { game.TrailerUrl = m480.GetString(); break; }
                        if (mp4.TryGetProperty("max", out var mmax)) { game.TrailerUrl = mmax.GetString(); break; }
                    }
                    if (mov.TryGetProperty("hls_h264", out var hls) && !string.IsNullOrEmpty(hls.GetString()))
                    {
                        game.TrailerUrl = hls.GetString();
                        break;
                    }
                }
            }

            if (data.TryGetProperty("achievements", out var ach))
            {
                if (ach.TryGetProperty("total", out var totEl) && totEl.ValueKind == JsonValueKind.Number)
                    game.TotalAchievements = totEl.GetInt32();

                if (game.Achievements.Count == 0 && ach.TryGetProperty("highlighted", out var hl) && hl.ValueKind == JsonValueKind.Array)
                {
                    var items = new List<AchievementItem>();
                    foreach (var item in hl.EnumerateArray())
                    {
                        var aName = item.TryGetProperty("name", out var nEl) ? nEl.GetString() ?? "" : "";
                        var aPath = item.TryGetProperty("path", out var pEl) ? pEl.GetString() ?? "" : "";
                        if (!string.IsNullOrEmpty(aName))
                            items.Add(new AchievementItem { Name = aName, IconUrl = aPath, Unlocked = false });
                    }
                    if (items.Count > 0) game.Achievements = items;
                }
            }
        }
        catch { }
    }

    public async Task<List<GameNewsItem>> FetchNewsAsync(string? appId, CancellationToken ct = default)
    {
        var list = new List<GameNewsItem>();
        if (string.IsNullOrEmpty(appId)) return list;
        try
        {
            var url = $"https://api.steampowered.com/ISteamNews/GetNewsForApp/v2/?appid={appId}&count=5&maxlength=240";
            var json = await _http.GetStringAsync(url, ct);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("appnews", out var an) &&
                an.TryGetProperty("newsitems", out var items) &&
                items.ValueKind == JsonValueKind.Array)
            {
                foreach (var it in items.EnumerateArray())
                {
                    var title = it.TryGetProperty("title", out var tEl) ? tEl.GetString() ?? "" : "";
                    var contents = it.TryGetProperty("contents", out var cEl) ? CleanHtml(cEl.GetString() ?? "") : "";
                    var link = it.TryGetProperty("url", out var uEl) ? uEl.GetString() ?? "" : "";
                    var ts = it.TryGetProperty("date", out var dEl) ? dEl.GetInt64() : 0;
                    var date = ts > 0 ? DateTimeOffset.FromUnixTimeSeconds(ts).LocalDateTime.ToString("dd.MM.yyyy") : "";
                    if (!string.IsNullOrEmpty(title))
                        list.Add(new GameNewsItem(title, date, contents, link));
                }
            }
        }
        catch { }
        return list;
    }

    public async Task<List<string>> FetchScreenshotsAsync(GameEntry game, CancellationToken ct = default)
    {
        var urls = new List<string>();

        // 1. Local Steam screenshots (userdata\*\760\remote\{appId}\screenshots)
        if (!string.IsNullOrEmpty(game.SteamAppId))
        {
            try
            {
                var steamPath = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath", null) as string;
                if (!string.IsNullOrEmpty(steamPath))
                {
                    var userData = Path.Combine(steamPath, "userdata");
                    if (Directory.Exists(userData))
                    {
                        foreach (var uDir in Directory.EnumerateDirectories(userData))
                        {
                            var shotDir = Path.Combine(uDir, "760", "remote", game.SteamAppId, "screenshots");
                            if (!Directory.Exists(shotDir)) continue;
                            foreach (var file in Directory.EnumerateFiles(shotDir).Where(f =>
                                f.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) ||
                                f.EndsWith(".png", StringComparison.OrdinalIgnoreCase)).Take(8))
                            {
                                var cacheName = $"shot_{game.Id}_{Path.GetFileName(file)}";
                                var dest = Path.Combine(_store.CacheDir, cacheName);
                                if (!File.Exists(dest)) File.Copy(file, dest, true);
                                urls.Add($"https://cache.novaplay/{Uri.EscapeDataString(cacheName)}");
                            }
                        }
                    }
                }
            }
            catch { }
        }

        // 2. Steam Store official screenshots
        if (!string.IsNullOrEmpty(game.SteamAppId))
        {
            try
            {
                var url = $"https://store.steampowered.com/api/appdetails?appids={game.SteamAppId}&l=russian";
                var json = await _http.GetStringAsync(url, ct);
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty(game.SteamAppId, out var appEl) &&
                    appEl.TryGetProperty("data", out var data) &&
                    data.TryGetProperty("screenshots", out var shots) &&
                    shots.ValueKind == JsonValueKind.Array)
                {
                    foreach (var s in shots.EnumerateArray().Take(8))
                    {
                        if (s.TryGetProperty("path_full", out var pf) && !string.IsNullOrEmpty(pf.GetString()))
                            urls.Add(pf.GetString()!);
                    }
                }
            }
            catch { }
        }

        return urls.Distinct().ToList();
    }

    public async Task<string?> FetchTrailerAsync(GameEntry game, CancellationToken ct = default)
    {
        if (game.TrailerFetched && !string.IsNullOrEmpty(game.TrailerUrl))
            return game.TrailerUrl;

        try
        {
            // If local game without SteamAppId, search internet by title/exe name
            if (string.IsNullOrEmpty(game.SteamAppId))
            {
                foreach (var query in BuildSearchCandidates(game))
                {
                    var results = await SearchSteamAsync(query, ct);
                    var match = FindBestSteamMatch(results, query);
                    if (match != null)
                    {
                        game.SteamAppId = match.AppId;
                        break;
                    }
                }
            }

            if (!string.IsNullOrEmpty(game.SteamAppId))
            {
                await FetchAppDetailsAsync(game, game.SteamAppId, "english", ct);
            }
        }
        catch { }

        game.TrailerFetched = true;
        _store.UpdateGame(game);
        return game.TrailerUrl;
    }

    public async Task<string?> FetchThemeMusicAsync(GameEntry game, CancellationToken ct = default)
    {
        if (game.ThemeFetched && !string.IsNullOrEmpty(game.ThemeFile))
        {
            var existing = Path.Combine(_store.CacheDir, game.ThemeFile);
            if (File.Exists(existing)) return game.ThemeFile;
        }

        try
        {
            var clean = Regex.Replace(game.Title, @"[®™©]|\b(Enhanced|Definitive|Edition|GOTY|Remastered|Director's Cut)\b", "", RegexOptions.IgnoreCase);
            clean = Regex.Replace(clean, @"\s{2,}", " ").Trim();
            if (clean.Length < 2)
            {
                game.ThemeFetched = true;
                _store.UpdateGame(game);
                return null;
            }

            var keywords = clean.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Where(w => w.Length >= 3)
                .ToList();

            string? previewUrl = null;
            foreach (var suffix in new[] { "soundtrack", "main theme" })
            {
                var url = $"https://itunes.apple.com/search?term={Uri.EscapeDataString($"{clean} {suffix}")}&media=music&entity=song&limit=5";
                var json = await _http.GetStringAsync(url, ct);
                using var doc = JsonDocument.Parse(json);
                if (!doc.RootElement.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array)
                    continue;

                foreach (var item in results.EnumerateArray())
                {
                    var track = item.TryGetProperty("trackName", out var tEl) ? tEl.GetString() ?? "" : "";
                    var album = item.TryGetProperty("collectionName", out var cEl) ? cEl.GetString() ?? "" : "";
                    var pUrl = item.TryGetProperty("previewUrl", out var pEl) ? pEl.GetString() ?? "" : "";
                    if (string.IsNullOrEmpty(pUrl)) continue;

                    var combined = $"{track} {album}";
                    bool matches = keywords.Count == 0 || keywords.Any(k => combined.Contains(k, StringComparison.OrdinalIgnoreCase));
                    if (matches)
                    {
                        previewUrl = pUrl;
                        break;
                    }
                }
                if (!string.IsNullOrEmpty(previewUrl)) break;
            }

            if (!string.IsNullOrEmpty(previewUrl))
            {
                var fileName = $"theme_{game.Id}.m4a";
                var dest = Path.Combine(_store.CacheDir, fileName);
                var bytes = await _http.GetByteArrayAsync(previewUrl, ct);
                if (bytes.Length > 5000)
                {
                    await File.WriteAllBytesAsync(dest, bytes, ct);
                    game.ThemeFile = fileName;
                }
            }
        }
        catch { }

        game.ThemeFetched = true;
        _store.UpdateGame(game);
        return game.ThemeFile;
    }

    public async Task FetchHltbAsync(GameEntry game, CancellationToken ct = default)
    {
        if (game.HltbMainHours.HasValue) return;
        try
        {
            var clean = Regex.Replace(game.Title, @"[®™©]|\b(Enhanced|Definitive|Edition|GOTY|Remastered)\b", "", RegexOptions.IgnoreCase);
            clean = Regex.Replace(clean, @"\s{2,}", " ").Trim();
            if (clean.Length < 2) return;

            using var reqInit = new HttpRequestMessage(HttpMethod.Get, $"https://howlongtobeat.com/api/search/init?t={DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}");
            reqInit.Headers.Referrer = new Uri("https://howlongtobeat.com/");
            using var respInit = await _http.SendAsync(reqInit, ct);
            if (!respInit.IsSuccessStatusCode) return;

            var initJson = await respInit.Content.ReadAsStringAsync(ct);
            using var initDoc = JsonDocument.Parse(initJson);
            var token = initDoc.RootElement.TryGetProperty("token", out var tokEl) ? tokEl.GetString() : null;
            if (string.IsNullOrEmpty(token)) return;

            var payload = JsonSerializer.Serialize(new
            {
                searchType = "games",
                searchTerms = clean.Split(' ', StringSplitOptions.RemoveEmptyEntries),
                searchPage = 1,
                size = 5,
                searchOptions = new
                {
                    games = new { userId = 0, platform = "", sortCategory = "popular", rangeCategory = "main", rangeTime = new { min = 0, max = 0 }, gameplay = new { perspective = "", flow = "", genre = "", difficulty = "" }, rangeYear = new { min = "", max = "" }, modifier = "" },
                    users = new { sortCategory = "postcount" },
                    lists = new { sortCategory = "follows" },
                    filter = "",
                    sort = 0,
                    randomizer = 0
                },
                useCache = true
            });

            using var req = new HttpRequestMessage(HttpMethod.Post, "https://howlongtobeat.com/api/search");
            req.Headers.Referrer = new Uri("https://howlongtobeat.com/");
            req.Headers.Add("x-auth-token", token);
            req.Content = new StringContent(payload, System.Text.Encoding.UTF8, "application/json");

            using var resp = await _http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return;

            var json = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array && data.GetArrayLength() > 0)
            {
                var first = data[0];
                if (first.TryGetProperty("comp_main", out var mainSec) && mainSec.GetDouble() > 0)
                    game.HltbMainHours = Math.Round(mainSec.GetDouble() / 3600.0, 1);
                if (first.TryGetProperty("comp_plus", out var plusSec) && plusSec.GetDouble() > 0)
                    game.HltbExtraHours = Math.Round(plusSec.GetDouble() / 3600.0, 1);
            }
        }
        catch { }
    }

    public async Task<GameEntry> GetClientGameDetailsAsync(string appId, string title, string source, CancellationToken ct = default)
    {
        var temp = new GameEntry { Title = title, Source = source, SteamAppId = source == "Steam" ? appId : null };
        if (!string.IsNullOrEmpty(temp.SteamAppId))
        {
            await FetchAppDetailsAsync(temp, temp.SteamAppId, "russian", ct);
            if (string.IsNullOrWhiteSpace(temp.ShortDescription))
                await FetchAppDetailsAsync(temp, temp.SteamAppId, "english", ct);
            await FetchSteamUserAchievementsAsync(temp, temp.SteamAppId, ct);
        }
        return temp;
    }

    public async Task<(bool SteamFound, string Message)> LoadAchievementsForGameAsync(GameEntry game)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            if (!string.IsNullOrEmpty(game.SteamAppId) && game.Achievements.Count == 0)
            {
                await FetchAppDetailsAsync(game, game.SteamAppId, "russian", cts.Token);
            }

            var activeUserObj = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam\ActiveProcess", "ActiveUser", null);
            bool hasActiveUser = activeUserObj is int u && u > 0;
            bool steamRunning = System.Diagnostics.Process.GetProcessesByName("steam").Length > 0;

            if (!hasActiveUser || !steamRunning)
            {
                game.AchievementsFetched = true;
                _store.UpdateGame(game);
                return (false, "Клиент Steam не найден");
            }

            if (!string.IsNullOrEmpty(game.SteamAppId))
            {
                await FetchSteamUserAchievementsAsync(game, game.SteamAppId, cts.Token);
            }

            game.AchievementsFetched = true;
            _store.UpdateGame(game);
            return (true, "");
        }
        catch (OperationCanceledException)
        {
            return (false, "Клиент Steam не найден");
        }
        catch
        {
            return (false, "Клиент Steam не найден");
        }
    }

    private async Task FetchSteamUserAchievementsAsync(GameEntry game, string appId, CancellationToken ct)
    {
        try
        {
            var activeUserObj = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam\ActiveProcess", "ActiveUser", null);
            if (activeUserObj is not int activeUser || activeUser <= 0) return;

            long steamId64 = 76561197960265728L + (uint)activeUser;
            var url = $"https://steamcommunity.com/profiles/{steamId64}/stats/{appId}/?xml=1&l=russian";
            var xml = await _http.GetStringAsync(url, ct);
            if (string.IsNullOrWhiteSpace(xml) || !xml.Contains("<achievement")) return;

            var doc = XDocument.Parse(xml);
            var achNodes = doc.Descendants("achievement").ToList();
            if (achNodes.Count == 0) return;

            var list = new List<AchievementItem>();
            int unlockedCount = 0;
            foreach (var node in achNodes)
            {
                bool unlocked = node.Attribute("closed")?.Value == "1";
                if (unlocked) unlockedCount++;

                var name = node.Element("name")?.Value ?? "";
                var desc = node.Element("description")?.Value ?? "";
                var icon = unlocked
                    ? (node.Element("iconClosed")?.Value ?? "")
                    : (node.Element("iconOpen")?.Value ?? node.Element("iconClosed")?.Value ?? "");

                string? unlockDate = null;
                if (unlocked && long.TryParse(node.Element("unlockTimestamp")?.Value, out var ts) && ts > 0)
                {
                    unlockDate = DateTimeOffset.FromUnixTimeSeconds(ts).LocalDateTime.ToString("dd.MM.yyyy");
                }

                list.Add(new AchievementItem
                {
                    Name = name,
                    Description = desc,
                    IconUrl = icon,
                    Unlocked = unlocked,
                    UnlockDate = unlockDate
                });
            }

            // Show unlocked first, then locked
            game.Achievements = list.OrderByDescending(a => a.Unlocked).Take(30).ToList();
            game.TotalAchievements = achNodes.Count;
            game.UnlockedAchievements = unlockedCount;
        }
        catch { }
    }

    private async Task<string?> DownloadFirstAvailableAsync(IEnumerable<string> urls, string localFileName, CancellationToken ct)
    {
        var dest = Path.Combine(_store.CacheDir, localFileName);
        if (File.Exists(dest) && new FileInfo(dest).Length > 1000)
            return localFileName;

        foreach (var url in urls)
        {
            try
            {
                using var resp = await _http.GetAsync(url, ct);
                if (!resp.IsSuccessStatusCode) continue;
                var bytes = await resp.Content.ReadAsByteArrayAsync(ct);
                if (bytes.Length < 1000) continue;
                await File.WriteAllBytesAsync(dest, bytes, ct);
                return localFileName;
            }
            catch { }
        }
        return null;
    }

    private static string CleanHtml(string html)
    {
        if (string.IsNullOrWhiteSpace(html)) return "";
        var text = Regex.Replace(html, @"<br\s*/?>", "\n", RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"</p>|</div>|</li>", "\n", RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"<[^>]+>", "");
        text = WebUtility.HtmlDecode(text);
        text = Regex.Replace(text, @"\n{3,}", "\n\n").Trim();
        return text;
    }

    private static string ExtractVibrantColor(string imagePath)
    {
        try
        {
            using var bmp = new Bitmap(imagePath);
            using var small = new Bitmap(bmp, new Size(24, 24));
            double bestScore = -1;
            Color best = Color.FromArgb(59, 130, 246);

            for (int y = 0; y < small.Height; y++)
            {
                for (int x = 0; x < small.Width; x++)
                {
                    var c = small.GetPixel(x, y);
                    var max = Math.Max(c.R, Math.Max(c.G, c.B));
                    var min = Math.Min(c.R, Math.Min(c.G, c.B));
                    var sat = max == 0 ? 0 : (double)(max - min) / max;
                    var lum = (c.R * 0.299 + c.G * 0.587 + c.B * 0.114) / 255.0;
                    if (lum < 0.18 || lum > 0.85) continue;
                    var score = sat * (1.0 - Math.Abs(lum - 0.5));
                    if (score > bestScore)
                    {
                        bestScore = score;
                        best = c;
                    }
                }
            }
            return $"#{best.R:X2}{best.G:X2}{best.B:X2}";
        }
        catch
        {
            return "#3b82f6";
        }
    }
}
