using System.Net;
using System.Windows;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FireflyFrp.Client.Models;
using FireflyFrp.Client.Services;

namespace FireflyFrp.Client.ViewModels;

public sealed partial class TunnelCardViewModel : ObservableObject
{
    private static readonly Brush OnlineBrush = new SolidColorBrush(Color.FromRgb(63, 185, 80));
    private static readonly Brush StartingBrush = new SolidColorBrush(Color.FromRgb(91, 140, 255));
    private static readonly Brush StoppingBrush = new SolidColorBrush(Color.FromRgb(210, 153, 34));
    private static readonly Brush ErrorBrush = new SolidColorBrush(Color.FromRgb(229, 83, 75));
    private static readonly Brush RemoteBrush = new SolidColorBrush(Color.FromRgb(139, 148, 158));
    private static readonly Brush ClosedBrush = new SolidColorBrush(Color.FromRgb(139, 148, 158));

    private readonly ClientSession _session;
    private readonly Func<Task> _refresh;
    private TunnelInfo _model;
    private bool _stopRequested;
    private bool _trafficExhausted;
    private bool _wasRunning;
    private volatile bool _capturingStartExit;
    private volatile FrpcExitInfo? _startAttemptExit;

    public event EventHandler? Deleted;

    [ObservableProperty] private string _id;
    [ObservableProperty] private string _name;
    [ObservableProperty] private string _typeLabel;
    [ObservableProperty] private string _localTarget;
    [ObservableProperty] private string _publicAddress = "";
    [ObservableProperty] private string _statusText = "隧道已关闭";
    [ObservableProperty] private string _errorText = "";
    [ObservableProperty] private string _trafficText = "流量 0 B";
    [ObservableProperty] private bool _isRunning;
    [ObservableProperty] private bool _isActive;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private bool _canCopy;
    [ObservableProperty] private bool _isTakeoverVisible;
    [ObservableProperty] private Brush _statusBrush = ClosedBrush;

    public bool CanToggle => !IsBusy;
    public string ServerUrl => _session.ServerUrl;
    public string TunnelName => Name;
    public string LocalIp => _model.LocalIp;
    public int LocalPort => _model.LocalPort;

    /// <summary>
    /// Applies name/local endpoint edits. Changing the endpoint rotates the
    /// tunnel token, so the tunnel is stopped first and restarted afterwards.
    /// </summary>
    public async Task UpdateDetailsAsync(string name, string localIp, int localPort)
    {
        if (IsBusy)
        {
            return;
        }

        var endpointChanged = localIp != LocalIp || localPort != LocalPort;
        var wasRunning = IsRunning;
        IsBusy = true;
        ErrorText = "";
        try
        {
            if (wasRunning)
            {
                _stopRequested = true;
                StatusText = "停止中…";
                StatusBrush = StoppingBrush;
                await _session.Frpc.StopAsync(Id);
                IsRunning = false;
                _wasRunning = false;
                OnPropertyChanged(nameof(IsRunning));
            }

            var response = await _session.Api.UpdateTunnelAsync(
                Id,
                new TunnelUpdateRequest
                {
                    Name = name.Trim(),
                    LocalIp = string.IsNullOrWhiteSpace(localIp) ? "127.0.0.1" : localIp.Trim(),
                    LocalPort = localPort,
                });

            if (!string.IsNullOrWhiteSpace(response.FrpcConfig))
            {
                _session.TunnelConfigs.Save(Id, response.FrpcConfig);
            }
            UpdateFrom(response.Tunnel);
            await SafeRefreshAsync();
        }
        catch (Exception ex)
        {
            ErrorText = ex.Message;
            IsBusy = false;
            OnPropertyChanged(nameof(IsRunning));
            throw;
        }
        finally
        {
            IsBusy = false;
        }

        if (wasRunning && endpointChanged && !_trafficExhausted)
        {
            await StartAsync();
        }
        else
        {
            OnPropertyChanged(nameof(IsRunning));
        }
    }

    public TunnelCardViewModel(ClientSession session, TunnelInfo model, Func<Task> refresh)
    {
        _session = session;
        _model = model;
        _refresh = refresh;
        _id = model.Id;
        _name = string.IsNullOrWhiteSpace(model.Name) ? model.Id[..8] : model.Name;
        _typeLabel = model.Type.ToUpperInvariant();
        _localTarget = model.LocalTarget;
        UpdateFrom(model);
    }

