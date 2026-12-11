namespace GlobalPay.Routing;

/// <summary>
/// Default rule-based router that scores registered providers against <see cref="PaymentRouteCriteria"/>
/// and returns the matching <see cref="PaymentProviderKey"/>.
/// </summary>
public sealed class DefaultPaymentRouter : IPaymentRouter
{
    public PaymentProviderKey ResolveProviderKey(
        PaymentRouteCriteria criteria,
        IReadOnlyCollection<IPaymentProvider> registeredProviders)
    {
        if (criteria is null) throw new ArgumentNullException(nameof(criteria));
        if (registeredProviders is null || registeredProviders.Count == 0)
        {
            throw new GlobalPayException("No payment providers are registered in the gateway.");
        }

        IPaymentProvider? bestMatch = null;
        int bestScore = -1;
        int bestPriority = int.MaxValue;

        foreach (var provider in registeredProviders)
        {
            var desc = provider.Descriptor;
            int score = EvaluateCandidate(criteria, desc);
            if (score < 0)
            {
                continue;
            }

            if (score > bestScore || (score == bestScore && desc.Priority < bestPriority))
            {
                bestMatch = provider;
                bestScore = score;
                bestPriority = desc.Priority;
            }
        }

        if (bestMatch is null)
        {
            throw new GlobalPayException(
                $"No registered payment provider matched route criteria (Currency={criteria.Currency}, Country={criteria.CountryCode}, Method={criteria.PaymentMethod}, Wallet={criteria.WalletBrand}).");
        }

        return bestMatch.ProviderKey;
    }

    private static int EvaluateCandidate(PaymentRouteCriteria criteria, PaymentProviderDescriptor desc)
    {
        int score = 0;

        // 1. Wallet brand filter (strongest specific match)
        if (!string.IsNullOrWhiteSpace(criteria.WalletBrand))
        {
            if (!ContainsIgnoreCase(desc.SupportedWalletBrands, criteria.WalletBrand!))
            {
                return -1;
            }
            score += 50;
        }

        // 2. Currency filter
        if (criteria.Currency.HasValue && !string.IsNullOrEmpty(criteria.Currency.Value.Code))
        {
            if (desc.SupportedCurrencies.Count > 0 && !desc.SupportedCurrencies.Contains(criteria.Currency.Value))
            {
                return -1;
            }
            score += 20;
        }

        // 3. Country filter
        if (!string.IsNullOrWhiteSpace(criteria.CountryCode))
        {
            if (desc.SupportedCountries.Count > 0 && !ContainsIgnoreCase(desc.SupportedCountries, criteria.CountryCode!))
            {
                return -1;
            }
            score += 15;
        }

        // 4. Payment method filter
        if (criteria.PaymentMethod != PaymentMethodType.Any)
        {
            if (desc.SupportedMethods.Count > 0 && !desc.SupportedMethods.Contains(criteria.PaymentMethod))
            {
                return -1;
            }
            score += 10;
        }

        return score;
    }

    private static bool ContainsIgnoreCase(IEnumerable<string> collection, string target)
    {
        foreach (var item in collection)
        {
            if (string.Equals(item, target, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }
}
