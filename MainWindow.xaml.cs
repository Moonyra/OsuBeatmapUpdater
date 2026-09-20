using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Navigation;
using Microsoft.Win32;
using OsuBeatmapUpdater.Models;
using OsuBeatmapUpdater.Services;

namespace OsuBeatmapUpdater;

public partial class MainWindow : Window
{
    // {0} wird durch die Set-ID ersetzt. Weitere Mirrors kannst du hier einfach ergänzen.
    private static readonly MirrorOption[] Mirrors =
    {
        new("Nerinyan", "https://api.nerinyan.moe/d/{0}", "https://api.nerinyan.moe/d/{0}?noVideo=true"),
        new("catboy.best", "https://catboy.best/d/{0}", "https://catboy.best/d/{0}n"),
    };

    private readonly ObservableCollection<BeatmapSetEntry> _entries = new();
    private readonly AppSettings _settings;
    private ICollectionView _view = null!;
    private CancellationTokenSource? _cts;
    private Style _baseButtonStyle = null!;
    private Style _basePrimaryButtonStyle = null!;

    public MainWindow()
    {
        InitializeComponent();

        // Standard-Styles merken, damit das osu!-Design wieder abgeschaltet werden kann
        _baseButtonStyle = (Style)Resources[typeof(Button)];
        _basePrimaryButtonStyle = (Style)Resources["PrimaryButtonStyle"];

        _settings = AppSettings.Load();

        _view = CollectionViewSource.GetDefaultView(_entries);
        _view.Filter = FilterEntry;
        BeatmapGrid.ItemsSource = _view;

        DataFolderBox.Text = string.IsNullOrWhiteSpace(_settings.DataFolder)
            ? LazerLibrary.DetectDataFolder() ?? ""
            : _settings.DataFolder;
        DownloadFolderBox.Text = _settings.DownloadFolder;
        ClientIdBox.Text = _settings.ClientId;
        SecretBox.Password = _settings.GetClientSecret();
        MirrorBox.ItemsSource = Mirrors;
        MirrorBox.SelectedIndex = Math.Clamp(_settings.MirrorIndex, 0, Mirrors.Length - 1);
        NoVideoCheck.IsChecked = _settings.NoVideo;
        ThemeBox.SelectedIndex = Math.Clamp(_settings.Theme, 0, 3); // löst ApplyTheme aus
    }

    // ---------- Prüfen ----------

