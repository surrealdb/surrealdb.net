using SurrealDb.Embedded.InMemory;

namespace SurrealDb.Net.Tests;

public class EmbeddedCancellationTests
{
    [Test]
    public async Task ShouldUnregisterCallerCancellationAfterCompletedQuery()
    {
        await using var client = new SurrealDbMemoryClient();
        await client.Use("cancellation", "query");
        using var caller = new CancellationTokenSource();

        var result = await client.RawQuery("RETURN 1;", cancellationToken: caller.Token);
        result.EnsureAllOks();

        Action cancel = caller.Cancel;
        cancel.Should().NotThrow();
    }

    [Test]
    public async Task ShouldUnregisterCallerCancellationAfterCompletedExport()
    {
        await using var client = new SurrealDbMemoryClient();
        await client.Use("cancellation", "export");
        using var caller = new CancellationTokenSource();

        var result = await client.Export(cancellationToken: caller.Token);
        result.Should().NotBeNullOrWhiteSpace();

        Action cancel = caller.Cancel;
        cancel.Should().NotThrow();
    }

    [Test]
    public async Task ShouldUnregisterCallerCancellationAfterCompletedImport()
    {
        await using var client = new SurrealDbMemoryClient();
        await client.Use("cancellation", "import");
        await client.RawQuery("CREATE marker:1 SET value = 'retained';");
        var export = await client.Export();
        await client.Delete("marker");
        using var caller = new CancellationTokenSource();

        await client.Import(export, cancellationToken: caller.Token);
        var restored = await client.Select<object>("marker");
        restored.Should().HaveCount(1);

        Action cancel = caller.Cancel;
        cancel.Should().NotThrow();
    }

    [Test]
    [Arguments("query")]
    [Arguments("export")]
    public async Task ShouldStillObserveAlreadyCancelledCaller(string operation)
    {
        await using var client = new SurrealDbMemoryClient();
        await client.Use("cancellation", "already_cancelled");
        using var caller = new CancellationTokenSource();
        caller.Cancel();

        Func<Task> execute = async () =>
        {
            switch (operation)
            {
                case "query":
                    await client.RawQuery("RETURN 1;", cancellationToken: caller.Token);
                    break;
                case "export":
                    await client.Export(cancellationToken: caller.Token);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(operation));
            }
        };

        await execute.Should().ThrowAsync<OperationCanceledException>();
    }

    [Test]
    [Arguments("query")]
    [Arguments("export")]
    [Arguments("import")]
    public async Task ShouldSurviveCancellationWhileRequestInFlight(string operation)
    {
        await using var client = new SurrealDbMemoryClient();
        await client.Use("cancellation", "inflight");
        await client.RawQuery("CREATE item:seed SET value = 1;");

        for (var iteration = 0; iteration < 50; iteration++)
        {
            using var caller = new CancellationTokenSource();

            Task running;
            switch (operation)
            {
                case "query":
                    running = client.RawQuery(
                        "SELECT * FROM item; SELECT count() FROM item GROUP ALL;",
                        null,
                        caller.Token
                    );
                    break;
                case "export":
                    running = client.Export(cancellationToken: caller.Token);
                    break;
                case "import":
                    running = client.Import(
                        "UPSERT marker:1 SET value = 'retained';",
                        cancellationToken: caller.Token
                    );
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(operation));
            }

            caller.Cancel();
            try
            {
                await running;
            }
            catch (OperationCanceledException) { }

            // 💡 Lets the abandoned native request complete: a second completion of the task would crash the test host
            await Task.Delay(5);
        }

        var after = await client.RawQuery("RETURN 1;");
        after.EnsureAllOks();
    }

    [Test]
    public async Task ShouldSurviveCancellationWhileConnecting()
    {
        for (var iteration = 0; iteration < 50; iteration++)
        {
            await using var client = new SurrealDbMemoryClient();
            using var caller = new CancellationTokenSource();

            var connecting = client.Connect(caller.Token);
            caller.Cancel();
            try
            {
                await connecting;
            }
            catch (OperationCanceledException) { }

            await Task.Delay(5);

            // 💡 The engine must be usable once the abandoned native connect has completed
            var after = await client.RawQuery("RETURN 1;");
            after.EnsureAllOks();
        }
    }
}
