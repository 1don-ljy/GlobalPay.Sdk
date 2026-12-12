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

    private (string Bank, string Json, string Code) SelectMethod(CreatePaymentRequest request, ZaloPayPaymentOptions? options)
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
            !keys.Contains("preferred_payment_method")) bank = _options.DefaultBankCode;
        string? bankProduct = bank switch
        {
            null or "" => null,
            "zalopayapp" => "zalopayapp",
            "CC" when _options.EnableLegacyCardBankCodes => "international_card",
            "ATM" when _options.EnableLegacyCardBankCodes => "domestic_card",
            _ => throw new ArgumentException("Unsupported or disabled ZaloPay bank code.")
        };

        string?[]? supplied = null;
        if (root.TryGetProperty("preferred_payment_method", out var preferred))
        {
            if (preferred.ValueKind != JsonValueKind.Array || preferred.EnumerateArray().Any(x => x.ValueKind != JsonValueKind.String))
                throw new ArgumentException("Invalid preferred_payment_method.");
            supplied = preferred.EnumerateArray().Select(x => x.GetString()).ToArray();
        }
        var method = Descriptor.Methods.FirstOrDefault(m =>
            (request.PreferredMethod == PaymentMethodType.Any || request.PreferredMethod == m.Category) &&
            (request.PaymentMethodCode == null || request.PaymentMethodCode == m.MethodCode) &&
            (bankProduct == null || bankProduct == m.MethodCode) && (bank != "" || m.MethodCode != "zalopayapp") &&
            (bank != "" || request.PreferredMethod != PaymentMethodType.Any || request.PaymentMethodCode != null ||
                supplied != null || m.MethodCode == "gateway") &&
            (supplied == null || (m.MethodCode != "zalopayapp" && supplied.SequenceEqual(Preferences(m.MethodCode)))) &&
            m.SupportsAmount(request.Amount)) ?? throw new ArgumentException("Conflicting, disabled or out-of-range ZaloPay method.");
        bank ??= method.MethodCode == "zalopayapp" ? "zalopayapp" : "";
        if (bank.Length > 0 && supplied != null)
            throw new ArgumentException("Cannot combine an explicit bank code with gateway method preferences.");

        using var bytes = new MemoryStream();
        using (var writer = new Utf8JsonWriter(bytes))
        {
            writer.WriteStartObject();
            foreach (var property in root.EnumerateObject()) property.WriteTo(writer);
            if (!string.IsNullOrWhiteSpace(request.ReturnUrl))
            {
                if (!root.TryGetProperty("redirecturl", out var url)) writer.WriteString("redirecturl", request.ReturnUrl);
                else if (url.ValueKind != JsonValueKind.String || url.GetString() != request.ReturnUrl)
                    throw new ArgumentException("Conflicting redirect URLs.");
            }
            if (bank.Length == 0 && supplied == null)
            {
                writer.WriteStartArray("preferred_payment_method");
                foreach (var value in Preferences(method.MethodCode)) writer.WriteStringValue(value);
                writer.WriteEndArray();
            }
            writer.WriteEndObject();
        }
        return (bank, Encoding.UTF8.GetString(bytes.ToArray()), method.MethodCode);
    }
}
