using GlobalPay.Http;

namespace GlobalPay;

/// <summary>Read authoritative committed metadata, including revocations, even after eviction or restart.
/// Load only the requested binding and revision. Null indicates absence or a changed revision.</summary>
public interface IPaymentConfigurationStore
{
    Task<PaymentRegistration?> GetRevisionAsync(PaymentAddress address, CancellationToken cancellationToken);
    Task<PaymentConfiguration?> LoadAsync(PaymentBinding binding, long expectedRevision, CancellationToken cancellationToken);
}

/// <summary>Optional, secret-free snapshot enumeration. Keep SnapshotId stable across pages of one read.</summary>
public interface IPaymentRegistrationDirectory
{
    Task<PaymentRegistrationPage> GetPageAsync(PaymentScope scope, string? cursor, int pageSize,
        CancellationToken cancellationToken);
}

public sealed class PaymentRegistrationPage
{
    public IReadOnlyList<PaymentRegistration> Items { get; }
    public string SnapshotId { get; }
    public string? NextCursor { get; }

    public PaymentRegistrationPage(IEnumerable<PaymentRegistration> items, string snapshotId, string? nextCursor = null)
    {
        Items = Array.AsReadOnly((items ?? throw new ArgumentNullException(nameof(items))).ToArray());
        SnapshotId = PaymentAddress.Identity(snapshotId, nameof(snapshotId));
        NextCursor = nextCursor == null ? null : PaymentAddress.Identity(nextCursor, nameof(nextCursor));
    }
}

/// <summary>Channel-specific immutable snapshot. Implementations must copy options and never print secrets.</summary>
public abstract class PaymentConfiguration
{
    public PaymentBinding Binding { get; }
    public long Revision { get; }

    protected PaymentConfiguration(PaymentBinding binding, long revision)
    {
        Binding = binding ?? throw new ArgumentNullException(nameof(binding));
        if (revision <= 0) throw new ArgumentOutOfRangeException(nameof(revision));
        Revision = revision;
    }

    public sealed override string ToString() => "[PaymentConfiguration]";
}

public interface IPaymentProviderFactory
{
    PaymentProviderKey ChannelKey { get; }
    IPaymentProvider Create(PaymentConfiguration configuration, IPaymentHttpTransport transport);
}

/// <summary>Identity advertised by a provider instance for verification at registration and after rotation.</summary>
public interface IPaymentMerchantIdentity
{
    string MerchantId { get; }
    string? AccountId { get; }
}

/// <summary>Optional fixed account scope for providers sharing credentials across payment accounts.</summary>
public interface IPaymentLoginIdentity : IPaymentMerchantIdentity
{
    string? LoginAsAccountId { get; }
}

public interface IPaymentAccountOptions : IProviderPaymentOptions
{
    string? AccountId { get; }
}

/// <summary>Consume committed configuration change notifications on every node, including revocations.</summary>
public interface IMerchantCacheInvalidator
{
    /// <summary>Advance the live revision floor and record the notice for cold or evicted addresses.
    /// History is bounded by MaxEntries and lost on restart. Always use an authoritative store.</summary>
    void Invalidate(PaymentAddress address, long minimumRevision);
}

public enum PaymentStoreReadKind { Metadata, Directory, Configuration }

/// <summary>One caller-visible store read. Elapsed includes queue time. No credentials or payloads.</summary>
public sealed record PaymentStoreReadTrace(PaymentStoreReadKind Kind, bool Started, TimeSpan QueueTime,
    TimeSpan Elapsed, string? ErrorCode);

/// <summary>One external resolution, including retries and waits. Contains no identifiers or credentials.
/// Hits and joins indicate events observed at least once. Use store traces for exact read counts.</summary>
public sealed class PaymentCacheTrace
{
    internal PaymentCacheTrace() { }
    public int Entries { get; internal set; }
    public int Attempts { get; internal set; }
    public bool MetadataHit { get; internal set; }
    public bool MetadataJoined { get; internal set; }
    public bool ProviderHit { get; internal set; }
    public bool LoadJoined { get; internal set; }
    public bool LoadStarted { get; internal set; }
    public int IdleEvictions { get; internal set; }
    public int CapacityEvictions { get; internal set; }
    public bool CapacityRejected { get; internal set; }
    public TimeSpan Elapsed { get; internal set; }
    public string? ErrorCode { get; internal set; }
}

public sealed record PaymentResolverOptions
{
    /// <summary>
    /// Zero (default) reads independently on every operation. A positive interval shares concurrent
    /// reads per address and allows stale metadata until expiry or explicit invalidation.
    /// </summary>
    public TimeSpan MetadataLifetime { get; init; } = TimeSpan.Zero;
    public TimeSpan IdleLifetime { get; init; } = TimeSpan.FromMinutes(15);
    public TimeSpan LoadTimeout { get; init; } = TimeSpan.FromSeconds(10);
    public int MaxEntries { get; init; } = 1024;
    public int MaxConcurrentLoads { get; init; } = 16;
    /// <summary>Shared by point reads and directory pages within this gateway, independent of full loads.</summary>
    public int MaxConcurrentMetadataReads { get; init; } = 16;
    public Action<PaymentStoreReadTrace>? OnStoreReadCompleted { get; init; }
    /// <summary>Optional synchronous diagnostics outside cache locks. Keep callbacks fast and thread safe.</summary>
    public Action<PaymentCacheTrace>? OnCacheResolved { get; init; }
    public int PageSize { get; init; } = 100;
    public int MaxCandidates { get; init; } = 1000;
    public int MaxConcurrentQueries { get; init; } = 4;
    public int MaxAggregatedMethods { get; init; } = 10000;

    internal void Validate()
    {
        if (MetadataLifetime < TimeSpan.Zero || IdleLifetime <= TimeSpan.Zero ||
            LoadTimeout.TotalMilliseconds < 1 || LoadTimeout.TotalMilliseconds > int.MaxValue ||
            MaxEntries < 1 || MaxConcurrentLoads < 1 || MaxConcurrentMetadataReads < 1 || PageSize < 1 || MaxCandidates < 1 ||
            MaxConcurrentQueries < 1 || MaxAggregatedMethods < 1)
            throw new ArgumentOutOfRangeException(nameof(PaymentResolverOptions));
    }
}
