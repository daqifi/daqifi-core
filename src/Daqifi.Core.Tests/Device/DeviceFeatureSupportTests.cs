using Daqifi.Core.Device;
using Daqifi.Core.Firmware;
using System;
using System.Collections.Generic;
using System.Linq;
using Xunit;

namespace Daqifi.Core.Tests.Device;

/// <summary>
/// Covers the <see cref="DaqifiDevice.Supports"/> / <see cref="DaqifiDevice.EnsureSupported"/>
/// seam and the requirement table behind it (ADR 0001, issue #256). Each feature is exercised
/// across every axis the table can constrain: firmware version (below / at / above the minimum,
/// plus absent and unparseable), board variant, and hardware presence.
/// </summary>
public class DeviceFeatureSupportTests
{
    private static DaqifiDevice DeviceOn(
        DeviceType board,
        string firmwareVersion = "",
        DeviceCapabilities? capabilities = null)
    {
        var device = new TransportlessDevice("TestDevice");
        device.UpdateMetadata(metadata => metadata with
        {
            DeviceType = board,
            FirmwareVersion = firmwareVersion,
            Capabilities = capabilities ?? DeviceCapabilities.FromDeviceType(board)
        });
        return device;
    }

    // ---- Table integrity ------------------------------------------------------------------

    [Fact]
    public void RequirementTable_CoversEveryDeviceFeatureMember()
    {
        // A DeviceFeature added without a table entry would throw at the first Supports() call
        // rather than mis-gate silently — this catches it at build time instead.
        var members = Enum.GetValues<DeviceFeature>();
        var defined = DeviceFeatureRequirements.DefinedFeatures.ToHashSet();

        Assert.Equal(members.Length, defined.Count);
        Assert.All(members, feature => Assert.Contains(feature, defined));
    }

    [Theory]
    [InlineData((DeviceFeature)9999)]
    [InlineData(default(DeviceFeature))] // a feature nobody set is not AnalogOutput (issue #1049)
    public void Supports_WhenFeatureHasNoTableEntry_ThrowsArgumentOutOfRange(DeviceFeature undefined)
    {
        var device = DeviceOn(DeviceType.Nyquist1, "3.7.0");

        Assert.Throws<ArgumentOutOfRangeException>(() => device.Supports(undefined));
    }

    [Fact]
    public void RequirementTable_SdFileTransferOverWifi_RequiresNewerThanV3_10_0()
    {
        // The above-floor gate migrated from PR #347, raised by #1101 and #1236 — pinned so a table
        // edit can't silently relax it back onto firmware whose WiFi SD listing can leave the board
        // refusing TCP until a power cycle (firmware #1380/#881, not confirmed fixed in v3.10.0).
        var requirement = DeviceFeatureRequirements.For(DeviceFeature.SdFileTransferOverWifi);

        Assert.Equal(new FirmwareVersion(3, 10, 1, 0, null, 0), requirement.MinVersion);
        Assert.Equal(
            HardwareRequirement.SdCard | HardwareRequirement.Wifi,
            requirement.Hardware);
    }

    [Fact]
    public void RequirementTable_SdListingEndMarker_RequiresV3_8_0()
    {
        // The marker (firmware #794/#796) first shipped in v3.8.0, not in v3.7.3 where the
        // rest of that SD work landed. Pinned because the gate reads the other way round from
        // its siblings: relaxing it below v3.8.0 would make Core treat the absence of a marker
        // on firmware that never emits one as a short directory walk, and an empty card would
        // start throwing (#887).
        var requirement = DeviceFeatureRequirements.For(DeviceFeature.SdListingEndMarker);

        Assert.Equal(new FirmwareVersion(3, 8, 0, 0, null, 0), requirement.MinVersion);
        Assert.Equal(HardwareRequirement.SdCard, requirement.Hardware);
    }

    [Fact]
    public void RequirementTable_PwmFrequencyFloor_RequiresV3_9_0()
    {
        // The firmware first computed the floor from its real clock in v3.9.0 (#902/#1244);
        // every earlier release advertises a fixed 1 Hz. Relaxing the gate below v3.9.0 would
        // let Core command frequencies the 16-bit timer wraps into the kilohertz range (#958).
        var requirement = DeviceFeatureRequirements.For(DeviceFeature.PwmFrequencyFloor);

        Assert.Equal(new FirmwareVersion(3, 9, 0, 0, null, 0), requirement.MinVersion);
        Assert.Null(requirement.Boards);
        Assert.Equal(HardwareRequirement.None, requirement.Hardware);
    }

