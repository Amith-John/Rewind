using System.Management;
using System.Runtime.InteropServices;

namespace Rewind.Core.Backup;

/// <summary>Where files are read from during a backup.</summary>
public interface IShadowCopy : IDisposable
{
    string Map(string livePath);
}

/// <summary>Reads files directly, used when Windows can't make a shadow copy.</summary>
public sealed class LiveFiles : IShadowCopy
{
    public string Map(string livePath) => livePath;
    public void Dispose() { }
}

/// <summary>A frozen copy of one drive made by Windows, so files in use can be read consistently.</summary>
public sealed class VssShadowCopy : IShadowCopy
{
    private readonly ManagementObject _copy;
    private readonly string _device;

    private VssShadowCopy(ManagementObject copy, string volume)
    {
        _copy = copy;
        _device = (string)copy["DeviceObject"];
        Volume = volume;
    }

    /// <summary>For example "C:\".</summary>
    public string Volume { get; }

    /// <summary>Returns null when Windows refuses, for example without administrator rights.</summary>
    public static VssShadowCopy? TryCreate(string volume)
    {
        try
        {
            using var type = new ManagementClass(@"root\cimv2", "Win32_ShadowCopy", null);
            using var input = type.GetMethodParameters("Create");
            input["Volume"] = volume;
            input["Context"] = "ClientAccessible";
            using var result = type.InvokeMethod("Create", input, null);
            if ((uint)result["ReturnValue"] != 0) return null;
            var copy = new ManagementObject(@"root\cimv2", $"Win32_ShadowCopy.ID='{(string)result["ShadowID"]}'", null);
            copy.Get();
            return new VssShadowCopy(copy, volume);
        }
        catch (Exception e) when (e is ManagementException or UnauthorizedAccessException or COMException) { return null; }
    }

    public string Map(string livePath) => _device + "\\" + livePath[Volume.Length..];

    public void Dispose()
    {
        // Deletes only the copy made above.
        try { _copy.Delete(); }
        catch (Exception e) when (e is ManagementException or UnauthorizedAccessException or COMException) { }
        _copy.Dispose();
    }
}

/// <summary>Shadow copies for every drive that is being backed up, falling back to live files per drive.</summary>
public sealed class ShadowCopies : IShadowCopy
{
    private readonly Dictionary<string, VssShadowCopy> _byVolume = new(StringComparer.OrdinalIgnoreCase);

    public ShadowCopies(IEnumerable<string> roots)
    {
        foreach (var volume in roots.Select(root => Path.GetPathRoot(root)!).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (volume is { Length: 3 } && VssShadowCopy.TryCreate(volume) is { } copy) _byVolume[volume] = copy;
        }
    }

    public string Map(string livePath) =>
        _byVolume.TryGetValue(Path.GetPathRoot(livePath)!, out var copy) ? copy.Map(livePath) : livePath;

    public void Dispose()
    {
        foreach (var copy in _byVolume.Values) copy.Dispose();
    }
}
