using Rewind.App.Mvvm;

namespace Rewind.App.ViewModels;

public sealed class WelcomeViewModel : PageViewModel
{
    public WelcomeViewModel(MainViewModel main) : base(main)
    {
        Unfinished = new UnfinishedViewModel(main);
        SetUpCommand = new AsyncCommand(() => main.ShowSetupAsync(SetupMode.SetUp));
        RestoreCommand = new AsyncCommand(() => main.ShowSetupAsync(SetupMode.Restore));
    }

    public UnfinishedViewModel Unfinished { get; }
    public AsyncCommand SetUpCommand { get; }
    public AsyncCommand RestoreCommand { get; }

    public override Task LoadAsync() => Unfinished.LoadAsync();
}
