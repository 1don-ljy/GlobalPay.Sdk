using System.Diagnostics;
using GlobalPay.Samples;
using Xunit;

namespace GlobalPay.UnitTests;

public sealed class MomoDecisionProcessTests
{
    [Theory]
    [InlineData("Capture", "Cancel")]
    [InlineData("Capture", "Capture")]
    public async Task OneSenderAndNoResendAfterCrashDuringConfirmation(string first, string second)
    {
        string db = Path.Combine(Path.GetTempPath(), $"gp-decision-{Guid.NewGuid():N}.db");
        try
        {
            new SqliteMomoConfirmationStore(db).Initialize();
            string blocked;
            await using (var a = new Worker(db))
            await using (var b = new Worker(db))
            {
                // Both independent processes obtained their own authorized query before either could claim.
                await Task.WhenAll(a.Ready(), b.Ready());
                var outcomes = await Task.WhenAll(a.Submit(first), b.Submit(second));
                Assert.Single(outcomes, item => item == "sent");
                int winner = Array.IndexOf(outcomes, "sent");
                blocked = "blocked decision-" + (winner == 0 ? first : second) + " Pending";
                Assert.Equal(blocked, outcomes[1 - winner]);
                // Dispose kills the in-flight sender before it gets a response or can update its row.
            }

            await using var restarted = new Worker(db);
            await using var competing = new Worker(db);
            await Task.WhenAll(restarted.Ready(), competing.Ready());
            var replays = await Task.WhenAll(restarted.Submit("Capture"), competing.Submit("Cancel"));
            Assert.All(replays, outcome => Assert.Equal(blocked, outcome));
        }
        finally { File.Delete(db); }
    }

    private sealed class Worker(string database) : IAsyncDisposable
    {
        private readonly Process _child = Process.Start(new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true,
            ArgumentList = { Path.Combine(AppContext.BaseDirectory, "GlobalPay.CacheNode.dll"), "momo", database }
        }) ?? throw new InvalidOperationException("Could not start confirmation worker.");

        private async Task<string?> Read() => await _child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(20));

        public async Task Ready() => Assert.Equal("ready", await Read());

        public async Task<string?> Submit(string action)
        {
            await _child.StandardInput.WriteLineAsync(action);
            return await Read();
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                if (!_child.HasExited) _child.Kill();
                await _child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            }
            finally { _child.Dispose(); }
        }
    }
}
