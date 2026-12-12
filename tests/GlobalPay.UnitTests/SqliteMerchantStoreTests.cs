using GlobalPay.Http;
using GlobalPay.Providers.Airwallex;
using GlobalPay.Samples;
using Xunit;

namespace GlobalPay.UnitTests;

public sealed class SqliteMerchantStoreTests
{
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
