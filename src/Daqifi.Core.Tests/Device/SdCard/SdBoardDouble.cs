using Daqifi.Core.Communication;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Communication.Transport;
using Daqifi.Core.Device;
using Google.Protobuf;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Daqifi.Core.Tests.Device.SdCard;

/// <summary>
/// A board, as its SD state looks from the other end of the link, by the rules of firmware 3.9.1:
/// with <c>SD:ENAble</c> at 1, each start that is not a WiFi one empties the file <c>SD:FILE</c>
/// names and writes to it, and while a file is being sent <c>SD:ENAble 0</c> and a start are refused.
/// With interface 0, a start goes to the link it came from. From 3.10.0, one that goes to WiFi is
/// refused with <c>-221</c> while <c>SD:ENAble</c> is 1. While it streams, it refuses the analog
/// inputs, and from 3.9.0 the format, the interface and the digital port. While it writes a log, it
/// refuses <c>SD:ENAble 0</c> and a start too.
/// </summary>
internal sealed class SdBoardDouble : Stream, IStreamTransport
{
    /// <summary>What the last recording on the card holds.</summary>
    public const string Recording = "the last recording";

    /// <summary>What it holds once a stream start has written over it.</summary>
    public const string NewLog = "(written by a stream start)";

    /// <summary>How long a test waits for something that has to happen.</summary>
    public static readonly TimeSpan Bound = TimeSpan.FromSeconds(20);

    private readonly object _gate = new();
    private readonly List<string> _commands = [];
    private readonly Queue<byte> _toHost = new();
    private readonly Queue<string> _errors = new();
    private readonly List<string> _commandsInsideAFile = [];
    private readonly Queue<(long DueAt, byte[] Bytes)> _held = new();
    private readonly Dictionary<string, Queue<int>> _answerDelays = [];
    private string? _heldQuestion;
    private bool _isHolding;
    private bool _sendingFile;

    /// <summary>
    /// How many bytes the host has to read to have all of the file that was sent so far. A reply
    /// that comes later does not count: a slow host can leave one unread while it sends on.
    /// </summary>
    private int _unreadFileBytes;
    private volatile bool _portIsClosed;
    private long _abortedAt = -1000;
    private uint _timestamp;

    public string Card { get; set; } = Recording;
    public bool SdEnabled { get; set; }

    /// <summary>
    /// Whether the board finds its card when it is given a file name. A card with a bad contact is
    /// gone one moment and back the next, so a start can still write to it.
    /// </summary>
    public bool FindsCard { get; set; } = true;
    public bool LanEnabled { get; private set; } = true;
    public bool IsStreaming { get; set; }
    public StreamInterface Interface { get; set; } = StreamInterface.Usb;

    /// <summary>The rate of the stream. A start sets it, also during the stream of another client.</summary>
    public int StreamRateHz { get; set; }

    /// <summary>How many times the board took a start while it streamed. It then runs that stream again.</summary>
    public int TakenOverStreams { get; private set; }

    /// <summary>The analog inputs that a stream has, one bit for each. A second client can set it too.</summary>
    public uint AnalogMask { get; set; }

    /// <summary>Whether a stream has the digital port.</summary>
    public bool DigitalEnabled { get; set; }

    /// <summary>The format of a stream: 0 is protobuf, 1 is JSON, 2 is CSV.</summary>
    public int Format { get; set; }

    /// <summary>How often the board still answers when it is asked whether it is streaming.</summary>
    public int StreamingStateAnswers { get; set; } = int.MaxValue;

    /// <summary>The answers to <c>SYSTem:POWer:STATe?</c>, where null is none. Empty: the board does not know the question.</summary>
    public Queue<string?> PowerStates { get; } = new();

    /// <summary>How often the board was switched on.</summary>
    public int PowerOns { get; private set; }

    /// <summary>Whether the board answers when it is asked which board it is.</summary>
    public bool AnswersIdentification { get; set; } = true;

    /// <summary>Whether the reply is lost when that question comes right behind <c>SYSTem:StreamData?</c>.</summary>
    public bool LosesIdentificationBehindStreamData { get; set; }

