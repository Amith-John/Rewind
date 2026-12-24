using System.ComponentModel;
using System.Runtime.InteropServices;
using Rewind.Core.Storage;

namespace Rewind.Core.Service;

/// <summary>Remembers the keys of encrypted backups on this PC, so automatic backups don't need the password.
/// Windows encrypts them for the signed-in person (DPAPI), so other accounts can't use them.</summary>
public sealed class KeyStore(string folder)
{
    /// <summary>True when a backup with this ID was encrypted, even if its key can't be read any more.</summary>
    public bool Knows(Guid id) => File.Exists(PathOf(id));

    public void Save(Guid id, BackupKey key)
    {
        Directory.CreateDirectory(folder);
        var path = PathOf(id);
        var temporary = path + ".tmp";
        using (var file = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            file.Write(Convert(key.Master, protect: true) ?? throw new Win32Exception("Windows couldn't protect the key for this backup."));
            file.Flush(flushToDisk: true);
        }
        File.Move(temporary, path, overwrite: true);
    }

    public BackupKey? Load(Guid id)
    {
        try { return Convert(File.ReadAllBytes(PathOf(id)), protect: false) is { Length: 32 } master ? new BackupKey(master) : null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>Remembers an unencrypted .rewind file as this PC's own. Several drives can hold a file of the same name.</summary>
    public void RememberOpen(Guid id)
    {
        Directory.CreateDirectory(folder);
        File.WriteAllBytes(Path.Combine(folder, $"{id:N}.open"), []);
    }

    public bool IsKnownOpen(Guid id) => File.Exists(Path.Combine(folder, $"{id:N}.open"));

    /// <summary>Remembers that the .rewind file at a path is encrypted, or no longer is.</summary>
    public void MarkFile(string path, bool isEncrypted)
    {
        if (!isEncrypted)
        {
            if (IsMarked(path)) File.Delete(MarkOf(path));
            return;
        }
        Directory.CreateDirectory(folder);
        File.WriteAllBytes(MarkOf(path), []);
    }

    public bool IsMarked(string path) => File.Exists(MarkOf(path));

    private string MarkOf(string path) => Path.Combine(folder, PieceCodec.NameOf(System.Text.Encoding.UTF8.GetBytes(Path.GetFullPath(path).ToUpperInvariant())) + ".file");

    private string PathOf(Guid id) => Path.Combine(folder, $"{id:N}.key");

    private static byte[]? Convert(byte[] data, bool protect)
    {
        const int neverAsk = 1;
        var pinned = GCHandle.Alloc(data, GCHandleType.Pinned);
        try
        {
            var input = new Blob { Length = data.Length, Data = pinned.AddrOfPinnedObject() };
            if (!(protect ? CryptProtectData(ref input, "Rewind", 0, 0, 0, neverAsk, out var output) : CryptUnprotectData(ref input, 0, 0, 0, 0, neverAsk, out output))) return null;
            try
            {
                var result = new byte[output.Length];
                Marshal.Copy(output.Data, result, 0, output.Length);
                return result;
            }
            finally { LocalFree(output.Data); }
        }
        finally { pinned.Free(); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Blob
    {
        public int Length;
        public nint Data;
    }

    [DllImport("crypt32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(ref Blob input, string description, nint entropy, nint reserved, nint prompt, int flags, out Blob output);

    [DllImport("crypt32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(ref Blob input, nint description, nint entropy, nint reserved, nint prompt, int flags, out Blob output);

    [DllImport("kernel32.dll")]
    private static extern nint LocalFree(nint memory);
}
