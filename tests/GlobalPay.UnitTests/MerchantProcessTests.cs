using System.Diagnostics;
using GlobalPay.Samples;
using Xunit;

namespace GlobalPay.UnitTests;

public sealed class MerchantProcessTests
{
    [Fact]
    public async Task SeparateProcessesRejectStaleSecretsAcrossRotationMissedDeliveryEvictionAndRestart()
    {
        string primary = Path.Combine(Path.GetTempPath(), $"gp-primary-{Guid.NewGuid():N}.db");
        string replica = Path.Combine(Path.GetTempPath(), $"gp-replica-{Guid.NewGuid():N}.db");
        var scope = new PaymentScope("tenant", true);
        var binding = new PaymentBinding(scope.Address(new("shop")), "reg", PaymentProviders.Airwallex, "client");
        var other = new PaymentBinding(scope.Address(new("other")), "other", PaymentProviders.Airwallex, "other");
        SqliteAirwallexStore Seed(string path)
        {
            var store = new SqliteAirwallexStore(path, (_, _) => throw new InvalidOperationException());
            store.Initialize();
            store.Save(other, "v1", MerchantState.Active, 0);
            store.Save(binding, "v1", MerchantState.Active, 0);
            return store;
        }

        try
        {
            var writer = Seed(primary);
            var lagging = Seed(replica);
            await using var strict = new Node(primary, replica, "strict", "strict");
            await using (var cached = new Node(primary, replica, "cached", "ttl"))
            {
                Assert.NotEqual(strict.Id, cached.Id);
                await Task.WhenAll(strict.Expect("read", "v1 2"), cached.Expect("read", "v1 2"));
                await cached.Expect("apply", "cursor-2 0");
                writer.Save(binding, "v2", MerchantState.Active, 1);
                // Only the cached node receives the event. Neither node may log in using replica v1.
                await cached.Expect("apply", "cursor-3 0");
                await cached.Expect("evict", "evicted 0");
                await Task.WhenAll(strict.Expect("read", "MERCHANT_STORE_UNAVAILABLE 0"),
                    cached.Expect("read", "MERCHANT_STORE_UNAVAILABLE 0"));
                lagging.Save(binding, "v2", MerchantState.Active, 1);
                await Task.WhenAll(strict.Expect("read", "v2 2"), cached.Expect("read", "v2 2"));

                // Leave the replica active. Strict reads must see the primary's revocation without notification.
                writer.Save(binding, "revoked", MerchantState.Revoked, 2);
                await strict.Expect("read", "MERCHANT_DISABLED 0");
                await cached.Expect("apply", "cursor-4 0");
                await cached.Expect("read", "MERCHANT_DISABLED 0");
                await cached.Expect("evict", "evicted 0");
                await cached.Expect("read", "MERCHANT_DISABLED 0");
            }

            await using var restarted = new Node(primary, replica, "cached", "ttl");
            await restarted.Expect("read", "MERCHANT_DISABLED 0");
            await restarted.Expect("apply", "cursor-4 0");
            await restarted.Expect("read", "MERCHANT_DISABLED 0");
        }
        finally
        {
            File.Delete(primary);
            File.Delete(replica);
        }
    }

