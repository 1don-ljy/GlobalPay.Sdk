using System.Globalization;
using System.Net;
using System.Text.Json;
using GlobalPay.DependencyInjection;
using GlobalPay.Http;
using GlobalPay.Providers.Airwallex;
using GlobalPay.Providers.Momo;
using GlobalPay.Providers.ZaloPay;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static GlobalPay.UnitTests.RecordedHttpMessageHandler;

namespace GlobalPay.UnitTests;

public sealed class PaymentLookupConcurrencyTests
{
    private const int Batch = 32;
    private static readonly PaymentProviderKey Shop = new("shop");

    private static PaymentBinding Publish(TestMerchantStore store, string channel, int tenant, long version,
        MerchantState state = MerchantState.Draining)
    {
        string owner = tenant.ToString(CultureInfo.InvariantCulture);
        var binding = new PaymentBinding(new PaymentAddress(owner, true, Shop), "reg", new PaymentProviderKey(channel),
            channel == "airwallex" ? "shared" : owner, null, channel == "airwallex" ? owner : null);
        var air = new AirwallexOptions { ProviderKey = Shop, ClientId = "shared", ApiKey = "key-" + version, LoginAsAccountId = owner };
        var momo = new MomoOptions { ProviderKey = Shop, PartnerCode = owner, SecretKey = "secret-" + version, AccessKey = "access" };
        var zalo = new ZaloPayOptions { ProviderKey = Shop, AppId = tenant, Key1 = "k1-" + version, Key2 = "k2" };
        var descriptor = channel switch
        {
            "airwallex" => AirwallexPaymentProvider.Describe(air),
            "momo" => MomoPaymentProvider.Describe(momo),
            _ => ZaloPayPaymentProvider.Describe(zalo)
        };
        store.Set(new PaymentRegistration(binding, version, state, descriptor), () => channel switch
        {
            "airwallex" => new AirwallexConfiguration(binding, version, air),
            "momo" => new MomoConfiguration(binding, version, momo),
            _ => new ZaloPayConfiguration(binding, version, zalo)
        });
        return binding;
    }

    private static QueryPaymentRequest Restore(PaymentBinding binding) => new()
    {
        MerchantOrderId = "same-order",
        ExpectedAmount = binding.ChannelKey == PaymentProviders.Airwallex ? Money.Hkd(100) : Money.Vnd(50000),
        Payment = new PaymentIdentifiers
        {
            Binding = binding, ProviderKey = Shop, PaymentAttemptId = "attempt", MerchantOrderId = "same-order",
            ProviderOrderId = binding.ChannelKey == PaymentProviders.Airwallex ? null : "261212_attempt",
            ProviderRequestId = binding.ChannelKey == PaymentProviders.ZaloPay ? null : "created"
        }
    };