    /// <summary>What the board says it is. Before firmware 3.5.0 it had a 0 for the serial number.</summary>
    public string Identification { get; init; } = "DAQiFi,Nq1,00000000000004D2,01-02";

    /// <summary>Such firmware sends a stream over every link and does not know the command to choose one.</summary>
    public bool IsBeforeFirmware320 { get; init; }

    /// <summary>The bytes that the board can hold of a command. Firmware 3.0.0b1 and older has 64.</summary>
    public int InputBufferLength { get; init; } = 512;

    /// <summary>Whether the board repeats each command and sends a prompt, as it does until a connect ends that.</summary>
    public bool Echoes { get; set; }

    /// <summary>What a new connection asks: all that it has to know, in one line.</summary>
    public const string StreamStateQuestion =
        "*IDN?;:SYST:StreamData?;:SYST:STR:INT?;:SYST:STOR:SD:ENA?";

    /// <summary>
    /// How many of the next answers to it have a line of a CSV stream inside, and behind which part. Core
    /// cannot take such a line out, as it can with a frame.
    /// </summary>
    public int CutStreamStates { get; set; }

    public int CutBehindPart { get; set; }

    /// <summary>Bytes that a real board sent around its answer. They go out in place of the answer of this one.</summary>
    public byte[]? RecordedStreamState { get; set; }

    /// <summary>How many answers to it had no line of a stream inside.</summary>
    public int CompleteStreamStates { get; private set; }

    /// <summary>How many frames of an earlier stream the board still has to send ahead of its next answer.</summary>
    public int FramesThatWait { get; set; }

    /// <summary>Whether the board answers when it is asked where its stream goes.</summary>
    public bool AnswersStreamInterface { get; init; } = true;

    /// <summary>Whether the board answers when it is asked for its SD state.</summary>
    public bool AnswersSdState { get; set; } = true;

    /// <summary>Whether the file ends right after the next refusal, ahead of the next command.</summary>
    public bool EndsFileAfterRefusal { get; set; }

    /// <summary>
    /// The firmware the device object believes it has after
    /// <see cref="ConnectInitializedDeviceAsync"/>. From 3.5.0 the board knows <c>SD:ABORt</c>.
    /// </summary>
    public string Firmware { get; init; } = "3.4.4";

    /// <summary>How many <c>SD:ABORt</c> commands have no effect, from the next one on.</summary>
    public int MissedAborts { get; set; }

    /// <summary>How many digital channels the board reports.</summary>
    public uint DigitalPorts { get; init; } = 2;

    /// <summary>
    /// What the board answers to a command, ahead of everything below: <c>null</c> leaves the command
    /// to the rules below, and an empty text is no answer. A refusal goes into the error queue too.
    /// </summary>
    public Func<string, string?>? Answers { get; set; }

    /// <summary>The size a listing gives for <c>log.bin</c>.</summary>
    public int ListedSize { get; init; } = 100;

    /// <summary>
    /// The commands that came while the board was sending a file, or before the host had read all of
    /// it, but for those that ask for its end.
    /// </summary>
    public IReadOnlyList<string> CommandsInsideAFile
    {
        get
        {
            lock (_gate)
            {
                return _commandsInsideAFile.ToList();
            }
        }
    }

    public bool IsSendingFile
    {
        get
        {
            lock (_gate)
            {
                return _sendingFile;
            }
        }
    }

    /// <summary>Has the board send a file that this link did not ask for.</summary>
    public void BeginFile()
    {
        lock (_gate)
        {
            _sendingFile = true;
        }
    }

    /// <summary>Whether the board writes a log, for this link or for another client.</summary>
    private bool WritesALog => IsStreaming && SdEnabled && Interface is StreamInterface.SdCard or StreamInterface.All;

