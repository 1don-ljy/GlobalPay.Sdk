using System.Net.Http;
using GlobalPay.Providers.Airwallex.Models;

namespace GlobalPay.Providers.Airwallex;

public static partial class AirwallexGatewayBuilderExtensions
{
    private sealed record IntentLookup(PaymentBinding Binding, QueryPaymentRequest Query);

    private static readonly PaymentOperation<IntentLookup, PaymentResult?> FindIntent =
        new(PaymentProviders.Airwallex, false, (provider, lookup, ct) =>
            provider is AirwallexPaymentProvider airwallex
                ? airwallex.FindIntentAsync(lookup.Binding, lookup.Query, ct)
                : throw new GlobalPayException("Airwallex lookup is unavailable.", provider.ProviderKey, "UNSUPPORTED_OPERATION"));

    /// <summary>
    /// Recover a missing PaymentIntent ID under the original binding. Supply the reserved request ID
    /// and amount when known. Only an explicitly empty, complete page returns null. Never creates a payment.
    /// Use QueryPaymentAsync when the PaymentIntent ID is known.
    /// </summary>
    public static Task<PaymentResult?> FindAirwallexPaymentByMerchantOrderIdAsync(this IPaymentGateway gateway,
        PaymentBinding binding, QueryPaymentRequest request, CancellationToken cancellationToken = default)
    {
        if (gateway == null) throw new ArgumentNullException(nameof(gateway));
        if (binding == null) throw new ArgumentNullException(nameof(binding));
        if (request == null) throw new ArgumentNullException(nameof(request));
        var ids = request.Payment;
        if (binding.ChannelKey != PaymentProviders.Airwallex ||
            (ids != null && (ids.ProviderKey != binding.ProviderKey || ids.AccountId != binding.AccountId ||
                (ids.Binding != null && ids.Binding != binding))) ||
            (request.ProviderOptions != null && request.ProviderOptions is not AirwallexPaymentOptions) ||
            (request.ProviderOptions is AirwallexPaymentOptions { OnBehalfOfAccountId: { } account } && account != binding.AccountId))
            throw new GlobalPayException("Merchant identity mismatch.", binding.ProviderKey, "MERCHANT_BINDING_MISMATCH");
        if (request.ResolveOrderId(binding.ProviderKey) != null || request.ProviderTransactionId != null ||
            ids?.ProviderTransactionId != null)
            throw new ArgumentException("Use QueryPaymentAsync for a known PaymentIntent ID.", nameof(request));
        AirwallexPaymentProvider.ValidateLookupAttempt(request);
        return gateway.ExecuteAsync(binding, FindIntent, new IntentLookup(binding, request), cancellationToken);
    }
}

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

        ValidateLookupAttempt(request);
        return await FindIntentAsync(null, request, ct).ConfigureAwait(false);
    }

    internal static void ValidateLookupAttempt(QueryPaymentRequest request)
    {
        var ids = request.Payment;
        if (string.IsNullOrWhiteSpace(request.MerchantOrderId))
            throw new ArgumentException("The original merchant order ID is required.", nameof(request));
        if ((ids?.PaymentAttemptId != null || ids?.ProviderRequestId != null) && string.IsNullOrWhiteSpace(ids.ProviderRequestId))
            throw new ArgumentException("Supply the reserved Airwallex request ID for this attempt.", nameof(request));
        request.ExpectedAmount?.EnsurePositive();
    }

    // The original channel operation stamps its binding here. The unified gateway stamps it in Core.
    internal async Task<PaymentResult?> FindIntentAsync(PaymentBinding? binding, QueryPaymentRequest query, CancellationToken ct)
    {
        var account = ResolveAccount(query.ProviderOptions, query.Payment);
        if (account != _options.OnBehalfOfAccountId || (binding != null && (binding.ProviderKey != ProviderKey ||
            account != binding.AccountId || binding.LoginAsAccountId != _options.LoginAsAccountId)))
            throw new GlobalPayException("Merchant identity mismatch.", ProviderKey, "MERCHANT_BINDING_MISMATCH");

        string path = "/api/v1/pa/payment_intents?merchant_order_id=" + Uri.EscapeDataString(query.MerchantOrderId) + "&page_size=2";
        var page = await SendAuthenticatedAsync<AirwallexCreateIntentRequest, AirwallexPaymentIntentPage>(
            HttpMethod.Get, path, null, null, AirwallexJsonContext.Default.AirwallexPaymentIntentPage, account, ct)
            .ConfigureAwait(false);
        if (page.Items == null || page.HasMore == null)
            throw new PaymentProtocolException("Incomplete Airwallex payment page.", ProviderKey);
        if (page.HasMore.Value || page.Items.Length > 1)
            throw new GlobalPayException("Cannot identify one Airwallex payment.", ProviderKey, "AIRWALLEX_PAYMENT_AMBIGUOUS");
        if (page.Items.Length == 0) return null;

        var item = page.Items[0];
        var saved = query.Payment;
        // The list can report the last operation's request ID. Never infer an original attempt from it.
        if (item == null || (saved?.ProviderRequestId != null && item.RequestId != saved.ProviderRequestId))
            throw new PaymentProtocolException("Airwallex did not confirm the reserved payment attempt.", ProviderKey);
        return MapToPaymentResult(item, query.MerchantOrderId, query.ExpectedAmount, new PaymentIdentifiers
        {
            Binding = binding, ProviderKey = ProviderKey, MerchantOrderId = query.MerchantOrderId,
            PaymentAttemptId = saved?.PaymentAttemptId, ProviderRequestId = saved?.ProviderRequestId,
            ProviderOrderId = item.Id, AccountId = account, PaymentMethodCode = saved?.PaymentMethodCode
        });
    }
}
