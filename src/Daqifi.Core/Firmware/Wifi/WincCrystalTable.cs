using System.Buffers.Binary;

namespace Daqifi.Core.Firmware.Wifi;

/// <summary>
/// The radio table of one WINC1500 module: the crystal offset that the factory measured for that module,
/// and what the module needs to tune each WiFi channel with it.
/// </summary>
/// <remarks>
/// This is the only part of the module's flash that belongs to one module and not to a firmware release.
/// A module with the table of another one tunes beside its channels. So Core never makes this table: it
/// reads the one that is there, checks it number by number, and writes back the same bytes.
/// <para>
/// Microchip's <c>image_tool</c> 2.0.1 makes two tables for the same offset. The Linux build calculates with
/// 80-bit numbers, the 64-bit Windows build with 64-bit ones, which are too short for the last number of a
/// channel: it comes out even, and for some channels one beside the right value. Nothing else differs. The
/// rules were compared with the Linux build for some hundred offsets, and with the Windows build for all.
/// </para>
/// </remarks>
internal static class WincCrystalTable
{
    /// <summary>Where the table starts in the module's flash.</summary>
    internal const int FlashOffset = 0x3000;

    /// <summary>The bytes that are kept: everything up to the gain table.</summary>
    internal const int Length = 0x400;

    internal const int ChannelCount = 14;
    internal const int WordsPerChannel = 8;

    /// <summary>Bytes of the table that hold something. The rest stays erased.</summary>
    internal const int UsedLength = (2 + ChannelCount * WordsPerChannel) * 4;

    internal const uint Magic = 0x12345675;

    private const double CrystalMegahertz = 26;
    private const double SynthesizerReferenceMegahertz = 2400;

    // Numbers that the vendor's tool writes for every offset, per channel. The last one is what its 64-bit
    // Windows build writes instead of Phase. The last row is channel 14 when its first number rounds up,
    // which depends on the offset.
    private static readonly (uint Fraction, uint Phase, uint WindowsPhase)[] ChannelConstants =
    [
        (0x6F325C38, 0x3BBBBBBC, 0x3BBBBBBC), (0x2E658C7C, 0x4CCCCCCD, 0x4CCCCCCC),
        (0x404EF99B, 0x5DDDDDDE, 0x5DDDDDDE), (0x08BB83DB, 0x6EEEEEEF, 0x6EEEEEEE),
        (0x6BB369AB, 0x00000000, 0x00000000), (0x4D79ABB6, 0x11111111, 0x11111112),
        (0x128B72E9, 0x22222222, 0x22222222), (0x1F9F7856, 0x33333333, 0x33333334),
        (0x59A56EF3, 0x44444444, 0x44444444), (0x25C56F34, 0x55555555, 0x55555556),
        (0x695F646D, 0x66666666, 0x66666666), (0x0A0A7C03, 0x77777777, 0x77777778),
        (0x6D94965B, 0x08888889, 0x08888888), (0x5DC017DB, 0x44444444, 0x44444444),
        (0x4DD185CB, 0x55555555, 0x55555556)
    ];

    /// <summary>
    /// True when <paramref name="table"/> is a complete table whose every number fits the crystal offset
    /// it names. A table that was erased, half written or damaged is not.
    /// </summary>
    internal static bool IsValid(ReadOnlySpan<byte> table)
    {
        if (table.Length != Length)
        {
            return false;
        }

        var offset = Word(table, 1);
        if (offset > ushort.MaxValue)
        {
            return false;
        }

        // Channel 14 has two spellings, and the offset decides which. Either is right. So is the table of
        // either build of the vendor's tool, but not a mix of the two.
        return table.SequenceEqual(Build((ushort)offset))
            || table.SequenceEqual(Build((ushort)offset, roundLastChannelUp: true))
            || table.SequenceEqual(Build((ushort)offset, windowsTool: true))
            || table.SequenceEqual(Build((ushort)offset, roundLastChannelUp: true, windowsTool: true));
    }

    /// <summary>Works out the whole table for one crystal offset, to compare a module's table with.</summary>
    internal static byte[] Build(
        ushort crystalOffset, bool roundLastChannelUp = false, bool windowsTool = false)
    {
        var table = new byte[Length];
        table.AsSpan().Fill(0xFF);
        Put(table, 0, Magic);
        Put(table, 1, crystalOffset);

        var correction = 1 + PartsPerMillion(crystalOffset) * 1e-6;
        for (var channel = 0; channel < ChannelCount; channel++)
        {
            var last = channel == ChannelCount - 1;
            double megahertz = last ? 2484 : 2412 + 5 * channel;
            var up = last && roundLastChannelUp;
            var (fraction, phase, windowsPhase) = ChannelConstants[up ? ChannelCount : channel];
            var word = 2 + channel * WordsPerChannel;

            var divider = (uint)Math.Floor(megahertz / (CrystalMegahertz * correction) * (1 << 19) + 0.5);
            Put(table, word, divider | 0x80000000);
            Put(table, word + 1, (uint)(megahertz / 5 * (1 << 16)) + (up ? 1u : 0u));
            Put(table, word + 2, (uint)(SynthesizerReferenceMegahertz / megahertz * (1 << 22)));
            Put(table, word + 3, (uint)Math.Floor(megahertz / SynthesizerReferenceMegahertz * (1 << 11) + 0.5));
            Put(table, word + 4, fraction);
            Put(table, word + 5, (uint)(megahertz / SynthesizerReferenceMegahertz * (1 << 22)));
            Put(table, word + 6, (uint)Math.Floor(SynthesizerReferenceMegahertz / megahertz * (1 << 11) + 0.5));
            Put(table, word + 7, windowsTool ? windowsPhase : phase);
        }

        return table;
    }

    /// <summary>
    /// The offset is in 1/64 parts per million: 15 bits with a sign, or 15 bits without one when bit 15 is set.
    /// </summary>
    private static double PartsPerMillion(ushort offset)
    {
        var magnitude = offset & 0x7FFF;
        var signed = (offset & 0x8000) == 0 && magnitude > 0x4000 ? magnitude - 0x8000 : magnitude;
        return signed / 64.0;
    }

    private static uint Word(ReadOnlySpan<byte> table, int index) =>
        BinaryPrimitives.ReadUInt32LittleEndian(table[(index * 4)..]);

    private static void Put(byte[] table, int index, uint value) =>
        BinaryPrimitives.WriteUInt32LittleEndian(table.AsSpan(index * 4), value);
}
