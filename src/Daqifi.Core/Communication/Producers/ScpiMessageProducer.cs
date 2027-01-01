using System;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using Daqifi.Core.Channel;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Device;
using Daqifi.Core.Device.Diagnostics;
using Daqifi.Core.Device.Network;

namespace Daqifi.Core.Communication.Producers;

/// <summary>
/// Produces SCPI (Standard Commands for Programmable Instruments) messages for DAQiFi devices.
/// </summary>
/// <remarks> 
/// Example usage:
/// <code>
/// // Send a command
/// messageProducer.Send(ScpiMessageProducer.RebootDevice);
///
/// // Send a query
/// messageProducer.Send(ScpiMessageProducer.GetDeviceInfo);
/// </code>
/// A command that takes no arguments is a property holding one shared, immutable message; a command
/// that takes arguments is a method that builds a new message on each call.
/// </remarks>
public static class ScpiMessageProducer
{
    /// <summary>
    /// Maximum length, in characters, of a device friendly name accepted by firmware.
    /// </summary>
    public const int MaximumFriendlyNameLength = 31;

    /// <summary>
    /// Validates a candidate device friendly name against firmware's acceptance rule.
    /// </summary>
    /// <param name="name">The candidate name. <c>null</c> is always invalid.</param>
    /// <remarks>
    /// Mirrors firmware's <c>daqifi_settings_FriendlyNameIsValid</c> exactly: 1-<see cref="MaximumFriendlyNameLength"/>
    /// printable ASCII characters (0x20-0x7E), excluding <c>"</c> and <c>\</c> (which would break the
    /// SCPI string literal and the JSON info-message encoding).
    /// </remarks>
    /// <returns><c>true</c> if <paramref name="name"/> would be accepted by the device; otherwise <c>false</c>.</returns>
    public static bool IsFriendlyNameValid(string? name)
    {
        if (name is null || name.Length is 0 or > MaximumFriendlyNameLength)
        {
            return false;
        }

        foreach (var c in name)
        {
            if (c is < (char)0x20 or > (char)0x7E or '"' or '\\')
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Creates a command message to set the device's friendly name.
    /// </summary>
    /// <param name="name">
    /// 1-<see cref="MaximumFriendlyNameLength"/> printable ASCII characters (0x20-0x7E); cannot contain
    /// <c>"</c> or <c>\</c>. See <see cref="IsFriendlyNameValid"/>. <c>null</c> is always invalid.
    /// </param>
    /// <remarks>
    /// The new name is staged into the device's runtime settings and takes effect immediately, but
    /// is not persisted across reboots until <see cref="SaveDeviceName"/> is also sent.
    /// Command: SYSTem:DEVice:NAME "name"
    /// </remarks>
    /// <exception cref="ArgumentException">Thrown when <paramref name="name"/> fails validation.</exception>
    public static IOutboundMessage<string> SetDeviceName(string? name)
    {
        if (!IsFriendlyNameValid(name))
        {
            throw new ArgumentException(
                $"Device name must be 1-{MaximumFriendlyNameLength} printable ASCII characters and cannot contain '\"' or '\\'.",
                nameof(name));
        }

        return new ScpiMessage($"SYSTem:DEVice:NAME \"{name}\"");
    }

    /// <summary>
    /// Creates a command message to persist the device's friendly name to NVM.
    /// </summary>
    /// <remarks>
    /// Send after <see cref="SetDeviceName"/> so the staged name survives a reboot.
    /// Command: SYSTem:DEVice:NAME:SAVE
    /// </remarks>
    public static IOutboundMessage<string> SaveDeviceName { get; } = new ScpiMessage("SYSTem:DEVice:NAME:SAVE");

    /// <summary>
    /// Creates a command message to reboot the device.
    /// </summary>
    /// <remarks>
    /// This command will cause the device to perform a complete restart.
    /// Command: SYSTem:REboot
    /// </remarks>
    public static IOutboundMessage<string> RebootDevice { get; } = new ScpiMessage("SYSTem:REboot");

    /// <summary>
    /// Creates a command message to start or stop flashing both of the device's LEDs, so the
    /// physical board can be picked out on a bench or a shelf.
    /// </summary>
    /// <param name="enabled"><c>true</c> to start flashing, <c>false</c> to stop.</param>
    /// <remarks>
    /// Requires firmware v3.9.0 or newer (<see cref="Device.DeviceFeature.Identify"/>). The
    /// firmware accepts only <c>0</c> and <c>1</c>, which is all a <see cref="bool"/> can produce.
    /// Command: SYSTem:IDENtify 1 | SYSTem:IDENtify 0
    /// </remarks>
    public static IOutboundMessage<string> SetIdentify(bool enabled)
        => new ScpiMessage($"SYSTem:IDENtify {(enabled ? 1 : 0)}");

    /// <summary>
    /// Creates a query message asking whether the device is currently flashing its LEDs to
    /// identify itself.
    /// </summary>
    /// <remarks>
    /// Requires firmware v3.9.0 or newer (<see cref="Device.DeviceFeature.Identify"/>). The device
    /// answers <c>1</c> while identifying and <c>0</c> otherwise.
    /// Command: SYSTem:IDENtify?
    /// </remarks>
    public static IOutboundMessage<string> GetIdentify { get; } = new ScpiMessage("SYSTem:IDENtify?");

    /// <summary>
    /// Creates a query message to request system information in protocol buffer format.
    /// </summary>
    /// <remarks>
    /// Returns device information including firmware version, serial number, and capabilities.
    /// Command: SYSTem:SYSInfoPB?
    /// </remarks>
    public static IOutboundMessage<string> GetDeviceInfo { get; } = new ScpiMessage("SYSTem:SYSInfoPB?");

    /// <summary>
    /// Creates a query message to pop the next entry from the device's SCPI error queue.
    /// </summary>
    /// <remarks>
    /// Returns the oldest queued error in standard SCPI format (e.g., <c>-200,"Execution error"</c>),
    /// or <c>0,"No error"</c> when the queue is empty. Each call removes one entry.
    /// Command: SYSTem:ERRor?
    /// </remarks>
    public static IOutboundMessage<string> GetSystemError { get; } = new ScpiMessage("SYSTem:ERRor?");

    /// <summary>
    /// Creates a query message to read the schema version of the device's capability document.
    /// </summary>
    /// <remarks>
    /// Returns a single unsigned integer — the capability schema version byte. The firmware bumps
    /// it only on a <i>breaking</i> schema change (field rename/removal, type change, semantics
    /// change, layout reshape); additive fields do not bump it. Issue this before
    /// <see cref="GetCapabilitiesJson"/> and dispatch on the result rather than assuming the
    /// document's shape is stable across firmware versions.
    /// Requires firmware v3.5.0 or newer (<see cref="Device.DeviceFeature.CapabilityDocument"/>).
    /// Command: CONFigure:CAPabilities:APIVersion?
    /// </remarks>
    public static IOutboundMessage<string> GetCapabilitiesApiVersion { get; } =
        new ScpiMessage("CONFigure:CAPabilities:APIVersion?");

    /// <summary>
    /// Creates a query message to read the device's capability document.
    /// </summary>
    /// <remarks>
    /// Returns the device's self-description as a single line of JSON (several kilobytes on a
    /// 16-channel board): identity, a flat <c>channels[]</c> array, and <c>streaming</c>,
    /// <c>storage</c>, <c>power</c>, <c>transports</c> and <c>triggers</c> blocks. Parse it with
    /// <see cref="Device.Capabilities.CapabilityDocumentParser"/>.
    /// Requires firmware v3.5.0 or newer (<see cref="Device.DeviceFeature.CapabilityDocument"/>).
    /// Command: CONFigure:CAPabilities:JSON?
    /// </remarks>
    public static IOutboundMessage<string> GetCapabilitiesJson { get; } =
        new ScpiMessage("CONFigure:CAPabilities:JSON?");

    /// <summary>
    /// Creates a command message to force the device into bootloader mode.
    /// </summary>
    /// <remarks>
    /// Command: SYSTem:FORceBoot
    /// </remarks>
    public static IOutboundMessage<string> ForceBootloader { get; } = new ScpiMessage("SYSTem:FORceBoot");

    /// <summary>
    /// Creates a command message to turn the device on.
    /// </summary>
    /// <remarks>
    /// Command: SYSTem:POWer:STATe 1
    /// </remarks>
    public static IOutboundMessage<string> TurnDeviceOn { get; } = new ScpiMessage("SYSTem:POWer:STATe 1");

    /// <summary>
    /// Creates a query for the power of the device. It answers <c>0</c> in standby, <c>1</c> when it is on,
    /// and <c>2</c> when it is on with the supply for sensors off.
    /// </summary>
    /// <remarks>
    /// Command: SYSTem:POWer:STATe?
    /// </remarks>
    internal static IOutboundMessage<string> GetPowerState { get; } = new ScpiMessage("SYSTem:POWer:STATe?");

    /// <summary>
    /// Creates a command message to disable echo functionality.
    /// </summary>
    /// <remarks>
    /// When echo is disabled, the device will not echo back received commands.
    /// Command: SYSTem:ECHO -1
    /// </remarks>
    public static IOutboundMessage<string> DisableDeviceEcho { get; } = new ScpiMessage("SYSTem:ECHO -1");

    /// <summary>
    /// Creates a command message to enable echo functionality.
    /// </summary>
    /// <remarks>
    /// When echo is enabled, the device will echo back received commands.
    /// Command: SYSTem:ECHO 1
    /// </remarks>
    public static IOutboundMessage<string> EnableDeviceEcho { get; } = new ScpiMessage("SYSTem:ECHO 1");

    /// <summary>
    /// Asks whether the device echoes commands. Command: SYSTem:ECHO? (firmware v3.5.0+). Its
    /// answer is a definite reply, so an exchange that ends with it finishes as soon as it arrives.
    /// </summary>
    internal static IOutboundMessage<string> GetDeviceEcho { get; } = new ScpiMessage("SYSTem:ECHO?");
    
    /// <summary>
    /// Creates a command message to enable SD card logging.
    /// </summary>
    /// <remarks>
    /// Note: LAN must be disabled first to enable SD card logging.
    /// Command: SYSTem:STORage:SD:ENAble 1
    /// </remarks>
    public static IOutboundMessage<string> EnableStorageSd { get; } = new ScpiMessage("SYSTem:STORage:SD:ENAble 1");

    /// <summary>
    /// Creates a command message to disable SD card logging.
    /// </summary>
    /// <remarks>
    /// Command: SYSTem:STORage:SD:ENAble 0
    /// </remarks>
    public static IOutboundMessage<string> DisableStorageSd { get; } = new ScpiMessage("SYSTem:STORage:SD:ENAble 0");

    /// <summary>Asks whether the SD card is enabled: <c>1</c> or <c>0</c>. Firmware 3.5.0 and later.</summary>
    internal static IOutboundMessage<string> GetStorageSdEnabled { get; } = new ScpiMessage("SYSTem:STORage:SD:ENAble?");

    /// <summary>
    /// Stops the file the device is sending (<see cref="DeviceFeature.SdTransferAbort"/>). It
    /// answers nothing, and sends no terminal marker when part of the file is already out.
    /// </summary>
    internal static IOutboundMessage<string> AbortSdTransfer { get; } = new ScpiMessage("SYSTem:STORage:SD:ABORt");

    /// <summary>
    /// Creates a query message to get the list of files on the SD card.
    /// </summary>
    /// <remarks>
    /// Command: SYSTem:STORage:SD:LIST?
    /// </remarks>
    public static IOutboundMessage<string> GetSdFileList { get; } = new ScpiMessage("SYSTem:STORage:SD:LIST?");

    /// <summary>
    /// Creates a query message to retrieve a specific file from the SD card.
    /// </summary>
    /// <param name="fileName">The name of the file to retrieve. Provide the bare name without surrounding quotes; they are added automatically.</param>
    /// <remarks>
    /// Command: SYSTem:STORage:SD:GET "filename.bin"
    /// </remarks>
    /// <exception cref="ArgumentException">
    /// <paramref name="fileName"/> is null, empty, or contains <c>"</c>, <c>;</c>, or a line break.
    /// </exception>
    public static IOutboundMessage<string> GetSdFile(string fileName)
    {
        ValidateSdFileName(fileName);
        return new ScpiMessage($"SYSTem:STORage:SD:GET \"{fileName}\"");
    }

    /// <summary>
    /// Creates a command message to set the logging file name on the SD card.
    /// </summary>
    /// <param name="fileName">The name of the file to log to. Provide the bare name without surrounding quotes; they are added automatically.</param>
    /// <remarks>
    /// The file is created when logging starts. No firmware appends to one that already exists:
    /// before 3.10.0 the start overwrites it, and from 3.10.0 on the start is refused with
    /// <c>-200</c>, unless the name was sent with the overwrite argument: see
    /// <see cref="SetSdLoggingFileName(string, bool)"/>.
    /// Command: SYSTem:STORage:SD:FILE "filename.bin"
    /// Requires firmware v3.5.0 or newer; the command was renamed from
    /// <c>SYSTem:STORage:SD:LOGging</c> and older firmware does not accept it (see daqifi-core#251).
    /// </remarks>
    /// <exception cref="ArgumentException">
    /// <paramref name="fileName"/> is null, empty, or contains <c>"</c>, <c>;</c>, or a line break.
    /// </exception>
    public static IOutboundMessage<string> SetSdLoggingFileName(string fileName)
    {
        ValidateSdFileName(fileName);
        return new ScpiMessage($"SYSTem:STORage:SD:FILE \"{fileName}\"");
    }

    /// <summary>
    /// Creates a command message to set the logging file name on the SD card, and to let the next log
    /// replace a file of that name.
    /// </summary>
    /// <param name="fileName">The name of the file to log to. Provide the bare name without surrounding quotes; they are added automatically.</param>
    /// <param name="overwrite">
    /// Whether the log may replace a file that is already on the card. <c>false</c> sends the same
    /// command as <see cref="SetSdLoggingFileName(string)"/>.
    /// </param>
    /// <remarks>
    /// Command: SYSTem:STORage:SD:FILE "filename.bin",1
    /// Requires firmware v3.10.0 or newer (<see cref="DeviceFeature.SdLogOverwriteProtection"/>). Older
    /// firmware answers the argument with <c>-108</c>, and replaces the file without it. The permission
    /// is for one log.
    /// </remarks>
    /// <exception cref="ArgumentException">
    /// <paramref name="fileName"/> is null, empty, or contains <c>"</c>, <c>;</c>, or a line break.
    /// </exception>
    public static IOutboundMessage<string> SetSdLoggingFileName(string fileName, bool overwrite)
    {
        if (!overwrite)
        {
            return SetSdLoggingFileName(fileName);
        }

        ValidateSdFileName(fileName);
        return new ScpiMessage($"SYSTem:STORage:SD:FILE \"{fileName}\",1");
    }

    /// <summary>
    /// Creates a command message to delete a file from the SD card.
    /// </summary>
    /// <param name="fileName">The name of the file to delete.</param>
    /// <remarks>
    /// Command: SYSTem:STORage:SD:DELete "filename"
    /// </remarks>
    /// <exception cref="ArgumentException">
    /// <paramref name="fileName"/> is null, empty, or contains <c>"</c>, <c>;</c>, or a line break.
    /// </exception>
    public static IOutboundMessage<string> DeleteSdFile(string fileName)
    {
        ValidateSdFileName(fileName);
        return new ScpiMessage($"SYSTem:STORage:SD:DELete \"{fileName}\"");
    }

    /// <summary>
    /// Creates a command message to format the entire SD card.
    /// </summary>
    /// <remarks>
    /// Warning: This is a destructive operation that erases all data on the SD card.
    /// Command: SYSTem:STORage:SD:FORmat
    /// </remarks>
    public static IOutboundMessage<string> FormatSdCard { get; } = new ScpiMessage("SYSTem:STORage:SD:FORmat");

    /// <summary>
    /// Creates a query message to ask how a format started by <see cref="FormatSdCard"/> is going.
    /// </summary>
    /// <remarks>
    /// Firmware v3.5.0 and later. Answers <c>status,progress</c>: status <c>0</c> idle, <c>1</c>
    /// running, <c>2</c> finished, <c>-1</c> failed; progress is a percentage. The device clears
    /// a finished or failed status once it has been read, so it reads as idle after that.
    /// Command: SYSTem:STORage:SD:FORmat?
    /// </remarks>
    internal static IOutboundMessage<string> GetSdFormatStatus { get; } = new ScpiMessage("SYSTem:STORage:SD:FORmat?");

    /// <summary>
    /// Creates a command message to set the maximum file size before auto-splitting on the SD card.
    /// </summary>
    /// <param name="bytes">The maximum file size in bytes. Use 0 for the default (3.9 GB).</param>
    /// <remarks>
    /// Command: SYSTem:STORage:SD:MAXSize bytes
    /// </remarks>
    public static IOutboundMessage<string> SetSdMaximumFileSize(long bytes)
    {
        if (bytes < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(bytes), bytes, "Max file size cannot be negative.");
        }

        return new ScpiMessage($"SYSTem:STORage:SD:MAXSize {bytes}");
    }

    /// <summary>
    /// Creates a query message to get the current maximum file size setting for the SD card.
    /// </summary>
    /// <remarks>
    /// Command: SYSTem:STORage:SD:MAXSize?
    /// </remarks>
    public static IOutboundMessage<string> GetSdMaximumFileSize { get; } = new ScpiMessage("SYSTem:STORage:SD:MAXSize?");

    /// <summary>
    /// Creates a query message to get the free and total byte counts of the SD card.
    /// </summary>
    /// <remarks>
    /// Returns a single line of the form <c>"free,total"</c>, where both values are
    /// unsigned byte counts.
    /// Command: SYSTem:STORage:SD:SPACe?
    /// </remarks>
    public static IOutboundMessage<string> GetSdSpace { get; } = new ScpiMessage("SYSTem:STORage:SD:SPACe?");

    /// <summary>
    /// Creates a command message to set the firmware-enforced minimum free-space floor on the SD card.
    /// When the free space would drop below this threshold, the firmware refuses to start an SD-output
    /// stream (responding with <c>-200 "Execution error"</c>) rather than silently truncating the capture.
    /// </summary>
    /// <param name="bytes">The minimum free space to keep available, in bytes. Use 0 to disable the gate
    /// (the firmware default).</param>
    /// <remarks>
    /// First available on firmware v3.5.0 — at or below the v3.5.0 supported floor, so safe to send
    /// unconditionally. The firmware gate is a safety mechanism; client software is responsible for the
    /// user-facing low-space warning (see <see cref="Device.SdCard.SdCardSpaceCheck"/>).
    /// Command: SYSTem:STORage:SD:MINFree bytes
    /// </remarks>
    public static IOutboundMessage<string> SetSdMinimumFreeSpace(long bytes)
    {
        if (bytes < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(bytes), bytes, "Minimum free space cannot be negative.");
        }

        return new ScpiMessage($"SYSTem:STORage:SD:MINFree {bytes}");
    }

