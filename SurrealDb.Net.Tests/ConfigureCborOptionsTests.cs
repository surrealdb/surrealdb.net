using Microsoft.Extensions.DependencyInjection;
using SurrealDb.Net.Internals;

namespace SurrealDb.Net.Tests;

public class ConfigureCborOptionsTests
{
    [Test]
    [RemoteConnectionStringFixtureGenerator]
    public async Task ShouldConfigureCborOptionsOncePerClient(string connectionString)
    {
        int configureCount = 0;

        await using var client = new SurrealDbClient(
            SurrealDbOptions.Create().FromConnectionString(connectionString).Build(),
            configureCborOptions: _ => Interlocked.Increment(ref configureCount)
        );

        await client.Version();
        await client.Version();
        await client.Health();

        // 💡 Once per wire format. Over HTTP, a 4.x server moves the client from CBOR to cbor.2 after its first answer
        var version = await SurrealDbClientGenerator.GetSurrealTestVersion(connectionString);
        bool usesBothFormats = client.Engine is SurrealDbHttpEngine && version.Major >= 4;

        configureCount.Should().Be(usesBothFormats ? 2 : 1);
    }
}
