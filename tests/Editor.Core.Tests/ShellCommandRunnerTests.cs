using Editor.Core.Engine;
using Editor.Core.Models;

namespace Editor.Core.Tests;

public class ShellCommandRunnerTests
{
    [Fact]
    public async Task Filter_FeedsInputAndReturnsOutput()
    {
        var request = new ShellCommandRequest("sort", ShellCommandMode.Filter, 0, 1, "b\na\n", 0, null);
        var (output, error) = await ShellCommandRunner.RunAsync(request, TimeSpan.FromSeconds(20));
        Assert.Null(error);
        Assert.Equal("a\nb", output.Replace("\r\n", "\n").TrimEnd('\n'));
    }

    [Fact]
    public async Task Show_ReturnsOutputInTheWorkingDirectory()
    {
        var dir = Path.GetFullPath(Path.GetTempPath()).TrimEnd('\\');
        var request = new ShellCommandRequest("cd", ShellCommandMode.Show, 0, 0, null, 0, dir);
        var (output, error) = await ShellCommandRunner.RunAsync(request, TimeSpan.FromSeconds(20));
        Assert.Null(error);
        Assert.Equal(dir, output.Trim().TrimEnd('\\'), ignoreCase: true);
    }

    [Fact]
    public async Task Timeout_StopsTheCommand()
    {
        var request = new ShellCommandRequest("ping -n 30 127.0.0.1", ShellCommandMode.Show, 0, 0, null, 0, null);
        var (_, error) = await ShellCommandRunner.RunAsync(request, TimeSpan.FromSeconds(1));
        Assert.NotNull(error);
    }
}
