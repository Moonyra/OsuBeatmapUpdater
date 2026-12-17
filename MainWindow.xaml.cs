using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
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
    // {0} is replaced with the set ID. Additional mirrors can be added here.
    private static readonly MirrorOption[] Mirrors =
    {
        new("Nerinyan", "https://api.nerinyan.moe/d/{0}", "https://api.nerinyan.moe/d/{0}?noVideo=true"),
        new("catboy.best", "https://catboy.best/d/{0}", "https://catboy.best/d/{0}n"),
    };

    private readonly ObservableCollection<BeatmapSetEntry> _entries = new();
    private readonly AppSettings _settings;
    private readonly BeatmapScanService _scanService = new();
    private readonly BeatmapDownloadService _downloadService = new();
    private ICollectionView _view = null!;
    private CancellationTokenSource? _cts;
    private Style _baseButtonStyle = null!;
    private Style _basePrimaryButtonStyle = null!;

    public MainWindow()
    {
        InitializeComponent();

        // Keep the default styles so the osu! theme can be disabled again.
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
        ThemeBox.SelectedIndex = Math.Clamp(_settings.Theme, 0, 3); // Triggers ApplyTheme.
    }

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

            var progress = new Progress<ScanProgress>(UpdateScanProgress);
            var scan = await _scanService.ScanAsync(dataFolder, clientId, secret, progress, ct);

            BeatmapGrid.ItemsSource = null;
            foreach (var entry in scan.Entries)
            {
                _entries.Add(entry);
            }
            BeatmapGrid.ItemsSource = _view;

            if (_entries.Count == 0)
            {
                ShowStatus("No beatmaps with an online ID were found.");
                return;
            }
            _view.Refresh();

            var outdated = _entries.Count(x => x.Status == EntryStatus.Outdated);
            var incomplete = _entries.Count(x => x.Status == EntryStatus.Incomplete);
            var missing = _entries.Count(x => x.Status == EntryStatus.NotFoundOnline);
            var upToDate = _entries.Count(x => x.Status == EntryStatus.UpToDate);

            ShowStatus(
                $"Finished ({scan.ApiRequestCount} API requests): {outdated} outdated, {incomplete} with new difficulties, {upToDate} up to date, {missing} no longer online. " +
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

    private async void DownloadButton_Click(object sender, RoutedEventArgs e)
    {
        // Only what the list shows: hidden entries are never downloaded behind the user's back.
        var targets = _view.Cast<BeatmapSetEntry>().Where(x => x.IsSelected).ToList();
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

        if (MirrorBox.SelectedItem is not MirrorOption mirror)
        {
            SetBusy(false);
            Warn("Please select a download mirror.");
            return;
        }

        var template = NoVideoCheck.IsChecked == true ? mirror.UrlNoVideo : mirror.UrlWithVideo;

        var total = targets.Count;

        WorkProgress.Maximum = total;
        WorkProgress.Value = 0;

        var progress = new Progress<DownloadProgress>(update =>
        {
            update.Entry.DownloadState = update.State;
            if (update.Succeeded)
                update.Entry.IsSelected = false;
            WorkProgress.Value = update.Completed;
            ShowStatus($"Downloading … {update.Completed} / {update.Total}");
        });

        try
        {
            Directory.CreateDirectory(folder);
            var summary = await _downloadService.DownloadAsync(targets, folder, template, progress, ct);
            ShowStatus($"Finished: {summary.Downloaded} downloaded, {summary.Failed} failed. The .osz files are located in: {folder}");
        }
        catch (OperationCanceledException)
        {
            foreach (var entry in targets.Where(x => x.DownloadState == BeatmapDownloadService.WaitingState))
                entry.DownloadState = BeatmapDownloadService.CancelledState;

            var finished = targets.Count(entry => entry.DownloadState is "Finished" or "Already exists");
            var failed = targets.Count(entry => entry.DownloadState.StartsWith("Error:", StringComparison.Ordinal));
            ShowStatus($"Cancelled ({finished} finished, {failed} failed).");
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

    // ---------- Themes (System / Light / Dark) ----------

    private void ThemeBox_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        ApplyTheme(ThemeBox.SelectedIndex);

    // 0 = System, 1 = Light, 2 = Dark, 3 = osu! (dark with custom colors)
    private void ApplyTheme(int index)
    {
        ApplyBaseTheme(index);
        ApplyOsuSkin(index == 3);
    }

    // ThemeMode is still marked as experimental in WPF (WPF0001).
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

    // ---------- Helpers ----------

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

    private void UpdateScanProgress(ScanProgress progress)
    {
        WorkProgress.IsIndeterminate = progress.IsIndeterminate;
        if (progress.TotalRequests > 0)
        {
            WorkProgress.Maximum = progress.TotalRequests;
            WorkProgress.Value = progress.CompletedRequests;
        }

        ShowStatus(progress.Message);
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
