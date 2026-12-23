using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace Rewind.Core.Settings;

/// <summary>
/// Reads and writes registry values as raw bytes, so every kind survives exactly; .NET's own classes reshape some.
/// Registry links are never followed, and only the user's own part (HKCU) can be written.
/// </summary>
/// <param name="userRoot">Tests pass a throwaway key below HKCU that stands in for HKCU itself.</param>
internal sealed partial class RegistryAccess(string? userRoot = null)
{
    public const string LinkValue = "SymbolicLinkValue";
    public const RegistryValueKind LinkKind = (RegistryValueKind)6;

    private const int Missing = 2, PathMissing = 3, Denied = 5, MoreData = 234, NoMoreItems = 259, KeyDeleted = 1018;
    private const uint Read = 0x20019, ReadWrite = 0x2001F, View64 = 0x100, OpenLink = 0x8;
    private const int MaxValueName = 16_384, MaxKeyName = 256;

    public static RegistryAccess ThisPc { get; } = new();

    /// <summary>Null when the key doesn't exist. Opening for writing creates it.</summary>
    public SafeRegistryHandle? Open(string path, bool write = false)
    {
        var parts = path.Split('\\');
        var isUser = parts[0] == "HKCU";
        if (!isUser && (write || parts[0] != "HKLM")) throw new UnauthorizedAccessException($"Rewind doesn't use {path}.");

        IEnumerable<string> names = isUser && userRoot is not null ? userRoot.Split('\\').Concat(parts.Skip(1)) : parts.Skip(1);
        var key = new SafeRegistryHandle(unchecked((int)(isUser ? 0x80000001 : 0x80000002)), ownsHandle: false);
        // One step at a time, because Windows only reports a link when it is the last step.
        foreach (var name in names)
        {
            using var parent = key;
            var next = OpenChild(parent, name, write);
            if (next is null && write) next = CreateChild(parent, name);
            if (next is null) return null;
            key = next;
        }
        return key;
    }

    private static SafeRegistryHandle? OpenChild(SafeRegistryHandle parent, string name, bool write = false)
    {
        CheckName(name);
        // Keys on the way down may be readable only, so ask for writing just where it is possible.
        var code = RegOpenKeyExW(parent, name, OpenLink, (write ? ReadWrite : Read) | View64, out var key);
        if (code == Denied && write) code = RegOpenKeyExW(parent, name, OpenLink, Read | View64, out key);
        if (code is Missing or PathMissing or KeyDeleted) return null;
        Check(code);
        uint size = 0;
        if (RegQueryValueExW(key, LinkValue, 0, out var kind, 0, ref size) == 0 && kind == (uint)LinkKind)
        {
            key.Dispose();
            throw new IOException($"{name} only points to another place in the registry.");
        }
        return key;
    }

    private static SafeRegistryHandle CreateChild(SafeRegistryHandle parent, string name)
    {
        Check(RegCreateKeyExW(parent, name, 0, null, 0, ReadWrite | View64, 0, out var key, out _));
        return key;
    }

    /// <summary>Visits a key and everything below it, parents first. False when the key doesn't exist.</summary>
    /// <param name="enter">Decides whether a key, and so everything below it, is visited.</param>
    /// <param name="unreadable">Gets subkeys that can't be read. When the first key can't be read this throws instead.</param>
    public bool Walk(string path, Func<string, bool> enter, Action<RegistryKeyDump> found, Action<string> unreadable)
    {
        if (!enter(path)) return false;
        using var top = Open(path);
        if (top is null) return false;
        Visit(top, path, ReadValues(top), SubkeyNames(top));
        return true;

        void Visit(SafeRegistryHandle key, string at, List<RegistryValueDump> values, List<string> names)
        {
            found(new RegistryKeyDump(at, values));
            foreach (var name in names)
            {
                var childPath = $@"{at}\{name}";
                if (!enter(childPath)) continue;
                SafeRegistryHandle? child = null;
                try
                {
                    List<RegistryValueDump> childValues;
                    List<string> childNames;
                    try
                    {
                        child = OpenChild(key, name);
                        if (child is null) continue;
                        childValues = ReadValues(child);
                        childNames = SubkeyNames(child);
                    }
                    catch (Exception e) when (IsRefusal(e))
                    {
                        unreadable(childPath);
                        continue;
                    }
                    Visit(child, childPath, childValues, childNames);
                }
                finally { child?.Dispose(); }
            }
        }
    }

    public static bool IsRefusal(Exception e) => e is IOException or UnauthorizedAccessException;

    /// <summary>Data is the raw bytes in base64.</summary>
    public List<RegistryValueDump> ReadValues(SafeRegistryHandle key)
    {
        // Numbering shifts when a program changes the key meanwhile, so read again if that happened.
        for (var attempt = 0; ; attempt++)
        {
            var before = LastWrite(key);
            var values = ReadValuesOnce(key);
            if (attempt == 3 || LastWrite(key) == before) return values;
        }
    }

    private static unsafe List<RegistryValueDump> ReadValuesOnce(SafeRegistryHandle key)
    {
        var values = new List<RegistryValueDump>();
        var name = stackalloc char[MaxValueName];
        var data = new byte[512];
        for (uint index = 0; ;)
        {
            uint nameLength = MaxValueName, size = (uint)data.Length, kind;
            int code;
            fixed (byte* bytes = data) code = RegEnumValueW(key, index, name, ref nameLength, 0, out kind, bytes, ref size);
            if (code == NoMoreItems) return values;
            if (code == MoreData)
            {
                data = new byte[Math.Max(size, data.Length * 2L)];
                continue;
            }
            Check(code);
            values.Add(new RegistryValueDump(new string(name, 0, (int)nameLength), ToKind(kind), Convert.ToBase64String(data, 0, (int)size)));
            index++;
        }
    }

