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
        : base($"{message} {GuidanceFor(condition)}", inner)
    {
        Condition = condition;
    }

    internal WincModuleCondition Condition { get; }

    /// <summary>What to do now. It is a part of the message too, for a program that shows only that.</summary>
    internal string Guidance => GuidanceFor(Condition);

    // A board whose module does not start keeps trying to start it, and can miss a request meanwhile. The
    // pause between its tries grows, so waiting helps. "Changed nothing" is about this update only: one
    // before it may have left the module without firmware.
    private static string GuidanceFor(WincModuleCondition condition) => condition == WincModuleCondition.NotChanged
        ? "This update changed nothing on the WiFi module. If the module did not answer, unplug the USB cable " +
          "for about 10 seconds, plug it in again, wait a minute and start the WiFi update again."
        : "The WiFi module has no working firmware now, so WiFi does not work. The rest of the board does. " +
          "Unplug the USB cable for about 10 seconds, plug it in again, wait a minute and start the WiFi " +
          "update again, from the same computer. If the module does not answer, do this once more.";
}
