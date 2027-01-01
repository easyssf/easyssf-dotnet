using System.Text.Json;
using System.Text.Json.Nodes;

using EasySsf.Core.Event;
using EasySsf.Core.Stream;
using EasySsf.Core.Support;

namespace EasySsf.Core.Tests.Stream;

public class SsfStreamRequestTests
{
    private static readonly Uri PushEndpoint = new("https://receiver.example/ssf/push");

    private const string Push = "{\"method\":\"urn:ietf:rfc:8935\",\"endpoint_url\":\"https://receiver.example/ssf/push\"}";

    private static JsonElement J(string json)
    {
        return SsfJson.Parse(json);
    }

    private static void AssertRefused(string json, string member)
    {
        SsfStreamRequestException ex = Assert.Throws<SsfStreamRequestException>(() => SsfStreamRequest.Parse(J(json)));
        Assert.Equal(member, ex.Member);
        Assert.StartsWith(member + " ", ex.Message);
    }

    [Fact]
    public void ParseRefusesMembersOfTheWrongType()
    {
        AssertRefused("{\"delivery\":\"poll\"}", "delivery");
        AssertRefused("{\"delivery\":{}}", "delivery.method");
        AssertRefused("{\"delivery\":{\"method\":8936}}", "delivery.method");
        AssertRefused("{\"events_requested\":\"CaepSessionRevoked\"}", "events_requested");
        AssertRefused("{\"events_requested\":[\"CaepSessionRevoked\",1]}", "events_requested");
        AssertRefused("{\"description\":1}", "description");
        AssertRefused("[]", "request");
    }

    [Fact]
    public void ParseRefusesAPushDeliveryWithoutAnAbsoluteEndpoint()
    {
        AssertRefused("{\"delivery\":{\"method\":\"urn:ietf:rfc:8935\"}}", "delivery.endpoint_url");
        // under the name the drafts had for the method as well
        AssertRefused("{\"delivery\":{\"method\":\"" + SsfDeliveryMethods.PushLegacyUri + "\"}}", "delivery.endpoint_url");
        foreach (string endpoint in new[] { "\"\"", "\"receiver.example/push\"", "\"/push\"", "\"https://\"", "\"not a url\"", "1" })
        {
            AssertRefused("{\"delivery\":{\"method\":\"urn:ietf:rfc:8935\",\"endpoint_url\":" + endpoint + "}}", "delivery.endpoint_url");
        }
        AssertRefused("{\"delivery\":{\"method\":\"urn:ietf:rfc:8935\",\"endpoint_url\":\"https://receiver.example/ssf/push\","
            + "\"authorization_header\":[\"Bearer secret\"]}}", "delivery.authorization_header");
    }

    [Fact]
    public void NameOfAnEventFamilyAsksForAllItsEventTypesAndIsNoEventTypeFromAPeer()
    {
        // what a peer sent is event types: the name of a family is not expanded
        System.Text.Json.JsonElement sent = SsfJson.Parse("{\"delivery\":{\"method\":\"urn:ietf:rfc:8936\"},\"events_requested\":[\"risc\",\"CaepSessionRevoked\"]}");
        Assert.Equal(["risc", SsfEventTypes.CaepSessionRevoked], SsfStreamRequest.Parse(sent).EventsRequested);
        Assert.Equal(["risc", SsfEventTypes.CaepSessionRevoked], SsfStreamRequest.From(sent)!.EventsRequested);

        // what an application asks for
        SsfStreamRequest request = SsfStreamRequest.CreateBuilder().EventsRequested("risc", "CaepSessionRevoked").Build();
        Assert.Equal([.. SsfEventTypes.EventTypes(SsfEventFamily.Risc), SsfEventTypes.CaepSessionRevoked], request.EventsRequested);
        Assert.DoesNotContain("risc", request.EventsRequested!);
    }