    /// <summary>
    /// Creates a query message for the firmware-enforced minimum free-space floor on the SD card.
    /// The reply is one whole number of bytes; 0 means the gate is off.
    /// </summary>
    /// <remarks>
    /// Available on every supported firmware (v3.5.0+), like <see cref="SetSdMinimumFreeSpace"/>.
    /// Command: SYSTem:STORage:SD:MINFree?
    /// </remarks>
    public static IOutboundMessage<string> GetSdMinimumFreeSpace { get; } = new ScpiMessage("SYSTem:STORage:SD:MINFree?");

    /// <summary>
    /// Creates a command message to turn CRC-protected SD card writes on or off.
    /// </summary>
    /// <param name="enabled"><c>true</c> to turn protection on; <c>false</c> for the fast default.</param>
    /// <remarks>
    /// Firmware v3.9.0 and later (firmware #1217). The device accepts it only while SD storage is
    /// disabled and idle, and forgets it on every boot. Prefer
    /// <see cref="Device.SdCard.ISdCardOperations.SetSdCardCrcProtectionAsync"/>, which gates the
    /// firmware version and reads the device's answer.
    /// Command: SYSTem:STORage:SD:PROTect 0|1
    /// </remarks>
    public static IOutboundMessage<string> SetSdCrcProtection(bool enabled)
        => new ScpiMessage(enabled ? "SYSTem:STORage:SD:PROTect 1" : "SYSTem:STORage:SD:PROTect 0");

