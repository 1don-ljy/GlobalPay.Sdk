using Xunit;

namespace GlobalPay.UnitTests;

public sealed class MoneyBoundaryTests
{
    [Theory]
    [InlineData("vnd", 2)]
    [InlineData(" USD ", 0)]
    [InlineData("BHD", 2)]
    [InlineData("JPY", 1)]
    [InlineData("ABC", -1)]
    [InlineData("ABC", 29)]
    [InlineData("A2C", 2)]
    [InlineData("ÆBC", 2)]
    public void InvalidCurrencyFailsAtConstruction(string code, int digits) =>
        Assert.ThrowsAny<ArgumentException>(() => new Currency(code, digits));

    [Fact]
    public void PrecisionIsPartOfMoneyAndDictionaryIdentity()
    {
        var a = new Currency(" abc ", 5);
        var b = new Currency("ABC", 5);
        var c = new Currency("ABC", 2);
        Assert.Equal(new Money(1, a), new Money(1, b));
        Assert.NotEqual(new Money(1, a), new Money(1, c));
        Assert.Equal(100000, new Money(1, b).ToMinorUnits());
        var map = new Dictionary<Currency, int> { [a] = 1, [c] = 2 };
        Assert.Equal(1, map[b]);
        Assert.Equal(2, map.Count);
        Assert.Equal(1, Money.FromMinor(1, new Currency("ABC", 28)).ToMinorUnits());
    }

    [Fact]
    public void RoundTripsAndDetectsPrecisionLossOverflowAndDefault()
    {
        Assert.Equal(50000, Money.FromMajorExact(50000, new Currency("vnd")).ToMinorUnits());
        Assert.Equal(1234, Money.FromMajorExact(1.234m, new Currency("KWD")).ToMinorUnits());
        Assert.Equal(101, Money.Usd(1.005m).ToMinorUnits());
        Assert.Equal(-101, Money.Usd(-1.005m).ToMinorUnits());
        Assert.Throws<ArgumentException>(() => Money.FromMajorExact(1.005m, Currency.USD));
        Assert.Throws<ArgumentException>(() => Money.FromMajorExact(0.5m, Currency.VND));
        Assert.Throws<InvalidOperationException>(() => default(Money).ToMinorUnits());
        Assert.Throws<ArgumentException>(() => new Money(1, default));
        Assert.Throws<ArgumentOutOfRangeException>(() => default(Money).EnsurePositive());
        Assert.Equal(long.MaxValue, Money.FromMinor(long.MaxValue, Currency.USD).ToMinorUnits());
        Assert.Throws<OverflowException>(() => new Money((decimal)long.MaxValue + 1, Currency.VND).ToMinorUnits());
        Assert.Throws<OverflowException>(() => Money.Usd(decimal.MaxValue).ToMinorUnits());
    }
}
