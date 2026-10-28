using System.Buffers.Binary;
using System.Text;

namespace IdNet.Client.Mac;

/// <summary>A minimal reader for Apple's binary property list format (<c>bplist00</c>) — what most shipped
/// <c>Contents/Info.plist</c> files are (plan macos-app-groups step 4): <see cref="MacAppInventory"/> reads the bundle id and
/// labels from it without spawning <c>plutil</c>. Pure (bytes in, values out), so it is tested on any host.
/// <para/>
/// Layout (CoreFoundation <c>CFBinaryPList.c</c>): the 8-byte magic <c>bplist00</c>; the objects; an offset table; a 32-byte
/// trailer = 5 unused bytes, sort version, offset-int size, object-ref size, then three big-endian u64s — object count, top
/// object index, offset-table offset. Each object starts with a marker byte: high nibble = type, low nibble = a count
/// (<c>0xF</c> = the count follows as an int object). Read here: dict (<c>0xD</c>), array (<c>0xA</c>), ASCII string
/// (<c>0x5</c>), UTF-16BE string (<c>0x6</c>), int (<c>0x1</c>, 1/2/4/8 bytes, big-endian) and bool (<c>0x08</c> / <c>0x09</c>).
/// Every other type (real, date, data, uid, set, null, 16-byte int) is skipped: a dict drops that entry, an array that element.
/// Values come back as <see cref="string"/>, <see cref="long"/>, <see cref="bool"/>, <see cref="IReadOnlyList{T}"/> of object and
/// <see cref="IReadOnlyDictionary{TKey,TValue}"/> of string → object; dict entries whose key is not a string are dropped. A
/// malformed file (bad magic or trailer, an offset or reference out of range, nesting deeper than <see cref="MaxDepth"/> — which
/// also stops reference cycles) throws <see cref="FormatException"/>.</summary>
internal static class BinaryPlist
{
    /// <summary>The magic the format starts with (format version "00").</summary>
    internal static ReadOnlySpan<byte> Magic => "bplist00"u8;

    /// <summary>Containers nested deeper than this are refused — Info.plist files are a few levels deep; a cycle would recurse forever.</summary>
    internal const int MaxDepth = 32;

    private const int TrailerLen = 32;

    /// <summary>True when <paramref name="data"/> starts with the <c>bplist00</c> magic.</summary>
    internal static bool IsBinaryPlist(ReadOnlySpan<byte> data) => data.StartsWith(Magic);

    /// <summary>The top-level dictionary of the binary plist <paramref name="data"/>. Throws <see cref="FormatException"/> when the
    /// file is malformed or its top object is not a dictionary.</summary>
    internal static IReadOnlyDictionary<string, object> ReadDictionary(ReadOnlySpan<byte> data)
    {
        var reader = new Reader(data.ToArray());
        return reader.ReadTop() as IReadOnlyDictionary<string, object>
            ?? throw new FormatException("bplist: the top object is not a dictionary");
    }

    /// <summary>One parse: the trailer's sizes and the offset table, then objects decoded on demand from the top object down.</summary>
    private sealed class Reader
    {
        private readonly byte[] _data;
        private readonly int _offsetSize;
        private readonly int _refSize;
        private readonly long _objectCount;
        private readonly long _topObject;
        private readonly long _offsetTable;

        public Reader(byte[] data)
        {
            _data = data;
            if (data.Length < Magic.Length + TrailerLen || !IsBinaryPlist(data))
            {
                throw new FormatException("bplist: missing the bplist00 magic or the trailer");
            }

            var trailer = data.AsSpan(data.Length - TrailerLen);
            _offsetSize = trailer[6];
            _refSize = trailer[7];
            _objectCount = ToLong(BinaryPrimitives.ReadUInt64BigEndian(trailer[8..]));
            _topObject = ToLong(BinaryPrimitives.ReadUInt64BigEndian(trailer[16..]));
            _offsetTable = ToLong(BinaryPrimitives.ReadUInt64BigEndian(trailer[24..]));
            var tableEnd = data.Length - TrailerLen;
            if (_offsetSize is < 1 or > 8 || _refSize is < 1 or > 8)
            {
                throw new FormatException($"bplist: bad offset/ref size {_offsetSize}/{_refSize}");
            }

            if (_objectCount < 1 || _topObject >= _objectCount || _offsetTable < Magic.Length
                || _offsetTable > tableEnd || (tableEnd - _offsetTable) / _offsetSize < _objectCount)
            {
                throw new FormatException("bplist: object count, top object or offset table out of range");
            }
        }

