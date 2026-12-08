using Sparxie.Desktop.Services;
using Sparxie.Infrastructure.Update;

namespace Sparxie.Desktop.ViewModels;

/// <summary>
/// 更新弹窗 ViewModel：对外不暴露“差分 / 完整包”等内部更新方式，仅展示版本号、进度与操作。
/// </summary>
public sealed class UpdateViewModel : ObservableObject
{
    private readonly UpdateCoordinator _coordinator;
    private readonly UpdateCheckResult? _checkResult;
    private CancellationTokenSource? _downloadCts;
    private UpdateState _state;
    private double _progressPercent;
    private bool _isProgressIndeterminate;
    private string _progressBytesText = string.Empty;
    private string _progressPercentText = string.Empty;
    private string _statusText = string.Empty;
    private string _errorMessage = string.Empty;
    private int _selectedSourceIndex;
    private bool _autoRestart;

    public UpdateViewModel(UpdateCoordinator coordinator, UpdateCheckResult? checkResult, string changelogMarkdown)
    {
        _coordinator = coordinator;
        _checkResult = checkResult;
        ChangelogMarkdown = changelogMarkdown;
        _selectedSourceIndex = (int)coordinator.CurrentSource;
        _autoRestart = coordinator.AutoRestartAfterUpdate;

        if (checkResult is not null)
        {
            var eligibility = coordinator.CheckEligibility(checkResult.Manifest);
            if (!eligibility.CanAutoUpdate)
            {
                _state = UpdateState.NotSupported;
                _errorMessage = eligibility.Reason ?? "当前环境不支持自动更新，请手动下载。";
            }
            else
            {
                _state = UpdateState.Available;
            }
        }
        else
        {
            _state = UpdateState.Idle;
        }

        UpdateNowCommand = new AsyncRelayCommand(StartUpdateAsync, () => CanUpdateNow);
        CancelUpdateCommand = new RelayCommand(CancelUpdate, () => IsUpdating);
        RestartCommand = new RelayCommand(RestartApp, () => IsReadyToRestart);
        RemindLaterCommand = new RelayCommand(() => RequestClose?.Invoke(), () => !IsUpdating);
        IgnoreVersionCommand = new RelayCommand(IgnoreThisVersion, () => !IsUpdating);
    }

    public event Action? RequestClose;

    public event Func<Task<bool>>? ConfirmRestartWhileGameRunning;

    public bool HasUpdate => _checkResult is not null;

    public string CurrentVersion => _coordinator.CurrentVersion;

    public string TargetVersion => _checkResult?.Manifest.Version ?? _coordinator.CurrentVersion;

    public string PublishedTimeText => _checkResult?.Manifest.PublishedAt is { } dt && dt != default
        ? dt.LocalDateTime.ToString("yyyy-MM-dd HH:mm")
        : "未知";

    public string ReleasePageUrl => !string.IsNullOrWhiteSpace(_checkResult?.Manifest.ReleasePage)
        ? _checkResult!.Manifest.ReleasePage
        : UpdateConstants.ReleasesBaseUrl;

    public string ManualDownloadUrl => _checkResult?.Manifest.FullPackage.Url ?? ReleasePageUrl;

    public string ChangelogMarkdown { get; }

    public AsyncRelayCommand UpdateNowCommand { get; }
    public RelayCommand CancelUpdateCommand { get; }
    public RelayCommand RestartCommand { get; }
    public RelayCommand RemindLaterCommand { get; }
    public RelayCommand IgnoreVersionCommand { get; }

    public int SelectedSourceIndex
    {
        get => _selectedSourceIndex;
        set
        {
            if (value < 0 || value > 3) return;
            if (SetProperty(ref _selectedSourceIndex, value))
            {
                _coordinator.SetSource((UpdateSourcePreference)value);
            }
        }
    }

    public bool AutoRestartAfterUpdate
    {
        get => _autoRestart;
        set
        {
            if (SetProperty(ref _autoRestart, value))
            {
                _coordinator.AutoRestartAfterUpdate = value;
            }
        }
    }

    public UpdateState State
    {
        get => _state;
        private set
        {
            if (SetProperty(ref _state, value))
            {
                OnPropertyChanged(nameof(CanUpdateNow));
                OnPropertyChanged(nameof(IsUpdating));
                OnPropertyChanged(nameof(IsReadyToRestart));
                OnPropertyChanged(nameof(ShowUpdateNowButton));
                OnPropertyChanged(nameof(ShowProgress));
                OnPropertyChanged(nameof(CanChangeSource));
                UpdateNowCommand.NotifyCanExecuteChanged();
                CancelUpdateCommand.NotifyCanExecuteChanged();
                RestartCommand.NotifyCanExecuteChanged();
                RemindLaterCommand.NotifyCanExecuteChanged();
                IgnoreVersionCommand.NotifyCanExecuteChanged();
            }
        }
    }

