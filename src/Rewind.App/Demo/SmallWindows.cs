using System.Windows;
using Rewind.App.Shell;

namespace Rewind.App.Demo;

/// <summary>The small windows on their own, for <c>--page</c>.</summary>
internal static class SmallWindows
{
    public static Window? Make(string page) => page switch
    {
        "prompt" => PromptWindow.ForBackup(@"E:\", TimeSpan.FromSeconds(60)),
        "failed" => PromptWindow.ForFailure("The backup drive was disconnected. Your earlier backups are safe."),
        "password" => new PasswordWindow("Save as a file", "All your backups go into this one file. Next time, choose the same file and only the changes are added.", true, true)
            .With(window => window.Encrypt.IsChecked = true),
        "recovery" => new RecoveryWindow("7K2M-QX9D-4HTV-B6NE-0RWP-J3GA-5YCS-8ZF1"),
        _ => null,
    };

    private static T With<T>(this T item, Action<T> change)
    {
        change(item);
        return item;
    }
}
