using System.Text;

namespace OpenCodeNet.Util;

/// <summary>
/// QR Code encoder (ISO/IEC 18004) for byte-mode text at error correction level L, plus SVG and
/// terminal Unicode renderers (upstream qr.ts, following Project Nayuki's QR Code generator, MIT).
/// </summary>
public static class QrCode
{
    private static readonly int[] EccPerBlock =
    [
        7, 10, 15, 20, 26, 18, 20, 24, 30, 18, 20, 24, 26, 30, 22, 24, 28, 30, 28, 28, 28, 28, 30, 30, 26, 28, 30,
        30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30, 30,
    ];
    private static readonly int[] Blocks =
    [
        1, 1, 1, 1, 1, 2, 2, 2, 2, 4, 4, 4, 4, 4, 6, 6, 6, 6, 7, 8, 8, 9, 9, 10, 12, 12, 12, 13, 14, 15, 16, 17, 18,
        19, 19, 20, 21, 22, 24, 25,
    ];

    private delegate bool Mask(int x, int y);
    private static readonly Mask[] Masks =
    [
        (x, y) => (x + y) % 2 == 0,
        (_, y) => y % 2 == 0,
        (x, _) => x % 3 == 0,
        (x, y) => (x + y) % 3 == 0,
        (x, y) => (x / 3 + y / 2) % 2 == 0,
        (x, y) => (x * y) % 2 + (x * y) % 3 == 0,
        (x, y) => ((x * y) % 2 + (x * y) % 3) % 2 == 0,
        (x, y) => ((x + y) % 2 + (x * y) % 3) % 2 == 0,
    ];

    /// <summary>Encodes text as UTF-8 into the smallest QR Code that fits; rows of modules without a quiet zone.</summary>
    public static bool[][] Encode(string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        int version = 0;
        for (var v = 1; v <= 40; v++)
            if (4 + (v < 10 ? 8 : 16) + bytes.Length * 8 <= DataCapacity(v) * 8) { version = v; break; }
        if (version == 0) throw new ArgumentOutOfRangeException(nameof(text),
            $"Text is too long for a QR Code: {bytes.Length} bytes");

        var size = version * 4 + 17;
        var modules = new bool[size][];
        var reserved = new bool[size][];
        for (var i = 0; i < size; i++) { modules[i] = new bool[size]; reserved[i] = new bool[size]; }
        DrawFunctionPatterns(version, size, (x, y, dark) => { modules[y][x] = dark; reserved[y][x] = true; });
        DrawCodewords(modules, reserved, AddErrorCorrection(DataCodewords(bytes, version), version));

        var candidates = new List<bool[][]>();
        for (var index = 0; index < Masks.Length; index++)
        {
            var mask = Masks[index];
            var masked = new bool[size][];
            for (var y = 0; y < size; y++)
            {
                masked[y] = new bool[size];
                for (var x = 0; x < size; x++)
                    masked[y][x] = modules[y][x] != (!reserved[y][x] && mask(x, y));
            }
            var copy = masked;
            DrawFormat(index, size, (x, y, dark) => { copy[y][x] = dark; });
            candidates.Add(masked);
        }
        var scores = candidates.Select(Penalty).ToArray();
        return candidates[Array.IndexOf(scores, scores.Min())];
    }

    /// <summary>Renders text as an SVG QR Code with 10-unit modules and a quiet zone of `border` modules.</summary>
    public static string RenderSvg(string text, int border = 1, string? blackColor = null, string? whiteColor = null)
    {
        var modules = AddBorder(Encode(text), border);
        var width = modules.Length * 10;
        var path = new StringBuilder();
        for (var y = 0; y < modules.Length; y++)
            for (var x = 0; x < modules.Length; x++)
                if (modules[y][x]) path.Append($"M{x * 10},{y * 10}h10v10h-10z");
        return "<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 " + width + " " + width + "\">" +
               $"<rect fill=\"{EscapeAttribute(whiteColor ?? "white")}\" width=\"{width}\" height=\"{width}\"/>" +
               $"<path fill=\"{EscapeAttribute(blackColor ?? "black")}\" d=\"{path}\"/></svg>";
    }

    /// <summary>Renders text as a QR Code for a terminal using half-block characters (two modules per character).</summary>
    public static string RenderUnicodeCompact(string text, int border = 1)
    {
        var modules = AddBorder(Encode(text), border);
        var lines = new StringBuilder();
        for (var line = 0; line < (modules.Length + 1) / 2; line++)
        {
            if (line > 0) lines.Append('\n');
            var top = modules[line * 2];
            var bottom = line * 2 + 1 < modules.Length ? modules[line * 2 + 1] : null;
            for (var x = 0; x < top.Length; x++)
            {
                var t = top[x];
                var b = bottom?[x] ?? true;
                lines.Append(t ? (b ? ' ' : '▄') : (b ? '▀' : '█'));
            }
        }
        return lines.ToString();
    }

