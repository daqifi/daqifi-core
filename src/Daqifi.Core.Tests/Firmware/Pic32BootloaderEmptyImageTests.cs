using System.IO;
using Daqifi.Core.Communication.Transport;
using Daqifi.Core.Device.Discovery;
using Daqifi.Core.Firmware;
using Microsoft.Extensions.Logging.Abstractions;

namespace Daqifi.Core.Tests.Firmware;

/// <summary>
/// What the library does with a HEX image that has no firmware data in it (#838).
/// </summary>
/// <remarks>
/// <para>
/// An Intel HEX file holds records of several types, and only a type-00 data record carries bytes
/// to program. A file can therefore be a valid HEX file, and parse without complaint, and still
/// program nothing: an end-of-file record on its own, an extended-linear-address record with an
/// end-of-file record, a data record whose byte count is zero. The old guard summed the length of
/// every record it kept, so each of those files gave a byte total above zero. The flow then erased
/// the application flash and wrote nothing into it.
/// </para>
/// <para>
/// Every fixture here is text. No test in this file touches a device, because a real attempt would
/// erase the board first, and that erase is the thing these tests exist to prevent.
/// </para>
/// </remarks>
public class Pic32BootloaderEmptyImageTests
{
    /// <summary>Opcodes the real protocol stamps on each frame, in the frame's second byte.</summary>
    private const byte ReadVersionOpcode = 0x01;

    private const byte EraseFlashOpcode = 0x02;
    private const byte ProgramFlashOpcode = 0x03;
    private const byte ReadCrcOpcode = 0x04;
    private const byte JumpToApplicationOpcode = 0x05;

    private const byte DleEscape = 0x10;

    // ---------------------------------------------------------------------------------------
    // Images with nothing to program
    // ---------------------------------------------------------------------------------------

    /// <summary>
    /// HEX files that carry no byte of firmware, with the shape of each one named. A real image
    /// ends with the end-of-file record too, so every row but the first two is a file a build or
    /// a packaging step can plausibly produce.
    /// </summary>
    public static TheoryData<string, string[], string> ImagesWithNothingToProgram => new()
    {
        { "an empty file", [], NothingToProgram },
        { "blank lines only", ["", "   ", ""], NothingToProgram },
        { "an end-of-file record only", [":00000001FF"], NothingToProgram },
        // These two carry a data record, so since #854 they are refused one step earlier, for
        // placing a byte where the bootloader will not write it, rather than for programming
        // nothing. Either way no command reaches the device, which is what this table is for.
        { "data only below application flash", [":010000007F80", ":00000001FF"], OutsideTheWindow },
        {
            "data only in the boot flash",
            [":020000041FC01B", ":010000007F80", ":00000001FF"],
            OutsideTheWindow
        },
        {
            "an extended-linear-address record and an end-of-file record",
            [":020000041D00DD", ":00000001FF"],
            NothingToProgram
        },
        {
            // A byte count of zero places no byte anywhere, so the window check has no address to
            // judge it on and this is still the guard that refuses it.
            "a data record with a byte count of zero, and an end-of-file record",
            [":0000000000", ":00000001FF"],
            NothingToProgram
        },
        {
            "every data record inside the protected calibration range",
            // The parser drops a type-00 record at 0x1D1E0000..0x1D200000, so what reaches the
            // bootloader session is the address record and the end-of-file record. Dropped, not
            // refused: the window check runs on what the protected-range filter leaves (#854).
            [":020000041D1EBF", ":10000000000102030405060708090A0B0C0D0E0F78", ":00000001FF"],
            NothingToProgram
        }
    };

    /// <summary>The message fragment the #838 empty-image guard carries.</summary>
    private const string NothingToProgram = "did not contain any writable records";

    /// <summary>The message fragment the #854 flash-window guard carries.</summary>
    private const string OutsideTheWindow = Pic32FlashWindowTests.RefusalFragment;

