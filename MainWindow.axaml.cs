using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using TorControl.ViewModels;

namespace TorControl;

public partial class MainWindow : Window
{
    private const double EdgeMargin = 12;

    private readonly MainViewModel _viewModel;
    private DateTime _lastHidden = DateTime.MinValue;
    private bool _dialogOpen;
    private TaskCompletionSource<bool>? _dialogResult;

    public MainWindow() : this(new MainViewModel())
    {
    }

    public MainWindow(MainViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = viewModel;

        viewModel.PropertyChanged += OnViewModelPropertyChanged;
        viewModel.OnionNoticeRequested += () => _ = ConfirmAsync(
            "Onion sites",
            "The number of relays only applies to regular sites. Onion (.onion) sites always use Tor's own circuits, whatever number you pick.",
            null, "OK");
        viewModel.CopyText = text => Clipboard?.SetTextAsync(text) ?? Task.CompletedTask;
        viewModel.ShowMessage = (title, text) => ConfirmAsync(title, text, null, "OK");

        Deactivated += (_, _) =>
        {
            if (IsVisible && !_viewModel.KeepOpen && !_dialogOpen) HidePopup();
        };
        AddHandler(KeyDownEvent, OnPreviewKeyDown, RoutingStrategies.Tunnel);
        PointerPressed += OnWindowPointerPressed;
        Opened += (_, _) => Reposition();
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
            Reposition();
            Show();
            Reposition();
        }
        Activate();
        Focus();
    }

    private void HidePopup()
    {
        if (!IsVisible) return;
        _lastHidden = DateTime.UtcNow;
        if (FocusManager?.GetFocusedElement() is TextBox { Tag: "SiteName" }) Focus();
        Hide();
    }

    private void Reposition()
    {
        var screen = Screens.Primary ?? Screens.All.FirstOrDefault();
        if (screen == null) return;

        var scale = screen.Scaling;
        var area = screen.WorkingArea;
        var bounds = screen.Bounds;
        var width = (int)Math.Round(Width * scale);
        var height = (int)Math.Round(Height * scale);
        var margin = (int)Math.Round(EdgeMargin * scale);

        var taskbarOnLeft = area.X > bounds.X;
        var taskbarOnTop = area.Y > bounds.Y;
        var x = taskbarOnLeft ? area.X + margin : Math.Max(area.X + margin, area.Right - width - margin);
        var y = taskbarOnTop ? area.Y + margin : Math.Max(area.Y + margin, area.Bottom - height - margin);
        Position = new PixelPoint(x, y);
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainViewModel.IsSettingsOpen) or nameof(MainViewModel.IsSitesOpen))
            MainPage.Classes.Set("covered", _viewModel.IsSettingsOpen || _viewModel.IsSitesOpen);
    }

    private void OnWindowPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Handled || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        for (var element = e.Source as Visual; element != null && element != this; element = element.GetVisualParent())
        {
            if (element is Button or TextBox or ComboBox or ComboBoxItem or NumericUpDown or MenuItem
                or Avalonia.Controls.Primitives.ScrollBar or Avalonia.Controls.Primitives.ToggleButton
                or Avalonia.Controls.Primitives.Popup or Avalonia.Controls.Primitives.OverlayPopupHost)
                return;
        }
        BeginMoveDrag(e);
    }

    private void OnPreviewKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Source is TextBox { Tag: "SiteName" } nameBox && e.Key is Key.Escape or Key.Enter)
        {
            if (e.Key == Key.Escape && nameBox.DataContext is OnionSiteItem item) nameBox.Text = item.Name;
            Focus();
            e.Handled = true;
            return;
        }

        if (e.Key != Key.Escape) return;
        if (_dialogResult != null)
            CloseDialog(false);
        else if (_viewModel.IsSettingsOpen)
            _viewModel.IsSettingsOpen = false;
        else if (_viewModel.IsSitesOpen)
            _viewModel.IsSitesOpen = false;
        else
            HidePopup();
        e.Handled = true;
    }

    private Task<bool> ConfirmAsync(string title, string text, string? primaryText, string closeText, bool danger = false)
    {
        _dialogResult?.TrySetResult(false);
        var result = _dialogResult = new TaskCompletionSource<bool>();

        DialogTitle.Text = title;
        DialogText.Text = text;
        DialogPrimary.IsVisible = primaryText != null;
        DialogPrimary.Content = primaryText;
        DialogPrimary.Classes.Set("danger", danger);
        DialogPrimary.Classes.Set("primary", !danger);
        DialogClose.Content = closeText;
        Grid.SetColumn(DialogClose, primaryText != null ? 2 : 0);
        Grid.SetColumnSpan(DialogClose, primaryText != null ? 1 : 3);
        DialogOverlay.IsVisible = true;
        if (!IsVisible) ShowPopup();
        (primaryText != null ? DialogClose : DialogClose).Focus();
        return result.Task;
    }

    private void CloseDialog(bool accepted)
    {
        DialogOverlay.IsVisible = false;
        var result = _dialogResult;
        _dialogResult = null;
        result?.TrySetResult(accepted);
    }

    private void OnDialogPrimaryClick(object? sender, RoutedEventArgs e) => CloseDialog(true);

    private void OnDialogCloseClick(object? sender, RoutedEventArgs e) => CloseDialog(false);

    private async void OnDeleteDataClick(object? sender, RoutedEventArgs e)
    {
        var confirmed = await ConfirmAsync(
            "Delete all app data?",
            "This stops Tor and permanently deletes the downloaded Tor bundle, its data, your settings, cached flags and logs. Your onion sites and their private keys are deleted too, so their .onion addresses are lost for good. The app closes afterwards.",
            "Delete", "Cancel", danger: true);
        if (!confirmed) return;
        IsEnabled = false;
        await _viewModel.DeleteAllDataAsync();
    }

    private async void OnRemoveSiteClick(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is not OnionSiteItem item) return;
        var confirmed = await ConfirmAsync(
            $"Delete \"{item.Name}\"?",
            item.HasAddress
                ? "This takes the site offline and permanently deletes its private key. Its .onion address can never be recovered."
                : "This removes the site from the list.",
            "Delete", "Cancel", danger: true);
        if (confirmed) await _viewModel.RemoveSiteAsync(item);
    }

    private async void OnChooseSiteKeyClick(object? sender, RoutedEventArgs e)
    {
        _dialogOpen = true;
        try
        {
            var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Choose an onion service private key",
                AllowMultiple = false,
                FileTypeFilter = new[]
                {
                    new FilePickerFileType("Onion service keys") { Patterns = new[] { "hs_ed25519_secret_key", "*.key", "*.txt" } },
                    FilePickerFileTypes.All
                }
            });
            if (files.Count > 0 && files[0].TryGetLocalPath() is { } path) _viewModel.LoadSiteKey(path);
        }
        finally
        {
            _dialogOpen = false;
            if (IsVisible) Activate();
        }
    }

    private async void OnExportSiteKeyClick(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is not OnionSiteItem item) return;

        var confirmed = await ConfirmAsync(
            $"Export the key of \"{item.Name}\"?",
            "The exported file is not encrypted. Anyone who gets it can run your site's .onion address. Keep it somewhere safe, such as an offline drive.",
            "Export", "Cancel");
        if (!confirmed) return;

        _dialogOpen = true;
        try
        {
            var invalid = System.IO.Path.GetInvalidFileNameChars();
            var name = new string(item.Name.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim();
            var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Export onion service private key",
                SuggestedFileName = (name.Length > 0 ? name : "onion-site") + ".key",
                DefaultExtension = "key",
                ShowOverwritePrompt = true,
                FileTypeChoices = new[] { new FilePickerFileType("Onion service key") { Patterns = new[] { "*.key" } } }
            });
            if (file?.TryGetLocalPath() is { } path) _viewModel.ExportSiteKey(item, path);
        }
        finally
        {
            _dialogOpen = false;
            if (IsVisible) Activate();
        }
    }
}
