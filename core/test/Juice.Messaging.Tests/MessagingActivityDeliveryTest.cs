using System.Diagnostics;
using Juice.Messaging.Diagnostics;

namespace Juice.Messaging.Tests
{
    public class MessagingActivityDeliveryTest
    {
        [Fact]
        public void SetDelivery_tags_attempt_and_redelivered()
        {
            using var listener = Listen(ActivitySamplingResult.AllDataAndRecorded);
            using var activity = JuiceActivitySource.Source.StartActivity("process x", ActivityKind.Consumer);

            MessagingActivity.SetDelivery(activity, 3, true);

            Assert.Equal(3, activity!.GetTagItem(MessagingActivity.Tags.Attempt));
            Assert.Equal(true, activity.GetTagItem(MessagingActivity.Tags.Redelivered));
        }

        [Fact]
        public void SetDelivery_on_null_activity_is_a_no_op()
        {
            var act = () => MessagingActivity.SetDelivery(null, 1, false);

            act();
        }

        [Fact]
        public void SetDelivery_skips_tags_when_not_all_data_requested()
        {
            using var listener = Listen(ActivitySamplingResult.PropagationData);
            using var activity = JuiceActivitySource.Source.StartActivity("process x", ActivityKind.Consumer);

            MessagingActivity.SetDelivery(activity, 2, true);

            Assert.Null(activity!.GetTagItem(MessagingActivity.Tags.Attempt));
            Assert.Null(activity.GetTagItem(MessagingActivity.Tags.Redelivered));
        }

        private static ActivityListener Listen(ActivitySamplingResult sampling)
        {
            var listener = new ActivityListener
            {
                ShouldListenTo = source => source.Name == JuiceActivitySource.Name,
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => sampling,
            };
            ActivitySource.AddActivityListener(listener);
            return listener;
        }
    }
}