    partial void OnIsBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(CanToggle));
        if (!value)
        {
            IsTakeoverVisible = IsActive && !IsRunning;
        }
    }

    public void UpdateFrom(TunnelInfo info)
    {
        _model = info;
        Name = string.IsNullOrWhiteSpace(info.Name) ? info.Id[..8] : info.Name;
        TypeLabel = info.Type.ToUpperInvariant();
        LocalTarget = info.LocalTarget;
        PublicAddress = info.PublicAddress ?? "";
        IsActive = info.Active;
        TrafficText = $"流量 {FormatBytes(info.TrafficInBytes + info.TrafficOutBytes)}";
        CanCopy = IsActive && !string.IsNullOrEmpty(PublicAddress);
        IsTakeoverVisible = IsActive && !IsRunning && !IsBusy;

        if (IsRunning && IsActive)
        {
            StatusText = "在线";
            StatusBrush = OnlineBrush;
        }
        else if (IsRunning)
        {
            StatusText = "连接中";
            StatusBrush = StartingBrush;
        }
        else if (IsActive)
        {
            StatusText = "其他客户端";
            StatusBrush = RemoteBrush;
        }
        else if (string.IsNullOrWhiteSpace(ErrorText))
        {
            StatusText = "隧道已关闭";
            StatusBrush = ClosedBrush;
        }

        if (ErrorText.StartsWith("流量已耗尽", StringComparison.Ordinal))
        {
            StatusText = "流量已耗尽";
            StatusBrush = ErrorBrush;
            IsTakeoverVisible = false;
        }
    }

    public async Task HandleTrafficExhaustedAsync()
    {
        if (_trafficExhausted &&
            ErrorText.StartsWith("流量已耗尽", StringComparison.Ordinal))
        {
            return;
        }

        _trafficExhausted = true;
        var shouldNotify = _wasRunning || IsRunning || IsActive || IsBusy ||
            StatusText is "连接中" or "在线" or "启动中…";
        if (!shouldNotify)
        {
            return;
        }

        _wasRunning = false;
        _stopRequested = true;
        IsRunning = false;
        IsBusy = false;
        IsTakeoverVisible = false;
        StatusText = "流量已耗尽";
        StatusBrush = ErrorBrush;
        ErrorText = "流量已耗尽，隧道已自动关闭，请联系管理员充值。";
        OnPropertyChanged(nameof(IsRunning));

        try
        {
            await _session.Frpc.StopAsync(Id);
        }
        catch
        {
            // Best effort: the backend has already stopped billing this tunnel.
        }
    }

    public void ClearTrafficExhausted()
    {
        if (!_trafficExhausted &&
            !ErrorText.StartsWith("流量已耗尽", StringComparison.Ordinal))
        {
            return;
        }

        _trafficExhausted = false;
        if (ErrorText.StartsWith("流量已耗尽", StringComparison.Ordinal))
        {
            ErrorText = "";
            if (IsRunning && IsActive)
            {
                StatusText = "在线";
                StatusBrush = OnlineBrush;
            }
            else if (IsRunning)
            {
                StatusText = "连接中";
                StatusBrush = StartingBrush;
            }
            else if (IsActive)
            {
                StatusText = "其他客户端";
                StatusBrush = RemoteBrush;
            }
            else
            {
                StatusText = "隧道已关闭";
                StatusBrush = ClosedBrush;
            }
            IsTakeoverVisible = IsActive && !IsRunning && !IsBusy;
        }
    }

    [RelayCommand]
    private async Task ToggleAsync()
    {
        if (IsBusy)
        {
            return;
        }
        if (IsRunning)
        {
            await StopAsync();
        }
        else
        {
            await StartAsync();
        }
    }

    private async Task StartAsync(bool forceRotate = false)
    {
        _stopRequested = false;
        IsBusy = true;
        ErrorText = "";
        try
        {
            UserInfo? user = _session.CurrentUser;
            if (user is null)
            {
                user = await _session.Api.GetUserAsync();
                _session.CurrentUser = user;
            }
            if (user.TrafficRemainingBytes <= 0)
            {
                ErrorText = "流量不足，请联系管理员充值。";
                StatusText = "无法启动";
                StatusBrush = ErrorBrush;
                return;
            }
            ClearTrafficExhausted();
            if (!user.EnabledTunnelTypes.Contains(_model.Type))
            {
                ErrorText = $"该节点已禁用 {TypeLabel} 隧道。";
                StatusText = "无法启动";
                StatusBrush = ErrorBrush;
                return;
            }

            var storedConfig = forceRotate ? null : _session.TunnelConfigs.Load(Id);
            var needsRotate = forceRotate || IsActive || string.IsNullOrWhiteSpace(storedConfig);
            if (needsRotate)
            {
                var message = IsActive
                    ? "该隧道正在其他客户端运行。继续将重置令牌并断开其他客户端，是否继续？"
                    : "本机没有该隧道的启动配置，将重置令牌并获取新配置，旧令牌会立即失效。是否继续？";
                if (MessageBox.Show(
                        message,
                        "启动隧道",
                        MessageBoxButton.YesNo,
                        MessageBoxImage.Question) != MessageBoxResult.Yes)
                {
                    return;
                }
            }

            var config = storedConfig;
            if (string.IsNullOrWhiteSpace(config))
            {
                config = await RotateAndSaveAsync();
            }

            var attempt = 0;
            while (true)
            {
                StatusText = "启动中…";
                StatusBrush = StartingBrush;
                _startAttemptExit = null;
                _capturingStartExit = true;
                try
                {
                    await _session.Frpc.StartAsync(Id, config, OnFrpcStartExit);
                }
                catch
                {
                    _capturingStartExit = false;
                    throw;
                }
                IsRunning = true;
                _wasRunning = true;
                IsTakeoverVisible = false;

                if (_trafficExhausted)
                {
                    _capturingStartExit = false;
                    await _session.Frpc.StopAsync(Id);
                    IsRunning = false;
                    return;
                }

                var active = await WaitForActiveAsync();
                if (_trafficExhausted)
                {
                    _capturingStartExit = false;
                    IsRunning = false;
                    return;
                }
                if (active)
                {
                    _capturingStartExit = false;
                    StatusText = "在线";
                    StatusBrush = OnlineBrush;
                    await SafeRefreshAsync();
                    return;
                }

                var exit = _startAttemptExit;
                if (exit is null && !_session.Frpc.IsRunning(Id))
                {
                    // 等待退出回调写入日志摘要（进程退出处理有约 150ms 延迟）
                    for (var j = 0; j < 8 && _startAttemptExit is null; j++)
                    {
                        await Task.Delay(100);
                    }
                    exit = _startAttemptExit;
                }

                if (attempt == 0 && exit is not null &&
                    FriendlyExitNotice(exit.LogTail) is { Length: 0 })
                {
                    // 令牌无效/隧道不存在：刷新服务端状态，判断是本机配置过期还是已被其他客户端接管
                    _capturingStartExit = false;
                    await _session.Frpc.StopAsync(Id);
                    UserInfo? freshUser = null;
                    var sessionLost = false;
                    try
                    {
                        freshUser = await _session.Api.GetUserAsync();
                        _session.CurrentUser = freshUser;
                    }
                    catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized)
                    {
                        sessionLost = true;
                    }
                    catch
                    {
                        // 无法确认服务端状态，按普通启动失败处理
                    }
                    if (sessionLost)
                    {
                        IsRunning = false;
                        _wasRunning = false;
                        ErrorText = "登录已失效，请重新登录。";
                        StatusText = "启动失败";
                        StatusBrush = ErrorBrush;
                        return;
                    }
                    if (freshUser is not null)
                    {
                        var freshTunnel = freshUser.Tunnels.FirstOrDefault(t => t.Id == Id);
                        if (freshTunnel is null)
                        {
                            IsRunning = false;
                            _wasRunning = false;
                            ErrorText = "找不到隧道。";
                            StatusText = "启动失败";
                            StatusBrush = ErrorBrush;
                            return;
                        }
                        if (freshTunnel.Active)
                        {
                            IsRunning = false;
                            _wasRunning = false;
                            UpdateFrom(freshTunnel);
                            ErrorText = "该隧道正在其他客户端运行，请确认后再启动。";
                            StatusText = "其他客户端";
                            StatusBrush = RemoteBrush;
                            await SafeRefreshAsync();
                            return;
                        }
                        _session.TunnelConfigs.Delete(Id);
                        config = await RotateAndSaveAsync();
                        attempt++;
                        continue;
                    }
                }

                // 启动失败：根据退出日志给出原因
                _capturingStartExit = false;
                if (_session.Frpc.IsRunning(Id))
                {
                    await _session.Frpc.StopAsync(Id);
                }
                IsRunning = false;
                _wasRunning = false;
                var notice = exit is not null ? FriendlyExitNotice(exit.LogTail) : null;
                if (!string.IsNullOrEmpty(notice))
                {
                    ErrorText = notice;
                }
                else if (string.IsNullOrWhiteSpace(ErrorText))
                {
                    ErrorText = "隧道未上线，请查看 frpc 日志。";
                }
                StatusText = "启动失败";
                StatusBrush = ErrorBrush;
                return;
            }
        }
        catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized)
        {
            ErrorText = "登录已失效，请重新登录。";
        }
        catch (Exception ex)
        {
            IsRunning = _session.Frpc.IsRunning(Id);
            ErrorText = ex.Message;
            StatusText = IsRunning ? "连接异常" : "启动失败";
            StatusBrush = ErrorBrush;
        }
        finally
        {
            _capturingStartExit = false;
            IsBusy = false;
            IsTakeoverVisible = IsActive && !IsRunning;
            // If a start failed, re-apply the switch position from the source.
            OnPropertyChanged(nameof(IsRunning));
        }
    }

    private async Task StopAsync()
    {
        _stopRequested = true;
        _wasRunning = false;
        IsBusy = true;
        ErrorText = "";
        try
        {
            StatusText = "停止中…";
            StatusBrush = StoppingBrush;
            await _session.Frpc.StopAsync(Id);
            IsRunning = false;
            IsTakeoverVisible = IsActive;
            await SafeRefreshAsync();
            if (IsActive)
            {
                StatusText = "其他客户端";
                StatusBrush = RemoteBrush;
            }
            else
            {
                StatusText = "隧道已关闭";
                StatusBrush = ClosedBrush;
            }
        }
        catch (Exception ex)
        {
            ErrorText = ex.Message;
            StatusText = "停止失败";
            StatusBrush = ErrorBrush;
        }
        finally
        {
            IsBusy = false;
            IsTakeoverVisible = IsActive && !IsRunning;
            OnPropertyChanged(nameof(IsRunning));
        }
    }

    [RelayCommand]
    private async Task TakeoverAsync()
    {
        if (IsBusy)
        {
            return;
        }
        await StartAsync(forceRotate: true);
    }

    /// <summary>Copies the public address; returns true when it was copied.</summary>
    public Task<bool> TryCopyAddressAsync()
    {
        if (!CanCopy)
        {
            return Task.FromResult(false);
        }
        try
        {
            Clipboard.SetText(PublicAddress);
            return Task.FromResult(true);
        }
        catch
        {
            ErrorText = "复制失败，请重试。";
            return Task.FromResult(false);
        }
    }

    [RelayCommand]
    private async Task DeleteAsync()
    {
        if (IsBusy)
        {
            return;
        }
        if (MessageBox.Show(
                IsActive
                    ? "删除后会先断开该隧道，其他隧道不受影响。确定删除？"
                    : "确定删除该隧道？",
                "删除隧道",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning) != MessageBoxResult.Yes)
        {
            return;
        }

        _stopRequested = true;
        _wasRunning = false;
        IsBusy = true;
        ErrorText = "";
        try
        {
            await _session.Frpc.StopAsync(Id);
            await _session.Api.DeleteTunnelAsync(Id);
            _session.TunnelConfigs.Delete(Id);
            Deleted?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            ErrorText = ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    public async Task StopForShutdownAsync()
    {
        _stopRequested = true;
        _wasRunning = false;
        try
        {
            await _session.Frpc.StopAsync(Id);
        }
        catch
        {
            // Best effort during shutdown.
        }
        IsRunning = false;
    }

    private async Task<string> RotateAndSaveAsync()
    {
        var response = await _session.Api.RotateTunnelTokenAsync(Id);
        if (string.IsNullOrWhiteSpace(response.FrpcConfig))
        {
            throw new InvalidOperationException("服务端没有返回 frpc 配置");
        }
        _session.TunnelConfigs.Save(Id, response.FrpcConfig);
        return response.FrpcConfig;
    }

    private async Task<bool> WaitForActiveAsync()
    {
        for (var i = 0; i < 20; i++)
        {
            if (!_session.Frpc.IsRunning(Id))
            {
                return false;
            }
            try
            {
                var user = await _session.Api.GetUserAsync();
                _session.CurrentUser = user;
                var tunnel = user.Tunnels.FirstOrDefault(t => t.Id == Id);
                if (tunnel is { Active: true })
                {
                    UpdateFrom(tunnel);
                    return true;
                }
            }
            catch (ApiException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized)
            {
                return false;
            }
            catch
            {
                // Transient network error: keep waiting until the deadline.
            }
            await Task.Delay(500);
        }
        return false;
    }

    private void OnFrpcStartExit(FrpcExitInfo info)
    {
        // 启动等待期间先暂存退出信息，由 StartAsync 统一处理（必要时自动换取新令牌重试）
        if (_capturingStartExit)
        {
            _startAttemptExit = info;
            return;
        }
        OnFrpcExit(info);
    }

    private void OnFrpcExit(FrpcExitInfo info)
    {
        Application.Current?.Dispatcher.InvokeAsync(() =>
        {
            IsRunning = false;
            IsBusy = false;
            IsTakeoverVisible = IsActive;
            if (_trafficExhausted)
            {
                StatusText = "流量已耗尽";
                StatusBrush = ErrorBrush;
                IsTakeoverVisible = false;
                return;
            }
            if (_stopRequested)
            {
                return;
            }
            if (!string.IsNullOrWhiteSpace(ErrorText))
            {
                return;
            }

            var notice = FriendlyExitNotice(info.LogTail);
            if (notice is not null)
            {
                if (notice.Length == 0)
                {
                    // 令牌失效（通常已被其他客户端接管）：按正常断开处理。
                    StatusText = "隧道已关闭";
                    StatusBrush = ClosedBrush;
                    _ = SafeRefreshAsync();
                    return;
                }
                ErrorText = notice;
                StatusText = "连接断开";
                StatusBrush = ErrorBrush;
                _ = SafeRefreshAsync();
                return;
            }

            var tail = info.LogTail
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .LastOrDefault();
            var looksLikeError = info.ExitCode != 0 || ContainsError(tail);
            if (!looksLikeError)
            {
                StatusText = "隧道已关闭";
                StatusBrush = ClosedBrush;
                _ = SafeRefreshAsync();
                return;
            }

            ErrorText = string.IsNullOrWhiteSpace(tail)
                ? $"frpc 异常退出（代码 {info.ExitCode}）"
                : $"frpc 异常退出：{tail}";
            StatusText = "连接断开";
            StatusBrush = ErrorBrush;
            _ = SafeRefreshAsync();
        });
    }

    /// <summary>
    /// 识别服务器拒绝登录的退出原因。返回 null 表示不是登录拒绝；
    /// 返回空字符串表示隧道令牌失效（被视为已接管或正常断开）。
    /// </summary>
    private static string? FriendlyExitNotice(string? logTail)
    {
        if (string.IsNullOrWhiteSpace(logTail))
        {
            return null;
        }
        const string marker = "login to the server failed:";
        var index = logTail.LastIndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (index < 0)
        {
            return null;
        }
        var reason = logTail[(index + marker.Length)..].Split(['\r', '\n'])[0].Trim();
        const string suffix = ". With loginFailExit enabled";
        var suffixIndex = reason.IndexOf(suffix, StringComparison.OrdinalIgnoreCase);
        if (suffixIndex >= 0)
        {
            reason = reason[..suffixIndex].Trim();
        }
        var lower = reason.ToLowerInvariant();
        if (lower.Contains("invalid tunnel token") || lower.Contains("unknown tunnel"))
        {
            return "";
        }
        if (lower.Contains("traffic exhausted"))
        {
            return "流量已耗尽，隧道已自动关闭，请联系管理员充值。";
        }
        if (lower.Contains("user is disabled"))
        {
            return "账号已被禁用，请联系管理员。";
        }
        if (lower.StartsWith("at most "))
        {
            return "同时开启的隧道数量已达上限。";
        }
        return string.IsNullOrWhiteSpace(reason)
            ? "隧道登录被服务器拒绝。"
            : $"隧道登录被服务器拒绝：{reason}";
    }

    private static bool ContainsError(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }
        return text.Contains("error", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("fail", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("panic", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("fatal", StringComparison.OrdinalIgnoreCase);
    }

    private async Task SafeRefreshAsync()
    {
        try
        {
            await _refresh();
        }
        catch
        {
            // Polling/refresh failures are surfaced by the main view model.
        }
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes <= 0)
        {
            return "0 B";
        }
        string[] units = ["B", "KB", "MB", "GB", "TB", "PB"];
        var value = (double)bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return unit == 0 ? $"{bytes} B" : $"{value:0.00} {units[unit]}";
    }
}