    public bool CanUpdateNow => State is UpdateState.Available or UpdateState.Error;
    public bool IsUpdating => State is UpdateState.Downloading or UpdateState.Verifying or UpdateState.Applying;
    public bool IsReadyToRestart => State == UpdateState.ReadyToRestart;
    public bool ShowUpdateNowButton => State is UpdateState.Available or UpdateState.Error or UpdateState.NotSupported;
    public bool ShowProgress => IsUpdating || IsReadyToRestart;
    public bool CanChangeSource => !IsUpdating && !IsReadyToRestart;

    public double ProgressPercent
    {
        get => _progressPercent;
        private set => SetProperty(ref _progressPercent, value);
    }

    public bool IsProgressIndeterminate
    {
        get => _isProgressIndeterminate;
        private set => SetProperty(ref _isProgressIndeterminate, value);
    }

    public string ProgressBytesText
    {
        get => _progressBytesText;
        private set => SetProperty(ref _progressBytesText, value);
    }

    public string ProgressPercentText
    {
        get => _progressPercentText;
        private set => SetProperty(ref _progressPercentText, value);
    }

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    public string ErrorMessage
    {
        get => _errorMessage;
        private set
        {
            if (SetProperty(ref _errorMessage, value))
            {
                OnPropertyChanged(nameof(HasError));
            }
        }
    }

    public bool HasError => !string.IsNullOrWhiteSpace(ErrorMessage);

    public void CancelIfRunning()
    {
        _downloadCts?.Cancel();
    }

    private async Task StartUpdateAsync()
    {
        if (_checkResult is null || !CanUpdateNow)
        {
            return;
        }

        ErrorMessage = string.Empty;
        StatusText = "正在连接更新源…";
        ProgressBytesText = string.Empty;
        ProgressPercentText = string.Empty;
        ProgressPercent = 0;
        IsProgressIndeterminate = true;
        State = UpdateState.Downloading;

        _downloadCts?.Dispose();
        _downloadCts = new CancellationTokenSource();
        var token = _downloadCts.Token;

        var progress = new Progress<UpdateProgress>(OnProgress);

        try
        {
            await _coordinator.ApplyUpdateAsync(
                _checkResult.Manifest,
                _checkResult.Mirrors,
                (UpdateSourcePreference)SelectedSourceIndex,
                progress,
                token).ConfigureAwait(true);

            _coordinator.ClearIgnoredVersion();
            State = UpdateState.ReadyToRestart;
            IsProgressIndeterminate = false;
            ProgressPercent = 100;
            ProgressPercentText = "100%";
            StatusText = "更新已完成，重启后生效。";

            if (AutoRestartAfterUpdate)
            {
                await RestartInternalAsync().ConfigureAwait(true);
            }
        }
        catch (OperationCanceledException)
        {
            State = UpdateState.Available;
            StatusText = string.Empty;
            ErrorMessage = "已取消更新。";
        }
        catch (Exception ex)
        {
            DesktopLog.Write("自动更新失败", ex);
            State = UpdateState.Error;
            StatusText = string.Empty;
            ErrorMessage = ex is AggregateException agg && agg.InnerExceptions.Count > 0
                ? $"更新失败：{agg.InnerExceptions[0].Message}"
                : $"更新失败：{ex.Message}";
        }
    }

    private void OnProgress(UpdateProgress p)
    {
        State = p.State;
        if (!string.IsNullOrWhiteSpace(p.StatusText))
        {
            StatusText = p.StatusText;
        }

        if (p.State == UpdateState.Downloading && p.TotalBytes > 0)
        {
            IsProgressIndeterminate = false;
            var ratio = Math.Clamp((double)p.DownloadedBytes / p.TotalBytes, 0, 1);
            ProgressPercent = ratio * 100;
            ProgressPercentText = $"{ratio:P0}";
            ProgressBytesText = $"{FormatSize(p.DownloadedBytes)} / {FormatSize(p.TotalBytes)}";
        }
        else if (p.State is UpdateState.Verifying or UpdateState.Applying)
        {
            IsProgressIndeterminate = true;
            ProgressPercentText = string.Empty;
        }
    }

    private void CancelUpdate()
    {
        _downloadCts?.Cancel();
    }

    private async void RestartApp()
    {
        await RestartInternalAsync().ConfigureAwait(true);
    }

    private async Task RestartInternalAsync()
    {
        if (_coordinator.HasActiveGameSession && ConfirmRestartWhileGameRunning is not null)
        {
            var confirmed = await ConfirmRestartWhileGameRunning.Invoke().ConfigureAwait(true);
            if (!confirmed)
            {
                return;
            }
        }

        if (!_coordinator.TryRestartViaShell(out var error))
        {
            ErrorMessage = error ?? "重启失败，请手动重新打开 Sparxie。";
        }
    }

    private void IgnoreThisVersion()
    {
        if (_checkResult is not null)
        {
            _coordinator.IgnoreVersion(_checkResult.Manifest.Version);
        }

        RequestClose?.Invoke();
    }

    private static string FormatSize(long bytes)
    {
        const double mb = 1024 * 1024;
        const double kb = 1024;
        return bytes >= mb ? $"{bytes / mb:F2} MB" : $"{bytes / kb:F0} KB";
    }
}
