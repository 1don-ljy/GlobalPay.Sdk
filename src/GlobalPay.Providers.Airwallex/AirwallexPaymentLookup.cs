using System.Net.Http;
using GlobalPay.Providers.Airwallex.Models;

namespace GlobalPay.Providers.Airwallex;

public sealed partial class AirwallexPaymentProvider : IPaymentLookupProvider
{
    async Task<PaymentResult?> IPaymentLookupProvider.FindPaymentAsync(QueryPaymentRequest request, CancellationToken ct)
    {
        if (request == null) throw new ArgumentNullException(nameof(request));
        if (request.Payment?.ProviderTransactionId != null)
            throw new ArgumentException("An Airwallex intent must be stored in ProviderOrderId.", nameof(request));
        // A failed ID read cannot justify searching for a replacement payment.
        if (request.ResolveOrderId(ProviderKey) != null || request.ProviderTransactionId != null)
            return await QueryPaymentAsync(request, ct).ConfigureAwait(false);

        var saved = request.Payment;
        if (string.IsNullOrWhiteSpace(request.MerchantOrderId))
            throw new ArgumentException("The original merchant order ID is required.", nameof(request));
        if ((saved?.PaymentAttemptId != null || saved?.ProviderRequestId != null) && string.IsNullOrWhiteSpace(saved.ProviderRequestId))
            throw new ArgumentException("Supply the reserved Airwallex request ID for this attempt.", nameof(request));
        request.ExpectedAmount?.EnsurePositive();

        var account = ResolveAccount(request.ProviderOptions, saved);
        if (account != _options.OnBehalfOfAccountId)
            throw new GlobalPayException("Merchant identity mismatch.", ProviderKey, "MERCHANT_BINDING_MISMATCH");

        string path = "/api/v1/pa/payment_intents?merchant_order_id=" + Uri.EscapeDataString(request.MerchantOrderId) + "&page_size=2";
        var page = await SendAuthenticatedAsync<AirwallexCreateIntentRequest, AirwallexPaymentIntentPage>(
            HttpMethod.Get, path, null, null, AirwallexJsonContext.Default.AirwallexPaymentIntentPage, account, ct)
            .ConfigureAwait(false);
        if (page.Items == null || page.HasMore == null)
            throw new PaymentProtocolException("Incomplete Airwallex payment page.", ProviderKey);
        if (page.HasMore.Value || page.Items.Length > 1)
            throw new GlobalPayException("Cannot identify one Airwallex payment.", ProviderKey, "AIRWALLEX_PAYMENT_AMBIGUOUS");
        if (page.Items.Length == 0) return null;

        var item = page.Items[0];
        // The list can report the last operation's request ID. Never infer an original attempt from it.
        if (item == null || (saved?.ProviderRequestId != null && item.RequestId != saved.ProviderRequestId))
            throw new PaymentProtocolException("Airwallex did not confirm the reserved payment attempt.", ProviderKey);
        return MapToPaymentResult(item, request.MerchantOrderId, request.ExpectedAmount, new PaymentIdentifiers
        {
            ProviderKey = ProviderKey, MerchantOrderId = request.MerchantOrderId,
            PaymentAttemptId = saved?.PaymentAttemptId, ProviderRequestId = saved?.ProviderRequestId,
            ProviderOrderId = item.Id, AccountId = account, PaymentMethodCode = saved?.PaymentMethodCode
        });
    }
}
