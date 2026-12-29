namespace Daqifi.Core.Device;

/// <summary>What <see cref="DaqifiStreamingDevice.WakeAsync"/> found, and did.</summary>
public enum DeviceWakeResult
{
    /// <summary>
    /// The device did not say whether it is in standby. Nothing was changed. Firmware that does not know
    /// the question gives this too, and so does a device that another operation of this object held too long.
    /// </summary>
    Unknown = 0,

    /// <summary>The device was on already. Nothing was changed.</summary>
    AlreadyOn = 1,

    /// <summary>
    /// The device was in standby and is on now. What it said before the call can be out of date: another
    /// program can have started a stream in the meantime. For a short time after this, the device can
    /// refuse a log to its SD card, because it cannot open the card yet. A second start then works.
    /// </summary>
    Woken = 2,

    /// <summary>The device was in standby, and it did not say in time that it is on.</summary>
    StillInStandby = 3,
}
