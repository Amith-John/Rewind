using System.Diagnostics;
using Rewind.Core.Apps;

namespace Rewind.Core.Tests;

public class ProcessRunnerTests
{
    private readonly ProcessRunner _runner = new();

    [Fact]
    public void Output_is_read_as_utf8_and_arguments_with_spaces_survive()
    {
        using var temp = new TempFolder();
        var file = temp.File("two words.txt", "HWiNFO® 腾讯会议");

        var result = _runner.Run("cmd", ["/c", "type", file], default);

        Assert.Equal(new ProcessResult(0, "HWiNFO® 腾讯会议"), result);
    }

    [Fact]
    public void A_lot_of_error_output_does_not_deadlock()
    {
        using var temp = new TempFolder();
        temp.File("big.txt", new string('x', 1_000_000));
        var script = temp.File("noisy.cmd", "@type \"%~dp0big.txt\" 1>&2\r\n@echo done\r\n@exit /b 3\r\n");

        var result = _runner.Run("cmd", ["/c", script], default);

        Assert.Equal(3, result.ExitCode);
        Assert.Equal("done", result.Output.Trim());
    }

    [Fact]
    public void Missing_program_gives_minus_one_and_no_output() =>
        Assert.Equal(new ProcessResult(-1, ""), _runner.Run("rewind-no-such-program", [], default));

    [Fact]
    public void Cancelling_stops_the_program_and_its_children()
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        var watch = Stopwatch.StartNew();

        // ping is a child of cmd and holds the output pipe, so only killing the tree ends this early
        Assert.ThrowsAny<OperationCanceledException>(() => _runner.Run("cmd", ["/c", "ping", "-n", "30", "127.0.0.1"], cancel.Token));

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10));
    }
}
