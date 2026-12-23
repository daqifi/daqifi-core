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
        Assert.True(SdCardCrcReplyClassifier.TryReadCardCrcMode(new[] { line }, out var crcOn));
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

        Assert.True(SdCardCrcReplyClassifier.TryReadCardCrcMode(new[] { line }, out var crcOn));
        Assert.Equal(crc, crcOn);
    }

    /// <summary>
    /// Card names the firmware sends raw between quotes, unescaped: the CID's 2-character OID and
    /// 5-character PNM, here holding commas and quotes.
    /// </summary>
    public static TheoryData<string, string> RawCardNames => new()
    {
        { "S,", "SC64G" },
        { ",D", "SC,6G" },
        { "SD", "S,C,6" },
        { "SD", "SC\"4G" },
        { "\"D", "SC64G" },
        { "\"\"", "\"\"\"\"\"" },
        { "S\"", "\",\"4G" },
        { ",\"", "S\",\"," },
        { ",,", ",,,,," },
    };

    [Theory]
    [MemberData(nameof(RawCardNames))]
    public void CommaOrQuoteInsideACardName_V3_9_Layout_ReadsTheCrcFlag(string oid, string pnm)
    {
        foreach (var crc in new[] { true, false })
        {
            var line = $"3,\"{oid}\",\"{pnm}\",8.0,305419896,2021-05,{(crc ? 1 : 0)},1";

            Assert.True(SdCardCrcReplyClassifier.TryReadCardCrcMode(new[] { line }, out var crcOn), line);
            Assert.Equal(crc, crcOn);
        }
    }

    [Theory]
    [MemberData(nameof(RawCardNames))]
    public void CommaOrQuoteInsideACardName_CapacityLayout_ReadsTheCrcFlag(string oid, string pnm)
    {
        foreach (var crc in new[] { true, false })
        {
            var line = $"3,\"{oid}\",\"{pnm}\",8.0,305419896,2021-05,{CapacityBytes},{(crc ? 1 : 0)},1";

            Assert.True(SdCardCrcReplyClassifier.TryReadCardCrcMode(new[] { line }, out var crcOn), line);
            Assert.Equal(crc, crcOn);
        }
    }

    [Theory]
    [MemberData(nameof(RawCardNames))]
    public void CommaOrQuoteInsideACardName_CapacityAppendedLast_IsUnreadable(string oid, string pnm)
    {
        var line = $"3,\"{oid}\",\"{pnm}\",8.0,305419896,2021-05,1,0,{CapacityBytes}";

        Assert.False(SdCardCrcReplyClassifier.TryReadCardCrcMode(new[] { line }, out _));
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

        Assert.False(SdCardCrcReplyClassifier.TryReadCardCrcMode(new[] { line }, out _));
    }

    [Theory]
    [InlineData("3,\"SD\",\"SC64G\",8.0,305419896,2021-05,63864569856,1,0,42")]
    [InlineData("3,\"SD\",\"SC64G\",8.0,305419896,2021-05,63864569856,1,0,\"x\"")]
    [InlineData("3,\"SD\",\"SC64G\",8.0,305419896,2021-05,1,0,\"x\"")]
    [InlineData("3,\"SD\",\"SC64G\",8.0,305419896,2021-05,1,0,0")]
    [InlineData("3,\"SD\",\"SC64G\",8.0,305419896,2021-05,1,0,1")]
    public void UnknownTrailingField_IsUnreadable(string line)
    {
        Assert.False(SdCardCrcReplyClassifier.TryReadCardCrcMode(new[] { line }, out _));
    }

    [Theory]
    [InlineData("")]
    [InlineData("3,\"SD\",\"SC64G\",8.0,305419896,2021-05,1")]
    [InlineData("3,\"SD\",\"SC64G\",8.0,305419896,1,0")]
    [InlineData("3,\"SD,\"SC64G\",8.0,305419896,2021-05,1,0")]
    [InlineData("3,SD,SC64G,8.0,305419896,2021-05,1,0")]
    [InlineData("3,\"S\",\"SC64G\",8.0,305419896,2021-05,1,0")]
    [InlineData("3,\"SDX\",\"SC64G\",8.0,305419896,2021-05,1,0")]
    [InlineData("3,\"SD\",\"SC64\",8.0,305419896,2021-05,1,0")]
    [InlineData("3,\"SD\",\"SC64GB\",8.0,305419896,2021-05,1,0")]
    [InlineData("3,\"SD\",\"SC64G\"")]
    [InlineData("3,\"SD\",\"SC64G\",")]
    [InlineData(",\"SD\",\"SC64G\",8.0,305419896,2021-05,1,0")]
    [InlineData("3,\"SD\",\"SC64G\",8.0,305419896,2021-05,2,0")]
    [InlineData("3,\"SD\",\"SC64G\",8.0,305419896,2021-05,1,-1")]
    [InlineData("3,\"SD\",\"SC64G\",8.0,305419896,2021-05,big,1,0")]
    [InlineData("Error !! No SD Card Detected")]
    [InlineData("**ERROR: -200, \"Execution error\"")]
    public void MalformedLine_IsUnreadable(string line)
    {
        Assert.False(SdCardCrcReplyClassifier.TryReadCardCrcMode(new[] { line }, out _));
    }

    /// <summary>
    /// Every quote and comma around the two names is checked: with any one of them replaced, the
    /// fixed widths no longer line up with the line, so nothing after them can be trusted.
    /// </summary>
    [Theory]
    [InlineData(2)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(13)]
    [InlineData(14)]
    public void OneDelimiterAroundTheCardNamesReplaced_IsUnreadable(int index)
    {
        var line = "3,\"SD\",\"SC64G\",8.0,305419896,2021-05,1,0".ToCharArray();
        Assert.Contains(line[index], "\",");
        line[index] = 'x';

        Assert.False(SdCardCrcReplyClassifier.TryReadCardCrcMode(new[] { new string(line) }, out _));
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

        Assert.True(SdCardCrcReplyClassifier.TryReadCardCrcMode(lines, out var crcOn));
        Assert.True(crcOn);
    }
}
