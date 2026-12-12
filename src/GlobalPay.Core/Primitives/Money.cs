using System.Globalization;

namespace GlobalPay;

/// <summary>
/// ISO-4217 currency representation with built-in decimal exponent rules.
/// Prevents 100x scaling bugs between zero-decimal currencies (VND, JPY) and two-decimal currencies (USD, EUR).
/// </summary>
public readonly struct Currency : IEquatable<Currency>
{
    public string Code { get; }
    public int DecimalDigits { get; }

    public Currency(string code, int? decimalDigits = null)
    {
        if (string.IsNullOrWhiteSpace(code) || code.Trim().Length != 3 ||
            code.Trim().Any(c => c is not (>= 'A' and <= 'Z' or >= 'a' and <= 'z')))
        {
            throw new ArgumentException("Currency code must be a 3-letter ISO-4217 code.", nameof(code));
        }

        Code = code.Trim().ToUpperInvariant();
        int? standard = BuiltInDigits(Code);
        if (decimalDigits is < 0 or > 28 || (standard.HasValue && decimalDigits.HasValue && standard != decimalDigits))
            throw new ArgumentOutOfRangeException(nameof(decimalDigits), $"Invalid precision for {Code}.");

        DecimalDigits = standard ?? decimalDigits ?? 2;
    }

    public static readonly Currency USD = new("USD", 2);
    public static readonly Currency EUR = new("EUR", 2);
    public static readonly Currency GBP = new("GBP", 2);
    public static readonly Currency HKD = new("HKD", 2);
    public static readonly Currency SGD = new("SGD", 2);
    public static readonly Currency CNY = new("CNY", 2);
    public static readonly Currency AUD = new("AUD", 2);
    public static readonly Currency VND = new("VND", 0);
    public static readonly Currency JPY = new("JPY", 0);
    public static readonly Currency KRW = new("KRW", 0);

    private static int? BuiltInDigits(string code) => code switch
    {
        "VND" or "JPY" or "KRW" or "CLP" or "PYG" or "ISK" or "UGX" or "VUV" or "XAF" or "XOF" => 0,
        "BHD" or "JOD" or "KWD" or "OMR" or "TND" => 3,
        "USD" or "EUR" or "GBP" or "HKD" or "SGD" or "CNY" or "AUD" => 2,
        _ => null
    };

    public bool Equals(Currency other) =>
        DecimalDigits == other.DecimalDigits && string.Equals(Code, other.Code, StringComparison.OrdinalIgnoreCase);

    public override bool Equals(object? obj) => obj is Currency other && Equals(other);

    public override int GetHashCode() =>
        Code is null ? 0 : StringComparer.OrdinalIgnoreCase.GetHashCode(Code) ^ DecimalDigits;

    public override string ToString() => Code ?? string.Empty;

    public static bool operator ==(Currency left, Currency right) => left.Equals(right);
    public static bool operator !=(Currency left, Currency right) => !left.Equals(right);
}

/// <summary>
/// Immutable Monetary value object that safely converts between major units (e.g., 10.50 USD)
/// and minor integer units (e.g., 1050 cents or 150000 VND).
/// </summary>
public readonly struct Money : IEquatable<Money>
{
    public decimal Amount { get; }
    public Currency Currency { get; }

    public Money(decimal amount, Currency currency)
    {
        if (string.IsNullOrEmpty(currency.Code))
        {
            throw new ArgumentException("Currency must be specified.", nameof(currency));
        }

        Amount = Math.Round(amount, currency.DecimalDigits, MidpointRounding.AwayFromZero);
        Currency = currency;
    }

    public static Money FromMajor(decimal majorAmount, Currency currency) => new(majorAmount, currency);

    public static Money FromMajor(decimal majorAmount, string currencyCode) =>
        new(majorAmount, new Currency(currencyCode));

    /// <summary>Reject fractional minor units. The legacy constructor continues to round ties away from zero.</summary>
    public static Money FromMajorExact(decimal amount, Currency currency)
    {
        var value = new Money(amount, currency);
        if (value.Amount != amount)
            throw new ArgumentException("Amount contains fractional minor units.", nameof(amount));
        return value;
    }

    public void EnsurePositive()
    {
        if (string.IsNullOrEmpty(Currency.Code) || Amount <= 0)
            throw new ArgumentOutOfRangeException(nameof(Amount), "A positive amount with a valid currency is required.");
    }

    public static Money FromMinor(long minorUnits, Currency currency)
    {
        decimal divisor = GetScaleFactor(currency.DecimalDigits);
        return new Money(minorUnits / divisor, currency);
    }

    public static Money Usd(decimal amount) => new(amount, Currency.USD);
    public static Money Eur(decimal amount) => new(amount, Currency.EUR);
    public static Money Sgd(decimal amount) => new(amount, Currency.SGD);
    public static Money Hkd(decimal amount) => new(amount, Currency.HKD);
    public static Money Vnd(long amount) => new(amount, Currency.VND);

    /// <summary>
    /// Returns the amount in minor units (e.g. 10.50 USD -> 1050, 150000 VND -> 150000).
    /// Used by integer-based gateways like MoMo and ZaloPay.
    /// </summary>
    public long ToMinorUnits()
    {
        if (string.IsNullOrEmpty(Currency.Code))
            throw new InvalidOperationException("Currency must be specified.");
        return checked((long)(Amount * GetScaleFactor(Currency.DecimalDigits)));
    }

    /// <summary>
    /// Formats major unit amount using InvariantCulture according to the currency's decimal precision.
    /// </summary>
    public string ToMajorString() =>
        Amount.ToString($"F{Currency.DecimalDigits}", CultureInfo.InvariantCulture);

    private static decimal GetScaleFactor(int digits)
    {
        decimal factor = 1m;
        for (int i = 0; i < digits; i++) factor *= 10m;
        return factor;
    }

    public bool Equals(Money other) => Amount == other.Amount && Currency.Equals(other.Currency);
    public override bool Equals(object? obj) => obj is Money other && Equals(other);
    public override int GetHashCode() => Amount.GetHashCode() ^ Currency.GetHashCode();
    public override string ToString() => $"{ToMajorString()} {Currency.Code}";

    public static bool operator ==(Money left, Money right) => left.Equals(right);
    public static bool operator !=(Money left, Money right) => !left.Equals(right);
}
