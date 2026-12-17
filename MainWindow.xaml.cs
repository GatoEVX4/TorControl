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
                Content = "This stops Tor and permanently deletes the downloaded Tor bundle, its data, your settings, cached flags and logs. The app closes afterwards.",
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
        if (e.Key != Key.Escape) return;
        if (_viewModel.IsSettingsOpen)
            _viewModel.IsSettingsOpen = false;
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
            AnimateSettings(_viewModel.IsSettingsOpen);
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

    private void AnimateSettings(bool open)
    {
        var id = ++_transitionId;
        var distance = Math.Max(ActualHeight, 200);

        var pageBlur = SettingsPage.Effect as BlurEffect ?? new BlurEffect { RenderingBias = RenderingBias.Performance };
        var mainBlur = MainPage.Effect as BlurEffect ?? new BlurEffect { RenderingBias = RenderingBias.Performance };
        SettingsPage.Effect = pageBlur;
        MainPage.Effect = mainBlur;

        if (open)
        {
            SettingsPage.Visibility = Visibility.Visible;
            if (SettingsPage.Opacity == 0)
            {
                SettingsTranslate.Y = distance;
                pageBlur.Radius = 24;
            }
        }

        Animate(SettingsTranslate, TranslateTransform.YProperty, open ? 0 : distance);
        Animate(SettingsPage, OpacityProperty, open ? 1 : 0);
        Animate(pageBlur, BlurEffect.RadiusProperty, open ? 0 : 24);
        Animate(mainBlur, BlurEffect.RadiusProperty, open ? 16 : 0);
        Animate(MainPage, OpacityProperty, open ? 0.35 : 1, () =>
        {
            if (id != _transitionId) return;
            SettingsPage.Effect = null;
            if (open)
            {
                MainPage.IsHitTestVisible = false;
                return;
            }
            MainPage.Effect = null;
            MainPage.IsHitTestVisible = true;
            SettingsPage.Visibility = Visibility.Collapsed;
        });

        if (open) MainPage.IsHitTestVisible = false;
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
        var dpi = VisualTreeHelper.GetDpi(this);
        var scaleX = dpi.DpiScaleX;
        var scaleY = dpi.DpiScaleY;

        var left = workArea.Left / scaleX;
        var top = workArea.Top / scaleY;
        var right = workArea.Right / scaleX;
        var bottom = workArea.Bottom / scaleY;
        var anchorX = _anchor.X / scaleX;
        var anchorY = _anchor.Y / scaleY;

        var width = ActualWidth > 0 ? ActualWidth : Width;
        var height = ActualHeight > 0 ? ActualHeight : 500;

        Left = Math.Clamp(anchorX - width / 2, left + EdgeMargin, Math.Max(left + EdgeMargin, right - width - EdgeMargin));
        Top = Math.Clamp(anchorY - height, top + EdgeMargin, Math.Max(top + EdgeMargin, bottom - height - EdgeMargin));
    }
}
