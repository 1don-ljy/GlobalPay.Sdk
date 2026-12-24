using GlobalPay.Http;
using GlobalPay.Providers.Airwallex;
using GlobalPay.Samples;
using Xunit;

namespace GlobalPay.UnitTests;

public sealed class SqliteMerchantStoreTests
{
    [Fact]
    public void NativeSqliteMeetsTheMinimumPatchedVersion()
    {
        using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
        connection.Open();
        var loaded = Version.Parse(connection.ServerVersion);
        Assert.True(loaded >= new Version(3, 50, 2), $"SQLite {loaded} predates the fix for GHSA-2m69-gcr7-jv3q.");
    }

    [Fact]
    public async Task UpgradesLegacyRowsAndPinsTheLoginAccountAcrossReopensAndRotation()
    {
        string path = Path.Combine(Path.GetTempPath(), $"gp-{Guid.NewGuid():N}.db");
        var secrets = new List<string>();
        SqliteAirwallexStore Open() => new(path, (reference, _) =>
        {
            secrets.Add(reference);
            return Task.FromResult("test-key");
        });
        var scope = new PaymentScope("t", true);
        PaymentBinding Merchant(string key, string? login) => new(scope.Address(new PaymentProviderKey(key)),
            key, PaymentProviders.Airwallex, "client", "connected", login);
        try
        {
            using (var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path};Pooling=False"))
            {
                connection.Open();
                using var cmd = connection.CreateCommand();
                cmd.CommandText = """
                    CREATE TABLE airwallex_merchants(
                        tenant TEXT NOT NULL, sandbox INTEGER NOT NULL, provider_key TEXT NOT NULL, registration TEXT NOT NULL,
                        client TEXT NOT NULL, account TEXT, revision INTEGER NOT NULL, state INTEGER NOT NULL, secret_ref TEXT NOT NULL,
                        PRIMARY KEY(tenant,sandbox,provider_key), UNIQUE(tenant,sandbox,registration));
                    INSERT INTO airwallex_merchants VALUES('t',1,'old','old','client','connected',1,1,'legacy');
                    """;
                cmd.ExecuteNonQuery();
            }
            var writer = Open();
            writer.Initialize();
            var a = Merchant("shop", "A");
            writer.Save(a, "v1", MerchantState.Active, 0);
            var reader = Open();
            reader.Initialize();
            var old = Merchant("old", null);
            Assert.Equal(old, (await reader.GetRevisionAsync(old.Address, default))!.Binding);
            Assert.Equal(a, (await reader.GetRevisionAsync(a.Address, default))!.Binding);
            var page = await reader.GetPageAsync(scope, null, 5, default);
            Assert.Equal(new[] { old, a }, page.Items.Select(r => r.Binding));
            foreach (var wrong in new[] { Merchant("shop", "B"), Merchant("shop", null), Merchant("old", "A") })
            {
                Assert.Null(await reader.LoadAsync(wrong, 1, default));
                Assert.Throws<InvalidOperationException>(() => writer.Save(wrong, "wrong", MerchantState.Active, 1));
            }
            Assert.Empty(secrets);
            Assert.Equal(old, (await reader.LoadAsync(old, 1, default))!.Binding);
            writer.Save(a, "v2", MerchantState.Draining, 1);
            Assert.Null(await reader.LoadAsync(a, 1, default));
            Assert.Equal(a, (await reader.LoadAsync(a, 2, default))!.Binding);
            Assert.Equal(new[] { "legacy", "v2" }, secrets);
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData(MerchantState.Active)]
    [InlineData(MerchantState.Revoked)]
    public async Task TwoNodesDiscardInFlightCredentialsAfterCommittedChange(MerchantState next)
    {
        string path = Path.Combine(Path.GetTempPath(), $"gp-{Guid.NewGuid():N}.db");
        var oldKey = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var bothReading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int waiting = 0;
        SqliteAirwallexStore Store() => new(path, (reference, ct) =>
        {
            if (reference == "v2") return Task.FromResult("new-key");
            if (Interlocked.Increment(ref waiting) == 2) bothReading.TrySetResult();
            return oldKey.Task.WaitAsync(ct);
        });
        try
        {
            var writer = Store();
            writer.Initialize();
            var binding = new PaymentBinding(new PaymentAddress("t", true, new PaymentProviderKey("shop")),
                "reg", PaymentProviders.Airwallex, "client");
            long version = writer.Save(binding, "v1", MerchantState.Active, 0);
            static RecordedHttpMessageHandler Handler() => new((req, _, _) =>
                RecordedHttpMessageHandler.JsonResponse(req.RequestUri!.AbsolutePath.EndsWith("/login")
                    ? """{"token":"test"}""" : """{"items":[],"has_more":false}"""));
            var first = Handler();
            var second = Handler();
            using var http1 = new HttpClient(first);
            using var http2 = new HttpClient(second);
            IPaymentGateway Node(HttpClient http) => new PaymentGatewayBuilder()
                .UseHttpTransport(new DefaultPaymentHttpTransport(http)).AddAirwallex()
                .UseConfigurationStore(Store(), new PaymentResolverOptions { MetadataLifetime = TimeSpan.FromMinutes(5) }).Build();
            var nodes = new[] { Node(http1), Node(http2) };
            var pending = nodes.Select(node => node.GetAirwallexBanksAsync(binding, "bank")).ToArray();
            await bothReading.Task.WaitAsync(TimeSpan.FromSeconds(5));
            writer.Save(binding, "v2", next, version);
            foreach (var node in nodes) writer.ApplyChanges((IMerchantCacheInvalidator)node, 0);
            oldKey.SetResult("old-key");
            if (next == MerchantState.Revoked)
            {
                foreach (var task in pending)
                    Assert.Equal("MERCHANT_DISABLED", (await Assert.ThrowsAsync<GlobalPayException>(() => task)).ProviderErrorCode);
                Assert.Empty(first.Requests);
                Assert.Empty(second.Requests);
            }
            else
            {
                await Task.WhenAll(pending);
                foreach (var handler in new[] { first, second })
                    Assert.Equal("new-key", Assert.Single(handler.Requests, r => r.Headers.ContainsKey("x-api-key")).Headers["x-api-key"]);
            }
        }
        finally
        {
            oldKey.TrySetCanceled();
            File.Delete(path);
        }
    }

    [Fact]
    public async Task MissedRevocationDuringSecretLookupDoesNotPublishOrSend()
    {
        string path = Path.Combine(Path.GetTempPath(), $"gp-{Guid.NewGuid():N}.db");
        var binding = new PaymentBinding(new PaymentAddress("t", true, new PaymentProviderKey("shop")),
            "reg", PaymentProviders.Airwallex, "client");
        try
        {
            var writer = new SqliteAirwallexStore(path, (_, _) => throw new InvalidOperationException());
            writer.Initialize();
            writer.Save(binding, "v1", MerchantState.Active, 0);
            var reader = new SqliteAirwallexStore(path, (_, _) =>
            {
                writer.Save(binding, "v2", MerchantState.Revoked, 1);
                return Task.FromResult("obsolete");
            });
            var handler = new RecordedHttpMessageHandler((_, _, _) => throw new InvalidOperationException());
            using var http = new HttpClient(handler);
            var node = new PaymentGatewayBuilder().UseHttpTransport(new DefaultPaymentHttpTransport(http))
                .AddAirwallex().UseConfigurationStore(reader).Build();
            var error = await Assert.ThrowsAsync<GlobalPayException>(() => node.GetAirwallexBanksAsync(binding, "bank"));
            Assert.Equal("MERCHANT_DISABLED", error.ProviderErrorCode);
            Assert.Empty(handler.Requests);
        }
        finally { File.Delete(path); }
    }

    private sealed class Consumer : IMerchantCacheInvalidator
    {
        public readonly List<long> Seen = new();
        public long? FailAt;
        public void Invalidate(PaymentAddress address, long minimumRevision)
        {
            if (FailAt == minimumRevision) throw new InvalidOperationException();
            Seen.Add(minimumRevision);
        }
    }

    [Fact]
    public void EachNodeAcknowledgesOnlyCompleteBatchesAndResumesAfterRestart()
    {
        string path = Path.Combine(Path.GetTempPath(), $"gp-{Guid.NewGuid():N}.db");
        SqliteAirwallexStore Open() => new(path, (_, _) => throw new InvalidOperationException());
        try
        {
            var store = Open();
            store.Initialize();
            var binding = new PaymentBinding(new PaymentAddress("t", true, new PaymentProviderKey("shop")),
                "reg", PaymentProviders.Airwallex, "client");
            store.Save(binding, "v1", MerchantState.Active, 0);
            store.Save(binding, "v2", MerchantState.Revoked, 1);
            var first = new Consumer { FailAt = 2 };
            Assert.Throws<InvalidOperationException>(() => store.ApplyPendingChanges(first, "a"));
            first.FailAt = null;
            Assert.Equal(2L, Open().ApplyPendingChanges(first, "a"));
            Assert.Equal(new long[] { 1, 1, 2 }, first.Seen);
            var second = new Consumer();
            Assert.Equal(2L, Open().ApplyPendingChanges(second, "a"));
            Assert.Empty(second.Seen);
            Assert.Equal(2L, Open().ApplyPendingChanges(second, "b"));
            Assert.Equal(new long[] { 1, 2 }, second.Seen);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task DurableConfigurationAndTwoNodeInvalidationWithRestart()
    {
        string path = Path.Combine(Path.GetTempPath(), $"gp-{Guid.NewGuid():N}.db");
        try
        {
            int loads = 0;
            SqliteAirwallexStore Open() => new(path, (reference, ct) =>
            {
                ct.ThrowIfCancellationRequested();
                loads++;
                return Task.FromResult("key-" + reference);
            });
            var writer = Open();
            writer.Initialize();

            PaymentBinding Merchant(string tenant, string shop) => new(
                new PaymentAddress(tenant, true, new PaymentProviderKey(shop)), "r-" + shop,
                PaymentProviders.Airwallex, "client-" + tenant);
            var binding = Merchant("t", "hk");
            var revision = writer.Save(binding, "v1", MerchantState.Active, 0);
            writer.Save(Merchant("other", "hk"), "private", MerchantState.Active, 0);
            writer.Save(Merchant("t", "sg"), "other", MerchantState.Active, 0);
            var scope = new PaymentScope("t", true);
            var handler = new RecordedHttpMessageHandler((req, _, _) => RecordedHttpMessageHandler.JsonResponse(
                req.RequestUri!.AbsolutePath.EndsWith("/login") ? """{"token":"test"}""" :
                """{"items":[],"has_more":false}"""));
            using var http = new HttpClient(handler);
            IPaymentGateway Node() => new PaymentGatewayBuilder().UseHttpTransport(new DefaultPaymentHttpTransport(http))
                .AddAirwallex().UseConfigurationStore(Open(), new PaymentResolverOptions
                {
                    PageSize = 1, MetadataLifetime = TimeSpan.FromMinutes(1)
                }).Build();
            var first = Node();
            var second = Node();
            Assert.Equal(2, (await first.ListRegistrationsAsync(scope)).Count);
            var hkOnly = new PaymentScope("t", true, new[] { binding.ProviderKey });
            Assert.Equal(binding, Assert.Single(await second.ListRegistrationsAsync(hkOnly)).Binding);
            Assert.Equal(0, loads);
            foreach (var node in new[] { first, second })
            {
                await node.GetAirwallexBanksAsync(binding, "bank");
                await node.GetAirwallexBanksAsync(binding, "bank");
            }
            Assert.Equal(2, loads);
            long cursor = writer.ApplyChanges((IMerchantCacheInvalidator)first, 0);
            long next = writer.Save(binding, "v2", MerchantState.Active, revision);
            Assert.Throws<InvalidOperationException>(() => writer.Save(binding, "stale", MerchantState.Active, revision));
            Assert.Null(await writer.LoadAsync(binding, revision, default));
            foreach (var node in new[] { first, second })
            {
                writer.ApplyChanges((IMerchantCacheInvalidator)node, cursor);
                await node.GetAirwallexBanksAsync(binding, "bank");
            }
            Assert.Equal(new[] { "key-v1", "key-v1", "key-v2", "key-v2" },
                handler.Requests.Where(r => r.Headers.ContainsKey("x-api-key")).Select(r => r.Headers["x-api-key"]));
            writer.Save(binding, "v3", MerchantState.Revoked, next);
            foreach (var node in new[] { first, second, Node() })
            {
                // Replaying earlier events exercises out-of-order and duplicate delivery.
                writer.ApplyChanges((IMerchantCacheInvalidator)node, 0);
                var failure = await Assert.ThrowsAsync<GlobalPayException>(() => node.GetAirwallexBanksAsync(binding, "bank"));
                Assert.Equal("MERCHANT_DISABLED", failure.ProviderErrorCode);
            }
            Assert.Equal(4, loads);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
