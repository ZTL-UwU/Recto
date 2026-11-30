using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using Recto.Pdf;
using Lib = Recto.Pdf.Native;

namespace Recto.Tools.Bench;

/// <summary>
/// Adds the benchmark's marker, a pure magenta band across the top fifth of page 1, to a PDF of the user's, so the
/// benchmark can tell when a viewer shows it.
/// </summary>
/// <remarks>
/// The band goes in as a small incremental update written here: two new content streams, one before page 1's own
/// (q) and one after it (Q, then the band, so it's drawn last and in the page's default coordinates), a new copy of
/// page 1's dictionary that lists them, and an xref section for the three. The original bytes come first unchanged,
/// so viewers load the same document, plus one page object. (PDFium's incremental save would also write out every
/// object it had loaded, which for a long document is most of it.) PDFium reads the page count and page 1's box.
/// </remarks>
internal static unsafe partial class Marker
{
    private static bool _initialized;

    public static int CountPages(string path) => WithDocument(File.ReadAllBytes(path), path, Lib.FPDF_GetPageCount);

    /// <summary>Writes <paramref name="source"/> to <paramref name="destination"/> with the band on page 1; returns its page count.</summary>
    public static int Mark(string source, string destination)
    {
        byte[] data = File.ReadAllBytes(source);
        var (pages, box) = WithDocument(data, source, document =>
        {
            IntPtr page = Lib.FPDF_LoadPage(document, 0);
            if (page == IntPtr.Zero) throw new ToolException($"PDFium couldn't load page 1 of {source}.");
            try
            {
                FS_RECTF rect;
                if (FPDF_GetPageBoundingBox(page, &rect) == 0) throw new ToolException($"PDFium couldn't read the size of page 1 of {source}.");
                return (Lib.FPDF_GetPageCount(document), rect);
            }
            finally
            {
                Lib.FPDF_ClosePage(page);
            }
        });

        try
        {
            var file = new PdfFile(data);
            if (file.Trailer.Has("/Encrypt")) throw new ToolException($"{source} is encrypted; the benchmark can't add its marker.");
            var (pageNumber, pageGeneration) = file.FirstPage();
            var (pageBuffer, page) = file.Object(pageNumber);
            var original = page.Has("/Contents") ? file.ContentRefs(page["/Contents"]) : [];

            float height = (box.Top - box.Bottom) * 0.2f;
            string band = $"q 1 0 1 rg {N(box.Left)} {N(box.Top - height)} {N(box.Right - box.Left)} {N(height)} re f Q\n";
            int next = file.Size, before = next++, after = next++;
            string contents = original.Count == 0 ? $"[{after} 0 R]" : $"[{before} 0 R {string.Join(' ', original)} {after} 0 R]";
            string dictionary = page.Has("/Contents")
                ? Latin1(pageBuffer, page.Start, page.ValueStart("/Contents")) + contents + Latin1(pageBuffer, page.ValueEnd("/Contents"), page.End)
                : Latin1(pageBuffer, page.Start, page.End - 2) + $" /Contents {contents}>>";

            var update = new MemoryStream();
            var offsets = new SortedDictionary<int, (long Offset, int Generation)>();
            void Write(string text) => update.Write(Encoding.Latin1.GetBytes(text));
            long Position() => data.Length + update.Length;
            if (data[^1] is not ((byte)'\n' or (byte)'\r')) Write("\n");
            void Stream(int number, string content)
            {
                offsets[number] = (Position(), 0);
                Write($"{number} 0 obj\n<</Length {content.Length}>>\nstream\n{content}\nendstream\nendobj\n");
            }
            if (original.Count > 0) Stream(before, "q");
            Stream(after, original.Count > 0 ? "Q\n" + band : band);
            offsets[pageNumber] = (Position(), pageGeneration);
            Write($"{pageNumber} {pageGeneration} obj\n{dictionary}\nendobj\n");

            string trailer = string.Concat(new[] { "/Root", "/Info", "/ID" }.Where(file.Trailer.Has)
                .Select(key => $"{key} {Latin1(file.TrailerBuffer, file.Trailer.ValueStart(key), file.Trailer.ValueEnd(key))} "));
            long xref = Position();
            if (file.UsesXrefStreams)
            {
                // An xref stream, as the document has, listing itself too: type 1, a 5-byte offset, a 2-byte generation.
                int self = next++;
                offsets[self] = (xref, 0);
                var rows = new MemoryStream();
                Span<byte> row = stackalloc byte[8];
                foreach (var (offset, generation) in offsets.Values)
                {
                    row[0] = 1;
                    for (int i = 0; i < 5; i++) row[1 + i] = (byte)(offset >> (8 * (4 - i)));
                    BinaryPrimitives.WriteUInt16BigEndian(row[6..], (ushort)generation);
                    rows.Write(row);
                }
                string index = string.Join(' ', offsets.Keys.Select(n => $"{n} 1"));
                Write($"{self} 0 obj\n<</Type /XRef /Size {next} /W [1 5 2] /Index [{index}] {trailer}/Prev {file.StartXref} /Length {rows.Length}>>\nstream\n");
                update.Write(rows.ToArray());
                Write("\nendstream\nendobj\n");
            }
            else
            {
                Write("xref\n");
                foreach (var (number, (offset, generation)) in offsets) Write($"{number} 1\n{offset:D10} {generation:D5} n\r\n");
                Write($"trailer\n<</Size {next} {trailer}/Prev {file.StartXref}>>\n");
            }
            Write($"startxref\n{xref}\n%%EOF\n");

            using var output = File.Create(destination);
            output.Write(data);
            update.WriteTo(output);
        }
        catch (PdfFile.FormatException e)
        {
            throw new ToolException($"Couldn't add the marker to {source}: {e.Message}");
        }
        return pages;
    }

