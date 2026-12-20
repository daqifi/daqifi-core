namespace Daqifi.Core.Device.Discovery;

/// <summary>
/// Says why discovery could not open a <see cref="BusySerialPort"/>.
/// </summary>
/// <remarks>
/// On macOS and Linux the platform reports both cases with the same
/// <see cref="System.UnauthorizedAccessException"/>. Discovery tells them apart by asking the
/// operating system whether the current user may open the port at all, not by reading the
/// exception (issue #1210).
/// </remarks>
public enum BusySerialPortReason
{
    /// <summary>
    /// Another program has the port open. The port can become free when that program closes it.
    /// This is also the value when discovery cannot tell, so a port is never reported as
    /// <see cref="AccessDenied"/> without evidence.
    /// </summary>
    InUse = 0,

    /// <summary>
    /// The current user does not have permission to open the port. On Linux the usual cause is
    /// that the user is not in the group that owns the port (<c>dialout</c> or <c>uucp</c>). This
    /// does not clear on its own: the user must get the permission, then log in again.
    /// </summary>
    AccessDenied = 1,
}
