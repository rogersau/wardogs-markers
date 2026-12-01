using System.Buffers.Binary;
using System.IO.MemoryMappedFiles;
using System.Runtime.CompilerServices;
using System.Text;

namespace WardogsMarkers;

// Rebuild just the video sample table. The decoder still receives every
// reference picture and the exact picture selected at each scan timestamp.
internal sealed class SparseAvc : IDisposable
{
    private record struct Box(string Kind, long Start, long Payload, long End);
    private record struct Packet(long Offset, int Size);
    private static readonly HashSet<string> SampleTables = ["stsd", "stts", "ctts", "stsc", "stsz", "stco", "co64", "stss"];
    private readonly MemoryMappedFile mapping;
    private readonly MemoryMappedViewAccessor view;
    private readonly long length;
    private readonly unsafe byte* data;
    private readonly List<Packet> packets = [];
    private byte[] header = [];

    private unsafe SparseAvc(string path)
    {
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        try
        {
            length = stream.Length;
            Require(length > 0);
            mapping = MemoryMappedFile.CreateFromFile(stream, null, 0, MemoryMappedFileAccess.Read, HandleInheritability.None, false);
        }
        catch
        {
            stream.Dispose();
            throw;
        }
        try
        {
            view = mapping.CreateViewAccessor(0, length, MemoryMappedFileAccess.Read);
            byte* start = null;
            view.SafeMemoryMappedViewHandle.AcquirePointer(ref start);
            data = start + view.PointerOffset;
        }
        catch
        {
            view?.Dispose();
            mapping.Dispose();
            throw;
        }
    }

    public static SparseAvc? Open(Video video, int rate, CancellationToken token, Action<string>? trace = null)
    {
        if (video.Codec != "h264" || !video.HasBFrames || video.FieldOrder != "progressive" || video.StartPts == null ||
            video.PixelFormat is not ("yuv420p" or "yuvj420p") ||
            !Path.GetExtension(video.Path).Equals(".mp4", StringComparison.OrdinalIgnoreCase)) return null;

        SparseAvc? source = null;
        try
        {
            source = new(video.Path);
            if (source.Prepare(video.StartPts.Value, rate, token))
            {
                var ready = source;
                source = null;
                return ready;
            }
        }
        catch (Exception e) when (e is InvalidDataException or IOException or OverflowException or ArgumentException or UnauthorizedAccessException)
        {
            // Unknown MP4 features or unreadable metadata use the ordinary reader.
            trace?.Invoke(e.Message);
        }
        finally { source?.Dispose(); }
        return null;
    }

    public void CopyTo(Stream output, CancellationToken token)
    {
        using (output)
        {
            output.Write(header);
            foreach (var packet in packets)
            {
                token.ThrowIfCancellationRequested();
                output.Write(Read(packet.Offset, packet.Size));
            }
        }
    }

    public void Dispose()
    {
        view.SafeMemoryMappedViewHandle.ReleasePointer();
        view.Dispose();
        mapping.Dispose();
    }

    private static void Require(bool supported, [CallerArgumentExpression(nameof(supported))] string? condition = null)
    {
        if (!supported) throw new InvalidDataException("Unsupported AVC sample table: " + condition);
    }

    private unsafe ReadOnlySpan<byte> Read(long offset, int size)
    {
        Require(offset >= 0 && size >= 0 && offset <= length - size);
        return new(data + offset, size);
    }

    private uint UInt(long offset) => BinaryPrimitives.ReadUInt32BigEndian(Read(offset, 4));
    private long Long(long offset) => checked((long)BinaryPrimitives.ReadUInt64BigEndian(Read(offset, 8)));

    private List<Box> Boxes(long start, long end)
    {
        List<Box> boxes = [];
        while (start < end)
        {
            Require(end - start >= 8 && boxes.Count < 65536);
            long size = UInt(start);
            int prefix = size == 1 ? 16 : 8;
            if (size == 1) size = Long(start + 8);
            if (size == 0) size = end - start;
            Require(size >= prefix && size <= end - start);
            boxes.Add(new(Encoding.ASCII.GetString(Read(start + 4, 4)), start, start + prefix, start + size));
            start += size;
        }
        return boxes;
    }

    private List<Box> Children(Box box) => Boxes(box.Payload, box.End);

    private static Box Get(List<Box> boxes, string kind)
    {
        var match = boxes.FindAll(box => box.Kind == kind);
        Require(match.Count == 1);
        return match[0];
    }

    private int EntryCount(Box box, int width, bool signedVersion = false)
    {
        Require(box.End - box.Payload >= 8);
        uint version = UInt(box.Payload);
        uint count = UInt(box.Payload + 4);
        Require((version == 0 || (signedVersion && version == 1u << 24)) && count <= 4_000_000 &&
            box.Payload + 8 + count * (long)width == box.End);
        return (int)count;
    }

