using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Rewind.Core.Restore;

internal enum ItemKind { Missing, File, Folder, Link }

internal sealed class InUseException(Exception? inner = null) : IOException("In use by another app", inner);

/// <summary>Careful file operations shared by restoring and undoing.</summary>
internal static partial class SafeFiles
{
    private const string TemporaryEnding = ".rewind-tmp";
    private const int LongestName = 255;
    private const FileAttributes Restorable = FileAttributes.ReadOnly | FileAttributes.Hidden | FileAttributes.System
        | FileAttributes.Archive | FileAttributes.NotContentIndexed;

    /// <summary>Throws when Windows won't say, so "not allowed to look" is never mistaken for "nothing there".</summary>
    public static ItemKind KindOf(string path)
    {
        FileAttributes attributes;
        try { attributes = File.GetAttributes(path); }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return ItemKind.Missing; }
        if (attributes.HasFlag(FileAttributes.ReparsePoint) && LeadsElsewhere(path)) return ItemKind.Link;
        return attributes.HasFlag(FileAttributes.Directory) ? ItemKind.Folder : ItemKind.File;
    }

    /// <summary>FAT drives round times to 2 seconds.</summary>
    public static bool SameTime(DateTime a, DateTime b) => (a - b).Duration() <= TimeSpan.FromSeconds(2);

    public static bool IsOutOfSpace(Exception e) => e is IOException && (e.HResult & 0xFFFF) is 112 or 39;

    public static bool IsInUse(Exception e) => e is InUseException || (e is IOException && (e.HResult & 0xFFFF) is 32 or 33 or 1224);

    /// <summary>Where a file is built before it takes its place: beside the target, so the last step is a rename.</summary>
    public static string TemporaryFor(string target)
    {
        var name = Path.GetFileName(target);
        if (name.Length + TemporaryEnding.Length > LongestName)
        {
            var hash = Convert.ToHexStringLower(SHA256.HashData(MemoryMarshal.AsBytes(name.AsSpan())))[..16];
            name = name[..(LongestName - TemporaryEnding.Length - hash.Length)] + hash;
        }
        return Path.Join(Path.GetDirectoryName(target), name + TemporaryEnding);
    }

    /// <summary>Sets only the attributes a backup may bring back.</summary>
    public static void SetAttributes(string path, FileAttributes attributes)
    {
        attributes &= Restorable;
        File.SetAttributes(path, attributes == 0 ? FileAttributes.Normal : attributes);
    }

    /// <summary>Waits about a second for other apps to let go of a file, then gives up with <see cref="InUseException"/>.</summary>
    public static void WhenFree(Action action, CancellationToken cancel = default)
    {
        for (var attempt = 1; ; attempt++)
        {
            try { action(); return; }
            catch (IOException e) when (IsInUse(e))
            {
                if (attempt == 6) throw e as InUseException ?? new InUseException(e);
            }
            cancel.WaitHandle.WaitOne(200);
            cancel.ThrowIfCancellationRequested();
        }
    }

    /// <summary>Puts a finished temporary file in place in one step. The target stays as it was if that fails.</summary>
    /// <param name="overwrite">False refuses to replace a file that appeared in the meantime.</param>
    public static void Replace(string temporary, string target, bool overwrite)
    {
        var attributes = File.GetAttributes(temporary);
        if (!overwrite) File.Move(temporary, target);
        else ChangingReadOnly(target, () => File.Move(temporary, target, overwrite: true));

        // Renaming switches the archive flag on. The file is safely in place by now, so failing here doesn't matter.
        if (attributes.HasFlag(FileAttributes.Archive)) return;
        try { SetAttributes(target, attributes); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    public static void Delete(string file) => ChangingReadOnly(file, () => File.Delete(file));

    /// <summary>For cleaning up after a failure, where a second error would hide the first.</summary>
    public static void TryDelete(string file)
    {
        try { if (KindOf(file) != ItemKind.Missing) WhenFree(() => Delete(file)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    // Windows won't replace or delete a read-only file.
    private static void ChangingReadOnly(string file, Action action)
    {
        var attributes = File.GetAttributes(file);
        var isReadOnly = attributes.HasFlag(FileAttributes.ReadOnly);
        if (isReadOnly) SetAttributes(file, attributes & ~FileAttributes.ReadOnly);
        try { action(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Windows reports a file that is open elsewhere as "access denied" here, so look closer.
            var inUse = IsInUse(e) || IsHeldOpen(file);
            if (isReadOnly) SetAttributes(file, attributes);
            if (inUse) throw new InUseException(e);
            throw;
        }
    }

    private static bool IsHeldOpen(string file)
    {
        try
        {
            using var _ = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            return false;
        }
        catch (IOException e) { return IsInUse(e); }
        catch (UnauthorizedAccessException) { return false; }
    }

    /// <summary>Makes sure a file's contents have really reached the disk.</summary>
    public static void Flush(string file)
    {
        using var handle = File.OpenHandle(file, FileMode.Open, FileAccess.Write, FileShare.Read);
        RandomAccess.FlushToDisk(handle);
    }

    /// <summary>Keeps a file private if it was: a replacement would otherwise only get its folder's permissions.</summary>
    public static void CopySpecialPermissions(string from, string to)
    {
        try
        {
            var current = new FileInfo(Extended(from)).GetAccessControl(AccessControlSections.Access);
            var hasOwnRules = current.GetAccessRules(true, false, typeof(System.Security.Principal.SecurityIdentifier)).Count > 0;
            if (!current.AreAccessRulesProtected && !hasOwnRules) return;
            var copy = new FileSecurity();
            copy.SetSecurityDescriptorBinaryForm(current.GetSecurityDescriptorBinaryForm(), AccessControlSections.Access);
            new FileInfo(Extended(to)).SetAccessControl(copy);
        }
        // Some drives have no permissions at all.
        catch (Exception e) when (e is IOException or SystemException) { }
    }

    /// <summary>Makes a folder link. Unlike a symbolic link this needs no administrator rights.</summary>
    public static void CreateJunction(string path, string target)
    {
        var real = Encoding.Unicode.GetBytes(@"\??\" + target);
        var shown = Encoding.Unicode.GetBytes(target);
        // Layout: tag, length of what follows, reserved, then offset and length of both names, then the names.
        var data = new byte[16 + real.Length + 2 + shown.Length + 2];
        BinaryPrimitives.WriteUInt32LittleEndian(data, MountPointTag);
        WriteShort(4, data.Length - 8);
        WriteShort(10, real.Length);
        WriteShort(12, real.Length + 2);
        WriteShort(14, shown.Length);
        real.CopyTo(data, 16);
        shown.CopyTo(data, 16 + real.Length + 2);

        Directory.CreateDirectory(path);
        try
        {
            using var folder = CreateFile(Extended(path), GenericWrite, FileShare.ReadWrite, 0, FileMode.Open, OpenFolder | OpenLinkItself, 0);
            if (folder.IsInvalid || !DeviceIoControl(folder, SetReparsePoint, data, data.Length, 0, 0, out _, 0))
                throw new IOException("The link couldn't be created.", new Win32Exception());
        }
        catch
        {
            Directory.Delete(path);
            throw;
        }

        void WriteShort(int at, int value) => BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(at), checked((ushort)value));
    }

    /// <summary>Removes a link, never what it points to.</summary>
    public static void DeleteLink(string path)
    {
        if (File.GetAttributes(path).HasFlag(FileAttributes.Directory)) Directory.Delete(path, recursive: false);
        else File.Delete(path);
    }

    // OneDrive marks its files with reparse points too. Only this bit means "the real thing is somewhere else".
    private static bool LeadsElsewhere(string path)
    {
        using var item = CreateFile(Extended(path), 0, FileShare.ReadWrite | FileShare.Delete, 0, FileMode.Open, OpenFolder | OpenLinkItself, 0);
        if (item.IsInvalid || !GetFileInformationByHandleEx(item, FileAttributeTagInfo, out var info, 8))
            throw new IOException("Windows couldn't read this item.", new Win32Exception());
        return (info.Tag & 0x20000000) != 0;
    }

    /// <summary>The form Windows needs for paths over 260 characters.</summary>
    private static string Extended(string path) =>
        path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path
        : path.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC" + path[1..]
        : @"\\?\" + path;

    private const uint MountPointTag = 0xA0000003;
    private const uint GenericWrite = 0x40000000;
    private const uint OpenFolder = 0x02000000;
    private const uint OpenLinkItself = 0x00200000;
    private const uint SetReparsePoint = 0x000900A4;
    private const int FileAttributeTagInfo = 9;

    [StructLayout(LayoutKind.Sequential)]
    private struct TagInfo
    {
        public uint Attributes;
        public uint Tag;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFile(string path, uint access, FileShare share, nint security, FileMode mode, uint flags, nint template);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetFileInformationByHandleEx(SafeFileHandle file, int kind, out TagInfo info, int size);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeviceIoControl(SafeFileHandle file, uint code, byte[] input, int inputSize, nint output, int outputSize, out int returned, nint overlapped);
}
