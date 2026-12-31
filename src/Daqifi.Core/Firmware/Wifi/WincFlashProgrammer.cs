namespace Daqifi.Core.Firmware.Wifi;

/// <summary>
/// Erases and programs the WINC1500's SPI flash, one 4 KB sector or one 256-byte page at a time.
/// </summary>
/// <remarks>
/// The register sequences are those of the host driver's <c>spi_flash.c</c>, which the board's own firmware
/// contains. Nothing here says that a write worked: the module has no such answer, so the caller reads the
/// flash back.
/// </remarks>
internal sealed class WincFlashProgrammer
{
    internal const int SectorSize = 4096;
    internal const int PageSize = 256;

    // SPI NOR flash commands (MX25L-compatible).
    internal const byte FlashCommandPageProgram = 0x02;
    internal const byte FlashCommandWriteDisable = 0x04;
    internal const byte FlashCommandReadStatus = 0x05;
    internal const byte FlashCommandWriteEnable = 0x06;
    internal const byte FlashCommandSectorErase = 0x20;
    internal const byte FlashCommandLeavePowerDown = 0xAB;

    /// <summary>Pins 15 to 18 of the module, which connect it to its flash.</summary>
    internal const uint PinMuxRegister = 0x1410;
    internal const uint FlashPinMask = 0x7777u << 12;
    internal const uint FlashPinsConnected = 0x1111u << 12;

    /// <summary>Bit 0 stops the module's processor.</summary>
    internal const uint ProcessorHaltRegister = 0x1118;

    /// <summary>Bit 10 low keeps the processor in reset.</summary>
    internal const uint GlobalResetRegister = 0x1400;
    internal const uint ProcessorResetBit = 1u << 10;

    private const uint StatusBusy = 0x01;

    private readonly WincSerialBridgeClient _bridge;
    private readonly WincFlashReader _reader;
    private readonly int _busyPollLimit;

    /// <param name="bridge">The bridge to the module.</param>
    /// <param name="reader">The reader on the same bridge.</param>
    /// <param name="busyPollLimit">
    /// How often the flash may say that it is busy. An erase takes up to about 0.4 s and one question takes
    /// eight exchanges over USB, so the limit is many times what a working flash needs.
    /// </param>
    internal WincFlashProgrammer(WincSerialBridgeClient bridge, WincFlashReader reader, int busyPollLimit = 5000)
    {
        _bridge = bridge;
        _reader = reader;
        _busyPollLimit = busyPollLimit;
    }

    /// <summary>
    /// Stops the module's processor, so that its firmware does not use the flash at the same time, and
    /// connects and wakes the flash. An erase from before a lost link can still run; this waits for it.
    /// </summary>
    internal void Prepare()
    {
        _bridge.WriteRegister(ProcessorHaltRegister, _bridge.ReadRegister(ProcessorHaltRegister) | 1);
        var reset = _bridge.ReadRegister(GlobalResetRegister);
        if ((reset & ProcessorResetBit) != 0)
        {
            _bridge.WriteRegister(GlobalResetRegister, reset & ~ProcessorResetBit);
        }

        var pins = _bridge.ReadRegister(PinMuxRegister);
        _bridge.WriteRegister(PinMuxRegister, (pins & ~FlashPinMask) | FlashPinsConnected);
        SendFlashCommand(FlashCommandLeavePowerDown);
        WaitWhileBusy("wait for the flash");
    }

    /// <summary>Erases the sector at <paramref name="address"/>: every byte becomes 0xFF.</summary>
    internal void EraseSector(int address)
    {
        if (address < 0 || address % SectorSize != 0)
        {
            throw new ArgumentOutOfRangeException(nameof(address), address, "Not the start of a sector.");
        }

        SendFlashCommand(FlashCommandWriteEnable);
        SendFlashCommand(FlashCommandSectorErase, address, dmaAddress: 0, dataLength: 0);
        WaitWhileBusy($"erase the sector at 0x{address:X6}");
    }

