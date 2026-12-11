using CommunityToolkit.Mvvm.ComponentModel;

namespace TaskScheduler.App.Models;

public partial class WeekdaySelection(int value, string label) : ObservableObject
{
    public int Value { get; } = value;
    public string Label { get; } = label;
    [ObservableProperty] private bool _isSelected = true;
}