    private static string Latin1(byte[] buffer, int start, int end) => Encoding.Latin1.GetString(buffer, start, end - start);

    private static string N(float value) => value.ToString("0.###", CultureInfo.InvariantCulture);

    private static T WithDocument<T>(byte[] data, string path, Func<IntPtr, T> use)
    {
        if (!_initialized)
        {
            var config = new FPDF_LIBRARY_CONFIG { Version = 2 };
            Lib.FPDF_InitLibraryWithConfig(&config);
            _initialized = true;
        }
        fixed (byte* bytes = data)
        {
            IntPtr document = Lib.FPDF_LoadMemDocument64(bytes, (nuint)data.Length, null);
            if (document == IntPtr.Zero)
                throw new ToolException($"PDFium couldn't open {path} (error {Lib.FPDF_GetLastError()}); a password-protected PDF can't be benchmarked.");
            try
            {
                return use(document);
            }
            finally
            {
                Lib.FPDF_CloseDocument(document);
            }
        }
    }

    [LibraryImport("pdfium")] private static partial int FPDF_GetPageBoundingBox(IntPtr page, FS_RECTF* rect);
}

/// <summary>
/// Just enough of a PDF parser to find page 1's object: the xref sections (tables and streams, through /Prev), object
/// streams, and Flate with PNG predictors.
/// </summary>
internal sealed class PdfFile
{
    public sealed class FormatException(string message) : Exception(message);

    public sealed record Ref(int Number, int Generation)
    {
        public override string ToString() => $"{Number} {Generation} R";
    }

    /// <summary>A dictionary, with where it and each value are in the buffer it was read from.</summary>
    public sealed class Dict
    {
        public Dictionary<string, (object Value, int Start, int End)> Entries { get; } = [];

        public int Start { get; set; }

        public int End { get; set; }

        public bool Has(string key) => Entries.ContainsKey(key);

        public object this[string key] => Entries[key].Value;

        public int ValueStart(string key) => Entries[key].Start;

        public int ValueEnd(string key) => Entries[key].End;
    }

    private readonly record struct Entry(int Type, long Offset, int Generation);

    private readonly byte[] _data;
    private readonly Dictionary<int, Entry> _xref = [];
    private readonly Dictionary<int, byte[]> _objectStreams = [];

    public long StartXref { get; }

    /// <summary>The newest trailer: the last section's trailer dictionary, or its xref stream's.</summary>
    public Dict Trailer { get; }

    public byte[] TrailerBuffer => _data;

    public bool UsesXrefStreams { get; }

    public int Size { get; }

    public PdfFile(byte[] data)
    {
        _data = data;
        int tail = Math.Max(0, data.Length - 2048);
        int found = LastIndexOf(data, "startxref"u8, tail);
        if (found < 0) throw new FormatException("it has no startxref.");
        var lexer = new Lexer(data, found + "startxref".Length);
        StartXref = (long)lexer.Number();

        var seen = new HashSet<long>();
        long? section = StartXref;
        Dict? newest = null;
        while (section is { } at && seen.Add(at))
        {
            var (trailer, isStream) = ReadSection(at);
            if (newest is null)
            {
                newest = trailer;
                UsesXrefStreams = isStream;
            }
            if (!isStream && trailer.Has("/XRefStm")) ReadSection((long)Number(trailer["/XRefStm"]));
            section = trailer.Has("/Prev") ? (long)Number(trailer["/Prev"]) : null;
        }
        Trailer = newest!;
        Size = Math.Max((int)Number(Trailer["/Size"]), _xref.Count == 0 ? 0 : _xref.Keys.Max() + 1);
    }

