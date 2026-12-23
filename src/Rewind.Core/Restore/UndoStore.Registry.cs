using Rewind.Core.Settings;

namespace Rewind.Core.Restore;

public sealed partial class UndoStore
{
    /// <summary>Where "HKCU" is. Tests put a throwaway key here.</summary>
    internal RegistryAccess RegistryRoot { get; init; } = RegistryAccess.ThisPc;

    /// <summary>
    /// Call before a registry key, such as "HKCU\Software\Valve", is changed. The first call per key wins.
    /// For a main key such as "HKCU\Software" only its direct values are kept, so call this for each key below it too.
    /// </summary>
    public void SaveRegistry(string keyPath) => new RegistryUndo(Folder, RegistryRoot).Save(keyPath);

    partial void UndoRegistry() => new RegistryUndo(Folder, RegistryRoot).PutBackAll();
}