    [Fact]
    public void ParseDoesNotLookAtWhatTheTransmitterSupplies()
    {
        SsfStreamRequest request = SsfStreamRequest.Parse(J("{\"stream_id\":1,\"iss\":[],\"events_delivered\":\"all\",\"delivery\":" + Push + "}"));
        Assert.Equal(["delivery"], request.ToJsonObject().Select(member => member.Key));
    }

    [Fact]
    public void ParseKeepsADeliveryMethodItDoesNotKnow()
    {
        SsfStreamDelivery delivery = SsfStreamRequest.Parse(J("{\"delivery\":{\"method\":\"urn:example:other\"}}")).Delivery!;
        Assert.Equal("urn:example:other", delivery.Method);
        Assert.Null(delivery.DeliveryMethod);
        Assert.False(delivery.IsPush);
        Assert.False(delivery.IsPoll);
    }

    [Fact]
    public void DeliveryMethodIsKnownByTheNameTheDraftsHadForIt()
    {
        SsfStreamDelivery push = SsfStreamRequest.Parse(J("{\"delivery\":{\"method\":\"" + SsfDeliveryMethods.PushLegacyUri
            + "\",\"endpoint_url\":\"https://receiver.example/ssf/push\"}}")).Delivery!;
        Assert.True(push.IsPush);
        Assert.True(push.HasLegacyMethod);
        Assert.Equal(SsfDeliveryMethods.PushLegacyUri, push.Method);
        SsfStreamDelivery poll = SsfStreamDelivery.From(J("{\"method\":\"" + SsfDeliveryMethods.PollLegacyUri + "\"}"))!;
        Assert.True(poll.IsPoll);
        Assert.False(SsfStreamDelivery.Poll().HasLegacyMethod);
        Assert.Equal(SsfDeliveryMethod.Poll, SsfDeliveryMethods.FromUri(SsfDeliveryMethod.Poll.LegacyUri()));
        Assert.Null(SsfDeliveryMethods.FromUri("urn:example:other"));
    }

    [Fact]
    public void WhatIsNotNamedIsNotTheSameAsEmpty()
    {
        SsfStreamRequest nothing = SsfStreamRequest.CreateBuilder().Build();
        Assert.Null(nothing.EventsRequested);
        Assert.Null(nothing.Delivery);
        Assert.Empty(nothing.ToJsonObject());
        SsfStreamRequest none = SsfStreamRequest.Parse(J("{\"events_requested\":[]}"));
        Assert.NotNull(none.EventsRequested);
        Assert.Empty(none.EventsRequested);
        Assert.Equal("{\"events_requested\":[]}", none.ToJsonObject().ToJsonString());
        Assert.NotEqual(nothing, none);
    }

    [Fact]
    public void FactoriesBuildWhatAReceiverSends()
    {
        SsfStreamRequest push = SsfStreamRequest.Push(PushEndpoint, "Bearer secret", ["CaepSessionRevoked", "CaepSessionRevoked"], "test");
        Assert.Equal("{\"delivery\":{\"method\":\"urn:ietf:rfc:8935\",\"endpoint_url\":\"https://receiver.example/ssf/push\","
            + "\"authorization_header\":\"Bearer secret\"},\"events_requested\":[\"" + SsfEventTypes.CaepSessionRevoked + "\"],\"description\":\"test\"}",
            push.ToJsonObject().ToJsonString());
        Assert.Equal("{\"delivery\":{\"method\":\"urn:ietf:rfc:8936\"},\"events_requested\":[]}",
            SsfStreamRequest.Poll([], null).ToJsonObject().ToJsonString());
        Assert.Equal(push, SsfStreamRequest.Parse(SsfJson.ToElement(push.ToJsonObject())));
    }

