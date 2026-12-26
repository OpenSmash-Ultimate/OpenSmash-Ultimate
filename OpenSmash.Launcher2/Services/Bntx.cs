using System.Buffers.Binary;

namespace OpenSmash.Launcher2.Services;

/// <summary>
/// Reads the first picture of a Switch .bntx texture (the game's UI art: ui/replace/chara/...) into RGBA bytes. Only
/// BC7 (format 0x20xx), which every fighter render uses; anything else returns null. The data is the Tegra GPU's
/// block-linear layout, undone here (as ssbu-recomp/fighter_sdk/tools/brawl/nutexb.py does), then decoded 4x4 block by
/// block. No dependency: the BC7 tables follow bcdec.h (public domain), whose partition and anchor tables are correct
/// where the Khronos specification's are not.
/// </summary>
internal static class Bntx
{
    public sealed record Image(int Width, int Height, byte[] Rgba);

    public static Image? Decode(ReadOnlySpan<byte> file)
    {
        int brti = file.IndexOf("BRTI"u8);
        if (brti < 0 || brti + 0x80 > file.Length) return null;
        var t = file[brti..];
        uint format = BinaryPrimitives.ReadUInt32LittleEndian(t[0x1C..]);
        int width = BinaryPrimitives.ReadInt32LittleEndian(t[0x24..]);
        int height = BinaryPrimitives.ReadInt32LittleEndian(t[0x28..]);
        int blockHeightLog2 = BinaryPrimitives.ReadInt32LittleEndian(t[0x34..]);
        long pointers = (long)BinaryPrimitives.ReadUInt64LittleEndian(t[0x70..]);
        if (format >> 8 != 0x20 || width is <= 0 or > 8192 || height is <= 0 or > 8192 || blockHeightLog2 is < 0 or > 5) return null;
        if (pointers < 0 || pointers + 8 > file.Length) return null;
        long data = (long)BinaryPrimitives.ReadUInt64LittleEndian(file[(int)pointers..]);
        if (data <= 0 || data >= file.Length) return null;

        byte[] swizzled = file[(int)data..].ToArray();
        int blocksWide = (width + 3) / 4, blocksHigh = (height + 3) / 4;
        int gobBlocks = 1 << blockHeightLog2;
        int gobsPerRow = (blocksWide * 16 + 63) / 64;
        var rgba = new byte[width * height * 4];
        bool truncated = false;
        // (the big renders are millions of blocks: a row of blocks per core)
        Parallel.For(0, blocksHigh, (by, state) =>
        {
            Span<byte> block = stackalloc byte[64];
            for (int bx = 0; bx < blocksWide; bx++)
            {
                long at = BlockLinear(bx * 16, by, gobBlocks, gobsPerRow);
                if (at + 16 > swizzled.Length) { truncated = true; state.Stop(); return; }
                Bc7.DecodeBlock(swizzled.AsSpan((int)at, 16), block);
                for (int py = 0; py < 4; py++)
                {
                    int y = by * 4 + py;
                    if (y >= height) break;
                    for (int px = 0; px < 4; px++)
                    {
                        int x = bx * 4 + px;
                        if (x >= width) break;
                        block.Slice((py * 4 + px) * 4, 4).CopyTo(rgba.AsSpan((y * width + x) * 4, 4));
                    }
                }
            }
        });
        return truncated ? null : new Image(width, height, rgba);
    }

    /// <summary>Where byte x of row y (a row of 4x4 blocks) is in the GPU's layout: 64-byte x 8-row GOBs, gobBlocks of
    /// them stacked into a block, the blocks left to right.</summary>
    static long BlockLinear(int x, int y, int gobBlocks, int gobsPerRow) =>
        (long)(y / (8 * gobBlocks)) * 512 * gobBlocks * gobsPerRow
        + (x / 64) * 512 * gobBlocks
        + (y % (8 * gobBlocks) / 8) * 512
        + (x % 64 / 32) * 256
        + (y % 8 / 2) * 64
        + (x % 32 / 16) * 32
        + (y % 2) * 16
        + (x % 16);
}