    [Fact]
    public void RequirementTable_SdCardCrcProtection_RequiresV3_9_0AndAnSdSlot()
    {
        // SYSTem:STORage:SD:PROTect (firmware #1217/#1228) first shipped in v3.9.0; older
        // firmware answers it with -113.
        var requirement = DeviceFeatureRequirements.For(DeviceFeature.SdCardCrcProtection);

        Assert.Equal(new FirmwareVersion(3, 9, 0, 0, null, 0), requirement.MinVersion);
        Assert.Null(requirement.Boards);
        Assert.Equal(HardwareRequirement.SdCard, requirement.Hardware);
    }

    [Fact]
    public void Supports_SdListingEndMarker_OnMarkerCapableFirmwareWithAnUnknownBoard_IsSupported()
    {
        // This gate carries HardwareRequirement.SdCard like its SD siblings, and that is only
        // safe because FeatureSupport.Evaluate short-circuits DeviceType.Unknown to "supported", ADR
        // 0001's reading that Unknown means "not yet known", not "a different board". The
        // combination is reachable: DeviceMetadata.WithStatus rebuilds Capabilities only
        // when the status message carried a part number, so a device reporting firmware 3.8.0
        // with an absent or unrecognized part number sits at Unknown with HasSdCard false.
        //
        // Pinned because this gate reads the other way round from the rest of the table: if the
        // short-circuit were ever removed, every other feature would merely become unavailable,
        // while this one would silently fall back to the pre-#794 reading and #887's confidently
        // empty card would come back on exactly that device.
        var device = DeviceOn(DeviceType.Unknown, "3.8.0", new DeviceCapabilities());

        Assert.True(device.Supports(DeviceFeature.SdListingEndMarker));
    }

    [Theory]
    [InlineData("3.8.0", false)]
    [InlineData("3.9.0", true)]
    public void Supports_SdGetOpenFailureError_FromV3_9_0(string firmwareVersion, bool expected)
    {
        // Firmware #914 (PR #1106) first shipped in v3.9.0. Below it an open failure queues
        // nothing, so reading the error queue after an empty SD:GET would only cost an exchange.
        var requirement = DeviceFeatureRequirements.For(DeviceFeature.SdGetOpenFailureError);
        Assert.Equal(new FirmwareVersion(3, 9, 0, 0, null, 0), requirement.MinVersion);
        Assert.Equal(HardwareRequirement.SdCard, requirement.Hardware);

        Assert.Equal(
            expected,
            DeviceOn(DeviceType.Nyquist1, firmwareVersion).Supports(DeviceFeature.SdGetOpenFailureError));
    }

    [Theory]
    [InlineData("3.4.4", false)]
    [InlineData("3.5.0", true)]
    public void Supports_SdTransferAbort_FromV3_5_0(string firmwareVersion, bool expected)
    {
        Assert.Equal(
            expected,
            DeviceOn(DeviceType.Nyquist1, firmwareVersion).Supports(DeviceFeature.SdTransferAbort));
    }

    [Fact]
    public void RequirementTable_Identify_RequiresV3_9_0OnEveryBoard()
    {
        // SYSTem:IDENtify (firmware #1220) first shipped in v3.9.0. Every board has the two LEDs,
        // so there is no board or hardware axis — only the version gate.
        var requirement = DeviceFeatureRequirements.For(DeviceFeature.Identify);

        Assert.Equal(new FirmwareVersion(3, 9, 0, 0, null, 0), requirement.MinVersion);
        Assert.Null(requirement.Boards);
        Assert.Equal(HardwareRequirement.None, requirement.Hardware);
    }

    [Fact]
    public void RequirementTable_StoredSampleRateQuery_RequiresV3_9_0_OnEveryBoard()
    {
        // SYSTem:STReam:START? (firmware #1007/#1014) first shipped in v3.9.0. Below it the query
        // is an undefined header, so asking it would leave an error in the device's queue.
        var requirement = DeviceFeatureRequirements.For(DeviceFeature.StoredSampleRateQuery);

        Assert.Equal(new FirmwareVersion(3, 9, 0, 0, null, 0), requirement.MinVersion);
        Assert.Null(requirement.Boards);
        Assert.Equal(HardwareRequirement.None, requirement.Hardware);
    }

