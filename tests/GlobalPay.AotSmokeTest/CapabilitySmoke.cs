using System.Globalization;
using GlobalPay;
using GlobalPay.Providers.Airwallex;
using GlobalPay.Providers.Momo;
using GlobalPay.Providers.ZaloPay;
using static GlobalPay.PaymentCapability;

// Each worker rebuilds the descriptors from role settings. No operation references or results cross processes.
internal sealed class CapabilitySmoke : IPaymentConfigurationStore
{
    private readonly Func<string> _read;
    private readonly IPaymentGateway _gateway;
    private static readonly PaymentBinding[] Shops =
    {
        new(new PaymentAddress("a", false, new("shop")), "reg", PaymentProviders.Airwallex, "client", "connected", "login"),
        new(new PaymentAddress("m", false, new("shop")), "reg", PaymentProviders.Momo, "partner"),
        new(new PaymentAddress("z", false, new("shop")), "reg", PaymentProviders.ZaloPay, "42")
    };

    internal CapabilitySmoke(Func<string> read)
    {
        _read = read;
        _gateway = new PaymentGatewayBuilder().AddAirwallex().AddAirwallexWebhookManagement().AddMomo().AddZaloPay()
            .UseConfigurationStore(this, new PaymentResolverOptions { MetadataLifetime = TimeSpan.FromMinutes(5) }).Build();
    }

    public Task<PaymentRegistration?> GetRevisionAsync(PaymentAddress address, CancellationToken ct)
    {
        var binding = Shops.Single(shop => shop.Address == address);
        var fields = _read().Split(' ');
        long revision = long.Parse(fields[0], CultureInfo.InvariantCulture);
        var state = fields[1] switch
        {
            "active" => MerchantState.Active, "draining" => MerchantState.Draining, "revoked" => MerchantState.Revoked,
            _ => throw new InvalidOperationException()
        };
        var key = binding.ProviderKey;
        var descriptor = binding.ChannelKey.Value switch
        {
            "airwallex" => AirwallexPaymentProvider.Describe(new AirwallexOptions { ProviderKey = key, UseSandbox = false },
                supportsPayments: true, canVerifyWebhooks: true, canManageWebhooks: fields[2] == "admin"),
            "momo" => MomoPaymentProvider.Describe(new MomoOptions { ProviderKey = key, UseSandbox = false,
                DefaultIpnUrl = "https://shop.example/ipn" }, hasConfirmationStore: fields[3] == "journal"),
            _ => ZaloPayPaymentProvider.Describe(new ZaloPayOptions { ProviderKey = key, UseSandbox = false,
                DefaultCallbackUrl = fields[4] == "callback" ? "https://shop.example/callback" : "" })
        };
        return Task.FromResult<PaymentRegistration?>(new PaymentRegistration(binding, revision, state, descriptor));
    }

    public Task<PaymentConfiguration?> LoadAsync(PaymentBinding binding, long expectedRevision, CancellationToken ct) =>
        throw new InvalidOperationException("Unexpected credential load");

    internal async Task<string> ReadAsync(long minimumRevision = 0)
    {
        async Task<string> Inspect(PaymentBinding binding, PaymentCapability feature)
        {
            if (minimumRevision > 0) ((IMerchantCacheInvalidator)_gateway).Invalidate(binding.Address, minimumRevision);
            try
            {
                var result = await _gateway.GetCapabilitiesAsync(binding);
                if (result.Binding != binding || !result.Supports(FindPayment | PrepareRefund | Refund | QueryRefund) ||
                    result.Supports(VerifyRefundNotification) != (binding.ChannelKey == PaymentProviders.Airwallex) ||
                    result.Supports(GenerateRefundRequestId) != (binding.ChannelKey == PaymentProviders.ZaloPay))
                    throw new InvalidOperationException("Incorrect channel metadata");
                return $"{result.Revision}:{result.State}:{result.Supports(feature)}";
            }
            catch (GlobalPayException ex) when (ex.ProviderErrorCode == "MERCHANT_DISABLED") { return "disabled"; }
        }

        return string.Join(" ", await Task.WhenAll(Inspect(Shops[0], ManageWebhooks),
            Inspect(Shops[1], ConfirmPayment), Inspect(Shops[2], CreatePayment)));
    }

    internal static async Task Run()
    {
        var committed = "1 active admin journal callback";
        var worker = new CapabilitySmoke(() => committed);
        if (await worker.ReadAsync() != "1:Active:True 1:Active:True 1:Active:True")
            throw new InvalidOperationException("Missing capabilities");
        committed = "2 active - journal -";
        const string changed = "2:Active:False 2:Active:True 2:Active:False";
        if (await worker.ReadAsync(2) != changed || await new CapabilitySmoke(() => committed).ReadAsync() != changed)
            throw new InvalidOperationException("Stale capability metadata");
        committed = "3 revoked - - -";
        if (await worker.ReadAsync(3) != "disabled disabled disabled")
            throw new InvalidOperationException("Revocation ignored");
    }
}
