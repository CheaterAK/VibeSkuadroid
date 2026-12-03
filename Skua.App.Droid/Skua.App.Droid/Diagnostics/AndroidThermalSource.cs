using Android.Content;
using Android.OS;
using Skua.App.Droid.Core.Diagnostics;

namespace Skua.App.Droid.Diagnostics;

/// <summary>
/// The phone's heat and battery: PowerManager's thermal status (API 29+) and thermal headroom (API 30+, forecast 10 s
/// ahead), and the sticky ACTION_BATTERY_CHANGED broadcast (temperature, level, charging). No permission needed. Never
/// throws; whatever cannot be read is unknown. Headroom is read at most every 10 s (Android throttles the call and
/// answers NaN in between).
/// </summary>
internal sealed class AndroidThermalSource : IThermalSource
{
    private static readonly TimeSpan HeadroomInterval = TimeSpan.FromSeconds(10);

    private readonly Context _context;
    private readonly object _lock = new();
    private float? _headroom;
    private long _headroomAt = long.MinValue;

    public AndroidThermalSource(Context context)
    {
        _context = context.ApplicationContext ?? context;
    }

    public ThermalSample Read()
    {
        ThermalLevel? status = null;
        float? headroom = null;
        try
        {
            if (OperatingSystem.IsAndroidVersionAtLeast(29) && _context.GetSystemService(Context.PowerService) is PowerManager pm)
            {
                status = (ThermalLevel)(int)pm.CurrentThermalStatus;
                if (OperatingSystem.IsAndroidVersionAtLeast(30))
                    headroom = Headroom(pm);
            }
        }
        catch (Exception e) when (e is Java.Lang.Exception or InvalidOperationException or InvalidCastException)
        {
        }

        double? celsius = null;
        int? percent = null;
        bool? charging = null;
        try
        {
            // A null receiver only returns the sticky broadcast; nothing stays registered.
            using IntentFilter filter = new(Intent.ActionBatteryChanged);
            Intent? battery = _context.RegisterReceiver(null, filter);
            if (battery is not null)
            {
                int tenths = battery.GetIntExtra(BatteryManager.ExtraTemperature, int.MinValue);
                if (tenths != int.MinValue)
                    celsius = tenths / 10.0;
                int level = battery.GetIntExtra(BatteryManager.ExtraLevel, -1);
                int scale = battery.GetIntExtra(BatteryManager.ExtraScale, -1);
                if (level >= 0 && scale > 0)
                    percent = (int)Math.Round(level * 100.0 / scale);
                int state = battery.GetIntExtra(BatteryManager.ExtraStatus, -1);
                if (state >= 0)
                    charging = state is (int)BatteryStatus.Charging or (int)BatteryStatus.Full;
            }
        }
        catch (Exception e) when (e is Java.Lang.Exception or InvalidOperationException)
        {
        }
        return new ThermalSample(status, headroom, celsius, percent, charging);
    }

    private float? Headroom(PowerManager pm)
    {
        lock (_lock)
        {
            long now = System.Environment.TickCount64;
            if (_headroomAt != long.MinValue && now - _headroomAt < (long)HeadroomInterval.TotalMilliseconds)
                return _headroom;
            _headroomAt = now;
            float value = pm.GetThermalHeadroom(10);
            _headroom = float.IsNaN(value) ? _headroom : value;
            return _headroom;
        }
    }
}
