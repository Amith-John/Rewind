using Rewind.Core.Paths;

namespace Rewind.Core.Scan;

/// <summary>Decides what is not worth backing up: caches, temporary files and Windows' own folders.</summary>
public sealed class ExclusionRules
{
    private const string Profile = "%USERPROFILE%";
    private const string Local = @"%USERPROFILE%\AppData\Local";
    private const string AppData = @"%USERPROFILE%\AppData";
    private const string ProgramData = "%PROGRAMDATA%";

    private static readonly HashSet<string> CacheNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Cache", "Code Cache", "GPUCache", "CachedData", "CachedExtensionVSIXs", "Crashpad", "CrashDumps",
        "Crash Reports", "Temp", "TempState", "INetCache", "ShaderCache", "GrShaderCache", "DawnCache",
        "DawnGraphiteCache", "DawnWebGPUCache", "DXCache", "GLCache", "D3DSCache", "component_crx_cache", "npm-cache",
    };

    private static readonly string[] Folders =
    [
        Local + @"\Rewind", Local + @"\Microsoft\WindowsApps",
        // Downloaded AI models and driver installers: large, and fetched again when needed.
        Profile + @"\.cache\huggingface", ProgramData + @"\NVIDIA Corporation",
        Profile + @"\.nuget\packages", Profile + @"\.cargo\registry",
        ProgramData + @"\Rewind", ProgramData + @"\Microsoft", ProgramData + @"\Package Cache",
        ProgramData + @"\Packages", ProgramData + @"\USOShared", ProgramData + @"\USOPrivate",
        ProgramData + @"\SoftwareDistribution",
    ];

    // Windows' private area. The user's own fonts live inside it, so that one folder is kept.
    private const string WindowsArea = Local + @"\Microsoft\Windows";
    private const string FontsFolder = WindowsArea + @"\Fonts";

    public const string StartMenu = ProgramData + @"\Microsoft\Windows\Start Menu\Programs";

    private ExclusionRules() { }

    public static ExclusionRules Default() => new();

    public bool IsExcluded(string portablePath)
    {
        if (portablePath.StartsWith(Profile + @"\NTUSER.", StringComparison.OrdinalIgnoreCase)) return true;
        // Start menu entries are kept for apps that are copied whole. They sit deep inside an area that is otherwise skipped.
        if (PathTokens.IsSameOrInside(StartMenu, portablePath) && portablePath.Length > ProgramData.Length || PathTokens.IsSameOrInside(portablePath, StartMenu)) return false;
        if (Folders.Any(folder => PathTokens.IsSameOrInside(portablePath, folder))) return true;
        if (portablePath.Length > WindowsArea.Length
            && PathTokens.IsSameOrInside(portablePath, WindowsArea)
            && !PathTokens.IsSameOrInside(portablePath, FontsFolder)) return true;

        var root = PathTokens.IsSameOrInside(portablePath, AppData) ? AppData
            : PathTokens.IsSameOrInside(portablePath, ProgramData) ? ProgramData : null;
        return root is not null && portablePath[root.Length..].Split('\\').Any(CacheNames.Contains);
    }
}