        public object? ReadTop() => ReadObject(_topObject, 0);

        /// <summary>Object number <paramref name="index"/>, or null for a type this reader skips.</summary>
        private object? ReadObject(long index, int depth)
        {
            if (depth > MaxDepth)
            {
                throw new FormatException("bplist: nesting too deep (or a reference cycle)");
            }

            if (index < 0 || index >= _objectCount)
            {
                throw new FormatException($"bplist: object reference {index} out of range");
            }

            var offset = ReadUnsigned(_offsetTable + index * _offsetSize, _offsetSize);
            if (offset < Magic.Length || offset >= _data.Length - TrailerLen)
            {
                throw new FormatException($"bplist: object offset {offset} out of range");
            }

            var marker = _data[offset];
            var type = marker >> 4;
            var info = marker & 0x0F;
            switch (type)
            {
                case 0x0:
                    return info switch { 0x8 => false, 0x9 => true, _ => null }; // null / fill: skipped
                case 0x1:
                    return info <= 3 ? ReadInt(offset + 1, 1 << info) : null; // 16-byte ints: skipped
                case 0x5:
                    {
                        var (count, start) = Count(offset, info);
                        return Encoding.ASCII.GetString(Slice(start, count));
                    }
                case 0x6:
                    {
                        var (count, start) = Count(offset, info);
                        return Encoding.BigEndianUnicode.GetString(Slice(start, count * 2));
                    }
                case 0xA:
                    {
                        var (count, start) = Count(offset, info);
                        var items = new List<object>(Capacity(count));
                        for (long i = 0; i < count; i++)
                        {
                            if (ReadObject(ReadRef(start, i), depth + 1) is { } item)
                            {
                                items.Add(item);
                            }
                        }

                        return items;
                    }
                case 0xD:
                    {
                        var (count, start) = Count(offset, info);
                        var dict = new Dictionary<string, object>(Capacity(count), StringComparer.Ordinal);
                        for (long i = 0; i < count; i++)
                        {
                            if (ReadObject(ReadRef(start, i), depth + 1) is string key
                                && ReadObject(ReadRef(start, count + i), depth + 1) is { } value)
                            {
                                dict[key] = value; // keys first (count refs), then values (count refs)
                            }
                        }

                        return dict;
                    }
                default:
                    return null; // real, date, data, uid, set, …: not needed for Info.plist
            }
        }

        /// <summary>A container's / string's element count and where its payload starts: the marker's low nibble, or — when it is
        /// <c>0xF</c> — the int object that follows the marker.</summary>
        private (long Count, long Start) Count(long offset, int info)
        {
            if (info != 0x0F)
            {
                return (info, offset + 1);
            }

            var intMarker = Byte(offset + 1);
            if (intMarker >> 4 != 0x1 || (intMarker & 0x0F) > 3)
            {
                throw new FormatException("bplist: bad extended count");
            }

            var size = 1 << (intMarker & 0x0F);
            var count = ReadInt(offset + 2, size);
            if (count < 0 || count > _data.Length)
            {
                throw new FormatException($"bplist: count {count} out of range");
            }

            return (count, offset + 2 + size);
        }

        private long ReadRef(long start, long i) => ReadUnsigned(start + i * _refSize, _refSize);

        /// <summary>A big-endian int of 1, 2, 4 (unsigned) or 8 (signed) bytes — CoreFoundation's encoding.</summary>
        private long ReadInt(long offset, int size)
        {
            var bytes = Slice(offset, size);
            return size switch
            {
                1 => bytes[0],
                2 => BinaryPrimitives.ReadUInt16BigEndian(bytes),
                4 => BinaryPrimitives.ReadUInt32BigEndian(bytes),
                _ => BinaryPrimitives.ReadInt64BigEndian(bytes),
            };
        }

        private long ReadUnsigned(long offset, int size)
        {
            ulong value = 0;
            foreach (var b in Slice(offset, size))
            {
                value = (value << 8) | b;
            }

            return ToLong(value);
        }

        private byte Byte(long offset) => Slice(offset, 1)[0];

        private ReadOnlySpan<byte> Slice(long offset, long length)
        {
            if (offset < 0 || length < 0 || offset + length > _data.Length - TrailerLen)
            {
                throw new FormatException("bplist: read past the object area");
            }

            return _data.AsSpan((int)offset, (int)length);
        }

        private static long ToLong(ulong value) =>
            value > long.MaxValue ? throw new FormatException("bplist: value out of range") : (long)value;

        private static int Capacity(long count) => (int)Math.Min(count, 64); // a hint only — a lying count must not pre-allocate
    }
}
