using GlobalPay.Http;
using GlobalPay.Routing;

namespace GlobalPay;

public sealed partial class PaymentGateway : IPaymentGateway, IMerchantCacheInvalidator
{
    private readonly IPaymentRouter _router;
    private readonly PaymentProviderResolver _resolver;
    private readonly HashSet<PaymentOperation> _operations;

    public PaymentGateway(IEnumerable<IPaymentProvider> providers, IPaymentRouter? router = null)
        : this((providers ?? throw new ArgumentNullException(nameof(providers)))
                .Select(p => new FixedRegistration(p)).ToArray(), router, Array.Empty<IPaymentProviderFactory>(),
            null, null, new PaymentResolverOptions(), Array.Empty<PaymentOperation>()) { }

    internal PaymentGateway(IReadOnlyList<FixedRegistration> registrations, IPaymentRouter? router,
        IEnumerable<IPaymentProviderFactory> factories, IPaymentHttpTransport? transport, IPaymentConfigurationStore? store,
        PaymentResolverOptions options, IEnumerable<PaymentOperation> operations)
    {
        _router = router ?? new DefaultPaymentRouter();
        _resolver = new PaymentProviderResolver(registrations, factories, transport, store, options);
        _operations = new HashSet<PaymentOperation>(operations);
    }

    public Task ValidateConfigurationAsync(CancellationToken cancellationToken = default) =>
        _resolver.ValidateAsync(cancellationToken);

    void IMerchantCacheInvalidator.Invalidate(PaymentAddress address, long minimumRevision) =>
        _resolver.Invalidate(address, minimumRevision);

    public Task<PaymentRegistration> GetRegistrationAsync(PaymentScope scope, PaymentProviderKey key,
        CancellationToken cancellationToken = default) => _resolver.ReadAsync(scope, key, cancellationToken);

    public Task<IReadOnlyList<PaymentRegistration>> ListRegistrationsAsync(PaymentScope scope,
        CancellationToken cancellationToken = default) => _resolver.ListAsync(scope, cancellationToken);