    private static void DrawFunctionPatterns(int version, int size, Action<int, int, bool> set)
    {
        for (var i = 0; i < size; i++) { set(6, i, i % 2 == 0); set(i, 6, i % 2 == 0); }
        foreach (var (cx, cy) in new[] { (3, 3), (size - 4, 3), (3, size - 4) })
            for (var dy = -4; dy <= 4; dy++)
                for (var dx = -4; dx <= 4; dx++)
                {
                    var x = cx + dx;
                    var y = cy + dy;
                    var distance = Math.Max(Math.Abs(dx), Math.Abs(dy));
                    if (x >= 0 && x < size && y >= 0 && y < size) set(x, y, distance != 2 && distance != 4);
                }

        var positions = AlignmentPositions(version, size);
        var last = positions.Length - 1;
        for (var i = 0; i < positions.Length; i++)
            for (var j = 0; j < positions.Length; j++)
            {
                if ((i == 0 && j == 0) || (i == 0 && j == last) || (i == last && j == 0)) continue;
                var cx = positions[i];
                var cy = positions[j];
                for (var dy = -2; dy <= 2; dy++)
                    for (var dx = -2; dx <= 2; dx++)
                        set(cx + dx, cy + dy, Math.Max(Math.Abs(dx), Math.Abs(dy)) != 1);
            }

        DrawFormat(0, size, set);
        if (version < 7) return;
        var bits = Bch(version, 12, 0x1f25);
        for (var i = 0; i < 18; i++)
        {
            var a = size - 11 + i % 3;
            var b = i / 3;
            var dark = ((bits >>> i) & 1) == 1;
            set(a, b, dark);
            set(b, a, dark);
        }
    }

    private static int[] AlignmentPositions(int version, int size)
    {
        if (version == 1) return [];
        var count = version / 7 + 2;
        var step = version == 32 ? 26 : (int)Math.Ceiling((version * 4.0 + 4) / (count * 2 - 2)) * 2;
        var result = new int[count];
        result[0] = 6;
        for (var i = 0; i < count - 1; i++)
            result[i + 1] = size - 7 - (count - 2 - i) * step;
        return result;
    }

    private static void DrawFormat(int mask, int size, Action<int, int, bool> set)
    {
        var bits = Bch((1 << 3) | mask, 10, 0x537) ^ 0x5412;
        bool Bit(int i) => ((bits >>> i) & 1) == 1;
        for (var i = 0; i <= 5; i++) set(8, i, Bit(i));
        set(8, 7, Bit(6));
        set(8, 8, Bit(7));
        set(7, 8, Bit(8));
        for (var i = 9; i < 15; i++) set(14 - i, 8, Bit(i));
        for (var i = 0; i < 8; i++) set(size - 1 - i, 8, Bit(i));
        for (var i = 8; i < 15; i++) set(8, size - 15 + i, Bit(i));
        set(8, size - 8, true);
    }

    private static int Bch(int data, int degree, int generator)
    {
        var remainder = data;
        for (var i = 0; i < degree; i++)
            remainder = (remainder << 1) ^ ((remainder >>> (degree - 1)) * generator);
        return (data << degree) | remainder;
    }

    private static int[] DataCodewords(byte[] bytes, int version)
    {
        var capacity = DataCapacity(version);
        var bits = new List<int>();
        void Append(int value, int length)
        {
            for (var i = length - 1; i >= 0; i--) bits.Add((value >>> i) & 1);
        }
        Append(0b0100, 4);
        Append(bytes.Length, version < 10 ? 8 : 16);
        foreach (var b in bytes) Append(b, 8);
        Append(0, Math.Min(4, capacity * 8 - bits.Count));
        Append(0, (8 - bits.Count % 8) % 8);
        var data = new int[bits.Count / 8];
        for (var i = 0; i < data.Length; i++)
        {
            var value = 0;
            for (var j = 0; j < 8; j++) value = (value << 1) | bits[i * 8 + j];
            data[i] = value;
        }
        var result = new int[capacity];
        Array.Copy(data, result, Math.Min(data.Length, capacity));
        for (var i = data.Length; i < capacity; i++) result[i] = i % 2 == 0 ? 0xec : 0x11;
        return result;
    }

    private static int[] AddErrorCorrection(int[] data, int version)
    {
        var blocks = Blocks[version - 1];
        var ecc = EccPerBlock[version - 1];
        var raw = RawModules(version) / 8;
        var shortCount = blocks - raw % blocks;
        var shortLength = raw / blocks - ecc;
        var divisor = ReedSolomonDivisor(ecc);
        var split = new List<int>[blocks];
        for (var i = 0; i < blocks; i++)
        {
            var start = i * shortLength + Math.Max(0, i - shortCount);
            var length = shortLength + (i < shortCount ? 0 : 1);
            split[i] = data.Skip(start).Take(length).ToList();
        }
        var interleavedData = Interleave(split, shortLength + 1);
        var interleavedEcc = Interleave(split.Select(b => (IReadOnlyList<int>)ReedSolomonRemainder(b, divisor)).ToArray(), ecc);
        return [.. interleavedData, .. interleavedEcc];
    }

