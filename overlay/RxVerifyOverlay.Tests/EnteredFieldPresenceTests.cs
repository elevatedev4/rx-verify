using RxVerifyOverlay.Uia;
using Xunit;

namespace RxVerifyOverlay.Tests;

/// <summary>
/// The three states the date controls are reported in: not read (null), found and empty (""),
/// and a value. Only "found and empty" may trigger the C2 written-from-Expire calculation.
/// </summary>
public class EnteredFieldPresenceTests
{
    [Fact]
    public void AControlThatWasNotFoundIsNotRead()
    {
        Assert.Null(EnteredFieldPresence.Classify(found: false, readFailed: false, value: null));
        Assert.Null(EnteredFieldPresence.Classify(found: false, readFailed: false, value: "11/4/2026"));
    }

    [Fact]
    public void AFailedReadIsNotReadNeverEmpty()
    {
        Assert.Null(EnteredFieldPresence.Classify(found: true, readFailed: true, value: null));
        Assert.Null(EnteredFieldPresence.Classify(found: true, readFailed: true, value: ""));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void AFoundControlWithNothingInItIsEmptyString(string? raw)
    {
        Assert.Equal(string.Empty, EnteredFieldPresence.Classify(found: true, readFailed: false, value: raw));
    }

    [Fact]
    public void AFoundControlWithAValueReturnsIt()
    {
        Assert.Equal("2/2/2027", EnteredFieldPresence.Classify(found: true, readFailed: false, value: "2/2/2027"));
    }
}
