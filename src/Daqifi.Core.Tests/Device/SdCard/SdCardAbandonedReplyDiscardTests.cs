using Daqifi.Core.Device.SdCard;
using System.IO;
using System.Threading.Tasks;
using Xunit;

namespace Daqifi.Core.Tests.Device.SdCard;

/// <summary>
/// The rules of <see cref="SdCardAbandonedReplyTests"/> on a link where the board cannot be asked.
/// </summary>
public class SdCardAbandonedReplyDiscardTests
{
    private const string FileName = "log.bin";

    [Theory]
    [InlineData("__END_OF_FILE__", 1001, false)]
    [InlineData("__END_OF_FILE__\r\n", 1001, false)]
    [InlineData("__END_OF_FILE__\r\n", 1000, true)]
    [InlineData("__TRANSFER_ERROR__", 1001, false)]
    [InlineData("__TRANSFER_ERROR__", 1000, true)]
    public async Task DiscardRestOfReplyAsync_WithNothingToAsk_TakesNoMarkerInsideTheListedSize(
        string marker, int listedSize, bool ends)
    {
        // However long the board pauses after it.
        var board = new SdBoardDouble();
        var receiver = new SdCardFileReceiver(board, zeroLengthReadMeansClosed: false);
        board.SendFileBytes(1000);
        await Assert.ThrowsAsync<SdCardTransferStalledException>(
            () => receiver.ReceiveAsync(new MemoryStream(), FileName, listedFileSizeBytes: listedSize).WaitAsync(SdBoardDouble.Bound));
        board.SendFileText(marker);

        // One that is taken wrongly is taken at the first quiet window, so a few of them show it.
        var limit = ends ? SdBoardDouble.Bound : SdCardFileReceiver.DiscardQuietWindow * 5;
        Assert.Equal(ends, await receiver.DiscardRestOfReplyAsync(null, null, limit, () => true)
            .WaitAsync(SdBoardDouble.Bound));
    }

    [Fact]
    public async Task DiscardRestOfReplyAsync_WithNothingToAsk_WaitsForTheMarker()
    {
        // As over WiFi, where an SD command during a stalled reply can silence the board.
        var board = new SdBoardDouble();
        var receiver = new SdCardFileReceiver(board, zeroLengthReadMeansClosed: false);
        board.SendFileBytes(1000);
        var discard = receiver.DiscardRestOfReplyAsync(null, null, SdBoardDouble.Bound, () => true);
        await Task.Delay(SdCardFileReceiver.DiscardQuietWindow * 3);
        Assert.False(discard.IsCompleted, "a pause was taken for the end of the file.");
        board.SendFileText("__END_OF_FILE__abc");
        await Task.Delay(SdCardFileReceiver.DiscardQuietWindow * 3);
        Assert.False(discard.IsCompleted, "content was taken for the end of the file.");
        board.EndFile();

        Assert.True(await discard.WaitAsync(SdBoardDouble.Bound));
        Assert.Empty(board.Commands);
        Assert.Equal(0, board.UnreadBytes);
    }
}