    [Fact]
    public void MergeReplacesOnlyWhatTheChangesName()
    {
        SsfStreamRequest stream = SsfStreamRequest.Push(PushEndpoint, "Bearer secret", ["CaepSessionRevoked"], "first")
            .WithProperty("https://vendor.example/priority", J("\"low\""));
        SsfStreamRequest merged = stream.Merge(SsfStreamRequest.CreateBuilder().Description("second")
            .Property("https://vendor.example/priority", J("\"high\"")).Build());
        Assert.Equal("second", merged.Description);
        Assert.Equal(stream.Delivery, merged.Delivery);
        Assert.Equal(stream.EventsRequested, merged.EventsRequested);
        Assert.Equal("high", merged.AdditionalProperties["https://vendor.example/priority"].GetString());
        Assert.True(stream.Merge(SsfStreamRequest.CreateBuilder().Delivery(SsfStreamDelivery.Poll()).Build()).Delivery!.IsPoll);
    }

    [Fact]
    public void PropertyTheSpecificationDefinesIsNoAdditionalOne()
    {
        foreach (string name in new[] { "stream_id", "iss", "aud", "delivery", "events_requested", "description", "min_verification_interval" })
        {
            Assert.Throws<ArgumentException>(() => SsfStreamRequest.CreateBuilder().Property(name, J("1")));
        }
        Assert.Throws<ArgumentException>(() => SsfStreamDelivery.Poll().WithProperty("method", J("1")));
        Assert.Throws<ArgumentException>(() => SsfStreamDelivery.Poll().WithProperty("authorization_header", J("\"x\"")));
    }

