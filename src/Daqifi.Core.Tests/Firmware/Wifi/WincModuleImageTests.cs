using System.Security.Cryptography;
using Daqifi.Core.Firmware.Wifi;
using Daqifi.Core.Tests.TestSupport;

namespace Daqifi.Core.Tests.Firmware.Wifi;

public sealed class WincModuleImageTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("daqifi-winc-image-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    // Digests of the 1 KB at 0x3000 of images that Microchip's image_tool 2.0.1 made with these offsets:
    // no offset, small, large, negative, and with bit 15 set, which means "no sign".
    [Theory]
    [InlineData(0x0000, "CBFF7E0E364A31C1079220F4F37DEC4D79ADE9B0630C4AD95F47FE8312DC6838")]
    [InlineData(0x0001, "DD99F7D277CD8C1097167763ECF24398670248DCC64DD77CF6EB39572127547D")]
    [InlineData(0x0123, "936994B81D214DF7706B65376FDCA407D7B4BEEA359D62483A0016AD6259F3E6")]
    [InlineData(0x08D6, "CF1283C6944697169E94477D0344B9E97C0125BC38DBFFDFC9839BAE4138D192")]
    [InlineData(0x4000, "A838A3F160B08F67D818BC152754399082EA3BCCEF335EADF458BC0156D6737C")]
    [InlineData(0x4001, "110D06F437ABB71C7133A8C5AB8AD1B5A93FB56E54A26D422806AF8712F1F994")]
    [InlineData(0x7FFF, "19F1336C6741462DBD34AA2FD7C5BD4FB185B34ACDEC6CDF407F25E2964A9E15")]
    [InlineData(0x8123, "33A324A7EF900A64645A2F5CD50DA2A0D6A391189C129864E2FEFD9D67197B59")]
    [InlineData(0xFFFF, "BF94CE1A90187ED53E61369DE6A5F77E8B635F148C2A0F9EF477400265B480A2")]
    public void CrystalTable_IsTheOneOfMicrochipsTool(int offset, string digest)
    {
        byte[][] spellings =
        [
            WincCrystalTable.Build((ushort)offset), WincCrystalTable.Build((ushort)offset, roundLastChannelUp: true)
        ];

        Assert.Contains(digest, spellings.Select(table => Convert.ToHexString(SHA256.HashData(table))));
        Assert.All(spellings, table => Assert.True(WincCrystalTable.IsValid(table)));
    }

    [Fact]
    public void CrystalTable_WithOneChangedBit_IsNotValid()
    {
        var table = WincCrystalTable.Build(0x0123);

        // Bit 15 of a positive offset says "no sign" and changes nothing.
        const int noSign = 4 * 8 + 15;
        foreach (var bit in Enumerable.Range(0, table.Length * 8).Where(bit => bit != noSign))
        {
            table[bit / 8] ^= (byte)(1 << bit % 8);
            Assert.False(WincCrystalTable.IsValid(table), $"Bit {bit} was not noticed.");
            table[bit / 8] ^= (byte)(1 << bit % 8);
        }

        Assert.True(WincCrystalTable.IsValid(table));
    }

    [Theory]
    [InlineData(0xFF)]
    [InlineData(0x00)]
    public void CrystalTable_OfOneValueOnly_IsNotValid(byte value) =>
        Assert.False(WincCrystalTable.IsValid(Enumerable.Repeat(value, WincCrystalTable.Length).ToArray()));

    [Fact]
    public void Load_OfAnUnknownRelease_IsRefused()
    {
        var error = Assert.Throws<InvalidDataException>(() => WincModuleImage.Load(_folder, "19.6.1"));

        Assert.Contains("19.6.1", error.Message, StringComparison.Ordinal);
        Assert.Contains("Nothing was sent", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Load_OfAFolderWithoutARelease_IsRefused() =>
        Assert.Throws<InvalidDataException>(() => WincModuleImage.Load(_folder, null));

    [Fact]
    public void Load_OfAnIncompletePackage_SaysSo()
    {
        Directory.CreateDirectory(Path.Combine(_folder, "files", "winc1500", "19.7.7", "firmware"));

        var error = Assert.Throws<InvalidDataException>(() => WincModuleImage.Load(_folder, "19.7.7"));

        Assert.Contains("incomplete or damaged", error.Message, StringComparison.Ordinal);
    }

    // The package is Microchip's and not in this repository. DAQIFI_WINC_PACKAGE names a folder with an
    // unpacked release of daqifi/winc1500-Manual-UART-Firmware-Update.
    [EnvFact("DAQIFI_WINC_PACKAGE", "Needs the WiFi firmware package. Name its folder in DAQIFI_WINC_PACKAGE.")]
    public void Load_OfTheRealPackage_GivesTheImageOfMicrochipsTool()
    {
        // Load compares the digest with the one of image_tool's output.
        var image = WincModuleImage.Load(PackagePath, null);

        Assert.Equal("19.7.7", image.Version);
    }

    [EnvFact("DAQIFI_WINC_PACKAGE", "Needs the WiFi firmware package. Name its folder in DAQIFI_WINC_PACKAGE.")]
    public void Load_OfTheRealPackageWithOneChangedByte_IsRefused()
    {
        foreach (var file in Directory.EnumerateFiles(PackagePath, "*", SearchOption.AllDirectories)
                     .Where(path => path.Contains("winc1500", StringComparison.Ordinal)
                         || path.Contains("root_certs", StringComparison.Ordinal)))
        {
            var copy = Path.Combine(_folder, Path.GetRelativePath(PackagePath, file));
            Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
            File.Copy(file, copy);
        }

        Assert.NotNull(WincModuleImage.Load(_folder, "19.7.7"));

        var firmware = Directory.EnumerateFiles(_folder, "wifi_firmware.bin", SearchOption.AllDirectories).Single();
        var contents = File.ReadAllBytes(firmware);
        contents[123_456] ^= 1;
        File.WriteAllBytes(firmware, contents);

        Assert.Throws<InvalidDataException>(() => WincModuleImage.Load(_folder, "19.7.7"));
    }

    private static string PackagePath => Environment.GetEnvironmentVariable("DAQIFI_WINC_PACKAGE")!;
}