    private static List<int> Interleave(IReadOnlyList<IReadOnlyList<int>> rows, int length)
    {
        var result = new List<int>();
        for (var i = 0; i < length; i++)
            foreach (var row in rows)
                if (i < row.Count) result.Add(row[i]);
        return result;
    }

    private static void DrawCodewords(bool[][] modules, bool[][] reserved, int[] codewords)
    {
        var size = modules.Length;
        var i = 0;
        for (var right = size - 1; right >= 1; right -= 2)
        {
            if (right == 6) right = 5;
            for (var vertical = 0; vertical < size; vertical++)
                for (var j = 0; j < 2; j++)
                {
                    var x = right - j;
                    var y = ((right + 1) & 2) == 0 ? size - 1 - vertical : vertical;
                    if (reserved[y][x] || i >= codewords.Length * 8) continue;
                    modules[y][x] = ((codewords[i >>> 3] >>> (7 - (i & 7))) & 1) == 1;
                    i++;
                }
        }
    }

    private static int Penalty(bool[][] modules)
    {
        var size = modules.Length;
        int lines = 0;
        for (var i = 0; i < size; i++)
        {
            lines += LinePenalty(modules[i]);
            lines += LinePenalty(Enumerable.Range(0, size).Select(y => modules[y][i]).ToArray());
        }
        var boxes = 0;
        for (var y = 0; y < size - 1; y++)
            for (var x = 0; x < size - 1; x++)
                if (modules[y][x] == modules[y][x + 1] &&
                    modules[y][x] == modules[y + 1][x] &&
                    modules[y][x] == modules[y + 1][x + 1]) boxes++;
        var dark = modules.Sum(row => row.Count(b => b));
        var total = size * size;
        return lines + boxes * 3 + ((int)Math.Ceiling(Math.Abs(dark * 20 - total * 10) / (double)total) - 1) * 10;
    }

    private static int LinePenalty(bool[] line)
    {
        var size = line.Length;
        var history = new int[7];
        void Push(int length)
        {
            for (var i = 6; i > 0; i--) history[i] = history[i - 1];
            history[0] = history[0] == 0 ? length + size : length;
        }
        int Finders()
        {
            var n = history[1];
            var core = n > 0 && history[2] == n && history[3] == n * 3 && history[4] == n && history[5] == n;
            return (core && history[0] >= n * 4 && history[6] >= n ? 1 : 0) +
                   (core && history[6] >= n * 4 && history[0] >= n ? 1 : 0);
        }
        var result = 0;
        var color = false;
        var run = 0;
        foreach (var dark in line)
        {
            if (dark == color)
            {
                run++;
                if (run == 5) result += 3;
                if (run > 5) result++;
                continue;
            }
            Push(run);
            if (!color) result += Finders() * 40;
            color = dark;
            run = 1;
        }
        if (color) { Push(run); run = 0; }
        Push(run + size);
        return result + Finders() * 40;
    }

    private static int[] ReedSolomonDivisor(int degree)
    {
        var result = new int[degree];
        result[degree - 1] = 1;
        var root = 1;
        for (var i = 0; i < degree; i++)
        {
            for (var j = 0; j < degree; j++)
            {
                result[j] = Multiply(result[j], root);
                if (j + 1 < degree) result[j] ^= result[j + 1];
            }
            root = Multiply(root, 2);
        }
        return result;
    }

    private static int[] ReedSolomonRemainder(IReadOnlyList<int> data, int[] divisor)
    {
        var remainder = new int[divisor.Length];
        foreach (var b in data)
        {
            var factor = b ^ remainder[0];
            var next = new int[divisor.Length];
            for (var i = 0; i < divisor.Length; i++)
                next[i] = (i + 1 < divisor.Length ? remainder[i + 1] : 0) ^ Multiply(divisor[i], factor);
            remainder = next;
        }
        return remainder;
    }

    private static int Multiply(int x, int y)
    {
        var z = 0;
        for (var i = 7; i >= 0; i--)
        {
            z = (z << 1) ^ ((z >>> 7) * 0x11d);
            z ^= ((y >>> i) & 1) * x;
        }
        return z;
    }

    private static int RawModules(int version)
    {
        var baseCount = (16 * version + 128) * version + 64;
        if (version < 2) return baseCount;
        var count = version / 7 + 2;
        return baseCount - ((25 * count - 10) * count - 55) - (version >= 7 ? 36 : 0);
    }

    private static int DataCapacity(int version) =>
        RawModules(version) / 8 - EccPerBlock[version - 1] * Blocks[version - 1];

    private static bool[][] AddBorder(bool[][] modules, int border)
    {
        var width = modules.Length + border * 2;
        var result = new bool[width][];
        for (var y = 0; y < width; y++) result[y] = new bool[width];
        for (var y = 0; y < modules.Length; y++)
            Array.Copy(modules[y], 0, result[y + border], border, modules.Length);
        return result;
    }

    private static string EscapeAttribute(string value) =>
        value.Replace("&", "&amp;").Replace("\"", "&quot;").Replace("<", "&lt;").Replace(">", "&gt;");
}
