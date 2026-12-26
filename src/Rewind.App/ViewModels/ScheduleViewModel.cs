using System.Globalization;
using Rewind.App.Mvvm;

namespace Rewind.App.ViewModels;

/// <summary>How often backups run by themselves: a common interval, or one of the user's own.</summary>
public sealed class ScheduleViewModel : ObservableObject
{
    private const int LongestHours = 365 * 24;

    private bool _isOn = true;
    private int _choice = 24;
    private string _number = "3";
    private bool _inDays;

    public bool IsOn { get => _isOn; set => Change(ref _isOn, value); }

    public bool IsHourly { get => _choice == 1; set => Choose(1, value); }
    public bool IsSixHourly { get => _choice == 6; set => Choose(6, value); }
    public bool IsTwelveHourly { get => _choice == 12; set => Choose(12, value); }
    public bool IsDaily { get => _choice == 24; set => Choose(24, value); }
    public bool IsWeekly { get => _choice == 168; set => Choose(168, value); }
    public bool IsCustom { get => _choice == 0; set => Choose(0, value); }

    /// <summary>All choices in one: the hours, 0 for the user's own number, or -1 for only when asked.</summary>
    public int Pick
    {
        get => IsOn ? _choice : -1;
        set
        {
            if (value == Pick) return;
            _isOn = value >= 0;
            if (value >= 0) _choice = value;
            Raise("");
        }
    }

    public string Number { get => _number; set => Change(ref _number, value); }
    public bool InDays { get => _inDays; set => Change(ref _inDays, value); }
    public bool InHours { get => !InDays; set => InDays = !value; }
    public bool ShowsCustom => IsOn && IsCustom;

    public string? Problem => EveryHours is null ? InDays ? "Enter a whole number of days from 1 to 365." : "Enter a whole number of hours from 1 to 8760." : null;

    /// <summary>0 when switched off, null when the user's own number makes no sense.</summary>
    public int? EveryHours
    {
        get
        {
            if (!IsOn) return 0;
            if (!IsCustom) return _choice;
            if (!int.TryParse(Number.Trim(), NumberStyles.None, CultureInfo.CurrentCulture, out var number) || number < 1) return null;
            var hours = (long)number * (InDays ? 24 : 1);
            return hours <= LongestHours ? (int)hours : null;
        }
        set
        {
            _isOn = value is > 0;
            if (value is > 0 and var hours)
            {
                _choice = hours is 1 or 6 or 12 or 24 or 168 ? hours : 0;
                _inDays = hours % 24 == 0;
                if (_choice == 0) _number = (_inDays ? hours / 24 : hours).ToString(CultureInfo.CurrentCulture);
                else _inDays = false;
            }
            Raise("");
        }
    }

    private void Choose(int hours, bool chosen)
    {
        if (chosen) Change(ref _choice, hours);
    }

    // Everything here depends on everything else, so an empty name tells the window to read it all again.
    private void Change<T>(ref T field, T value)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        Raise("");
    }
}
