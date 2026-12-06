using System.Collections.Generic;
using FluentAssertions;
using Juice.Domain;
using Xunit;

namespace Juice.Core.Tests
{
    /// <summary><c>==</c> and <c>!=</c> on value objects, null on either side (PavellisLabs/Juice.Audit#45).</summary>
    public class ValueObjectEqualityTests
    {
        private sealed class Money : ValueObject
        {
            public Money(decimal amount) => Amount = amount;
            public decimal Amount { get; }
            protected override IEnumerable<object> GetEqualityComponents() { yield return Amount; }
        }

        private static readonly Money? None = null;

        [Fact]
        public void Null_equals_null()
        {
            (None == null).Should().BeTrue();
            (null == None).Should().BeTrue();
            (None != null).Should().BeFalse();
            (null != None).Should().BeFalse();
        }

        [Fact]
        public void A_value_never_equals_null()
        {
            var one = new Money(1);
            (one == null).Should().BeFalse();
            (null == one).Should().BeFalse();
            (one != null).Should().BeTrue();
            (null != one).Should().BeTrue();
        }

        [Fact]
        public void Values_compare_by_their_components()
        {
            (new Money(1) == new Money(1)).Should().BeTrue();
            (new Money(1) != new Money(2)).Should().BeTrue();
        }
    }
}
