using System.Text.Json;
using System.Text.Json.Serialization;
using Xunit;

namespace GlobalPay.UnitTests;

public sealed class ContractTests
{
    [Theory]
    [InlineData("airwallex")]
    [InlineData("momo")]
    [InlineData("zalopay")]
    public async Task ConflictingLegacyReferenceFailsBeforeLoginOrDispatch(string channel)
    {
        var handler = new RecordedHttpMessageHandler((_, _, _) => throw new InvalidOperationException());
        using var client = new HttpClient(handler);
        var transport = new Http.DefaultPaymentHttpTransport(client);
        IRefundablePaymentProvider provider = channel switch
        {
            "momo" => new Providers.Momo.MomoPaymentProvider(transport, new() { PartnerCode = "p", AccessKey = "a", SecretKey = "s" }),
            "zalopay" => new Providers.ZaloPay.ZaloPayPaymentProvider(transport, new() { AppId = 42, Key1 = "k", Key2 = "k" }),
            _ => new Providers.Airwallex.AirwallexPaymentProvider(transport, new() { ClientId = "c", ApiKey = "k" })
        };
        var ids = new PaymentIdentifiers
        {
            ProviderKey = provider.ProviderKey, MerchantOrderId = "o", ProviderOrderId = "pi",
            ProviderTransactionId = channel == "airwallex" ? null : "777"
        };
        await Assert.ThrowsAsync<ArgumentException>(() => provider.QueryPaymentAsync(new QueryPaymentRequest
        {
            Payment = ids, MerchantOrderId = "o", ProviderTransactionId = "111"
        }));
        await Assert.ThrowsAsync<ArgumentException>(() => provider.RefundAsync(new RefundRequest
        {
            Payment = ids, MerchantOrderId = "o", MerchantRefundId = "r",
            RefundAmount = Money.Vnd(50000), ProviderTransactionId = "111"
        }));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public void FormattingReservationsAndRequestsDoesNotExpandPersonalOrSignedFields()
    {
        const string marker = "private";
        var binding = new PaymentBinding(new PaymentAddress(marker, true, PaymentProviders.Momo), marker, PaymentProviders.Momo, marker);
        var options = new Providers.Momo.MomoPaymentOptions { ExtraData = marker };
        var order = new CreatePaymentRequest
        {
            MerchantOrderId = marker, CustomerId = marker, ReturnUrl = marker, SelectionFingerprint = marker,
            Amount = Money.Vnd(50000), ProviderOptions = options
        };
        object[] records =
        {
            order, options, new PaymentSelection(binding, 1, order),
            new Providers.ZaloPay.ZaloPayPaymentOptions { EmbedDataJson = marker },
            new Providers.Airwallex.AirwallexPaymentOptions { OnBehalfOfAccountId = marker },
            new QueryPaymentRequest { MerchantOrderId = marker },
            new RefundRequest { MerchantOrderId = marker, MerchantRefundId = marker, RefundAmount = order.Amount },
            new QueryRefundRequest { MerchantRefundId = marker, ProviderRefundRequestId = marker },
            WebhookRawContext.FromUtf8(marker)
        };
        Assert.All(records, record => Assert.DoesNotContain(marker, record.ToString()));
        Assert.Equal(marker, order.CustomerId);
    }

    [Fact]
    public void FormattingAResultNeverPrintsCheckoutSecretsOrUntrustedFields()
    {
        var action = new PaymentNextAction
        {
            ActionType = NextActionType.ClientSdk, ClientSecret = "private-secret",
            RedirectUrl = "https://pay.example/private-token", QrCodeContent = "private-qr", DeepLinkUrl = "private-link"
        };
        var payment = new PaymentResult
        {
            ProviderKey = PaymentProviders.Airwallex, MerchantOrderId = "private-order",
            ProviderTransactionId = "private-legacy-token", NextAction = action,
            Amount = Money.Usd(10), Status = PaymentStatus.RequiresAction, StatusMessage = "private-message"
        };
        Assert.DoesNotContain("private", action.ToString());
        Assert.DoesNotContain("private", $"{payment}");
        Assert.Contains("RequiresAction", payment.ToString());
        Assert.Equal("private-secret", payment.NextAction.ClientSecret);
    }

    [Fact]
    public void CannotReuseAnotherRegistrationOrOrderOrOverrideThePersistedId()
    {
        var payment = new PaymentIdentifiers
        {
            ProviderKey = PaymentProviders.Momo, MerchantOrderId = "order", ProviderOrderId = "channel"
        };
        var query = new QueryPaymentRequest { MerchantOrderId = "order", Payment = payment };
        Assert.Equal("channel", query.ResolveOrderId(PaymentProviders.Momo));
        Assert.Throws<ArgumentException>(() => query.ResolveOrderId(PaymentProviders.ZaloPay));
        Assert.Throws<ArgumentException>(() => (query with { MerchantOrderId = "x" }).ResolveOrderId(PaymentProviders.Momo));
        Assert.Throws<ArgumentException>(() => (query with { ProviderOrderId = "x" }).ResolveOrderId(PaymentProviders.Momo));
        var request = new CreatePaymentRequest { MerchantOrderId = "order", PaymentAttemptId = "attempt", Amount = Money.Usd(1) };
        Assert.Equal("attempt", request.ResolveRequestId());
        Assert.Throws<ArgumentException>(() => (request with { ProviderRequestId = "x", IdempotencyKey = "y" }).ResolveRequestId());
    }

    private sealed record TestAuthorization(string ProviderAuthorizationId) : IPaymentAuthorization;

    [Fact]
    public void AuthorizationIsSeparateFromPersistentPaymentReferences()
    {
        var result = new PaymentResult
        {
            ProviderKey = PaymentProviders.Momo, MerchantOrderId = "order", ProviderTransactionId = "12345",
            Status = PaymentStatus.Authorized, Amount = Money.Vnd(50000),
            Identifiers = new PaymentIdentifiers { ProviderKey = PaymentProviders.Momo, ProviderRequestId = "12345" }
        };
        Assert.Null(result.Authorization);
        var authorized = result with { Authorization = new TestAuthorization("private-hold") };
        Assert.Equal("private-hold", authorized.Authorization.ProviderAuthorizationId);
        Assert.Null(authorized.Identifiers!.ProviderTransactionId);
        Assert.Equal("12345", authorized.Identifiers.ProviderRequestId);
        Assert.DoesNotContain("private-hold", authorized.ToString());
        var serialized = JsonSerializer.Serialize(authorized, PaymentResultTestContext.Default.PaymentResult);
        Assert.DoesNotContain("private-hold", serialized);
        Assert.DoesNotContain("\"Authorization\"", serialized);
    }

    [Fact]
    public void CapturedAmountsDistinguishUnknownZeroAndPartialFromOrderValue()
    {
        var result = new PaymentResult
        {
            ProviderKey = PaymentProviders.Airwallex, MerchantOrderId = "o", ProviderTransactionId = "pi",
            Amount = Money.Eur(100), Status = PaymentStatus.Pending
        };
        var payment = new WebhookEvent
        {
            ProviderKey = result.ProviderKey, MerchantOrderId = "o", ProviderTransactionId = "pi",
            EventId = "e", EventType = "payment_intent.succeeded", Amount = result.Amount, PaymentStatus = result.Status
        };
        Assert.Null(result.CapturedAmount);
        Assert.Null(payment.CapturedAmount);
        foreach (var value in new[] { Money.Eur(0), Money.Eur(80), Money.Eur(100) })
        {
            var observed = new PaymentNotification(payment with { CapturedAmount = value });
            var updated = result with { CapturedAmount = observed.Payment.CapturedAmount };
            Assert.Equal(value, updated.CapturedAmount);
            Assert.Equal(Money.Eur(100), updated.Amount);
        }
    }

    [Fact]
    public void ObservedPaymentMetadataIsAnOrdinalSnapshotAndIsNotLogged()
    {
        var source = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["type"] = "private-value" };
        var result = new PaymentResult
        {
            ProviderKey = PaymentProviders.Airwallex, MerchantOrderId = "o", ProviderTransactionId = "pi",
            Amount = Money.Hkd(100), Status = PaymentStatus.Succeeded, Metadata = source
        };
        var notice = new WebhookEvent
        {
            ProviderKey = result.ProviderKey, MerchantOrderId = "o", ProviderTransactionId = "pi",
            EventId = "e", EventType = "payment_intent.succeeded", Amount = result.Amount,
            PaymentStatus = result.Status, Metadata = source
        };
        source.Clear();
        foreach (var snapshot in new[] { result.Metadata!, notice.Metadata! })
        {
            Assert.Equal("private-value", snapshot["type"]);
            Assert.False(snapshot.ContainsKey("TYPE"));
            Assert.Throws<NotSupportedException>(() => ((IDictionary<string, string>)snapshot).Clear());
        }
        Assert.Null((result with { Metadata = null }).Metadata);
        Assert.Empty((notice with { Metadata = source }).Metadata!);
        Assert.DoesNotContain("private-value", result.ToString());
        Assert.DoesNotContain("private-value", new PaymentNotification(notice).ToString());
        Assert.DoesNotContain("private-value", JsonSerializer.Serialize(result, PaymentResultTestContext.Default.PaymentResult));
        Assert.DoesNotContain("private-value", JsonSerializer.Serialize(notice, PaymentResultTestContext.Default.WebhookEvent));
    }

    [Fact]
    public void RefundQueryDoesNotInventAnAmountOrTransactionId()
    {
        var result = new RefundQueryResult
        {
            Identifiers = new RefundIdentifiers
            {
                ProviderKey = PaymentProviders.ZaloPay, MerchantRefundId = "r", ProviderRefundRequestId = "channel-r"
            },
            Status = RefundStatus.Pending, RawStatusCode = "3"
        };
        Assert.Null(result.ConfirmedAmount);
        Assert.Null(result.Identifiers.ProviderRefundId);
    }
}

[JsonSerializable(typeof(PaymentResult))]
[JsonSerializable(typeof(WebhookEvent))]
internal partial class PaymentResultTestContext : JsonSerializerContext { }
