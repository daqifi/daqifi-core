using Daqifi.Core.Device;
using Daqifi.Core.Device.Discovery;

namespace Daqifi.Core.Tests.Device;

public class DeviceIdentityTests
{
    #region Construction

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Create_BlankDiscriminators_AreTreatedAsNotReported(string? blank)
    {
        var identity = DeviceIdentity.Create(blank, blank, blank);

        Assert.Null(identity.SerialNumber);
        Assert.Null(identity.MacAddress);
        Assert.Null(identity.LocationKey);
        Assert.True(identity.IsEmpty);
        Assert.Equal(string.Empty, identity.Key);
    }

    [Fact]
    public void Create_TrimsDiscriminators()
    {
        var identity = DeviceIdentity.Create("  1234  ");

        Assert.Equal("1234", identity.SerialNumber);
    }

    [Fact]
    public void Key_PrefersSerialThenMacThenLocation()
    {
        Assert.Equal("sn:1234", DeviceIdentity.Create("1234", "AA-BB-CC-DD-EE-FF", "Port_#0001").Key);
        Assert.Equal("mac:aabbccddeeff", DeviceIdentity.Create(null, "AA-BB-CC-DD-EE-FF", "Port_#0001").Key);
        Assert.Equal("loc:port_#0001", DeviceIdentity.Create(null, null, "Port_#0001").Key);
    }

    [Fact]
    public void FromDiscovery_ReadsSerialMacAndLocationKey()
    {
        var identity = DeviceIdentity.FromDiscovery(new DeviceInfo
        {
            SerialNumber = "1234",
            MacAddress = "AA-BB-CC-DD-EE-FF",
            LocationKey = "Port_#0001.Hub_#0001"
        });

        Assert.Equal("1234", identity.SerialNumber);
        Assert.Equal("AA-BB-CC-DD-EE-FF", identity.MacAddress);
        Assert.Equal("Port_#0001.Hub_#0001", identity.LocationKey);
    }

    [Fact]
    public void FromMetadata_ReadsSerialAndMac_AndCarriesTheSuppliedLocationKey()
    {
        var metadata = new DeviceMetadata { SerialNumber = "1234", MacAddress = "AA-BB-CC-DD-EE-FF" };

        var identity = DeviceIdentity.FromMetadata(metadata, "Port_#0001");

        Assert.Equal("1234", identity.SerialNumber);
        Assert.Equal("AA-BB-CC-DD-EE-FF", identity.MacAddress);
        Assert.Equal("Port_#0001", identity.LocationKey);
    }