    [Fact]
    public void AdditionalPropertiesAreSentAsTheyAre()
    {
        SsfStreamRequest request = SsfStreamRequest.CreateBuilder()
            .Delivery(SsfStreamDelivery.Push(PushEndpoint).WithProperty("https://vendor.example/batch", J("10")))
            .Property("https://vendor.example/priority", J("\"high\""))
            .Property("https://vendor.example/options", new JsonObject { ["retries"] = 3, ["regions"] = new JsonArray("eu", "us") })
            // SSF gives JSON null no meaning: a property that is null is one that is not there
            .Property("https://vendor.example/nothing", J("null"))
            .Build();
        Assert.Equal("{\"delivery\":{\"method\":\"urn:ietf:rfc:8935\",\"endpoint_url\":\"https://receiver.example/ssf/push\",\"https://vendor.example/batch\":10},"
            + "\"https://vendor.example/priority\":\"high\",\"https://vendor.example/options\":{\"retries\":3,\"regions\":[\"eu\",\"us\"]}}", request.ToJsonObject().ToJsonString(
                new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        // taken out again
        Assert.Empty(request.WithProperty("https://vendor.example/priority", null).WithProperty("https://vendor.example/options", J("null"))
            .AdditionalProperties);
        // what a peer sent is read without them
        Assert.Empty(SsfStreamRequest.Parse(SsfJson.ToElement(request.ToJsonObject())).AdditionalProperties);
        Assert.Empty(SsfStreamRequest.From(SsfJson.ToElement(request.ToJsonObject())).Delivery!.AdditionalProperties);
    }

    [Fact]
    public void AuthorizationHeaderIsNotPrinted()
    {
        SsfStreamRequest request = SsfStreamRequest.Push(PushEndpoint, "Bearer top-secret", [], null);
        Assert.DoesNotContain("top-secret", request.ToString());
        Assert.DoesNotContain("top-secret", request.Delivery!.ToString());
        Assert.DoesNotContain("top-secret", new SsfStreamConfiguration(SsfJson.ToElement(request.ToJsonObject())).ToString());
    }

    [Fact]
    public void ConfigurationIsBuiltFromTheRequestAndLeavesTheHeaderOut()
    {
        SsfStreamConfiguration stream = SsfStreamConfiguration
            .CreateBuilder(SsfStreamRequest.Push(PushEndpoint, "Bearer secret", ["CaepSessionRevoked", "RiscAccountDisabled"], "test"))
            .StreamId("stream-1")
            .Issuer("https://transmitter.example")
            .Audience(["https://receiver.example"])
            .EventsSupported(["CaepSessionRevoked", "CaepCredentialChange"])
            .MinVerificationInterval(TimeSpan.FromSeconds(60))
            .InactivityTimeout(TimeSpan.FromHours(1))
            .Build();
        Assert.Equal("stream-1", stream.StreamId);
        Assert.Equal("https://transmitter.example", stream.Issuer);
        Assert.Equal(["https://receiver.example"], stream.Audience);
        Assert.Null(stream.StreamDelivery!.AuthorizationHeader);
        Assert.Equal(PushEndpoint, stream.DeliveryEndpointUrl);
        Assert.Equal([SsfEventTypes.CaepSessionRevoked, SsfEventTypes.RiscAccountDisabled], stream.EventsRequested);
        // what was asked for and is supported
        Assert.Equal([SsfEventTypes.CaepSessionRevoked], stream.EventsDelivered);
        Assert.Equal(TimeSpan.FromSeconds(60), stream.MinVerificationInterval);
        Assert.Equal(TimeSpan.FromHours(1), stream.InactivityTimeout);
        Assert.Equal("test", stream.Request.Description);
    }

    [Fact]
    public void ConfigurationNeedsItsStreamAndIssuer()
    {
        SsfStreamRequest request = SsfStreamRequest.Poll([], null);
        Assert.Throws<InvalidOperationException>(() => SsfStreamConfiguration.CreateBuilder(request).Issuer("https://transmitter.example").Build());
        Assert.Throws<InvalidOperationException>(() => SsfStreamConfiguration.CreateBuilder(request).StreamId("stream-1").Build());
    }

    [Fact]
    public void StreamWithoutRequestedEventsDeliversWhatIsSupportedAndIsPolled()
    {
        SsfStreamConfiguration stream = SsfStreamConfiguration.CreateBuilder(SsfStreamRequest.CreateBuilder().Build())
            .StreamId("stream-1").Issuer("https://transmitter.example").EventsSupported(["CaepSessionRevoked"]).Build();
        Assert.True(stream.StreamDelivery!.IsPoll);
        Assert.Equal([SsfEventTypes.CaepSessionRevoked], stream.EventsDelivered);
        Assert.False(stream.Claims.TryGetProperty("events_requested", out _));
    }

    [Fact]
    public void StreamDoesNotSatisfyARequestThatDiffers()
    {
        SsfStreamConfiguration stream = new(J("{\"delivery\":" + Push + ",\"events_requested\":[\"" + SsfEventTypes.CaepSessionRevoked + "\"],\"description\":\"first\"}"));
        Assert.False(stream.Satisfies(SsfStreamRequest.Poll(["CaepSessionRevoked"], null)));
        Assert.False(stream.Satisfies(SsfStreamRequest.Push(new Uri("https://other.example/push"), null, ["CaepSessionRevoked"], null)));
        Assert.False(stream.Satisfies(SsfStreamRequest.Push(PushEndpoint, null, ["CaepCredentialChange"], null)));
        // the transmitter does not say which header it sends
        Assert.False(stream.Satisfies(SsfStreamRequest.Push(PushEndpoint, "Bearer secret", ["CaepSessionRevoked"], null)));
        Assert.False(new SsfStreamConfiguration(J("{}")).Satisfies(SsfStreamRequest.Poll([], null)));
        // or sends another one than the receiver asks for, of the same length or not
        SsfStreamConfiguration authorized = new(J("{\"delivery\":{\"method\":\"urn:ietf:rfc:8935\",\"endpoint_url\":\"" + PushEndpoint
            + "\",\"authorization_header\":\"Bearer secret\"},\"events_requested\":[\"" + SsfEventTypes.CaepSessionRevoked + "\"]}"));
        foreach (string other in new[] { "Bearer secreT", "Bearer secret2", "Bearer", "Bearer s\u00e9cret" })
        {
            Assert.False(authorized.Satisfies(SsfStreamRequest.Push(PushEndpoint, other, ["CaepSessionRevoked"], null)), other);
        }
        Assert.True(authorized.Satisfies(SsfStreamRequest.Push(PushEndpoint, "Bearer secret", ["CaepSessionRevoked"], null)));
    }

    [Fact]
    public void StreamDoesNotSatisfyARequestWithOtherAdditionalProperties()
    {
        SsfStreamConfiguration stream = new(J("{\"delivery\":{\"method\":\"urn:ietf:rfc:8935\",\"endpoint_url\":\"https://receiver.example/ssf/push\","
            + "\"https://vendor.example/batch\":10},\"events_requested\":[],\"https://vendor.example/priority\":\"high\","
            + "\"https://vendor.example/options\":{\"retries\":3,\"regions\":[\"eu\",\"us\"]}}"));
        SsfStreamRequest request = SsfStreamRequest.Push(PushEndpoint, null, [], null);

        Assert.False(stream.Satisfies(request.WithProperty("https://vendor.example/priority", J("\"low\""))));
        // one the transmitter does not return may be another than the one it has
        Assert.False(stream.Satisfies(request.WithProperty("https://vendor.example/unknown", J("\"x\""))));
        Assert.False(stream.Satisfies(request.WithProperty("https://vendor.example/options", J("{\"retries\":4,\"regions\":[\"eu\",\"us\"]}"))));
        Assert.False(stream.Satisfies(request.WithProperty("https://vendor.example/options", J("{\"retries\":3,\"regions\":[\"us\",\"eu\"]}"))));
        SsfStreamDelivery push = SsfStreamDelivery.Push(PushEndpoint);
        Assert.False(stream.Satisfies(SsfStreamRequest.CreateBuilder().Delivery(push.WithProperty("https://vendor.example/batch", J("20"))).Build()));
        Assert.False(stream.Satisfies(SsfStreamRequest.CreateBuilder().Delivery(push.WithProperty("https://vendor.example/unknown", J("true"))).Build()));

        // as they are, however a number is written
        Assert.True(stream.Satisfies(request.WithProperty("https://vendor.example/priority", J("\"high\""))
            .WithProperty("https://vendor.example/options", J("{\"regions\":[\"eu\",\"us\"],\"retries\":3.0}"))));
        Assert.True(stream.Satisfies(SsfStreamRequest.CreateBuilder().Delivery(push.WithProperty("https://vendor.example/batch", J("10.0"))).Build()));
        Assert.True(stream.Satisfies(SsfStreamRequest.CreateBuilder().Delivery(push.WithProperty("https://vendor.example/batch", J("1e1"))).Build()));
    }

    [Fact]
    public void APropertyThatIsNullIsOneThatIsNotThere()
    {
        // of a stream and of a delivery alike, however it is made
        SsfStreamDelivery delivery = new(SsfDeliveryMethods.PollUri, null, null, [KeyValuePair.Create("option", J("null")), KeyValuePair.Create("batch", J("10"))]);
        Assert.Equal(["batch"], delivery.AdditionalProperties.Keys);
        Assert.Empty(SsfStreamDelivery.Poll().WithProperty("option", J("null")).AdditionalProperties);
        Assert.Empty(delivery.WithProperty("batch", J("null")).AdditionalProperties);
        SsfStreamRequest request = SsfStreamRequest.CreateBuilder()
            .Delivery(SsfStreamDelivery.Poll().WithProperty("option", J("null")))
            .Property("https://vendor.example/nothing", J("null"))
            .Property("https://vendor.example/also-nothing", (System.Text.Json.Nodes.JsonNode?)null)
            .Build();
        Assert.Empty(request.AdditionalProperties);
        Assert.Equal("{\"delivery\":{\"method\":\"urn:ietf:rfc:8936\"}}", request.ToJsonObject().ToJsonString());
        // so a stream that has no such member satisfies the request
        Assert.True(new SsfStreamConfiguration(J("{\"delivery\":{\"method\":\"urn:ietf:rfc:8936\"}}")).Satisfies(request));
        // and a member the transmitter returns as null is not the value that is asked for
        SsfStreamRequest asked = SsfStreamRequest.CreateBuilder().Property("https://vendor.example/priority", J("\"high\"")).Build();
        Assert.False(new SsfStreamConfiguration(J("{\"https://vendor.example/priority\":null}")).Satisfies(asked));
        Assert.False(new SsfStreamConfiguration(J("{}")).Satisfies(asked));
    }

    [Fact]
    public void StreamSatisfiesARequestForWhatItIs()
    {
        SsfStreamConfiguration stream = new(J("{\"delivery\":{\"method\":\"urn:ietf:rfc:8935\",\"endpoint_url\":\"https://receiver.example/ssf/push\","
            + "\"authorization_header\":\"Bearer secret\"},\"events_requested\":[\"" + SsfEventTypes.CaepSessionRevoked + "\"],\"description\":\"first\"}"));
        Assert.True(stream.Satisfies(SsfStreamRequest.Push(PushEndpoint, "Bearer secret", ["CaepSessionRevoked"], "other")));
        Assert.True(stream.Satisfies(SsfStreamRequest.Push(PushEndpoint, null, ["CaepSessionRevoked"], null)));
        // what the request does not name is not compared
        Assert.True(stream.Satisfies(SsfStreamRequest.CreateBuilder().Build()));
        // the poll endpoint is the transmitter's
        SsfStreamConfiguration polled = new(J("{\"delivery\":{\"method\":\"urn:ietf:rfc:8936\",\"endpoint_url\":\"https://transmitter.example/poll/1\"},\"events_requested\":[]}"));
        Assert.True(polled.Satisfies(SsfStreamRequest.Poll([], null)));
    }

    [Fact]
    public void TransmitterSuppliedMembersOfAnUpdateHaveToMatch()
    {
        SsfStreamConfiguration stream = SsfStreamConfiguration.CreateBuilder(SsfStreamRequest.Poll([], null))
            .StreamId("stream-1").Issuer("https://transmitter.example").Audience(["https://receiver.example"]).EventsSupported(["CaepSessionRevoked"]).Build();
        Assert.Equal("iss", stream.MismatchOfTransmitterSupplied(J("{\"iss\":\"https://other.example\"}")));
        Assert.Equal("aud", stream.MismatchOfTransmitterSupplied(J("{\"aud\":\"https://other.example\"}")));
        Assert.Equal("events_supported", stream.MismatchOfTransmitterSupplied(J("{\"events_supported\":[]}")));
        Assert.Equal("events_delivered", stream.MismatchOfTransmitterSupplied(J("{\"events_delivered\":[\"x\"]}")));
        Assert.Null(stream.MismatchOfTransmitterSupplied(stream.Claims));
        // an audience may come back as a string
        Assert.Null(stream.MismatchOfTransmitterSupplied(J("{\"aud\":\"https://receiver.example\"}")));
        Assert.Null(stream.MismatchOfTransmitterSupplied(J("{\"description\":\"other\"}")));
    }

    [Fact]
    public void LenientReadingLeavesOutWhatItCannotRead()
    {
        SsfStreamConfiguration stream = new(J("{\"delivery\":{\"method\":\"urn:ietf:rfc:8935\",\"endpoint_url\":\"http://[not a url\"},"
            + "\"events_requested\":\"CaepSessionRevoked\",\"min_verification_interval\":\"soon\"}"));
        Assert.Equal(SsfDeliveryMethods.PushUri, stream.DeliveryMethod);
        Assert.Null(stream.DeliveryEndpointUrl);
        Assert.Empty(stream.EventsRequested);
        Assert.Null(stream.MinVerificationInterval);
        Assert.Null(new SsfStreamConfiguration(J("{\"delivery\":\"poll\"}")).StreamDelivery);
        Assert.Empty(new SsfStreamConfiguration(null).Request.ToJsonObject());
    }

    [Fact]
    public void StatusThatIsNoneOfTheSpecificationHasNoState()
    {
        SsfStreamStatus status = SsfStreamStatus.From(J("{\"stream_id\":\"stream-1\",\"status\":\"suspended\"}"))!;
        Assert.Equal("suspended", status.Status);
        Assert.Null(status.State);
        Assert.False(status.IsEnabled || status.IsPaused || status.IsDisabled);
        Assert.Null(SsfStreamStates.From(null));
        Assert.Null(SsfStreamStates.From("ENABLED"));
        Assert.Null(SsfStreamStatus.From(J("[]")));
    }

    [Fact]
    public void StatusOfTheSpecificationIsItsStateAndIsWrittenBack()
    {
        Assert.Equal(["enabled", "paused", "disabled"], SsfStreamStates.Names);
        foreach (SsfStreamState state in Enum.GetValues<SsfStreamState>())
        {
            Assert.Equal(state, SsfStreamStates.From(state.Value()));
        }
        SsfStreamStatus paused = SsfStreamStatus.From(J("{\"stream_id\":\"stream-1\",\"status\":\"paused\",\"reason\":\"maintenance\"}"))!;
        Assert.True(paused.IsPaused);
        Assert.Equal(SsfStreamState.Paused, paused.State);
        Assert.Equal("{\"stream_id\":\"stream-1\",\"status\":\"paused\",\"reason\":\"maintenance\"}", paused.ToJsonObject().ToJsonString());
        Assert.Equal("{\"stream_id\":\"stream-1\",\"status\":\"enabled\"}", new SsfStreamStatus("stream-1", "enabled", null).ToJsonObject().ToJsonString());
    }

    /// <summary>
    /// A push is authorized with the authorization_header of the stream (SSF 1.0, section 6.1.1).
    /// A password in the URL of the push endpoint is refused, from a receiver and where an
    /// application builds the request.
    /// </summary>
    [Fact]
    public void PushEndpointWithUserInformationIsRefused()
    {
        Uri withPassword = new("https://user:pw0rd@receiver.example/push");
        SsfStreamRequestException refused = Assert.Throws<SsfStreamRequestException>(() => SsfStreamDelivery.Parse(SsfJson.Parse(
            "{\"method\":\"" + SsfDeliveryMethods.PushUri + "\",\"endpoint_url\":\"" + withPassword.OriginalString + "\"}")));
        Assert.Contains("user information", refused.Message);
        Assert.DoesNotContain("pw0rd", refused.Message);
        foreach (Action build in new Action[]
        {
            () => SsfStreamDelivery.Push(withPassword),
            () => SsfStreamDelivery.Push(new Uri("https://receiver.example/push")).WithEndpointUrl(withPassword),
            // also for a delivery that was made with its constructor
            () => SsfStreamRequest.CreateBuilder().Delivery(new SsfStreamDelivery(SsfDeliveryMethods.PushUri, withPassword, null)),
        })
        {
            ArgumentException ex = Assert.Throws<ArgumentException>(build);
            Assert.Contains("user information", ex.Message);
            Assert.DoesNotContain("pw0rd", ex.Message);
        }
    }

    /// <summary>
    /// A transmitter reads the streams it keeps leniently. One of before user information was
    /// refused must not keep it from reading the others: its endpoint counts as not named, and
    /// the rest of the request is read.
    /// </summary>
    [Fact]
    public void EndpointWithUserInformationCountsAsNotNamedWhenReadLeniently()
    {
        SsfStreamRequest read = SsfStreamRequest.From(SsfJson.Parse("{\"delivery\":{\"method\":\"" + SsfDeliveryMethods.PushUri
            + "\",\"endpoint_url\":\"https://user:pw0rd@receiver.example/push\",\"authorization_header\":\"Bearer kept\"},\"description\":\"from before\"}"));
        SsfStreamDelivery delivery = read.Delivery!;
        Assert.True(delivery.IsPush);
        Assert.Null(delivery.EndpointUrl);
        Assert.Equal("Bearer kept", delivery.AuthorizationHeader);
        Assert.Equal("from before", read.Description);
        Assert.DoesNotContain("pw0rd", read.ToJsonObject().ToJsonString());
    }
}
