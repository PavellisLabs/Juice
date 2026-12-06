using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using FluentAssertions;
using Juice.Domain;
using Xunit;

namespace Juice.Core.Tests
{
    /// <summary>A value object's validation errors are kept, so it throws on invalid input (#152).</summary>
    public class ValueObjectValidationTests
    {
        private sealed class Code : ValueObject
        {
            public Code(string value) => Set(value);
            public string Value { get; private set; } = "";

            public void Set(string value)
            {
                this.ClearValidationErrors();
                Value = value;
                this.NotExceededLength(Value, 3);
                this.ThrowIfHasErrors();
            }
            protected override IEnumerable<object> GetEqualityComponents() { yield return Value; }
        }

        [Fact]
        public void An_invalid_value_object_throws()
        {
            var create = () => new Code("ABCD");
            create.Should().Throw<ValidationException>().WithMessage("*max 3 characters*");
        }

        [Fact]
        public void Errors_cleared_before_validating_again_are_not_kept()
        {
            var code = new Code("ABC");
            var invalid = () => code.Set("ABCD");
            invalid.Should().Throw<ValidationException>();

            code.Set("AB");

            code.ValidationErrors.Should().BeEmpty();
        }

        [Fact]
        public void A_valid_value_object_has_no_errors()
        {
            new Code("ABC").ValidationErrors.Should().BeEmpty();
        }
    }
}