    [Theory]
    [MemberData(nameof(ImagesWithNothingToProgram))]
    public async Task UpdateFirmwareAsync_WithAnImageThatProgramsNothing_SendsNoEraseAtAll(
        string shape,
        string[] hexLines,
        string expectedMessageFragment)
    {
        var hidTransport = new FakeHidTransport();

        // Queued so that the old code could run to completion: version, erase ack, program ack,
        // version again for the verify pass. The fix makes all of them unused.
        hidTransport.EnqueueRead(FrameReply([ReadVersionOpcode, 3, 1]));
        hidTransport.EnqueueRead(FrameReply([EraseFlashOpcode]));
        hidTransport.EnqueueRead(FrameReply([ProgramFlashOpcode]));
        hidTransport.EnqueueRead(FrameReply([ReadVersionOpcode, 3, 1]));

        var service = CreateService(hidTransport);
        var device = new FakeStreamingDevice("COM3");
        var hexPath = WriteTempHexFile(hexLines);

        try
        {
            var error = await Assert.ThrowsAsync<InvalidDataException>(
                () => service.UpdateFirmwareAsync(device, hexPath));

            Assert.Contains(expectedMessageFragment, error.Message, StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(hexPath);
        }

        // The ordered evidence, and the assertion that fails against the unchanged code. Before
        // the fix this list read 0x01 version, 0x02 erase, 0x03 program, 0x01 version, 0x05 jump
        // for every shape above except the two that parsed to no records at all — and the flow
        // then reported the update as a success. The 0x02 is the damage: it clears the application
        // flash, and the image had nothing to put back.
        var opcodes = hidTransport.Writes.Select(OpcodeOf).ToArray();
        Assert.True(
            opcodes.Length == 0,
            $"The device saw {opcodes.Length} command(s) for a file that is {shape}: " +
            $"[{string.Join(", ", opcodes.Select(opcode => $"0x{opcode:X2}"))}]. " +
            $"{(opcodes.Contains(EraseFlashOpcode) ? "One of them is the erase." : string.Empty)}");

        // The refusal happens before the flow opens the bootloader at all, so the device never
        // even left the application.
        Assert.Equal(0, hidTransport.ConnectAttempts);
        Assert.Empty(device.SentCommands);
        Assert.Equal(FirmwareUpdateState.Idle, service.CurrentState);
    }

    // ---------------------------------------------------------------------------------------
    // An image that does program something is untouched
    // ---------------------------------------------------------------------------------------

    [Fact]
    public async Task UpdateFirmwareAsync_WithOneDataRecord_StillErasesThenProgramsIt()
    {
        var hidTransport = new FakeHidTransport();
        hidTransport.EnqueueRead(FrameReply([ReadVersionOpcode, 3, 1])); // version
        hidTransport.EnqueueRead(FrameReply([EraseFlashOpcode])); // erase ack
        hidTransport.EnqueueRead(FrameReply([ProgramFlashOpcode])); // program ack, the address record
        hidTransport.EnqueueRead(FrameReply([ProgramFlashOpcode])); // program ack, the data record
        hidTransport.EnqueueRead(FrameReply([ProgramFlashOpcode])); // program ack, the end-of-file record
        hidTransport.EnqueueRead(CrcReply(Enumerable.Range(0, 16).Select(value => (byte)value).ToArray()));

        var service = CreateService(hidTransport);
        var hexPath = WriteTempHexFile([
            ":020000041D00DD",
            ":10000000000102030405060708090A0B0C0D0E0F78",
            ":00000001FF"
        ]);

        try
        {
            await service.UpdateFirmwareAsync(new FakeStreamingDevice("COM3"), hexPath);
        }
        finally
        {
            File.Delete(hexPath);
        }

        Assert.Equal(FirmwareUpdateState.Complete, service.CurrentState);

        // One data record of 16 bytes is enough to program, so the erase still goes out and all
        // three records still follow it. This is the row of the table that must not change.
        Assert.Equal<byte[]>(
            [
                ReadVersionOpcode,
                EraseFlashOpcode,
                ProgramFlashOpcode,
                ProgramFlashOpcode,
                ProgramFlashOpcode,
                ReadCrcOpcode,
                JumpToApplicationOpcode
            ],
            hidTransport.Writes.Select(OpcodeOf).ToArray());
    }

    [Fact]
    public async Task UpdateFirmwareAsync_WithOneDataRecordOfOneByte_StillProgramsIt()
    {
        // The smallest image that programs anything at all. One data byte has to be enough,
        // because the guard asks whether there is a byte to program, not how many.
        var hidTransport = new FakeHidTransport();
        hidTransport.EnqueueRead(FrameReply([ReadVersionOpcode, 3, 1])); // version
        hidTransport.EnqueueRead(FrameReply([EraseFlashOpcode])); // erase ack
        hidTransport.EnqueueRead(FrameReply([ProgramFlashOpcode])); // program ack, the address record
        hidTransport.EnqueueRead(FrameReply([ProgramFlashOpcode])); // program ack, the data record
        hidTransport.EnqueueRead(FrameReply([ProgramFlashOpcode])); // program ack, the end-of-file record
        hidTransport.EnqueueRead(CrcReply([0x7F]));

        var service = CreateService(hidTransport);
        var hexPath = WriteTempHexFile([":020000041D00DD", ":010000007F80", ":00000001FF"]);

        try
        {
            await service.UpdateFirmwareAsync(new FakeStreamingDevice("COM3"), hexPath);
        }
        finally
        {
            File.Delete(hexPath);
        }

        Assert.Equal(FirmwareUpdateState.Complete, service.CurrentState);
        Assert.Contains(EraseFlashOpcode, hidTransport.Writes.Select(OpcodeOf));
    }

    // ---------------------------------------------------------------------------------------
    // Images that were cut short (#1254)
    // ---------------------------------------------------------------------------------------

    private const string NotComplete = "Firmware HEX file is incomplete";

    /// <summary>
    /// A complete image shaped like a release: data under two extended-linear-address records,
    /// closed by the one end-of-file record.
    /// </summary>
    private static readonly string[] CompleteImage =
    [
        ":020000041D00DD",
        ":10000000000102030405060708090A0B0C0D0E0F78",
        ":10001000000102030405060708090A0B0C0D0E0F68",
        ":020000041D01DC",
        ":10000000000102030405060708090A0B0C0D0E0F78",
        ":010010007F70",
        ":00000001FF"
    ];

    public static TheoryData<int> LineCountsOfACutImage =>
        new(Enumerable.Range(0, CompleteImage.Length));

    [Theory]
    [MemberData(nameof(LineCountsOfACutImage))]
    public async Task UpdateFirmwareAsync_WithAnImageCutAtALineEnd_SendsNothingToTheDevice(int linesKept)
    {
        // Every line that is left is a valid record, so nothing in the records themselves shows
        // that the rest is missing, and the CRC pass after the flash would agree with the cut file.
        var hidTransport = new FakeHidTransport();
        var service = CreateService(hidTransport);
        var device = new FakeStreamingDevice("COM3");
        var hexPath = WriteTempHexFile(CompleteImage[..linesKept]);

        try
        {
            var error = await Assert.ThrowsAsync<InvalidDataException>(
                () => service.UpdateFirmwareAsync(device, hexPath));

            // With no data record left there is nothing to write, which is refused first.
            Assert.Contains(
                linesKept < 2 ? NothingToProgram : NotComplete, error.Message, StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(hexPath);
        }

        Assert.Empty(hidTransport.Writes);
        Assert.Equal(0, hidTransport.ConnectAttempts);
        Assert.Empty(device.SentCommands);
        Assert.Equal(FirmwareUpdateState.Idle, service.CurrentState);
    }

    [Fact]
    public void PrepareHexImage_WithAnImageCutAtAnyCharacter_RefusesIt()
    {
        var session = CreateSession();
        var image = string.Join("\n", CompleteImage);

        for (var length = 0; length < image.Length; length++)
        {
            var lines = image[..length].Split('\n');
            var error = Record.Exception(() => session.PrepareHexImage(lines));
            Assert.True(
                error is InvalidDataException,
                $"The image cut to {length} of {image.Length} characters gave {error?.GetType().Name ?? "no error"}.");
        }
    }

    [Theory]
    [InlineData(":020000041D02DB", ":010000007F80", ":00000001FF")]
    [InlineData(":020000041D02DB", ":010000007F80")]
    // The parser drops a record in the protected range, so only the file itself shows this one.
    [InlineData(":020000041D1EBF", ":010000007F80")]
    public void PrepareHexImage_WithRecordsAfterTheEndOfFileRecord_RefusesTheImage(params string[] linesAfter)
    {
        var error = Assert.Throws<InvalidDataException>(
            () => CreateSession().PrepareHexImage([.. CompleteImage, .. linesAfter]));

        Assert.Contains("after its end-of-file record", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(":0100000100FE")] // one data byte
    [InlineData(":00000101FE")] // an address
    [InlineData(":0100000100FE", ":00000001FF")] // and the real record after it
    public void PrepareHexImage_WithAnEndOfFileRecordThatIsNotTheClosingOne_RefusesTheImage(params string[] lastLines)
    {
        var error = Assert.Throws<InvalidDataException>(
            () => CreateSession().PrepareHexImage([.. CompleteImage[..^1], .. lastLines]));

        Assert.Contains(NotComplete, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void PrepareHexImage_WithALowerCaseEndOfFileRecord_AcceptsIt()
    {
        var (hexRecords, _, _) = CreateSession().PrepareHexImage([.. CompleteImage[..^1], ":00000001ff"]);

        Assert.Equal(CompleteImage.Length, hexRecords.Count);
    }

    [Theory]
    [InlineData]
    [InlineData("", "   ", "")]
    public void PrepareHexImage_WithACompleteImage_AcceptsIt(params string[] blankLinesAfter)
    {
        var (hexRecords, _, _) = CreateSession().PrepareHexImage([.. CompleteImage, .. blankLinesAfter]);

        Assert.Equal(CompleteImage.Length, hexRecords.Count);
    }

    // ---------------------------------------------------------------------------------------
    // The count itself
    // ---------------------------------------------------------------------------------------

    public static TheoryData<byte[][], long> DataByteCounts => new()
    {
        // Nothing to count.
        { [], 0 },
        // An end-of-file record: 5 bytes of record, no data byte.
        { [[0x00, 0x00, 0x00, 0x01, 0xFF]], 0 },
        // An extended-linear-address record: 7 bytes of record, no data byte.
        { [[0x02, 0x00, 0x00, 0x04, 0x1D, 0x00, 0xDD]], 0 },
        // A data record with a byte count of zero.
        { [[0x00, 0x00, 0x00, 0x00, 0x00]], 0 },
        // A data record of two bytes, with the address record and the end-of-file record it
        // normally travels with. Only the two data bytes count.
        {
            [
                [0x02, 0x00, 0x00, 0x04, 0x1D, 0x00, 0xDD],
                [0x02, 0x00, 0x00, 0x00, 0xAA, 0xBB, 0x99],
                [0x00, 0x00, 0x00, 0x01, 0xFF]
            ],
            2
        },
        // A record whose byte count disagrees with the data it carries is not counted. The parser
        // rejects such a record before this point, so the count only has to refuse to guess.
        { [[0x08, 0x00, 0x00, 0x00, 0xAA, 0xBB, 0x99]], 0 }
    };

    [Theory]
    [MemberData(nameof(DataByteCounts))]
    public void CountProgrammableDataBytes_CountsDataBytesAndNotRecordBytes(byte[][] records, long expected)
    {
        Assert.Equal(expected, Pic32BootloaderImageContent.CountProgrammableDataBytes(records));
    }

    [Fact]
    public void CountProgrammableDataBytes_WithARecordTooShortToClassify_CountsItAsProgrammable()
    {
        // A record this short cannot come from IntelHexParser, which refuses any line below 11
        // characters. The count treats it as programmable on purpose: the guard refuses only an
        // image it can show is empty, and guessing the other way would refuse a valid image.
        Assert.Equal(1, Pic32BootloaderImageContent.CountProgrammableDataBytes([[0x10]]));
    }

    // ---------------------------------------------------------------------------------------
    // Fixtures and helpers
    // ---------------------------------------------------------------------------------------

    /// <summary>Strips the framing and the escapes and returns the opcode the frame carries.</summary>
    private static byte OpcodeOf(byte[] frame) => frame[1] == DleEscape ? frame[2] : frame[1];

    private static byte[] CrcReply(byte[] data)
    {
        var flashCrc = new Crc16(data).Crc;
        byte[] content = [ReadCrcOpcode, (byte)flashCrc, (byte)(flashCrc >> 8)];
        return FrameReply(content);
    }

    private static byte[] FrameReply(byte[] content)
    {
        var frameCrc = new Crc16(content).Crc;
        byte[] body = [.. content, (byte)frameCrc, (byte)(frameCrc >> 8)];
        var frame = new List<byte> { 0x01 };
        foreach (var value in body)
        {
            if (value is 0x01 or 0x04 or 0x10)
            {
                frame.Add(DleEscape);
            }

            frame.Add(value);
        }

        frame.Add(0x04);
        return frame.ToArray();
    }

    private static Pic32BootloaderSession CreateSession()
    {
        return new Pic32BootloaderSession(
            new FirmwareUpdateContext(new object(), NullLogger.Instance, FastOptions()),
            new FakeHidTransport(),
            new Pic32BootloaderProtocol(),
            new FakeHidDeviceEnumerator([]),
            new FakeUsbLocationProvider(new Dictionary<string, string>()));
    }

    private static FirmwareUpdateService CreateService(FakeHidTransport hidTransport)
    {
        return new FirmwareUpdateService(
            hidTransport,
            new FakeFirmwareDownloadService(),
            new FakeExternalProcessRunner(),
            NullLogger<FirmwareUpdateService>.Instance,
            new Pic32BootloaderProtocol(),
            new FakeHidDeviceEnumerator([
                Array.Empty<HidDeviceInfo>(),
                [new HidDeviceInfo(0x04D8, 0x003C, "path-1", "SN-1", "DAQiFi Bootloader")]
            ]),
            FastOptions());
    }

    private static string WriteTempHexFile(string[] lines)
    {
        var path = Path.GetTempFileName();
        File.WriteAllLines(path, lines);
        return path;
    }

    private static FirmwareUpdateServiceOptions FastOptions() => new()
    {
        PollInterval = TimeSpan.FromMilliseconds(5),
        PreparingDeviceTimeout = TimeSpan.FromSeconds(5),
        WaitingForBootloaderTimeout = TimeSpan.FromSeconds(5),
        ConnectingTimeout = TimeSpan.FromSeconds(5),
        ErasingFlashTimeout = TimeSpan.FromSeconds(5),
        ProgrammingTimeout = TimeSpan.FromSeconds(10),
        VerifyingTimeout = TimeSpan.FromSeconds(5),
        JumpingToApplicationTimeout = TimeSpan.FromSeconds(5),
        BootloaderResponseTimeout = TimeSpan.FromMilliseconds(250),
        PostForceBootDelay = TimeSpan.FromMilliseconds(5),
        PostWifiFirmwareModeDelay = TimeSpan.FromMilliseconds(5),
        PostWifiReconnectDelay = TimeSpan.FromMilliseconds(5),
        HidConnectRetryDelay = TimeSpan.FromMilliseconds(5),
        FlashWriteRetryDelay = TimeSpan.FromMilliseconds(5),
        PostWifiDisconnectPortReleaseDelay = TimeSpan.Zero,
        WifiBootPromptResponseDelay = TimeSpan.Zero,
        WifiFlashRetryDelay = TimeSpan.FromMilliseconds(5),
        PostReconnectStaleHandleDelay = TimeSpan.Zero
    };
}
