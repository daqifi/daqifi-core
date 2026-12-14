using Daqifi.Core.Device.SdCard;

namespace Daqifi.Core.Tests.Device.SdCard;

/// <summary>
/// Reading the card's CRC mode from a <c>SYSTem:STORage:SD:INFO?</c> reply (#1179): by position
/// from the front, in the layouts Core knows, and never a guess at any other.
/// </summary>
public class SdCardInfoCrcModeTests
{
    private const long CapacityBytes = 63_864_569_856;

    [Theory]
    [InlineData("3,\"SD\",\"SC64G\",8.0,305419896,2021-05,1,0", true)]
    [InlineData("3,\"SD\",\"SC64G\",8.0,305419896,2021-05,0,0", false)]
    [InlineData("3,\"SD\",\"SC64G\",8.0,305419896,2021-05,1,7", true)]
    [InlineData("3,\"SD\",\"SC64G\",8.0,305419896,2021-05,0,12", false)]
    public void V3_9_Layout_ReadsTheCrcFlag(string line, bool expected)
    {
        Assert.True(SdCardOperations.TryReadCardCrcMode(new[] { line }, out var crcOn));
        Assert.Equal(expected, crcOn);
    }

    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 0)]
    [InlineData(true, 1)]
    [InlineData(false, 1)]
    [InlineData(true, 5)]
    [InlineData(false, 5)]
    public void CapacityLayout_ReadsTheCrcFlag(bool crc, int resyncs)
    {
        var line = $"3,\"SD\",\"SC64G\",8.0,305419896,2021-05,{CapacityBytes},{(crc ? 1 : 0)},{resyncs}";

        Assert.True(SdCardOperations.TryReadCardCrcMode(new[] { line }, out var crcOn));
        Assert.Equal(crc, crcOn);
    }

    [Theory]
    [InlineData("3,\"S,D\",\"SC64G\",8.0,305419896,2021-05,1,0")]
    [InlineData("3,\"SD\",\"SC,64G\",8.0,305419896,2021-05,1,0")]
    [InlineData("3,\"S,D\",\"S,C,6,4G\",8.0,305419896,2021-05,1,0")]
    [InlineData("3,\"S,D\",\"SC,64G\",8.0,305419896,2021-05,63864569856,1,0")]
    [InlineData("3,\"S\"\"D\",\"SC64G\",8.0,305419896,2021-05,1,0")]
    public void CommaOrEscapedQuoteInsideAQuotedName_DoesNotSplitTheField(string line)
    {
        Assert.True(SdCardOperations.TryReadCardCrcMode(new[] { line }, out var crcOn));
        Assert.True(crcOn);
    }

    [Theory]
    [InlineData("3,\"S,D\",\"SC64G\",8.0,305419896,2021-05,0,0")]
    [InlineData("3,\"SD\",\"SC,64G\",8.0,305419896,2021-05,63864569856,0,1")]
    public void CommaInsideAQuotedName_ReadsCrcOff(string line)
    {
        Assert.True(SdCardOperations.TryReadCardCrcMode(new[] { line }, out var crcOn));
        Assert.False(crcOn);
    }

    /// <summary>
    /// The layout a pre-release firmware sent (#1179): the capacity appended after the resync
    /// count. Read from the end, resyncs 0 read as CRC off, 1 as CRC on, whatever the card's mode.
    /// </summary>
    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 0)]
    [InlineData(true, 1)]
    [InlineData(false, 1)]
    [InlineData(true, 2)]
    [InlineData(false, 2)]
    [InlineData(true, 9)]
    [InlineData(false, 9)]
    public void CapacityAppendedLast_IsUnreadable(bool crc, int resyncs)
    {
        var line = $"3,\"SD\",\"SC64G\",8.0,305419896,2021-05,{(crc ? 1 : 0)},{resyncs},{CapacityBytes}";

        Assert.False(SdCardOperations.TryReadCardCrcMode(new[] { line }, out _));
    }

    [Theory]
    [InlineData("3,\"SD\",\"SC64G\",8.0,305419896,2021-05,63864569856,1,0,42")]
    [InlineData("3,\"SD\",\"SC64G\",8.0,305419896,2021-05,63864569856,1,0,\"x\"")]
    [InlineData("3,\"SD\",\"SC64G\",8.0,305419896,2021-05,1,0,\"x\"")]
    [InlineData("3,\"SD\",\"SC64G\",8.0,305419896,2021-05,1,0,0")]
    [InlineData("3,\"SD\",\"SC64G\",8.0,305419896,2021-05,1,0,1")]
    public void UnknownTrailingField_IsUnreadable(string line)
    {
        Assert.False(SdCardOperations.TryReadCardCrcMode(new[] { line }, out _));
    }

    [Theory]
    [InlineData("")]
    [InlineData("3,\"SD\",\"SC64G\",8.0,305419896,2021-05,1")]
    [InlineData("3,\"SD\",\"SC64G\",8.0,305419896,1,0")]
    [InlineData("3,\"SD,\"SC64G\",8.0,305419896,2021-05,1,0")]
    [InlineData("3,SD,SC64G,8.0,305419896,2021-05,1,0")]
    [InlineData("3,\"SD\",\"SC64G\",8.0,305419896,2021-05,2,0")]
    [InlineData("3,\"SD\",\"SC64G\",8.0,305419896,2021-05,1,-1")]
    [InlineData("3,\"SD\",\"SC64G\",8.0,305419896,2021-05,big,1,0")]
    [InlineData("Error !! No SD Card Detected")]
    [InlineData("**ERROR: -200, \"Execution error\"")]
    public void MalformedLine_IsUnreadable(string line)
    {
        Assert.False(SdCardOperations.TryReadCardCrcMode(new[] { line }, out _));
    }

    [Fact]
    public void LastReadableLineWins()
    {
        var lines = new[]
        {
            "3,\"SD\",\"SC64G\",8.0,305419896,2021-05,0,0",
            "3,\"SD\",\"SC64G\",8.0,305419896,2021-05,1,0",
            "Error !! No SD Card Detected",
        };

        Assert.True(SdCardOperations.TryReadCardCrcMode(lines, out var crcOn));
        Assert.True(crcOn);
    }
}
