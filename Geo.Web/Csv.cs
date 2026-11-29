using System.Globalization;
using System.IO.Compression;
using System.Text;

namespace TransLog.Geo;

/// <summary>Reads CSV as written by Python's csv module (quotes, doubled quotes, \r\n).</summary>
public sealed class CsvReader(TextReader reader)
{
    private readonly StringBuilder _sb = new();

    /// <summary>The next record, or null at the end.</summary>
    public string[]? Read()
    {
        var fields = new List<string>();
        _sb.Clear();
        bool inQuotes = false, any = false;
        while (true)
        {
            int c = reader.Read();
            if (c == -1)
            {
                if (!any) return null;
                fields.Add(_sb.ToString());
                return [.. fields];
            }
            any = true;
            char ch = (char)c;
            if (inQuotes)
            {
                if (ch == '"')
                {
                    if (reader.Peek() == '"') { reader.Read(); _sb.Append('"'); }
                    else inQuotes = false;
                }
                else _sb.Append(ch);
            }
            else if (ch == '"') inQuotes = true;
            else if (ch == ',') { fields.Add(_sb.ToString()); _sb.Clear(); }
            else if (ch == '\r' || ch == '\n')
            {
                if (ch == '\r' && reader.Peek() == '\n') reader.Read();
                fields.Add(_sb.ToString());
                return [.. fields];
            }
            else _sb.Append(ch);
        }
    }
}

/// <summary>A gzip CSV file opened at a record position; kept open between batches.</summary>
public sealed class CsvCursor : IDisposable
{
    private readonly Stream _file;
    private readonly StreamReader _text;
    private readonly CsvReader _csv;
    private readonly Dictionary<string, int> _cols;

    public int JobId { get; }
    public string Stage { get; }

    /// <summary>Records read after the header.</summary>
    public int Position { get; private set; }

    private CsvCursor(int jobId, string stage, string path)
    {
        JobId = jobId;
        Stage = stage;
        _file = File.OpenRead(path);
        _text = new StreamReader(new GZipStream(_file, CompressionMode.Decompress), Encoding.UTF8);
        _csv = new CsvReader(_text);
        var header = _csv.Read() ?? throw new InvalidDataException($"{Path.GetFileName(path)} is empty.");
        _cols = header.Select((h, i) => (h.Trim(), i)).ToDictionary(x => x.Item1, x => x.i, StringComparer.OrdinalIgnoreCase);
    }

    public static CsvCursor Open(int jobId, string stage, string path, int skip)
    {
        var c = new CsvCursor(jobId, stage, path);
        while (c.Position < skip && c._csv.Read() is not null) c.Position++;
        return c;
    }

    public int Col(string name) =>
        _cols.TryGetValue(name, out var i) ? i : throw new InvalidDataException($"Column '{name}' is missing in {Stage}.");

    public List<string[]> ReadBatch(int size)
    {
        var rows = new List<string[]>(size);
        while (rows.Count < size && _csv.Read() is { } r) rows.Add(r);
        return rows;
    }

    /// <summary>Called after the batch is committed.</summary>
    public void Advance(int count) => Position += count;

    public void Dispose()
    {
        _text.Dispose();
        _file.Dispose();
    }

    public static string Field(string[] row, int i) => i < row.Length ? row[i] : "";

    public static string Cut(string s, int max) => s.Length <= max ? s : s[..max];

    public static double Num(string s) => double.Parse(s, NumberStyles.Float, CultureInfo.InvariantCulture);
}
