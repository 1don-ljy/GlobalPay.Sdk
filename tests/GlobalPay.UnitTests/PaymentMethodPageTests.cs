using GlobalPay.Http;
using GlobalPay.Providers.Airwallex;
using GlobalPay.Providers.Momo;
using Xunit;

namespace GlobalPay.UnitTests;

public sealed class PaymentMethodPageTests
{
    private static IPaymentGateway Gateway(HttpClient client, int limit = 4) =>
        new PaymentGatewayBuilder().UseHttpTransport(new DefaultPaymentHttpTransport(client))
            .AddAirwallex(o => { o.ClientId = "c"; o.ApiKey = "k"; o.MaxConfigurationPages = limit; })
            .AddMomo(o => { o.PartnerCode = "p"; o.AccessKey = "a"; o.SecretKey = "s"; }).Build();

    [Fact]
    public async Task ZeroBasedPagingPreservesSameNameInDistinctModesAndEmptyLastPage()
    {
        var handler = new RecordedHttpMessageHandler((req, _, _) =>
        {
            var path = req.RequestUri!.PathAndQuery;
            bool first = path.Contains("page_num=0");
            return RecordedHttpMessageHandler.JsonResponse(
                path.EndsWith("/login", StringComparison.Ordinal) ? """{"token":"t"}""" :
                path.Contains("payment_method_types") ? first
                    ? """{"has_more":true,"items":[{"name":"card","transaction_mode":"oneoff"}]}"""
                    : """{"has_more":false,"items":[{"name":"card","transaction_mode":"recurring"}]}""" :
                path.Contains("empty") ? """{"has_more":false,"items":[]}""" :
                first ? """{"has_more":true,"items":[{"bank_name":"first"}]}"""
                    : """{"has_more":false,"items":[{"bank_name":"second"}]}""");
        });
        using var client = new HttpClient(handler);
        var gateway = Gateway(client);
        var binding = await gateway.BindingAsync(PaymentProviders.Airwallex);
        var methods = await gateway.GetAvailablePaymentMethodsAsync(binding, new AvailablePaymentMethodsQuery { TransactionMode = "" });
        Assert.Equal(new[] { "oneoff", "recurring" }, methods.Select(m => m.TransactionMode));
        var banks = await gateway.GetAirwallexBanksAsync(binding, "bank", "VN");
        Assert.Equal(new[] { "first", "second" }, banks.Select(b => b.BankName));
        Assert.Empty(await gateway.GetAirwallexBanksAsync(binding, "empty"));
        Assert.Equal(6, handler.Requests.Count);
        Assert.Contains("page_num=1", handler.Requests[2].Uri.Query);
        Assert.Contains("page_num=1", handler.Requests[4].Uri.Query);
        Assert.Contains("country_code=VN", handler.Requests[4].Uri.Query);
    }

    [Theory]
    [InlineData("{\"has_more\":true,\"items\":[{\"name\":\"card\"}]}", 4, 2)]
    [InlineData("{\"has_more\":true,\"items\":[{\"name\":\"card\"}]}", 1, 1)]
    [InlineData("{\"has_more\":true,\"items\":[]}", 3, 1)]
    [InlineData("{\"has_more\":false,\"items\":[{\"name\":\"card\",\"transaction_currencies\":[\"A1C\"]}]}", 3, 1)]
    [InlineData("{}", 3, 1)]
    public async Task PartialResultIsExplicitAndOriginalAggregateFailsClosed(string json, int limit, int pages)
    {
        var handler = new RecordedHttpMessageHandler((req, _, _) => RecordedHttpMessageHandler.JsonResponse(
            req.RequestUri!.AbsolutePath.EndsWith("/login", StringComparison.Ordinal) ? """{"token":"t"}""" : json));
        using var client = new HttpClient(handler);
        var gateway = Gateway(client, limit);
        var report = await gateway.GetPaymentMethodsReportAsync(GatewayScenarios.Sandbox);
        Assert.False(report.IsComplete);
        Assert.IsType<PaymentProtocolException>(report.Failures[PaymentProviders.Airwallex]);
        Assert.Equal(3, report.Methods.Count);
        Assert.All(report.Methods, m => Assert.Equal(PaymentProviders.Momo, m.ProviderKey));
        Assert.Equal(1 + pages, handler.Requests.Count);
        await Assert.ThrowsAsync<PaymentProtocolException>(() => gateway.GetAllAvailablePaymentMethodsAsync(GatewayScenarios.Sandbox));
    }
}