    private (long Origin, long? End) EditRange(List<Box> track, Box movieHeader, uint timescale, long startPts)
    {
        if (!track.Any(box => box.Kind == "edts")) return (startPts, null);
        var edit = Get(Children(Get(track, "edts")), "elst");
        uint version = UInt(edit.Payload);
        Require(version is 0 or (1u << 24));
        int width = version == 0 ? 12 : 20, entries = EntryCount(edit, width, true);
        Require(entries is 1 or 2);
        byte movieVersion = Read(movieHeader.Payload, 1)[0];
        Require(movieVersion is 0 or 1);
        uint movieScale = UInt(movieHeader.Payload + (movieVersion == 0 ? 12 : 20));
        Require(movieScale > 0);

        long Duration(long entry) => width == 12 ? UInt(entry) : Long(entry);
        long MediaTime(long entry) => width == 12 ? unchecked((int)UInt(entry + 4)) :
            BinaryPrimitives.ReadInt64BigEndian(Read(entry + 8, 8));
        long Scaled(long duration) => checked((long)(((Int128)duration * timescale + movieScale / 2) / movieScale));
        long playback = edit.Payload + 8;
        long empty = 0;
        // Allow one optional empty lead-in, followed by unbroken normal playback.
        if (entries == 2)
        {
            Require(MediaTime(playback) == -1 && Duration(playback) > 0 && UInt(playback + width - 4) == 0x00010000);
            empty = Scaled(Duration(playback));
            Require(startPts == empty);
            playback += width;
        }
        long mediaTime = MediaTime(playback), duration = Duration(playback);
        Require(mediaTime >= 0 && duration > 0 && UInt(playback + width - 4) == 0x00010000);
        return (checked(startPts - empty + mediaTime), checked(mediaTime + Scaled(duration)));
    }

