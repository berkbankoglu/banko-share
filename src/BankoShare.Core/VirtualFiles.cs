using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;

namespace BankoShare.Core;

[System.Runtime.Versioning.SupportedOSPlatform("windows")]
public sealed class VirtualFiles : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "BankoShare-" + Guid.NewGuid().ToString("N"));
    public string[] Paths { get; private set; } = [];
    private long remaining = ClipboardContent.MaxTotalBytes;
    public static VirtualFiles Read(IDataObject source, short descriptor, short contents)
    {
        var batch = new VirtualFiles();
        try
        {
            using var header = new MemoryStream();
            Fetch(source, descriptor, -1, TYMED.TYMED_HGLOBAL, header, 4L + 592L * ClipboardContent.MaxEntries);
            var bytes = header.ToArray();
            int count = BitConverter.ToInt32(bytes);
            if (count < 1 || count > ClipboardContent.MaxEntries || bytes.Length < 4 + count * 592)
                throw new InvalidDataException("Geçersiz dosya listesi.");
            Directory.CreateDirectory(batch.root);
            var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < count; i++)
            {
                int offset = 4 + i * 592;
                var name = Encoding.Unicode.GetString(bytes, offset + 72, 520).Split('\0')[0].Replace('/', '\\');
                var parts = name.Split('\\');
                if (!parts.All(ClipboardContent.IsSafeName)) throw new InvalidDataException("Geçersiz dosya adı.");
                roots.Add(Path.Combine(batch.root, parts[0]));
                var path = Path.Combine(batch.root, name);
                var flags = BitConverter.ToUInt32(bytes, offset);
                if ((flags & 4) != 0 && (BitConverter.ToUInt32(bytes, offset + 36) & 16) != 0)
                { Directory.CreateDirectory(path); continue; }
                long size = (flags & 64) == 0 ? -1 : checked((long)(((ulong)BitConverter.ToUInt32(bytes, offset + 64) << 32) | BitConverter.ToUInt32(bytes, offset + 68)));
                if (size > batch.remaining) throw new InvalidDataException("Aktarım sınırı aşıldı.");
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
                if (size != 0) Fetch(source, contents, i, TYMED.TYMED_ISTREAM | TYMED.TYMED_HGLOBAL, output, batch.remaining, size);
                if (size >= 0 && output.Length != size) throw new InvalidDataException("Dosya eksik okundu.");
                batch.remaining -= output.Length;
            }
            batch.Paths = roots.ToArray();
            return batch;
        }
        catch { batch.Dispose(); throw; }
    }

    private static void Fetch(IDataObject source, short format, int index, TYMED types, Stream output, long limit, long size = -1)
    {
        var request = new FORMATETC { cfFormat = format, dwAspect = DVASPECT.DVASPECT_CONTENT, lindex = index, tymed = types };
        source.GetData(ref request, out var medium);
        try
        {
            var buffer = new byte[65536];
            if (medium.tymed == TYMED.TYMED_HGLOBAL)
            {
                long available = checked((long)GlobalSize(medium.unionmember));
                long length = size < 0 ? available : size;
                if (length > available || length > limit) throw new InvalidDataException();
                var ptr = GlobalLock(medium.unionmember);
                if (ptr == 0) throw new IOException("Dosya belleği açılamadı.");
                try
                {
                    while (length > 0)
                    {
                        int n = (int)Math.Min(buffer.Length, length);
                        Marshal.Copy(ptr, buffer, 0, n);
                        output.Write(buffer, 0, n);
                        ptr += n; length -= n;
                    }
                }
                finally { GlobalUnlock(medium.unionmember); }
            }
            else if (medium.tymed == TYMED.TYMED_ISTREAM)
            {
                var stream = (IStream)Marshal.GetObjectForIUnknown(medium.unionmember);
                var read = Marshal.AllocHGlobal(4);
                try
                {
                    while (size < 0 || output.Position < size)
                    {
                        int wanted = size < 0 ? buffer.Length : (int)Math.Min(buffer.Length, size - output.Position);
                        Marshal.WriteInt32(read, 0);
                        stream.Read(buffer, wanted, read);
                        int n = Marshal.ReadInt32(read);
                        if (n == 0) break;
                        if (n < 0 || n > wanted || output.Position + n > limit) throw new InvalidDataException();
                        output.Write(buffer, 0, n);
                    }
                }
                finally { Marshal.FreeHGlobal(read); if (Marshal.IsComObject(stream)) Marshal.ReleaseComObject(stream); }
            }
            else throw new InvalidDataException("Desteklenmeyen dosya akışı.");
        }
        finally { ReleaseStgMedium(ref medium); }
    }
    public void Dispose()
    {
        try { if (Directory.Exists(root)) Directory.Delete(root, true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
    [DllImport("kernel32.dll")] private static extern nuint GlobalSize(nint handle);
    [DllImport("kernel32.dll")] private static extern nint GlobalLock(nint handle);
    [DllImport("kernel32.dll")] private static extern bool GlobalUnlock(nint handle);
    [DllImport("ole32.dll")] private static extern void ReleaseStgMedium(ref STGMEDIUM medium);
}
