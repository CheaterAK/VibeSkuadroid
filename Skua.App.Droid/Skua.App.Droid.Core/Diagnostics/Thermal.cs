using System.Globalization;
using Skua.App.Droid.Core.Engine;
using Skua.App.Droid.Core.Hosting;
using Skua.App.Droid.Core.Settings;

namespace Skua.App.Droid.Core.Diagnostics;

/// <summary>Android's thermal status (PowerManager.THERMAL_STATUS_*, API 29+), same values.</summary>
public enum ThermalLevel
{
    None = 0,
    Light = 1,
    Moderate = 2,
    Severe = 3,
    Critical = 4,
    Emergency = 5,
    Shutdown = 6,
}

/// <summary>The phone's heat and battery at one moment. Any part can be unknown (older Android, no battery).</summary>
/// <param name="Status">Thermal status (API 29+).</param>
/// <param name="Headroom">Thermal headroom forecast for 10 s (API 30+): 1.0 = throttling starts (SEVERE); null when not available.</param>
/// <param name="BatteryCelsius">Battery temperature.</param>
/// <param name="BatteryPercent">Charge level.</param>
/// <param name="Charging">Charging or full on a charger.</param>
public sealed record ThermalSample(ThermalLevel? Status, float? Headroom, double? BatteryCelsius, int? BatteryPercent, bool? Charging)
{
    public static ThermalSample Unknown { get; } = new(null, null, null, null, null);

    /// <summary>"thermal MODERATE, headroom 0.82, battery 38.5 C 72% charging" (the heartbeat's part).</summary>
    public string Describe()
    {
        List<string> parts = new();
        if (Status is ThermalLevel s)
            parts.Add("thermal " + s.ToString().ToUpperInvariant());
        if (Headroom is float h && !float.IsNaN(h))
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"headroom {h:0.00}"));
        if (BatteryCelsius is double t)
        {
            string battery = string.Create(CultureInfo.InvariantCulture, $"battery {t:0.0} C");
            if (BatteryPercent is int p)
                battery += string.Create(CultureInfo.InvariantCulture, $" {p}%");
            if (Charging is bool c)
                battery += c ? " charging" : " on battery";
            parts.Add(battery);
        }
        else if (BatteryPercent is int p)
        {
            parts.Add(string.Create(CultureInfo.InvariantCulture, $"battery {p}%{(Charging == true ? " charging" : string.Empty)}"));
        }
        return parts.Count == 0 ? "thermal n/a" : string.Join(", ", parts);
    }
}

/// <summary>Reads the phone's heat and battery (Android: PowerManager and the sticky battery broadcast). Must be cheap and thread-safe.</summary>
public interface IThermalSource
{
    ThermalSample Read();
}

/// <summary>Nothing known (tests, desktop preview).</summary>
public sealed class NullThermalSource : IThermalSource
{
    public ThermalSample Read() => ThermalSample.Unknown;
}

/// <summary>
/// Optional cool-down (Settings > Background, off by default): when the phone's thermal status reaches the chosen level
/// (SEVERE by default, when Android starts throttling), the script queue holds before its next run; optionally the
/// running script is paused too (Skua's pause, never a stop). When it cools to MODERATE (or below the chosen level, if
/// that is lower) the queue continues and a script this paused resumes. Each change is logged and notified.
/// </summary>
public sealed class ThermalGuard : IDisposable
{
    public static readonly TimeSpan DefaultInterval = TimeSpan.FromSeconds(20);

    private readonly IThermalSource _source;
    private readonly EngineHost _host;
    private readonly Action<string, string>? _notify;
    private readonly TimeProvider _time;
    private readonly object _lock = new();
    private ITimer? _timer;
    private bool _holding;
    private bool _pausedScript;