    /// <summary>Whether <paramref name="command"/> is refused because the board streams.</summary>
    private bool IsRefusedDuringTheStream(string command)
    {
        if (!IsStreaming)
        {
            return false;
        }

        if (WritesALog
            && (command == "SYSTem:STORage:SD:ENAble 0"
                || command.StartsWith("SYSTem:StartStreamData", StringComparison.Ordinal)))
        {
            return true;
        }

        return command.StartsWith("ENAble:VOLTage:DC ", StringComparison.Ordinal)
            || (Version.Parse(Firmware) >= new Version(3, 9, 0)
                && (command.StartsWith("SYSTem:STReam:FORmat ", StringComparison.Ordinal)
                    || command.StartsWith("SYSTem:STReam:INTerface ", StringComparison.Ordinal)
                    || command.StartsWith("DIO:PORt:ENAble ", StringComparison.Ordinal)));
    }

    /// <summary>Whether a start would stream over WiFi.</summary>
    private bool StartsOverWifi =>
        Interface == StreamInterface.Wifi || (Interface == StreamInterface.Usb && !IsUsbConnection);

    /// <summary>The errors that nobody has read.</summary>
    public int QueuedErrors
    {
        get
        {
            lock (_gate)
            {
                return _errors.Count;
            }
        }
    }

    /// <summary>How many commands the board has refused because it was sending a file.</summary>
    public int Refusals { get; private set; }

    public int UnreadBytes
    {
        get
        {
            lock (_gate)
            {
                return _toHost.Count;
            }
        }
    }

    public IReadOnlyList<string> Commands
    {
        get
        {
            lock (_gate)
            {
                return _commands.ToList();
            }
        }
    }

    public async Task Received(string command, int times = 1)
    {
        var deadline = Environment.TickCount64 + (long)Bound.TotalMilliseconds;
        while (Commands.Count(sent => sent.StartsWith(command, StringComparison.Ordinal)) < times)
        {
            Assert.True(Environment.TickCount64 < deadline,
                $"The board did not get '{command}' {times} time(s): {string.Join(" | ", Commands)}");
            await Task.Delay(5);
        }
    }

    public void SendFileBytes(int count) => SendFileText(new string('x', count));

    public void SendFileText(string text)
    {
        lock (_gate)
        {
            Send(text);
            _unreadFileBytes = _toHost.Count;
        }
    }

    /// <summary>Sends more of the file, unless the board has stopped sending it.</summary>
    /// <returns>Whether it sent anything.</returns>
    public bool TrySendFileBytes(int count)
    {
        lock (_gate)
        {
            if (_sendingFile)
            {
                SendFileBytes(count);
            }

            return _sendingFile;
        }
    }

    /// <summary>
    /// Sends samples of <paramref name="value"/> on the first analog input. A log file and a live
    /// stream hold the same frames.
    /// </summary>
    public void SendSamples(int value, int count)
    {
        for (var sample = 0; sample < count; sample++)
        {
            var frame = new DaqifiOutMessage { MsgTimeStamp = _timestamp += 500_000 };
            frame.AnalogInData.Add(value);
            Send(frame);
        }
    }

    public void EndFile(bool withMarker = true)
    {
        lock (_gate)
        {
            _sendingFile = false;
            if (withMarker)
            {
                SendFileText("__END_OF_FILE__");
            }
        }
    }

    private void Send(DaqifiOutMessage message)
    {
        using var frame = new MemoryStream();
        message.WriteDelimitedTo(frame);
        Send(frame.ToArray());
    }

    private void Send(string text) => Send(Encoding.ASCII.GetBytes(text));

    private void Send(byte[] bytes) => Send(bytes, delayMs: 0);

    private void Send(byte[] bytes, int delayMs)
    {
        lock (_gate)
        {
            if (_isHolding)
            {
                _held.Enqueue((0, bytes));
                return;
            }

            if (delayMs == 0 && _held.Count == 0)
            {
                Deliver(bytes);
                return;
            }

            _held.Enqueue((Environment.TickCount64 + delayMs, bytes));
            if (_held.Count == 1)
            {
                _ = Task.Run(DeliverHeldAsync);
            }
        }
    }

