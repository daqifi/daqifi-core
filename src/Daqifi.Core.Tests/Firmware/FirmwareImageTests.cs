using Daqifi.Core.Device;
using Daqifi.Core.Firmware;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Xunit;

namespace Daqifi.Core.Tests.Firmware;

/// <summary>An image is written only to the board it was built for (ADR 0004).</summary>
public class FirmwareImageTests
{
    private const string EndOfFile = ":00000001FF";

    /// <summary>The records after it are in the part of the flash that the bootloader writes.</summary>
    private const string ApplicationFlash = ":020000041D00DD";

    [Theory]
    [InlineData(0)]
    [InlineData(7)]
    [InlineData(15)]
    public void Read_FindsTheBoard_WhereverTheTextCrossesARecord(int before) =>
        Assert.Equal("PumpRig1", Image(new string('x', before) + "DAQIFI-IMAGE-BOARD:PumpRig1\0").BoardPartNumber);

    [Theory]
    [InlineData("no marker at all")]
    [InlineData("DAQIFI-IMAGE-BOARD:\0")]
    [InlineData("DAQIFI-IMAGE-BOARD:PumpRig1")]
    [InlineData("DAQIFI-IMAGE-BOARD:%s\0")]
    [InlineData("DAQIFI-IMAGE-BOARD:ANameWith16Chars\0")]
    public void Read_AnythingElse_NamesNoBoard(string content) => Assert.Null(Image(content).BoardPartNumber);

    [Fact]
    public void Read_TextWithAGapInIt_NamesNoBoard()
    {
        var lines = Hex("DAQIFI-IMAGE-BOARD:Pump", 0x1000).Concat(Hex("Rig1\0", 0x2000)).ToArray();

        Assert.Null(FirmwareImage.Parse(lines).BoardPartNumber);
    }

    [Fact]
    public void Read_TwoBoardsInOneImage_IsRefused() =>
        Assert.Throws<InvalidDataException>(
            () => Image("DAQIFI-IMAGE-BOARD:Nq1\0DAQIFI-IMAGE-BOARD:Nq3\0"));

    [Theory]
    [InlineData("Nq1", "Nq1", true)]
    [InlineData("nq1", "Nq1", true)]
    [InlineData("Nq1", "Nq3", false)]
    [InlineData("Nq1", "PumpRig1", false)]
    [InlineData("PumpRig1", "PumpRig1", true)]
    [InlineData("PumpRig1", "Nq1", false)]
    [InlineData(null, "Nq1", true)]
    [InlineData(null, "PumpRig1", false)]
    [InlineData("PumpRig1", "", true)]
    public void IsFor_TheBoardItNames(string? image, string board, bool expected) =>
        Assert.Equal(
            expected,
            Image(image is null ? "old" : $"DAQIFI-IMAGE-BOARD:{image}\0").IsFor(Board(board)));

    [Theory]
    [InlineData("DAQIFI-IMAGE-BOARD:Nq1\0", "'Nq1'")]
    [InlineData("old", "does not say")]
    public async Task Update_WithAnImageOfAnotherBoard_IsRefusedBeforeAnythingIsSent(string content, string reason)
    {
        var path = Path.GetTempFileName();
        try
        {
            await File.WriteAllLinesAsync(path, [ApplicationFlash, .. Hex(content, 0x1000), EndOfFile]);
            var device = new FakeStreamingDevice("COM3") { Metadata = Board("PumpRig1") };
            var service = new FirmwareUpdateService(
                new FakeHidTransport(),
                new FakeFirmwareDownloadService(),
                new FakeExternalProcessRunner());

            var refusal = await Assert.ThrowsAsync<InvalidDataException>(
                () => service.UpdateFirmwareAsync(device, path));

            Assert.Contains(reason, refusal.Message, StringComparison.Ordinal);
            Assert.Empty(device.SentCommands);
            Assert.Equal(FirmwareUpdateState.Idle, service.CurrentState);
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static DeviceMetadata Board(string partNumber) => new()
    {
        PartNumber = partNumber,
        DeviceType = DeviceTypeDetector.DetectFromPartNumber(partNumber),
    };

    private static FirmwareImage Image(string content) => FirmwareImage.Parse([.. Hex(content, 0x1000), EndOfFile]);

    /// <summary>The text as Intel HEX, 16 bytes to a record.</summary>
    private static IEnumerable<string> Hex(string content, int address)
    {
        foreach (var data in Encoding.ASCII.GetBytes(content).Chunk(16))
        {
            byte[] record = [(byte)data.Length, (byte)(address >> 8), (byte)address, 0, .. data];
            var checksum = (byte)-record.Sum(b => b);
            yield return $":{Convert.ToHexString(record)}{checksum:X2}";
            address += data.Length;
        }
    }
}
