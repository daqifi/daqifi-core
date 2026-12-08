using System;
using System.Collections.Generic;

namespace Daqifi.Core.Device.Discovery;

/// <summary>
/// A serial port that a discovery pass found but did not probe, because another program had it
/// open.
/// </summary>
/// <remarks>
/// A port on this list can have a DAQiFi device on it. Discovery cannot tell, because it does not
/// open a port that another program uses: two readers on one serial port each get only part of
/// the bytes, and the probe would send its traffic to the other program too (issue #1098).
/// </remarks>
public sealed record BusySerialPort
{
    /// <summary>
    /// Gets the OS port name, for example <c>/dev/cu.usbmodem1101</c> or <c>COM3</c>.
    /// </summary>
    public required string PortName { get; init; }

    /// <summary>
    /// Gets the processes that have the port open, when the platform can tell. Empty when the
    /// holders are not known: on Windows the open fails without the name of the holder.
    /// </summary>
    public IReadOnlyList<SerialPortHolder> Holders { get; init; } = Array.Empty<SerialPortHolder>();
}