    public unsafe List<string> SubkeyNames(SafeRegistryHandle key)
    {
        var names = new List<string>();
        var name = stackalloc char[MaxKeyName];
        for (uint index = 0; ; index++)
        {
            uint length = MaxKeyName;
            var code = RegEnumKeyExW(key, index, name, ref length, 0, 0, 0, 0);
            if (code == NoMoreItems) return names;
            Check(code);
            names.Add(new string(name, 0, (int)length));
        }
    }

    public unsafe void SetValue(SafeRegistryHandle key, RegistryValueDump value)
    {
        CheckName(value.Name);
        var data = Convert.FromBase64String(value.Data);
        fixed (byte* bytes = data) Check(RegSetValueExW(key, value.Name, 0, FromKind(value.Kind), bytes, (uint)data.Length));
    }

    public void DeleteValue(SafeRegistryHandle key, string name)
    {
        CheckName(name);
        var code = RegDeleteValueW(key, name);
        if (code != Missing) Check(code);
    }

    /// <summary>Deletes a key and everything below it. A link inside stops that branch from being deleted.</summary>
    public void DeleteTree(string path, Action<string, Exception> failed)
    {
        var cut = path.LastIndexOf('\\');
        if (cut < 0 || !path.StartsWith(@"HKCU\", StringComparison.Ordinal)) throw new UnauthorizedAccessException($"Rewind doesn't delete {path}.");
        using var parent = Open(path[..cut]);
        if (parent is not null) DeleteChild(parent, path[(cut + 1)..], path, failed);
    }

    private void DeleteChild(SafeRegistryHandle parent, string name, string path, Action<string, Exception> failed)
    {
        try
        {
            using (var key = OpenChild(parent, name))
            {
                if (key is null) return;
                foreach (var child in SubkeyNames(key)) DeleteChild(key, child, $@"{path}\{child}", failed);
            }
            // Windows refuses this while the key still has subkeys.
            var code = RegDeleteKeyExW(parent, name, View64, 0);
            if (code != Missing) Check(code);
        }
        catch (Exception e) when (IsRefusal(e)) { failed(path, e); }
    }

    // .NET numbers "none" as -1 and "unknown" as 0, while Windows numbers "none" as 0. Swapping the two loses nothing.
    private static RegistryValueKind ToKind(uint kind) => kind switch
    {
        0 => RegistryValueKind.None,
        uint.MaxValue => RegistryValueKind.Unknown,
        _ => (RegistryValueKind)unchecked((int)kind),
    };

    private static uint FromKind(RegistryValueKind kind) => kind switch
    {
        RegistryValueKind.None => 0,
        RegistryValueKind.Unknown => uint.MaxValue,
        _ => unchecked((uint)kind),
    };

    // Windows would cut the name short at the null and use a different key or value.
    private static void CheckName(string name)
    {
        if (name.Contains('\0')) throw new IOException("A hidden registry name can't be used.");
    }

    private static void Check(int code)
    {
        if (code == 0) return;
        var message = new Win32Exception(code).Message;
        throw code == Denied ? new UnauthorizedAccessException(message) : new IOException(message);
    }

    private static long LastWrite(SafeRegistryHandle key)
    {
        Check(RegQueryInfoKeyW(key, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, out var time));
        return time;
    }

    [LibraryImport("advapi32", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int RegOpenKeyExW(SafeRegistryHandle key, string name, uint options, uint access, out SafeRegistryHandle result);

    [LibraryImport("advapi32", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int RegCreateKeyExW(SafeRegistryHandle key, string name, uint reserved, string? type, uint options, uint access,
        nint security, out SafeRegistryHandle result, out uint disposition);

    [LibraryImport("advapi32", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int RegQueryValueExW(SafeRegistryHandle key, string name, nint reserved, out uint kind, nint data, ref uint size);

    [LibraryImport("advapi32")]
    private static unsafe partial int RegEnumValueW(SafeRegistryHandle key, uint index, char* name, ref uint nameLength, nint reserved,
        out uint kind, byte* data, ref uint size);

    [LibraryImport("advapi32")]
    private static unsafe partial int RegEnumKeyExW(SafeRegistryHandle key, uint index, char* name, ref uint nameLength, nint reserved,
        nint type, nint typeLength, nint lastWrite);

    [LibraryImport("advapi32")]
    private static partial int RegQueryInfoKeyW(SafeRegistryHandle key, nint type, nint typeLength, nint reserved, nint subkeys, nint maxSubkey,
        nint maxType, nint values, nint maxName, nint maxData, nint security, out long lastWrite);

    [LibraryImport("advapi32", StringMarshalling = StringMarshalling.Utf16)]
    private static unsafe partial int RegSetValueExW(SafeRegistryHandle key, string name, uint reserved, uint kind, byte* data, uint size);

    [LibraryImport("advapi32", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int RegDeleteValueW(SafeRegistryHandle key, string name);

    [LibraryImport("advapi32", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int RegDeleteKeyExW(SafeRegistryHandle key, string name, uint access, uint reserved);
}
