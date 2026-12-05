using System.Diagnostics;

namespace Juice.Messaging.Diagnostics
{
    /// <summary>
    /// Runs the fetch of a polling loop (an outbox worker, a queue table) so that an idle poll leaves no trace.
    /// </summary>
    public static class Polling
    {
        /// <summary>
        /// Runs one poll and records <c>juice.messaging.poll.cycles</c> and <c>juice.messaging.poll.duration</c>.
        /// <para>Outside any activity the fetch runs under an unrecorded current <see cref="Activity"/>: with a
        /// parent-based sampler (the OpenTelemetry SDK default) the database spans of the fetch are dropped, instead of
        /// becoming one root trace per poll. With a sampler that ignores the parent they are still recorded, as children of
        /// a span that is never exported. Inside an activity the fetch runs under it, unchanged.</para>
        /// <para>A failed poll is recorded as one error span <c>poll {worker}</c>, then the exception is rethrown. A
        /// cancelled poll records nothing.</para>
        /// </summary>
        /// <param name="worker">A name bounded by configuration, never an id: it is a metric attribute.</param>
        /// <param name="fetch">The query. Materialize its result: the activity is gone when it returns.</param>
        /// <param name="cancellationToken">Passed to <paramref name="fetch"/>.</param>
        /// <param name="foundWork">Whether the result has work, for the <c>result</c> attribute (<c>work</c> or <c>empty</c>).</param>
        public static async Task<T> PollAsync<T>(string worker, Func<CancellationToken, Task<T>> fetch,
            Func<T, bool> foundWork, CancellationToken cancellationToken)
        {
            var start = DateTimeOffset.UtcNow;
            var timestamp = MessagingMetrics.StartTimestamp();
            // never recorded and not started from an ActivitySource: no sampler is asked and no exporter gets it
            var carrier = Activity.Current == null
                ? new Activity("poll") { IsAllDataRequested = false }.SetIdFormat(ActivityIdFormat.W3C).Start()
                : null;
            T result;
            try
            {
                result = await fetch(cancellationToken);
            }
            catch (Exception ex)
            {
                // before the error span, which would else be dropped with the fetch's spans
                carrier?.Stop();
                // a cancelled poll is not an error, whatever the exception: a database provider may throw its own type
                if (!cancellationToken.IsCancellationRequested)
                {
                    RecordError(worker, start, timestamp, ex);
                }
                throw;
            }
            carrier?.Stop();
            MessagingMetrics.RecordPoll(worker, foundWork(result) ? "work" : "empty", null, timestamp);
            return result;
        }

        private static void RecordError(string worker, DateTimeOffset start, long timestamp, Exception exception)
        {
            MessagingMetrics.RecordPoll(worker, "error", exception, timestamp);
            using var span = JuiceActivitySource.Source.StartActivity("poll " + worker, ActivityKind.Internal,
                default(ActivityContext), startTime: start);
            span?.SetTag(MessagingActivity.Tags.Worker, worker);
            MessagingActivity.SetError(span, exception);
        }
    }
}
