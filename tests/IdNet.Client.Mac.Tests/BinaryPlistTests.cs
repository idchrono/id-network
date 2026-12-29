using System.Buffers.Binary;
using System.Text;
using IdNet.Client.Mac;
using Xunit;

namespace IdNet.Tests;

/// <summary>The minimal <c>bplist00</c> reader behind the macOS app inventory (plan macos-app-groups step 4), over hand-built
/// bytes: one literal file pinned byte-for-byte, then files written by <see cref="BplistWriter"/> (a tiny writer that follows the
/// same CoreFoundation layout) for the types the reader decodes, the ones it skips, and malformed input.</summary>
public sealed class BinaryPlistTests
{
    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Reads_A_Literal_Single_Entry_Dictionary()
    {
        // { "CFBundleIdentifier": "a.b" } — objects: 0 = dict, 1 = key, 2 = value; 1-byte offsets and refs.
        byte[] file =
        [
            .. "bplist00"u8,
            0xD1, 0x01, 0x02,                         // @8  dict, 1 entry: key ref 1, value ref 2
            0x5F, 0x10, 0x12, .. "CFBundleIdentifier"u8, // @11 ASCII string, extended count 18
            0x53, .. "a.b"u8,                         // @32 ASCII string, 3 chars
            0x08, 0x0B, 0x20,                         // @36 offset table: 8, 11, 32
            0, 0, 0, 0, 0, 0, 1, 1,                   // trailer: unused×5, sort version, offset size 1, ref size 1
            0, 0, 0, 0, 0, 0, 0, 3,                   // 3 objects
            0, 0, 0, 0, 0, 0, 0, 0,                   // top object 0
            0, 0, 0, 0, 0, 0, 0, 36,                  // offset table @36
        ];

        var dict = BinaryPlist.ReadDictionary(file);

        Assert.Equal("a.b", Assert.Single(dict, kv => kv.Key == "CFBundleIdentifier").Value);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Reads_Strings_Ints_Bools_Arrays_And_Nested_Dictionaries()
    {
        var file = BplistWriter.Write(new Dictionary<string, object>
        {
            ["ascii"] = "Safari",
            ["utf16"] = "Привет, Café",
            ["long"] = "a string longer than fourteen characters",
            ["i1"] = 7L,
            ["i2"] = 300L,
            ["i4"] = 70_000L,
            ["i8"] = -5L,
            ["yes"] = true,
            ["no"] = false,
            ["list"] = new List<object> { "x", 1L, true },
            ["inner"] = new Dictionary<string, object> { ["k"] = "v" },
        });

        var dict = BinaryPlist.ReadDictionary(file);

        Assert.Equal("Safari", dict["ascii"]);
        Assert.Equal("Привет, Café", dict["utf16"]);
        Assert.Equal("a string longer than fourteen characters", dict["long"]);
        Assert.Equal(7L, dict["i1"]);
        Assert.Equal(300L, dict["i2"]);
        Assert.Equal(70_000L, dict["i4"]);
        Assert.Equal(-5L, dict["i8"]);
        Assert.Equal(true, dict["yes"]);
        Assert.Equal(false, dict["no"]);
        Assert.Equal(["x", 1L, true], Assert.IsAssignableFrom<IReadOnlyList<object>>(dict["list"]));
        Assert.Equal("v", Assert.IsAssignableFrom<IReadOnlyDictionary<string, object>>(dict["inner"])["k"]);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Skips_Unsupported_Types_In_Dictionaries_And_Arrays()
    {
        var file = BplistWriter.Write(new Dictionary<string, object>
        {
            ["real"] = 1.5, // 0x23 — not decoded
            ["data"] = new byte[] { 1, 2, 3 }, // 0x43 — not decoded
            ["list"] = new List<object> { 2.5, "kept" },
            ["name"] = "Notes",
        });

        var dict = BinaryPlist.ReadDictionary(file);

        Assert.Equal(["list", "name"], dict.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(["kept"], Assert.IsAssignableFrom<IReadOnlyList<object>>(dict["list"]));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Reads_Two_Byte_Offsets_And_References()
    {
        var entries = Enumerable.Range(0, 200).ToDictionary(i => $"key{i:D3}", i => (object)$"value {i}");

        var file = BplistWriter.Write(entries, refSize: 2, offsetSize: 2);

        var dict = BinaryPlist.ReadDictionary(file);
        Assert.Equal(200, dict.Count);
        Assert.Equal("value 123", dict["key123"]);
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void Rejects_Malformed_Files()
    {
        var good = BplistWriter.Write(new Dictionary<string, object> { ["k"] = "v" });

        Assert.Throws<FormatException>(() => BinaryPlist.ReadDictionary("bplist01"u8.ToArray().Concat(good[8..]).ToArray())); // bad magic
        Assert.Throws<FormatException>(() => BinaryPlist.ReadDictionary(good[..^5])); // truncated trailer

        var badOffsetTable = good.ToArray();
        BinaryPrimitives.WriteUInt64BigEndian(badOffsetTable.AsSpan(badOffsetTable.Length - 8), (ulong)badOffsetTable.Length);
        Assert.Throws<FormatException>(() => BinaryPlist.ReadDictionary(badOffsetTable));

        var badTop = good.ToArray();
        BinaryPrimitives.WriteUInt64BigEndian(badTop.AsSpan(badTop.Length - 16), 99);
        Assert.Throws<FormatException>(() => BinaryPlist.ReadDictionary(badTop));

        var notADict = BplistWriter.WriteRoot("just a string");
        Assert.Throws<FormatException>(() => BinaryPlist.ReadDictionary(notADict));
    }

    [Fact(Timeout = TestTimeouts.DefaultMs)]
    public void A_Reference_Cycle_Is_Refused_Not_Followed_Forever()
    {
        // object 0 = dict { key(1): object 0 } — a self-reference.
        byte[] file =
        [
            .. "bplist00"u8,
            0xD1, 0x01, 0x00,  // @8 dict: key ref 1, value ref 0 (itself)
            0x51, (byte)'k',   // @11 "k"
            0x08, 0x0B,        // offset table @13
            0, 0, 0, 0, 0, 0, 1, 1,
            0, 0, 0, 0, 0, 0, 0, 2,
            0, 0, 0, 0, 0, 0, 0, 0,
            0, 0, 0, 0, 0, 0, 0, 13,
        ];

        Assert.Throws<FormatException>(() => BinaryPlist.ReadDictionary(file));
    }
}

/// <summary>A tiny <c>bplist00</c> writer for tests (the CoreFoundation layout: magic, objects, offset table, 32-byte trailer).
/// Writes dict / array / string (ASCII or UTF-16BE) / int / bool as the reader expects them, plus real and data objects the reader
/// must skip. Objects are not uniqued.</summary>
internal static class BplistWriter
{
    public static byte[] Write(IReadOnlyDictionary<string, object> root, int refSize = 1, int offsetSize = 4) =>
        WriteRoot(root, refSize, offsetSize);

    public static byte[] WriteRoot(object root, int refSize = 1, int offsetSize = 4)
    {
        var objects = new List<byte[]>();
        Add(root);

        var file = new List<byte>("bplist00"u8.ToArray());
        var offsets = new List<int>();
        foreach (var obj in objects)
        {
            offsets.Add(file.Count);
            file.AddRange(obj);
        }

        var tableOffset = file.Count;
        foreach (var offset in offsets)
        {
            file.AddRange(BigEndian(offset, offsetSize));
        }

        file.AddRange(new byte[6]);
        file.Add((byte)offsetSize);
        file.Add((byte)refSize);
        file.AddRange(BigEndian(objects.Count, 8));
        file.AddRange(BigEndian(0, 8));
        file.AddRange(BigEndian(tableOffset, 8));
        return [.. file];

        int Add(object value)
        {
            var index = objects.Count;
            objects.Add([]); // reserve the slot so the root is object 0
            objects[index] = Encode(value);
            return index;
        }

        byte[] Encode(object value)
        {
            switch (value)
            {
                case bool b:
                    return [b ? (byte)0x09 : (byte)0x08];
                case long l:
                    return l is >= 0 and <= 0xFF ? [0x10, (byte)l]
                        : l is >= 0 and <= 0xFFFF ? [0x11, .. BigEndian(l, 2)]
                        : l is >= 0 and <= 0xFFFFFFFF ? [0x12, .. BigEndian(l, 4)]
                        : [0x13, .. BigEndian(l, 8)];
                case double d:
                    {
                        var bits = new byte[8];
                        BinaryPrimitives.WriteDoubleBigEndian(bits, d);
                        return [0x23, .. bits];
                    }
                case byte[] data:
                    return [.. Header(0x4, data.Length), .. data];
                case string s when s.All(c => c < 0x80):
                    return [.. Header(0x5, s.Length), .. Encoding.ASCII.GetBytes(s)];
                case string s:
                    return [.. Header(0x6, s.Length), .. Encoding.BigEndianUnicode.GetBytes(s)];
                case IReadOnlyList<object> list:
                    {
                        var refs = list.Select(Add).ToList();
                        return [.. Header(0xA, refs.Count), .. refs.SelectMany(r => BigEndian(r, refSize))];
                    }
                case IReadOnlyDictionary<string, object> dict:
                    {
                        var keys = dict.Keys.Select(k => Add(k)).ToList();
                        var values = dict.Values.Select(Add).ToList();
                        return [.. Header(0xD, keys.Count), .. keys.Concat(values).SelectMany(r => BigEndian(r, refSize))];
                    }
                default:
                    throw new ArgumentException($"unsupported {value.GetType()}");
            }
        }

        byte[] Header(int type, int count) =>
            count < 15 ? [(byte)((type << 4) | count)] : [(byte)((type << 4) | 0xF), 0x11, .. BigEndian(count, 2)];
    }

    private static byte[] BigEndian(long value, int size)
    {
        var bytes = new byte[size];
        for (var i = size - 1; i >= 0; i--)
        {
            bytes[i] = (byte)value;
            value >>= 8;
        }

        return bytes;
    }
}
