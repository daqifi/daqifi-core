using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Device.SdCard;
using Daqifi.Core.Export;
using Google.Protobuf;
using Xunit;

namespace Daqifi.Core.Tests.Device.SdCard;

/// <summary>
/// Pins what a <c>.bin</c> parse does with a frame that holds fewer analog values than the log has
/// channels (issue #1255). Firmware leaves a channel out of a frame when it has no valid sample on
/// that tick; from 3.10.0 it says which ones are there in <c>analog_in_data_mask</c>.
/// </summary>
/// <remarks>
/// Every channel has its own calibration, so a value read as another channel's comes out a
/// different number.
/// </remarks>
public sealed class SdCardShortAnalogFrameTests
{
    private const uint FullScaleCount = 1000u;

    /// <summary>AI0, AI5 and AI7, as <c>analog_in_port_enabled</c> states them.</summary>
    private const byte Ai0Ai5Ai7 = 0b1010_0001;

    private readonly List<SdCardParseProgress> _reports = new();

    private static double VoltsFor(int channel, double raw) =>
        raw / FullScaleCount * (10 + channel) * (1.5 + channel) + channel * 0.01;

    private SdCardParseOptions Options(params int[] channels) => new()
    {
        ConfigurationOverride = new SdCardDeviceConfiguration
        {
            AnalogPortCount = 16,
            DigitalPortCount = 16,
            TimestampFrequencyHz = 1000u,
            DeviceSerialNumber = null,
            DevicePartNumber = "Nq1",
            FirmwareVersion = "3.10.0",
            CalibrationValues = Enumerable.Range(0, 16).Select(ch => (1.5 + ch, ch * 0.01)).ToArray(),
            FullScaleCount = FullScaleCount,
            PortRange = Enumerable.Range(0, 16).Select(ch => 10.0 + ch).ToArray(),
            InternalScaleM = Enumerable.Repeat(1.0, 16).ToArray()
        },
        AnalogChannelNumbers = channels.Length == 0 ? null : channels,
        Progress = new SynchronousProgress<SdCardParseProgress>(_reports.Add)
    };

    private static DaqifiOutMessage Frame(uint timestamp, int[] codes, uint mask = 0, byte? digital = null)
    {
        var frame = SdCardTestFileBuilder.CreateStreamMessage(
            timestamp,
            analogIntValues: codes,
            digitalData: digital is { } port ? [port, 0x00] : null);
        frame.AnalogInDataMask = mask;
        return frame;
    }

    private static MemoryStream Log(byte? enabledMask, params DaqifiOutMessage[] frames) =>
        Log(enabledMask, 16, frames);

    private static MemoryStream Log(byte? enabledMask, uint portCount, DaqifiOutMessage[] frames)
    {
        var header = SdCardTestFileBuilder.CreateStatusMessage(analogPortNum: portCount, timestampFreq: 1000);
        if (enabledMask is { } mask)
        {
            header.AnalogInPortEnabled = ByteString.CopyFrom(mask);
        }

        var builder = new SdCardTestFileBuilder().AddMessage(header);
        foreach (var frame in frames)
        {
            builder.AddMessage(frame);
        }

        return builder.Build();
    }

    private static async Task<List<SdCardLogEntry>> ReadAllAsync(SdCardLogSession session)
    {
        var entries = new List<SdCardLogEntry>();
        await foreach (var entry in session.Samples)
        {
            entries.Add(entry);
        }

        return entries;
    }

    private async Task<List<SdCardLogEntry>> ParseAsync(MemoryStream log, SdCardParseOptions options)
    {
        using (log)
        {
            return await ReadAllAsync(await new SdCardFileParser().ParseAsync(log, "log.bin", options));
        }
    }

    private static void AssertReads(SdCardLogEntry entry, params (int Channel, int Code)[] expected)
    {
        Assert.Equal(expected.Select(e => e.Channel), entry.AnalogChannelNumbers);
        Assert.Equal(expected.Length, entry.AnalogValues.Count);
        for (var i = 0; i < expected.Length; i++)
        {
            Assert.Equal(VoltsFor(expected[i].Channel, expected[i].Code), entry.AnalogValues[i], 9);
        }
    }

