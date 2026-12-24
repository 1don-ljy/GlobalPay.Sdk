using System;
using System.Threading;
using System.Threading.Tasks;
using GlobalPay;
using GlobalPay.Http;
using GlobalPay.Providers.Momo;

public static partial class Examples
{
    private const bool Sandbox = true;
    private static readonly PaymentProviderKey Key = PaymentProviders.Momo;
    private static readonly PaymentScope Scope = new(PaymentScope.DefaultTenant, Sandbox, new[] { Key });

    // Build once at startup and reuse the gateway.
    public static IPaymentGateway SingleMomo(Func<string, string> secret, string ipn, string redirect,
        IPaymentHttpTransport? transport = null)
    {
        var builder = new PaymentGatewayBuilder();
        if (transport != null) builder.UseHttpTransport(transport);
        return builder.AddMomo(new MomoOptions
        {
            ProviderKey = Key, UseSandbox = Sandbox, PartnerCode = secret("partner-code"),
            AccessKey = secret("access-key"), SecretKey = secret("secret-key"),
            DefaultIpnUrl = ipn, DefaultRedirectUrl = redirect, RequireCheckoutUrls = true
        }).Build();
    }

    public static async Task<PaymentResult> CheckoutAsync(IPaymentGateway gateway,
        string order, string attempt, Money amount, SavedPayment? existing,
        Func<PaymentSelection, SavedPayment, CancellationToken, Task<bool>> tryReserve,
        CancellationToken ct)
    {
        if (existing != null)
        {
            if (existing.Order != order || existing.Attempt != attempt || existing.OrderId != attempt ||
                existing.Amount != amount.Amount || existing.CurrencyCode != amount.Currency.Code ||
                existing.Digits != amount.Currency.DecimalDigits)
                throw new InvalidOperationException("Attempt does not match this order.");
            return await RecoverAsync(gateway, existing, ct);
        }

        var choice = await gateway.ResolveBindingAsync(Scope, Key, new CreatePaymentRequest
        {
            MerchantOrderId = order, PaymentAttemptId = attempt, Amount = amount,
            ProviderOptions = new MomoPaymentOptions { AutoCapture = true }
        }, ct);
        // Commit the unique attempt, terms and query fields in one host transaction.
        if (!await tryReserve(choice, SavedPayment.BeforeDispatch(choice), ct))
            throw new InvalidOperationException("Load the existing attempt and reconcile it.");
        return await gateway.CreatePaymentAsync(choice, ct);
    }

    public static Task<PaymentResult> RecoverAsync(IPaymentGateway gateway, SavedPayment saved,
        CancellationToken ct)
    {
        var query = saved.Restore();
        if (string.IsNullOrWhiteSpace(query.Payment!.ProviderOrderId))
            throw new InvalidOperationException("Reconcile the original request before querying.");
        return gateway.QueryPaymentAsync(query.Payment.Binding!, query, ct);
    }
}

public sealed record SavedPayment(
    string Tenant, bool Sandbox, string Key, string Registration, string Channel,
    string Merchant, string? Account, string Order, string? Attempt, string? Product,
    string? OrderId, string? RequestId, string? TransactionId, decimal Amount, string CurrencyCode, int Digits,
    string? LoginAsAccountId = null)
{
    public static SavedPayment BeforeDispatch(PaymentSelection choice)
    {
        var b = choice.Binding;
        var r = choice.Request;
        return Save(new PaymentIdentifiers
        {
            Binding = b, ProviderKey = b.ProviderKey, AccountId = b.AccountId,
            MerchantOrderId = r.MerchantOrderId, PaymentAttemptId = r.PaymentAttemptId,
            PaymentMethodCode = r.PaymentMethodCode, ProviderOrderId = r.ProviderOrderId,
            ProviderRequestId = r.ProviderRequestId
        }, r.Amount);
    }

    public static SavedPayment Save(PaymentIdentifiers ids, Money expected)
    {
        var b = ids.Binding ?? throw new InvalidOperationException("Missing payment binding.");
        return new SavedPayment(b.Address.TenantId, b.Address.UseSandbox, b.ProviderKey.Value,
            b.RegistrationId, b.ChannelKey.Value, b.MerchantId, b.AccountId,
            ids.MerchantOrderId ?? throw new InvalidOperationException("Missing order."),
            ids.PaymentAttemptId, ids.PaymentMethodCode, ids.ProviderOrderId, ids.ProviderRequestId,
            ids.ProviderTransactionId, expected.Amount, expected.Currency.Code, expected.Currency.DecimalDigits,
            b.LoginAsAccountId);
    }

    public QueryPaymentRequest Restore()
    {
        var address = new PaymentAddress(Tenant, Sandbox, new PaymentProviderKey(Key));
        var b = new PaymentBinding(address, Registration, new PaymentProviderKey(Channel), Merchant, Account, LoginAsAccountId);
        return new QueryPaymentRequest
        {
            MerchantOrderId = Order, ExpectedAmount = Money.FromMajorExact(Amount, new Currency(CurrencyCode, Digits)),
            Payment = new PaymentIdentifiers
            {
                Binding = b, ProviderKey = b.ProviderKey, AccountId = Account,
                MerchantOrderId = Order, PaymentAttemptId = Attempt, PaymentMethodCode = Product,
                ProviderOrderId = OrderId, ProviderRequestId = RequestId, ProviderTransactionId = TransactionId
            }
        };
    }
}
