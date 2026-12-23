using Rewind.Core.Service;

namespace Rewind.App.Shell;

/// <summary>The extra folders as the backup itself knows them.</summary>
internal sealed class ServiceFolderMemory(RewindService service) : IFolderMemory
{
    public IReadOnlyList<string> Load() => service.ExtraFolders;
    public void Save(IReadOnlyList<string> folders) { } // Set-up has already saved them.
}

/// <summary>For demo mode, which writes nothing.</summary>
internal sealed class ForgetfulFolderMemory : IFolderMemory
{
    private IReadOnlyList<string> _folders = [];

    public IReadOnlyList<string> Load() => _folders;
    public void Save(IReadOnlyList<string> folders) => _folders = folders;
}
