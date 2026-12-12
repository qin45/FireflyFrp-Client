using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using FireflyFrp.Client.Services;
using FireflyFrp.Client.ViewModels;
using Wpf.Ui.Controls;

namespace FireflyFrp.Client.Views;

public partial class MainWindow : FluentWindow
{
    private const string ReleasesUrl = "https://github.com/qin45/FireflyFrp-Client/releases";
    private const string LicenseUrl = "https://github.com/qin45/FireflyFrp-Client/blob/master/LICENSE";

    private bool _allowClose;

    public MainWindow()
    {
        InitializeComponent();
        UpdateThemeMenuItem();
        ThemeService.Changed += OnThemeChanged;
        Closed += (_, _) => ThemeService.Changed -= OnThemeChanged;
    }

    public void ForceClose()
    {
        _allowClose = true;
        Close();
    }

    private async void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (_allowClose)
        {
            return;
        }

        var app = (App)Application.Current;
        if (app.IsExiting)
        {
            _allowClose = true;
            return;
        }

        e.Cancel = true;
        if (DataContext is not MainViewModel viewModel)
        {
            return;
        }

        var action = viewModel.Session.Settings.CloseAction;
        if (action == "ask")
        {
            var dialog = new CloseActionDialog { Owner = this };
            if (dialog.ShowDialog() != true || dialog.Choice == CloseActionChoice.Cancel)
            {
                return;
            }
            action = dialog.Choice == CloseActionChoice.Exit ? "exit" : "tray";
            if (dialog.Remember)
            {
                viewModel.Session.Settings.CloseAction = action;
                viewModel.Session.SettingsStore.Save();
            }
        }

        if (action == "tray")
        {
            Hide();
            app.NotifyMinimizedToTray();
            return;
        }

        _allowClose = true;
        await app.ExitAppAsync();
    }

    private void NewTunnel_Click(object sender, RoutedEventArgs e)
    {
        ((App)Application.Current).ShowCreateTunnelDialog();
    }

    private void Address_ToolTipOpening(object sender, ToolTipEventArgs e)
    {
        // Tooltips open in their own popup layer, which does not inherit the
        // app's theme brushes reliably. Paint the bubble with explicit colors.
        // When the ToolTip is a UIElement, WPF exposes that element directly.
        if (sender is not FrameworkElement element)
        {
            return;
        }
        var border = element.ToolTip switch
        {
            Border direct => direct,
            ToolTip { Content: Border wrapped } => wrapped,
            _ => null,
        };
        if (border?.Child is not System.Windows.Controls.TextBlock text)
        {
            return;
        }

        var dark = ThemeService.IsDark;
        // The bubble needs a surface distinct from the card behind it.
        border.Background = new SolidColorBrush(dark
            ? Color.FromRgb(0x2C, 0x2C, 0x2C)
            : Colors.White);
        border.BorderBrush = new SolidColorBrush(dark
            ? Color.FromRgb(0x44, 0x45, 0x4A)
            : Color.FromRgb(0xD0, 0xD7, 0xDE));
        text.Foreground = new SolidColorBrush(dark
            ? Color.FromRgb(0xE6, 0xE7, 0xEA)
            : Color.FromRgb(0x1F, 0x23, 0x28));
    }

    private async void Address_Click(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not TunnelCardViewModel card)
        {
            return;
        }
        if (await card.TryCopyAddressAsync())
        {
            await ShowCopyToastAsync();
        }
    }

    private CancellationTokenSource? _toastCts;

    private async Task ShowCopyToastAsync()
    {
        _toastCts?.Cancel();
        var cts = new CancellationTokenSource();
        _toastCts = cts;
        try
        {
            CopyToast.Visibility = Visibility.Visible;
            CopyToast.BeginAnimation(OpacityProperty,
                new System.Windows.Media.Animation.DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(120)));
            await Task.Delay(1400, cts.Token);
            CopyToast.BeginAnimation(OpacityProperty,
                new System.Windows.Media.Animation.DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(180)));
            await Task.Delay(200, cts.Token);
            CopyToast.Visibility = Visibility.Collapsed;
        }
        catch (OperationCanceledException)
        {
            // A newer toast replaced this one.
        }
        finally
        {
            if (ReferenceEquals(_toastCts, cts))
            {
                _toastCts = null;
            }
            cts.Dispose();
        }
    }

    private void EditTunnel_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is TunnelCardViewModel card)
        {
            ((App)Application.Current).ShowEditTunnelDialog(card);
        }
    }

    private void MoreButton_Click(object sender, RoutedEventArgs e)
    {
        if (MoreButton.Flyout is ContextMenu menu)
        {
            menu.PlacementTarget = MoreButton;
            menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
            menu.IsOpen = true;
        }
    }

    private void ChangePassword_Click(object sender, RoutedEventArgs e)
    {
        CloseMoreMenu();
        ((App)Application.Current).ShowChangePasswordDialog();
    }

    private void ToggleTheme_Click(object sender, RoutedEventArgs e)
    {
        CloseMoreMenu();
        ((App)Application.Current).ToggleTheme();
        UpdateThemeMenuItem();
    }

    private void OnThemeChanged(object? sender, EventArgs e)
    {
        UpdateThemeMenuItem();
    }

    private void UpdateThemeMenuItem()
    {
        if (ThemeMenuItem is not null)
        {
            ThemeMenuItem.Header = ThemeService.GetToggleLabel();
        }
    }

    private void CheckUpdates_Click(object sender, RoutedEventArgs e)
    {
        CloseMoreMenu();
        OpenUrl(ReleasesUrl);
    }

    private void OpenLicenses_Click(object sender, RoutedEventArgs e)
    {
        CloseMoreMenu();
        OpenUrl(LicenseUrl);
    }

    private void Logout_Click(object sender, RoutedEventArgs e)
    {
        CloseMoreMenu();
        if (DataContext is MainViewModel viewModel)
        {
            viewModel.LogoutCommand.Execute(null);
        }
    }

    private void CloseMoreMenu()
    {
        if (MoreButton.Flyout is ContextMenu menu)
        {
            menu.IsOpen = false;
        }
        MoreButton.IsDropDownOpen = false;
    }

    private static void OpenUrl(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show(
                $"无法打开浏览器：{ex.Message}",
                "FireflyFrp",
                System.Windows.MessageBoxButton.OK,
                System.Windows.MessageBoxImage.Warning);
        }
    }
}
