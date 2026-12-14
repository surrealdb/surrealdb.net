using System.Buffers;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using Dahomey.Cbor;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Semver;
using SurrealDb.Net.Exceptions;
using SurrealDb.Net.Exceptions.Methods;
using SurrealDb.Net.Exceptions.Response;
using SurrealDb.Net.Extensions;
using SurrealDb.Net.Extensions.DependencyInjection;
using SurrealDb.Net.Internals.Auth;
using SurrealDb.Net.Internals.Cbor;
using SurrealDb.Net.Internals.Constants;
using SurrealDb.Net.Internals.DependencyInjection;
using SurrealDb.Net.Internals.Extensions;
using SurrealDb.Net.Internals.Helpers;
using SurrealDb.Net.Internals.Http;
using SurrealDb.Net.Internals.Models.LiveQuery;
using SurrealDb.Net.Internals.Sessions;
using SurrealDb.Net.Models;
using SurrealDb.Net.Models.Auth;
using SurrealDb.Net.Models.LiveQuery;
using SurrealDb.Net.Models.Response;
#if NET10_0_OR_GREATER
using Microsoft.AspNetCore.JsonPatch.SystemTextJson;
#else
using SystemTextJsonPatch;
#endif

namespace SurrealDb.Net.Internals;

internal class SurrealDbHttpEngine : ISurrealDbEngine
{
    private const string RPC_ENDPOINT = "/rpc";
    private const string CBOR_MEDIA_TYPE = "application/cbor";
    private const string CBOR2_MEDIA_TYPE = "application/cbor; v=2";

    private const string SESSIONS_NOT_SUPPORTED_MESSAGE =
        "Sessions are not supported over HTTP. Use a WebSocket connection (ws:// or wss://) to create, fork or list sessions.";
    private const string TRANSACTIONS_NOT_SUPPORTED_MESSAGE =
        "Transactions are not supported over HTTP. Use a WebSocket connection (ws:// or wss://) to run interactive transactions.";

    internal SemVersion? _version { get; private set; }

    /// <summary>
    /// The CBOR options of this engine, built once per wire format so that converters (including those
    /// registered by a user-provided <c>CborSerializerContext</c>) are not rebuilt for every request.
    /// </summary>
    private readonly Lazy<CborOptions> _cborOptions;

    // shortcut: a converter that StaticConverterRegistrations adds before the first answer of a 4.x server
    // is only in the plain CBOR set, replay it on the cbor.2 set when Native AOT must cover that first request
    private readonly Lazy<CborOptions> _cbor2Options;

    /// <summary>
    /// The CBOR options of the wire format the server last answered in.
    /// </summary>
    internal CborOptions CborOptions => GetCborOptions(_cbor2);

    private int _pendingRequests;
    private volatile bool _cbor2;

    /// <summary>
    /// Whether the server last answered in <c>application/cbor; v=2</c>.
    /// </summary>
    internal bool IsCbor2 => _cbor2;

#if DEBUG
    public string Id { get; } = Guid.NewGuid().ToString();
#endif

    private readonly SurrealDbOptions _parameters;
    private readonly IHttpClientFactory? _httpClientFactory;
    private readonly ISurrealDbLoggerFactory? _surrealDbLoggerFactory;
    private readonly ISessionizer? _sessionizer;

    public Uri Uri { get; }

    public ConnectionStatus Status => _statusTracker.Status;

    public event EventHandler<ConnectionStatusChangedEventArgs>? StatusChanged
    {
        add => _statusTracker.StatusChanged += value;
        remove => _statusTracker.StatusChanged -= value;
    }

    private readonly ConnectionStatusTracker _statusTracker;
    public RpcSessionInfos SessionInfos { get; } = new();

    public SurrealDbHttpEngine(
        SurrealDbOptions parameters,
        IHttpClientFactory? httpClientFactory,
        Action<CborOptions>? configureCborOptions,
        ISurrealDbLoggerFactory? surrealDbLoggerFactory,
        ISessionizer? sessionizer
    )
    {
        Uri = new Uri(parameters.Endpoint!);
        _statusTracker = new(this);
        _parameters = parameters;
        _httpClientFactory = httpClientFactory;
        _cborOptions = new(
            () => SurrealDbCborOptions.GetCborSerializerOptions(configureCborOptions, false)
        );
        _cbor2Options = new(
            () => SurrealDbCborOptions.GetCborSerializerOptions(configureCborOptions, true)
        );
        _surrealDbLoggerFactory = surrealDbLoggerFactory;
        _sessionizer = sessionizer;

        // Set root session
        SessionInfos.Set(null, new RpcSessionInfo(parameters));
    }

    public Task Attach(Guid sessionId, CancellationToken cancellationToken)
    {
        throw new NotSupportedException(SESSIONS_NOT_SUPPORTED_MESSAGE);
    }

    public async Task Authenticate(
        Tokens tokens,
        Guid? sessionId,
        Guid? transactionId,
        CancellationToken cancellationToken
    )
    {
        var request = new SurrealDbHttpRequest
        {
            Method = "authenticate",
            Parameters = [tokens.Access],
        };

        await ExecuteRequestAsync(request, sessionId, cancellationToken).ConfigureAwait(false);

        SessionInfos.Get(sessionId)?.SetBearerAuth(tokens.Access, tokens.Refresh);
    }

    public async Task<Tokens> Refresh(
        Tokens tokens,
        Guid? sessionId,
        Guid? transactionId,
        CancellationToken cancellationToken
    )
    {
        var request = new SurrealDbHttpRequest { Method = "refresh", Parameters = [tokens] };

        // 💡 The access token may have expired already, it must not be sent as a header
        var dbResponse = await ExecuteRequestAsync(
                request,
                sessionId,
                cancellationToken,
                authOverride: new NoAuth()
            )
            .ConfigureAwait(false);
        var newTokens = dbResponse.GetValue<Tokens>()!;

        SessionInfos.Get(sessionId)?.SetBearerAuth(newTokens.Access, newTokens.Refresh);

        return newTokens;
    }

    public async Task Revoke(
        Tokens tokens,
        Guid? sessionId,
        Guid? transactionId,
        CancellationToken cancellationToken
    )
    {
        var request = new SurrealDbHttpRequest { Method = "revoke", Parameters = [tokens] };

        await ExecuteRequestAsync(request, sessionId, cancellationToken).ConfigureAwait(false);

        SessionInfos.Get(sessionId)?.ForgetRefreshToken(tokens.Refresh!);
    }

    public Task<Guid> Begin(Guid? sessionId, CancellationToken cancellationToken)
    {
        throw new NotSupportedException(TRANSACTIONS_NOT_SUPPORTED_MESSAGE);
    }

    public Task Cancel(Guid? sessionId, Guid transactionId, CancellationToken cancellationToken)
    {
        throw new NotSupportedException(TRANSACTIONS_NOT_SUPPORTED_MESSAGE);
    }

