using GlobalPay.Http;

namespace GlobalPay.Providers.Airwallex;

/// <summary>Credential snapshot for one externally managed Airwallex registration.</summary>
public sealed class AirwallexConfiguration : PaymentConfiguration
{
    private readonly AirwallexOptions _options;

    public AirwallexConfiguration(PaymentBinding binding, long revision, AirwallexOptions options)
        : base(binding, revision)
    {
        _options = (options ?? throw new ArgumentNullException(nameof(options))).Snapshot(binding);
        _options.Validate();
        if (binding.ChannelKey != PaymentProviders.Airwallex || binding.ProviderKey != _options.ProviderKey ||
            binding.Address.UseSandbox != _options.UseSandbox || binding.MerchantId != _options.ClientId ||
            binding.AccountId != _options.OnBehalfOfAccountId || binding.LoginAsAccountId != _options.LoginAsAccountId ||
            _options.CustomBaseUrl != null)
            throw new ArgumentException("Airwallex identity or environment does not match the binding.");
        _options.UtcNow = () => DateTimeOffset.UtcNow;
    }

    internal sealed class Factory : IPaymentProviderFactory
    {
        internal static readonly Factory Instance = new();
        public PaymentProviderKey ChannelKey => PaymentProviders.Airwallex;
        public IPaymentProvider Create(PaymentConfiguration configuration, IPaymentHttpTransport transport) =>
            new AirwallexPaymentProvider(transport, ((AirwallexConfiguration)configuration)._options);
    }
}

public static partial class AirwallexGatewayBuilderExtensions
{
    private sealed record BankQuery(string Method, string? Country);
    private static readonly PaymentOperation<BankQuery, IReadOnlyList<AirwallexBankInfo>> Banks =
        new(PaymentProviders.Airwallex, true, (provider, query, ct) =>
            ((IAirwallexPaymentProvider)provider).GetAvailableBanksAsync(query.Method, query.Country, ct));

    internal static PaymentProviderDescriptor DescribeOperations(PaymentProviderDescriptor descriptor, bool canManageWebhooks)
    {
        if (descriptor.SupportsPayments)
            descriptor = descriptor.WithOperation(PaymentCapability.QueryBanks, Banks);
        return canManageWebhooks
            ? descriptor.WithOperation(PaymentCapability.ManageWebhooks, WebhookOperations)
            : descriptor;
    }

    private static void RegisterOperations(IPaymentRegistrationBuilder builder)
    {
        builder.AddOperation(Banks);
    }

    /// <summary>Enable the Airwallex factory for externally managed merchants.</summary>
    public static TBuilder AddAirwallex<TBuilder>(this TBuilder builder) where TBuilder : IPaymentRegistrationBuilder
    {
        if (builder == null) throw new ArgumentNullException(nameof(builder));
        RegisterOperations(builder);
        builder.AddProviderFactory(AirwallexConfiguration.Factory.Instance);
        return builder;
    }

    public static TBuilder AddAirwallex<TBuilder>(this TBuilder builder, PaymentBinding binding, AirwallexOptions options,
        MerchantState state = MerchantState.Active, long revision = 1) where TBuilder : IPaymentRegistrationBuilder
    {
        if (builder == null) throw new ArgumentNullException(nameof(builder));
        RegisterOperations(builder);
        if (binding == null) throw new ArgumentNullException(nameof(binding));
        var snapshot = (options ?? throw new ArgumentNullException(nameof(options))).Snapshot(binding);
        builder.AddFixedProvider(binding, transport => new AirwallexPaymentProvider(transport, snapshot), state, revision);
        return builder;
    }

    public static Task<IReadOnlyList<AirwallexBankInfo>> GetAirwallexBanksAsync(this IPaymentGateway gateway,
        PaymentBinding binding, string paymentMethodType, string? countryCode = null, CancellationToken cancellationToken = default) =>
        gateway.ExecuteAsync(binding, Banks, new BankQuery(paymentMethodType, countryCode), cancellationToken);
}
