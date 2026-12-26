using System.Security.AccessControl;
using System.Security.Principal;
using Rewind.Core.Service;

namespace Rewind.Core.Tests;

public sealed class BackgroundSignalTests
{
    private readonly string _name = "Rewind.Tests." + Guid.NewGuid().ToString("N");

    [Fact]
    public void The_window_can_ask_for_a_backup_again_and_again()
    {
        var window = new BackgroundSignal(_name);
        Assert.Equal(BackgroundState.NotRunning, window.State());
        Assert.False(window.AskForBackup());
        using var asked = new SemaphoreSlim(0);
        using (new BackgroundSignal(_name).Claim(() => { }, () => asked.Release()))
        {
            Assert.Equal(BackgroundState.Ready, window.State());
            for (var i = 0; i < 3; i++)
            {
                Assert.True(window.AskForBackup());
                Assert.True(asked.Wait(5000));
            }
        }
        Assert.False(window.AskForBackup());
    }

    [Fact]
    public void An_older_one_that_does_not_understand_is_noticed()
    {
        using var older = new Mutex(false, $@"Local\{_name}");
        Assert.Equal(BackgroundState.Older, new BackgroundSignal(_name).State());
        Assert.False(new BackgroundSignal(_name).AskForBackup());
    }

    [Fact]
    public void Only_this_person_and_windows_may_use_the_signals()
    {
        using var claim = new BackgroundSignal(_name).Claim(() => { }, () => { });
        using var ask = EventWaitHandleAcl.OpenExisting($@"Local\{_name}.BackUpNow", EventWaitHandleRights.ReadPermissions);
        var rules = ask.GetAccessControl().GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<EventWaitHandleAccessRule>().ToList();
        var me = WindowsIdentity.GetCurrent().User!;
        Assert.Equal(new[] { me.Value, "S-1-5-18", "S-1-5-32-544" }.Order(), rules.Select(rule => rule.IdentityReference.Value).Order());
        var mine = rules.Single(rule => rule.IdentityReference == me).EventWaitHandleRights;
        Assert.False(mine.HasFlag(EventWaitHandleRights.ChangePermissions) || mine.HasFlag(EventWaitHandleRights.TakeOwnership) || mine.HasFlag(EventWaitHandleRights.Delete));
    }
}
