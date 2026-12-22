using Avalonia.Threading;
using Meows.Services;

namespace Meows.Tests;

/// <summary>
/// Lets a shell's background work come to its end before the test does. Work that was called off
/// still reports back to the UI thread, and when the test's application has gone by then, that
/// report makes a dispatcher on its own thread and the next test's application cannot start.
/// </summary>
internal static class ShellRest
{
    public static void WaitFor(BackgroundTaskService? background)
    {
        if (background is null)
            return;
        background.Dispose();
        for (var i = 0; i < 1000; i++)
        {
            Dispatcher.UIThread.RunJobs();
            if (background.RunningCount == 0)
                return;
            Thread.Sleep(5);
        }
        Assert.Fail("Background work was still running five seconds after the shell shut down.");
    }
}