    private static ServiceProvider Build(TestMerchantStore store, HttpClient http, TimeSpan timeout)
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => store);
        services.AddSingleton<IPaymentHttpTransport>(new DefaultPaymentHttpTransport(http, new PaymentHttpOptions { Timeout = timeout }));
        services.AddGlobalPay().AddAirwallex().AddMomo().AddZaloPay().UseConfigurationStore<TestMerchantStore>();
        return services.BuildServiceProvider(validateScopes: true);
    }

    [Theory]
    [InlineData("airwallex")]
    [InlineData("momo")]
    [InlineData("zalopay")]
    public async Task IdenticalReferencesAcrossTenantsStaySeparateWhenOneReaderCancels(string channel)
    {
        var store = new TestMerchantStore();
        var shops = new[] { Publish(store, channel, 11, 1), Publish(store, channel, 22, 1) };
        var handler = new ConcurrentChannel(Batch + 1);
        using var http = new HttpClient(handler);
        using var root = Build(store, http, TimeSpan.FromSeconds(20));
        var gateway = root.GetRequiredService<IPaymentGateway>();
        var error = await Assert.ThrowsAsync<GlobalPayException>(() => gateway.FindPaymentAsync(shops[0], Restore(shops[1])));
        Assert.Equal("MERCHANT_BINDING_MISMATCH", error.ProviderErrorCode);
        Assert.Equal(0, store.Loads);
        using var cancel = new CancellationTokenSource();
        var cancelled = gateway.FindPaymentAsync(shops[0], Restore(shops[0]), cancel.Token);
        var reads = Enumerable.Range(0, Batch).Select(async i =>
        {
            var shop = shops[i % 2];
            var found = await gateway.FindPaymentAsync(shop, Restore(shop));
            Assert.Equal(shop, found!.Identifiers!.Binding);
            Assert.Equal(PaymentStatus.Succeeded, found.Status);
            Assert.Equal(shop.Address.TenantId, channel == "airwallex"
                ? found.Identifiers.ProviderOrderId : found.Identifiers.ProviderTransactionId);
        }).ToArray();
        try
        {
            await handler.Arrived.Task.WaitAsync(TimeSpan.FromSeconds(10));
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        }
        finally { handler.Release.TrySetResult(); }
        await Task.WhenAll(reads).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(2, store.Loads);
        Assert.Equal(channel == "airwallex" ? 2 : 0, handler.Logins);
        Assert.Equal(Batch + 1, handler.Reads);
    }

    [Theory]
    [InlineData("airwallex")]
    [InlineData("momo")]
    [InlineData("zalopay")]
    public async Task ReadDeadlineDoesNotReplayAndRestartHonorsRevocationAndRotation(string channel)
    {
        var store = new TestMerchantStore();
        var original = Publish(store, channel, 11, 1);
        var request = Restore(original);
        var handler = new ConcurrentChannel(1);
        using var http = new HttpClient(handler);
        using (var root = Build(store, http, TimeSpan.FromMilliseconds(500)))
        {
            var gateway = root.GetRequiredService<IPaymentGateway>();
            var error = await Assert.ThrowsAsync<PaymentApiException>(() => gateway.FindPaymentAsync(original, request));
            Assert.Equal("TIMEOUT", error.ProviderErrorCode);
            Assert.Equal(1, handler.Reads);
        }
        handler.Release.SetResult();
        Publish(store, channel, 11, 2);
        using (var root = Build(store, http, TimeSpan.FromSeconds(10)))
        {
            var found = await root.GetRequiredService<IPaymentGateway>().FindPaymentAsync(original, request);
            Assert.Equal(original, found!.Identifiers!.Binding);
        }
        Publish(store, channel, 11, 3, MerchantState.Revoked);
        using var restarted = Build(store, http, TimeSpan.FromSeconds(10));
        var disabled = await Assert.ThrowsAsync<GlobalPayException>(() =>
            restarted.GetRequiredService<IPaymentGateway>().FindPaymentAsync(original, request));
        Assert.Equal("MERCHANT_DISABLED", disabled.ProviderErrorCode);
        Assert.Equal(2, store.Loads);
        Assert.Equal(2, handler.Reads);
        Assert.Equal(channel == "airwallex" ? 2 : 0, handler.Logins);
    }

    private sealed class ConcurrentChannel(int expected) : HttpMessageHandler
    {
        internal readonly TaskCompletionSource Arrived = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Reads, Logins;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            if (uri.AbsolutePath == "/api/v1/authentication/login")
            {
                Interlocked.Increment(ref Logins);
                var login = request.Headers.GetValues("x-login-as").Single();
                return JsonResponse($$"""{"token":"{{login}}"}""");
            }
            if (Interlocked.Increment(ref Reads) == expected) Arrived.TrySetResult();
            await Release.Task.WaitAsync(ct);
            var body = request.Content == null ? "" : await request.Content.ReadAsStringAsync(ct);
            switch (uri.AbsolutePath)
            {
                case "/api/v1/pa/payment_intents":
                    Assert.Equal("?merchant_order_id=same-order&page_size=2", uri.Query);
                    var owner = request.Headers.Authorization!.Parameter;
                    return JsonResponse($$"""
                        {"has_more":false,"items":[{"merchant_order_id":"same-order","request_id":"created","id":"{{owner}}",
                         "amount":100,"captured_amount":100,"currency":"HKD","status":"SUCCEEDED"}]}
                        """);
                case "/v2/gateway/api/query":
                    using (var doc = JsonDocument.Parse(body))
                    {
                        Assert.Equal("261212_attempt", doc.RootElement.GetProperty("orderId").GetString());
                        var partner = doc.RootElement.GetProperty("partnerCode").GetString();
                        return JsonResponse($$"""
                            {"resultCode":0,"amount":50000,"orderId":"261212_attempt","partnerCode":"{{partner}}","transId":{{partner}}}
                            """);
                    }
                case "/v2/query":
                    Assert.Contains("app_trans_id=261212_attempt", body);
                    var app = body.Split('&').Single(p => p.StartsWith("app_id=", StringComparison.Ordinal)).Split('=')[1];
                    return JsonResponse($$"""{"return_code":1,"amount":50000,"zp_trans_id":{{app}}}""");
                default:
                    throw new InvalidOperationException("Unexpected payment operation.");
            }
        }
    }
}
