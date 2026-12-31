namespace EasySsf.Core.Tests;

public class SsfDeliveryProtocolTests
{
    [Fact]
    public void MembersAreGroupedByTheMessageTheyBelongTo()
    {
        // RFC 8936, section 2.2
        Assert.Equal(["ack", "maxEvents", "returnImmediately", "setErrs"], SsfDeliveryProtocol.PollRequestMembers.Order(StringComparer.Ordinal));
        // RFC 8936, section 2.3
        Assert.Equal(["moreAvailable", "sets"], SsfDeliveryProtocol.PollResponseMembers.Order(StringComparer.Ordinal));
        // RFC 8935, section 2.3
        Assert.Equal(["description", "err"], SsfDeliveryProtocol.ErrorMembers.Order(StringComparer.Ordinal));
    }

    /// <summary>
    /// What the other side puts where a code belongs is text of the other side, and may be
    /// anything it was sent, a credential it echoes for instance.
    /// </summary>
    [Fact]
    public void CodeThatIsNotKnownIsNotTaken()
    {
        Assert.Null(SsfDeliveryProtocol.KnownErrorCode("Bearer eyJhbGciOi"));
        Assert.Null(SsfDeliveryProtocol.KnownErrorCode("INVALID_KEY"));
        Assert.Null(SsfDeliveryProtocol.KnownErrorCode(null));
    }

    [Fact]
    public void CodesOfTheSpecificationsAndOfEasyssfAreKnown()
    {
        Assert.Equal("invalid_key", SsfDeliveryProtocol.KnownErrorCode("invalid_key"));
        Assert.Equal("invalid_token", SsfDeliveryProtocol.KnownErrorCode("invalid_token"));
        Assert.Equal("invalid_state", SsfDeliveryProtocol.KnownErrorCode(SsfDeliveryProtocol.ErrorInvalidState));
    }
}