    /// <summary>The first leaf of the page tree.</summary>
    public (int Number, int Generation) FirstPage()
    {
        var root = (Dict)Resolve(Trailer["/Root"]);
        var node = root["/Pages"] as Ref ?? throw new FormatException("its /Pages isn't an object reference.");
        return FirstLeaf(node, depth: 0) ?? throw new FormatException("its page tree has no pages.");
    }

    private (int, int)? FirstLeaf(Ref node, int depth)
    {
        if (depth > 64) throw new FormatException("its page tree is too deep.");
        var dict = Object(node.Number).Value;
        if (!dict.Has("/Kids")) return (node.Number, node.Generation);
        foreach (var kid in (List<object>)Resolve(dict["/Kids"]))
            if (kid is Ref r && FirstLeaf(r, depth + 1) is { } leaf) return leaf;
        return null;
    }

    /// <summary>The references in a page's /Contents, which is a stream or an array of them, maybe behind a reference.</summary>
    public List<Ref> ContentRefs(object contents)
    {
        if (contents is Ref r && Resolve(r) is List<object> array) contents = array;
        return contents switch
        {
            Ref single => [single],
            List<object> list => list.Select(o => o as Ref ?? throw new FormatException("its page 1 /Contents has a direct object.")).ToList(),
            _ => throw new FormatException("its page 1 /Contents isn't a stream or array."),
        };
    }

    public (byte[] Buffer, Dict Value) Object(int number)
    {
        var (buffer, value) = ReadObject(number);
        return (buffer, value as Dict ?? throw new FormatException($"object {number} isn't a dictionary."));
    }

    private object Resolve(object value) => value is Ref r ? ReadObject(r.Number).Value : value;

    private (byte[] Buffer, object Value) ReadObject(int number)
    {
        if (!_xref.TryGetValue(number, out var entry) || entry.Type == 0) throw new FormatException($"object {number} is missing.");
        if (entry.Type == 1)
        {
            var (value, _, _) = ReadIndirect(entry.Offset);
            return (_data, value);
        }
        // In an object stream: entry.Offset is the stream's number, entry.Generation the index in it.
        int stream = (int)entry.Offset;
        if (!_xref.TryGetValue(stream, out var streamEntry) || streamEntry.Type != 1) throw new FormatException($"object stream {stream} is missing.");
        var (header, start, length) = ReadIndirect(streamEntry.Offset);
        if (header is not Dict dict || start < 0) throw new FormatException($"object stream {stream} isn't a stream.");
        if (!_objectStreams.TryGetValue(stream, out var decoded)) decoded = _objectStreams[stream] = Decode(dict, start, length);
        int count = (int)Number(Resolve(dict["/N"])), first = (int)Number(Resolve(dict["/First"]));
        var lexer = new Lexer(decoded, 0);
        for (int i = 0; i < count; i++)
        {
            int objectNumber = (int)lexer.Number(), offset = (int)lexer.Number();
            if (objectNumber == number) return (decoded, new Lexer(decoded, first + offset).Value());
        }
        throw new FormatException($"object {number} isn't in object stream {stream}.");
    }

    /// <summary>The object at <paramref name="offset"/>, and where its stream's data is if it has one (else -1).</summary>
    private (object Value, int StreamStart, int StreamLength) ReadIndirect(long offset)
    {
        var lexer = new Lexer(_data, (int)offset);
        lexer.Number();
        lexer.Number();
        if (lexer.Keyword() != "obj") throw new FormatException($"there's no object at offset {offset}.");
        var value = lexer.Value();
        if (value is Dict dict && lexer.Keyword() == "stream")
        {
            int start = lexer.Position;
            if (start < _data.Length && _data[start] == '\r') start++;
            if (start < _data.Length && _data[start] == '\n') start++;
            return (value, start, (int)Number(Resolve(dict["/Length"])));
        }
        return (value, -1, 0);
    }

