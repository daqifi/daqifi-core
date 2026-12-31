namespace Daqifi.Core.Firmware.Wifi;

/// <summary>What a failed write left on the WiFi module.</summary>
internal enum WincModuleCondition
{
    /// <summary>Core changed nothing. The module holds what it held before.</summary>
    NotChanged,

    /// <summary>
    /// The start of the firmware is erased, or perhaps is. WiFi does not work until an update ends well.
    /// The rest of the board works, and the module can be written again.
    /// </summary>
    NoFirmware
}

/// <summary>Core could not write the WiFi module. Says what is on it now and what to do.</summary>
internal sealed class WincModuleWriteException : IOException
{
    internal WincModuleWriteException(string message, WincModuleCondition condition, Exception? inner = null)
        : base(message, inner)
    {
        Condition = condition;
    }

    internal WincModuleCondition Condition { get; }

    internal string Guidance => Condition == WincModuleCondition.NotChanged
        ? "The WiFi module still has the firmware that it had before."
        : "The WiFi module has no working firmware now, so WiFi does not work. The rest of the board does. " +
          "Unplug the USB cable for about 10 seconds, plug it in again and start the WiFi update again, from " +
          "the same computer.";
}
