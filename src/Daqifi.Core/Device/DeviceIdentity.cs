using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Daqifi.Core.Communication.Messages;
using Daqifi.Core.Device.Discovery;
using Daqifi.Core.Device.Network;

namespace Daqifi.Core.Device;

/// <summary>
/// Fingerprints a physical DAQiFi unit independently of the transport it was reached over, so the
/// same device seen via USB and via WiFi can be recognized as one unit rather than two.
/// </summary>
/// <remarks>
/// Three discriminators are used, in decreasing order of reliability:
/// <list type="number">
/// <item><description>
/// Serial number — reported by every transport once the device has answered a status message
/// (<see cref="IDeviceInfo.SerialNumber"/> pre-connect, <see cref="DeviceMetadata.SerialNumber"/>
/// post-connect). Core's own protobuf-sourced paths always report this in base-10, but the
/// device's own capability document (<c>identity.serial</c>) reports the same value as a
/// fixed-width, 16-digit base-16 string — so when one side is a valid decimal number and the other
/// is a 16-digit hex string, both are parsed as a 64-bit integer and compared numerically rather
/// than as strings. Any value that does not parse as either — for example a USB HID serial
/// descriptor, which is not guaranteed to be numeric at all and is not held to the capability
/// document's fixed width — falls back to case-insensitive string comparison.
/// </description></item>
/// <item><description>
/// MAC address — network-only, but present before a serial number is known on the WiFi path.
/// Separators are ignored, so <c>AA-BB-CC-DD-EE-FF</c> and <c>aa:bb:cc:dd:ee:ff</c> compare equal.
/// </description></item>
/// <item><description>
/// USB physical-location key (<see cref="IDeviceInfo.LocationKey"/>) — the last resort for
/// identical USB units that report no serial number. Windows-only in v1; null elsewhere.
/// </description></item>
/// </list>
/// Matching walks that list and is decided by the first discriminator that <em>both</em> identities
/// carry: two units with different serial numbers are never the same device even if some later
/// discriminator happens to agree. When no discriminator is populated on both sides the identities
/// simply do not match — an unidentifiable device never collides with another unidentifiable one.
/// </remarks>
public sealed class DeviceIdentity
{
    /// <summary>
    /// An identity with no discriminators at all. Never matches anything, including itself.
    /// </summary>
    public static readonly DeviceIdentity Empty = new(null, null, null);

    private DeviceIdentity(string? serialNumber, string? macAddress, string? locationKey)
    {
        SerialNumber = Normalize(serialNumber);
        MacAddress = Normalize(macAddress);
        LocationKey = Normalize(locationKey);

        Key = SerialNumber != null ? "sn:" + NormalizeSerialForKey(SerialNumber)
            : MacAddress != null ? "mac:" + NormalizeMac(MacAddress)
            : LocationKey != null ? "loc:" + LocationKey.ToLowerInvariant()
            : string.Empty;
    }

    /// <summary>
    /// Gets the device serial number, or <c>null</c> when the device did not report one.
    /// </summary>
    public string? SerialNumber { get; }

    /// <summary>
    /// Gets the device MAC address, or <c>null</c> when the device did not report one.
    /// </summary>
    public string? MacAddress { get; }

    /// <summary>
    /// Gets the USB physical-location key, or <c>null</c> when it could not be resolved.
    /// </summary>
    public string? LocationKey { get; }

    /// <summary>
    /// Gets a stable key derived from the strongest discriminator this identity carries
    /// (for example <c>sn:1234</c>), or <see cref="string.Empty"/> when it carries none.
    /// Two identities with the same non-empty key always <see cref="Matches"/>.
    /// </summary>
    public string Key { get; }

    /// <summary>
    /// Gets a value indicating whether this identity carries no discriminator at all and can
    /// therefore never be matched against another device.
    /// </summary>
    public bool IsEmpty => Key.Length == 0;

    /// <summary>
    /// Creates an identity from raw discriminators. Null, empty, and whitespace-only values are
    /// all treated as "not reported".
    /// </summary>
    /// <param name="serialNumber">The device serial number, if known.</param>
    /// <param name="macAddress">The device MAC address, if known.</param>
    /// <param name="locationKey">The USB physical-location key, if known.</param>
    /// <returns>The identity described by the supplied discriminators.</returns>
    public static DeviceIdentity Create(string? serialNumber, string? macAddress = null, string? locationKey = null)
        => new(serialNumber, macAddress, locationKey);