    /// <summary>
    /// Creates a query message for whether CRC-protected SD card writes are on.
    /// </summary>
    /// <remarks>
    /// Firmware v3.9.0 and later (firmware #1217). Answers <c>1</c> or <c>0</c>: the value the
    /// device holds, which may not have been applied to the card yet.
    /// Command: SYSTem:STORage:SD:PROTect?
    /// </remarks>
    public static IOutboundMessage<string> GetSdCrcProtection { get; } = new ScpiMessage("SYSTem:STORage:SD:PROTect?");

    /// <summary>
    /// Creates a query message for the SD card's identity and, from firmware v3.9.0, the CRC mode
    /// the card was last initialized in.
    /// </summary>
    /// <remarks>
    /// Answers <c>mid,"oid","pnm",major.minor,serial,yyyy-mm,crc,resyncs</c>; firmware v3.9.0
    /// (firmware #1217) appended the last two fields. Answered from the driver's cached state with
    /// no presence check, so it means "the card in the slot" only straight after a successful
    /// mount, which is how <see cref="Device.SdCard.ISdCardOperations.SetSdCardCrcProtectionAsync"/>
    /// uses it.
    /// Command: SYSTem:STORage:SD:INFO?
    /// </remarks>
    internal static IOutboundMessage<string> GetSdCardInfo { get; } = new ScpiMessage("SYSTem:STORage:SD:INFO?");

    /// <summary>
    /// Creates a command message to run an SD card write speed benchmark.
    /// </summary>
    /// <param name="size">The size in bytes to benchmark.</param>
    /// <remarks>
    /// Command: SYSTem:STORage:SD:BENCHmark size
    /// </remarks>
    public static IOutboundMessage<string> RunSdBenchmark(long size)
    {
        if (size <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(size), size, "Benchmark size must be positive.");
        }

