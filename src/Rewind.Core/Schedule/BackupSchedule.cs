using System.Text;
using System.Xml.Linq;
using Rewind.Core.Apps;

namespace Rewind.Core.Schedule;

/// <summary>The "Rewind Backup" task in Windows Task Scheduler. It keeps the background app running, which makes the backups.</summary>
public sealed class BackupSchedule(IProcessRunner runner)
{
    public const string TaskName = "Rewind Backup";

    // Checks never come at exactly the same second. Without this, an hourly backup would slowly drift later.
    private static readonly TimeSpan Early = TimeSpan.FromMinutes(10);

    public static bool IsDue(DateTime? lastUtc, DateTime nowUtc, TimeSpan every) =>
        lastUtc is not { } last || last > nowUtc || nowUtc - last >= every - Early;

    public static string TaskXml(string exePath, string userSid)
    {
        XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
        XElement E(string name, params object[] content) => new(ns + name, content);

        // Task Scheduler rejects trigger elements that are out of the schema's order.
        var task = E("Task", new XAttribute("version", "1.2"),
            E("Triggers",
                E("LogonTrigger",
                    E("Enabled", true),
                    E("UserId", userSid),
                    E("Delay", "PT1M")),
                // Starts it again if it stopped. While it runs, Windows ignores this.
                E("TimeTrigger",
                    E("Enabled", true),
                    E("StartBoundary", "2020-01-01T00:00:00"),
                    E("Repetition",
                        E("Interval", "PT1H"),
                        E("StopAtDurationEnd", false)))),
            E("Principals",
                E("Principal", new XAttribute("id", "Author"),
                    E("UserId", userSid),
                    E("LogonType", "InteractiveToken"),
                    E("RunLevel", "HighestAvailable"))),
            E("Settings",
                E("MultipleInstancesPolicy", "IgnoreNew"),
                E("DisallowStartIfOnBatteries", false),
                E("StopIfGoingOnBatteries", false),
                E("StartWhenAvailable", true),
                E("Enabled", true),
                E("Hidden", false),
                // No time limit: a first backup can take many hours.
                E("ExecutionTimeLimit", "PT0S"),
                E("Priority", 7)),
            E("Actions", new XAttribute("Context", "Author"),
                E("Exec",
                    E("Command", exePath),
                    E("Arguments", "--background"))));

        // XDocument.ToString() leaves out the declaration.
        return "<?xml version=\"1.0\" encoding=\"UTF-16\"?>" + Environment.NewLine + new XDocument(task);
    }

    public void Register(string exePath, string userSid)
    {
        var file = Path.Combine(Path.GetTempPath(), $"rewind-task-{Guid.NewGuid():N}.xml");
        try
        {
            var xml = TaskXml(exePath, userSid);
            File.WriteAllText(file, xml, Encoding.Unicode);
            // The task runs as administrator, so nothing else may change the file before Windows has read it:
            // hold it open without sharing writes, then check it is still what was written.
            using var held = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var reader = new StreamReader(held, Encoding.Unicode);
            if (reader.ReadToEnd() != xml) throw new InvalidOperationException("Windows didn't accept the backup schedule.");
            if (Schtasks("/Create", "/TN", TaskName, "/XML", file, "/F") != 0)
                throw new InvalidOperationException("Windows didn't accept the backup schedule.");
        }
        finally { File.Delete(file); }
    }

    /// <summary>Starts the background app now instead of at the next sign-in. It isn't worth failing over.</summary>
    public void StartNow() => Schtasks("/Run", "/TN", TaskName);

    public void Remove()
    {
        // schtasks words its errors in the Windows language, so ask whether the task is there instead of reading them.
        if (Schtasks("/Delete", "/TN", TaskName, "/F") != 0 && Schtasks("/Query", "/TN", TaskName) == 0)
            throw new InvalidOperationException("Windows didn't remove the backup schedule.");
    }

    private int Schtasks(params string[] args) => runner.Run(Path.Combine(Environment.SystemDirectory, "schtasks.exe"), args, CancellationToken.None).ExitCode;
}
