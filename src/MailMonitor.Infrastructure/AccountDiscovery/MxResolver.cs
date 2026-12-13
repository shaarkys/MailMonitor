using System.Net.Sockets;
using DnsClient;
using DnsClient.Protocol;

namespace MailMonitor.Infrastructure.AccountDiscovery;

/// <summary>One MX record (host name as returned by DNS, unvalidated).</summary>
public sealed record MxHost(string Host, int Preference);

/// <summary>
/// MX lookup used by account discovery. DNS answers are unauthenticated and are only used to
/// select among shipped presets. Implementations use the OS-configured resolvers (no
/// DNS-over-HTTPS by default, docs/providers/autoconfig.md section 5).
/// </summary>
public interface IMxResolver
{
    /// <summary>
    /// Returns the MX records of <paramref name="asciiDomain"/> sorted by preference. Returns an empty
    /// list when the domain does not exist or has no MX records.
    /// </summary>
    /// <exception cref="MxLookupException">The lookup failed (network error, server failure, timeout inside the resolver).</exception>
    Task<IReadOnlyList<MxHost>> ResolveMxAsync(string asciiDomain, CancellationToken cancellationToken);
}

/// <summary>An MX lookup could not be completed. The message contains no personal data.</summary>
public sealed class MxLookupException : Exception
{
    public MxLookupException()
    {
    }

    public MxLookupException(string message)
        : base(message)
    {
    }

    public MxLookupException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary><see cref="IMxResolver"/> backed by DnsClient.NET with the system's name servers.</summary>
public sealed class DnsClientMxResolver : IMxResolver
{
    /// <summary>Per-query timeout (autoconfig.md section 2: DNS 5 s).</summary>
    public static readonly TimeSpan QueryTimeout = TimeSpan.FromSeconds(5);

    private const int MaxRecords = 16;

    // Created lazily: resolving the system name servers is only needed when discovery actually runs.
    private readonly Lazy<LookupClient> _client = new(() => new LookupClient(new LookupClientOptions
    {
        Timeout = QueryTimeout,
        Retries = 1,
        UseCache = true,
        ThrowDnsErrors = false,
        UseTcpFallback = true,
    }));

    public async Task<IReadOnlyList<MxHost>> ResolveMxAsync(string asciiDomain, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(asciiDomain);

        IDnsQueryResponse response;
        try
        {
            response = await _client.Value.QueryAsync(asciiDomain, QueryType.MX, QueryClass.IN, cancellationToken).ConfigureAwait(false);
        }
        catch (DnsResponseException ex)
        {
            throw new MxLookupException($"MX lookup failed ({ex.Code}).", ex);
        }
        catch (SocketException ex)
        {
            throw new MxLookupException($"MX lookup failed ({ex.SocketErrorCode}).", ex);
        }
        catch (InvalidOperationException ex)
        {
            // No usable name server configured on this machine.
            throw new MxLookupException("MX lookup failed (no name server).", ex);
        }

        if (response.HasError)
        {
            if (response.Header.ResponseCode == DnsHeaderResponseCode.NotExistentDomain)
            {
                return [];
            }

            throw new MxLookupException($"MX lookup failed ({response.Header.ResponseCode}).");
        }

        return [.. response.Answers.MxRecords()
            .OrderBy(r => r.Preference)
            .Take(MaxRecords)
            .Select(r => new MxHost(r.Exchange.Value, r.Preference))];
    }
}