    /// <param name="source">The phone's sensors.</param>
    /// <param name="host">The engine host (settings, the script queue, the engine).</param>
    /// <param name="notify">Title and text of a notice (log, Notification Center, system notification).</param>
    /// <param name="time">Clock (tests).</param>
    public ThermalGuard(IThermalSource source, EngineHost host, Action<string, string>? notify = null, TimeProvider? time = null)
    {
        _source = source;
        _host = host;
        _notify = notify;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>The last reading (null before the first).</summary>
    public ThermalSample? Last { get; private set; }

    /// <summary>The queue is held because the phone is hot.</summary>
    public bool Holding
    {
        get
        {
            lock (_lock)
                return _holding;
        }
    }

    /// <summary>Reads every <paramref name="interval"/> (default 20 s) on a timer thread.</summary>
    public void Start(TimeSpan? interval = null)
    {
        TimeSpan every = interval ?? DefaultInterval;
        _timer ??= _time.CreateTimer(_ => Poll(), null, TimeSpan.Zero, every);
    }

    /// <summary>Reads now without acting on it (the Diagnostics page).</summary>
    public ThermalSample Peek()
    {
        try
        {
            return _source.Read();
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            return ThermalSample.Unknown;
        }
    }

    /// <summary>Reads now and acts on it.</summary>
    public ThermalSample Poll()
    {
        ThermalSample sample;
        try
        {
            sample = _source.Read();
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            sample = ThermalSample.Unknown;
        }
        Evaluate(sample);
        return sample;
    }

    /// <summary>The level at which the queue continues again: MODERATE, or one below the pause level if that is lower.</summary>
    public static ThermalLevel ResumeLevel(ThermalLevel pauseAt) =>
        pauseAt <= ThermalLevel.Moderate ? (ThermalLevel)Math.Max(0, (int)pauseAt - 1) : ThermalLevel.Moderate;

    /// <summary>Acts on a reading (public for tests).</summary>
    public void Evaluate(ThermalSample sample)
    {
        Last = sample;
        AppSettings settings = _host.Settings.Current;
        ThermalLevel pauseAt = (ThermalLevel)settings.ThermalPauseLevel;
        bool hold;
        bool release;
        lock (_lock)
        {
            hold = !_holding && settings.ThermalPause && sample.Status is ThermalLevel s && s >= pauseAt;
            release = _holding && (!settings.ThermalPause || sample.Status is ThermalLevel c && c <= ResumeLevel(pauseAt));
            if (hold)
                _holding = true;
            if (release)
                _holding = false;
        }
        if (hold)
            Hold(sample, settings);
        else if (release)
            Release(sample, settings.ThermalPause);
    }

    private void Hold(ThermalSample sample, AppSettings settings)
    {
        string reason = $"the phone is hot ({sample.Describe()})";
        _host.Scheduler?.SetHold(reason);
        string text = $"The phone is hot ({sample.Describe()}): the script queue waits before its next run";
        EngineSnapshot snap = _host.Engine.Snapshot;
        if (settings.ThermalPauseScript && snap.Script.State == ScriptRunState.Running && !snap.Script.Paused && _host.Engine.CanPauseScript)
        {
            try
            {
                _host.Engine.PauseScriptAsync().Wait(TimeSpan.FromSeconds(10));
                lock (_lock)
                    _pausedScript = true;
                text += " and the running script is paused";
            }
            catch (Exception e) when (e is AggregateException or EngineException or InvalidOperationException)
            {
                text += $" (the running script could not be paused: {(e as AggregateException)?.InnerException?.Message ?? e.Message})";
            }
        }
        Notify("Cooling down", text + $". It continues at {ResumeLevel((ThermalLevel)settings.ThermalPauseLevel).ToString().ToUpperInvariant()} or cooler.");
    }

    private void Release(ThermalSample sample, bool cooled)
    {
        _host.Scheduler?.SetHold(null);
        bool resume;
        lock (_lock)
        {
            resume = _pausedScript;
            _pausedScript = false;
        }
        string text = cooled ? $"The phone cooled down ({sample.Describe()}): the script queue continues" : "Cool-down switched off: the script queue continues";
        if (resume && _host.Engine.Snapshot.Script.IsPaused)
        {
            try
            {
                _host.Engine.ResumeScriptAsync().Wait(TimeSpan.FromSeconds(10));
                text += " and the script resumed";
            }
            catch (Exception e) when (e is AggregateException or EngineException or InvalidOperationException)
            {
                text += " (resume the script by hand)";
            }
        }
        Notify("Cooled down", text + ".");
    }

    private void Notify(string title, string text)
    {
        try
        {
            _notify?.Invoke(title, text);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
        }
    }

    public void Dispose()
    {
        _timer?.Dispose();
        _timer = null;
    }
}
