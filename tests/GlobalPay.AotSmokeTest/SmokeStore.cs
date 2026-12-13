using GlobalPay;
using GlobalPay.Providers.Airwallex;
using GlobalPay.Providers.Momo;
using GlobalPay.Providers.ZaloPay;

internal sealed class SmokeStore : IPaymentConfigurationStore, IPaymentRegistrationDirectory
{
    internal long Revision = 1;
    internal int Loads;

    private AirwallexOptions Awx => new()
    {
        ClientId = "client", ApiKey = "key-" + Revision, OnBehalfOfAccountId = "acct",
        WebhookManagement = new AirwallexWebhookCredentials("admin", "admin-key"),
        WebhookSecret = "secret", EnableWebhooks = true, WebhookTimestampTolerance = TimeSpan.FromMinutes(3)
    };
    private static MomoOptions Momo => new()
    {
        PartnerCode = "p", AccessKey = "a", SecretKey = "s", DefaultIpnUrl = "https://merchant.example/ipn"
    };
    private static ZaloPayOptions Zalo => new()
    {
        AppId = 42, Key1 = "k1", Key2 = "k2", EnableInternationalCard = true,
        DefaultCallbackUrl = "https://merchant.example/callback"
    };

    private PaymentRegistration[] Registrations => new[]
    {
        Metadata(AirwallexPaymentProvider.Describe(Awx), "client", "acct"),
        Metadata(MomoPaymentProvider.Describe(Momo), "p"),
        Metadata(ZaloPayPaymentProvider.Describe(Zalo), "42")
    };

    private PaymentRegistration Metadata(PaymentProviderDescriptor descriptor, string merchant, string? account = null)
    {
        var address = new PaymentAddress(PaymentScope.DefaultTenant, true, descriptor.ProviderKey);
        var binding = new PaymentBinding(address, descriptor.ProviderKey.Value, descriptor.ProviderKey, merchant, account);
        return new PaymentRegistration(binding, Revision, MerchantState.Active, descriptor);
    }

    public Task<PaymentRegistration?> GetRevisionAsync(PaymentAddress address, CancellationToken cancellationToken) =>
        Task.FromResult(Registrations.SingleOrDefault(r => r.Binding.Address == address));

    public Task<PaymentConfiguration?> LoadAsync(PaymentBinding binding, long expectedRevision,
        CancellationToken cancellationToken)
    {
        if (Revision != expectedRevision) return Task.FromResult<PaymentConfiguration?>(null);
        Interlocked.Increment(ref Loads);
        return Task.FromResult<PaymentConfiguration?>(binding.ChannelKey.Value switch
        {
            "airwallex" => new AirwallexConfiguration(binding, Revision, Awx),
            "momo" => new MomoConfiguration(binding, Revision, Momo),
            "zalopay" => new ZaloPayConfiguration(binding, Revision, Zalo),
            _ => throw new InvalidOperationException()
        });
    }

    public Task<PaymentRegistrationPage> GetPageAsync(PaymentScope scope, string? cursor, int pageSize,
        CancellationToken cancellationToken) => Task.FromResult(new PaymentRegistrationPage(
            Registrations.Where(r => scope.Allows(r.Binding.Address)), Revision.ToString()));
}
