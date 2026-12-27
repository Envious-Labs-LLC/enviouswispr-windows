using System.Net;

namespace EnviousWispr.Core.Networking;

public enum HttpClientProfile
{
    Default = 0,
    NoRedirect = 1,
    NoRedirectNoCookies = 2,
}

/// <summary>
/// Process-wide pooled <see cref="SocketsHttpHandler"/> registry and <see cref="HttpClient"/> factory.
/// Returned clients always set <c>disposeHandler: false</c> so caller disposal never tears down shared pools
/// or test-injected message handlers.
/// </summary>
public static class SharedHttpClients
{
    private static readonly TimeSpan ConnectionLifetime = TimeSpan.FromMinutes(2);

    // Above the pools: static fields are set in the order written.
    private static readonly ICredentials? WindowsProxySignIn = ReadProxySignIn();

    private static readonly SocketsHttpHandler DefaultPool = new()
    {
        PooledConnectionLifetime = ConnectionLifetime,
        ConnectTimeout = TimeSpan.FromSeconds(10),
        DefaultProxyCredentials = WindowsProxySignIn,
    };

    private static readonly SocketsHttpHandler NoRedirectPool = new()
    {
        AllowAutoRedirect = false,
        PooledConnectionLifetime = ConnectionLifetime,
        ConnectTimeout = TimeSpan.FromSeconds(5),
        DefaultProxyCredentials = WindowsProxySignIn,
    };

    private static readonly SocketsHttpHandler NoRedirectNoCookiesPool = new()
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        PooledConnectionLifetime = ConnectionLifetime,
        ConnectTimeout = TimeSpan.FromSeconds(5),
        DefaultProxyCredentials = WindowsProxySignIn,
    };

    /// <summary>
    /// The Windows sign-in offered to the system's proxy when it asks for one: a work account's, and no other.
    /// </summary>
    /// <remarks>
    /// Windows names a local or Microsoft account's domain after the computer, and a domain or Entra account's after
    /// the organisation. An office proxy would refuse a home sign-in anyway, so offering it could only hand something
    /// to crack to a network that brings its own proxy. It is for a proxy only: a handler's <c>Credentials</c> stays
    /// unset, so no web server is answered with it. Over https, which every request of ours that follows a redirect
    /// uses, the sign-in is on the request that opens the tunnel and nowhere else. Over plain http the runtime writes
    /// it on the request itself, and before .NET 10.0.16 a redirect carried it on to the new address: no such request
    /// may be added on a pool that follows redirects. Ref: #733.
    /// </remarks>
    public static ICredentials? ProxySignIn(string userDomain, string machineName) =>
        string.Equals(userDomain, machineName, StringComparison.OrdinalIgnoreCase)
            ? null
            : CredentialCache.DefaultCredentials;

    private static ICredentials? ReadProxySignIn()
    {
        try
        {
            return ProxySignIn(Environment.UserDomainName, Environment.MachineName);
        }
        catch (InvalidOperationException)
        {
            // Windows could not name the account or the computer: offer nothing.
            return null;
        }
    }

    public static SocketsHttpHandler GetHandler(HttpClientProfile profile = HttpClientProfile.Default) =>
        profile switch
        {
            HttpClientProfile.Default => DefaultPool,
            HttpClientProfile.NoRedirect => NoRedirectPool,
            HttpClientProfile.NoRedirectNoCookies => NoRedirectNoCookiesPool,
            _ => throw new ArgumentOutOfRangeException(nameof(profile), profile, null),
        };

    public static HttpClient CreateClient(
        HttpMessageHandler? customHandler = null,
        HttpClientProfile profile = HttpClientProfile.Default,
        TimeSpan? timeout = null)
    {
        var handler = customHandler ?? GetHandler(profile);
        var client = new HttpClient(handler, disposeHandler: false);
        if (timeout.HasValue)
        {
            client.Timeout = timeout.Value;
        }

        return client;
    }
}
