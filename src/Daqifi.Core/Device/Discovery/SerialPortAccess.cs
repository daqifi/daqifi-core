using System.Runtime.InteropServices;

namespace Daqifi.Core.Device.Discovery;

/// <summary>
/// Asks the operating system whether the current user may open a serial port, without opening it.
/// </summary>
/// <remarks>
/// <para>
/// On macOS and Linux, <see cref="System.IO.Ports.SerialPort.Open"/> throws
/// <see cref="UnauthorizedAccessException"/> for every failed open: a port that another program
/// holds and a port that the user has no permission for give the same exception type (issue
/// #1210). <c>access(2)</c> checks the real user and all of its groups against the device node,
/// so it answers the permission question alone. It does not open the port, so it does not raise
/// DTR or disturb a program that has the port.
/// </para>
/// <para>
/// Windows has no comparable per-user gate on a COM port: a port that exists and refuses to open
/// is one that another process holds. So the check is not made there.
/// </para>
/// </remarks>
internal static class SerialPortAccess
{
    private const int ReadOk = 4;
    private const int WriteOk = 2;

    // EACCES is 13 on Linux and on macOS.
    private const int Eacces = 13;

    /// <summary>
    /// Returns <see langword="true"/> when the current user may open <paramref name="portName"/>
    /// for reading and writing, <see langword="false"/> when the OS says permission is denied, and
    /// <see langword="null"/> when that cannot be told: on Windows, for a node that does not exist,
    /// or when the check itself fails. Never throws.
    /// </summary>
    internal static bool? CurrentUserMayOpen(string portName)
    {
        if (OperatingSystem.IsWindows() || string.IsNullOrEmpty(portName))
        {
            return null;
        }

        try
        {
            if (Native.access(portName, ReadOk | WriteOk) == 0)
            {
                return true;
            }

            // Only EACCES is evidence of a permission gate. ENOENT (the port went away), EROFS,
            // ELOOP and the rest say nothing about the user, so they stay unknown.
            return Marshal.GetLastPInvokeError() == Eacces ? false : null;
        }
        catch (Exception)
        {
            // No libc to call (an unfamiliar platform), or the call could not be marshalled.
            return null;
        }
    }

    /// <summary>
    /// Classifies a port that is present but refused to open, from the answer of
    /// <see cref="CurrentUserMayOpen"/>.
    /// </summary>
    /// <remarks>
    /// <see cref="BusySerialPortReason.AccessDenied"/> only on positive evidence. An unknown answer
    /// keeps <see cref="BusySerialPortReason.InUse"/>, which is what discovery reported before this
    /// check existed, so a platform that cannot answer is no worse off than it was.
    /// </remarks>
    internal static BusySerialPortReason ClassifyRefusedOpen(bool? currentUserMayOpen)
        => currentUserMayOpen == false
            ? BusySerialPortReason.AccessDenied
            : BusySerialPortReason.InUse;

    private static class Native
    {
        [DllImport("libc", SetLastError = true)]
        internal static extern int access([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int mode);
    }
}