    /// <summary>
    /// Forgets the state of a session created by dependency injection (scoped or transient client).
    /// Such sessions only live on the client: each request carries their namespace, database and auth as headers.
    /// </summary>
    public Task CloseSession(Guid sessionId, CancellationToken cancellationToken)
    {
        SessionInfos.Remove(sessionId);
        return Task.CompletedTask;
    }

    public Task Commit(Guid? sessionId, Guid transactionId, CancellationToken cancellationToken)
    {
        throw new NotSupportedException(TRANSACTIONS_NOT_SUPPORTED_MESSAGE);
    }

    public Task<Guid> CreateSession(CancellationToken cancellationToken)
    {
        throw new NotSupportedException(SESSIONS_NOT_SUPPORTED_MESSAGE);
    }

    public Task<Guid> CreateSession(Guid from, CancellationToken cancellationToken)
    {
        throw new NotSupportedException(SESSIONS_NOT_SUPPORTED_MESSAGE);
    }

    public async Task Connect(CancellationToken cancellationToken)
    {
        _surrealDbLoggerFactory?.Connection?.LogConnectionAttempt(_parameters.Endpoint!);

        _statusTracker.Set(ConnectionStatus.Connecting);

        try
        {
            await Version(cancellationToken).ConfigureAwait(false);

            if (_version!.CompareSortOrderTo(new SemVersion(1, 4, 0)) < 0)
            {
                throw new SurrealDbConnectException(
                    "CBOR is only supported on SurrealDB 1.4.0 or later."
                );
            }

            var dbResponse = await RawQuery(
                    "RETURN TRUE",
                    ImmutableDictionary<string, object?>.Empty,
                    null,
                    null,
                    cancellationToken
                )
                .ConfigureAwait(false);
            EnsuresFirstResultOk(dbResponse);
        }
        catch (Exception ex)
        {
            _statusTracker.Set(ConnectionStatus.Disconnected, ex);
            throw;
        }

        _statusTracker.Set(ConnectionStatus.Connected);

        _surrealDbLoggerFactory?.Connection?.LogConnectionSuccess(_parameters.Endpoint!);
    }

    public async Task<T> Create<T>(
        T data,
        Guid? sessionId,
        Guid? transactionId,
        CancellationToken cancellationToken
    )
        where T : IRecord
    {
        if (data.Id is null)
            throw new SurrealDbMethodException("Cannot create a record without an Id");

        var request = new SurrealDbHttpRequest { Method = "create", Parameters = [data.Id, data] };

        var dbResponse = await ExecuteRequestAsync(request, sessionId, cancellationToken)
            .ConfigureAwait(false);

        return dbResponse.GetValue<T>()!;
    }

    public async Task<T> Create<T>(
        string table,
        T? data,
        Guid? sessionId,
        Guid? transactionId,
        CancellationToken cancellationToken
    )
    {
        var request = new SurrealDbHttpRequest { Method = "create", Parameters = [table, data] };

        var dbResponse = await ExecuteRequestAsync(request, sessionId, cancellationToken)
            .ConfigureAwait(false);

        if (_version?.Major > 1)
        {
            return dbResponse.GetValue<T>()!;
        }
        return dbResponse.DeserializeEnumerable<T>().First();
    }

    public async Task<TOutput> Create<TData, TOutput>(
        StringRecordId recordId,
        TData? data,
        Guid? sessionId,
        Guid? transactionId,
        CancellationToken cancellationToken
    )
        where TOutput : IRecord
    {
        var request = new SurrealDbHttpRequest { Method = "create", Parameters = [recordId, data] };

        var dbResponse = await ExecuteRequestAsync(request, sessionId, cancellationToken)
            .ConfigureAwait(false);
        return dbResponse.GetValue<TOutput>()!;
    }

