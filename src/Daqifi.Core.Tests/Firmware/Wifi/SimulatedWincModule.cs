using System.Buffers.Binary;
using Daqifi.Core.Firmware.Wifi;

namespace Daqifi.Core.Tests.Firmware.Wifi;

/// <summary>
/// A WiFi module behind the board's bridge, with a flash that behaves like the real part. It outlives the
/// port: each <see cref="OpenPort"/> is a new connection to the same module.
/// </summary>
/// <remarks>
/// It follows the rules of the MX25L data sheet and the register use of the host driver's spi_flash.c, and
/// it is strict where a real part is silent. Programming only clears bits. Erase and program need a write
/// enable each time, and are ignored without one or while the flash is busy. Nothing reaches the flash while
/// it is in power-down or its pins are not connected. What a real part would accept and do wrong, such as a
/// page program across a page border, is recorded in <see cref="Violations"/>.
/// </remarks>
internal sealed class SimulatedWincModule
{
    private const uint SharedMemory = 0xD0000;
    private readonly byte[] _memory = new byte[64 * 1024];
    private readonly Dictionary<uint, uint> _registers = new()
    {
        [0x1000] = 0x001003A0,
        [0x1118] = 0,
        [0x1400] = 0xFFFFFFFF,
        [0x1410] = 0x00010000,
    };

    private bool _writeEnabled;
    private bool _poweredDown = true;
    private int _busyFor;
    private int _untilCut = int.MaxValue;
    private bool _cut;

    internal byte[] Flash { get; } = Enumerable.Repeat((byte)0xFF, 0x80000).ToArray();

    internal uint ChipId { set => _registers[0x1000] = value; }

    internal uint FlashId { get; set; } = 0xC21320C2;

    internal List<string> Violations { get; } = [];

    /// <summary>Sectors erased, in order.</summary>
    internal List<int> Erased { get; } = [];

    internal int PagesProgrammed { get; private set; }

    internal int PortsOpened { get; private set; }

    /// <summary>Flash changes (erases and page programs) until the cable is pulled.</summary>
    internal int CutAfterFlashChanges { set => _untilCut = value; }

    /// <summary>When true, the next opening after a cut finds the bridge again.</summary>
    internal bool ComesBackAfterCut { get; set; }

    /// <summary>Changes the data of a page on its way into the flash: gets the address, returns a mask.</summary>
    internal Func<int, byte>? BitsLostWhenProgramming { get; set; }

    /// <summary>When true, erases and programs are accepted and do nothing, like a protected part.</summary>
    internal bool IsProtected { get; set; }

    /// <summary>How many of the next erases the flash accepts and does not do.</summary>
    internal int IgnoredErases { get; set; }

    internal Action? OnErase { get; set; }

    /// <summary>How many of the next questions the bridge does not answer, because it is not up yet.</summary>
    internal int UnansweredHandshakes { get; set; }

    /// <summary>When true, the cable is pulled while the host changes the baud rate.</summary>
    internal bool CutWhenTheBaudRateChanges { get; set; }

    internal IWincSerialPort OpenPort()
    {
        PortsOpened++;
        if (_cut && ComesBackAfterCut)
        {
            _cut = false;
            _untilCut = int.MaxValue;
        }

        return new Port(this);
    }

    private uint ReadRegister(uint address)
    {
        if (address is >= SharedMemory and < SharedMemory + 0x10000)
        {
            return BinaryPrimitives.ReadUInt32LittleEndian(_memory.AsSpan((int)(address - SharedMemory)));
        }

        return _registers.GetValueOrDefault(address);
    }

    private void WriteRegister(uint address, uint value)
    {
        _registers[address] = value;
        if (address == 0x10204 && (value & 0x80) != 0)
        {
            RunFlashCommand(value);
        }
    }

    private void RunFlashCommand(uint start)
    {
        _registers[0x10218] = 1;
        var word = _registers.GetValueOrDefault(0x1020Cu);
        var command = (byte)word;
        var address = (int)((word >> 8 & 0xFF) << 16 | (word >> 16 & 0xFF) << 8 | word >> 24);
        var commandLength = (int)(start & 0x7F);
        var results = (int)_registers.GetValueOrDefault(0x10208u);
        var dma = _registers.GetValueOrDefault(0x1021Cu);
        var data = (int)(start >> 8 & 0xFFFFF);

        if ((_registers[0x1410] & 0x7777u << 12) != 0x1111u << 12 && command is not (0x9F or 0x0B))
        {
            Violations.Add($"Command 0x{command:X2} while the flash was not connected.");
            return;
        }

        if (command == 0xAB)
        {
            _poweredDown = false;
            return;
        }

        if (_poweredDown && command is 0x02 or 0x06 or 0x20)
        {
            Violations.Add($"Command 0x{command:X2} while the flash was in power-down.");
            return;
        }

        if (_busyFor > 0 && command != 0x05)
        {
            Violations.Add($"Command 0x{command:X2} while the flash was busy.");
            return;
        }

        switch (command)
        {
            case 0x05:
                var status = (_busyFor > 0 ? 1u : 0u) | (_writeEnabled ? 2u : 0u);
                _busyFor = Math.Max(0, _busyFor - 1);
                Expect(commandLength == 1 && results == 4 && dma == 0x1084, "status");
                _registers[0x1084] = 0xFFFFFF00 | status;
                break;
            case 0x06:
                Expect(commandLength == 1, "write enable");
                _writeEnabled = true;
                break;
            case 0x04:
                _writeEnabled = false;
                break;
            case 0x9F:
                _registers[0x1084] = FlashId;
                break;
            case 0x0B:
                Expect(commandLength == 5, "fast read");
                for (var i = 0; i < results; i++)
                {
                    _memory[dma - SharedMemory + i] = Flash[(address + i) % Flash.Length];
                }

                break;
            case 0x20:
                Expect(commandLength == 4 && data == 0, "sector erase");
                if (TakeWriteEnable("erase"))
                {
                    var sector = address & ~0xFFF;
                    Erased.Add(sector);
                    if (IgnoredErases > 0)
                    {
                        IgnoredErases--;
                    }
                    else if (!IsProtected)
                    {
                        Flash.AsSpan(sector, 4096).Fill(0xFF);
                    }

                    _busyFor = 3;
                    OnErase?.Invoke();
                    CountDownToCut();
                }

                break;
            case 0x02:
                Expect(commandLength == 4 && data is > 0 and <= 256, "page program");
                Expect((address & 0xFF) + data <= 256, "page program inside one page");
                if (TakeWriteEnable("program"))
                {
                    var lost = BitsLostWhenProgramming?.Invoke(address) ?? 0;
                    for (var i = 0; i < data; i++)
                    {
                        var value = _memory[dma - SharedMemory + i];
                        var at = address + i;
                        if (!IsProtected && (Flash[at] & value) != value)
                        {
                            Violations.Add($"Programmed 0x{at:X6} without an erase.");
                        }

                        if (!IsProtected)
                        {
                            Flash[at] &= (byte)(i == 0 ? value & ~lost : value);
                        }
                    }

                    PagesProgrammed++;
                    _busyFor = 1;
                    CountDownToCut();
                }

                break;
            default:
                Violations.Add($"Unknown flash command 0x{command:X2}.");
                break;
        }
    }

