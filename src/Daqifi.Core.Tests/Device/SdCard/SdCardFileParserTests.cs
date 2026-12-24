using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Device.SdCard;
using Google.Protobuf;
using Xunit;

namespace Daqifi.Core.Tests.Device.SdCard;

public class SdCardFileParserTests
{
    private readonly SdCardFileParser _parser = new();

    #region Status + Stream messages

    [Fact]
    public async Task ParseAsync_WithStatusAndStreamMessages_ExtractsConfigAndSamples()
    {
        // Arrange
        var builder = new SdCardTestFileBuilder()
            .AddMessage(SdCardTestFileBuilder.CreateStatusMessage(
                analogPortNum: 4,
                digitalPortNum: 2,
                timestampFreq: 50_000_000,
                firmwareRevision: "2.1.0",
                partNumber: "Nyquist1",
                serialNumber: 99999))
            .AddMessage(SdCardTestFileBuilder.CreateStreamMessage(
                timestamp: 1000,
                analogFloatValues: new[] { 1.1f, 2.2f, 3.3f, 4.4f },
                digitalData: new byte[] { 0x0F }))
            .AddMessage(SdCardTestFileBuilder.CreateStreamMessage(
                timestamp: 51_000_000, // 1 second later at 50 MHz
                analogFloatValues: new[] { 5.5f, 6.6f, 7.7f, 8.8f },
                digitalData: new byte[] { 0xF0 }));

        using var stream = builder.Build();

        // Act
        var session = await _parser.ParseAsync(stream, "log_20240115_103000.bin");

        // Assert — config
        Assert.NotNull(session.DeviceConfig);
        Assert.Equal(4, session.DeviceConfig.AnalogPortCount);
        Assert.Equal(2, session.DeviceConfig.DigitalPortCount);
        Assert.Equal(50_000_000u, session.DeviceConfig.TimestampFrequencyHz);
        Assert.Equal("2.1.0", session.DeviceConfig.FirmwareVersion);
        Assert.Equal("Nyquist1", session.DeviceConfig.DevicePartNumber);
        Assert.Equal("99999", session.DeviceConfig.DeviceSerialNumber);

        // Assert — samples
        var samples = await ToListAsync(session.Samples);
        Assert.Equal(2, samples.Count);

        Assert.Equal(4, samples[0].AnalogValues.Count);
        Assert.InRange(samples[0].AnalogValues[0], 1.09, 1.11);
        Assert.Equal(0x0Fu, samples[0].DigitalData);

        Assert.Equal(4, samples[1].AnalogValues.Count);
        Assert.InRange(samples[1].AnalogValues[0], 5.49, 5.51);
        Assert.Equal(0xF0u, samples[1].DigitalData);

        // Second sample should be ~1 second after the first
        var timeDiff = (samples[1].Timestamp - samples[0].Timestamp).TotalSeconds;
        Assert.InRange(timeDiff, 0.9, 1.1);
    }

    #endregion

    #region Stream data only (no status message)

    [Fact]
    public async Task ParseAsync_WithStreamDataOnly_ReturnsNullDeviceConfig()
    {
        // Arrange
        var builder = new SdCardTestFileBuilder()
            .AddMessage(SdCardTestFileBuilder.CreateStreamMessage(
                timestamp: 5000,
                analogFloatValues: new[] { 1.0f, 2.0f }))
            .AddMessage(SdCardTestFileBuilder.CreateStreamMessage(
                timestamp: 10000,
                analogFloatValues: new[] { 3.0f, 4.0f }));

        using var stream = builder.Build();

        // Act
        var session = await _parser.ParseAsync(stream, "data.bin");

        // Assert
        Assert.Null(session.DeviceConfig);

        var samples = await ToListAsync(session.Samples);
        Assert.Equal(2, samples.Count);
        Assert.Equal(2, samples[0].AnalogValues.Count);
        Assert.InRange(samples[0].AnalogValues[0], 0.99, 1.01);
    }

    #endregion

    #region Config scanning from stream messages

    [Fact]
    public async Task ParseAsync_WithConfigFieldsInStreamMessages_ExtractsConfig()
    {
        // Arrange — no dedicated status message, but streaming messages include TimestampFreq
        var msg1 = SdCardTestFileBuilder.CreateStreamMessage(
            timestamp: 100_000_000,
            analogFloatValues: new[] { 1.0f, 2.0f });
        msg1.TimestampFreq = 50_000_000; // 50 MHz clock embedded in stream message

        var msg2 = SdCardTestFileBuilder.CreateStreamMessage(
            timestamp: 150_000_000, // 1 second later at 50 MHz
            analogFloatValues: new[] { 3.0f, 4.0f });

        var builder = new SdCardTestFileBuilder()
            .AddMessage(msg1)
            .AddMessage(msg2);

        using var stream = builder.Build();

        // Act
        var session = await _parser.ParseAsync(stream, "log_20240115_103000.bin");

        // Assert — config should be extracted from scanning
        Assert.NotNull(session.DeviceConfig);
        Assert.Equal(50_000_000u, session.DeviceConfig.TimestampFrequencyHz);

        // Timestamps should be properly reconstructed (not all the same)
        var samples = await ToListAsync(session.Samples);
        Assert.Equal(2, samples.Count);
        var timeDiff = (samples[1].Timestamp - samples[0].Timestamp).TotalSeconds;
        Assert.InRange(timeDiff, 0.9, 1.1); // ~1 second apart
    }