    private (Dict Trailer, bool IsStream) ReadSection(long offset)
    {
        var lexer = new Lexer(_data, (int)offset);
        if (lexer.Keyword() == "xref")
        {
            while (true)
            {
                int mark = lexer.Position;
                if (lexer.Keyword() == "trailer") break;
                lexer.Position = mark;
                int first = (int)lexer.Number(), count = (int)lexer.Number();
                for (int i = 0; i < count; i++)
                {
                    long entryOffset = (long)lexer.Number();
                    int generation = (int)lexer.Number();
                    string kind = lexer.Keyword();
                    _xref.TryAdd(first + i, new Entry(kind == "n" ? 1 : 0, entryOffset, generation));
                }
            }
            return (lexer.Value() as Dict ?? throw new FormatException($"the trailer after offset {offset} isn't a dictionary."), false);
        }
        var (value, streamStart, length) = ReadIndirect(offset);
        if (value is not Dict dict || streamStart < 0) throw new FormatException($"there's no xref at offset {offset}.");
        byte[] rows = Decode(dict, streamStart, length);
        var widths = ((List<object>)dict["/W"]).Select(w => (int)Number(w)).ToArray();
        var index = dict.Has("/Index") ? ((List<object>)dict["/Index"]).Select(i => (int)Number(i)).ToArray() : [0, (int)Number(dict["/Size"])];
        int rowLength = widths.Sum(), position = 0;
        for (int pair = 0; pair + 1 < index.Length; pair += 2)
        {
            for (int i = 0; i < index[pair + 1]; i++, position += rowLength)
            {
                if (position + rowLength > rows.Length) throw new FormatException("its xref stream is short.");
                long Field(int field, long fallback)
                {
                    if (widths[field] == 0) return fallback;
                    long value = 0;
                    int at = position + widths.Take(field).Sum();
                    for (int b = 0; b < widths[field]; b++) value = (value << 8) | rows[at + b];
                    return value;
                }
                _xref.TryAdd(index[pair] + i, new Entry((int)Field(0, 1), Field(1, 0), (int)Field(2, 0)));
            }
        }
        return (dict, true);
    }

    /// <summary>A stream's data, which may be Flate compressed with a PNG predictor, as xref and object streams are.</summary>
    private byte[] Decode(Dict dict, int start, int length)
    {
        var raw = new ReadOnlySpan<byte>(_data, start, length);
        object? filter = dict.Has("/Filter") ? Resolve(dict["/Filter"]) : null;
        if (filter is List<object> filters) filter = filters.Count switch { 0 => null, 1 => filters[0], _ => "several filters" };
        if (filter is null) return raw.ToArray();
        if (filter is not "/FlateDecode") throw new FormatException($"it has a stream compressed with {filter}, which this can't read.");
        using var inflated = new MemoryStream();
        using (var zlib = new ZLibStream(new MemoryStream(raw.ToArray()), CompressionMode.Decompress)) zlib.CopyTo(inflated);
        byte[] data = inflated.ToArray();

        object? parms = dict.Has("/DecodeParms") ? Resolve(dict["/DecodeParms"]) : null;
        if (parms is List<object> list) parms = list.FirstOrDefault();
        if (parms is not Dict p || !p.Has("/Predictor") || Number(p["/Predictor"]) < 10) return data;
        int columns = p.Has("/Columns") ? (int)Number(p["/Columns"]) : 1;
        int colors = p.Has("/Colors") ? (int)Number(p["/Colors"]) : 1, bits = p.Has("/BitsPerComponent") ? (int)Number(p["/BitsPerComponent"]) : 8;
        int pixel = Math.Max(1, colors * bits / 8), rowLength = (columns * colors * bits + 7) / 8;
        var output = new List<byte>(data.Length);
        var previous = new byte[rowLength];
        for (int at = 0; at + 1 + rowLength <= data.Length; at += 1 + rowLength)
        {
            var row = data.AsSpan(at + 1, rowLength).ToArray();
            for (int i = 0; i < rowLength; i++)
            {
                int left = i >= pixel ? row[i - pixel] : 0, up = previous[i], upLeft = i >= pixel ? previous[i - pixel] : 0;
                row[i] = data[at] switch
                {
                    0 => row[i],
                    1 => (byte)(row[i] + left),
                    2 => (byte)(row[i] + up),
                    3 => (byte)(row[i] + (left + up) / 2),
                    4 => (byte)(row[i] + Paeth(left, up, upLeft)),
                    _ => throw new FormatException("it has a stream with an unknown PNG predictor."),
                };
            }
            output.AddRange(row);
            previous = row;
        }
        return [.. output];

        static int Paeth(int a, int b, int c)
        {
            int p = a + b - c, pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
            return pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
        }
    }

    private static double Number(object value) => value as double? ?? throw new FormatException($"expected a number, not {value}.");

