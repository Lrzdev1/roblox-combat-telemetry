using System.Buffers.Binary;
using System.IO.Compression;

namespace CombatTelemetry.Infrastructure;

/// <summary>
/// Renders the Combat Telemetry crossed-blades brand mark as a PNG in pure C# (no image library dependencies)
/// for Windows, macOS and Linux system tray icons.
/// </summary>
public static class TrayIconArt
{
    /// <summary>Encodes the brand mark at <paramref name="size"/>×<paramref name="size"/> RGBA PNG.</summary>
    public static byte[] RenderPng(int size = 32, bool transparentBackground = false)
    {
        var rgba = new byte[size * size * 4];
        var scale = size / 24.0;
        var cornerRadius = 5.5 * scale;
        var bladeHalfWidth = 1.15 * scale;

        for (var py = 0; py < size; py++)
        {
            for (var px = 0; px < size; px++)
            {
                var x = px + 0.5;
                var y = py + 0.5;
                var idx = ((py * size) + px) * 4;

                // Rounded square badge (#09090b with subtle #34343a border) unless transparent template is requested.
                byte r = 0, g = 0, b = 0, a = 0;
                if (!transparentBackground)
                {
                    var dBox = RoundedBoxDistance(x - (size / 2.0), y - (size / 2.0), (size / 2.0) - 0.5, (size / 2.0) - 0.5, cornerRadius);
                    if (dBox > 0.7)
                    {
                        continue;
                    }

                    var alpha = (byte)Math.Clamp((int)Math.Round((0.7 - dBox) / 1.4 * 255), 0, 255);
                    if (dBox > -1.1)
                    {
                        r = 0x34;
                        g = 0x34;
                        b = 0x3a;
                    }
                    else
                    {
                        r = 0x09;
                        g = 0x09;
                        b = 0x0b;
                    }

                    a = alpha;
                }

                // Crossed blades + cross-guards in 24×24 brand coordinates.
                var vx = x / scale;
                var vy = y / scale;
                var bladeDist = Math.Min(
                    Math.Min(SegmentDistance(vx, vy, 3.8, 20.2, 20.0, 4.0), SegmentDistance(vx, vy, 20.2, 20.2, 4.0, 4.0)),
                    Math.Min(SegmentDistance(vx, vy, 4.5, 15.5, 8.5, 19.5), SegmentDistance(vx, vy, 15.5, 19.5, 19.5, 15.5))) * scale;

                if (bladeDist <= bladeHalfWidth)
                {
                    r = 0xf4;
                    g = 0xf4;
                    b = 0xf5;
                    a = 255;
                }

                // Contact diamond at center (12, 11) in accent blue (#4a8ad6).
                var diamond = (Math.Abs(vx - 12.0) + Math.Abs(vy - 11.0)) * scale;
                if (diamond <= 2.3 * scale)
                {
                    r = 0x4a;
                    g = 0x8a;
                    b = 0xd6;
                    a = 255;
                }

                rgba[idx] = r;
                rgba[idx + 1] = g;
                rgba[idx + 2] = b;
                rgba[idx + 3] = a;
            }
        }

        return EncodePng(size, size, rgba);
    }

    private static double RoundedBoxDistance(double px, double py, double bx, double by, double r)
    {
        var qx = Math.Abs(px) - bx + r;
        var qy = Math.Abs(py) - by + r;
        return Math.Sqrt((Math.Max(qx, 0) * Math.Max(qx, 0)) + (Math.Max(qy, 0) * Math.Max(qy, 0))) + Math.Min(Math.Max(qx, qy), 0) - r;
    }

    private static double SegmentDistance(double px, double py, double ax, double ay, double bx, double by)
    {
        var abx = bx - ax;
        var aby = by - ay;
        var lenSq = (abx * abx) + (aby * aby);
        var t = lenSq <= 0 ? 0 : Math.Clamp((((px - ax) * abx) + ((py - ay) * aby)) / lenSq, 0, 1);
        var dx = px - (ax + (t * abx));
        var dy = py - (ay + (t * aby));
        return Math.Sqrt((dx * dx) + (dy * dy));
    }

    private static byte[] EncodePng(int width, int height, byte[] rgba)
    {
        using var output = new MemoryStream();
        output.Write([137, 80, 78, 71, 13, 10, 26, 10]); // PNG signature

        var ihdr = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(0, 4), width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4, 4), height);
        ihdr[8] = 8; // bit depth
        ihdr[9] = 6; // RGBA
        WriteChunk(output, "IHDR"u8, ihdr);

        using var raw = new MemoryStream();
        for (var y = 0; y < height; y++)
        {
            raw.WriteByte(0); // filter type: None
            raw.Write(rgba, y * width * 4, width * 4);
        }

        using var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionLevel.SmallestSize, leaveOpen: true))
        {
            zlib.Write(raw.ToArray());
        }

        WriteChunk(output, "IDAT"u8, compressed.ToArray());
        WriteChunk(output, "IEND"u8, []);
        return output.ToArray();
    }

    private static void WriteChunk(Stream output, ReadOnlySpan<byte> type, byte[] data)
    {
        Span<byte> len = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(len, data.Length);
        output.Write(len);
        output.Write(type);
        output.Write(data);

        var crc = ComputeCrc32(type, data);
        Span<byte> crcBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crcBytes, crc);
        output.Write(crcBytes);
    }

    private static uint ComputeCrc32(ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFF;
        foreach (var b in type)
        {
            crc = UpdateCrc(crc, b);
        }

        foreach (var b in data)
        {
            crc = UpdateCrc(crc, b);
        }

        return crc ^ 0xFFFFFFFF;
    }

    private static uint UpdateCrc(uint crc, byte b)
    {
        crc ^= b;
        for (var i = 0; i < 8; i++)
        {
            crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320 : crc >> 1;
        }

        return crc;
    }
}
