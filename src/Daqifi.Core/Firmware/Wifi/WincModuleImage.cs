using System.Buffers.Binary;
using System.Formats.Asn1;
using System.Globalization;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace Daqifi.Core.Firmware.Wifi;

/// <summary>
/// The complete contents of a WINC1500's flash for one firmware release, without the crystal table of the
/// module (<see cref="WincCrystalTable"/>).
/// </summary>
/// <remarks>
/// Microchip's package holds parts, and its <c>image_tool</c> puts them together. That tool is a program for
/// Windows and Linux on Intel processors, so Core does the same here. A mistake in this class cannot reach a
/// module: the finished image has to have the digest of the image that Microchip's tool made from the same
/// release. The same check refuses a damaged package, and a release that this class does not know.
/// </remarks>
internal sealed class WincModuleImage
{
    /// <summary>The flash that the image covers: 512 KB, all of the smallest module.</summary>
    internal const int Size = 0x80000;

    /// <summary>
    /// Sectors that the module's own firmware writes once it runs: which firmware starts, the backup of that,
    /// and the last connection. So a module that has started differs from its image here, and is not damaged.
    /// </summary>
    internal static readonly IReadOnlyList<int> SectorsTheModuleWrites = [0x1000, 0x2000, 0x9000];

    // From image_tool 2.0.1 with flash_image.config of the release: the first 512 KB of the raw image, with
    // the 1 KB of the crystal table set to 0xFF.
    private static readonly Dictionary<string, string> KnownDigests = new(StringComparer.Ordinal)
    {
        ["19.7.7"] = "9543F189E7822C20EA186A9697F96040A275305EEBE4C6AC9E711C8D36C6439E"
    };

    private static readonly string[] RootCertificates =
    [
        "AmazonRootCA1.cer", "BaltimoreCyberTrustRoot.cer", "DigiCert.cer", "DigiCertGlobalRootG2.crt",
        "DigiCertSHA2.cer", "EnTrust.cer", "GlobalSignRoot.cer", "ISRGRootX1.cer", "QuoVadis_Root.cer",
        "VeriSign.cer"
    ];

    private static readonly string[] WebFiles =
    [
        "default.html", "style.css", "favicon.ico", "logo.png", "error.json", "scanresults.json", "ok.json"
    ];

    private readonly byte[] _contents;

    /// <summary>Takes contents as they are. Only <see cref="Load"/> checks them against a known release.</summary>
    internal WincModuleImage(string version, byte[] contents)
    {
        if (contents.Length != Size)
        {
            throw new ArgumentException($"A module image has {Size} bytes, not {contents.Length}.", nameof(contents));
        }

        Version = version;
        _contents = contents;
    }

    /// <summary>The firmware release, for example 19.7.7.</summary>
    internal string Version { get; }

