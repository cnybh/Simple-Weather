namespace SimpleWeather.Core;

/// <summary>What the taskbar strip shows beside the weather glyph.</summary>
public enum TaskbarTemperatureMode
{
    /// <summary>The current temperature, e.g. "24℃". The default.</summary>
    Current,

    /// <summary>Today's low-to-high range, e.g. "20℃-26℃".</summary>
    Range,
}
