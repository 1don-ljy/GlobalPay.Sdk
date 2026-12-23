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

    private sealed class Node : IAsyncDisposable
    {
        private readonly Process _child;
        public int Id => _child.Id;

        public Node(string primary, string replica, string name, string mode)
        {
            var info = new ProcessStartInfo("dotnet")
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true,
                ArgumentList = { Path.Combine(AppContext.BaseDirectory, "GlobalPay.CacheNode.dll"), primary, replica, name, mode }
            };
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
