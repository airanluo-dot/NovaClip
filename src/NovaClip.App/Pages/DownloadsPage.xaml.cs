using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.ComponentModel;
using NovaClip.Core;
using NovaClip.Infrastructure;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace NovaClip.App.Pages;

public sealed partial class DownloadsPage : Page
{
    private readonly ObservableCollection<DownloadRow> _rows = [];
    private readonly Dictionary<Guid, DownloadRow> _rowById = [];
    private readonly ConcurrentDictionary<Guid, DownloadTaskSnapshot> _pendingSnapshots = new();
    private readonly DispatcherQueueTimer _coalesceTimer;
    private static readonly LocalizationService Text = new();

    public DownloadsPage()
    {
        InitializeComponent();
        TaskList.ItemsSource = _rows;
        foreach (var task in AppServices.Downloads.GetTasks()) AddRow(task);
        _coalesceTimer = DispatcherQueue.CreateTimer();
        _coalesceTimer.Interval = TimeSpan.FromMilliseconds(100);
        _coalesceTimer.IsRepeating = true;
        _coalesceTimer.Tick += CoalesceTimer_Tick;
        Loaded += DownloadsPage_Loaded;
        Unloaded += DownloadsPage_Unloaded;
        StartupDiagnostics.Info("DownloadsPage.Ready");
    }

