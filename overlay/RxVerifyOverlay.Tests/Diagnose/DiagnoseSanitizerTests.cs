using RxVerifyOverlay.Diagnose;
using Xunit;

namespace RxVerifyOverlay.Tests.Diagnose;

/// <summary>Rule 4 of the Diagnose brief: text becomes its length; AutomationId survives only as a code-style id without a 3+ digit run. Synthetic strings only.</summary>
public class DiagnoseSanitizerTests
{
    [Theory]
    [InlineData(Fakes.FakeName, "<hidden, 9 chars>")]
    [InlineData(Fakes.FakeRx, "<hidden, 10 chars>")]
    [InlineData(Fakes.FakeDob, "<hidden, 14 chars>")]
    [InlineData("", "<hidden, 0 chars>")]
    [InlineData(null, "<hidden, 0 chars>")]
    public void HiddenIsOnlyTheLength(string? text, string expected)
    {
        Assert.Equal(expected, DiagnoseSanitizer.Hidden(text));
    }

    [Fact]
    public void HiddenOfAPathKeepsNoPartOfThePath()
    {
        var hidden = DiagnoseSanitizer.Hidden(Fakes.FakePath);
        Assert.Equal("<hidden, 31 chars>", hidden);
        Fakes.AssertNoLeak(hidden, "Hidden(path)");
    }

    [Theory]
    [InlineData("btnSave")]
    [InlineData("_private")]
    [InlineData("Grid.Row1")]
    [InlineData("item_12_34")]
    [InlineData("txtPatient")]
    [InlineData("a")]
    public void CodeStyleIdsWithoutLongDigitRunsAreKept(string id)
    {
        Assert.Equal(id, DiagnoseSanitizer.AutomationId(id));
    }

    [Fact]
    public void AnIdOfExactlyFortyCharactersIsKeptAndFortyOneIsHidden()
    {
        var forty = new string('a', 40);
        var fortyOne = new string('a', 41);
        Assert.Equal(forty, DiagnoseSanitizer.AutomationId(forty));
        Assert.Equal("<hidden id, 41 chars>", DiagnoseSanitizer.AutomationId(fortyOne));
    }

    [Theory]
    [InlineData("1001", "<hidden id, 4 chars>")]            // starts with a digit
    [InlineData("row123", "<hidden id, 6 chars>")]          // 3-digit run
    [InlineData("lbl_20260102", "<hidden id, 12 chars>")]   // a date-like run
    [InlineData("has space", "<hidden id, 9 chars>")]
    [InlineData("a-b", "<hidden id, 3 chars>")]
    [InlineData("naïve", "<hidden id, 5 chars>")]
    [InlineData("btnSave\n", "<hidden id, 8 chars>")]       // a trailing newline must not slip past the end anchor
    [InlineData(Fakes.FakeName, "<hidden id, 9 chars>")]
    [InlineData(Fakes.FakeRx, "<hidden id, 10 chars>")]
    [InlineData(Fakes.FakeDob, "<hidden id, 14 chars>")]
    [InlineData(Fakes.FakePath, "<hidden id, 31 chars>")]
    public void OtherIdsAreReplacedByTheirLength(string id, string expected)
    {
        Assert.Equal(expected, DiagnoseSanitizer.AutomationId(id));
    }

    [Fact]
    public void AnEmptyOrMissingIdPrintsAsDash()
    {
        Assert.Equal("-", DiagnoseSanitizer.AutomationId(null));
        Assert.Equal("-", DiagnoseSanitizer.AutomationId(""));
    }

    [Fact]
    public void TwoDigitRunsAreFineButThreeAreNot()
    {
        Assert.Equal("ab12cd34", DiagnoseSanitizer.AutomationId("ab12cd34"));
        Assert.StartsWith("<hidden id", DiagnoseSanitizer.AutomationId("ab12c345"));
    }

    [Theory]
    [InlineData("WindowsForms10.EDIT.app.0.141b42a_r6_ad1")]
    [InlineData("#32770")]
    [InlineData("Chrome_WidgetWin_1")]
    [InlineData("HwndWrapper[RxVerify;;abc]", false)]
    public void ClassNamesAreKeptOnlyWhenIdentifierShaped(string name, bool kept = true)
    {
        var result = DiagnoseSanitizer.ClassName(name);
        if (kept) Assert.Equal(name, result);
        else Assert.StartsWith("<hidden class,", result);
    }

    [Fact]
    public void AClassNameThatLooksLikeTextIsHidden()
    {
        Assert.Equal("<hidden class, 9 chars>", DiagnoseSanitizer.ClassName(Fakes.FakeName));
        Assert.Equal("<hidden class, 31 chars>", DiagnoseSanitizer.ClassName(Fakes.FakePath));
    }

    [Fact]
    public void HiddenPropertyIsOmittedWhenEmptyAndOtherwiseOnlyALength()
    {
        Assert.Equal("", DiagnoseSanitizer.HiddenProperty("name", null));
        Assert.Equal("", DiagnoseSanitizer.HiddenProperty("name", ""));
        Assert.Equal(" name=<hidden, 9 chars>", DiagnoseSanitizer.HiddenProperty("name", Fakes.FakeName));
    }
}
