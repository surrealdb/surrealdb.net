using SurrealDb.Net;
using SurrealDb.Net.Extensions.DependencyInjection;
using SurrealDb.Net.Internals.Auth;
using SurrealDb.Net.Internals.Constants;

namespace Microsoft.Extensions.DependencyInjection;

public sealed class SurrealDbOptions
{
    /// <summary>
    /// Endpoint of the SurrealDB instance.<br /><br />
    /// Examples:<br />
    /// - http://127.0.0.1:8000<br />
    /// - wss://cloud.surrealdb.com
    /// </summary>
    public string? Endpoint { get; set; }

    /// <summary>
    /// Default namespace to use when new <see cref="ISurrealDbClient"/> is generated.
    /// </summary>
    public string? Namespace { get; set; }

    /// <summary>
    /// Default database to use when new <see cref="ISurrealDbClient"/> is generated.
    /// </summary>
    public string? Database { get; set; }

    /// <summary>
    /// Default username (Root auth) to use when new <see cref="ISurrealDbClient"/> is generated.
    /// </summary>
    public string? Username { get; set; }

    /// <summary>
    /// Default password (Root auth) to use when new <see cref="ISurrealDbClient"/> is generated.
    /// </summary>
    public string? Password { get; set; }

    /// <summary>
    /// Default token (User auth) to use when new <see cref="ISurrealDbClient"/> is generated.
    /// </summary>
    public string? Token { get; set; }

    /// <summary>
    /// Auth level when connecting to the SurrealDB instance.
    /// Valid options are "Root", "Namespace" or "Database".
    /// Defaults to "Root".
    /// </summary>
    public string? AuthLevel { get; set; }

    internal SystemAuthLevel SystemAuthLevel =>
        string.IsNullOrWhiteSpace(AuthLevel)
            ? SystemAuthLevel.Root
            : Enum.Parse<SystemAuthLevel>(AuthLevel);

    /// <summary>
    /// Indicates if the options are made to use a SurrealDB instance in embedded mode.
    /// Supported embedded modes are <c>mem://</c>, <c>rocksdb://</c> and <c>surrealkv://</c>.
    /// </summary>
    public bool IsEmbedded =>
        Endpoint!.StartsWith(EndpointConstants.Client.MEMORY)
        || Endpoint.StartsWith(EndpointConstants.Client.ROCKSDB)
        || Endpoint.StartsWith(EndpointConstants.Client.SURREALKV);

    /// <summary>
    /// Logging options used for the SurrealDB client.
    /// </summary>
    public SurrealDbLoggingOptions Logging { get; set; } = new();

    /// <summary>
    /// Timeout for requests sent to SurrealDB (WebSocket and embedded engines).
    /// Defaults to 30 seconds when null.
    /// </summary>
    public TimeSpan? RequestTimeout { get; set; }

    /// <summary>
    /// When <c>false</c> (the default), an access token about to expire is renewed before it does:
    /// with its refresh token when there is one, otherwise by signing in again with the credentials
    /// of a system user (root, namespace or database).
    /// When <c>true</c>, the session is invalidated once its access token has expired instead.
    /// </summary>
    public bool InvalidateOnExpiry { get; set; }

    /// <summary>
    /// How long before an access token expires to renew it. Defaults to 60 seconds.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The margin is negative.</exception>
    public TimeSpan ExpiryMargin
    {
        get => _expiryMargin;
        set
        {
            if (value < TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(ExpiryMargin),
                    "The expiry margin cannot be negative."
                );
            }

            _expiryMargin = value;
        }
    }

    private TimeSpan _expiryMargin = TimeSpan.FromSeconds(60);

    /// <summary>
    /// How a WebSocket client reconnects after the connection is lost.
    /// </summary>
    public ReconnectOptions Reconnect { get; set; } = new();

    public SurrealDbOptions() { }

    public SurrealDbOptions(string endpoint)
    {
        Endpoint = endpoint;
    }

    public SurrealDbOptions(SurrealDbOptions clone)
    {
        Endpoint = clone.Endpoint;
        Namespace = clone.Namespace;
        Database = clone.Database;
        Username = clone.Username;
        Password = clone.Password;
        Token = clone.Token;
        AuthLevel = clone.AuthLevel;
        Logging = clone.Logging;
        RequestTimeout = clone.RequestTimeout;
        InvalidateOnExpiry = clone.InvalidateOnExpiry;
        ExpiryMargin = clone.ExpiryMargin;
        Reconnect = new ReconnectOptions(clone.Reconnect);
    }

    public static SurrealDbOptionsBuilder Create()
    {
        return new SurrealDbOptionsBuilder();
    }
}