    [Fact]
    public void EnsureSupported_Identify_OnV3_8_0_ReportsV3_9_0AsTheRequiredVersion()
    {
        // The bench Nq1 runs 3.8.0: the refusal must name the upgrade that fixes it.
        var device = DeviceOn(DeviceType.Nyquist1, "3.8.0");

        var ex = Assert.Throws<FeatureNotSupportedException>(
            () => device.EnsureSupported(DeviceFeature.Identify));

        Assert.Equal(DeviceFeature.Identify, ex.Feature);
        Assert.Equal(new FirmwareVersion(3, 9, 0, 0, null, 0), ex.RequiredVersion);
        Assert.Equal("3.8.0", ex.ActualVersion);
    }

    [Fact]
    public void RequirementTable_SdStorageQuery_ReportsTheSupportedFloorNotTheIntroducingVersion()
    {
        // SYSTem:STORage:SD:SPACe? shipped in v3.4.6b1, but the floor is what daqifi-core
        // guarantees, so that is the version the typed exception reports.
        var requirement = DeviceFeatureRequirements.For(DeviceFeature.SdStorageQuery);

        Assert.Equal(DaqifiDevice.MinimumSupportedFirmware, requirement.MinVersion);
    }

    // ---- Firmware-version axis ------------------------------------------------------------

    /// <summary>
    /// Version-gated features with a real released firmware version on each side of the
    /// boundary. Spelled out rather than computed from the minimum: deriving "one below" by
    /// decrementing a component can yield an unparseable string (e.g. a 3.0.0 minimum), which
    /// would still report unsupported — passing the test for the wrong reason.
    /// </summary>
    public static IEnumerable<object[]> VersionGatedFeatures() =>
        new List<object[]>
        {
            //                feature                                below,    at min,   above
            new object[] { DeviceFeature.SdFileTransferOverWifi, "3.10.0", "3.10.1", "3.11.0" },
            new object[] { DeviceFeature.CapabilityDocument,     "3.4.4", "3.5.0", "3.6.0" },
            new object[] { DeviceFeature.SdStorageQuery,         "3.4.3", "3.5.0", "3.6.0" },
            new object[] { DeviceFeature.PwmFrequencyFloor,      "3.8.0", "3.9.0", "3.9.1" },
            new object[] { DeviceFeature.Identify,               "3.8.0", "3.9.0", "3.10.0" },
            new object[] { DeviceFeature.StoredSampleRateQuery, "3.8.0", "3.9.0", "3.9.1" },
            new object[] { DeviceFeature.SdCardCrcProtection,    "3.8.0", "3.9.0", "3.9.1" },
            new object[] { DeviceFeature.PulseMeasurement,       "3.7.2", "3.8.0", "3.10.0" },
            new object[] { DeviceFeature.SdLogOverwriteProtection, "3.9.1", "3.10.0", "3.11.0" }
        };