        return new ScpiMessage($"SYSTem:STORage:SD:BENCHmark {size}");
    }

    /// <summary>
    /// Creates a query message to get the SD card benchmark results.
    /// </summary>
    /// <remarks>
    /// Command: SYSTem:STORage:SD:BENCHmark?
    /// </remarks>
    public static IOutboundMessage<string> GetSdBenchmarkResults { get; } = new ScpiMessage("SYSTem:STORage:SD:BENCHmark?");

    /// <summary>
    /// Creates a command message to set the streaming target interface.
    /// </summary>
    /// <param name="streamInterface">The target interface for streaming data.</param>
    /// <remarks>
    /// Command: SYSTem:STReam:INTerface value
    /// </remarks>
    public static IOutboundMessage<string> SetStreamInterface(StreamInterface streamInterface)
    {
        if (!Enum.IsDefined(typeof(StreamInterface), streamInterface))
        {
            throw new ArgumentOutOfRangeException(nameof(streamInterface), streamInterface, "Unknown stream interface.");
        }

        return new ScpiMessage($"{SetStreamInterfaceCommand} {(int)streamInterface}");
    }

    /// <summary>
    /// Creates a query message asking the device to identify itself.
    /// </summary>
    /// <remarks>
    /// Command: *IDN?
    ///
    /// The device answers this in text mode whatever its stream routing or stream format is, so
    /// it is the cheapest way to tell a device that is not there from one that is answering but
    /// sending its output somewhere else (issue #911).
    /// </remarks>
    public static IOutboundMessage<string> GetDeviceIdentity { get; } = new ScpiMessage("*IDN?");

    /// <summary>
    /// Asks whether the device streams, where to, and whether SD logging is on, in one line with
    /// <c>*IDN?</c>. The answer is one line too, <c>DAQiFi,Nq1,&lt;serial&gt;,01-02;1;0;0</c>, so it
    /// can be told from the frames of a stream. A bare number cannot.
    /// </summary>
    /// <remarks>
    /// In the short form of the commands, because firmware 3.0.0b1 and older has an input buffer of 64
    /// bytes. It throws a longer line away, and then the device looks as if it does not answer.
    /// </remarks>
    internal static IOutboundMessage<string> GetStreamState { get; } = new ScpiMessage(
        "*IDN?;:SYST:StreamData?;:SYST:STR:INT?;:SYST:STOR:SD:ENA?");

    /// <summary>
    /// Creates a query message to get the current streaming target interface.
    /// </summary>
    /// <remarks>
    /// Command: SYSTem:STReam:INTerface?
    /// </remarks>
    public static IOutboundMessage<string> GetStreamInterface { get; } = new ScpiMessage("SYSTem:STReam:INTerface?");

    /// <summary>
    /// Creates a query message to read the device's stored streaming rate.
    /// </summary>
    /// <remarks>
    /// Returns a single unsigned integer, in Hz: the rate the device streams at when started
    /// without one. That is the last rate a start set — a stop deliberately does not revert it —
    /// or the 1 Hz boot default before any start. It says nothing about whether a stream is
    /// running.
    /// Requires firmware v3.9.0 or newer (<see cref="Device.DeviceFeature.StoredSampleRateQuery"/>).
    /// Command: SYSTem:STReam:START?
    /// </remarks>
    public static IOutboundMessage<string> GetStoredSampleRate { get; } = new ScpiMessage("SYSTem:STReam:START?");

    /// <summary>
    /// The wire command <see cref="StartStreaming"/> emits, without its frequency argument. Exposed so
    /// callers that must recognize this command from raw command text — e.g.
    /// <see cref="Device.Internal.SessionCommandInterpreter"/> — have a single source of truth instead
    /// of a second, driftable copy of the literal.
    /// </summary>
    internal const string StartStreamingCommand = "SYSTem:StartStreamData";

    /// <summary>
    /// The wire command <see cref="StopStreaming"/> emits. See <see cref="StartStreamingCommand"/> for why
    /// this is exposed.
    /// </summary>
    internal const string StopStreamingCommand = "SYSTem:StopStreamData";

    /// <summary>
    /// The wire command <see cref="EnableAdcChannels"/> emits, without its bitmask argument. See
    /// <see cref="StartStreamingCommand"/> for why this is exposed.
    /// </summary>
    internal const string EnableAdcChannelsCommand = "ENAble:VOLTage:DC";

    /// <summary>
    /// The wire command <see cref="SetStreamInterface"/> emits, without its interface argument. See
    /// <see cref="StartStreamingCommand"/> for why this is exposed.
    /// </summary>
    internal const string SetStreamInterfaceCommand = "SYSTem:STReam:INTerface";

    /// <summary>
    /// The wire command <see cref="SetProtobufStreamFormat"/>/<see cref="SetJsonStreamFormat"/>/
    /// <see cref="SetCsvStreamFormat"/> emit, without their format argument. Exposed so other call sites
    /// that need to set a stream format not covered by those three fixed properties — e.g.
    /// <see cref="Device.SdCard.SdCardOperations"/>, which selects the format from a caller-supplied
    /// <see cref="Device.SdCard.SdCardLogFormat"/> — compose the same command via <see cref="SetStreamFormat"/>
    /// instead of re-declaring the literal.
    /// </summary>
    internal const string StreamFormatCommand = "SYSTem:STReam:FORmat";

    /// <summary>
    /// Creates a command message to start data streaming at the specified frequency.
    /// </summary>
    /// <param name="sampleRateHz">The streaming frequency in Hz.</param>
    /// <remarks>
    /// Starts streaming data from enabled channels at the specified frequency. The usable range is
    /// board- and configuration-dependent, not a fixed literal: the device's absolute ceiling is
    /// <see cref="Device.DeviceCapabilities.MaximumSampleRateHz"/>, and the cap for the channel set
    /// currently enabled is
    /// <see cref="Device.Capabilities.CapabilityStreaming.CurrentMaximumSampleRateHz"/>. Firmware
    /// rejects a frequency above that cap with SCPI <c>-222</c> and does not start streaming — it
    /// does not clamp — so pre-validate or handle the error.
    /// Command: SYSTem:StartStreamData frequency
    /// </remarks>
    public static IOutboundMessage<string> StartStreaming(int sampleRateHz)
    {
        return new ScpiMessage($"{StartStreamingCommand} {sampleRateHz}");
    }

    /// <summary>
    /// Creates a command message to stop data streaming.
    /// </summary>
    /// <remarks>
    /// Command: SYSTem:StopStreamData
    /// </remarks>
    public static IOutboundMessage<string> StopStreaming { get; } = new ScpiMessage(StopStreamingCommand);

    /// <summary>
    /// Creates a query for whether the device is streaming. The device answers <c>1</c> or <c>0</c>.
    /// </summary>
    /// <remarks>
    /// Command: SYSTem:StreamData?
    /// </remarks>
    internal static IOutboundMessage<string> GetStreamingState { get; } = new ScpiMessage("SYSTem:StreamData?");

    /// <summary>
    /// Creates a command message to set the stream format to Protocol Buffer.
    /// </summary>
    /// <remarks>
    /// Sets the stream format to Protobuf (format = 0).
    /// Command: SYSTem:STReam:FORmat 0
    /// </remarks>
    public static IOutboundMessage<string> SetProtobufStreamFormat { get; } = SetStreamFormat(0);

    /// <summary>
    /// Creates a command message to set the stream format to JSON.
    /// </summary>
    /// <remarks>
    /// Sets the stream format to JSON (format = 1).
    /// Command: SYSTem:STReam:FORmat 1
    /// </remarks>
    public static IOutboundMessage<string> SetJsonStreamFormat { get; } = SetStreamFormat(1);

    /// <summary>
    /// Creates a command message to set the stream format to CSV.
    /// </summary>
    /// <remarks>
    /// Sets the stream format to CSV (format = 2).
    /// Command: SYSTem:STReam:FORmat 2
    /// </remarks>
    public static IOutboundMessage<string> SetCsvStreamFormat { get; } = SetStreamFormat(2);

    /// <summary>
    /// Creates a query message to get the current stream format.
    /// </summary>
    /// <remarks>
    /// Returns the current stream format:
    /// - 0 = Protobuf
    /// - 1 = JSON
    /// - 2 = CSV
    /// Command: SYSTem:STReam:FORmat?
    /// </remarks>
    public static IOutboundMessage<string> GetStreamFormat { get; } = new ScpiMessage($"{StreamFormatCommand}?");

    /// <summary>
    /// Creates a command message to set the stream format to the given integer code.
    /// </summary>
    /// <param name="format">The wire format code (0 = Protobuf, 1 = JSON, 2 = CSV).</param>
    /// <remarks>
    /// Internal escape hatch for callers whose format comes from a domain enum rather than one of the
    /// three fixed properties above — see <see cref="StreamFormatCommand"/>.
    /// Command: SYSTem:STReam:FORmat format
    /// </remarks>
    internal static IOutboundMessage<string> SetStreamFormat(int format)
    {
        return new ScpiMessage($"{StreamFormatCommand} {format}");
    }

    /// <summary>
    /// Creates a command message to set which ADC channels are enabled, as a bitmask.
    /// </summary>
    /// <param name="mask">
    /// A bitmask where each set bit enables a channel and each clear bit disables one. For example,
    /// 84 (0b1010100) enables channels 2, 4, and 6 and disables the rest.
    /// </param>
    /// <remarks>
    /// The mask is sent as a decimal integer:
    /// - Bit 0 (value 1): Channel 0
    /// - Bit 1 (value 2): Channel 1
    /// - Bit 2 (value 4): Channel 2
    /// etc.
    ///
    /// Command: ENAble:VOLTage:DC decimalMask
    /// <code>
    /// // Enable channels 2, 4, and 6 (bitmask = 4 + 16 + 64 = 84)
    /// device.Send(ScpiMessageProducer.EnableAdcChannels(84));
    ///
    /// // Enable channels 0 and 1 (bitmask = 1 + 2 = 3)
    /// device.Send(ScpiMessageProducer.EnableAdcChannels(3));
    /// </code>
    /// </remarks>
    public static IOutboundMessage<string> EnableAdcChannels(uint mask)
    {
        return new ScpiMessage($"{EnableAdcChannelsCommand} {mask}");
    }

    /// <summary>
    /// Creates a command message to set the direction of a digital I/O port.
    /// </summary>
    /// <param name="channel">The channel number.</param>
    /// <param name="direction">The direction; <see cref="ChannelDirection.Input"/> is sent as 0 and <see cref="ChannelDirection.Output"/> as 1.</param>
    /// <remarks>
    /// Command: DIO:PORt:DIRection channel,direction
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="channel"/> is negative, or <paramref name="direction"/> is neither Input nor Output.</exception>
    public static IOutboundMessage<string> SetDioPortDirection(int channel, ChannelDirection direction)
    {
        ValidateChannel(channel);

        // Mapped by name, not cast: ChannelDirection's numbering is not the wire's.
        var wireDirection = direction switch
        {
            ChannelDirection.Input => 0,
            ChannelDirection.Output => 1,
            _ => throw new ArgumentOutOfRangeException(nameof(direction), direction, "Direction must be Input or Output."),
        };

        return new ScpiMessage($"DIO:PORt:DIRection {channel},{wireDirection}");
    }

    /// <summary>
    /// Creates a command message to set the state of a digital I/O port.
    /// </summary>
    /// <param name="channel">The channel number.</param>
    /// <param name="high">True to drive the port high; false to drive it low.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="channel"/> is negative.</exception>
    /// <remarks>
    /// Command: DIO:PORt:STATe channel,(0|1)
    /// </remarks>
    public static IOutboundMessage<string> SetDioPortState(int channel, bool high)
    {
        ValidateChannel(channel);

        return new ScpiMessage($"DIO:PORt:STATe {channel},{(high ? 1 : 0)}");
    }

    /// <summary>
    /// Asks for the level of every digital terminal: one number, whose bit <c>n</c> is terminal <c>n</c>.
    /// Command: DIO:PORt:STATe?
    /// </summary>
    internal static IOutboundMessage<string> GetDioPortStates { get; } = new ScpiMessage("DIO:PORt:STATe?");

    /// <summary>
    /// Creates a command message to enable all digital I/O ports.
    /// </summary>
    /// <remarks>
    /// Command: DIO:PORt:ENAble 1
    /// </remarks>
    public static IOutboundMessage<string> EnableDioPorts { get; } = new ScpiMessage("DIO:PORt:ENAble 1");

    /// <summary>
    /// Creates a command message to disable all digital I/O ports.
    /// </summary>
    /// <remarks>
    /// Command: DIO:PORt:ENAble 0
    /// </remarks>
    public static IOutboundMessage<string> DisableDioPorts { get; } = new ScpiMessage("DIO:PORt:ENAble 0");

    /// <summary>
    /// Creates a command message to enable or disable PWM output on a digital channel.
    /// </summary>
    /// <param name="channel">The digital channel number.</param>
    /// <param name="enabled">True to enable PWM on the channel; false to disable it.</param>
    /// <remarks>
    /// Only PWM-capable channels accept an enable; the firmware leaves a channel in a broken
    /// half-enabled state when PWM is enabled on a non-capable channel, so callers should gate
    /// on capability first (the device-level API does).
    /// Command: PWM:CHannel:ENable channel,enabled
    /// </remarks>
    public static IOutboundMessage<string> SetPwmChannelEnabled(int channel, bool enabled)
    {
        ValidateChannel(channel);

        return new ScpiMessage($"PWM:CHannel:ENable {channel},{(enabled ? 1 : 0)}");
    }

    /// <summary>
    /// Creates a query message for whether PWM runs on a digital channel. Changes nothing on the device.
    /// </summary>
    /// <param name="channel">The digital channel number.</param>
    /// <remarks>
    /// Command: PWM:CHannel:ENable? channel. The device answers with a bare <c>0</c> or <c>1</c>.
    /// </remarks>
    internal static IOutboundMessage<string> GetPwmChannelEnabled(int channel)
    {
        ValidateChannel(channel);

        return new ScpiMessage($"{PwmChannelEnabledQuery}{channel}");
    }

    /// <summary>What every <see cref="GetPwmChannelEnabled"/> begins with.</summary>
    internal const string PwmChannelEnabledQuery = "PWM:CHannel:ENable? ";

    /// <summary>
    /// Creates a command message to set the PWM frequency.
    /// </summary>
    /// <param name="channel">The digital channel number the command is addressed to.</param>
    /// <param name="frequencyHz">The PWM frequency in hertz.</param>
    /// <remarks>
    /// All PWM channels share one hardware timer, so the frequency applies to every PWM
    /// channel on the device regardless of the channel this command is addressed to.
    /// Command: PWM:CHannel:FREQuency channel,frequency
    /// </remarks>
    public static IOutboundMessage<string> SetPwmChannelFrequency(int channel, int frequencyHz)
    {
        ValidateChannel(channel);

        if (frequencyHz <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(frequencyHz), frequencyHz, "Frequency must be positive.");
        }

        return new ScpiMessage($"PWM:CHannel:FREQuency {channel},{frequencyHz}");
    }

    /// <summary>
    /// Creates a command message to set the PWM duty cycle of a digital channel.
    /// </summary>
    /// <param name="channel">The digital channel number.</param>
    /// <param name="dutyCyclePercent">The duty cycle in whole percent (0-100).</param>
    /// <remarks>
    /// Command: PWM:CHannel:DUTY channel,duty
    /// </remarks>
    public static IOutboundMessage<string> SetPwmChannelDutyCycle(int channel, int dutyCyclePercent)
    {
        ValidateChannel(channel);

        if (dutyCyclePercent is < 0 or > 100)
        {
            throw new ArgumentOutOfRangeException(nameof(dutyCyclePercent), dutyCyclePercent, "Duty cycle must be 0-100 percent.");
        }

        return new ScpiMessage($"PWM:CHannel:DUTY {channel},{dutyCyclePercent}");
    }

    /// <summary>
    /// Creates a command message to start or stop the pulse counter of a digital channel.
    /// </summary>
    /// <param name="channel">The digital channel number.</param>
    /// <param name="enabled">True to count; false to stop.</param>
    /// <remarks>
    /// Command: DIO:COUNter:ENAble channel,(0|1)
    /// </remarks>
    public static IOutboundMessage<string> SetPulseCounterEnabled(int channel, bool enabled)
    {
        ValidateChannel(channel);

        return new ScpiMessage($"DIO:COUNter:ENAble {channel},{(enabled ? 1 : 0)}");
    }

    /// <summary>
    /// Creates a query message for whether a pulse counter runs on a digital channel.
    /// </summary>
    /// <param name="channel">The digital channel number.</param>
    /// <remarks>
    /// Command: DIO:COUNter:ENAble? channel
    /// </remarks>
    public static IOutboundMessage<string> GetPulseCounterEnabled(int channel)
    {
        ValidateChannel(channel);

        return new ScpiMessage($"DIO:COUNter:ENAble? {channel}");
    }

    /// <summary>
    /// Creates a query message for the pulse count of a digital channel. The device also answers 0 when no counter runs.
    /// </summary>
    /// <param name="channel">The digital channel number.</param>
    /// <remarks>
    /// Command: DIO:COUNter? channel
    /// </remarks>
    public static IOutboundMessage<string> GetPulseCount(int channel)
    {
        ValidateChannel(channel);

        return new ScpiMessage($"DIO:COUNter? {channel}");
    }

    /// <summary>
    /// Creates a command message to set the pulse count of a digital channel back to 0.
    /// </summary>
    /// <param name="channel">The digital channel number.</param>
    /// <remarks>
    /// Command: DIO:COUNter:CLEar channel
    /// </remarks>
    public static IOutboundMessage<string> ClearPulseCount(int channel)
    {
        ValidateChannel(channel);

        return new ScpiMessage($"DIO:COUNter:CLEar {channel}");
    }

    /// <summary>
    /// Creates a query message that measures the frequency on a digital channel, in hertz.
    /// </summary>
    /// <param name="channel">The digital channel number.</param>
    /// <param name="gateMilliseconds">How long the device collects periods; null for its default.</param>
    /// <remarks>
    /// Command: DIO:MEASure:FREQuency? channel[,gate]
    /// </remarks>
    public static IOutboundMessage<string> MeasureFrequency(int channel, int? gateMilliseconds = null)
    {
        ValidateChannel(channel);

        return new ScpiMessage(gateMilliseconds is { } gate ? $"DIO:MEASure:FREQuency? {channel},{gate}" : $"DIO:MEASure:FREQuency? {channel}");
    }

    /// <summary>
    /// Creates a query message that measures the period on a digital channel, in microseconds.
    /// </summary>
    /// <param name="channel">The digital channel number.</param>
    /// <remarks>
    /// Command: DIO:MEASure:PERiod? channel
    /// </remarks>
    public static IOutboundMessage<string> MeasurePeriod(int channel)
    {
        ValidateChannel(channel);

        return new ScpiMessage($"DIO:MEASure:PERiod? {channel}");
    }

    /// <summary>
    /// Creates a query message that measures the pulse width on a digital channel, in microseconds.
    /// </summary>
    /// <param name="channel">The digital channel number.</param>
    /// <param name="high">True for the high part of the signal; false for the low part.</param>
    /// <remarks>
    /// Command: DIO:MEASure:PWIDth? channel,(1|0)
    /// </remarks>
    public static IOutboundMessage<string> MeasurePulseWidth(int channel, bool high)
    {
        ValidateChannel(channel);

        return new ScpiMessage($"DIO:MEASure:PWIDth? {channel},{(high ? 1 : 0)}");
    }

    /// <summary>
    /// Creates a query message that measures the duty cycle on a digital channel, in percent high.
    /// </summary>
    /// <param name="channel">The digital channel number.</param>
    /// <remarks>
    /// Command: DIO:MEASure:DUTY? channel
    /// </remarks>
    public static IOutboundMessage<string> MeasureDutyCycle(int channel)
    {
        ValidateChannel(channel);

        return new ScpiMessage($"DIO:MEASure:DUTY? {channel}");
    }

    /// <summary>
    /// Creates a command message to set an analog output (DAC) voltage on a channel.
    /// </summary>
    /// <param name="channel">The analog output channel number.</param>
    /// <param name="voltage">The output voltage, in volts.</param>
    /// <remarks>
    /// Analog output is available on NQ3 hardware only. The device drives the pin as soon as it gets
    /// this command; it does not wait for <see cref="UpdateDacOutputs"/>. The voltage is
    /// formatted with an invariant decimal point so the command is locale-independent.
    /// Command: SOURce:VOLTage:LEVel channel,voltage
    /// </remarks>
    public static IOutboundMessage<string> SetAnalogOutputVoltage(int channel, double voltage)
    {
        ValidateChannel(channel);

        RequireFinite(voltage, nameof(voltage), "Voltage");

        return new ScpiMessage($"SOURce:VOLTage:LEVel {channel},{voltage.ToString(CultureInfo.InvariantCulture)}");
    }

    /// <summary>
    /// Creates a command message to update all analog outputs (DAC) from the voltages the device holds.
    /// </summary>
    /// <remarks>
    /// The device already does this for each <see cref="SetAnalogOutputVoltage"/>, so on released
    /// firmware this changes nothing after one. Analog output is available on NQ3 hardware only.
    /// Command: CONFigure:DAC:UPDATE
    /// </remarks>
    public static IOutboundMessage<string> UpdateDacOutputs { get; } = new ScpiMessage("CONFigure:DAC:UPDATE");

    /// <summary>
    /// Creates a query message asking the device for the voltage currently held on an analog
    /// output (DAC) channel.
    /// </summary>
    /// <param name="channel">The analog output channel number.</param>
    /// <remarks>
    /// The DAC7718 has no hardware readback, so the device answers with the voltage it was last
    /// told to drive, formatted to its configured voltage precision: in volts with a decimal point,
    /// or in whole millivolts at precision 0. Analog output is available on NQ3 hardware only.
    /// Command: SOURce:VOLTage:LEVel? channel
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="channel"/> is negative.</exception>
    public static IOutboundMessage<string> GetAnalogOutputVoltage(int channel)
    {
        ValidateChannel(channel);

        return new ScpiMessage($"SOURce:VOLTage:LEVel? {channel}");
    }

    // ---------------------------------------------------------------------
    // ADC calibration & voltage-precision persistence
    //
    // Firmware persists the ADC calibration coefficients and the voltage
    // precision setting in NVM. These commands are thin wrappers over those
    // firmware primitives — save writes the current runtime values to NVM,
    // load restores them from NVM into the runtime.
    // ---------------------------------------------------------------------

    /// <summary>
    /// Creates a command message to persist the current runtime ADC calibration coefficients to the <b>user</b> NVM bank.
    /// </summary>
    /// <remarks>
    /// Writes every channel's live CalM/CalB (set via <see cref="SetAdcCalibrationSlope"/> /
    /// <see cref="SetAdcCalibrationOffset"/>, which are RAM-only until saved) into the user bank. Use
    /// <see cref="SaveFactoryAdcCalibration"/> to write the factory bank instead, and
    /// <see cref="UseAdcCalibration"/> to choose which bank the device applies at boot.
    /// Command: CONFigure:ADC:SAVEcal
    /// </remarks>
    public static IOutboundMessage<string> SaveAdcCalibration { get; } = new ScpiMessage("CONFigure:ADC:SAVEcal");

    /// <summary>
    /// Creates a command message to restore the ADC calibration coefficients from the <b>user</b> NVM bank into the runtime.
    /// </summary>
    /// <remarks>
    /// The inverse of <see cref="SaveAdcCalibration"/>. Use <see cref="LoadFactoryAdcCalibration"/> to restore the
    /// factory bank instead.
    /// Command: CONFigure:ADC:LOADcal
    /// </remarks>
    public static IOutboundMessage<string> LoadAdcCalibration { get; } = new ScpiMessage("CONFigure:ADC:LOADcal");

    /// <summary>
    /// Creates a command message to set a single channel's ADC calibration slope (CalM) in device RAM.
    /// </summary>
    /// <param name="channel">The analog input channel number.</param>
    /// <param name="slope">The calibration slope (gain) coefficient.</param>
    /// <remarks>
    /// <b>RAM only.</b> This changes the live coefficient the firmware applies to incoming samples but does
    /// <i>not</i> persist it — the value is lost on reboot unless written to an NVM bank with
    /// <see cref="SaveAdcCalibration"/> (user bank) or <see cref="SaveFactoryAdcCalibration"/> (factory bank).
    /// The slope is formatted with an invariant decimal point so the command is locale-independent.
    /// Command: CONFigure:ADC:chanCALM channel,calM
    /// </remarks>
    public static IOutboundMessage<string> SetAdcCalibrationSlope(int channel, double slope)
    {
        ValidateChannel(channel);

        RequireFinite(slope, nameof(slope), "Calibration slope");

        return new ScpiMessage($"CONFigure:ADC:chanCALM {channel},{slope.ToString(CultureInfo.InvariantCulture)}");
    }

    /// <summary>
    /// Creates a command message to set a single channel's ADC calibration offset (CalB) in device RAM.
    /// </summary>
    /// <param name="channel">The analog input channel number.</param>
    /// <param name="offset">The calibration offset coefficient.</param>
    /// <remarks>
    /// <b>RAM only.</b> This changes the live coefficient the firmware applies to incoming samples but does
    /// <i>not</i> persist it — the value is lost on reboot unless written to an NVM bank with
    /// <see cref="SaveAdcCalibration"/> (user bank) or <see cref="SaveFactoryAdcCalibration"/> (factory bank).
    /// The offset is formatted with an invariant decimal point so the command is locale-independent.
    /// Command: CONFigure:ADC:chanCALB channel,calB
    /// </remarks>
    public static IOutboundMessage<string> SetAdcCalibrationOffset(int channel, double offset)
    {
        ValidateChannel(channel);

        RequireFinite(offset, nameof(offset), "Calibration offset");

        return new ScpiMessage($"CONFigure:ADC:chanCALB {channel},{offset.ToString(CultureInfo.InvariantCulture)}");
    }

    /// <summary>
    /// Creates a query message to read a channel's ADC calibration slope (CalM) currently in device RAM.
    /// </summary>
    /// <param name="channel">The analog input channel number.</param>
    /// <remarks>
    /// Returns the live runtime coefficient, which may differ from either NVM bank if it was changed with
    /// <see cref="SetAdcCalibrationSlope"/> since the last save/load.
    /// Command: CONFigure:ADC:chanCALM? channel
    /// </remarks>
    public static IOutboundMessage<string> GetAdcCalibrationSlope(int channel)
    {
        ValidateChannel(channel);

        return new ScpiMessage($"CONFigure:ADC:chanCALM? {channel}");
    }

    /// <summary>
    /// Creates a query message to read a channel's ADC calibration offset (CalB) currently in device RAM.
    /// </summary>
    /// <param name="channel">The analog input channel number.</param>
    /// <remarks>
    /// Returns the live runtime coefficient, which may differ from either NVM bank if it was changed with
    /// <see cref="SetAdcCalibrationOffset"/> since the last save/load.
    /// Command: CONFigure:ADC:chanCALB? channel
    /// </remarks>
    public static IOutboundMessage<string> GetAdcCalibrationOffset(int channel)
    {
        ValidateChannel(channel);

        return new ScpiMessage($"CONFigure:ADC:chanCALB? {channel}");
    }

    // SD filenames are interpolated into a quoted SCPI argument. Empty names are never useful,
    // and `"` / `;` / CR / LF break out of the quoted string, inject a second command, or end
    // the line-delimited frame early and expose whatever follows as its own command. This is
    // the one definition of a legal SD filename: the three filename commands here use it, and
    // so do the device-facing SdCardOperations entry points, which call it up front so a bad
    // name is refused before any of their setup commands (LAN off, SD on, ...) are sent.
    // Internal for that reason only.
    internal static void ValidateSdFileName(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            throw new ArgumentException("Filename cannot be null or empty.", nameof(fileName));
        }

        if (fileName.IndexOfAny(['"', '\n', '\r', ';']) >= 0)
        {
            throw new ArgumentException(
                "Filename contains invalid characters. Quotes, newlines, and semicolons are not allowed.",
                nameof(fileName));
        }
    }

    // Every channel-addressed SCPI command rejects a negative channel with the same
    // ArgumentOutOfRangeException. Kept in one place so the rule (and its message)
    // cannot drift between commands. The parameter is named `channel` so the thrown
    // exception's ParamName matches each caller's own parameter, as before.
    private static void ValidateChannel(int channel)
    {
        if (channel < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(channel), channel, "Channel number cannot be negative.");
        }
    }

    // The double-valued setters render their argument straight into the command text,
    // so a non-finite value would reach the firmware as "NaN"/"Infinity" — tokens it
    // cannot parse. Kept in one place so the rule (and its message) cannot drift
    // between commands. The caller supplies paramName and description so the thrown
    // exception still names that caller's own parameter, as before.
    private static void RequireFinite(double value, string paramName, string description)
    {
        if (!double.IsFinite(value))
        {
            throw new ArgumentOutOfRangeException(paramName, value, $"{description} must be a finite number.");
        }
    }

    /// <summary>
    /// Creates a command message to persist the current runtime ADC calibration coefficients to the <b>factory</b> NVM bank.
    /// </summary>
    /// <remarks>
    /// Writes every channel's live CalM/CalB into the factory bank. Contrast with <see cref="SaveAdcCalibration"/>,
    /// which writes the <i>user</i> bank. Which bank the device applies is chosen by <see cref="UseAdcCalibration"/>.
    /// Command: CONFigure:ADC:SAVEFcal
    /// </remarks>
    public static IOutboundMessage<string> SaveFactoryAdcCalibration { get; } = new ScpiMessage("CONFigure:ADC:SAVEFcal");

    /// <summary>
    /// Creates a command message to restore the ADC calibration coefficients from the <b>factory</b> NVM bank into the runtime.
    /// </summary>
    /// <remarks>
    /// The inverse of <see cref="SaveFactoryAdcCalibration"/>. Contrast with <see cref="LoadAdcCalibration"/>,
    /// which restores the <i>user</i> bank.
    /// Command: CONFigure:ADC:LOADFcal
    /// </remarks>
    public static IOutboundMessage<string> LoadFactoryAdcCalibration { get; } = new ScpiMessage("CONFigure:ADC:LOADFcal");

    /// <summary>
    /// Creates a command message to select which ADC calibration bank the device applies.
    /// </summary>
    /// <param name="bank">The calibration bank.</param>
    /// <remarks>
    /// <b>Persisted.</b> The choice is written to NVM and the runtime coefficients are immediately reloaded from the
    /// selected bank; the same bank is then loaded automatically on every subsequent boot. Firmware rejects any value
    /// other than 0 or 1, so this method validates the argument before producing a command.
    /// Command: CONFigure:ADC:USECal bank
    /// </remarks>
    public static IOutboundMessage<string> UseAdcCalibration(AdcCalibrationBank bank)
    {
        if (!Enum.IsDefined(bank))
        {
            throw new ArgumentOutOfRangeException(nameof(bank), bank, "Calibration bank must be Factory or User.");
        }

        return new ScpiMessage($"CONFigure:ADC:USECal {(int)bank}");
    }

    /// <summary>
    /// Creates a query message to read which ADC calibration bank is currently active.
    /// </summary>
    /// <remarks>
    /// The device replies with <c>0</c> (factory) or <c>1</c> (user), matching the argument accepted by
    /// <see cref="UseAdcCalibration"/>.
    /// Command: CONFigure:ADC:USECal?
    /// </remarks>
    public static IOutboundMessage<string> GetAdcCalibrationBank { get; } = new ScpiMessage("CONFigure:ADC:USECal?");

    /// <summary>
    /// Creates a command message to persist the current voltage precision setting to NVM.
    /// </summary>
    /// <remarks>
    /// Command: CONFigure:VOLTage:SAVE
    /// </remarks>
    public static IOutboundMessage<string> SaveVoltagePrecision { get; } = new ScpiMessage("CONFigure:VOLTage:SAVE");

    /// <summary>
    /// Creates a command message to restore the voltage precision setting from NVM into the runtime.
    /// </summary>
    /// <remarks>
    /// The inverse of <see cref="SaveVoltagePrecision"/>.
    /// Command: CONFigure:VOLTage:LOAD
    /// </remarks>
    public static IOutboundMessage<string> LoadVoltagePrecision { get; } = new ScpiMessage("CONFigure:VOLTage:LOAD");

    /// <summary>
    /// Creates a command message to set whether the device joins an existing WiFi network or creates its own.
    /// </summary>
    /// <param name="mode">The WiFi mode.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="mode"/> is not a defined <see cref="WifiMode"/>.</exception>
    /// <remarks>
    /// Command: SYSTem:COMMunicate:LAN:NETType (1|4)
    /// </remarks>
    public static IOutboundMessage<string> SetNetworkWifiMode(WifiMode mode)
    {
        if (!Enum.IsDefined(mode))
        {
            throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unsupported WiFi mode.");
        }

        return new ScpiMessage($"SYSTem:COMMunicate:LAN:NETType {(int)mode}");
    }

    /// <summary>
    /// Maximum length, in characters, of a WiFi SSID the firmware stores (its buffer holds 32).
    /// </summary>
    public const int MaximumWifiSsidLength = 32;

    /// <summary>
    /// Minimum length, in characters, of a WPA passphrase.
    /// </summary>
    public const int MinimumWifiPassphraseLength = 8;

    /// <summary>
    /// Maximum length, in characters, of a WPA passphrase.
    /// </summary>
    public const int MaximumWifiPassphraseLength = 63;

    /// <summary>
    /// The SSID rule as one sentence, for display next to an input field.
    /// </summary>
    public static readonly string WifiSsidRule =
        $"WiFi network name must be 1-{MaximumWifiSsidLength} printable ASCII characters and cannot contain '\"'.";

    /// <summary>
    /// The WPA passphrase rule as one sentence, for display next to an input field.
    /// </summary>
    public static readonly string WifiPassphraseRule =
        $"WiFi password must be {MinimumWifiPassphraseLength}-{MaximumWifiPassphraseLength} printable ASCII characters and cannot contain '\"'.";

    /// <summary>
    /// Validates a candidate WiFi SSID against what the device can store as given.
    /// </summary>
    /// <param name="ssid">The candidate SSID. <c>null</c> is always invalid.</param>
    /// <remarks>
    /// 1-<see cref="MaximumWifiSsidLength"/> printable ASCII characters (0x20-0x7E), excluding
    /// <c>"</c>. Commands go out as ASCII, so any other character would reach the device as
    /// <c>?</c>; the firmware's SCPI lexer ends the string at an inner <c>"</c> (a doubled quote is
    /// not unescaped either); and the firmware refuses a longer SSID and keeps the old one.
    /// </remarks>
    /// <returns><c>true</c> if <paramref name="ssid"/> would reach the device unchanged; otherwise <c>false</c>.</returns>
    public static bool IsWifiSsidValid(string? ssid) =>
        IsPrintableAsciiWithoutQuote(ssid, 1, MaximumWifiSsidLength);

    /// <summary>
    /// Validates a candidate WPA passphrase against what the device can store and join with.
    /// </summary>
    /// <param name="passphrase">The candidate passphrase. <c>null</c> is always invalid.</param>
    /// <remarks>
    /// <see cref="MinimumWifiPassphraseLength"/>-<see cref="MaximumWifiPassphraseLength"/> printable
    /// ASCII characters (0x20-0x7E), excluding <c>"</c>, for the same encoding reasons as
    /// <see cref="IsWifiSsidValid"/>. WPA requires 8-63 characters; the firmware does not check the
    /// length, so a shorter passphrase would be saved and then fail to join.
    /// </remarks>
    /// <returns><c>true</c> if <paramref name="passphrase"/> would reach the device unchanged and is a valid WPA length; otherwise <c>false</c>.</returns>
    public static bool IsWifiPassphraseValid(string? passphrase) =>
        IsPrintableAsciiWithoutQuote(passphrase, MinimumWifiPassphraseLength, MaximumWifiPassphraseLength);

    private static bool IsPrintableAsciiWithoutQuote(string? value, int minimumLength, int maximumLength)
    {
        if (value is null || value.Length < minimumLength || value.Length > maximumLength)
        {
            return false;
        }

        foreach (var c in value)
        {
            if (c is < (char)0x20 or > (char)0x7E or '"')
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Creates a command message to set the SSID for the WiFi network.
    /// </summary>
    /// <param name="ssid">
    /// The SSID of the WiFi network: 1-<see cref="MaximumWifiSsidLength"/> printable ASCII
    /// characters (0x20-0x7E), no <c>"</c>. See <see cref="IsWifiSsidValid"/>.
    /// </param>
    /// <remarks>
    /// Command: SYSTem:COMMunicate:LAN:SSID "ssid"
    /// </remarks>
    /// <exception cref="ArgumentException">Thrown when <paramref name="ssid"/> fails <see cref="IsWifiSsidValid"/>.</exception>
    public static IOutboundMessage<string> SetNetworkWifiSsid(string ssid)
    {
        if (!IsWifiSsidValid(ssid))
        {
            throw new ArgumentException(WifiSsidRule, nameof(ssid));
        }

        return new ScpiMessage($"SYSTem:COMMunicate:LAN:SSID \"{ssid}\"");
    }

    /// <summary>
    /// Creates a command message to set the WiFi security type.
    /// </summary>
    /// <param name="securityType">The WiFi security type.</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="securityType"/> is not a defined <see cref="WifiSecurityType"/>.</exception>
    /// <remarks>
    /// Command: SYSTem:COMMunicate:LAN:SECurity (0|3)
    /// </remarks>
    public static IOutboundMessage<string> SetNetworkWifiSecurity(WifiSecurityType securityType)
    {
        if (!Enum.IsDefined(securityType))
        {
            throw new ArgumentOutOfRangeException(nameof(securityType), securityType, "Unsupported WiFi security type.");
        }

        return new ScpiMessage($"SYSTem:COMMunicate:LAN:SECurity {(int)securityType}");
    }

    /// <summary>
    /// Creates a command message to set the password for the WiFi network.
    /// </summary>
    /// <param name="password">
    /// The WPA passphrase: <see cref="MinimumWifiPassphraseLength"/>-<see cref="MaximumWifiPassphraseLength"/>
    /// printable ASCII characters (0x20-0x7E), no <c>"</c>. See <see cref="IsWifiPassphraseValid"/>.
    /// </param>
    /// <remarks>
    /// Command: SYSTem:COMMunicate:LAN:PASs "password"
    /// </remarks>
    /// <exception cref="ArgumentException">Thrown when <paramref name="password"/> fails <see cref="IsWifiPassphraseValid"/>.</exception>
    public static IOutboundMessage<string> SetNetworkWifiPassword(string password)
    {
        if (!IsWifiPassphraseValid(password))
        {
            throw new ArgumentException(WifiPassphraseRule, nameof(password));
        }

        return new ScpiMessage($"SYSTem:COMMunicate:LAN:PASs \"{password}\"");
    }
        
    /// <summary>
    /// Creates a command message to set the static IP address for the LAN.
    /// </summary>
    /// <param name="address">The static IP address to assign to the device.</param>
    /// <remarks>
    /// The new value is staged into the device's runtime WiFi settings and takes
    /// effect on the next <see cref="ApplyNetworkLan"/>. Persist across reboots
    /// with <see cref="SaveNetworkLan"/>.
    /// Command: SYSTem:COMMunicate:LAN:ADDRess "x.x.x.x"
    /// </remarks>
    public static IOutboundMessage<string> SetLanAddress(IPAddress address)
    {
        RequireIPv4(address, nameof(address));
        return new ScpiMessage($"SYSTem:COMMunicate:LAN:ADDRess \"{address}\"");
    }

    /// <summary>
    /// Creates a command message to set the subnet mask for the LAN.
    /// </summary>
    /// <param name="mask">The subnet mask to assign to the device.</param>
    /// <remarks>
    /// Command: SYSTem:COMMunicate:LAN:MASK "x.x.x.x"
    /// </remarks>
    public static IOutboundMessage<string> SetLanMask(IPAddress mask)
    {
        RequireIPv4(mask, nameof(mask));
        return new ScpiMessage($"SYSTem:COMMunicate:LAN:MASK \"{mask}\"");
    }

    /// <summary>
    /// Creates a command message to set the default gateway for the LAN.
    /// </summary>
    /// <param name="gateway">The default gateway to assign to the device.</param>
    /// <remarks>
    /// Command: SYSTem:COMMunicate:LAN:GATEway "x.x.x.x"
    /// </remarks>
    public static IOutboundMessage<string> SetLanGateway(IPAddress gateway)
    {
        RequireIPv4(gateway, nameof(gateway));
        return new ScpiMessage($"SYSTem:COMMunicate:LAN:GATEway \"{gateway}\"");
    }

    // Firmware's LAN setters parse the payload via inet_addr (IPv4 dotted quad
    // only — see SCPILAN.c's SCPI_LANAddrSetImpl). IPv6 inputs would stringify
    // with colons and silently mis-set on the device, so reject them here.
    private static void RequireIPv4(IPAddress address, string paramName)
    {
        if (address == null)
        {
            throw new ArgumentNullException(paramName);
        }

        if (address.AddressFamily != AddressFamily.InterNetwork)
        {
            throw new ArgumentException(
                "Address must be IPv4 (AddressFamily.InterNetwork).",
                paramName);
        }
    }

    /// <summary>
    /// Creates a query message to read the staged (pre-apply) LAN IP address.
    /// </summary>
    /// <remarks>
    /// Returns the address currently in the device's runtime WiFi settings — the value
    /// that <see cref="ApplyNetworkLan"/> would push next, which may differ from the
    /// active address reported by <see cref="GetLanAddress"/>.
    /// Command: SYSTem:COMMunicate:LAN:CONFigure:ADDRess?
    /// </remarks>
    public static IOutboundMessage<string> GetLanConfiguredAddress { get; } = new ScpiMessage("SYSTem:COMMunicate:LAN:CONFigure:ADDRess?");

    /// <summary>
    /// Creates a query message to read the staged (pre-apply) LAN subnet mask.
    /// </summary>
    /// <remarks>
    /// Command: SYSTem:COMMunicate:LAN:CONFigure:MASK?
    /// </remarks>
    public static IOutboundMessage<string> GetLanConfiguredMask { get; } = new ScpiMessage("SYSTem:COMMunicate:LAN:CONFigure:MASK?");

    /// <summary>
    /// Creates a query message to read the staged (pre-apply) LAN default gateway.
    /// </summary>
    /// <remarks>
    /// Command: SYSTem:COMMunicate:LAN:CONFigure:GATEway?
    /// </remarks>
    public static IOutboundMessage<string> GetLanConfiguredGateway { get; } = new ScpiMessage("SYSTem:COMMunicate:LAN:CONFigure:GATEway?");

    /// <summary>
    /// Creates a query message to read the active LAN IP address.
    /// </summary>
    /// <remarks>
    /// Command: SYSTem:COMMunicate:LAN:ADDRess?
    /// </remarks>
    public static IOutboundMessage<string> GetLanAddress { get; } = new ScpiMessage("SYSTem:COMMunicate:LAN:ADDRess?");

    /// <summary>
    /// Creates a query message to read the active LAN subnet mask.
    /// </summary>
    /// <remarks>
    /// Command: SYSTem:COMMunicate:LAN:MASK?
    /// </remarks>
    public static IOutboundMessage<string> GetLanMask { get; } = new ScpiMessage("SYSTem:COMMunicate:LAN:MASK?");

    /// <summary>
    /// Creates a query message to read the active LAN default gateway.
    /// </summary>
    /// <remarks>
    /// Command: SYSTem:COMMunicate:LAN:GATEway?
    /// </remarks>
    public static IOutboundMessage<string> GetLanGateway { get; } = new ScpiMessage("SYSTem:COMMunicate:LAN:GATEway?");

    /// <summary>
    /// Creates a query message to read the live state of the WiFi link (firmware v3.9.0+).
    /// </summary>
    /// <remarks>
    /// The device answers one bare mnemonic: <c>CONNECTED</c>, <c>APIDLE</c>, <c>NOLINK</c>,
    /// <c>INITFAULT</c> or <c>INIT</c>. With WiFi disabled, or the device in standby, it answers
    /// SCPI error <c>-200</c> instead. Firmware older than v3.9.0 does not know the command.
    /// Command: SYSTem:COMMunicate:LAN:CONnected?
    /// </remarks>
    public static IOutboundMessage<string> GetLanConnected { get; } = new ScpiMessage("SYSTem:COMMunicate:LAN:CONnected?");

    /// <summary>
    /// Creates a query message to read the WiFi mode the radio is actually running, rather than
    /// the staged one (firmware v3.9.0+).
    /// </summary>
    /// <remarks>
    /// The device answers <c>1</c> (existing network), <c>4</c> (self-hosted) or <c>0</c> (no mode
    /// is up). Without the trailing <c>1</c>, <c>NETType?</c> reports the staged mode — what the
    /// next apply would bring up — on every firmware. Firmware older than v3.9.0 does not take the
    /// argument.
    /// Command: SYSTem:COMMunicate:LAN:NETType? 1
    /// </remarks>
    public static IOutboundMessage<string> GetLanActiveWifiMode { get; } = new ScpiMessage("SYSTem:COMMunicate:LAN:NETType? 1");

    /// <summary>
    /// Creates a command message to disable LAN communication.
    /// </summary>
    /// <remarks>
    /// Command: SYSTem:COMMunicate:LAN:ENAbled 0
    /// </remarks>
    public static IOutboundMessage<string> DisableNetworkLan { get; } = new ScpiMessage("SYSTem:COMMunicate:LAN:ENAbled 0");
        
    /// <summary>
    /// Creates a command message to enable LAN communication.
    /// </summary>
    /// <remarks>
    /// Command: SYSTem:COMMunicate:LAN:ENAbled 1
    /// </remarks>
    public static IOutboundMessage<string> EnableNetworkLan { get; } = new ScpiMessage("SYSTem:COMMunicate:LAN:ENAbled 1");
        
    /// <summary>
    /// Creates a command message to apply the LAN configuration.
    /// </summary>
    /// <remarks>
    /// Command: SYSTem:COMMunicate:LAN:APPLY
    /// </remarks>
    public static IOutboundMessage<string> ApplyNetworkLan { get; } = new ScpiMessage("SYSTem:COMMunicate:LAN:APPLY");
    
    /// <summary>
    /// Creates a command message to save the LAN configuration. This will persist settings upon restart
    /// </summary>
    /// <remarks>
    /// Command: SYSTem:COMMunicate:LAN:SAVE
    /// </remarks>
    public static IOutboundMessage<string> SaveNetworkLan { get; } = new ScpiMessage("SYSTem:COMMunicate:LAN:SAVE");

    /// <summary>
    /// Creates a command message to load the persisted LAN configuration from NVM into the device's
    /// runtime WiFi settings.
    /// </summary>
    /// <remarks>
    /// The inverse of <see cref="SaveNetworkLan"/>: it repopulates the runtime settings from the last
    /// saved values. Apply the loaded values to the interface with <see cref="ApplyNetworkLan"/> (or a
    /// reboot) for them to take effect on the live connection.
    /// Command: SYSTem:COMMunicate:LAN:LOAD
    /// </remarks>
    public static IOutboundMessage<string> LoadNetworkLan { get; } = new ScpiMessage("SYSTem:COMMunicate:LAN:LOAD");

    /// <summary>
    /// Creates a command message to reset the LAN configuration to firmware defaults.
    /// </summary>
    /// <remarks>
    /// Restores the factory default WiFi settings into the device's runtime settings. Persist the
    /// reset with <see cref="SaveNetworkLan"/> and/or apply it with <see cref="ApplyNetworkLan"/> for
    /// it to take effect.
    /// Command: SYSTem:COMMunicate:LAN:FACRESET
    /// </remarks>
    public static IOutboundMessage<string> FactoryResetNetworkLan { get; } = new ScpiMessage("SYSTem:COMMunicate:LAN:FACRESET");

    /// <summary>
    /// Creates a command message to set the LAN firmware update mode.
    /// </summary>
    /// <remarks>
    /// Command: SYSTem:COMMUnicate:LAN:FWUpdate
    /// </remarks>
    public static IOutboundMessage<string> SetLanFirmwareUpdateMode { get; } = new ScpiMessage("SYSTem:COMMUnicate:LAN:FWUpdate");

    /// <summary>
    /// Creates a command message to set the USB transparency mode (bypassing the SCPI console layer).
    /// </summary>
    /// <param name="enabled">True to bypass the SCPI console; false to return to it.</param>
    /// <remarks>
    /// Command: SYSTem:USB:SetTransparentMode (0|1)
    /// </remarks>
    public static IOutboundMessage<string> SetUsbTransparencyMode(bool enabled)
    {
        return new ScpiMessage($"SYSTem:USB:SetTransparentMode {(enabled ? 1 : 0)}");
    }

    /// <summary>
    /// Creates a query message to get LAN chip information including the WiFi module firmware version.
    /// </summary>
    /// <remarks>
    /// The device returns a JSON response:
    /// <c>{"ChipId":&lt;id&gt;,"FwVersion":"&lt;version&gt;","BuildDate":"&lt;date&gt;"}</c>
    /// Command: SYSTem:COMMunicate:LAN:GETChipInfo?
    /// </remarks>
    public static IOutboundMessage<string> GetLanChipInfo { get; } = new ScpiMessage("SYSTem:COMMunicate:LAN:GETChipInfo?");

    // ---------------------------------------------------------------------
    // Logging & diagnostics
    //
    // Firmware exposes a system log buffer, runtime log levels, SCPI command
    // history, the SCPI error-queue depth, and streaming/memory performance
    // counters. See the firmware wiki "SCPI Interface — Logging & Diagnostics"
    // and Device.Diagnostics.IDeviceDiagnostics for the typed wrappers.
    // ---------------------------------------------------------------------

    /// <summary>
    /// Creates a query message to read and clear the device's system log buffer.
    /// </summary>
    /// <remarks>
    /// Returns all buffered log entries as free-form text lines (one per entry) and clears the
    /// buffer as a side effect (it also resets one-shot log suppression flags). The firmware does
    /// not prefix entries with a structured level/module/timestamp; each line is the raw message.
    /// Command: SYSTem:LOG?
    /// </remarks>
    public static IOutboundMessage<string> GetSystemLog { get; } = new ScpiMessage("SYSTem:LOG?");

    /// <summary>
    /// Creates a command message to clear the device's system log buffer without reading it.
    /// </summary>
    /// <remarks>
    /// Also resets one-shot log suppression flags. The device replies with a short
    /// acknowledgement (<c>Log cleared</c>).
    /// Command: SYSTem:LOG:CLEar
    /// </remarks>
    public static IOutboundMessage<string> ClearSystemLog { get; } = new ScpiMessage("SYSTem:LOG:CLEar");

    /// <summary>
    /// Creates a command message to set the runtime log level for a single module.
    /// </summary>
    /// <param name="module">The module name (e.g. <c>STREAM</c>, <c>WIFI</c>, <c>SD</c>, <c>USB</c>, <c>SCPI</c>,
    /// <c>ADC</c>, <c>DAC</c>, <c>POWER</c>, <c>ENCODER</c>, <c>GENERAL</c>). Case-insensitive on the device.</param>
    /// <param name="level">The log level.</param>
    /// <remarks>
    /// The device echoes the applied level and the compile-time ceiling
    /// (<c>MODULE: &lt;level&gt; (ceiling &lt;ceiling&gt;)</c>); the applied level may be lower than requested
    /// when a module's ceiling is below it.
    /// Command: SYSTem:LOG:LEVel module,level
    /// </remarks>
    public static IOutboundMessage<string> SetLogLevel(string module, DeviceLogLevel level)
    {
        if (string.IsNullOrWhiteSpace(module))
        {
            throw new ArgumentException("Module name cannot be null or empty.", nameof(module));
        }

        // Reject characters that would break out of the parameter or inject a
        // second SCPI command/parameter. Module names are short alpha tokens,
        // so any of these indicates malformed input.
        if (module.IndexOfAny(new[] { '"', '\n', '\r', ';', ',', ' ', '\t' }) >= 0)
        {
            throw new ArgumentException(
                "Module name contains invalid characters. Quotes, commas, semicolons, and whitespace are not allowed.",
                nameof(module));
        }

        if (!Enum.IsDefined(level))
        {
            throw new ArgumentOutOfRangeException(nameof(level), level, "Log level must be None, Error, Info or Debug.");
        }

        return new ScpiMessage($"SYSTem:LOG:LEVel {module},{(int)level}");
    }

    /// <summary>
    /// Creates a query message that reads the runtime log level of every module.
    /// </summary>
    /// <remarks>
    /// Answers one <c>MODULE: &lt;level&gt; (ceiling &lt;ceiling&gt;)</c> line per module — the same
    /// shape <see cref="SetLogLevel"/>'s echo has today. Used to read a level back after setting it,
    /// because the firmware is dropping that echo (daqifi-nyquist-firmware#1274). The no-argument
    /// form is used rather than <c>SYSTem:LOG:LEVel? module</c> because only it reports the
    /// ceiling.
    /// Command: SYSTem:LOG:LEVel?
    /// </remarks>
    internal static IOutboundMessage<string> GetLogLevels { get; } = new ScpiMessage("SYSTem:LOG:LEVel?");

    /// <summary>
    /// Creates a query message to read the device's recent SCPI command history.
    /// </summary>
    /// <remarks>
    /// Returns the most recent commands seen on the USB interface, oldest first, prefixed with a
    /// <c>Last N commands:</c> header (or <c>No command history</c> when empty). Each command line
    /// carries an <c>&lt;n&gt;:</c> prefix counting backwards from the present — <c>1:</c> is the most
    /// recent command — so the newest entry is printed last.
    /// Command: SYSTem:LOG:CMDHistory?
    /// </remarks>
    public static IOutboundMessage<string> GetCommandHistory { get; } = new ScpiMessage("SYSTem:LOG:CMDHistory?");

    /// <summary>
    /// Creates a command message that injects a handful of test messages into the system log.
    /// </summary>
    /// <remarks>
    /// Intended for verifying the logging pipeline end to end; the device replies with a short
    /// acknowledgement (<c>Added test log messages</c>).
    /// Command: SYSTem:LOG:TEST
    /// </remarks>
    public static IOutboundMessage<string> TestSystemLog { get; } = new ScpiMessage("SYSTem:LOG:TEST");

    /// <summary>
    /// Creates a query message to read the number of entries currently in the SCPI error queue.
    /// </summary>
    /// <remarks>
    /// Non-destructive: unlike <see cref="GetSystemError"/>, this does not pop any entries.
    /// Returns a single integer.
    /// Command: SYSTem:ERRor:COUNt?
    /// </remarks>
    public static IOutboundMessage<string> GetSystemErrorCount { get; } = new ScpiMessage("SYSTem:ERRor:COUNt?");

    /// <summary>
    /// Creates a query message to read streaming performance counters.
    /// </summary>
    /// <remarks>
    /// Returns a set of <c>Key=Value</c> lines describing the current/last streaming session
    /// (e.g. <c>TotalSamplesStreamed</c>, <c>TotalBytesStreamed</c>, <c>QueueDroppedSamples</c>,
    /// per-transport dropped-byte counters, SD write metrics, and <c>TimerISRCalls</c>). The exact
    /// field set varies by firmware version.
    /// Command: SYSTem:STReam:STATS?
    /// </remarks>
    public static IOutboundMessage<string> GetStreamStats { get; } = new ScpiMessage("SYSTem:STReam:STATS?");

    /// <summary>
    /// Creates a query message to read device memory diagnostics.
    /// </summary>
    /// <remarks>
    /// Returns a set of <c>Key=Value</c> lines describing heap and pool usage (e.g. <c>HeapTotal</c>,
    /// <c>HeapFree</c>, <c>HeapUsed</c>, <c>HeapMinEverFree</c>, <c>CoherentPoolTotal</c>,
    /// <c>CoherentPoolFree</c>, and sample-pool counters). The exact field set varies by firmware version.
    /// Command: SYSTem:MEMory:FREE?
    /// </remarks>
    public static IOutboundMessage<string> GetMemoryDiagnostics { get; } = new ScpiMessage("SYSTem:MEMory:FREE?");
}