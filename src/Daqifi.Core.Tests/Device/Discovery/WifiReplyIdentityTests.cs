using System.Net;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Device.Discovery;
using Google.Protobuf;

namespace Daqifi.Core.Tests.Device.Discovery;

/// <summary>Which discovery replies are from one board. Each reply goes through the parser of the finder.</summary>
public class WifiReplyIdentityTests
{
    private const string MacA = "F8F005000001";
    private const string MacB = "F8F005000002";
    private const string Zeros = "000000000000";
    private const string Ones = "FFFFFFFFFFFF";

    [Theory]
    [InlineData(null, 0ul, null, 0ul)]
    [InlineData(Zeros, 0ul, Zeros, 0ul)]
    [InlineData(Ones, 0ul, Ones, 0ul)]
    [InlineData(MacA, 0ul, null, 0ul)]
    [InlineData(Zeros, 1ul, Zeros, 2ul)]
    [InlineData(MacA, 0ul, MacB, 0ul)]
    public void Replies_from_two_addresses_that_name_no_common_board_are_two_boards(
        string? firstMac, ulong firstSerial, string? secondMac, ulong secondSerial)
    {
        var first = Reply("192.0.2.10", firstMac, firstSerial);
        var second = Reply("192.0.2.11", secondMac, secondSerial);

        Assert.False(WifiReplyIdentity.SameBoard(first, second));
        Assert.NotEqual(ContinuousDeviceFinder.DefaultIdentity(first), ContinuousDeviceFinder.DefaultIdentity(second));
    }

    [Theory]
    [InlineData(MacA, 1ul)]
    [InlineData(MacA, 0ul)]
    [InlineData(null, 1ul)]
    [InlineData(Zeros, 1ul)]
    public void One_board_that_answers_from_two_addresses_is_one_board(string? mac, ulong serial)
    {
        var first = Reply("192.0.2.10", mac, serial);
        var second = Reply("192.0.2.11", mac, serial);

        Assert.True(WifiReplyIdentity.SameBoard(first, second));
        Assert.Equal(ContinuousDeviceFinder.DefaultIdentity(first), ContinuousDeviceFinder.DefaultIdentity(second));
    }

    /// <summary>A computer with two network adapters hears each answer twice.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData(Zeros)]
    public void A_board_that_names_itself_in_no_way_is_known_by_its_address(string? mac)
    {
        Assert.True(WifiReplyIdentity.SameBoard(Reply("192.0.2.10", mac, 0), Reply("192.0.2.10", mac, 0)));
    }

    private static IDeviceInfo Reply(string address, string? mac, ulong serial)
    {
        var message = new DaqifiOutMessage { HostName = "Nq1", DeviceSn = serial, DevicePort = 9760 };
        if (mac is not null) { message.MacAddr = ByteString.CopyFrom(Convert.FromHexString(mac)); }

        using var stream = new MemoryStream();
        message.WriteDelimitedTo(stream);
        var reply = WifiDeviceFinder.ParseDeviceInfo(stream.ToArray(), new IPEndPoint(IPAddress.Parse(address), 30303), null);
        Assert.NotNull(reply);
        return reply;
    }
}