    [Fact]
    public void Factories_NullArgument_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => DeviceIdentity.FromDiscovery(null!));
        Assert.Throws<ArgumentNullException>(() => DeviceIdentity.FromMetadata(null!));
    }

    #endregion

    #region Matching

    [Fact]
    public void Matches_SameSerial_IsCaseInsensitive()
    {
        var usb = DeviceIdentity.Create("DAQ-12345");
        var wifi = DeviceIdentity.Create("daq-12345");

        Assert.True(usb.Matches(wifi));
        Assert.True(wifi.Matches(usb));
    }

    [Fact]
    public void Matches_SameSerial_DecimalAndHex_AreTheSamePhysicalDevice()
    {
        // The value Core's protobuf-sourced paths report (DeviceMetadata.SerialNumber, base-10)
        // and the value the device's own capability document reports (identity.serial, base-16,
        // uppercase) for one real 64-bit serial — see #446.
        var protobufSourced = DeviceIdentity.Create("16045690984833335023");
        var capabilityDocumentSourced = DeviceIdentity.Create("DEADBEEFDEADBEEF");

        Assert.True(protobufSourced.Matches(capabilityDocumentSourced));
        Assert.True(capabilityDocumentSourced.Matches(protobufSourced));
    }

    [Fact]
    public void Matches_SameSerial_HexIsCaseInsensitive()
    {
        var upper = DeviceIdentity.Create("DEADBEEFDEADBEEF");
        var lower = DeviceIdentity.Create("deadbeefdeadbeef");

        Assert.True(upper.Matches(lower));
    }

    [Fact]
    public void Matches_DifferentSerials_DecimalAndHex_DoNotMatch()
    {
        var protobufSourced = DeviceIdentity.Create("16045690984833335023");
        var unrelatedHex = DeviceIdentity.Create("FEEDFACEFEEDFACE");

        Assert.False(protobufSourced.Matches(unrelatedHex));
    }

    [Fact]
    public void Matches_ShortHexLookingSerial_DoesNotNormalizeToDecimal()
    {
        // The hex fallback must not fire for anything shorter than the capability document's
        // fixed 16-digit width — otherwise a short, coincidentally-hex serial (e.g. a USB HID
        // descriptor, which is not guaranteed to be numeric at all) would silently collide with an
        // unrelated device that reports that same value in decimal. "FACE" is 0xFACE = 64206.
        var shortHex = DeviceIdentity.Create("FACE");
        var decimalLookalike = DeviceIdentity.Create("64206");

        Assert.False(shortHex.Matches(decimalLookalike));
        Assert.NotEqual(shortHex.Key, decimalLookalike.Key);
        Assert.Equal("sn:face", shortHex.Key);
    }

    [Fact]
    public void Matches_NonNumericSerials_StillFallBackToCaseInsensitiveStringCompare()
    {
        // A serial that parses as neither base (e.g. a USB HID serial descriptor) keeps the
        // pre-existing string-comparison behavior.
        var first = DeviceIdentity.Create("DAQ-NOT-NUMERIC");
        var second = DeviceIdentity.Create("daq-not-numeric");

        Assert.True(first.Matches(second));
    }

    [Fact]
    public void Key_SameSerial_DecimalAndHex_ProduceTheSameKey()
    {
        // Key is used as the connected-device registry's dictionary key (DaqifiDeviceRegistry), so
        // it must stay in lock-step with Matches: the same physical device must file under one key
        // regardless of which representation populated it.
        var protobufSourced = DeviceIdentity.Create("16045690984833335023");
        var capabilityDocumentSourced = DeviceIdentity.Create("DEADBEEFDEADBEEF");

        Assert.Equal(protobufSourced.Key, capabilityDocumentSourced.Key);
        Assert.Equal("sn:16045690984833335023", capabilityDocumentSourced.Key);
    }

    [Fact]
    public void Matches_DifferentSerials_DoNotMatch_EvenWhenAWeakerDiscriminatorAgrees()
    {
        // A serial-number mismatch is decisive: two units that both answered with a serial number
        // are different units, whatever the location key says.
        var first = DeviceIdentity.Create("1234", locationKey: "Port_#0001");
        var second = DeviceIdentity.Create("5678", locationKey: "Port_#0001");

        Assert.False(first.Matches(second));
    }

    [Fact]
    public void Matches_FallsBackToMac_WhenOneSideHasNoSerial()
    {
        var discovered = DeviceIdentity.Create(null, "AA-BB-CC-DD-EE-FF");
        var connected = DeviceIdentity.Create("1234", "aa:bb:cc:dd:ee:ff");

        Assert.True(discovered.Matches(connected));
    }

    [Fact]
    public void Matches_DifferentMacs_DoNotMatch()
    {
        var first = DeviceIdentity.Create(null, "AA-BB-CC-DD-EE-FF", "Port_#0001");
        var second = DeviceIdentity.Create(null, "11-22-33-44-55-66", "Port_#0001");

        Assert.False(first.Matches(second));
    }

    [Fact]
    public void Matches_FallsBackToLocationKey_WhenNeitherSideReportsSerialOrMac()
    {
        var first = DeviceIdentity.Create(null, null, "PORT_#0001.HUB_#0001");
        var second = DeviceIdentity.Create(null, null, "port_#0001.hub_#0001");

        Assert.True(first.Matches(second));
    }

    [Fact]
    public void Matches_EmptyIdentities_NeverMatch()
    {
        Assert.False(DeviceIdentity.Empty.Matches(DeviceIdentity.Empty));
        Assert.False(DeviceIdentity.Create("1234").Matches(DeviceIdentity.Empty));
        Assert.False(DeviceIdentity.Empty.Matches(DeviceIdentity.Create("1234")));
    }

    [Fact]
    public void Matches_NoSharedDiscriminator_DoesNotMatch()
    {
        // One device only reported a MAC, the other only a location key: nothing to compare.
        var wifi = DeviceIdentity.Create(null, "AA-BB-CC-DD-EE-FF");
        var usb = DeviceIdentity.Create(null, null, "Port_#0001");

        Assert.False(wifi.Matches(usb));
    }

    [Fact]
    public void Matches_Null_DoesNotMatch()
    {
        Assert.False(DeviceIdentity.Create("1234").Matches(null));
    }

    #endregion

    #region Merging

    [Fact]
    public void MergeWith_FillsOnlyMissingDiscriminators()
    {
        var metadata = DeviceIdentity.Create("1234");
        var discovery = DeviceIdentity.Create("9999", "AA-BB-CC-DD-EE-FF", "Port_#0001");

        var merged = metadata.MergeWith(discovery);

        Assert.Equal("1234", merged.SerialNumber);
        Assert.Equal("AA-BB-CC-DD-EE-FF", merged.MacAddress);
        Assert.Equal("Port_#0001", merged.LocationKey);
    }

    [Fact]
    public void MergeWith_Null_ReturnsSameIdentity()
    {
        var identity = DeviceIdentity.Create("1234");

        Assert.Same(identity, identity.MergeWith(null));
    }

    #endregion

    #region Hex serial (issue #1104)

    [Theory]
    [InlineData("1024", "0000000000000400")]
    [InlineData("0", "0000000000000000")]
    [InlineData("12345678901234567890", "AB54A98CEB1F0AD2")]
    [InlineData("18446744073709551615", "FFFFFFFFFFFFFFFF")]
    [InlineData("9090539562006014104", "7E2815916200E898")] // the bench Nq1 (FW 3.9.1), its capability-document serial
    public void FormatSerialHex_DecimalSerial_GivesTheSixteenDigitUpperCaseHexTheDevicePrints(string decimalSerial, string expected)
    {
        Assert.Equal(expected, DeviceIdentity.FormatSerialHex(decimalSerial));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData(" 1024")]
    [InlineData("1024 ")]
    [InlineData("+1024")]
    [InlineData("-1")]
    [InlineData("1,024")]
    [InlineData("01024")]
    [InlineData("0000000000000400")] // a hex serial already: read as decimal it would name board 400
    [InlineData("18446744073709551616")] // one more than 64 bits
    [InlineData("AB54A98CEB1F0AD2")]
    [InlineData("SN123")]
    public void FormatSerialHex_TextThatIsNotADecimalSerialAsCoreWritesOne_IsNull(string? text)
    {
        Assert.Null(DeviceIdentity.FormatSerialHex(text));
    }

    [Theory]
    [InlineData("0000000000000400", "1024")]
    [InlineData("400", "1024")]
    [InlineData("0000000000000000", "0")]
    [InlineData("AB54A98CEB1F0AD2", "12345678901234567890")]
    [InlineData("ab54a98ceb1f0ad2", "12345678901234567890")]
    [InlineData("  AB54A98CEB1F0AD2  ", "12345678901234567890")]
    [InlineData("FFFFFFFFFFFFFFFF", "18446744073709551615")]
    [InlineData("7E2815916200E898", "9090539562006014104")] // the bench Nq1
    public void TryParseSerialHex_HexSerial_GivesTheDecimalCoreStores(string hexSerial, string expected)
    {
        Assert.True(DeviceIdentity.TryParseSerialHex(hexSerial, out var decimalSerial));
        Assert.Equal(expected, decimalSerial);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("0x400")]
    [InlineData("-400")]
    [InlineData("G00")]
    [InlineData("4 00")]
    [InlineData("1FFFFFFFFFFFFFFFF")] // 65 bits
    public void TryParseSerialHex_TextThatIsNotAHexSerial_ReturnsFalseAndNull(string? text)
    {
        Assert.False(DeviceIdentity.TryParseSerialHex(text, out var decimalSerial));
        Assert.Null(decimalSerial);
    }

    [Theory]
    [InlineData("1024")]
    [InlineData("0")]
    [InlineData("400")]
    [InlineData("12345678901234567890")]
    [InlineData("18446744073709551615")]
    public void FormatSerialHex_ThenTryParseSerialHex_GivesTheSameDecimalSerialBack(string decimalSerial)
    {
        var hex = DeviceIdentity.FormatSerialHex(decimalSerial);

        Assert.True(DeviceIdentity.TryParseSerialHex(hex, out var roundTripped));
        Assert.Equal(decimalSerial, roundTripped);
    }

    [Fact]
    public void TryParseSerialHex_OfTheDisplayText_IsTheIdentityToMatchWith()
    {
        // The hex text is for display. Matches reads an all-digit text as decimal first, so the
        // display text of board 1024 ("0000000000000400") would match board 400. Parsing it back
        // first gives the identity of the right board.
        var board1024 = DeviceIdentity.Create("1024");
        var board400 = DeviceIdentity.Create("400");
        var displayText = DeviceIdentity.FormatSerialHex("1024");

        Assert.True(DeviceIdentity.TryParseSerialHex(displayText, out var decimalSerial));
        var parsed = DeviceIdentity.Create(decimalSerial);

        Assert.True(parsed.Matches(board1024));
        Assert.False(parsed.Matches(board400));
    }

    #endregion

    [Fact]
    public void ToString_ListsPopulatedDiscriminators()
    {
        Assert.Equal("(unidentified)", DeviceIdentity.Empty.ToString());
        Assert.Equal("sn=1234, location=Port_#0001", DeviceIdentity.Create("1234", null, "Port_#0001").ToString());
    }
}