    [Theory]
    [MemberData(nameof(VersionGatedFeatures))]
    public void Supports_AcrossTheFirmwareVersionBoundary(
        DeviceFeature feature, string below, string atMin, string above)
    {
        // Guards the data itself: a "below" that stopped parsing would report unsupported via
        // the fail-closed path instead of the comparison under test.
        Assert.True(FirmwareVersion.TryParse(below, out _));

        Assert.False(DeviceOn(DeviceType.Nyquist1, below).Supports(feature));
        Assert.True(DeviceOn(DeviceType.Nyquist1, atMin).Supports(feature));
        Assert.True(DeviceOn(DeviceType.Nyquist1, above).Supports(feature));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-a-version")]
    [InlineData("999999999999999999.0.0")] // overflows Int32 — must fail closed, not crash
    public void Supports_WhenFirmwareVersionAbsentOrUnparseable_FailsClosed(string firmwareVersion)
    {
        // An unknown version is not permission: dispatching an SD command over WiFi to
        // pre-v3.7.0 firmware stalls on the shared SPI bus.
        var device = DeviceOn(DeviceType.Nyquist1, firmwareVersion);

        Assert.False(device.Supports(DeviceFeature.SdFileTransferOverWifi));
        Assert.False(device.Supports(DeviceFeature.CapabilityDocument));
        Assert.False(device.Supports(DeviceFeature.SdStorageQuery));
        Assert.False(device.Supports(DeviceFeature.Identify));
    }

    [Fact]
    public void Supports_PreReleaseBelowMinimum_ReturnsFalse()
    {
        // 3.10.1b1 precedes the 3.10.1 release under FirmwareVersion's precedence rules.
        var device = DeviceOn(DeviceType.Nyquist1, "3.10.1b1");

        Assert.False(device.Supports(DeviceFeature.SdFileTransferOverWifi));
    }

    [Fact]
    public void Supports_EvaluatesLiveAgainstCurrentMetadata()
    {
        // The board and the firmware version arrive in separate status-message branches, so a
        // cached flag would be snapshotted before one of them. Guard against reintroducing one.
        var device = DeviceOn(DeviceType.Nyquist1, "3.10.0");
        Assert.False(device.Supports(DeviceFeature.SdFileTransferOverWifi));

        device.UpdateMetadata(metadata => metadata with { FirmwareVersion = "3.10.1" });
        Assert.True(device.Supports(DeviceFeature.SdFileTransferOverWifi));
    }

    // ---- Board axis -----------------------------------------------------------------------

    [Fact]
    public void Supports_AnalogOutput_OnNyquist3_ReturnsTrue()
    {
        var device = DeviceOn(DeviceType.Nyquist3, "3.5.0");

        Assert.True(device.Supports(DeviceFeature.AnalogOutput));
    }

    [Theory]
    [InlineData(DeviceType.Nyquist1)]
    [InlineData(DeviceType.Nyquist2)]
    public void Supports_AnalogOutput_OnNonNyquist3Board_ReturnsFalse(DeviceType board)
    {
        // Board-gated, not version-gated: the newest firmware on an NQ1 still has no DAC.
        var device = DeviceOn(board, "3.7.2");

        Assert.False(device.Supports(DeviceFeature.AnalogOutput));
    }

    [Fact]
    public void Supports_AnalogOutput_IsNotVersionGated()
    {
        var device = DeviceOn(DeviceType.Nyquist3, firmwareVersion: "");

        Assert.True(device.Supports(DeviceFeature.AnalogOutput));
    }

    // ---- Hardware axis --------------------------------------------------------------------

    [Fact]
    public void Supports_SdFileTransferOverWifi_WhenSdHardwareAbsent_ReturnsFalse()
    {
        var noSd = DeviceCapabilities.FromDeviceType(DeviceType.Nyquist1) with { HasSdCard = false };
        var device = DeviceOn(DeviceType.Nyquist1, "3.10.1", noSd);

        Assert.False(device.Supports(DeviceFeature.SdFileTransferOverWifi));
    }

    [Fact]
    public void Supports_SdFileTransferOverWifi_WhenWifiHardwareAbsent_ReturnsFalse()
    {
        var noWifi = DeviceCapabilities.FromDeviceType(DeviceType.Nyquist1) with { HasWifi = false };
        var device = DeviceOn(DeviceType.Nyquist1, "3.10.1", noWifi);

        Assert.False(device.Supports(DeviceFeature.SdFileTransferOverWifi));
    }

    [Fact]
    public void Supports_SdStorageQuery_WhenSdHardwareAbsent_ReturnsFalse()
    {
        var noSd = DeviceCapabilities.FromDeviceType(DeviceType.Nyquist1) with { HasSdCard = false };
        var device = DeviceOn(DeviceType.Nyquist1, "3.5.0", noSd);

        Assert.False(device.Supports(DeviceFeature.SdStorageQuery));
    }

    [Fact]
    public void Supports_CapabilityDocument_HasNoHardwareRequirement()
    {
        var bare = new DeviceCapabilities();
        var device = DeviceOn(DeviceType.Nyquist1, "3.5.0", bare);

        Assert.True(device.Supports(DeviceFeature.CapabilityDocument));
    }

    // ---- Unknown board --------------------------------------------------------------------

    [Fact]
    public void Supports_WhenBoardUnknown_SkipsBoardAndHardwareRequirements()
    {
        // Capabilities are all-false until FromDeviceType runs, which means "not yet known",
        // not "hardware absent" — so a device that has reported a firmware version but not yet
        // a part number is not refused. The wire-level -113 remains the backstop.
        var device = DeviceOn(DeviceType.Unknown, "3.10.1");

        Assert.False(device.Metadata.Capabilities.HasSdCard);
        Assert.True(device.Supports(DeviceFeature.SdFileTransferOverWifi));
        Assert.True(device.Supports(DeviceFeature.AnalogOutput));
    }

    [Fact]
    public void Supports_WhenBoardUnknown_StillEnforcesTheVersionGate()
    {
        // The version axis is independent of the board: an unknown board does not waive it.
        var device = DeviceOn(DeviceType.Unknown, "3.10.0");

        Assert.False(device.Supports(DeviceFeature.SdFileTransferOverWifi));
    }

    // ---- EnsureSupported ------------------------------------------------------------------

    [Fact]
    public void EnsureSupported_WhenSupported_DoesNotThrow()
    {
        var device = DeviceOn(DeviceType.Nyquist1, "3.10.1");

        device.EnsureSupported(DeviceFeature.SdFileTransferOverWifi);
    }

    [Fact]
    public void EnsureSupported_WhenUnsupported_ThrowsWithFeatureRequiredActualAndBoard()
    {
        var device = DeviceOn(DeviceType.Nyquist1, "3.10.0");

        var ex = Assert.Throws<FeatureNotSupportedException>(
            () => device.EnsureSupported(DeviceFeature.SdFileTransferOverWifi));

        Assert.Equal(DeviceFeature.SdFileTransferOverWifi, ex.Feature);
        Assert.Equal(new FirmwareVersion(3, 10, 1, 0, null, 0), ex.RequiredVersion);
        Assert.Equal("3.10.0", ex.ActualVersion);
        Assert.Equal(DeviceType.Nyquist1, ex.Board);
    }

    [Fact]
    public void EnsureSupported_WhenBoardUnknown_ReportsNullBoard()
    {
        // DeviceType.Unknown is "not reported", so the exception says nothing about the board
        // rather than naming a placeholder value.
        var device = DeviceOn(DeviceType.Unknown, "3.10.0");

        var ex = Assert.Throws<FeatureNotSupportedException>(
            () => device.EnsureSupported(DeviceFeature.SdFileTransferOverWifi));

        Assert.Null(ex.Board);
        Assert.Equal("3.10.0", ex.ActualVersion);
    }

    [Fact]
    public void EnsureSupported_ForBoardGatedFeature_ReportsNoRequiredVersion()
    {
        var device = DeviceOn(DeviceType.Nyquist1, "3.7.2");

        var ex = Assert.Throws<FeatureNotSupportedException>(
            () => device.EnsureSupported(DeviceFeature.AnalogOutput));

        Assert.Equal(DeviceFeature.AnalogOutput, ex.Feature);
        Assert.Null(ex.RequiredVersion);
        Assert.Equal(DeviceType.Nyquist1, ex.Board);
    }

    [Fact]
    public void EnsureSupported_WhenHardwareIsTheFailingAxis_DoesNotClaimAFirmwareRequirement()
    {
        // Regression: the exception used to take its required version straight from the table
        // regardless of which axis failed, so a device whose firmware already met the minimum
        // but lacked the SD card was told "Requires firmware >= 3.7.0; the device reports
        // '3.7.0'" — self-contradictory, and pointing at an upgrade that cannot fix it.
        var noSd = DeviceCapabilities.FromDeviceType(DeviceType.Nyquist1) with { HasSdCard = false };
        var device = DeviceOn(DeviceType.Nyquist1, "3.10.1", noSd);

        var ex = Assert.Throws<FeatureNotSupportedException>(
            () => device.EnsureSupported(DeviceFeature.SdFileTransferOverWifi));

        Assert.Equal(DeviceFeature.SdFileTransferOverWifi, ex.Feature);
        Assert.Null(ex.RequiredVersion);
        Assert.DoesNotContain("Requires firmware", ex.Message);
        Assert.Equal(DeviceType.Nyquist1, ex.Board);
    }

    [Fact]
    public void EnsureSupported_WhenVersionIsTheFailingAxis_StillReportsTheRequirement()
    {
        // The other half of the same rule: when the version *is* what failed, the required
        // version must still be reported — that is the caller's actionable next step.
        var device = DeviceOn(DeviceType.Nyquist1, "3.10.0");

        var ex = Assert.Throws<FeatureNotSupportedException>(
            () => device.EnsureSupported(DeviceFeature.SdFileTransferOverWifi));

        Assert.Equal(new FirmwareVersion(3, 10, 1, 0, null, 0), ex.RequiredVersion);
        Assert.Contains("Requires firmware >= 3.10.1", ex.Message);
    }

    [Fact]
    public void RequirementTable_BoardAllowListIsImmutable()
    {
        // The table hands the same instance to every caller, so a mutable allow-list would let
        // any friend-assembly code silently re-gate the feature process-wide.
        var boards = DeviceFeatureRequirements.For(DeviceFeature.AnalogOutput).Boards;

        Assert.True(boards.HasValue);
        Assert.Equal(new[] { DeviceType.Nyquist3 }, boards!.Value);
    }
}