    [Fact]
    public async Task ParseAsync_WithFirstStreamMessageContainingConfig_DoesNotSkipFirstSample()
    {
        // Arrange — first stream message carries config fields and sample data
        var msg1 = SdCardTestFileBuilder.CreateStreamMessage(
            timestamp: 100_000_000,
            analogFloatValues: new[] { 1.0f, 2.0f });
        msg1.TimestampFreq = 50_000_000;
        msg1.AnalogInPortNum = 2; // Embedded config field in stream message

        var msg2 = SdCardTestFileBuilder.CreateStreamMessage(
            timestamp: 150_000_000, // 1 second later at 50 MHz
            analogFloatValues: new[] { 3.0f, 4.0f });

        var builder = new SdCardTestFileBuilder()
            .AddMessage(msg1)
            .AddMessage(msg2);

        using var stream = builder.Build();

        // Act
        var session = await _parser.ParseAsync(stream, "embedded_config_first_message.bin");

        // Assert — first message should still be treated as a stream sample
        Assert.NotNull(session.DeviceConfig);
        Assert.Equal(2, session.DeviceConfig.AnalogPortCount);
        Assert.Equal(50_000_000u, session.DeviceConfig.TimestampFrequencyHz);

        var samples = await ToListAsync(session.Samples);
        Assert.Equal(2, samples.Count);
        Assert.InRange(samples[0].AnalogValues[0], 0.99, 1.01);
        Assert.InRange(samples[1].AnalogValues[0], 2.99, 3.01);

        var timeDiff = (samples[1].Timestamp - samples[0].Timestamp).TotalSeconds;
        Assert.InRange(timeDiff, 0.9, 1.1);
    }

    [Fact]
    public async Task ParseAsync_WithConfigScatteredAcrossMessages_MergesConfig()
    {
        // Arrange — config fields spread across different messages
        var msg1 = SdCardTestFileBuilder.CreateStreamMessage(
            timestamp: 1000,
            analogFloatValues: new[] { 1.0f });
        msg1.TimestampFreq = 80_000_000;
        msg1.DeviceSn = 123456789;

        var msg2 = SdCardTestFileBuilder.CreateStreamMessage(
            timestamp: 2000,
            analogFloatValues: new[] { 2.0f });
        msg2.DevicePn = "Nyquist1";
        msg2.DeviceFwRev = "3.2.0";

        var builder = new SdCardTestFileBuilder()
            .AddMessage(msg1)
            .AddMessage(msg2);

        using var stream = builder.Build();

        // Act
        var session = await _parser.ParseAsync(stream, "scattered.bin");

        // Assert — config merges fields from all messages
        Assert.NotNull(session.DeviceConfig);
        Assert.Equal(80_000_000u, session.DeviceConfig.TimestampFrequencyHz);
        Assert.Equal("123456789", session.DeviceConfig.DeviceSerialNumber);
        Assert.Equal("Nyquist1", session.DeviceConfig.DevicePartNumber);
        Assert.Equal("3.2.0", session.DeviceConfig.FirmwareVersion);
    }

    [Fact]
    public async Task ParseAsync_WithStatusMessageMissingTimestampFreq_FillsFromScan()
    {
        // Arrange — status message has port counts but no TimestampFreq,
        // a later stream message has TimestampFreq
        var statusMsg = new DaqifiOutMessage
        {
            AnalogInPortNum = 4,
            DigitalPortNum = 2
        };

        var streamMsg = SdCardTestFileBuilder.CreateStreamMessage(
            timestamp: 100_000_000,
            analogFloatValues: new[] { 1.0f, 2.0f, 3.0f, 4.0f });
        streamMsg.TimestampFreq = 50_000_000;

        var builder = new SdCardTestFileBuilder()
            .AddMessage(statusMsg)
            .AddMessage(streamMsg);

        using var stream = builder.Build();

        // Act
        var session = await _parser.ParseAsync(stream, "partial_status.bin");

        // Assert — merged config has both port counts and timestamp freq
        Assert.NotNull(session.DeviceConfig);
        Assert.Equal(4, session.DeviceConfig.AnalogPortCount);
        Assert.Equal(2, session.DeviceConfig.DigitalPortCount);
        Assert.Equal(50_000_000u, session.DeviceConfig.TimestampFrequencyHz);
    }

    [Fact]
    public async Task ParseAsync_WithStatusMessageEmptyStrings_FillsFromScannedConfig()
    {
        // Arrange — status message has empty string fields, later stream message has values
        var statusMsg = new DaqifiOutMessage
        {
            AnalogInPortNum = 4,
            DigitalPortNum = 2,
            DevicePn = string.Empty,
            DeviceFwRev = string.Empty
        };

        var streamMsg = SdCardTestFileBuilder.CreateStreamMessage(
            timestamp: 100_000_000,
            analogFloatValues: new[] { 1.0f, 2.0f, 3.0f, 4.0f });
        streamMsg.TimestampFreq = 50_000_000;
        streamMsg.DevicePn = "Nyquist1";
        streamMsg.DeviceFwRev = "3.2.0";

        var builder = new SdCardTestFileBuilder()
            .AddMessage(statusMsg)
            .AddMessage(streamMsg);

        using var stream = builder.Build();

        // Act
        var session = await _parser.ParseAsync(stream, "empty_status_strings.bin");

        // Assert — merge should treat empty strings as missing values
        Assert.NotNull(session.DeviceConfig);
        Assert.Equal("Nyquist1", session.DeviceConfig.DevicePartNumber);
        Assert.Equal("3.2.0", session.DeviceConfig.FirmwareVersion);
    }