    [Theory]
    [InlineData(true)]  // the header names the channels, as firmware 3.10.0 writes it
    [InlineData(false)] // the caller names them
    public async Task MaskedShortFrame_PutsEachValueOnItsOwnChannel(bool channelsInHeader)
    {
        // Bit j is the j-th enabled channel, not channel j: 0b110 is AI5 and AI7.
        var log = Log(
            channelsInHeader ? Ai0Ai5Ai7 : null,
            Frame(1000, [100, 200, 300]),
            Frame(1010, [201, 301], mask: 0b110),
            Frame(1020, [102, 302], mask: 0b101),
            Frame(1030, [103, 203, 303]));

        var entries = await ParseAsync(log, channelsInHeader ? Options() : Options(0, 5, 7));

        Assert.Equal(4, entries.Count);
        AssertReads(entries[0], (0, 100), (5, 200), (7, 300));
        AssertReads(entries[1], (5, 201), (7, 301));
        AssertReads(entries[2], (0, 102), (7, 302));
        AssertReads(entries[3], (0, 103), (5, 203), (7, 303));
        Assert.All(_reports, report => Assert.Equal(0, report.RowsSkipped));
    }

    [Fact]
    public async Task MaskedShortFrame_IsExportedUnderItsOwnColumns()
    {
        using var log = Log(Ai0Ai5Ai7, Frame(1000, [100, 200, 300]), Frame(1010, [201, 301], mask: 0b110));

        var source = (await new SdCardFileParser().ParseAsync(log, "log.bin", Options())).AsSampleSource();
        var rows = new List<SampleRow>();
        await foreach (var row in source.StreamSamplesAsync())
        {
            rows.Add(row);
        }

        var columns = source.Channels.ToDictionary(channel => channel.Key, channel => channel.ChannelName);
        rows.RemoveAll(row => columns[row.ChannelKey] == SdCardLogSampleSource.DigitalChannelName);
        Assert.Equal(["AI0", "AI5", "AI7", "AI5", "AI7"], rows.Select(row => columns[row.ChannelKey]));
        Assert.Equal(VoltsFor(5, 201), rows[3].Value, 9);
        Assert.Equal(VoltsFor(7, 301), rows[4].Value, 9);
    }

    [Fact]
    public async Task MaskedShortFrame_WithNoChannelNames_KeepsThePositionsOfAFullFrame()
    {
        // Nothing names the channels, so a full frame is AI0, AI1, AI2 by position. A short one
        // has to use the same names for the same channels.
        var log = Log(null, Frame(1000, [100, 200, 300]), Frame(1010, [201, 301], mask: 0b110));

        var entries = await ParseAsync(log, Options());

        Assert.Null(entries[0].AnalogChannelNumbers);
        AssertReads(entries[1], (1, 201), (2, 301));
    }

    [Fact]
    public async Task UnmaskedShortFrame_AssignsNothing_KeepsItsDigitalValue_AndIsCounted()
    {
        var log = Log(
            Ai0Ai5Ai7,
            Frame(1000, [100, 200, 300], digital: 0x01),
            Frame(1010, [201, 301], digital: 0x02),
            Frame(1020, [102, 202, 302], digital: 0x03));

        var entries = await ParseAsync(log, Options());

        Assert.Equal(3, entries.Count);
        Assert.Empty(entries[1].AnalogValues);
        Assert.True(entries[1].HasDigitalData);
        Assert.Equal(0x02u, entries[1].DigitalData);
        Assert.Equal(TimeSpan.FromMilliseconds(10), entries[1].Timestamp - entries[0].Timestamp);
        AssertReads(entries[2], (0, 102), (5, 202), (7, 302));
        Assert.Equal(1, _reports[^1].RowsSkipped);
    }

    [Fact]
    public async Task UnmaskedShortFrame_WithNothingElseInIt_YieldsNoEntry_AndTheClockGoesOn()
    {
        // The skipped frames carry the device counter across its 32-bit wrap. A frame that is
        // not reported must still move the clock.
        var log = Log(
            Ai0Ai5Ai7,
            Frame(uint.MaxValue - 1_500_000_000, [100, 200, 300]),
            Frame(uint.MaxValue - 100, [201, 301]),
            Frame(1_500_000_000, [102, 202, 302]));

        var entries = await ParseAsync(log, Options());

        Assert.Equal(2, entries.Count);
        AssertReads(entries[1], (0, 102), (5, 202), (7, 302));
        Assert.Equal(3_000_000_001 / 1000.0, (entries[1].Timestamp - entries[0].Timestamp).TotalSeconds, 3);
        Assert.Equal(1, _reports[^1].RowsSkipped);
    }