    /// <summary>
    /// Programs the pages of an erased sector, the first page last: it holds the mark that the module looks
    /// for when it starts. A page that stays erased is left out.
    /// </summary>
    internal void ProgramSector(int address, ReadOnlySpan<byte> data)
    {
        if (address < 0 || address % SectorSize != 0 || data.Length != SectorSize)
        {
            throw new ArgumentOutOfRangeException(nameof(address), address, "Not a whole sector.");
        }

        for (var offset = SectorSize - PageSize; offset >= 0; offset -= PageSize)
        {
            var page = data.Slice(offset, PageSize);
            if (page.IndexOfAnyExcept((byte)0xFF) < 0)
            {
                continue;
            }

            SendFlashCommand(FlashCommandWriteEnable);
            _bridge.WriteBlock(WincFlashReader.HostShareMemoryBase, page.ToArray());
            SendFlashCommand(
                FlashCommandPageProgram, address + offset, WincFlashReader.HostShareMemoryBase, PageSize);
            WaitWhileBusy($"program the page at 0x{address + offset:X6}");
            Finish();
        }
    }

    /// <summary>Takes back the permission to write, so that a stray command later changes nothing.</summary>
    internal void Finish() => SendFlashCommand(FlashCommandWriteDisable);

    private void SendFlashCommand(byte command)
    {
        _bridge.WriteRegister(WincFlashReader.RegDataCount, 0);
        _bridge.WriteRegister(WincFlashReader.RegBuffer1, command);
        _bridge.WriteRegister(WincFlashReader.RegBufferDirection, 0x01);
        _bridge.WriteRegister(WincFlashReader.RegDmaAddress, 0);
        _bridge.WriteRegister(WincFlashReader.RegCommandCount, 1 | WincFlashReader.CommandStartBit);
        _reader.WaitForTransferDone($"send flash command 0x{command:X2}");
    }

    private void SendFlashCommand(byte command, int address, uint dmaAddress, int dataLength)
    {
        var word = command
            | (((uint)address >> 16) & 0xFF) << 8
            | (((uint)address >> 8) & 0xFF) << 16
            | ((uint)address & 0xFF) << 24;

        _bridge.WriteRegister(WincFlashReader.RegDataCount, 0);
        _bridge.WriteRegister(WincFlashReader.RegBuffer1, word);
        _bridge.WriteRegister(WincFlashReader.RegBufferDirection, 0x0F);
        _bridge.WriteRegister(WincFlashReader.RegDmaAddress, dmaAddress);
        _bridge.WriteRegister(
            WincFlashReader.RegCommandCount, 4 | WincFlashReader.CommandStartBit | (uint)dataLength << 8);
        _reader.WaitForTransferDone($"send flash command 0x{command:X2} for 0x{address:X6}");
    }

    private void WaitWhileBusy(string operation)
    {
        for (var attempt = 0; attempt < _busyPollLimit; attempt++)
        {
            if ((ReadStatus() & StatusBusy) == 0)
            {
                return;
            }
        }

        throw new TimeoutException($"The flash of the WiFi module stayed busy while Core tried to {operation}.");
    }

    private uint ReadStatus()
    {
        _bridge.WriteRegister(WincFlashReader.RegDataCount, 4);
        _bridge.WriteRegister(WincFlashReader.RegBuffer1, FlashCommandReadStatus);
        _bridge.WriteRegister(WincFlashReader.RegBufferDirection, 0x01);
        _bridge.WriteRegister(WincFlashReader.RegDmaAddress, WincFlashReader.DummyRegister);
        _bridge.WriteRegister(WincFlashReader.RegCommandCount, 1 | WincFlashReader.CommandStartBit);
        _reader.WaitForTransferDone("read the flash status");
        return _bridge.ReadRegister(WincFlashReader.DummyRegister) & 0xFF;
    }
}
