using Dahomey.Cbor;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Semver;
using SurrealDb.Net.Exceptions;
using SurrealDb.Net.Exceptions.Methods;
using SurrealDb.Net.Extensions.DependencyInjection;
using SurrealDb.Net.Internals;
using SurrealDb.Net.Internals.Auth;
using SurrealDb.Net.Internals.DependencyInjection;
using SurrealDb.Net.Internals.Http;
using SurrealDb.Net.Models;

namespace SurrealDb.Net;

public abstract partial class BaseSurrealDbClient : ISurrealDbClient
{
    internal ISessionizer? Sessionizer { get; set; }
    internal ISurrealDbEngine Engine { get; set; } = null!;

    public Uri Uri { get; protected init; } = null!;

    public ConnectionStatus Status => Engine.Status;

    public event EventHandler<ConnectionStatusChangedEventArgs>? StatusChanged
    {
        add => Engine.StatusChanged += value;
        remove => Engine.StatusChanged -= value;
    }

    protected void InitializeAndSetProviderEngine(
        ISurrealDbProviderEngine engine,
        SurrealDbOptions configuration,
        Action<CborOptions>? configureCborOptions,
        ILoggerFactory? loggerFactory,
        ISessionizer? sessionizer
    )
    {
        InitializeProviderEngine(
            engine,
            configuration,
            configureCborOptions,
            loggerFactory,
            sessionizer
        );
        Engine = engine;
        Sessionizer = sessionizer;
    }

    internal static void InitializeProviderEngine(
        ISurrealDbProviderEngine engine,
        SurrealDbOptions configuration,
        Action<CborOptions>? configureCborOptions,
        ILoggerFactory? loggerFactory,
        ISessionizer? sessionizer
    )
    {
        engine.Initialize(
            configuration,
            configureCborOptions,
            loggerFactory is not null ? new SurrealDbLoggerFactory(loggerFactory) : null,
            sessionizer
        );
    }

    internal async Task<CommonHttpWrapper> CreateCommonHttpWrapperAsync(
        CancellationToken cancellationToken
    )
    {
        SemVersion? version;
        string? ns;
        string? db;
        IAuth? auth;
        CborOptions cborOptions;
        HttpClientWrapper httpClientWrapper;

        switch (Engine)
        {
            case SurrealDbHttpEngine httpEngine:
                // 💡 Ensures underlying engine is started to retrieve some information
                await httpEngine.Connect(cancellationToken).ConfigureAwait(false);
                // 💡 The request below bypasses the engine, so its token is renewed here
                await httpEngine
                    .RenewAuthIfExpiringAsync(SessionId, cancellationToken)
                    .ConfigureAwait(false);

                {
                    var session = httpEngine.SessionInfos.Get(SessionId)!;

                    version = httpEngine._version;
                    ns = session.Ns;
                    db = session.Db;
                    auth = session.Auth;
                    // 💡 Export and import are sent as plain CBOR
                    cborOptions = httpEngine.GetCborOptions(false);
                    httpClientWrapper = httpEngine.CreateEndpointHttpClientWrapper();
                }
                break;
            case SurrealDbWsEngine wsEngine:
                // 💡 Ensures underlying engine is started to retrieve some information
                await wsEngine.InternalConnectAsync(true, cancellationToken).ConfigureAwait(false);
                // 💡 The request below bypasses the engine, so its token is renewed here
                await wsEngine
                    .RenewAuthIfExpiringAsync(SessionId, cancellationToken)
                    .ConfigureAwait(false);

                {
                    var session = wsEngine.SessionInfos.Get(SessionId)!;

                    version = wsEngine._version;
                    ns = session.Ns;
                    db = session.Db;
                    auth = session.Auth;
                    // 💡 Export and import are sent as plain CBOR
                    cborOptions = wsEngine.GetCborOptions(false);
                    httpClientWrapper = new HttpClientWrapper(SharedHttpClient.Instance, false);
                }
                break;
            default:
                throw new MissingEngineSurrealDbException();
        }

        if (string.IsNullOrWhiteSpace(ns))
        {
            throw new SurrealDbExportException("Namespace should be provided to export data.");
        }
        if (string.IsNullOrWhiteSpace(db))
        {
            throw new SurrealDbExportException("Database should be provided to export data.");
        }

        return new CommonHttpWrapper(httpClientWrapper, version, ns!, db!, auth, cborOptions);
    }
}
