using DeltaniumApi.Services;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace DeltaniumApi.Tests.Services;

public class CentralRateLimitsTests
{
    [Theory]
    [InlineData("POST", "/api/email/send-code", "email")]
    [InlineData("POST", "/api/user/register", "signups")]
    [InlineData("POST", "/api/blockcreatornode/register", "signups")]
    [InlineData("POST", "/api/storedfile/register", "writes")]   // uploading files is not signing up
    [InlineData("POST", "/api/tx/submit", "writes")]
    [InlineData("GET", "/api/explorer/status", "reads")]
    public void Each_request_falls_under_the_first_matching_rule(string method, string path, string rule)
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Method = method; ctx.Request.Path = path;
        CentralRateLimits.Rules.First(r => r.Applies(ctx.Request)).Name.Should().Be(rule);
    }
}