    /// <summary>
    /// Puts the image together from an unpacked firmware package and checks it.
    /// </summary>
    /// <param name="packagePath">A folder that holds the package, at any depth, or a file in that folder.</param>
    /// <param name="version">The release to load, or null for the only one that is there.</param>
    /// <exception cref="InvalidDataException">The package is incomplete, damaged or of an unknown release.</exception>
    internal static WincModuleImage Load(string packagePath, string? version)
    {
        var folder = Directory.Exists(packagePath)
            ? packagePath
            : File.Exists(packagePath)
                ? Path.GetDirectoryName(Path.GetFullPath(packagePath))!
                : throw new FileNotFoundException("WiFi firmware path was not found.", packagePath);

        var (release, releaseFolder) = FindRelease(folder, version);

        byte[] contents;
        try
        {
            contents = Assemble(releaseFolder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException
            or AsnContentException or FormatException or ArgumentException or IndexOutOfRangeException)
        {
            throw new InvalidDataException(
                $"The WiFi firmware package for {release} is incomplete or damaged: {ex.Message} Nothing was " +
                "sent to the board. Download the package again.", ex);
        }

        if (Digest(contents) != KnownDigests[release])
        {
            throw new InvalidDataException(
                $"The WiFi firmware package for {release} does not have the contents that this release has. " +
                "Nothing was sent to the board. Download the package again.");
        }

        return new WincModuleImage(release, contents);
    }

    /// <summary>The flash that one module gets: this image with that module's own crystal table.</summary>
    internal byte[] ForModule(ReadOnlySpan<byte> crystalTable)
    {
        if (!WincCrystalTable.IsValid(crystalTable))
        {
            throw new ArgumentException("This is not a valid crystal table.", nameof(crystalTable));
        }

        var flash = (byte[])_contents.Clone();
        crystalTable.CopyTo(flash.AsSpan(WincCrystalTable.FlashOffset));
        return flash;
    }

    internal static string Digest(byte[] contents) => Convert.ToHexString(SHA256.HashData(contents));

    private static (string Release, string Folder) FindRelease(string folder, string? version)
    {
        var wanted = string.IsNullOrWhiteSpace(version) ? null : version.Trim();
        if (wanted != null && !KnownDigests.ContainsKey(wanted))
        {
            throw new InvalidDataException(
                $"Core cannot write WiFi firmware {wanted} by itself. It knows " +
                $"{string.Join(", ", KnownDigests.Keys)}. Nothing was sent to the board.");
        }

        foreach (var release in KnownDigests.Keys)
        {
            if (wanted != null && release != wanted)
            {
                continue;
            }

            var found = Directory.EnumerateDirectories(folder, release, SearchOption.AllDirectories)
                .Prepend(folder)
                .Where(candidate => Path.GetFileName(Path.TrimEndingDirectorySeparator(candidate)) == release)
                .FirstOrDefault(candidate => Directory.Exists(Path.Combine(candidate, "firmware")));
            if (found != null)
            {
                return (release, Path.GetFullPath(found));
            }
        }

        throw new InvalidDataException(
            $"There is no WiFi firmware {wanted ?? string.Join(" or ", KnownDigests.Keys)} under '{folder}'. " +
            "Nothing was sent to the board.");
    }

    // The package has files/winc1500/<release>, files/winc1500/gain_tables and files/root_certs.
    private static byte[] Assemble(string releaseFolder)
    {
        var chipFolder = Path.GetDirectoryName(releaseFolder)!;
        var flash = new byte[Size];
        flash.AsSpan().Fill(0xFF);

        PutFirmware(flash, 0x00000, "NMIS", Read(releaseFolder, "firmware", "boot_firmware.bin"));
        PutControlSector(flash);
        PutGainTable(flash, File.ReadAllLines(Path.Combine(chipFolder, "gain_tables", "gain.config")));
        PutRootCertificates(flash, Path.Combine(chipFolder, "..", "root_certs"));
        PutWebFiles(flash, Path.Combine(releaseFolder, "http_files"));

        var next = PutFirmware(flash, 0x0A000, "NMIS", Read(releaseFolder, "firmware", "downloader_firmware.bin"));
        PutFirmware(flash, next, "NMID", Read(releaseFolder, "firmware", "wifi_firmware.bin"));
        PutFirmware(flash, 0x45000, "FTMA", Read(releaseFolder, "firmware", "burst_tx_firmware.bin"));
        return flash;
    }

    private static byte[] Read(params string[] path) => File.ReadAllBytes(Path.Combine(path));

    private static int PutFirmware(byte[] flash, int offset, string prefix, byte[] firmware)
    {
        Encoding.ASCII.GetBytes(prefix).CopyTo(flash, offset);
        firmware.CopyTo(flash, offset + 4);

        // The first word of a loadable firmware is its length, and the prefix counts.
        if (prefix != "FTMA")
        {
            PutWord(flash, offset + 4, BinaryPrimitives.ReadUInt32LittleEndian(firmware) + 4);
        }

        return offset + 4 + firmware.Length;
    }

    // Says which of the two firmware slots runs. Slot 1 is the WiFi firmware, slot 2 is empty.
    private static void PutControlSector(byte[] flash)
    {
        const uint empty = 0x23987718;
        uint[] words =
        [
            0x1ABCDEF9, 0x00000401, 0, 0,
            0x0000A000, 0x13301377, 0x00045000, empty,
            0, 0, empty, 0,
            0, empty, 0, 9
        ];
        for (var i = 0; i < words.Length; i++)
        {
            PutWord(flash, 0x1000 + i * 4, words[i]);
        }
    }

    /// <summary>
    /// The transmit gain table: a row per gain stage, each with up to eight gains and the number of the gain
    /// that each of the 20 data rates uses.
    /// </summary>
    private static void PutGainTable(byte[] flash, string[] lines)
    {
        const int start = 0x3400, rows = 14, rowSize = 28, tableEnd = 0x3A40;
        const uint magic = 0x5FB72E6C;

        var rates = lines
            .Where(line => line.StartsWith("wifi gain at ", StringComparison.Ordinal))
            .Select(line => line[(line.IndexOf(" is ", StringComparison.Ordinal) + 4)..].Split(',')
                .Select(gain => double.Parse(gain, CultureInfo.InvariantCulture)).ToArray())
            .ToArray();

        flash.AsSpan(start, tableEnd - start).Clear();
        PutWord(flash, start, magic);
        PutWord(flash, start + 4, magic);
        PutWord(flash, start + 0x14, 1);

        for (var row = 0; row < rows; row++)
        {
            var at = start + 0x20 + row * rowSize;
            var gains = new List<double>();
            for (var rate = 0; rate < rates.Length; rate++)
            {
                // A rate with fewer gains keeps its last one for the other stages.
                var gain = rates[rate][Math.Min(row, rates[rate].Length - 1)];
                var index = gains.IndexOf(gain);
                if (index < 0)
                {
                    index = gains.Count;
                    gains.Add(gain);
                    BinaryPrimitives.WriteUInt16LittleEndian(
                        flash.AsSpan(at + index * 2), (ushort)(1024 * Math.Pow(10, gain / 20)));
                }

                flash[at + 16 + rate / 2] |= (byte)(index << (rate % 2 * 4));
            }
        }
    }

    /// <summary>The certificate authorities that the module trusts: name, dates and public key of each.</summary>
    private static void PutRootCertificates(byte[] flash, string folder)
    {
        byte[] magic = [0x11, 0xF1, 0x12, 0xF2, 0x13, 0xF3, 0x14, 0xF4, 0x15, 0xF5, 0x16, 0xF6, 0x17, 0xF7, 0x18, 0xF8];
        var at = 0x4000;
        magic.CopyTo(flash, at);
        PutWord(flash, at + 16, (uint)RootCertificates.Length);
        at += 20;

        foreach (var file in RootCertificates)
        {
            using var certificate = X509CertificateLoader.LoadCertificateFromFile(Path.Combine(folder, file));
            using var rsa = certificate.GetRSAPublicKey()
                ?? throw new InvalidDataException($"{file} has no RSA key.");
            var key = rsa.ExportParameters(includePrivateParameters: false);

            HashOfName(certificate.SubjectName).CopyTo(flash, at);
            PutTime(flash, at + 20, certificate.NotBefore.ToUniversalTime());
            PutTime(flash, at + 28, certificate.NotAfter.ToUniversalTime());
            PutWord(flash, at + 36, 1);
            BinaryPrimitives.WriteUInt16LittleEndian(flash.AsSpan(at + 40), (ushort)key.Modulus!.Length);
            BinaryPrimitives.WriteUInt16LittleEndian(flash.AsSpan(at + 42), (ushort)key.Exponent!.Length);
            key.Modulus.CopyTo(flash, at + 44);
            key.Exponent.CopyTo(flash, at + 44 + key.Modulus.Length);
            at = Align(at + 44 + key.Modulus.Length + key.Exponent.Length);
        }
    }

    // SHA-1 is what the module looks a certificate up by. It protects nothing here.
    private static byte[] HashOfName(X500DistinguishedName name)
    {
        using var values = new MemoryStream();
        var parts = new AsnReader(name.RawData, AsnEncodingRules.DER).ReadSequence();
        while (parts.HasData)
        {
            var pair = parts.ReadSetOf().ReadSequence();
            pair.ReadObjectIdentifier();
            AsnDecoder.ReadEncodedValue(
                pair.PeekEncodedValue().Span, AsnEncodingRules.DER, out var start, out var length, out _);
            values.Write(pair.ReadEncodedValue().Span.Slice(start, length));
        }

        return SHA1.HashData(values.ToArray());
    }

    private static void PutTime(byte[] flash, int offset, DateTime time)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(flash.AsSpan(offset), (ushort)time.Year);
        byte[] rest = [(byte)time.Month, (byte)time.Day, (byte)time.Hour, (byte)time.Minute, (byte)time.Second, 0];
        rest.CopyTo(flash, offset + 2);
    }

    /// <summary>The pages of the module's own setup server.</summary>
    private static void PutWebFiles(byte[] flash, string folder)
    {
        const int nameLength = 32;
        var at = 0x7000;
        PutWord(flash, at, 0xB00B1502);
        at += 4;

        foreach (var file in WebFiles)
        {
            var contents = File.ReadAllBytes(Path.Combine(folder, file));
            Encoding.ASCII.GetBytes(file + "\0").CopyTo(flash, at);
            PutWord(flash, at + nameLength, (uint)contents.Length);
            contents.CopyTo(flash, at + nameLength + 4);
            at = Align(at + nameLength + 4 + contents.Length);
        }
    }

    private static int Align(int offset) => (offset + 3) & ~3;

    private static void PutWord(byte[] flash, int offset, uint value) =>
        BinaryPrimitives.WriteUInt32LittleEndian(flash.AsSpan(offset), value);
}