    private async void ScanButton_Click(object sender, RoutedEventArgs e)
    {
        var dataFolder = DataFolderBox.Text.Trim();
        var clientId = ClientIdBox.Text.Trim();
        var secret = SecretBox.Password;

        if (!Directory.Exists(dataFolder))
        {
            Warn("Please select the osu! data folder (the folder containing client.realm).");
            return;
        }
        if (clientId.Length == 0 || secret.Length == 0)
        {
            Warn("Please enter the API client ID and client secret. Instructions are available in the settings section.");
            return;
        }

        SaveSettings();
        SetBusy(true);
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;

        try
        {
            _entries.Clear();
            WorkProgress.Value = 0;

            ShowStatus("Reading the osu!lazer library …");
            WorkProgress.IsIndeterminate = true;
            var scan = await Task.Run(() => LazerLibrary.Read(dataFolder, ct), ct);
            WorkProgress.IsIndeterminate = false;

            // Grid beim Befüllen abkoppeln, damit die Oberfläche nicht für jeden Eintrag neu aufgebaut wird.
            // (DeferRefresh darf hier nicht benutzt werden: Add() auf der Collection ist dabei verboten.)
            BeatmapGrid.ItemsSource = null;
            foreach (var s in scan.Sets
                         .OrderBy(x => x.Artist, StringComparer.CurrentCultureIgnoreCase)
                         .ThenBy(x => x.Title, StringComparer.CurrentCultureIgnoreCase))
            {
                _entries.Add(new BeatmapSetEntry
                {
                    OnlineId = s.OnlineId,
                    Artist = s.Artist,
                    Title = s.Title,
                    LocalBeatmaps = s.Beatmaps
                });
            }
            BeatmapGrid.ItemsSource = _view;

            if (_entries.Count == 0)
            {
                ShowStatus("No beatmaps with an online ID were found.");
                return;
            }

            ShowStatus("Authenticating with the osu! API …");
            using var api = new OsuApiClient();
            await api.AuthenticateAsync(clientId, secret, ct);

            var snapshot = _entries.ToList();
            foreach (var entry in snapshot)
                entry.Status = EntryStatus.Checking;

            // Statt pro Set eine Anfrage zu stellen, werden bis zu 50 Difficulties pro Anfrage abgefragt.
            var batches = snapshot
                .SelectMany(x => x.LocalBeatmaps.Keys)
                .Distinct()
                .Chunk(OsuApiClient.MaxBatchSize)
                .ToList();

            WorkProgress.Maximum = batches.Count;
            WorkProgress.Value = 0;

            var online = new Dictionary<int, OnlineBeatmap>();
            for (var i = 0; i < batches.Count; i++)
            {
                ShowStatus($"Checking beatmaps online … Request {i + 1} / {batches.Count}");

                foreach (var bm in await api.GetBeatmapsAsync(batches[i], ct))
                    online[bm.Id] = bm;

                WorkProgress.Value = i + 1;
                if (i < batches.Count - 1)
                    await Task.Delay(300, ct); // kleine Pause zwischen den Anfragen
            }

            if (online.Count == 0 || !online.Values.Any(b => b.Checksum != null))
                throw new InvalidOperationException("The API returned no usable beatmap data with checksums. A comparison is not possible.");

            foreach (var entry in snapshot)
                EvaluateEntry(entry, online);

            _view.Refresh();

            var outdated = _entries.Count(x => x.Status == EntryStatus.Outdated);
            var missing = _entries.Count(x => x.Status == EntryStatus.NotFoundOnline);
            var upToDate = _entries.Count(x => x.Status == EntryStatus.UpToDate);

            ShowStatus(
                $"Finished ({batches.Count} API requests): {outdated} outdated, {upToDate} up to date, {missing} no longer online. " +
                $"Skipped: {scan.SkippedLocalOnly} local sets, {scan.SkippedDeleted} deleted sets.");
        }
        catch (OperationCanceledException)
        {
            ShowStatus("Cancelled.");
        }
        catch (Exception ex)
        {
            ShowStatus("Check failed.");
            MessageBox.Show(this, ex.Message, "Check failed", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            WorkProgress.IsIndeterminate = false;
            SetBusy(false);
        }
    }

    private static void EvaluateEntry(BeatmapSetEntry entry, IReadOnlyDictionary<int, OnlineBeatmap> online)
    {
        int changed = 0, removed = 0;
        DateTimeOffset? latest = null;

        foreach (var (id, localMd5) in entry.LocalBeatmaps)
        {
            if (!online.TryGetValue(id, out var bm))
            {
                removed++; // Difficulty existiert online nicht mehr
                continue;
            }

            if (bm.Checksum != null && !string.Equals(bm.Checksum, localMd5, StringComparison.OrdinalIgnoreCase))
                changed++; // Difficulty wurde online geändert

            if (bm.LastUpdated is { } lu && (latest is null || lu > latest))
                latest = lu;
        }

        var updated = latest?.ToLocalTime().ToString("dd.MM.yyyy", CultureInfo.InvariantCulture) ?? "?";

        if (removed == entry.LocalBeatmaps.Count)
        {
            entry.Status = EntryStatus.NotFoundOnline;
            entry.Details = "None of the difficulties are still available online.";
        }
        else if (changed > 0 || removed > 0)
        {
            var parts = new List<string>();
            if (changed > 0) parts.Add($"{changed} difficulty/difficulties changed");
            if (removed > 0) parts.Add($"{removed} difficulty/difficulties removed online");
            entry.Status = EntryStatus.Outdated;
            entry.Details = $"{string.Join(", ", parts)} (updated online: {updated})";
            entry.IsSelected = true;
        }
        else
        {
            entry.Status = EntryStatus.UpToDate;
            entry.Details = $"Last updated: {updated}";
        }
    }

    // ---------- Download ----------

    private async void DownloadButton_Click(object sender, RoutedEventArgs e)
    {
        var targets = _entries.Where(x => x.IsSelected).ToList();
        if (targets.Count == 0)
        {
            Warn("Nothing is selected.");
            return;
        }

        var folder = DownloadFolderBox.Text.Trim();
        if (folder.Length == 0)
        {
            Warn("Please select a download folder.");
            return;
        }

        SaveSettings();
        SetBusy(true);
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;

        var mirror = (MirrorOption)MirrorBox.SelectedItem;
        var template = NoVideoCheck.IsChecked == true ? mirror.UrlNoVideo : mirror.UrlWithVideo;

        var total = targets.Count;
        var done = 0;
        var ok = 0;
        var failed = 0;

        WorkProgress.Maximum = total;
        WorkProgress.Value = 0;

        IProgress<int> progress = new Progress<int>(v =>
        {
            WorkProgress.Value = v;
            ShowStatus($"Downloading … {v} / {total}");
        });

        try
        {
            Directory.CreateDirectory(folder);

            foreach (var t in targets) t.DownloadState = "Waiting";

            // Bewusst nur 2 parallele Downloads, um die Mirrors nicht zu überlasten.
            await Parallel.ForEachAsync(
                targets,
                new ParallelOptions { MaxDegreeOfParallelism = 2, CancellationToken = ct },
                async (entry, token) =>
                {
                    entry.DownloadState = "Downloading …";
                    try
                    {
                        var url = string.Format(CultureInfo.InvariantCulture, template, entry.OnlineId);
                        var result = await BeatmapDownloader.DownloadAsync(url, folder, entry.OnlineId, entry.DisplayName, token);
                        entry.DownloadState = result == DownloadResult.AlreadyExists ? "Already exists" : "Finished";
                        Interlocked.Increment(ref ok);
                    }
                    catch (OperationCanceledException)
                    {
                        entry.DownloadState = "Cancelled";
                        throw;
                    }
                    catch (Exception ex)
                    {
                        entry.DownloadState = "Error: " + ex.Message;
                        Interlocked.Increment(ref failed);
                    }
                    progress.Report(Interlocked.Increment(ref done));
                });

            ShowStatus($"Finished: {ok} downloaded, {failed} failed. The .osz files are located in: {folder}");
        }
        catch (OperationCanceledException)
        {
            ShowStatus($"Cancelled ({ok} finished, {failed} failed).");
        }
        catch (Exception ex)
        {
            ShowStatus("Download failed.");
            MessageBox.Show(this, ex.Message, "Download failed", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            SetBusy(false);
        }
    }

    // ---------- Design (System / Hell / Dunkel) ----------

    private void ThemeBox_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        ApplyTheme(ThemeBox.SelectedIndex);

    // 0 = System, 1 = Hell, 2 = Dunkel, 3 = osu! (Dunkel + eigene Farben)
    private void ApplyTheme(int index)
    {
        ApplyBaseTheme(index);
        ApplyOsuSkin(index == 3);
    }

    // ThemeMode ist in WPF noch als experimentell markiert (WPF0001).
#pragma warning disable WPF0001
    private static void ApplyBaseTheme(int index)
    {
        Application.Current.ThemeMode = index switch
        {
            1 => ThemeMode.Light,
            2 or 3 => ThemeMode.Dark,
            _ => ThemeMode.System
        };
    }
#pragma warning restore WPF0001

    private void ApplyOsuSkin(bool on)
    {
        if (on)
        {
            Resources[typeof(Button)] = (Style)FindResource("OsuButtonStyle");
            Resources["PrimaryButtonStyle"] = (Style)FindResource("OsuPrimaryButtonStyle");
            Background = (Brush)FindResource("OsuBgBrush");
            Foreground = (Brush)FindResource("OsuTextBrush");
            BeatmapGrid.Style = (Style)FindResource("OsuDataGridStyle");
            WorkProgress.Foreground = (Brush)FindResource("OsuAccentBrush");
            SettingsBox.BorderBrush = (Brush)FindResource("OsuBorderBrush");
        }
        else
        {
            Resources[typeof(Button)] = _baseButtonStyle;
            Resources["PrimaryButtonStyle"] = _basePrimaryButtonStyle;
            ClearValue(BackgroundProperty);
            ClearValue(ForegroundProperty);
            BeatmapGrid.ClearValue(StyleProperty);
            WorkProgress.ClearValue(ForegroundProperty);
            SettingsBox.ClearValue(BorderBrushProperty);
        }
    }

    // ---------- Kleinkram ----------

    private void CancelButton_Click(object sender, RoutedEventArgs e) => _cts?.Cancel();

    private void SelectAll_Click(object sender, RoutedEventArgs e)
    {
        foreach (var entry in _view.Cast<BeatmapSetEntry>().ToList())
            entry.IsSelected = true;
    }

    private void SelectNone_Click(object sender, RoutedEventArgs e)
    {
        foreach (var entry in _entries)
            entry.IsSelected = false;
    }

    private void Filter_Changed(object sender, RoutedEventArgs e) => _view?.Refresh();

    private bool FilterEntry(object item) =>
        item is BeatmapSetEntry entry &&
        (HideUpToDateCheck.IsChecked != true || entry.Status != EntryStatus.UpToDate);

    private void BrowseDataFolder_Click(object sender, RoutedEventArgs e)
    {
        var path = PickFolder(DataFolderBox.Text);
        if (path != null) DataFolderBox.Text = path;
    }

    private void DetectDataFolder_Click(object sender, RoutedEventArgs e)
    {
        var path = LazerLibrary.DetectDataFolder();
        if (path != null)
            DataFolderBox.Text = path;
        else
            Warn("The osu!lazer data folder was not found. Please select it manually (in lazer: Settings → General → Maintenance → Open folder).");
    }

    private void BrowseDownloadFolder_Click(object sender, RoutedEventArgs e)
    {
        var path = PickFolder(DownloadFolderBox.Text);
        if (path != null) DownloadFolderBox.Text = path;
    }

    private void OpenDownloadFolder_Click(object sender, RoutedEventArgs e)
    {
        var folder = DownloadFolderBox.Text.Trim();
        if (folder.Length == 0) return;
        Directory.CreateDirectory(folder);
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{folder}\"") { UseShellExecute = true });
    }

