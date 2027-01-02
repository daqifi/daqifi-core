using System.Net.Sockets;

namespace Daqifi.Mcp;

/// <summary>
/// What to add to "No route to host" on a Mac. macOS 15 and later can block the local network for one app, and then
/// a connect fails with the same error as for an address that nobody has. A program cannot ask which of the two it
/// is (Apple TN3179), so the text names the setting and no cause.
/// </summary>
internal static class LocalNetworkAccess
{
    /// <summary>The message of <paramref name="error"/>, and the step for a Mac where it applies.</summary>
    internal static string Describe(Exception error) => Describe(error, OperatingSystem.IsMacOSVersionAtLeast(15));

    /// <inheritdoc cref="Describe(Exception)"/>
    /// <param name="error">Why the tool failed. The socket error can be inside another exception.</param>
    /// <param name="isOnMac">Whether this is a Mac with the setting.</param>
    internal static string Describe(Exception error, bool isOnMac)
    {
        for (var ex = error; isOnMac && ex != null; ex = ex.InnerException)
        {
            if (ex is SocketException { SocketErrorCode: SocketError.HostUnreachable })
            {
                // macOS asks for, and lists, the app that started this server.
                return $"{error.Message.TrimEnd('.')}. Make sure that the device is on and on the same network. On this " +
                       "Mac, also check System Settings, Privacy & Security, Local Network: the app that started this " +
                       "server must be on there. If it is on already, restarting that app can help.";
            }
        }

        return error.Message;
    }
}