    public async Task<PaymentSelection> ResolveBindingAsync(PaymentScope scope, PaymentRouteCriteria criteria,
        CreatePaymentRequest request, CancellationToken cancellationToken = default)
    {
        if (scope == null) throw new ArgumentNullException(nameof(scope));
        if (criteria == null) throw new ArgumentNullException(nameof(criteria));
        if (request == null) throw new ArgumentNullException(nameof(request));
        request.Amount.EnsurePositive();
        if ((criteria.UseSandbox.HasValue && criteria.UseSandbox != scope.UseSandbox) ||
            (criteria.Currency.HasValue && criteria.Currency.Value != request.Amount.Currency) ||
            (criteria.Amount.HasValue && criteria.Amount != request.Amount) ||
            (criteria.PaymentMethod != PaymentMethodType.Any && request.PreferredMethod != PaymentMethodType.Any &&
                criteria.PaymentMethod != request.PreferredMethod) ||
            (criteria.PaymentMethodCode != null && request.PaymentMethodCode != null && criteria.PaymentMethodCode != request.PaymentMethodCode) ||
            (criteria.ChannelKey.HasValue && request.ProviderOptions != null && criteria.ChannelKey != request.ProviderOptions.ProviderKey))
            throw new ArgumentException("Route criteria conflict with the authorized scope or payment request.");

        var product = criteria.PaymentMethodCode ?? request.PaymentMethodCode;
        if (request.ProviderOptions is IPaymentProductOptions { PaymentMethodCode: { } requested })
        {
            if (product != null && product != requested) throw new ArgumentException("Conflicting payment products.");
            product = requested;
        }
        var effective = criteria with
        {
            Currency = request.Amount.Currency, Amount = request.Amount, UseSandbox = scope.UseSandbox,
            ChannelKey = criteria.ChannelKey ?? request.ProviderOptions?.ProviderKey,
            PaymentMethod = criteria.PaymentMethod == PaymentMethodType.Any ? request.PreferredMethod : criteria.PaymentMethod,
            PaymentMethodCode = product
        };

        IReadOnlyList<PaymentRegistration> candidates = criteria.ProviderKey is { } explicitKey
            ? new[] { await _resolver.ReadAsync(scope, explicitKey, cancellationToken).ConfigureAwait(false) }
            : await _resolver.ListAsync(scope, cancellationToken).ConfigureAwait(false);
        var key = _router.ResolveProviderKey(effective, candidates.Select(c => c.Descriptor).ToArray());
        var selected = candidates.FirstOrDefault(c => c.Binding.ProviderKey == key);
        if (selected == null || !DefaultPaymentRouter.Matches(effective, selected.Descriptor))
            throw new GlobalPayException("Selected merchant is outside the authorized route.", key);

        var code = effective.PaymentMethodCode;
        if (!string.IsNullOrWhiteSpace(effective.WalletBrand))
        {
            var brand = selected.Descriptor.Methods.FirstOrDefault(m =>
                string.Equals(m.MethodCode, effective.WalletBrand, StringComparison.OrdinalIgnoreCase));
            if (brand != null)
            {
                if (code != null && code != brand.MethodCode) throw new ArgumentException("Wallet brand conflicts with product.");
                code = brand.MethodCode;
            }
        }
        if (request.Binding != null && request.Binding != selected.Binding)
            throw MerchantErrors.Mismatch(key);
        ValidateIdentity(selected.Binding, request.ProviderOptions);
        request.ResolveRequestId();
        var prepared = request with
        {
            Binding = selected.Binding, SelectedRoute = effective with { PaymentMethodCode = code },
            PreferredMethod = DefaultPaymentRouter.EffectiveMethod(effective), PaymentMethodCode = code
        };
        var rules = selected.Descriptor.Preparation;
        if (rules != null)
        {
            if (_resolver.IsExternal(selected.Binding.Address)) rules.CheckExternalCallback(request.NotifyUrl);
            prepared = SelectedPayment.SnapshotMetadata(rules.Prepare(selected.Descriptor, prepared));
            if (prepared.Binding != selected.Binding || prepared.Amount != request.Amount ||
                prepared.MerchantOrderId != request.MerchantOrderId || prepared.PaymentAttemptId != request.PaymentAttemptId ||
                (code != null && prepared.PaymentMethodCode != code))
                throw MerchantErrors.Invalid(key);
        }
        var finalRoute = effective with { PaymentMethodCode = prepared.PaymentMethodCode };
        if (!DefaultPaymentRouter.Matches(finalRoute, selected.Descriptor))
            throw new GlobalPayException("Prepared payment product is unavailable.", key);
        prepared = prepared with { SelectedRoute = finalRoute };
        return new PaymentSelection(selected.Binding, selected.Revision, prepared with
        {
            // A legacy descriptor cannot attest to defaults or callback settings. Preserve the
            // old criteria/binding path without advertising a prepared reservation to new callers.
            SelectionFingerprint = rules == null ? null : SelectedPayment.Fingerprint(selected.Binding, prepared, rules)
        });
    }

