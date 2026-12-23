using System.Globalization;
using System.Net.Http;
using GlobalPay.Providers.Momo.Models;

namespace GlobalPay.Providers.Momo;

public sealed partial class MomoPaymentProvider
{
    private static RefundStatus MapRefundStatus(int resultCode) => resultCode switch
    {
        0 => RefundStatus.Succeeded,
        _ when IsFinalRejection(resultCode) => RefundStatus.Failed,
        _ => RefundStatus.Pending
    };

    private (RefundStatus Status, string? Transaction, Money? Amount) ReadRefundEvidence(
        int resultCode, long? transId, long? reportedAmount, Money? expectedAmount,
        int? detailCode = null, string? expectedTransaction = null)
    {
        var status = MapRefundStatus(detailCode ?? resultCode);
        string? transaction = transId is > 0 ? transId.Value.ToString(CultureInfo.InvariantCulture) : null;
        // Failed refunds can have transId = 0. An explicit amount still needs to match the reservation.
        Money? amount = reportedAmount is { } value ? Money.Vnd(value) : null;
        if (reportedAmount is <= 0 || (amount != null && expectedAmount != null && amount != expectedAmount) ||
            (transaction != null && expectedTransaction != null && transaction != expectedTransaction) ||
            (status == RefundStatus.Succeeded && (transaction == null || amount == null)))
            throw new PaymentProtocolException("MoMo refund does not match the reservation.", ProviderKey,
                new MomoRefundConflictException(ProviderKey, status, transaction, amount, resultCode, detailCode));

        return (status, transaction, amount);
    }

    /// <summary>Query by the refund orderId. A successful lookup alone never proves a successful refund.</summary>
    public async Task<RefundQueryResult> QueryRefundAsync(QueryRefundRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request == null) throw new ArgumentNullException(nameof(request));
        if (string.IsNullOrWhiteSpace(request.MerchantRefundId) || string.IsNullOrWhiteSpace(request.ProviderRefundRequestId) ||
            (request.Payment != null && request.Payment.ProviderKey != ProviderKey) ||
            (request.ProviderRefundId != null && (!long.TryParse(request.ProviderRefundId, NumberStyles.None,
                CultureInfo.InvariantCulture, out var saved) || saved <= 0)))
            throw new ArgumentException("Expected the original MoMo refund identifiers.", nameof(request));
        if (request.ExpectedAmount is { } expected)
        {
            expected.EnsurePositive();
            if (expected.Currency != Currency.VND) throw new ArgumentException("MoMo refunds require VND.");
        }

        string id = Guid.NewGuid().ToString("N");
        var payload = new MomoQueryRequest
        {
            PartnerCode = _options.PartnerCode, RequestId = id, OrderId = request.MerchantRefundId, Lang = _options.Language,
            Signature = ComputeQuerySignature(_options.AccessKey, _options.SecretKey, request.MerchantRefundId,
                _options.PartnerCode, id)
        };
        var response = await _transport.SendJsonAsync(ProviderKey, HttpMethod.Post,
            new Uri($"{_options.GetEffectiveBaseUrl()}/v2/gateway/api/refund/query"), payload,
            MomoJsonContext.Default.MomoQueryRequest, MomoJsonContext.Default.MomoRefundQueryResponse,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        CheckRequestResult(response.ResultCode);
        if ((!string.IsNullOrEmpty(response.RequestId) && response.RequestId != id) ||
            (!string.IsNullOrEmpty(response.PartnerCode) && response.PartnerCode != _options.PartnerCode) ||
            (!string.IsNullOrEmpty(response.OrderId) && response.OrderId != request.MerchantRefundId &&
                response.OrderId != request.Payment?.ProviderOrderId))
            throw new PaymentProtocolException("MoMo refund lookup identity mismatch.", ProviderKey);

        MomoRefundTransaction? match = null;
        if (response.ResultCode == 0)
        {
            if (response.RequestId != id || response.PartnerCode != _options.PartnerCode ||
                string.IsNullOrWhiteSpace(response.OrderId) || response.Refunds == null)
                throw new PaymentProtocolException("Incomplete MoMo refund lookup.", ProviderKey);
            foreach (var item in response.Refunds)
            {
                if (item == null || string.IsNullOrWhiteSpace(item.OrderId))
                    throw new PaymentProtocolException("Missing MoMo refund identity.", ProviderKey);
                if (item.OrderId != request.MerchantRefundId) continue;
                if (match != null) throw new PaymentProtocolException("Ambiguous MoMo refund details.", ProviderKey);
                match = item;
            }
        }

        var (status, transaction, amount) = match == null
            ? (RefundStatus.Pending, null, null)
            : ReadRefundEvidence(response.ResultCode, match.TransId, match.Amount, request.ExpectedAmount,
                match.ResultCode, request.ProviderRefundId);

        return new RefundQueryResult
        {
            Identifiers = new RefundIdentifiers
            {
                ProviderKey = ProviderKey, MerchantRefundId = request.MerchantRefundId, Payment = request.Payment,
                ProviderRefundRequestId = request.ProviderRefundRequestId, ProviderRefundId = transaction ?? request.ProviderRefundId
            },
            Status = status, RawStatusCode = response.ResultCode.ToString(CultureInfo.InvariantCulture),
            RawSubStatusCode = match?.ResultCode.ToString(CultureInfo.InvariantCulture),
            ConfirmedAmount = amount, StatusMessage = response.Message
        };
    }
}
