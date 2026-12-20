using System;
using System.Collections.Generic;

namespace Daqifi.Core.Device.Discovery;

/// <summary>
/// A serial port that a discovery pass found but could not probe: another program had it open, or
/// the current user has no permission to open it. <see cref="Reason"/> says which.
/// </summary>
/// <remarks>
/// <para>
/// A port on this list can have a DAQiFi device on it. Discovery cannot tell, because it does not
/// open a port that another program uses: two readers on one serial port each get only part of
/// the bytes, and the probe would send its traffic to the other program too (issue #1098).
/// </para>
/// <para>
/// A port the user may not open is on this list too, with
/// <see cref="BusySerialPortReason.AccessDenied"/> (issue #1210). A consumer that does not read
/// <see cref="Reason"/> sees the same list as before.
/// </para>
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

    /// <summary>
    /// Gets why the port could not be opened. <see cref="BusySerialPortReason.AccessDenied"/> means
    /// the current user has no permission for the port, for example a Linux user who is not in
    /// the <c>dialout</c> group: tell the user to get that permission, not to close another
    /// program. <see cref="BusySerialPortReason.InUse"/> (the default) means another program has
    /// the port open, or that discovery could not tell.
    /// </summary>
    public BusySerialPortReason Reason { get; init; } = BusySerialPortReason.InUse;
}
