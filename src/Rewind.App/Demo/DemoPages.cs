using Rewind.App.ViewModels;
using Rewind.Core.Restore;

namespace Rewind.App.Demo;

/// <summary>Jumps straight to one page of the demo, for <c>--page</c>.</summary>
internal static class DemoPages
{
    public static async Task OpenAsync(MainViewModel main, string page, bool busy)
    {
        switch (page)
        {
            case "setup":
                await main.ShowSetupAsync(SetupMode.SetUp);
                var setup = (SetupViewModel)main.Current!;
                setup.Selected = setup.Choices.FirstOrDefault(c => c.Path == (busy ? @"C:\" : @"E:\"));
                await setup.Checking;
                break;
            case "encrypt":
                await main.ShowSetupAsync(SetupMode.SetUp);
                var fresh = (SetupViewModel)main.Current!;
                fresh.Selected = fresh.Choices.First(c => c.Path == @"F:\");
                await fresh.Checking;
                fresh.Encrypt = busy;
                break;
            case "open":
                await main.ShowSetupAsync(SetupMode.Restore);
                break;
            case "skipped":
                ((TimelineViewModel)main.Current!).ShowSkipped = true;
                break;
            case "settings":
                if (busy) _ = ((TimelineViewModel)main.Current!).BackUpCommand.ExecuteAsync();
                await main.ShowSetupAsync(SetupMode.Settings);
                if (busy) await Task.Delay(2500);
                break;
            case "timeline" or "files" or "preferences" or "restore" or "report":
                var timeline = (TimelineViewModel)main.Current!;
                timeline.SelectedTab = page switch { "files" => 1, "preferences" => 2, _ => 0 };
                if (page == "files")
                {
                    await timeline.Folders[0].ExpandAsync();
                    timeline.Folders[0].IsExpanded = true;
                }
                if (page == "timeline" && busy)
                {
                    _ = timeline.BackUpCommand.ExecuteAsync();
                    await Task.Delay(2500);
                }
                if (page is not ("restore" or "report")) break;

                await timeline.RestoreCommand.ExecuteAsync();
                var restore = (RestoreViewModel)main.Current!;
                restore.LicenceAccepted = page == "report" || busy;
                if (page == "report") await restore.RestoreCommand.ExecuteAsync();
                else if (busy) _ = restore.RestoreCommand.ExecuteAsync();
                break;
        }
    }
}
