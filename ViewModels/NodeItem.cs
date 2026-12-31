using System.Globalization;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;

namespace TorControl.ViewModels;

public sealed partial class NodeItem : ObservableObject
{
    public NodeItem(string fingerprint, string nickname, string address, string countryCode, string role)
    {
        Fingerprint = fingerprint;
        Nickname = nickname;
        Address = address;
        CountryCode = countryCode.ToUpperInvariant();
        Role = role;
        CountryName = ResolveCountryName(countryCode);
    }

    public string Fingerprint { get; }
    public string Nickname { get; }
    public string Address { get; }
    public string CountryCode { get; }
    public string CountryName { get; }
    public string Role { get; }

    public string? RoleTip => Role == "Guard"
        ? "Tor keeps the same few entry guards for months on purpose: it stops an attacker running entry relays from eventually being picked."
        : null;

    public string Detail => HideAddress || string.IsNullOrEmpty(Address) ? CountryName : $"{CountryName} · {Address}";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Detail))]
    private bool _hideAddress;

    public const double FlagBoxWidth = 30;
    public const double FlagBoxHeight = 20;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasFlag), nameof(NoFlag), nameof(FlagWidth), nameof(FlagHeight))]
    private Bitmap? _flag;

    public bool HasFlag => Flag != null;
    public bool NoFlag => Flag == null;
    public double FlagWidth => Math.Min(FlagBoxWidth, FlagBoxHeight * AspectRatio);
    public double FlagHeight => Math.Min(FlagBoxHeight, FlagBoxWidth / AspectRatio);

    private double AspectRatio =>
        Flag is { } image && image.Size.Width > 0 && image.Size.Height > 0
            ? image.Size.Width / image.Size.Height
            : FlagBoxWidth / FlagBoxHeight;

    internal static string ResolveCountryName(string countryCode)
    {
        if (string.IsNullOrWhiteSpace(countryCode)) return "Unknown";
        try
        {
            return new RegionInfo(countryCode).EnglishName;
        }
        catch (ArgumentException)
        {
            return countryCode.ToUpperInvariant();
        }
    }
}