    [Fact]
    public async Task ParseAsync_WithFallbackTimestampFrequency_ReconstructsTimestamps()
    {
        // Arrange — no config at all, but messages have valid timestamps
        // Simulate device firmware that doesn't include TimestampFreq
        var builder = new SdCardTestFileBuilder()
            .AddMessage(SdCardTestFileBuilder.CreateStreamMessage(
                timestamp: 100_000_000,
                analogFloatValues: new[] { 1.0f }))
            .AddMessage(SdCardTestFileBuilder.CreateStreamMessage(
                timestamp: 105_000_000, // 5M ticks later = 0.1s at 50 MHz
                analogFloatValues: new[] { 2.0f }))
            .AddMessage(SdCardTestFileBuilder.CreateStreamMessage(
                timestamp: 110_000_000, // 10M ticks later = 0.2s at 50 MHz
                analogFloatValues: new[] { 3.0f }));

        using var stream = builder.Build();

        var options = new SdCardParseOptions
        {
            FallbackTimestampFrequencyHz = 50_000_000, // 50 MHz fallback
            SessionStartTime = new DateTime(2024, 6, 15, 12, 0, 0, DateTimeKind.Utc)
        };

        // Act
        var session = await _parser.ParseAsync(stream, "no_config.bin", options);

        // Assert — no config in file but timestamps should work via fallback
        var samples = await ToListAsync(session.Samples);
        Assert.Equal(3, samples.Count);

        // First sample at base time
        Assert.Equal(options.SessionStartTime.Value, samples[0].Timestamp);

        // Second sample ~0.1s later
        var diff1 = (samples[1].Timestamp - samples[0].Timestamp).TotalSeconds;
        Assert.InRange(diff1, 0.09, 0.11);

        // Third sample ~0.2s from first
        var diff2 = (samples[2].Timestamp - samples[0].Timestamp).TotalSeconds;
        Assert.InRange(diff2, 0.19, 0.21);
    }

    [Fact]
    public async Task ParseAsync_WithFallbackTimestampFrequency_FileFrequencyTakesPrecedence()
    {
        // Arrange — file has TimestampFreq, so fallback should be ignored
        var builder = new SdCardTestFileBuilder()
            .AddMessage(SdCardTestFileBuilder.CreateStatusMessage(timestampFreq: 50_000_000))
            .AddMessage(SdCardTestFileBuilder.CreateStreamMessage(
                timestamp: 100_000_000,
                analogFloatValues: new[] { 1.0f }))
            .AddMessage(SdCardTestFileBuilder.CreateStreamMessage(
                timestamp: 150_000_000, // 1 second at 50 MHz
                analogFloatValues: new[] { 2.0f }));

        using var stream = builder.Build();

        var options = new SdCardParseOptions
        {
            FallbackTimestampFrequencyHz = 1_000_000, // Different frequency — should be ignored
            SessionStartTime = new DateTime(2024, 6, 15, 12, 0, 0, DateTimeKind.Utc)
        };

        // Act
        var session = await _parser.ParseAsync(stream, "has_config.bin", options);

        // Assert — should use file's 50 MHz, not fallback's 1 MHz
        var samples = await ToListAsync(session.Samples);
        Assert.Equal(2, samples.Count);
        var diff = (samples[1].Timestamp - samples[0].Timestamp).TotalSeconds;
        Assert.InRange(diff, 0.9, 1.1); // 1 second at 50 MHz, not 50 seconds at 1 MHz
    }

    #endregion

    #region Empty file

    [Fact]
    public async Task ParseAsync_WithEmptyFile_ReturnsEmptySession()
    {
        // Arrange
        using var stream = new MemoryStream(Array.Empty<byte>());

        // Act
        var session = await _parser.ParseAsync(stream, "empty.bin");

        // Assert
        Assert.Null(session.DeviceConfig);
        Assert.Equal("empty.bin", session.FileName);

        var samples = await ToListAsync(session.Samples);
        Assert.Empty(samples);
    }

    #endregion

    #region Truncated file

    [Fact]
    public async Task ParseAsync_WithTruncatedFile_ReturnsPartialResults()
    {
        // Arrange — write one good message, then truncated data
        var builder = new SdCardTestFileBuilder()
            .AddMessage(SdCardTestFileBuilder.CreateStreamMessage(
                timestamp: 1000,
                analogFloatValues: new[] { 1.0f, 2.0f }))
            .AddRawBytes(new byte[] { 0x08, 0xFF, 0xFF }); // incomplete varint + partial payload

        using var stream = builder.Build();

        // Act
        var session = await _parser.ParseAsync(stream, "truncated.bin");

        // Assert — should get at least the first valid message
        var samples = await ToListAsync(session.Samples);
        Assert.True(samples.Count >= 1);
        Assert.InRange(samples[0].AnalogValues[0], 0.99, 1.01);
    }

    #endregion

    #region End-of-file marker

    [Fact]
    public async Task ParseAsync_WithEndOfFileMarker_StripsMarkerAndParsesSamples()
    {
        // Arrange
        var builder = new SdCardTestFileBuilder()
            .AddMessage(SdCardTestFileBuilder.CreateStreamMessage(
                timestamp: 5000,
                analogFloatValues: new[] { 3.14f }))
            .AddRawBytes(Encoding.ASCII.GetBytes("__END_OF_FILE__"));

        using var stream = builder.Build();

        // Act
        var session = await _parser.ParseAsync(stream, "usb_transfer.bin");

        // Assert
        var samples = await ToListAsync(session.Samples);
        Assert.Single(samples);
        Assert.InRange(samples[0].AnalogValues[0], 3.13, 3.15);
    }

