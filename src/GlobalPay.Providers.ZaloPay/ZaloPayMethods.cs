using System.Text;
using System.Text.Json;

namespace GlobalPay.Providers.ZaloPay;

public sealed partial class ZaloPayPaymentProvider
{
    public Task<IReadOnlyList<AvailablePaymentMethod>> GetAvailablePaymentMethodsAsync(
        AvailablePaymentMethodsQuery? query = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(Descriptor.FilterMethods(query));
    }

    private static IReadOnlyList<AvailablePaymentMethod> BuildMethods(ZaloPayOptions options)
    {
        var methods = new List<AvailablePaymentMethod>();
        void Add(string code, string name, PaymentMethodType category, string flow) =>
            methods.Add(new AvailablePaymentMethod
            {
                ProviderKey = options.ProviderKey, MethodCode = code, DisplayName = name, Category = category,
                Flows = Array.AsReadOnly(new[] { flow }), SupportedCurrencies = Array.AsReadOnly(new[] { Currency.VND }),
                SupportedCountries = Array.AsReadOnly(new[] { "VN" }), MinimumAmount = options.MinimumPaymentVnd,
                MaximumAmount = options.MaximumPaymentVnd
            });

        Add("zalopayapp", "ZaloPay Wallet", PaymentMethodType.Wallet, "redirect");
        Add("vietqr", "VietQR", PaymentMethodType.QrCode, "qrcode");
        Add("gateway", "ZaloPay Gateway", PaymentMethodType.RedirectGateway, "redirect");
        if (options.EnableInternationalCard) Add("international_card", "International Card", PaymentMethodType.Card, "redirect");
        if (options.EnableDomesticCard) Add("domestic_card", "Domestic Card / Account", PaymentMethodType.Card, "redirect");
        return methods;
    }

    private static string[] Preferences(string method) => method switch
    {
        "domestic_card" => new[] { "domestic_card", "account" },
        "international_card" or "vietqr" => new[] { method },
        _ => Array.Empty<string>()
    };

    private sealed class Checkout : PaymentPreparation
    {
        private readonly string _defaultBank;
        private readonly string? _defaultUserDigest;
        private readonly bool _legacyCards;
        private readonly Func<DateTimeOffset> _clock;

        public Checkout(ZaloPayOptions options) : base(options.DefaultCallbackUrl)
        {
            _defaultBank = options.DefaultBankCode;
            _defaultUserDigest = EndpointVersion(options.DefaultAppUser);
            _legacyCards = options.EnableLegacyCardBankCodes;
            _clock = options.UtcNow;
            RequiresExternalCallback = true;
        }

        // The effective redirect is promoted into ReturnUrl and covered by the common
        // fingerprint. The product alone cannot distinguish legacy ATM/CC from gateway mode.
        protected override string GetChannelTerms(CreatePaymentRequest request) =>
            EffectiveBank((request.ProviderOptions as ZaloPayPaymentOptions)?.BankCode, request.PaymentMethodCode);

        protected override string GetCorrelationTerm(CreatePaymentRequest request) =>
            EndpointVersion(request.CustomerId) ?? _defaultUserDigest ?? throw new ArgumentException("ZaloPay requires app_user.");

        protected override IReadOnlyList<string?>? GetOrderDetails(CreatePaymentRequest request)
        {
            if (request.ProviderOptions is not ZaloPayPaymentOptions options) return null;
            var items = string.IsNullOrWhiteSpace(options.ItemsJson) || options.ItemsJson == "[]" ? null : options.ItemsJson;
            string? custom = null;
            if (!string.IsNullOrWhiteSpace(options.EmbedDataJson))
            {
                // Redirect and preferred methods already map to reserved first-class fields. A restored
                // request may omit their original JSON. Preserve the complete source when it has extra data.
                using var document = JsonDocument.Parse(options.EmbedDataJson!);
                if (document.RootElement.EnumerateObject().Any(p => p.Name is not ("redirecturl" or "preferred_payment_method")))
                    custom = options.EmbedDataJson;
            }
            if (items == null && custom == null && options.ExplicitAppTimeMs == null) return null;
            return new[] { items, custom, options.ExplicitAppTimeMs?.ToString(System.Globalization.CultureInfo.InvariantCulture) };
        }

        public override CreatePaymentRequest Prepare(PaymentProviderDescriptor descriptor, CreatePaymentRequest request)
        {
            if (request.ProviderOptions is not (null or ZaloPayPaymentOptions))
                throw new ArgumentException("Expected ZaloPay options.");
            var options = request.ProviderOptions as ZaloPayPaymentOptions;
            long time = ResolveCreateTime(_clock(), options?.ExplicitAppTimeMs);
            var id = request.ProviderOrderId ?? FormatAppTransId(request.PaymentAttemptId ?? request.ResolveRequestId()
                ?? throw new ArgumentException("Reserve a stable payment attempt ID."), time);
            ValidateOrderId(id, time);
            var (bank, _, code, redirect) = SelectMethod(request, options, descriptor, _defaultBank, _legacyCards);
            if (bank is "CC" or "ATM")
                options = (options ?? new ZaloPayPaymentOptions()) with { BankCode = bank };
            return request with
            {
                PaymentMethodCode = code, ProviderOrderId = id, ProviderOptions = options, ReturnUrl = redirect
            };
        }
    }

