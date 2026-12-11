
namespace Juice.Messaging.Integrations
{
    public enum EventDispatchResult
    {
        Failure,
        Success,
        NotHandled,
        /// <summary>Another dispatch of this message has already completed.</summary>
        Duplicated,
        /// <summary>
        /// Another dispatch of this message holds its idempotency guard, and may yet fail (or has crashed, until its guard
        /// expires). The handlers didn't run, and the message isn't handled: consumers deliver it again later. An idempotency
        /// store that can't be reached throws from the dispatch instead.
        /// </summary>
        InProgress
    }
}
