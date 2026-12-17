using System.Diagnostics;
using System.Reactive;
using System.Runtime.InteropServices;
using Dahomey.Cbor;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SurrealDb.Embedded.Options;
using SurrealDb.Net.Exceptions;
using SurrealDb.Net.Exceptions.Embedded;
using SurrealDb.Net.Exceptions.Methods;
using SurrealDb.Net.Exceptions.Serialization;
using SurrealDb.Net.Extensions.DependencyInjection;
using SurrealDb.Net.Internals;
using SurrealDb.Net.Internals.Cbor;
using SurrealDb.Net.Internals.DependencyInjection;
using SurrealDb.Net.Internals.Extensions;
using SurrealDb.Net.Internals.Helpers;
using SurrealDb.Net.Internals.Models.LiveQuery;
using SurrealDb.Net.Internals.Stream;
using SurrealDb.Net.Models;
using SurrealDb.Net.Models.Auth;
using SurrealDb.Net.Models.LiveQuery;
using SurrealDb.Net.Models.Response;
#if  NET10_0_OR_GREATER
using Microsoft.AspNetCore.JsonPatch.SystemTextJson;
#else
using SystemTextJsonPatch;
#endif

namespace SurrealDb.Embedded.Internals;

internal sealed partial class SurrealDbEmbeddedEngine : ISurrealDbProviderEngine
{
    private static int _globalId;

    private SurrealDbOptions? _parameters;
    private readonly SurrealDbEmbeddedOptions? _options;
    private Action<CborOptions>? _configureCborOptions;

    /// <summary>
    /// The CBOR options of this engine, built once so that converters (including those
    /// registered by a user-provided <c>CborSerializerContext</c>) are not rebuilt for every request.
    /// </summary>
    private CborOptions? _cborOptions;
    private ISurrealDbLoggerFactory? _surrealDbLoggerFactory;
    private ISessionizer? _sessionizer;

    private readonly int _id;

    private volatile bool _isConnected;
    private bool _isInitialized;

#if DEBUG
    public string Id => _id.ToString();
#endif
    public Uri Uri { get; private set; } = new("unknown://");
    public EmbeddedSessionInfos SessionInfos { get; } = new();

    public ConnectionStatus Status => _statusTracker.Status;

    public event EventHandler<ConnectionStatusChangedEventArgs>? StatusChanged
    {
        add => _statusTracker.StatusChanged += value;
        remove => _statusTracker.StatusChanged -= value;
    }

    private readonly ConnectionStatusTracker _statusTracker;

    static SurrealDbEmbeddedEngine()
    {
        NativeMethods.create_global_runtime();
    }

    public SurrealDbEmbeddedEngine()
    {
        _statusTracker = new(this);
        _id = Interlocked.Increment(ref _globalId);
    }

    public SurrealDbEmbeddedEngine(SurrealDbEmbeddedOptions? options)
        : this()
    {
        _options = options;
    }

    public SurrealDbEmbeddedEngine(IOptions<SurrealDbEmbeddedOptions> options)
        : this(options.Value) { }

    public void Initialize(
        SurrealDbOptions parameters,
        Action<CborOptions>? configureCborOptions,
        ISurrealDbLoggerFactory? surrealDbLoggerFactory,
        ISessionizer? sessionizer
    )
    {
        Uri = new Uri(parameters.Endpoint!);
        _parameters = parameters;
        _configureCborOptions = configureCborOptions;
        _cborOptions = null;
        _surrealDbLoggerFactory = surrealDbLoggerFactory;
        _sessionizer = sessionizer;

        // Set root session
        SessionInfos.Set(null, new EmbeddedSessionInfo(parameters));
    }

    public async Task Attach(Guid sessionId, CancellationToken cancellationToken)
    {
        await SendRequestAsync<Unit>(Method.Attach, null, sessionId, null, cancellationToken)
            .ConfigureAwait(false);
    }

    public Task Authenticate(
        Tokens tokens,
        Guid? sessionId,
        Guid? transactionId,
        CancellationToken cancellationToken
    )
    {
        throw new NotSupportedException("Authentication is not enabled in embedded mode.");
    }

    public async Task<Guid> Begin(Guid? sessionId, CancellationToken cancellationToken)
    {
        var transactionId = await SendRequestAsync<Guid>(
                Method.Begin,
                null,
                sessionId,
                null,
                cancellationToken
            )
            .ConfigureAwait(false);

        return transactionId;
    }

