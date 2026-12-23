using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace Rewind.Core.Apps;

public record ProcessResult(int ExitCode, string Output);

public interface IProcessRunner
{
    /// <summary>Runs a program and waits. A program that doesn't exist gives exit code -1 and no output.</summary>
    ProcessResult Run(string exe, IReadOnlyList<string> args, CancellationToken cancel);
}

public sealed class ProcessRunner : IProcessRunner
{
    public ProcessResult Run(string exe, IReadOnlyList<string> args, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        var start = new ProcessStartInfo(exe, args)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };

        Process process;
        try { process = Process.Start(start)!; }
        catch (Win32Exception) { return new(-1, ""); }

        using (process)
        {
            // Nobody can answer a question, so a program that asks one must see the end of input
            process.StandardInput.Close();
            var output = process.StandardOutput.ReadToEndAsync(cancel);
            var errors = process.StandardError.ReadToEndAsync(cancel);
            try
            {
                Task.WhenAll(output, errors, process.WaitForExitAsync(cancel)).WaitAsync(cancel).GetAwaiter().GetResult();
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (Exception e) when (e is InvalidOperationException or Win32Exception or AggregateException) { }
                throw;
            }
            return new(process.ExitCode, output.Result);
        }
    }
}