/// <summary>One BC7 block (16 bytes) to 4x4 RGBA pixels (64 bytes), all eight modes.</summary>
internal static class Bc7
{
    // which subset each pixel belongs to: 64 shapes for two subsets, 64 for three (16 digits each, row by row)
    const string Partitions2 =
        "0011001100110011000100010001000101110111011101110001001100110111000000010001001100110111011111110001001101111111" +
        "0000000100110111000000000001001100110111111111110000000101111111000000000001011100010111111111110000000011111111" +
        "0000111111111111000000000000111100001000111011110111000100000000000000001000111001110011000100000011000100000000" +
        "0000100011001110000000001000110001110011001100010011000100010000000010001000110001100110011001100011011001101100" +
        "0001011111101000000011111111000001110001100011100011100110011100010101010101010100001111000011110101101001011010" +
        "0011001111001100001111000011110001010101101010100110100101101001010110101010010101110011110011100001001111001000" +
        "0011001001001100001110111101110001101001100101100011110011000011011001101001100100000110011000000100111001000000" +
        "0010011100100000000000100111001000000100111001000110110010010011001101101100100101100011100111000011100111000110" +
        "0110110011001001011000110011100101111110100000010001100011100111000011110011001100110011111100000010001011101110" +
        "0100010001110111";
    const string Partitions3 =
        "0011001102212222000100112211222100002001221122110222002200110111000000001122112200110011002200220022002211111111" +
        "0011001122112211000000001111222200001111111122220000111122222222001200120012001201120112011201120122012201220122" +
        "0011011211221222001120012200222000010011011211220111001120012200000011221122112200220022002211110111011102220222" +
        "0001000122212221000000110122012200001100221022100122012200110000001200121122222201101221122101100000011012211221" +
        "0022110211020022011001102002222200110122012200110000200022112221000000021122122202220022001200110011001200220222" +
        "0120012001200120000011112222000001201201201201200120201212010120001122001122001100111122220000110101010122222222" +
        "0000000021212121002211220022112200220011002200110220122102201221010122222222010100002121212121210101010101012222" +
        "0222011102220111000211120002111200002112211221120222011101110222000211121112000201100110011022220000000021122112" +
        "0110011022222222002200110011002200221122112200220000000000002112000200010002000102221222022212220101222222222222" +
        "0111201122012220";
    static readonly byte[] Anchor2 =
    [
        15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 2, 8, 2, 2, 8, 8, 15, 2, 8, 2, 2, 8, 8, 2, 2,
        15, 15, 6, 8, 2, 8, 15, 15, 2, 8, 2, 2, 2, 15, 15, 6, 6, 2, 6, 8, 15, 15, 2, 2, 15, 15, 15, 15, 15, 2, 2, 15,
    ];
    static readonly byte[] Anchor3A =
    [
        3, 3, 15, 15, 8, 3, 15, 15, 8, 8, 6, 6, 6, 5, 3, 3, 3, 3, 8, 15, 3, 3, 6, 10, 5, 8, 8, 6, 8, 5, 15, 15,
        8, 15, 3, 5, 6, 10, 8, 15, 15, 3, 15, 5, 15, 15, 15, 15, 3, 15, 5, 5, 5, 8, 5, 10, 5, 10, 8, 13, 15, 12, 3, 3,
    ];
    static readonly byte[] Anchor3B =
    [
        15, 8, 8, 3, 15, 15, 3, 8, 15, 15, 15, 15, 15, 15, 15, 8, 15, 8, 15, 3, 15, 8, 15, 8, 3, 15, 6, 10, 15, 15, 10, 8,
        15, 3, 15, 10, 10, 8, 9, 10, 6, 15, 8, 15, 3, 6, 6, 8, 15, 3, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 3, 15, 15, 8,
    ];
    static readonly int[] Weights2 = [0, 21, 43, 64];
    static readonly int[] Weights3 = [0, 9, 18, 27, 37, 46, 55, 64];
    static readonly int[] Weights4 = [0, 4, 9, 13, 17, 21, 26, 30, 34, 38, 43, 47, 51, 55, 60, 64];

    // per mode: subsets, partition bits, rotation bits, index-selection bit, color bits, alpha bits, p-bits (0 none,
    // 1 per endpoint, 2 shared per subset), index bits, second index bits
    static readonly int[] Subsets = [3, 2, 3, 2, 1, 1, 1, 2];
    static readonly int[] PartitionBits = [4, 6, 6, 6, 0, 0, 0, 6];
    static readonly int[] ColorBits = [4, 6, 5, 7, 5, 7, 7, 5];
    static readonly int[] AlphaBits = [0, 0, 0, 0, 6, 8, 7, 5];
    static readonly int[] PBits = [1, 2, 0, 1, 0, 0, 1, 1];
    static readonly int[] IndexBits = [3, 3, 2, 2, 2, 2, 4, 2];
    static readonly int[] IndexBits2 = [0, 0, 0, 0, 3, 2, 0, 0];

    ref struct Bits(ReadOnlySpan<byte> block)
    {
        ulong _low = BinaryPrimitives.ReadUInt64LittleEndian(block), _high = BinaryPrimitives.ReadUInt64LittleEndian(block[8..]);

        public int Read(int count)
        {
            if (count == 0) return 0;
            int value = (int)(_low & ((1UL << count) - 1));
            _low = (_low >> count) | (_high << (64 - count));
            _high >>= count;
            return value;
        }
    }

    static int[] WeightsFor(int bits) => bits switch { 2 => Weights2, 3 => Weights3, _ => Weights4 };

