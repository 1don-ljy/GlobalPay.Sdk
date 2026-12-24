using GlobalPay.Providers.Airwallex.Models;

namespace GlobalPay.Providers.Airwallex;

public static partial class AirwallexGatewayBuilderExtensions
{
    private static readonly PaymentOperation<AirwallexWebhookWriteDto, AirwallexWebhook> CreateWebhook =
        new(PaymentProviders.Airwallex, true, (p, r, ct) => Management(p).CreateWebhookAsync(r, ct));
    private static readonly PaymentOperation<string, AirwallexWebhook> GetWebhook =
        new(PaymentProviders.Airwallex, true, (p, id, ct) => Management(p).GetWebhookAsync(id, ct));
    private static readonly PaymentOperation<(string? Page, int? Size), AirwallexWebhookPage> ListWebhooks =
        new(PaymentProviders.Airwallex, true, (p, r, ct) => Management(p).ListWebhooksAsync(r.Page, r.Size, ct));
    private static readonly PaymentOperation<(string Id, string Url), AirwallexWebhook> UpdateWebhook =
        new(PaymentProviders.Airwallex, true, (p, r, ct) => Management(p).UpdateWebhookUrlAsync(r.Id, r.Url, ct));
    private static readonly PaymentOperation<string, bool> DeleteWebhook =
        new(PaymentProviders.Airwallex, true, (p, id, ct) => Management(p).DeleteWebhookAsync(id, ct));

    private static readonly PaymentOperation[] WebhookOperations =
        { CreateWebhook, GetWebhook, ListWebhooks, UpdateWebhook, DeleteWebhook };

    private static AirwallexPaymentProvider Management(IPaymentProvider provider) =>
        provider as AirwallexPaymentProvider ?? throw new GlobalPayException(
            "Provider does not support Airwallex webhook management.", provider.ProviderKey, "UNSUPPORTED_OPERATION");

    /// <summary>
    /// Explicitly enable management operations on this host. No remote I/O.
    /// Each active registration also requires its own WebhookManagement credentials.
    /// </summary>
    public static TBuilder AddAirwallexWebhookManagement<TBuilder>(this TBuilder builder)
        where TBuilder : IPaymentRegistrationBuilder
    {
        if (builder == null) throw new ArgumentNullException(nameof(builder));
        foreach (var operation in WebhookOperations) builder.AddOperation(operation);
        return builder;
    }

    /// <summary>Explicitly create a subscription. The host owns the request ID and secret persistence.</summary>
    public static Task<AirwallexWebhook> CreateAirwallexWebhookAsync(this IPaymentGateway gateway,
        PaymentBinding binding, AirwallexCreateWebhookRequest request, CancellationToken cancellationToken = default)
    {
        if (request == null) throw new ArgumentNullException(nameof(request));
        // Snapshot the caller's mutable collection before asynchronous merchant resolution.
        var snapshot = new AirwallexWebhookWriteDto
        {
            RequestId = request.RequestId, Url = request.Url, Version = request.Version,
            Events = request.Events?.ToArray() ?? throw new ArgumentException("Events are required.", nameof(request))
        };
        return gateway.ExecuteAsync(binding, CreateWebhook, snapshot, cancellationToken);
    }

    /// <summary>Retrieve a subscription authorized for the configured scope.</summary>
    public static Task<AirwallexWebhook> GetAirwallexWebhookAsync(this IPaymentGateway gateway,
        PaymentBinding binding, string webhookId, CancellationToken cancellationToken = default) =>
        gateway.ExecuteAsync(binding, GetWebhook, webhookId, cancellationToken);

    /// <summary>Read one page using an optional opaque page_after or page_before bookmark.</summary>
    public static Task<AirwallexWebhookPage> ListAirwallexWebhooksAsync(this IPaymentGateway gateway,
        PaymentBinding binding, string? page = null, int? pageSize = null, CancellationToken cancellationToken = default) =>
        gateway.ExecuteAsync(binding, ListWebhooks, (page, pageSize), cancellationToken);

    /// <summary>Update only the destination URL. The host must authorize both the ID and URL.</summary>
    public static Task<AirwallexWebhook> UpdateAirwallexWebhookUrlAsync(this IPaymentGateway gateway,
        PaymentBinding binding, string webhookId, string url, CancellationToken cancellationToken = default) =>
        gateway.ExecuteAsync(binding, UpdateWebhook, (webhookId, url), cancellationToken);

    /// <summary>Delete one authorized subscription. Returns the provider's deleted flag.</summary>
    public static Task<bool> DeleteAirwallexWebhookAsync(this IPaymentGateway gateway,
        PaymentBinding binding, string webhookId, CancellationToken cancellationToken = default) =>
        gateway.ExecuteAsync(binding, DeleteWebhook, webhookId, cancellationToken);
}
