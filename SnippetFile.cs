namespace AgentMailAttachments;

internal sealed record Snippet(string Location, string Text);

internal static class SnippetFile
{
    public const int TextPageSize = 6000;
    private const int PageParts = 40;

    public static string PathFor(string directory, string id) => Path.Combine(directory, id + ".parts");

    // The file consists of UTF-8 string pairs, their byte offsets, and the number of pairs.
    // The worker closes it before publishing its handle in the journal.
    internal sealed class Writer(string path) : IDisposable
    {
        private readonly BinaryWriter writer = new(File.Create(path));
        private readonly List<int> offsets = [];

        public void Add(string location, string text)
        {
            offsets.Add(checked((int)writer.BaseStream.Position));
            writer.Write(location);
            writer.Write(text);
        }

        public void Complete()
        {
            foreach (var offset in offsets) writer.Write(offset);
            writer.Write(offsets.Count);
        }

        public void Dispose() => writer.Dispose();
    }

    internal sealed class Reader(string directory)
    {
        private const int MaxCachedBytes = 1024 * 1024;
        private readonly object gate = new();
        private string? previousFile;
        private (string Id, byte[] Bytes)? cache;

        public (List<Snippet> Excerpts, int? Next) Read(string id, int cursor)
        {
            using var stream = Open(id);
            return ReadPage(stream, cursor);
        }

        private Stream Open(string id)
        {
            lock (gate)
            {
                if (cache is { } saved && saved.Id == id)
                    return new MemoryStream(saved.Bytes, writable: false);
                var file = OpenFile(PathFor(directory, id));
                if (previousFile != id)
                {
                    previousFile = id;
                    return file;
                }
                try
                {
                    if (file.Length > MaxCachedBytes) return file;
                    var bytes = new byte[(int)file.Length];
                    file.ReadExactly(bytes);
                    file.Dispose();
                    cache = (id, bytes);
                    return new MemoryStream(bytes, writable: false);
                }
                catch
                {
                    file.Dispose();
                    throw;
                }
            }
        }
    }

    internal static FileStream OpenFile(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);

    internal static (List<Snippet> Excerpts, int? Next) ReadPage(Stream stream, int cursor)
    {
        using var reader = new BinaryReader(stream, System.Text.Encoding.UTF8, leaveOpen: true);
        stream.Seek(-sizeof(int), SeekOrigin.End);
        var count = reader.ReadInt32();
        var table = stream.Position - (1L + count) * sizeof(int);
        if (count < 0 || table < 0) throw new InvalidDataException("Invalid attachment index.");
        if (cursor >= count) return ([], null);
        stream.Position = table + (long)cursor * sizeof(int);
        var offset = reader.ReadInt32();
        if (offset < 0 || offset >= table) throw new InvalidDataException("Invalid attachment offset.");
        stream.Position = offset;
        var page = new List<Snippet>(Math.Min(PageParts, count - cursor));
        var size = 0;
        while (page.Count < PageParts && cursor + page.Count < count)
        {
            var location = reader.ReadString();
            var text = reader.ReadString();
            if (stream.Position > table || text.Length > TextPageSize)
                throw new InvalidDataException("Invalid attachment excerpt.");
            if (size + text.Length > TextPageSize) break;
            page.Add(new(location, text));
            size += text.Length;
        }
        var next = cursor + page.Count;
        return (page, next < count ? next : null);
    }
}
