using System.Buffers.Binary;
using System.IO.Compression;
using Factory.Contracts.Artifacts;

namespace Factory.Orchestrator.Agents;

/// <summary>
/// Draws a small wireframe PNG of a MudBlazor page for each device, so Simulated mode has real images to show
/// in the dashboard's Desktop / Tablet / Mobile tabs. No imaging library needed: raw RGB rows, zlib, CRC-32.
/// </summary>
public static class PlaceholderScreenshot
{
    private static readonly uint[] CrcTable = BuildCrcTable();

    private static readonly byte[] Background = [0xF5, 0xF5, 0xF5];
    private static readonly byte[] Primary = [0x59, 0x4A, 0xE2];
    private static readonly byte[] Surface = [0xFF, 0xFF, 0xFF];
    private static readonly byte[] Line = [0xE0, 0xE0, 0xE0];
    private static readonly byte[] Text = [0x9E, 0x9E, 0x9E];
    private static readonly byte[] Heading = [0x42, 0x42, 0x42];
    private static readonly byte[] Overflow = [0xE5, 0x39, 0x35];

    /// <summary>Viewport sizes used by tools/playwright-audit/audit.mjs.</summary>
    public static (int Width, int Height) Viewport(DeviceKind device) => device switch
    {
        DeviceKind.Desktop => (1440, 900),
        DeviceKind.Tablet => (768, 1024),
        _ => (390, 844),
    };

    public static byte[] Create(DeviceKind device, int rows = 8, bool overflow = false)
    {
        var (vw, vh) = Viewport(device);
        int w = vw / 3, h = vh / 3;
        var pixels = new byte[w * h * 3];
        Fill(pixels, w, 0, 0, w, h, Background);
        Fill(pixels, w, 0, 0, w, 20, Primary);                       // app bar
        Fill(pixels, w, 8, 7, 14, 6, Surface);                         // menu icon

        var left = 8;
        if (device == DeviceKind.Desktop)
        {
            Fill(pixels, w, 0, 20, 80, h - 20, Surface);               // drawer
            for (var i = 0; i < 5; i++)
            {
                Fill(pixels, w, 10, 34 + (i * 16), 50, 5, Text);
            }

            left = 92;
        }

        Fill(pixels, w, left, 30, Math.Min(140, w - left - 8), 9, Heading);    // h1
        var top = 48;
        if (device == DeviceKind.Mobile)
        {
            // Tables stack into cards below the sm breakpoint.
            for (var r = 0; r < rows && top + 46 < h; r++, top += 50)
            {
                Fill(pixels, w, left, top, w - (2 * left), 44, Surface);
                for (var line = 0; line < 4; line++)
                {
                    Fill(pixels, w, left + 6, top + 6 + (line * 9), 30, 4, Text);
                    Fill(pixels, w, w - left - 50, top + 6 + (line * 9), 40, 4, Heading);
                }
            }
        }
        else
        {
            var width = w - left - 8;
            Fill(pixels, w, left, top, width, 14, Surface);
            Fill(pixels, w, left, top + 14, width, 1, Line);
            for (var c = 0; c < 5; c++)
            {
                Fill(pixels, w, left + 6 + (c * width / 5), top + 5, 24, 4, Heading);
            }

            for (var r = 0; r < rows && top + 30 < h; r++)
            {
                top += 15;
                Fill(pixels, w, left, top, width, 14, Surface);
                Fill(pixels, w, left, top + 14, width, 1, Line);
                for (var c = 0; c < 5; c++)
                {
                    Fill(pixels, w, left + 6 + (c * width / 5), top + 5, 18 + (((r + c) % 3) * 6), 4, Text);
                }
            }
        }

        if (overflow)
        {
            Fill(pixels, w, w - 3, 20, 3, h - 20, Overflow);
        }

        return Encode(w, h, pixels);
    }

    private static void Fill(byte[] pixels, int stride, int x, int y, int width, int height, byte[] rgb)
    {
        var rowsTotal = pixels.Length / (stride * 3);
        for (var row = Math.Max(0, y); row < Math.Min(rowsTotal, y + height); row++)
        {
            for (var col = Math.Max(0, x); col < Math.Min(stride, x + width); col++)
            {
                var i = ((row * stride) + col) * 3;
                pixels[i] = rgb[0];
                pixels[i + 1] = rgb[1];
                pixels[i + 2] = rgb[2];
            }
        }
    }

    private static byte[] Encode(int width, int height, byte[] rgb)
    {
        using var raw = new MemoryStream();
        using (var z = new ZLibStream(raw, CompressionLevel.Optimal, leaveOpen: true))
        {
            for (var row = 0; row < height; row++)
            {
                z.WriteByte(0); // filter: none
                z.Write(rgb, row * width * 3, width * 3);
            }
        }

        using var png = new MemoryStream();
        png.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        var header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header, width);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), height);
        header[8] = 8;  // bit depth
        header[9] = 2;  // colour type: RGB
        WriteChunk(png, "IHDR"u8, header);
        WriteChunk(png, "IDAT"u8, raw.ToArray());
        WriteChunk(png, "IEND"u8, []);
        return png.ToArray();
    }

    private static void WriteChunk(Stream stream, ReadOnlySpan<byte> type, byte[] data)
    {
        Span<byte> length = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(length, data.Length);
        stream.Write(length);
        stream.Write(type);
        stream.Write(data);
        var crc = 0xFFFFFFFFu;
        foreach (var b in type)
        {
            crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        }

        foreach (var b in data)
        {
            crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        }

        Span<byte> crcBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crcBytes, crc ^ 0xFFFFFFFFu);
        stream.Write(crcBytes);
    }

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            var c = n;
            for (var k = 0; k < 8; k++)
            {
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            }

            table[n] = c;
        }

        return table;
    }
}
