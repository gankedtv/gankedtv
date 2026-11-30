using System.Reflection;
using FluentAssertions;
using GankedTV.Api.Observability;
using Microsoft.Extensions.Logging;
using Sentry;

namespace GankedTV.Api.Tests.Observability;

public class SentryPiiScrubberTests
{
    private static readonly SentryPiiScrubber Scrubber = new();

    [Theory]
    [InlineData("Authorization")]
    [InlineData("Proxy-Authorization")]
    [InlineData("Cookie")]
    [InlineData("Set-Cookie")]
    [InlineData("X-Api-Key")]
    [InlineData("authorization")]
    [InlineData("x-api-key")]
    public void Process_RemovesCredentialBearingHeaders(string header)
    {
        var @event = new SentryEvent();
        @event.Request.Headers[header] = "Bearer super-secret-token";

        var result = Scrubber.Process(@event);

        result.Request.Headers.Should().NotContainKey(header);
    }

    [Fact]
    public void Process_ClearsCookies()
    {
        var @event = new SentryEvent();
        @event.Request.Cookies = "session=abc; refresh=def";

        Scrubber.Process(@event).Request.Cookies.Should().BeNull();
    }

    [Fact]
    public void Process_RedactsSensitiveQueryParams()
    {
        var @event = new SentryEvent();
        @event.Request.QueryString = "?code=secret&state=xyz&page=2";

        Scrubber.Process(@event).Request.QueryString.Should().Be("?page=2");
    }

    [Fact]
    public void Process_LeavesRequestUnattachedForNonHttpEvents()
    {
        var @event = new SentryEvent();

        Scrubber.Process(@event);

        // The backing field should remain null — touching @event.Request via the property would
        // lazy-instantiate an empty Request{} and ship it to GlitchTip for every background crash.
        var field = typeof(SentryEvent).GetField("_request", BindingFlags.Instance | BindingFlags.NonPublic);
        field.Should().NotBeNull("test relies on the SDK's _request backing field");
        field!.GetValue(@event).Should().BeNull();
    }

    [Fact]
    public void Process_KeepsNonSensitiveHeaders()
    {
        var @event = new SentryEvent();
        @event.Request.Headers["Authorization"] = "Bearer secret";
        @event.Request.Headers["Content-Type"] = "application/json";

        var result = Scrubber.Process(@event);

        result.Request.Headers.Should().ContainKey("Content-Type");
        result.Request.Headers.Should().NotContainKey("Authorization");
    }

    [Fact]
    public void ProcessTransaction_ScrubsTheRequest()
    {
        var transaction = new SentryTransaction("GET /auth/discord/callback", "http.server");
        transaction.Request.Headers["X-Api-Key"] = "gtv_secret";
        transaction.Request.Headers["Content-Type"] = "application/json";
        transaction.Request.Cookies = "session=abc";
        transaction.Request.QueryString = "?code=secret&state=xyz&page=2";

        var result = Scrubber.Process(transaction);

        result.Request.Headers.Should().NotContainKey("X-Api-Key");
        result.Request.Headers.Should().ContainKey("Content-Type");
        result.Request.Cookies.Should().BeNull();
        result.Request.QueryString.Should().Be("?page=2");
    }

    [Theory]
    [InlineData("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.Information, true)]
    [InlineData("Microsoft.AspNetCore.Http.Result.RedirectResult", LogLevel.Information, true)]
    [InlineData("System.Net.Http.HttpClient.Default.LogicalHandler", LogLevel.Debug, true)]
    [InlineData("Microsoft.EntityFrameworkCore.Database.Command", LogLevel.Error, false)]
    [InlineData("Microsoft.AspNetCore.Server.Kestrel", LogLevel.Warning, false)]
    [InlineData("GankedTV.Api.Services.ObjectStorage.BucketBootstrapHostedService", LogLevel.Information, false)]
    public void IsFrameworkInfoLog_DropsFrameworkLogsBelowWarning(string category, LogLevel level, bool dropped)
    {
        SentryPiiScrubber.IsFrameworkInfoLog(category, level, default, null).Should().Be(dropped);
    }
}
