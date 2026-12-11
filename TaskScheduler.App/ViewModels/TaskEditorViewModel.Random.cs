using System.Collections.ObjectModel;

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Ursa.Controls;

using TaskScheduler.App.Models;
using TaskScheduler.Core.Models;

namespace TaskScheduler.App.ViewModels;

public partial class TaskEditorViewModel
{
    private bool _updatingTriggerType;
    [ObservableProperty] private bool _isRandomType;
    [ObservableProperty] private TimeSpan? _randomStartTime = TimeSpan.FromHours(8.5);
    [ObservableProperty] private TimeSpan? _randomEndTime = TimeSpan.FromHours(9);
    [ObservableProperty] private int _randomDailyCount = 1;
    [ObservableProperty] private bool _randomBackfillMissedOnce;
    [ObservableProperty] private int _randomMinimumGap = 1;
    [ObservableProperty] private string _randomGapUnit = "分钟";
    [ObservableProperty] private bool _hasSaveConflict;

    public ObservableCollection<WeekdaySelection> RandomWeekdays { get; } = new(Enumerable.Range(1, 7).Select(d => new WeekdaySelection(d, "一二三四五六日"[d - 1].ToString())));
    public IReadOnlyList<string> RandomGapUnits { get; } = ["分钟", "秒"];
    public bool HasMultipleRandomRuns => RandomDailyCount > 1;
    public bool HasSingleRandomRun => RandomDailyCount == 1;
    public string RandomMaximumGap
    {
        get
        {
            if (RandomStartTime is not { } start || RandomEndTime is not { } end || end <= start || RandomDailyCount <= 0)
                return "请设置有效的时间范围和次数";

            var maximumSeconds = Math.Floor((end - start).TotalSeconds / RandomDailyCount);
            var maximum = RandomGapUnit == "分钟" ? Math.Floor(maximumSeconds / 60) : maximumSeconds;
            return $"当前最大 {maximum:0} {RandomGapUnit}（随时间范围和次数变化）";
        }
    }

    partial void OnIsRandomTypeChanged(bool value) { if (value && !_updatingTriggerType) SetTriggerTypeFlags(TriggerType.Random); }
    partial void OnRandomDailyCountChanged(int value)
    {
        OnPropertyChanged(nameof(HasMultipleRandomRuns));
        OnPropertyChanged(nameof(HasSingleRandomRun));
        OnPropertyChanged(nameof(RandomMaximumGap));
        if (value != 1) RandomBackfillMissedOnce = false;
    }
    partial void OnRandomStartTimeChanged(TimeSpan? value) => OnPropertyChanged(nameof(RandomMaximumGap));
    partial void OnRandomEndTimeChanged(TimeSpan? value) => OnPropertyChanged(nameof(RandomMaximumGap));
    partial void OnRandomGapUnitChanged(string value) => OnPropertyChanged(nameof(RandomMaximumGap));

    private RandomScheduleOptions BuildRandomSchedule() => new RandomScheduleOptions
    {
        DaysOfWeek = [.. RandomWeekdays.Where(d => d.IsSelected).Select(d => d.Value)],
        StartTime = TimeOnly.FromTimeSpan(RandomStartTime ?? throw new ArgumentException("请选择开始时间。")),
        EndTime = TimeOnly.FromTimeSpan(RandomEndTime ?? throw new ArgumentException("请选择结束时间。")),
        DailyCount = RandomDailyCount,
        BackfillMissedOnce = RandomBackfillMissedOnce,
        MinimumInterval = TimeSpan.FromSeconds(RandomMinimumGap * (RandomGapUnit == "分钟" ? 60 : 1))
    }.Validate();

    private void LoadRandomSchedule(RandomScheduleOptions options)
    {
        foreach (var day in RandomWeekdays) day.IsSelected = options.DaysOfWeek.Contains(day.Value);
        RandomStartTime = options.StartTime.ToTimeSpan(); RandomEndTime = options.EndTime.ToTimeSpan();
        RandomDailyCount = options.DailyCount;
        RandomBackfillMissedOnce = options.BackfillMissedOnce;
        RandomGapUnit = options.MinimumInterval.TotalSeconds % 60 == 0 ? "分钟" : "秒";
        RandomMinimumGap = options.DailyCount == 1 ? 1 : (int)(options.MinimumInterval.TotalSeconds / (RandomGapUnit == "分钟" ? 60 : 1));
    }

    [RelayCommand]
    private void SelectRandomDays(string selection)
    {
        foreach (var day in RandomWeekdays) day.IsSelected = selection == "all" || (selection == "weekdays" ? day.Value <= 5 : day.Value >= 6);
    }

    [RelayCommand]
    private async Task ReloadAfterConflictAsync()
    {
        if (_editingTask == null) return;
        var confirmed = await MessageBox.ShowAsync("重新加载会丢弃未保存的修改，是否继续？", "重新加载任务", MessageBoxIcon.Warning, MessageBoxButton.YesNo);
        if (confirmed != MessageBoxResult.Yes) return;
        var latest = await _taskService.GetTaskAsync(_editingTask.Name, _editingTask.Group);
        if (latest == null) { ValidationMessage = "任务已被删除。"; return; }
        OnParameterReceived(latest);
        HasSaveConflict = false; ValidationMessage = null;
    }
}