    public async Task<PaymentResult> CreatePaymentAsync(PaymentBinding binding, CreatePaymentRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request == null) throw new ArgumentNullException(nameof(request));
        ValidateIdentity(binding, request.ProviderOptions);
        if (request.Binding != null && request.Binding != binding) throw MerchantErrors.Mismatch(binding.ProviderKey);
        request.Amount.EnsurePositive();
        request.ResolveRequestId();
        if (request.SelectionFingerprint != null) request = SelectedPayment.SnapshotMetadata(request);
        var provider = await _resolver.GetAsync(binding, true, cancellationToken,
            requireLegacyDescriptor: request.SelectedRoute != null && request.SelectionFingerprint == null).ConfigureAwait(false);
        if (request.SelectionFingerprint is { } fingerprint &&
            (request.SelectedRoute == null || fingerprint != SelectedPayment.Fingerprint(binding, request, provider.Descriptor.Preparation)))
            throw new GlobalPayException("The reserved payment terms have changed.", binding.ProviderKey, "PAYMENT_ROUTE_CHANGED");
        var route = new PaymentRouteCriteria
        {
            ProviderKey = binding.ProviderKey, ChannelKey = binding.ChannelKey, UseSandbox = binding.Address.UseSandbox,
            Currency = request.Amount.Currency, Amount = request.Amount,
            PaymentMethod = request.PreferredMethod, PaymentMethodCode = request.PaymentMethodCode
        };
        if (request.SelectedRoute is { } selectedRoute &&
            (selectedRoute.Amount != request.Amount || !DefaultPaymentRouter.Matches(selectedRoute, provider.Descriptor) ||
             selectedRoute.PaymentMethodCode != request.PaymentMethodCode ||
             DefaultPaymentRouter.EffectiveMethod(selectedRoute) != request.PreferredMethod))
            throw new GlobalPayException("The original payment route has changed.", binding.ProviderKey, "PAYMENT_ROUTE_CHANGED");
        if (!DefaultPaymentRouter.Matches(route, provider.Descriptor))
            throw new GlobalPayException("Payment product is unavailable on the selected registration.", binding.ProviderKey);
        return Bind(binding, await provider.CreatePaymentAsync(request with { Binding = binding }, cancellationToken).ConfigureAwait(false));
    }

    public async Task<PaymentResult> QueryPaymentAsync(PaymentBinding binding, QueryPaymentRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request == null) throw new ArgumentNullException(nameof(request));
        ValidateIdentity(binding, request.ProviderOptions, request.Payment);
        request.ResolveOrderId(binding.ProviderKey);
        var provider = await _resolver.GetAsync(binding, false, cancellationToken).ConfigureAwait(false);
        return Bind(binding, await provider.QueryPaymentAsync(request, cancellationToken).ConfigureAwait(false));
    }

    public async Task<RefundResult> RefundAsync(PaymentBinding binding, RefundRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request == null) throw new ArgumentNullException(nameof(request));
        ValidateIdentity(binding, request.ProviderOptions, request.Payment);
        if (request.Binding != null && request.Binding != binding) throw MerchantErrors.Mismatch(binding.ProviderKey);
        request.ValidateFor(binding.ProviderKey);
        var provider = await RequireAsync<IRefundablePaymentProvider>(binding, false, cancellationToken).ConfigureAwait(false);
        var refund = await provider.RefundAsync(request with { Binding = binding }, cancellationToken).ConfigureAwait(false);
        CheckKey(binding, refund.ProviderKey);
        return refund with { Identifiers = BindRefund(binding, refund.Identifiers) };
    }

    public async Task<RefundQueryResult> QueryRefundAsync(PaymentBinding binding, QueryRefundRequest request,
        CancellationToken cancellationToken = default)
    {
        if (binding == null) throw new ArgumentNullException(nameof(binding));
        if (request == null) throw new ArgumentNullException(nameof(request));
        if (request.Binding != null && request.Binding != binding) throw MerchantErrors.Mismatch(binding.ProviderKey);
        ValidateIdentity(binding, null, request.Payment);
        request.ExpectedAmount?.EnsurePositive();
        if (string.IsNullOrWhiteSpace(request.MerchantRefundId) || string.IsNullOrWhiteSpace(request.ProviderRefundRequestId) ||
            (request.ProviderRefundId != null && string.IsNullOrWhiteSpace(request.ProviderRefundId)))
            throw new ArgumentException("Original refund identifiers are required.", nameof(request));
        var provider = await RequireAsync<IRefundQueryProvider>(binding, false, cancellationToken).ConfigureAwait(false);
        var result = await provider.QueryRefundAsync(request, cancellationToken).ConfigureAwait(false);
        var ids = result.Identifiers;
        if (ids.MerchantRefundId != request.MerchantRefundId || ids.ProviderRefundRequestId != request.ProviderRefundRequestId ||
            (request.ProviderRefundId != null && ids.ProviderRefundId != null && request.ProviderRefundId != ids.ProviderRefundId) ||
            (request.Payment?.ProviderOrderId is { } original && ids.Payment?.ProviderOrderId is { } order && original != order) ||
            (request.ExpectedAmount is { } expected && result.ConfirmedAmount is { } amount && amount != expected))
            throw new PaymentProtocolException("Refund query does not match the reservation.", binding.ProviderKey);
        return result with { Identifiers = BindRefund(binding, ids)! };
    }

    public async Task<WebhookNotification> VerifyNotificationAsync(PaymentBinding binding, WebhookRawContext context,
        CancellationToken cancellationToken = default)
    {
        if (context == null) throw new ArgumentNullException(nameof(context));
        var provider = await RequireAsync<IWebhookPaymentProvider>(binding, false, cancellationToken).ConfigureAwait(false);
        var notification = provider is IWebhookNotificationProvider source
            ? await source.VerifyNotificationAsync(context, cancellationToken).ConfigureAwait(false)
            : new PaymentNotification(await provider.VerifyAndParseWebhookAsync(context, cancellationToken).ConfigureAwait(false));
        CheckKey(binding, notification.ProviderKey);
        if (notification is PaymentNotification p)
            return new PaymentNotification(p.Payment with { Identifiers = Stamp(binding, p.Payment.Identifiers) });
        return notification;
    }

    public async Task<TResult> ExecuteAsync<TRequest, TResult>(PaymentBinding binding,
        PaymentOperation<TRequest, TResult> operation, TRequest request, CancellationToken cancellationToken = default)
    {
        if (binding == null) throw new ArgumentNullException(nameof(binding));
        if (operation == null || !_operations.Contains(operation) || binding.ChannelKey != operation.ChannelKey)
            throw Unsupported(binding);
        var provider = await _resolver.GetAsync(binding, operation.ActiveOnly, cancellationToken).ConfigureAwait(false);
        return await operation.Handler(provider, request, cancellationToken).ConfigureAwait(false);
    }

    private async Task<T> RequireAsync<T>(PaymentBinding binding, bool activeOnly, CancellationToken ct)
        where T : class, IPaymentProvider =>
        await _resolver.GetAsync(binding, activeOnly, ct).ConfigureAwait(false) as T ?? throw Unsupported(binding);

    private static GlobalPayException Unsupported(PaymentBinding binding) =>
        new("Unsupported operation for this registration.", binding.ProviderKey, "UNSUPPORTED_OPERATION");

    private static void ValidateIdentity(PaymentBinding binding, IProviderPaymentOptions? options, PaymentIdentifiers? ids = null)
    {
        if (binding == null) throw new ArgumentNullException(nameof(binding));
        if ((ids != null && (ids.ProviderKey != binding.ProviderKey || ids.AccountId != binding.AccountId ||
                (ids.Binding != null && ids.Binding != binding))) ||
            (options != null && options.ProviderKey != binding.ChannelKey) ||
            (options is IPaymentAccountOptions account && account.AccountId != null && account.AccountId != binding.AccountId))
            throw MerchantErrors.Mismatch(binding.ProviderKey);
    }

    private static void CheckKey(PaymentBinding binding, PaymentProviderKey key)
    {
        if (key != binding.ProviderKey)
            throw new PaymentProtocolException("Unexpected merchant in provider response.", binding.ProviderKey);
    }

    private static PaymentResult Bind(PaymentBinding binding, PaymentResult result)
    {
        CheckKey(binding, result.ProviderKey);
        return result with { Identifiers = Stamp(binding, result.Identifiers) };
    }

    private static PaymentIdentifiers? Stamp(PaymentBinding binding, PaymentIdentifiers? ids)
    {
        if (ids == null) return null;
        CheckKey(binding, ids.ProviderKey);
        if (ids.AccountId != binding.AccountId || (ids.Binding != null && ids.Binding != binding))
            throw new PaymentProtocolException("Unexpected merchant account in response.", binding.ProviderKey);
        return ids with { Binding = binding };
    }

    private static RefundIdentifiers? BindRefund(PaymentBinding binding, RefundIdentifiers? ids)
    {
        if (ids == null) return null;
        CheckKey(binding, ids.ProviderKey);
        if (ids.Binding != null && ids.Binding != binding)
            throw new PaymentProtocolException("Unexpected merchant in refund response.", binding.ProviderKey);
        return ids with { Binding = binding, Payment = Stamp(binding, ids.Payment) };
    }
}
