using Persistence.Store;

namespace Persistence.Tests;

public class ConversationRecallerTests
{
    // Arden's review of #115: the recaller's change had no test of its own. Without it "#30" was stripped to "30" and,
    // two characters long, dropped, so a past utterance was never searched for the number a message named.
    [Theory]
    [InlineData("what did #30 decide?", "\"#30\"")]
    [InlineData("see (#17374), the rule", "\"#17374\"")]
    [InlineData("said in #general today", "\"#general\"")]
    public void BuildMatch_KeepsALeadingHashOnItsWord(string text, string term)
    {
        var match = ConversationRecaller.BuildMatch(text);

        Assert.Contains(term, match);
        Assert.DoesNotContain($"\"{term.Trim('"').TrimStart('#')}\"", match); // not the bare word, which the index no longer has there
    }

    [Fact]
    public void BuildMatch_LeavesOutShortWordsAndHashesAlone()
    {
        Assert.Equal("", ConversationRecaller.BuildMatch("so # it is #a ok ####"));
    }
}
