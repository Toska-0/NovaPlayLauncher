using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using NovaPlay.Models;
using NovaPlay.Services;

namespace NovaPlay;

public class MainForm : Form
{
    private readonly WebView2 _webView;
    private readonly LibraryStore _store;
    private readonly GameScanner _scanner;
    private readonly MetadataFetcher _fetcher;
    private readonly ClientLibraryService _clientLib;
    private readonly XInputService _xinput;
    private readonly System.Windows.Forms.Timer _gamepadTimer;
    private readonly System.Windows.Forms.Timer _sysTimer;

    private CancellationTokenSource? _metaCts;
    private CancellationTokenSource? _themeCts;
    private volatile bool _isScanning;
    private volatile bool _isLaunching;
    private bool _lastGpConnected;
    private ushort _lastGpButtons;
    private double _lastGpLX, _lastGpLY;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private bool _wasAudioMuted;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.Style |= 0x00020000; // WS_MINIMIZEBOX so borderless fullscreen minimizes cleanly from taskbar
            return cp;
        }
    }

    private bool IsLauncherMinimizedOrHidden()
    {
        if (WindowState == FormWindowState.Minimized || IsIconic(Handle)) return true;
        try
        {
            var fg = GetForegroundWindow();
            if (fg != IntPtr.Zero && fg != Handle)
            {
                var sb = new System.Text.StringBuilder(64);
                GetClassName(fg, sb, sb.Capacity);
                var cls = sb.ToString();
                if (cls == "WorkerW" || cls == "Progman") return true; // Win+D / Show Desktop
            }
        }
        catch { }
        return false;
    }

    private void SyncAudioMuteState()
    {
        bool mute = IsLauncherMinimizedOrHidden();
        if (_webView.CoreWebView2 != null)
            _webView.CoreWebView2.IsMuted = mute;
        if (mute != _wasAudioMuted)
        {
            _wasAudioMuted = mute;
            SendToUi(mute ? "musicPause" : "musicResume", null);
        }
    }

    public MainForm()
    {
        _store = new LibraryStore();
        _scanner = new GameScanner(_store);
        _fetcher = new MetadataFetcher(_store);
        _clientLib = new ClientLibraryService();
        _xinput = new XInputService();

        Text = "NovaPlay";
        try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }
        BackColor = Color.FromArgb(6, 9, 19);
        KeyPreview = true;
        ApplyWindowMode(_store.Settings.Fullscreen);

        _webView = new WebView2
        {
            Dock = DockStyle.Fill,
            DefaultBackgroundColor = Color.FromArgb(6, 9, 19)
        };
        Controls.Add(_webView);

        _gamepadTimer = new System.Windows.Forms.Timer { Interval = 16 };
        _gamepadTimer.Tick += GamepadTimer_Tick;

        int driveTick = 0;
        _sysTimer = new System.Windows.Forms.Timer { Interval = 1000 };
        _sysTimer.Tick += (_, _) =>
        {
            SyncAudioMuteState();
            var vol = SystemService.GetMasterVolumePercent();
            SendToUi("systemInfo", new { volume = vol });
            var runningIds = DetectRunningGameIds();
            SendToUi("runningGamesUpdated", runningIds);
            var dls = _clientLib.PollDownloads();
            if (++driveTick % 5 == 0)
            {
                SendToUi("drivesUpdated", _clientLib.GetDriveSpaces());
                SyncInstalledSteamGames();
            }
            SendToUi("downloadsUpdated", dls);
        };

        Load += MainForm_Load;
        KeyDown += MainForm_KeyDown;
        Resize += (_, _) => SyncAudioMuteState();
        Deactivate += (_, _) => BeginInvoke(SyncAudioMuteState);
        Activated += (_, _) =>
        {
            SyncAudioMuteState();
            if (_isLaunching && WindowState != FormWindowState.Minimized)
            {
                _isLaunching = false;
                SendToUi("launchOverlayOff", null);
            }
        };
    }

    private void ApplyWindowMode(bool fullscreen)
    {
        if (fullscreen)
        {
            FormBorderStyle = FormBorderStyle.None;
            WindowState = FormWindowState.Maximized;
            Bounds = Screen.FromControl(this).Bounds;
        }
        else
        {
            FormBorderStyle = FormBorderStyle.Sizable;
            WindowState = FormWindowState.Normal;
            Size = new Size(1366, 768);
            CenterToScreen();
        }
    }

    private void MainForm_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Alt && e.KeyCode == Keys.Enter)
        {
            _store.Settings.Fullscreen = !_store.Settings.Fullscreen;
            _store.SaveSettings();
            ApplyWindowMode(_store.Settings.Fullscreen);
            SendToUi("settingsUpdated", _store.Settings);
            e.Handled = true;
        }
    }

    private async void MainForm_Load(object? sender, EventArgs e)
    {
        try
        {
            var userDataFolder = Path.Combine(_store.DataDir, "WebView2");
            var envOpts = new CoreWebView2EnvironmentOptions(
                "--disable-backgrounding-occluded-windows --disable-renderer-backgrounding --disable-features=CalculateNativeWinOcclusion");
            var env = await CoreWebView2Environment.CreateAsync(null, userDataFolder, envOpts);
            await _webView.EnsureCoreWebView2Async(env);

            var core = _webView.CoreWebView2;
            core.Settings.AreDefaultContextMenusEnabled = false;
#if DEBUG
            core.Settings.AreDevToolsEnabled = true;
#else
            core.Settings.AreDevToolsEnabled = false;
#endif
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.IsZoomControlEnabled = false;

            core.SetVirtualHostNameToFolderMapping(
                "cache.novaplay",
                _store.CacheDir,
                CoreWebView2HostResourceAccessKind.Allow);

            core.AddWebResourceRequestedFilter("https://app.novaplay/*", CoreWebView2WebResourceContext.All);
            core.WebResourceRequested += Core_WebResourceRequested;
            core.WebMessageReceived += Core_WebMessageReceived;

            _webView.Source = new Uri("https://app.novaplay/index.html");
            _gamepadTimer.Start();
            _sysTimer.Start();
        }
        catch (Exception ex)
        {
            var res = MessageBox.Show(
                $"Не удалось инициализировать Microsoft Edge WebView2 Runtime.\n\nОшибка: {ex.Message}\n\nОткрыть страницу загрузки WebView2 Runtime?",
                "NovaPlay — требуется WebView2",
                MessageBoxButtons.YesNo,
                MessageBoxIcon.Error);
            if (res == DialogResult.Yes)
            {
                try { Process.Start(new ProcessStartInfo("https://developer.microsoft.com/en-us/microsoft-edge/webview2/") { UseShellExecute = true }); } catch { }
            }
            Close();
        }
    }

    private void Core_WebResourceRequested(object? sender, CoreWebView2WebResourceRequestedEventArgs e)
    {
        var uri = new Uri(e.Request.Uri);
        var relPath = uri.AbsolutePath.TrimStart('/');
        if (string.IsNullOrEmpty(relPath)) relPath = "index.html";

        var asm = Assembly.GetExecutingAssembly();
        var resourceName = "NovaPlay.wwwroot." + relPath.Replace('/', '.');
        var stream = asm.GetManifestResourceStream(resourceName);

        if (stream == null)
        {
            e.Response = _webView.CoreWebView2.Environment.CreateWebResourceResponse(null, 404, "Not Found", "");
            return;
        }

        var contentType = Path.GetExtension(relPath).ToLowerInvariant() switch
        {
            ".html" => "text/html; charset=utf-8",
            ".css" => "text/css; charset=utf-8",
            ".js" => "application/javascript; charset=utf-8",
            ".svg" => "image/svg+xml",
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".mp3" => "audio/mpeg",
            ".wav" => "audio/wav",
            ".ogg" => "audio/ogg",
            ".mp4" => "video/mp4",
            ".webm" => "video/webm",
            ".json" => "application/json; charset=utf-8",
            _ => "application/octet-stream"
        };

        e.Response = _webView.CoreWebView2.Environment.CreateWebResourceResponse(
            stream, 200, "OK", $"Content-Type: {contentType}");
    }

    private void GamepadTimer_Tick(object? sender, EventArgs e)
    {
        if (_isLaunching) return;
        if (!ContainsFocus && Form.ActiveForm != this) return;
        if (_webView.CoreWebView2 == null) return;

        var snap = _xinput.PollFirstConnected();

        bool changed = snap.Connected != _lastGpConnected ||
                       snap.Buttons != _lastGpButtons ||
                       Math.Abs(snap.LeftX - _lastGpLX) > 0.08 ||
                       Math.Abs(snap.LeftY - _lastGpLY) > 0.08;

        if (changed || (snap.Connected && (snap.Buttons != 0 || snap.LeftX != 0 || snap.LeftY != 0)))
        {
            _lastGpConnected = snap.Connected;
            _lastGpButtons = snap.Buttons;
            _lastGpLX = snap.LeftX;
            _lastGpLY = snap.LeftY;
            SendToUi("xinput", snap);
        }
    }

    private void SendToUi(string type, object? payload)
    {
        if (_webView.CoreWebView2 == null || IsDisposed) return;
        void Post()
        {
            try
            {
                var msg = JsonSerializer.Serialize(new { type, payload }, JsonOpts);
                _webView.CoreWebView2.PostWebMessageAsJson(msg);
            }
            catch { }
        }
        if (InvokeRequired) BeginInvoke(Post);
        else Post();
    }

    private async void Core_WebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        if (string.IsNullOrEmpty(e.Source) || !e.Source.StartsWith("https://app.novaplay/", StringComparison.OrdinalIgnoreCase))
            return;

        try
        {
            using var doc = JsonDocument.Parse(e.WebMessageAsJson);
            var root = doc.RootElement;
            var action = root.GetProperty("action").GetString();
            root.TryGetProperty("payload", out var payload);

            switch (action)
            {
                case "init":
                    SyncInstalledSteamGames(notifyUi: false);
                    SendToUi("initData", new
                    {
                        games = _store.GetGamesSnapshot(),
                        settings = _store.Settings,
                        runningGameIds = DetectRunningGameIds(),
                        drives = _clientLib.GetDriveSpaces()
                    });
                    if (_store.Games.Count == 0 && _store.Settings.AutoScanOnStartup && _store.Settings.OnboardingCompleted)
                    {
                        await RunScanAndFetchAsync();
                    }
                    break;

                case "scanGames":
                    await PickFolderAndScanAsync();
                    break;

                case "autoScanClients":
                    await RunScanAndFetchAsync();
                    break;

                case "fetchAllMetadata":
                    await RunMetadataFetchAsync(force: false);
                    break;

                case "fetchSingleMetadata":
                    if (payload.TryGetProperty("id", out var idEl))
                    {
                        var game = _store.FindById(idEl.GetString() ?? "");
                        if (game != null)
                        {
                            SendToUi("status", $"Загрузка данных для {game.Title}...");
                            await _fetcher.FetchForGameAsync(game, force: true);
                            SendToUi("gamesUpdated", _store.GetGamesSnapshot());
                            SendToUi("statusDone", $"Обновлено: {game.Title}");
                        }
                    }
                    break;

                case "loadAchievements":
                    if (payload.TryGetProperty("id", out var achIdEl))
                    {
                        var game = _store.FindById(achIdEl.GetString() ?? "");
                        if (game != null)
                        {
                            var (steamFound, message) = await _fetcher.LoadAchievementsForGameAsync(game);
                            SendToUi("gamesUpdated", _store.GetGamesSnapshot());
                            SendToUi("achievementsStatus", new { id = game.Id, steamFound, message });
                        }
                    }
                    break;

                case "loadThemeMusic":
                    if (payload.TryGetProperty("id", out var thIdEl))
                    {
                        var game = _store.FindById(thIdEl.GetString() ?? "");
                        if (game != null)
                        {
                            _themeCts?.Cancel();
                            _themeCts = new CancellationTokenSource(TimeSpan.FromSeconds(6));
                            var ct = _themeCts.Token;
                            var themeFile = await Task.Run(() => _fetcher.FetchThemeMusicAsync(game, ct), ct);
                            SendToUi("gamesUpdated", _store.GetGamesSnapshot());
                            SendToUi("themeReady", new { id = game.Id, themeFile });
                        }
                    }
                    break;

                case "loadTrailer":
                    if (payload.TryGetProperty("id", out var trIdEl))
                    {
                        var game = _store.FindById(trIdEl.GetString() ?? "");
                        if (game != null)
                        {
                            var trailerUrl = await _fetcher.FetchTrailerAsync(game);
                            SendToUi("gamesUpdated", _store.GetGamesSnapshot());
                            SendToUi("trailerReady", new { id = game.Id, trailerUrl });
                        }
                    }
                    break;

                case "searchSteam":
                    if (payload.TryGetProperty("query", out var qEl))
                    {
                        var results = await _fetcher.SearchSteamAsync(qEl.GetString() ?? "");
                        SendToUi("steamSearchResults", results);
                    }
                    break;

                case "applySteamId":
                    if (payload.TryGetProperty("id", out var gIdEl) && payload.TryGetProperty("appId", out var appIdEl))
                    {
                        var game = _store.FindById(gIdEl.GetString() ?? "");
                        if (game != null)
                        {
                            game.SteamAppId = appIdEl.GetString();
                            game.CoverFile = null;
                            game.HeroFile = null;
                            game.LogoFile = null;
                            game.HeaderFile = null;
                            game.Description = "";
                            game.ShortDescription = "";
                            game.MetadataFetched = false;
                            _store.UpdateGame(game);
                            SendToUi("status", $"Загрузка обложек для {game.Title}...");
                            await _fetcher.FetchForGameAsync(game, force: true);
                            SendToUi("gamesUpdated", _store.GetGamesSnapshot());
                            SendToUi("statusDone", "Обложка и описание обновлены");
                        }
                    }
                    break;

                case "launchGame":
                    if (payload.TryGetProperty("id", out var lIdEl))
                    {
                        await LaunchGameAsync(lIdEl.GetString() ?? "");
                    }
                    break;

                case "toggleFavorite":
                    if (payload.TryGetProperty("id", out var fIdEl))
                    {
                        var game = _store.FindById(fIdEl.GetString() ?? "");
                        if (game != null)
                        {
                            game.IsFavorite = !game.IsFavorite;
                            _store.UpdateGame(game);
                            SendToUi("gamesUpdated", _store.GetGamesSnapshot());
                        }
                    }
                    break;

                case "fetchDetailsExtras":
                    if (payload.TryGetProperty("id", out var exIdEl))
                    {
                        var game = _store.FindById(exIdEl.GetString() ?? "");
                        if (game != null)
                        {
                            var newsTask = _fetcher.FetchNewsAsync(game.SteamAppId);
                            var shotsTask = _fetcher.FetchScreenshotsAsync(game);
                            await Task.WhenAll(newsTask, shotsTask);
                            SendToUi("detailsExtras", new
                            {
                                id = game.Id,
                                news = newsTask.Result,
                                screenshots = shotsTask.Result
                            });
                        }
                    }
                    break;

                case "addEmulator":
                    await PickAndAddEmulatorAsync();
                    break;

                case "removeEmulator":
                    if (payload.TryGetProperty("id", out var emuIdEl))
                    {
                        var eid = emuIdEl.GetString() ?? "";
                        _store.Settings.Emulators.RemoveAll(x => x.Id == eid);
                        _store.SaveSettings();
                        SendToUi("settingsUpdated", _store.Settings);
                    }
                    break;

                case "scanEmulators":
                    await ScanEmulatorsAndFetchAsync();
                    break;

                case "exportBackup":
                    ExportBackup();
                    break;

                case "importBackup":
                    ImportBackup();
                    break;

                case "loadClientLibrary":
                    {
                        var src = payload.TryGetProperty("source", out var sEl) ? sEl.GetString() ?? "Steam" : "Steam";
                        if (src == "Epic")
                        {
                            var epicGames = _clientLib.GetEpicLibrary();
                            SendToUi("clientLibraryData", new { source = "Epic", games = epicGames, note = epicGames.Count == 0 ? "Установленные игры Epic Games не найдены." : (string?)null });
                        }
                        else if (src == "GOG")
                        {
                            var gogGames = _clientLib.GetGogLibrary();
                            SendToUi("clientLibraryData", new { source = "GOG", games = gogGames, note = gogGames.Count == 0 ? "Установленные игры GOG Galaxy не найдены." : (string?)null });
                        }
                        else
                        {
                            var (steamGames, note) = await _clientLib.GetSteamLibraryAsync();
                            SendToUi("clientLibraryData", new { source = "Steam", games = steamGames, note });
                        }
                    }
                    break;

                case "loadClientGameDetails":
                    {
                        var appId = payload.TryGetProperty("appId", out var aEl) ? aEl.GetString() ?? "" : "";
                        var title = payload.TryGetProperty("title", out var tEl) ? tEl.GetString() ?? "" : "";
                        var source = payload.TryGetProperty("source", out var srcEl) ? srcEl.GetString() ?? "Steam" : "Steam";

                        var temp = await _fetcher.GetClientGameDetailsAsync(appId, title, source);
                        SendToUi("clientGameDetails", new
                        {
                            appId,
                            title = temp.Title,
                            description = string.IsNullOrEmpty(temp.Description) ? temp.ShortDescription : temp.Description,
                            developer = temp.Developer,
                            releaseDate = temp.ReleaseDate,
                            genres = temp.Genres,
                            totalAchievements = temp.TotalAchievements,
                            unlockedAchievements = temp.UnlockedAchievements,
                            achievements = temp.Achievements,
                            coverUrl = source == "Steam" ? $"https://shared.fastly.steamstatic.com/store_item_assets/steam/apps/{appId}/library_600x900_2x.jpg" : "",
                            heroUrl = source == "Steam" ? $"https://shared.fastly.steamstatic.com/store_item_assets/steam/apps/{appId}/library_hero.jpg" : ""
                        });
                    }
                    break;

                case "startClientDownload":
                    {
                        var src = payload.TryGetProperty("source", out var sEl) ? sEl.GetString() ?? "Steam" : "Steam";
                        var appId = payload.TryGetProperty("appId", out var aEl) ? aEl.GetString() ?? "" : "";
                        var uri = payload.TryGetProperty("installUri", out var uEl) ? uEl.GetString() : null;
                        _clientLib.StartDownload(src, appId, uri);
                        SendToUi("downloadsUpdated", _clientLib.PollDownloads());
                    }
                    break;

                case "addClientGameToLibrary":
                    {
                        var src = payload.TryGetProperty("source", out var sEl) ? sEl.GetString() ?? "Steam" : "Steam";
                        var appId = payload.TryGetProperty("appId", out var aEl) ? aEl.GetString() ?? "" : "";
                        var title = payload.TryGetProperty("title", out var tEl) ? tEl.GetString() ?? "Game" : "Game";
                        var isInstalled = !payload.TryGetProperty("isInstalled", out var iEl) || iEl.GetBoolean();
                        var installUri = payload.TryGetProperty("installUri", out var uEl) ? uEl.GetString() : null;

                        var existing = _store.Games.FirstOrDefault(x =>
                            (!string.IsNullOrEmpty(appId) && string.Equals(x.SteamAppId, appId, StringComparison.OrdinalIgnoreCase)) ||
                            (string.Equals(x.Title, title, StringComparison.OrdinalIgnoreCase) && string.Equals(x.Source, src, StringComparison.OrdinalIgnoreCase)));

                        if (existing == null)
                        {
                            var entry = new GameEntry
                            {
                                Title = title,
                                Source = src,
                                SteamAppId = src == "Steam" ? appId : null,
                                IsInstalled = isInstalled,
                                InstallUri = installUri ?? (src == "Steam" ? $"steam://install/{appId}" : null),
                                LaunchUri = src == "Steam" ? $"steam://rungameid/{appId}" : (installUri ?? "")
                            };
                            if (string.Equals(src, "Epic", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(appId))
                            {
                                var epicMap = _clientLib.GetEpicInstallPaths();
                                if (epicMap.TryGetValue(appId, out var info))
                                {
                                    entry.WorkingDir = info.Dir;
                                    if (!string.IsNullOrEmpty(info.ExePath)) entry.ExePath = info.ExePath;
                                    entry.IsInstalled = true;
                                }
                            }
                            _store.UpsertDiscoveredGames(new[] { entry }, out _);
                            SendToUi("gamesUpdated", _store.GetGamesSnapshot());
                            _ = Task.Run(async () =>
                            {
                                await _fetcher.FetchForGameAsync(entry);
                                _store.UpdateGame(entry);
                                SendToUi("gamesUpdated", _store.GetGamesSnapshot());
                            });
                        }
                    }
                    break;

                case "resumeDownload":
                    if (payload.TryGetProperty("appId", out var rIdEl))
                    {
                        _clientLib.ResumeDownload(rIdEl.GetString() ?? "");
                        SendToUi("downloadsUpdated", _clientLib.PollDownloads());
                    }
                    break;

                case "openSteamDownloads":
                    _clientLib.OpenSteamDownloads();
                    if (_store.Settings.Fullscreen)
                    {
                        _isLaunching = true;
                        WindowState = FormWindowState.Minimized;
                    }
                    break;

                case "updateGame":
                    var updated = JsonSerializer.Deserialize<GameEntry>(payload.GetRawText(), JsonOpts);
                    if (updated != null)
                    {
                        _store.UpdateGame(updated);
                        SendToUi("gamesUpdated", _store.GetGamesSnapshot());
                    }
                    break;

                case "deleteGame":
                    if (payload.TryGetProperty("id", out var dIdEl))
                    {
                        _store.RemoveGame(dIdEl.GetString() ?? "");
                        SendToUi("gamesUpdated", _store.GetGamesSnapshot());
                    }
                    break;

                case "addCustomGame":
                    await PickAndAddCustomGameAsync();
                    break;

                case "pickImage":
                    if (payload.TryGetProperty("id", out var pIdEl) && payload.TryGetProperty("kind", out var kindEl))
                    {
                        PickLocalImage(pIdEl.GetString() ?? "", kindEl.GetString() ?? "cover");
                    }
                    break;

                case "pickExeForGame":
                    if (payload.TryGetProperty("id", out var pxIdEl))
                    {
                        PickExeForGame(pxIdEl.GetString() ?? "");
                    }
                    break;

                case "addScanFolder":
                    PickAndAddScanFolder();
                    break;

                case "removeScanFolder":
                    if (payload.TryGetProperty("folder", out var folderEl))
                    {
                        _store.Settings.CustomScanFolders.Remove(folderEl.GetString() ?? "");
                        _store.SaveSettings();
                        SendToUi("settingsUpdated", _store.Settings);
                    }
                    break;

                case "openFolder":
                    if (payload.TryGetProperty("id", out var oIdEl))
                    {
                        var game = _store.FindById(oIdEl.GetString() ?? "");
                        var dir = !string.IsNullOrEmpty(game?.WorkingDir) ? game.WorkingDir
                                : !string.IsNullOrEmpty(game?.ExePath) ? Path.GetDirectoryName(game.ExePath)
                                : null;
                        if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                            Process.Start("explorer.exe", dir);
                    }
                    break;

                case "saveSettings":
                    var newSettings = JsonSerializer.Deserialize<AppSettings>(payload.GetRawText(), JsonOpts);
                    if (newSettings != null)
                    {
                        bool fsChanged = newSettings.Fullscreen != _store.Settings.Fullscreen;
                        _store.Settings.SoundEnabled = newSettings.SoundEnabled;
                        _store.Settings.SoundVolume = newSettings.SoundVolume;
                        _store.Settings.AmbientHum = newSettings.AmbientHum;
                        _store.Settings.Fullscreen = newSettings.Fullscreen;
                        _store.Settings.ControllerStyle = newSettings.ControllerStyle;
                        _store.Settings.ThemePreset = newSettings.ThemePreset;
                        _store.Settings.UiScale = Math.Clamp(newSettings.UiScale, 0.75, 1.4);
                        _store.Settings.OnboardingCompleted = newSettings.OnboardingCompleted;
                        _store.Settings.VideoBackgrounds = newSettings.VideoBackgrounds;
                        _store.Settings.NewYearMode = newSettings.NewYearMode;
                        if (newSettings.AutoStartWithWindows != _store.Settings.AutoStartWithWindows)
                        {
                            _store.Settings.AutoStartWithWindows = newSettings.AutoStartWithWindows;
                            SystemService.SetAutoStart(newSettings.AutoStartWithWindows);
                        }
                        _store.Settings.AutoScanOnStartup = newSettings.AutoScanOnStartup;
                        _store.SaveSettings();
                        if (fsChanged) ApplyWindowMode(newSettings.Fullscreen);
                        SendToUi("settingsUpdated", _store.Settings);
                    }
                    break;

                case "setSystemVolume":
                    if (payload.TryGetProperty("volume", out var volEl))
                    {
                        SystemService.SetMasterVolumePercent(volEl.GetInt32());
                    }
                    break;

                case "systemAction":
                    HandleSystemAction(payload.GetProperty("cmd").GetString());
                    break;
            }
        }
        catch (Exception ex)
        {
            LogError(ex);
            SendToUi("scanDone", new { totalGames = _store.Games.Count, addedCount = 0 });
        }
    }

    private void LogError(Exception ex)
    {
        try
        {
            var logPath = Path.Combine(_store.DataDir, "novaplay.log");
            File.AppendAllText(logPath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {ex}\r\n");
        }
        catch { }
    }

    private async Task PickFolderAndScanAsync()
    {
        if (_isScanning) return;

        using var dlg = new FolderBrowserDialog
        {
            Description = "Выберите папку или диск с играми для сканирования",
            UseDescriptionForTitle = true
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;

        var selectedFolder = dlg.SelectedPath;
        if (!_store.Settings.CustomScanFolders.Contains(selectedFolder, StringComparer.OrdinalIgnoreCase))
        {
            _store.Settings.CustomScanFolders.Add(selectedFolder);
            _store.SaveSettings();
            SendToUi("settingsUpdated", _store.Settings);
        }

        _isScanning = true;
        try
        {
            SendToUi("scanProgress", new { phase = "scan", message = $"Сканирование: {selectedFolder}", current = 0, total = 0 });
            var found = await Task.Run(() => _scanner.ScanFolder(selectedFolder, msg =>
            {
                if (_isScanning)
                    SendToUi("scanProgress", new { phase = "scan", message = msg, current = 0, total = 0 });
            }));

            _store.UpsertDiscoveredGames(found, out int added);
            SendToUi("gamesUpdated", _store.GetGamesSnapshot());
            await RunMetadataFetchAsync(force: false, addedCount: added);
        }
        catch (Exception ex)
        {
            LogError(ex);
            SendToUi("statusError", $"Ошибка сканирования: {ex.Message}");
        }
        finally
        {
            _isScanning = false;
            SendToUi("scanDone", new { totalGames = _store.Games.Count, addedCount = 0 });
        }
    }

    private async Task RunScanAndFetchAsync()
    {
        if (_isScanning) return;
        _isScanning = true;
        try
        {
            SendToUi("scanProgress", new { phase = "scan", message = "Сканирование дисков...", current = 0, total = 0 });
            var found = await Task.Run(() => _scanner.ScanAll(msg =>
            {
                if (_isScanning)
                    SendToUi("scanProgress", new { phase = "scan", message = msg, current = 0, total = 0 });
            }));

            _store.UpsertDiscoveredGames(found, out int added);
            SendToUi("gamesUpdated", _store.GetGamesSnapshot());
            await RunMetadataFetchAsync(force: false, addedCount: added);
        }
        catch (Exception ex)
        {
            LogError(ex);
        }
        finally
        {
            _isScanning = false;
            SendToUi("scanDone", new { totalGames = _store.Games.Count, addedCount = 0 });
        }
    }

    private async Task RunMetadataFetchAsync(bool force, int? addedCount = null)
    {
        _metaCts?.Cancel();
        _metaCts = new CancellationTokenSource();
        var ct = _metaCts.Token;

        var targets = _store.GetGamesSnapshot()
            .Where(g => force || !g.MetadataFetched || !g.AchievementsFetched || string.IsNullOrEmpty(g.CoverFile))
            .ToList();

        int total = targets.Count;
        if (total == 0)
        {
            SendToUi("scanDone", new { totalGames = _store.Games.Count, addedCount = addedCount ?? 0 });
            return;
        }

        int completed = 0;
        using var sem = new SemaphoreSlim(6);

        var tasks = targets.Select(async g =>
        {
            await sem.WaitAsync(ct);
            try
            {
                if (ct.IsCancellationRequested) return;
                await _fetcher.FetchForGameAsync(g, force, ct);
                var done = Interlocked.Increment(ref completed);
                SendToUi("scanProgress", new
                {
                    phase = "meta",
                    message = $"Загрузка обложек и описаний: {g.Title} ({done}/{total})",
                    current = done,
                    total
                });
                if (done % 2 == 0 || done == total)
                    SendToUi("gamesUpdated", _store.GetGamesSnapshot());
            }
            finally
            {
                sem.Release();
            }
        }).ToList();

        try { await Task.WhenAll(tasks); } catch (OperationCanceledException) { }

        SendToUi("gamesUpdated", _store.GetGamesSnapshot());
        SendToUi("scanDone", new
        {
            totalGames = _store.Games.Count,
            addedCount = addedCount ?? 0
        });
    }

    private async Task LaunchGameAsync(string id)
    {
        var game = _store.FindById(id);
        if (game == null) return;

        _isLaunching = true;
        game.LastPlayed = DateTime.UtcNow;
        _store.UpdateGame(game);
        SendToUi("gamesUpdated", _store.GetGamesSnapshot());

        try
        {
            // Keep cinematic zoom & launch sound visible before starting & minimizing
            await Task.Delay(950);

            Process? proc = null;
            if (!string.IsNullOrEmpty(game.LaunchUri))
            {
                proc = Process.Start(new ProcessStartInfo
                {
                    FileName = game.LaunchUri,
                    UseShellExecute = true
                });
                await Task.Delay(700);
            }
            else if (!string.IsNullOrEmpty(game.ExePath) && File.Exists(game.ExePath))
            {
                proc = Process.Start(new ProcessStartInfo
                {
                    FileName = game.ExePath,
                    Arguments = game.Arguments,
                    WorkingDirectory = string.IsNullOrEmpty(game.WorkingDir)
                        ? Path.GetDirectoryName(game.ExePath)
                        : game.WorkingDir,
                    UseShellExecute = true
                });
                if (proc != null)
                {
                    await Task.Run(() =>
                    {
                        try { proc.WaitForInputIdle(1800); } catch { }
                    });
                }
            }
            else
            {
                _isLaunching = false;
                SendToUi("launchEnded", null);
                SendToUi("statusError", "Файл игры не найден. Проверьте путь в настройках игры.");
                return;
            }

            WindowState = FormWindowState.Minimized;
            var started = DateTime.UtcNow;

            if (proc != null && string.IsNullOrEmpty(game.LaunchUri))
            {
                await proc.WaitForExitAsync();
            }

            // Also track Steam/Epic URI games or child processes spawned by a launcher/bootstrapper
            await WaitForGameProcessesAsync(game, started);

            var mins = (int)Math.Round((DateTime.UtcNow - started).TotalMinutes);
            if (mins > 0)
            {
                game.PlayTimeMinutes += mins;
                _store.UpdateGame(game);
                SendToUi("gamesUpdated", _store.GetGamesSnapshot());
            }
            RestoreLauncher();
        }
        catch (Exception ex)
        {
            RestoreLauncher();
            SendToUi("statusError", $"Ошибка запуска: {ex.Message}");
        }
    }

    private void SyncInstalledSteamGames(bool notifyUi = true)
    {
        try
        {
            var all = _store.GetGamesSnapshot();
            bool changed = false;

            var pendingSteam = all.Where(x => !x.IsInstalled && !string.IsNullOrEmpty(x.SteamAppId)).ToList();
            if (pendingSteam.Count > 0)
            {
                var installed = _clientLib.GetInstalledSteamAppIds();
                foreach (var g in pendingSteam)
                {
                    if (installed.Contains(g.SteamAppId!))
                    {
                        g.IsInstalled = true;
                        _store.UpdateGame(g);
                        changed = true;
                    }
                }
            }

            var epicNeedSync = all.Where(x => string.Equals(x.Source, "Epic", StringComparison.OrdinalIgnoreCase) &&
                (!x.IsInstalled || string.IsNullOrEmpty(x.ExePath) || string.IsNullOrEmpty(x.WorkingDir))).ToList();
            if (epicNeedSync.Count > 0)
            {
                var epicMap = _clientLib.GetEpicInstallPaths();
                foreach (var g in epicNeedSync)
                {
                    var uri = g.LaunchUri ?? g.InstallUri ?? "";
                    var match = epicMap.FirstOrDefault(kv => uri.Contains(kv.Key, StringComparison.OrdinalIgnoreCase));
                    if (!string.IsNullOrEmpty(match.Key))
                    {
                        g.WorkingDir = match.Value.Dir;
                        if (!string.IsNullOrEmpty(match.Value.ExePath)) g.ExePath = match.Value.ExePath;
                        g.IsInstalled = true;
                        _store.UpdateGame(g);
                        changed = true;
                    }
                }
            }

            if (changed && notifyUi) SendToUi("gamesUpdated", _store.GetGamesSnapshot());
        }
        catch { }
    }

    private List<string> DetectRunningGameIds()
    {
        var running = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            string? steamRunningId = null;
            var regVal = Microsoft.Win32.Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam", "RunningAppID", null);
            if (regVal is int rInt && rInt > 0) steamRunningId = rInt.ToString();
            else if (regVal is long rLong && rLong > 0) steamRunningId = rLong.ToString();

            var procNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in Process.GetProcesses())
            {
                try { procNames.Add(p.ProcessName); } catch { }
                finally { p.Dispose(); }
            }

            foreach (var g in _store.GetGamesSnapshot())
            {
                if (!string.IsNullOrEmpty(steamRunningId) &&
                    string.Equals(g.SteamAppId, steamRunningId, StringComparison.OrdinalIgnoreCase))
                {
                    running.Add(g.Id);
                    continue;
                }

                if (!string.IsNullOrEmpty(g.ExePath))
                {
                    var exeName = Path.GetFileNameWithoutExtension(g.ExePath);
                    if (!string.IsNullOrEmpty(exeName) &&
                        !exeName.Equals("launcher", StringComparison.OrdinalIgnoreCase) &&
                        !exeName.Equals("setup", StringComparison.OrdinalIgnoreCase) &&
                        procNames.Contains(exeName))
                    {
                        running.Add(g.Id);
                    }
                }
            }
        }
        catch { }
        return running.ToList();
    }

    private async Task WaitForGameProcessesAsync(GameEntry game, DateTime started)
    {
        var exeBase = !string.IsNullOrEmpty(game.ExePath)
            ? Path.GetFileNameWithoutExtension(game.ExePath)
            : null;
        var workDir = !string.IsNullOrEmpty(game.WorkingDir) ? game.WorkingDir : null;

        if (string.IsNullOrEmpty(exeBase) && string.IsNullOrEmpty(workDir))
            return;

        // If game just launched via URI or bootstrapper (< 5s), wait up to 25s for the actual game process to appear
        Process? tracked = FindRunningGameProcess(exeBase, workDir);
        if (tracked == null && (DateTime.UtcNow - started).TotalSeconds < 6)
        {
            for (int i = 0; i < 16; i++)
            {
                await Task.Delay(1500);
                tracked = FindRunningGameProcess(exeBase, workDir);
                if (tracked != null) break;
            }
        }

        while (tracked != null)
        {
            try { await tracked.WaitForExitAsync(); } catch { }
            await Task.Delay(800);
            tracked = FindRunningGameProcess(exeBase, workDir);
        }
    }

    private static Process? FindRunningGameProcess(string? exeBase, string? workDir)
    {
        if (!string.IsNullOrEmpty(exeBase))
        {
            var byName = Process.GetProcessesByName(exeBase).FirstOrDefault();
            if (byName != null) return byName;
        }

        if (!string.IsNullOrEmpty(workDir))
        {
            foreach (var p in Process.GetProcesses())
            {
                try
                {
                    var fn = p.MainModule?.FileName;
                    if (!string.IsNullOrEmpty(fn) && fn.StartsWith(workDir, StringComparison.OrdinalIgnoreCase))
                        return p;
                }
                catch { }
            }
        }
        return null;
    }

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern int GetClassName(IntPtr hWnd, System.Text.StringBuilder lpClassName, int nMaxCount);

    private void RestoreLauncher()
    {
        if (IsDisposed) return;
        _isLaunching = false;
        BeginInvoke(() =>
        {
            Show();
            WindowState = FormWindowState.Normal;
            ApplyWindowMode(_store.Settings.Fullscreen);
            TopMost = true;
            TopMost = false;
            Activate();
            SetForegroundWindow(Handle);
            SendToUi("launchEnded", null);
        });
    }

    private Task PickAndAddCustomGameAsync()
    {
        using var dlg = new OpenFileDialog
        {
            Title = "Выберите исполняемый файл игры (.exe)",
            Filter = "Игры (*.exe)|*.exe|Все файлы (*.*)|*.*"
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return Task.CompletedTask;

        var title = GameScanner.CleanGameTitle(Path.GetFileNameWithoutExtension(dlg.FileName));
        var game = new GameEntry
        {
            Title = title,
            ExePath = dlg.FileName,
            WorkingDir = Path.GetDirectoryName(dlg.FileName) ?? "",
            Source = "Custom"
        };
        _store.UpdateGame(game);
        SendToUi("gamesUpdated", _store.GetGamesSnapshot());

        _ = Task.Run(async () =>
        {
            SendToUi("status", $"Поиск обложки для {game.Title}...");
            await _fetcher.FetchForGameAsync(game, force: true);
            SendToUi("gamesUpdated", _store.GetGamesSnapshot());
            SendToUi("statusDone", $"Добавлено: {game.Title}");
        });
        return Task.CompletedTask;
    }

    private void PickExeForGame(string gameId)
    {
        var game = _store.FindById(gameId);
        if (game == null) return;

        using var dlg = new OpenFileDialog
        {
            Title = $"Выберите .exe файл для {game.Title}",
            Filter = "Исполняемые файлы (*.exe)|*.exe|Все файлы (*.*)|*.*",
            InitialDirectory = !string.IsNullOrEmpty(game.WorkingDir) && Directory.Exists(game.WorkingDir)
                ? game.WorkingDir
                : ""
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;

        game.ExePath = dlg.FileName;
        game.WorkingDir = Path.GetDirectoryName(dlg.FileName) ?? game.WorkingDir;
        _store.UpdateGame(game);
        SendToUi("gamesUpdated", _store.GetGamesSnapshot());
    }

    private void PickLocalImage(string gameId, string kind)
    {
        var game = _store.FindById(gameId);
        if (game == null) return;

        using var dlg = new OpenFileDialog
        {
            Title = "Выберите изображение",
            Filter = "Изображения (*.png;*.jpg;*.jpeg;*.webp)|*.png;*.jpg;*.jpeg;*.webp"
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;

        var ext = Path.GetExtension(dlg.FileName);
        var fileName = $"custom_{kind}_{game.Id}_{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}{ext}";
        var dest = Path.Combine(_store.CacheDir, fileName);
        File.Copy(dlg.FileName, dest, true);

        if (kind == "hero") game.HeroFile = fileName;
        else if (kind == "logo") game.LogoFile = fileName;
        else game.CoverFile = fileName;

        _store.UpdateGame(game);
        SendToUi("gamesUpdated", _store.GetGamesSnapshot());
    }

    private void PickAndAddScanFolder()
    {
        using var dlg = new FolderBrowserDialog
        {
            Description = "Выберите папку с играми для сканирования"
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;

        if (!_store.Settings.CustomScanFolders.Contains(dlg.SelectedPath, StringComparer.OrdinalIgnoreCase))
        {
            _store.Settings.CustomScanFolders.Add(dlg.SelectedPath);
            _store.SaveSettings();
            SendToUi("settingsUpdated", _store.Settings);
        }
    }

    private async Task PickAndAddEmulatorAsync()
    {
        using var exeDlg = new OpenFileDialog
        {
            Title = "Выберите .exe эмулятора (RetroArch, PCSX2, RPCS3, Dolphin, Ryujinx...)",
            Filter = "Эмулятор (*.exe)|*.exe"
        };
        if (exeDlg.ShowDialog(this) != DialogResult.OK) return;

        using var romDlg = new FolderBrowserDialog
        {
            Description = "Выберите папку с играми / ROM-образами для этого эмулятора",
            UseDescriptionForTitle = true
        };
        if (romDlg.ShowDialog(this) != DialogResult.OK) return;

        var emuName = Path.GetFileNameWithoutExtension(exeDlg.FileName);
        var args = emuName.Contains("retroarch", StringComparison.OrdinalIgnoreCase)
            ? "-f \"{rom}\""
            : emuName.Contains("pcsx2", StringComparison.OrdinalIgnoreCase)
                ? "-fullscreen \"{rom}\""
                : emuName.Contains("dolphin", StringComparison.OrdinalIgnoreCase)
                    ? "-b -e \"{rom}\""
                    : "\"{rom}\"";

        _store.Settings.Emulators.Add(new EmulatorConfig
        {
            Name = emuName,
            ExePath = exeDlg.FileName,
            RomFolder = romDlg.SelectedPath,
            ArgsTemplate = args
        });
        _store.SaveSettings();
        SendToUi("settingsUpdated", _store.Settings);
        await ScanEmulatorsAndFetchAsync();
    }

    private async Task ScanEmulatorsAndFetchAsync()
    {
        if (_isScanning) return;
        _isScanning = true;
        try
        {
            SendToUi("scanProgress", new { phase = "scan", message = "Сканирование ROM и эмуляторов...", current = 0, total = 0 });
            var found = await Task.Run(() => _scanner.ScanEmulators());
            _store.UpsertDiscoveredGames(found, out int added);
            SendToUi("gamesUpdated", _store.GetGamesSnapshot());
            await RunMetadataFetchAsync(force: false, addedCount: added);
        }
        finally
        {
            _isScanning = false;
            SendToUi("scanDone", new { totalGames = _store.Games.Count, addedCount = 0 });
        }
    }

    private void ExportBackup()
    {
        using var dlg = new SaveFileDialog
        {
            Title = "Сохранить резервную копию библиотеки",
            Filter = "ZIP архив (*.zip)|*.zip",
            FileName = $"NovaPlay_Backup_{DateTime.Now:yyyyMMdd}.zip"
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;

        try
        {
            if (File.Exists(dlg.FileName)) File.Delete(dlg.FileName);
            using var archive = ZipFile.Open(dlg.FileName, ZipArchiveMode.Create);
            var libFile = Path.Combine(_store.DataDir, "library.json");
            var setFile = Path.Combine(_store.DataDir, "settings.json");
            if (File.Exists(libFile)) archive.CreateEntryFromFile(libFile, "library.json");
            if (File.Exists(setFile)) archive.CreateEntryFromFile(setFile, "settings.json");
            if (Directory.Exists(_store.CacheDir))
            {
                foreach (var f in Directory.EnumerateFiles(_store.CacheDir))
                    archive.CreateEntryFromFile(f, Path.Combine("cache", Path.GetFileName(f)));
            }
            SendToUi("statusDone", "Резервная копия сохранена");
        }
        catch (Exception ex)
        {
            SendToUi("statusError", $"Ошибка экспорта: {ex.Message}");
        }
    }

    private void ImportBackup()
    {
        using var dlg = new OpenFileDialog
        {
            Title = "Восстановить библиотеку из резервной копии",
            Filter = "ZIP архив (*.zip)|*.zip"
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;

        try
        {
            ZipFile.ExtractToDirectory(dlg.FileName, _store.DataDir, overwriteFiles: true);
            _store.Load();
            SendToUi("initData", new
            {
                games = _store.GetGamesSnapshot(),
                settings = _store.Settings
            });
            SendToUi("statusDone", "Библиотека восстановлена");
        }
        catch (Exception ex)
        {
            SendToUi("statusError", $"Ошибка импорта: {ex.Message}");
        }
    }

    private void HandleSystemAction(string? cmd)
    {
        switch (cmd)
        {
            case "minimize":
                WindowState = FormWindowState.Minimized;
                break;
            case "exit":
                Close();
                break;
            case "sleep":
                Application.SetSuspendState(PowerState.Suspend, false, false);
                break;
            case "restart":
                Process.Start("shutdown", "/r /t 0");
                break;
            case "shutdown":
                Process.Start("shutdown", "/s /t 0");
                break;
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _metaCts?.Cancel();
            _gamepadTimer.Stop();
            _gamepadTimer.Dispose();
        }
        base.Dispose(disposing);
    }
}