    private static string EffectiveBank(string? bank, string? method) =>
        bank ?? (method == "zalopayapp" ? "zalopayapp" : "");

    private static (string Bank, string Json, string Code, string? Redirect) SelectMethod(CreatePaymentRequest request,
        ZaloPayPaymentOptions? options, PaymentProviderDescriptor descriptor, string defaultBank, bool legacyCards)
    {
        // Preserve the merchant's extension fields. Build and sign the exact JSON sent on the wire.
        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(options?.EmbedDataJson) ? "{}" : options!.EmbedDataJson!);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) throw new ArgumentException("embed_data must be a JSON object.");
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in root.EnumerateObject())
            if (!keys.Add(property.Name)) throw new ArgumentException("Duplicate embed_data field.");

        string? bank = options?.BankCode;
        if (bank == null && request.PreferredMethod == PaymentMethodType.Any && request.PaymentMethodCode == null &&
            !keys.Contains("preferred_payment_method")) bank = defaultBank;
        string? bankProduct = bank switch
        {
            null or "" => null,
            "zalopayapp" => "zalopayapp",
            "CC" when legacyCards => "international_card",
            "ATM" when legacyCards => "domestic_card",
            _ => throw new ArgumentException("Unsupported or disabled ZaloPay bank code.")
        };

        string?[]? supplied = null;
        if (root.TryGetProperty("preferred_payment_method", out var preferred))
        {
            if (preferred.ValueKind != JsonValueKind.Array || preferred.EnumerateArray().Any(x => x.ValueKind != JsonValueKind.String))
                throw new ArgumentException("Invalid preferred_payment_method.");
            supplied = preferred.EnumerateArray().Select(x => x.GetString()).ToArray();
        }
        var method = descriptor.Methods.FirstOrDefault(m =>
            (request.PreferredMethod == PaymentMethodType.Any || request.PreferredMethod == m.Category) &&
            (request.PaymentMethodCode == null || request.PaymentMethodCode == m.MethodCode) &&
            (bankProduct == null || bankProduct == m.MethodCode) && (bank != "" || m.MethodCode != "zalopayapp") &&
            (bank != "" || request.PreferredMethod != PaymentMethodType.Any || request.PaymentMethodCode != null ||
                supplied != null || m.MethodCode == "gateway") &&
            (supplied == null || (m.MethodCode != "zalopayapp" && supplied.SequenceEqual(Preferences(m.MethodCode)))) &&
            m.SupportsAmount(request.Amount)) ?? throw new ArgumentException("Conflicting, disabled or out-of-range ZaloPay method.");
        bank = EffectiveBank(bank, method.MethodCode);
        if (bank.Length > 0 && supplied != null)
            throw new ArgumentException("Cannot combine an explicit bank code with gateway method preferences.");

        string? redirect = request.ReturnUrl;
        bool embedded = root.TryGetProperty("redirecturl", out var url);
        if (embedded)
        {
            string? value = url.ValueKind == JsonValueKind.String ? url.GetString() : null;
            // Prepared requests already carry the effective URL, including an originally
            // embedded URL. An extension added during recovery must not override it.
            if (request.SelectionFingerprint != null && (value == null || value != redirect))
                throw new GlobalPayException("The reserved redirect URL has changed.", descriptor.ProviderKey, "PAYMENT_ROUTE_CHANGED");
            if (string.IsNullOrWhiteSpace(value) || (!string.IsNullOrWhiteSpace(redirect) && redirect != value))
                throw new ArgumentException("Invalid or conflicting redirect URLs.");
            redirect = value;
        }

        using var bytes = new MemoryStream();
        using (var writer = new Utf8JsonWriter(bytes))
        {
            writer.WriteStartObject();
            foreach (var property in root.EnumerateObject()) property.WriteTo(writer);
            if (!embedded && !string.IsNullOrWhiteSpace(redirect)) writer.WriteString("redirecturl", redirect);
            if (bank.Length == 0 && supplied == null)
            {
                writer.WriteStartArray("preferred_payment_method");
                foreach (var value in Preferences(method.MethodCode)) writer.WriteStringValue(value);
                writer.WriteEndArray();
            }
            writer.WriteEndObject();
        }
        return (bank, Encoding.UTF8.GetString(bytes.ToArray()), method.MethodCode, redirect);
    }
}