    private bool Prepare(long startPts, int rate, CancellationToken token)
    {
        var root = Boxes(0, length);
        Require(!root.Any(box => box.Kind == "moof"));
        var fileType = Get(root, "ftyp");
        var mediaData = Get(root, "mdat");
        var metadata = Get(root, "moov");
        Require(fileType.End - fileType.Start <= 4096 && metadata.End - metadata.Start <= 64 * 1024 * 1024);
        var movie = Children(metadata);
        Require(!movie.Any(box => box.Kind == "mvex"));
        var movieHeader = Get(movie, "mvhd");
        var track = movie.Where(box => box.Kind == "trak").FirstOrDefault(box =>
        {
            var hdlr = Get(Children(Get(Children(box), "mdia")), "hdlr");
            return hdlr.End - hdlr.Payload >= 12 && Read(hdlr.Payload + 8, 4).SequenceEqual("vide"u8);
        });
        Require(track.End != 0);
        var trackChildren = Children(track);
        var media = Children(Get(trackChildren, "mdia"));
        var mediaHeader = Get(media, "mdhd");
        byte version = Read(mediaHeader.Payload, 1)[0];
        Require(version is 0 or 1);
        uint timescale = UInt(mediaHeader.Payload + (version == 0 ? 12 : 20));
        Require(timescale > 0 && timescale <= int.MaxValue);
        var mediaInfo = Children(Get(media, "minf"));
        var tables = Children(Get(mediaInfo, "stbl"));
        Require(tables.All(box => SampleTables.Contains(box.Kind)));
        Require(tables.Select(box => box.Kind).Distinct().Count() == tables.Count);

        var description = Get(tables, "stsd");
        Require(UInt(description.Payload) == 0 && UInt(description.Payload + 4) == 1);
        var entry = Get(Boxes(description.Payload + 8, description.End), "avc1");
        // VisualSampleEntry has 78 fixed bytes before its child boxes.
        var avcc = Get(Boxes(entry.Payload + 78, entry.End), "avcC");
        Require(avcc.End - avcc.Payload >= 5 && Read(avcc.Payload, 1)[0] == 1);
        int prefix = 1 + (Read(avcc.Payload + 4, 1)[0] & 3);
        Require(prefix is 1 or 2 or 4);

        var sizes = Get(tables, "stsz");
        Require(UInt(sizes.Payload) == 0);
        uint fixedSize = UInt(sizes.Payload + 4);
        uint count = UInt(sizes.Payload + 8);
        Require(count is > 1 and <= 4_000_000 && sizes.End == sizes.Payload + 12 + (fixedSize == 0 ? count * 4L : 0));
        long[] dts = new long[count + 1], offsets = new long[count];
        ReadTimes(Get(tables, "stts"), dts, true);
        var ctts = tables.Find(box => box.Kind == "ctts");
        if (ctts.End != 0) ReadTimes(ctts, offsets, false);

        var (origin, editEnd) = EditRange(trackChildren, movieHeader, timescale, startPts);
        bool[] wanted = SelectPictures(dts, offsets, origin, editEnd, timescale, rate);
        var syncTable = Get(tables, "stss");
        var sync = new HashSet<int>();
        int syncCount = EntryCount(syncTable, 4);
        for (int j = 0; j < syncCount; j++)
        {
            uint number = UInt(syncTable.Payload + 8 + 4L * j);
            Require(number > 0 && number <= count && sync.Add((int)number - 1));
        }
        Require(sync.Contains(0));

        var chunks = tables.Any(box => box.Kind == "co64") ? Get(tables, "co64") : Get(tables, "stco");
        bool big = chunks.Kind == "co64";
        Require(!big || !tables.Any(box => box.Kind == "stco"));
        int chunkCount = EntryCount(chunks, big ? 8 : 4);
        var layout = Get(tables, "stsc");
        int layoutCount = EntryCount(layout, 12);
        Require(layoutCount > 0 && UInt(layout.Payload + 8) == 1);
        var kept = new List<int>();
        var newSync = new List<uint>();
        int index = 0;
        long payload = 0, upper = mediaData.Payload;
        for (int run = 0; run < layoutCount; run++)
        {
            long row = layout.Payload + 8 + 12L * run;
            uint first = UInt(row), perChunk = UInt(row + 4);
            uint stop = run + 1 < layoutCount ? UInt(row + 12) : (uint)chunkCount + 1;
            Require(first < stop && stop <= chunkCount + 1 && perChunk > 0 && UInt(row + 8) == 1);
            for (uint chunk = first; chunk < stop; chunk++)
            {
                long address = chunks.Payload + 8 + (chunk - 1) * (big ? 8L : 4L);
                long position = big ? Long(address) : UInt(address);
                Require(position >= upper);
                for (uint sample = 0; sample < perChunk; sample++, index++)
                {
                    token.ThrowIfCancellationRequested();
                    Require(index < count);
                    int size = checked((int)(fixedSize != 0 ? fixedSize : UInt(sizes.Payload + 12 + 4L * index)));
                    Require(size > 0 && position <= mediaData.End - size);
                    bool key = sync.Contains(index);
                    bool disposable = Disposable(position, size, prefix, key);
                    if (wanted[index] || key || !disposable)
                    {
                        kept.Add(index);
                        packets.Add(new(position, size));
                        payload += size;
                        if (key) newSync.Add((uint)kept.Count);
                    }
                    position += size;
                }
                upper = position;
            }
        }
        Require(index == count);
        if (kept.Count * 100L > count * 85L) return false;

        var durations = new long[kept.Count];
        for (int i = 0; i < kept.Count; i++) durations[i] = dts[i + 1 < kept.Count ? kept[i + 1] : index] - dts[kept[i]];
        var rewritten = new List<byte[]>
        {
            Whole(description), TimeBox("stts", durations, 0),
            MakeBox("stsc", UInts([0, 1, 1, (uint)kept.Count, 1])),
            MakeBox("stsz", UInts([0, 0, (uint)kept.Count]), UInts(packets.Select(packet => (uint)packet.Size))),
            MakeBox("stss", UInts([0, (uint)newSync.Count]), UInts(newSync))
        };
        if (ctts.End != 0) rewritten.Add(TimeBox("ctts", kept.Select(i => offsets[i]), UInt(ctts.Payload)));
        byte[] BuildHeader(long offset)
        {
            byte[] co64 = new byte[8];
            BinaryPrimitives.WriteUInt64BigEndian(co64, (ulong)offset);
            byte[] table = MakeBox("stbl", [.. rewritten, MakeBox("co64", UInts([0, 1]), co64)]);
            byte[] minf = Replace("minf", mediaInfo, "stbl", table);
            byte[] mdia = Replace("mdia", media, "minf", minf);
            return [.. Whole(fileType), .. MakeBox("moov", Whole(movieHeader), Replace("trak", trackChildren, "mdia", mdia))];
        }
        byte[] mdat = new byte[16];
        BinaryPrimitives.WriteUInt32BigEndian(mdat, 1);
        "mdat"u8.CopyTo(mdat.AsSpan(4));
        BinaryPrimitives.WriteUInt64BigEndian(mdat.AsSpan(8), (ulong)(payload + mdat.Length));
        header = [.. BuildHeader(BuildHeader(0).Length + mdat.Length), .. mdat];
        return true;
    }