    private void Deliver(byte[] bytes)
    {
        foreach (var value in bytes)
        {
            _toHost.Enqueue(value);
        }

        Monitor.PulseAll(_gate);
    }

    private async Task DeliverHeldAsync()
    {
        while (true)
        {
            long wait;
            lock (_gate)
            {
                if (!_held.TryPeek(out var next))
                {
                    return;
                }

                wait = next.DueAt - Environment.TickCount64;
                if (wait <= 0)
                {
                    Deliver(next.Bytes);
                    _held.Dequeue();
                    continue;
                }
            }

            await Task.Delay((int)wait);
        }
    }

    /// <summary>
    /// Holds the answers to <paramref name="question"/> back, the first one for the first time and so
    /// on. What the board sends after a late answer waits behind it, as on a real link.
    /// </summary>
    public void DelayAnswers(string question, params int[] delaysMs)
    {
        lock (_gate)
        {
            _answerDelays[question] = new Queue<int>(delaysMs);
        }
    }

    /// <summary>
    /// Holds the next answer to <paramref name="question"/> back, and all that comes behind it, until
    /// <see cref="ReleaseAnswer"/>. For a test that does something during the question: with a fixed delay, a
    /// slow computer uses up the rest of the time that the device has for its answer. Not together with
    /// <see cref="DelayAnswers"/>.
    /// </summary>
    public void HoldAnswer(string question)
    {
        lock (_gate)
        {
            _heldQuestion = question;
        }
    }

    /// <summary>Sends what <see cref="HoldAnswer"/> held back.</summary>
    public void ReleaseAnswer()
    {
        lock (_gate)
        {
            Assert.True(_isHolding, "No answer is held back.");
            _isHolding = false;
            while (_held.TryDequeue(out var next))
            {
                Deliver(next.Bytes);
            }
        }
    }