    private void Expect(bool condition, string what)
    {
        if (!condition)
        {
            Violations.Add($"Wrong parameters: {what}.");
        }
    }

    private bool TakeWriteEnable(string what)
    {
        if ((_registers[0x1118] & 1) == 0 || (_registers[0x1400] & 1 << 10) != 0)
        {
            Violations.Add($"Tried to {what} while the module's processor ran.");
        }

        if (!_writeEnabled)
        {
            Violations.Add($"Tried to {what} without a write enable.");
            return false;
        }

        _writeEnabled = false;
        return true;
    }

    private void CountDownToCut()
    {
        if (--_untilCut <= 0)
        {
            _cut = true;
        }
    }

    /// <summary>The board's bridge: the firmware's state machine, a byte at a time.</summary>
    private sealed class Port(SimulatedWincModule module) : IWincSerialPort
    {
        private readonly Queue<byte> _toHost = new();
        private readonly List<byte> _frame = [];
        private int _payload;
        private uint _payloadAddress;
        private bool _inHeader;

        public bool IsOpen { get; private set; }

        public int BaudRate
        {
            get;
            set
            {
                module._cut |= module.CutWhenTheBaudRateChanges;
                ThrowIfCut();
                field = value;
            }
        } = 115200;

        public void Open()
        {
            ThrowIfCut();
            IsOpen = true;
        }

        public void Close() => IsOpen = false;

        public void Dispose() => IsOpen = false;

        public void DiscardInBuffer() => _toHost.Clear();

        public void Write(byte[] buffer, int offset, int count)
        {
            ThrowIfCut();
            foreach (var value in buffer.AsSpan(offset, count))
            {
                Feed(value);
            }
        }

        public void ReadExactly(byte[] buffer, int offset, int count, TimeSpan timeout)
        {
            ThrowIfCut();
            if (_toHost.Count < count)
            {
                throw new TimeoutException($"{_toHost.Count} of {count} bytes came.");
            }

            for (var i = 0; i < count; i++)
            {
                buffer[offset + i] = _toHost.Dequeue();
            }
        }

        private void ThrowIfCut()
        {
            if (module._cut)
            {
                throw new IOException("The device is not connected.");
            }
        }

        private void Feed(byte value)
        {
            if (_payload > 0)
            {
                module._memory[_payloadAddress++ - SharedMemory] = value;
                if (--_payload == 0)
                {
                    _toHost.Enqueue(0xAC);
                }
            }
            else if (_inHeader)
            {
                _frame.Add(value);
                if (_frame.Count == 12)
                {
                    _inHeader = false;
                    Run([.. _frame]);
                    _frame.Clear();
                }
            }
            else if (value == 0x12 && module.UnansweredHandshakes > 0)
            {
                module.UnansweredHandshakes--;
            }
            else if (value == 0x12)
            {
                _toHost.Enqueue(0x5B);
            }
            else if (value == 0xA5)
            {
                _inHeader = true;
            }
        }

        private void Run(byte[] header)
        {
            if (header.Aggregate(0, (sum, value) => sum ^ value) != 0)
            {
                _toHost.Enqueue(0x5A);
                return;
            }

            _toHost.Enqueue(0xAC);
            var size = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(2));
            var address = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(4));
            var argument = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(8));
            switch (header[0])
            {
                case 0:
                    var reply = new byte[4];
                    BinaryPrimitives.WriteUInt32BigEndian(reply, module.ReadRegister(address));
                    Array.ForEach(reply, _toHost.Enqueue);
                    break;
                case 1:
                    module.WriteRegister(address, argument);
                    break;
                case 2:
                    for (var i = 0; i < size; i++)
                    {
                        _toHost.Enqueue(module._memory[address - SharedMemory + i]);
                    }

                    break;
                case 3:
                    _payload = size;
                    _payloadAddress = address;
                    break;
            }
        }
    }
}
