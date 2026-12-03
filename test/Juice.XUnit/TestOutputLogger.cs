using Juice.Extensions.Logging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Configuration;
using Xunit;

namespace Microsoft.Extensions.Logging
{
    public class TestOutputLoggerOptions
    {
    }

    public sealed class TestOutputLoggerProvider : LoggerProvider
    {
        private readonly ITestOutputHelper _output;
        public TestOutputLoggerProvider(
            ITestOutputHelper testOutput)
        {
            _output = testOutput;
        }

        public override void WriteLog<TState>(LogEntry<TState> entry, string formattedMessage, IExternalScopeProvider? scopeProvider)
        {
            Write($"[{entry.LogLevel}] {entry.Category} - {formattedMessage}");
        }

        private void Write(string format, params object[] args) => Write(string.Format(format, args));

        private void Write(string message)
        {
            try
            {
                _output.WriteLine(message);
            }
            catch (InvalidOperationException)
            {
                // "There is no currently active test": something (a host still stopping, a background service)
                // logged after its test ended. There is no output left to write to, and letting the exception
                // escape fails the whole test assembly with a catastrophic error.
            }
        }
        private List<string> _scopes = new();
        // scopes are tracked per provider, not per async flow: concurrent handlers must not interleave updates
        private readonly object _scopesLock = new();
        public override void ScopeStarted<TState>(string category, TState state, IExternalScopeProvider? scopeProvider)
        {
            lock (_scopesLock)
            {
                StartScope(category, state);
            }
        }

        private void StartScope<TState>(string category, TState state)
        {
            Write(category);
            if (state is string scope)
            {
                var i = _scopes.IndexOf(scope);
                if (i == -1)
                {
                    var newScopes = new List<string>(_scopes)
                    {
                        scope
                    };
                    BeginScopes(_scopes, newScopes);
                    _scopes = newScopes;
                }
            }
            else if (state is string[] scopes)
            {
                var newScopes = new List<string>(_scopes);
                newScopes.AddRange(scopes);
                BeginScopes(_scopes, newScopes);
                _scopes = newScopes;
            }
            else if (state is IEnumerable<KeyValuePair<string, object>> kvps)
            {
                var objScopes = kvps.ToList();

                var newScopes = new List<string>(_scopes);
                newScopes.AddRange(objScopes.Select(s => $"{s.Key}: {s.Value}"));
                BeginScopes(_scopes, newScopes);
                _scopes = newScopes;

            }
        }

        private void BeginScopes(List<string> scopes, List<string> newScopes)
        {

            for (var i = 0; i < scopes.Count; i++)
            {
                if (scopes[i] != newScopes[i])
                {
                    for (var j = i; j < newScopes.Count; j++)
                    {
                        Write("{0} Begin: {1}", new string('-', (j + 1) * 4), newScopes[j]);
                    }
                    Write("");
                    return;
                }
            }
            if (newScopes.Count > scopes.Count)
            {
                for (var j = scopes.Count; j < newScopes.Count; j++)
                {
                    Write("{0} Begin: {1}", new string('-', (j + 1) * 4), newScopes[j]);
                }
                Write("");
            }
        }

        public override void ScopeDisposed<TState>(string category, TState state, IExternalScopeProvider? scopeProvider)
        {
            lock (_scopesLock)
            {
                DisposeScope(category, state);
            }
        }

        private void DisposeScope<TState>(string category, TState state)
        {
            Write(category);
            if (state is string scope)
            {
                var i = _scopes.IndexOf(scope);
                if (i >= 0)
                {
                    var newScopes = _scopes.Take(i).ToList();
                    EndScopes(_scopes, newScopes);
                    _scopes = newScopes;
                }
            }
            else if (state is string[] scopes)
            {
                var newScopes = new List<string>(_scopes);
                foreach (var s in scopes)
                {
                    var i = newScopes.LastIndexOf(s);
                    if (i >= 0)
                    {
                        newScopes = newScopes.Take(i).ToList();
                    }
                }
                EndScopes(_scopes, newScopes);
                _scopes = newScopes;
            }
            else if (state is IEnumerable<KeyValuePair<string, object>> kvps)
            {

                var newScopes = new List<string>(_scopes);
                foreach (var s in kvps.Select(s => $"{s.Key}: {s.Value}"))
                {
                    var i = newScopes.LastIndexOf(s);
                    if (i >= 0)
                    {
                        newScopes = newScopes.Take(i).ToList();
                    }
                }
                EndScopes(_scopes, newScopes);
                _scopes = newScopes;
            }
        }

        private void EndScopes(List<string> scopes, List<string> newScopes)
        {
            for (var i = 0; i < scopes.Count; i++)
            {
                if (i >= newScopes.Count)
                {
                    Write("");
                    for (var j = scopes.Count - 1; j >= i; j--)
                    {
                        Write("{0}   End: {1}", new string('-', (j + 1) * 4), scopes[j]);
                    }
                    Write("");
                    break;
                }
                if (scopes[i] != newScopes[i])
                {
                    Write("");
                    for (var j = scopes.Count - 1; j >= i; j--)
                    {
                        Write("{0}   End: {1}", new string('-', (j + 1) * 4), scopes[j]);
                    }
                    Write("");
                    return;
                }
            }
        }

    }

    public static class TestOutputLoggerExtensions
    {
        public static ILoggingBuilder AddTestOutputLogger(
            this ILoggingBuilder builder,
            ITestOutputHelper? outputHelper = default)
        {
            builder.AddConfiguration();

            if (outputHelper is null)
            {
                builder.Services.TryAddEnumerable(
                    ServiceDescriptor.Singleton<ILoggerProvider, TestOutputLoggerProvider>());
            }
            else
            {
                builder.Services.TryAddEnumerable(
                    ServiceDescriptor.Singleton<ILoggerProvider, TestOutputLoggerProvider>(sp
                        => new TestOutputLoggerProvider(outputHelper)));
            }

            LoggerProviderOptions.RegisterProviderOptions
                <TestOutputLoggerOptions, TestOutputLoggerProvider>(builder.Services);

            return builder;
        }

        public static ILoggingBuilder AddTestOutputLogger(
            this ILoggingBuilder builder,
            Action<TestOutputLoggerOptions> configure,
            ITestOutputHelper? outputHelper = default)
        {
            builder.AddTestOutputLogger(outputHelper);
            builder.Services.Configure(configure);

            return builder;
        }
    }
}