    [Fact]
    public async Task UnmaskedShortFrame_WhenTheCallerNamesTheChannels_AssignsNothing()
    {
        // The log of firmware before 3.10.0: no mask, and a header that does not name channels.
        var log = Log(null, Frame(1000, [100, 200, 300]), Frame(1010, [201, 301]), Frame(1020, [102, 202, 302]));

        var entries = await ParseAsync(log, Options(0, 5, 7));

        Assert.Equal(2, entries.Count);
        AssertReads(entries[0], (0, 100), (5, 200), (7, 300));
        AssertReads(entries[1], (0, 102), (5, 202), (7, 302));
        Assert.Equal(1, _reports[^1].RowsSkipped);
    }

    [Fact]
    public async Task UnmaskedFrames_WhenNothingNamesTheChannels_AreReadByPosition()
    {
        // How many values a full frame holds is not known here, so no frame can be called short.
        var log = Log(null, Frame(1000, [100, 200, 300]), Frame(1010, [101, 201]));

        var entries = await ParseAsync(log, Options());

        Assert.Equal([3, 2], entries.Select(entry => entry.AnalogValues.Count));
        Assert.All(entries, entry => Assert.Null(entry.AnalogChannelNumbers));
        Assert.Equal(0, _reports[^1].RowsSkipped);
    }

    [Theory]
    [InlineData(new[] { 201, 301 }, 0b111u)]       // three channels named, two values held
    [InlineData(new[] { 201, 301 }, 0b010u)]       // one channel named, two values held
    [InlineData(new[] { 201, 301 }, 0b1010u)]      // names a fourth enabled channel; there are three
    [InlineData(new[] { 100, 200, 300 }, 0b011u)]  // a full frame, but the mask says otherwise
    public async Task MaskThatDisagreesWithTheFrame_IsNotTrusted(int[] codes, uint mask)
    {
        var log = Log(Ai0Ai5Ai7, Frame(1000, [100, 200, 300]), Frame(1010, codes, mask, digital: 0x02));

        var entries = await ParseAsync(log, Options());

        Assert.Equal(2, entries.Count);
        Assert.Empty(entries[1].AnalogValues);
        Assert.Equal(0x02u, entries[1].DigitalData);
        Assert.Equal(1, _reports[^1].RowsSkipped);
    }

    [Fact]
    public async Task MaskedShortFrame_MergedIntoTheDigitalFrameOfItsTick_KeepsItsMask()
    {
        var log = Log(
            Ai0Ai5Ai7,
            Frame(1000, [100, 200, 300]),
            Frame(1010, [], digital: 0x02),
            Frame(1010, [201, 301], mask: 0b110));

        var entries = await ParseAsync(log, Options());

        Assert.Equal(2, entries.Count);
        AssertReads(entries[1], (5, 201), (7, 301));
        Assert.Equal(0x02u, entries[1].DigitalData);
    }