    private void Hyperlink_RequestNavigate(object sender, RequestNavigateEventArgs e)
    {
        Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true });
        e.Handled = true;
    }

    private static string? PickFolder(string? initial)
    {
        var dialog = new OpenFolderDialog
        {
            InitialDirectory = Directory.Exists(initial) ? initial : ""
        };
        return dialog.ShowDialog() == true ? dialog.FolderName : null;
    }

    private void SetBusy(bool busy)
    {
        SettingsBox.IsEnabled = !busy;
        ScanButton.IsEnabled = !busy;
        DownloadButton.IsEnabled = !busy && _entries.Count > 0;
        CancelButton.IsEnabled = busy;
    }

    private void ShowStatus(string text) => StatusLabel.Text = text;

    private void Warn(string text) =>
        MessageBox.Show(this, text, "osu!lazer Beatmap Updater", MessageBoxButton.OK, MessageBoxImage.Warning);

    private void SaveSettings()
    {
        _settings.DataFolder = DataFolderBox.Text.Trim();
        _settings.DownloadFolder = DownloadFolderBox.Text.Trim();
        _settings.ClientId = ClientIdBox.Text.Trim();
        _settings.SetClientSecret(SecretBox.Password);
        _settings.MirrorIndex = Math.Max(0, MirrorBox.SelectedIndex);
        _settings.NoVideo = NoVideoCheck.IsChecked == true;
        _settings.Theme = Math.Max(0, ThemeBox.SelectedIndex);
        _settings.Save();
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        _cts?.Cancel();
        SaveSettings();
    }
}
