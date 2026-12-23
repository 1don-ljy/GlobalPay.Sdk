using GlobalPay.Http;

namespace GlobalPay.Providers.Momo;

public sealed class MomoConfiguration : PaymentConfiguration
{
    private readonly MomoOptions _options;

    public MomoConfiguration(PaymentBinding binding, long revision, MomoOptions options)
        : base(binding, revision)
    {
        _options = (options ?? throw new ArgumentNullException(nameof(options))).Snapshot();
        _options.Validate();
        if (binding.ChannelKey != PaymentProviders.Momo || binding.ProviderKey != _options.ProviderKey ||
            binding.Address.UseSandbox != _options.UseSandbox || binding.MerchantId != _options.PartnerCode ||
            binding.AccountId != null || _options.CustomBaseUrl != null)
            throw new ArgumentException("Momo identity or environment does not match the binding.");
        if (!string.IsNullOrEmpty(_options.DefaultIpnUrl) &&
            (!Uri.TryCreate(_options.DefaultIpnUrl, UriKind.Absolute, out var uri) ||
             uri.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(uri.UserInfo)))
            throw new ArgumentException("A trusted HTTPS callback endpoint is required.");
        _options.BindNotificationUrl = true;
    }

    internal sealed class Factory : IPaymentProviderFactory
    {
        internal static readonly Factory Instance = new();
        public PaymentProviderKey ChannelKey => PaymentProviders.Momo;
        public IPaymentProvider Create(PaymentConfiguration configuration, IPaymentHttpTransport transport) =>
            new MomoPaymentProvider(transport, ((MomoConfiguration)configuration)._options);
    }
}

public static partial class MomoGatewayBuilderExtensions
{
    public static TBuilder AddMomo<TBuilder>(this TBuilder builder) where TBuilder : IPaymentRegistrationBuilder
    {
        if (builder == null) throw new ArgumentNullException(nameof(builder));
        builder.AddOperation(ConfirmPayment);
        builder.AddProviderFactory(MomoConfiguration.Factory.Instance);
        return builder;
    }

    public static TBuilder AddMomo<TBuilder>(this TBuilder builder, PaymentBinding binding, MomoOptions options,
        MerchantState state = MerchantState.Active, long revision = 1) where TBuilder : IPaymentRegistrationBuilder
    {
        if (builder == null) throw new ArgumentNullException(nameof(builder));
        var snapshot = (options ?? throw new ArgumentNullException(nameof(options))).Snapshot();
        builder.AddOperation(ConfirmPayment);
        builder.AddFixedProvider(binding, transport => new MomoPaymentProvider(transport, snapshot), state, revision);
        return builder;
    }
}
