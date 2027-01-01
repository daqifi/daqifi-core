using System.Net.Sockets;

namespace Daqifi.Mcp.Tests;

/// <summary>A Mac that blocks the local network gives the same error as an address that nobody has.</summary>
public class LocalNetworkAccessTests
{
    [Fact]
    public void NoRouteToHost_OnAMac_NamesTheSetting()
    {
        var error = new IOException("No route to host 192.0.2.10:9760", new SocketException((int)SocketError.HostUnreachable));

        var text = LocalNetworkAccess.Describe(error, isOnMac: true);

        Assert.StartsWith("No route to host 192.0.2.10:9760. Make sure", text, StringComparison.Ordinal);
        Assert.Contains("System Settings, Privacy & Security, Local Network", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(SocketError.HostUnreachable, false)]
    [InlineData(SocketError.ConnectionRefused, true)]
    public void AnotherSystemOrAnotherError_KeepsItsMessage(SocketError code, bool isOnMac)
    {
        var error = new SocketException((int)code);

        Assert.Equal(error.Message, LocalNetworkAccess.Describe(error, isOnMac));
    }
}