    private void Answer(string question, string answer)
    {
        if (question == _heldQuestion)
        {
            _heldQuestion = null;
            _isHolding = true;
        }

        var old = FramesThatWait;
        FramesThatWait = 0;
        SendSamples(value: 10, old);
        Send(
            Encoding.ASCII.GetBytes(answer + "\r\n"),
            _answerDelays.TryGetValue(question, out var delays) && delays.TryDequeue(out var delayMs) ? delayMs : 0);
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        var text = Encoding.ASCII.GetString(buffer, offset, count);
        lock (_gate)
        {
            foreach (var command in text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            {
                Echoes &= command != "SYSTem:ECHO -1";
                if (Echoes)
                {
                    Send(command + "\r\n");
                }

                Execute(command);
                _commands.Add(command);
                if (Echoes)
                {
                    Send("DAQIFI> ");
                }
            }
        }
    }

    private void Execute(string command)
    {
        if (Answers?.Invoke(command) is { } answer)
        {
            if (answer.Length > 0)
            {
                Answer(command, answer);
            }

            if (answer.StartsWith("**ERROR", StringComparison.Ordinal))
            {
                _errors.Enqueue("-113,\"Undefined header\"");
            }

            return;
        }

        // The line end and a closing zero must fit too.
        if (command.Length + 3 > InputBufferLength)
        {
            _errors.Enqueue("-363,\"Input buffer overrun\"");
            Send("**ERROR: -363, \"Input buffer overrun\"\r\n");
            return;
        }

        var argument = command.Split(' ').Last();
        if ((_sendingFile || _unreadFileBytes > 0)
            && command is not ("SYSTem:STORage:SD:ENAble 0" or "SYSTem:STORage:SD:ENAble?" or "SYSTem:STORage:SD:ABORt"))
        {
            _commandsInsideAFile.Add(command);
        }

        if (_sendingFile
            && (command == "SYSTem:STORage:SD:ENAble 0"
                || command.StartsWith("SYSTem:StartStreamData", StringComparison.Ordinal)))
        {
            Refusals++;
            _errors.Enqueue("-200,\"Execution error\"");
            if (EndsFileAfterRefusal)
            {
                EndFile();
            }

            return;
        }

        if (IsRefusedDuringTheStream(command))
        {
            _errors.Enqueue("-200,\"Execution error\"");
            return;
        }

        if (command.StartsWith("SYSTem:STORage:SD:ENAble ", StringComparison.Ordinal))
        {
            SdEnabled = argument == "1";
            if (!SdEnabled && Interface is StreamInterface.SdCard or StreamInterface.All)
            {
                Interface = StreamInterface.Usb;
            }
        }
        else if (command.StartsWith("SYSTem:COMMunicate:LAN:ENAbled ", StringComparison.Ordinal))
        {
            LanEnabled = argument == "1";
        }
        else if (IsBeforeFirmware320 && command.StartsWith("SYSTem:STReam:INTerface", StringComparison.Ordinal))
        {
            _errors.Enqueue("-113,\"Undefined header\"");
            Send("**ERROR: -113, \"Undefined header\"\r\n");
        }
        else if (command.StartsWith("SYSTem:STReam:INTerface ", StringComparison.Ordinal))
        {
            Interface = (StreamInterface)int.Parse(argument, System.Globalization.CultureInfo.InvariantCulture);
        }
        else if (command.StartsWith("SYSTem:STReam:FORmat ", StringComparison.Ordinal))
        {
            Format = int.Parse(argument, System.Globalization.CultureInfo.InvariantCulture);
        }
        else if (command.StartsWith("DIO:PORt:ENAble ", StringComparison.Ordinal))
        {
            DigitalEnabled = argument == "1";
        }
        else if (command.StartsWith("ENAble:VOLTage:DC ", StringComparison.Ordinal))
        {
            AnalogMask = uint.Parse(argument, System.Globalization.CultureInfo.InvariantCulture);
        }
        else if (command.StartsWith("SYSTem:STORage:SD:FILE ", StringComparison.Ordinal) && !FindsCard)
        {
            // The name is not taken; the one before it stays.
            _errors.Enqueue("-200,\"Execution error\"");
        }
        else if (command.StartsWith("SYSTem:STORage:SD:GET", StringComparison.Ordinal))
        {
            _sendingFile = true;
        }
        else if (command.StartsWith("SYSTem:StopStreamData", StringComparison.Ordinal))
        {
            IsStreaming = false;
        }
        else if (command.StartsWith("SYSTem:StartStreamData", StringComparison.Ordinal))
        {
            if (SdEnabled && StartsOverWifi && Version.Parse(Firmware) >= new Version(3, 10, 0))
            {
                _errors.Enqueue("-221,\"Settings conflict\"");
                return;
            }

            if (IsStreaming)
            {
                TakenOverStreams++;
            }

            StreamRateHz = int.Parse(argument, System.Globalization.CultureInfo.InvariantCulture);
            IsStreaming = true;
            if (StartsOverWifi)
            {
                Interface = StreamInterface.Wifi;
            }
            else if (SdEnabled)
            {
                Card = NewLog;
            }
        }
        else if (command == "SYSTem:ERRor?")
        {
            Send((_errors.TryDequeue(out var error) ? error : "0,\"No error\"") + "\r\n");
        }
        else if (command.StartsWith("CONFigure:CAPabilities", StringComparison.Ordinal) || command == "SYSTem:STReam:START?")
        {
            Send("**ERROR: -113, \"Undefined header\"\r\n");
        }
        else if (command == "SYSTem:STORage:SD:ABORt")
        {
            if (Firmware == "3.4.4")
            {
                _errors.Enqueue("-113,\"Undefined header\"");
            }
            else if (MissedAborts-- <= 0)
            {
                // No marker, when part of the file is out.
                _sendingFile = false;
            }

            // As on a real board, a question that follows at once gets no answer.
            _abortedAt = Environment.TickCount64;
        }
        else if (command.StartsWith("SYSTem:STORage:SD:LIS", StringComparison.OrdinalIgnoreCase))
        {
            Send($"Daqifi/log.bin {ListedSize}\r\n__END_OF_LIST__ OK\r\n");
        }
        else if (command == "SYSTem:STORage:SD:ENAble?" && AnswersSdState && Environment.TickCount64 - _abortedAt > 200)
        {
            Send(SdEnabled ? "1\r\n" : "0\r\n");
        }
        else if (command == "SYSTem:POWer:STATe 1")
        {
            PowerOns++;
        }
        else if (command == "SYSTem:POWer:STATe?" && PowerStates.Count > 0)
        {
            // The last answer stays.
            if ((PowerStates.Count > 1 ? PowerStates.Dequeue() : PowerStates.Peek()) is { } power)
            {
                Answer(command, power);
            }
        }
        else if (command == "SYSTem:StreamData?" && StreamingStateAnswers-- > 0)
        {
            Answer(command, IsStreaming ? "1" : "0");
        }
        else if (command == "SYSTem:STReam:INTerface?" && AnswersStreamInterface)
        {
            Answer(command, $"{(int)Interface}");
        }
        else if (command == StreamStateQuestion && AnswersIdentification && StreamingStateAnswers-- > 0)
        {
            // Firmware before 3.5.0 has no serial number here, and does not know the last question.
            var sdState = Identification.Contains(",0,") ? "**ERROR: -113, \"Undefined header\"" : SdEnabled ? ";1" : ";0";
            var streamsTo = AnswersStreamInterface ? $";{(int)Interface}" : "**ERROR: -113, \"Undefined header\"\r\n";
            string[] parts = [Identification, IsStreaming ? ";1" : ";0", streamsTo, sdState];
            var isCut = CutStreamStates-- > 0;
            CompleteStreamStates += isCut ? 0 : 1;
            if (RecordedStreamState != null)
            {
                Send(RecordedStreamState);
                return;
            }

            // Over WiFi, a board that streams to it sends frames between the parts of each such answer.
            var framesBetween = !isCut && !IsUsbConnection && IsStreaming && Interface == StreamInterface.Wifi;
            if (!isCut && !framesBetween)
            {
                Answer(command, string.Concat(parts));
                return;
            }

            // This frame has a length of 10, so it starts with a line break.
            var frame = new DaqifiOutMessage { MsgTimeStamp = 3_000_000, AnalogInData = { 1, 1, 1 } };
            if (frame.CalculateSize() != '\n')
            {
                throw new InvalidOperationException("The frame does not start with a line break.");
            }

            for (var part = 0; part < parts.Length; part++)
            {
                Send(parts[part]);
                if (framesBetween)
                {
                    Send(frame);
                }
                else if (part == CutBehindPart)
                {
                    Send("3000000,1\r\n");
                }
            }

            Send("\r\n");
        }
        else if (command == "*IDN?" && AnswersIdentification)
        {
            if (!LosesIdentificationBehindStreamData || _commands.LastOrDefault() != "SYSTem:StreamData?")
            {
                Answer(command, Identification);
            }
        }
        else if (command == "SYSTem:SYSInfoPB?")
        {
            Send(Status());
        }
    }

    // A firmware that Core does not ask for a capability document.
    private DaqifiOutMessage Status() => new()
    {
        DevicePn = "Nq1",
        DeviceSn = 1234,
        DeviceFwRev = "3.4.4",
        AnalogInPortNum = 2,
        DigitalPortNum = DigitalPorts,
    };

    public override bool CanTimeout => true;
    public override int ReadTimeout { get; set; } = 50;

    public override int Read(byte[] buffer, int offset, int count)
    {
        lock (_gate)
        {
            if (_portIsClosed)
            {
                throw new IOException("The port is closed.");
            }

            if (_toHost.Count == 0)
            {
                Monitor.Wait(_gate, ReadTimeout);
            }

            var read = 0;
            while (read < count && _toHost.TryDequeue(out var value))
            {
                buffer[offset + read++] = value;
            }

            _unreadFileBytes = Math.Max(0, _unreadFileBytes - read);

            return read;
        }
    }

    // As .NET's serial stream outside Windows: the token is not looked at during a read, and a
    // read that times out returns nothing.
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => cancellationToken.IsCancellationRequested
            ? Task.FromCanceled<int>(cancellationToken)
            : Task.Run(() => Read(buffer, offset, count), CancellationToken.None);

    /// <summary>A device on this board, connected and initialized. Forgets the commands of that.</summary>
    public async Task<SdBoardDevice> ConnectInitializedDeviceAsync()
    {
        var device = ConnectDevice();
        await device.InitializeAsync().WaitAsync(Bound);
        device.UpdateMetadata(metadata => metadata with { FirmwareVersion = Firmware });
        lock (_gate)
        {
            _commands.Clear();
            _commandsInsideAFile.Clear();
        }

        return device;
    }

    /// <summary>A device on this board, connected but not initialized.</summary>
    public SdBoardDevice ConnectDevice()
    {
        var device = new SdBoardDevice(this);
        device.Connect();
        device.SampleRateHz = 100;
        return device;
    }

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    /// <summary>
    /// Every question whose stream this is gets its answer, so a device waits for it as long as a test may
    /// take. Else a computer that stands still for a second turns the answer into none, and then a stop goes
    /// out. Not for a test that holds such an answer back for good or loses one.
    /// </summary>
    public bool SaysWhoStreams { get; set; }

    /// <summary>Can change during a test, because a log starts over USB only.</summary>
    public bool IsUsbConnection { get; set; } = true;
    public Stream Stream => this;
    public bool IsConnected { get; private set; }
    public string ConnectionInfo => "Board double";
    public event EventHandler<TransportStatusEventArgs>? StatusChanged;

    public Task ConnectAsync(ConnectionRetryOptions? retryOptions = null, CancellationToken cancellationToken = default)
    {
        _portIsClosed = false;
        IsConnected = true;
        StatusChanged?.Invoke(this, new TransportStatusEventArgs(true, ConnectionInfo));
        return Task.CompletedTask;
    }

    /// <summary>How long the port takes to close, after it has failed the reads.</summary>
    public TimeSpan ClosingTakes { get; init; }

    public async Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        _portIsClosed = true;
        await Task.Delay(ClosingTakes, CancellationToken.None);
        Drop();
    }

