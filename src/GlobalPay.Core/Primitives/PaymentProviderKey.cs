namespace GlobalPay;

/// <summary>
/// Strongly-typed case-insensitive identifier for a payment provider or tenant-specific channel registration.
/// Eliminates magic strings while remaining extensible across independent NuGet provider packages.
/// </summary>
public readonly struct PaymentProviderKey : IEquatable<PaymentProviderKey>, IComparable<PaymentProviderKey>
{
    public string Value { get; }

    [System.Text.Json.Serialization.JsonConstructor]
    public PaymentProviderKey(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException("Provider key cannot be null or whitespace.", nameof(value));
        }

        Value = value.Trim().ToLowerInvariant();
    }

    public bool IsEmpty => string.IsNullOrEmpty(Value);

    public bool Equals(PaymentProviderKey other) =>
        string.Equals(Value, other.Value, StringComparison.OrdinalIgnoreCase);

    public override bool Equals(object? obj) =>
        obj is PaymentProviderKey other && Equals(other);

    public override int GetHashCode() =>
        Value is null ? 0 : StringComparer.OrdinalIgnoreCase.GetHashCode(Value);

    public int CompareTo(PaymentProviderKey other) =>
        StringComparer.OrdinalIgnoreCase.Compare(Value, other.Value);

    public override string ToString() => Value ?? string.Empty;

    public static bool operator ==(PaymentProviderKey left, PaymentProviderKey right) => left.Equals(right);
    public static bool operator !=(PaymentProviderKey left, PaymentProviderKey right) => !left.Equals(right);

    public static implicit operator string(PaymentProviderKey key) => key.Value;
    public static explicit operator PaymentProviderKey(string value) => new(value);
}

/// <summary>
/// Built-in well-known payment provider keys. Individual provider packages also expose their own constants.
/// </summary>
public static class PaymentProviders
{
    public static readonly PaymentProviderKey Airwallex = new("airwallex");
    public static readonly PaymentProviderKey Momo = new("momo");
    public static readonly PaymentProviderKey ZaloPay = new("zalopay");
}
