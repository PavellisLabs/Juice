using FluentAssertions;
using Juice.Measurement;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Juice.Core.Tests
{
    public class ExecutionTimeMeasurementRegistrationTest
    {
        [Fact]
        public void Measurement_should_be_registered_by_default()
        {
            using var provider = new ServiceCollection().AddExecutionTimeMeasurement().BuildServiceProvider();
            using var scope = provider.CreateScope();

            scope.ServiceProvider.GetService<ITimeTracker>().Should().NotBeNull();
        }

        [Fact]
        public void Measurement_should_not_be_registered_when_disabled()
        {
            using var provider = new ServiceCollection().AddExecutionTimeMeasurement(enabled: false).BuildServiceProvider();
            using var scope = provider.CreateScope();

            scope.ServiceProvider.GetService<ITimeTracker>().Should().BeNull();
        }

        [Fact]
        public void Overload_registers_tracker_with_rootSpans_false()
        {
            using var provider = new ServiceCollection().AddExecutionTimeMeasurement(enabled: true, rootSpans: false).BuildServiceProvider();
            using var scope = provider.CreateScope();
            using var listener = new System.Diagnostics.ActivityListener
            {
                ShouldListenTo = s => s.Name == TimeTrackerActivitySource.Name,
                Sample = (ref System.Diagnostics.ActivityCreationOptions<System.Diagnostics.ActivityContext> _) => System.Diagnostics.ActivitySamplingResult.AllData
            };
            System.Diagnostics.ActivitySource.AddActivityListener(listener);

            using (scope.ServiceProvider.GetRequiredService<ITimeTracker>().BeginScope("work"))
            {
                System.Diagnostics.Activity.Current.Should().BeNull("no request, so no root span");
            }
        }

        [Fact]
        public void Enabled_false_registers_nothing()
        {
            using var provider = new ServiceCollection().AddExecutionTimeMeasurement(enabled: false, rootSpans: false).BuildServiceProvider();
            using var scope = provider.CreateScope();

            scope.ServiceProvider.GetService<ITimeTracker>().Should().BeNull();
        }

        [Fact]
        public void TryAdd_keeps_app_registration()
        {
            var services = new ServiceCollection();
            services.AddScoped<ITimeTracker, AppTracker>();
            using var provider = services.AddExecutionTimeMeasurement(enabled: true, rootSpans: false).BuildServiceProvider();
            using var scope = provider.CreateScope();

            scope.ServiceProvider.GetRequiredService<ITimeTracker>().Should().BeOfType<AppTracker>();
        }

        private sealed class AppTracker : Juice.Measurement.Internal.TimeTracker
        {
        }

        [Fact]
        public void Obsolete_callback_should_keep_registering_the_tracker()
        {
#pragma warning disable CS0618
            using var provider = new ServiceCollection().AddExecutionTimeMeasurement(enabled => { }).BuildServiceProvider();
#pragma warning restore CS0618
            using var scope = provider.CreateScope();

            scope.ServiceProvider.GetService<ITimeTracker>().Should().NotBeNull();
        }
    }
}