    public void Drop()
    {
        IsConnected = false;
        StatusChanged?.Invoke(this, new TransportStatusEventArgs(false, ConnectionInfo));
    }
}

/// <summary>A device on an <see cref="SdBoardDouble"/>.</summary>
internal sealed class SdBoardDevice(SdBoardDouble board) : DaqifiStreamingDevice("Board", board)
{
    /// <summary>What a command that is refused does before its caller hears of it.</summary>
    public Action? OnRefusal { get; set; }

    /// <summary>What happens before a send returns to its caller.</summary>
    public Action? BeforeSendReturns { get; set; }

    public override void Send<T>(IOutboundMessage<T> message)
    {
        try
        {
            base.Send(message);
            BeforeSendReturns?.Invoke();
        }
        catch
        {
            OnRefusal?.Invoke();
            throw;
        }
    }

    internal override TimeSpan SdInterfaceSettleDelay => TimeSpan.Zero;

    /// <summary>How long a reply of the board can be on its way.</summary>
    public TimeSpan? RepliesComeWithin { get; set; }

    internal override TimeSpan LatestReply => RepliesComeWithin ?? base.LatestReply;

    internal override TimeSpan StopOwnerQuestionLimit =>
        board.SaysWhoStreams ? SdBoardDouble.Bound : base.StopOwnerQuestionLimit;

    internal override TimeSpan StreamOwnerQuestionLimit =>
        board.SaysWhoStreams ? SdBoardDouble.Bound : base.StreamOwnerQuestionLimit;

    internal override TimeSpan StreamOwnerResponseTimeout =>
        board.SaysWhoStreams ? SdBoardDouble.Bound : base.StreamOwnerResponseTimeout;

    internal override Task<IReadOnlyList<string>> TurnDeviceEchoOffAsync(CancellationToken cancellationToken, Action? beforeEachSend = null)
        => Task.FromResult<IReadOnlyList<string>>(["-1"]);
}