    public async Task Delete(
        string table,
        Guid? sessionId,
        Guid? transactionId,
        CancellationToken cancellationToken
    )
    {
        var request = new SurrealDbHttpRequest { Method = "delete", Parameters = [table] };

        await ExecuteRequestAsync(request, sessionId, cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> Delete(
        RecordId recordId,
        Guid? sessionId,
        Guid? transactionId,
        CancellationToken cancellationToken
    )
    {
        var request = new SurrealDbHttpRequest { Method = "delete", Parameters = [recordId] };

        var dbResponse = await ExecuteRequestAsync(request, sessionId, cancellationToken)
            .ConfigureAwait(false);
        return !dbResponse.ExpectNone() && !dbResponse.ExpectEmptyArray();
    }

    public async Task<bool> Delete(
        StringRecordId recordId,
        Guid? sessionId,
        Guid? transactionId,
        CancellationToken cancellationToken
    )
    {
        var request = new SurrealDbHttpRequest { Method = "delete", Parameters = [recordId] };

        var dbResponse = await ExecuteRequestAsync(request, sessionId, cancellationToken)
            .ConfigureAwait(false);
        return !dbResponse.ExpectNone() && !dbResponse.ExpectEmptyArray();
    }

    public Task Detach(Guid sessionId, CancellationToken cancellationToken)
    {
        throw new NotSupportedException(SESSIONS_NOT_SUPPORTED_MESSAGE);
    }

    private bool _disposed;

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _statusTracker.Set(ConnectionStatus.Disconnected);
        _disposed = true;
    }

    public ValueTask DisposeAsync()
    {
        Dispose();

#if NET6_0_OR_GREATER
        return ValueTask.CompletedTask;
#else
        return new ValueTask(Task.CompletedTask);
#endif
    }

    public async Task<bool> Health(CancellationToken cancellationToken)
    {
        using var wrapper = CreateEndpointHttpClientWrapper();
        using var body = CreateBodyContent(
            GetCborOptions(false),
            new SurrealDbHttpRequest { Method = "ping" },
            null
        );
        using var httpRequest = CreateRpcRequestMessage(null, body);

        try
        {
            using var response = await wrapper
                .Instance.SendAsync(httpRequest, cancellationToken)
                .ConfigureAwait(false);

            // 💡 Each request is a new connection, its outcome is the connection status
            _statusTracker.Set(ConnectionStatus.Connected);

            return response.IsSuccessStatusCode;
        }
        catch (HttpRequestException ex)
        {
            // 💡 Leaves a connection attempt in progress to report its own outcome
            _statusTracker.SetIf(ConnectionStatus.Connected, ConnectionStatus.Disconnected, ex);
            return false;
        }
    }

    public async Task<T> Info<T>(
        Guid? sessionId,
        Guid? transactionId,
        CancellationToken cancellationToken
    )
    {
        var request = new SurrealDbHttpRequest { Method = "info" };

        var dbResponse = await ExecuteRequestAsync(request, sessionId, cancellationToken)
            .ConfigureAwait(false);

        return dbResponse.GetValue<T>()!;
    }

    public async Task<IEnumerable<T>> Insert<T>(
        string table,
        IEnumerable<T> data,
        Guid? sessionId,
        Guid? transactionId,
        CancellationToken cancellationToken
    )
        where T : IRecord
    {
        var request = new SurrealDbHttpRequest { Method = "insert", Parameters = [table, data] };

        var dbResponse = await ExecuteRequestAsync(request, sessionId, cancellationToken)
            .ConfigureAwait(false);

        return dbResponse.DeserializeEnumerable<T>();
    }

    public async Task<T> InsertRelation<T>(
        T data,
        Guid? sessionId,
        Guid? transactionId,
        CancellationToken cancellationToken
    )
        where T : IRelationRecord
    {
        await EnsureVersionIsSetAsync(cancellationToken).ConfigureAwait(false);

        if (_version is null || _version.Major < 2)
            throw new NotImplementedException();

        if (data.Id is null)
            throw new SurrealDbMethodException("Cannot create a relation record without an Id");

        var request = new SurrealDbHttpRequest
        {
            Method = "insert_relation",
            Parameters = [null, data],
        };

        var dbResponse = await ExecuteRequestAsync(request, sessionId, cancellationToken)
            .ConfigureAwait(false);

        return dbResponse.DeserializeEnumerable<T>().Single();
    }

    public async Task<T> InsertRelation<T>(
        string table,
        T data,
        Guid? sessionId,
        Guid? transactionId,
        CancellationToken cancellationToken
    )
        where T : IRelationRecord
    {
        await EnsureVersionIsSetAsync(cancellationToken).ConfigureAwait(false);

        if (_version is null || _version.Major < 2)
            throw new NotImplementedException();

        if (data.Id is not null)
            throw new SurrealDbMethodException(
                "You cannot provide both the table and an Id for the record. Either use the method overload without 'table' param or set the Id property to null."
            );

        var request = new SurrealDbHttpRequest
        {
            Method = "insert_relation",
            Parameters = [table, data],
        };

        var dbResponse = await ExecuteRequestAsync(request, sessionId, cancellationToken)
            .ConfigureAwait(false);

        return dbResponse.DeserializeEnumerable<T>().Single();
    }

    public async Task Invalidate(Guid? sessionId, Guid? transactionId, CancellationToken _)
    {
        await CreateDeferredSessionInfoAsync(sessionId).ConfigureAwait(false);
        SessionInfos.Get(sessionId)?.ResetAuth();
    }

    public Task Kill(
        Guid queryUuid,
        SurrealDbLiveQueryClosureReason reason,
        Guid? sessionId,
        Guid? transactionId,
        CancellationToken cancellationToken
    )
    {
        throw new NotSupportedException();
    }

    public SurrealDbLiveQuery<T> ListenLive<T>(Guid queryUuid, Guid? sessionId, Guid? transactionId)
    {
        throw new NotSupportedException();
    }

    public Task<SurrealDbLiveQuery<T>> LiveRawQuery<T>(
        string query,
        IReadOnlyDictionary<string, object?> parameters,
        Guid? sessionId,
        Guid? transactionId,
        CancellationToken cancellationToken
    )
    {
        throw new NotSupportedException();
    }

    public Task<SurrealDbLiveQuery<T>> LiveTable<T>(
        string table,
        bool diff,
        Guid? sessionId,
        Guid? transactionId,
        CancellationToken cancellationToken
    )
    {
        throw new NotSupportedException();
    }

    public async Task<TOutput> Merge<TMerge, TOutput>(
        TMerge data,
        Guid? sessionId,
        Guid? transactionId,
        CancellationToken cancellationToken
    )
        where TMerge : IRecord
    {
        if (data.Id is null)
            throw new SurrealDbMethodException("Cannot create a record without an Id");

        var request = new SurrealDbHttpRequest { Method = "merge", Parameters = [data.Id, data] };

        var dbResponse = await ExecuteRequestAsync(request, sessionId, cancellationToken)
            .ConfigureAwait(false);
        return dbResponse.GetValue<TOutput>()!;
    }

    public async Task<T> Merge<T>(
        RecordId recordId,
        Dictionary<string, object> data,
        Guid? sessionId,
        Guid? transactionId,
        CancellationToken cancellationToken
    )
    {
        var request = new SurrealDbHttpRequest { Method = "merge", Parameters = [recordId, data] };

        var dbResponse = await ExecuteRequestAsync(request, sessionId, cancellationToken)
            .ConfigureAwait(false);
        return dbResponse.GetValue<T>()!;
    }

    public async Task<T> Merge<T>(
        StringRecordId recordId,
        Dictionary<string, object> data,
        Guid? sessionId,
        Guid? transactionId,
        CancellationToken cancellationToken
    )
    {
        var request = new SurrealDbHttpRequest { Method = "merge", Parameters = [recordId, data] };

        var dbResponse = await ExecuteRequestAsync(request, sessionId, cancellationToken)
            .ConfigureAwait(false);
        return dbResponse.GetValue<T>()!;
    }

    public async Task<IEnumerable<TOutput>> Merge<TMerge, TOutput>(
        string table,
        TMerge data,
        Guid? sessionId,
        Guid? transactionId,
        CancellationToken cancellationToken
    )
        where TMerge : class
    {
        var request = new SurrealDbHttpRequest { Method = "merge", Parameters = [table, data] };

        var dbResponse = await ExecuteRequestAsync(request, sessionId, cancellationToken)
            .ConfigureAwait(false);
        return dbResponse.DeserializeEnumerable<TOutput>();
    }

    public async Task<IEnumerable<T>> Merge<T>(
        string table,
        Dictionary<string, object> data,
        Guid? sessionId,
        Guid? transactionId,
        CancellationToken cancellationToken
    )
    {
        var request = new SurrealDbHttpRequest { Method = "merge", Parameters = [table, data] };

        var dbResponse = await ExecuteRequestAsync(request, sessionId, cancellationToken)
            .ConfigureAwait(false);
        return dbResponse.DeserializeEnumerable<T>();
    }

    public async Task<T> Patch<T>(
        RecordId recordId,
        JsonPatchDocument<T> patches,
        Guid? sessionId,
        Guid? transactionId,
        CancellationToken cancellationToken
    )
        where T : class
    {
        StaticConverterRegistrations.EnsureJsonPatchDocument<T>(CborOptions);

        var request = new SurrealDbHttpRequest
        {
            Method = "patch",
            Parameters = [recordId, patches],
        };

        var dbResponse = await ExecuteRequestAsync(request, sessionId, cancellationToken)
            .ConfigureAwait(false);
        return dbResponse.GetValue<T>()!;
    }

    public async Task<T> Patch<T>(
        StringRecordId recordId,
        JsonPatchDocument<T> patches,
        Guid? sessionId,
        Guid? transactionId,
        CancellationToken cancellationToken
    )
        where T : class
    {
        StaticConverterRegistrations.EnsureJsonPatchDocument<T>(CborOptions);

        var request = new SurrealDbHttpRequest
        {
            Method = "patch",
            Parameters = [recordId, patches],
        };

        var dbResponse = await ExecuteRequestAsync(request, sessionId, cancellationToken)
            .ConfigureAwait(false);
        return dbResponse.GetValue<T>()!;
    }

    public async Task<IEnumerable<T>> Patch<T>(
        string table,
        JsonPatchDocument<T> patches,
        Guid? sessionId,
        Guid? transactionId,
        CancellationToken cancellationToken
    )
        where T : class
    {
        StaticConverterRegistrations.EnsureJsonPatchDocument<T>(CborOptions);

        var request = new SurrealDbHttpRequest { Method = "patch", Parameters = [table, patches] };

        var dbResponse = await ExecuteRequestAsync(request, sessionId, cancellationToken)
            .ConfigureAwait(false);
        return dbResponse.DeserializeEnumerable<T>();
    }

    public Task<SurrealDbResponse> RawQuery(
        string query,
        IReadOnlyDictionary<string, object?> parameters,
        Guid? sessionId,
        Guid? transactionId,
        CancellationToken cancellationToken
    )
    {
        return ExecuteQueryAsync("query", query, parameters, sessionId, cancellationToken);
    }

    public Task<SurrealDbResponse> Gql(
        string query,
        IReadOnlyDictionary<string, object?> parameters,
        Guid? sessionId,
        Guid? transactionId,
        CancellationToken cancellationToken
    )
    {
        return ExecuteQueryAsync("gql", query, parameters, sessionId, cancellationToken);
    }

    private async Task<SurrealDbResponse> ExecuteQueryAsync(
        string method,
        string query,
        IReadOnlyDictionary<string, object?> parameters,
        Guid? sessionId,
        CancellationToken cancellationToken
    )
    {
        long executionStartTime = Stopwatch.GetTimestamp();

        var sessionParameters =
            SessionInfos.Get(sessionId)?.Variables ?? new Dictionary<string, object?>(0);

        var allParameters = new Dictionary<string, object?>(
            sessionParameters.Count + parameters.Count
        );

        foreach (var (key, value) in sessionParameters)
        {
            allParameters.Add(key, value);
        }

        // 💡 Query parameters take precedence over session variables of the same name
        foreach (var (key, value) in parameters)
        {
            allParameters[key] = value;
        }

        var request = new SurrealDbHttpRequest
        {
            Method = method,
            Parameters = [query, allParameters],
        };

        var dbResponse = await ExecuteRequestAsync(request, sessionId, cancellationToken)
            .ConfigureAwait(false);

#if NET7_0_OR_GREATER
        var executionTime = Stopwatch.GetElapsedTime(executionStartTime);
#else
        long executionEndTime = Stopwatch.GetTimestamp();
        var executionTime = TimeSpan.FromTicks(executionEndTime - executionStartTime);
#endif

        _surrealDbLoggerFactory?.Query?.LogQuerySuccess(
            query,
            SurrealDbLoggerExtensions.FormatQueryParameters(
                allParameters,
                _parameters.Logging.SensitiveDataLoggingEnabled
            ),
            SurrealDbLoggerExtensions.FormatExecutionTime(executionTime)
        );

        var list = dbResponse.GetValue<List<ISurrealDbResult>>() ?? [];
        return new SurrealDbResponse(list);
    }

    public async Task<IEnumerable<TOutput>> Relate<TOutput, TData>(
        string table,
        IEnumerable<RecordId> ins,
        IEnumerable<RecordId> outs,
        TData? data,
        Guid? sessionId,
        Guid? transactionId,
        CancellationToken cancellationToken
    )
        where TOutput : class
    {
        var request = new SurrealDbHttpRequest
        {
            Method = "relate",
            Parameters = [ins, table, outs, data],
        };

        var dbResponse = await ExecuteRequestAsync(request, sessionId, cancellationToken)
            .ConfigureAwait(false);
        return dbResponse.DeserializeEnumerable<TOutput>();
    }

    public async Task<TOutput> Relate<TOutput, TData>(
        RecordId recordId,
        RecordId @in,
        RecordId @out,
        TData? data,
        Guid? sessionId,
        Guid? transactionId,
        CancellationToken cancellationToken
    )
        where TOutput : class
    {
        var request = new SurrealDbHttpRequest
        {
            Method = "relate",
            Parameters = [@in, recordId, @out, data],
        };

        var dbResponse = await ExecuteRequestAsync(request, sessionId, cancellationToken)
            .ConfigureAwait(false);
        return dbResponse.GetValue<TOutput>()!;
    }

    public async Task<T> Run<T>(
        string name,
        string? version,
        object[]? args,
        Guid? sessionId,
        Guid? transactionId,
        CancellationToken cancellationToken
    )
    {
        var request = new SurrealDbHttpRequest
        {
            Method = "run",
            Parameters = [name, version, args],
        };

        var dbResponse = await ExecuteRequestAsync(request, sessionId, cancellationToken)
            .ConfigureAwait(false);
        return dbResponse.GetValue<T>()!;
    }

    public async Task<IEnumerable<T>> Select<T>(
        string table,
        Guid? sessionId,
        Guid? transactionId,
        CancellationToken cancellationToken
    )
    {
        var request = new SurrealDbHttpRequest { Method = "select", Parameters = [table] };

        var dbResponse = await ExecuteRequestAsync(request, sessionId, cancellationToken)
            .ConfigureAwait(false);
        return dbResponse.DeserializeEnumerable<T>();
    }

    public async Task<T?> Select<T>(
        RecordId recordId,
        Guid? sessionId,
        Guid? transactionId,
        CancellationToken cancellationToken
    )
    {
        var request = new SurrealDbHttpRequest { Method = "select", Parameters = [recordId] };

        var dbResponse = await ExecuteRequestAsync(request, sessionId, cancellationToken)
            .ConfigureAwait(false);
        return dbResponse.GetValue<T?>();
    }

    public async Task<T?> Select<T>(
        StringRecordId recordId,
        Guid? sessionId,
        Guid? transactionId,
        CancellationToken cancellationToken
    )
    {
        var request = new SurrealDbHttpRequest { Method = "select", Parameters = [recordId] };

        var dbResponse = await ExecuteRequestAsync(request, sessionId, cancellationToken)
            .ConfigureAwait(false);
        return dbResponse.GetValue<T?>();
    }

    public async Task<IEnumerable<TOutput>> Select<TStart, TEnd, TOutput>(
        RecordIdRange<TStart, TEnd> recordIdRange,
        Guid? sessionId,
        Guid? transactionId,
        CancellationToken cancellationToken
    )
    {
        StaticConverterRegistrations.EnsureRecordIdRange<TStart, TEnd>(CborOptions);

        await EnsureVersionIsSetAsync(cancellationToken).ConfigureAwait(false);

        if (_version is null || _version.Major < 2)
            throw new NotImplementedException();

        var request = new SurrealDbHttpRequest { Method = "select", Parameters = [recordIdRange] };

        var dbResponse = await ExecuteRequestAsync(request, sessionId, cancellationToken)
            .ConfigureAwait(false);
        return dbResponse.DeserializeEnumerable<TOutput>();
    }

    public Task<IEnumerable<Guid>> Sessions(CancellationToken cancellationToken)
    {
        throw new NotSupportedException(SESSIONS_NOT_SUPPORTED_MESSAGE);
    }

    public async Task Set(
        string key,
        object value,
        Guid? sessionId,
        Guid? transactionId,
        CancellationToken cancellationToken
    )
    {
        if (key is null)
        {
            throw new ArgumentNullException(nameof(key));
        }
        if (!key.IsValidVariableName())
        {
            throw new ArgumentException("Variable name is not valid.", nameof(key));
        }

        bool shouldEscapeKey = ShouldEscapeString(key);
        string escapedKey = shouldEscapeKey ? CreateEscaped(key) : key;

        var dbResponse = await RawQuery(
                $"RETURN ${escapedKey}",
                new Dictionary<string, object?>(capacity: 1) { { key, value } },
                sessionId,
                transactionId,
                cancellationToken
            )
            .ConfigureAwait(false);

        EnsuresFirstResultOk(dbResponse);

        SessionInfos.Get(sessionId)?.Set(key, value, CborOptions);

        static bool ShouldEscapeString(string str)
        {
            if (long.TryParse(str, out _))
            {
                return true;
            }

            return !IsValidTextRecordId(str);
        }

        static bool IsValidTextRecordId(string str)
        {
            foreach (char c in str)
            {
                if (!(char.IsLetterOrDigit(c) || c == '_'))
                {
                    return false;
                }
            }

            return true;
        }

        static string CreateEscaped(string part)
        {
            return string.Create(
                part.Length + 2,
                part,
                (buffer, self) =>
                {
                    buffer.Write(RecordIdConstants.PREFIX);
                    buffer.Write(part);
                    buffer.Write(RecordIdConstants.SUFFIX);
                }
            );
        }
    }

    public async Task SignIn(
        RootAuth rootAuth,
        Guid? sessionId,
        Guid? transactionId,
        CancellationToken cancellationToken
    )
    {
        var request = new SurrealDbHttpRequest { Method = "signin", Parameters = [rootAuth] };

        await ExecuteRequestAsync(request, sessionId, cancellationToken).ConfigureAwait(false);

        SessionInfos.Get(sessionId)?.SetSystemAuth(rootAuth);
    }

    public async Task<Tokens> SignIn(
        NamespaceAuth nsAuth,
        Guid? sessionId,
        Guid? transactionId,
        CancellationToken cancellationToken
    )
    {
        var request = new SurrealDbHttpRequest { Method = "signin", Parameters = [nsAuth] };

        var dbResponse = await ExecuteRequestAsync(request, sessionId, cancellationToken)
            .ConfigureAwait(false);
        var tokens = dbResponse.GetValue<Tokens>()!;

        SessionInfos.Get(sessionId)?.SetSystemAuth(nsAuth);

        return tokens;
    }

    public async Task<Tokens> SignIn(
        DatabaseAuth dbAuth,
        Guid? sessionId,
        Guid? transactionId,
        CancellationToken cancellationToken
    )
    {
        var request = new SurrealDbHttpRequest { Method = "signin", Parameters = [dbAuth] };

        var dbResponse = await ExecuteRequestAsync(request, sessionId, cancellationToken)
            .ConfigureAwait(false);
        var tokens = dbResponse.GetValue<Tokens>()!;

        SessionInfos.Get(sessionId)?.SetSystemAuth(dbAuth);

        return tokens;
    }

    public async Task<Tokens> SignIn<T>(
        T scopeAuth,
        Guid? sessionId,
        Guid? transactionId,
        CancellationToken cancellationToken
    )
        where T : ScopeAuth
    {
        var request = new SurrealDbHttpRequest { Method = "signin", Parameters = [scopeAuth] };

        var dbResponse = await ExecuteRequestAsync(request, sessionId, cancellationToken)
            .ConfigureAwait(false);
        var tokens = dbResponse.GetValue<Tokens>()!;

        SessionInfos.Get(sessionId)?.SetBearerAuth(tokens.Access, tokens.Refresh);

        return tokens;
    }

    public async Task<Tokens> SignUp<T>(
        T scopeAuth,
        Guid? sessionId,
        Guid? transactionId,
        CancellationToken cancellationToken
    )
        where T : ScopeAuth
    {
        var request = new SurrealDbHttpRequest { Method = "signup", Parameters = [scopeAuth] };

        var dbResponse = await ExecuteRequestAsync(request, sessionId, cancellationToken)
            .ConfigureAwait(false);
        var tokens = dbResponse.GetValue<Tokens>()!;

        SessionInfos.Get(sessionId)?.SetBearerAuth(tokens.Access, tokens.Refresh);

        return tokens;
    }

    public SurrealDbLiveQueryChannel SubscribeToLiveQuery(Guid id)
    {
        throw new NotSupportedException();
    }

    public async Task Reset(Guid? sessionId, CancellationToken _)
    {
        // 💡 Each HTTP request runs in a new server session, built from the client-side state
        await CreateDeferredSessionInfoAsync(sessionId).ConfigureAwait(false);
        SessionInfos.Get(sessionId)?.Reset();
    }

    public async Task Unset(string key, Guid? sessionId, Guid? transactionId, CancellationToken _)
    {
        if (key is null)
        {
            throw new ArgumentNullException(nameof(key));
        }
        if (!key.IsValidVariableName())
        {
            throw new ArgumentException("Variable name is not valid.", nameof(key));
        }

        await CreateDeferredSessionInfoAsync(sessionId).ConfigureAwait(false);
        SessionInfos.Get(sessionId)?.Unset(key);
    }

    public async Task<T> Update<T>(
        T data,
        Guid? sessionId,
        Guid? transactionId,
        CancellationToken cancellationToken
    )
        where T : IRecord
    {
        await EnsureVersionIsSetAsync(cancellationToken).ConfigureAwait(false);

        if (_version is null || _version.Major < 2)
            throw new NotImplementedException();

        if (data.Id is null)
            throw new SurrealDbMethodException("Cannot update a record without an Id");

        var request = new SurrealDbHttpRequest { Method = "update", Parameters = [data.Id, data] };

        var dbResponse = await ExecuteRequestAsync(request, sessionId, cancellationToken)
            .ConfigureAwait(false);
        return dbResponse.GetValue<T>()!;
    }

    public async Task<TOutput> Update<TData, TOutput>(
        StringRecordId recordId,
        TData data,
        Guid? sessionId,
        Guid? transactionId,
        CancellationToken cancellationToken
    )
        where TOutput : IRecord
    {
        await EnsureVersionIsSetAsync(cancellationToken).ConfigureAwait(false);

        if (_version is null || _version.Major < 2)
            throw new NotImplementedException();

        var request = new SurrealDbHttpRequest { Method = "update", Parameters = [recordId, data] };

        var dbResponse = await ExecuteRequestAsync(request, sessionId, cancellationToken)
            .ConfigureAwait(false);
        return dbResponse.GetValue<TOutput>()!;
    }

    public async Task<IEnumerable<T>> Update<T>(
        string table,
        T data,
        Guid? sessionId,
        Guid? transactionId,
        CancellationToken cancellationToken
    )
        where T : class
    {
        var request = new SurrealDbHttpRequest { Method = "update", Parameters = [table, data] };

        var dbResponse = await ExecuteRequestAsync(request, sessionId, cancellationToken)
            .ConfigureAwait(false);
        return dbResponse.DeserializeEnumerable<T>();
    }

    public async Task<IEnumerable<TOutput>> Update<TData, TOutput>(
        string table,
        TData data,
        Guid? sessionId,
        Guid? transactionId,
        CancellationToken cancellationToken
    )
        where TOutput : IRecord
    {
        var request = new SurrealDbHttpRequest { Method = "update", Parameters = [table, data] };

        var dbResponse = await ExecuteRequestAsync(request, sessionId, cancellationToken)
            .ConfigureAwait(false);
        return dbResponse.DeserializeEnumerable<TOutput>();
    }

    public async Task<TOutput> Update<TData, TOutput>(
        RecordId recordId,
        TData data,
        Guid? sessionId,
        Guid? transactionId,
        CancellationToken cancellationToken
    )
        where TOutput : IRecord
    {
        await EnsureVersionIsSetAsync(cancellationToken).ConfigureAwait(false);

        if (_version is null || _version.Major < 2)
            throw new NotImplementedException();

        var request = new SurrealDbHttpRequest { Method = "update", Parameters = [recordId, data] };

        var dbResponse = await ExecuteRequestAsync(request, sessionId, cancellationToken)
            .ConfigureAwait(false);
        return dbResponse.GetValue<TOutput>()!;
    }

    public async Task<T> Upsert<T>(
        T data,
        Guid? sessionId,
        Guid? transactionId,
        CancellationToken cancellationToken
    )
        where T : IRecord
    {
        if (data.Id is null)
            throw new SurrealDbMethodException("Cannot upsert a record without an Id");

        await EnsureVersionIsSetAsync(cancellationToken).ConfigureAwait(false);

        string method = _version?.Major > 1 ? "upsert" : "update";
        var request = new SurrealDbHttpRequest { Method = method, Parameters = [data.Id, data] };

        var dbResponse = await ExecuteRequestAsync(request, sessionId, cancellationToken)
            .ConfigureAwait(false);
        return dbResponse.GetValue<T>()!;
    }

    public async Task<TOutput> Upsert<TData, TOutput>(
        StringRecordId recordId,
        TData data,
        Guid? sessionId,
        Guid? transactionId,
        CancellationToken cancellationToken
    )
        where TOutput : IRecord
    {
        await EnsureVersionIsSetAsync(cancellationToken).ConfigureAwait(false);

        string method = _version?.Major > 1 ? "upsert" : "update";
        var request = new SurrealDbHttpRequest { Method = method, Parameters = [recordId, data] };

        var dbResponse = await ExecuteRequestAsync(request, sessionId, cancellationToken)
            .ConfigureAwait(false);
        return dbResponse.GetValue<TOutput>()!;
    }

    public async Task<IEnumerable<T>> Upsert<T>(
        string table,
        T data,
        Guid? sessionId,
        Guid? transactionId,
        CancellationToken cancellationToken
    )
        where T : class
    {
        await EnsureVersionIsSetAsync(cancellationToken).ConfigureAwait(false);

        string method = _version?.Major > 1 ? "upsert" : "update";
        var request = new SurrealDbHttpRequest { Method = method, Parameters = [table, data] };

        var dbResponse = await ExecuteRequestAsync(request, sessionId, cancellationToken)
            .ConfigureAwait(false);
        return dbResponse.DeserializeEnumerable<T>();
    }

    public async Task<IEnumerable<TOutput>> Upsert<TData, TOutput>(
        string table,
        TData data,
        Guid? sessionId,
        Guid? transactionId,
        CancellationToken cancellationToken
    )
        where TOutput : IRecord
    {
        await EnsureVersionIsSetAsync(cancellationToken).ConfigureAwait(false);

        string method = _version?.Major > 1 ? "upsert" : "update";
        var request = new SurrealDbHttpRequest { Method = method, Parameters = [table, data] };

        var dbResponse = await ExecuteRequestAsync(request, sessionId, cancellationToken)
            .ConfigureAwait(false);
        return dbResponse.DeserializeEnumerable<TOutput>();
    }

    public async Task<TOutput> Upsert<TData, TOutput>(
        RecordId recordId,
        TData data,
        Guid? sessionId,
        Guid? transactionId,
        CancellationToken cancellationToken
    )
        where TOutput : IRecord
    {
        await EnsureVersionIsSetAsync(cancellationToken).ConfigureAwait(false);

        string method = _version?.Major > 1 ? "upsert" : "update";
        var request = new SurrealDbHttpRequest { Method = method, Parameters = [recordId, data] };

        var dbResponse = await ExecuteRequestAsync(request, sessionId, cancellationToken)
            .ConfigureAwait(false);
        return dbResponse.GetValue<TOutput>()!;
    }

    public async Task Use(
        string? ns,
        string? db,
        Guid? sessionId,
        Guid? transactionId,
        CancellationToken cancellationToken
    )
    {
        var request = new SurrealDbHttpRequest { Method = "use", Parameters = [ns, db] };
        await ExecuteRequestAsync(request, sessionId, cancellationToken).ConfigureAwait(false);

        SessionInfos.Get(sessionId)?.Use(ns, db);
    }

    public async Task UseNs(
        string? ns,
        Guid? sessionId,
        Guid? transactionId,
        CancellationToken cancellationToken
    )
    {
        // 💡 NONE leaves the database unchanged
        var request = new SurrealDbHttpRequest { Method = "use", Parameters = [ns, new None()] };
        await ExecuteRequestAsync(request, sessionId, cancellationToken).ConfigureAwait(false);

        SessionInfos.Get(sessionId)?.UseNs(ns);
    }

    public async Task UseDb(
        string? db,
        Guid? sessionId,
        Guid? transactionId,
        CancellationToken cancellationToken
    )
    {
        // 💡 NONE leaves the namespace unchanged
        var request = new SurrealDbHttpRequest { Method = "use", Parameters = [new None(), db] };
        await ExecuteRequestAsync(request, sessionId, cancellationToken).ConfigureAwait(false);

        SessionInfos.Get(sessionId)?.UseDb(db);
    }

    public async Task<string> Version(CancellationToken cancellationToken)
    {
        var request = new SurrealDbHttpRequest { Method = "version" };
        var dbResponse = await ExecuteRequestAsync(request, null, cancellationToken)
            .ConfigureAwait(false);
        var version = dbResponse.GetValue<string>()!;

        const string VERSION_PREFIX = "surrealdb-";
        version = version.Replace(VERSION_PREFIX, string.Empty);

        _version = version.ToSemver();

        return version;
    }

    internal CborOptions GetCborOptions(bool cbor2)
    {
        return cbor2 ? _cbor2Options.Value : _cborOptions.Value;
    }

    private static bool IsCbor2MediaType(MediaTypeHeaderValue? contentType)
    {
        return contentType is not null
            && string.Equals(
                contentType.MediaType,
                CBOR_MEDIA_TYPE,
                StringComparison.OrdinalIgnoreCase
            )
            && contentType.Parameters.Any(parameter =>
                string.Equals(parameter.Name, "v", StringComparison.OrdinalIgnoreCase)
                && parameter.Value?.Trim('"') == "2"
            );
    }

    /// <summary>
    /// Creates an RPC request carrying the namespace, database and auth of the given session as headers.
    /// Headers are set on each request, never on the <see cref="HttpClient"/>, so that one client serves every session.
    /// </summary>
    private HttpRequestMessage CreateRpcRequestMessage(
        Guid? sessionId,
        HttpContent body,
        IAuth? authOverride = null
    )
    {
        var session = SessionInfos.Get(sessionId) ?? throw new InvalidSessionException(sessionId);

        var httpRequest = new HttpRequestMessage(HttpMethod.Post, new Uri(Uri, RPC_ENDPOINT))
        {
            Content = body,
        };

        // 💡 Servers before 4.0 do not know cbor.2, so only offer it to 4.0 and above
        SetNsDbHttpClientHeaders(
            httpRequest.Headers,
            _version,
            session.Ns,
            session.Db,
            offerCbor2: _version?.Major >= 4
        );
        SetAuthHttpClientHeaders(httpRequest.Headers, authOverride ?? session.Auth);

        return httpRequest;
    }

    /// <summary>
    /// RPC methods that change the authentication themselves, so they never trigger a renewal.
    /// </summary>
    private static readonly HashSet<string> _methodsWithoutAuthRenewal =
    [
        "signin",
        "signup",
        "authenticate",
        "refresh",
        "revoke",
    ];

    private readonly SemaphoreSlim _authRenewalLock = new(1, 1);

    /// <summary>
    /// Renews the access token of a session when it is about to expire, using its refresh token,
    /// or forgets it once expired when <see cref="SurrealDbOptions.InvalidateOnExpiry"/> is set.
    /// A failed renewal is logged: the request then reports the expired token itself.
    /// </summary>
    internal async Task RenewAuthIfExpiringAsync(
        Guid? sessionId,
        CancellationToken cancellationToken
    )
    {
        if (!ShouldRenewAuth(sessionId))
        {
            return;
        }

        await _authRenewalLock.WaitAsync(cancellationToken).ConfigureAwait(false);

        try
        {
            // 💡 Another request may have renewed it while waiting
            if (
                !ShouldRenewAuth(sessionId)
                || SessionInfos.Get(sessionId)?.Auth is not BearerAuth bearerAuth
            )
            {
                return;
            }

            if (_parameters.InvalidateOnExpiry)
            {
                SessionInfos.Get(sessionId)?.ResetAuth();
                return;
            }

            await Refresh(
                    new Tokens(bearerAuth.Token, bearerAuth.Refresh),
                    sessionId,
                    null,
                    cancellationToken
                )
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _surrealDbLoggerFactory?.Connection?.LogAuthRenewalFailed(ex);
        }
        finally
        {
            _authRenewalLock.Release();
        }
    }

    private bool ShouldRenewAuth(Guid? sessionId)
    {
        if (SessionInfos.Get(sessionId)?.Auth is not BearerAuth bearerAuth)
        {
            return false;
        }

        if (_parameters.InvalidateOnExpiry)
        {
            return JwtHelper.ExpiresWithin(bearerAuth.Token, TimeSpan.Zero);
        }

        return bearerAuth.Refresh is not null
            && JwtHelper.ExpiresWithin(bearerAuth.Token, _parameters.ExpiryMargin);
    }

    // 💡 With offerCbor2, accept application/cbor; v=2 responses. The server answers a plain CBOR
    // request in either format, and the response's Content-Type says which one it chose.
    internal static void SetNsDbHttpClientHeaders(
        HttpRequestHeaders headers,
        SemVersion? version,
        string? ns,
        string? db,
        bool offerCbor2 = false
    )
    {
        headers.Remove(HttpConstants.ACCEPT_HEADER_NAME);

        if (version?.Major > 1)
        {
            headers.Remove(HttpConstants.NS_HEADER_NAME_V2);
            headers.Remove(HttpConstants.DB_HEADER_NAME_V2);
        }
        else
        {
            headers.Remove(HttpConstants.NS_HEADER_NAME);
            headers.Remove(HttpConstants.DB_HEADER_NAME);
        }

        headers.Add(
            HttpConstants.ACCEPT_HEADER_NAME,
            [offerCbor2 ? CBOR2_MEDIA_TYPE : CBOR_MEDIA_TYPE]
        );

        string nsHeaderName =
            version?.Major > 1 ? HttpConstants.NS_HEADER_NAME_V2 : HttpConstants.NS_HEADER_NAME;
        string dbHeaderName =
            version?.Major > 1 ? HttpConstants.DB_HEADER_NAME_V2 : HttpConstants.DB_HEADER_NAME;

        // 💡 No header at all when cleared, as an empty header would select an empty name
        if (ns is not null)
        {
            headers.Add(nsHeaderName, ns);
        }
        if (db is not null)
        {
            headers.Add(dbHeaderName, db);
        }
    }

    internal static void SetAuthHttpClientHeaders(HttpRequestHeaders headers, IAuth? auth)
    {
        switch (auth)
        {
            case BearerAuth bearerAuth:
                headers.Authorization = new AuthenticationHeaderValue(
                    AuthConstants.BEARER,
                    bearerAuth.Token
                );
                break;
            case InternalSystemAuth systemAuth:
            {
                string credentials = Convert.ToBase64String(
                    Encoding.ASCII.GetBytes(
                        $"{systemAuth.Auth.Username}:{systemAuth.Auth.Password}"
                    )
                );
                headers.Authorization = new AuthenticationHeaderValue(
                    AuthConstants.BASIC,
                    credentials
                );
                break;
            }
            case NoAuth:
                headers.Authorization = null;
                break;
        }
    }

    /// <summary>
    /// Returns the <see cref="HttpClient"/> to use for every HTTP call (RPC, import, export).
    /// Headers must be set on each request since the client is shared.
    /// </summary>
    internal HttpClientWrapper CreateEndpointHttpClientWrapper()
    {
        if (_httpClientFactory is not null)
        {
            string httpClientName = HttpClientHelper.GetHttpClientName(Uri);
            return new HttpClientWrapper(_httpClientFactory.CreateClient(httpClientName), true);
        }

        return new HttpClientWrapper(SharedHttpClient.Instance, false);
    }

    // 💡 With cbor2, send the body as application/cbor; v=2, which only a server that has answered
    // in it accepts.
    internal static HttpContent CreateBodyContent<T>(
        CborOptions cborOptions,
        T data,
        ISurrealDbLoggerFactory? surrealDbLoggerFactory,
        bool cbor2 = false
    )
    {
        var writer = new ArrayBufferWriter<byte>();
        CborSerializer.Serialize(data, writer, cborOptions);
        var payload = writer.WrittenSpan.ToArray();

        if (surrealDbLoggerFactory?.Serialization?.IsEnabled(LogLevel.Debug) == true)
        {
            string cborData = CborDebugHelper.CborBinaryToHexa(payload);
            surrealDbLoggerFactory?.Serialization?.LogSerializationDataSerialized(cborData);
        }

        var content = new ByteArrayContent(payload);
        content.Headers.ContentType = MediaTypeHeaderValue.Parse(
            cbor2 ? CBOR2_MEDIA_TYPE : CBOR_MEDIA_TYPE
        );

        return content;
    }

    private async Task EnsureVersionIsSetAsync(CancellationToken cancellationToken)
    {
        if (_version is not null)
            return;

        await Version(cancellationToken).ConfigureAwait(false);
    }

    private async Task RequireMajorVersion(int version, CancellationToken cancellationToken)
    {
        await EnsureVersionIsSetAsync(cancellationToken).ConfigureAwait(false);

        if (_version is null || _version.Major < version)
            throw new NotImplementedException();
    }

    /// <summary>
    /// Creates the state of a scoped session on first use, from the state it was given.
    /// </summary>
    /// <remarks>
    /// 💡 Concurrent first requests of a scope wait for the same creation,
    /// so none of them is sent before the session has its namespace, database and auth.
    /// </remarks>
    private Task CreateDeferredSessionInfoAsync(Guid? sessionId)
    {
        if (!sessionId.HasValue || _sessionizer is null)
        {
            return Task.CompletedTask;
        }

        var id = sessionId.Value;
        return _sessionizer.EnsureAttachedAsync(
            id,
            info =>
            {
                if (info is RpcSessionInfo rpcSessionInfo)
                {
                    // 💡 The provided state is shared by every scope, each session needs its own copy
                    SessionInfos.Set(id, new RpcSessionInfo(rpcSessionInfo));
                }

                return Task.CompletedTask;
            }
        );
    }

    /// <param name="request">The RPC request.</param>
    /// <param name="sessionId">
    /// The client-side session whose namespace, database and auth are sent as headers.
    /// HTTP has no server-side session, so the id itself is never sent.
    /// </param>
    /// <param name="cancellationToken">The cancellationToken enables graceful cancellation of asynchronous operations</param>
    /// <param name="authOverride">The auth to send instead of the session's own, if any.</param>
    private async Task<SurrealDbHttpOkResponse> ExecuteRequestAsync(
        SurrealDbHttpRequest request,
        Guid? sessionId,
        CancellationToken cancellationToken,
        IAuth? authOverride = null
    )
    {
        long executionStartTime = Stopwatch.GetTimestamp();

        if (_version == null && request.Method != "version")
        {
            await Connect(cancellationToken).ConfigureAwait(false);
        }

        await CreateDeferredSessionInfoAsync(sessionId).ConfigureAwait(false);

        using var wrapper = CreateEndpointHttpClientWrapper();
        // 💡 Read once, so that the options and the media type agree
        bool sendCbor2 = _cbor2;
        using var body = CreateBodyContent(
            GetCborOptions(sendCbor2),
            request,
            _surrealDbLoggerFactory,
            sendCbor2
        );
        if (authOverride is null && !_methodsWithoutAuthRenewal.Contains(request.Method))
        {
            await RenewAuthIfExpiringAsync(sessionId, cancellationToken).ConfigureAwait(false);
        }

        using var httpRequest = CreateRpcRequestMessage(sessionId, body, authOverride);

        Interlocked.Increment(ref _pendingRequests);

        SurrealDbHttpOkResponse surrealDbResponse;

        try
        {
            using var response = await wrapper
                .Instance.SendAsync(httpRequest, cancellationToken)
                .ConfigureAwait(false);

            // 💡 The server answered: a connection lost by an earlier request is back
            _statusTracker.SetIf(ConnectionStatus.Disconnected, ConnectionStatus.Connected);

            surrealDbResponse = await DeserializeDbResponseAsync(response, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            _statusTracker.Set(ConnectionStatus.Disconnected, ex);
            throw;
        }
        finally
        {
            Interlocked.Decrement(ref _pendingRequests);
        }

#if NET7_0_OR_GREATER
        var executionTime = Stopwatch.GetElapsedTime(executionStartTime);
#else
        long executionEndTime = Stopwatch.GetTimestamp();
        var executionTime = TimeSpan.FromTicks(executionEndTime - executionStartTime);
#endif

        _surrealDbLoggerFactory?.Method?.LogMethodSuccess(
            request.Method,
            SurrealDbLoggerExtensions.FormatRequestParameters(
                request.Parameters!,
                _parameters.Logging.SensitiveDataLoggingEnabled
            ),
            SurrealDbLoggerExtensions.FormatExecutionTime(executionTime)
        );

        return surrealDbResponse;
    }

    private async Task<SurrealDbHttpOkResponse> DeserializeDbResponseAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken
    )
    {
#if NET6_0_OR_GREATER
        await using var stream = await response
            .Content.ReadAsStreamAsync(cancellationToken)
            .ConfigureAwait(false);
#else
        await using var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
#endif

        // 💡 Send cbor.2 once the server answers in it, and fall back to plain CBOR if it stops
        bool cbor2 = IsCbor2MediaType(response.Content.Headers.ContentType);
        if (
            cbor2
            || string.Equals(
                response.Content.Headers.ContentType?.MediaType,
                CBOR_MEDIA_TYPE,
                StringComparison.OrdinalIgnoreCase
            )
        )
        {
            _cbor2 = cbor2;
        }

        var cborSerializerOptions = GetCborOptions(cbor2);

        if (_surrealDbLoggerFactory?.Serialization?.IsEnabled(LogLevel.Debug) == true)
        {
            string cborData = CborDebugHelper.CborBinaryToHexa(stream);
            _surrealDbLoggerFactory?.Serialization?.LogSerializationDataDeserialized(cborData);
        }

        var result = await CborSerializer
            .DeserializeAsync<ISurrealDbHttpResponse>(
                stream,
                cborSerializerOptions,
                cancellationToken
            )
            .ConfigureAwait(false);

        return ExtractSurrealDbOkResponse(result);
    }

    private static SurrealDbHttpOkResponse ExtractSurrealDbOkResponse(
        ISurrealDbHttpResponse? result
    )
    {
        return result switch
        {
            SurrealDbHttpOkResponse okResponse => okResponse,
            SurrealDbHttpErrorResponse errorResponse => throw errorResponse.Error.ToException(),
            _ => throw new UnknownResponseTypeException(),
        };
    }

    private static SurrealDbOkResult EnsuresFirstResultOk(SurrealDbResponse dbResponse)
    {
        if (dbResponse.IsEmpty)
            throw new EmptySurrealDbResponseException();

        var firstResult = dbResponse.FirstResult ?? throw new SurrealDbErrorResultException();

        if (firstResult is ISurrealDbErrorResult errorResult)
            throw new SurrealDbErrorResultException(errorResult);

        return (SurrealDbOkResult)firstResult;
    }
}
