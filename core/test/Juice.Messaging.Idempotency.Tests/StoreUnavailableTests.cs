using FluentAssertions;
using Juice.Extensions.Redis;
using Juice.Messaging.Idempotency.Cache;
using Juice.Messaging.Idempotency.Redis;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using StackExchange.Redis;

namespace Juice.Messaging.Idempotency.Tests
{
    /// <summary>
    /// A store that can't be reached throws from <see cref="IIdempotencyService.TryBeginRequestAsync"/>, as the EF store does.
    /// Reporting <see cref="IdempotencyOutcome.InProgress"/> instead claimed that another execution held the key, and broker
    /// consumers acknowledged the message without running a handler.
    /// </summary>
    public class StoreUnavailableTests
    {
        [Fact(DisplayName = "Redis: no connection is an error, not InProgress")]
        public async Task Redis_without_a_connection_throwsAsync()
        {
            var store = Redis(new FailingConnectionProvider());

            var begin = () => store.TryBeginRequestAsync("scope", "key").AsTask();

            await begin.Should().ThrowAsync<RedisConnectionException>();
        }

        [Fact(DisplayName = "Redis: a command that fails is an error, not InProgress")]
        public async Task Redis_command_failure_throwsAsync()
        {
            var options = ConfigurationOptions.Parse("127.0.0.1:1");
            options.AbortOnConnectFail = false;
            options.ConnectTimeout = 200;
            options.ConnectRetry = 0;
            options.BacklogPolicy = BacklogPolicy.FailFast;
            using var unreachable = await ConnectionMultiplexer.ConnectAsync(options);
            var store = Redis(new FixedConnectionProvider(unreachable));

            var begin = () => store.TryBeginRequestAsync("scope", "key").AsTask();

            await begin.Should().ThrowAsync<RedisConnectionException>();
        }

        [Theory(DisplayName = "Redis: a completion without a connection is logged, not thrown: the operation already ran")]
        [InlineData(true)]
        [InlineData(false)]
        public async Task Redis_completion_without_a_connection_doesnt_throwAsync(bool success)
        {
            var store = Redis(new FailingConnectionProvider());

            var complete = () => store.TryCompleteRequestAsync("scope", "key", success, "result", CancellationToken.None).AsTask();

            await complete.Should().NotThrowAsync();
        }

        [Fact(DisplayName = "DistributedCache: a cache that fails is an error, not InProgress")]
        public async Task DistributedCache_failure_throwsAsync()
        {
            var store = new DistributecCacheIdempotencyService(new FailingCache(), Serializer(),
                NullLogger<DistributecCacheIdempotencyService>.Instance);

            var begin = () => store.TryBeginRequestAsync("scope", "key").AsTask();

            await begin.Should().ThrowAsync<TimeoutException>();
        }

        private static RedisIdempotencyService Redis(IRedisConnectionProvider<RedisIdempotencyService> provider)
            => new(NullLogger<RedisIdempotencyService>.Instance, provider, Serializer());

        private static IMessageSerializer Serializer()
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddMessaging();
            return services.BuildServiceProvider().GetRequiredService<IMessageSerializer>();
        }

        private sealed class FailingConnectionProvider : IRedisConnectionProvider<RedisIdempotencyService>
        {
            public Task<IConnectionMultiplexer> GetConnectionAsync()
                => throw new RedisConnectionException(ConnectionFailureType.UnableToConnect, "unreachable (test)");
        }

        private sealed class FixedConnectionProvider(IConnectionMultiplexer connection) : IRedisConnectionProvider<RedisIdempotencyService>
        {
            public Task<IConnectionMultiplexer> GetConnectionAsync() => Task.FromResult(connection);
        }

        private sealed class FailingCache : IDistributedCache
        {
            private static TimeoutException Down() => new("cache unreachable (test)");
            public byte[]? Get(string key) => throw Down();
            public Task<byte[]?> GetAsync(string key, CancellationToken token = default) => throw Down();
            public void Set(string key, byte[] value, DistributedCacheEntryOptions options) => throw Down();
            public Task SetAsync(string key, byte[] value, DistributedCacheEntryOptions options, CancellationToken token = default) => throw Down();
            public void Refresh(string key) => throw Down();
            public Task RefreshAsync(string key, CancellationToken token = default) => throw Down();
            public void Remove(string key) => throw Down();
            public Task RemoveAsync(string key, CancellationToken token = default) => throw Down();
        }
    }
}