    static int Lerp(int a, int b, int[] weights, int index) => (a * (64 - weights[index]) + b * weights[index] + 32) >> 6;

    public static void DecodeBlock(ReadOnlySpan<byte> source, Span<byte> rgba)
    {
        var bits = new Bits(source);
        int mode = 0;
        while (mode < 8 && bits.Read(1) == 0) mode++;
        if (mode == 8)
        {
            rgba[..64].Clear();
            return;
        }

        int subsets = Subsets[mode];
        int partition = bits.Read(PartitionBits[mode]);
        int rotation = mode is 4 or 5 ? bits.Read(2) : 0;
        int selection = mode == 4 ? bits.Read(1) : 0;
        int endpoints = subsets * 2;
        Span<int> ep = stackalloc int[6 * 4];
        for (int c = 0; c < 3; c++)
            for (int e = 0; e < endpoints; e++)
                ep[e * 4 + c] = bits.Read(ColorBits[mode]);
        if (AlphaBits[mode] > 0)
            for (int e = 0; e < endpoints; e++)
                ep[e * 4 + 3] = bits.Read(AlphaBits[mode]);

        int pbit = PBits[mode];
        if (pbit != 0)
        {
            for (int i = 0; i < endpoints * 4; i++) ep[i] <<= 1;
            if (pbit == 2)
            {
                for (int s = 0; s < 2; s++)
                {
                    int p = bits.Read(1);
                    for (int c = 0; c < 3; c++) { ep[(s * 2) * 4 + c] |= p; ep[(s * 2 + 1) * 4 + c] |= p; }
                }
            }
            else
            {
                for (int e = 0; e < endpoints; e++)
                {
                    int p = bits.Read(1);
                    for (int c = 0; c < 4; c++) ep[e * 4 + c] |= p;
                }
            }
        }
        int colorPrecision = ColorBits[mode] + (pbit != 0 ? 1 : 0);
        int alphaPrecision = AlphaBits[mode] + (pbit != 0 ? 1 : 0);
        for (int e = 0; e < endpoints; e++)
        {
            for (int c = 0; c < 3; c++)
            {
                int v = ep[e * 4 + c] << (8 - colorPrecision);
                ep[e * 4 + c] = v | (v >> colorPrecision);
            }
            if (AlphaBits[mode] == 0) ep[e * 4 + 3] = 255;
            else
            {
                int v = ep[e * 4 + 3] << (8 - alphaPrecision);
                ep[e * 4 + 3] = v | (v >> alphaPrecision);
            }
        }

        int indexBits = IndexBits[mode], indexBits2 = IndexBits2[mode];
        var weights = WeightsFor(indexBits);
        var weights2 = WeightsFor(indexBits2);
        Span<int> subset = stackalloc int[16];
        Span<int> index = stackalloc int[16];
        for (int i = 0; i < 16; i++)
        {
            subset[i] = subsets switch
            {
                2 => Partitions2[partition * 16 + i] - '0',
                3 => Partitions3[partition * 16 + i] - '0',
                _ => 0,
            };
            bool anchor = i == 0 || (subsets == 2 && i == Anchor2[partition])
                || (subsets == 3 && (i == Anchor3A[partition] || i == Anchor3B[partition]));
            index[i] = bits.Read(anchor ? indexBits - 1 : indexBits);
        }
        for (int i = 0; i < 16; i++)
        {
            int a0 = subset[i] * 2 * 4, a1 = a0 + 4;
            int r, g, b, a;
            if (indexBits2 == 0)
            {
                r = Lerp(ep[a0], ep[a1], weights, index[i]);
                g = Lerp(ep[a0 + 1], ep[a1 + 1], weights, index[i]);
                b = Lerp(ep[a0 + 2], ep[a1 + 2], weights, index[i]);
                a = Lerp(ep[a0 + 3], ep[a1 + 3], weights, index[i]);
            }
            else
            {
                int index2 = bits.Read(i == 0 ? indexBits2 - 1 : indexBits2);
                var (cw, ci, aw, ai) = selection == 0 ? (weights, index[i], weights2, index2) : (weights2, index2, weights, index[i]);
                r = Lerp(ep[a0], ep[a1], cw, ci);
                g = Lerp(ep[a0 + 1], ep[a1 + 1], cw, ci);
                b = Lerp(ep[a0 + 2], ep[a1 + 2], cw, ci);
                a = Lerp(ep[a0 + 3], ep[a1 + 3], aw, ai);
            }
            switch (rotation)
            {
                case 1: (r, a) = (a, r); break;
                case 2: (g, a) = (a, g); break;
                case 3: (b, a) = (a, b); break;
            }
            rgba[i * 4] = (byte)r;
            rgba[i * 4 + 1] = (byte)g;
            rgba[i * 4 + 2] = (byte)b;
            rgba[i * 4 + 3] = (byte)a;
        }
    }
}