    public async Task Cancel(
        Guid? sessionId,
        Guid transactionId,
        CancellationToken cancellationToken
    )
    {
        await SendRequestAsync<Unit>(
                Method.Cancel,
                [transactionId],
                sessionId,
                null,
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    public async Task CloseSession(Guid sessionId, CancellationToken cancellationToken)
    {
        await Detach(sessionId, cancellationToken).ConfigureAwait(false);

        SessionInfos.Remove(sessionId);
    }

    public async Task Commit(
        Guid? sessionId,
        Guid transactionId,
        CancellationToken cancellationToken
    )
    {
        await SendRequestAsync<Unit>(
                Method.Commit,
                [transactionId],
                sessionId,
                null,
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    public async Task<Guid> CreateSession(CancellationToken cancellationToken)
    {
        var newId = Guid.NewGuid();

        await Attach(newId, cancellationToken).ConfigureAwait(false);
        SessionInfos.Set(newId, new EmbeddedSessionInfo());

        return newId;
    }

    public async Task<Guid> CreateSession(Guid from, CancellationToken cancellationToken)
    {
        var fromState = SessionInfos.Get(from)!;

        var newId = Guid.NewGuid();
        await CreateSession(newId, new EmbeddedSessionInfo(fromState), cancellationToken)
            .ConfigureAwait(false);

        return newId;
    }

    /// <summary>
    /// Attaches a new session, then replays the given state on it (namespace and database).
    /// </summary>
    private async Task CreateSession(
        Guid sessionId,
        EmbeddedSessionInfo sessionInfo,
        CancellationToken cancellationToken
    )
    {
        await Attach(sessionId, cancellationToken).ConfigureAwait(false);
        SessionInfos.Set(sessionId, sessionInfo);

        try
        {
            await ApplyConfigurationAsync(sessionId, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            SessionInfos.Remove(sessionId);
            try
            {
                await Detach(sessionId, CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                // 💡 The original failure matters more than a failed cleanup
            }

            throw;
        }
    }

    partial void PreConnect();

    public async Task Connect(CancellationToken cancellationToken)
    {
        if (!_isConnected)
        {
            _surrealDbLoggerFactory?.Connection?.LogConnectionAttempt(_parameters!.Endpoint!);

            PreConnect();

            await using var stream = MemoryStreamProvider.MemoryStreamManager.GetStream();

            await CborSerializer
                .SerializeAsync(_options, stream, GetCborOptions(), cancellationToken)
                .ConfigureAwait(false);

            if (_surrealDbLoggerFactory?.Serialization?.IsEnabled(LogLevel.Debug) == true)
            {
                string cborData = CborDebugHelper.CborBinaryToHexa(stream);
                _surrealDbLoggerFactory?.Serialization?.LogSerializationDataSerialized(cborData);
            }

            bool canGetBuffer = stream.TryGetBuffer(out var bytes);
            if (!canGetBuffer)
            {
                throw new SurrealDbSerializationException("Failed to retrieve serialized buffer.");
            }

            var taskCompletionSource = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously
            );
            await using var cancelRegistration = cancellationToken.Register(() =>
            {
                taskCompletionSource.TrySetCanceled();
            });
            Action<ByteBuffer> success = (_) =>
            {
                // 💡 The native connect completes even when abandoned: the next Connect must reuse that engine
                _isConnected = true;
                taskCompletionSource.TrySetResult(true);
            };
            Action<ByteBuffer> fail = (byteBuffer) =>
            {
                if (_surrealDbLoggerFactory?.Serialization?.IsEnabled(LogLevel.Debug) == true)
                {
                    string cborData = CborDebugHelper.CborBinaryToHexa(byteBuffer.AsReadOnly());
                    _surrealDbLoggerFactory?.Serialization?.LogSerializationDataDeserialized(
                        cborData
                    );
                }

                try
                {
                    string error = CborSerializer.Deserialize<string>(
                        byteBuffer.AsReadOnly(),
                        GetCborOptions()
                    );
                    taskCompletionSource.TrySetException(new SurrealDbEmbeddedException(error));
                }
                catch (Exception e)
                {
                    taskCompletionSource.TrySetException(e);
                }
            };

            var successHandle = GCHandle.Alloc(success);
            var failureHandle = GCHandle.Alloc(fail);

            unsafe
            {
                var successAction = new SuccessAction()
                {
                    handle = new RustGCHandle()
                    {
                        ptr = GCHandle.ToIntPtr(successHandle),
                        drop_callback = &NativeBindings.DropGcHandle,
                    },
                    callback = &NativeBindings.SuccessCallback,
                };

                var failureAction = new FailureAction()
                {
                    handle = new RustGCHandle()
                    {
                        ptr = GCHandle.ToIntPtr(failureHandle),
                        drop_callback = &NativeBindings.DropGcHandle,
                    },
                    callback = &NativeBindings.FailureCallback,
                };

                fixed (char* p = _parameters!.Endpoint)
                fixed (byte* payload = bytes.AsSpan())
                {
                    NativeMethods.apply_connect(
                        _id,
                        (ushort*)p,
                        _parameters.Endpoint!.Length,
                        payload,
                        bytes.Count,
                        successAction,
                        failureAction
                    );
                }
            }

            _statusTracker.Set(ConnectionStatus.Connecting);

            try
            {
                await taskCompletionSource.Task.ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _statusTracker.Set(ConnectionStatus.Disconnected, ex);
                throw;
            }
        }

        try
        {
            await ApplyRootConfigurationAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _statusTracker.Set(ConnectionStatus.Disconnected, ex);
            throw;
        }

        _isInitialized = true;
        _statusTracker.Set(ConnectionStatus.Connected);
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

        return await SendRequestAsync<T>(
                Method.Create,
                [data.Id, data],
                sessionId,
                transactionId,
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    public async Task<T> Create<T>(
        string table,
        T? data,
        Guid? sessionId,
        Guid? transactionId,
        CancellationToken cancellationToken
    )
    {
        return await SendRequestAsync<T>(
                Method.Create,
                [table, data],
                sessionId,
                transactionId,
                cancellationToken
            )
            .ConfigureAwait(false);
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
        return await SendRequestAsync<TOutput>(
                Method.Create,
                [recordId, data],
                sessionId,
                transactionId,
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    public async Task Delete(
        string table,
        Guid? sessionId,
        Guid? transactionId,
        CancellationToken cancellationToken
    )
    {
        await SendRequestAsync<Unit>(
                Method.Delete,
                [table],
                sessionId,
                transactionId,
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    public async Task<bool> Delete(
        RecordId recordId,
        Guid? sessionId,
        Guid? transactionId,
        CancellationToken cancellationToken
    )
    {
        var result = await SendRequestAsync<object?>(
                Method.Delete,
                [recordId],
                sessionId,
                transactionId,
                cancellationToken
            )
            .ConfigureAwait(false);
        return result is not null;
    }

    public async Task<bool> Delete(
        StringRecordId recordId,
        Guid? sessionId,
        Guid? transactionId,
        CancellationToken cancellationToken
    )
    {
        var result = await SendRequestAsync<object?>(
                Method.Delete,
                [recordId],
                sessionId,
                transactionId,
                cancellationToken
            )
            .ConfigureAwait(false);
        return result is not null;
    }

    public async Task Detach(Guid sessionId, CancellationToken cancellationToken)
    {
        await SendRequestAsync<Unit>(Method.Detach, null, sessionId, null, cancellationToken)
            .ConfigureAwait(false);
    }

    private bool _disposed;

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        NativeMethods.dispose(_id);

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

    public async Task<string> Export(ExportOptions? options, CancellationToken cancellationToken)
    {
        TimeSpan requestTimeout = _parameters?.RequestTimeout ?? TimeSpan.FromSeconds(30);
        using var timeoutCts = new CancellationTokenSource(requestTimeout);
        await using var registration = cancellationToken.Register(timeoutCts.Cancel);

        await using var stream = MemoryStreamProvider.MemoryStreamManager.GetStream();

        try
        {
            await CborSerializer
                .SerializeAsync(options ?? new(), stream, GetCborOptions(), timeoutCts.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            if (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException();
            }

            throw;
        }

        if (_surrealDbLoggerFactory?.Serialization?.IsEnabled(LogLevel.Debug) == true)
        {
            string cborData = CborDebugHelper.CborBinaryToHexa(stream);
            _surrealDbLoggerFactory?.Serialization?.LogSerializationDataSerialized(cborData);
        }

        bool canGetBuffer = stream.TryGetBuffer(out var bytes);
        if (!canGetBuffer)
        {
            throw new SurrealDbSerializationException("Failed to retrieve serialized buffer.");
        }

        var taskCompletionSource = new TaskCompletionSource<string>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        await using var cancelRegistration = timeoutCts.Token.Register(() =>
        {
            taskCompletionSource.TrySetCanceled();
        });

        Action<ByteBuffer> success = (byteBuffer) =>
        {
            if (_surrealDbLoggerFactory?.Serialization?.IsEnabled(LogLevel.Debug) == true)
            {
                string cborData = CborDebugHelper.CborBinaryToHexa(byteBuffer.AsReadOnly());
                _surrealDbLoggerFactory?.Serialization?.LogSerializationDataDeserialized(cborData);
            }

            try
            {
                var result = CborSerializer.Deserialize<string>(
                    byteBuffer.AsReadOnly(),
                    GetCborOptions()
                );
                taskCompletionSource.TrySetResult(result!);
            }
            catch (Exception e)
            {
                taskCompletionSource.TrySetException(e);
            }
        };
        Action<ByteBuffer> fail = (byteBuffer) =>
        {
            if (_surrealDbLoggerFactory?.Serialization?.IsEnabled(LogLevel.Debug) == true)
            {
                string cborData = CborDebugHelper.CborBinaryToHexa(byteBuffer.AsReadOnly());
                _surrealDbLoggerFactory?.Serialization?.LogSerializationDataDeserialized(cborData);
            }

            try
            {
                string error = CborSerializer.Deserialize<string>(
                    byteBuffer.AsReadOnly(),
                    GetCborOptions()
                );
                taskCompletionSource.TrySetException(new SurrealDbEmbeddedException(error));
            }
            catch (Exception e)
            {
                taskCompletionSource.TrySetException(e);
            }
        };

        var successHandle = GCHandle.Alloc(success);
        var failureHandle = GCHandle.Alloc(fail);

        unsafe
        {
            var successAction = new SuccessAction()
            {
                handle = new RustGCHandle()
                {
                    ptr = GCHandle.ToIntPtr(successHandle),
                    drop_callback = &NativeBindings.DropGcHandle,
                },
                callback = &NativeBindings.SuccessCallback,
            };

            var failureAction = new FailureAction()
            {
                handle = new RustGCHandle()
                {
                    ptr = GCHandle.ToIntPtr(failureHandle),
                    drop_callback = &NativeBindings.DropGcHandle,
                },
                callback = &NativeBindings.FailureCallback,
            };

            fixed (byte* payload = bytes.AsSpan())
            {
                NativeMethods.export(_id, payload, bytes.Count, successAction, failureAction);
            }
        }

        try
        {
            return await taskCompletionSource.Task.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            if (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException();
            }

            throw;
        }
    }

    public async Task<bool> Health(CancellationToken cancellationToken)
    {
        try
        {
            await SendRequestAsync<Unit>(Method.Ping, null, null, null, cancellationToken)
                .ConfigureAwait(false);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public async Task Import(string input, CancellationToken cancellationToken)
    {
        TimeSpan requestTimeout = _parameters?.RequestTimeout ?? TimeSpan.FromSeconds(30);
        using var timeoutCts = new CancellationTokenSource(requestTimeout);
        await using var registration = cancellationToken.Register(timeoutCts.Cancel);

        var taskCompletionSource = new TaskCompletionSource<Unit>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        await using var cancelRegistration = timeoutCts.Token.Register(() =>
        {
            taskCompletionSource.TrySetCanceled();
        });

        Action<ByteBuffer> success = (_) =>
        {
            try
            {
                taskCompletionSource.TrySetResult(default);
            }
            catch (Exception e)
            {
                taskCompletionSource.TrySetException(e);
            }
        };
        Action<ByteBuffer> fail = (byteBuffer) =>
        {
            if (_surrealDbLoggerFactory?.Serialization?.IsEnabled(LogLevel.Debug) == true)
            {
                string cborData = CborDebugHelper.CborBinaryToHexa(byteBuffer.AsReadOnly());
                _surrealDbLoggerFactory?.Serialization?.LogSerializationDataDeserialized(cborData);
            }

            try
            {
                string error = CborSerializer.Deserialize<string>(
                    byteBuffer.AsReadOnly(),
                    GetCborOptions()
                );
                taskCompletionSource.TrySetException(new SurrealDbEmbeddedException(error));
            }
            catch (Exception e)
            {
                taskCompletionSource.TrySetException(e);
            }
        };

        var successHandle = GCHandle.Alloc(success);
        var failureHandle = GCHandle.Alloc(fail);

        unsafe
        {
            var successAction = new SuccessAction()
            {
                handle = new RustGCHandle()
                {
                    ptr = GCHandle.ToIntPtr(successHandle),
                    drop_callback = &NativeBindings.DropGcHandle,
                },
                callback = &NativeBindings.SuccessCallback,
            };

            var failureAction = new FailureAction()
            {
                handle = new RustGCHandle()
                {
                    ptr = GCHandle.ToIntPtr(failureHandle),
                    drop_callback = &NativeBindings.DropGcHandle,
                },
                callback = &NativeBindings.FailureCallback,
            };

            fixed (char* p = input.AsSpan())
            {
                NativeMethods.import(_id, (ushort*)p, input.Length, successAction, failureAction);
            }
        }

        try
        {
            await taskCompletionSource.Task.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            if (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException();
            }

            throw;
        }
    }

    public Task<T> Info<T>(
        Guid? sessionId,
        Guid? transactionId,
        CancellationToken cancellationToken
    )
    {
        throw new NotSupportedException("Authentication is not enabled in embedded mode.");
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
        return await SendRequestAsync<List<T>>(
                Method.Insert,
                [table, data],
                sessionId,
                transactionId,
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    public async Task<T> InsertRelation<T>(
        T data,
        Guid? sessionId,
        Guid? transactionId,
        CancellationToken cancellationToken
    )
        where T : IRelationRecord
    {
        if (data.Id is null)
            throw new SurrealDbMethodException("Cannot create a relation record without an Id");

        var result = await SendRequestAsync<List<T>>(
                Method.InsertRelation,
                [null, data],
                sessionId,
                transactionId,
                cancellationToken
            )
            .ConfigureAwait(false);

        return result.Single();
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
        if (data.Id is not null)
            throw new SurrealDbMethodException(
                "You cannot provide both the table and an Id for the record. Either use the method overload without 'table' param or set the Id property to null."
            );

        var result = await SendRequestAsync<List<T>>(
                Method.InsertRelation,
                [table, data],
                sessionId,
                transactionId,
                cancellationToken
            )
            .ConfigureAwait(false);

        return result.Single();
    }

    public Task Invalidate(
        Guid? sessionId,
        Guid? transactionId,
        CancellationToken cancellationToken
    )
    {
        throw new NotSupportedException("Authentication is not enabled in embedded mode.");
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

    public Task<SurrealDbLiveQuery<T>> LiveQuery<T>(
        FormattableString query,
        Guid? sessionId,
        Guid? transactionId,
        CancellationToken cancellationToken
    )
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

        return await SendRequestAsync<TOutput>(
                Method.Merge,
                [data.Id, data],
                sessionId,
                transactionId,
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    public async Task<T> Merge<T>(
        RecordId recordId,
        Dictionary<string, object> data,
        Guid? sessionId,
        Guid? transactionId,
        CancellationToken cancellationToken
    )
    {
        return await SendRequestAsync<T>(
                Method.Merge,
                [recordId, data],
                sessionId,
                transactionId,
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    public async Task<T> Merge<T>(
        StringRecordId recordId,
        Dictionary<string, object> data,
        Guid? sessionId,
        Guid? transactionId,
        CancellationToken cancellationToken
    )
    {
        return await SendRequestAsync<T>(
                Method.Merge,
                [recordId, data],
                sessionId,
                transactionId,
                cancellationToken
            )
            .ConfigureAwait(false);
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
        return await SendRequestAsync<IEnumerable<TOutput>>(
                Method.Merge,
                [table, data],
                sessionId,
                transactionId,
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    public async Task<IEnumerable<T>> Merge<T>(
        string table,
        Dictionary<string, object> data,
        Guid? sessionId,
        Guid? transactionId,
        CancellationToken cancellationToken
    )
    {
        return await SendRequestAsync<IEnumerable<T>>(
                Method.Merge,
                [table, data],
                sessionId,
                transactionId,
                cancellationToken
            )
            .ConfigureAwait(false);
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
        return await SendRequestAsync<T>(
                Method.Patch,
                [recordId, patches],
                sessionId,
                transactionId,
                cancellationToken
            )
            .ConfigureAwait(false);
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
        return await SendRequestAsync<T>(
                Method.Patch,
                [recordId, patches],
                sessionId,
                transactionId,
                cancellationToken
            )
            .ConfigureAwait(false);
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
        return await SendRequestAsync<IEnumerable<T>>(
                Method.Patch,
                [table, patches],
                sessionId,
                transactionId,
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    public Task<SurrealDbResponse> Gql(
        string query,
        IReadOnlyDictionary<string, object?> parameters,
        Guid? sessionId,
        Guid? transactionId,
        CancellationToken cancellationToken
    )
    {
        throw new NotSupportedException("GQL queries are not supported in embedded mode yet.");
    }

    public async Task<SurrealDbResponse> RawQuery(
        string query,
        IReadOnlyDictionary<string, object?> parameters,
        Guid? sessionId,
        Guid? transactionId,
        CancellationToken cancellationToken
    )
    {
        long executionStartTime = Stopwatch.GetTimestamp();

        var list = await SendRequestAsync<List<ISurrealDbResult>>(
                Method.Query,
                [query, parameters],
                sessionId,
                transactionId,
                cancellationToken
            )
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
                parameters,
                _parameters!.Logging.SensitiveDataLoggingEnabled
            ),
            SurrealDbLoggerExtensions.FormatExecutionTime(executionTime)
        );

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
        return await SendRequestAsync<List<TOutput>>(
                Method.Relate,
                [ins, table, outs, data],
                sessionId,
                transactionId,
                cancellationToken
            )
            .ConfigureAwait(false);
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
        return await SendRequestAsync<TOutput>(
                Method.Relate,
                [@in, recordId, @out, data],
                sessionId,
                transactionId,
                cancellationToken
            )
            .ConfigureAwait(false);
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
        return await SendRequestAsync<T>(
                Method.Run,
                [name, version, args],
                sessionId,
                transactionId,
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    public async Task<IEnumerable<T>> Select<T>(
        string table,
        Guid? sessionId,
        Guid? transactionId,
        CancellationToken cancellationToken
    )
    {
        return await SendRequestAsync<IEnumerable<T>>(
                Method.Select,
                [table],
                sessionId,
                transactionId,
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    public async Task<T?> Select<T>(
        RecordId recordId,
        Guid? sessionId,
        Guid? transactionId,
        CancellationToken cancellationToken
    )
    {
        return await SendRequestAsync<T?>(
                Method.Select,
                [recordId],
                sessionId,
                transactionId,
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    public async Task<T?> Select<T>(
        StringRecordId recordId,
        Guid? sessionId,
        Guid? transactionId,
        CancellationToken cancellationToken
    )
    {
        return await SendRequestAsync<T?>(
                Method.Select,
                [recordId],
                sessionId,
                transactionId,
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    public async Task<IEnumerable<TOutput>> Select<TStart, TEnd, TOutput>(
        RecordIdRange<TStart, TEnd> recordIdRange,
        Guid? sessionId,
        Guid? transactionId,
        CancellationToken cancellationToken
    )
    {
        return await SendRequestAsync<IEnumerable<TOutput>>(
                Method.Select,
                [recordIdRange],
                sessionId,
                transactionId,
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    public async Task<IEnumerable<Guid>> Sessions(CancellationToken cancellationToken)
    {
        return await SendRequestAsync<IEnumerable<Guid>>(
                Method.Sessions,
                null,
                null,
                null,
                cancellationToken
            )
            .ConfigureAwait(false);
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

        await SendRequestAsync<Unit>(
                Method.Set,
                [key, value],
                sessionId,
                transactionId,
                cancellationToken
            )
            .ConfigureAwait(false);

        SessionInfos.Get(sessionId)?.Set(key, value, GetCborOptions());
    }

    public Task SignIn(
        RootAuth root,
        Guid? sessionId,
        Guid? transactionId,
        CancellationToken cancellationToken
    )
    {
        throw new NotSupportedException("Authentication is not enabled in embedded mode.");
    }

    public Task<Tokens> SignIn(
        NamespaceAuth nsAuth,
        Guid? sessionId,
        Guid? transactionId,
        CancellationToken cancellationToken
    )
    {
        throw new NotSupportedException("Authentication is not enabled in embedded mode.");
    }

    public Task<Tokens> SignIn(
        DatabaseAuth dbAuth,
        Guid? sessionId,
        Guid? transactionId,
        CancellationToken cancellationToken
    )
    {
        throw new NotSupportedException("Authentication is not enabled in embedded mode.");
    }

    public Task<Tokens> SignIn<T>(
        T scopeAuth,
        Guid? sessionId,
        Guid? transactionId,
        CancellationToken cancellationToken
    )
        where T : ScopeAuth
    {
        throw new NotSupportedException("Authentication is not enabled in embedded mode.");
    }

    public Task<Tokens> SignUp<T>(
        T scopeAuth,
        Guid? sessionId,
        Guid? transactionId,
        CancellationToken cancellationToken
    )
        where T : ScopeAuth
    {
        throw new NotSupportedException("Authentication is not enabled in embedded mode.");
    }

    public Task<Tokens> Refresh(
        Tokens tokens,
        Guid? sessionId,
        Guid? transactionId,
        CancellationToken cancellationToken
    )
    {
        throw new NotSupportedException("Authentication is not enabled in embedded mode.");
    }

    public Task Revoke(
        Tokens tokens,
        Guid? sessionId,
        Guid? transactionId,
        CancellationToken cancellationToken
    )
    {
        throw new NotSupportedException("Authentication is not enabled in embedded mode.");
    }

    public SurrealDbLiveQueryChannel SubscribeToLiveQuery(Guid id)
    {
        throw new NotSupportedException();
    }

    public async Task Reset(Guid? sessionId, CancellationToken cancellationToken)
    {
        await SendRequestAsync<Unit>(Method.Reset, null, sessionId, null, cancellationToken)
            .ConfigureAwait(false);

        SessionInfos.Get(sessionId)?.Reset();
    }

    public async Task Unset(
        string key,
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

        await SendRequestAsync<Unit>(
                Method.Unset,
                [key],
                sessionId,
                transactionId,
                cancellationToken
            )
            .ConfigureAwait(false);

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
        if (data.Id is null)
            throw new SurrealDbMethodException("Cannot update a record without an Id");

        return await SendRequestAsync<T>(
                Method.Update,
                [data.Id, data],
                sessionId,
                transactionId,
                cancellationToken
            )
            .ConfigureAwait(false);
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
        return await SendRequestAsync<TOutput>(
                Method.Update,
                [recordId, data],
                sessionId,
                transactionId,
                cancellationToken
            )
            .ConfigureAwait(false);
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
        return await SendRequestAsync<TOutput>(
                Method.Update,
                [recordId, data],
                sessionId,
                transactionId,
                cancellationToken
            )
            .ConfigureAwait(false);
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
        return await SendRequestAsync<IEnumerable<T>>(
                Method.Update,
                [table, data],
                sessionId,
                transactionId,
                cancellationToken
            )
            .ConfigureAwait(false);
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
        return await SendRequestAsync<IEnumerable<TOutput>>(
                Method.Update,
                [table, data],
                sessionId,
                transactionId,
                cancellationToken
            )
            .ConfigureAwait(false);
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

        return await SendRequestAsync<T>(
                Method.Upsert,
                [data.Id, data],
                sessionId,
                transactionId,
                cancellationToken
            )
            .ConfigureAwait(false);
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
        return await SendRequestAsync<TOutput>(
                Method.Upsert,
                [recordId, data],
                sessionId,
                transactionId,
                cancellationToken
            )
            .ConfigureAwait(false);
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
        return await SendRequestAsync<IEnumerable<T>>(
                Method.Upsert,
                [table, data],
                sessionId,
                transactionId,
                cancellationToken
            )
            .ConfigureAwait(false);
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
        return await SendRequestAsync<IEnumerable<TOutput>>(
                Method.Upsert,
                [table, data],
                sessionId,
                transactionId,
                cancellationToken
            )
            .ConfigureAwait(false);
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
        return await SendRequestAsync<TOutput>(
                Method.Upsert,
                [recordId, data],
                sessionId,
                transactionId,
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    public async Task Use(
        string? ns,
        string? db,
        Guid? sessionId,
        Guid? transactionId,
        CancellationToken cancellationToken
    )
    {
        await SendRequestAsync<Unit>(
                Method.Use,
                [ns, db],
                sessionId,
                transactionId,
                cancellationToken
            )
            .ConfigureAwait(false);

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
        await SendRequestAsync<Unit>(
                Method.Use,
                [ns, new None()],
                sessionId,
                transactionId,
                cancellationToken
            )
            .ConfigureAwait(false);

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
        await SendRequestAsync<Unit>(
                Method.Use,
                [new None(), db],
                sessionId,
                transactionId,
                cancellationToken
            )
            .ConfigureAwait(false);

        SessionInfos.Get(sessionId)?.UseDb(db);
    }

    public async Task<string> Version(CancellationToken cancellationToken)
    {
        string version = await SendRequestAsync<string>(
                Method.Version,
                null,
                null,
                null,
                cancellationToken
            )
            .ConfigureAwait(false);

        const string VERSION_PREFIX = "surrealdb-";
        return version.Replace(VERSION_PREFIX, string.Empty);
    }

    private Task ApplyRootConfigurationAsync(CancellationToken cancellationToken)
    {
        return ApplyConfigurationAsync(null, cancellationToken);
    }

    private async Task ApplyConfigurationAsync(Guid? sessionId, CancellationToken cancellationToken)
    {
        var session = SessionInfos.Get(sessionId)!;

        if (session.Ns is not null)
        {
            await Use(session.Ns, session.Db, sessionId, null, cancellationToken)
                .ConfigureAwait(false);

            if (session.Db is not null)
            {
                _surrealDbLoggerFactory?.Connection?.LogConnectionNamespaceAndDatabaseSet(
                    session.Ns,
                    session.Db
                );
            }
            else
            {
                _surrealDbLoggerFactory?.Connection?.LogConnectionNamespaceSet(session.Ns);
            }
        }

        foreach (var (key, value) in session.Variables.ToArray())
        {
            await SendRequestAsync<Unit>(
                    Method.Set,
                    [key, value],
                    sessionId,
                    null,
                    cancellationToken
                )
                .ConfigureAwait(false);
        }
    }

    private CborOptions GetCborOptions()
    {
        return _cborOptions ??= SurrealDbCborOptions.GetCborSerializerOptions(
            _configureCborOptions
        );
    }

    private readonly SemaphoreSlim _semaphoreConnect = new(1, 1);

    /// <summary>
    /// Prevent usage before initialized
    /// and ensures connection before sending a request.
    /// </summary>
    private async Task InternalConnectAsync(
        bool requireInitialized,
        CancellationToken cancellationToken
    )
    {
        if (!_isConnected)
        {
            await _semaphoreConnect.WaitAsync(cancellationToken).ConfigureAwait(false);

            try
            {
                await Connect(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _semaphoreConnect.Release();
            }
        }

        if (requireInitialized && !_isInitialized)
        {
            await _semaphoreConnect.WaitAsync(cancellationToken).ConfigureAwait(false);

            try
            {
                await Connect(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _semaphoreConnect.Release();
            }
        }
    }

    private async Task<T> SendRequestAsync<T>(
        Method method,
        object?[]? parameters,
        Guid? sessionId,
        Guid? transactionId,
        CancellationToken cancellationToken
    )
    {
        long executionStartTime = Stopwatch.GetTimestamp();

        TimeSpan requestTimeout = _parameters?.RequestTimeout ?? TimeSpan.FromSeconds(30);
        using var timeoutCts = new CancellationTokenSource(requestTimeout);
        await using var registration = cancellationToken.Register(timeoutCts.Cancel);

        bool requireInitialized = method != Method.Use;

        try
        {
            await InternalConnectAsync(requireInitialized, timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            if (!cancellationToken.IsCancellationRequested)
            {
                _surrealDbLoggerFactory?.Method?.LogMethodFailed(method.ToString(), "Timeout"); // TODO : Avoid ToString()
                throw new TimeoutException();
            }

            throw;
        }

        if (sessionId.HasValue && _sessionizer is not null)
        {
            await _sessionizer
                .EnsureAttachedAsync(
                    sessionId.Value,
                    info =>
                        info is EmbeddedSessionInfo embeddedSessionInfo
                            // 💡 The provided state is shared by every scope, each session needs its own copy
                            ? CreateSession(
                                sessionId.Value,
                                new EmbeddedSessionInfo(embeddedSessionInfo),
                                cancellationToken
                            )
                            : Task.CompletedTask
                )
                .ConfigureAwait(false);
        }

        await using var stream = MemoryStreamProvider.MemoryStreamManager.GetStream();

        try
        {
            await CborSerializer
                .SerializeAsync(parameters ?? [], stream, GetCborOptions(), timeoutCts.Token)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            if (!cancellationToken.IsCancellationRequested)
            {
                _surrealDbLoggerFactory?.Method?.LogMethodFailed(method.ToString(), "Timeout"); // TODO : Avoid ToString()
                throw new TimeoutException();
            }

            throw;
        }

        if (_surrealDbLoggerFactory?.Serialization?.IsEnabled(LogLevel.Debug) == true)
        {
            string cborData = CborDebugHelper.CborBinaryToHexa(stream);
            _surrealDbLoggerFactory?.Serialization?.LogSerializationDataSerialized(cborData);
        }

        bool canGetBuffer = stream.TryGetBuffer(out var bytes);
        if (!canGetBuffer)
        {
            _surrealDbLoggerFactory?.Method?.LogMethodFailed(
                method.ToString(),
                "Failed to retrieve serialized buffer."
            ); // TODO : Avoid ToString()
            throw new SurrealDbSerializationException("Failed to retrieve serialized buffer.");
        }

        var taskCompletionSource = new TaskCompletionSource<T>(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        await using var cancelRegistration = timeoutCts.Token.Register(() =>
        {
            taskCompletionSource.TrySetCanceled();
        });

        bool expectOutput = typeof(T) != typeof(Unit);

        Action<ByteBuffer> success = (byteBuffer) =>
        {
            if (expectOutput)
            {
                if (_surrealDbLoggerFactory?.Serialization?.IsEnabled(LogLevel.Debug) == true)
                {
                    string cborData = CborDebugHelper.CborBinaryToHexa(byteBuffer.AsReadOnly());
                    _surrealDbLoggerFactory?.Serialization?.LogSerializationDataDeserialized(
                        cborData
                    );
                }

                try
                {
                    var result = CborSerializer.Deserialize<T>(
                        byteBuffer.AsReadOnly(),
                        GetCborOptions()
                    );
                    taskCompletionSource.TrySetResult(result!);
                }
                catch (Exception e)
                {
                    taskCompletionSource.TrySetException(e);
                }
            }
            else
            {
                taskCompletionSource.TrySetResult(default!);
            }
        };
        Action<ByteBuffer> fail = (byteBuffer) =>
        {
            if (_surrealDbLoggerFactory?.Serialization?.IsEnabled(LogLevel.Debug) == true)
            {
                string cborData = CborDebugHelper.CborBinaryToHexa(byteBuffer.AsReadOnly());
                _surrealDbLoggerFactory?.Serialization?.LogSerializationDataDeserialized(cborData);
            }

            try
            {
                string error = CborSerializer.Deserialize<string>(
                    byteBuffer.AsReadOnly(),
                    GetCborOptions()
                );
                taskCompletionSource.TrySetException(new SurrealDbEmbeddedException(error));
            }
            catch (Exception e)
            {
                taskCompletionSource.TrySetException(e);
            }
        };

        var successHandle = GCHandle.Alloc(success);
        var failureHandle = GCHandle.Alloc(fail);

        unsafe
        {
            var successAction = new SuccessAction()
            {
                handle = new RustGCHandle()
                {
                    ptr = GCHandle.ToIntPtr(successHandle),
                    drop_callback = &NativeBindings.DropGcHandle,
                },
                callback = &NativeBindings.SuccessCallback,
            };

            var failureAction = new FailureAction()
            {
                handle = new RustGCHandle()
                {
                    ptr = GCHandle.ToIntPtr(failureHandle),
                    drop_callback = &NativeBindings.DropGcHandle,
                },
                callback = &NativeBindings.FailureCallback,
            };

            var sessionBytes = sessionId.HasValue
                ? sessionId.Value.ToByteArray(bigEndian: true)
                : [];
            var transactionBytes = transactionId.HasValue
                ? transactionId.Value.ToByteArray(bigEndian: true)
                : [];

            fixed (byte* session = sessionBytes.AsSpan())
            fixed (byte* transaction = transactionBytes.AsSpan())
            fixed (byte* payload = bytes.AsSpan())
            {
                NativeMethods.execute(
                    _id,
                    method,
                    session,
                    sessionBytes.Length,
                    transaction,
                    transactionBytes.Length,
                    payload,
                    bytes.Count,
                    successAction,
                    failureAction
                );
            }
        }

        try
        {
#if NET7_0_OR_GREATER
            var executionTime = Stopwatch.GetElapsedTime(executionStartTime);
#else
            long executionEndTime = Stopwatch.GetTimestamp();
            var executionTime = TimeSpan.FromTicks(executionEndTime - executionStartTime);
#endif

            _surrealDbLoggerFactory?.Method?.LogMethodSuccess(
                method.ToString(), // TODO : Avoid ToString()
                SurrealDbLoggerExtensions.FormatRequestParameters(
                    parameters!,
                    _parameters!.Logging.SensitiveDataLoggingEnabled
                ),
                SurrealDbLoggerExtensions.FormatExecutionTime(executionTime)
            );

            return await taskCompletionSource.Task.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            if (!cancellationToken.IsCancellationRequested)
            {
                _surrealDbLoggerFactory?.Method?.LogMethodFailed(method.ToString(), "Timeout"); // TODO : Avoid ToString()
                throw new TimeoutException();
            }

            throw;
        }
    }
}