    private void ReadTimes(Box box, long[] values, bool decodeTimes)
    {
        int runs = EntryCount(box, 8, !decodeTimes);
        bool signed = UInt(box.Payload) != 0;
        int pos = 0, count = values.Length - (decodeTimes ? 1 : 0);
        for (int i = 0; i < runs; i++)
        {
            long row = box.Payload + 8 + 8L * i;
            uint run = UInt(row), raw = UInt(row + 4);
            Require(run > 0 && run <= count - pos && (!decodeTimes || raw > 0));
            long delta = signed ? unchecked((int)raw) : raw;
            for (uint j = 0; j < run; j++, pos++)
                if (decodeTimes) values[pos + 1] = values[pos] + delta;
                else values[pos] = delta;
        }
        Require(pos == count);
    }

    private static bool[] SelectPictures(long[] dts, long[] offsets, long origin, long? editEnd, uint timescale, int rate)
    {
        int count = offsets.Length;
        var order = new int[count];
        var pts = new long[count];
        for (int i = 0; i < count; i++)
        {
            order[i] = i;
            pts[i] = dts[i] + offsets[i];
        }
        Array.Sort(pts, order);
        Require(pts[0] == origin && (editEnd == null || pts[^1] < editEnd));
        for (int i = 1; i < count; i++) Require(pts[i] > pts[i - 1]);
        long steps = (pts[^1] - origin) * rate / timescale;
        Require(steps <= 4L * count);
        var wanted = new bool[count];
        // Keep both the decode-order and display-order tail for end-of-stream timing.
        wanted[0] = wanted[^1] = wanted[order[^1]] = true;
        for (long step = 0, position = 0; step <= steps; step++)
        {
            long time = origin + step * timescale / rate;
            while (position + 1 < count && pts[position + 1] <= time) position++;
            wanted[order[position]] = true;
        }
        return wanted;
    }

    private bool Disposable(long start, int size, int prefix, bool key)
    {
        long end = start + size;
        bool slice = false, disposable = true;
        while (start < end)
        {
            Require(end - start > prefix);
            uint length = 0;
            foreach (byte b in Read(start, prefix)) length = (length << 8) | b;
            start += prefix;
            Require(length > 0 && length <= end - start);
            byte nal = Read(start, 1)[0];
            int kind = nal & 31;
            // Some recorders repeat the parameter sets at sync samples. Those
            // samples always go to the decoder, with the parameter sets intact.
            // Reject parameter sets elsewhere, field extensions and partitions.
            Require((nal & 0x80) == 0 && (kind is 1 or 5 or 6 or 9 or 12 || key && kind is 7 or 8));
            if (kind is 1 or 5)
            {
                slice = true;
                disposable &= nal == 1;
            }
            else if (kind == 6)
            {
                // Ordinary picture-timing SEI only. Keep any stateful or unknown NAL.
                if (length is < 4 or > 258 || Read(start + 1, 1)[0] != 1 ||
                    Read(start + 2, 1)[0] != length - 4 || Read(start + length - 1, 1)[0] != 0x80) disposable = false;
            }
            start += length;
        }
        Require(slice);
        return disposable;
    }

    private byte[] Whole(Box box) => Read(box.Start, checked((int)(box.End - box.Start))).ToArray();
    private byte[] Replace(string kind, List<Box> children, string key, byte[] value) =>
        MakeBox(kind, children.Select(box => box.Kind == key ? value : Whole(box)).ToArray());

    private static byte[] MakeBox(string kind, params byte[][] chunks)
    {
        byte[] data = new byte[8 + chunks.Sum(chunk => chunk.Length)];
        BinaryPrimitives.WriteUInt32BigEndian(data, (uint)data.Length);
        Encoding.ASCII.GetBytes(kind, data.AsSpan(4, 4));
        int position = 8;
        foreach (var chunk in chunks)
        {
            chunk.CopyTo(data, position);
            position += chunk.Length;
        }
        return data;
    }

    private static byte[] UInts(IEnumerable<uint> words)
    {
        uint[] values = words.ToArray();
        byte[] data = new byte[values.Length * 4];
        for (int i = 0; i < values.Length; i++) BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(i * 4), values[i]);
        return data;
    }

    private static byte[] TimeBox(string kind, IEnumerable<long> values, uint version)
    {
        List<(uint Count, long Value)> runs = [];
        foreach (long value in values)
            if (runs.Count > 0 && runs[^1].Value == value) runs[^1] = (runs[^1].Count + 1, value);
            else runs.Add((1, value));
        return MakeBox(kind, UInts([version, (uint)runs.Count]), UInts(runs.SelectMany(run =>
            new[] { run.Count, version == 0 ? checked((uint)run.Value) : unchecked((uint)checked((int)run.Value)) })));
    }
}
