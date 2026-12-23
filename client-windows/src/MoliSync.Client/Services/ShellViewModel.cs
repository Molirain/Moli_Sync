using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using MoliSync.Client.Logging;
using MoliSync.Client.Net;
using MoliSync.Client.Sync;

namespace MoliSync.Client.Services;

public sealed class RecordItem : INotifyPropertyChanged
{
    private static readonly (Color Start, Color End)[] Palette =
    {
        (Color.Parse("#3E7D68"), Color.Parse("#9FD3B8")),
        (Color.Parse("#B4644C"), Color.Parse("#E7B98D")),
        (Color.Parse("#3F617D"), Color.Parse("#A9C7DA")),
        (Color.Parse("#6D5D8C"), Color.Parse("#C9B8DC")),
        (Color.Parse("#8A6A2F"), Color.Parse("#E4C88E")),
        (Color.Parse("#2F5E55"), Color.Parse("#7FB6A3")),
    };

    private double _downloadPercent;
    private bool _isDownloading;
    private string? _localPath;
    private string? _error;
    private Bitmap? _thumbnail;
    private bool _thumbnailLoading;
    private string? _thumbnailPath;

    public RecordItem(CloudRecord record, string senderName, bool isMine)
    {
        Record = record;
        SenderName = senderName;
        IsMine = isMine;
        var index = Math.Abs(record.RecordId.GetHashCode(StringComparison.Ordinal)) % Palette.Length;
        var colors = Palette[index];
        AccentBrush = new LinearGradientBrush
        {
            StartPoint = new Avalonia.RelativePoint(0, 0, Avalonia.RelativeUnit.Relative),
            EndPoint = new Avalonia.RelativePoint(1, 1, Avalonia.RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(colors.Start, 0),
                new GradientStop(colors.End, 1),
            },
        };
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public CloudRecord Record { get; }

    public string RecordId => Record.RecordId;

    public bool IsMine { get; }

    public bool IsText => Record.IsText;

    public bool IsImage => Record.IsImage;

    public bool HasBlob => Record.HasBlob;

    public string SenderName { get; }

    public string Initial => SenderName.Length > 0 ? SenderName[..1] : "?";

    public string Text => Record.TextContent ?? string.Empty;

    public string FileName => string.IsNullOrWhiteSpace(Record.FileName) ? Record.RecordId : Record.FileName;

    public string KindLabel => IsText
        ? "TEXT"
        : Path.GetExtension(FileName).TrimStart('.').ToUpperInvariant() is { Length: > 0 } extension
            ? extension[..Math.Min(4, extension.Length)]
            : IsImage ? "IMG" : "FILE";

    public string TimeText => DateTimeOffset
        .FromUnixTimeMilliseconds(Record.CreatedAt)
        .ToLocalTime()
        .ToString("MM-dd HH:mm");

    public string SizeText => FormatBytes(Record.FileSize);

    public string TextMeta => IsText ? $"{Text.Length} 字符" : SizeText;

    public string Subtitle => $"{SenderName} · {TimeText}";

    public string SizeAndSender => HasBlob
        ? $"{SizeText} · {SenderName}"
        : $"来自 {SenderName}";

    public IBrush AccentBrush { get; }

    public double DownloadPercent
    {
        get => _downloadPercent;
        set => Set(ref _downloadPercent, value);
    }

    public bool IsDownloading
    {
        get => _isDownloading;
        set => Set(ref _isDownloading, value);
    }

    public string? LocalPath
    {
        get => _localPath;
        set => Set(ref _localPath, value);
    }

    public string? Error
    {
        get => _error;
        set => Set(ref _error, value);
    }

    /// <summary>Decoded preview image, loaded lazily from the on-disk cache.</summary>
    public Bitmap? Thumbnail
    {
        get => _thumbnail;
        private set
        {
            _thumbnail = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasThumbnail));
        }
    }

    public bool HasThumbnail => _thumbnail is not null;

    public bool ThumbnailLoading
    {
        get => _thumbnailLoading;
        private set => Set(ref _thumbnailLoading, value);
    }

    public string? ThumbnailPath => _thumbnailPath;

    public void MarkThumbnailLoading()
    {
        ThumbnailLoading = true;
    }

    public void SetThumbnail(string path)
    {
        _thumbnailPath = path;
        ThumbnailLoading = false;
        try
        {
            Thumbnail = new Bitmap(path);
        }
        catch (Exception)
        {
            Thumbnail = null;
        }
        OnPropertyChanged(nameof(ThumbnailPath));
    }

    public void ClearThumbnailLoading() => ThumbnailLoading = false;

    public bool IsDownloaded => !string.IsNullOrWhiteSpace(LocalPath) && File.Exists(LocalPath);

    public string DownloadLabel => IsDownloaded ? "打开" : "下载";

    public void MarkDownloaded(string path)
    {
        LocalPath = path;
        DownloadPercent = 100;
        IsDownloading = false;
        OnPropertyChanged(nameof(IsDownloaded));
        OnPropertyChanged(nameof(DownloadLabel));
    }

    public void MarkDownloadedIfEmpty(string path)
    {
        if (IsDownloaded)
        {
            return;
        }
        LocalPath = path;
        OnPropertyChanged(nameof(IsDownloaded));
        OnPropertyChanged(nameof(DownloadLabel));
    }

    public void MarkFailed(string error)
    {
        Error = error;
        IsDownloading = false;
    }

    public void MarkDownloading()
    {
        Error = null;
        DownloadPercent = 0;
        IsDownloading = true;
    }

    public void ReportDownload(long bytes)
    {
        if (Record.FileSize <= 0)
        {
            return;
        }
        DownloadPercent = Math.Clamp(bytes * 100.0 / Record.FileSize, 0, 100);
        OnPropertyChanged(nameof(DownloadPercent));
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes < 1024)
        {
            return $"{bytes} B";
        }
        if (bytes < 1024L * 1024)
        {
            return $"{bytes / 1024.0:F1} KB";
        }
        if (bytes < 1024L * 1024 * 1024)
        {
            return $"{bytes / (1024.0 * 1024):F1} MB";
        }
        return $"{bytes / (1024.0 * 1024 * 1024):F2} GB";
    }

    private void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return;
        }
        field = value;
        OnPropertyChanged(name);
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed class ShellViewModel : INotifyPropertyChanged
{
    private readonly IClientLog _log;
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private bool _thumbnailsRunning;
    private Action<string>? _p2pReceivedHandler;
    private AppSession? _session;
    private string _statusText = "未连接";
    private bool _isRefreshing;
    private double _thresholdMiB;
    private string? _updateNotification;
    private string? _updateUrl;
    private string _updateStatus = "尚未检查更新";
    private string _updateButtonText = "前往下载";
    private bool _isCheckingUpdates;
    private bool _isDownloadingUpdate;
    private bool _isDesktopUpdateReady;
    private StagedUpdate? _stagedDesktopUpdate;
    private string? _stagingVersion;
    private string? _serverUpdateMessage;
    private string? _serverUpdateUrl;
    private CancellationTokenSource? _stageCancellation;

    public ShellViewModel(AppSettings settings, IClientLog log)
    {
        Settings = settings;
        _log = log;
        _thresholdMiB = Math.Max(5, settings.CloudThresholdBytes / (1024.0 * 1024));
        Devices = new DeviceDirectory();
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public event Action<string>? Notification;

    public AppSettings Settings { get; private set; }

    public DeviceDirectory Devices { get; }

    public ObservableCollection<RecordItem> TextRecords { get; } = new();

    public ObservableCollection<RecordItem> ImageRecords { get; } = new();

    public ObservableCollection<RecordItem> FileRecords { get; } = new();

    public AppSession? Session => _session;

    public string DeviceId => _session?.DeviceId ?? string.Empty;

    public string OnlineText => Devices.OnlineText;

    public string StatusText
    {
        get => _statusText;
        private set => Set(ref _statusText, value);
    }

    public bool IsRefreshing
    {
        get => _isRefreshing;
        private set => Set(ref _isRefreshing, value);
    }

    public double ThresholdMiB
    {
        get => _thresholdMiB;
        set
        {
            var clamped = Math.Clamp(value, 5, 50);
            if (Math.Abs(_thresholdMiB - clamped) < 0.01)
            {
                return;
            }
            _thresholdMiB = clamped;
            Settings.CloudThresholdBytes = (long)(clamped * 1024 * 1024);
            OnPropertyChanged();
            OnPropertyChanged(nameof(ThresholdText));
        }
    }

    public string ThresholdText => $"{ThresholdMiB:0} MiB";

    public string ServerDisplay => Settings.ServerUrl;

    public string DataDirectory => Settings.DataDirectory;

    public string CertificateDisplay => _session is { } session
        ? $"{session.Identity.CommonName}（{session.Identity.Issuer}）"
        : "连接后自动读取 Windows 证书库";

    public ReadOnlyObservableCollection<DeviceView> Peers => Devices.Peers;

    public DeviceView? SelfDevice => Devices.Self;

    public string Version => typeof(ShellViewModel).Assembly.GetName().Version?.ToString(3) ?? "0.5.3";

    /// <summary>Banner text; null hides the banner entirely.</summary>
    public string? UpdateNotification
    {
        get => _updateNotification;
        private set
        {
            if (Set(ref _updateNotification, value))
            {
                OnPropertyChanged(nameof(HasUpdateNotification));
            }
        }
    }

    public bool HasUpdateNotification => !string.IsNullOrEmpty(_updateNotification);

    public string? UpdateUrl
    {
        get => _updateUrl;
        private set => Set(ref _updateUrl, value);
    }

    public string UpdateStatusText
    {
        get => _updateStatus;
        private set => Set(ref _updateStatus, value);
    }

    public bool IsCheckingUpdates
    {
        get => _isCheckingUpdates;
        private set => Set(ref _isCheckingUpdates, value);
    }

    public string UpdateButtonText
    {
        get => _updateButtonText;
        private set => Set(ref _updateButtonText, value);
    }

    public bool IsDownloadingUpdate
    {
        get => _isDownloadingUpdate;
        private set => Set(ref _isDownloadingUpdate, value);
    }

    public bool IsDesktopUpdateReady
    {
        get => _isDesktopUpdateReady;
        private set => Set(ref _isDesktopUpdateReady, value);
    }

    public string DeviceName
    {
        get => Settings.DeviceName;
        set
        {
            if (Settings.DeviceName == value)
            {
                return;
            }
            Settings.DeviceName = value;
            OnPropertyChanged();
        }
    }

    public void Attach(AppSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        Detach();
        _session = session;
        UpdateSettings(session.Settings);
        _p2pReceivedHandler = path => Dispatcher.UIThread.Post(
            () => Notification?.Invoke($"收到 P2P 文件：{Path.GetFileName(path)}"));
        _session.P2p.FileReceived += _p2pReceivedHandler;
        _session.Dispatcher.WelcomeReceived += OnWelcome;
        _session.Dispatcher.PresenceChanged += OnPresence;
        _session.Dispatcher.RecordReceived += OnRecordReceived;

        var welcome = session.Dispatcher.Welcome;
        var self = new DeviceView
        {
            DeviceId = welcome is { DeviceId.Length: > 0 } ? welcome.DeviceId : session.DeviceId,
            Fingerprint = session.Identity.DeviceId,
            Name = Settings.DeviceName,
            Platform = "windows",
            CommonName = session.Identity.CommonName,
            Endpoints = session.P2p.Endpoints().ToList(),
        };
        Devices.Reset(self, welcome?.Devices ?? Array.Empty<DeviceView>());
        StatusText = "已连接";
        OnPropertyChanged(nameof(Session));
        OnPropertyChanged(nameof(DeviceId));
        OnPropertyChanged(nameof(CertificateDisplay));
        OnPropertyChanged(nameof(ServerDisplay));
        OnPropertyChanged(nameof(DataDirectory));
        OnPropertyChanged(nameof(DeviceName));
        OnPropertyChanged(nameof(OnlineText));

        // Best effort and off the connect path: never delay the shell for a
        // release lookup.
        _ = CheckForUpdatesAsync(false);
    }

    public void Detach()
    {
        if (_session is null)
        {
            return;
        }
        _session.Dispatcher.WelcomeReceived -= OnWelcome;
        _session.Dispatcher.PresenceChanged -= OnPresence;
        _session.Dispatcher.RecordReceived -= OnRecordReceived;
        if (_p2pReceivedHandler is not null)
        {
            _session.P2p.FileReceived -= _p2pReceivedHandler;
            _p2pReceivedHandler = null;
        }
        _stageCancellation?.Cancel();
        _stageCancellation?.Dispose();
        _stageCancellation = null;
        _stagedDesktopUpdate = null;
        _stagingVersion = null;
        _serverUpdateMessage = null;
        _serverUpdateUrl = null;
        IsDownloadingUpdate = false;
        IsDesktopUpdateReady = false;
        UpdateButtonText = "前往下载";
        UpdateNotification = null;
        _session = null;
        TextRecords.Clear();
        ImageRecords.Clear();
        FileRecords.Clear();
        Devices.Reset(new DeviceView { DeviceId = string.Empty, Name = string.Empty }, Array.Empty<DeviceView>());
        StatusText = "未连接";
        OnPropertyChanged(nameof(Session));
        OnPropertyChanged(nameof(DeviceId));
        OnPropertyChanged(nameof(OnlineText));
    }

    /// <summary>
    /// Checks the desktop release namespace and asks the server whether the
    /// server itself is behind. When a newer desktop release with a direct
    /// archive asset is found, it is silently downloaded, verified and staged
    /// in the background (VS Code style) so clicking "重启以更新" swaps and
    /// restarts immediately.
    /// </summary>
    public async Task CheckForUpdatesAsync(bool force, CancellationToken cancellationToken = default)
    {
        var session = _session;
        if (session is null)
        {
            UpdateStatusText = "尚未连接服务器";
            return;
        }

        IsCheckingUpdates = true;
        try
        {
            var desktop = await session.Updates.CheckAsync(force, cancellationToken).ConfigureAwait(true);
            var serverInfo = await session.Cloud.GetServerInfoAsync(cancellationToken).ConfigureAwait(true);

            var serverUpdate = serverInfo?.ServerUpdate;
            if (serverUpdate is { UpToDate: false, Latest: { Length: > 0 } latest })
            {
                _serverUpdateMessage = $"服务端 {latest} 已发布（当前 {serverUpdate.Current}），请升级服务器";
                _serverUpdateUrl = serverUpdate.UpdateUrl;
            }
            else
            {
                _serverUpdateMessage = null;
                _serverUpdateUrl = null;
            }

            if (desktop is not null && UpdateChecker.Compare(desktop.Version, session.Updates.CurrentVersion) > 0)
            {
                if (!string.IsNullOrWhiteSpace(desktop.DownloadUrl))
                {
                    if (_stagedDesktopUpdate is { } already &&
                        string.Equals(already.Version, desktop.Version, StringComparison.Ordinal))
                    {
                        ApplyReadyBanner(desktop);
                    }
                    else
                    {
                        UpdateUrl = desktop.Url;
                        UpdateStatusText = $"发现新版本 {desktop.Version}，正在后台准备更新…";
                        if (force)
                        {
                            UpdateButtonText = "后台准备中…";
                            UpdateNotification = CombineUpdateBanner($"正在后台下载桌面端 {desktop.Version}…");
                        }
                        else if (_serverUpdateMessage is not null)
                        {
                            UpdateButtonText = "前往下载";
                            UpdateNotification = _serverUpdateMessage;
                            UpdateUrl = _serverUpdateUrl ?? desktop.Url;
                        }
                        _ = StageDesktopUpdateInBackgroundAsync(session, desktop);
                    }
                    return;
                }

                // Release has no direct archive asset: fall back to browser link.
                IsDesktopUpdateReady = false;
                UpdateButtonText = "前往下载";
                UpdateUrl = desktop.Url;
                UpdateNotification = CombineUpdateBanner(
                    $"桌面端 {desktop.Version} 已发布（当前 {session.Updates.CurrentVersion}）");
                UpdateStatusText = "发现可用更新";
                return;
            }

            _stagedDesktopUpdate = null;
            IsDesktopUpdateReady = false;
            UpdateButtonText = "前往下载";
            UpdateNotification = _serverUpdateMessage;
            UpdateUrl = _serverUpdateUrl;
            UpdateStatusText = _serverUpdateMessage is not null
                ? "服务端有可用更新"
                : session.Updates.LastError is { Length: > 0 } error
                    ? $"检查失败：{error}"
                    : $"已是最新版本（{session.Updates.CurrentVersion}）";
        }
        finally
        {
            IsCheckingUpdates = false;
        }
    }

    private async Task StageDesktopUpdateInBackgroundAsync(AppSession session, UpdateRelease release)
    {
        if (IsDownloadingUpdate && string.Equals(_stagingVersion, release.Version, StringComparison.Ordinal))
        {
            return;
        }

        _stageCancellation?.Cancel();
        _stageCancellation?.Dispose();
        var cts = new CancellationTokenSource();
        _stageCancellation = cts;
        _stagingVersion = release.Version;

        IsDownloadingUpdate = true;
        IsDesktopUpdateReady = false;
        try
        {
            var progress = new Progress<UpdateDownloadProgress>(value =>
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (!ReferenceEquals(_session, session))
                    {
                        return;
                    }
                    var percentText = value.TotalBytes > 0
                        ? $"{value.Percent:0}%"
                        : RecordItem.FormatBytes(value.DownloadedBytes);
                    UpdateStatusText = $"正在后台下载 {release.Version}（{percentText}）…";
                    if (HasUpdateNotification)
                    {
                        UpdateButtonText = $"下载中 {percentText}";
                    }
                });
            });

            var staged = await Task.Run(
                () => session.Updater.StageAsync(release, progress, cts.Token),
                cts.Token).ConfigureAwait(true);

            if (!ReferenceEquals(_session, session) || cts.IsCancellationRequested)
            {
                return;
            }

            _stagedDesktopUpdate = staged;
            ApplyReadyBanner(release);
        }
        catch (OperationCanceledException)
        {
            // Session changed or shut down.
        }
        catch (Exception exception)
        {
            if (!ReferenceEquals(_session, session))
            {
                return;
            }
            _log.Warn($"background desktop update staging failed: {exception.Message}");
            IsDesktopUpdateReady = false;
            UpdateButtonText = "前往下载";
            UpdateUrl = release.Url;
            UpdateNotification = CombineUpdateBanner(
                $"桌面端 {release.Version} 已发布（自动准备失败，可前往手动下载）");
            UpdateStatusText = $"后台下载失败：{exception.Message}";
        }
        finally
        {
            if (ReferenceEquals(_session, session) && ReferenceEquals(_stageCancellation, cts))
            {
                _stagingVersion = null;
                IsDownloadingUpdate = false;
            }
        }
    }

    private void ApplyReadyBanner(UpdateRelease release)
    {
        IsDesktopUpdateReady = true;
        UpdateButtonText = "重启以更新";
        UpdateUrl = release.Url;
        UpdateNotification = CombineUpdateBanner($"桌面端 {release.Version} 已就绪，重启即可完成更新");
        UpdateStatusText = $"新版本 {release.Version} 已就绪，点击「重启以更新」即可完成升级";
    }

    private string CombineUpdateBanner(string desktopPart) =>
        string.IsNullOrEmpty(_serverUpdateMessage)
            ? desktopPart
            : $"{desktopPart}；{_serverUpdateMessage}";

    /// <summary>
    /// Applies the pre-staged desktop update and starts the new executable.
    /// Returns true when the new process was launched and the caller must exit
    /// immediately; returns false when no staged desktop update is ready.
    /// </summary>
    public bool TryApplyStagedDesktopUpdate(out string? error)
    {
        error = null;
        var session = _session;
        var staged = _stagedDesktopUpdate;
        if (session is null || staged is null)
        {
            return false;
        }

        try
        {
            session.Updater.ApplyAndRestart(staged);
            return true;
        }
        catch (OperationCanceledException exception)
        {
            error = exception.Message;
            return false;
        }
        catch (Exception exception)
        {
            _log.Error("applying staged desktop update failed", exception);
            error = $"应用更新失败：{exception.Message}";
            return false;
        }
    }

    public void DismissUpdate()
    {
        UpdateNotification = null;
    }

    public void UpdateSettings(AppSettings settings)    {
        ArgumentNullException.ThrowIfNull(settings);
        settings.Normalize();
        Settings = settings;
        _thresholdMiB = Math.Clamp(settings.CloudThresholdBytes / (1024.0 * 1024), 5, 50);
        OnPropertyChanged(nameof(Settings));
        OnPropertyChanged(nameof(ThresholdMiB));
        OnPropertyChanged(nameof(ThresholdText));
        OnPropertyChanged(nameof(ServerDisplay));
        OnPropertyChanged(nameof(DataDirectory));
        OnPropertyChanged(nameof(CertificateDisplay));
        OnPropertyChanged(nameof(DeviceName));
    }

    public async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        var session = _session;
        if (session is null)
        {
            return;
        }

        await _refreshGate.WaitAsync(cancellationToken).ConfigureAwait(true);
        try
        {
            IsRefreshing = true;
            var records = await session.Cloud.ListAsync(null, 100, cancellationToken).ConfigureAwait(true);
            ApplyRecords(records, session.DeviceId);
            StatusText = $"已同步 · {DateTime.Now:HH:mm}";
            QueueThumbnailLoad();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            _log.Warn("loading cloud records failed", exception);
            StatusText = "同步失败";
            Notification?.Invoke(exception.Message);
        }
        finally
        {
            IsRefreshing = false;
            _refreshGate.Release();
        }
    }

    /// <summary>
    /// Loads preview images for every image record that has no decoded
    /// thumbnail yet. Downloads go to a per-record cache directory, so this is
    /// cheap on subsequent refreshes.
    /// </summary>
    public void QueueThumbnailLoad()
    {
        var session = _session;
        if (session is null || _thumbnailsRunning)
        {
            return;
        }

        _thumbnailsRunning = true;
        _ = Task.Run(async () =>
        {
            try
            {
                using var gate = new SemaphoreSlim(3);
                var pending = ImageRecords.ToArray();
                var tasks = pending.Select(async item =>
                {
                    if (item.HasThumbnail)
                    {
                        return;
                    }
                    await gate.WaitAsync().ConfigureAwait(false);
                    try
                    {
                        if (item.ThumbnailPath is { } cached && File.Exists(cached))
                        {
                            await Dispatcher.UIThread.InvokeAsync(() => item.SetThumbnail(cached));
                            return;
                        }
                        await Dispatcher.UIThread.InvokeAsync(item.MarkThumbnailLoading);
                        var path = await session.Cloud
                            .EnsureThumbnailAsync(item.Record, CancellationToken.None)
                            .ConfigureAwait(false);
                        await Dispatcher.UIThread.InvokeAsync(() => item.SetThumbnail(path));
                    }
                    catch (Exception exception)
                    {
                        _log.Debug($"thumbnail for {item.RecordId} failed: {exception.Message}");
                        await Dispatcher.UIThread.InvokeAsync(item.ClearThumbnailLoading);
                    }
                    finally
                    {
                        gate.Release();
                    }
                });
                await Task.WhenAll(tasks).ConfigureAwait(false);
            }
            finally
            {
                _thumbnailsRunning = false;
            }
        });
    }

    public async Task PostTextAsync(string text, CancellationToken cancellationToken)
    {
        var session = _session ?? throw new InvalidOperationException("尚未连接服务器");
        if (string.IsNullOrWhiteSpace(text))
        {
            throw new InvalidOperationException("文字不能为空");
        }
        if (text.Length > 64 * 1024)
        {
            throw new InvalidOperationException("文字不能超过 64 KiB");
        }

        await session.Cloud.PostTextAsync(text, cancellationToken).ConfigureAwait(true);
        await RefreshAsync(cancellationToken).ConfigureAwait(true);
    }

    public async Task UploadAsync(
        IReadOnlyList<string> files,
        string kind,
        IProgress<(int FileIndex, long Bytes, long Total)>? progress,
        CancellationToken cancellationToken)
    {
        var session = _session ?? throw new InvalidOperationException("尚未连接服务器");
        var total = files.Sum(path => new FileInfo(path).Length);
        var completedBytes = 0L;
        for (var index = 0; index < files.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = files[index];
            var length = new FileInfo(path).Length;
            await using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                128 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            var fileIndex = index;
            var completed = completedBytes;
            var fileProgress = new Progress<long>(bytes =>
                progress?.Report((fileIndex, completed + bytes, total)));
            await session.Cloud.UploadAsync(
                kind,
                Path.GetFileName(path),
                MimeTypes.FromFileName(path),
                stream,
                stream.Length,
                fileProgress,
                cancellationToken).ConfigureAwait(true);
            completedBytes += length;
        }
        await RefreshAsync(cancellationToken).ConfigureAwait(true);
    }

    /// <summary>
    /// Sends files directly to another device. The server issues a 32-byte
    /// session ticket; the same ticket is also pushed to the receiver, which
    /// validates it before accepting a single byte.
    /// </summary>
    public async Task<string> SendP2pAsync(
        IReadOnlyList<string> paths,
        DeviceView target,
        IProgress<long>? progress,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(paths);
        ArgumentNullException.ThrowIfNull(target);
        if (paths.Count == 0)
        {
            throw new ArgumentException("no files selected", nameof(paths));
        }

        var session = _session ?? throw new InvalidOperationException("尚未连接服务器");
        var completion = new TaskCompletionSource<P2pSession>(TaskCreationOptions.RunContinuationsAsynchronously);

        void OnTicket(P2pSession ticket)
        {
            if (string.Equals(ticket.FromDeviceId, session.DeviceId, StringComparison.Ordinal) &&
                string.Equals(ticket.ToDeviceId, target.DeviceId, StringComparison.Ordinal))
            {
                completion.TrySetResult(ticket);
            }
        }

        void OnServerError(string code, string message)
        {
            if (code is "peer_unavailable" or "session_failed" or "not_registered" or "invalid_message")
            {
                var detail = string.Equals(code, "peer_unavailable", StringComparison.Ordinal)
                    ? "目标设备当前不在线"
                    : string.IsNullOrWhiteSpace(message)
                        ? "服务器拒绝了 P2P 会话请求"
                        : message;
                completion.TrySetException(new InvalidOperationException(detail));
            }
        }

        session.Control.SessionTicketReceived += OnTicket;
        session.Control.ServerErrorReceived += OnServerError;
        try
        {
            if (!await session.Control
                    .RequestSessionAsync(target.DeviceId, Path.GetFileName(paths[0]), cancellationToken)
                    .ConfigureAwait(true))
            {
                throw new InvalidOperationException("控制面未连接，无法协商 P2P 会话");
            }

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            await using var cancelReg = cancellationToken.Register(
                static state => ((TaskCompletionSource<P2pSession>)state!).TrySetCanceled(),
                completion);
            await using var timeoutReg = timeout.Token.Register(
                static state => ((TaskCompletionSource<P2pSession>)state!).TrySetException(
                    new TimeoutException("协商 P2P 会话超时，请确认目标设备在线后重试")),
                completion);

            var ticket = await completion.Task.ConfigureAwait(true);
            var endpoints = ticket.Devices
                .FirstOrDefault(device => string.Equals(device.DeviceId, target.DeviceId, StringComparison.Ordinal))
                ?.Endpoints ?? target.Endpoints;

            var path = await session.CreateP2pSender()
                .SendAsync(ticket, endpoints, paths, Settings.DeviceName, progress, cancellationToken)
                .ConfigureAwait(true);

            var via = path switch
            {
                ConnectionPath.Lan => "局域网直连",
                ConnectionPath.Vpn => "VPN 直连",
                _ => "服务端中继",
            };
            return $"已通过 {via} 发送到 {target.Name}";
        }
        finally
        {
            session.Control.SessionTicketReceived -= OnTicket;
            session.Control.ServerErrorReceived -= OnServerError;
        }
    }

    public async Task<string> DownloadAsync(
        RecordItem item,
        IProgress<long>? progress,
        CancellationToken cancellationToken)
    {
        var session = _session ?? throw new InvalidOperationException("尚未连接服务器");
        item.MarkDownloading();
        try
        {
            var downloadProgress = new Progress<long>(bytes =>
            {
                item.ReportDownload(bytes);
                progress?.Report(bytes);
            });
            var result = await session.Cloud
                .DownloadAsync(item.Record, downloadProgress, cancellationToken)
                .ConfigureAwait(true);
            item.MarkDownloaded(result.FilePath);
            return result.FilePath;
        }
        catch (Exception exception)
        {
            item.MarkFailed(exception.Message);
            throw;
        }
    }

    public async Task DeleteAsync(RecordItem item, CancellationToken cancellationToken)
    {
        var session = _session ?? throw new InvalidOperationException("尚未连接服务器");
        await session.Cloud.DeleteAsync(item.RecordId, cancellationToken).ConfigureAwait(true);
        TextRecords.Remove(item);
        ImageRecords.Remove(item);
        FileRecords.Remove(item);
    }

    public bool CanUseCloud(long size) => size <= Settings.CloudThresholdBytes;

    public void Notify(string message) => Notification?.Invoke(message);

    private void ApplyRecords(IReadOnlyList<CloudRecord> records, string localDeviceId)
    {
        TextRecords.Clear();
        ImageRecords.Clear();
        FileRecords.Clear();
        foreach (var record in records)
        {
            var sender = string.IsNullOrWhiteSpace(record.SenderName)
                ? record.SenderDeviceId[..Math.Min(8, record.SenderDeviceId.Length)]
                : record.SenderName;
            var item = new RecordItem(
                record,
                sender,
                string.Equals(record.SenderDeviceId, localDeviceId, StringComparison.Ordinal));
            if (record.IsText)
            {
                TextRecords.Add(item);
            }
            else if (record.IsImage)
            {
                ImageRecords.Add(item);
            }
            else
            {
                FileRecords.Add(item);
            }
        }
    }

    private void OnWelcome(WelcomeState welcome)
    {
        Dispatcher.UIThread.Post(() =>
        {
            var self = new DeviceView
            {
                DeviceId = welcome.DeviceId,
                Fingerprint = _session?.Identity.DeviceId ?? string.Empty,
                Name = Settings.DeviceName,
                Platform = "windows",
                CommonName = _session?.Identity.CommonName,
                Endpoints = _session?.P2p.Endpoints().ToList() ?? new List<EndpointModel>(),
            };
            Devices.Reset(self, welcome.Devices);
            StatusText = "已连接";
            OnPropertyChanged(nameof(OnlineText));
            OnPropertyChanged(nameof(Peers));
            OnPropertyChanged(nameof(SelfDevice));
            _ = RefreshAsync();
        });
    }

    private void OnPresence(PresenceUpdate update) =>
        Dispatcher.UIThread.Post(() =>
        {
            Devices.Apply(update);
            OnPropertyChanged(nameof(OnlineText));
            OnPropertyChanged(nameof(Peers));
            OnPropertyChanged(nameof(SelfDevice));
        });

    private void OnRecordReceived() =>
        Dispatcher.UIThread.Post(() => _ = RefreshAsync());

    private bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }
        field = value;
        OnPropertyChanged(name);
        return true;
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
