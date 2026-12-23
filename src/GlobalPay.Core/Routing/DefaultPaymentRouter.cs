namespace GlobalPay.Routing;

/// <summary>Filter by merchant and product first. Lower priority wins, then the ordinal registration key.</summary>
public sealed class DefaultPaymentRouter : IPaymentRouter
{
    public PaymentProviderKey ResolveProviderKey(PaymentRouteCriteria criteria, IReadOnlyCollection<PaymentProviderDescriptor> registeredProviders)
    {
        if (criteria == null) throw new ArgumentNullException(nameof(criteria));
        if (registeredProviders == null) throw new ArgumentNullException(nameof(registeredProviders));
        var candidates = registeredProviders.Where(p => Matches(criteria, p))
            .OrderBy(p => p.Priority).ThenBy(p => p.ProviderKey).ToArray();
        if (candidates.Length == 0) throw new GlobalPayException("No registered provider matches the requested payment.",
            providerErrorCode: "PAYMENT_ROUTE_NOT_FOUND");
        var selected = candidates[0];
        if (candidates.Select(p => p.UseSandbox).Where(x => x.HasValue).Distinct().Count() > 1 ||
            (selected.ChannelKey.HasValue && candidates.Skip(1).Any(p => p.ChannelKey == selected.ChannelKey)))
            throw new GlobalPayException("Ambiguous merchant or environment. Specify a server-authorized registration key.",
                providerErrorCode: "PAYMENT_ROUTE_AMBIGUOUS");
        return selected.ProviderKey;
    }

    internal static bool Matches(PaymentRouteCriteria criteria, PaymentProviderDescriptor desc)
    {
        if (!desc.SupportsPayments) return false;
        if (criteria.ProviderKey.HasValue && criteria.ProviderKey != desc.ProviderKey) return false;
        if (criteria.ChannelKey.HasValue && criteria.ChannelKey != (desc.ChannelKey ?? desc.ProviderKey)) return false;
        if (criteria.UseSandbox.HasValue && criteria.UseSandbox != desc.UseSandbox) return false;

        var currency = criteria.Currency ?? criteria.Amount?.Currency;
        if (currency.HasValue && (string.IsNullOrEmpty(currency.Value.Code) ||
            (desc.SupportedCurrencies.Count > 0 && !desc.SupportedCurrencies.Contains(currency.Value)))) return false;
        if (criteria.Amount is { } amount && (amount.Amount <= 0 || amount.Currency != currency)) return false;

        if (!string.IsNullOrWhiteSpace(criteria.CountryCode) && desc.SupportedCountries.Count > 0 &&
            !desc.SupportedCountries.Contains(criteria.CountryCode!, StringComparer.OrdinalIgnoreCase)) return false;
        if (!string.IsNullOrWhiteSpace(criteria.WalletBrand) &&
            (criteria.PaymentMethod is not (PaymentMethodType.Any or PaymentMethodType.Wallet or PaymentMethodType.QrCode) ||
             !desc.SupportedWalletBrands.Contains(criteria.WalletBrand!, StringComparer.OrdinalIgnoreCase))) return false;
        var method = EffectiveMethod(criteria);
        if (!criteria.ProviderKey.HasValue && criteria.PaymentMethodCode == null &&
            string.IsNullOrWhiteSpace(criteria.WalletBrand) &&
            desc.Preparation?.CanAutoSelect(criteria, desc) == false) return false;
        if (criteria.ProviderKey == desc.ProviderKey && !string.IsNullOrWhiteSpace(criteria.PaymentMethodCode) &&
            !desc.Methods.Any(m => m.MethodCode == criteria.PaymentMethodCode) &&
            desc.Preparation?.SupportsExplicitProduct(criteria) == true) return true;
        if (desc.Methods.Count != 0)
            return desc.Methods.Any(m => m.IsActive && m.SupportsAmount(criteria.Amount) &&
                (method == PaymentMethodType.Any || m.Category == method) &&
                (!m.RequiresClientSelection || string.IsNullOrWhiteSpace(criteria.WalletBrand) ||
                    string.Equals(m.MethodCode, criteria.WalletBrand, StringComparison.OrdinalIgnoreCase)) &&
                (criteria.PaymentMethodCode == null || criteria.PaymentMethodCode == m.MethodCode));
        return method == PaymentMethodType.Any || desc.SupportedMethods.Count == 0 || desc.SupportedMethods.Contains(method);
    }

    internal static PaymentMethodType EffectiveMethod(PaymentRouteCriteria criteria) =>
        criteria.PaymentMethod == PaymentMethodType.Any && !string.IsNullOrWhiteSpace(criteria.WalletBrand)
            ? PaymentMethodType.Wallet : criteria.PaymentMethod;
}