    /// <summary>
    /// Creates an identity from discovery metadata — the identity available <em>before</em> a
    /// device is connected.
    /// </summary>
    /// <param name="deviceInfo">The discovered device information.</param>
    /// <returns>The identity described by <paramref name="deviceInfo"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="deviceInfo"/> is <c>null</c>.</exception>
    public static DeviceIdentity FromDiscovery(IDeviceInfo deviceInfo)
    {
        ArgumentNullException.ThrowIfNull(deviceInfo);
        return new DeviceIdentity(deviceInfo.SerialNumber, deviceInfo.MacAddress, deviceInfo.LocationKey);
    }

    /// <summary>
    /// Creates an identity from a connected device's metadata — the identity available
    /// <em>after</em> the device has answered its initial status message. Metadata carries no USB
    /// location key, so pass through the one discovery reported (if any) to keep that discriminator.
    /// </summary>
    /// <param name="metadata">The connected device's metadata.</param>
    /// <param name="locationKey">The USB physical-location key from discovery, if known.</param>
    /// <returns>The identity described by <paramref name="metadata"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="metadata"/> is <c>null</c>.</exception>
    public static DeviceIdentity FromMetadata(DeviceMetadata metadata, string? locationKey = null)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        return new DeviceIdentity(metadata.SerialNumber, metadata.MacAddress, locationKey);
    }

    /// <summary>
    /// Creates an identity from one status message's own fields, with nothing carried over from
    /// earlier messages the way <see cref="DeviceMetadata"/> carries them, for the reconnect
    /// identity check (issue #1110). A serial number of zero, an absent MAC address and the
    /// firmware's all-zero placeholder MAC are all "not reported".
    /// </summary>
    /// <param name="message">The status message.</param>
    /// <returns>The identity the message reports.</returns>
    internal static DeviceIdentity FromStatus(DaqifiOutMessage message)
        => new(
            message.DeviceSn != 0 ? message.DeviceSn.ToString(CultureInfo.InvariantCulture) : null,
            WithoutPlaceholder(NetworkAddressHelper.GetMacAddressString(message)),
            locationKey: null);

    /// <summary>
    /// Creates the identity a connected device's metadata describes, for the reconnect identity
    /// check (issue #1110): <see cref="FromMetadata"/>, except that the firmware's all-zero
    /// placeholder MAC counts as "not reported".
    /// </summary>
    /// <param name="metadata">The device's metadata.</param>
    /// <returns>The identity <paramref name="metadata"/> describes.</returns>
    internal static DeviceIdentity ForReconnectCheck(DeviceMetadata metadata)
        => new(metadata.SerialNumber, WithoutPlaceholder(metadata.MacAddress), locationKey: null);

    /// <summary>
    /// Maps the all-zero placeholder MAC address the firmware can report (<c>00-00-00-00-00-00</c>)
    /// to <c>null</c>. Every board that reports it reports the same value, so matching on it would
    /// take any one of them for any other.
    /// </summary>
    private static string? WithoutPlaceholder(string? macAddress)
    {
        if (string.IsNullOrWhiteSpace(macAddress))
        {
            return null;
        }

        var normalized = NormalizeMac(macAddress);
        foreach (var c in normalized)
        {
            if (c != '0')
            {
                return macAddress;
            }
        }

        return null;
    }

    /// <summary>
    /// Determines whether this identity and <paramref name="other"/> describe the same physical
    /// unit, using the first discriminator both identities carry. Returns <c>false</c> when they
    /// share no populated discriminator, so unidentifiable devices never match each other.
    /// </summary>
    /// <param name="other">The identity to compare against.</param>
    /// <returns><c>true</c> when both identities describe the same physical device.</returns>
    public bool Matches(DeviceIdentity? other)
    {
        if (other == null)
        {
            return false;
        }

        if (SerialNumber != null && other.SerialNumber != null)
        {
            if (TryParseSerialAsNumber(SerialNumber, out var thisSerial)
                && TryParseSerialAsNumber(other.SerialNumber, out var otherSerial))
            {
                return thisSerial == otherSerial;
            }

            return SerialNumber.Equals(other.SerialNumber, StringComparison.OrdinalIgnoreCase);
        }

        if (MacAddress != null && other.MacAddress != null)
        {
            return NormalizeMac(MacAddress).Equals(NormalizeMac(other.MacAddress), StringComparison.Ordinal);
        }

        if (LocationKey != null && other.LocationKey != null)
        {
            return LocationKey.Equals(other.LocationKey, StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    /// <summary>
    /// Returns an identity that keeps this instance's discriminators and fills in any it is
    /// missing from <paramref name="fallback"/>. Used to carry a pre-connect discriminator (such as
    /// the USB location key, which metadata never reports) into the post-connect identity.
    /// </summary>
    /// <param name="fallback">The identity to take missing discriminators from.</param>
    /// <returns>The merged identity.</returns>
    public DeviceIdentity MergeWith(DeviceIdentity? fallback)
    {
        if (fallback == null)
        {
            return this;
        }

        return new DeviceIdentity(
            SerialNumber ?? fallback.SerialNumber,
            MacAddress ?? fallback.MacAddress,
            LocationKey ?? fallback.LocationKey);
    }

    /// <summary>
    /// Formats a serial number as the device prints it: the 16-digit, upper-case hex text of the
    /// third <c>*IDN?</c> field, the capability document's <c>identity.serial</c> and the header of
    /// an SD-card log. For example <c>"1024"</c> gives <c>"0000000000000400"</c>.
    /// </summary>
    /// <remarks>
    /// Core stores a serial number as decimal text (<see cref="SerialNumber"/>,
    /// <see cref="IDeviceInfo.SerialNumber"/>, <see cref="DeviceMetadata.SerialNumber"/>). Show this
    /// form to a user, so that the serial they see is the same text as the serial on the device.
    /// <para>
    /// Only decimal text as Core writes it is converted: digits only, with no sign, no white space
    /// and no leading zero. A 16-digit text with leading zeros is usually a hex serial already, and
    /// reading it as decimal would give the serial of a different device.
    /// </para>
    /// <para>
    /// The result is for display. Do not give it to <see cref="Create"/> or compare it with
    /// <see cref="Matches"/>: those read an all-digit text as decimal first, so
    /// <c>"0000000000000400"</c> (board 1024) would match board 400. Read hex text back with
    /// <see cref="TryParseSerialHex"/> first.
    /// </para>
    /// </remarks>
    /// <param name="decimalSerial">The decimal serial number, for example from <see cref="SerialNumber"/>.</param>
    /// <returns>
    /// The 16-digit hex serial, or <see langword="null"/> when <paramref name="decimalSerial"/> is
    /// null or is not a decimal number of at most 64 bits as Core writes one.
    /// </returns>
    public static string? FormatSerialHex(string? decimalSerial)
    {
        if (!ulong.TryParse(decimalSerial, NumberStyles.None, CultureInfo.InvariantCulture, out var value)
            || value.ToString(CultureInfo.InvariantCulture) != decimalSerial)
        {
            return null;
        }

        // The firmware's "%016llX": CapabilityDocumentSerialHexLength digits, zero-padded, upper case.
        return value.ToString("X16", CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Reads a hex serial number, as the device prints it, and gives the decimal text that Core
    /// stores for the same device. For example <c>"0000000000000400"</c> gives <c>"1024"</c>.
    /// </summary>
    /// <remarks>
    /// The text is always read as hex, also when it contains only digits. Upper or lower case,
    /// leading zeros and white space before or after the text are permitted, so a serial copied from
    /// <c>*IDN?</c>, from a label or from <see cref="FormatSerialHex"/> gives the same result. The
    /// result compares equal to <see cref="SerialNumber"/> of a connected device.
    /// </remarks>
    /// <param name="hexSerial">The hex serial number, without a <c>0x</c> prefix.</param>
    /// <param name="decimalSerial">
    /// The decimal serial number when this method returns <see langword="true"/>; otherwise
    /// <see langword="null"/>.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when <paramref name="hexSerial"/> is a hex number of at most 64 bits;
    /// otherwise <see langword="false"/>.
    /// </returns>
    public static bool TryParseSerialHex(string? hexSerial, [NotNullWhen(true)] out string? decimalSerial)
    {
        if (ulong.TryParse(hexSerial, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var value))
        {
            decimalSerial = value.ToString(CultureInfo.InvariantCulture);
            return true;
        }

        decimalSerial = null;
        return false;
    }

    /// <summary>
    /// Returns a diagnostic string listing the populated discriminators.
    /// </summary>
    public override string ToString()
    {
        if (IsEmpty)
        {
            return "(unidentified)";
        }

        var parts = new List<string>(3);
        if (SerialNumber != null)
        {
            parts.Add("sn=" + SerialNumber);
        }
        if (MacAddress != null)
        {
            parts.Add("mac=" + MacAddress);
        }
        if (LocationKey != null)
        {
            parts.Add("location=" + LocationKey);
        }

        return string.Join(", ", parts);
    }

    /// <summary>
    /// Trims a discriminator and collapses "not reported" spellings (null, empty, whitespace)
    /// onto <c>null</c> so they are never compared as values.
    /// </summary>
    private static string? Normalize(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    /// <summary>
    /// Reduces a serial number to the key fragment used in <see cref="Key"/>: the decimal value
    /// when the serial parses as one (see <see cref="TryParseSerialAsNumber"/>), otherwise the
    /// lowercased raw string. Keeps <see cref="Key"/> in lock-step with <see cref="Matches"/> — two
    /// identities that <see cref="Matches"/> says are equal always produce the same key.
    /// </summary>
    private static string NormalizeSerialForKey(string serialNumber)
        => TryParseSerialAsNumber(serialNumber, out var value)
            ? value.ToString(CultureInfo.InvariantCulture)
            : serialNumber.ToLowerInvariant();

    /// <summary>
    /// The capability document's <c>identity.serial</c> field is a fixed-width 64-bit value
    /// rendered as hex, which is always 16 digits (see #446) — never fewer, since a shorter value
    /// would be zero-padded.
    /// </summary>
    private const int CapabilityDocumentSerialHexLength = 16;

    /// <summary>
    /// Parses a serial number as the 64-bit integer it represents, trying base-10 first (the form
    /// every protobuf-sourced path in Core produces) and falling back to base-16 (the form the
    /// device's own capability document reports). A pure-digit string is genuinely ambiguous — for
    /// example a 16-digit all-numeric capability-document serial is valid as both — and the
    /// decimal-first order resolves that ambiguity in favor of the representation Core's own
    /// status-message path produces, so a serial that never leaves that path is unaffected by this
    /// method existing at all.
    /// </summary>
    /// <remarks>
    /// The hex fallback only fires for a string exactly <see cref="CapabilityDocumentSerialHexLength"/>
    /// digits long — the capability document's fixed width. Without that constraint, any short
    /// hex-digit-only string (a plausible USB HID serial descriptor, which is not guaranteed to be
    /// numeric at all) would silently normalize to a small decimal value and could collide with an
    /// unrelated device that happens to report that value as its decimal serial — e.g. the four
    /// characters <c>"FACE"</c> parsing as <c>64206</c>.
    /// </remarks>
    /// <param name="serial">The serial number string to parse.</param>
    /// <param name="value">The parsed value, or <c>0</c> when parsing fails.</param>
    /// <returns><c>true</c> when <paramref name="serial"/> parses as either base.</returns>
    private static bool TryParseSerialAsNumber(string serial, out ulong value)
    {
        if (ulong.TryParse(serial, NumberStyles.None, CultureInfo.InvariantCulture, out value))
        {
            return true;
        }

        return serial.Length == CapabilityDocumentSerialHexLength
            && ulong.TryParse(serial, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out value);
    }

    /// <summary>
    /// Strips separators and case from a MAC address so the hyphenated form Core produces
    /// compares equal to the colon-separated form other tooling uses.
    /// </summary>
    private static string NormalizeMac(string macAddress)
    {
        var buffer = new char[macAddress.Length];
        var length = 0;

        foreach (var c in macAddress)
        {
            if (c is '-' or ':' or '.' or ' ')
            {
                continue;
            }

            buffer[length++] = char.ToLowerInvariant(c);
        }

        return new string(buffer, 0, length);
    }
}
