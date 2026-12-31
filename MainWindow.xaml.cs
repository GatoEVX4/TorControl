using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using TorControl.Services;
using TorControl.ViewModels;

namespace TorControl;

public partial class MainWindow : Window
{
    private const double EdgeMargin = 12;
    private static readonly Duration AnimationDuration = new(TimeSpan.FromMilliseconds(320));
    private static readonly IEasingFunction Easing = new CubicEase { EasingMode = EasingMode.EaseOut };
    private static readonly Duration ActionsDuration = new(TimeSpan.FromMilliseconds(160));

    private readonly MainViewModel _viewModel;
    private DateTime _lastHidden = DateTime.MinValue;
    private System.Drawing.Point _anchor;
    private bool _activated;
    private int _transitionId;
    private readonly Dictionary<Border, int> _pageTransitions = new();
    private int _actionsTransitionId;
    private bool _actionsHooked;
    private bool _userMoved;
    private bool _dialogOpen;
    private System.Windows.Controls.Primitives.ToggleButton? _actionsToggle;

    public MainWindow(MainViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = viewModel;
        viewModel.PropertyChanged += OnViewModelPropertyChanged;

        Activated += (_, _) => _activated = true;
        Deactivated += (_, _) => { if (_activated && !_viewModel.KeepOpen && !_dialogOpen) HidePopup(); };
        viewModel.OnionNoticeRequested += () => Dispatcher.BeginInvoke(ShowOnionNoticeAsync);
        SizeChanged += (_, _) =>
        {
            if (!IsVisible) return;
            if (_userMoved) KeepInsideWorkArea();
            else Reposition();
        };
        PreviewKeyDown += OnPreviewKeyDown;
        PreviewMouseDown += OnWindowPreviewMouseDown;
        MouseLeftButtonDown += OnWindowMouseLeftButtonDown;
        Loaded += (_, _) => HookActionsToggle();
        ConnectButton.SizeChanged += (_, _) => { if (_viewModel.IsActionsOpen) PlaceActionsPanel(); };
        Icon = System.Windows.Interop.Imaging.CreateBitmapSourceFromHIcon(
            TrayIcon.CreateIcon(System.Drawing.Color.FromArgb(245, 245, 245)).Handle,
            Int32Rect.Empty,
            System.Windows.Media.Imaging.BitmapSizeOptions.FromEmptyOptions());
    }

    public void Toggle()
    {
        if (IsVisible)
        {
            HidePopup();
            return;
        }
        if ((DateTime.UtcNow - _lastHidden).TotalMilliseconds < 300) return;
        ShowPopup();
    }

    public void ShowPopup()
    {
        if (!IsVisible)
        {
            _anchor = TrayIcon.CursorPosition;
            _userMoved = false;
            Show();
        }
        if (!_userMoved) Reposition();
        Activate();
        Focus();
    }

    private void HidePopup()
    {
        if (!IsVisible) return;
        _lastHidden = DateTime.UtcNow;
        _activated = false;
        _viewModel.IsActionsOpen = false;
        if (Keyboard.FocusedElement is TextBox { Tag: "SiteName" } nameBox)
            nameBox.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
        Hide();
    }

    private void HookActionsToggle()
    {
        if (_actionsHooked) return;
        ConnectButton.ApplyTemplate();
        var toggle = FindDescendant<System.Windows.Controls.Primitives.ToggleButton>(ConnectButton);
        if (toggle == null) return;
        _actionsHooked = true;
        _actionsToggle = toggle;
        toggle.Click += (_, _) =>
        {
            toggle.IsChecked = false;
            _viewModel.IsActionsOpen = !_viewModel.IsActionsOpen;
        };
    }

