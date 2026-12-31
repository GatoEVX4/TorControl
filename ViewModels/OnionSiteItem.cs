using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using TorControl.Services;

namespace TorControl.ViewModels;

public sealed partial class OnionSiteItem : ObservableObject
{
    private static readonly Brush OfflineBrush = Freeze(Color.FromRgb(140, 140, 140));
    private static readonly Brush PublishingBrush = Freeze(Color.FromRgb(240, 200, 90));
    private static readonly Brush OnlineBrush = Freeze(Color.FromRgb(125, 220, 140));
    private static readonly Brush ErrorBrush = Freeze(Color.FromRgb(240, 100, 100));

    private readonly Action<OnionSiteItem, bool> _enabledChanged;
    private readonly Action<OnionSiteItem, string> _renamed;
    private bool _updating;

    public OnionSiteItem(OnionSiteInfo info, Action<OnionSiteItem, bool> enabledChanged, Action<OnionSiteItem, string> renamed)
    {
        Id = info.Id;
        _enabledChanged = enabledChanged;
        _renamed = renamed;
        Update(info);
    }

    public string Id { get; }

    [ObservableProperty]
    private string _name = string.Empty;

    [ObservableProperty]
    private bool _isEnabled;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasAddress), nameof(DisplayAddress))]
    private string? _fullAddress;

    [ObservableProperty]
    private string _detail = string.Empty;

    [ObservableProperty]
    private Brush _statusBrush = OfflineBrush;

    [ObservableProperty]
    private bool _copied;

    public bool HasAddress => FullAddress != null;

    [ObservableProperty]
    private bool _hasKey;

    public string DisplayAddress
    {
        get
        {
            if (FullAddress == null) return "Address is created when Tor connects";
            var id = FullAddress[..^".onion".Length];
            return id.Length > 26 ? $"{id[..16]}…{id[^8..]}.onion" : FullAddress;
        }
    }

    public void Update(OnionSiteInfo info)
    {
        _updating = true;
        try
        {
            Name = info.Name;
            IsEnabled = info.Enabled;
            HasKey = info.HasKey;
            FullAddress = info.Address != null ? info.Address + ".onion" : null;

            var status = info.State switch
            {
                OnionSiteState.Online => "Online",
                OnionSiteState.Publishing => "Publishing…",
                OnionSiteState.Error => info.Error ?? "Error",
                _ => info.Enabled ? "Offline" : "Disabled"
            };
            Detail = $":{info.OnionPort} → 127.0.0.1:{info.LocalPort} · {status}";
            StatusBrush = info.State switch
            {
                OnionSiteState.Online => OnlineBrush,
                OnionSiteState.Publishing => PublishingBrush,
                OnionSiteState.Error => ErrorBrush,
                _ => OfflineBrush
            };
        }
        finally
        {
            _updating = false;
        }
    }

    partial void OnNameChanged(string value)
    {
        if (!_updating) _renamed(this, value);
    }

    partial void OnIsEnabledChanged(bool value)
    {
        if (!_updating) _enabledChanged(this, value);
    }

    private static Brush Freeze(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }
}
