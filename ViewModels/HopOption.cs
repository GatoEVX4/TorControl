using CommunityToolkit.Mvvm.ComponentModel;

namespace TorControl.ViewModels;

public sealed partial class HopOption : ObservableObject
{
    public HopOption(int value)
    {
        Value = value;
    }

    public int Value { get; }

    [ObservableProperty]
    private bool _isSelected;
}