    private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) return match;
            var nested = FindDescendant<T>(child);
            if (nested != null) return nested;
        }
        return null;
    }

    private void OnExitClick(object sender, RoutedEventArgs e) => _viewModel.ExitCommand.Execute(null);

    private async void OnDeleteDataClick(object sender, RoutedEventArgs e)
    {
        _dialogOpen = true;
        Wpf.Ui.Controls.MessageBoxResult result;
        try
        {
            var dialog = new Wpf.Ui.Controls.MessageBox
            {
                Owner = this,
                Topmost = true,
                Title = "Delete all app data?",
                Content = "This stops Tor and permanently deletes the downloaded Tor bundle, its data, your settings, cached flags and logs. Your onion sites and their private keys are deleted too, so their .onion addresses are lost for good. The app closes afterwards.",
                PrimaryButtonText = "Delete",
                PrimaryButtonAppearance = Wpf.Ui.Controls.ControlAppearance.Danger,
                CloseButtonText = "Cancel"
            };
            result = await dialog.ShowDialogAsync();
        }
        finally
        {
            _dialogOpen = false;
            if (IsVisible) Activate();
        }

        if (result != Wpf.Ui.Controls.MessageBoxResult.Primary) return;
        IsEnabled = false;
        await _viewModel.DeleteAllDataAsync();
    }

    private async Task ShowOnionNoticeAsync()
    {
        _dialogOpen = true;
        try
        {
            var dialog = new Wpf.Ui.Controls.MessageBox
            {
                Owner = IsVisible ? this : null,
                Topmost = true,
                Title = "Onion sites",
                Content = "The number of relays only applies to regular sites. Onion (.onion) sites always use Tor's own circuits, whatever number you pick.",
                CloseButtonText = "OK"
            };
            await dialog.ShowDialogAsync();
        }
        finally
        {
            _dialogOpen = false;
            if (IsVisible) Activate();
        }
    }

    private void OnNewCircuitClick(object sender, RoutedEventArgs e)
    {
        _viewModel.IsActionsOpen = false;
        _viewModel.NewCircuitCommand.Execute(null);
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.OriginalSource is TextBox { Tag: "SiteName" } nameBox && e.Key is Key.Escape or Key.Enter)
        {
            var binding = nameBox.GetBindingExpression(TextBox.TextProperty);
            if (e.Key == Key.Enter) binding?.UpdateSource();
            else binding?.UpdateTarget();
            FocusManager.SetFocusedElement(this, null);
            Keyboard.ClearFocus();
            Focus();
            e.Handled = true;
            return;
        }

        if (e.Key != Key.Escape) return;
        if (_viewModel.IsSettingsOpen)
            _viewModel.IsSettingsOpen = false;
        else if (_viewModel.IsSitesOpen)
            _viewModel.IsSitesOpen = false;
        else if (_viewModel.IsActionsOpen)
            _viewModel.IsActionsOpen = false;
        else
            HidePopup();
        e.Handled = true;
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.IsSettingsOpen))
        {
            if (_viewModel.IsSettingsOpen) _viewModel.IsActionsOpen = false;
            AnimatePage(SettingsPage, SettingsTranslate, _viewModel.IsSettingsOpen);
        }
        else if (e.PropertyName == nameof(MainViewModel.IsSitesOpen))
        {
            if (_viewModel.IsSitesOpen) _viewModel.IsActionsOpen = false;
            AnimatePage(SitesPage, SitesTranslate, _viewModel.IsSitesOpen);
        }
        else if (e.PropertyName == nameof(MainViewModel.IsActionsOpen))
            AnimateActions(_viewModel.IsActionsOpen);
        else if (e.PropertyName is nameof(MainViewModel.ShowProgress) or nameof(MainViewModel.ProgressIndeterminate))
            UpdateProgressStrip();
    }

    private void UpdateProgressStrip()
    {
        var indeterminate = _viewModel.ShowProgress && _viewModel.ProgressIndeterminate;
        ProgressDeterminate.Visibility = indeterminate ? Visibility.Collapsed : Visibility.Visible;
        ProgressRunner.Visibility = indeterminate ? Visibility.Visible : Visibility.Collapsed;

        if (!indeterminate)
        {
            RunnerTranslate.BeginAnimation(TranslateTransform.XProperty, null);
            return;
        }

        var width = ProgressStrip.ActualWidth > 0 ? ProgressStrip.ActualWidth : Width - 28;
        var animation = new DoubleAnimation(-ProgressRunner.Width, width, new Duration(TimeSpan.FromMilliseconds(1100)))
        {
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
        };
        RunnerTranslate.BeginAnimation(TranslateTransform.XProperty, animation);
    }

    private void AnimateActions(bool open)
    {
        var id = ++_actionsTransitionId;
        if (open)
        {
            PlaceActionsPanel();
            ActionsPanel.Visibility = Visibility.Visible;
        }

        Animate(ActionsScale, ScaleTransform.ScaleYProperty, open ? 1 : 0.6, null, ActionsDuration);
        Animate(ActionsPanel, OpacityProperty, open ? 1 : 0, () =>
        {
            if (id == _actionsTransitionId && !open) ActionsPanel.Visibility = Visibility.Collapsed;
        }, ActionsDuration);
    }

    private void PlaceActionsPanel()
    {
        var origin = ConnectButton.TranslatePoint(new Point(0, ConnectButton.ActualHeight), ActionsLayer);
        Canvas.SetLeft(ActionsPanel, origin.X);
        Canvas.SetTop(ActionsPanel, origin.Y);
        ActionsPanel.Width = ConnectButton.ActualWidth;
    }

    private void OnWindowPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (!_viewModel.IsActionsOpen || e.OriginalSource is not DependencyObject source) return;
        if (IsWithin(source, ActionsPanel) || (_actionsToggle != null && IsWithin(source, _actionsToggle))) return;
        _viewModel.IsActionsOpen = false;
    }

    private static bool IsWithin(DependencyObject source, DependencyObject container)
    {
        for (var current = source; current != null; current = current is Visual or System.Windows.Media.Media3D.Visual3D
                 ? VisualTreeHelper.GetParent(current)
                 : LogicalTreeHelper.GetParent(current))
        {
            if (current == container) return true;
        }
        return false;
    }

    private void OnWindowMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState != MouseButtonState.Pressed) return;
        try
        {
            DragMove();
            _userMoved = true;
        }
        catch (InvalidOperationException)
        {
        }
    }

    private void KeepInsideWorkArea()
    {
        var center = new System.Drawing.Point(
            (int)((Left + ActualWidth / 2) * VisualTreeHelper.GetDpi(this).DpiScaleX),
            (int)((Top + ActualHeight / 2) * VisualTreeHelper.GetDpi(this).DpiScaleY));
        var workArea = TrayIcon.GetWorkingArea(center);
        var dpi = VisualTreeHelper.GetDpi(this);
        var left = workArea.Left / dpi.DpiScaleX;
        var top = workArea.Top / dpi.DpiScaleY;
        var right = workArea.Right / dpi.DpiScaleX;
        var bottom = workArea.Bottom / dpi.DpiScaleY;
        Left = Math.Clamp(Left, left, Math.Max(left, right - ActualWidth));
        Top = Math.Clamp(Top, top, Math.Max(top, bottom - ActualHeight));
    }

    private void AnimatePage(Border page, TranslateTransform translate, bool open)
    {
        var id = _pageTransitions[page] = _pageTransitions.GetValueOrDefault(page) + 1;
        var mainId = ++_transitionId;
        var distance = Math.Max(ActualHeight, 200);
        var covered = _viewModel.IsSettingsOpen || _viewModel.IsSitesOpen;

        var pageBlur = page.Effect as BlurEffect ?? new BlurEffect { RenderingBias = RenderingBias.Performance };
        var mainBlur = MainPage.Effect as BlurEffect ?? new BlurEffect { RenderingBias = RenderingBias.Performance };
        page.Effect = pageBlur;
        MainPage.Effect = mainBlur;

        if (open)
        {
            page.Visibility = Visibility.Visible;
            if (page.Opacity == 0)
            {
                translate.Y = distance;
                pageBlur.Radius = 24;
            }
        }

        Animate(translate, TranslateTransform.YProperty, open ? 0 : distance);
        Animate(pageBlur, BlurEffect.RadiusProperty, open ? 0 : 24);
        Animate(page, OpacityProperty, open ? 1 : 0, () =>
        {
            if (id != _pageTransitions[page]) return;
            page.Effect = null;
            if (!open) page.Visibility = Visibility.Collapsed;
        });
        Animate(mainBlur, BlurEffect.RadiusProperty, covered ? 16 : 0);
        Animate(MainPage, OpacityProperty, covered ? 0.35 : 1, () =>
        {
            if (mainId != _transitionId || covered) return;
            MainPage.Effect = null;
            MainPage.IsHitTestVisible = true;
        });

        if (covered) MainPage.IsHitTestVisible = false;
    }

    private void OnChooseSiteKeyClick(object sender, RoutedEventArgs e)
    {
        _dialogOpen = true;
        try
        {
            var dialog = new Microsoft.Win32.OpenFileDialog
            {
                Title = "Choose an onion service private key",
                Filter = "Onion service keys|hs_ed25519_secret_key;*.key;*.txt|All files|*.*",
                CheckFileExists = true
            };
            if (dialog.ShowDialog(this) == true) _viewModel.LoadSiteKey(dialog.FileName);
        }
        finally
        {
            _dialogOpen = false;
            if (IsVisible) Activate();
        }
    }

    private void OnCheckTorClick(object sender, RoutedEventArgs e)
    {
        _viewModel.IsActionsOpen = false;
        _viewModel.TestConnectionCommand.Execute(null);
    }

    private async void OnExportSiteKeyClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not OnionSiteItem item) return;

        _dialogOpen = true;
        try
        {
            var warning = new Wpf.Ui.Controls.MessageBox
            {
                Owner = this,
                Topmost = true,
                Title = $"Export the key of \"{item.Name}\"?",
                Content = "The exported file is not encrypted. Anyone who gets it can run your site's .onion address. Keep it somewhere safe, such as an offline drive.",
                PrimaryButtonText = "Export",
                CloseButtonText = "Cancel"
            };
            if (await warning.ShowDialogAsync() != Wpf.Ui.Controls.MessageBoxResult.Primary) return;

            var invalid = System.IO.Path.GetInvalidFileNameChars();
            var name = new string(item.Name.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim();
            var dialog = new Microsoft.Win32.SaveFileDialog
            {
                Title = "Export onion service private key",
                Filter = "Onion service key|*.key",
                FileName = (name.Length > 0 ? name : "onion-site") + ".key",
                OverwritePrompt = true
            };
            if (dialog.ShowDialog(this) == true) _viewModel.ExportSiteKey(item, dialog.FileName);
        }
        finally
        {
            _dialogOpen = false;
            if (IsVisible) Activate();
        }
    }

    private async void OnRemoveSiteClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not OnionSiteItem item) return;

        _dialogOpen = true;
        Wpf.Ui.Controls.MessageBoxResult result;
        try
        {
            var dialog = new Wpf.Ui.Controls.MessageBox
            {
                Owner = this,
                Topmost = true,
                Title = $"Delete \"{item.Name}\"?",
                Content = item.HasAddress
                    ? "This takes the site offline and permanently deletes its private key. Its .onion address can never be recovered."
                    : "This removes the site from the list.",
                PrimaryButtonText = "Delete",
                PrimaryButtonAppearance = Wpf.Ui.Controls.ControlAppearance.Danger,
                CloseButtonText = "Cancel"
            };
            result = await dialog.ShowDialogAsync();
        }
        finally
        {
            _dialogOpen = false;
            if (IsVisible) Activate();
        }

        if (result == Wpf.Ui.Controls.MessageBoxResult.Primary) await _viewModel.RemoveSiteAsync(item);
    }

    private static void Animate(IAnimatable target, DependencyProperty property, double to, Action? completed = null, Duration? duration = null)
    {
        var animation = new DoubleAnimation(to, duration ?? AnimationDuration) { EasingFunction = Easing };
        if (completed != null) animation.Completed += (_, _) => completed();
        target.BeginAnimation(property, animation, HandoffBehavior.SnapshotAndReplace);
    }

    private void Reposition()
    {
        var workArea = TrayIcon.GetWorkingArea(_anchor);
        var bounds = TrayIcon.GetScreenBounds(_anchor);
        var dpi = VisualTreeHelper.GetDpi(this);
        var scaleX = dpi.DpiScaleX;
        var scaleY = dpi.DpiScaleY;

        var left = workArea.Left / scaleX;
        var top = workArea.Top / scaleY;
        var right = workArea.Right / scaleX;
        var bottom = workArea.Bottom / scaleY;

        var width = ActualWidth > 0 ? ActualWidth : Width;
        var height = ActualHeight > 0 ? ActualHeight : Height;

        var taskbarOnLeft = workArea.Left > bounds.Left;
        var taskbarOnTop = workArea.Top > bounds.Top;

        Left = taskbarOnLeft
            ? left + EdgeMargin
            : Math.Max(left + EdgeMargin, right - width - EdgeMargin);
        Top = taskbarOnTop
            ? top + EdgeMargin
            : Math.Max(top + EdgeMargin, bottom - height - EdgeMargin);
    }
}