    [Theory]
    [InlineData("momo")]
    [InlineData("zalopay")]
    public async Task IndependentProcessesRecoverAnInterruptedPaymentWithoutAnotherCreate(string channel)
    {
        string path = Path.Combine(Path.GetTempPath(), $"gp-order-{Guid.NewGuid():N}.json");
        try
        {
            await using (var submit = new Node("recover", channel, path))
                await submit.Expect("submit", "timeout");
            var saved = File.ReadAllText(path);
            await using var poll = new Node("recover", channel, path);
            await using var retry = new Node("recover", channel, path);
            await Task.WhenAll(poll.Expect("lookup", "paid"), retry.Expect("lookup", "paid"));
            Assert.Equal(saved, File.ReadAllText(path));
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData("airwallex")]
    [InlineData("momo")]
    [InlineData("zalopay")]
    public async Task IndependentProcessesReconcileATimedOutRefundWithoutAnotherSubmission(string channel)
    {
        string path = Path.Combine(Path.GetTempPath(), $"gp-refund-{Guid.NewGuid():N}.json");
        try
        {
            await using (var submit = new Node("refund", channel, path))
                await submit.Expect("submit", "timeout");
            var saved = File.ReadAllText(path);
            await using var first = new Node("refund", channel, path);
            await using var second = new Node("refund", channel, path);
            Assert.NotEqual(first.Id, second.Id);
            await Task.WhenAll(first.Expect("lookup", "refunded"), second.Expect("lookup", "refunded"));
            Assert.Equal(saved, File.ReadAllText(path));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task TimedOutCreationIsRecoveredOnceAcrossConcurrentPollingCallbacksAndRestarts()
    {
        string path = Path.Combine(Path.GetTempPath(), $"gp-intent-{Guid.NewGuid():N}.db");
        try
        {
            await using (var submit = new Node("airwallex", path))
                await submit.Expect("create", "timeout");

            await using (var poll = new Node("airwallex", path))
            await using (var webhook = new Node("airwallex", path))
            {
                Assert.NotEqual(poll.Id, webhook.Id);
                await poll.Expect("partial", "hold");
                await webhook.Expect("conflict", "hold");
                await poll.Expect("totals", "unlinked 0 0");
                // Both readers see a successful payment before either can apply it.
                await Task.WhenAll(poll.Expect("lookup", "int_a"), webhook.Expect("notify", "int_a"));
                await Task.WhenAll(poll.Expect("apply", "ok"), webhook.Expect("apply", "ok"));
                await webhook.Expect("totals", "int_a 100 1");
            }

            await using var replay = new Node("airwallex", path);
            await replay.Expect("notify", "int_a");
            await replay.Expect("apply", "ok");
            await replay.Expect("totals", "int_a 100 1");
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task CapabilityDiscoveryRebuildsAllThreeChannelsAcrossMissedNotificationsAndRestarts()
    {
        string path = Path.Combine(Path.GetTempPath(), $"gp-capabilities-{Guid.NewGuid():N}.txt");
        try
        {
            File.WriteAllText(path, "1 active admin journal callback");
            await using var subscriber = new Node("capabilities", path);
            await using (var missed = new Node("capabilities", path))
            {
                const string initial = "1:Active:True 1:Active:True 1:Active:True";
                await Task.WhenAll(subscriber.Expect("0", initial), missed.Expect("0", initial));
                File.WriteAllText(path, "2 active - - callback");
                await Task.WhenAll(subscriber.Expect("2", "2:Active:False 2:Active:False 2:Active:True"),
                    missed.Expect("0", initial)); // Opt-in TTL is still in effect on this node.
            }

            await using (var restarted = new Node("capabilities", path))
            {
                await restarted.Expect("0", "2:Active:False 2:Active:False 2:Active:True");
                File.WriteAllText(path, "3 draining admin journal callback");
                const string draining = "3:Draining:False 3:Draining:True 3:Draining:False";
                await Task.WhenAll(subscriber.Expect("3", draining), restarted.Expect("3", draining));
            }

            File.WriteAllText(path, "4 revoked admin journal callback");
            await using var cold = new Node("capabilities", path);
            const string revoked = "disabled disabled disabled";
            await Task.WhenAll(subscriber.Expect("4", revoked), cold.Expect("0", revoked));
        }
        finally { File.Delete(path); }
    }

    private sealed class Node : IAsyncDisposable
    {
        private readonly Process _child;
        public int Id => _child.Id;

        public Node(params string[] args)
        {
            var info = new ProcessStartInfo("dotnet")
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true,
                ArgumentList = { Path.Combine(AppContext.BaseDirectory, "GlobalPay.CacheNode.dll") }
            };
            foreach (var arg in args) info.ArgumentList.Add(arg);
            _child = Process.Start(info) ?? throw new InvalidOperationException("Could not start cache worker.");
        }

        public async Task Expect(string command, string expected)
        {
            await _child.StandardInput.WriteLineAsync(command);
            var actual = await _child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(20));
            Assert.Equal(expected, actual);
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                _child.StandardInput.Close();
                await _child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
                Assert.Equal(0, _child.ExitCode);
            }
            finally
            {
                if (!_child.HasExited) _child.Kill();
                _child.Dispose();
            }
        }
    }
}