    #endregion

    #region Timestamp reconstruction

    [Fact]
    public async Task ParseAsync_WithTimestampFrequency_ReconstructsAbsoluteTimestamps()
    {
        // Arrange — 50 MHz clock, so 50_000_000 ticks = 1 second
        var builder = new SdCardTestFileBuilder()
            .AddMessage(SdCardTestFileBuilder.CreateStatusMessage(timestampFreq: 50_000_000))
            .AddMessage(SdCardTestFileBuilder.CreateStreamMessage(
                timestamp: 100_000_000,
                analogFloatValues: new[] { 1.0f }))
            .AddMessage(SdCardTestFileBuilder.CreateStreamMessage(
                timestamp: 150_000_000, // 1 second later
                analogFloatValues: new[] { 2.0f }))
            .AddMessage(SdCardTestFileBuilder.CreateStreamMessage(
                timestamp: 200_000_000, // 2 seconds from first
                analogFloatValues: new[] { 3.0f }));

        using var stream = builder.Build();

        var options = new SdCardParseOptions
        {
            SessionStartTime = new DateTime(2024, 6, 15, 12, 0, 0, DateTimeKind.Utc)
        };

        // Act
        var session = await _parser.ParseAsync(stream, "log_20240615_120000.bin", options);

        // Assert
        var samples = await ToListAsync(session.Samples);
        Assert.Equal(3, samples.Count);

        // First sample anchored at session start time
        Assert.Equal(options.SessionStartTime.Value, samples[0].Timestamp);

        // Second sample 1 second later
        var diff1 = (samples[1].Timestamp - samples[0].Timestamp).TotalSeconds;
        Assert.InRange(diff1, 0.99, 1.01);

        // Third sample 2 seconds after first
        var diff2 = (samples[2].Timestamp - samples[0].Timestamp).TotalSeconds;
        Assert.InRange(diff2, 1.99, 2.01);
    }

    [Fact]
    public async Task ParseAsync_WithDigitalMessageStampedBeforeTheAnalogMessageAheadOfIt_KeepsTheTimeline()
    {
        // Arrange — 42 MHz clock, 100 Hz. Firmware 3.9.1 with three ticks waiting writes the analog
        // samples first, and then the digital samples it had left, each with its own older stamp.
        await AssertElapsedMillisecondsAsync(
            [
                CreateFrame(100, analog: true, digital: true),
                CreateFrame(420_100, analog: true),
                CreateFrame(840_100, analog: true),
                CreateFrame(420_520, digital: true), // read 10 us after its tick
                CreateFrame(840_520, digital: true),
                CreateFrame(1_260_100, analog: true, digital: true)
            ],
            [0, 10, 20, 10.01, 20.01, 30]);
    }

    [Fact]
    public async Task ParseAsync_WithCounterWraparound_KeepsTimeMovingForward()
    {
        // Arrange — the 32-bit counter goes past its maximum twice: between two messages of the
        // same kind, and between an analog message and a digital-only one.
        await AssertElapsedMillisecondsAsync(
            [
                CreateFrame(uint.MaxValue - 419_999, analog: true),
                CreateFrame(0x0000_0001, analog: true),
                CreateFrame(2_520_000_001, analog: true), // 60 s, more than half a turn
                CreateFrame(uint.MaxValue - 419_999, analog: true),
                CreateFrame(0x0000_0001, digital: true)
            ],
            [0, 10, 60_010, 102_261.126, 102_271.126]);
    }

    private static DaqifiOutMessage CreateFrame(uint timestamp, bool analog = false, bool digital = false) =>
        SdCardTestFileBuilder.CreateStreamMessage(
            timestamp,
            analogFloatValues: analog ? [1.0f] : null,
            digitalData: digital ? [0x01] : null);

    private async Task AssertElapsedMillisecondsAsync(DaqifiOutMessage[] frames, double[] expected)
    {
        var start = new DateTime(2024, 6, 15, 12, 0, 0, DateTimeKind.Utc);
        var builder = new SdCardTestFileBuilder()
            .AddMessage(SdCardTestFileBuilder.CreateStatusMessage(timestampFreq: 42_000_000));
        foreach (var frame in frames)
        {
            builder.AddMessage(frame);
        }

        using var stream = builder.Build();

        // Act
        var session = await _parser.ParseAsync(
            stream, "log.bin", new SdCardParseOptions { SessionStartTime = start });

        // Assert
        var samples = await ToListAsync(session.Samples);
        Assert.Equal(expected, samples.Select(s => Math.Round((s.Timestamp - start).TotalMilliseconds, 3)));
    }

    #endregion

    #region Progress reporting

    [Fact]
    public async Task ParseAsync_ReportsProgressMonotonically()
    {
        // Arrange
        var builder = new SdCardTestFileBuilder();
        for (var i = 0; i < 10; i++)
        {
            builder.AddMessage(SdCardTestFileBuilder.CreateStreamMessage(
                timestamp: (uint)(i * 1000),
                analogFloatValues: new[] { (float)i }));
        }

        using var stream = builder.Build();

        var progressReports = new List<SdCardParseProgress>();
        var options = new SdCardParseOptions
        {
            Progress = new SynchronousProgress<SdCardParseProgress>(p => progressReports.Add(p))
        };

        // Act
        var session = await _parser.ParseAsync(stream, "progress.bin", options);
        // Enumerate samples to force full parse
        await ToListAsync(session.Samples);

        // Assert — at least one progress report
        Assert.NotEmpty(progressReports);

        // BytesRead should be non-decreasing
        for (var i = 1; i < progressReports.Count; i++)
        {
            Assert.True(progressReports[i].BytesRead >= progressReports[i - 1].BytesRead,
                $"BytesRead decreased at index {i}: {progressReports[i].BytesRead} < {progressReports[i - 1].BytesRead}");
        }
    }

