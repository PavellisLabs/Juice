using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using Juice.Messaging.Diagnostics;

namespace Juice.MediatR.Diagnostics
{
    /// <summary>
    /// Spans and metrics of the mediator behaviors, on <see cref="JuiceActivitySource"/> and <see cref="JuiceMeter"/>.
    /// The operation name is the request type (a bounded set), never a value of the request.
    /// <para><c>juice.outcome</c>: <c>error</c> when the pipeline threw, <c>failed</c> when it returned an
    /// <see cref="IOperationResult"/> that did not succeed, else <c>success</c>.</para>
    /// </summary>
    internal static class MediatorTelemetry
    {
        public const string OperationTag = "juice.operation";
        public const string KindTag = "juice.mediator.kind";
        public const string OutcomeTag = "juice.outcome";

        public const string Success = "success";
        public const string Failed = "failed";
        public const string Error = "error";

        /// <summary>Fixed on purpose: nothing of the result (message, stack trace, exception) reaches the span.</summary>
        public const string FailedStatusDescription = "Operation result not succeeded";

        private static readonly ConcurrentDictionary<Type, string> _names = new();

        private static readonly Counter<long> _requests = JuiceMeter.Meter.CreateCounter<long>(
            "juice.mediator.requests", unit: "{request}", description: "Mediator requests and notifications handled.");

        private static readonly Counter<long> _errors = JuiceMeter.Meter.CreateCounter<long>(
            "juice.mediator.errors", unit: "{error}", description: "Mediator requests and notifications that threw.");

        private static readonly Histogram<double> _duration = JuiceMeter.Meter.CreateHistogram<double>(
            "juice.mediator.request.duration", unit: "s", description: "Duration of mediator requests and notifications, behaviors included.");

        /// <summary>True when a meter listener or an activity listener would receive what the behaviors record.</summary>
        public static bool IsObserved
            => _requests.Enabled || _errors.Enabled || _duration.Enabled || JuiceActivitySource.Source.HasListeners();

        public static bool ShouldInstrument(this MediatorTelemetryOptions options, Type type, bool notification)
            => options.Enabled
                && (!notification || options.EnableNotifications)
                && (options.Filter?.Invoke(type) ?? true);

        public static async ValueTask<T> RunAsync<T>(Type type, string kind, Func<ValueTask<T>> next)
        {
            var operation = GetName(type);
            var started = Stopwatch.GetTimestamp();
            using var activity = Start(operation, kind);
            try
            {
                var result = await next().ConfigureAwait(false);
                var outcome = ResultShape<T>.MayBeOperationResult && result is IOperationResult { Succeeded: false }
                    ? Failed : Success;
                if (outcome == Failed)
                {
                    activity?.SetStatus(ActivityStatusCode.Error, FailedStatusDescription);
                }
                Complete(activity, operation, kind, started, outcome, error: null);
                return result;
            }
            catch (Exception ex)
            {
                MessagingActivity.SetError(activity, ex);
                Complete(activity, operation, kind, started, Error, ex);
                throw;
            }
        }

        public static async ValueTask RunAsync(Type type, string kind, Func<ValueTask> next)
        {
            var operation = GetName(type);
            var started = Stopwatch.GetTimestamp();
            using var activity = Start(operation, kind);
            try
            {
                await next().ConfigureAwait(false);
                Complete(activity, operation, kind, started, Success, error: null);
            }
            catch (Exception ex)
            {
                MessagingActivity.SetError(activity, ex);
                Complete(activity, operation, kind, started, Error, ex);
                throw;
            }
        }

        private static Activity? Start(string operation, string kind)
        {
            if (!JuiceActivitySource.Source.HasListeners())
            {
                return null;
            }
            var activity = JuiceActivitySource.Source.StartActivity("mediator " + operation, ActivityKind.Internal);
            if (activity is { IsAllDataRequested: true })
            {
                activity.SetTag(MessagingActivity.Tags.Component, "mediator");
                activity.SetTag(OperationTag, operation);
                activity.SetTag(KindTag, kind);
                MessagingActivity.EnrichWithMessageContext(activity);
            }
            return activity;
        }

        private static void Complete(Activity? activity, string operation, string kind, long started, string outcome, Exception? error)
        {
            if (activity is { IsAllDataRequested: true })
            {
                activity.SetTag(OutcomeTag, outcome);
            }
            var tags = new TagList
            {
                { OperationTag, operation },
                { KindTag, kind }
            };
            if (error != null)
            {
                tags.Add("error.type", error.GetType().FullName);
                // recorded before the outcome tag: the errors series keeps the tags it had
                _errors.Add(1, tags);
            }
            tags.Add(OutcomeTag, outcome);
            _requests.Add(1, tags);
            _duration.Record((Stopwatch.GetTimestamp() - started) / (double)Stopwatch.Frequency, tags);
        }

        /// <summary>
        /// Readable type name: <c>GetOrders</c>, <c>Paged&lt;Order&gt;</c>; generic arguments without assembly names.
        /// </summary>
        internal static string GetName(Type type) => _names.GetOrAdd(type, static t => Format(t));

        private static string Format(Type type)
        {
            if (!type.IsGenericType)
            {
                return type.Name;
            }
            var name = type.Name;
            var tick = name.IndexOf('`');
            return (tick > 0 ? name.Substring(0, tick) : name)
                + "<" + string.Join(",", type.GetGenericArguments().Select(Format)) + ">";
        }
    }

    /// <summary>
    /// Whether a response of type <typeparamref name="T"/> can hold an <see cref="IOperationResult"/>: decided once per type,
    /// so the per-call cost is one type test (and none for sealed non-result types such as <c>string</c> or <c>int</c>).
    /// A struct response that implements <see cref="IOperationResult"/> (or its <c>Nullable</c>) is boxed once per call for the test.
    /// </summary>
    internal static class ResultShape<T>
    {
        public static readonly bool MayBeOperationResult = Compute(Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T));

        private static bool Compute(Type type)
            => typeof(IOperationResult).IsAssignableFrom(type)
                || (!type.IsValueType && !type.IsSealed);
    }
}