    public static TheoryData<uint[], bool, uint> LeadingMasks()
    {
        var data = new TheoryData<uint[], bool, uint>();
        foreach (var channelsInHeader in new[] { true, false })
        {
            foreach (var portCount in new[] { 0u, 16u })
            {
                data.Add([0b110], channelsInHeader, portCount);               // no AI0
                data.Add([0b101], channelsInHeader, portCount);               // no AI5
                data.Add([0b011], channelsInHeader, portCount);               // no AI7
                data.Add([0b011, 0b001, 0b010], channelsInHeader, portCount); // none has AI7
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(LeadingMasks))]
    public async Task MaskedLeadingFrames_DoNotNarrowTheLog(uint[] masks, bool channelsInHeader, uint portCount)
    {
        // The mask's last bit only says the log is at least that wide. The header's channels, or
        // failing that the first full frame, say how wide it is.
        int[] codes = [100, 200, 300];
        var frames = masks
            .Select((mask, n) => Frame(1000 + (uint)n * 10, codes.Where((_, j) => (mask & (1u << j)) != 0).ToArray(), mask))
            .Append(Frame(2000, codes))
            .ToArray();
        using var log = Log(channelsInHeader ? Ai0Ai5Ai7 : null, portCount, frames);

        var session = await new SdCardFileParser().ParseAsync(log, "log.bin", new SdCardParseOptions());
        var source = session.AsSampleSource();
        var exported = 0;
        await foreach (var row in source.StreamSamplesAsync())
        {
            exported += row.ChannelKey.EndsWith(SdCardLogSampleSource.DigitalChannelName, StringComparison.Ordinal) ? 0 : 1;
        }

        Assert.Equal(3, session.ObservedAnalogValueCount);
        Assert.Equal(frames.Sum(frame => frame.AnalogInData.Count), exported);
        Assert.Equal(0, source.UnmappedAnalogValueCount);
        Assert.Equal(0, source.DroppedAnalogColumns);
    }

    [Theory]
    [InlineData(true, false, 3)]  // the header names three channels
    [InlineData(false, false, 2)] // nothing does: two is all the scanned frames show
    [InlineData(false, true, 2)]  // the caller's list is not evidence of what the file holds
    public async Task NoFullFrameWithinTheScanLimit_TakesOnlyWhatTheFileShows(
        bool channelsInHeader, bool channelsFromCaller, int width)
    {
        using var log = Log(
            channelsInHeader ? Ai0Ai5Ai7 : null,
            Frame(1000, [100, 200], mask: 0b011),
            Frame(1010, [101, 201], mask: 0b011),
            Frame(1020, [102, 202, 302]));

        var session = await new SdCardFileParser().ParseAsync(log, "log.bin", new SdCardParseOptions
        {
            ConfigurationScanMessageLimit = 3, // the header and the two short frames
            AnalogChannelNumbers = channelsFromCaller ? [0, 5, 7] : null
        });

        Assert.Equal(width, session.ObservedAnalogValueCount);
    }

    [Fact]
    public async Task UnmaskedShortFirstFrame_DoesNotNarrowALogWhoseHeaderNamesTheChannels()
    {
        using var log = Log(Ai0Ai5Ai7, Frame(1000, [100, 200]), Frame(1010, [101, 201, 301]));

        var session = await new SdCardFileParser().ParseAsync(log, "log.bin", new SdCardParseOptions());

        Assert.Equal(3, session.ObservedAnalogValueCount);
    }

    [Theory]
    [InlineData(null, 0u)]              // a full first frame settles the width by itself
    [InlineData(Ai0Ai5Ai7, 0b011u)]     // a short one does when the header names the channels
    public async Task WidthSettledByTheFirstFrame_ReadsNoFurther(byte? enabledMask, uint mask)
    {
        var first = Frame(1000, mask == 0 ? [100, 200, 300] : [100, 200], mask);
        using var leading = Log(enabledMask, first);
        using var log = new CountingStream(
            Log(enabledMask, [first, .. Enumerable.Range(1, 200).Select(n => Frame(1000 + (uint)n * 10, [1, 2, 3]))]).ToArray());

        await new SdCardFileParser().ParseAsync(log, "log.bin", new SdCardParseOptions { BufferSize = 1 });

        Assert.Equal(leading.Length, log.BytesRead);
    }

    [Fact]
    public async Task ForwardOnlyStream_ReportsTheSkippedFramesOnEveryEnumeration()
    {
        // This stream is decoded before the channels are known, so the count can only come later.
        using var log = Log(Ai0Ai5Ai7, Frame(1000, [100, 200, 300]), Frame(1010, [201, 301]));
        using var forwardOnly = new ForwardOnlyStream(log.ToArray());

        var session = await new SdCardFileParser().ParseAsync(forwardOnly, "log.bin", Options());
        var read = _reports[^1];

        for (var pass = 0; pass < 2; pass++)
        {
            _reports.Clear();
            Assert.Single(await ReadAllAsync(session));
            Assert.Equal(read with { RowsSkipped = 1 }, Assert.Single(_reports));
        }
    }

    private sealed class CountingStream(byte[] bytes) : MemoryStream(bytes)
    {
        public long BytesRead { get; private set; }

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            var read = await base.ReadAsync(buffer, offset, count, cancellationToken);
            BytesRead += read;
            return read;
        }
    }

    private sealed class ForwardOnlyStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;
    }
}