    #endregion

    #region ParseFileAsync convenience method

    [Fact]
    public async Task ParseFileAsync_ParsesLocalFile()
    {
        // Arrange — write a temp file
        var builder = new SdCardTestFileBuilder()
            .AddMessage(SdCardTestFileBuilder.CreateStatusMessage(timestampFreq: 1_000_000))
            .AddMessage(SdCardTestFileBuilder.CreateStreamMessage(
                timestamp: 500,
                analogFloatValues: new[] { 42.0f }));

        // Use a unique temp directory so parallel multi-TFM test runs don't share the same path
        var tempDir = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        Directory.CreateDirectory(tempDir);
        var tempPath = Path.Combine(tempDir, "log_20240115_103000.bin");
        try
        {
            await File.WriteAllBytesAsync(tempPath, builder.Build().ToArray());

            // Act
            var session = await _parser.ParseFileAsync(tempPath);

            // Assert
            Assert.Equal("log_20240115_103000.bin", session.FileName);
            Assert.NotNull(session.CreatedDate);
            Assert.Equal(new DateTime(2024, 1, 15, 10, 30, 0), session.CreatedDate);
            Assert.NotNull(session.DeviceConfig);

            var samples = await ToListAsync(session.Samples);
            Assert.Single(samples);
            Assert.InRange(samples[0].AnalogValues[0], 41.99, 42.01);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    #endregion

    #region Analog int data fallback

    [Fact]
    public async Task ParseAsync_WithIntAnalogData_NoCalibration_ReturnsRawValues()
    {
        // Arrange — no calibration data, so raw ADC values are returned as-is
        var builder = new SdCardTestFileBuilder()
            .AddMessage(SdCardTestFileBuilder.CreateStreamMessage(
                timestamp: 1000,
                analogIntValues: new[] { 100, 200, 300 }));

        using var stream = builder.Build();

        // Act
        var session = await _parser.ParseAsync(stream, "int_data.bin");

        // Assert
        var samples = await ToListAsync(session.Samples);
        Assert.Single(samples);
        Assert.Equal(3, samples[0].AnalogValues.Count);
        Assert.Equal(100.0, samples[0].AnalogValues[0]);
        Assert.Equal(200.0, samples[0].AnalogValues[1]);
        Assert.Equal(300.0, samples[0].AnalogValues[2]);
    }

    [Fact]
    public async Task ParseAsync_WithIntAnalogData_AndCalibration_ScalesValues()
    {
        // Arrange — status message provides calibration, resolution, port range, and internal scale
        var statusMsg = SdCardTestFileBuilder.CreateStatusMessage();
        statusMsg.AnalogInRes = 65535;
        statusMsg.AnalogInPortRange.AddRange(new[] { 1.0f, 1.0f });
        statusMsg.AnalogInIntScaleM.AddRange(new[] { 1.0f, 1.0f });
        statusMsg.AnalogInCalM.AddRange(new[] { 1.0f, 2.0f });
        statusMsg.AnalogInCalB.AddRange(new[] { 0.0f, 0.1f });

        var builder = new SdCardTestFileBuilder()
            .AddMessage(statusMsg)
            .AddMessage(SdCardTestFileBuilder.CreateStreamMessage(
                timestamp: 1000,
                analogIntValues: new[] { 32768, 32768 }));

        using var stream = builder.Build();

        // Act
        var session = await _parser.ParseAsync(stream, "scaled.bin");

        // Assert
        var samples = await ToListAsync(session.Samples);
        Assert.Single(samples);
        Assert.Equal(2, samples[0].AnalogValues.Count);

        // Channel 0: 32768/65535 * 1.0 * 1.0 * 1.0 + 0.0 ≈ 0.50001
        Assert.InRange(samples[0].AnalogValues[0], 0.499, 0.501);

        // Channel 1: 32768/65535 * 1.0 * 2.0 * 1.0 + 0.1 ≈ 1.1000
        Assert.InRange(samples[0].AnalogValues[1], 1.099, 1.101);
    }

    [Fact]
    public async Task ParseAsync_WithNonUnityIntScaleAndOffset_DoesNotScaleTheOffset()
    {
        // daqifi-core#387: calB is an offset in volts, added after the internal scale factor —
        // the SD path must agree with AnalogChannel.GetScaledValue and with the firmware.
        var statusMsg = SdCardTestFileBuilder.CreateStatusMessage();
        statusMsg.AnalogInRes = 65535;
        statusMsg.AnalogInPortRange.AddRange(new[] { 1.0f });
        statusMsg.AnalogInIntScaleM.AddRange(new[] { 2.0f });
        statusMsg.AnalogInCalM.AddRange(new[] { 1.0f });
        statusMsg.AnalogInCalB.AddRange(new[] { 0.1f });

        var builder = new SdCardTestFileBuilder()
            .AddMessage(statusMsg)
            .AddMessage(SdCardTestFileBuilder.CreateStreamMessage(
                timestamp: 1000,
                analogIntValues: new[] { 32768 }));

        using var stream = builder.Build();

        var session = await _parser.ParseAsync(stream, "scaled-offset.bin");
        var samples = await ToListAsync(session.Samples);

        // Correct:  32768/65535 * 1.0 * 1.0 * 2.0 + 0.1 ≈ 1.10002
        // Old (bug): (32768/65535 * 1.0 * 1.0 + 0.1) * 2.0 ≈ 1.20002
        Assert.Single(samples);
        Assert.InRange(samples[0].AnalogValues[0], 1.0999, 1.1001);
    }

    [Fact]
    public async Task ParseAsync_WithIntAnalogData_ScannedCalibration_ScalesValues()
    {
        // Arrange — calibration embedded in stream messages, no dedicated status
        var msg1 = SdCardTestFileBuilder.CreateStreamMessage(
            timestamp: 1000,
            analogIntValues: new[] { 0 });
        msg1.AnalogInRes = 65535;
        msg1.AnalogInPortRange.AddRange(new[] { 1.0f });
        msg1.AnalogInIntScaleM.AddRange(new[] { 1.0f });
        msg1.AnalogInCalM.AddRange(new[] { 1.0f });
        msg1.AnalogInCalB.AddRange(new[] { 0.5f }); // offset of 0.5

        var builder = new SdCardTestFileBuilder()
            .AddMessage(msg1);

        using var stream = builder.Build();

        // Act
        var session = await _parser.ParseAsync(stream, "scanned_cal.bin");

        // Assert — raw 0, scaled to calB: (0/65535 * 1.0 * 1.0 + 0.5) * 1.0 = 0.5
        var samples = await ToListAsync(session.Samples);
        Assert.Single(samples);
        Assert.InRange(samples[0].AnalogValues[0], 0.499, 0.501);
    }

    #endregion

    #region Per-channel timestamps

    [Fact]
    public async Task ParseAsync_WithAnalogTimestamps_PreservesPerChannelTimestamps()
    {
        // Arrange
        var builder = new SdCardTestFileBuilder()
            .AddMessage(SdCardTestFileBuilder.CreateStreamMessage(
                timestamp: 1000,
                analogFloatValues: new[] { 1.0f, 2.0f },
                analogTimestamps: new uint[] { 900, 1100 }));

        using var stream = builder.Build();

        // Act
        var session = await _parser.ParseAsync(stream, "ts.bin");

        // Assert
        var samples = await ToListAsync(session.Samples);
        Assert.Single(samples);
        Assert.NotNull(samples[0].AnalogTimestamps);
        Assert.Equal(2, samples[0].AnalogTimestamps!.Count);
        Assert.Equal(900u, samples[0].AnalogTimestamps![0]);
        Assert.Equal(1100u, samples[0].AnalogTimestamps![1]);
    }

    #endregion

    #region Filename date parsing

    [Fact]
    public async Task ParseAsync_WithLogFilename_ExtractsDateFromFilename()
    {
        // Arrange
        using var stream = new MemoryStream(Array.Empty<byte>());

        // Act
        var session = await _parser.ParseAsync(stream, "log_20240320_153045.bin");

        // Assert
        Assert.NotNull(session.CreatedDate);
        Assert.Equal(new DateTime(2024, 3, 20, 15, 30, 45), session.CreatedDate);
    }

    [Fact]
    public async Task ParseAsync_WithSessionStartTimeOverride_UsesOverride()
    {
        // Arrange
        using var stream = new MemoryStream(Array.Empty<byte>());
        var overrideTime = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var options = new SdCardParseOptions { SessionStartTime = overrideTime };

        // Act
        var session = await _parser.ParseAsync(stream, "log_20240320_153045.bin", options);

        // Assert — override takes precedence over filename
        Assert.Equal(overrideTime, session.CreatedDate);
    }

    #endregion

    #region Calibration extraction

    [Fact]
    public async Task ParseAsync_WithCalibrationData_ExtractsCalibrationValues()
    {
        // Arrange
        var statusMsg = SdCardTestFileBuilder.CreateStatusMessage();
        statusMsg.AnalogInCalM.AddRange(new[] { 1.0f, 1.1f, 1.2f });
        statusMsg.AnalogInCalB.AddRange(new[] { 0.0f, 0.01f, 0.02f });

        var builder = new SdCardTestFileBuilder()
            .AddMessage(statusMsg)
            .AddMessage(SdCardTestFileBuilder.CreateStreamMessage(
                timestamp: 1000,
                analogFloatValues: new[] { 1.0f }));

        using var stream = builder.Build();

        // Act
        var session = await _parser.ParseAsync(stream, "cal.bin");

        // Assert
        Assert.NotNull(session.DeviceConfig);
        Assert.NotNull(session.DeviceConfig.CalibrationValues);
        Assert.Equal(3, session.DeviceConfig.CalibrationValues!.Count);
        Assert.Equal(1.0, session.DeviceConfig.CalibrationValues![0].Slope, 2);
        Assert.Equal(0.01, session.DeviceConfig.CalibrationValues![1].Offset, 4);
    }

    #endregion

    #region Cancellation

    [Fact]
    public async Task ParseAsync_WithCancelledToken_ThrowsOperationCancelled()
    {
        // Arrange
        var builder = new SdCardTestFileBuilder()
            .AddMessage(SdCardTestFileBuilder.CreateStreamMessage(
                timestamp: 1000,
                analogFloatValues: new[] { 1.0f }));

        using var stream = builder.Build();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        // Act & Assert
        await Assert.ThrowsAsync<OperationCanceledException>(
            () => _parser.ParseAsync(stream, "cancelled.bin", ct: cts.Token));
    }

    #endregion

    #region Digital-only data

    [Fact]
    public async Task ParseAsync_WithDigitalOnlyData_ParsesCorrectly()
    {
        // Arrange — standalone digital-only message (no analog at all)
        var builder = new SdCardTestFileBuilder()
            .AddMessage(SdCardTestFileBuilder.CreateStreamMessage(
                timestamp: 1000,
                digitalData: new byte[] { 0xAB, 0xCD }));

        using var stream = builder.Build();

        // Act
        var session = await _parser.ParseAsync(stream, "digital.bin");

        // Assert
        var samples = await ToListAsync(session.Samples);
        Assert.Single(samples);
        Assert.Empty(samples[0].AnalogValues);
        Assert.Equal(0xCDABu, samples[0].DigitalData); // little-endian
    }

    [Fact]
    public async Task ParseAsync_WithPairedAnalogAndDigitalMessages_MergesIntoSingleEntry()
    {
        // Arrange — device sends analog+digital then digital-only at same timestamp
        var builder = new SdCardTestFileBuilder()
            .AddMessage(SdCardTestFileBuilder.CreateStreamMessage(
                timestamp: 1000,
                analogFloatValues: new[] { 1.0f, 2.0f }))
            .AddMessage(SdCardTestFileBuilder.CreateStreamMessage(
                timestamp: 1000,
                digitalData: new byte[] { 0x0F }));

        using var stream = builder.Build();

        // Act
        var session = await _parser.ParseAsync(stream, "paired.bin");

        // Assert — both messages merged into one entry
        var samples = await ToListAsync(session.Samples);
        Assert.Single(samples);
        Assert.Equal(2, samples[0].AnalogValues.Count);
        Assert.InRange(samples[0].AnalogValues[0], 0.99, 1.01);
        Assert.Equal(0x0Fu, samples[0].DigitalData);
    }

    [Fact]
    public async Task ParseAsync_WithSeparateAnalogAndDigitalAtDifferentTimestamps_YieldsBoth()
    {
        // Arrange — analog and digital at different timestamps are separate entries
        var builder = new SdCardTestFileBuilder()
            .AddMessage(SdCardTestFileBuilder.CreateStreamMessage(
                timestamp: 1000,
                analogFloatValues: new[] { 1.0f }))
            .AddMessage(SdCardTestFileBuilder.CreateStreamMessage(
                timestamp: 2000,
                digitalData: new byte[] { 0xFF }));

        using var stream = builder.Build();

        // Act
        var session = await _parser.ParseAsync(stream, "separate.bin");

        // Assert — two separate entries
        var samples = await ToListAsync(session.Samples);
        Assert.Equal(2, samples.Count);
        Assert.Single(samples[0].AnalogValues);
        Assert.Empty(samples[1].AnalogValues);
        Assert.Equal(0xFFu, samples[1].DigitalData);
    }

    #endregion

    #region Same-timestamp frames

    /// <summary>
    /// One same-timestamp scenario: the frames the firmware wrote into the log, and every sample
    /// the parser must produce from them, in order.
    /// </summary>
    /// <param name="Name">Scenario name, used as the theory case's display name.</param>
    /// <param name="Frames">The log's stream frames, in file order.</param>
    /// <param name="ExpectedSamples">The analog values and digital state of each expected sample.</param>
    public sealed record SameTimestampCase(
        string Name,
        DaqifiOutMessage[] Frames,
        (double[] Analog, uint Digital)[] ExpectedSamples)
    {
        /// <inheritdoc />
        public override string ToString() => Name;
    }

    /// <summary>
    /// Frames that share one tick combine only when each one carries a payload kind the others
    /// do not. Analog and digital describe one instant, so they become one sample. Two frames of
    /// the same payload kind are two real samples, so they stay two samples (issue #850).
    /// </summary>
    public static TheoryData<SameTimestampCase> SameTimestampCases() => new()
    {
        new SameTimestampCase(
            "one analog frame",
            new[] { AnalogFrame(1000, 1.0f, 2.0f) },
            new[] { (new[] { 1.0, 2.0 }, 0u) }),
        new SameTimestampCase(
            "analog then digital at one tick merge",
            new[] { AnalogFrame(1000, 1.0f, 2.0f), DigitalFrame(1000, 0x0F) },
            new[] { (new[] { 1.0, 2.0 }, 0x0Fu) }),
        new SameTimestampCase(
            "digital then analog at one tick merge",
            new[] { DigitalFrame(1000, 0x0F), AnalogFrame(1000, 1.0f, 2.0f) },
            new[] { (new[] { 1.0, 2.0 }, 0x0Fu) }),
        new SameTimestampCase(
            "two analog frames at one tick stay two samples",
            new[] { AnalogFrame(1000, 1.0f), AnalogFrame(1000, 2.0f) },
            new[] { (new[] { 1.0 }, 0u), (new[] { 2.0 }, 0u) }),
        new SameTimestampCase(
            "two digital frames at one tick stay two samples",
            new[] { DigitalFrame(1000, 0x01), DigitalFrame(1000, 0x02) },
            new[] { (Array.Empty<double>(), 0x01u), (Array.Empty<double>(), 0x02u) }),
        new SameTimestampCase(
            "a raw analog frame does not fold into a float analog frame",
            new[] { AnalogFrame(1000, 1.0f), RawAnalogFrame(1000, 7) },
            new[] { (new[] { 1.0 }, 0u), (new[] { 7.0 }, 0u) }),
        new SameTimestampCase(
            "three frames at one tick: analog, digital, analog",
            new[] { AnalogFrame(1000, 1.0f), DigitalFrame(1000, 0x0F), AnalogFrame(1000, 2.0f) },
            new[] { (new[] { 1.0 }, 0x0Fu), (new[] { 2.0 }, 0u) }),
        new SameTimestampCase(
            "three frames at one tick: analog, analog, digital",
            new[] { AnalogFrame(1000, 1.0f), AnalogFrame(1000, 2.0f), DigitalFrame(1000, 0x0F) },
            new[] { (new[] { 1.0 }, 0u), (new[] { 2.0 }, 0x0Fu) }),
    };

    [Theory]
    [MemberData(nameof(SameTimestampCases))]
    public async Task ParseAsync_WithFramesSharingOneTick_KeepsEveryPayload(SameTimestampCase scenario)
    {
        // Arrange
        var builder = new SdCardTestFileBuilder();
        foreach (var frame in scenario.Frames)
        {
            builder.AddMessage(frame);
        }

        using var stream = builder.Build();

        // Act
        var session = await _parser.ParseAsync(stream, "same_tick.bin");
        var samples = await ToListAsync(session.Samples);

        // Assert — no payload is dropped, and complementary frames still share one sample
        Assert.Equal(scenario.ExpectedSamples.Length, samples.Count);
        for (var i = 0; i < scenario.ExpectedSamples.Length; i++)
        {
            var expected = scenario.ExpectedSamples[i];
            Assert.Equal(expected.Analog.Length, samples[i].AnalogValues.Count);
            for (var v = 0; v < expected.Analog.Length; v++)
            {
                Assert.Equal(expected.Analog[v], samples[i].AnalogValues[v], 3);
            }

            Assert.Equal(expected.Digital, samples[i].DigitalData);
        }
    }

    private static DaqifiOutMessage AnalogFrame(uint timestamp, params float[] values) =>
        SdCardTestFileBuilder.CreateStreamMessage(timestamp, analogFloatValues: values);

    private static DaqifiOutMessage RawAnalogFrame(uint timestamp, params int[] values) =>
        SdCardTestFileBuilder.CreateStreamMessage(timestamp, analogIntValues: values);

    private static DaqifiOutMessage DigitalFrame(uint timestamp, byte state) =>
        SdCardTestFileBuilder.CreateStreamMessage(timestamp, digitalData: new[] { state });

    #endregion

    #region HasDeviceTimestamp

    [Fact]
    public async Task ParseAsync_WithRealTimestamps_MarksHasDeviceTimestampTrue()
    {
        // Arrange
        var builder = new SdCardTestFileBuilder()
            .AddMessage(SdCardTestFileBuilder.CreateStatusMessage(timestampFreq: 50_000_000))
            .AddMessage(SdCardTestFileBuilder.CreateStreamMessage(
                timestamp: 100_000_000,
                analogFloatValues: new[] { 1.0f }))
            .AddMessage(SdCardTestFileBuilder.CreateStreamMessage(
                timestamp: 150_000_000,
                analogFloatValues: new[] { 2.0f }));

        using var stream = builder.Build();

        // Act
        var session = await _parser.ParseAsync(stream, "real_ts.bin");

        // Assert
        var samples = await ToListAsync(session.Samples);
        Assert.Equal(2, samples.Count);
        Assert.All(samples, s => Assert.True(s.HasDeviceTimestamp));
    }

    [Fact]
    public async Task ParseAsync_WithZeroMsgTimeStamp_MarksHasDeviceTimestampFalse()
    {
        // Arrange — a message with MsgTimeStamp == 0 has no usable device timestamp,
        // so the entry falls back to the session base time.
        var builder = new SdCardTestFileBuilder()
            .AddMessage(SdCardTestFileBuilder.CreateStatusMessage(timestampFreq: 50_000_000))
            .AddMessage(SdCardTestFileBuilder.CreateStreamMessage(
                timestamp: 0,
                analogFloatValues: new[] { 1.0f }));

        using var stream = builder.Build();

        // Act
        var session = await _parser.ParseAsync(stream, "zero_ts.bin");

        // Assert
        var samples = await ToListAsync(session.Samples);
        Assert.Single(samples);
        Assert.False(samples[0].HasDeviceTimestamp);
    }

    [Fact]
    public async Task ParseAsync_WithNoTimestampFrequency_MarksHasDeviceTimestampFalse()
    {
        // Arrange — no TimestampFreq means ticks can't be converted to elapsed time,
        // so every entry is substituted with the base time.
        var builder = new SdCardTestFileBuilder()
            .AddMessage(SdCardTestFileBuilder.CreateStreamMessage(
                timestamp: 1000,
                analogFloatValues: new[] { 1.0f }))
            .AddMessage(SdCardTestFileBuilder.CreateStreamMessage(
                timestamp: 2000,
                analogFloatValues: new[] { 2.0f }));

        using var stream = builder.Build();
        var options = new SdCardParseOptions { FallbackTimestampFrequencyHz = 0 };

        // Act
        var session = await _parser.ParseAsync(stream, "no_freq.bin", options);

        // Assert
        var samples = await ToListAsync(session.Samples);
        Assert.Equal(2, samples.Count);
        Assert.All(samples, s => Assert.False(s.HasDeviceTimestamp));
    }

    #endregion

    #region Helpers

    private static async Task<List<T>> ToListAsync<T>(IAsyncEnumerable<T> source)
    {
        var list = new List<T>();
        await foreach (var item in source)
        {
            list.Add(item);
        }

        return list;
    }

    #endregion
}