    private static int LastIndexOf(byte[] data, ReadOnlySpan<byte> value, int from)
    {
        int found = data.AsSpan(from).LastIndexOf(value);
        return found < 0 ? -1 : from + found;
    }

    /// <summary>Reads PDF tokens and objects. Names keep their slash; strings come back as byte arrays.</summary>
    private sealed class Lexer(byte[] data, int position)
    {
        public int Position { get; set; } = position;

        public double Number()
        {
            SkipSpace();
            int start = Position;
            while (Position < data.Length && data[Position] is (byte)'+' or (byte)'-' or (byte)'.' or (>= (byte)'0' and <= (byte)'9')) Position++;
            if (!double.TryParse(Encoding.Latin1.GetString(data, start, Position - start), NumberStyles.Float, CultureInfo.InvariantCulture, out double value))
                throw new FormatException($"expected a number at offset {start}.");
            return value;
        }

        public string Keyword()
        {
            SkipSpace();
            int start = Position;
            while (Position < data.Length && !IsSpace(data[Position]) && !IsDelimiter(data[Position])) Position++;
            return Encoding.Latin1.GetString(data, start, Position - start);
        }

        public object Value()
        {
            SkipSpace();
            if (Position >= data.Length) throw new FormatException("it ends in the middle of an object.");
            byte b = data[Position];
            if (b == '/')
            {
                int start = Position++;
                while (Position < data.Length && !IsSpace(data[Position]) && !IsDelimiter(data[Position])) Position++;
                return Encoding.Latin1.GetString(data, start, Position - start);
            }
            if (b == '[')
            {
                Position++;
                var list = new List<object>();
                while (true)
                {
                    SkipSpace();
                    if (Position < data.Length && data[Position] == ']')
                    {
                        Position++;
                        return list;
                    }
                    list.Add(Value());
                }
            }
            if (b == '<' && Position + 1 < data.Length && data[Position + 1] == '<')
            {
                var dict = new Dict { Start = Position };
                Position += 2;
                while (true)
                {
                    SkipSpace();
                    if (Position + 1 < data.Length && data[Position] == '>' && data[Position + 1] == '>')
                    {
                        Position += 2;
                        dict.End = Position;
                        return dict;
                    }
                    if (Value() is not string key || !key.StartsWith('/')) throw new FormatException($"a dictionary key at offset {Position} isn't a name.");
                    SkipSpace();
                    int valueStart = Position;
                    var value = Value();
                    dict.Entries[key] = (value, valueStart, Position);
                }
            }
            if (b == '<')
            {
                int end = Array.IndexOf(data, (byte)'>', Position);
                if (end < 0) throw new FormatException("a hex string doesn't end.");
                var bytes = data[Position..(end + 1)];
                Position = end + 1;
                return bytes;
            }
            if (b == '(')
            {
                int start = Position, depth = 0;
                for (; Position < data.Length; Position++)
                {
                    if (data[Position] == '\\') Position++;
                    else if (data[Position] == '(') depth++;
                    else if (data[Position] == ')' && --depth == 0) break;
                }
                Position++;
                return data[start..Math.Min(Position, data.Length)];
            }
            if (b is (byte)'+' or (byte)'-' or (byte)'.' or (>= (byte)'0' and <= (byte)'9'))
            {
                double number = Number();
                // "n g R" is a reference.
                int mark = Position;
                if (number == Math.Floor(number) && number >= 0)
                {
                    SkipSpace();
                    if (Position < data.Length && data[Position] is >= (byte)'0' and <= (byte)'9')
                    {
                        double generation = Number();
                        if (Keyword() == "R") return new Ref((int)number, (int)generation);
                    }
                }
                Position = mark;
                return number;
            }
            string keyword = Keyword();
            if (keyword.Length == 0) throw new FormatException($"unexpected '{(char)b}' at offset {Position}.");
            return keyword;
        }

        private void SkipSpace()
        {
            while (Position < data.Length)
            {
                if (IsSpace(data[Position])) Position++;
                else if (data[Position] == '%')
                    while (Position < data.Length && data[Position] is not ((byte)'\n' or (byte)'\r')) Position++;
                else break;
            }
        }

        private static bool IsSpace(byte b) => b is 0 or 9 or 10 or 12 or 13 or 32;

        private static bool IsDelimiter(byte b) => b is (byte)'(' or (byte)')' or (byte)'<' or (byte)'>' or (byte)'[' or (byte)']' or (byte)'{' or (byte)'}' or (byte)'/' or (byte)'%';
    }
}
