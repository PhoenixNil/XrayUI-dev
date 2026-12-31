using XrayUI.Services;

namespace XrayUI.Tests
{
    public class TunCommandRunnerTests
    {
        [Theory]
        [InlineData(7)]
        [InlineData(-1)]
        public void Run_EarlierFailureSurvivesLaterSuccess(int failedExitCode)
        {
            List<string> log = [];
            var cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");
            var succeeded = TunCommandRunner.Run(
                [$"{cmd} /d /c exit /b {failedExitCode}", "echo continued-after-failure"], false, log.Add);

            Assert.False(succeeded);
            Assert.Contains(log, line => line.Contains("continued-after-failure"));
            Assert.Contains(log, line => line.Contains($"exit={failedExitCode}"));
        }

        [Fact]
        public void Run_CapturesBothStreamsBeyondPipeCapacity()
        {
            List<string> log = [];
            var succeeded = TunCommandRunner.Run(
            [
                "for /L %i in (1,1,2500) do @(echo stdout-%i & echo stderr-%i 1>&2)",
            ], false, log.Add);

            Assert.True(succeeded);
            Assert.Contains(log, line => line.Contains("stdout-2500"));
            Assert.Contains(log, line => line.Contains("stderr-2500"));
            Assert.True(log.Sum(line => line.Length) > 32 * 1024);
        }

        [Fact]
        public async Task Run_TimeoutTerminatesTheCommandAndItsChild()
        {
            // ping holds its redirected output file open while it runs, so the file stays locked
            // if only the cmd.exe above it is killed. Not PowerShell: on a cold CI runner its
            // startup alone can outlast the five-second timeout.
            var outputPath = Path.Combine(Path.GetTempPath(), $"XrayUI-TunCommand-{Guid.NewGuid():N}.txt");
            var ping = Path.Combine(Environment.SystemDirectory, "ping.exe");
            var run = Task.Run(() => TunCommandRunner.Run(
                [$"{ping} -n 30 127.0.0.1 > \"{outputPath}\""], false, _ => { }),
                TestContext.Current.CancellationToken);

            Assert.True(await WaitUntilAsync(() => IsLocked(outputPath)), "The child never started.");
            Assert.False(await run.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
            Assert.True(await WaitUntilAsync(() => !IsLocked(outputPath)), "The child outlived the timeout.");
            File.Delete(outputPath);
        }

        [Fact]
        public async Task Run_ShutdownCleanupDoesNotNeedTheCallingDispatcher()
        {
            var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var thread = new Thread(() =>
            {
                SynchronizationContext.SetSynchronizationContext(new UnpumpedContext());
                try
                {
                    completion.SetResult(TunCommandRunner.Run(["echo shutdown-cleanup"], false, _ => { }));
                }
                catch (Exception ex)
                {
                    completion.SetException(ex);
                }
            }) { IsBackground = true };
            thread.Start();

            Assert.True(await completion.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        }

        private sealed class UnpumpedContext : SynchronizationContext
        {
            public override void Post(SendOrPostCallback callback, object? state) { }
        }

        private static async Task<bool> WaitUntilAsync(Func<bool> condition)
        {
            var deadline = DateTime.UtcNow.AddSeconds(4);
            while (!condition())
            {
                if (DateTime.UtcNow >= deadline)
                    return false;
                await Task.Delay(20, TestContext.Current.CancellationToken);
            }
            return true;
        }

        private static bool IsLocked(string path)
        {
            if (!File.Exists(path))
                return false;
            try
            {
                using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
                return false;
            }
            catch (IOException)
            {
                return true;
            }
        }
    }
}