    private async void NewFileButton_Click(object sender, RoutedEventArgs e)
    {
        NewFileButton.IsEnabled = false;
        try
        {
            var urlBox = new TextBox { Header = Text.GetString("DirectFile_Url"), PlaceholderText = "https://", MaxLength = 8192 };
            var nameBox = new TextBox { Header = Text.GetString("DirectFile_Name"), MaxLength = 180 };
            var folderBox = new TextBox { Header = Text.GetString("DirectFile_Folder"), Text = AppServices.Settings.DownloadDirectory, MaxLength = 1024 };
            var choose = new Button { Content = Text.GetString("DirectFile_ChooseFolder") };
            var error = new TextBlock { TextWrapping = TextWrapping.Wrap };
            var panel = new StackPanel { Spacing = 14, MinWidth = 300, MaxWidth = 520 };
            panel.Children.Add(urlBox); panel.Children.Add(nameBox); panel.Children.Add(folderBox); panel.Children.Add(choose); panel.Children.Add(error);
            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot, Title = Text.GetString("DirectFile_Title"), Content = panel,
                PrimaryButtonText = Text.GetString("DirectFile_Start"), CloseButtonText = Text.GetString("Common_Cancel"),
                DefaultButton = ContentDialogButton.Primary, IsPrimaryButtonEnabled = false
            };
            DownloadRequest? prepared = null;
            void Validate()
            {
                try
                {
                    prepared = DirectFileRequestFactory.Create(urlBox.Text, folderBox.Text, nameBox.Text,
                        new RetryPolicy(AppServices.Settings.MaxRetryAttempts));
                    dialog.IsPrimaryButtonEnabled = true;
                    error.Text = string.Empty;
                }
                catch (ArgumentException)
                {
                    prepared = null;
                    dialog.IsPrimaryButtonEnabled = false;
                    error.Text = string.IsNullOrWhiteSpace(urlBox.Text) ? string.Empty : Text.GetString("DirectFile_Invalid");
                }
            }
            var suggestedName = string.Empty;
            urlBox.TextChanged += (_, _) =>
            {
                if (string.IsNullOrWhiteSpace(nameBox.Text) || nameBox.Text == suggestedName)
                {
                    suggestedName = DirectFileRequestFactory.TryParseUrl(urlBox.Text, out var uri)
                        ? DirectFileRequestFactory.SuggestFileName(uri!)
                        : string.Empty;
                    nameBox.Text = suggestedName;
                }
                Validate();
            };
            nameBox.TextChanged += (_, _) => Validate();
            folderBox.TextChanged += (_, _) => Validate();
            choose.Click += async (_, _) =>
            {
                choose.IsEnabled = false;
                try
                {
                    if (App.MainWindow is not { } window) return;
                    var picker = new global::Windows.Storage.Pickers.FolderPicker();
                    picker.FileTypeFilter.Add("*");
                    WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(window));
                    var folder = await picker.PickSingleFolderAsync();
                    if (folder is not null) folderBox.Text = folder.Path;
                }
                catch (Exception exception)
                {
                    error.Text = Text.GetString("DirectFile_FolderFailed");
                    StartupDiagnostics.Warning("Direct file folder picker failed.", exception);
                }
                finally { choose.IsEnabled = true; }
            };
            dialog.PrimaryButtonClick += async (_, args) =>
            {
                args.Cancel = true;
                var deferral = args.GetDeferral();
                dialog.IsPrimaryButtonEnabled = false;
                try
                {
                    Validate();
                    if (prepared is null) return;
                    dialog.IsPrimaryButtonEnabled = false;
                    await AppServices.Downloads.EnqueueAsync(prepared);
                    args.Cancel = false;
                    StatusBar.Message = Text.GetString("Download_Queued");
                    StatusBar.Severity = InfoBarSeverity.Success;
                    StatusBar.IsOpen = true;
                }
                catch (Exception exception)
                {
                    error.Text = Text.GetString("DirectFile_CreateFailed");
                    StartupDiagnostics.Warning("Direct file task creation failed.", exception);
                }
                finally { dialog.IsPrimaryButtonEnabled = prepared is not null; deferral.Complete(); }
            };
            await dialog.ShowAsync();
        }
        catch (Exception exception)
        {
            StartupDiagnostics.Warning("Direct file dialog failed.", exception);
            StatusBar.Message = Text.GetString("DirectFile_CreateFailed");
            StatusBar.Severity = InfoBarSeverity.Error; StatusBar.IsOpen = true;
        }
        finally { NewFileButton.IsEnabled = true; }
    }

    internal void ShowSmokePreview()
    {
        if (Environment.GetEnvironmentVariable("NOVACLIP_CI_SMOKE") != "1") return;
        var now = DateTimeOffset.UtcNow;
        foreach (var state in new[] { DownloadTaskState.DownloadingVideo, DownloadTaskState.Paused, DownloadTaskState.Completed })
        {
            AddRow(new DownloadTaskSnapshot
            {
                Id = Guid.NewGuid(), PageUrl = "https://example.invalid/preview",
                Title = "NovaClip · UI preview / 界面检查", State = state,
                CreatedAt = now, UpdatedAt = now, OutputPath = "Preview.mp4",
                DownloadedBytes = state == DownloadTaskState.Completed ? 100 : 42,
                TotalBytes = 100
            });
        }
        TaskList.IsHitTestVisible = false;
    }

    private void AddRow(DownloadTaskSnapshot snapshot)
    {
        if (_rowById.ContainsKey(snapshot.Id)) return;
        var row = new DownloadRow(snapshot);
        _rowById[snapshot.Id] = row;
        _rows.Add(row);
        EmptyState.Visibility = Visibility.Collapsed;
    }

    private void DownloadsPage_Loaded(object sender, RoutedEventArgs e)
    {
        AppServices.Downloads.TaskChanged -= Downloads_TaskChanged;
        AppServices.Downloads.TaskChanged += Downloads_TaskChanged;
        foreach (var task in AppServices.Downloads.GetTasks()) QueueSnapshot(task);
        _coalesceTimer.Start();
    }

    private void Downloads_TaskChanged(object? sender, DownloadTaskSnapshot snapshot) =>
        QueueSnapshot(snapshot);

    private void QueueSnapshot(DownloadTaskSnapshot snapshot) =>
        _pendingSnapshots.AddOrUpdate(snapshot.Id, snapshot, (_, previous) =>
            IsOlder(snapshot, previous) ? previous : snapshot);

    private static bool IsOlder(DownloadTaskSnapshot candidate, DownloadTaskSnapshot current) =>
        candidate.RunId < current.RunId ||
        (candidate.RunId == current.RunId && candidate.UpdatedAt < current.UpdatedAt);

    private void CoalesceTimer_Tick(DispatcherQueueTimer sender, object? args)
    {
        foreach (var pair in _pendingSnapshots.ToArray())
        {
            if (!_pendingSnapshots.TryRemove(pair.Key, out var snapshot)) continue;
            if (_rowById.TryGetValue(snapshot.Id, out var row))
            {
                row.Update(snapshot);
            }
            else
            {
                AddRow(snapshot);
            }
        }
    }

    private void DownloadsPage_Unloaded(object sender, RoutedEventArgs e)
    {
        _coalesceTimer.Stop();
        AppServices.Downloads.TaskChanged -= Downloads_TaskChanged;
    }

    private async void PauseResumeButton_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not DownloadRow row) return;
        try
        {
            if (row.State is DownloadTaskState.Paused or DownloadTaskState.Failed) await AppServices.Downloads.ResumeAsync(row.Id);
            else if (row.State is not (DownloadTaskState.Completed or DownloadTaskState.Cancelled)) await AppServices.Downloads.PauseAsync(row.Id);
            StatusBar.Message = Text.GetString("Task_StateUpdated");
            StatusBar.Severity = InfoBarSeverity.Success;
            StatusBar.IsOpen = true;
        }
        catch (Exception exception)
        {
            StatusBar.Message = Text.Format("Error_WithCode", "TASK_ACTION_FAILED");
            StatusBar.Severity = InfoBarSeverity.Error;
            StatusBar.IsOpen = true;
            StartupDiagnostics.Warning("Download task action failed.", exception);
        }
    }

    private async void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not DownloadRow row) return;
        try
        {
            await AppServices.Downloads.CancelAsync(row.Id);
            StatusBar.Message = Text.GetString("Task_CancelRequested");
            StatusBar.Severity = InfoBarSeverity.Informational;
            StatusBar.IsOpen = true;
        }
        catch (Exception exception)
        {
            StatusBar.Message = Text.Format("Error_WithCode", "TASK_CANCEL_FAILED");
            StatusBar.Severity = InfoBarSeverity.Error;
            StatusBar.IsOpen = true;
            StartupDiagnostics.Warning("Download cancellation failed.", exception);
        }
    }

    public sealed class DownloadRow : INotifyPropertyChanged
    {
        public DownloadRow(DownloadTaskSnapshot snapshot) => Snapshot = snapshot;

        public event PropertyChangedEventHandler? PropertyChanged;
        public DownloadTaskSnapshot Snapshot { get; private set; }
        public Guid Id => Snapshot.Id;
        public string Title => Snapshot.Title;
        public string OutputPath => Snapshot.OutputPath;
        public DownloadTaskState State => Snapshot.State;
        public string StateText
        {
            get
            {
                if (State == DownloadTaskState.Failed && Snapshot.ErrorCode is { Length: > 0 and <= 48 } code)
                    return code switch
                    {
                        "DOWNLOAD_HTTP_403" => Text.GetString("Downloads_Http403"),
                        "DOWNLOAD_HTTP_403_INVALID_TOKEN" => Text.GetString("Downloads_Http403InvalidToken"),
                        "DOWNLOAD_HTTP_403_INSUFFICIENT_SCOPE" => Text.GetString("Downloads_Http403InsufficientScope"),
                        _ => Text.Format("Error_WithCode", code)
                    };
                var localized = Text.GetString("DownloadState_" + State);
                return string.IsNullOrWhiteSpace(localized) ? State.ToString() : localized;
            }
        }
        public bool CanPauseResume => State is DownloadTaskState.Paused or DownloadTaskState.Failed
            or DownloadTaskState.Queued or DownloadTaskState.Resolving
            or DownloadTaskState.DownloadingVideo or DownloadTaskState.DownloadingAudio
            or DownloadTaskState.DownloadingSegments or DownloadTaskState.DownloadingFile;
        public bool CanCancel => State is not (DownloadTaskState.Completed or DownloadTaskState.Cancelled);
        public string PauseResumeText => Text.GetString(State is DownloadTaskState.Paused or DownloadTaskState.Failed
            ? "Downloads_ResumeAction" : "Downloads_PauseAction");
        public string? ErrorMessage => Snapshot.ErrorMessage;
        public double ProgressFraction => State == DownloadTaskState.Completed ? 1 :
            Snapshot.TotalBytes is > 0 ? Math.Clamp((double)Snapshot.DownloadedBytes / Snapshot.TotalBytes.Value, 0, 1) : 0;

        public void Update(DownloadTaskSnapshot snapshot)
        {
            if (Snapshot == snapshot || IsOlder(snapshot, Snapshot)) return;
            Snapshot = snapshot;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(string.Empty));
        }
    }
}
